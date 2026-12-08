// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// What every case of this suite stands on: a `Fuaran.MVU` application over the generated effects of the sample
/// contract (tests/goldens/inventory/), run by a real `Fuaran.MVU` runtime; a virtual transport that holds every
/// request until the case answers or loses it, in whatever order the case chooses; a retry host whose clock moves
/// only when it sleeps; and a seeded generator. Nothing here reads a wall clock. Host-neutral: the Node runner
/// compiles it too.
module Fuaran.RPC.MVU.Tests.Rig

open System
open Fuaran.MVU
open Fuaran.RPC
open Fuaran.RPC.MVU
open Fuaran.Transport
open Sample.Stock

[<Literal>]
let Base = "https://stock.test/rpc"

/// The header field this suite's sender states a call's key in: the name the specification reserves for it.
[<Literal>]
let KeyHeader = "Fuaran-Rpc-Idempotency-Key"

/// A stock line of this code with this much on hand, and its canonical text.
let line (sku: string) (onHand: int) : Types.StockLine = {
    Sku = sku
    OnHand = onHand
    UnitPrice = "12.5"
    Status = Types.Status.Available
    Bins = Set.ofList [ "A1"; "B2" ]
    Label = None
}

let lineText (sku: string) (onHand: int) : string =
    "{\"bins\":[\"A1\",\"B2\"],\"onHand\":"
    + string onHand
    + ",\"sku\":\""
    + sku
    + "\",\"status\":\"Available\",\"unitPrice\":\"12.5\"}"

/// A moment past the range of a 32-bit integer.
let heldUntil = 1765108800000L

let reservation (sku: string) (quantity: int) : Types.Reservation = {
    Reference = "R-" + sku
    Sku = sku
    Quantity = quantity
    HeldUntil = heldUntil
}

let get (sku: string) : InventoryCall =
    InventoryCall.Get({ Sku = sku }: Types.InventoryGetArguments)

let reserve (sku: string) (quantity: int) : InventoryCall =
    InventoryCall.Reserve({ Sku = sku; Quantity = quantity }: Types.InventoryReserveArguments)

let put (sku: string) : InventoryCall =
    InventoryCall.Put({ Line = line sku 1; Note = None }: Types.InventoryPutArguments)

let find: InventoryCall =
    InventoryCall.Find(
        {
            Filter = Types.Filter.All
            Limit = 25
            After = None
        }
        : Types.InventoryFindArguments
    )

let private between (start: string) (stop: string) (text: string) : string =
    let from = text.IndexOf start + start.Length
    let rest = text.Substring from
    rest.Substring(0, rest.IndexOf stop)

let private envelope (e: CallError) : string =
    match Envelope.write e with
    | Ok text -> text
    | Error reason -> failwith reason

/// The warehouse the virtual transport answers for. A read of the code `missing` is not found, and a reservation of
/// more than a hundred is declined.
[<Sealed>]
type Shelf() =
    let mutable onHand = 3

    /// What every line has on hand: a case changes it to tell an answer from an earlier one.
    member _.OnHand
        with get () = onHand
        and set (value: int) = onHand <- value

    member this.Answer(request: HttpRequest) : int * string =
        let body = defaultArg request.Body ""

        match request.Url.Substring(Base.Length + 1) with
        | "$batch" ->
            // Each call of the batch answered as it is answered alone, in the order of the calls.
            match Batch.read body with
            | Error refusal -> 400, envelope (CallError.Decode(DecodeSubject.Arguments, [ refusal ]))
            | Ok calls ->
                let replies =
                    calls
                    |> List.map (fun call ->
                        let alone = {
                            request with
                                Url = Base + "/" + call.Method.Replace('.', '/')
                                Body = Some(Fuaran.Core.Canonical.write Fuaran.Core.Rendering.CrossHost call.Arguments)
                        }

                        match this.Answer alone with
                        | 200, text -> Ok(Some text)
                        | 204, _ -> Ok None
                        | _, text ->
                            match Envelope.read text with
                            | Ok e -> Error e
                            | Error refusal -> failwithf "the shelf wrote an envelope it cannot read: %A" refusal)

                match Batch.writeReplies replies with
                | Ok text -> 200, text
                | Error reason -> failwith reason
        | "Inventory/count" -> 200, "7"
        | "Inventory/find" -> 200, "[" + lineText "A-1" onHand + "]"
        | "Inventory/get" ->
            match between "\"sku\":\"" "\"" body with
            | "missing" -> 404, envelope (CallError.Rejected(Category.NotFound, "no such stock line"))
            | sku -> 200, lineText sku onHand
        | "Inventory/put" -> 204, ""
        | "Inventory/reserve" ->
            let quantity = int (between "\"quantity\":" "," body)
            let sku = between "\"sku\":\"" "\"" body

            if quantity > 100 then
                422, envelope (CallError.Declined "only 100 on hand")
            else
                200,
                "{\"heldUntil\":\""
                + string heldUntil
                + "\",\"quantity\":"
                + string quantity
                + ",\"reference\":\"R-"
                + sku
                + "\",\"sku\":\""
                + sku
                + "\"}"
        | _ -> 404, ""

type private Parked = {
    Request: HttpRequest
    Resume: HttpResponse -> unit
    Fail: exn -> unit
}

/// A transport that holds every request until the case settles it. A request is answered from `answer`, or lost
/// with no reply; the case chooses which request, so replies complete in any order.
[<Sealed>]
type Wire(answer: HttpRequest -> int * string) =
    let parked = ResizeArray<Parked>()
    let sent = ResizeArray<HttpRequest>()

    let take (index: int) : Parked =
        let request = parked.[index]
        parked.RemoveAt index
        request

    /// Every request sent, in the order it was sent.
    member _.Sent: HttpRequest list = List.ofSeq sent

    /// How many requests wait for the case.
    member _.Waiting: int = parked.Count

    member _.Transport: IHttpTransport =
        HttpTransport.ofSend (fun request ->
            Async.FromContinuations(fun (resume, fail, _) ->
                sent.Add request

                parked.Add {
                    Request = request
                    Resume = resume
                    Fail = fail
                }))

    /// Answer the request waiting at `index`.
    member _.Answer(index: int) : unit =
        let request = take index
        let status, body = answer request.Request

        request.Resume {
            StatusCode = status
            Headers = [ "Content-Type", "application/json" ]
            Body = body
        }

    /// Lose the request waiting at `index`: no reply at all.
    member _.Lose(index: int) : unit =
        (take index).Fail(Exception "connection reset")

    /// Answer every request, and every request an answer causes, until none waits.
    member this.AnswerAll() : unit =
        while parked.Count > 0 do
            this.Answer 0

/// A retry host whose clock moves only when it sleeps, so a call sent again is sent at once.
let virtualHost () : RetryHost =
    let elapsed = ref TimeSpan.Zero

    {
        Clock = fun () -> elapsed.Value
        Sleep =
            fun wait -> async {
                elapsed.Value <- elapsed.Value + wait
                return true
            }
        Jitter = fun () -> 0.5
        IsCancelled = fun () -> false
    }

/// A seeded generator (Lehmer, modulus 2^31 - 1): the same seed gives the same choices on every host.
[<Sealed>]
type Seeded(seed: int) =
    let mutable state = int64 (1 + (abs seed % 2147483645))

    /// A number in `0 .. bound - 1`.
    member _.Below(bound: int) : int =
        state <- (state * 48271L) % 2147483647L
        int (state % int64 bound)

    /// One of `items`.
    member this.Pick(items: 'T list) : 'T = items.[this.Below items.Length]

// --- the application ---

type Effect = Stock of InventoryCall

type Resource = Fresh of InventoryQuery

type Msg =
    /// One step that emits these calls, in this order.
    | Emit of InventoryCall list
    /// The queries the model lists from now on.
    | Watch of InventoryQuery list
    | Got of InventoryReply

type Model = {
    /// Every reply received, oldest first.
    Replies: InventoryReply list
    Watching: InventoryQuery list
}

let private app: Component<InventoryCall list, Model, Msg, Effect, Resource, Model> =
    Component.plain
        (fun boot -> { Replies = []; Watching = [] }, [ for call in boot -> Do(Stock call) ])
        (fun msg model ->
            match msg with
            | Emit calls -> model, [ for call in calls -> Do(Stock call) ]
            | Watch queries -> { model with Watching = queries }, []
            | Got reply ->
                {
                    model with
                        Replies = model.Replies @ [ reply ]
                },
                [])
        (fun model ->
            model.Watching
            |> List.mapi (fun index query -> ResourceKey.named "query" (string index), Fresh query)
            |> Map.ofList)
        id

/// What a case builds its rig from.
type Setup = {
    Session: Session
    /// What the case changes in the performer's options.
    Options: PerformerOptions -> PerformerOptions
    /// The interpreter's line for a call: the generated one, unless the case tests what the generated one cannot do.
    Perform: Performer -> InventoryCall -> Handled<Msg>
    /// The calls `Init` emits.
    Boot: InventoryCall list
    /// Whether the performer keeps the sender `Performer.optionsOver` chooses, which sends a drain's calls as one
    /// batch. Otherwise each call is sent alone, with its key in a header field.
    DefaultSender: bool
    /// A runtime resumed as a restore resumes it (`Runtime.Resume`): the model, the boot's steps, among them the
    /// effects sent again under their first placements, and the last sequence the restored log recorded. `None`
    /// boots from `Boot`.
    Resumed: (Model * ResumedStep<Msg, Effect> list * int64) option
}

type Rig = {
    Wire: Wire
    Shelf: Shelf
    Performer: Performer
    Runtime: Runtime<InventoryCall list, Model, Msg, Effect, Resource, Model>
    /// The view of every render, in order: one render per drain.
    Views: ResizeArray<Model>
    Reports: ResizeArray<PerformerReport>
    /// What the runtime reported to the host, its refusals at acceptance among them.
    HostReports: ResizeArray<Report<Msg, Effect, Resource>>
    /// The placement the runtime handed each call's effect, in the order the effects were performed.
    Placements: ResizeArray<Placement>
    /// What the sender was handed, one entry per send.
    Batches: ResizeArray<BatchElement list>
    /// The identity calls are made under.
    Who: string ref
    /// The performer's clock, in milliseconds.
    Time: int64 ref
    /// How many times an answer entered the host.
    Entered: int ref
}

let sessionAt (incarnation: int) : Session =
    match Session.restore "n0nce" incarnation with
    | Ok session -> session
    | Error reason -> failwith reason

let setup: Setup = {
    Session = sessionAt 1
    Options = id
    Perform = fun performer call -> InventoryEffects.perform performer Got call
    Boot = []
    DefaultSender = false
    Resumed = None
}

let build (setup: Setup) : Rig =
    let shelf = Shelf()
    let wire = Wire shelf.Answer
    let views = ResizeArray<Model>()
    let reports = ResizeArray<PerformerReport>()
    let hostReports = ResizeArray<Report<Msg, Effect, Resource>>()
    let placements = ResizeArray<Placement>()
    let batches = ResizeArray<BatchElement list>()
    let who = ref "ann"
    let time = ref 0L
    let entered = ref 0

    let client = {
        Client.create Base wire.Transport with
            Retry = virtualHost ()
    }

    let over =
        Performer.optionsOver setup.Session (fun () -> who.Value) (fun () -> time.Value) client

    let chosen =
        {
            over with
                Sender =
                    if setup.DefaultSender then
                        over.Sender
                    else
                        BatchSender.singlyWith
                            (fun element -> element.Key |> Option.map (fun key -> KeyHeader, key) |> Option.toList)
                            client
                Report = reports.Add
                Enter =
                    fun run ->
                        entered.Value <- entered.Value + 1
                        run ()
        }
        |> setup.Options

    let performer =
        Performer {
            chosen with
                Sender = {
                    Send =
                        fun elements ->
                            batches.Add elements
                            chosen.Sender.Send elements
                }
        }

    let interpreter: Interpreter<Msg, Effect, Resource> = {
        Interpreter.create
            (InventoryEffects.kinds FirstParty)
            (fun (Stock call) ->
                let handled = setup.Perform performer call

                {
                    handled with
                        Perform =
                            fun placement ->
                                placements.Add placement
                                handled.Perform placement
                })
            (fun _ (Fresh query) -> InventoryEffects.start performer Got query) with
            DrainEnded = performer.DrainEnded
    }

    // The gate over the generated kinds: the mount refuses an interpreter whose kinds the gate does not hold.
    let decide =
        match Gate.create interpreter.Kinds [] (fun _ -> []) Gate.allowAll with
        | Error reason -> failwith reason
        | Ok gate ->
            match Gate.mount gate interpreter with
            | Ok decide -> decide
            | Error missing -> failwithf "kinds the gate does not cover: %A" missing

    let ticks = ref 0L

    let host: Host<Model, Msg, Effect, Resource, Model> = {
        Host.create
            (fun () ->
                ticks.Value <- ticks.Value + 1L
                ticks.Value)
            7UL
            views.Add with
            Decide = decide
            Report = hostReports.Add
    }

    let runtime =
        match setup.Resumed with
        | Some(model, boot, after) -> Runtime.Resume(app, interpreter, host, model, boot, after)
        | None -> Runtime(app, interpreter, host, setup.Boot)

    runtime.Start()

    {
        Wire = wire
        Shelf = shelf
        Performer = performer
        Runtime = runtime
        Views = views
        Reports = reports
        HostReports = hostReports
        Placements = placements
        Batches = batches
        Who = who
        Time = time
        Entered = entered
    }

/// Dispatch one step that emits `calls`, as a person at the host's controls.
let emit (rig: Rig) (calls: InventoryCall list) : unit =
    rig.Runtime.Dispatch(Emit calls, User "clerk") |> ignore

let watch (rig: Rig) (queries: InventoryQuery list) : unit =
    rig.Runtime.Dispatch(Watch queries, User "clerk") |> ignore

let replies (rig: Rig) : InventoryReply list = rig.Runtime.Model.Replies

/// The names of the methods of what the sender was handed, one list per send.
let batched (rig: Rig) : string list list =
    rig.Batches
    |> Seq.map (List.map (fun element -> MethodDescriptor.name element.Method))
    |> List.ofSeq

/// The key every request sent carried, in the order the requests were sent.
let keysSent (rig: Rig) : string list =
    rig.Wire.Sent
    |> List.collect (fun request ->
        request.Headers
        |> List.filter (fun (name, _) -> name = KeyHeader)
        |> List.map snd)

/// The route of every request sent, in the order the requests were sent.
let routes (rig: Rig) : string list =
    rig.Wire.Sent
    |> List.map (fun request -> request.Url.Substring(Base.Length + 1))

let private okAnd (holds: 'T -> bool) (outcome: Result<'T, CallError>) : bool =
    match outcome with
    | Ok value -> holds value
    | Error _ -> true

/// Whether a reply is the one its call could end in: the reply of the method called, and when it holds a result,
/// the result of that very call.
let answers (call: InventoryCall) (reply: InventoryReply) : bool =
    match call, reply with
    | InventoryCall.Count, InventoryReply.Count outcome -> outcome |> okAnd (fun n -> n = 7)
    | InventoryCall.Find _, InventoryReply.Find _ -> true
    | InventoryCall.Get asked, InventoryReply.Get outcome -> outcome |> okAnd (fun found -> found.Sku = asked.Sku)
    | InventoryCall.Put _, InventoryReply.Put _ -> true
    | InventoryCall.Reserve asked, InventoryReply.Reserve outcome ->
        outcome
        |> okAnd (fun held -> held.Sku = asked.Sku && held.Quantity = asked.Quantity)
    | _ -> false

/// What the runtime refused at acceptance, in order, as it reported each to the host.
let refusedAtAcceptance (rig: Rig) : NotAccepted list =
    rig.HostReports
    |> Seq.choose (fun report ->
        match report with
        | EnvelopeNotAccepted(why, _, _) -> Some why
        | _ -> None)
    |> List.ofSeq
