// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The client over the generated calls of the sample contract, against a scripted transport and a retry host whose
/// clock and sleep are virtual: how a call is framed, the one resend after `versionUnsupported` (section 7.4), which
/// outcomes a call is sent again on (section 5.7), and how a reply is read. Host-neutral: the Node runner compiles it
/// too.
module Fuaran.RPC.Conformance.Tests.ClientTests

open System
open Fuaran.Core
open Fuaran.RPC
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Conformance.Tests.Stock
open Fuaran.Transport
open Sample.Stock

/// What one attempt meets: a reply, or no reply at all.
type private Answer =
    | Reply of status: int * body: string
    | NoReply of message: string

/// A transport that answers from a script, one answer per request, and keeps every request it was sent.
type private Scripted(answers: Answer list) =
    let mutable remaining = answers
    let sent = ResizeArray<HttpRequest>()

    member _.Sent: HttpRequest list = List.ofSeq sent

    member _.Transport: IHttpTransport =
        HttpTransport.ofSend (fun request -> async {
            sent.Add request

            match remaining with
            | [] -> return failwith "the script has no answer left"
            | answer :: rest ->
                remaining <- rest

                match answer with
                | Reply(status, body) ->
                    return {
                        StatusCode = status
                        Headers = [ "Content-Type", "application/json" ]
                        Body = body
                    }
                | NoReply message -> return failwith message
        })

/// A retry host whose clock moves only when it sleeps, so a retried call finishes at once.
let private virtualHost (cancelled: unit -> bool) : RetryHost =
    let elapsed = ref TimeSpan.Zero

    {
        Clock = fun () -> elapsed.Value
        Sleep =
            fun wait -> async {
                elapsed.Value <- elapsed.Value + wait
                return true
            }
        Jitter = fun () -> 0.5
        IsCancelled = cancelled
    }

let private clientOver (script: Scripted) : Client = {
    Client.create "https://stock.test/rpc" script.Transport with
        Retry = virtualHost (fun () -> false)
        Headers = [ "Authorization", "Bearer clerk" ]
}

let private envelope (e: CallError) : string =
    match Envelope.write e with
    | Ok text -> text
    | Error reason -> failwith reason

let private versions (script: Scripted) : string list =
    script.Sent
    |> List.collect (fun r -> r.Headers |> List.filter (fun (n, _) -> n = Negotiation.Header) |> List.map snd)

let private get: Call<Types.StockLine> =
    Inventory.Calls.get ({ Sku = "A-1" }: Types.InventoryGetArguments)

let private reserve: Call<Types.Reservation> =
    Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 2 }: Types.InventoryReserveArguments)

let private count: Call<int> = Inventory.Calls.count ()

let private unsupported (requested: int) (served: int list) =
    Reply(400, envelope (CallError.VersionUnsupported(Some requested, served)))

let private sendOver (answers: Answer list) (call: Call<'R>) : Scripted * Result<'R, CallError> =
    let script = Scripted answers
    script, now (Client.send (clientOver script) call)

/// A call as an item of a batch, its method read as one whose contract declares `alone` or does not.
let private item (call: Call<'R>) (alone: bool) : BatchItem = {
    Method = { call.Method with Alone = alone }
    Body =
        match call.Body with
        | Ok body -> body
        | Error e -> failwithf "the call has no body: %A" e
    Key = None
}

/// The same, carrying a key.
let private keyed (call: Call<'R>) (alone: bool) (key: string) : BatchItem = { item call alone with Key = Some key }

/// Whether an outcome is the refusal of a key sent nowhere: `Decode`, subject `Arguments`, code `OutOfRange`.
let private isKeyRefusal (expect: string -> bool -> unit) (what: string) (reply: CallReply) : unit =
    match reply with
    | Error(CallError.Decode(DecodeSubject.Arguments, [ e ])) when e.Code = DecodeCode.OutOfRange -> ()
    | other -> expect (sprintf "%s answered %A" what other) false

let private sentUrls (script: Scripted) : string list = script.Sent |> List.map _.Url

/// The keys of the first batch the script was sent, in order.
let private batchKeys (script: Scripted) : string list =
    match script.Sent with
    | request :: _ ->
        match Batch.read (Option.defaultValue "" request.Body) with
        | Ok calls -> calls |> List.choose _.Key
        | Error e -> failwithf "the batch did not read: %A" e
    | [] -> []

let private batchReply (replies: CallReply list) : Answer =
    match Batch.writeReplies replies with
    | Ok text -> Reply(200, text)
    | Error reason -> failwith reason

let cases: Case list = [
    case "a call of a method declared alone is sent alone, never in a batch, and its outcome keeps its place"
    <| fun expect ->
        let script = Scripted [ batchReply [ Ok(Some "2"); Ok(Some "3") ]; Reply(200, "7") ]

        let replies =
            now (Client.sendBatch (clientOver script) [ item count false; item count true; item count false ])

        equal
            expect
            "the requests: the batch of the others, then the call sent alone"
            [ "https://stock.test/rpc/$batch"; "https://stock.test/rpc/Inventory/count" ]
            (script.Sent |> List.map _.Url)

        equal expect "each outcome in its call's place" [ Ok(Some "2"); Ok(Some "7"); Ok(Some "3") ] replies

    case "a lone call or a call declared alone with a key not of the form of section 11.4 is refused unsent"
    <| fun expect ->
        let lone = Scripted []

        match now (Client.sendBatch (clientOver lone) [ keyed count false "not a key" ]) with
        | [ refused ] -> isKeyRefusal expect "the lone call" refused
        | other -> expect (sprintf "answered %A" other) false

        equal expect "requests sent for the lone call" 0 (List.length lone.Sent)

        let script = Scripted [ batchReply [ Ok(Some "2"); Ok(Some "3") ] ]

        let replies =
            now (
                Client.sendBatch (clientOver script) [
                    item count false
                    keyed count true "not a key"
                    item count false
                ]
            )

        equal expect "the requests: the batch of the others only" [ "https://stock.test/rpc/$batch" ] (sentUrls script)

        match replies with
        | [ first; refused; third ] ->
            equal expect "the others' outcomes in their places" [ Ok(Some "2"); Ok(Some "3") ] [ first; third ]
            isKeyRefusal expect "the alone call" refused
        | other -> expect (sprintf "answered %A" other) false

    case "in a batch, only the call whose key is not of the form of section 11.4 is refused; the rest are sent"
    <| fun expect ->
        let script = Scripted [ batchReply [ Ok(Some "1"); Ok(Some "3") ] ]

        let replies =
            now (
                Client.sendBatch (clientOver script) [
                    keyed count false "k-1"
                    keyed count false "not a key"
                    keyed count false "k-3"
                ]
            )

        equal expect "the requests: one batch" [ "https://stock.test/rpc/$batch" ] (sentUrls script)
        equal expect "the batch's keys" [ "k-1"; "k-3" ] (batchKeys script)

        match replies with
        | [ first; refused; third ] ->
            equal expect "the others' outcomes in their places" [ Ok(Some "1"); Ok(Some "3") ] [ first; third ]
            isKeyRefusal expect "the malformed key" refused
        | other -> expect (sprintf "answered %A" other) false

    case "a key repeated in one batch is refused unsent on every call after the first that carries it (section 11.4)"
    <| fun expect ->
        let script = Scripted [ batchReply [ Ok(Some "1"); Ok(Some "3") ] ]

        let replies =
            now (
                Client.sendBatch (clientOver script) [
                    keyed count false "same"
                    keyed count false "same"
                    keyed count false "other"
                ]
            )

        equal expect "the requests: one batch" [ "https://stock.test/rpc/$batch" ] (sentUrls script)
        equal expect "the batch's keys" [ "same"; "other" ] (batchKeys script)

        match replies with
        | [ first; repeated; third ] ->
            equal expect "the others' outcomes in their places" [ Ok(Some "1"); Ok(Some "3") ] [ first; third ]
            isKeyRefusal expect "the repeated key" repeated
        | other -> expect (sprintf "answered %A" other) false

        let across = Scripted [ Reply(200, "1") ]

        let replies =
            now (Client.sendBatch (clientOver across) [ keyed count false "same"; keyed count true "same" ])

        equal expect "a key repeated on a call declared alone: one request" 1 (List.length across.Sent)

        match replies with
        | [ first; repeated ] ->
            equal expect "the first is sent" (Ok(Some "1")) first
            isKeyRefusal expect "the call declared alone with the repeated key" repeated
        | other -> expect (sprintf "answered %A" other) false

    case "a call is framed as section 5.2 says"
    <| fun expect ->
        let script, outcome = sendOver [ Reply(200, lineText) ] get
        equal expect "the outcome" (Ok line) outcome

        match script.Sent with
        | [ request ] ->
            equal expect "the method" "POST" request.Method
            equal expect "the URL" "https://stock.test/rpc/Inventory/get" request.Url
            equal expect "the body" (Some """{"sku":"A-1"}""") request.Body

            equal
                expect
                "the header fields"
                [
                    "Authorization", "Bearer clerk"
                    "Content-Type", "application/json"
                    Negotiation.Header, "2"
                    "Accept", "application/json"
                ]
                request.Headers
        | sent -> expect $"{List.length sent} requests were sent" false

    case "after versionUnsupported the call is sent once more, under the greatest version both sides hold"
    <| fun expect ->
        let script, outcome = sendOver [ unsupported 2 [ 1; 7 ]; Reply(200, lineText) ] get
        equal expect "the outcome" (Ok line) outcome
        equal expect "the versions sent" [ "2"; "1" ] (versions script)

    case "a second versionUnsupported is the outcome: the call is sent twice, never a third time"
    <| fun expect ->
        let script, outcome =
            sendOver [ unsupported 2 [ 1 ]; unsupported 1 [ 2 ]; Reply(200, lineText) ] get

        equal expect "the outcome" (Error(CallError.VersionUnsupported(Some 1, [ 2 ]))) outcome
        equal expect "the versions sent" [ "2"; "1" ] (versions script)

    case "with no version both sides hold, versionUnsupported is the outcome and nothing is sent again"
    <| fun expect ->
        let script, outcome = sendOver [ unsupported 2 [ 3 ]; Reply(200, lineText) ] get
        equal expect "the outcome" (Error(CallError.VersionUnsupported(Some 2, [ 3 ]))) outcome
        equal expect "the versions sent" [ "2" ] (versions script)

        // The served set names only the version already sent: nothing new to send.
        let script, outcome = sendOver [ unsupported 2 [ 2 ]; Reply(200, lineText) ] get
        equal expect "a served set of the version sent" (Error(CallError.VersionUnsupported(Some 2, [ 2 ]))) outcome
        equal expect "the versions sent again" [ "2" ] (versions script)

    case "an unknown outcome is sent again only for a method declared idempotent"
    <| fun expect ->
        let unavailable = Reply(503, "upstream is restarting")

        let script, outcome =
            sendOver [ unavailable; NoReply "connection reset"; Reply(200, lineText) ] get

        equal expect "get, idempotent: the outcome" (Ok line) outcome
        equal expect "get, idempotent: the attempts" 3 (List.length script.Sent)

        let script, outcome = sendOver [ unavailable; Reply(200, "7") ] count

        equal
            expect
            "count: the outcome"
            (Error(CallError.Transport("a reply with status 503 that is not an error envelope", Some 503)))
            outcome

        equal expect "count: the attempts" 1 (List.length script.Sent)

        let script, outcome = sendOver [ NoReply "connection reset"; Reply(200, "7") ] count

        match outcome with
        | Error(CallError.Transport(_, None)) -> ()
        | other -> expect (sprintf "count, no reply: answered %A" other) false

        equal expect "count, no reply: the attempts" 1 (List.length script.Sent)

        let cancelledByServer = Reply(503, envelope CallError.Cancelled)
        let script, outcome = sendOver [ cancelledByServer; Reply(200, lineText) ] get
        equal expect "get, cancelled by the server: the outcome" (Ok line) outcome
        equal expect "get, cancelled by the server: the attempts" 2 (List.length script.Sent)

    case "a known outcome is never sent again, whatever the method declares"
    <| fun expect ->
        for e in
            [
                CallError.Rejected(Category.System, "the store is down")
                CallError.Rejected(Category.RateLimit 30, "thirty a minute")
                CallError.Rejected(Category.NotFound, "no such stock line")
            ] do
            let status = CallError.defaultStatus e |> Option.defaultValue 500

            let script, outcome =
                sendOver [ Reply(status, envelope e); Reply(200, lineText) ] get

            equal expect (sprintf "%A: the outcome" e) (Error e) outcome
            equal expect (sprintf "%A: the attempts" e) 1 (List.length script.Sent)

    case "the envelope decides whether a call is sent again, never the status it came with"
    <| fun expect ->
        // Section 6.8 lets a host send an envelope with another status, and section 5.5 forbids deciding on the status
        // what the envelope decides: an outcome the envelope leaves unknown is sent again, whatever its status.
        for status, e in
            [
                400, CallError.Cancelled
                409, CallError.Transport("the warehouse did not answer", None)
            ] do
            let script, outcome =
                sendOver [ Reply(status, envelope e); Reply(200, lineText) ] get

            equal expect (sprintf "get, %A with status %d: the outcome" e status) (Ok line) outcome
            equal expect (sprintf "get, %A with status %d: the attempts" e status) 2 (List.length script.Sent)

        // And an outcome the envelope says is known is the outcome, whatever its status.
        for status, e in
            [
                503, CallError.Rejected(Category.System, "the store is down")
                502, CallError.Declined "only 3 on hand"
            ] do
            let script, outcome =
                sendOver [ Reply(status, envelope e); Reply(200, lineText) ] get

            equal expect (sprintf "get, %A with status %d: the outcome" e status) (Error e) outcome
            equal expect (sprintf "get, %A with status %d: the attempts" e status) 1 (List.length script.Sent)

    case "the client's classification reads the envelope, and the status only where there is none"
    <| fun expect ->
        let reply (status: int) (headers: (string * string) list) (body: string) : HttpResponse = {
            StatusCode = status
            Headers = headers
            Body = body
        }

        let cancelled = reply 503 [ "Retry-After", "7" ] (envelope CallError.Cancelled)

        equal
            expect
            "cancelled by the server, with its retry-after"
            (TransportError.Transient(cancelled, Some(TimeSpan.FromSeconds 7.0)))
            (Client.classify cancelled)

        let system =
            reply 500 [] (envelope (CallError.Rejected(Category.System, "the store is down")))

        equal expect "rejected, system" (TransportError.Permanent system) (Client.classify system)

        let limited =
            reply 429 [ "Retry-After", "30" ] (envelope (CallError.Rejected(Category.RateLimit 30, "thirty a minute")))

        equal expect "rejected, rateLimit: the outcome" (TransportError.Permanent limited) (Client.classify limited)

        let page = reply 503 [] "<html>restarting</html>"
        equal expect "no envelope, status 503" (TransportError.Transient(page, None)) (Client.classify page)
        let missing = reply 404 [] "<html>no such page</html>"
        equal expect "no envelope, status 404" (TransportError.Permanent missing) (Client.classify missing)
        let budget = reply 429 [ TransportError.RefusedHeader, "1" ] "quota spent"
        equal expect "an outbound budget's refusal" (TransportError.Refused "quota spent") (Client.classify budget)

    case "a stream is never sent again, whatever its reply"
    <| fun expect ->
        let opened = ref 0

        let transport =
            { new IHttpTransport with
                member _.Send _ = async { return failwith "a stream was sent whole" }

                member _.Stream(_, _) = async { return failwith "a stream was sent as text" }

                member _.SendBytes _ = async { return failwith "a stream was sent whole" }

                member _.StreamBytes _ = async {
                    opened.Value <- opened.Value + 1
                    let body = ref (Some(Hash.utf8Bytes (envelope CallError.Cancelled)))

                    return {
                        HttpByteStream.StatusCode = 503
                        Headers = [ "Content-Type", "application/json" ]
                        Next =
                            fun () -> async {
                                let piece = body.Value
                                body.Value <- None
                                return piece
                            }
                        Abandon = ignore
                    }
                }
            }

        let client = {
            Client.create "https://stock.test/rpc" transport with
                Retry = virtualHost (fun () -> false)
        }

        let outcome =
            now (Client.stream client (Inventory.Calls.watch { Filter = Types.Filter.All }) (StreamStop()) ignore)

        equal expect "the outcome: the envelope" (Error CallError.Cancelled) outcome
        equal expect "the requests" 1 opened.Value

    case "a reply this binding did not write is transport with the reply's status"
    <| fun expect ->
        let _, outcome = sendOver [ Reply(404, "<html>no such page</html>") ] reserve

        equal
            expect
            "the outcome"
            (Error(CallError.Transport("a reply with status 404 that is not an error envelope", Some 404)))
            outcome

        let declined = CallError.Declined "only 3 on hand"
        let _, outcome = sendOver [ Reply(422, envelope declined) ] reserve
        equal expect "an envelope is the outcome" (Error declined) outcome

    case "a 204 completes a method that answers nothing, and is a decode of the reply for one that answers a value"
    <| fun expect ->
        let put =
            Inventory.Calls.put ({ Line = line; Note = None }: Types.InventoryPutArguments)

        let _, outcome = sendOver [ Reply(204, "") ] put
        equal expect "put" (Ok()) outcome

        let _, outcome = sendOver [ Reply(204, "") ] get

        match outcome with
        | Error(CallError.Decode(DecodeSubject.Reply, _)) -> ()
        | other -> expect (sprintf "get answered %A" other) false

        let _, outcome = sendOver [ Reply(200, "") ] get

        match outcome with
        | Error(CallError.Decode(DecodeSubject.Reply, _)) -> ()
        | other -> expect (sprintf "an empty 200 answered %A" other) false

    case "arguments that cannot be written end the call unsent"
    <| fun expect ->
        let tooMany =
            Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 5000 }: Types.InventoryReserveArguments)

        let script, outcome = sendOver [ Reply(200, "{}") ] tooMany

        match outcome with
        | Error(CallError.Decode(DecodeSubject.Arguments, _)) -> ()
        | other -> expect (sprintf "answered %A" other) false

        equal expect "requests sent" 0 (List.length script.Sent)

    case "a call the caller cancels is cancelled, and is not sent again"
    <| fun expect ->
        let script = Scripted [ Reply(503, "upstream is restarting"); Reply(200, lineText) ]
        let cancel = ref false

        let client = {
            clientOver script with
                Retry = {
                    virtualHost (fun () -> cancel.Value) with
                        Sleep =
                            fun _ -> async {
                                cancel.Value <- true
                                return false
                            }
                }
        }

        equal expect "the outcome" (Error CallError.Cancelled) (now (Client.send client get))
        equal expect "the attempts" 1 (List.length script.Sent)

    case "a job started with a key not of the form of section 11.4 is refused unsent, and a key of that form is sent"
    <| fun expect ->
        let script = Scripted []

        match now (Client.startJob (clientOver script) (Some "not a key") (Inventory.Calls.export ())) with
        | Error(CallError.Decode(DecodeSubject.Arguments, _)) -> ()
        | other -> expect (sprintf "a malformed key answered %A" other) false

        equal expect "requests sent with a malformed key" 0 (List.length script.Sent)

        let keyed = Scripted [ NoReply "the network is down" ]

        now (Client.startJob (clientOver keyed) (Some "job-1") (Inventory.Calls.export ()))
        |> ignore

        equal
            expect
            "the key, in its field"
            [ Some "job-1" ]
            (keyed.Sent
             |> List.map (fun r -> r.Headers |> List.tryFind (fun (n, _) -> n = Batch.KeyHeader) |> Option.map snd))

    case
        "Client.MaxFrameBytes abandons an oversized stream frame immediately without reading further chunks, and admits it when raised"
    <| fun expect ->
        let bigLabel = System.String('L', 4096)

        let itemJson =
            sprintf """{"bins":[],"label":"%s","onHand":1,"sku":"A-1","status":"Available","unitPrice":"1"}""" bigLabel

        let itemFrame =
            match
                Stream.itemValue itemJson
                |> Result.bind (fun v -> Stream.writeFrame 0 (Frame.Item v))
            with
            | Ok bytes -> bytes
            | Error e -> failwith e

        let endFrame =
            match Stream.writeFrame 1 Frame.End with
            | Ok bytes -> bytes
            | Error e -> failwith e

        let firstChunk = Array.sub itemFrame 0 1024
        let secondChunk = Array.sub itemFrame 1024 1024

        let restChunk =
            Array.append (Array.sub itemFrame 2048 (itemFrame.Length - 2048)) endFrame

        let makeTransport (pulled: int ref) (abandoned: bool ref) =
            { new IHttpTransport with
                member _.Send _ = async { return failwith "stream called Send" }
                member _.Stream(_, _) = async { return failwith "stream called Stream" }
                member _.SendBytes _ = async { return failwith "stream called SendBytes" }

                member _.StreamBytes _ = async {
                    let chunks = [| firstChunk; secondChunk; restChunk |]
                    let idx = ref 0

                    return {
                        HttpByteStream.StatusCode = 200
                        Headers = [ "Content-Type", "application/json-seq" ]
                        Next =
                            fun () -> async {
                                if idx.Value >= chunks.Length then
                                    return None
                                else
                                    let c = chunks.[idx.Value]
                                    idx.Value <- idx.Value + 1
                                    pulled.Value <- pulled.Value + 1
                                    return Some c
                            }
                        Abandon = fun () -> abandoned.Value <- true
                    }
                }
            }

        // Default MaxFrameBytes is 4 MB; lowering to 1500 bytes refuses on chunk 2 without pulling chunk 3.
        let pulledTight = ref 0
        let abandonedTight = ref false

        let baseClient =
            Client.create "https://stock.test/rpc" (makeTransport pulledTight abandonedTight)

        equal expect "default Client.MaxFrameBytes" Stream.DefaultMaxFrameBytes baseClient.MaxFrameBytes

        let tightClient = Client.withMaxFrameBytes 1500 baseClient
        let tightDelivered = ResizeArray<Types.StockLine>()

        match
            now (
                Client.stream
                    tightClient
                    (Inventory.Calls.watch { Filter = Types.Filter.All })
                    (StreamStop())
                    tightDelivered.Add
            )
        with
        | Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])) ->
            equal expect "refusal code" DecodeCode.LimitExceeded refusal.Code
            equal expect "refusal path" [ PathSegment.Index 0 ] refusal.Path
        | other -> expect (sprintf "expected LimitExceeded reply decode error, got %A" other) false

        equal expect "abandoned immediately" true abandonedTight.Value
        equal expect "stopped pulling chunks as soon as limit was exceeded" 2 pulledTight.Value
        equal expect "no item delivered" 0 tightDelivered.Count

        // Raising MaxFrameBytes admits the larger frame and completes cleanly.
        let pulledWide = ref 0
        let abandonedWide = ref false

        let wideClient = {
            Client.create "https://stock.test/rpc" (makeTransport pulledWide abandonedWide) with
                MaxFrameBytes = 8192
        }

        let wideDelivered = ResizeArray<Types.StockLine>()

        equal
            expect
            "stream succeeds when MaxFrameBytes is raised"
            (Ok())
            (now (
                Client.stream
                    wideClient
                    (Inventory.Calls.watch { Filter = Types.Filter.All })
                    (StreamStop())
                    wideDelivered.Add
            ))

        equal expect "item delivered" [ Some bigLabel ] (wideDelivered |> Seq.map _.Label |> List.ofSeq)
        equal expect "not abandoned on success" false abandonedWide.Value

        // Client.watch enforces client.MaxFrameBytes through the same path.
        let pulledWatch = ref 0
        let abandonedWatch = ref false

        let tightWatch =
            Client.withMaxFrameBytes
                1500
                (Client.create "https://stock.test/rpc" (makeTransport pulledWatch abandonedWatch))

        let exportCall = Inventory.Calls.export ()

        match now (Client.watch tightWatch exportCall.Method exportCall.Read "job-1" (StreamStop()) ignore) with
        | Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])) ->
            equal expect "watch refusal code" DecodeCode.LimitExceeded refusal.Code
        | other -> expect (sprintf "expected watch LimitExceeded refusal, got %A" other) false

        equal expect "watch abandoned immediately" true abandonedWatch.Value
        equal expect "watch stopped pulling chunks" 2 pulledWatch.Value

    case
        "Client.withTraceparent attaches a validated traceparent header, replaces an existing one, and refuses invalid text"
    <| fun expect ->
        let tp1 = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
        let tp2 = "00-11111111111111111111111111111111-2222222222222222-00"

        let script = Scripted [ Reply(200, "7"); Reply(200, "7") ]

        let baseClient = {
            clientOver script with
                Headers = [ "Authorization", "Bearer tok" ]
        }

        // Valid traceparent attaches header while preserving existing headers.
        let traced =
            match Client.withTraceparent tp1 baseClient with
            | Ok c -> c
            | Error reason -> failwith $"expected Ok, got Error {reason}"

        equal
            expect
            "headers keep Authorization and add traceparent"
            [ "Authorization", "Bearer tok"; Trace.Header, tp1 ]
            traced.Headers

        // Every request builder carries the traceparent header.
        let reqSingle = Client.request traced Inventory.Methods.count.Method 2 "{}"
        equal expect "single request carries traceparent" (Some tp1) (Trace.tryFromHeaders reqSingle.Headers)

        let reqBinary = Client.binaryRequest traced Inventory.Methods.count.Method 2 [||]
        equal expect "binary request carries traceparent" (Some tp1) (Trace.tryFromHeaders reqBinary.Headers)

        match
            Client.batchRequest traced [
                {
                    Method = "Inventory.count"
                    Schema = 2
                    Arguments = JObj []
                    Key = None
                }
            ]
        with
        | Ok reqBatch ->
            equal expect "batch request carries traceparent" (Some tp1) (Trace.tryFromHeaders reqBatch.Headers)
        | Error reason -> expect $"expected batchRequest Ok, got {reason}" false

        let reqStream =
            Client.streamRequest traced Inventory.Methods.watch.Method 2 """{"filter":{"$type":"All"}}"""

        equal expect "stream request carries traceparent" (Some tp1) (Trace.tryFromHeaders reqStream.Headers)

        match Client.watchRequest traced "job-1" with
        | Ok reqWatch ->
            equal expect "watch request carries traceparent" (Some tp1) (Trace.tryFromHeaders reqWatch.Headers)
        | Error reason -> expect $"expected watchRequest Ok, got {reason}" false

        // Sending a call puts the exact traceparent header on the wire.
        equal expect "send with traceparent succeeds" (Ok 7) (now (Client.send traced (Inventory.Calls.count ())))

        match script.Sent with
        | [ sent ] ->
            equal
                expect
                "sent request has exactly one traceparent header"
                [ tp1 ]
                (sent.Headers
                 |> List.filter (fun (n, _) -> String.Equals(n, Trace.Header, StringComparison.OrdinalIgnoreCase))
                 |> List.map snd)
        | other -> expect $"expected 1 sent request, got {other.Length}" false

        // Calling withTraceparent again (even over mixed-case existing header) replaces rather than duplicates.
        let mixedExisting = {
            baseClient with
                Headers = [ "Authorization", "Bearer tok"; "Traceparent", tp1; "X-Other", "1" ]
        }

        let replaced =
            match Client.withTraceparent tp2 mixedExisting with
            | Ok c -> c
            | Error reason -> failwith $"expected replacement Ok, got Error {reason}"

        equal
            expect
            "replaced headers have no duplicate traceparent"
            [ "Authorization", "Bearer tok"; "X-Other", "1"; Trace.Header, tp2 ]
            replaced.Headers

        equal expect "send after replace succeeds" (Ok 7) (now (Client.send replaced (Inventory.Calls.count ())))

        match script.Sent with
        | [ _; sent2 ] ->
            equal expect "second sent request carries tp2 only" (Some tp2) (Trace.tryFromHeaders sent2.Headers)
        | other -> expect $"expected 2 sent requests, got {other.Length}" false

        // Every malformed class is refused cleanly with Error without throwing.
        let invalidValues = [
            "empty", ""
            "null", Unchecked.defaultof<string>
            "short", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-0"
            "long", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-010"
            "uppercase", "00-4BF92F3577B34DA6A3CE929D0E0E4736-00f067aa0ba902b7-01"
            "version ff", "ff-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "version 01", "01-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "all-zero trace id", "00-00000000000000000000000000000000-00f067aa0ba902b7-01"
            "all-zero parent id", "00-4bf92f3577b34da6a3ce929d0e0e4736-0000000000000000-01"
            "whitespace padded", " " + tp1
            "wrong delimiter", "00_4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "non-hex", "00-4bf92f3577b34da6g3ce929d0e0e4736-00f067aa0ba902b7-01"
        ]

        for label, bad in invalidValues do
            match Client.withTraceparent bad baseClient with
            | Error msg -> expect $"error message non-empty ({label})" (msg.Length > 0)
            | Ok _ -> expect $"expected Error for invalid traceparent ({label})" false
]
