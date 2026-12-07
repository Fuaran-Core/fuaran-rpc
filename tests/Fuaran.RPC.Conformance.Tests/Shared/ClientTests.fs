// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The client over the generated calls of the sample contract, against a scripted transport and a retry host whose
/// clock and sleep are virtual: how a call is framed, the one resend after `versionUnsupported` (section 7.4), which
/// outcomes a call is sent again on (section 5.7), and how a reply is read. Host-neutral: the Node runner compiles it
/// too.
module Fuaran.RPC.Conformance.Tests.ClientTests

open System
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
]
