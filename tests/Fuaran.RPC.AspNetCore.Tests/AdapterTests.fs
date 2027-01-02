// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// In-memory ASP.NET Core TestServer and package suite for `Fuaran.RPC.AspNetCore`.
module Fuaran.RPC.AspNetCore.Tests.AdapterTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.IO.Pipelines
open System.Net
open System.Net.Http
open System.Security.Claims
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Fuaran.Core
open Fuaran.RPC
open Fuaran.RPC.AspNetCore
open Fuaran.RPC.Tests
open Fuaran.RPC.Tests.Check
open Fuaran.Transport
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Hosting.Server.Features
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.HttpOverrides
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Primitives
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

type private LogRecord = {
    Category: string
    Level: LogLevel
    Message: string
    Exception: exn option
}

type private RecordingLoggerProvider(records: ConcurrentQueue<LogRecord>) =
    interface ILoggerProvider with
        member _.CreateLogger(categoryName: string) =
            { new ILogger with
                member _.BeginScope<'TState when 'TState: not null>(_state: 'TState) =
                    { new IDisposable with
                        member _.Dispose() = ()
                    }

                member _.IsEnabled(_logLevel: LogLevel) = true

                member _.Log<'TState>
                    (
                        logLevel: LogLevel,
                        _eventId: EventId,
                        state: 'TState,
                        ex: exn | null,
                        formatter: Func<'TState, exn | null, string>
                    ) =
                    let msg =
                        if isNull (box formatter) then
                            string state
                        else
                            formatter.Invoke(state, ex)

                    records.Enqueue {
                        Category = categoryName
                        Level = logLevel
                        Message = msg
                        Exception = Option.ofObj ex
                    }
            }

        member _.Dispose() = ()

let private startRigWithLogging (records: ConcurrentQueue<LogRecord>) (configure: WebApplication -> unit) : TestRig =
    let builder = WebApplication.CreateBuilder()
    builder.WebHost.UseTestServer() |> ignore
    builder.Logging.ClearProviders() |> ignore
    builder.Logging.AddProvider(new RecordingLoggerProvider(records)) |> ignore
    builder.Logging.SetMinimumLevel(LogLevel.Trace) |> ignore
    let app = builder.Build()
    configure app
    app.StartAsync().GetAwaiter().GetResult()
    let http = app.GetTestClient()
    new TestRig(app, http)

/// Live Kestrel HTTP/1.1 loopback host on an ephemeral `127.0.0.1:0` port.
type private KestrelRig(app: WebApplication, http: HttpClient, baseUrl: string) =
    member _.App = app
    member _.Http = http
    member _.BaseUrl = baseUrl

    member _.ClientFor(caller: string, ?prefix: string) : Client =
        let root =
            match prefix with
            | Some p when p <> "" -> baseUrl.TrimEnd '/' + "/" + p.Trim '/'
            | _ -> baseUrl.TrimEnd '/'

        {
            Client.create root (httpClientTransport http) with
                Headers = [ "X-Caller", caller ]
        }

    interface IDisposable with
        member _.Dispose() =
            http.Dispose()

            try
                app.StopAsync().GetAwaiter().GetResult()
            with _ ->
                ()

            app.DisposeAsync().AsTask().GetAwaiter().GetResult()

let private startKestrelRig
    (configureKestrel: KestrelServerOptions -> unit)
    (records: ConcurrentQueue<LogRecord> option)
    (configure: WebApplication -> unit)
    : KestrelRig =
    let builder = WebApplication.CreateBuilder()

    builder.WebHost.ConfigureKestrel(fun opts ->
        opts.Listen(IPAddress.Loopback, 0, fun listen -> listen.Protocols <- HttpProtocols.Http1)

        configureKestrel opts)
    |> ignore

    builder.Logging.ClearProviders() |> ignore

    match records with
    | Some q ->
        builder.Logging.AddProvider(new RecordingLoggerProvider(q)) |> ignore
        builder.Logging.SetMinimumLevel(LogLevel.Trace) |> ignore
    | None -> ()

    let app = builder.Build()
    configure app
    app.StartAsync().GetAwaiter().GetResult()

    let server = app.Services.GetRequiredService<IServer>()
    let addresses = server.Features.Get<IServerAddressesFeature>()

    let baseUrl =
        match addresses with
        | null -> failwith "Kestrel exposed no IServerAddressesFeature"
        | feat ->
            feat.Addresses
            |> Seq.tryHead
            |> Option.defaultWith (fun () -> failwith "Kestrel bound no addresses")

    let handler = new SocketsHttpHandler(UseProxy = false)
    let http = new HttpClient(handler)
    http.DefaultRequestVersion <- HttpVersion.Version11
    http.DefaultVersionPolicy <- HttpVersionPolicy.RequestVersionExact
    new KestrelRig(app, http, baseUrl)

/// Stream wrapper counting bytes read, to verify pre-body checks and `ContentLength` fast-fail read zero bytes.
type private CountingStream(inner: Stream) =
    inherit Stream()
    let mutable bytesRead = 0L
    member _.BytesRead = Volatile.Read(&bytesRead)
    override _.CanRead = inner.CanRead
    override _.CanSeek = inner.CanSeek
    override _.CanWrite = false
    override _.Length = inner.Length

    override _.Position
        with get () = inner.Position
        and set value = inner.Position <- value

    override _.Flush() = inner.Flush()

    override _.Read(buffer, offset, count) =
        let n = inner.Read(buffer, offset, count)
        Interlocked.Add(&bytesRead, int64 n) |> ignore
        n

    override _.ReadAsync(buffer: Memory<byte>, ct: CancellationToken) =
        ValueTask<int>(
            task {
                let! n = inner.ReadAsync(buffer, ct)
                Interlocked.Add(&bytesRead, int64 n) |> ignore
                return n
            }
        )

    override _.Seek(offset, origin) = inner.Seek(offset, origin)
    override _.SetLength(value) = inner.SetLength(value)
    override _.Write(_, _, _) = raise (NotSupportedException())

/// Response body stream that fails with `IOException` on the second non-empty write while `RequestAborted` stays unset.
type private FailOnNthWriteStream(inner: Stream, failOnWrite: int) =
    inherit Stream()
    let mutable writes = 0
    override _.CanRead = false
    override _.CanSeek = false
    override _.CanWrite = true
    override _.Length = inner.Length

    override _.Position
        with get () = inner.Position
        and set value = inner.Position <- value

    override _.Flush() = inner.Flush()
    override _.FlushAsync(ct) = inner.FlushAsync(ct)
    override _.Read(_, _, _) = raise (NotSupportedException())
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength(_) = raise (NotSupportedException())

    override _.Write(buffer, offset, count) =
        if count > 0 && Interlocked.Increment(&writes) >= failOnWrite then
            raise (IOException("simulated mid-stream transport failure"))

        inner.Write(buffer, offset, count)

    override _.WriteAsync(buffer: ReadOnlyMemory<byte>, ct: CancellationToken) =
        if buffer.Length > 0 && Interlocked.Increment(&writes) >= failOnWrite then
            ValueTask.FromException(IOException("simulated mid-stream transport failure"))
        else
            inner.WriteAsync(buffer, ct)

type private FailingBodyFeature(inner: IHttpResponseBodyFeature, failingStream: Stream) =
    let mutable started = false
    member _.HasStarted = started

    interface IHttpResponseBodyFeature with
        member _.Stream = failingStream
        member _.Writer = PipeWriter.Create(failingStream)
        member _.DisableBuffering() = inner.DisableBuffering()

        member _.StartAsync(ct) =
            started <- true
            inner.StartAsync(ct)

        member _.SendFileAsync(path, offset, count, ct) =
            inner.SendFileAsync(path, offset, count, ct)

        member _.CompleteAsync() = inner.CompleteAsync()

type private ChunkedBytesContent(payload: byte[], mediaType: string) as this =
    inherit HttpContent()

    do this.Headers.ContentType <- Headers.MediaTypeHeaderValue(mediaType)

    override _.SerializeToStreamAsync(stream: Stream, _context: TransportContext | null) = task {
        let chunkSize = 1024
        let mutable offset = 0

        while offset < payload.Length do
            let count = min chunkSize (payload.Length - offset)
            do! stream.WriteAsync(payload, offset, count)
            do! stream.FlushAsync()
            offset <- offset + count
    }

    override _.TryComputeLength(length: byref<int64>) =
        length <- 0L
        false

let private billingContractText =
    """{"contracts":[{"methods":[{"arguments":[],"authority":["billing.read"],"effect":{"determinism":"deterministic","host":"readsHost"},"id":"ping","result":{"$type":"str"},"serves":[1]}],"name":"Billing"}],"defaults":[],"enums":[],"harden":{"gatedKind":"","placeholderField":"","placeholderKind":"","textLiteralCase":"","textLiteralField":"","transparentUnions":[],"valueLiteralCase":"","valueLiteralField":""},"kinds":[],"nodeFields":[],"records":[],"unions":[],"version":1}"""

let private billingPingBinding: MethodBinding<unit, string> =
    let doc =
        match ContractDocument.read billingContractText with
        | Ok d -> d
        | Error err -> failwithf "billing test contract failed to read: %A" err

    let methodDesc =
        match ContractDocument.tryMethod doc "Billing" "ping" with
        | Some d -> d
        | None -> failwith "Billing.ping missing"

    {
        Method = methodDesc
        EncodeArguments = fun () -> JObj []
        DecodeArguments = fun _ -> Ok()
        Result =
            ResultBinding.Value(
                (fun s -> JStr s),
                (function
                | JStr s -> Ok s
                | _ -> Error(DecodeError.make DecodeCode.InvalidJson "a string" "non-string"))
            )
    }

let private billingTableOf (reply: string) : ServerTable<string> =
    let entry =
        DispatchEntry.ofBinding billingPingBinding (fun _ () -> async { return Ok reply })

    Server.register [ entry ] |> Result.defaultWith (failwithf "%A")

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
                let job1Running =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let job2Running =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let releaseBoth =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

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

                                if which = 1 then
                                    job1Running.TrySetResult() |> ignore
                                else
                                    job2Running.TrySetResult() |> ignore

                                let! winner =
                                    Task.WhenAny(releaseBoth.Task, Task.Delay(TimeSpan.FromSeconds 5.0))
                                    |> Async.AwaitTask

                                if Object.ReferenceEquals(winner, releaseBoth.Task) then
                                    return Ok payload
                                else
                                    return Error(CallError.Rejected(Category.System, "jobs did not overlap"))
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
                    let bothTask = Task.WhenAll(job1Running.Task, job2Running.Task)

                    let! winner = Task.WhenAny(bothTask, Task.Delay(TimeSpan.FromSeconds 5.0)) |> Async.AwaitTask

                    let overlapped = Object.ReferenceEquals(winner, bothTask)
                    expect "both jobs ran concurrently" overlapped
                    releaseBoth.TrySetResult() |> ignore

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

                let identify (ctx: HttpContext) : Async<IdentifyResult<Principal>> = async {
                    match ctx.Request.Headers.TryGetValue "X-Caller" with
                    | true, vs when vs.Count > 0 && vs.[0] = "blocked" ->
                        return IdentifyResult.Refuse(CallError.Rejected(Category.Auth, "caller blocked at edge"))
                    | _ -> return IdentifyResult.Principal(principalFromHeader ctx)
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

    case "BodyLimit.Unbounded preserves Kestrel MaxRequestBodySize on live Kestrel loopback"
    <| fun expect ->
        runAsync (
            async {
                let impl = defaultImplementation ()
                let table = tableOf impl
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let host = ServerHost.defaults BodyLimit.Unbounded admitByHeader
                let observedLimit = ref (Nullable<int64>())

                use rig =
                    startKestrelRig (fun opts -> opts.Limits.MaxRequestBodySize <- Nullable 128L) None (fun app ->
                        app.Use(
                            Func<HttpContext, RequestDelegate, Task>(fun ctx next -> task {
                                do! next.Invoke ctx

                                match ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() with
                                | null -> ()
                                | feature -> observedLimit.Value <- feature.MaxRequestBodySize
                            })
                        )
                        |> ignore

                        RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                // Small request within Kestrel's 128-byte limit succeeds and leaves MaxRequestBodySize intact.
                let client = rig.ClientFor("clerk", "rpc")
                let! okCount = Client.send client (Inventory.Calls.count ())
                equal expect "small call under Unbounded" (Ok 7) okCount
                equal expect "Kestrel MaxRequestBodySize preserved" (Nullable 128L) observedLimit.Value

                // Oversized request exceeding Kestrel's 128-byte limit is rejected with 413 rather than buffered.
                use bigReq =
                    new HttpRequestMessage(HttpMethod.Post, rig.BaseUrl.TrimEnd '/' + "/rpc/Inventory/put")

                bigReq.Headers.TryAddWithoutValidation("X-Caller", "clerk") |> ignore
                bigReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore

                let largeLabel = String('x', 512)

                bigReq.Content <-
                    new StringContent(
                        $$$"""{"line":{"bins":["A1"],"label":"{{{largeLabel}}}","onHand":3,"sku":"A-1","status":"Available","unitPrice":"12.5"}}""",
                        Encoding.UTF8,
                        "application/json"
                    )

                use! bigResp = rig.Http.SendAsync bigReq |> Async.AwaitTask
                equal expect "Kestrel ceiling 413 under Unbounded" 413 (int bigResp.StatusCode)
                equal expect "Kestrel ceiling still intact after 413" (Nullable 128L) observedLimit.Value

                let! followUp = Client.send client (Inventory.Calls.count ())
                equal expect "subsequent call after Kestrel 413" (Ok 7) followUp
            }
        )

    case
        "BodyLimit.Bytes Int32.MaxValue, negative clamping, pre-body fast-fail, and ContentLength precheck read zero unnecessary bytes"
    <| fun expect ->
        runAsync (
            async {
                let impl = defaultImplementation ()
                let table = tableOf impl
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")

                // 1. Int32.MaxValue does not overflow limit + 1 and serves calls cleanly.
                let maxHost = ServerHost.defaults (BodyLimit.Bytes Int32.MaxValue) admitByHeader

                use maxRig =
                    startRig (fun app -> RpcAdapter.map "/rpc" maxHost jobs table principalFromHeader app |> ignore)

                let! maxCount = Client.send (maxRig.ClientFor "clerk") (Inventory.Calls.count ())
                equal expect "Int32.MaxValue limit count" (Ok 7) maxCount

                // 2. Negative BodyLimit.Bytes clamps to 0 without throwing and returns canonical 413 LimitExceeded.
                let negHost = ServerHost.defaults (BodyLimit.Bytes -5) admitByHeader

                use negRig =
                    startRig (fun app -> RpcAdapter.map "/rpc" negHost jobs table principalFromHeader app |> ignore)

                use negReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/count")

                negReq.Headers.TryAddWithoutValidation("X-Caller", "clerk") |> ignore
                negReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                negReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! negResp = negRig.Http.SendAsync negReq |> Async.AwaitTask
                equal expect "negative limit status" 413 (int negResp.StatusCode)
                let! negText = negResp.Content.ReadAsStringAsync() |> Async.AwaitTask

                match Envelope.read negText with
                | Ok(CallError.Decode(DecodeSubject.Arguments, [ d ])) ->
                    equal expect "negative limit decode code" DecodeCode.LimitExceeded d.Code
                    expect "negative limit reports clamped 0 bytes" (d.Expected.Contains "0 bytes")
                | other -> expect $"expected LimitExceeded for negative limit, got %A{other}" false

                // 3. Pre-body checks (404/405/415) and ContentLength > limit read zero bytes from Request.Body.
                let smallHost = ServerHost.defaults (BodyLimit.Bytes 16) admitByHeader

                let runDirect (method: string) (path: string) (contentType: string) (payload: string) = async {
                    let payloadBytes = Encoding.UTF8.GetBytes payload
                    use counting = new CountingStream(new MemoryStream(payloadBytes))
                    let ctx = DefaultHttpContext()
                    ctx.Request.Method <- method
                    ctx.Request.Path <- PathString path
                    ctx.Request.Protocol <- HttpProtocol.Http11
                    ctx.Request.ContentLength <- Nullable(int64 payloadBytes.Length)
                    ctx.Request.Headers.["Content-Type"] <- StringValues contentType
                    ctx.Request.Headers.["Fuaran-Rpc-Schema"] <- StringValues "2"
                    ctx.Request.Body <- counting
                    use replyBuf = new MemoryStream()
                    ctx.Response.Body <- replyBuf
                    let route = RpcAdapter.tryRoute "/rpc" ctx |> Option.defaultValue ""
                    do! RpcAdapter.serve smallHost jobs table clerk route ctx
                    return ctx.Response.StatusCode, counting.BytesRead, ctx.Response.Headers.Connection.ToString()
                }

                let largePayload = String('a', 512)
                let! st404, read404, _ = runDirect "POST" "/rpc/Inventory/unknown" "application/json" largePayload
                equal expect "unknown route 404" 404 st404
                equal expect "unknown route reads 0 bytes" 0L read404

                let! st405, read405, _ = runDirect "GET" "/rpc/Inventory/count" "application/json" largePayload
                equal expect "non-POST 405" 405 st405
                equal expect "non-POST reads 0 bytes" 0L read405

                let! st415, read415, _ = runDirect "POST" "/rpc/Inventory/count" "text/plain" largePayload
                equal expect "wrong media type 415" 415 st415
                equal expect "wrong media type reads 0 bytes" 0L read415

                let! st413, read413, conn413 = runDirect "POST" "/rpc/Inventory/count" "application/json" largePayload
                equal expect "ContentLength fast-fail 413" 413 st413
                equal expect "ContentLength fast-fail reads 0 bytes" 0L read413
                equal expect "413 sets Connection: close" "close" conn413
            }
        )

    case "live Kestrel HTTP/1.1 keep-alive 413 sets Connection: close and a subsequent valid call succeeds cleanly"
    <| fun expect ->
        runAsync (
            async {
                let impl = defaultImplementation ()
                let table = tableOf impl
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let host = ServerHost.defaults (BodyLimit.Bytes 64) admitByHeader

                use rig =
                    startKestrelRig ignore None (fun app ->
                        RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                let client = rig.ClientFor("clerk", "rpc")

                // Prime HTTP/1.1 keep-alive connection.
                let! firstOk = Client.send client (Inventory.Calls.count ())
                equal expect "initial HTTP/1.1 call" (Ok 7) firstOk

                // 1. Oversized Content-Length body (128 KB) triggers 413 + Connection: close.
                let hugeBody = "{\"line\":{\"label\":\"" + String('z', 128 * 1024) + "\"}}"

                use bigReq =
                    new HttpRequestMessage(HttpMethod.Post, rig.BaseUrl.TrimEnd '/' + "/rpc/Inventory/put")

                bigReq.Headers.TryAddWithoutValidation("X-Caller", "clerk") |> ignore
                bigReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                bigReq.Content <- new StringContent(hugeBody, Encoding.UTF8, "application/json")

                use! bigResp = rig.Http.SendAsync bigReq |> Async.AwaitTask
                equal expect "Content-Length 413 status" 413 (int bigResp.StatusCode)
                expect "Content-Length 413 Connection: close" (bigResp.Headers.ConnectionClose = Nullable true)
                let! bigText = bigResp.Content.ReadAsStringAsync() |> Async.AwaitTask

                match Envelope.read bigText with
                | Ok(CallError.Decode(DecodeSubject.Arguments, [ d ])) ->
                    equal expect "Content-Length 413 LimitExceeded" DecodeCode.LimitExceeded d.Code
                | other -> expect $"expected LimitExceeded, got %A{other}" false

                // Subsequent valid request over the same HttpClient succeeds without framing desynchronisation.
                let! afterCl = Client.send client (Inventory.Calls.count ())
                equal expect "valid call after Content-Length 413" (Ok 7) afterCl

                // 2. Chunked streaming body (no Content-Length) exceeding 64 bytes triggers 413 + Connection: close.
                let chunkedBytes = Encoding.UTF8.GetBytes(String('q', 32 * 1024))

                use chunkedContent = new ChunkedBytesContent(chunkedBytes, "application/json")

                use chunkReq =
                    new HttpRequestMessage(HttpMethod.Post, rig.BaseUrl.TrimEnd '/' + "/rpc/Inventory/put")

                chunkReq.Headers.TryAddWithoutValidation("X-Caller", "clerk") |> ignore
                chunkReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                chunkReq.Headers.TransferEncodingChunked <- Nullable true
                chunkReq.Content <- chunkedContent

                use! chunkResp = rig.Http.SendAsync chunkReq |> Async.AwaitTask
                equal expect "chunked 413 status" 413 (int chunkResp.StatusCode)
                expect "chunked 413 Connection: close" (chunkResp.Headers.ConnectionClose = Nullable true)
                let! chunkText = chunkResp.Content.ReadAsStringAsync() |> Async.AwaitTask

                match Envelope.read chunkText with
                | Ok(CallError.Decode(DecodeSubject.Arguments, [ d ])) ->
                    equal expect "chunked 413 LimitExceeded" DecodeCode.LimitExceeded d.Code
                | other -> expect $"expected chunked LimitExceeded, got %A{other}" false

                // Follow-up valid call succeeds cleanly.
                let! afterChunked = Client.send client (Inventory.Calls.count ())
                equal expect "valid call after chunked 413" (Ok 7) afterChunked
            }
        )

    case "rawRequestPath strips ? and # before slash inspection and tryRoute handles X-Forwarded-Prefix PathBase"
    <| fun expect ->
        runAsync (
            async {
                // 1. Absolute-form targets with ?next=https://a/b and #frag/x never misread query/fragment slashes.
                let absRootCtx = DefaultHttpContext()

                match absRootCtx.Features.Get<IHttpRequestFeature>() with
                | null -> ()
                | feat -> feat.RawTarget <- "https://example.com?next=https://a/b"

                equal expect "absolute-form root with ?next=https://a/b" (Some "") (RpcAdapter.tryRoute "/" absRootCtx)

                let absFragCtx = DefaultHttpContext()

                match absFragCtx.Features.Get<IHttpRequestFeature>() with
                | null -> ()
                | feat -> feat.RawTarget <- "http://example.com#section/path"

                equal expect "absolute-form root with #section/path" (Some "") (RpcAdapter.tryRoute "/" absFragCtx)

                let absRpcCtx = DefaultHttpContext()

                match absRpcCtx.Features.Get<IHttpRequestFeature>() with
                | null -> ()
                | feat -> feat.RawTarget <- "https://example.com/rpc/Inventory/count?next=https://a/b#frag/c"

                equal
                    expect
                    "absolute-form rpc path with query URL and fragment"
                    (Some "Inventory/count")
                    (RpcAdapter.tryRoute "/rpc" absRpcCtx)

                // 2. X-Forwarded-Prefix via UseForwardedHeaders on TestServer (proxy stripped /ext, sent /rpc/...).
                let impl = defaultImplementation ()
                let table = tableOf impl
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let host = ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader

                let forwardedOpts () =
                    let opts = ForwardedHeadersOptions()
                    opts.ForwardedHeaders <- ForwardedHeaders.XForwardedPrefix
                    opts.KnownIPNetworks.Clear()
                    opts.KnownProxies.Clear()
                    opts

                use fwdRig =
                    startRig (fun app ->
                        app.UseForwardedHeaders(forwardedOpts ()) |> ignore
                        RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                // Valid call with X-Forwarded-Prefix: /ext and ?next=https://a/b succeeds.
                use fwdReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/count?next=https://a/b")

                fwdReq.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/ext") |> ignore
                fwdReq.Headers.TryAddWithoutValidation("X-Caller", "clerk") |> ignore
                fwdReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                fwdReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! fwdResp = fwdRig.Http.SendAsync fwdReq |> Async.AwaitTask
                equal expect "X-Forwarded-Prefix + ?next=https://a/b status" 200 (int fwdResp.StatusCode)
                let! fwdBody = fwdResp.Content.ReadAsStringAsync() |> Async.AwaitTask
                equal expect "X-Forwarded-Prefix + ?next=https://a/b body" "7" fwdBody

                // Percent-encoded route segment with X-Forwarded-Prefix and ?next=https://a/b still refused 404.
                use encCtx =
                    let c = DefaultHttpContext()
                    c.Request.Method <- "POST"
                    c.Request.PathBase <- PathString "/ext"
                    c.Request.Path <- PathString "/rpc/Inventory/count"

                    match c.Features.Get<IHttpRequestFeature>() with
                    | null -> ()
                    | f -> f.RawTarget <- "/rpc/Inventory/%63ount?next=https://a/b"

                    equal
                        expect
                        "X-Forwarded-Prefix preserves percent-encoding"
                        (Some "Inventory/%63ount")
                        (RpcAdapter.tryRoute "/rpc" c)

                    new MemoryStream()

                ignore encCtx

                // 3. X-Forwarded-Prefix matching contract name (/Inventory) on root "/" mount still routes accurately.
                use rootFwdRig =
                    startRig (fun app ->
                        app.UseForwardedHeaders(forwardedOpts ()) |> ignore
                        RpcAdapter.map "/" host jobs table principalFromHeader app |> ignore)

                use collideReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/Inventory/count?next=https://a/b")

                collideReq.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/Inventory")
                |> ignore

                collideReq.Headers.TryAddWithoutValidation("X-Caller", "clerk") |> ignore
                collideReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                collideReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! collideResp = rootFwdRig.Http.SendAsync collideReq |> Async.AwaitTask
                equal expect "X-Forwarded-Prefix /Inventory on root mount" 200 (int collideResp.StatusCode)
                let! collideBody = collideResp.Content.ReadAsStringAsync() |> Async.AwaitTask
                equal expect "X-Forwarded-Prefix /Inventory body" "7" collideBody

                // 4. Combined X-Forwarded-Prefix: /ext + UsePathBase("/edge") on live Kestrel loopback.
                use kestrelFwdRig =
                    startKestrelRig ignore None (fun app ->
                        app.UseForwardedHeaders(forwardedOpts ()) |> ignore
                        app.UsePathBase(PathString "/edge") |> ignore
                        RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                use comboReq =
                    new HttpRequestMessage(
                        HttpMethod.Post,
                        kestrelFwdRig.BaseUrl.TrimEnd '/' + "/edge/rpc/Inventory/count?next=https://a/b"
                    )

                comboReq.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/ext") |> ignore
                comboReq.Headers.TryAddWithoutValidation("X-Caller", "clerk") |> ignore
                comboReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                comboReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! comboResp = kestrelFwdRig.Http.SendAsync comboReq |> Async.AwaitTask
                equal expect "combined X-Forwarded-Prefix + UsePathBase on Kestrel" 200 (int comboResp.StatusCode)
                let! comboBody = comboResp.Content.ReadAsStringAsync() |> Async.AwaitTask
                equal expect "combined body" "7" comboBody
            }
        )

    case
        "ClaimsPrincipal default SameOwner supports multi-request $watch by NameIdentifier/sub/Name and refuses cross-user and anonymous watches"
    <| fun expect ->
        runAsync (
            async {
                // Direct unit assertions on sameClaimsOwner.
                let anon1 = ClaimsPrincipal()
                let anon2 = ClaimsPrincipal()

                let unauthWithClaim =
                    ClaimsPrincipal(ClaimsIdentity([ Claim(ClaimTypes.NameIdentifier, "ghost") ]))

                expect "same anonymous instance never matches" (not (RpcAdapter.sameClaimsOwner anon1 anon1))
                expect "two anonymous instances never match" (not (RpcAdapter.sameClaimsOwner anon1 anon2))

                expect
                    "unauthenticated identity with claim never matches"
                    (not (RpcAdapter.sameClaimsOwner unauthWithClaim unauthWithClaim))

                let impl = defaultImplementation ()
                let table = tableOf impl
                let jobs = JobMemory.store<ClaimsPrincipal> (fun () -> Guid.NewGuid().ToString "N")

                let admitClaims (p: ClaimsPrincipal) (_a: Admission) = async {
                    let name =
                        RpcAdapter.claimsOwnerKey p |> Option.map snd |> Option.defaultValue "anonymous"

                    return AdmissionResult.Run name
                }

                // Deliberately use ServerHost.defaults (without calling withSameOwner) so RpcAdapter upgrades
                // reference-equality SameOwner to sameClaimsOwner automatically.
                let host = ServerHost.defaults (BodyLimit.Bytes 4096) admitClaims

                use rig =
                    startRig (fun app ->
                        app.Use(
                            Func<HttpContext, RequestDelegate, Task>(fun ctx next -> task {
                                let headerOf name =
                                    match ctx.Request.Headers.TryGetValue name with
                                    | true, vs when vs.Count > 0 -> Option.ofObj vs.[0]
                                    | _ -> None

                                let user =
                                    match headerOf "X-Auth-Mode" with
                                    | Some "nameid" ->
                                        let id = headerOf "X-User" |> Option.defaultValue ""
                                        let scheme = headerOf "X-Scheme" |> Option.defaultValue "Cookies"

                                        ClaimsPrincipal(
                                            ClaimsIdentity([ Claim(ClaimTypes.NameIdentifier, id) ], scheme)
                                        )
                                    | Some "sub" ->
                                        let id = headerOf "X-User" |> Option.defaultValue ""
                                        ClaimsPrincipal(ClaimsIdentity([ Claim("sub", id) ], "Bearer"))
                                    | Some "name" ->
                                        let id = headerOf "X-User" |> Option.defaultValue ""
                                        ClaimsPrincipal(ClaimsIdentity([ Claim(ClaimTypes.Name, id) ], "Windows"))
                                    | _ -> ClaimsPrincipal()

                                ctx.User <- user
                                do! next.Invoke ctx
                            })
                        )
                        |> ignore

                        RpcAdapter.map "/rpc" host jobs table (fun ctx -> ctx.User) app |> ignore)

                let clientWith headers = {
                    Client.create "http://localhost/rpc" (httpClientTransport rig.Http) with
                        Headers = headers
                }

                let exportCall = Inventory.Calls.export ()

                // 1. Authenticated NameIdentifier across fresh per-request ClaimsPrincipals succeeds.
                let aliceClient =
                    clientWith [ "X-Auth-Mode", "nameid"; "X-User", "alice"; "X-Scheme", "Cookies" ]

                let bobClient =
                    clientWith [ "X-Auth-Mode", "nameid"; "X-User", "bob"; "X-Scheme", "Cookies" ]

                let aliceOtherScheme =
                    clientWith [ "X-Auth-Mode", "nameid"; "X-User", "alice"; "X-Scheme", "ApiKey" ]

                let! aliceJob = Client.startJob aliceClient None exportCall

                match aliceJob with
                | Error e -> expect $"alice startJob failed: %A{e}" false
                | Ok job ->
                    let frames = ResizeArray<Job<byte[]>>()

                    let! aliceWatch =
                        Client.watch aliceClient exportCall.Method exportCall.Read job.Handle (StreamStop()) frames.Add

                    equal expect "alice NameIdentifier cross-request watch" (Ok()) aliceWatch

                    equal
                        expect
                        "alice watch terminal state"
                        (Some(JobState.Succeeded [| 1uy; 2uy; 3uy |]))
                        (frames |> Seq.tryLast |> Option.map _.State)

                    let! bobWatch =
                        Client.watch bobClient exportCall.Method exportCall.Read job.Handle (StreamStop()) ignore

                    match bobWatch with
                    | Error(CallError.Rejected(Category.NotFound, _)) -> ()
                    | other -> expect $"expected NotFound for bob watch, got %A{other}" false

                    let! otherSchemeWatch =
                        Client.watch aliceOtherScheme exportCall.Method exportCall.Read job.Handle (StreamStop()) ignore

                    match otherSchemeWatch with
                    | Error(CallError.Rejected(Category.NotFound, _)) -> ()
                    | other -> expect $"expected NotFound for mismatched AuthenticationType, got %A{other}" false

                // 2. "sub" claim fallback across requests succeeds.
                let subClient = clientWith [ "X-Auth-Mode", "sub"; "X-User", "oidc-42" ]
                let! subJob = Client.startJob subClient None exportCall

                match subJob with
                | Error e -> expect $"sub startJob failed: %A{e}" false
                | Ok job ->
                    let! subWatch =
                        Client.watch subClient exportCall.Method exportCall.Read job.Handle (StreamStop()) ignore

                    equal expect "sub claim cross-request watch" (Ok()) subWatch

                // 3. Name claim fallback across requests succeeds.
                let nameClient = clientWith [ "X-Auth-Mode", "name"; "X-User", "carol" ]
                let! nameJob = Client.startJob nameClient None exportCall

                match nameJob with
                | Error e -> expect $"name startJob failed: %A{e}" false
                | Ok job ->
                    let! nameWatch =
                        Client.watch nameClient exportCall.Method exportCall.Read job.Handle (StreamStop()) ignore

                    equal expect "Name claim cross-request watch" (Ok()) nameWatch

                // 4. Unauthenticated / anonymous callers NEVER match as SameOwner on $watch (returns 404).
                let anonClient = clientWith [ "X-Auth-Mode", "anon" ]
                let! anonJob = Client.startJob anonClient None exportCall

                match anonJob with
                | Error e -> expect $"anon startJob failed: %A{e}" false
                | Ok job ->
                    let! anonWatch =
                        Client.watch anonClient exportCall.Method exportCall.Read job.Handle (StreamStop()) ignore

                    match anonWatch with
                    | Error(CallError.Rejected(Category.NotFound, _)) -> ()
                    | other -> expect $"expected NotFound for anonymous watch, got %A{other}" false

                // 5. Custom ServerHost.withSameOwner on ClaimsPrincipal is preserved untouched.
                let mutable customSameCalls = 0

                let customHost =
                    ServerHost.defaults (BodyLimit.Bytes 4096) admitClaims
                    |> ServerHost.withSameOwner (fun owner caller ->
                        Interlocked.Increment(&customSameCalls) |> ignore

                        match owner.FindFirst "tenant", caller.FindFirst "tenant" with
                        | null, _
                        | _, null -> false
                        | a, b -> a.Value = b.Value)

                let customJobs =
                    JobMemory.store<ClaimsPrincipal> (fun () -> Guid.NewGuid().ToString "N")

                use customRig =
                    startRig (fun app ->
                        app.Use(
                            Func<HttpContext, RequestDelegate, Task>(fun ctx next -> task {
                                let tenant =
                                    match ctx.Request.Headers.TryGetValue "X-Tenant" with
                                    | true, vs when vs.Count > 0 -> Option.ofObj vs.[0] |> Option.defaultValue ""
                                    | _ -> ""

                                let id =
                                    match ctx.Request.Headers.TryGetValue "X-User" with
                                    | true, vs when vs.Count > 0 -> Option.ofObj vs.[0] |> Option.defaultValue ""
                                    | _ -> ""

                                ctx.User <-
                                    ClaimsPrincipal(
                                        ClaimsIdentity(
                                            [ Claim(ClaimTypes.NameIdentifier, id); Claim("tenant", tenant) ],
                                            "Cookies"
                                        )
                                    )

                                do! next.Invoke ctx
                            })
                        )
                        |> ignore

                        RpcAdapter.map "/rpc" customHost customJobs table (fun ctx -> ctx.User) app
                        |> ignore)

                let tenantAUser1 = {
                    Client.create "http://localhost/rpc" (httpClientTransport customRig.Http) with
                        Headers = [ "X-Tenant", "t1"; "X-User", "u1" ]
                }

                let tenantAUser2 = {
                    Client.create "http://localhost/rpc" (httpClientTransport customRig.Http) with
                        Headers = [ "X-Tenant", "t1"; "X-User", "u2" ]
                }

                let! customJob = Client.startJob tenantAUser1 None exportCall

                match customJob with
                | Error e -> expect $"custom SameOwner startJob failed: %A{e}" false
                | Ok job ->
                    let! customWatch =
                        Client.watch tenantAUser2 exportCall.Method exportCall.Read job.Handle (StreamStop()) ignore

                    equal expect "custom tenant SameOwner preserved" (Ok()) customWatch
                    expect "custom SameOwner was invoked" (Volatile.Read(&customSameCalls) > 0)
            }
        )

    case "mapAsync supports typed 401 + WWW-Authenticate challenges and logs unhandled identify exceptions"
    <| fun expect ->
        runAsync (
            async {
                let impl = defaultImplementation ()
                let table = tableOf impl
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let host = ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader
                let logs = ConcurrentQueue<LogRecord>()

                let identify (ctx: HttpContext) : Async<IdentifyResult<Principal>> = async {
                    match ctx.Request.Headers.TryGetValue "X-Caller" with
                    | true, vs when vs.Count > 0 && vs.[0] = "unauth-challenge" ->
                        return
                            IdentifyResult.Unauthenticated(
                                "bearer token required",
                                Some "Bearer realm=\"inventory\", error=\"invalid_token\""
                            )
                    | true, vs when vs.Count > 0 && vs.[0] = "unauth-plain" ->
                        return IdentifyResult.Unauthenticated("credentials missing", None)
                    | true, vs when vs.Count > 0 && vs.[0] = "forbidden" ->
                        return IdentifyResult.Refuse(CallError.Rejected(Category.Auth, "account suspended"))
                    | true, vs when vs.Count > 0 && vs.[0] = "bad-decode-reply" ->
                        return
                            IdentifyResult.Refuse(
                                CallError.Decode(
                                    DecodeSubject.Reply,
                                    [ DecodeError.make DecodeCode.InvalidJson "a" "b" ]
                                )
                            )
                    | true, vs when vs.Count > 0 && vs.[0] = "explode" -> return failwith "secret identity provider key"
                    | _ -> return IdentifyResult.Principal(principalFromHeader ctx)
                }

                use rig =
                    startRigWithLogging logs (fun app ->
                        RpcAdapter.mapAsync "/rpc" host jobs table identify app |> ignore)

                // 1. 401 with WWW-Authenticate challenge header and canonical Auth JSON envelope.
                use challengeReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/count")

                challengeReq.Headers.TryAddWithoutValidation("X-Caller", "unauth-challenge")
                |> ignore

                challengeReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                challengeReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! challengeResp = rig.Http.SendAsync challengeReq |> Async.AwaitTask
                equal expect "401 challenge status" 401 (int challengeResp.StatusCode)

                equal
                    expect
                    "WWW-Authenticate header"
                    "Bearer realm=\"inventory\", error=\"invalid_token\""
                    (challengeResp.Headers.WwwAuthenticate.ToString())

                let! challengeBody = challengeResp.Content.ReadAsStringAsync() |> Async.AwaitTask

                equal
                    expect
                    "401 challenge envelope"
                    (Ok(CallError.Rejected(Category.Auth, "bearer token required")))
                    (Envelope.read challengeBody)

                // 2. 401 without WWW-Authenticate challenge header.
                use plainReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/count")

                plainReq.Headers.TryAddWithoutValidation("X-Caller", "unauth-plain") |> ignore
                plainReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                plainReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! plainResp = rig.Http.SendAsync plainReq |> Async.AwaitTask
                equal expect "401 plain status" 401 (int plainResp.StatusCode)
                equal expect "no WWW-Authenticate when None" 0 plainResp.Headers.WwwAuthenticate.Count

                // 3. 403 Refuse.
                use forbReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/count")

                forbReq.Headers.TryAddWithoutValidation("X-Caller", "forbidden") |> ignore
                forbReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                forbReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! forbResp = rig.Http.SendAsync forbReq |> Async.AwaitTask
                equal expect "403 refuse status" 403 (int forbResp.StatusCode)

                // 4. Forbidden Decode(Reply, _) sanitised to 500 System.
                use badReplyReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/count")

                badReplyReq.Headers.TryAddWithoutValidation("X-Caller", "bad-decode-reply")
                |> ignore

                badReplyReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                badReplyReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! badReplyResp = rig.Http.SendAsync badReplyReq |> Async.AwaitTask
                equal expect "sanitised Decode(Reply) status" 500 (int badReplyResp.StatusCode)

                // 5. Unhandled identify exception logs to ILoggerFactory and hides secret text from wire.
                let! explodeOutcome = Client.send (rig.ClientFor "explode") (Inventory.Calls.count ())

                equal
                    expect
                    "exploding identify canonical 500"
                    (Error(CallError.Rejected(Category.System, "the host failed")))
                    explodeOutcome

                let identifyErrorLogged =
                    logs
                    |> Seq.exists (fun r ->
                        r.Category = "Fuaran.RPC.AspNetCore.RpcAdapter"
                        && r.Level = LogLevel.Error
                        && (match r.Exception with
                            | Some ex -> ex.Message.Contains "secret identity provider key"
                            | None -> false))

                expect "unhandled identify exception logged via ILoggerFactory" identifyErrorLogged
            }
        )

    case
        "IHostApplicationLifetime.ApplicationStopping emits Frame.Failed CallError.Cancelled on active stream and $watch and exits Kestrel cleanly"
    <| fun expect ->
        runAsync (
            async {
                let firstStreamItem =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let firstWatchFrame =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let allowJobFinish =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let jobCompleted =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let faults = ConcurrentQueue<string>()

                let baseImpl = defaultImplementation ()

                let impl = {
                    baseImpl with
                        watch =
                            fun _ _ ->
                                fun emit -> async {
                                    let! _ = emit stockLine
                                    let! ct = Async.CancellationToken
                                    do! Task.Delay(Timeout.Infinite, ct) |> Async.AwaitTask
                                    return Ok()
                                }
                        export =
                            fun _ () report -> async {
                                report 0.25
                                do! allowJobFinish.Task |> Async.AwaitTask
                                report 1.0
                                jobCompleted.TrySetResult() |> ignore
                                return Ok [| 9uy; 8uy |]
                            }
                }

                let table = tableOf impl
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")

                let host =
                    ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader
                    |> ServerHost.withOnFault (fun m _ _ ex -> faults.Enqueue $"{m}: {ex.Message}")

                use rig =
                    startKestrelRig ignore None (fun app ->
                        RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                let client = rig.ClientFor("clerk", "rpc")
                let exportCall = Inventory.Calls.export ()

                // Start the background job first.
                let! started = Client.startJob client None exportCall

                let jobHandle =
                    match started with
                    | Ok j -> j.Handle
                    | Error e -> failwithf "startJob failed: %A" e

                // Open both an active stream and an active $watch on live Kestrel loopback.
                let streamItems = ConcurrentQueue<Types.StockLine>()
                let watchSnapshots = ConcurrentQueue<Job<byte[]>>()

                let streamTask =
                    Async.StartAsTask(
                        Client.stream
                            client
                            (Inventory.Calls.watch { Filter = Types.Filter.All })
                            (StreamStop())
                            (fun item ->
                                streamItems.Enqueue item
                                firstStreamItem.TrySetResult() |> ignore)
                    )

                let watchTask =
                    Async.StartAsTask(
                        Client.watch client exportCall.Method exportCall.Read jobHandle (StreamStop()) (fun snap ->
                            watchSnapshots.Enqueue snap
                            firstWatchFrame.TrySetResult() |> ignore)
                    )

                // Wait until both streams have delivered initial data over TCP.
                let! _ = Task.WhenAll(firstStreamItem.Task, firstWatchFrame.Task) |> Async.AwaitTask

                // Trigger graceful host shutdown while both clients stay connected.
                let stopTask = rig.App.StopAsync()

                let! streamResult = streamTask |> Async.AwaitTask
                let! watchResult = watchTask |> Async.AwaitTask
                do! stopTask |> Async.AwaitTask

                equal expect "stream received initial item before shutdown" 1 streamItems.Count
                equal expect "stream closed with CallError.Cancelled" (Error CallError.Cancelled) streamResult
                expect "watch received initial snapshot before shutdown" (watchSnapshots.Count >= 1)
                equal expect "watch closed with CallError.Cancelled" (Error CallError.Cancelled) watchResult
                equal expect "ApplicationStopping triggered zero OnFault calls" [] (List.ofSeq faults)

                // Watched background job stayed alive across watch abandonment and can still finish.
                allowJobFinish.TrySetResult() |> ignore
                do! jobCompleted.Task |> Async.AwaitTask
            }
        )

    case
        "mid-stream write failure and post-start streaming exceptions guard Response.HasStarted and log via ILoggerFactory"
    <| fun expect ->
        runAsync (
            async {
                let baseImpl = defaultImplementation ()

                let streamStopped =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let streamingImpl = {
                    baseImpl with
                        watch =
                            fun _ _ ->
                                fun emit -> async {
                                    let! _ = emit stockLine
                                    let! _ = emit { stockLine with Sku = "A-2" }
                                    streamStopped.TrySetResult() |> ignore
                                    return Ok()
                                }
                }

                let table = tableOf streamingImpl
                let jobs = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let host = ServerHost.defaults (BodyLimit.Bytes 4096) admitByHeader
                let logs = ConcurrentQueue<LogRecord>()
                let mutable observedInvalidOp = false

                use rig =
                    startRigWithLogging logs (fun app ->
                        app.Use(
                            Func<HttpContext, RequestDelegate, Task>(fun ctx next -> task {
                                match ctx.Features.Get<IHttpResponseBodyFeature>() with
                                | null -> do! next.Invoke ctx
                                | original ->
                                    use failing = new FailOnNthWriteStream(original.Stream, 2)
                                    ctx.Features.Set<IHttpResponseBodyFeature>(FailingBodyFeature(original, failing))

                                    try
                                        do! next.Invoke ctx
                                    with :? InvalidOperationException ->
                                        observedInvalidOp <- true
                            })
                        )
                        |> ignore

                        RpcAdapter.map "/rpc" host jobs table principalFromHeader app |> ignore)

                use req =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/rpc/Inventory/watch")

                req.Headers.TryAddWithoutValidation("X-Caller", "clerk") |> ignore
                req.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                req.Headers.TryAddWithoutValidation("Accept", Stream.MediaType) |> ignore
                req.Content <- new StringContent("""{"filter":{"$type":"All"}}""", Encoding.UTF8, "application/json")

                use! resp = rig.Http.SendAsync req |> Async.AwaitTask
                equal expect "started streaming status stayed 200" 200 (int resp.StatusCode)
                do! streamStopped.Task |> Async.AwaitTask
                expect "no InvalidOperationException from double-writing started response" (not observedInvalidOp)

                let frameWriteLogged =
                    logs
                    |> Seq.exists (fun r ->
                        r.Category = "Fuaran.RPC.AspNetCore.RpcAdapter"
                        && r.Level = LogLevel.Error
                        && (match r.Exception with
                            | Some ex -> ex.Message.Contains "simulated mid-stream transport failure"
                            | None -> false))

                expect "mid-stream write failure logged via ILoggerFactory" frameWriteLogged

                // Also test direct writeStreamingReply when BodyWithServerAbandon throws after headSent.
                let directLogs = ConcurrentQueue<LogRecord>()
                let services = ServiceCollection()

                services.AddLogging(fun b -> b.AddProvider(new RecordingLoggerProvider(directLogs)) |> ignore)
                |> ignore

                use sp = services.BuildServiceProvider()
                let ctx = DefaultHttpContext()
                ctx.RequestServices <- sp
                use memBody = new MemoryStream()
                ctx.Response.Body <- memBody

                let throwingReply: StreamingReply = {
                    Status = 200
                    Headers = [ "Content-Type", Stream.MediaType ]
                    Body = fun _ -> async { return failwith "boom mid-stream" }
                    BodyWithServerAbandon = fun _ _ -> async { return failwith "boom mid-stream" }
                }

                do! RpcAdapter.writeStreamingReply ctx throwingReply

                let directLogged =
                    directLogs
                    |> Seq.exists (fun r ->
                        r.Category = "Fuaran.RPC.AspNetCore.RpcAdapter"
                        && r.Level = LogLevel.Error
                        && (match r.Exception with
                            | Some ex -> ex.Message.Contains "boom mid-stream"
                            | None -> false))

                expect "post-start BodyWithServerAbandon exception logged via ILoggerFactory" directLogged
            }
        )

    case "two RpcAdapter.map tables mounted at root '/' compose with sibling endpoints without AmbiguousMatchException"
    <| fun expect ->
        runAsync (
            async {
                let inventoryTable = tableOf (defaultImplementation ())
                let billingTable = billingTableOf "pong"

                equal expect "Server.contracts inventoryTable" [ "Inventory" ] (Server.contracts inventoryTable)
                equal expect "Server.contracts billingTable" [ "Billing" ] (Server.contracts billingTable)
                equal expect "Server.routes billingTable" [ "Billing/ping" ] (Server.routes billingTable)

                let admitAll (p: Principal) (_a: Admission) = async { return AdmissionResult.Run p.Name }
                let hostA = ServerHost.defaults (BodyLimit.Bytes 4096) admitAll
                let hostB = ServerHost.defaults (BodyLimit.Bytes 4096) admitAll
                let jobsA = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")
                let jobsB = JobMemory.store<Principal> (fun () -> Guid.NewGuid().ToString "N")

                use rig =
                    startRig (fun app ->
                        RpcAdapter.map "/" hostA jobsA inventoryTable principalFromHeader app |> ignore
                        RpcAdapter.map "/" hostB jobsB billingTable principalFromHeader app |> ignore
                        app.MapGet("/health", Func<string>(fun () -> "ok")) |> ignore)

                let rootClient = {
                    Client.create "http://localhost" (httpClientTransport rig.Http) with
                        Headers = [ "X-Caller", "clerk" ]
                }

                // 1. Contract 1 (Inventory) routes cleanly with zero AmbiguousMatchException.
                let! invCount = Client.send rootClient (Inventory.Calls.count ())
                equal expect "root table 1 Inventory.count" (Ok 7) invCount

                // 2. Contract 2 (Billing) routes cleanly with zero AmbiguousMatchException.
                let! billPing = Client.send rootClient (Call.ofBinding billingPingBinding ())
                equal expect "root table 2 Billing.ping" (Ok "pong") billPing

                // 3. Unknown method under Inventory still produces canonical 404 unknownMethod.
                use unkReq =
                    new HttpRequestMessage(HttpMethod.Post, "http://localhost/Inventory/noSuchMethod")

                unkReq.Headers.TryAddWithoutValidation("X-Caller", "clerk") |> ignore
                unkReq.Headers.TryAddWithoutValidation("Fuaran-Rpc-Schema", "2") |> ignore
                unkReq.Content <- new StringContent("{}", Encoding.UTF8, "application/json")
                use! unkResp = rig.Http.SendAsync unkReq |> Async.AwaitTask
                equal expect "unknown method under root contract 404" 404 (int unkResp.StatusCode)
                let! unkBody = unkResp.Content.ReadAsStringAsync() |> Async.AwaitTask

                match Envelope.read unkBody with
                | Ok(CallError.Refused(RefusalReason.UnknownMethod, _)) -> ()
                | other -> expect $"expected unknownMethod, got %A{other}" false

                // 4. Non-RPC sibling endpoint (/health) routes cleanly without colliding with RPC routes.
                use! healthResp = rig.Http.GetAsync "http://localhost/health" |> Async.AwaitTask
                equal expect "sibling /health status" 200 (int healthResp.StatusCode)
                let! healthBody = healthResp.Content.ReadAsStringAsync() |> Async.AwaitTask
                equal expect "sibling /health body" "ok" healthBody

                // 5. Root /$batch does not throw AmbiguousMatchException when two tables mount at "/".
                let countCall = Inventory.Calls.count ()

                let! batchReplies =
                    Client.sendBatch rootClient [
                        {
                            BatchItem.Method = countCall.Method
                            Body = "{}"
                            Key = None
                        }
                    ]

                equal expect "root /$batch reply count" 1 batchReplies.Length
                equal expect "root /$batch Inventory.count" (Ok 7) (batchReplies.[0] |> Result.bind countCall.Read)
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
