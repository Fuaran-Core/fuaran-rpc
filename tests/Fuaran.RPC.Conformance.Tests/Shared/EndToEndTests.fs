// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The client and the server core against each other, in process: the generated calls of the sample contract sent by
/// `Client.send` through a transport that hands each request to `Server.serve` over the generated entries; and every
/// request vector the client writes, read back by the server. Then the harness's own guards: a subject that lacks a
/// direction its role needs fails the count, and so does an absent corpus. The same calls are then sent in the binary
/// encoding (specification section 10): to a server that serves the profile, and to one that does not, which the
/// client falls back from; and a stream, a job and its watch, through the same one transport. Host-neutral: the Node
/// runner compiles it too.
module Fuaran.RPC.Conformance.Tests.EndToEndTests

#if FABLE_COMPILER
open Fable.Core
open Fable.Core.JsInterop
#endif

open Fuaran.Core
open Fuaran.RPC
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Tests.Corpus
open Fuaran.RPC.Conformance.Tests.Stock
open Fuaran.Transport
open Sample.Stock

[<Literal>]
let private Base = "https://stock.test/rpc"

[<Sealed; NoEquality; NoComparison>]
type private RequestSession(authenticated: bool, userId: string, requestNo: int, holds: string list) =
    member _.Authenticated = authenticated
    member _.UserId = userId
    member _.RequestNo = requestNo
    member _.Holds = holds

/// A transport that serves each request in process, as `principal`: what a host's HTTP adapter would do, with no
/// network between.
let private inProcess (principal: Principal) : IHttpTransport =
    HttpTransport.ofSend (fun request -> async {
        let route =
            if request.Url.StartsWith(Base + "/") then
                request.Url.Substring(Base.Length + 1)
            else
                request.Url

        let! reply =
            Server.serve host table principal {
                Method = request.Method
                Route = route
                Headers = request.Headers
                Body = Hash.utf8Bytes (defaultArg request.Body "")
            }

        return {
            StatusCode = reply.Status
            Headers = reply.Headers
            Body = defaultArg reply.Body ""
        }
    })

let private call (principal: Principal) (c: Call<'R>) : Result<'R, CallError> =
    now (Client.send (Client.create Base (inProcess principal)) c)

#if FABLE_COMPILER
[<Emit("$0 instanceof Uint8Array")>]
let private isUint8Array (_bytes: byte[]) : bool = jsNative

let private awaitSettled (read: unit -> 'T option) : 'T =
    match read () with
    | Some value -> value
    | None -> failwith "continuation did not settle under Fable"
#else
let private isUint8Array (_bytes: byte[]) : bool = true

let private awaitSettled (read: unit -> 'T option) : 'T =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let mutable found = read ()

    while found.IsNone && sw.ElapsedMilliseconds < 2000L do
        System.Threading.Thread.Sleep 1
        found <- read ()

    match found with
    | Some value -> value
    | None -> failwith "continuation did not settle within 2s"
#endif

/// What crossed in one exchange of the binary profile: the request's `Content-Type`, and the reply's status and
/// `Content-Type`.
type private Crossed = {
    Sent: string list
    Status: int
    Answered: string list
}

let private fieldOf (name: string) (headers: (string * string) list) : string list =
    headers |> List.filter (fun (n, _) -> Headers.sameName n name) |> List.map snd

/// A transport whose bodies are bytes, serving each request in process through `serve`, and keeping what crossed. A
/// request sent as text crosses as its UTF-8 bytes (`HttpTransport.ofSendBytes`), so what crossed says which encoding
/// each request was in.
let private bytesInProcess
    (serve: ServerRequest -> Async<BinaryServerReply>)
    (crossed: ResizeArray<Crossed>)
    : IHttpTransport =
    HttpTransport.ofSendBytes (fun request -> async {
        let! reply =
            serve {
                Method = request.Method
                Route = request.Url.Substring(Base.Length + 1)
                Headers = request.Headers
                Body = defaultArg request.Body [||]
            }

        crossed.Add {
            Sent = fieldOf "Content-Type" request.Headers
            Status = reply.Status
            Answered = fieldOf "Content-Type" reply.Headers
        }

        return {
            HttpByteResponse.StatusCode = reply.Status
            Headers = reply.Headers
            Body = defaultArg reply.Body [||]
        }
    })

/// A call sent in the binary encoding to a server that serves the profile.
let private binaryCall (crossed: ResizeArray<Crossed>) (principal: Principal) (c: Call<'R>) : Result<'R, CallError> =
    now (Client.sendBinary (Client.create Base (bytesInProcess (Server.serveBinary host table principal) crossed)) c)

/// The client's writer of a request in the binary encoding, with the server core reading back every request it
/// writes.
let private binaryPaired: BinarySubject =
    let write = Option.get Subjects.binaryClient.WriteRequest
    let readBack = Option.get Subjects.binaryServer.ReadRequest

    {
        Subjects.binaryClient with
            WriteRequest =
                Some(fun d schema arguments ->
                    write d schema arguments
                    |> Result.bind (fun sent ->
                        match readBack d sent.Route sent.Headers sent.Body with
                        | Error refusal ->
                            Error $"the server refused what the client sent: {DecodeError.render refusal}"
                        | Ok back ->
                            if Request.write d back = Request.write d arguments then
                                Ok sent
                            else
                                Error(sprintf "the server read %A from what the client sent" back)))
    }

/// The client's writer of a request, with the server core reading back every request it writes: what the client
/// sent must read, at the server, to the arguments it was given.
let private paired: Subject =
    let write = Option.get Subjects.client.WriteRequest
    let readBack = Option.get Subjects.server.ReadRequest

    {
        Subjects.client with
            WriteRequest =
                Some(fun d schema arguments ->
                    write d schema arguments
                    |> Result.bind (fun sent ->
                        match readBack d sent.Route sent.Headers (Hash.utf8Bytes sent.Body) with
                        | Error refusal ->
                            Error $"the server refused what the client sent: {DecodeError.render refusal}"
                        | Ok back ->
                            if Request.write d back = Request.write d arguments then
                                Ok sent
                            else
                                Error(sprintf "the server read %A from what the client sent" back)))
    }

/// The failures of the count case of a role run through a subject.
let private countFailures (host: Host) (role: string) (subject: Subject) : string list =
    casesFor host [ role, subject ]
    |> List.filter (fun c -> c.Name.EndsWith "every vector the manifest lists for the core profile ran")
    |> List.collect (fun c -> c.Run())

let cases (host: Host) : Case list = [
    case "every generated call of shape call, sent by the client and served by the server core"
    <| fun expect ->
        equal expect "count" (Ok 7) (call clerk (Inventory.Calls.count ()))

        equal
            expect
            "find"
            (Ok [ line ])
            (call
                clerk
                (Inventory.Calls.find (
                    {
                        Filter = Types.Filter.All
                        Limit = 25
                        After = None
                    }
                    : Types.InventoryFindArguments
                )))

        equal expect "get" (Ok line) (call clerk (Inventory.Calls.get ({ Sku = "A-1" }: Types.InventoryGetArguments)))

        equal
            expect
            "get, a line the warehouse does not hold"
            (Error(CallError.Rejected(Category.NotFound, "no such stock line")))
            (call clerk (Inventory.Calls.get ({ Sku = "B-9" }: Types.InventoryGetArguments)))

        equal
            expect
            "put"
            (Ok())
            (call clerk (Inventory.Calls.put ({ Line = line; Note = Some "recount" }: Types.InventoryPutArguments)))

        equal
            expect
            "reserve"
            (Ok {
                Types.Reservation.Reference = "R-1 for clerk"
                Types.Reservation.Sku = "A-1"
                Types.Reservation.Quantity = 2
                Types.Reservation.HeldUntil = heldUntil
            })
            (call clerk (Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 2 }: Types.InventoryReserveArguments)))

        equal
            expect
            "reserve, more than the warehouse holds"
            (Error(CallError.Declined "only 3 on hand"))
            (call clerk (Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 9 }: Types.InventoryReserveArguments)))

        equal
            expect
            "reserve, by a principal who may only read"
            (Error(CallError.Rejected(Category.Auth, "reader lacks stock.write")))
            (call reader (Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 2 }: Types.InventoryReserveArguments)))

    case "a method the server does not hold is refused by name, and the client reads the refusal"
    <| fun expect ->
        let watch: Call<Types.StockLine> =
            Call.ofBinding Inventory.Methods.watch ({ Filter = Types.Filter.All }: Types.InventoryWatchArguments)

        match call clerk watch with
        | Error(CallError.Refused(RefusalReason.UnknownMethod, message)) ->
            expect $"the refusal does not name the route: {message}" (message.Contains "Inventory/watch")
        | other -> expect (sprintf "answered %A" other) false

    case "every request vector the client writes, the server core reads back to the same arguments"
    <| fun expect ->
        match load host with
        | Error why -> expect why false
        | Ok c ->
            let written =
                forRole c "caller"
                |> List.filter (fun v -> v.Family = "request" && v.Kind = "round-trip")

            expect "the manifest lists no request the caller writes" (not written.IsEmpty)

            for v in written do
                let r = run paired noBinarySubject c v
                expect $"{v.Id}: did not run" r.Ran

                for f in r.Failures do
                    expect $"{v.Id}: {f}" false

    case "every generated call of shape call, sent and served in the binary encoding"
    <| fun expect ->
        let crossed = ResizeArray<Crossed>()
        let call principal c = binaryCall crossed principal c
        let cbor = [ Encoding.mediaType Encoding.Binary ]

        equal expect "count" (Ok 7) (call clerk (Inventory.Calls.count ()))

        equal
            expect
            "find"
            (Ok [ line ])
            (call
                clerk
                (Inventory.Calls.find (
                    {
                        Filter = Types.Filter.All
                        Limit = 25
                        After = None
                    }
                    : Types.InventoryFindArguments
                )))

        equal expect "get" (Ok line) (call clerk (Inventory.Calls.get ({ Sku = "A-1" }: Types.InventoryGetArguments)))

        equal
            expect
            "reserve"
            (Ok {
                Types.Reservation.Reference = "R-1 for clerk"
                Types.Reservation.Sku = "A-1"
                Types.Reservation.Quantity = 2
                Types.Reservation.HeldUntil = heldUntil
            })
            (call clerk (Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 2 }: Types.InventoryReserveArguments)))

        equal
            expect
            "every call that ran and answered a value crossed in the binary encoding, both ways"
            (List.replicate 4 (cbor, 200, cbor))
            [ for x in crossed -> x.Sent, x.Status, x.Answered ]

        crossed.Clear()

        equal
            expect
            "put, which answers nothing"
            (Ok())
            (call clerk (Inventory.Calls.put ({ Line = line; Note = Some "recount" }: Types.InventoryPutArguments)))

        equal expect "a method that answers nothing is a 204 with no body" [ cbor, 204, [] ] [
            for x in crossed -> x.Sent, x.Status, x.Answered
        ]

        crossed.Clear()

        equal
            expect
            "get, a line the warehouse does not hold"
            (Error(CallError.Rejected(Category.NotFound, "no such stock line")))
            (call clerk (Inventory.Calls.get ({ Sku = "B-9" }: Types.InventoryGetArguments)))

        equal
            expect
            "reserve, more than the warehouse holds"
            (Error(CallError.Declined "only 3 on hand"))
            (call clerk (Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 9 }: Types.InventoryReserveArguments)))

        equal
            expect
            "reserve, by a principal who may only read"
            (Error(CallError.Rejected(Category.Auth, "reader lacks stock.write")))
            (call reader (Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 2 }: Types.InventoryReserveArguments)))

        equal expect "a call that failed is answered in JSON, whatever the request's encoding" [
            cbor, 404, [ Server.MediaType ]
            cbor, 422, [ Server.MediaType ]
            cbor, 403, [ Server.MediaType ]
        ] [ for x in crossed -> x.Sent, x.Status, x.Answered ]

    case "a server that does not serve the binary profile refuses before it runs, and the client sends again in JSON"
    <| fun expect ->
        let crossed = ResizeArray<Crossed>()
        let ran = ref 0

        let counting: Inventory.Server<string> = {
            implementation with
                reserve =
                    fun caller arguments ->
                        ran.Value <- ran.Value + 1
                        implementation.reserve caller arguments
        }

        let counted =
            match Server.register (Inventory.entries counting) with
            | Ok table -> table
            | Error faults -> failwith (sprintf "the generated entries do not register: %A" faults)

        // A server of the core profile behind the one transport: bytes in, and its text reply as bytes out.
        let core (request: ServerRequest) : Async<BinaryServerReply> = async {
            let! reply = Server.serve Stock.host counted clerk request

            return {
                Status = reply.Status
                Headers = reply.Headers
                Body = reply.Body |> Option.map Hash.utf8Bytes
            }
        }

        // `reserve` is not declared idempotent: sending it again is safe only because the first request did not run.
        let outcome =
            now (
                Client.sendBinary
                    (Client.create Base (bytesInProcess core crossed))
                    (Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 2 }: Types.InventoryReserveArguments))
            )

        equal
            expect
            "the outcome"
            (Ok {
                Types.Reservation.Reference = "R-1 for clerk"
                Types.Reservation.Sku = "A-1"
                Types.Reservation.Quantity = 2
                Types.Reservation.HeldUntil = heldUntil
            })
            outcome

        equal expect "what crossed: the binary request refused at check 3, then the same call in JSON" [
            [ Encoding.mediaType Encoding.Binary ], 415, [ Server.MediaType ]
            [ Server.MediaType ], 200, [ Server.MediaType ]
        ] [ for x in crossed -> x.Sent, x.Status, x.Answered ]

        equal expect "the method ran once" 1 ran.Value

    case "a call has one content address and its contract one identity, whichever encoding it crosses in"
    <| fun expect ->
        // What a host's admission is handed, as the canonical text of the arguments and the document's identity.
        let seen = ResizeArray<string * string>()

        let watching: ServerHost<Principal, string> = {
            Stock.host with
                Admit =
                    fun principal admission ->
                        match admission.Kind with
                        | AdmissionKind.Call call ->
                            match Request.write admission.Method call.Arguments with
                            | Ok text ->
                                seen.Add(
                                    Hash.sha256HexOfBytes (Hash.utf8Bytes text),
                                    admission.Method.Document.Identity
                                )
                            | Error reason -> failwith reason
                        | AdmissionKind.Watch _ -> ()

                        admit principal admission
        }

        let get = Inventory.Calls.get ({ Sku = "A-1" }: Types.InventoryGetArguments)

        let find =
            Inventory.Calls.find (
                {
                    Filter = Types.Filter.ByStatus Types.Status.Held
                    Limit = 5
                    After = Some "A-0"
                }
                : Types.InventoryFindArguments
            )

        let asText =
            HttpTransport.ofSend (fun request -> async {
                let! reply =
                    Server.serve watching table clerk {
                        Method = request.Method
                        Route = request.Url.Substring(Base.Length + 1)
                        Headers = request.Headers
                        Body = Hash.utf8Bytes (defaultArg request.Body "")
                    }

                return {
                    StatusCode = reply.Status
                    Headers = reply.Headers
                    Body = defaultArg reply.Body ""
                }
            })

        let asBinary =
            bytesInProcess (Server.serveBinary watching table clerk) (ResizeArray<Crossed>())

        let viaText (c: Call<'R>) =
            seen.Clear()
            now (Client.send (Client.create Base asText) c) |> ignore
            List.ofSeq seen

        let viaBinary (c: Call<'R>) =
            seen.Clear()
            now (Client.sendBinary (Client.create Base asBinary) c) |> ignore
            List.ofSeq seen

        let held (name: string) (c: Call<'R>) =
            let expected =
                match c.Body with
                | Ok text -> [ Hash.sha256HexOfBytes (Hash.utf8Bytes text), Declaration.Identity ]
                | Error e -> failwith (sprintf "the call has no body: %A" e)

            equal expect $"{name}: the address and the identity the server saw, sent as text" expected (viaText c)

            equal
                expect
                $"{name}: the address and the identity the server saw, sent in the binary encoding"
                expected
                (viaBinary c)

        held "get" get
        held "find" find

    case "a stream, a job and its watch travel through the one transport, served by the server core in process"
    <| fun expect ->
        let profiles =
            match
                Server.registerProfiles
                    (Inventory.entries implementation)
                    (Inventory.jobs implementation)
                    (Inventory.streams implementation)
            with
            | Ok table -> table
            | Error faults -> failwith (sprintf "the generated entries do not register: %A" faults)

        let jobs = JobMemory.store<Principal> (fun () -> "jQ7xL2r9mWvBn4KtZp0sYd")

        let answer (request: ServerRequest) =
            Server.serveProfiles Stock.host jobs profiles clerk request

        let opened = ResizeArray<string>()
        let abandoned = ref false

        // A host's adapter: a request sent whole is answered whole, and one read as it arrives is answered four bytes
        // at a time, whatever the server core answered.
        let transport =
            { new IHttpTransport with
                member _.Send request = async {
                    let! answered =
                        answer {
                            Method = request.Method
                            Route = request.Url.Substring(Base.Length + 1)
                            Headers = request.Headers
                            Body = Hash.utf8Bytes (defaultArg request.Body "")
                        }

                    return
                        match answered with
                        | ServerAnswer.Reply reply -> {
                            StatusCode = reply.Status
                            Headers = reply.Headers
                            Body = defaultArg reply.Body ""
                          }
                        | ServerAnswer.Streaming _ -> failwith "a request sent whole was answered as a stream"
                }

                member _.Stream(_, _) = async { return failwith "a reply was read as text chunks" }

                member _.SendBytes _ = async { return failwith "a request was sent with a byte body" }

                member _.StreamBytes request = async {
                    opened.Add request.Url

                    let! answered =
                        answer {
                            Method = request.Method
                            Route = request.Url.Substring(Base.Length + 1)
                            Headers = request.Headers
                            Body = defaultArg request.Body [||]
                        }

                    let status, headers, body =
                        match answered with
                        | ServerAnswer.Reply reply ->
                            reply.Status,
                            reply.Headers,
                            reply.Body |> Option.map Hash.utf8Bytes |> Option.defaultValue [||]
                        | ServerAnswer.Streaming reply -> reply.Status, reply.Headers, Subjects.collected reply

                    let media = headers |> Headers.tryFind "Content-Type" |> Option.defaultValue ""
                    return Subjects.streamResponse status media 4 body abandoned
                }
            }

        let client = Client.create Base transport
        let lines = ResizeArray<Types.StockLine>()

        let streamed =
            now (Client.stream client (Inventory.Calls.watch { Filter = Types.Filter.All }) (StreamStop()) lines.Add)

        equal expect "the stream: its outcome" (Ok()) streamed
        equal expect "the stream: its items" [ line ] (List.ofSeq lines)

        let export = Inventory.Calls.export ()

        match now (Client.startJob client None export) with
        | Error e -> expect (sprintf "the job did not start: %A" e) false
        | Ok job ->
            equal expect "the job's handle" "jQ7xL2r9mWvBn4KtZp0sYd" job.Handle
            let states = ResizeArray<Job<byte[]>>()

            let watched =
                now (Client.watch client export.Method export.Read job.Handle (StreamStop()) states.Add)

            equal expect "the watch: its outcome" (Ok()) watched

            equal
                expect
                "the watch: the job's last state"
                (Some(JobState.Succeeded [| 1uy; 2uy; 3uy |]))
                (states |> Seq.tryLast |> Option.map _.State)

        equal
            expect
            "the requests read as they arrived"
            [ Base + "/Inventory/watch"; Base + "/" + Job.WatchRoute ]
            (List.ofSeq opened)

        equal expect "nothing abandoned: each body read to its end" false abandoned.Value

        // Stopping a stream abandons the transport's stream under it.
        let stop = StreamStop()

        let stopped =
            now (Client.stream client (Inventory.Calls.watch { Filter = Types.Filter.All }) stop (fun _ -> stop.Stop()))

        equal expect "a stopped stream: its outcome" (Error CallError.Cancelled) stopped
        equal expect "a stopped stream: the transport's stream, abandoned" true abandoned.Value

    case "every binary arguments vector the client writes, the server core reads back to the same arguments"
    <| fun expect ->
        match load host with
        | Error why -> expect why false
        | Ok c ->
            let written =
                forRoleIn BinaryProfile c "caller"
                |> List.filter (fun v -> v.Family = "binary" && v.Kind = "round-trip")

            expect "the manifest lists no binary document the caller writes" (not written.IsEmpty)

            for v in written do
                let r = run noSubject binaryPaired c v
                expect $"{v.Id}: did not run" r.Ran

                for f in r.Failures do
                    expect $"{v.Id}: {f}" false

    case "a subject that lacks a direction the binary profile needs of its role fails the count"
    <| fun expect ->
        let count (role: string) (subject: BinarySubject) =
            binaryCasesFor host [ role, subject ]
            |> List.filter (fun c -> c.Name.EndsWith "every vector the manifest lists for the binary profile ran")
            |> List.collect (fun c -> c.Run())

        expect
            "a caller that reads no binary reply passed the count"
            (not
                (count "caller" {
                    Subjects.binaryClient with
                        ReadReply = None
                })
                    .IsEmpty)

        expect
            "a server that does not answer the encoding table passed the count"
            (not
                (count "server" {
                    Subjects.binaryServer with
                        Encoding = None
                })
                    .IsEmpty)

        equal expect "the whole caller passes" [] (count "caller" Subjects.binaryClient)
        equal expect "the whole server passes" [] (count "server" Subjects.binaryServer)

    case "a subject that lacks a direction its role needs fails the count"
    <| fun expect ->
        let failures =
            countFailures host "caller" {
                Subjects.client with
                    ReadReply = None
            }

        expect "a caller that reads no reply passed the count" (not failures.IsEmpty)

        expect
            (sprintf "the failure does not say how many ran: %A" failures)
            (failures |> List.exists (fun f -> f.Contains "the manifest lists"))

        let failures =
            countFailures host "server" {
                Subjects.server with
                    WriteError = None
            }

        expect "a server that writes no envelope passed the count" (not failures.IsEmpty)
        equal expect "the whole subjects pass" [] (countFailures host "caller" Subjects.client)

    case "with no corpus, the client's and the server's suites fail rather than skip"
    <| fun expect ->
        for role, subject in [ "caller", Subjects.client; "server", Subjects.server ] do
            let none =
                casesFor
                    {
                        host with
                            Specification = Error(absent "a test removed it")
                    }
                    [ role, subject ]

            equal expect $"{role}: cases" 1 none.Length

            for c in none do
                expect $"{role}: the absent corpus passed" (not (c.Run()).IsEmpty)

    case "binary request, binary reply, and stream chunk bodies are Uint8Array under Fable"
    <| fun expect ->
        let mutable sawRequest = false
        let mutable sawReply = false

        let checkingTransport =
            HttpTransport.ofSendBytes (fun request -> async {
                match request.Body with
                | Some body ->
                    sawRequest <- true
                    expect "Client.sendBinary hands SendBytes a Uint8Array" (isUint8Array body)
                | None -> expect "Client.sendBinary sent a body" false

                let! reply =
                    Server.serveBinary Stock.host table clerk {
                        Method = request.Method
                        Route = request.Url.Substring(Base.Length + 1)
                        Headers = request.Headers
                        Body = defaultArg request.Body [||]
                    }

                match reply.Body with
                | Some body ->
                    sawReply <- true
                    expect "Server.serveBinary answers a binary reply as Uint8Array" (isUint8Array body)
                | None -> expect "Server.serveBinary answered a body" false

                return {
                    HttpByteResponse.StatusCode = reply.Status
                    Headers = reply.Headers
                    Body = defaultArg reply.Body [||]
                }
            })

        let outcome =
            now (Client.sendBinary (Client.create Base checkingTransport) (Inventory.Calls.count ()))

        expect "the binary call succeeded" (Result.isOk outcome)
        expect "SendBytes saw the request body" sawRequest
        expect "Server.serveBinary produced a reply body" sawReply

        let errorReply =
            now (
                Server.serveBinary Stock.host table clerk {
                    Method = "POST"
                    Route = "Inventory/count"
                    Headers = [
                        "Content-Type", Encoding.mediaType Encoding.Binary
                        "Accept", Encoding.mediaType Encoding.Binary
                        Negotiation.Header, "2"
                    ]
                    Body = [| 0x01uy; 0x02uy |]
                }
            )

        equal expect "unreadable binary body status" 400 errorReply.Status

        match errorReply.Body with
        | Some body -> expect "Server.serveBinary error reply body is Uint8Array" (isUint8Array body)
        | None -> expect "Server.serveBinary error reply has a body" false

        match Stream.writeFrame 0 Frame.End with
        | Ok frameBytes -> expect "Stream.writeFrame produces a Uint8Array" (isUint8Array frameBytes)
        | Error why -> expect $"Stream.writeFrame failed: {why}" false

    case "an unreadable binary body is refused in terms of CBOR, not JSON"
    <| fun expect ->
        let reply =
            now (
                Server.serveBinary Stock.host table clerk {
                    Method = "POST"
                    Route = "Inventory/count"
                    Headers = [
                        "Content-Type", Encoding.mediaType Encoding.Binary
                        "Accept", Encoding.mediaType Encoding.Binary
                        Negotiation.Header, "2"
                    ]
                    Body = [| 0x01uy; 0x02uy |]
                }
            )

        equal expect "status is 400" 400 reply.Status

        match reply.Body |> Option.bind Utf8.decode |> Option.map Envelope.read with
        | Some(Ok(CallError.Decode(DecodeSubject.Arguments, [ err ]))) ->
            equal expect "code stays InvalidJson per corpus" DecodeCode.InvalidJson err.Code
            equal expect "path is empty" [] err.Path
            expect $"message names CBOR: {err.Message}" (err.Message.Contains "CBOR")
            expect $"message does not claim JSON: {err.Message}" (not (err.Message.Contains "JSON"))
        | other -> expect $"expected Decode(Arguments, [err]), got {other}" false

        let wrongMedia =
            Client.readBinary (Inventory.Calls.count ()) {
                HttpByteResponse.StatusCode = 200
                Headers = [ "Content-Type", "text/plain" ]
                Body = System.Text.Encoding.UTF8.GetBytes "plain"
            }

        match wrongMedia with
        | Error(CallError.Decode(DecodeSubject.Reply, [ err ])) ->
            equal expect "wrong media type code stays InvalidJson" DecodeCode.InvalidJson err.Code
            equal expect "wrong media type path is empty" [] err.Path
            expect $"wrong media type message names CBOR: {err.Message}" (err.Message.Contains "CBOR")
            expect $"wrong media type message does not claim JSON: {err.Message}" (not (err.Message.Contains "JSON"))
        | other -> expect $"expected Decode(Reply, [err]), got {other}" false

    case "overlapping generated jobs report their own progress, and forgetting a watched job ends Client.watch cleanly"
    <| fun expect ->
        let controls =
            System.Collections.Generic.Queue<(float -> unit) * (Result<byte[], CallError> -> unit)>()

        let controlled: Inventory.Server<string> = {
            implementation with
                export =
                    fun _ () report -> Async.FromContinuations(fun (resume, _, _) -> controls.Enqueue(report, resume))
        }

        let profiles =
            match
                Server.registerProfiles
                    (Inventory.entries controlled)
                    (Inventory.jobs controlled)
                    (Inventory.streams controlled)
            with
            | Ok t -> t
            | Error faults -> failwith (sprintf "the generated entries do not register: %A" faults)

        let minted = ref 0

        let memory =
            JobMemory<Principal>(fun () ->
                minted.Value <- minted.Value + 1
                $"job-e2e-{minted.Value}")

        let jobs = memory.Store

        let answer (request: ServerRequest) =
            Server.serveProfiles Stock.host jobs profiles clerk request

        let liveStream (reply: StreamingReply) : HttpByteStream =
            let pipeLock = obj ()
            let queue = System.Collections.Generic.Queue<byte[] option>()
            let waiting = ref (None: (byte[] option -> unit) option)
            let cts = new System.Threading.CancellationTokenSource()
            let closed = ref false

            let push (item: byte[] option) =
                let reader =
                    lock pipeLock (fun () ->
                        match waiting.Value with
                        | Some resume ->
                            waiting.Value <- None
                            Some resume
                        | None ->
                            queue.Enqueue item
                            None)

                match reader with
                | Some resume -> resume item
                | None -> ()

            let close () =
                let shouldPush =
                    lock pipeLock (fun () ->
                        if closed.Value then
                            false
                        else
                            closed.Value <- true
                            true)

                if shouldPush then
                    push None

            Async.StartWithContinuations(
                reply.Body(fun bytes -> async {
                    if cts.IsCancellationRequested then
                        return false
                    else
                        push (Some bytes)
                        return true
                }),
                close,
                (fun _ -> close ()),
                (fun _ -> close ()),
                cts.Token
            )

            {
                HttpByteStream.StatusCode = reply.Status
                Headers = reply.Headers
                Next =
                    fun () ->
                        Async.FromContinuations(fun (resume, _, _) ->
                            let immediate =
                                lock pipeLock (fun () ->
                                    if queue.Count > 0 then
                                        ValueSome(queue.Dequeue())
                                    else
                                        waiting.Value <- Some resume
                                        ValueNone)

                            match immediate with
                            | ValueSome item -> resume item
                            | ValueNone -> ())
                Abandon =
                    fun () ->
                        cts.Cancel()
                        close ()
            }

        let transport =
            { new IHttpTransport with
                member _.Send request = async {
                    let! answered =
                        answer {
                            Method = request.Method
                            Route = request.Url.Substring(Base.Length + 1)
                            Headers = request.Headers
                            Body = Hash.utf8Bytes (defaultArg request.Body "")
                        }

                    return
                        match answered with
                        | ServerAnswer.Reply reply -> {
                            StatusCode = reply.Status
                            Headers = reply.Headers
                            Body = defaultArg reply.Body ""
                          }
                        | ServerAnswer.Streaming _ -> failwith "a request sent whole was answered as a stream"
                }

                member _.Stream(_, _) = async { return failwith "a reply was read as text chunks" }

                member _.SendBytes _ = async { return failwith "a request was sent with a byte body" }

                member _.StreamBytes request = async {
                    let! answered =
                        answer {
                            Method = request.Method
                            Route = request.Url.Substring(Base.Length + 1)
                            Headers = request.Headers
                            Body = defaultArg request.Body [||]
                        }

                    return
                        match answered with
                        | ServerAnswer.Streaming reply -> liveStream reply
                        | ServerAnswer.Reply reply ->
                            let abandoned = ref false

                            Subjects.streamResponse
                                reply.Status
                                (reply.Headers |> Headers.tryFind "Content-Type" |> Option.defaultValue "")
                                64
                                (reply.Body |> Option.map Hash.utf8Bytes |> Option.defaultValue [||])
                                abandoned
                }
            }

        let client = Client.create Base transport
        let exportCall = Inventory.Calls.export ()

        // Start two overlapping jobs; neither handle is stored anywhere in the server implementation.
        let j1 =
            match now (Client.startJob client None exportCall) with
            | Ok j -> j
            | Error e -> failwithf "job 1 did not start: %A" e

        let j2 =
            match now (Client.startJob client None exportCall) with
            | Ok j -> j
            | Error e -> failwithf "job 2 did not start: %A" e

        let report1, finish1 = controls.Dequeue()
        let report2, finish2 = controls.Dequeue()

        let states1 = ResizeArray<JobState<byte[]>>()
        let states2 = ResizeArray<JobState<byte[]>>()
        let outcome1 = ref None
        let outcome2 = ref None

        Async.StartImmediate(
            async {
                let! r =
                    Client.watch client exportCall.Method exportCall.Read j1.Handle (StreamStop()) (fun j ->
                        states1.Add j.State)

                outcome1.Value <- Some r
            }
        )

        Async.StartImmediate(
            async {
                let! r =
                    Client.watch client exportCall.Method exportCall.Read j2.Handle (StreamStop()) (fun j ->
                        states2.Add j.State)

                outcome2.Value <- Some r
            }
        )

        awaitSettled (fun () ->
            if states1.Count >= 1 && states2.Count >= 1 then
                Some()
            else
                None)

        // Interleave progress across the two overlapping jobs.
        report2 0.1
        awaitSettled (fun () -> if states2.Count >= 2 then Some() else None)
        report1 0.25
        awaitSettled (fun () -> if states1.Count >= 2 then Some() else None)
        report2 0.9
        awaitSettled (fun () -> if states2.Count >= 3 then Some() else None)
        report1 0.75
        awaitSettled (fun () -> if states1.Count >= 3 then Some() else None)
        finish1 (Ok [| 10uy |])
        finish2 (Ok [| 20uy |])

        equal expect "watch 1 outcome" (Ok()) (awaitSettled (fun () -> outcome1.Value))
        equal expect "watch 2 outcome" (Ok()) (awaitSettled (fun () -> outcome2.Value))

        equal
            expect
            "watch 1 saw only job 1's states in order"
            [
                JobState.Running None
                JobState.Running(Some 0.25)
                JobState.Running(Some 0.75)
                JobState.Succeeded [| 10uy |]
            ]
            (List.ofSeq states1)

        equal
            expect
            "watch 2 saw only job 2's states in order"
            [
                JobState.Running None
                JobState.Running(Some 0.1)
                JobState.Running(Some 0.9)
                JobState.Succeeded [| 20uy |]
            ]
            (List.ofSeq states2)

        // Start a third job, watch it live, stop the first watch (verifying the job runs on), then watch again and
        // forget the job while watched: Client.watch ends cleanly with Rejected NotFound.
        let j3 =
            match now (Client.startJob client None exportCall) with
            | Ok j -> j
            | Error e -> failwithf "job 3 did not start: %A" e

        let report3, _ = controls.Dequeue()
        let stopFirst = StreamStop()
        let stoppedOutcome = ref None
        let firstSaw = ref 0

        Async.StartImmediate(
            async {
                let! r =
                    Client.watch client exportCall.Method exportCall.Read j3.Handle stopFirst (fun _ ->
                        firstSaw.Value <- firstSaw.Value + 1)

                stoppedOutcome.Value <- Some r
            }
        )

        awaitSettled (fun () -> if firstSaw.Value >= 1 then Some() else None)
        stopFirst.Stop()

        equal
            expect
            "stopped watch ends as Cancelled"
            (Error CallError.Cancelled)
            (awaitSettled (fun () -> stoppedOutcome.Value))

        report3 0.4
        let states3 = ResizeArray<JobState<byte[]>>()
        let forgottenOutcome = ref None

        Async.StartImmediate(
            async {
                let! r =
                    Client.watch client exportCall.Method exportCall.Read j3.Handle (StreamStop()) (fun j ->
                        states3.Add j.State)

                forgottenOutcome.Value <- Some r
            }
        )

        awaitSettled (fun () -> if states3.Count >= 1 then Some() else None)
        equal expect "rewatch sees job 3 still running at 0.4" [ JobState.Running(Some 0.4) ] (List.ofSeq states3)
        memory.Forget j3.Handle

        equal
            expect
            "forgetting the job wakes Client.watch with NotFound"
            (Error(CallError.Rejected(Category.NotFound, "no job is held under this handle")))
            (awaitSettled (fun () -> forgottenOutcome.Value))

    case
        "Client.sendBatch overlaps contiguous reads up to BatchConcurrency, honours WritesHost barriers and serial mode, and isolates per-call faults"
    <| fun expect ->
        let batchItemOf (c: Call<'R>) : BatchItem = {
            Method = c.Method
            Body =
                match c.Body with
                | Ok body -> body
                | Error e -> failwithf "call body failed: %A" e
            Key = None
        }

        let testSync = obj ()
        let parkedReads = ResizeArray<string * (int -> unit)>()
        let parkedWrites = ResizeArray<string * (unit -> unit)>()
        let events = ResizeArray<string>()
        let inFlight = ref 0
        let peakInFlight = ref 0
        let onHandState = ref 5

        let impl: Inventory.Server<string> = {
            implementation with
                get =
                    fun _ args ->
                        match args.Sku with
                        | "boom" -> failwith "internal handler crash"
                        | "abandoned" ->
                            Async.FromContinuations(fun (_, _, ccont) -> ccont (System.OperationCanceledException()))
                        | sku ->
                            lock testSync (fun () ->
                                inFlight.Value <- inFlight.Value + 1

                                if inFlight.Value > peakInFlight.Value then
                                    peakInFlight.Value <- inFlight.Value

                                events.Add $"start:{sku}")

                            Async.FromContinuations(fun (resume, _, _) ->
                                lock testSync (fun () ->
                                    parkedReads.Add(
                                        sku,
                                        fun qty ->
                                            lock testSync (fun () ->
                                                inFlight.Value <- inFlight.Value - 1
                                                events.Add $"end:{sku}")

                                            resume (Ok { line with Sku = sku; OnHand = qty })
                                    )))
                put =
                    fun _ args ->
                        let tag = args.Note |> Option.defaultValue "put"
                        lock testSync (fun () -> events.Add $"start:{tag}")

                        Async.FromContinuations(fun (resume, _, _) ->
                            lock testSync (fun () ->
                                parkedWrites.Add(
                                    tag,
                                    fun () ->
                                        lock testSync (fun () ->
                                            onHandState.Value <- args.Line.OnHand
                                            events.Add $"end:{tag}")

                                        resume (Ok())
                                )))
                reserve =
                    fun caller args ->
                        lock testSync (fun () -> events.Add $"start:{args.Sku}")

                        Async.FromContinuations(fun (resume, _, _) ->
                            lock testSync (fun () ->
                                parkedWrites.Add(
                                    args.Sku,
                                    fun () ->
                                        lock testSync (fun () ->
                                            onHandState.Value <- onHandState.Value - args.Quantity
                                            events.Add $"end:{args.Sku}")

                                        resume (
                                            Ok {
                                                Reference = $"R-{caller}"
                                                Sku = args.Sku
                                                Quantity = args.Quantity
                                                HeldUntil = heldUntil
                                            }
                                        )
                                )))
        }

        let profiles =
            match Server.registerProfiles (Inventory.entries impl) [] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobMemory.store<Principal> (fun () -> "unused")

        let clientFor (serverHost: ServerHost<Principal, string>) =
            let transport =
                HttpTransport.ofSend (fun req -> async {
                    let! ans =
                        Server.serveProfiles serverHost jobs profiles clerk {
                            Method = req.Method
                            Route = req.Url.Substring(Base.Length + 1)
                            Headers = req.Headers
                            Body = Hash.utf8Bytes (defaultArg req.Body "")
                        }

                    return
                        match ans with
                        | ServerAnswer.Reply r -> {
                            StatusCode = r.Status
                            Headers = r.Headers
                            Body = defaultArg r.Body ""
                          }
                        | ServerAnswer.Streaming _ -> failwith "unexpected stream"
                })

            Client.create Base transport

        // (a) 6 ReadsHost calls overlap concurrently when BatchConcurrency = 6 and return in exact request order.
        let client6 = clientFor (ServerHost.withBatchConcurrency 6 Stock.host)
        let sixCalls = [ for i in 1..6 -> Inventory.Calls.get { Sku = $"E2E-{i}" } ]
        let outcome6 = ref (None: CallReply list option)

        Async.StartWithContinuations(
            Client.sendBatch client6 (sixCalls |> List.map batchItemOf),
            (fun r -> lock testSync (fun () -> outcome6.Value <- Some r)),
            (fun ex -> failwith ex.Message),
            ignore
        )

        awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 6 then Some() else None))

        equal
            expect
            "EndToEnd: all 6 ReadsHost calls in flight concurrently"
            6
            (lock testSync (fun () -> parkedReads.Count))

        equal expect "EndToEnd: peak in-flight = 6" 6 (lock testSync (fun () -> peakInFlight.Value))

        let snap =
            lock testSync (fun () ->
                let s = parkedReads.ToArray()
                parkedReads.Clear()
                s)

        for idx in [ 5; 4; 3; 2; 1; 0 ] do
            let _, finish = snap.[idx]
            finish (100 + idx)

        let decoded6 =
            (awaitSettled (fun () -> lock testSync (fun () -> outcome6.Value)))
            |> List.zip sixCalls
            |> List.map (fun (c, r) ->
                match r with
                | Ok text -> c.Read text |> Result.map (fun l -> l.Sku, l.OnHand)
                | Error e -> Error e)

        equal
            expect
            "EndToEnd: 6 concurrent reads returned in exact request order despite reverse completion"
            [ for i in 1..6 -> Ok($"E2E-{i}", 99 + i) ]
            decoded6

        // (b) BatchConcurrency = 1 runs strictly serially end-to-end.
        lock testSync (fun () ->
            inFlight.Value <- 0
            peakInFlight.Value <- 0
            events.Clear()
            parkedReads.Clear())

        let client1 = clientFor (ServerHost.withBatchConcurrency 1 Stock.host)
        let outcome1 = ref (None: CallReply list option)

        Async.StartWithContinuations(
            Client.sendBatch client1 (sixCalls |> List.map batchItemOf),
            (fun r -> lock testSync (fun () -> outcome1.Value <- Some r)),
            (fun ex -> failwith ex.Message),
            ignore
        )

        for _ in 1..6 do
            awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 1 then Some() else None))
            equal expect "EndToEnd serial: at most 1 call parked" 1 (lock testSync (fun () -> parkedReads.Count))

            let finish =
                lock testSync (fun () ->
                    let _, f = parkedReads.[0]
                    parkedReads.RemoveAt 0
                    f)

            finish 1

        let _ = awaitSettled (fun () -> lock testSync (fun () -> outcome1.Value))
        equal expect "EndToEnd serial: peak in-flight is 1" 1 (lock testSync (fun () -> peakInFlight.Value))

        // (c) [Read1; Read2; WriteA; Read3; Read4; WriteB; Read5] end-to-end barrier ordering.
        lock testSync (fun () ->
            events.Clear()
            parkedReads.Clear()
            parkedWrites.Clear()
            onHandState.Value <- 5)

        let r1 = Inventory.Calls.get { Sku = "Read1" }
        let r2 = Inventory.Calls.get { Sku = "Read2" }

        let wa =
            Inventory.Calls.put {
                Line = { line with OnHand = 20 }
                Note = Some "WriteA"
            }

        let r3 = Inventory.Calls.get { Sku = "Read3" }
        let r4 = Inventory.Calls.get { Sku = "Read4" }
        let wb = Inventory.Calls.reserve { Sku = "WriteB"; Quantity = 6 }
        let r5 = Inventory.Calls.get { Sku = "Read5" }

        let outcomeBarrier = ref (None: CallReply list option)

        Async.StartWithContinuations(
            Client.sendBatch (clientFor Stock.host) [
                batchItemOf r1
                batchItemOf r2
                batchItemOf wa
                batchItemOf r3
                batchItemOf r4
                batchItemOf wb
                batchItemOf r5
            ],
            (fun r -> lock testSync (fun () -> outcomeBarrier.Value <- Some r)),
            (fun ex -> failwith ex.Message),
            ignore
        )

        awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 2 then Some() else None))

        equal
            expect
            "EndToEnd barrier: Read1 & Read2 overlap first"
            [ "Read1"; "Read2" ]
            (lock testSync (fun () -> [ for s, _ in parkedReads -> s ]))

        equal
            expect
            "EndToEnd barrier: WriteA blocked by Read1 & Read2"
            0
            (lock testSync (fun () -> parkedWrites.Count))

        let f1, f2, q0 =
            lock testSync (fun () ->
                let _, a = parkedReads.[0]
                let _, b = parkedReads.[1]
                parkedReads.Clear()
                a, b, onHandState.Value)

        f2 q0
        f1 q0

        awaitSettled (fun () -> lock testSync (fun () -> if parkedWrites.Count = 1 then Some() else None))

        equal
            expect
            "EndToEnd barrier: WriteA runs alone"
            [ "WriteA" ]
            (lock testSync (fun () -> [ for w, _ in parkedWrites -> w ]))

        let fwa =
            lock testSync (fun () ->
                let _, f = parkedWrites.[0]
                parkedWrites.Clear()
                f)

        fwa ()

        awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 2 then Some() else None))

        equal
            expect
            "EndToEnd barrier: Read3 & Read4 overlap after WriteA"
            [ "Read3"; "Read4" ]
            (lock testSync (fun () -> [ for s, _ in parkedReads -> s ]))

        equal
            expect
            "EndToEnd barrier: WriteB blocked by Read3 & Read4"
            0
            (lock testSync (fun () -> parkedWrites.Count))

        let f3, f4, q1 =
            lock testSync (fun () ->
                let _, a = parkedReads.[0]
                let _, b = parkedReads.[1]
                parkedReads.Clear()
                a, b, onHandState.Value)

        f4 q1
        f3 q1

        awaitSettled (fun () -> lock testSync (fun () -> if parkedWrites.Count = 1 then Some() else None))

        equal
            expect
            "EndToEnd barrier: WriteB runs alone"
            [ "WriteB" ]
            (lock testSync (fun () -> [ for w, _ in parkedWrites -> w ]))

        let fwb =
            lock testSync (fun () ->
                let _, f = parkedWrites.[0]
                parkedWrites.Clear()
                f)

        fwb ()

        awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 1 then Some() else None))

        equal
            expect
            "EndToEnd barrier: Read5 runs after WriteB"
            [ "Read5" ]
            (lock testSync (fun () -> [ for s, _ in parkedReads -> s ]))

        let f5, q2 =
            lock testSync (fun () ->
                let _, a = parkedReads.[0]
                parkedReads.Clear()
                a, onHandState.Value)

        f5 q2

        match awaitSettled (fun () -> lock testSync (fun () -> outcomeBarrier.Value)) with
        | [ ans1; ans2; ansWa; ans3; ans4; ansWb; ans5 ] ->
            equal expect "Read1 OnHand" (Ok 5) (ans1 |> Result.bind r1.Read |> Result.map _.OnHand)
            equal expect "Read2 OnHand" (Ok 5) (ans2 |> Result.bind r2.Read |> Result.map _.OnHand)
            equal expect "WriteA settled" (Ok()) (ansWa |> Result.bind wa.Read)
            equal expect "Read3 saw WriteA=20" (Ok 20) (ans3 |> Result.bind r3.Read |> Result.map _.OnHand)
            equal expect "Read4 saw WriteA=20" (Ok 20) (ans4 |> Result.bind r4.Read |> Result.map _.OnHand)
            equal expect "WriteB reserved 6" (Ok 6) (ansWb |> Result.bind wb.Read |> Result.map _.Quantity)
            equal expect "Read5 saw WriteB=14" (Ok 14) (ans5 |> Result.bind r5.Read |> Result.map _.OnHand)
        | other -> expect (sprintf "unexpected barrier answers: %A" other) false

        // (d) Exception and internal cancellation in one batch leave Client.sendBatch well-formed per section 11.
        lock testSync (fun () -> parkedReads.Clear())
        let outcomeFaults = ref (None: CallReply list option)

        let cOk1 = Inventory.Calls.get { Sku = "good-1" }
        let cBoom = Inventory.Calls.get { Sku = "boom" }
        let cCancel = Inventory.Calls.get { Sku = "abandoned" }
        let cOk2 = Inventory.Calls.get { Sku = "good-2" }

        Async.StartWithContinuations(
            Client.sendBatch (clientFor Stock.host) [
                batchItemOf cOk1
                batchItemOf cBoom
                batchItemOf cCancel
                batchItemOf cOk2
            ],
            (fun r -> lock testSync (fun () -> outcomeFaults.Value <- Some r)),
            (fun ex -> failwith ex.Message),
            ignore
        )

        awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 2 then Some() else None))

        let goodResumes =
            lock testSync (fun () ->
                let s = parkedReads.ToArray()
                parkedReads.Clear()
                s)

        for _, f in goodResumes do
            f 9

        match awaitSettled (fun () -> lock testSync (fun () -> outcomeFaults.Value)) with
        | [ g1; crashed; cancelled; g2 ] ->
            equal expect "good-1 succeeded" (Ok "good-1") (g1 |> Result.bind cOk1.Read |> Result.map _.Sku)

            equal
                expect
                "boom isolated as Rejected System"
                (Error(CallError.Rejected(Category.System, "the host failed")))
                crashed

            equal expect "abandoned isolated as Cancelled" (Error CallError.Cancelled) cancelled
            equal expect "good-2 succeeded" (Ok "good-2") (g2 |> Result.bind cOk2.Read |> Result.map _.Sku)
        | other -> expect (sprintf "unexpected fault answers: %A" other) false

    case
        "end-to-end keyed calls, batches and job starts against a recording server host run once and answer identical values"
    <| fun expect ->
        let reserveRuns = ref 0
        let getRuns = ref 0
        let exportRuns = ref 0
        let mintRuns = ref 0

        let dynamicImpl: Inventory.Server<string> = {
            implementation with
                get =
                    fun _ args -> async {
                        getRuns.Value <- getRuns.Value + 1

                        return
                            Ok {
                                line with
                                    Sku = args.Sku
                                    OnHand = 50 + getRuns.Value
                            }
                    }
                reserve =
                    fun caller args -> async {
                        reserveRuns.Value <- reserveRuns.Value + 1

                        return
                            Ok {
                                Reference = $"E2E-{reserveRuns.Value} for {caller}"
                                Sku = args.Sku
                                Quantity = args.Quantity
                                HeldUntil = heldUntil
                            }
                    }
                export =
                    fun _ () report -> async {
                        exportRuns.Value <- exportRuns.Value + 1
                        report 0.5
                        return Ok [| 7uy; 8uy; 9uy |]
                    }
        }

        let callOnlyTable =
            match Server.register (Inventory.entries dynamicImpl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let profileTable =
            match
                Server.registerProfiles
                    (Inventory.entries dynamicImpl)
                    (Inventory.jobs dynamicImpl)
                    (Inventory.streams dynamicImpl)
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs =
            JobMemory.store<Principal> (fun () ->
                mintRuns.Value <- mintRuns.Value + 1
                $"e2e-job-{mintRuns.Value}")

        let records =
            System.Collections.Generic.Dictionary<string * string, string * string * RecordedReply>()

        let canonicalArgs (d: MethodDescriptor) (args: Arguments) : string =
            match Request.write d args with
            | Ok text -> text
            | Error reason -> failwith reason

        let recordingHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) (fun (principal: Principal) (admission: Admission) -> async {
                let! baseDecision = admit principal admission

                match baseDecision with
                | AdmissionResult.Refuse err -> return AdmissionResult.Refuse err
                | AdmissionResult.Replay r -> return AdmissionResult.Replay r
                | AdmissionResult.Run caller ->
                    match admission.Kind with
                    | AdmissionKind.Watch _ -> return AdmissionResult.Run caller
                    | AdmissionKind.Call call ->
                        let methodName = MethodDescriptor.name admission.Method
                        let argsText = canonicalArgs admission.Method call.Arguments

                        match call.Key with
                        | None -> return AdmissionResult.Run caller
                        | Some key ->
                            match records.TryGetValue((principal.Name, key)) with
                            | false, _ -> return AdmissionResult.Run caller
                            | true, (rm, ra, rr) when rm = methodName && ra = argsText ->
                                return AdmissionResult.Replay rr
                            | true, _ ->
                                return
                                    AdmissionResult.Refuse(
                                        CallError.Rejected(Category.User, "key reused with different call")
                                    )
            })
            |> ServerHost.withScheduleJob ServerHost.scheduleNow
            |> ServerHost.withComplete (fun principal admission outcome -> async {
                match admission.Kind, outcome with
                | AdmissionKind.Call call, CallOutcome.Replied reply ->
                    match call.Key with
                    | Some key ->
                        records.[(principal.Name, key)] <-
                            (MethodDescriptor.name admission.Method,
                             canonicalArgs admission.Method call.Arguments,
                             reply)
                    | None -> ()
                | _, CallOutcome.StreamOpened
                | AdmissionKind.Watch _, _ -> ()
            })

        let abandoned = ref false

        let transport: IHttpTransport =
            { new IHttpTransport with
                member _.Send request = async {
                    let! answered =
                        Server.serveProfiles recordingHost jobs profileTable clerk {
                            Method = request.Method
                            Route = request.Url.Substring(Base.Length + 1)
                            Headers = request.Headers
                            Body = Hash.utf8Bytes (defaultArg request.Body "")
                        }

                    return
                        match answered with
                        | ServerAnswer.Reply reply -> {
                            StatusCode = reply.Status
                            Headers = reply.Headers
                            Body = defaultArg reply.Body ""
                          }
                        | ServerAnswer.Streaming _ -> failwith "unexpected stream on Send"
                }

                member _.Stream(_, _) = async { return failwith "unused Stream" }

                member _.SendBytes request = async {
                    let! reply =
                        Server.serveBinary recordingHost callOnlyTable clerk {
                            Method = request.Method
                            Route = request.Url.Substring(Base.Length + 1)
                            Headers = request.Headers
                            Body = defaultArg request.Body [||]
                        }

                    return {
                        HttpByteResponse.StatusCode = reply.Status
                        Headers = reply.Headers
                        Body = defaultArg reply.Body [||]
                    }
                }

                member _.StreamBytes request = async {
                    let! answered =
                        Server.serveProfiles recordingHost jobs profileTable clerk {
                            Method = request.Method
                            Route = request.Url.Substring(Base.Length + 1)
                            Headers = request.Headers
                            Body = defaultArg request.Body [||]
                        }

                    let status, headers, body =
                        match answered with
                        | ServerAnswer.Reply reply ->
                            reply.Status,
                            reply.Headers,
                            reply.Body |> Option.map Hash.utf8Bytes |> Option.defaultValue [||]
                        | ServerAnswer.Streaming reply -> reply.Status, reply.Headers, Subjects.collected reply

                    let media = headers |> Headers.tryFind "Content-Type" |> Option.defaultValue ""
                    return Subjects.streamResponse status media 8 body abandoned
                }
            }

        let client = Client.create Base transport

        // 1. Unary keyed Client.send twice: handler runs once.
        let keyedClient = {
            client with
                Headers = client.Headers @ [ Batch.KeyHeader, "e2e-res-1" ]
        }

        let reserveCall = Inventory.Calls.reserve { Sku = "A-1"; Quantity = 2 }
        let res1 = now (Client.send keyedClient reserveCall)
        let res2 = now (Client.send keyedClient reserveCall)

        equal expect "unary keyed reserve ran once" 1 reserveRuns.Value
        equal expect "unary keyed reserve answers match" res1 res2
        equal expect "unary keyed reserve reference" (Ok "E2E-1 for clerk") (res1 |> Result.map _.Reference)

        // 2. Binary keyed Client.sendBinary twice: handler runs once.
        let binaryKeyedClient = {
            client with
                Headers = client.Headers @ [ Batch.KeyHeader, "e2e-bin-1" ]
        }

        let getCall = Inventory.Calls.get { Sku = "A-1" }
        let bin1 = now (Client.sendBinary binaryKeyedClient getCall)
        let bin2 = now (Client.sendBinary binaryKeyedClient getCall)

        equal expect "binary keyed get ran once" 1 getRuns.Value
        equal expect "binary keyed get answers match" bin1 bin2
        equal expect "binary keyed get OnHand=51" (Ok 51) (bin1 |> Result.map _.OnHand)

        // 3. Client.sendBatch replays `e2e-res-1` and `e2e-bin-1` without running either while running a fresh sibling get.
        let bodyOf (c: Call<'R>) : string =
            match c.Body with
            | Ok text -> text
            | Error e -> failwithf "%A" e

        let batchAnswers =
            now (
                Client.sendBatch client [
                    {
                        Method = reserveCall.Method
                        Body = bodyOf reserveCall
                        Key = Some "e2e-res-1"
                    }
                    {
                        Method = getCall.Method
                        Body = bodyOf getCall
                        Key = Some "e2e-bin-1"
                    }
                    {
                        Method = getCall.Method
                        Body = bodyOf getCall
                        Key = Some "e2e-get-fresh"
                    }
                ]
            )

        equal expect "batch did not re-run reserve" 1 reserveRuns.Value
        equal expect "batch ran only the one fresh get (total 2)" 2 getRuns.Value

        match batchAnswers with
        | [ slot0; slot1; slot2 ] ->
            equal
                expect
                "batch slot 0 replayed E2E-1"
                (Ok "E2E-1 for clerk")
                (slot0 |> Result.bind reserveCall.Read |> Result.map _.Reference)

            equal
                expect
                "batch slot 1 replayed binary-recorded get OnHand=51 in JSON"
                (Ok 51)
                (slot1 |> Result.bind getCall.Read |> Result.map _.OnHand)

            equal
                expect
                "batch slot 2 ran fresh OnHand=52"
                (Ok 52)
                (slot2 |> Result.bind getCall.Read |> Result.map _.OnHand)
        | other -> expect (sprintf "unexpected batch answers: %A" other) false

        // 4. Client.startJob twice with the same key starts one job and answers one handle, watchable to completion.
        let exportCall = Inventory.Calls.export ()
        let job1 = now (Client.startJob client (Some "e2e-job-key-1") exportCall)
        let job2 = now (Client.startJob client (Some "e2e-job-key-1") exportCall)

        equal expect "keyed startJob minted one handle" 1 mintRuns.Value
        equal expect "keyed startJob ran export once" 1 exportRuns.Value
        equal expect "keyed startJob answers identical Job<byte[]> across both attempts" job1 job2

        match job2 with
        | Error e -> expect (sprintf "expected second startJob to succeed, got %A" e) false
        | Ok started ->
            equal expect "replayed job handle" "e2e-job-1" started.Handle
            let watchedStates = ResizeArray<Job<byte[]>>()

            equal
                expect
                "watch over replayed job handle succeeds"
                (Ok())
                (now (
                    Client.watch
                        client
                        exportCall.Method
                        exportCall.Read
                        started.Handle
                        (StreamStop())
                        watchedStates.Add
                ))

            equal
                expect
                "watch delivers terminal Succeeded payload"
                (Some(JobState.Succeeded [| 7uy; 8uy; 9uy |]))
                (watchedStates |> Seq.tryLast |> Option.map _.State)

    case
        "end-to-end: a client built with Client.withTraceparent delivers that traceparent to server admission, completion and fault sink across every profile"
    <| fun expect ->
        let tpCall = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
        let tpWatch = "00-99999999999999999999999999999999-8888888888888888-01"

        let sync = obj ()
        let admitted = ResizeArray<string * AdmissionKind * string option>()
        let completed = ResizeArray<string * string option>()
        let faults = ResizeArray<string * string option * string>()
        let abandoned = ref false

        let mutable failCount = false

        let impl: Inventory.Server<string> = {
            implementation with
                count =
                    fun _ () -> async {
                        if failCount then
                            failCount <- false
                            return failwith "e2e-trace-boom"
                        else
                            return Ok 7
                    }
        }

        let profileTable =
            match Server.registerProfiles (Inventory.entries impl) (Inventory.jobs impl) (Inventory.streams impl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let callOnlyTable =
            match Server.register (Inventory.entries impl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs =
            JobMemory.store<Principal> (
                let mutable n = 0 in

                fun () ->
                    n <- n + 1
                    $"e2e-tp-job-{n}"
            )

        let tracingHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) (fun principal admission -> async {
                lock sync (fun () ->
                    admitted.Add(MethodDescriptor.name admission.Method, admission.Kind, admission.Traceparent))

                return! admit principal admission
            })
            |> ServerHost.withScheduleJob ServerHost.scheduleNow
            |> ServerHost.withComplete (fun _ admission _ -> async {
                lock sync (fun () -> completed.Add(MethodDescriptor.name admission.Method, admission.Traceparent))
            })
            |> ServerHost.withOnFault (fun methodName _ tp ex ->
                lock sync (fun () -> faults.Add(methodName, tp, ex.Message)))

        let transport: IHttpTransport =
            { new IHttpTransport with
                member _.Send request = async {
                    let! answered =
                        Server.serveProfiles tracingHost jobs profileTable clerk {
                            Method = request.Method
                            Route = request.Url.Substring(Base.Length + 1)
                            Headers = request.Headers
                            Body = Hash.utf8Bytes (defaultArg request.Body "")
                        }

                    return
                        match answered with
                        | ServerAnswer.Reply reply -> {
                            StatusCode = reply.Status
                            Headers = reply.Headers
                            Body = defaultArg reply.Body ""
                          }
                        | ServerAnswer.Streaming _ -> failwith "unexpected stream on Send"
                }

                member _.Stream(_, _) = async { return failwith "unused Stream" }

                member _.SendBytes request = async {
                    let! reply =
                        Server.serveBinary tracingHost callOnlyTable clerk {
                            Method = request.Method
                            Route = request.Url.Substring(Base.Length + 1)
                            Headers = request.Headers
                            Body = defaultArg request.Body [||]
                        }

                    return {
                        HttpByteResponse.StatusCode = reply.Status
                        Headers = reply.Headers
                        Body = defaultArg reply.Body [||]
                    }
                }

                member _.StreamBytes request = async {
                    let! answered =
                        Server.serveProfiles tracingHost jobs profileTable clerk {
                            Method = request.Method
                            Route = request.Url.Substring(Base.Length + 1)
                            Headers = request.Headers
                            Body = defaultArg request.Body [||]
                        }

                    let status, headers, body =
                        match answered with
                        | ServerAnswer.Reply reply ->
                            reply.Status,
                            reply.Headers,
                            reply.Body |> Option.map Hash.utf8Bytes |> Option.defaultValue [||]
                        | ServerAnswer.Streaming reply -> reply.Status, reply.Headers, Subjects.collected reply

                    let media = headers |> Headers.tryFind "Content-Type" |> Option.defaultValue ""
                    return Subjects.streamResponse status media 16 body abandoned
                }
            }

        let baseClient = Client.create Base transport

        let tracedClient =
            match Client.withTraceparent tpCall baseClient with
            | Ok c -> c
            | Error reason -> failwith reason

        let watchClient =
            match Client.withTraceparent tpWatch tracedClient with
            | Ok c -> c
            | Error reason -> failwith reason

        // 1. Single JSON call
        equal expect "traced JSON call succeeds" (Ok 7) (now (Client.send tracedClient (Inventory.Calls.count ())))

        // 2. Single CBOR binary call
        equal
            expect
            "traced binary call succeeds"
            (Ok 7)
            (now (Client.sendBinary tracedClient (Inventory.Calls.count ())))

        // 3. Batch call (2 members share tpCall)
        let getCall = Inventory.Calls.get { Sku = "A-1" }
        let countCall = Inventory.Calls.count ()

        let bodyOf (c: Call<'R>) =
            match c.Body with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let batchReplies =
            now (
                Client.sendBatch tracedClient [
                    {
                        Method = countCall.Method
                        Body = bodyOf countCall
                        Key = None
                    }
                    {
                        Method = getCall.Method
                        Body = bodyOf getCall
                        Key = None
                    }
                ]
            )

        equal expect "traced batch answers 2 replies" 2 batchReplies.Length

        // 4. Stream call
        let streamed = ResizeArray<Types.StockLine>()

        equal
            expect
            "traced stream succeeds"
            (Ok())
            (now (
                Client.stream
                    tracedClient
                    (Inventory.Calls.watch { Filter = Types.Filter.All })
                    (StreamStop())
                    streamed.Add
            ))

        equal expect "traced stream delivered 1 line" 1 streamed.Count

        // 5. Job start (tpCall) and watch (distinct tpWatch)
        let exportCall = Inventory.Calls.export ()

        match now (Client.startJob tracedClient None exportCall) with
        | Error e -> expect $"expected startJob Ok, got {e}" false
        | Ok started ->
            let watched = ResizeArray<Job<byte[]>>()

            equal
                expect
                "traced watch succeeds"
                (Ok())
                (now (
                    Client.watch watchClient exportCall.Method exportCall.Read started.Handle (StreamStop()) watched.Add
                ))

            equal expect "traced watch delivered terminal state" true (watched.Count > 0)

        // 6. Faulting call reports tpCall to OnFault
        failCount <- true

        match now (Client.send tracedClient (Inventory.Calls.count ())) with
        | Error(CallError.Rejected(Category.System, _)) -> ()
        | other -> expect $"expected system rejection, got {other}" false

        let admList, cmpList, fltList =
            lock sync (fun () -> List.ofSeq admitted, List.ofSeq completed, List.ofSeq faults)

        // Expect 7 call admissions carrying tpCall + 1 watch admission carrying tpWatch.
        let callAdmissions =
            admList
            |> List.filter (fun (_, kind, _) ->
                match kind with
                | AdmissionKind.Call _ -> true
                | AdmissionKind.Watch _ -> false)

        let watchAdmissions =
            admList
            |> List.filter (fun (_, kind, _) ->
                match kind with
                | AdmissionKind.Watch _ -> true
                | AdmissionKind.Call _ -> false)

        equal expect "7 call admissions recorded" 7 callAdmissions.Length

        equal
            expect
            "every call admission received tpCall"
            true
            (callAdmissions |> List.forall (fun (_, _, tp) -> tp = Some tpCall))

        equal expect "1 watch admission recorded" 1 watchAdmissions.Length

        equal
            expect
            "watch admission received tpWatch"
            [ Some tpWatch ]
            (watchAdmissions |> List.map (fun (_, _, tp) -> tp))

        equal expect "7 completions recorded" 7 cmpList.Length
        equal expect "every completion received tpCall" true (cmpList |> List.forall (fun (_, tp) -> tp = Some tpCall))

        equal expect "fault sink received tpCall" [ "Inventory.count", Some tpCall, "e2e-trace-boom" ] fltList

    case
        "end-to-end Client over unified Server.serveAll handles JSON, CBOR, batch, NoEquality per-request SameOwner watches, and server-abandoned streams"
    <| fun expect ->
        let mutable reqCounter = 0
        let mutable mintCounter = 0
        let resumeStream = ref (fun () -> ())
        let finishParkedJob = ref (fun () -> ())
        let mutable parkNextJob = false
        let mutable parkNextStream = false
        let faults = ResizeArray<string * string>()

        let impl: Inventory.Server<string> = {
            implementation with
                export =
                    fun _ () report ->
                        if parkNextJob then
                            parkNextJob <- false

                            Async.FromContinuations(fun (resume, _, _) ->
                                report 0.5
                                finishParkedJob.Value <- fun () -> resume (Ok [| 1uy; 2uy; 3uy |]))
                        else
                            async {
                                report 0.5
                                return Ok [| 1uy; 2uy; 3uy |]
                            }
                watch =
                    fun _ _ deliver ->
                        if parkNextStream then
                            parkNextStream <- false

                            async {
                                let! _ = deliver line
                                let! ct = Async.CancellationToken

                                return!
                                    Async.FromContinuations(fun (resume, _, ccont) ->
                                        let _ =
                                            ct.Register(
                                                System.Action(fun () -> ccont (System.OperationCanceledException()))
                                            )

                                        resumeStream.Value <- fun () -> resume (Ok()))
                            }
                        else
                            async {
                                let! _ = deliver line
                                return Ok()
                            }
        }

        let allTable =
            match Server.registerProfiles (Inventory.entries impl) (Inventory.jobs impl) (Inventory.streams impl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs =
            JobMemory.store<RequestSession> (fun () ->
                mintCounter <- mintCounter + 1
                $"e2e-all-job-{mintCounter}")

        let sameSession (owner: RequestSession) (caller: RequestSession) : bool =
            owner.Authenticated && caller.Authenticated && owner.UserId = caller.UserId

        let admitSession (p: RequestSession) (a: Admission) : Async<AdmissionResult<string>> = async {
            let missing =
                a.Method.Method.Authority
                |> List.filter (fun auth -> not (List.contains auth p.Holds))

            return
                if List.isEmpty missing then
                    AdmissionResult.Run p.UserId
                else
                    AdmissionResult.Refuse(CallError.Rejected(Category.Auth, "missing authority"))
        }

        let allHost =
            ServerHost.defaultsWithSameOwner (BodyLimit.Bytes 8192) sameSession admitSession
            |> ServerHost.withScheduleJob ServerHost.scheduleNow
            |> ServerHost.withOnFault (fun m _ _ ex -> faults.Add(m, ex.Message))

        let mutable activeServerAbandon = System.Threading.CancellationToken.None

        let makeClientFor (authenticated: bool) (userId: string) (holds: string list) : Client =
            let mintPrincipal () =
                reqCounter <- reqCounter + 1
                RequestSession(authenticated, userId, reqCounter, holds)

            let routeOf (url: string) = url.Substring(Base.Length + 1)

            let transport: IHttpTransport =
                { new IHttpTransport with
                    member _.Send req = async {
                        let! ans =
                            Server.serveAll allHost jobs allTable (mintPrincipal ()) {
                                Method = req.Method
                                Route = routeOf req.Url
                                Headers = req.Headers
                                Body = Hash.utf8Bytes (defaultArg req.Body "")
                            }

                        return
                            match ans with
                            | BinaryServerAnswer.Reply r -> {
                                StatusCode = r.Status
                                Headers = r.Headers
                                Body = r.Body |> Option.bind Utf8.decode |> Option.defaultValue ""
                              }
                            | BinaryServerAnswer.Streaming _ -> failwith "unexpected stream on Send"
                    }

                    member _.SendBytes req = async {
                        let! ans =
                            Server.serveAll allHost jobs allTable (mintPrincipal ()) {
                                Method = req.Method
                                Route = routeOf req.Url
                                Headers = req.Headers
                                Body = defaultArg req.Body [||]
                            }

                        return
                            match ans with
                            | BinaryServerAnswer.Reply r -> {
                                HttpByteResponse.StatusCode = r.Status
                                Headers = r.Headers
                                Body = defaultArg r.Body [||]
                              }
                            | BinaryServerAnswer.Streaming _ -> failwith "unexpected stream on SendBytes"
                    }

                    member _.Stream(_, _) = async { return failwith "unused Stream" }

                    member _.StreamBytes req = async {
                        let! ans =
                            Server.serveAll allHost jobs allTable (mintPrincipal ()) {
                                Method = req.Method
                                Route = routeOf req.Url
                                Headers = req.Headers
                                Body = defaultArg req.Body [||]
                            }

                        return
                            match ans with
                            | BinaryServerAnswer.Reply r ->
                                let abandoned = ref false

                                Subjects.streamResponse
                                    r.Status
                                    (r.Headers |> Headers.tryFind "Content-Type" |> Option.defaultValue "")
                                    64
                                    (defaultArg r.Body [||])
                                    abandoned
                            | BinaryServerAnswer.Streaming s ->
                                let chunks = ResizeArray<byte[]>()
                                let streamToken = activeServerAbandon

                                now (
                                    StreamingReply.write
                                        streamToken
                                        (fun b -> async {
                                            chunks.Add b
                                            return true
                                        })
                                        s
                                )

                                let abandoned = ref false

                                Subjects.streamResponse
                                    s.Status
                                    (s.Headers |> Headers.tryFind "Content-Type" |> Option.defaultValue "")
                                    32
                                    (Array.concat chunks)
                                    abandoned
                    }
                }

            Client.create Base transport

        let clerkClient = makeClientFor true "clerk" clerk.Holds
        let bobClient = makeClientFor true "bob" clerk.Holds

        // 1. JSON, CBOR, and $batch over the single Server.serveAll dispatcher.
        equal expect "JSON get" (Ok line) (now (Client.send clerkClient (Inventory.Calls.get { Sku = "A-1" })))

        equal expect "CBOR get" (Ok line) (now (Client.sendBinary clerkClient (Inventory.Calls.get { Sku = "A-1" })))

        equal
            expect
            "CBOR 204 put"
            (Ok())
            (now (Client.sendBinary clerkClient (Inventory.Calls.put { Line = line; Note = None })))

        let countCall = Inventory.Calls.count ()

        let countBody =
            match countCall.Body with
            | Ok b -> b
            | Error e -> failwithf "%A" e

        match
            now (
                Client.sendBatch clerkClient [
                    {
                        Method = countCall.Method
                        Body = countBody
                        Key = None
                    }
                ]
            )
        with
        | [ Ok(Some "7") ] -> ()
        | other -> expect (sprintf "unexpected batch reply: %A" other) false

        // 2. Job started on one RequestSession instance and watched on a distinct RequestSession instance for "clerk",
        //    while "bob" receives NotFound.
        let exportCall = Inventory.Calls.export ()

        match now (Client.startJob clerkClient None exportCall) with
        | Error e -> expect (sprintf "startJob failed: %A" e) false
        | Ok started ->
            let clerkStates = ResizeArray<Job<byte[]>>()

            equal
                expect
                "same-user fresh RequestSession watch succeeds"
                (Ok())
                (now (
                    Client.watch
                        clerkClient
                        exportCall.Method
                        exportCall.Read
                        started.Handle
                        (StreamStop())
                        clerkStates.Add
                ))

            equal
                expect
                "terminal job result"
                (Some(JobState.Succeeded [| 1uy; 2uy; 3uy |]))
                (clerkStates |> Seq.tryLast |> Option.map _.State)

            match
                now (Client.watch bobClient exportCall.Method exportCall.Read started.Handle (StreamStop()) ignore)
            with
            | Error(CallError.Rejected(Category.NotFound, _)) -> ()
            | other -> expect (sprintf "expected NotFound for bobClient watch, got %A" other) false

        // 3. Server abandonment on stream and watch delivers Error CallError.Cancelled to Client while watched job keeps running.
        use preCancelledStop = new System.Threading.CancellationTokenSource()
        preCancelledStop.Cancel()
        activeServerAbandon <- preCancelledStop.Token
        parkNextStream <- true

        let streamItems = ResizeArray<Types.StockLine>()

        equal
            expect
            "server-abandoned stream ends as Error CallError.Cancelled"
            (Error CallError.Cancelled)
            (now (
                Client.stream
                    clerkClient
                    (Inventory.Calls.watch { Filter = Types.Filter.All })
                    (StreamStop())
                    streamItems.Add
            ))

        parkNextJob <- true

        match now (Client.startJob clerkClient None exportCall) with
        | Error e -> expect (sprintf "parked startJob failed: %A" e) false
        | Ok parkedJob ->
            let abandonedWatchStates = ResizeArray<Job<byte[]>>()

            equal
                expect
                "server-abandoned watch ends as Error CallError.Cancelled"
                (Error CallError.Cancelled)
                (now (
                    Client.watch
                        clerkClient
                        exportCall.Method
                        exportCall.Read
                        parkedJob.Handle
                        (StreamStop())
                        abandonedWatchStates.Add
                ))

            activeServerAbandon <- System.Threading.CancellationToken.None
            finishParkedJob.Value()

            awaitSettled (fun () ->
                match now (jobs.Read parkedJob.Handle) with
                | Ok(Some r) when Job.isTerminal r.Snapshot.State -> Some()
                | _ -> None)

            let completedStates = ResizeArray<Job<byte[]>>()

            equal
                expect
                "job survived abandoned watch and finished Succeeded"
                (Ok())
                (now (
                    Client.watch
                        clerkClient
                        exportCall.Method
                        exportCall.Read
                        parkedJob.Handle
                        (StreamStop())
                        completedStates.Add
                ))

            equal
                expect
                "re-watched terminal state is Succeeded"
                (Some(JobState.Succeeded [| 1uy; 2uy; 3uy |]))
                (completedStates |> Seq.tryLast |> Option.map _.State)

        equal expect "zero faults across serveAll end-to-end run" 0 faults.Count

    case
        "end-to-end shared Client with dynamic per-call headers rotates caller and traceparent across all profiles and abandons non-200 streams"
    <| fun expect ->
        let mutable mintCounter = 0
        let seenAdmit = ResizeArray<string * string * string option>()
        let seenComplete = ResizeArray<string * string * string option>()
        let streamAbandons = ResizeArray<int * bool ref>()

        let allTable =
            match
                Server.registerProfiles
                    (Inventory.entries implementation)
                    (Inventory.jobs implementation)
                    (Inventory.streams implementation)
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs =
            JobMemory.store<string> (fun () ->
                mintCounter <- mintCounter + 1
                $"e2e-dyn-job-{mintCounter}")

        let admit (principal: string) (admission: Admission) : Async<AdmissionResult<string>> = async {
            let label =
                match admission.Kind with
                | AdmissionKind.Call _ -> MethodDescriptor.name admission.Method
                | AdmissionKind.Watch handle -> "watch:" + handle

            seenAdmit.Add(label, principal, admission.Traceparent)

            if principal = "denied" then
                return AdmissionResult.Refuse(CallError.Rejected(Category.Auth, "denied caller"))
            else
                return AdmissionResult.Run principal
        }

        let host =
            ServerHost.defaults (BodyLimit.Bytes 8192) admit
            |> ServerHost.withScheduleJob ServerHost.scheduleNow
            |> ServerHost.withComplete (fun principal admission _ -> async {
                let label =
                    match admission.Kind with
                    | AdmissionKind.Call _ -> MethodDescriptor.name admission.Method
                    | AdmissionKind.Watch handle -> "watch:" + handle

                seenComplete.Add(label, principal, admission.Traceparent)
            })

        let routeOf (url: string) = url.Substring(Base.Length + 1)

        let principalOf (headers: (string * string) list) : string =
            headers |> Headers.tryFind "X-Caller" |> Option.defaultValue "anonymous"

        let transport =
            { new IHttpTransport with
                member _.Send req = async {
                    let! answered =
                        Server.serveAll host jobs allTable (principalOf req.Headers) {
                            Method = req.Method
                            Route = routeOf req.Url
                            Headers = req.Headers
                            Body = req.Body |> Option.map Hash.utf8Bytes |> Option.defaultValue [||]
                        }

                    match answered with
                    | BinaryServerAnswer.Reply reply ->
                        return {
                            StatusCode = reply.Status
                            Headers = reply.Headers
                            Body = reply.Body |> Option.bind Utf8.decode |> Option.defaultValue ""
                        }
                    | BinaryServerAnswer.Streaming _ -> return failwith "unexpected non-text reply"
                }

                member _.Stream(_, _) = async { return failwith "unexpected text Stream" }

                member _.SendBytes req = async {
                    let! answered =
                        Server.serveAll host jobs allTable (principalOf req.Headers) {
                            Method = req.Method
                            Route = routeOf req.Url
                            Headers = req.Headers
                            Body = Option.defaultValue [||] req.Body
                        }

                    match answered with
                    | BinaryServerAnswer.Reply reply ->
                        return {
                            HttpByteResponse.StatusCode = reply.Status
                            Headers = reply.Headers
                            Body = Option.defaultValue [||] reply.Body
                        }
                    | BinaryServerAnswer.Streaming _ -> return failwith "unexpected streaming reply"
                }

                member _.StreamBytes req = async {
                    let! answered =
                        Server.serveAll host jobs allTable (principalOf req.Headers) {
                            Method = req.Method
                            Route = routeOf req.Url
                            Headers = req.Headers
                            Body = Option.defaultValue [||] req.Body
                        }

                    let abandoned = ref false

                    match answered with
                    | BinaryServerAnswer.Reply reply ->
                        streamAbandons.Add(reply.Status, abandoned)

                        let media =
                            reply.Headers |> Headers.tryFind "Content-Type" |> Option.defaultValue ""

                        let bytes = Option.defaultValue [||] reply.Body
                        return Subjects.streamResponse reply.Status media 8 bytes abandoned
                    | BinaryServerAnswer.Streaming reply ->
                        streamAbandons.Add(reply.Status, abandoned)

                        let media =
                            reply.Headers |> Headers.tryFind "Content-Type" |> Option.defaultValue ""

                        return Subjects.streamResponse reply.Status media 8 (Subjects.collected reply) abandoned
                }
            }

        let tp1 = "00-10000000000000000000000000000001-0000000000000001-01"
        let tp2 = "00-20000000000000000000000000000002-0000000000000002-01"
        let tp3 = "00-30000000000000000000000000000003-0000000000000003-01"
        let tp4 = "00-40000000000000000000000000000004-0000000000000004-01"
        let tp5 = "00-50000000000000000000000000000005-0000000000000005-01"
        let tp6 = "00-60000000000000000000000000000006-0000000000000006-01"
        let tp7 = "00-70000000000000000000000000000007-0000000000000007-01"

        let mutable currentCaller = "alice"
        let mutable currentTrace = tp1

        let sharedClient =
            {
                Client.create Base transport with
                    Headers = [
                        "X-Caller", "stale-static"
                        "Content-Type", "text/plain"
                        Negotiation.Header, "99"
                    ]
            }
            |> Client.withHeaderProvider (fun () -> async {
                return [
                    "X-Caller", currentCaller
                    "traceparent", currentTrace
                    "Content-Type", "application/xml"
                    "Accept", "text/plain"
                    "Fuaran-Rpc-Schema", "999"
                    "Fuaran-Rpc-Bogus", "ignored"
                ]
            })

        // 1. Unary JSON
        currentCaller <- "alice"
        currentTrace <- tp1
        equal expect "e2e dynamic unary" (Ok 7) (now (Client.send sharedClient (Inventory.Calls.count ())))

        // 2. Binary CBOR
        currentCaller <- "bob"
        currentTrace <- tp2

        equal
            expect
            "e2e dynamic binary"
            (Ok line)
            (now (Client.sendBinary sharedClient (Inventory.Calls.get { Sku = "A-1" })))

        // 3. Batch
        currentCaller <- "carol"
        currentTrace <- tp3
        let countCall = Inventory.Calls.count ()

        let countBody =
            match countCall.Body with
            | Ok b -> b
            | Error e -> failwithf "%A" e

        let batchOut =
            now (
                Client.sendBatch sharedClient [
                    {
                        Method = countCall.Method
                        Body = countBody
                        Key = None
                    }
                    {
                        Method = countCall.Method
                        Body = countBody
                        Key = None
                    }
                ]
            )

        equal expect "e2e dynamic batch" [ Ok(Some "7"); Ok(Some "7") ] batchOut

        // 4. Job start & 5. Watch (same principal owns job, different per-call traceparent!)
        currentCaller <- "dave"
        currentTrace <- tp4
        let exportCall = Inventory.Calls.export ()

        match now (Client.startJob sharedClient (Some "e2e-job-k1") exportCall) with
        | Error e -> expect (sprintf "e2e dynamic startJob failed: %A" e) false
        | Ok started ->
            currentTrace <- tp5
            let states = ResizeArray<Job<byte[]>>()

            equal
                expect
                "e2e dynamic watch"
                (Ok())
                (now (
                    Client.watch sharedClient exportCall.Method exportCall.Read started.Handle (StreamStop()) states.Add
                ))

            equal
                expect
                "e2e dynamic watch terminal state"
                (Some(JobState.Succeeded [| 1uy; 2uy; 3uy |]))
                (states |> Seq.tryLast |> Option.map _.State)

        // 6. Stream (200 ok -> not abandoned)
        currentCaller <- "erin"
        currentTrace <- tp6
        let items = ResizeArray<Types.StockLine>()

        equal
            expect
            "e2e dynamic stream"
            (Ok())
            (now (
                Client.stream
                    sharedClient
                    (Inventory.Calls.watch { Filter = Types.Filter.All })
                    (StreamStop())
                    items.Add
            ))

        equal expect "e2e dynamic stream delivered item" [ line ] (List.ofSeq items)

        // 7. Denied non-200 stream (403 Auth -> Abandon MUST be invoked)
        currentCaller <- "denied"
        currentTrace <- tp7

        match
            now (Client.stream sharedClient (Inventory.Calls.watch { Filter = Types.Filter.All }) (StreamStop()) ignore)
        with
        | Error(CallError.Rejected(Category.Auth, "denied caller")) -> ()
        | other -> expect (sprintf "expected Auth rejection for denied stream, got %A" other) false

        let expectedAdmit = [
            "Inventory.count", "alice", Some tp1
            "Inventory.get", "bob", Some tp2
            "Inventory.count", "carol", Some tp3
            "Inventory.count", "carol", Some tp3
            "Inventory.export", "dave", Some tp4
            "watch:e2e-dyn-job-1", "dave", Some tp5
            "Inventory.watch", "erin", Some tp6
            "Inventory.watch", "denied", Some tp7
        ]

        let expectedComplete =
            expectedAdmit
            |> List.filter (fun (label, principal, _) -> not (label.StartsWith "watch:") && principal <> "denied")

        equal
            expect
            "every profile reached ServerHost.Admit with exact rotated caller and traceparent"
            expectedAdmit
            (List.ofSeq seenAdmit)

        equal
            expect
            "every admitted profile reached ServerHost.Complete with exact rotated caller and traceparent"
            expectedComplete
            (List.ofSeq seenComplete)

        // Verify 200 watch & stream were NOT abandoned, while 403 denied stream WAS abandoned.
        equal
            expect
            "stream abandon states (watch 200, stream 200, denied stream 403)"
            [ 200, false; 200, false; 403, true ]
            (streamAbandons |> Seq.map (fun (s, r) -> s, r.Value) |> List.ofSeq)
]
