// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.MVU

open System
open System.Collections.Generic
open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC

/// The kinds a contract's methods are registered under with a `Fuaran.MVU` interpreter: one for a method's call, and
/// one for its query when it declares a cache lifetime.
[<RequireQualifiedAccess>]
module MethodKind =

    /// The namespace every kind's id is minted under.
    [<Literal>]
    let Prefix = "fuaran.rpc/"

    /// What follows a call's id to make its query's.
    [<Literal>]
    let QuerySuffix = "/query"

    /// The id of the kind a method's call is decided under: `fuaran.rpc/<contract>.<method>`.
    let callId (d: MethodDescriptor) : string = Prefix + MethodDescriptor.name d

    /// The id of the kind a method's query is decided under.
    let queryId (d: MethodDescriptor) : string = callId d + QuerySuffix

    /// The label of every message the performer hands over for a method, an answer, a query's reply, a stream's or a
    /// watch's event: the method's name.
    let reply (d: MethodDescriptor) : string = MethodDescriptor.name d

    /// The reply kinds a method's kinds declare: one, `reply`. The runtime accepts no message of any other kind
    /// (`NotAccepted.ReplyUndeclared`), and reports one to the host.
    let replies (d: MethodDescriptor) : string list = [ reply d ]

    /// Whose content a method's answer is: `answers`, the application's word for this service, when the contract
    /// declares `host` or leaves `author` unstated (specification section 3.3), and untrusted under the party's name
    /// when the contract declares a `party`. A contract lowers the application's word and never raises it.
    let answersOf (answers: Fuaran.MVU.Trust) (d: MethodDescriptor) : Fuaran.MVU.Trust =
        match d.Author, answers with
        | (Author.Host | Author.Unstated),
          (Fuaran.MVU.Trust.FirstParty | Fuaran.MVU.Trust.Untrusted _ | Fuaran.MVU.Trust.FromModel _) -> answers
        | Author.Party name, (Fuaran.MVU.Trust.FirstParty | Fuaran.MVU.Trust.Untrusted _ | Fuaran.MVU.Trust.FromModel _) ->
            Fuaran.MVU.Trust.Untrusted name

    let private kind
        (id: string)
        (shape: Fuaran.MVU.Shape)
        (answers: Fuaran.MVU.Trust)
        (d: MethodDescriptor)
        : Fuaran.MVU.EffectKind =
        let declared =
            d.Method.Effect.Determinism
            |> Set.map (fun factor ->
                match factor with
                | DeterminismFactor.ClockFactor -> Fuaran.MVU.DeterminismSource.Clock
                | DeterminismFactor.RandomFactor -> Fuaran.MVU.DeterminismSource.Random
                | DeterminismFactor.NetworkFactor -> Fuaran.MVU.DeterminismSource.Network)

        {
            Id = id
            Shape = shape
            // The authority the method declares, in the host's vocabulary: what a principal must be admitted to
            // cause.
            Classes = Set.ofList d.Method.Authority
            // What the method says its answer depends on, and the network, which every remote call reads.
            Determinism = Set.add Fuaran.MVU.DeterminismSource.Network declared
            Answers = answersOf answers d
            Replies = replies d
        }

    /// The kind of a method's call: one answer, at the trust `answersOf` gives.
    let call (answers: Fuaran.MVU.Trust) (d: MethodDescriptor) : Fuaran.MVU.EffectKind =
        kind (callId d) Fuaran.MVU.Shape.Call answers d

    /// The kind of a method's query: a resource that answers any number of times.
    let query (answers: Fuaran.MVU.Trust) (d: MethodDescriptor) : Fuaran.MVU.EffectKind =
        kind (queryId d) Fuaran.MVU.Shape.Stream answers d

    /// What follows a job method's id to make the id of the kind its watch is decided under.
    [<Literal>]
    let WatchSuffix = "/watch"

    /// The id of the kind a job's watch is decided under: `fuaran.rpc/<contract>.<method>/watch`.
    let watchId (d: MethodDescriptor) : string = callId d + WatchSuffix

    /// The kind of a method of shape `stream`: a resource, under the method's own id, that hands over each item.
    let stream (answers: Fuaran.MVU.Trust) (d: MethodDescriptor) : Fuaran.MVU.EffectKind =
        kind (callId d) Fuaran.MVU.Shape.Stream answers d

    /// The kind of the start of a job, a call under the method's own id.
    let job (answers: Fuaran.MVU.Trust) (d: MethodDescriptor) : Fuaran.MVU.EffectKind = call answers d

    /// The kind of a job's watch: a resource keyed by the job's handle.
    let watch (answers: Fuaran.MVU.Trust) (d: MethodDescriptor) : Fuaran.MVU.EffectKind =
        kind (watchId d) Fuaran.MVU.Shape.Stream answers d

/// What a stream or a job's watch hands the application: each item as it arrives, then, once, the outcome the stream
/// ended in. A stream the model stopped listing hands over nothing more.
[<RequireQualifiedAccess>]
type StreamEvent<'Item> =
    | Item of 'Item
    | Ended of Result<unit, CallError>

/// What the performer tells its host.
type PerformerReport =
    /// A sender answered a batch of `sent` elements with `answered` replies. No reply could be matched to its call,
    /// so every call of the batch ended in a transport error.
    | BatchMiscounted of sent: int * answered: int

/// What a performer is built with.
type PerformerOptions = {
    /// The session the idempotency keys are made in.
    Session: Session
    /// How the calls of a drain are sent.
    Sender: BatchSender
    /// Where the calls go, as a gate reads it: the destination of every invocation.
    Origin: string
    /// The identity the calls are made under now, as the host names it. Read when a drain's calls are sent and
    /// when a query starts; an answer is held under it and found under no other.
    Principal: unit -> string
    /// The clock an answer's age is read on, in milliseconds from any fixed origin.
    Clock: unit -> int64
    /// The answers that may be reused.
    Cache: ReadCache
    /// Further methods (`<contract>.<method>`) the host keeps out of batches, beside those whose contract declares
    /// `alone` (specification section 11.8): each call of one is sent alone and delivered as soon as it is answered,
    /// held behind no other call.
    Unbatched: Set<string>
    /// How a sender's answer re-enters the host: every change the performer makes when a batch is answered, and
    /// every delivery, runs inside it. A single-threaded host runs it at once; a host that guards the runtime with
    /// a lock runs it under that lock.
    Enter: (unit -> unit) -> unit
    /// Where the performer's reports go.
    Report: PerformerReport -> unit
    /// The client a job is started through and a stream or a watch is read through, as it arrives, over the client's
    /// transport.
    Client: Client
}

/// One call waiting for its outcome, with the idempotency key it is sent under, if it has one. `read` turns the
/// outcome into the delivery it makes and says whether the reply read as the method's result.
[<Sealed>]
type internal Slot
    (
        method: MethodDescriptor,
        body: Result<string, CallError>,
        key: string option,
        refresh: bool,
        live: unit -> bool,
        read: ElementReply -> (unit -> unit) * bool
    ) =
    let mutable delivery: (unit -> unit) option = None

    member _.Method = method
    member _.Body = body
    member _.Key = key

    /// A query's fetch: never answered from the cache.
    member _.Refresh = refresh

    /// Whether anything still wants the outcome: `false` once a query has stopped.
    member _.Live = live ()

    /// Settle the call. The first outcome is the call's; any later one is ignored.
    member _.Settle(reply: ElementReply) : bool =
        match delivery with
        | Some _ -> false
        | None ->
            let deliver, admitted = read reply
            delivery <- Some deliver
            admitted

    /// Deliver the outcome the call was settled with, once.
    member _.Deliver() : unit =
        match delivery with
        | Some deliver ->
            delivery <- Some ignore
            deliver ()
        | None -> ()

/// A running query: what fetches its answer again.
[<Sealed>]
type internal Watch
    (method: MethodDescriptor, body: Result<string, CallError>, read: ElementReply -> (unit -> unit) * bool) =
    let mutable stopped = false

    member _.Method = method
    member _.Stopped = stopped
    member _.Stop() = stopped <- true

    /// A fetch of the query's answer. A resource is handed no placement by the runtime, so a fetch has no key.
    member _.Refresh() : Slot =
        Slot(method, body, None, true, (fun () -> not stopped), read)

module internal Delivery =

    /// How a call's outcome becomes its delivery: the reply is read at the method's result type, made the
    /// contract's reply value, and handed over as the application's message, labelled with the value's kind. The
    /// runtime accepts it only when that kind is one the method's kind declares.
    let reader
        (call: Call<'Result>)
        (reply: Result<'Result, CallError> -> 'reply)
        (kindOf: 'reply -> string)
        (toMsg: 'reply -> 'msg)
        (deliver: Fuaran.MVU.Deliver<'msg>)
        : ElementReply -> (unit -> unit) * bool =
        fun answer ->
            let outcome = answer |> Result.bind call.Read
            let value = reply outcome
            (fun () -> deliver (kindOf value) (toMsg value)), Result.isOk outcome

    let invocation (kind: string) (origin: string) (call: Call<'Result>) : Fuaran.MVU.Invocation = {
        Kind = kind
        Args =
            match call.Body with
            | Ok body -> Some body
            | Error _ -> None
        Destination = Fuaran.MVU.Destination.Remote origin
    }

/// The performer behind a contract's generated effects: it collects the calls a drain emits, sends them as one
/// batch when the drain ends, and delivers the batch's replies in emission order as one drain. It answers a read from
/// the cache while the method's declared lifetime lasts, keeps a query fresh, and keys every call by the placement
/// the runtime hands it. It takes its transport through the sender it is built with and keeps no state outside itself.
///
/// The host wires three things: each contract's `perform` in the interpreter's `Effect`, each contract's `start` in
/// its `Resource`, and `DrainEnded` as the interpreter's `DrainEnded`.
[<Sealed>]
type Performer(options: PerformerOptions) =
    let pending = ResizeArray<Slot>()
    let held = Queue<Slot>()
    let watches = ResizeArray<Watch>()
    let starts = Queue<unit -> unit>()

    /// The key of the effect at `placement`: the session's, the sequence of the step that emitted it and its position
    /// in that step. A restore hands an effect it sends again the placement it was first emitted under, so its key is
    /// the one its first attempt carried.
    let keyAt (placement: Fuaran.MVU.Placement) : string =
        IdempotencyKey.make options.Session placement.Sequence placement.Position

    /// Follow a stream or a watch through the client's transport, handing each event to `emit`, labelled `label`,
    /// until it is stopped: the resource it is, which stops it, abandoning the request in flight.
    let follow
        (label: string)
        (run: StreamStop -> ('item -> unit) -> Async<Result<unit, CallError>>)
        (toMsg: StreamEvent<'item> -> 'msg)
        (emit: Fuaran.MVU.Deliver<'msg>)
        : IDisposable =
        let stop = StreamStop()

        let hand (event: StreamEvent<'item>) =
            if not stop.IsStopped then
                options.Enter(fun () -> emit label (toMsg event))

        Async.StartImmediate(
            async {
                let! outcome = async {
                    try
                        return! run stop (StreamEvent.Item >> hand)
                    with ex ->
                        return Error(CallError.Transport(ex.Message, None))
                }

                hand (StreamEvent.Ended outcome)
            }
        )

        { new IDisposable with
            member _.Dispose() = stop.Stop()
        }

    /// Deliver every held reply, in order. The first delivery outside a drain opens one; the runtime then finds
    /// its queue empty and calls `DrainEnded`, which delivers the rest into that same drain.
    let release () =
        while held.Count > 0 do
            held.Dequeue().Deliver()

    let isWrite (d: MethodDescriptor) : bool =
        d.Method.Effect.Host = HostEffect.WritesHost

    /// Whether a call may have run: it succeeded, or its outcome is unknown (specification section 5.7).
    let mayHaveRun (reply: ElementReply) : bool =
        match reply with
        | Ok _
        | Error(CallError.Transport _)
        | Error CallError.Cancelled -> true
        | Error _ -> false

    /// The methods whose answers a call of this one makes stale.
    let madeStale (d: MethodDescriptor) : string list =
        match d.Method.ReadPolicy with
        | MethodReadPolicy.Invalidates methods -> methods |> List.map (fun id -> d.Contract + "." + id)
        | _ -> []

    /// Send what the drain collected: each call of a method declared `alone`, or kept out of batches by the host,
    /// alone; the rest as one batch.
    let rec flush () =
        if pending.Count > 0 then
            let slots = pending |> Seq.filter _.Live |> List.ofSeq
            pending.Clear()
            let principal = options.Principal()

            let alone, together =
                slots
                |> List.partition (fun slot ->
                    slot.Method.Alone
                    || options.Unbatched.Contains(MethodDescriptor.name slot.Method))

            if not together.IsEmpty then
                send principal together

            for one in alone do
                send principal [ one ]

    /// One batch, its slots in emission order. A call whose arguments could not
    /// be written ends unsent. A read is answered from the cache while its answer may be reused, and otherwise
    /// shares one element with an equal read emitted since the last write; a write is always an element of its own,
    /// and no read after it in the batch is answered from the cache or merged with one before it.
    and send (principal: string) (slots: Slot list) =
        let now = options.Clock()
        let planned = ResizeArray<BatchElement * ResizeArray<Slot>>()
        let mutable merged: Map<string * string, ResizeArray<Slot>> = Map.empty
        let mutable written = false

        for slot in slots do
            match slot.Body with
            | Error unsent -> slot.Settle(Error unsent) |> ignore
            | Ok body ->
                let element = {
                    Method = slot.Method
                    Body = body
                    Key = slot.Key
                }

                if isWrite slot.Method then
                    written <- true
                    merged <- Map.empty
                    planned.Add((element, ResizeArray [ slot ]))
                else
                    let cached =
                        if slot.Refresh || written then
                            None
                        else
                            options.Cache.Find(principal, slot.Method, body, now)

                    match cached with
                    | Some reply -> slot.Settle(Ok reply) |> ignore
                    | None ->
                        let same = MethodDescriptor.name slot.Method, body

                        match merged.TryFind same with
                        | Some waiting -> waiting.Add slot
                        | None ->
                            let waiting = ResizeArray [ slot ]
                            planned.Add((element, waiting))
                            merged <- merged.Add(same, waiting)

        match List.ofSeq planned with
        | [] -> finish slots
        | planned ->
            Async.StartImmediate(
                async {
                    let! result = async {
                        try
                            return! options.Sender.Send(planned |> List.map fst)
                        with ex ->
                            return Error(CallError.Transport(ex.Message, None))
                    }

                    options.Enter(fun () -> settle principal slots planned result)
                }
            )

    /// A batch was answered: settle every call with its own element's reply, or every call with the batch's one
    /// failure; keep what may be reused; drop what a write made stale and fetch the queries on it again; then
    /// deliver.
    and settle
        (principal: string)
        (slots: Slot list)
        (planned: (BatchElement * ResizeArray<Slot>) list)
        (result: Result<ElementReply list, CallError>)
        =
        let replies =
            match result with
            | Ok replies when replies.Length = planned.Length -> replies
            | Ok replies ->
                options.Report(BatchMiscounted(planned.Length, replies.Length))

                let failure =
                    CallError.Transport(
                        $"a batch of {planned.Length} calls was answered with {replies.Length} replies",
                        None
                    )

                planned |> List.map (fun _ -> Error failure)
            | Error failure -> planned |> List.map (fun _ -> Error failure)

        let answered = List.zip planned replies

        let stale =
            set [
                for (element, _), reply in answered do
                    if mayHaveRun reply then
                        yield! madeStale element.Method
            ]

        let now = options.Clock()

        for (element, waiting), reply in answered do
            let mutable read = false

            for slot in waiting do
                if slot.Settle reply then
                    read <- true

            // An answer is kept only when it read as the method's result, and never one a write of the same batch
            // made stale: sent singly, the two reach the server in no promised order.
            match reply with
            | Ok body when read && not (stale.Contains(MethodDescriptor.name element.Method)) ->
                options.Cache.Store(principal, element.Method, element.Body, body, now)
            | _ -> ()

        if not stale.IsEmpty then
            options.Cache.Invalidate stale

            for watch in List.ofSeq watches do
                if not watch.Stopped && stale.Contains(MethodDescriptor.name watch.Method) then
                    pending.Add(watch.Refresh())

        finish slots

    /// Deliver a settled batch, in emission order, as one drain.
    and finish (slots: Slot list) =
        for slot in slots do
            held.Enqueue slot

        release ()

        // A query's fetch that a write asked for, when no drain was opened to carry it.
        if pending.Count > 0 then
            flush ()

    /// Start a cached read as a resource. When `refresh` is `false`, a held answer within its declared lifetime is
    /// delivered with no request; when `refresh` is `true`, the held answer is delivered and a fresh request is still
    /// sent. With no held answer, or one past its lifetime, a request is sent in either case; while the resource
    /// stays listed, a call the contract says makes the method stale fetches again, and the passing of the held
    /// answer's lifetime does not fetch on its own.
    let startQuery
        (refresh: bool)
        (call: Call<'Result>)
        (reply: Result<'Result, CallError> -> 'reply)
        (kindOf: 'reply -> string)
        (toMsg: 'reply -> 'msg)
        : Fuaran.MVU.Started<'msg> =
        {
            Invocation = Delivery.invocation (MethodKind.queryId call.Method) options.Origin call
            Start =
                fun emit ->
                    let read = Delivery.reader call reply kindOf toMsg emit
                    let watch = Watch(call.Method, call.Body, read)
                    watches.Add watch

                    let hit =
                        match call.Body with
                        | Ok body ->
                            match options.Cache.Find(options.Principal(), call.Method, body, options.Clock()) with
                            | Some kept ->
                                let hand, _ = read (Ok kept)
                                hand ()
                                true
                            | None -> false
                        | Error _ -> false

                    if refresh || not hit then
                        pending.Add(watch.Refresh())

                    { new IDisposable with
                        member _.Dispose() =
                            watch.Stop()
                            watches.Remove watch |> ignore
                    }
        }

    /// The interpreter's `DrainEnded`. While replies are held, the drain that their first delivery opened takes
    /// the rest; otherwise the drain's calls are sent.
    member _.DrainEnded() : unit =
        if held.Count > 0 then
            release ()
        else
            flush ()

            while starts.Count > 0 do
                starts.Dequeue () ()

    /// A call as a handled effect: its invocation, and a performance that joins the drain's batch under the key of
    /// the placement the runtime hands it. `reply` makes the contract's reply value of the outcome, `kindOf` names
    /// that value's kind, the label it is handed over with, and `toMsg` is the application's message for it.
    member _.Call
        (
            call: Call<'Result>,
            reply: Result<'Result, CallError> -> 'reply,
            kindOf: 'reply -> string,
            toMsg: 'reply -> 'msg
        ) : Fuaran.MVU.Handled<'msg> =
        {
            Invocation = Delivery.invocation (MethodKind.callId call.Method) options.Origin call
            Perform =
                fun placement ->
                    Fuaran.MVU.Performance.Reply(fun deliver ->
                        let read = Delivery.reader call reply kindOf toMsg deliver
                        pending.Add(Slot(call.Method, call.Body, Some(keyAt placement), false, (fun () -> true), read)))
        }

    /// A cached read as a resource: while the model lists it, if an answer is held under the caller's identity within
    /// its declared lifetime, it delivers that answer and sends no request; with no held answer, or one past its
    /// lifetime, it fetches; and it fetches again whenever a call that the contract says makes it stale has run.
    /// While it remains listed, the passing of the held answer's lifetime does not fetch on its own.
    member _.Query
        (
            call: Call<'Result>,
            reply: Result<'Result, CallError> -> 'reply,
            kindOf: 'reply -> string,
            toMsg: 'reply -> 'msg
        ) : Fuaran.MVU.Started<'msg> =
        startQuery false call reply kindOf toMsg

    /// A cached read as a resource that opts in to asking again on start: while the model lists it, it delivers the
    /// answer held under the caller's identity if one is within its declared lifetime, then fetches fresh, and
    /// fetches again whenever a call that the contract says makes it stale has run.
    member _.RefreshQuery
        (
            call: Call<'Result>,
            reply: Result<'Result, CallError> -> 'reply,
            kindOf: 'reply -> string,
            toMsg: 'reply -> 'msg
        ) : Fuaran.MVU.Started<'msg> =
        startQuery true call reply kindOf toMsg

    /// A call of a method of shape `stream` as a resource (specification section 12): while the model lists it, each
    /// item is handed over as it arrives, then the outcome the stream ended in. When the model stops listing it, its
    /// request is abandoned, and nothing more is handed over.
    member _.Stream(call: Call<'Item>, toMsg: StreamEvent<'Item> -> 'msg) : Fuaran.MVU.Started<'msg> = {
        Invocation = Delivery.invocation (MethodKind.callId call.Method) options.Origin call
        Start =
            follow
                (MethodKind.reply call.Method)
                (fun stop deliver -> Client.stream options.Client call stop deliver)
                toMsg
    }

    /// The start of a job as a handled effect (specification section 13.1): the call is sent when the drain ends,
    /// under the key of the placement the runtime hands it, and answered with the job as the server started it, its handle among it.
    /// Keep the handle in the model: a watch is keyed by it, and a session restored from the model watches the job
    /// again by it.
    member _.StartJob(call: Call<'Result>, toMsg: Result<Job<'Result>, CallError> -> 'msg) : Fuaran.MVU.Handled<'msg> = {
        Invocation = Delivery.invocation (MethodKind.callId call.Method) options.Origin call
        Perform =
            fun placement ->
                Fuaran.MVU.Performance.Reply(fun deliver ->
                    starts.Enqueue(fun () ->
                        let key = keyAt placement

                        Async.StartImmediate(
                            async {
                                let! outcome = async {
                                    try
                                        return! Client.startJob options.Client (Some key) call
                                    with ex ->
                                        return Error(CallError.Transport(ex.Message, None))
                                }

                                options.Enter(fun () -> deliver (MethodKind.reply call.Method) (toMsg outcome))
                            }
                        )))
    }

    /// A job's watch as a resource keyed by its handle (specification section 13.5): while the model lists it, the
    /// job as it stands is handed over, then each change and its terminal state. `read` reads the job's result, as
    /// the call that started it does. Stopping the watch abandons its request and never the job, which runs on under
    /// its handle.
    member _.Watch
        (
            d: MethodDescriptor,
            read: string option -> Result<'Result, CallError>,
            handle: string,
            toMsg: StreamEvent<Job<'Result>> -> 'msg
        ) : Fuaran.MVU.Started<'msg> =
        {
            Invocation = {
                Kind = MethodKind.watchId d
                Args = Job.writeHandle handle |> Result.toOption
                Destination = Fuaran.MVU.Destination.Remote options.Origin
            }
            Start =
                follow
                    (MethodKind.reply d)
                    (fun stop deliver -> Client.watch options.Client d read handle stop deliver)
                    toMsg
        }

/// What generated code calls, and how a host builds a performer's options.
[<RequireQualifiedAccess>]
module Performer =

    /// `Performer.Call`, curried: what a generated `perform` writes per method.
    let call
        (performer: Performer)
        (call: Call<'Result>)
        (reply: Result<'Result, CallError> -> 'reply)
        (kindOf: 'reply -> string)
        (toMsg: 'reply -> 'msg)
        : Fuaran.MVU.Handled<'msg> =
        performer.Call(call, reply, kindOf, toMsg)

    /// `Performer.Query`, curried: what a generated `start` writes per method when reusing a fresh held answer.
    let query
        (performer: Performer)
        (call: Call<'Result>)
        (reply: Result<'Result, CallError> -> 'reply)
        (kindOf: 'reply -> string)
        (toMsg: 'reply -> 'msg)
        : Fuaran.MVU.Started<'msg> =
        performer.Query(call, reply, kindOf, toMsg)

    /// `Performer.RefreshQuery`, curried: what a generated `start` writes per method when the query opted in to
    /// asking again (`Refresh`).
    let refreshQuery
        (performer: Performer)
        (call: Call<'Result>)
        (reply: Result<'Result, CallError> -> 'reply)
        (kindOf: 'reply -> string)
        (toMsg: 'reply -> 'msg)
        : Fuaran.MVU.Started<'msg> =
        performer.RefreshQuery(call, reply, kindOf, toMsg)

    /// `Performer.Stream`, curried.
    let stream
        (performer: Performer)
        (call: Call<'Item>)
        (toMsg: StreamEvent<'Item> -> 'msg)
        : Fuaran.MVU.Started<'msg> =
        performer.Stream(call, toMsg)

    /// `Performer.StartJob`, curried.
    let startJob
        (performer: Performer)
        (call: Call<'Result>)
        (toMsg: Result<Job<'Result>, CallError> -> 'msg)
        : Fuaran.MVU.Handled<'msg> =
        performer.StartJob(call, toMsg)

    /// `Performer.Watch`, curried.
    let watch
        (performer: Performer)
        (d: MethodDescriptor)
        (read: string option -> Result<'Result, CallError>)
        (handle: string)
        (toMsg: StreamEvent<Job<'Result>> -> 'msg)
        : Fuaran.MVU.Started<'msg> =
        performer.Watch(d, read, handle, toMsg)

    /// The origin of a URL: its scheme and authority, in lower case. A text with no scheme is its own origin.
    let originOf (url: string) : string =
        match url.IndexOf "://" with
        | -1 -> url
        | at ->
            let rest = url.Substring(at + 3)

            let stop =
                [ '/'; '?'; '#' ]
                |> List.map (fun c -> rest.IndexOf c)
                |> List.filter (fun i -> i >= 0)
                |> List.fold min rest.Length

            (url.Substring(0, at + 3) + rest.Substring(0, stop)).ToLowerInvariant()

    /// Options over a client: a drain's calls sent through it as one batch (`BatchSender.batched`), the origin of the
    /// client's base, a cache of its own, no method kept out of batches beyond those declared `alone`, answers entered
    /// at once and reports dropped; a job, a stream and a watch go through the same client. A host changes what it
    /// needs with a record copy.
    let optionsOver
        (session: Session)
        (principal: unit -> string)
        (clock: unit -> int64)
        (client: Client)
        : PerformerOptions =
        {
            Session = session
            Sender = BatchSender.batched client
            Origin = originOf client.Base
            Principal = principal
            Clock = clock
            Cache = ReadCache()
            Unbatched = Set.empty
            Enter = fun run -> run ()
            Report = ignore
            Client = client
        }
