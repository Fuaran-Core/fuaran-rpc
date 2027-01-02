// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open System
open System.Collections.Generic

/// A job's state at one point in its record: the state itself and where the store's record stands at that state,
/// which `JobStore.Move` guards against and `JobStore.Wait` advances past.
type JobSnapshot = {
    /// The monotonic revision of the job's record (`0` when started in memory and advancing by `1` on each move, or
    /// the stream's sequence in a stream-backed witness).
    Version: int
    /// The store's integrity token at `Version` (`""` when `Version` alone identifies the point in memory, or the
    /// stream's head hash in a hash-chained store).
    Token: string
    /// The job's state at this point.
    State: JobState<string option>
}

/// What a `JobStore` keeps for a job: its handle, the caller that started it, the name of its method
/// (`<contract>.<method>`, specification section 3.9), and its current `JobSnapshot`.
type JobRecord<'Principal> = {
    /// The job's handle (specification section 13.2).
    Handle: string
    /// The caller that started the job. The store keeps it and the server compares it on read and watch.
    Owner: 'Principal
    /// The method's name, `<contract>.<method>` (specification section 3.9).
    Method: string
    /// Where the job stands: its current state and revision token.
    Snapshot: JobSnapshot
}

/// Operations over `JobRecord`.
[<RequireQualifiedAccess>]
module JobRecord =

    /// The wire `Job` document value (`Handle` and `State`) of a `JobRecord`.
    let toJob (record: JobRecord<'Principal>) : Job<string option> = {
        Handle = record.Handle
        State = record.Snapshot.State
    }

/// Why a conditional move on a `JobStore` did not land.
[<RequireQualifiedAccess>]
type JobMoveRefusal =
    /// Another move landed after the expected `JobSnapshot`, or the job has already reached a terminal state.
    | Conflict
    /// No job is held under the handle (unknown, forgotten, or let go after finishing).
    | NotFound
    /// The requested transition is not valid (moving to `Queued`, moving to the same state, or reporting a `Running`
    /// progress outside `[0.0, 1.0]`).
    | InvalidTransition of reason: string
    /// The store itself failed or could not be reached.
    | Unavailable of reason: string

/// Where a server keeps the records of jobs (specification section 13). The port holds records and waiters only, and
/// runs no computation: the server that starts a job runs its work and moves its record through these four acts, and
/// the server compares `Owner` against the caller on read and watch.
type JobStore<'Principal> = {
    /// Start a new job in `JobState.Queued` for `owner` and `methodName` (`<contract>.<method>`, section 3.9),
    /// answering its initial `JobRecord`.
    Start: 'Principal -> string -> Async<Result<JobRecord<'Principal>, string>>
    /// Move the job under `handle` from `expected` to `next`, as one atomic act: answered `Ok` with the new
    /// `JobSnapshot` only when the job currently stands at `expected`, and `Error JobMoveRefusal.Conflict` when
    /// another move landed first or the job has already reached a terminal state.
    Move: string -> JobSnapshot -> JobState<string option> -> Async<Result<JobSnapshot, JobMoveRefusal>>
    /// Read the current `JobRecord` held under `handle`, or `Ok None` when no job is held under it. Does not check
    /// the caller: the server compares `Owner`.
    Read: string -> Async<Result<JobRecord<'Principal> option, string>>
    /// Wait for the job under `handle` to move past `seen`: answers `Ok (Some next)` once a newer state holds, or
    /// `Ok None` when the job is no longer held with no newer state. Observes `Async.CancellationToken` so a
    /// cancelled watch removes its waiter promptly while the job itself stays as it is.
    Wait: string -> JobSnapshot -> Async<Result<JobSnapshot option, string>>
}

[<RequireQualifiedAccess>]
type private JobWaitStep =
    | Immediate of JobSnapshot option
    | Parked of id: int

/// One job an in-memory store holds: its owner, its method name, its versioned state, and who waits for the state to
/// change.
[<Sealed>]
type internal HeldJob<'Principal>(owner: 'Principal, methodName: string, handle: string) =
    let sync = obj ()
    let waiting = Dictionary<int, unit -> unit>()
    let mutable nextWaiter = 0
    let mutable version = 0
    let mutable state: JobState<string option> = JobState.Queued
    let mutable forgotten = false

    let snapshotLocked () : JobSnapshot = {
        Version = version
        Token = ""
        State = state
    }

    let removeWaiter (id: int) : unit = waiting.Remove id |> ignore

    let drainWaiters () : (unit -> unit)[] =
        if waiting.Count = 0 then
            [||]
        else
            let woken = Array.zeroCreate waiting.Count
            let mutable idx = 0

            for KeyValue(_, wake) in waiting do
                woken.[idx] <- wake
                idx <- idx + 1

            waiting.Clear()
            woken

    let rec notifyFrom (index: int) (woken: (unit -> unit)[]) : unit =
        if index < woken.Length then
            try
                try
                    woken.[index] ()
                with _ ->
                    ()
            finally
                notifyFrom (index + 1) woken

    member _.Handle = handle

    member val CountedActive: bool = true with get, set

    member _.IsTerminal: bool = lock sync (fun () -> forgotten || Job.isTerminal state)

    member _.Record() : JobRecord<'Principal> option =
        lock sync (fun () ->
            if forgotten then
                None
            else
                Some {
                    Handle = handle
                    Owner = owner
                    Method = methodName
                    Snapshot = snapshotLocked ()
                })

    /// Attempt to move the job from `expected` to `normalizedNext`, waking parked waiters outside the lock on a move.
    member _.TryMove
        (expected: JobSnapshot, normalizedNext: JobState<string option>)
        : Result<JobSnapshot, JobMoveRefusal> =
        let outcome, woken =
            lock sync (fun () ->
                if forgotten then
                    Error JobMoveRefusal.NotFound, [||]
                elif
                    Job.isTerminal state
                    || version <> expected.Version
                    || expected.Token <> ""
                    || state <> expected.State
                then
                    Error JobMoveRefusal.Conflict, [||]
                elif normalizedNext = state then
                    Error(JobMoveRefusal.InvalidTransition "the job is already in that state"), [||]
                else
                    version <- version + 1
                    state <- normalizedNext
                    Ok(snapshotLocked ()), drainWaiters ())

        notifyFrom 0 woken
        outcome

    /// Mark the job forgotten and wake whoever waits outside the lock.
    member _.Forget() : unit =
        let woken =
            lock sync (fun () ->
                if forgotten then
                    [||]
                else
                    forgotten <- true
                    drainWaiters ())

        notifyFrom 0 woken

    /// The job's snapshot once it has moved past `seen`, or `None` once the store has forgotten the job with no newer
    /// state; at once when either already holds.
    member _.WaitAfter(seen: JobSnapshot) : Async<JobSnapshot option> = async {
        let! ct = Async.CancellationToken

        return!
            Async.FromContinuations(fun (resume, _, ccont) ->
                if ct.IsCancellationRequested then
                    ccont (OperationCanceledException())
                else
                    let mutable settled = false
                    let mutable registration: IDisposable option = None

                    let hasAdvanced () =
                        version > seen.Version
                        || (version = seen.Version && (seen.Token <> "" || state <> seen.State))

                    let step =
                        lock sync (fun () ->
                            if hasAdvanced () then
                                settled <- true
                                JobWaitStep.Immediate(Some(snapshotLocked ()))
                            elif forgotten then
                                settled <- true
                                JobWaitStep.Immediate None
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

                                                let next = if hasAdvanced () then Some(snapshotLocked ()) else None
                                                Some(next, reg))

                                    match outcome with
                                    | None -> ()
                                    | Some(next, reg) ->
                                        match reg with
                                        | Some r -> r.Dispose()
                                        | None -> ()

                                        resume next

                                waiting.[id] <- wake
                                JobWaitStep.Parked id)

                    match step with
                    | JobWaitStep.Immediate answer -> resume answer
                    | JobWaitStep.Parked id ->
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

[<RequireQualifiedAccess>]
module private JobMemoryDefaults =

    let defaultFinishedHold: TimeSpan = TimeSpan.FromMinutes 15.0

    [<Literal>]
    let defaultMaxFinished: int = 1024

/// Jobs kept in memory, for tests and for a server that runs in one process. They do not survive the process, and
/// another process does not see them. `mint` is the host's source of handles: each must be a handle (specification
/// section 13.2) that cannot be guessed from the others, which one holding 128 bits drawn at random meets. Finished
/// jobs are held on `clock` for up to `holdDuration` and at most `maxFinished` finished jobs at once; past either
/// bound the oldest finished jobs are let go, while queued and running jobs are never let go. When `maxActive` is
/// `Some limit`, `Start` refuses to start a new job while `limit` non-terminal (`Queued` or `Running`) jobs are
/// already held. `Forget` lets any job go immediately. Safe to call from any number of threads: `mint` and `clock`
/// run under the store's lock, and woken watch continuations run outside every lock with per-callback fault isolation.
[<Sealed>]
type JobMemory<'Principal>
    (mint: unit -> string, clock: unit -> TimeSpan, holdDuration: TimeSpan, maxFinished: int, maxActive: int option) =
    let holdDuration =
        if holdDuration < TimeSpan.Zero then
            TimeSpan.Zero
        else
            holdDuration

    let maxFinished = if maxFinished < 0 then 0 else maxFinished

    let maxActive =
        maxActive |> Option.map (fun limit -> if limit < 0 then 0 else limit)

    let sync = obj ()
    let jobs = Dictionary<string, HeldJob<'Principal>>()
    let finishedByHandle = Dictionary<string, FinishedNode<'Principal>>()
    let mutable finishedHead: FinishedNode<'Principal> option = None
    let mutable finishedTail: FinishedNode<'Principal> option = None
    let mutable finishedCount = 0
    let mutable activeCount = 0

    let markInactiveLocked (held: HeldJob<'Principal>) : unit =
        if held.CountedActive then
            held.CountedActive <- false
            activeCount <- activeCount - 1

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
        markInactiveLocked held
        let node = FinishedNode<'Principal>(handle, held, finishedAt)
        node.Prev <- finishedTail

        match finishedTail with
        | Some tail -> tail.Next <- Some node
        | None -> finishedHead <- Some node

        finishedTail <- Some node
        finishedByHandle.[handle] <- node
        finishedCount <- finishedCount + 1

    let reconcileTerminalLocked (now: TimeSpan) : unit =
        for KeyValue(handle, held) in jobs do
            if
                held.CountedActive
                && held.IsTerminal
                && not (finishedByHandle.ContainsKey handle)
            then
                enqueueFinished handle held now

    let evictLocked (now: TimeSpan) : HeldJob<'Principal> list =
        let mutable evicted = []
        let mutable keepGoing = true

        while keepGoing do
            match finishedHead with
            | Some oldest when now - oldest.FinishedAt >= holdDuration || finishedCount > maxFinished ->
                unlinkFinished oldest
                markInactiveLocked oldest.Held
                jobs.Remove oldest.Handle |> ignore
                evicted <- oldest.Held :: evicted
            | _ -> keepGoing <- false

        evicted

    let rec releaseAll (evicted: HeldJob<'Principal> list) : unit =
        match evicted with
        | [] -> ()
        | held :: rest ->
            try
                try
                    held.Forget()
                with _ ->
                    ()
            finally
                releaseAll rest

    let validateNext (next: JobState<string option>) : Result<JobState<string option>, JobMoveRefusal> =
        match next with
        | JobState.Queued -> Error(JobMoveRefusal.InvalidTransition "a job cannot move to queued")
        | JobState.Running(Some p) when not (p >= 0.0 && p <= 1.0) ->
            Error(JobMoveRefusal.InvalidTransition $"a progress is from 0 to 1, not {p}")
        | JobState.Running(Some p) ->
            let normalized = if p = 0.0 then 0.0 else p
            Ok(JobState.Running(Some normalized))
        | JobState.Running None
        | JobState.Succeeded _
        | JobState.Failed _ -> Ok next

    let start (owner: 'Principal) (methodName: string) : Async<Result<JobRecord<'Principal>, string>> = async {
        if String.IsNullOrWhiteSpace methodName then
            return Error "a job must name its method"
        else
            let evicted, created =
                lock sync (fun () ->
                    let now = clock ()
                    let evicted1 = evictLocked now

                    let overLimit =
                        match maxActive with
                        | None -> None
                        | Some limit ->
                            if activeCount >= limit then
                                reconcileTerminalLocked now

                            if activeCount >= limit then Some limit else None

                    let evicted2 = evictLocked now
                    let evicted = evicted2 @ evicted1

                    match overLimit with
                    | Some limit -> evicted, Error $"the store already holds the maximum of {limit} active job(s)"
                    | None ->
                        let handle = mint ()

                        if not (Job.isHandle handle) then
                            evicted, Error $"the host minted '{handle}', which is not a handle"
                        elif jobs.ContainsKey handle then
                            evicted, Error "the host minted a handle it already holds"
                        else
                            let held = HeldJob<'Principal>(owner, methodName, handle)
                            jobs.[handle] <- held
                            activeCount <- activeCount + 1

                            let initial: JobRecord<'Principal> = {
                                Handle = handle
                                Owner = owner
                                Method = methodName
                                Snapshot = {
                                    Version = 0
                                    Token = ""
                                    State = JobState.Queued
                                }
                            }

                            evicted, Ok initial)

            releaseAll evicted
            return created
    }

    let move
        (handle: string)
        (expected: JobSnapshot)
        (next: JobState<string option>)
        : Async<Result<JobSnapshot, JobMoveRefusal>> =
        async {
            match validateNext next with
            | Error refusal -> return Error refusal
            | Ok normalizedNext ->
                let preEvicted, found =
                    lock sync (fun () ->
                        let evicted = evictLocked (clock ())

                        let found =
                            match jobs.TryGetValue handle with
                            | true, held -> Some held
                            | _ -> None

                        evicted, found)

                releaseAll preEvicted

                match found with
                | None -> return Error JobMoveRefusal.NotFound
                | Some held ->
                    let outcome = held.TryMove(expected, normalizedNext)

                    match outcome with
                    | Ok moved when Job.isTerminal moved.State ->
                        let postEvicted =
                            lock sync (fun () ->
                                let now = clock ()

                                match jobs.TryGetValue handle with
                                | true, current when
                                    obj.ReferenceEquals(current, held) && not (finishedByHandle.ContainsKey handle)
                                    ->
                                    enqueueFinished handle held now
                                | _ -> ()

                                evictLocked now)

                        releaseAll postEvicted
                    | _ -> ()

                    return outcome
        }

    let read (handle: string) : Async<Result<JobRecord<'Principal> option, string>> = async {
        let evicted, found =
            lock sync (fun () ->
                let evicted = evictLocked (clock ())

                let found =
                    match jobs.TryGetValue handle with
                    | true, held -> Some held
                    | _ -> None

                evicted, found)

        releaseAll evicted
        return Ok(found |> Option.bind _.Record())
    }

    let wait (handle: string) (seen: JobSnapshot) : Async<Result<JobSnapshot option, string>> = async {
        let evicted, found =
            lock sync (fun () ->
                let evicted = evictLocked (clock ())

                let found =
                    match jobs.TryGetValue handle with
                    | true, held -> Some held
                    | _ -> None

                evicted, found)

        releaseAll evicted

        match found with
        | None -> return Ok None
        | Some held ->
            let! next = held.WaitAfter seen
            return Ok next
    }

    let port: JobStore<'Principal> = {
        Start = start
        Move = move
        Read = read
        Wait = wait
    }

    /// An in-memory job store with explicit finished-job retention bounds and no active-job ceiling.
    new(mint: unit -> string, clock: unit -> TimeSpan, holdDuration: TimeSpan, maxFinished: int) =
        JobMemory<'Principal>(mint, clock, holdDuration, maxFinished, None)

    /// An in-memory job store using an elapsed clock from construction, holding finished jobs for up to
    /// `JobMemory.DefaultFinishedHold` (15 minutes) and at most `JobMemory.DefaultMaxFinished` (1024) finished jobs,
    /// with no active-job ceiling.
    new(mint: unit -> string) =
        let started = DateTime.UtcNow

        JobMemory<'Principal>(
            mint,
            (fun () -> DateTime.UtcNow - started),
            JobMemoryDefaults.defaultFinishedHold,
            JobMemoryDefaults.defaultMaxFinished,
            None
        )

    /// The `JobStore` port backed by this in-memory store.
    member _.Store: JobStore<'Principal> = port

    /// Let a job go immediately: its handle is removed at once, its slot in the active- or finished-job bound is freed,
    /// and any active `Wait` on it wakes with `Ok None`.
    member _.Forget(handle: string) : unit =
        let removed =
            lock sync (fun () ->
                match finishedByHandle.TryGetValue handle with
                | true, node -> unlinkFinished node
                | _ -> ()

                match jobs.TryGetValue handle with
                | true, held ->
                    markInactiveLocked held
                    jobs.Remove handle |> ignore
                    Some held
                | _ -> None)

        match removed with
        | Some held -> held.Forget()
        | None -> ()

/// Defaults and constructors for `JobMemory`.
[<RequireQualifiedAccess>]
module JobMemory =

    /// How long a finished job is held by default when `JobMemory` is constructed without explicit retention bounds
    /// (15 minutes).
    let DefaultFinishedHold: TimeSpan = JobMemoryDefaults.defaultFinishedHold

    /// The maximum number of finished jobs held by default when `JobMemory` is constructed without explicit retention
    /// bounds (`1024`).
    [<Literal>]
    let DefaultMaxFinished: int = JobMemoryDefaults.defaultMaxFinished

    /// Build an in-memory `JobStore` port using `mint`, an elapsed clock from construction,
    /// `DefaultFinishedHold` (15 minutes), and `DefaultMaxFinished` (`1024`), with no active-job ceiling.
    let store<'Principal> (mint: unit -> string) : JobStore<'Principal> = JobMemory<'Principal>(mint).Store

    /// Build an in-memory `JobStore` port using `mint`, an elapsed clock from construction, `DefaultFinishedHold`
    /// (15 minutes), `DefaultMaxFinished` (`1024`), and an active-job ceiling of `maxActive` non-terminal jobs.
    let storeWithMaxActive<'Principal> (maxActive: int) (mint: unit -> string) : JobStore<'Principal> =
        let started = DateTime.UtcNow

        JobMemory<'Principal>(
            mint,
            (fun () -> DateTime.UtcNow - started),
            JobMemoryDefaults.defaultFinishedHold,
            JobMemoryDefaults.defaultMaxFinished,
            Some maxActive
        )
            .Store

    /// Build an in-memory `JobStore` port using `mint`, `clock`, `holdDuration`, and `maxFinished`, with no active-job
    /// ceiling.
    let storeWith<'Principal>
        (mint: unit -> string)
        (clock: unit -> TimeSpan)
        (holdDuration: TimeSpan)
        (maxFinished: int)
        : JobStore<'Principal> =
        JobMemory<'Principal>(mint, clock, holdDuration, maxFinished, None).Store

    /// Build an in-memory `JobStore` port using `mint`, `clock`, `holdDuration`, `maxFinished`, and optional
    /// `maxActive` ceiling on concurrent non-terminal jobs.
    let storeWithLimits<'Principal>
        (mint: unit -> string)
        (clock: unit -> TimeSpan)
        (holdDuration: TimeSpan)
        (maxFinished: int)
        (maxActive: int option)
        : JobStore<'Principal> =
        JobMemory<'Principal>(mint, clock, holdDuration, maxFinished, maxActive).Store
