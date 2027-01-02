// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// In-memory ASP.NET Core TestServer and package suite for `Fuaran.RPC.AspNetCore`.
module Fuaran.RPC.AspNetCore.Tests.AdapterTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Fuaran.RPC
open Fuaran.RPC.AspNetCore
open Fuaran.RPC.Tests
open Fuaran.RPC.Tests.Check
open Fuaran.Transport
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.Logging
open Sample.Stock

type private Principal = { Name: string; Holds: string list }

[<Sealed; NoEquality; NoComparison>]
type private NoEqRequestPrincipal(authenticated: bool, userId: string, holds: string list) =
    member _.Authenticated = authenticated
    member _.UserId = userId
    member _.Holds = holds

let private clerk: Principal = {
    Name = "clerk"
    Holds = [ "stock.read"; "stock.write"; "stock.export" ]
}

let private reader: Principal = {
    Name = "reader"
    Holds = [ "stock.read" ]
}

let private stockLine: Types.StockLine = {
    Sku = "A-1"
    OnHand = 3
    UnitPrice = "12.5"
    Status = Types.Status.Available
    Bins = Set.ofList [ "B2"; "A1" ]
    Label = None
}

let private defaultImplementation () : Inventory.Server<string> = {
    count = fun _ () -> async { return Ok 7 }
    find = fun _ _ -> async { return Ok [ stockLine ] }
    get =
        fun _ arguments -> async {
            return
                if arguments.Sku = stockLine.Sku then
                    Ok stockLine
                else
                    Error(CallError.Rejected(Category.NotFound, "no such stock line"))
        }
    put = fun _ _ -> async { return Ok() }
    export =
        fun _ () report -> async {
            report 0.5
            return Ok [| 1uy; 2uy; 3uy |]
        }
    watch =
        fun _ _ deliver -> async {
            let! _ = deliver stockLine
            return Ok()
        }
    reserve =
        fun caller arguments -> async {
            return
                if arguments.Quantity > stockLine.OnHand then
                    Error(CallError.Declined $"only {stockLine.OnHand} on hand")
                else
                    Ok {
                        Reference = $"R-1 for {caller}"
                        Sku = arguments.Sku
                        Quantity = arguments.Quantity
                        HeldUntil = 1765108800000L
                    }
        }
}

let private admitByHeader (principal: Principal) (admission: Admission) : Async<AdmissionResult<string>> = async {
    let missing =
        admission.Method.Method.Authority
        |> List.filter (fun needed -> not (List.contains needed principal.Holds))

    return
        if List.isEmpty missing then
            AdmissionResult.Run principal.Name
        else
            AdmissionResult.Refuse(
                CallError.Rejected(Category.Auth, $"""{principal.Name} lacks {String.concat ", " missing}""")
            )
}

let private principalFromHeader (ctx: HttpContext) : Principal =
    match ctx.Request.Headers.TryGetValue "X-Caller" with
    | true, values when values.Count > 0 ->
        match values.[0] with
        | "reader" -> reader
        | null
        | "" -> clerk
        | other -> { Name = other; Holds = clerk.Holds }
    | _ -> clerk

let private tableOf (impl: Inventory.Server<string>) : ServerTable<string> =
    match Server.registerProfiles (Inventory.entries impl) (Inventory.jobs impl) (Inventory.streams impl) with
    | Ok table -> table
    | Error faults -> failwith $"sample contract failed to register: %A{faults}"

let private callOnlyTableOf (impl: Inventory.Server<string>) : ServerTable<string> =
    match Server.register (Inventory.entries impl) with
    | Ok table -> table
    | Error faults -> failwith $"sample call entries failed to register: %A{faults}"

/// Wrap `TestServer`'s `HttpClient` as a full `Fuaran.Transport.IHttpTransport` (including chunked `StreamBytes` and
/// request cancellation on `Abandon`).
let private httpClientTransport (http: HttpClient) : IHttpTransport =
    let toMessage (req: HttpByteRequest) : HttpRequestMessage =
        let msg = new HttpRequestMessage(HttpMethod req.Method, req.Url)

        let hasContentHeader =
            req.Headers
            |> List.exists (fun (k, _) -> k.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))

        match req.Body with
        | Some bytes -> msg.Content <- new ByteArrayContent(bytes)
        | None when hasContentHeader -> msg.Content <- new ByteArrayContent(Array.empty)
        | None -> ()

        for name, value in req.Headers do
            if name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) then
                match msg.Content with
                | null -> ()
                | content -> content.Headers.TryAddWithoutValidation(name, value) |> ignore
            else
                msg.Headers.TryAddWithoutValidation(name, value) |> ignore

        msg

    let responseHeaders (resp: HttpResponseMessage) : (string * string) list = [
        for KeyValue(k, vs) in resp.Headers do
            for v in vs do
                yield k, v

        for KeyValue(k, vs) in resp.Content.Headers do
            for v in vs do
                yield k, v
    ]

    let sendBytes (req: HttpByteRequest) : Async<HttpByteResponse> = async {
        let! ct = Async.CancellationToken
        use msg = toMessage req

        use! resp =
            http.SendAsync(msg, HttpCompletionOption.ResponseContentRead, ct)
            |> Async.AwaitTask

        let! body = resp.Content.ReadAsByteArrayAsync(ct) |> Async.AwaitTask

        return {
            HttpByteResponse.StatusCode = int resp.StatusCode
            Headers = responseHeaders resp
            Body = body
        }
    }

    let streamBytes (req: HttpByteRequest) : Async<HttpByteStream> = async {
        let! outerCt = Async.CancellationToken
        let requestCts = CancellationTokenSource.CreateLinkedTokenSource outerCt
        let msg = toMessage req

        let! resp = async {
            try
                let! r =
                    http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, requestCts.Token)
                    |> Async.AwaitTask

                return r
            with ex ->
                msg.Dispose()
                requestCts.Dispose()
                return raise ex
        }

        let! bodyStream = async {
            try
                return! resp.Content.ReadAsStreamAsync(requestCts.Token) |> Async.AwaitTask
            with ex ->
                resp.Dispose()
                msg.Dispose()
                requestCts.Dispose()
                return raise ex
        }

        let headers = responseHeaders resp
        let status = int resp.StatusCode
        let mutable closed = 0

        let abandon () =
            if Interlocked.Exchange(&closed, 1) = 0 then
                try
                    requestCts.Cancel()
                with _ ->
                    ()

                try
                    bodyStream.Dispose()
                with _ ->
                    ()

                try
                    resp.Dispose()
                with _ ->
                    ()

                try
                    msg.Dispose()
                with _ ->
                    ()

                try
                    requestCts.Dispose()
                with _ ->
                    ()

        let next () : Async<byte[] option> =
            task {
                if Volatile.Read(&closed) <> 0 then
                    return None
                else
                    let buf = Array.zeroCreate<byte> 1024

                    try
                        let! n = bodyStream.ReadAsync(Memory<byte>(buf, 0, buf.Length), requestCts.Token)

                        if n <= 0 then
                            abandon ()
                            return None
                        else
                            return Some(Array.sub buf 0 n)
                    with _ when Volatile.Read(&closed) <> 0 ->
                        return None
            }
            |> Async.AwaitTask

        return {
            HttpByteStream.StatusCode = status
            Headers = headers
            Next = next
            Abandon = abandon
        }
    }

    { new IHttpTransport with
        member _.Send req = async {
            let! resp = sendBytes (HttpByteRequest.ofText req)
            return HttpByteResponse.toText resp
        }

        member _.Stream(req, onChunk) = async {
            let! resp = sendBytes (HttpByteRequest.ofText req)
            let textResp = HttpByteResponse.toText resp

            if HttpResponse.isSuccess textResp then
                if textResp.Body <> "" then
                    onChunk textResp.Body

                return { textResp with Body = "" }
            else
                return textResp
        }

        member _.SendBytes req = sendBytes req
        member _.StreamBytes req = streamBytes req
    }

type private TestRig(app: WebApplication, http: HttpClient) =
    member _.Http = http
    member _.Server = app.GetTestServer()

    member _.ClientFor(caller: string) : Client =
        let baseClient = Client.create "http://localhost/rpc" (httpClientTransport http)

        {
            baseClient with
                Headers = [ "X-Caller", caller ]
        }

    interface IDisposable with
        member _.Dispose() =
            http.Dispose()
            app.StopAsync().GetAwaiter().GetResult()
            app.DisposeAsync().AsTask().GetAwaiter().GetResult()

let private startRig (configure: WebApplication -> unit) : TestRig =
    let builder = WebApplication.CreateBuilder()
    builder.WebHost.UseTestServer() |> ignore
    builder.Logging.ClearProviders() |> ignore
    let app = builder.Build()
    configure app
    app.StartAsync().GetAwaiter().GetResult()
    let http = app.GetTestClient()
    new TestRig(app, http)

let private runAsync (work: Async<unit>) : unit =
    Async.RunSynchronously(work, timeout = 15000)

/// Wrapper around `IHttpResponseBodyFeature` recording whether `DisableBuffering()` was called.
type private TrackingBodyFeature(inner: IHttpResponseBodyFeature, onDisable: unit -> unit) =
    interface IHttpResponseBodyFeature with
        member _.Stream = inner.Stream
        member _.Writer = inner.Writer

        member _.DisableBuffering() =
            onDisable ()
            inner.DisableBuffering()

        member _.StartAsync(ct) = inner.StartAsync(ct)

        member _.SendFileAsync(path, offset, count, ct) =
            inner.SendFileAsync(path, offset, count, ct)

        member _.CompleteAsync() = inner.CompleteAsync()

let private packLock = obj ()

let private ensurePacked (id: string) : string =
    lock packLock (fun () ->
        let packOut = Path.Combine(Packed.root.Value, "artifacts", "pack")
        let path = Path.Combine(packOut, $"{id}.{Packed.version ()}.nupkg")

        if not (File.Exists path) then
            Directory.CreateDirectory packOut |> ignore
            let project = Path.Combine(Packed.root.Value, "src", id, $"{id}.fsproj")

            let builtDll =
                Path.Combine(Packed.root.Value, "src", id, "bin", "Debug", "net10.0", $"{id}.dll")

            let noBuild = if File.Exists builtDll then " --no-build" else ""

            let psi =
                ProcessStartInfo(
                    FileName = "dotnet",
                    Arguments = $"pack \"{project}\" -c Debug -o \"{packOut}\" --nologo{noBuild}",
                    WorkingDirectory = Packed.root.Value,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                )

            match Process.Start psi with
            | null -> failwith $"could not start dotnet pack for {id}"
            | proc ->
                use proc = proc
                let stdout = proc.StandardOutput.ReadToEnd()
                let stderr = proc.StandardError.ReadToEnd()
                proc.WaitForExit()

                if proc.ExitCode <> 0 then
                    failwith $"dotnet pack {id} exited {proc.ExitCode}:\n{stdout}\n{stderr}"

        Packed.nupkg id)

let adapterCases: Case list = [
    case "a JSON call and a 204 nothing call round-trip through TestServer, and exact route matching holds"
    <| fun expect ->
        runAsync (
            async {
                let impl = defaultImplementation ()
                let host = ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let table = tableOf impl

                use rig =
                    startRig (fun app -> RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                let client = rig.ClientFor "clerk"
                let! got = Client.send client (Inventory.Calls.get { Sku = "A-1" })
                equal expect "Inventory.get" (Ok stockLine) got

                let! putOutcome =
                    Client.send
                        client
                        (Inventory.Calls.put {
                            Line = stockLine
                            Note = Some "restock"
                        })

                equal expect "Inventory.put" (Ok()) putOutcome

                // Raw check on 204 reply headers and query/trailing-slash/percent-encoding route rules (section 5.1).
                use putReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/put")

                putReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore

                putReq.Content <-
                    new StringContent(
                        """{"line":{"bins":["A1","B2"],"onHand":3,"sku":"A-1","status":"Available","unitPrice":"12.5"}}""",
                        Encoding.UTF8,
                        "application/json"
                    )

                use! putResp = rig.Http.SendAsync putReq |> Async.AwaitTask
                equal expect "204 status" 204 (int putResp.StatusCode)
                let! putBytes = putResp.Content.ReadAsByteArrayAsync() |> Async.AwaitTask
                equal expect "204 empty body" 0 putBytes.Length

                expect
                    "204 Cache-Control: no-store"
                    (match putResp.Headers.CacheControl with
                     | null -> false
                     | cc -> cc.NoStore)

                // Query component is ignored by section 5.1.
                use queryReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/count?ignored=1")

                queryReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                queryReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! queryResp = rig.Http.SendAsync queryReq |> Async.AwaitTask
                equal expect "query ignored status" 200 (int queryResp.StatusCode)
                let! queryBody = queryResp.Content.ReadAsStringAsync() |> Async.AwaitTask
                equal expect "query ignored body" "7" queryBody

                // Trailing solidus and wrong-case identifier are refused unknownMethod (404).
                for badPath in [ "/rpc/Inventory/count/"; "/rpc/inventory/count" ] do
                    use badReq = new HttpRequestMessage(HttpMethod.Post, "http://localhost" + badPath)
                    badReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                    badReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                    use! badResp = rig.Http.SendAsync badReq |> Async.AwaitTask
                    equal expect $"{badPath} status" 404 (int badResp.StatusCode)
                    let! badText = badResp.Content.ReadAsStringAsync() |> Async.AwaitTask

                    match Envelope.read badText with
                    | Ok(CallError.Refused(RefusalReason.UnknownMethod, _)) -> ()
                    | other -> expect $"{badPath} envelope was %A{other}" false

                // Raw wire percent-encoded identifier (bypassing System.Uri client canonicalisation) is refused 404.
                let! rawCtx =
                    rig.Server.SendAsync(fun ctx ->
                        ctx.Request.Method <- "POST"
                        ctx.Request.Path <- PathString "/rpc/Inventory/count"

                        match ctx.Features.Get<IHttpRequestFeature>() with
                        | null -> ()
                        | reqFeature -> reqFeature.RawTarget <- "/rpc/Inventory/%63ount"

                        ctx.Request.Headers.["Content-Type"] <-
                            Microsoft.Extensions.Primitives.StringValues "application/json"

                        ctx.Request.Headers.["Fuaran-Rpc-Schema"] <- Microsoft.Extensions.Primitives.StringValues "2"
                        ctx.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes "{}"))
                    |> Async.AwaitTask

                equal expect "raw percent-encoded route status" 404 rawCtx.Response.StatusCode
            }
        )

    case "a binary CBOR call round-trips through TestServer, and JSON-only endpoints answer 415 for CBOR fallback"
    <| fun expect ->
        runAsync (
            async {
                let impl = defaultImplementation ()
                let host = ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let table = tableOf impl

                use rig =
                    startRig (fun app ->
                        RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore

                        RpcAdapter.mapCore "/rpc-core" host (callOnlyTableOf impl) principalFromHeader app
                        |> ignore

                        RpcAdapter.mapProfiles "/rpc-json" host jobs table principalFromHeader app
                        |> ignore)

                let client = rig.ClientFor "clerk"
                let! binaryGet = Client.sendBinary client (Inventory.Calls.get { Sku = "A-1" })
                equal expect "binary Inventory.get" (Ok stockLine) binaryGet

                let! binaryPut = Client.sendBinary client (Inventory.Calls.put { Line = stockLine; Note = None })

                equal expect "binary Inventory.put" (Ok()) binaryPut

                // Verify raw wire Content-Type on binary call is application/cbor.
                let cborArgs =
                    match Inventory.Binary.get.EncodeArguments { Sku = "A-1" } with
                    | Ok bytes -> bytes
                    | Error err -> failwith $"encode failed: %A{err}"

                use rawCbor =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/get")

                rawCbor.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                rawCbor.Headers.TryAddWithoutValidation("Accept", "application/cbor") |> ignore
                let byteContent = new ByteArrayContent(cborArgs)

                byteContent.Headers.TryAddWithoutValidation("Content-Type", "application/cbor")
                |> ignore

                rawCbor.Content <- byteContent
                use! rawResp = rig.Http.SendAsync rawCbor |> Async.AwaitTask
                equal expect "raw binary status" 200 (int rawResp.StatusCode)

                let mediaType =
                    match rawResp.Content.Headers.ContentType with
                    | null -> ""
                    | ct -> string ct.MediaType

                equal expect "raw binary Content-Type" "application/cbor" mediaType

                // Sending CBOR to a job route under RpcAdapter.map answers 415 (not 404 unknownMethod).
                use jobCbor =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/export")

                jobCbor.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                let jobBytes = new ByteArrayContent([| 0xA0uy |])

                jobBytes.Headers.TryAddWithoutValidation("Content-Type", "application/cbor")
                |> ignore

                jobCbor.Content <- jobBytes
                use! jobCborResp = rig.Http.SendAsync jobCbor |> Async.AwaitTask
                equal expect "CBOR on job route status" 415 (int jobCborResp.StatusCode)

                // Against JSON-only endpoints (mapCore and mapProfiles), Client.sendBinary sees 415 and falls back to JSON.
                for jsonOnlyBase in [ "http://localhost/rpc-core"; "http://localhost/rpc-json" ] do
                    let fallbackClient = {
                        Client.create jsonOnlyBase (httpClientTransport rig.Http) with
                            Headers = [ "X-Caller", "clerk" ]
                    }

                    let! fallbackGet = Client.sendBinary fallbackClient (Inventory.Calls.get { Sku = "A-1" })
                    equal expect $"fallback {jsonOnlyBase}" (Ok stockLine) fallbackGet
            }
        )

    case "a batch of reads and writes executes in order through TestServer"
    <| fun expect ->
        runAsync (
            async {
                let mutable stockCount = 7
                let baseImpl = defaultImplementation ()

                let impl = {
                    baseImpl with
                        count = fun _ () -> async { return Ok(Volatile.Read(&stockCount)) }
                        put =
                            fun _ _ -> async {
                                Interlocked.Increment(&stockCount) |> ignore
                                return Ok()
                            }
                }

                let host = ServerHost.defaults (BodyLimit.Bytes 16384) admitByHeader
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let table = tableOf impl

                use rig =
                    startRig (fun app -> RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                let client = rig.ClientFor "clerk"
                let countCall = Inventory.Calls.count ()
                let putCall = Inventory.Calls.put { Line = stockLine; Note = None }
                let reserveOk = Inventory.Calls.reserve { Sku = "A-1"; Quantity = 2 }
                let reserveTooMany = Inventory.Calls.reserve { Sku = "A-1"; Quantity = 99 }

                let bodyOf (c: Call<'T>) =
                    match c.Body with
                    | Ok text -> text
                    | Error e -> failwith $"unexpected call body error: %A{e}"

                let items: BatchItem list = [
                    {
                        BatchItem.Method = countCall.Method
                        Body = bodyOf countCall
                        Key = Some "k-1"
                    }
                    {
                        BatchItem.Method = putCall.Method
                        Body = bodyOf putCall
                        Key = Some "k-2"
                    }
                    {
                        BatchItem.Method = countCall.Method
                        Body = bodyOf countCall
                        Key = Some "k-3"
                    }
                    {
                        BatchItem.Method = reserveOk.Method
                        Body = bodyOf reserveOk
                        Key = Some "k-4"
                    }
                    {
                        BatchItem.Method = reserveTooMany.Method
                        Body = bodyOf reserveTooMany
                        Key = Some "k-5"
                    }
                ]

                let! replies = Client.sendBatch client items
                equal expect "batch reply count" 5 replies.Length
                equal expect "count before put" (Ok 7) (replies.[0] |> Result.bind countCall.Read)
                equal expect "put barrier" (Ok()) (replies.[1] |> Result.bind putCall.Read)
                equal expect "count after put" (Ok 8) (replies.[2] |> Result.bind countCall.Read)

                match replies.[3] |> Result.bind reserveOk.Read with
                | Ok reservation -> equal expect "reservation reference" "R-1 for clerk" reservation.Reference
                | Error err -> expect $"expected reservation, got %A{err}" false

                equal
                    expect
                    "declined reserve in batch"
                    (Error(CallError.Declined "only 3 on hand"))
                    (replies.[4] |> Result.bind reserveTooMany.Read)
            }
        )

    case
        "refusals carry their HTTP status, required headers, and error envelope, and header trimming follows RFC 9110 OWS"
    <| fun expect ->
        runAsync (
            async {
                let impl = defaultImplementation ()

                let admitWithRateLimit (principal: Principal) (admission: Admission) = async {
                    if MethodDescriptor.name admission.Method = "Inventory.reserve" then
                        return AdmissionResult.Refuse(CallError.Rejected(Category.RateLimit 7, "slow down"))
                    else
                        return! admitByHeader principal admission
                }

                let host = ServerHost.defaults (BodyLimit.Bytes 4096) admitWithRateLimit
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let table = tableOf impl

                use rig =
                    startRig (fun app -> RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                // 1. Reader calling put lacks stock.write -> HTTP 403 + JSON Auth envelope.
                let readerClient = rig.ClientFor "reader"

                let! authOutcome = Client.send readerClient (Inventory.Calls.put { Line = stockLine; Note = None })

                equal
                    expect
                    "reader put outcome"
                    (Error(CallError.Rejected(Category.Auth, "reader lacks stock.write")))
                    authOutcome

                use rawAuth =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/put")

                rawAuth.Headers.TryAddWithoutValidation("X-Caller", "reader") |> ignore
                rawAuth.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore

                rawAuth.Content <-
                    new StringContent(
                        """{"line":{"bins":["A1","B2"],"onHand":3,"sku":"A-1","status":"Available","unitPrice":"12.5"}}""",
                        Encoding.UTF8,
                        "application/json"
                    )

                use! rawAuthResp = rig.Http.SendAsync rawAuth |> Async.AwaitTask
                equal expect "auth refusal HTTP status" 403 (int rawAuthResp.StatusCode)
                let! rawAuthBody = rawAuthResp.Content.ReadAsStringAsync() |> Async.AwaitTask

                equal
                    expect
                    "auth refusal envelope"
                    (Ok(CallError.Rejected(Category.Auth, "reader lacks stock.write")))
                    (Envelope.read rawAuthBody)

                // 2. Rate-limit refusal -> HTTP 429 + Retry-After: 7 + JSON envelope.
                use rlReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/reserve")

                rlReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                rlReq.Content <- new StringContent("""{"quantity":1,"sku":"A-1"}""", Encoding.UTF8, "application/json")
                use! rlResp = rig.Http.SendAsync rlReq |> Async.AwaitTask
                equal expect "rate limit status" 429 (int rlResp.StatusCode)

                let retryAfter =
                    match rlResp.Headers.TryGetValues "Retry-After" with
                    | true, NonNull vs -> List.ofSeq vs
                    | _ -> []

                equal expect "Retry-After header" [ "7" ] retryAfter

                // 3. GET on a registered route -> HTTP 405 + Allow: POST + JSON envelope.
                use getReq =
                    new HttpRequestMessage(HttpMethod.Get, "http://localhost/rpc/Inventory/count")

                use! getResp = rig.Http.SendAsync getReq |> Async.AwaitTask
                equal expect "GET status" 405 (int getResp.StatusCode)

                let allow =
                    match getResp.Content.Headers.TryGetValues "Allow" with
                    | true, NonNull vs -> List.ofSeq vs
                    | _ ->
                        match getResp.Headers.TryGetValues "Allow" with
                        | true, NonNull vs -> List.ofSeq vs
                        | _ -> []

                equal expect "Allow header" [ "POST" ] allow

                // 4. RFC 9110 OWS header trimming: SP and HTAB trimmed, NBSP (\u00A0) not trimmed.
                use owsReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/count")

                owsReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", " \t 2 \t ")
                |> ignore

                owsReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! owsResp = rig.Http.SendAsync owsReq |> Async.AwaitTask
                equal expect "OWS schema header accepted" 200 (int owsResp.StatusCode)

                let nbspCtx = DefaultHttpContext()
                nbspCtx.Request.Headers.["Fuaran-Rpc-Schema"] <- Microsoft.Extensions.Primitives.StringValues("2\u00A0")
                let headers = RpcAdapter.readHeaders nbspCtx.Request
                equal expect "NBSP preserved so statedVersion refuses it" None (Server.statedVersion headers)
            }
        )

    case "a stream flushes each frame as it is produced with response buffering disabled, and reads to its end"
    <| fun expect ->
        runAsync (
            async {
                let mutable bufferingDisabled = false
                use allowSecond = new SemaphoreSlim(0, 1)
                use allowThird = new SemaphoreSlim(0, 1)

                let line2 = {
                    stockLine with
                        Sku = "A-2"
                        OnHand = 5
                }

                let line3 = {
                    stockLine with
                        Sku = "A-3"
                        OnHand = 9
                }

                let baseImpl = defaultImplementation ()

                let impl = {
                    baseImpl with
                        watch =
                            fun _ _ deliver -> async {
                                let! ct = Async.CancellationToken
                                let! ok1 = deliver stockLine

                                if not ok1 then
                                    return Ok()
                                else
                                    // Would deadlock if frame 0 had not been flushed to the client yet.
                                    let! released2 =
                                        allowSecond.WaitAsync(TimeSpan.FromSeconds 3.0, ct) |> Async.AwaitTask

                                    if not released2 then
                                        return Error(CallError.Rejected(Category.System, "frame 0 was not flushed"))
                                    else
                                        let! ok2 = deliver line2

                                        if not ok2 then
                                            return Ok()
                                        else
                                            let! released3 =
                                                allowThird.WaitAsync(TimeSpan.FromSeconds 3.0, ct) |> Async.AwaitTask

                                            if not released3 then
                                                return
                                                    Error(
                                                        CallError.Rejected(Category.System, "frame 1 was not flushed")
                                                    )
                                            else
                                                let! _ = deliver line3
                                                return Ok()
                            }
                }

                let host = ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let table = tableOf impl

                use rig =
                    startRig (fun app ->
                        app.Use(
                            Func<HttpContext, RequestDelegate, Task>(fun ctx next ->
                                match ctx.Features.Get<IHttpResponseBodyFeature>() with
                                | null -> ()
                                | existing ->
                                    ctx.Features.Set<IHttpResponseBodyFeature>(
                                        TrackingBodyFeature(existing, fun () -> bufferingDisabled <- true)
                                    )

                                next.Invoke ctx)
                        )
                        |> ignore

                        RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                let received = ResizeArray<Types.StockLine>()
                let client = rig.ClientFor "clerk"

                let! outcome =
                    Client.stream
                        client
                        (Inventory.Calls.watch { Filter = Types.Filter.All })
                        (StreamStop())
                        (fun item ->
                            received.Add item

                            if received.Count = 1 then
                                allowSecond.Release() |> ignore
                            elif received.Count = 2 then
                                allowThird.Release() |> ignore)

                equal expect "stream outcome" (Ok()) outcome
                equal expect "stream items in order" [ stockLine; line2; line3 ] (List.ofSeq received)
                expect "DisableBuffering() was called on the streamed response" bufferingDisabled
            }
        )

    case "stopping a stream's reader propagates RequestAborted to the server work and stops it without faulting"
    <| fun expect ->
        runAsync (
            async {
                let workStopped =
                    TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

                let mutable emittedAfterStop = 0
                let faults = ConcurrentQueue<string>()
                let baseImpl = defaultImplementation ()

                let impl = {
                    baseImpl with
                        watch =
                            fun _ _ deliver -> async {
                                try
                                    let! ok1 = deliver stockLine

                                    if ok1 then
                                        // Park awaiting cancellation from the disconnected reader.
                                        do! Async.Sleep 10000
                                        Interlocked.Increment(&emittedAfterStop) |> ignore
                                        let! _ = deliver { stockLine with Sku = "LATE" }
                                        return Ok()
                                    else
                                        return Ok()
                                finally
                                    workStopped.TrySetResult true |> ignore
                            }
                }

                let host =
                    ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader
                    |> ServerHost.withOnFault (fun methodName _ _ ex -> faults.Enqueue $"{methodName}: {ex.Message}")

                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let table = tableOf impl

                use rig =
                    startRig (fun app -> RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                let stop = StreamStop()
                let received = ResizeArray<Types.StockLine>()
                let client = rig.ClientFor "clerk"

                let! outcome =
                    Client.stream client (Inventory.Calls.watch { Filter = Types.Filter.All }) stop (fun item ->
                        received.Add item
                        stop.Stop())

                equal expect "caller sees cancelled outcome" (Error CallError.Cancelled) outcome
                equal expect "exactly one item received before stop" [ stockLine ] (List.ofSeq received)

                let! finishedTask =
                    Task.WhenAny(workStopped.Task, Task.Delay(TimeSpan.FromSeconds 3.0))
                    |> Async.AwaitTask

                expect
                    "server stream work stopped promptly on reader disconnect"
                    (Object.ReferenceEquals(finishedTask, workStopped.Task))

                equal expect "no items produced after reader stopped" 0 (Volatile.Read(&emittedAfterStop))
                equal expect "cancellation reported zero host faults" [] (List.ofSeq faults)
            }
        )

    case "a job is started and watched frame by frame to completion, and stopping a watch leaves the job running"
    <| fun expect ->
        runAsync (
            async {
                use finishGate = new SemaphoreSlim(0, 1)
                let baseImpl = defaultImplementation ()

                let impl = {
                    baseImpl with
                        export =
                            fun _ () report -> async {
                                do! Async.SwitchToThreadPool()
                                report 0.25
                                let! _ = finishGate.WaitAsync(TimeSpan.FromSeconds 5.0) |> Async.AwaitTask
                                report 0.75
                                return Ok [| 1uy; 2uy; 3uy |]
                            }
                }

                let mutable nextId = 0

                let mint () =
                    let n = Interlocked.Increment(&nextId)
                    $"job-{n}"

                let host =
                    ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader
                    |> ServerHost.withScheduleJob (fun beginWork ->
                        ThreadPool.QueueUserWorkItem(fun _ -> beginWork ()) |> ignore)

                let jobs = JobMemory.store<Principal> mint
                let table = tableOf impl

                use rig =
                    startRig (fun app -> RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                let client = rig.ClientFor "clerk"
                let exportCall = Inventory.Calls.export ()
                let! started = Client.startJob client None exportCall

                match started with
                | Error err -> expect $"startJob failed: %A{err}" false
                | Ok opening ->
                    equal expect "minted handle" "job-1" opening.Handle

                    // Watch 1 stops after the first frame; per section 13.6, stopping a watch never cancels the job.
                    let firstStop = StreamStop()
                    let firstStates = ResizeArray<Job<byte[]>>()

                    let! firstWatch =
                        Client.watch client exportCall.Method exportCall.Read opening.Handle firstStop (fun state ->
                            firstStates.Add state
                            firstStop.Stop())

                    equal expect "stopped watch outcome" (Error CallError.Cancelled) firstWatch
                    expect "first watch saw at least one state" (firstStates.Count >= 1)

                    // Foreign principal watching the handle gets 404 NotFound.
                    let otherClient = rig.ClientFor "reader"

                    let! foreignWatch =
                        Client.watch otherClient exportCall.Method exportCall.Read opening.Handle (StreamStop()) ignore

                    match foreignWatch with
                    | Error(CallError.Rejected(Category.NotFound, _)) -> ()
                    | other -> expect $"foreign principal watch expected NotFound, got %A{other}" false

                    // Watch 2 watches to completion while the job finishes.
                    let secondStates = ResizeArray<Job<byte[]>>()
                    let mutable released = 0

                    let! secondWatch =
                        Client.watch
                            client
                            exportCall.Method
                            exportCall.Read
                            opening.Handle
                            (StreamStop())
                            (fun state ->
                                secondStates.Add state

                                if Interlocked.Exchange(&released, 1) = 0 then
                                    finishGate.Release() |> ignore)

                    equal expect "second watch outcome" (Ok()) secondWatch
                    expect "second watch received frames" (secondStates.Count >= 1)
                    let last = secondStates.[secondStates.Count - 1]
                    equal expect "terminal job state" (JobState.Succeeded [| 1uy; 2uy; 3uy |]) last.State
            }
        )

    case "two jobs run concurrently at once with independent handles, progress, and results"
    <| fun expect ->
        runAsync (
            async {
                use bothRunning = new CountdownEvent(2)
                use releaseBoth = new ManualResetEventSlim(false)
                let mutable jobIndex = 0
                let baseImpl = defaultImplementation ()

                let impl = {
                    baseImpl with
                        export =
                            fun _ () report -> async {
                                do! Async.SwitchToThreadPool()
                                let which = Interlocked.Increment(&jobIndex)
                                let progress = if which = 1 then 0.3 else 0.7
                                let payload = if which = 1 then [| 10uy; 11uy |] else [| 20uy; 21uy |]
                                report progress
                                bothRunning.Signal() |> ignore
                                let entered = releaseBoth.Wait(TimeSpan.FromSeconds 5.0)

                                if not entered then
                                    return Error(CallError.Rejected(Category.System, "jobs did not overlap"))
                                else
                                    return Ok payload
                            }
                }

                let mutable handleSeq = 0

                let mint () =
                    let n = Interlocked.Increment(&handleSeq)
                    $"concurrent-job-{n}"

                let host =
                    ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader
                    |> ServerHost.withScheduleJob (fun beginWork ->
                        ThreadPool.QueueUserWorkItem(fun _ -> beginWork ()) |> ignore)

                let jobs = JobMemory.store<Principal> mint
                let table = tableOf impl

                use rig =
                    startRig (fun app -> RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                let client = rig.ClientFor "clerk"
                let exportCall = Inventory.Calls.export ()

                let! startA = Client.startJob client None exportCall
                let! startB = Client.startJob client None exportCall

                match startA, startB with
                | Ok jobA, Ok jobB ->
                    expect "distinct handles" (jobA.Handle <> jobB.Handle)
                    let overlapped = bothRunning.Wait(TimeSpan.FromSeconds 3.0)
                    expect "both jobs ran concurrently" overlapped
                    releaseBoth.Set()

                    let statesA = ResizeArray<Job<byte[]>>()
                    let statesB = ResizeArray<Job<byte[]>>()

                    let! outcomes =
                        Async.Parallel [
                            Client.watch client exportCall.Method exportCall.Read jobA.Handle (StreamStop()) statesA.Add
                            Client.watch client exportCall.Method exportCall.Read jobB.Handle (StreamStop()) statesB.Add
                        ]

                    equal expect "both watches succeeded" [| Ok(); Ok() |] outcomes
                    expect "watch A only saw handle A" (statesA |> Seq.forall (fun j -> j.Handle = jobA.Handle))
                    expect "watch B only saw handle B" (statesB |> Seq.forall (fun j -> j.Handle = jobB.Handle))

                    let results =
                        set [ statesA.[statesA.Count - 1].State; statesB.[statesB.Count - 1].State ]

                    equal
                        expect
                        "distinct terminal job payloads"
                        (set [ JobState.Succeeded [| 10uy; 11uy |]; JobState.Succeeded [| 20uy; 21uy |] ])
                        results
                | other -> expect $"both jobs should start, got %A{other}" false
            }
        )

    case "ServerHost 0.4.0 replay/Complete, OnFault, BodyLimit, traceparent, PathBase, and mapAsync work end to end"
    <| fun expect ->
        runAsync (
            async {
                let recorded = ConcurrentDictionary<string * string, RecordedReply>()
                let seenTraces = ConcurrentQueue<string * string option>()
                let faults = ConcurrentQueue<string * string * string option * string>()
                let mutable getExecutions = 0
                let baseImpl = defaultImplementation ()

                let impl = {
                    baseImpl with
                        get =
                            fun _ args -> async {
                                if args.Sku = "BOOM" then
                                    return failwith "secret database connection string"
                                else
                                    Interlocked.Increment(&getExecutions) |> ignore
                                    return Ok stockLine
                            }
                }

                let admit (principal: Principal) (admission: Admission) = async {
                    seenTraces.Enqueue("admit", admission.Traceparent)

                    match admission.Kind with
                    | AdmissionKind.Call { Key = Some key } ->
                        match recorded.TryGetValue((principal.Name, key)) with
                        | true, reply -> return AdmissionResult.Replay reply
                        | false, _ -> return! admitByHeader principal admission
                    | _ -> return! admitByHeader principal admission
                }

                let complete (principal: Principal) (admission: Admission) (outcome: CallOutcome) = async {
                    seenTraces.Enqueue("complete", admission.Traceparent)

                    match admission.Kind, outcome with
                    | AdmissionKind.Call { Key = Some key }, CallOutcome.Replied reply ->
                        recorded.[(principal.Name, key)] <- reply
                    | _ -> ()
                }

                let onFault (methodName: string) (principal: Principal) (traceparent: string option) (ex: exn) =
                    faults.Enqueue(methodName, principal.Name, traceparent, ex.Message)

                let host =
                    ServerHost.defaults (BodyLimit.Bytes 80) admit
                    |> ServerHost.withComplete complete
                    |> ServerHost.withOnFault onFault

                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let table = tableOf impl

                let identify (ctx: HttpContext) : Async<Result<Principal, CallError>> = async {
                    match ctx.Request.Headers.TryGetValue "X-Caller" with
                    | true, vs when vs.Count > 0 && vs.[0] = "blocked" ->
                        return Error(CallError.Rejected(Category.Auth, "caller blocked at edge"))
                    | _ -> return Ok(principalFromHeader ctx)
                }

                use rig =
                    startRig (fun app ->
                        app.UsePathBase(PathString "/edge") |> ignore
                        RpcAdapter.mapAsync "/rpc" host jobs table identify app |> ignore)

                let trace = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"

                let baseClient = {
                    Client.create "http://localhost/edge/rpc" (httpClientTransport rig.Http) with
                        Headers = [ "X-Caller", "clerk"; "Fuaran-Rpc-Idempotency-Key", "idem-key-1" ]
                }

                let tracedClient =
                    match Client.withTraceparent trace baseClient with
                    | Ok c -> c
                    | Error e -> failwith e

                // 1. Keyed call runs once and replays on the second send; traceparent reaches Admit and Complete.
                let! first = Client.send tracedClient (Inventory.Calls.get { Sku = "A-1" })
                let! second = Client.send tracedClient (Inventory.Calls.get { Sku = "A-1" })
                equal expect "first keyed send" (Ok stockLine) first
                equal expect "replayed keyed send" (Ok stockLine) second
                equal expect "handler ran once across replay" 1 (Volatile.Read(&getExecutions))

                expect
                    "traceparent propagated to admit and complete"
                    (seenTraces |> Seq.forall (fun (_, tp) -> tp = Some trace))

                // 2. Throwing handler reports once to OnFault with traceparent and never leaks exception text.
                let unkeyedTraced =
                    match
                        Client.withTraceparent trace {
                            Client.create "http://localhost/edge/rpc" (httpClientTransport rig.Http) with
                                Headers = [ "X-Caller", "clerk" ]
                        }
                    with
                    | Ok c -> c
                    | Error e -> failwith e

                let! boomOutcome = Client.send unkeyedTraced (Inventory.Calls.get { Sku = "BOOM" })

                equal
                    expect
                    "faulting handler wire reply hides exception text"
                    (Error(CallError.Rejected(Category.System, "the host failed")))
                    boomOutcome

                equal
                    expect
                    "OnFault recorded method, principal, traceparent, and exception"
                    [ "Inventory.get", "clerk", Some trace, "secret database connection string" ]
                    (List.ofSeq faults)

                // 3. Body exceeding BodyLimit.Bytes 80 answers HTTP 413 LimitExceeded.
                use bigReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/edge/rpc/Inventory/put")

                bigReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore

                bigReq.Content <-
                    new StringContent(
                        """{"line":{"bins":["A1","B2"],"label":"0123456789012345678901234567890123456789","onHand":3,"sku":"A-1","status":"Available","unitPrice":"12.5"}}""",
                        Encoding.UTF8,
                        "application/json"
                    )

                use! bigResp = rig.Http.SendAsync bigReq |> Async.AwaitTask
                equal expect "oversized body status" 413 (int bigResp.StatusCode)
                let! bigText = bigResp.Content.ReadAsStringAsync() |> Async.AwaitTask

                match Envelope.read bigText with
                | Ok(CallError.Decode(DecodeSubject.Arguments, [ d ])) ->
                    equal expect "oversized decode code" Fuaran.Core.DecodeCode.LimitExceeded d.Code
                | other -> expect $"expected LimitExceeded envelope, got %A{other}" false

                // 4. Pre-route refusal from mapAsync identify answers 403 JSON envelope even on an unknown route.
                let blockedClient = {
                    Client.create "http://localhost/edge/rpc" (httpClientTransport rig.Http) with
                        Headers = [ "X-Caller", "blocked" ]
                }

                let! blockedOutcome = Client.send blockedClient (Inventory.Calls.count ())

                equal
                    expect
                    "pre-route mapAsync refusal"
                    (Error(CallError.Rejected(Category.Auth, "caller blocked at edge")))
                    blockedOutcome
            }
        )

    case
        "mapBinary, root prefix mounting, segment-boundary tryRoute, direct serve helpers, and throwing principalOf containment hold"
    <| fun expect ->
        runAsync (
            async {
                let impl = defaultImplementation ()
                let host = ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader
                let callTable = callOnlyTableOf impl
                let fullTable = tableOf impl
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")

                let throwingOrHeader (ctx: HttpContext) : Principal =
                    match ctx.Request.Headers.TryGetValue "X-Caller" with
                    | true, vs when vs.Count > 0 && vs.[0] = "throw" -> failwith "sensitive token parse failure"
                    | _ -> principalFromHeader ctx

                use rig =
                    startRig (fun app ->
                        RpcAdapter.mapBinary "/bin" host callTable throwingOrHeader app |> ignore
                        RpcAdapter.map "/" host jobs fullTable throwingOrHeader app |> ignore)

                // 1. mapBinary serves CBOR unary calls and answers 404 unknownMethod on $batch.
                let binClient = {
                    Client.create "http://localhost/bin" (httpClientTransport rig.Http) with
                        Headers = [ "X-Caller", "clerk" ]
                }

                let! binGot = Client.sendBinary binClient (Inventory.Calls.get { Sku = "A-1" })
                equal expect "mapBinary CBOR get" (Ok stockLine) binGot

                use batchOnBin =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/bin/$batch")

                batchOnBin.Content <- new StringContent("""{"calls":[]}""", Encoding.UTF8, "application/json")
                use! batchOnBinResp = rig.Http.SendAsync batchOnBin |> Async.AwaitTask
                equal expect "mapBinary $batch status" 404 (int batchOnBinResp.StatusCode)

                // 2. Root prefix "/" serves calls directly at /<Contract>/<method>.
                let rootClient = {
                    Client.create "http://localhost" (httpClientTransport rig.Http) with
                        Headers = [ "X-Caller", "clerk" ]
                }

                let! rootCount = Client.send rootClient (Inventory.Calls.count ())
                equal expect "root-mounted count" (Ok 7) rootCount

                // 3. Throwing principalOf answers 500 canonical hostFailed envelope without leaking exception text.
                let throwClient = {
                    Client.create "http://localhost/bin" (httpClientTransport rig.Http) with
                        Headers = [ "X-Caller", "throw" ]
                }

                let! thrownOutcome = Client.send throwClient (Inventory.Calls.count ())

                equal
                    expect
                    "throwing principalOf contained"
                    (Error(CallError.Rejected(Category.System, "the host failed")))
                    thrownOutcome

                // 4. Segment-boundary tryRoute and direct readRequest / serve / writeReply on DefaultHttpContext.
                let boundaryCtx = DefaultHttpContext()
                boundaryCtx.Request.Path <- PathString "/rpcextra/Inventory/count"
                equal expect "prefix boundary mismatch" None (RpcAdapter.tryRoute "/rpc" boundaryCtx)

                let directCtx = DefaultHttpContext()
                directCtx.Request.Method <- "POST"
                directCtx.Request.Path <- PathString "/rpc/Inventory/count"

                directCtx.Request.Headers.["Content-Type"] <-
                    Microsoft.Extensions.Primitives.StringValues "application/json"

                directCtx.Request.Headers.["Fuaran-Rpc-Schema"] <- Microsoft.Extensions.Primitives.StringValues "2"
                directCtx.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes "{}")
                use replyBuffer = new MemoryStream()
                directCtx.Response.Body <- replyBuffer

                equal expect "direct tryRoute" (Some "Inventory/count") (RpcAdapter.tryRoute "/rpc" directCtx)
                do! RpcAdapter.serve host jobs fullTable clerk "Inventory/count" directCtx
                equal expect "direct serve status" 200 directCtx.Response.StatusCode
                equal expect "direct serve body" "7" (Encoding.UTF8.GetString(replyBuffer.ToArray()))
            }
        )

    case
        "RpcAdapter.map and writeBinaryAnswer serve NoEquality per-request principals across JSON, CBOR, jobs and cross-request watches via SameOwner"
    <| fun expect ->
        runAsync (
            async {
                let impl = defaultImplementation ()
                let table = tableOf impl

                let jobs =
                    JobMemory.store<NoEqRequestPrincipal> (fun () -> Guid.NewGuid().ToString "N")

                let sameUser (owner: NoEqRequestPrincipal) (caller: NoEqRequestPrincipal) =
                    owner.Authenticated && caller.Authenticated && owner.UserId = caller.UserId

                let admitNoEq (p: NoEqRequestPrincipal) (a: Admission) = async {
                    let missing =
                        a.Method.Method.Authority
                        |> List.filter (fun auth -> not (List.contains auth p.Holds))

                    return
                        if List.isEmpty missing then
                            AdmissionResult.Run p.UserId
                        else
                            AdmissionResult.Refuse(CallError.Rejected(Category.Auth, "missing authority"))
                }

                let host =
                    ServerHost.defaultsWithSameOwner (BodyLimit.Bytes 4096) sameUser admitNoEq

                let principalFromCtx (ctx: HttpContext) =
                    match ctx.Request.Headers.TryGetValue "X-Caller" with
                    | true, values when values.Count > 0 ->
                        match values.[0] with
                        | null -> NoEqRequestPrincipal(false, "", clerk.Holds)
                        | u when not (String.IsNullOrWhiteSpace u) -> NoEqRequestPrincipal(true, u, clerk.Holds)
                        | _ -> NoEqRequestPrincipal(false, "", clerk.Holds)
                    | _ -> NoEqRequestPrincipal(false, "", clerk.Holds)

                use rig =
                    startRig (fun app -> RpcAdapter.map "/rpc" host jobs table principalFromCtx app |> ignore)

                let aliceClient = rig.ClientFor "alice"
                let bobClient = rig.ClientFor "bob"

                let! binGot = Client.sendBinary aliceClient (Inventory.Calls.get { Sku = "A-1" })
                equal expect "CBOR get with NoEquality principal" (Ok stockLine) binGot

                let exportCall = Inventory.Calls.export ()
                let! started = Client.startJob aliceClient None exportCall

                match started with
                | Error e -> expect $"startJob failed: %A{e}" false
                | Ok job ->
                    let watched = ResizeArray<Job<byte[]>>()

                    let! aliceWatch =
                        Client.watch aliceClient exportCall.Method exportCall.Read job.Handle (StreamStop()) watched.Add

                    equal expect "alice cross-request watch succeeded" (Ok()) aliceWatch

                    equal
                        expect
                        "alice watch terminal result"
                        (Some(JobState.Succeeded [| 1uy; 2uy; 3uy |]))
                        (watched |> Seq.tryLast |> Option.map _.State)

                    let! bobWatch =
                        Client.watch bobClient exportCall.Method exportCall.Read job.Handle (StreamStop()) ignore

                    match bobWatch with
                    | Error(CallError.Rejected(Category.NotFound, _)) -> ()
                    | other -> expect $"expected NotFound for bob watch, got %A{other}" false
            }
        )
]

let packageCases: Case list = [
    case
        "Fuaran.RPC.AspNetCore depends on FSharp.Core, Fuaran.RPC, and Fuaran.RPC.Server, declares Microsoft.AspNetCore.App, and ships no fable/ sources"
    <| fun expect ->
        let id = "Fuaran.RPC.AspNetCore"
        let nupkg = ensurePacked id
        let nuspec = Packed.document nupkg $"{id}.nuspec"

        equal
            expect
            "package dependencies"
            (set [ "FSharp.Core"; "Fuaran.RPC"; "Fuaran.RPC.Server" ])
            (Packed.dependencyIds nuspec)

        for sibling in [ "Fuaran.RPC"; "Fuaran.RPC.Server" ] do
            let versions =
                Packed.elements "dependency" nuspec
                |> List.filter (fun d -> Packed.attribute "id" d = sibling)
                |> List.map (Packed.attribute "version")

            equal expect $"pinned version of {sibling}" [ Packed.version () ] versions

        let frameworks =
            Packed.elements "frameworkReference" nuspec
            |> List.map (Packed.attribute "name")
            |> List.distinct

        equal expect "framework references" [ "Microsoft.AspNetCore.App" ] frameworks

        let entries = Packed.entries nupkg
        let backslashes = entries |> List.filter (fun e -> e.Contains '\\')
        equal expect "zip entries with backslashes" [] backslashes

        let fableEntries =
            entries
            |> List.filter (fun e -> e.StartsWith("fable/", StringComparison.OrdinalIgnoreCase))

        equal expect "fable/ entries in .NET-only package" [] fableEntries

    case "Fuaran.RPC.Server continues to reference zero web frameworks"
    <| fun expect ->
        let serverId = "Fuaran.RPC.Server"

        let projectPath =
            Path.Combine(Packed.root.Value, "src", serverId, $"{serverId}.fsproj")

        let projectXml = XDocument.Load projectPath

        let frameworkRefs =
            projectXml.Descendants(XName.Get "FrameworkReference")
            |> Seq.map (Packed.attribute "Include")
            |> List.ofSeq

        equal expect "Fuaran.RPC.Server.fsproj FrameworkReferences" [] frameworkRefs

        let serverNupkg = ensurePacked serverId
        let serverNuspec = Packed.document serverNupkg $"{serverId}.nuspec"

        equal
            expect
            "Fuaran.RPC.Server dependencies"
            (set [ "FSharp.Core"; "Fuaran.RPC" ])
            (Packed.dependencyIds serverNuspec)

        equal
            expect
            "Fuaran.RPC.Server nuspec frameworkReferences"
            []
            (Packed.elements "frameworkReference" serverNuspec)
]
