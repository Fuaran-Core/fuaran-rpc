// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open System
open System.Collections.Generic
open Fuaran.Core


/// A request as the host's HTTP adapter hands it to the server core. The adapter owns the framework: it strips the
/// base the methods are mounted at and any query component (section 5.1), and passes the rest as data.
type ServerRequest = {
    /// The HTTP method, as the request sent it.
    Method: string
    /// The path after the base, `<contract>/<method>` (section 5.1): no leading solidus, no query component.
    Route: string
    /// The request's header fields as HTTP gives them: names in any case, each value with the white space around it
    /// removed, one entry per field line.
    Headers: (string * string) list
    /// The body's bytes, exactly as they arrived.
    Body: byte[]
}

/// The reply the server core answers, for the host's adapter to write.
type ServerReply = {
    /// The HTTP status.
    Status: int
    /// The header fields to send.
    Headers: (string * string) list
    /// The body, as text to send as UTF-8; `None` for a reply with no body (a 204).
    Body: string option
}

/// The reply of a server that serves the binary profile (specification section 10.5), for the host's adapter to
/// write: the same reply, with a body that is bytes. The body of a call that ran in the binary encoding is its binary
/// document; every other body is the UTF-8 bytes of the text `ServerReply` would carry.
type BinaryServerReply = {
    /// The HTTP status.
    Status: int
    /// The header fields to send.
    Headers: (string * string) list
    /// The body's bytes; `None` for a reply with no body (a 204).
    Body: byte[] option
}

/// The largest request body a host reads (section 5.6, check 6). A host states its limit explicitly: either a ceiling
/// in bytes or `Unbounded` when no limit is set by the server core (for example, when the surrounding HTTP adapter
/// enforces the limit itself).
[<RequireQualifiedAccess>]
type BodyLimit =
    /// Refuse any request body larger than `bytes` bytes (`DecodeCode.LimitExceeded`, HTTP 413).
    | Bytes of bytes: int
    /// No body-size limit enforced by the server core.
    | Unbounded

/// The call-specific data carried by an `Admission` for a method invocation (`call`, `job`, `stream`, or `$batch`
/// member): absent for a `$watch` (section 13.5), which carries no schema version, method arguments, or idempotency
/// key.
type CallAdmission = {
    /// The schema version the request states and the method serves (section 7.3).
    Version: int
    /// The arguments, by name, at their declared types.
    Arguments: Arguments
    /// The call's idempotency key (section 11.4), when it carries one: a batch's member `key`, or the field
    /// `Fuaran-Rpc-Idempotency-Key` of a call sent alone. A host that keeps keys keeps them here, for the principal;
    /// one that keeps none ignores it.
    Key: string option
}

/// Whether an `Admission` is for a method invocation or for watching a held job (`$watch`, section 13.5).
[<RequireQualifiedAccess>]
type AdmissionKind =
    /// A method call (`call`, `job`, `stream`, or `$batch` member), carrying its schema version, decoded arguments,
    /// and optional idempotency key.
    | Call of call: CallAdmission
    /// A watch on a held job (`$watch`, section 13.5), carrying the job's handle. A watch carries no schema version,
    /// method arguments, or idempotency key, and cannot be answered with a `RecordedReply`.
    | Watch of handle: string

/// What a host decides a call or watch on at check 8 of section 5.6 (or section 13.5 for a watch): the method
/// descriptor, whether the request is a call (with its schema version, decoded arguments, and optional idempotency
/// key) or a watch on a held job's handle, and the request's W3C `traceparent` when present and well formed.
type Admission = {
    /// The method called, or the method of the job being watched. Its declaration carries what the host judges: its
    /// authority, effect, destination, what it may record, its audit kind and its rate limit.
    Method: MethodDescriptor
    /// Whether this admission is for a method call or a job watch.
    Kind: AdmissionKind
    /// The W3C Trace Context `traceparent` carried by the request, when present once and well formed at version `00`;
    /// `None` when absent, repeated, or malformed.
    Traceparent: string option
}

/// A reply a host recorded from an earlier call and can answer at admission in place of running the method
/// (section 5.6, check 8; section 11.4; section 13.1).
[<RequireQualifiedAccess>]
type RecordedReply =
    /// The result of a method of shape `call` (section 5.4, section 11.5): `Some text` in canonical JSON for a
    /// method that declares a result type, or `None` for one that declares `nothing`.
    | Result of body: string option
    /// The opening job document of a method of shape `job` (section 13.1, status 202), carrying its handle and
    /// state when started.
    | Job of job: Job<string option>
    /// An error envelope ending a call, batch member, job start, or stream opening before its first frame
    /// (section 5.5, section 6).
    | Error of error: CallError

/// What a host's admission decides for a call the server core has read (section 5.6, check 8).
[<RequireQualifiedAccess>]
type AdmissionResult<'Context> =
    /// Run the method under `context`.
    | Run of context: 'Context
    /// Refuse or reject the call with `error`; the method does not run.
    | Refuse of error: CallError
    /// Answer the call with `reply` from the host's record; the method does not run.
    | Replay of reply: RecordedReply

/// What an admitted call answered, handed to the host's completion hook before the reply leaves.
[<RequireQualifiedAccess>]
type CallOutcome =
    /// A reply that can be recorded and answered at a later admission: a `call` result, a `job` start document, or
    /// a `CallError` envelope.
    | Replied of reply: RecordedReply
    /// A method of shape `stream` opened its frame sequence (section 12.2); frames are written afterwards as the
    /// body is produced and are not handed to the hook.
    | StreamOpened

/// The seam the host fills: everything the server core does not decide. The principal, who the caller is, is the
/// host's to establish from the request before it is served (a credential, a cookie, a client certificate: section
/// 5.2), and is passed to every admission and completion.
type ServerHost<'Principal, 'Context> = {
    /// The largest body the host reads (section 5.6, check 6): a ceiling in bytes or `BodyLimit.Unbounded`.
    MaxBodyBytes: BodyLimit
    /// The maximum number of contiguous read-only (`Pure` or `ReadsHost`) calls a `$batch` request may overlap at once
    /// (section 11.3). Values `<= 1` clamp to `1` (strictly serial execution); `WritesHost` and unresolved calls
    /// always act as serial barriers.
    BatchConcurrency: int
    /// Admit a call or watch the server core has read (section 5.6, check 8; section 13.5 for `$watch`), before the
    /// method runs or the job's state is read: enforce the authority the method declares, the host's policy, any
    /// approval the call needs, the host's replay record (for `AdmissionKind.Call` only) and the method's rate limit.
    /// Answer `Run` with the context the method runs under (ignored for `AdmissionKind.Watch`), `Refuse` with the
    /// error that ends the call or watch (`Rejected` with category `Auth` for authority the principal does not hold,
    /// `Refused` with reason `Policy` or `Approval`, `Rejected` with category `User` for a key reused with another
    /// method or arguments, `Rejected` with category `RateLimit`), or `Replay` with a `RecordedReply` answered without
    /// running the method (`AdmissionKind.Call` only; answering `Replay` for `AdmissionKind.Watch` is a host fault).
    Admit: 'Principal -> Admission -> Async<AdmissionResult<'Context>>
    /// Told the outcome of each call `Admit` answered `Run` for, once per call and once per member of a batch, and
    /// awaited before the reply leaves so a host's record can be durable before any caller sees the answer. If it
    /// raises, the call is answered `Rejected` with category `System` ("the host failed") without the exception's text.
    Complete: 'Principal -> Admission -> CallOutcome -> Async<unit>
    /// Told once, with the method's name (`<contract>.<method>`), the principal, the request's `traceparent` (when
    /// present once and well formed at version `00`) and the exception, whenever a host-supplied function (argument
    /// decoder, admission, method handler, result encoder, job start or job work, stream opening or producer, or
    /// completion hook) raises an exception while the request's own `Async.CancellationToken` is not cancelled. An
    /// exception raised by this sink is contained and never changes the reply.
    OnFault: string -> 'Principal -> string option -> exn -> unit
}

/// Defaults and builders for `ServerHost`.
[<RequireQualifiedAccess>]
module ServerHost =

    /// The default `BatchConcurrency` (`8`) for contiguous read-only `$batch` spans.
    [<Literal>]
    let DefaultBatchConcurrency = 8

    let private completedUnit: Async<unit> = async.Return()

    /// A completion hook that records nothing and completes at once.
    let noComplete (_: 'Principal) (_: Admission) (_: CallOutcome) : Async<unit> = completedUnit

    /// A fault sink that discards reported faults.
    let noFault (_: string) (_: 'Principal) (_: string option) (_: exn) : unit = ()

    /// Build a `ServerHost` with the stated `maxBodyBytes` limit, `BatchConcurrency = DefaultBatchConcurrency` (`8`),
    /// `Complete = noComplete`, `OnFault = noFault`, and the admission given.
    let defaults
        (maxBodyBytes: BodyLimit)
        (admit: 'Principal -> Admission -> Async<AdmissionResult<'Context>>)
        : ServerHost<'Principal, 'Context> =
        {
            MaxBodyBytes = maxBodyBytes
            BatchConcurrency = DefaultBatchConcurrency
            Admit = admit
            Complete = noComplete
            OnFault = noFault
        }

    /// Set `MaxBodyBytes` on a `ServerHost`.
    let withMaxBodyBytes
        (maxBodyBytes: BodyLimit)
        (host: ServerHost<'Principal, 'Context>)
        : ServerHost<'Principal, 'Context> =
        {
            host with
                MaxBodyBytes = maxBodyBytes
        }

    /// Set `BatchConcurrency` on a `ServerHost` (clamped at execution time so `<= 1` runs serially at `1`).
    let withBatchConcurrency
        (batchConcurrency: int)
        (host: ServerHost<'Principal, 'Context>)
        : ServerHost<'Principal, 'Context> =
        {
            host with
                BatchConcurrency = batchConcurrency
        }

    /// Set `Complete` on a `ServerHost`.
    let withComplete
        (complete: 'Principal -> Admission -> CallOutcome -> Async<unit>)
        (host: ServerHost<'Principal, 'Context>)
        : ServerHost<'Principal, 'Context> =
        { host with Complete = complete }

    /// Set `OnFault` on a `ServerHost`.
    let withOnFault
        (onFault: string -> 'Principal -> string option -> exn -> unit)
        (host: ServerHost<'Principal, 'Context>)
        : ServerHost<'Principal, 'Context> =
        { host with OnFault = onFault }

/// Why a table does not register an entry (section 5.6, check 1, and section 8.2).
[<RequireQualifiedAccess>]
type RegistrationFault =
    /// The method declares no authority, so no host could say who may call it (section 3.6).
    | NoAuthority of methodName: string
    /// A dispatch entry whose method's shape is not `call`.
    | NotACall of methodName: string
    /// A job entry whose method's shape is not `job`.
    | NotAJob of methodName: string
    /// A stream entry whose method's shape is not `stream`.
    | NotAStream of methodName: string
    /// A second entry for a route the table already holds.
    | Duplicate of methodName: string

/// The methods a server serves, by route: built by `Server.register` or `Server.registerProfiles`, which refuse what
/// they may not hold.
type ServerTable<'Context> = private {
    Entries: Map<string, DispatchEntry<'Context>>
    Jobs: Map<string, JobEntry<'Context>>
    Streams: Map<string, StreamEntry<'Context>>
}

/// A reply whose body is written as it is produced: a stream (section 12.2) or a watch (section 13.5). The host's
/// adapter sends the status and the header fields, then runs `Body` with a function that writes one piece of the body
/// and answers `false` once the caller has gone: the adapter closes the reply when `Body` finishes, and the server
/// writes nothing after a `false`.
type StreamingReply = {
    /// The HTTP status.
    Status: int
    /// The header fields to send.
    Headers: (string * string) list
    /// Write the body, piece by piece, through the adapter's writer.
    Body: (byte[] -> Async<bool>) -> Async<unit>
}

/// What a server of the further profiles answers: a reply whose body is whole, as the core profile's always is, or
/// one whose body is written as it is produced.
[<RequireQualifiedAccess>]
type ServerAnswer =
    | Reply of reply: ServerReply
    | Streaming of reply: StreamingReply

[<RequireQualifiedAccess>]
type private WaitStep =
    | Immediate of (int * JobState<string option>) option
    | Parked of id: int

[<RequireQualifiedAccess>]
type private BatchSegment<'Context> =
    | ReadSpan of items: (int * BatchCall * DispatchEntry<'Context>)[]
    | Barrier of index: int * call: BatchCall * entry: DispatchEntry<'Context> option

[<RequireQualifiedAccess>]
type private SpanClaim =
    | Run of index: int
    | Stop
    | Cancel

/// One job a store holds: its owner, its method and its state, and who waits for the state to change.
[<Sealed>]
type internal HeldJob<'Principal>(owner: 'Principal, d: MethodDescriptor, handle: string) =
    let sync = obj ()
    let waiting = ResizeArray<int * (unit -> unit)>()
    let mutable nextWaiter = 0
    let mutable version = 0
    let mutable state: JobState<string option> = JobState.Queued
    let mutable forgotten = false

    let removeWaiter (id: int) : unit =
        let mutable i = 0

        while i < waiting.Count do
            if fst waiting.[i] = id then
                waiting.RemoveAt i
            else
                i <- i + 1

    let drainWaiters () : (unit -> unit)[] =
        let woken = Array.init waiting.Count (fun i -> snd waiting.[i])
        waiting.Clear()
        woken

    member _.Owner = owner
    member _.Method = d
    member _.Handle = handle

    member _.Current() : int * JobState<string option> = lock sync (fun () -> version, state)

    member _.Job: Job<string option> =
        let current = lock sync (fun () -> state)
        { Handle = handle; State = current }

    /// Move the job to a new state, unless it has reached a terminal one, and wake whoever waits outside the lock.
    /// Answers `true` when this call moved the job into a terminal state.
    member _.Move(next: JobState<string option>) : bool =
        let becameTerminal, woken =
            lock sync (fun () ->
                if Job.isTerminal state || next = state then
                    false, [||]
                else
                    version <- version + 1
                    state <- next
                    Job.isTerminal next, drainWaiters ())

        for wake in woken do
            wake ()

        becameTerminal

    /// Report how much of a running job is done, from 0 to 1, and wake whoever waits outside the lock.
    member _.Progress(progress: float) : unit =
        if progress >= 0.0 && progress <= 1.0 then
            let p = if progress = 0.0 then 0.0 else progress
            let next = JobState.Running(Some p)

            let woken =
                lock sync (fun () ->
                    match state with
                    | JobState.Running _ when not forgotten && next <> state ->
                        version <- version + 1
                        state <- next
                        drainWaiters ()
                    | _ -> [||])

            for wake in woken do
                wake ()

    /// Mark the job forgotten and wake whoever waits outside the lock.
    member _.Forget() : unit =
        let woken =
            lock sync (fun () ->
                if forgotten then
                    [||]
                else
                    forgotten <- true
                    drainWaiters ())

        for wake in woken do
            wake ()

    /// The job's state once its version is past `seenVersion`, or `None` once the store has forgotten the job with no
    /// newer state; at once when either already holds.
    member _.After(seenVersion: int) : Async<(int * JobState<string option>) option> = async {
        let! ct = Async.CancellationToken

        return!
            Async.FromContinuations(fun (resume, _, ccont) ->
                if ct.IsCancellationRequested then
                    ccont (OperationCanceledException())
                else
                    let mutable settled = false
                    let mutable registration: IDisposable option = None

                    let step =
                        lock sync (fun () ->
                            if version > seenVersion then
                                settled <- true
                                WaitStep.Immediate(Some(version, state))
                            elif forgotten then
                                settled <- true
                                WaitStep.Immediate None
                            else
                                nextWaiter <- nextWaiter + 1
                                let id = nextWaiter

                                let wake () =
                                    let outcome =
                                        lock sync (fun () ->
                                            if settled then
                                                None
                                            else
                                                settled <- true
                                                let reg = registration
                                                registration <- None

                                                let next =
                                                    if version > seenVersion then Some(version, state) else None

                                                Some(next, reg))

                                    match outcome with
                                    | None -> ()
                                    | Some(next, reg) ->
                                        match reg with
                                        | Some r -> r.Dispose()
                                        | None -> ()

                                        resume next

                                waiting.Add(id, wake)
                                WaitStep.Parked id)

                    match step with
                    | WaitStep.Immediate answer -> resume answer
                    | WaitStep.Parked id ->
                        let onCancel () =
                            let cancelled =
                                lock sync (fun () ->
                                    if settled then
                                        None
                                    else
                                        settled <- true
                                        removeWaiter id
                                        let reg = registration
                                        registration <- None
                                        Some reg)

                            match cancelled with
                            | None -> ()
                            | Some reg ->
                                match reg with
                                | Some r -> r.Dispose()
                                | None -> ()

                                ccont (OperationCanceledException())

                        let reg = ct.Register(Action onCancel) :> IDisposable

                        let disposeNow =
                            lock sync (fun () ->
                                if settled then
                                    true
                                else
                                    registration <- Some reg
                                    false)

                        if disposeNow then
                            reg.Dispose()
                        elif ct.IsCancellationRequested then
                            onCancel ())
    }

[<Sealed>]
type private FinishedNode<'Principal>(handle: string, held: HeldJob<'Principal>, finishedAt: TimeSpan) =
    member _.Handle = handle
    member _.Held = held
    member _.FinishedAt = finishedAt
    member val Prev: FinishedNode<'Principal> option = None with get, set
    member val Next: FinishedNode<'Principal> option = None with get, set

/// Defaults for `JobStore`.
[<RequireQualifiedAccess>]
module JobStore =

    /// How long a finished job is held by default when constructed without explicit retention bounds (15 minutes).
    let DefaultFinishedHold: TimeSpan = TimeSpan.FromMinutes 15.0

    /// The maximum number of finished jobs held by default when constructed without explicit retention bounds.
    [<Literal>]
    let DefaultMaxFinished: int = 1024

/// The jobs a server holds (specification section 13), by handle, each for the caller that started it. `mint` is the
/// host's source of handles: each must be a handle (section 13.2) that cannot be guessed from the others, which one
/// holding 128 bits drawn at random meets. `schedule` is handed a queued job's beginning and calls it when the host
/// lets the job begin: `fun begin -> begin ()` begins each job at once. Finished jobs are held on `clock` for up to
/// `holdDuration` and at most `maxFinished` finished jobs at once; past either bound the oldest finished jobs are let
/// go, while queued and running jobs are never let go. `Forget` lets any job go immediately. Safe to call from any
/// number of threads: `mint` and `clock` run under the store's lock, and `schedule`, the job's work and woken watch
/// continuations run outside it.
[<Sealed>]
type JobStore<'Principal when 'Principal: equality>
    (
        mint: unit -> string,
        schedule: (unit -> unit) -> unit,
        clock: unit -> TimeSpan,
        holdDuration: TimeSpan,
        maxFinished: int
    ) =
    let holdDuration =
        if holdDuration < TimeSpan.Zero then
            TimeSpan.Zero
        else
            holdDuration

    let maxFinished = if maxFinished < 0 then 0 else maxFinished
    let sync = obj ()
    let jobs = Dictionary<string, HeldJob<'Principal>>()
    let finishedByHandle = Dictionary<string, FinishedNode<'Principal>>()
    let mutable finishedHead: FinishedNode<'Principal> option = None
    let mutable finishedTail: FinishedNode<'Principal> option = None
    let mutable finishedCount = 0

    let unlinkFinished (node: FinishedNode<'Principal>) : unit =
        match node.Prev with
        | Some prev -> prev.Next <- node.Next
        | None -> finishedHead <- node.Next

        match node.Next with
        | Some next -> next.Prev <- node.Prev
        | None -> finishedTail <- node.Prev

        node.Prev <- None
        node.Next <- None
        finishedByHandle.Remove node.Handle |> ignore
        finishedCount <- finishedCount - 1

    let enqueueFinished (handle: string) (held: HeldJob<'Principal>) (finishedAt: TimeSpan) : unit =
        let node = FinishedNode<'Principal>(handle, held, finishedAt)
        node.Prev <- finishedTail

        match finishedTail with
        | Some tail -> tail.Next <- Some node
        | None -> finishedHead <- Some node

        finishedTail <- Some node
        finishedByHandle.[handle] <- node
        finishedCount <- finishedCount + 1

    let evictLocked (now: TimeSpan) : HeldJob<'Principal> list =
        let mutable evicted = []
        let mutable keepGoing = true

        while keepGoing do
            match finishedHead with
            | Some oldest when now - oldest.FinishedAt >= holdDuration || finishedCount > maxFinished ->
                unlinkFinished oldest
                jobs.Remove oldest.Handle |> ignore
                evicted <- oldest.Held :: evicted
            | _ -> keepGoing <- false

        evicted

    let releaseAll (evicted: HeldJob<'Principal> list) : unit =
        for held in evicted do
            held.Forget()

    let finishJob (held: HeldJob<'Principal>) (outcome: Result<string option, CallError>) : unit =
        let terminal =
            match outcome with
            | Ok result -> JobState.Succeeded result
            | Error e -> JobState.Failed e

        if held.Move terminal then
            let evicted =
                lock sync (fun () ->
                    let now = clock ()

                    match jobs.TryGetValue held.Handle with
                    | true, current when
                        obj.ReferenceEquals(current, held)
                        && not (finishedByHandle.ContainsKey held.Handle)
                        ->
                        enqueueFinished held.Handle held now
                    | _ -> ()

                    evictLocked now)

            releaseAll evicted

    /// A job store using an elapsed clock from construction, holding finished jobs for up to
    /// `JobStore.DefaultFinishedHold` (15 minutes) and at most `JobStore.DefaultMaxFinished` (1024) finished jobs.
    new(mint: unit -> string, schedule: (unit -> unit) -> unit) =
        let started = DateTime.UtcNow

        JobStore<'Principal>(
            mint,
            schedule,
            (fun () -> DateTime.UtcNow - started),
            JobStore.DefaultFinishedHold,
            JobStore.DefaultMaxFinished
        )

    /// Start a job for `owner`: hold it under a new handle, queued; when `schedule` begins it, move it to `running`
    /// and run `work` with a reporter of that job's progress from 0 to 1, then move it to its end. Answers the job as
    /// it stands once it has been scheduled, or why it could not be started.
    member _.Start
        (owner: 'Principal, d: MethodDescriptor, work: (float -> unit) -> Async<Result<string option, CallError>>)
        : Result<Job<string option>, string> =
        let evicted, created =
            lock sync (fun () ->
                let evicted = evictLocked (clock ())
                let handle = mint ()

                if not (Job.isHandle handle) then
                    evicted, Error $"the host minted '{handle}', which is not a handle"
                elif jobs.ContainsKey handle then
                    evicted, Error "the host minted a handle it already holds"
                else
                    let held = HeldJob<'Principal>(owner, d, handle)
                    jobs.[handle] <- held
                    evicted, Ok held)

        releaseAll evicted

        match created with
        | Error reason -> Error reason
        | Ok held ->
            schedule (fun () ->
                Async.StartImmediate(
                    async {
                        held.Move(JobState.Running None) |> ignore

                        let! outcome = async {
                            try
                                return! work held.Progress
                            with _ ->
                                return Error(CallError.Rejected(Category.System, "the host failed"))
                        }

                        finishJob held outcome
                    }
                ))

            Ok held.Job

    /// Say how much of a running job is done, from 0 to 1. A job that is not running is left as it is.
    member _.Progress(handle: string, progress: float) : unit =
        let found =
            lock sync (fun () ->
                match jobs.TryGetValue handle with
                | true, held -> Some held
                | _ -> None)

        match found with
        | Some held -> held.Progress progress
        | None -> ()

    /// End a job that has not ended, with the outcome its work reached: for a host whose work runs elsewhere and
    /// reports here. A job that has ended keeps its end, and the outcome its own work answers later is ignored.
    member _.Complete(handle: string, outcome: Result<string option, CallError>) : unit =
        let found =
            lock sync (fun () ->
                match jobs.TryGetValue handle with
                | true, held -> Some held
                | _ -> None)

        match found with
        | Some held -> finishJob held outcome
        | None -> ()

    /// The job held under a handle, for its owner; `None` for a handle the store does not hold and for another
    /// caller's, which are not told apart (section 13.2).
    member _.Find(owner: 'Principal, handle: string) : Job<string option> option =
        let evicted, found =
            lock sync (fun () ->
                let evicted = evictLocked (clock ())

                let found =
                    match jobs.TryGetValue handle with
                    | true, held when held.Owner = owner -> Some held
                    | _ -> None

                evicted, found)

        releaseAll evicted
        found |> Option.map _.Job

    /// Let a job go: its handle is then answered `notFound`, and any active watch waiting on it wakes and ends.
    member _.Forget(handle: string) : unit =
        let removed =
            lock sync (fun () ->
                match finishedByHandle.TryGetValue handle with
                | true, node -> unlinkFinished node
                | _ -> ()

                match jobs.TryGetValue handle with
                | true, held ->
                    jobs.Remove handle |> ignore
                    Some held
                | _ -> None)

        match removed with
        | Some held -> held.Forget()
        | None -> ()

    member internal _.Held(owner: 'Principal, handle: string) : HeldJob<'Principal> option =
        let evicted, found =
            lock sync (fun () ->
                let evicted = evictLocked (clock ())

                let found =
                    match jobs.TryGetValue handle with
                    | true, held when held.Owner = owner -> Some held
                    | _ -> None

                evicted, found)

        releaseAll evicted
        found

/// The server core.
[<RequireQualifiedAccess>]
module Server =

    /// The media type of every document of this binding (section 5.2).
    [<Literal>]
    let MediaType = "application/json"

    let private sameName (a: string) (b: string) =
        String.Equals(a, b, StringComparison.OrdinalIgnoreCase)

    let private fields (name: string) (headers: (string * string) list) : string list =
        headers |> List.filter (fun (n, _) -> sameName n name) |> List.map snd

    let private tabled
        (entries: DispatchEntry<'Context> list)
        (jobs: JobEntry<'Context> list)
        (streams: StreamEntry<'Context> list)
        : Result<ServerTable<'Context>, RegistrationFault list> =
        let authority (d: MethodDescriptor) =
            if List.isEmpty d.Method.Authority then
                Some(RegistrationFault.NoAuthority(MethodDescriptor.name d))
            else
                None

        let faults, table =
            (([], Map.empty), entries)
            ||> List.fold (fun (faults, table) entry ->
                let name = MethodDescriptor.name entry.Method
                let route = MethodDescriptor.route entry.Method

                match authority entry.Method with
                | Some fault -> fault :: faults, table
                | None when entry.Method.Method.Shape <> Fuaran.Core.Idl.MethodShape.Call ->
                    RegistrationFault.NotACall name :: faults, table
                | None when Map.containsKey route table -> RegistrationFault.Duplicate name :: faults, table
                | None -> faults, Map.add route entry table)

        let faults, jobTable =
            ((faults, Map.empty), jobs)
            ||> List.fold (fun (faults, jobTable) entry ->
                let name = MethodDescriptor.name entry.Method
                let route = MethodDescriptor.route entry.Method

                match authority entry.Method with
                | Some fault -> fault :: faults, jobTable
                | None when entry.Method.Method.Shape <> Fuaran.Core.Idl.MethodShape.Job ->
                    RegistrationFault.NotAJob name :: faults, jobTable
                | None when Map.containsKey route table || Map.containsKey route jobTable ->
                    RegistrationFault.Duplicate name :: faults, jobTable
                | None -> faults, Map.add route entry jobTable)

        let faults, streamTable =
            ((faults, Map.empty), streams)
            ||> List.fold (fun (faults, streamTable) entry ->
                let name = MethodDescriptor.name entry.Method
                let route = MethodDescriptor.route entry.Method

                match authority entry.Method with
                | Some fault -> fault :: faults, streamTable
                | None when entry.Method.Method.Shape <> Fuaran.Core.Idl.MethodShape.Stream ->
                    RegistrationFault.NotAStream name :: faults, streamTable
                | None when
                    Map.containsKey route table
                    || Map.containsKey route jobTable
                    || Map.containsKey route streamTable
                    ->
                    RegistrationFault.Duplicate name :: faults, streamTable
                | None -> faults, Map.add route entry streamTable)

        if List.isEmpty faults then
            Ok {
                Entries = table
                Jobs = jobTable
                Streams = streamTable
            }
        else
            Error(List.rev faults)

    /// A table of dispatch entries: every entry, or every fault. An entry whose method declares no authority, whose
    /// shape is not `call`, or whose route the table already holds is refused by name; nothing is registered unless
    /// everything is.
    let register (entries: DispatchEntry<'Context> list) : Result<ServerTable<'Context>, RegistrationFault list> =
        tabled entries [] []

    /// A table of the further profiles (sections 11 to 13): dispatch entries of methods of shape `call`, job entries
    /// of methods of shape `job`, and stream entries of methods of shape `stream`. Every entry, or every fault, as
    /// `register` says.
    let registerProfiles
        (entries: DispatchEntry<'Context> list)
        (jobs: JobEntry<'Context> list)
        (streams: StreamEntry<'Context> list)
        : Result<ServerTable<'Context>, RegistrationFault list> =
        tabled entries jobs streams

    /// The entry a table holds at a route, compared exactly and case-sensitively (section 5.1), or `None`.
    let tryEntry (table: ServerTable<'Context>) (route: string) : DispatchEntry<'Context> option =
        Map.tryFind route table.Entries

    /// The job entry a table holds at a route, or `None`.
    let tryJob (table: ServerTable<'Context>) (route: string) : JobEntry<'Context> option = Map.tryFind route table.Jobs

    /// The stream entry a table holds at a route, or `None`.
    let tryStream (table: ServerTable<'Context>) (route: string) : StreamEntry<'Context> option =
        Map.tryFind route table.Streams

    /// The schema version a request states (section 7.2): its `Fuaran-Rpc-Schema` field, when it carries exactly one.
    let statedVersion (headers: (string * string) list) : int option =
        match fields Negotiation.Header headers with
        | [ value ] -> Negotiation.version value
        | _ -> None

    /// The key a call sent alone carries (section 11.4): its `Fuaran-Rpc-Idempotency-Key` field, when it carries
    /// exactly one and its value is of the form of a key. A value of any other form is no key.
    let statedKey (headers: (string * string) list) : string option =
        match fields Batch.KeyHeader headers with
        | [ value ] when Batch.isKey value -> Some value
        | _ -> None

    /// The W3C Trace Context `traceparent` a request carries: its `traceparent` field, when it carries exactly one and
    /// its value is well formed at version `00`. A repeated or malformed value is read as absent.
    let statedTraceparent (headers: (string * string) list) : string option = Trace.tryFromHeaders headers

    let private systemFallback = CallError.Rejected(Category.System, "")

    /// The envelope a server can send for an error: the error itself, or, for one with no canonical text (a message
    /// holding an unpaired surrogate), a `system` rejection with no message.
    let private sendable (e: CallError) : CallError =
        match Envelope.tryToJson e with
        | Ok _ -> e
        | Error _ -> systemFallback

    /// The reply that carries an envelope (section 5.5), with the status section 6.8 gives it, `Content-Type`,
    /// `Cache-Control: no-store` (section 5.4) and, on a rate-limited rejection, `Retry-After`, rendered in a single
    /// pass. An envelope with no canonical text (a message holding an unpaired surrogate) is sent as a `system`
    /// rejection with no message; a `decode` of a reply, which only a caller constructs, has no status of its own and
    /// is sent with 500.
    let errorReply (e: CallError) : ServerReply =
        let e, wire =
            match Envelope.tryToJson e with
            | Ok j -> e, j
            | Error _ -> systemFallback, Envelope.toJson systemFallback

        let body =
            match Canonical.tryWrite Rendering.CrossHost wire with
            | Ok body -> body
            | Error reason -> failwith $"the system rejection has no canonical text: {reason}"

        let retryAfter =
            match e with
            | CallError.Rejected(Category.RateLimit seconds, _) -> [ "Retry-After", string seconds ]
            | _ -> []

        {
            Status = CallError.defaultStatus e |> Option.defaultValue 500
            Headers = [ "Content-Type", MediaType; "Cache-Control", "no-store" ] @ retryAfter
            Body = Some body
        }

    /// A request that is not of this binding (section 5.6, checks 2 to 4): `rejected`, category `user`, at its own
    /// status, with any field that status names.
    let private notOfThisBinding (status: int) (extra: (string * string) list) (message: string) : ServerReply =
        let reply = errorReply (CallError.Rejected(Category.User, message))

        {
            reply with
                Status = status
                Headers = reply.Headers @ extra
        }

    let private hostFailed = CallError.Rejected(Category.System, "the host failed")

    let private mismatchError (d: MethodDescriptor) : CallError =
        CallError.Rejected(
            Category.System,
            $"the answer of {MethodDescriptor.name d} does not match what the method declares it answers"
        )

    let private replyDecodeError =
        CallError.Rejected(Category.System, "a reply the host relied on could not be read")

    let private settledError (e: CallError) : CallError =
        match e with
        | CallError.Decode(DecodeSubject.Reply, _) -> replyDecodeError
        | _ -> sendable e

    /// What a run answered, as a reply carries it (section 5.4). An answer that does not match what the method declares
    /// (a body for a method that answers nothing, none for one that answers a value) is the host's fault, and so is a
    /// `decode` of a reply, which a server never sends (section 6.3): each is `rejected`, category `system`.
    let private settled (d: MethodDescriptor) (answer: Result<string option, CallError>) : CallReply =
        match answer, d.Method.Result with
        | Ok(Some body), Some _ -> Ok(Some body)
        | Ok None, None -> Ok None
        | Ok _, _ -> Error(mismatchError d)
        | Error e, _ -> Error(settledError e)

    let private settledRecordedCall (d: MethodDescriptor) (recorded: RecordedReply) : CallReply =
        match recorded with
        | RecordedReply.Result body -> settled d (Ok body)
        | RecordedReply.Error e -> Error(settledError e)
        | RecordedReply.Job _ -> Error(mismatchError d)

    let private outcomeOfCallReply (reply: CallReply) : CallOutcome =
        match reply with
        | Ok body -> CallOutcome.Replied(RecordedReply.Result body)
        | Error e -> CallOutcome.Replied(RecordedReply.Error e)

    /// The reply to a settled call (section 5.4), or the envelope of a call that ended in an error.
    let private replyOfCallReply (reply: CallReply) : ServerReply =
        let noStore = "Cache-Control", "no-store"

        match reply with
        | Ok(Some body) -> {
            Status = 200
            Headers = [ "Content-Type", MediaType; noStore ]
            Body = Some body
          }
        | Ok None -> {
            Status = 204
            Headers = [ noStore ]
            Body = None
          }
        | Error e -> errorReply e

    /// What the host's own code raised is the host's fault, and its text stays on the server.
    let private failed: ServerReply = errorReply hostFailed

    let private decodeFailed: CallError =
        CallError.Decode(
            DecodeSubject.Arguments,
            [
                DecodeError.make DecodeCode.InvalidJson "an arguments document" "the arguments could not be read"
            ]
        )

    let private toOce (ex: exn) : OperationCanceledException =
        match ex with
        | :? OperationCanceledException as oce -> oce
        | _ -> OperationCanceledException()

    let private cancelAsync (oce: OperationCanceledException) : Async<'T> =
        Async.FromContinuations(fun (_, _, ccont) -> ccont oce)

    let private reportFault
        (host: ServerHost<'Principal, 'Context>)
        (methodName: string)
        (principal: 'Principal)
        (traceparent: string option)
        (ex: exn)
        : unit =
        try
            host.OnFault methodName principal traceparent ex
        with _ ->
            ()

    /// Run a host-supplied argument decoder under cancellation and fault guards. A decoder that raises while `ct` is
    /// not cancelled reaches `host.OnFault` once and answers the specification's `Arguments` decode error (`InvalidJson`
    /// at the empty path) without leaking exception text. When `ct` is cancelled the call ends as cancelled without
    /// reaching `host.OnFault`.
    let private guardDecode
        (ct: Threading.CancellationToken)
        (host: ServerHost<'Principal, 'Context>)
        (d: MethodDescriptor)
        (principal: 'Principal)
        (traceparent: string option)
        (read: string -> Result<'Read, CallError>)
        (text: string)
        : Async<Result<'Read, CallError>> =
        async {
            if ct.IsCancellationRequested then
                return! cancelAsync (OperationCanceledException())
            else
                try
                    let result = read text

                    if ct.IsCancellationRequested then
                        return! cancelAsync (OperationCanceledException())
                    else
                        return result
                with ex ->
                    if ct.IsCancellationRequested then
                        return! cancelAsync (toOce ex)
                    else
                        reportFault host (MethodDescriptor.name d) principal traceparent ex
                        return Error decodeFailed
        }

    /// Run a host-supplied async operation under cancellation and fault guards. When `ct` is cancelled, ends as
    /// cancelled (`ccont`) without calling `host.OnFault`. When `ct` is not cancelled and the operation raises `ex`
    /// (synchronously or asynchronously), reports `ex` once to `host.OnFault` and resumes with `onFault`. When `ct` is
    /// not cancelled and the operation cancels internally via `ccont`, resumes with `onInternalCancel` without calling
    /// `host.OnFault`.
    let private guardHostAsync
        (ct: Threading.CancellationToken)
        (host: ServerHost<'Principal, 'Context>)
        (d: MethodDescriptor)
        (principal: 'Principal)
        (traceparent: string option)
        (onFault: 'T)
        (onInternalCancel: 'T)
        (start: unit -> Async<'T>)
        : Async<'T> =
        Async.FromContinuations(fun (resume, _, ccont) ->
            if ct.IsCancellationRequested then
                ccont (OperationCanceledException())
            else
                let handleEx (ex: exn) =
                    if ct.IsCancellationRequested then
                        ccont (toOce ex)
                    else
                        reportFault host (MethodDescriptor.name d) principal traceparent ex
                        resume onFault

                let handleCancel (oce: OperationCanceledException) =
                    if ct.IsCancellationRequested then
                        ccont oce
                    else
                        resume onInternalCancel

                let workflow =
                    try
                        Some(start ())
                    with ex ->
                        handleEx ex
                        None

                match workflow with
                | None -> ()
                | Some wf ->
                    Async.StartWithContinuations(
                        wf,
                        (fun value ->
                            if ct.IsCancellationRequested then
                                ccont (OperationCanceledException())
                            else
                                resume value),
                        handleEx,
                        handleCancel,
                        ct
                    ))

    let private guardAdmit
        (ct: Threading.CancellationToken)
        (host: ServerHost<'Principal, 'Context>)
        (d: MethodDescriptor)
        (principal: 'Principal)
        (admission: Admission)
        : Async<Result<AdmissionResult<'Context>, CallError>> =
        guardHostAsync
            ct
            host
            d
            principal
            admission.Traceparent
            (Error hostFailed)
            (Error CallError.Cancelled)
            (fun () -> async {
                let! decided = host.Admit principal admission
                return Ok decided
            })

    let private guardComplete
        (ct: Threading.CancellationToken)
        (host: ServerHost<'Principal, 'Context>)
        (d: MethodDescriptor)
        (principal: 'Principal)
        (admission: Admission)
        (outcome: CallOutcome)
        : Async<Result<unit, CallError>> =
        guardHostAsync
            ct
            host
            d
            principal
            admission.Traceparent
            (Error hostFailed)
            (Error CallError.Cancelled)
            (fun () -> async {
                do! host.Complete principal admission outcome
                return Ok()
            })

    /// Check 2 of section 5.6: the request is a `POST`.
    let private posted (request: ServerRequest) : Result<unit, ServerReply> =
        if request.Method = "POST" then
            Ok()
        else
            Error(notOfThisBinding 405 [ "Allow", "POST" ] "a call is sent with POST")

    /// Check 6 then check 7's first step: the body is no larger than the host reads, and is UTF-8 text.
    let private bodyText
        (host: ServerHost<'Principal, 'Context>)
        (request: ServerRequest)
        : Result<string, DecodeError> =
        match host.MaxBodyBytes with
        | BodyLimit.Bytes limit when request.Body.Length > limit ->
            Error(
                DecodeError.make
                    DecodeCode.LimitExceeded
                    $"a body of at most {limit} bytes"
                    $"a body of {request.Body.Length} bytes"
            )
        | BodyLimit.Bytes _
        | BodyLimit.Unbounded ->
            match Utf8.decode request.Body with
            | Some text -> Ok text
            | None -> Error(DecodeError.make DecodeCode.InvalidJson "UTF-8 text" "the bytes are not UTF-8")

    let private refusedAt (refusal: DecodeError) : ServerReply =
        errorReply (CallError.Decode(DecodeSubject.Arguments, [ refusal ]))

    let private prepareCallReply
        (encoding: Encoding)
        (d: MethodDescriptor)
        (reply: CallReply)
        : CallReply * byte[] option =
        match encoding, reply with
        | Encoding.Binary, Ok(Some text) ->
            match Reply.binaryOfText d text with
            | Ok bytes -> reply, Some bytes
            | Error _ ->
                Error(
                    CallError.Rejected(
                        Category.System,
                        $"the result of {MethodDescriptor.name d} could not be written in the binary encoding"
                    )
                ),
                None
        | _ -> reply, None

    /// A reply as a server of the binary profile sends it (section 10.5). `binaryBody` carries the encoded binary
    /// document of a call that succeeded with a value in the binary encoding (`Content-Type: application/cbor`). Every
    /// other reply is the text reply as UTF-8 bytes: a 204 has no body, and a call that failed is answered in JSON
    /// whatever the request's encoding.
    let private inBinary (binaryBody: byte[] option) (reply: ServerReply) : BinaryServerReply =
        match binaryBody with
        | Some bytes -> {
            Status = 200
            Headers = [
                "Content-Type", Encoding.mediaType Encoding.Binary
                "Cache-Control", "no-store"
            ]
            Body = Some bytes
          }
        | None -> {
            Status = reply.Status
            Headers = reply.Headers
            Body = reply.Body |> Option.map Text.Encoding.UTF8.GetBytes
          }

    let private unknown (route: string) : ServerReply =
        errorReply (CallError.Refused(RefusalReason.UnknownMethod, $"no method is registered at {route}"))

    /// One request served in the encoding it chooses, by a server that serves the binary profile or does not. The
    /// reply is the text reply of the core profile, and, for a call that answered a value in the binary encoding, its
    /// encoded binary document.
    let private answer
        (servesBinary: bool)
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (request: ServerRequest)
        : Async<ServerReply * byte[] option> =
        async {
            let! ct = Async.CancellationToken

            match tryEntry table request.Route with
            | Some entry ->
                let d = entry.Method

                match posted request with
                | Error reply -> return reply, None
                | Ok() ->
                    match
                        Negotiation.encoding
                            servesBinary
                            (fields "Content-Type" request.Headers)
                            (fields "Accept" request.Headers)
                    with
                    | Error 406 ->
                        let excluded =
                            if servesBinary then
                                "a reply is in the encoding of its request, which Accept excludes"
                            else
                                "a reply of this binding is application/json"

                        return notOfThisBinding 406 [] excluded, None
                    | Error status ->
                        let served =
                            if servesBinary then
                                "application/json or application/cbor"
                            else
                                "application/json"

                        return notOfThisBinding status [] $"a call's body is {served}", None
                    | Ok encoding ->
                        match Negotiation.serve d.Method.Serves (statedVersion request.Headers) with
                        | Error unsupported -> return errorReply unsupported, None
                        | Ok version ->
                            // The arguments document's text: the body's, or the text a binary body is the image of.
                            let text =
                                match encoding with
                                | Encoding.Binary ->
                                    match host.MaxBodyBytes with
                                    | BodyLimit.Bytes limit when request.Body.Length > limit -> bodyText host request
                                    | BodyLimit.Bytes _
                                    | BodyLimit.Unbounded -> Request.textOfBinary d request.Body
                                | Encoding.Json -> bodyText host request

                            match text with
                            | Error refusal -> return refusedAt refusal, None
                            | Ok text ->
                                let traceparent = statedTraceparent request.Headers
                                let! readResult = guardDecode ct host d principal traceparent entry.Read text

                                match readResult with
                                | Error refused -> return errorReply refused, None
                                | Ok call ->
                                    let admission: Admission = {
                                        Method = d
                                        Kind =
                                            AdmissionKind.Call {
                                                Version = version
                                                Arguments = call.Arguments
                                                Key = statedKey request.Headers
                                            }
                                        Traceparent = traceparent
                                    }

                                    let! decidedResult = guardAdmit ct host d principal admission

                                    match decidedResult with
                                    | Error err -> return errorReply err, None
                                    | Ok(AdmissionResult.Refuse refused) -> return errorReply refused, None
                                    | Ok(AdmissionResult.Replay recorded) ->
                                        let finalReply, binaryBody =
                                            settledRecordedCall d recorded |> prepareCallReply encoding d

                                        return replyOfCallReply finalReply, binaryBody
                                    | Ok(AdmissionResult.Run context) ->
                                        let! rawAnswer =
                                            guardHostAsync
                                                ct
                                                host
                                                d
                                                principal
                                                traceparent
                                                (Error hostFailed)
                                                (Error CallError.Cancelled)
                                                (fun () -> call.Run context)

                                        let finalReply, binaryBody = settled d rawAnswer |> prepareCallReply encoding d

                                        let! completed =
                                            guardComplete ct host d principal admission (outcomeOfCallReply finalReply)

                                        match completed with
                                        | Ok() -> return replyOfCallReply finalReply, binaryBody
                                        | Error err -> return errorReply err, None
            | _ -> return unknown request.Route, None
        }

    /// Serve one request (section 5.6). The checks run in the specification's order and the first that fails is the
    /// answer: (1) the route names a method of shape `call` the table holds, else `refused`, reason `unknownMethod`,
    /// never a fallthrough; (2) the HTTP method is `POST`, else 405 with `Allow: POST`; (3) the `Content-Type`, else
    /// 415; (4) the `Accept`, else 406; (5) the schema version, by `Negotiation.serve`; (6) the body's size, else
    /// `LimitExceeded` at the empty path, 413; (7) the body as UTF-8 and then as the method's arguments document, by
    /// the entry; (8) the host's admission, then the method. Whatever the host's own code raises is answered
    /// `rejected`, category `system`, without its text.
    ///
    /// This server does not serve the binary profile: a request in the binary encoding is answered at check 3, as
    /// section 5.6 says, and was not run.
    let serve
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (request: ServerRequest)
        : Async<ServerReply> =
        async {
            let! reply, _ = answer false host table principal request
            return reply
        }

    /// Serve one request as a server of the binary profile (section 10.5): every request `serve` serves, with the
    /// same answer, and a request whose `Content-Type` is `application/cbor` as well. Such a request's body is read
    /// as the binary document of the arguments, with the refusals the text it is the image of would have, and a call
    /// that ran is answered in the binary encoding; a call that failed is answered in JSON, as every failure is.
    let serveBinary
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (request: ServerRequest)
        : Async<BinaryServerReply> =
        async {
            let! reply, binary = answer true host table principal request

            return inBinary binary reply
        }

    // ---- the further profiles (sections 11 to 13) ----

    /// Checks 2 to 4 of a request of the further profiles, which are JSON only (section 10.1): `POST`; a
    /// `Content-Type` of `application/json`, else 415; an `Accept` that admits `media`, else 406.
    let private framedFor (media: string) (request: ServerRequest) : Result<unit, ServerReply> =
        posted request
        |> Result.bind (fun () ->
            match Negotiation.encoding false (fields "Content-Type" request.Headers) [] with
            | Error status -> Error(notOfThisBinding status [] "a body of these profiles is application/json")
            | Ok _ when not (Negotiation.admits media (fields "Accept" request.Headers)) ->
                Error(notOfThisBinding 406 [] $"a reply here is {media}, which Accept excludes")
            | Ok _ -> Ok())

    let private settledJobReply (d: MethodDescriptor) (job: Job<string option>) : RecordedReply * ServerReply =
        match Job.write d job with
        | Ok body ->
            RecordedReply.Job job,
            ({
                Status = Job.Accepted
                Headers = [ "Content-Type", MediaType; "Cache-Control", "no-store" ]
                Body = Some body
            }
            : ServerReply)
        | Error reason ->
            let err =
                CallError.Rejected(
                    Category.System,
                    $"the job of {MethodDescriptor.name d} could not be written: {reason}"
                )

            RecordedReply.Error err, errorReply err

    /// The reply that starts a job (section 13.1): status 202 and the job document of the job as it stands.
    let jobReply (d: MethodDescriptor) (job: Job<string option>) : ServerReply = snd (settledJobReply d job)

    /// A reply of frames (section 12.2): `produce` is handed a function that writes one frame at the next position
    /// and answers `false` once the caller has gone, after which it writes nothing.
    let private framed (produce: (Frame<JVal> -> Async<bool>) -> Async<unit>) : StreamingReply = {
        Status = 200
        Headers = [ "Content-Type", Stream.MediaType; "Cache-Control", "no-store" ]
        Body =
            fun write -> async {
                let mutable position = 0
                let mutable gone = false

                let send (frame: Frame<JVal>) = async {
                    if gone then
                        return false
                    else
                        let bytes =
                            match Stream.writeFrame position frame with
                            | Ok bytes -> bytes
                            | Error _ ->
                                match
                                    Stream.writeFrame
                                        position
                                        (Frame.Failed(
                                            CallError.Rejected(Category.System, "a frame could not be written")
                                        ))
                                with
                                | Ok bytes -> bytes
                                | Error reason -> failwith reason

                        let! open' = write bytes
                        position <- position + 1

                        if not open' then
                            gone <- true

                        return open'
                }

                do! produce send
            }
    }

    /// One resolved call of a batch, answered as the same call alone would be (section 11.3).
    let private batchCallEntry
        (ct: Threading.CancellationToken)
        (host: ServerHost<'Principal, 'Context>)
        (principal: 'Principal)
        (traceparent: string option)
        (call: BatchCall)
        (entry: DispatchEntry<'Context>)
        : Async<CallReply> =
        async {
            if ct.IsCancellationRequested then
                return! cancelAsync (OperationCanceledException())
            else
                let d = entry.Method

                match Negotiation.serve d.Method.Serves (Some call.Schema) with
                | Error unsupported -> return Error unsupported
                | Ok version ->
                    let! readResult =
                        guardDecode
                            ct
                            host
                            d
                            principal
                            traceparent
                            entry.Read
                            (Canonical.write Rendering.CrossHost call.Arguments)

                    match readResult with
                    | Error refused -> return Error(sendable refused)
                    | Ok read ->
                        let admission: Admission = {
                            Method = d
                            Kind =
                                AdmissionKind.Call {
                                    Version = version
                                    Arguments = read.Arguments
                                    Key = call.Key
                                }
                            Traceparent = traceparent
                        }

                        let! decidedResult = guardAdmit ct host d principal admission

                        match decidedResult with
                        | Error err -> return Error err
                        | Ok(AdmissionResult.Refuse refused) -> return Error(sendable refused)
                        | Ok(AdmissionResult.Replay recorded) -> return settledRecordedCall d recorded
                        | Ok(AdmissionResult.Run context) ->
                            let! rawAnswer =
                                guardHostAsync
                                    ct
                                    host
                                    d
                                    principal
                                    traceparent
                                    (Error hostFailed)
                                    (Error CallError.Cancelled)
                                    (fun () -> read.Run context)

                            let finalReply = settled d rawAnswer

                            let! completed = guardComplete ct host d principal admission (outcomeOfCallReply finalReply)

                            match completed with
                            | Ok() -> return finalReply
                            | Error err -> return Error err
        }

    let private isReadOnlyEffect (entry: DispatchEntry<'Context>) : bool =
        match entry.Method.Method.Effect.Host with
        | HostEffect.Pure
        | HostEffect.ReadsHost -> true
        | HostEffect.WritesHost -> false

    let private partitionBatchCalls
        (table: ServerTable<'Context>)
        (calls: BatchCall list)
        : BatchSegment<'Context> list =
        let segments = ResizeArray<BatchSegment<'Context>>()
        let currentReads = ResizeArray<int * BatchCall * DispatchEntry<'Context>>()

        let flushReads () =
            if currentReads.Count > 0 then
                segments.Add(BatchSegment.ReadSpan(currentReads.ToArray()))
                currentReads.Clear()

        calls
        |> List.iteri (fun idx call ->
            match tryEntry table (call.Method.Replace('.', '/')) with
            | Some entry when isReadOnlyEffect entry -> currentReads.Add(idx, call, entry)
            | entryOpt ->
                flushReads ()
                segments.Add(BatchSegment.Barrier(idx, call, entryOpt)))

        flushReads ()
        List.ofSeq segments

    /// Execute a contiguous read-only span concurrently up to `limit` on both .NET and Fable/Node, writing each call's
    /// reply at its original batch index without recursive stack growth.
    let private runReadSpan
        (ct: Threading.CancellationToken)
        (limit: int)
        (replies: CallReply[])
        (span: (int * Async<CallReply>)[])
        : Async<unit> =
        let total = span.Length

        if total = 0 then
            async.Return()
        elif limit <= 1 || total = 1 then
            async {
                for i = 0 to total - 1 do
                    if ct.IsCancellationRequested then
                        return! cancelAsync (OperationCanceledException())

                    let targetIdx, work = span.[i]
                    let! reply = work
                    replies.[targetIdx] <- reply
            }
        else
            Async.FromContinuations(fun (resume, econt, ccont) ->
                if ct.IsCancellationRequested then
                    ccont (OperationCanceledException())
                else
                    let sync = obj ()
                    let mutable nextIndex = 0
                    let mutable active = 0
                    let mutable remaining = total
                    let mutable pumping = false
                    let mutable settled = false
                    let mutable registration: IDisposable option = None

                    let disposeRegistration (reg: IDisposable option) =
                        match reg with
                        | Some r -> r.Dispose()
                        | None -> ()

                    let cancelOuter (oce: OperationCanceledException) =
                        let claimedReg =
                            lock sync (fun () ->
                                if settled then
                                    ValueNone
                                else
                                    settled <- true
                                    let reg = registration
                                    registration <- None
                                    ValueSome reg)

                        match claimedReg with
                        | ValueNone -> ()
                        | ValueSome reg ->
                            disposeRegistration reg
                            ccont oce

                    let rec pump () =
                        let mutable keepGoing = true

                        while keepGoing do
                            let claim =
                                lock sync (fun () ->
                                    if settled then
                                        pumping <- false
                                        SpanClaim.Stop
                                    elif ct.IsCancellationRequested then
                                        pumping <- false
                                        SpanClaim.Cancel
                                    elif active < limit && nextIndex < total then
                                        let i = nextIndex
                                        nextIndex <- i + 1
                                        active <- active + 1
                                        SpanClaim.Run i
                                    else
                                        pumping <- false
                                        SpanClaim.Stop)

                            match claim with
                            | SpanClaim.Stop -> keepGoing <- false
                            | SpanClaim.Cancel ->
                                keepGoing <- false
                                cancelOuter (OperationCanceledException())
                            | SpanClaim.Run i ->
                                let targetIdx, work = span.[i]

                                Async.StartWithContinuations(
                                    work,
                                    (fun reply ->
                                        let mutable regToDispose: IDisposable option = None

                                        let action =
                                            lock sync (fun () ->
                                                if settled then
                                                    0
                                                elif ct.IsCancellationRequested then
                                                    settled <- true
                                                    regToDispose <- registration
                                                    registration <- None
                                                    3
                                                else
                                                    replies.[targetIdx] <- reply
                                                    active <- active - 1
                                                    remaining <- remaining - 1

                                                    if remaining = 0 then
                                                        settled <- true
                                                        regToDispose <- registration
                                                        registration <- None
                                                        1
                                                    elif not pumping && nextIndex < total then
                                                        pumping <- true
                                                        2
                                                    else
                                                        0)

                                        if action = 1 then
                                            disposeRegistration regToDispose
                                            resume ()
                                        elif action = 2 then
                                            pump ()
                                        elif action = 3 then
                                            disposeRegistration regToDispose
                                            ccont (OperationCanceledException())),
                                    (fun ex ->
                                        let claimedReg =
                                            lock sync (fun () ->
                                                if settled then
                                                    ValueNone
                                                else
                                                    settled <- true
                                                    let reg = registration
                                                    registration <- None
                                                    ValueSome reg)

                                        match claimedReg with
                                        | ValueNone -> ()
                                        | ValueSome reg ->
                                            disposeRegistration reg

                                            if ct.IsCancellationRequested then
                                                ccont (toOce ex)
                                            else
                                                econt ex),
                                    cancelOuter,
                                    ct
                                )

                    lock sync (fun () -> pumping <- true)
                    pump ()

                    let stillPending = lock sync (fun () -> not settled)

                    if stillPending then
                        let onCancel () =
                            cancelOuter (OperationCanceledException())

                        let reg = ct.Register(Action onCancel) :> IDisposable

                        let disposeNow =
                            lock sync (fun () ->
                                if settled then
                                    true
                                else
                                    registration <- Some reg
                                    false)

                        if disposeNow then
                            reg.Dispose()
                        elif ct.IsCancellationRequested then
                            onCancel ())

    let private batch
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (request: ServerRequest)
        : Async<ServerReply> =
        async {
            let! ct = Async.CancellationToken

            match framedFor MediaType request with
            | Error reply -> return reply
            | Ok() ->
                match bodyText host request |> Result.bind Batch.read with
                | Error refusal -> return refusedAt refusal
                | Ok calls ->
                    let traceparent = statedTraceparent request.Headers
                    let limit = max 1 host.BatchConcurrency
                    let replies = Array.create (List.length calls) (Error CallError.Cancelled)
                    let segments = partitionBatchCalls table calls

                    for segment in segments do
                        if ct.IsCancellationRequested then
                            return! cancelAsync (OperationCanceledException())

                        match segment with
                        | BatchSegment.ReadSpan items ->
                            let span =
                                items
                                |> Array.map (fun (idx, call, entry) ->
                                    idx, batchCallEntry ct host principal traceparent call entry)

                            do! runReadSpan ct limit replies span
                        | BatchSegment.Barrier(idx, call, Some entry) ->
                            let! reply = batchCallEntry ct host principal traceparent call entry
                            replies.[idx] <- reply
                        | BatchSegment.Barrier(idx, call, None) ->
                            replies.[idx] <-
                                Error(
                                    CallError.Refused(
                                        RefusalReason.UnknownMethod,
                                        $"no method {call.Method} is registered"
                                    )
                                )

                    if ct.IsCancellationRequested then
                        return! cancelAsync (OperationCanceledException())

                    match Batch.writeReplies (List.ofArray replies) with
                    | Ok body ->
                        return {
                            Status = 200
                            Headers = [ "Content-Type", MediaType; "Cache-Control", "no-store" ]
                            Body = Some body
                        }
                    | Error _ -> return failed
        }

    /// The frames of a stream the host's method produces, ending with `end` or with an `error` frame.
    let private streamOf
        (host: ServerHost<'Principal, 'Context>)
        (d: MethodDescriptor)
        (principal: 'Principal)
        (traceparent: string option)
        (run: (string -> Async<bool>) -> Async<Result<unit, CallError>>)
        : StreamingReply =
        framed (fun send -> async {
            let! ct = Async.CancellationToken
            let mutable broken = false

            let emit (text: string) = async {
                match Stream.itemValue text with
                | Ok value -> return! send (Frame.Item value)
                | Error _ ->
                    broken <- true
                    return false
            }

            let! outcome =
                guardHostAsync
                    ct
                    host
                    d
                    principal
                    traceparent
                    (Error hostFailed)
                    (Error CallError.Cancelled)
                    (fun () -> run emit)

            let terminal =
                match outcome with
                | _ when broken -> Frame.Failed(CallError.Rejected(Category.System, "a result could not be written"))
                | Ok() -> Frame.End
                | Error e -> Frame.Failed(settledError e)

            let! _ = send terminal
            return ()
        })

    /// The frames of a watch (section 13.5): the job as it stands, each change, the terminal state, then `end`; or an
    /// `error` frame (`notFound`) if the store forgets a non-terminal job while it is watched.
    let private watchOf (held: HeldJob<'Principal>) : StreamingReply =
        framed (fun send ->
            let rec follow (seenVersion: int) (state: JobState<string option>) = async {
                let item =
                    match Job.toJson held.Method { Handle = held.Handle; State = state } with
                    | Ok value -> Frame.Item value
                    | Error _ ->
                        Frame.Failed(CallError.Rejected(Category.System, "the job's state could not be written"))

                let! open' = send item

                match item with
                | Frame.Failed _ -> return ()
                | _ when not open' -> return ()
                | _ when Job.isTerminal state ->
                    let! _ = send Frame.End
                    return ()
                | _ ->
                    match! held.After seenVersion with
                    | Some(nextVersion, nextState) -> return! follow nextVersion nextState
                    | None ->
                        let! _ =
                            send (
                                Frame.Failed(CallError.Rejected(Category.NotFound, "no job is held under this handle"))
                            )

                        return ()
            }

            async {
                let version, state = held.Current()
                return! follow version state
            })

    /// Serve one request as a server of the further profiles (sections 11 to 13), each JSON only: every call
    /// `serve` serves, with the same answer, and as well a batch at `$batch`, a method of shape `stream`, a method of
    /// shape `job` and a watch at `$watch`. Each request is checked as section 5.6 checks a call, with the
    /// differences each profile states: a batch states its versions per call and is answered call by call, in
    /// order; a stream and a watch are answered with frames once every check has passed; a job is started in
    /// `jobs` for the principal and answered 202.
    let serveProfiles
        (host: ServerHost<'Principal, 'Context>)
        (jobs: JobStore<'Principal>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (request: ServerRequest)
        : Async<ServerAnswer> =
        async {
            let! ct = Async.CancellationToken

            match request.Route, tryJob table request.Route, tryStream table request.Route with
            | Batch.Route, _, _ ->
                let! reply = batch host table principal request
                return ServerAnswer.Reply reply
            | Job.WatchRoute, _, _ ->
                match framedFor Stream.MediaType request with
                | Error reply -> return ServerAnswer.Reply reply
                | Ok() ->
                    match bodyText host request |> Result.bind Job.readHandle with
                    | Error refusal -> return ServerAnswer.Reply(refusedAt refusal)
                    | Ok handle ->
                        match jobs.Held(principal, handle) with
                        | None ->
                            return
                                ServerAnswer.Reply(
                                    errorReply (
                                        CallError.Rejected(Category.NotFound, "no job is held under this handle")
                                    )
                                )
                        | Some held ->
                            let d = held.Method

                            let admission: Admission = {
                                Method = d
                                Kind = AdmissionKind.Watch handle
                                Traceparent = statedTraceparent request.Headers
                            }

                            let! decidedResult = guardAdmit ct host d principal admission

                            match decidedResult with
                            | Error err -> return ServerAnswer.Reply(errorReply err)
                            | Ok(AdmissionResult.Refuse refused) -> return ServerAnswer.Reply(errorReply refused)
                            | Ok(AdmissionResult.Replay _) ->
                                return
                                    ServerAnswer.Reply(
                                        errorReply (
                                            CallError.Rejected(
                                                Category.System,
                                                $"the host answered a recorded reply for a watch of {MethodDescriptor.name d}"
                                            )
                                        )
                                    )
                            | Ok(AdmissionResult.Run _) ->
                                match jobs.Held(principal, handle) with
                                | None ->
                                    return
                                        ServerAnswer.Reply(
                                            errorReply (
                                                CallError.Rejected(
                                                    Category.NotFound,
                                                    "no job is held under this handle"
                                                )
                                            )
                                        )
                                | Some current -> return ServerAnswer.Streaming(watchOf current)
            | _, Some entry, _ ->
                let d = entry.Method

                match framedFor MediaType request with
                | Error reply -> return ServerAnswer.Reply reply
                | Ok() ->
                    match Negotiation.serve d.Method.Serves (statedVersion request.Headers) with
                    | Error unsupported -> return ServerAnswer.Reply(errorReply unsupported)
                    | Ok version ->
                        match bodyText host request with
                        | Error refusal -> return ServerAnswer.Reply(refusedAt refusal)
                        | Ok text ->
                            let traceparent = statedTraceparent request.Headers
                            let! readResult = guardDecode ct host d principal traceparent entry.Read text

                            match readResult with
                            | Error refused -> return ServerAnswer.Reply(errorReply refused)
                            | Ok job ->
                                let admission: Admission = {
                                    Method = d
                                    Kind =
                                        AdmissionKind.Call {
                                            Version = version
                                            Arguments = job.Arguments
                                            Key = statedKey request.Headers
                                        }
                                    Traceparent = traceparent
                                }

                                let! decidedResult = guardAdmit ct host d principal admission

                                match decidedResult with
                                | Error err -> return ServerAnswer.Reply(errorReply err)
                                | Ok(AdmissionResult.Refuse refused) -> return ServerAnswer.Reply(errorReply refused)
                                | Ok(AdmissionResult.Replay(RecordedReply.Job recordedJob)) ->
                                    return ServerAnswer.Reply(jobReply d recordedJob)
                                | Ok(AdmissionResult.Replay(RecordedReply.Error err)) ->
                                    return ServerAnswer.Reply(errorReply (settledError err))
                                | Ok(AdmissionResult.Replay(RecordedReply.Result _)) ->
                                    return ServerAnswer.Reply(errorReply (mismatchError d))
                                | Ok(AdmissionResult.Run context) ->
                                    let! startedOutcome = async {
                                        if ct.IsCancellationRequested then
                                            return! cancelAsync (OperationCanceledException())
                                        else
                                            try
                                                let runWork = job.Run context

                                                let guardedWork
                                                    (progress: float -> unit)
                                                    : Async<Result<string option, CallError>> =
                                                    guardHostAsync
                                                        Threading.CancellationToken.None
                                                        host
                                                        d
                                                        principal
                                                        traceparent
                                                        (Error hostFailed)
                                                        (Error CallError.Cancelled)
                                                        (fun () -> runWork progress)

                                                match jobs.Start(principal, d, guardedWork) with
                                                | Ok started ->
                                                    let recorded, jobStartReply = settledJobReply d started
                                                    return CallOutcome.Replied recorded, jobStartReply
                                                | Error _ ->
                                                    return CallOutcome.Replied(RecordedReply.Error hostFailed), failed
                                            with ex ->
                                                if ct.IsCancellationRequested then
                                                    return! cancelAsync (toOce ex)
                                                else
                                                    reportFault host (MethodDescriptor.name d) principal traceparent ex
                                                    return CallOutcome.Replied(RecordedReply.Error hostFailed), failed
                                    }

                                    let outcome, reply = startedOutcome
                                    let! completed = guardComplete ct host d principal admission outcome

                                    match completed with
                                    | Ok() -> return ServerAnswer.Reply reply
                                    | Error err -> return ServerAnswer.Reply(errorReply err)
            | _, _, Some entry ->
                let d = entry.Method

                match framedFor Stream.MediaType request with
                | Error reply -> return ServerAnswer.Reply reply
                | Ok() ->
                    match Negotiation.serve d.Method.Serves (statedVersion request.Headers) with
                    | Error unsupported -> return ServerAnswer.Reply(errorReply unsupported)
                    | Ok version ->
                        match bodyText host request with
                        | Error refusal -> return ServerAnswer.Reply(refusedAt refusal)
                        | Ok text ->
                            let traceparent = statedTraceparent request.Headers
                            let! readResult = guardDecode ct host d principal traceparent entry.Read text

                            match readResult with
                            | Error refused -> return ServerAnswer.Reply(errorReply refused)
                            | Ok stream ->
                                let admission: Admission = {
                                    Method = d
                                    Kind =
                                        AdmissionKind.Call {
                                            Version = version
                                            Arguments = stream.Arguments
                                            Key = statedKey request.Headers
                                        }
                                    Traceparent = traceparent
                                }

                                let! decidedResult = guardAdmit ct host d principal admission

                                match decidedResult with
                                | Error err -> return ServerAnswer.Reply(errorReply err)
                                | Ok(AdmissionResult.Refuse refused) -> return ServerAnswer.Reply(errorReply refused)
                                | Ok(AdmissionResult.Replay(RecordedReply.Error err)) ->
                                    return ServerAnswer.Reply(errorReply (settledError err))
                                | Ok(AdmissionResult.Replay(RecordedReply.Result _ | RecordedReply.Job _)) ->
                                    return ServerAnswer.Reply(errorReply (mismatchError d))
                                | Ok(AdmissionResult.Run context) ->
                                    let! openedOutcome = async {
                                        if ct.IsCancellationRequested then
                                            return! cancelAsync (OperationCanceledException())
                                        else
                                            try
                                                let run = stream.Run context

                                                return
                                                    CallOutcome.StreamOpened,
                                                    ServerAnswer.Streaming(streamOf host d principal traceparent run)
                                            with ex ->
                                                if ct.IsCancellationRequested then
                                                    return! cancelAsync (toOce ex)
                                                else
                                                    reportFault host (MethodDescriptor.name d) principal traceparent ex

                                                    return
                                                        CallOutcome.Replied(RecordedReply.Error hostFailed),
                                                        ServerAnswer.Reply failed
                                    }

                                    let outcome, opened = openedOutcome
                                    let! completed = guardComplete ct host d principal admission outcome

                                    match completed with
                                    | Ok() -> return opened
                                    | Error err -> return ServerAnswer.Reply(errorReply err)
            | _ ->
                let! reply = serve host table principal request
                return ServerAnswer.Reply reply
        }
