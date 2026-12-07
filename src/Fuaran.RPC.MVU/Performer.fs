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

    /// The reply kinds a method's call or query may produce: one, the reply that answers that method, named for
    /// it. A kind lists these, and the performer delivers no reply of any other kind.
    let replies (d: MethodDescriptor) : string list = [ MethodDescriptor.name d ]

    let private kind (id: string) (shape: Fuaran.MVU.Shape) (answers: Fuaran.MVU.Trust) (d: MethodDescriptor) =
        let declared =
            d.Method.Effect.Determinism
            |> Set.map (fun factor ->
                match factor with
                | DeterminismFactor.ClockFactor -> Fuaran.MVU.DeterminismSource.Clock
                | DeterminismFactor.RandomFactor -> Fuaran.MVU.DeterminismSource.Random
                | DeterminismFactor.NetworkFactor -> Fuaran.MVU.DeterminismSource.Network)

        let kind: Fuaran.MVU.EffectKind = {
            Id = id
            Shape = shape
            // The authority the method declares, in the host's vocabulary: what a principal must be admitted to
            // cause.
            Classes = Set.ofList d.Method.Authority
            // What the method says its answer depends on, and the network, which every remote call reads.
            Determinism = Set.add Fuaran.MVU.DeterminismSource.Network declared
            Answers = answers
            Replies = replies d
        }

        kind

    /// The kind of a method's call: one answer. Whose content an answer is, the host says.
    let call (answers: Fuaran.MVU.Trust) (d: MethodDescriptor) : Fuaran.MVU.EffectKind =
        kind (callId d) Fuaran.MVU.Shape.Call answers d

    /// The kind of a method's query: a resource that answers any number of times.
    let query (answers: Fuaran.MVU.Trust) (d: MethodDescriptor) : Fuaran.MVU.EffectKind =
        kind (queryId d) Fuaran.MVU.Shape.Stream answers d

/// What the performer tells its host.
type PerformerReport =
    /// A reply of a kind its method's kind does not list was not delivered: the method, and the reply's kind.
    | ReplyRefused of method: string * replyKind: string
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
    /// The methods (`<contract>.<method>`) that opt out of batching: each call of one is sent alone and delivered
    /// as soon as it is answered, held behind no other call.
    Unbatched: Set<string>
    /// How a sender's answer re-enters the host: every change the performer makes when a batch is answered, and
    /// every delivery, runs inside it. A single-threaded host runs it at once; a host that guards the runtime with
    /// a lock runs it under that lock.
    Enter: (unit -> unit) -> unit
    /// Where the performer's reports go.
    Report: PerformerReport -> unit
}

/// One call waiting for its outcome. `read` turns the outcome into the delivery it makes and says whether the
/// reply read as the method's result.
[<Sealed>]
type internal Slot
    (
        method: MethodDescriptor,
        body: Result<string, CallError>,
        refresh: bool,
        live: unit -> bool,
        read: ElementReply -> (unit -> unit) * bool
    ) =
    let mutable delivery: (unit -> unit) option = None

    member _.Method = method
    member _.Body = body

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

    member _.Refresh() : Slot =
        Slot(method, body, true, (fun () -> not stopped), read)

module internal Delivery =

    /// How a call's outcome becomes its delivery: the reply is read at the method's result type, made the
    /// contract's reply value, and handed over as the application's message only when its kind is one the method's
    /// kind lists.
    let reader
        (report: PerformerReport -> unit)
        (call: Call<'Result>)
        (reply: Result<'Result, CallError> -> 'reply)
        (kindOf: 'reply -> string)
        (toMsg: 'reply -> 'msg)
        (deliver: 'msg -> unit)
        : ElementReply -> (unit -> unit) * bool =
        fun answer ->
            let outcome = answer |> Result.bind call.Read
            let value = reply outcome
            let kind = kindOf value

            let hand () =
                if List.contains kind (MethodKind.replies call.Method) then
                    deliver (toMsg value)
                else
                    report (ReplyRefused(MethodDescriptor.name call.Method, kind))

            hand, Result.isOk outcome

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
/// the cache while the method's declared lifetime lasts, keeps a query fresh, and gives every call its own
/// idempotency key. It takes its transport through the sender it is built with and keeps no state outside itself.
///
/// The host wires three things: each contract's `perform` in the interpreter's `Effect`, each contract's `start` in
/// its `Resource`, and `DrainEnded` as the interpreter's `DrainEnded`.
[<Sealed>]
type Performer(options: PerformerOptions) =
    let pending = ResizeArray<Slot>()
    let held = Queue<Slot>()
    let watches = ResizeArray<Watch>()
    let mutable step = 0L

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

    /// Send what the drain collected: the methods that opted out each alone, the rest as one batch.
    let rec flush () =
        if pending.Count > 0 then
            let slots = pending |> Seq.filter _.Live |> Seq.indexed |> List.ofSeq
            pending.Clear()
            step <- step + 1L
            let drain = step
            let principal = options.Principal()

            let alone, together =
                slots
                |> List.partition (fun (_, slot) -> options.Unbatched.Contains(MethodDescriptor.name slot.Method))

            if not together.IsEmpty then
                send drain principal together

            for one in alone do
                send drain principal [ one ]

    /// One batch, its slots in emission order with their positions in the drain. A call whose arguments could not
    /// be written ends unsent. A read is answered from the cache while its answer may be reused, and otherwise
    /// shares one element with an equal read emitted since the last write; a write is always an element of its own,
    /// and no read after it in the batch is answered from the cache or merged with one before it.
    and send (drain: int64) (principal: string) (slots: (int * Slot) list) =
        let now = options.Clock()
        let planned = ResizeArray<BatchElement * ResizeArray<Slot>>()
        let mutable merged: Map<string * string, ResizeArray<Slot>> = Map.empty
        let mutable written = false

        for position, slot in slots do
            match slot.Body with
            | Error unsent -> slot.Settle(Error unsent) |> ignore
            | Ok body ->
                let element: BatchElement = {
                    Method = slot.Method
                    Body = body
                    Key = IdempotencyKey.make options.Session drain position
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

        let all = slots |> List.map snd

        match List.ofSeq planned with
        | [] -> finish all
        | planned ->
            Async.StartImmediate(
                async {
                    let! result = async {
                        try
                            return! options.Sender.Send(planned |> List.map fst)
                        with ex ->
                            return Error(CallError.Transport(ex.Message, None))
                    }

                    options.Enter(fun () -> settle principal all planned result)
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

    /// The interpreter's `DrainEnded`. While replies are held, the drain that their first delivery opened takes
    /// the rest; otherwise the drain's calls are sent.
    member _.DrainEnded() : unit =
        if held.Count > 0 then release () else flush ()

    /// A call as a handled effect: its invocation, and a performance that joins the drain's batch. `reply` makes
    /// the contract's reply value of the outcome, `kindOf` names that value's kind, and `toMsg` is the application's
    /// message for it.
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
                fun () ->
                    Fuaran.MVU.Performance.Reply(fun deliver ->
                        let read = Delivery.reader options.Report call reply kindOf toMsg deliver
                        pending.Add(Slot(call.Method, call.Body, false, (fun () -> true), read)))
        }

    /// A cached read as a resource: while the model lists it, it delivers the answer held under the caller's
    /// identity if one may still be reused, then the fresh one, and the fresh one again whenever a call that the
    /// contract says makes it stale has run.
    member _.Query
        (
            call: Call<'Result>,
            reply: Result<'Result, CallError> -> 'reply,
            kindOf: 'reply -> string,
            toMsg: 'reply -> 'msg
        ) : Fuaran.MVU.Started<'msg> =
        {
            Invocation = Delivery.invocation (MethodKind.queryId call.Method) options.Origin call
            Start =
                fun emit ->
                    let read = Delivery.reader options.Report call reply kindOf toMsg emit
                    let watch = Watch(call.Method, call.Body, read)
                    watches.Add watch

                    match call.Body with
                    | Ok body ->
                        match options.Cache.Find(options.Principal(), call.Method, body, options.Clock()) with
                        | Some kept ->
                            let hand, _ = read (Ok kept)
                            hand ()
                        | None -> ()
                    | Error _ -> ()

                    pending.Add(watch.Refresh())

                    { new IDisposable with
                        member _.Dispose() =
                            watch.Stop()
                            watches.Remove watch |> ignore
                    }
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

    /// `Performer.Query`, curried: what a generated `start` writes per method.
    let query
        (performer: Performer)
        (call: Call<'Result>)
        (reply: Result<'Result, CallError> -> 'reply)
        (kindOf: 'reply -> string)
        (toMsg: 'reply -> 'msg)
        : Fuaran.MVU.Started<'msg> =
        performer.Query(call, reply, kindOf, toMsg)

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

    /// Options over a client: each call sent singly through it, the origin of the client's base, a cache of its
    /// own, no method opted out, answers entered at once and reports dropped. A host changes what it needs with a
    /// record copy.
    let optionsOver
        (session: Session)
        (principal: unit -> string)
        (clock: unit -> int64)
        (client: Client)
        : PerformerOptions =
        {
            Session = session
            Sender = BatchSender.singly client
            Origin = originOf client.Base
            Principal = principal
            Clock = clock
            Cache = ReadCache()
            Unbatched = Set.empty
            Enter = fun run -> run ()
            Report = ignore
        }
