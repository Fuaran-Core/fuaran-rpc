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
                        match Request.write admission.Method admission.Arguments with
                        | Ok text ->
                            seen.Add(Hash.sha256HexOfBytes (Hash.utf8Bytes text), admission.Method.Document.Identity)
                        | Error reason -> failwith reason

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

        let jobs =
            JobStore<Principal>((fun () -> "jQ7xL2r9mWvBn4KtZp0sYd"), (fun start -> start ()))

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

        let jobs =
            JobStore<Principal>(
                (fun () ->
                    minted.Value <- minted.Value + 1
                    $"job-e2e-{minted.Value}"),
                (fun start -> start ())
            )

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
        jobs.Forget j3.Handle

        equal
            expect
            "forgetting the job wakes Client.watch with NotFound"
            (Error(CallError.Rejected(Category.NotFound, "no job is held under this handle")))
            (awaitSettled (fun () -> forgottenOutcome.Value))
]
