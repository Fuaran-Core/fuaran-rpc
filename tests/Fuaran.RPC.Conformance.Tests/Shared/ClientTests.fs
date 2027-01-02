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

    case
        "Client.withHeaderProvider and Client.withDynamicHeaders rotate headers and validated traceparent across all profiles without duplicating protocol headers"
    <| fun expect ->
        let tpStatic = "00-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-1111111111111111-01"
        let tp1 = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
        let tp2 = "00-11111111111111111111111111111111-2222222222222222-00"
        let tp3 = "00-22222222222222222222222222222222-3333333333333333-01"
        let tp4 = "00-33333333333333333333333333333333-4444444444444444-01"
        let tp5 = "00-44444444444444444444444444444444-5555555555555555-01"
        let tp6 = "00-55555555555555555555555555555555-6666666666666666-01"
        let tp7 = "00-66666666666666666666666666666666-7777777777777777-01"

        let headerValues (name: string) (headers: (string * string) list) : string list =
            headers
            |> List.filter (fun (k, _) -> String.Equals(k, name, StringComparison.OrdinalIgnoreCase))
            |> List.map snd

        let sentText = ResizeArray<HttpRequest>()
        let sentBytes = ResizeArray<HttpByteRequest>()
        let sentStreams = ResizeArray<HttpByteRequest>()
        let mutable nextTextAnswers: Answer list = []
        let mutable nextByteAnswers: (int * (string * string) list * byte[]) list = []
        let mutable nextStreamAnswers: (int * string * byte[]) list = []

        let transport =
            { new IHttpTransport with
                member _.Send req = async {
                    sentText.Add req

                    match nextTextAnswers with
                    | [] -> return failwith "no text answer left"
                    | Reply(status, body) :: rest ->
                        nextTextAnswers <- rest

                        return {
                            StatusCode = status
                            Headers = [ "Content-Type", "application/json" ]
                            Body = body
                        }
                    | NoReply msg :: rest ->
                        nextTextAnswers <- rest
                        return failwith msg
                }

                member _.Stream(_, _) = async { return failwith "unexpected text Stream" }

                member _.SendBytes req = async {
                    sentBytes.Add req

                    match nextByteAnswers with
                    | [] -> return failwith "no byte answer left"
                    | (status, headers, body) :: rest ->
                        nextByteAnswers <- rest

                        return {
                            HttpByteResponse.StatusCode = status
                            Headers = headers
                            Body = body
                        }
                }

                member _.StreamBytes req = async {
                    sentStreams.Add req

                    match nextStreamAnswers with
                    | [] -> return failwith "no stream answer left"
                    | (status, media, body) :: rest ->
                        nextStreamAnswers <- rest
                        let delivered = ref false

                        return {
                            HttpByteStream.StatusCode = status
                            Headers = [ "Content-Type", media ]
                            Next =
                                fun () -> async {
                                    if delivered.Value then
                                        return None
                                    else
                                        delivered.Value <- true
                                        return Some body
                                }
                            Abandon = ignore
                        }
                }
            }

        let mutable providerCalls = 0
        let mutable currentToken = "tok-0"
        let mutable currentTrace = tp1

        let sharedClient =
            {
                Client.create "https://stock.test/rpc" transport with
                    Retry = virtualHost (fun () -> false)
                    Headers = [
                        "Authorization", "Bearer static-old"
                        "X-Static", "keep-me"
                        "Content-Type", "text/plain"
                        "Accept", "text/html"
                        Negotiation.Header, "99"
                        "Fuaran-Rpc-Custom", "static-forbidden"
                        Batch.KeyHeader, "static-leaked-key"
                        Trace.Header, tpStatic
                    ]
            }
            |> Client.withHeaderProvider (fun () -> async {
                providerCalls <- providerCalls + 1

                return [
                    "authorization", $"Bearer {currentToken}"
                    "x-call-seq", string providerCalls
                    "Content-Type", "application/xml"
                    "accept", "text/plain"
                    "fuaran-rpc-schema", "42"
                    "Fuaran-Rpc-Extra", "dynamic-forbidden"
                    "fuaran-rpc-idempotency-key", "dynamic-key"
                    "Traceparent", currentTrace
                ]
            })

        // 1. Unary send with retry + versionUnsupported resend invokes provider ONCE per logical call,
        // deduplicates Authorization/traceparent/idempotency-key, and strips reserved headers.
        currentToken <- "tok-1"
        currentTrace <- tp1
        nextTextAnswers <- [ Reply(503, "retrying"); unsupported 2 [ 1 ]; Reply(200, lineText) ]
        equal expect "unary send 1 succeeds" (Ok line) (now (Client.send sharedClient get))
        equal expect "provider invoked once across retry and resend" 1 providerCalls
        equal expect "unary send 1 made 3 wire attempts" 3 sentText.Count

        for req in sentText do
            equal
                expect
                "unary 1 Authorization overridden"
                [ "Bearer tok-1" ]
                (headerValues "Authorization" req.Headers)

            equal expect "unary 1 X-Static preserved" [ "keep-me" ] (headerValues "X-Static" req.Headers)
            equal expect "unary 1 traceparent" [ tp1 ] (headerValues Trace.Header req.Headers)
            equal expect "unary 1 single Content-Type" [ "application/json" ] (headerValues "Content-Type" req.Headers)
            equal expect "unary 1 single Accept" [ "application/json" ] (headerValues "Accept" req.Headers)
            equal expect "unary 1 single schema header" 1 (headerValues Negotiation.Header req.Headers).Length
            equal expect "unary 1 custom Fuaran-Rpc-* stripped" [] (headerValues "Fuaran-Rpc-Custom" req.Headers)
            equal expect "unary 1 dynamic Fuaran-Rpc-Extra stripped" [] (headerValues "Fuaran-Rpc-Extra" req.Headers)
            // Unary send preserves a single deduplicated idempotency key (dynamic overrides static).
            equal
                expect
                "unary 1 single deduplicated idempotency key"
                [ "dynamic-key" ]
                (headerValues Batch.KeyHeader req.Headers)

        // Second unary call rotates token and traceparent on the same shared Client.
        currentToken <- "tok-2"
        currentTrace <- tp2
        nextTextAnswers <- [ Reply(200, "7") ]
        equal expect "unary send 2 succeeds" (Ok 7) (now (Client.send sharedClient count))
        equal expect "provider invoked once more for unary 2" 2 providerCalls
        let unary2 = sentText.[3]
        equal expect "unary 2 rotated Authorization" [ "Bearer tok-2" ] (headerValues "Authorization" unary2.Headers)
        equal expect "unary 2 rotated traceparent" [ tp2 ] (headerValues Trace.Header unary2.Headers)

        // 2. Binary send (including 415 fallback to JSON) invokes provider ONCE and never duplicates protocol headers.
        currentToken <- "tok-3"
        currentTrace <- tp3

        let cbor7 =
            match Reply.binaryOfText count.Method "7" with
            | Ok b -> b
            | Error e -> failwithf "%A" e

        nextByteAnswers <- [ 200, [ "Content-Type", Encoding.mediaType Encoding.Binary ], cbor7 ]
        equal expect "binary send succeeds" (Ok 7) (now (Client.sendBinary sharedClient count))
        equal expect "provider invoked once for binary" 3 providerCalls
        let binReq = sentBytes.[0]
        equal expect "binary Authorization" [ "Bearer tok-3" ] (headerValues "Authorization" binReq.Headers)
        equal expect "binary traceparent" [ tp3 ] (headerValues Trace.Header binReq.Headers)

        equal
            expect
            "binary single Content-Type"
            [ Encoding.mediaType Encoding.Binary ]
            (headerValues "Content-Type" binReq.Headers)

        equal
            expect
            "binary single Accept"
            [ Encoding.mediaType Encoding.Binary ]
            (headerValues "Accept" binReq.Headers)

        equal expect "binary single schema" [ "2" ] (headerValues Negotiation.Header binReq.Headers)
        equal expect "binary Fuaran-Rpc-Custom stripped" [] (headerValues "Fuaran-Rpc-Custom" binReq.Headers)

        // Binary 415 fallback to JSON must NOT invoke provider a second time.
        currentToken <- "tok-3b"
        currentTrace <- tp3

        let user415 =
            Hash.utf8Bytes (envelope (CallError.Rejected(Category.User, "no binary")))

        nextByteAnswers <- [ 415, [ "Content-Type", "application/json" ], user415 ]
        nextTextAnswers <- [ Reply(200, "7") ]
        equal expect "binary 415 fallback succeeds" (Ok 7) (now (Client.sendBinary sharedClient count))
        equal expect "provider invoked once across binary+JSON fallback" 4 providerCalls
        let fallbackReq = sentText.[sentText.Count - 1]

        equal
            expect
            "fallback carries same token"
            [ "Bearer tok-3b" ]
            (headerValues "Authorization" fallbackReq.Headers)

        // 3. Batch send ($batch + alone item with explicit key + alone item with None):
        // provider invoked once; $batch has zero Fuaran-Rpc-Schema/Idempotency-Key; alone item owns its explicit key.
        currentToken <- "tok-4"
        currentTrace <- tp4
        let textBeforeBatch = sentText.Count

        nextTextAnswers <- [ batchReply [ Ok(Some "1"); Ok(Some "2") ]; Reply(200, "3"); Reply(200, "4") ]

        let batchReplies =
            now (
                Client.sendBatch sharedClient [
                    item count false
                    keyed count true "explicit-alone-key"
                    item count false
                    item count true
                ]
            )

        equal expect "batch replies in order" [ Ok(Some "1"); Ok(Some "3"); Ok(Some "2"); Ok(Some "4") ] batchReplies
        equal expect "provider invoked once for sendBatch" 5 providerCalls

        let batchHttp = sentText.[textBeforeBatch]
        let aloneKeyedHttp = sentText.[textBeforeBatch + 1]
        let aloneUnkeyedHttp = sentText.[textBeforeBatch + 2]

        equal expect "$batch rotated Authorization" [ "Bearer tok-4" ] (headerValues "Authorization" batchHttp.Headers)
        equal expect "$batch rotated traceparent" [ tp4 ] (headerValues Trace.Header batchHttp.Headers)
        equal expect "$batch single Content-Type" [ "application/json" ] (headerValues "Content-Type" batchHttp.Headers)
        equal expect "$batch single Accept" [ "application/json" ] (headerValues "Accept" batchHttp.Headers)
        equal expect "$batch strips Fuaran-Rpc-Schema" [] (headerValues Negotiation.Header batchHttp.Headers)
        equal expect "$batch strips Fuaran-Rpc-Idempotency-Key" [] (headerValues Batch.KeyHeader batchHttp.Headers)
        equal expect "$batch strips Fuaran-Rpc-Extra" [] (headerValues "Fuaran-Rpc-Extra" batchHttp.Headers)

        equal
            expect
            "alone keyed item carries ONLY explicit key"
            [ "explicit-alone-key" ]
            (headerValues Batch.KeyHeader aloneKeyedHttp.Headers)

        equal
            expect
            "alone unkeyed item strips static/dynamic idempotency key"
            []
            (headerValues Batch.KeyHeader aloneUnkeyedHttp.Headers)

        // All-refused batch does NOT invoke provider.
        let callsBeforeRefusedBatch = providerCalls
        let _ = now (Client.sendBatch sharedClient [ keyed count false "bad key" ])
        equal expect "all-refused batch does not call provider" callsBeforeRefusedBatch providerCalls

        // 4. startJob with explicit key vs None (and malformed key does not invoke provider).
        let callsBeforeBadJob = providerCalls

        let _ =
            now (Client.startJob sharedClient (Some "bad key") (Inventory.Calls.export ()))

        equal expect "malformed job key does not call provider" callsBeforeBadJob providerCalls

        let exportCall = Inventory.Calls.export ()

        let jobDoc =
            match
                Job.write exportCall.Method {
                    Handle = "j-1"
                    State = JobState.Queued
                }
            with
            | Ok text -> text
            | Error e -> failwith e

        currentToken <- "tok-5"
        currentTrace <- tp5
        nextTextAnswers <- [ Reply(202, jobDoc); Reply(202, jobDoc) ]

        match now (Client.startJob sharedClient (Some "job-key-1") (Inventory.Calls.export ())) with
        | Ok j -> equal expect "job handle 1" "j-1" j.Handle
        | Error e -> expect (sprintf "startJob 1 failed: %A" e) false

        equal expect "provider invoked for startJob 1" (callsBeforeBadJob + 1) providerCalls
        let jobReq1 = sentText.[sentText.Count - 1]
        equal expect "startJob 1 Authorization" [ "Bearer tok-5" ] (headerValues "Authorization" jobReq1.Headers)
        equal expect "startJob 1 traceparent" [ tp5 ] (headerValues Trace.Header jobReq1.Headers)
        equal expect "startJob 1 explicit key only" [ "job-key-1" ] (headerValues Batch.KeyHeader jobReq1.Headers)
        equal expect "startJob 1 single schema" [ "2" ] (headerValues Negotiation.Header jobReq1.Headers)

        match now (Client.startJob sharedClient None (Inventory.Calls.export ())) with
        | Ok _ -> ()
        | Error e -> expect (sprintf "startJob 2 failed: %A" e) false

        let jobReq2 = sentText.[sentText.Count - 1]
        equal expect "startJob None strips user idempotency key" [] (headerValues Batch.KeyHeader jobReq2.Headers)

        // 5. Stream & watch rotate headers and strip Fuaran-Rpc-Idempotency-Key / reserved headers.
        let endBytes =
            match Stream.writeFrame 0 Frame.End with
            | Ok b -> b
            | Error e -> failwith e

        currentToken <- "tok-6"
        currentTrace <- tp6
        nextStreamAnswers <- [ 200, Stream.MediaType, endBytes ]

        equal
            expect
            "stream succeeds"
            (Ok())
            (now (
                Client.stream sharedClient (Inventory.Calls.watch { Filter = Types.Filter.All }) (StreamStop()) ignore
            ))

        let streamReq = sentStreams.[0]
        equal expect "stream Authorization" [ "Bearer tok-6" ] (headerValues "Authorization" streamReq.Headers)
        equal expect "stream traceparent" [ tp6 ] (headerValues Trace.Header streamReq.Headers)
        equal expect "stream single Accept" [ Stream.MediaType ] (headerValues "Accept" streamReq.Headers)
        equal expect "stream single schema" [ "2" ] (headerValues Negotiation.Header streamReq.Headers)
        equal expect "stream strips idempotency key" [] (headerValues Batch.KeyHeader streamReq.Headers)

        // Already-stopped stream does not invoke provider.
        let stoppedStream = StreamStop()
        stoppedStream.Stop()
        let callsBeforeStoppedStream = providerCalls

        equal
            expect
            "pre-stopped stream returns Cancelled"
            (Error CallError.Cancelled)
            (now (Client.stream sharedClient (Inventory.Calls.watch { Filter = Types.Filter.All }) stoppedStream ignore))

        equal expect "pre-stopped stream skips provider" callsBeforeStoppedStream providerCalls

        currentToken <- "tok-7"
        currentTrace <- tp7
        nextStreamAnswers <- [ 200, Stream.MediaType, endBytes ]

        equal
            expect
            "watch succeeds"
            (Ok())
            (now (Client.watch sharedClient exportCall.Method exportCall.Read "j-1" (StreamStop()) ignore))

        let watchReq = sentStreams.[1]
        equal expect "watch Authorization" [ "Bearer tok-7" ] (headerValues "Authorization" watchReq.Headers)
        equal expect "watch traceparent" [ tp7 ] (headerValues Trace.Header watchReq.Headers)
        equal expect "watch single Accept" [ Stream.MediaType ] (headerValues "Accept" watchReq.Headers)
        equal expect "watch strips Fuaran-Rpc-Schema" [] (headerValues Negotiation.Header watchReq.Headers)
        equal expect "watch strips Fuaran-Rpc-Idempotency-Key" [] (headerValues Batch.KeyHeader watchReq.Headers)

        // 6. Malformed dynamic traceparent is ignored (and clears any static traceparent rather than leaking it).
        let malformedScript = Scripted [ Reply(200, "7"); Reply(200, "7") ]

        let mutable dynTrace = "not-a-valid-traceparent"

        let dynClient =
            {
                clientOver malformedScript with
                    Headers = [ "Authorization", "Bearer static"; Trace.Header, tpStatic ]
            }
            |> Client.withDynamicHeaders (fun () -> [ "traceparent", dynTrace; "X-Mode", "sync" ])

        equal expect "send with malformed dynamic traceparent succeeds" (Ok 7) (now (Client.send dynClient count))

        equal
            expect
            "malformed dynamic traceparent omitted on wire"
            []
            (headerValues Trace.Header malformedScript.Sent.[0].Headers)

        equal expect "sync dynamic header applied" [ "sync" ] (headerValues "X-Mode" malformedScript.Sent.[0].Headers)

        dynTrace <- tp2
        equal expect "send with valid dynamic traceparent succeeds" (Ok 7) (now (Client.send dynClient count))

        equal
            expect
            "valid dynamic traceparent emitted"
            [ tp2 ]
            (headerValues Trace.Header malformedScript.Sent.[1].Headers)

        // 7. Throwing provider (sync or async) settles as CallError.Transport without crashing.
        let throwingSync =
            clientOver (Scripted [])
            |> Client.withDynamicHeaders (fun () -> failwith "token store offline")

        match now (Client.send throwingSync count) with
        | Error(CallError.Transport(msg, None)) ->
            expect "sync provider error message" (msg.Contains "token store offline")
        | other -> expect (sprintf "expected Transport from throwing sync provider, got %A" other) false

        let throwingAsync =
            clientOver (Scripted [])
            |> Client.withHeaderProvider (fun () -> async { return failwith "async vault timeout" })

        match now (Client.sendBatch throwingAsync [ item count false; item count false ]) with
        | [ Error(CallError.Transport(m1, None)); Error(CallError.Transport(m2, None)) ] ->
            expect "batch item 1 error" (m1.Contains "async vault timeout")
            expect "batch item 2 error" (m2.Contains "async vault timeout")
        | other -> expect (sprintf "expected Transport list from throwing async provider, got %A" other) false

    case "cancelling ambient Async.CancellationToken aborts in-flight retry backoff immediately on .NET and Fable/Node"
    <| fun expect ->
        let awaitFlag (read: unit -> bool) : bool =
#if FABLE_COMPILER
            read ()
#else
            let sw = System.Diagnostics.Stopwatch.StartNew()

            while not (read ()) && sw.ElapsedMilliseconds < 2000L do
                System.Threading.Thread.Sleep 1

            read ()
#endif

        // 1. Deterministic suspended-sleep test (unary send): ambient Cancel() aborts mid-backoff immediately.
        let attempts = ref 0
        let sleepEntered = ref false

        let transport =
            HttpTransport.ofSend (fun _ -> async {
                attempts.Value <- attempts.Value + 1

                return {
                    StatusCode = 503
                    Headers = [ "Content-Type", "application/json" ]
                    Body = "upstream unavailable"
                }
            })

        let parkedClient = {
            Client.create "https://stock.test/rpc" transport with
                Retry = {
                    virtualHost (fun () -> false) with
                        Sleep =
                            fun _ ->
                                sleepEntered.Value <- true
                                Async.FromContinuations(fun _ -> ())
                }
        }

        use cts = new System.Threading.CancellationTokenSource()
        let mutable okOutcome: Result<Types.StockLine, CallError> option = None
        let mutable errOutcome: exn option = None
        let mutable cancelled = false

        Async.StartWithContinuations(
            Client.send parkedClient get,
            (fun r -> okOutcome <- Some r),
            (fun e -> errOutcome <- Some e),
            (fun _ -> cancelled <- true),
            cts.Token
        )

        equal expect "attempt 1 ran" 1 attempts.Value
        equal expect "entered retry backoff sleep" true sleepEntered.Value
        equal expect "not yet cancelled before Cancel()" false cancelled

        cts.Cancel()

        equal expect "ambient Cancel() aborted retry backoff immediately" true (awaitFlag (fun () -> cancelled))
        equal expect "no second attempt after ambient Cancel()" 1 attempts.Value
        equal expect "no Ok outcome" None okOutcome
        equal expect "no unhandled exception" None errOutcome

        // 2. Binary send also links ambient Async.CancellationToken into its retry loop.
        let binAttempts = ref 0
        let binSleepEntered = ref false

        let binTransport =
            HttpTransport.ofSendBytes (fun _ -> async {
                binAttempts.Value <- binAttempts.Value + 1

                return {
                    HttpByteResponse.StatusCode = 503
                    Headers = [ "Content-Type", "application/json" ]
                    Body = Hash.utf8Bytes "upstream unavailable"
                }
            })

        let parkedBinary = {
            Client.create "https://stock.test/rpc" binTransport with
                Retry = {
                    virtualHost (fun () -> false) with
                        Sleep =
                            fun _ ->
                                binSleepEntered.Value <- true
                                Async.FromContinuations(fun _ -> ())
                }
        }

        use binCts = new System.Threading.CancellationTokenSource()
        let mutable binCancelled = false

        Async.StartWithContinuations(
            Client.sendBinary parkedBinary get,
            (fun _ -> ()),
            (fun _ -> ()),
            (fun _ -> binCancelled <- true),
            binCts.Token
        )

        equal expect "binary attempt 1 ran" 1 binAttempts.Value
        equal expect "binary entered backoff sleep" true binSleepEntered.Value
        binCts.Cancel()
        equal expect "binary ambient Cancel() aborted backoff immediately" true (awaitFlag (fun () -> binCancelled))
        equal expect "binary no second attempt" 1 binAttempts.Value

        // 3. Default Client.create system RetryHost with a 60s backoff timer aborts immediately and clears its timer.
        let sysAttempts = ref 0

        let sysTransport =
            HttpTransport.ofSend (fun _ -> async {
                sysAttempts.Value <- sysAttempts.Value + 1

                return {
                    StatusCode = 503
                    Headers = [ "Content-Type", "application/json" ]
                    Body = "upstream unavailable"
                }
            })

        let defaultClient = {
            Client.create "https://stock.test/rpc" sysTransport with
                Policy = {
                    RetryPolicy.defaults with
                        InitialBackoff = TimeSpan.FromSeconds 60.0
                        MaxBackoff = TimeSpan.FromSeconds 60.0
                }
        }

        use sysCts = new System.Threading.CancellationTokenSource()
        let mutable sysCancelled = false

        Async.StartWithContinuations(
            Client.send defaultClient get,
            (fun _ -> ()),
            (fun _ -> ()),
            (fun _ -> sysCancelled <- true),
            sysCts.Token
        )

        equal expect "default client attempt 1 ran" 1 sysAttempts.Value
        sysCts.Cancel()

        equal
            expect
            "default client ambient Cancel() aborted 60s backoff immediately"
            true
            (awaitFlag (fun () -> sysCancelled))

        equal expect "default client made no second attempt" 1 sysAttempts.Value

        // 4. Pre-cancelled ambient token sends zero requests.
        let preAttempts = ref 0

        let preTransport =
            HttpTransport.ofSend (fun _ -> async {
                preAttempts.Value <- preAttempts.Value + 1

                return {
                    StatusCode = 200
                    Headers = [ "Content-Type", "application/json" ]
                    Body = lineText
                }
            })

        use preCts = new System.Threading.CancellationTokenSource()
        preCts.Cancel()
        let mutable preCancelled = false

        Async.StartWithContinuations(
            Client.send (Client.create "https://stock.test/rpc" preTransport) get,
            (fun _ -> ()),
            (fun _ -> ()),
            (fun _ -> preCancelled <- true),
            preCts.Token
        )

        equal expect "pre-cancelled ambient token settles via ccont" true (awaitFlag (fun () -> preCancelled))
        equal expect "pre-cancelled ambient token dispatches zero requests" 0 preAttempts.Value

    case
        "non-200 and throwing stream responses always call Abandon, honour StreamStop, bound drained bodies by MaxFrameBytes, and catch Next() exceptions totally"
    <| fun expect ->
        let makeStreamTransport (makeResponse: unit -> HttpByteStream) : IHttpTransport =
            { new IHttpTransport with
                member _.Send _ = async { return failwith "unexpected Send" }
                member _.Stream(_, _) = async { return failwith "unexpected Stream" }
                member _.SendBytes _ = async { return failwith "unexpected SendBytes" }
                member _.StreamBytes _ = async { return makeResponse () }
            }

        // 1. Non-200 error envelope response drains cleanly AND invokes Abandon() once.
        let envAbandon = ref 0
        let declined = CallError.Declined "out of stock"
        let envBytes = Hash.utf8Bytes (envelope declined)

        let envClient =
            Client.create
                "https://stock.test/rpc"
                (makeStreamTransport (fun () ->
                    let sent = ref false

                    {
                        HttpByteStream.StatusCode = 422
                        Headers = [ "Content-Type", "application/json" ]
                        Next =
                            fun () -> async {
                                if sent.Value then
                                    return None
                                else
                                    sent.Value <- true
                                    return Some envBytes
                            }
                        Abandon = fun () -> envAbandon.Value <- envAbandon.Value + 1
                    }))

        equal
            expect
            "non-200 envelope outcome"
            (Error declined)
            (now (Client.stream envClient (Inventory.Calls.watch { Filter = Types.Filter.All }) (StreamStop()) ignore))

        equal expect "non-200 envelope called Abandon once" 1 envAbandon.Value

        // 2. Non-200 plain proxy error body (502) invokes Abandon() once and returns Transport(..., Some 502).
        let proxyAbandon = ref 0

        let proxyClient =
            Client.create
                "https://stock.test/rpc"
                (makeStreamTransport (fun () ->
                    let sent = ref false

                    {
                        HttpByteStream.StatusCode = 502
                        Headers = [ "Content-Type", "text/html" ]
                        Next =
                            fun () -> async {
                                if sent.Value then
                                    return None
                                else
                                    sent.Value <- true
                                    return Some(Hash.utf8Bytes "<html>bad gateway</html>")
                            }
                        Abandon = fun () -> proxyAbandon.Value <- proxyAbandon.Value + 1
                    }))

        match
            now (Client.stream proxyClient (Inventory.Calls.watch { Filter = Types.Filter.All }) (StreamStop()) ignore)
        with
        | Error(CallError.Transport(_, Some 502)) -> ()
        | other -> expect (sprintf "expected Transport Some 502, got %A" other) false

        equal expect "non-200 502 called Abandon once" 1 proxyAbandon.Value

        // 3. >4 MB non-200 stream error body under default MaxFrameBytes refuses with Decode(Reply, LimitExceeded),
        // stops pulling chunks immediately, and calls Abandon() once.
        let oneMb = Array.create (1024 * 1024) (byte 'x')
        let bigPulled = ref 0
        let bigAbandon = ref 0

        let bigErrorClient =
            Client.create
                "https://stock.test/rpc"
                (makeStreamTransport (fun () -> {
                    HttpByteStream.StatusCode = 502
                    Headers = [ "Content-Type", "text/plain" ]
                    Next =
                        fun () -> async {
                            bigPulled.Value <- bigPulled.Value + 1

                            if bigPulled.Value <= 10 then
                                return Some oneMb
                            else
                                return None
                        }
                    Abandon = fun () -> bigAbandon.Value <- bigAbandon.Value + 1
                }))

        match
            now (
                Client.stream bigErrorClient (Inventory.Calls.watch { Filter = Types.Filter.All }) (StreamStop()) ignore
            )
        with
        | Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])) ->
            equal expect ">4MB non-200 refusal code" DecodeCode.LimitExceeded refusal.Code
        | other -> expect (sprintf "expected LimitExceeded for >4MB non-200 stream body, got %A" other) false

        equal expect ">4MB non-200 stopped at chunk 5 (4MB limit)" 5 bigPulled.Value
        equal expect ">4MB non-200 called Abandon once" 1 bigAbandon.Value

        // Lowered MaxFrameBytes also bounds non-200 watch error bodies and calls Abandon.
        let watchPulled = ref 0
        let watchAbandon = ref 0

        let tightWatchErrorClient =
            Client.create
                "https://stock.test/rpc"
                (makeStreamTransport (fun () -> {
                    HttpByteStream.StatusCode = 500
                    Headers = [ "Content-Type", "text/plain" ]
                    Next =
                        fun () -> async {
                            watchPulled.Value <- watchPulled.Value + 1
                            return Some(Array.create 600 (byte 'e'))
                        }
                    Abandon = fun () -> watchAbandon.Value <- watchAbandon.Value + 1
                }))
            |> Client.withMaxFrameBytes 1000

        let exportCall = Inventory.Calls.export ()

        match
            now (Client.watch tightWatchErrorClient exportCall.Method exportCall.Read "j-1" (StreamStop()) ignore)
        with
        | Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])) ->
            equal expect "watch non-200 LimitExceeded" DecodeCode.LimitExceeded refusal.Code
        | other -> expect (sprintf "expected watch non-200 LimitExceeded, got %A" other) false

        equal expect "watch non-200 stopped at chunk 2 (600+600 > 1000)" 2 watchPulled.Value
        equal expect "watch non-200 called Abandon once" 1 watchAbandon.Value

        // 4. Non-200 stream stopped mid-drain via StreamStop attaches Abandon before status check and stops pulling.
        let stopPulled = ref 0
        let stopAbandon = ref 0
        let midStop = StreamStop()

        let stoppingNon200: HttpByteStream = {
            HttpByteStream.StatusCode = 503
            Headers = [ "Content-Type", "text/plain" ]
            Next =
                fun () -> async {
                    stopPulled.Value <- stopPulled.Value + 1

                    if stopPulled.Value = 1 then
                        midStop.Stop()
                        return Some(Hash.utf8Bytes "chunk-1")
                    else
                        return Some(Hash.utf8Bytes "chunk-2")
                }
            Abandon = fun () -> stopAbandon.Value <- stopAbandon.Value + 1
        }

        equal
            expect
            "non-200 stopped mid-drain returns Cancelled"
            (Error CallError.Cancelled)
            (now (Client.readStream (fun _ -> Ok()) midStop ignore stoppingNon200))

        equal expect "non-200 stopped mid-drain pulled only 1 chunk" 1 stopPulled.Value
        equal expect "non-200 stopped mid-drain called Abandon once" 1 stopAbandon.Value

        // 5. Throwing response.Next() on non-200 stream settles as CallError.Transport and calls Abandon() once.
        let throwNon200Abandon = ref 0

        let throwingNon200Client =
            Client.create
                "https://stock.test/rpc"
                (makeStreamTransport (fun () -> {
                    HttpByteStream.StatusCode = 502
                    Headers = [ "Content-Type", "text/plain" ]
                    Next = fun () -> async { return failwith "socket reset mid-error-body" }
                    Abandon = fun () -> throwNon200Abandon.Value <- throwNon200Abandon.Value + 1
                }))

        match
            now (
                Client.stream
                    throwingNon200Client
                    (Inventory.Calls.watch { Filter = Types.Filter.All })
                    (StreamStop())
                    ignore
            )
        with
        | Error(CallError.Transport(msg, Some 502)) ->
            expect "throwing non-200 Next() message preserved" (msg.Contains "socket reset mid-error-body")
        | other -> expect (sprintf "expected Transport Some 502 from throwing Next(), got %A" other) false

        equal expect "throwing non-200 Next() called Abandon once" 1 throwNon200Abandon.Value

        // 6. Throwing response.Next() on 200 application/json-seq stream settles as Transport and calls Abandon() once.
        let throw200Abandon = ref 0

        let throwing200Client =
            Client.create
                "https://stock.test/rpc"
                (makeStreamTransport (fun () -> {
                    HttpByteStream.StatusCode = 200
                    Headers = [ "Content-Type", Stream.MediaType ]
                    Next = fun () -> async { return failwith "tcp rst mid-stream" }
                    Abandon = fun () -> throw200Abandon.Value <- throw200Abandon.Value + 1
                }))

        match
            now (
                Client.stream
                    throwing200Client
                    (Inventory.Calls.watch { Filter = Types.Filter.All })
                    (StreamStop())
                    ignore
            )
        with
        | Error(CallError.Transport(msg, None)) ->
            expect "throwing 200 Next() message preserved" (msg.Contains "tcp rst mid-stream")
        | other -> expect (sprintf "expected Transport None from throwing 200 Next(), got %A" other) false

        equal expect "throwing 200 Next() called Abandon once" 1 throw200Abandon.Value

        // 7. Unexpected exception in deliver callback runs Abandon() in finally.
        let deliverAbandon = ref 0

        let itemBytes =
            match
                Stream.itemValue lineText
                |> Result.bind (fun v -> Stream.writeFrame 0 (Frame.Item v))
            with
            | Ok b -> b
            | Error e -> failwith e

        let deliverStream: HttpByteStream =
            let sent = ref false

            {
                HttpByteStream.StatusCode = 200
                Headers = [ "Content-Type", Stream.MediaType ]
                Next =
                    fun () -> async {
                        if sent.Value then
                            return None
                        else
                            sent.Value <- true
                            return Some itemBytes
                    }
                Abandon = fun () -> deliverAbandon.Value <- deliverAbandon.Value + 1
            }

        let mutable caughtDeliver = false

        Async.StartWithContinuations(
            Client.readStream
                (fun _ -> Ok())
                (StreamStop())
                (fun () -> failwith "consumer callback blew up")
                deliverStream,
            (fun _ -> ()),
            (fun ex -> caughtDeliver <- ex.Message.Contains "consumer callback blew up"),
            (fun _ -> ())
        )

        equal expect "deliver exception propagated out of readStream" true caughtDeliver
        equal expect "deliver exception still called Abandon once via finally" 1 deliverAbandon.Value
]
