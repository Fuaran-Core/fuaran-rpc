// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Program

open System
open Fuaran.Core
open Fuaran.Policy
open Fuaran.RPC

/// Helpers for constructing transport-neutral `RpcInvoker` seams.
[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module RpcInvoker =

    /// Build a schema-enforcing `RpcInvoker` from in-process `JVal` method handlers keyed by `<Contract>.<method>`.
    let ofHandlers (handlers: Map<string, JVal -> Async<Result<JVal option, CallError>>>) : RpcInvoker =
        fun descriptor canonicalRequest -> async {
            let methodName = MethodDescriptor.name descriptor

            match Canonical.read canonicalRequest with
            | Error err -> return Error(CallError.Decode(DecodeSubject.Arguments, [ err ]))
            | Ok reqJson ->
                match Request.ofJson descriptor reqJson with
                | Error err -> return Error(CallError.Decode(DecodeSubject.Arguments, [ err ]))
                | Ok _ ->
                    match handlers |> Map.tryFind methodName with
                    | None ->
                        return
                            Error(
                                CallError.Rejected(
                                    Category.NotFound,
                                    $"no handler registered for method '{methodName}'"
                                )
                            )
                    | Some handler ->
                        let! outcome = handler reqJson

                        match outcome, descriptor.Method.Result with
                        | Error callErr, _ -> return Error callErr
                        | Ok None, None -> return Ok None
                        | Ok None, Some _ ->
                            return
                                Error(
                                    CallError.Rejected(
                                        Category.System,
                                        $"method '{methodName}' declares a result but handler answered nothing"
                                    )
                                )
                        | Ok(Some _), None ->
                            return
                                Error(
                                    CallError.Rejected(
                                        Category.System,
                                        $"method '{methodName}' declares no result but handler answered a value"
                                    )
                                )
                        | Ok(Some replyVal), Some _ ->
                            match Reply.ofJson descriptor replyVal with
                            | Error err ->
                                return
                                    Error(
                                        CallError.Rejected(
                                            Category.System,
                                            $"invalid result from '{methodName}': {DecodeError.render err}"
                                        )
                                    )
                            | Ok admitted ->
                                match Reply.write descriptor admitted with
                                | Error reason ->
                                    return
                                        Error(
                                            CallError.Rejected(
                                                Category.System,
                                                $"unencodable result from '{methodName}': {reason}"
                                            )
                                        )
                                | Ok canonicalReply -> return Ok(Some canonicalReply)
        }

/// Single-turn zero-loop `Fuaran.RPC.Program` executor with bounded parallel read fan-out and prefix-only
/// reverse-order saga compensation.
[<RequireQualifiedAccess>]
module ProgramExecutor =

    type private PreparedCompensation = {
        ForStepId: string
        Target: MethodEntry
        CanonicalArguments: string
    }

    type private ExecutionState = {
        Bindings: Map<string, JVal>
        ExecutedSteps: string list
        WindowCounters: Map<string, WindowCounter>
        /// Stack in reverse completion order (`head` = most recently committed `WritesHost` step).
        Compensations: PreparedCompensation list
    }

    /// Host-neutral (.NET + Fable / Node) bounded concurrent async fan-out without recursion stack growth.
    let private runBoundedParallel (maxConcurrency: int) (works: Async<'T> list) : Async<'T list> =
        match works with
        | [] -> async.Return []
        | _ ->
            let limit = max 1 maxConcurrency
            let items = Array.ofList works
            let total = items.Length

            Async.FromContinuations(fun (resume, _, _) ->
                let sync = obj ()
                let answers: 'T option array = Array.create total None
                let nextIndex = ref 0
                let active = ref 0
                let remaining = ref total
                let pumping = ref false

                let rec pump () =
                    let mutable keepGoing = true

                    while keepGoing do
                        let claimed =
                            lock sync (fun () ->
                                if active.Value < limit && nextIndex.Value < total then
                                    let idx = nextIndex.Value
                                    nextIndex.Value <- idx + 1
                                    active.Value <- active.Value + 1
                                    Some idx
                                else
                                    pumping.Value <- false
                                    None)

                        match claimed with
                        | None -> keepGoing <- false
                        | Some idx ->
                            Async.StartImmediate(
                                async {
                                    let! ans = items.[idx]

                                    let postAction =
                                        lock sync (fun () ->
                                            answers.[idx] <- Some ans
                                            active.Value <- active.Value - 1
                                            remaining.Value <- remaining.Value - 1

                                            if remaining.Value = 0 then
                                                1
                                            elif not pumping.Value then
                                                pumping.Value <- true
                                                2
                                            else
                                                0)

                                    if postAction = 1 then
                                        resume (answers |> Array.choose id |> List.ofArray)
                                    elif postAction = 2 then
                                        pump ()
                                }
                            )

                lock sync (fun () -> pumping.Value <- true)
                pump ())

    let private resolveExpr (bindings: Map<string, JVal>) (expr: ValueExpr) : Result<JVal, string> =
        match expr with
        | ValueExpr.Literal v -> Ok v
        | ValueExpr.Hole(stepId, path) ->
            match bindings |> Map.tryFind stepId with
            | None -> Error $"unbound hole referencing step '{stepId}'"
            | Some stepValue -> PlanSchema.readJsonPath stepValue path

    let private resolveArguments
        (bindings: Map<string, JVal>)
        (entry: MethodEntry)
        (inv: RpcInvocation)
        : Result<JVal * string, string> =
        let pairsResult =
            (Ok [], inv.Arguments |> Map.toList)
            ||> List.fold (fun acc (argName, expr) ->
                match acc with
                | Error e -> Error e
                | Ok pairs -> resolveExpr bindings expr |> Result.map (fun v -> (argName, v) :: pairs))

        match pairsResult with
        | Error reason -> Error reason
        | Ok pairs ->
            let sortedObj =
                JObj(pairs |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b)))

            match Request.ofJson entry.Descriptor sortedObj with
            | Error err -> Error(DecodeError.render err)
            | Ok admitted ->
                match Request.write entry.Descriptor admitted with
                | Error reason -> Error reason
                | Ok canonicalJson ->
                    match Canonical.read canonicalJson with
                    | Ok canonicalVal -> Ok(canonicalVal, canonicalJson)
                    | Error err -> Error(DecodeError.render err)

    let private checkConcreteStepPolicy
        (normPolicy: PolicyDocument)
        (policyHash: PolicyHash)
        (context: PlanExecutionContext)
        (verifiedGrantOpt: (VerifiedApprovalGrant * EntityRef option) option)
        (counters: Map<string, WindowCounter>)
        (entry: MethodEntry)
        (concreteArgs: JVal)
        (canonicalJson: string)
        : Result<Map<string, WindowCounter>, DenialGuidance> =
        let baseRequest: PolicyRequest = {
            Principal = context.Principal
            Action = {
                Id = entry.Name
                Classes = entry.ActionClasses
            }
            Resource = context.Resource
            Context = {
                Arguments = concreteArgs
                Destination = entry.Destination
                PayloadBytes = canonicalJson.Length
                Now = context.Now
                ProgramAuthor = AnswerTrust.toProgramAuthor entry.AnswerTrust
            }
            WindowCounters = counters
            Grant = None
            ConsumedGrantIds = context.ConsumedGrantIds
        }

        let firstEval = PolicyEvaluator.evaluateWithCounters normPolicy baseRequest

        match firstEval.Verdict with
        | PolicyVerdict.Allow -> Ok firstEval.UpdatedCounters
        | PolicyVerdict.Deny guidance -> Error guidance
        | PolicyVerdict.NeedsApproval stepPreviewDigest ->
            match verifiedGrantOpt with
            | None ->
                Error {
                    Code = "approval-required"
                    Message = $"Step '{entry.Name}' requires an ApprovalGrant."
                    Alternatives = []
                }
            | Some(verifiedGrant, approverOpt) ->
                // Project the verified atomic whole-plan grant onto this step's previewDigest so `Fuaran.Policy`
                // enforces every clause, expiry, replay, and self-approval rule on concrete arguments.
                let presentation: ApprovalGrantPresentation = {
                    GrantId = verifiedGrant.Claims.Nonce
                    PreviewDigest = stepPreviewDigest
                    PolicyHash = Some(PolicyHash.value policyHash)
                    Approver = approverOpt
                    ExpiresAt = Some verifiedGrant.Claims.ExpiresAt
                }

                let grantedEval =
                    PolicyEvaluator.evaluateWithCounters normPolicy {
                        baseRequest with
                            Grant = Some presentation
                    }

                match grantedEval.Verdict with
                | PolicyVerdict.Allow -> Ok grantedEval.UpdatedCounters
                | PolicyVerdict.Deny guidance -> Error guidance
                | PolicyVerdict.NeedsApproval _ ->
                    Error {
                        Code = "approval-unsatisfied"
                        Message = $"Step '{entry.Name}' remained unapproved after grant presentation."
                        Alternatives = []
                    }

    let private prepareCompensation
        (vocabulary: ContractVocabulary)
        (entry: MethodEntry)
        (stepId: string)
        (forwardArgs: JVal)
        (forwardResultOpt: JVal option)
        : Result<PreparedCompensation option, string> =
        match entry.Compensation with
        | None -> Ok None
        | Some comp ->
            let target = vocabulary.Methods.[comp.CompensatingMethod]

            let boundPairsResult =
                (Ok [], comp.Arguments |> Map.toList)
                ||> List.fold (fun acc (argName, source) ->
                    match acc with
                    | Error e -> Error e
                    | Ok pairs ->
                        let resolved =
                            match source with
                            | CompensationValue.Literal v -> Ok v
                            | CompensationValue.FromArgument path -> PlanSchema.readJsonPath forwardArgs path
                            | CompensationValue.FromResult path ->
                                match forwardResultOpt with
                                | None -> Error $"step '{stepId}' returned no value for FromResult"
                                | Some resVal -> PlanSchema.readJsonPath resVal path

                        resolved |> Result.map (fun v -> (argName, v) :: pairs))

            match boundPairsResult with
            | Error reason -> Error reason
            | Ok pairs ->
                let argsObj =
                    JObj(pairs |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b)))

                match Request.ofJson target.Descriptor argsObj with
                | Error err -> Error(DecodeError.render err)
                | Ok admitted ->
                    match Request.write target.Descriptor admitted with
                    | Error reason -> Error reason
                    | Ok canonicalComp ->
                        Ok(
                            Some {
                                ForStepId = stepId
                                Target = target
                                CanonicalArguments = canonicalComp
                            }
                        )

    let private decodeValidatedReply (entry: MethodEntry) (replyOpt: string option) : Result<JVal option, CallError> =
        match entry.Descriptor.Method.Result, replyOpt with
        | None, None -> Ok None
        | None, Some _ ->
            Error(
                CallError.Decode(
                    DecodeSubject.Reply,
                    [
                        DecodeError.make DecodeCode.SchemaFault "no reply body" "unexpected body on void method"
                    ]
                )
            )
        | Some _, None ->
            Error(
                CallError.Decode(
                    DecodeSubject.Reply,
                    [
                        DecodeError.make DecodeCode.InvalidJson "a JSON reply document" "empty reply body"
                    ]
                )
            )
        | Some _, Some replyText ->
            match Reply.read entry.Descriptor replyText with
            | Error err -> Error(CallError.Decode(DecodeSubject.Reply, [ err ]))
            | Ok idlVal ->
                match Reply.write entry.Descriptor idlVal with
                | Error reason ->
                    Error(
                        CallError.Decode(
                            DecodeSubject.Reply,
                            [ DecodeError.make DecodeCode.OutOfRange "canonical reply value" reason ]
                        )
                    )
                | Ok canonicalReply ->
                    match Canonical.read canonicalReply with
                    | Ok jval -> Ok(Some jval)
                    | Error err -> Error(CallError.Decode(DecodeSubject.Reply, [ err ]))

    let private runCompensations
        (invoker: RpcInvoker)
        (compensations: PreparedCompensation list)
        : Async<CompensationReceipt list> =
        let rec loop
            (remaining: PreparedCompensation list)
            (acc: CompensationReceipt list)
            : Async<CompensationReceipt list> =
            async {
                match remaining with
                | [] -> return List.rev acc
                | comp :: rest ->
                    let! reply = invoker comp.Target.Descriptor comp.CanonicalArguments

                    let outcome =
                        match reply with
                        | Error callErr -> Error callErr
                        | Ok replyOpt ->
                            match decodeValidatedReply comp.Target replyOpt with
                            | Ok _ -> Ok()
                            | Error decodeErr -> Error decodeErr

                    let receipt: CompensationReceipt = {
                        ForStepId = comp.ForStepId
                        CompensatingMethod = comp.Target.Name
                        Outcome = outcome
                    }

                    return! loop rest (receipt :: acc)
            }

        loop compensations []

    /// Partition adjacent independent `Pure`/`ReadsHost` `PlanStep.Call` steps into concurrent read waves when
    /// `maxConcurrency > 1` and a later adjacent read depends on no hole from earlier reads in the same wave.
    let rec private groupConcurrentReadWaves
        (methods: Map<string, MethodEntry>)
        (steps: PlanStep list)
        : PlanStep list =
        let referencedHoleSteps (inv: RpcInvocation) : Set<string> =
            inv.Arguments
            |> Map.toList
            |> List.choose (fun (_, expr) ->
                match expr with
                | ValueExpr.Literal _ -> None
                | ValueExpr.Hole(sid, _) -> Some sid)
            |> Set.ofList

        let isReadCall (inv: RpcInvocation) : bool =
            match methods |> Map.tryFind inv.Method with
            | Some entry -> entry.HostEffect = HostEffect.Pure || entry.HostEffect = HostEffect.ReadsHost
            | None -> false

        let flushWave (wave: RpcInvocation list) : PlanStep list =
            match wave with
            | [] -> []
            | [ single ] -> [ PlanStep.Call single ]
            | many -> [ PlanStep.ParallelReads many ]

        let rec loop (pendingWave: RpcInvocation list) (waveIds: Set<string>) (rest: PlanStep list) : PlanStep list =
            match rest with
            | [] -> flushWave (List.rev pendingWave)
            | PlanStep.Call inv :: tail when isReadCall inv ->
                let deps = referencedHoleSteps inv

                if Set.intersect deps waveIds |> Set.isEmpty then
                    loop (inv :: pendingWave) (Set.add inv.StepId waveIds) tail
                else
                    flushWave (List.rev pendingWave) @ loop [ inv ] (Set.singleton inv.StepId) tail
            | other :: tail ->
                let transformedOther =
                    match other with
                    | PlanStep.Choose(cond, t, f) ->
                        PlanStep.Choose(cond, groupConcurrentReadWaves methods t, groupConcurrentReadWaves methods f)
                    | _ -> other

                flushWave (List.rev pendingWave) @ (transformedOther :: loop [] Set.empty tail)

        loop [] Set.empty steps

    /// Validate, budget-check, policy-gate (verifying at most one atomic `ApprovalGrant` when `NeedsApproval`), and
    /// execute `plan` in a single turn with zero raw intermediate payload exposure.
    let execute
        (vocabulary: ContractVocabulary)
        (invoker: RpcInvoker)
        (context: PlanExecutionContext)
        (plan: RpcPlan)
        : Async<PlanOutcome> =
        async {
            match PlanGate.evaluatePolicy vocabulary context plan with
            | Error refusal -> return PlanOutcome.Refused refusal
            | Ok(fp, verdict) ->
                let admission =
                    match verdict with
                    | PlanGateVerdict.Deny(sid, mname, guidance, ph) ->
                        Error(PlanOutcome.Refused(PlanRefusal.PolicyDenied(sid, mname, guidance, ph)))
                    | PlanGateVerdict.Allow(policyHash, digest, _) -> Ok(policyHash, digest, None)
                    | PlanGateVerdict.NeedsApproval(digest, policyHash, gatedSteps) ->
                        match context.Grant with
                        | None -> Error(PlanOutcome.NeedsApproval(digest, policyHash, gatedSteps, fp))
                        | Some(grant, verifier) ->
                            match
                                PlanGate.verifyAtomicGrant vocabulary context plan digest policyHash grant verifier
                            with
                            | Error refusal -> Error(PlanOutcome.Refused refusal)
                            | Ok verifiedPair -> Ok(policyHash, digest, Some verifiedPair)

                match admission with
                | Error immediateOutcome -> return immediateOutcome
                | Ok(policyHash, digest, verifiedGrantOpt) ->
                    let normPolicy =
                        match PolicyCodec.normalizeDocument context.Policy with
                        | Ok p -> p
                        | Error _ -> context.Policy

                    let executeSingleCall
                        (state: ExecutionState)
                        (inv: RpcInvocation)
                        : Async<Result<ExecutionState, string * string * StepFailure * ExecutionState>> =
                        async {
                            let entry = vocabulary.Methods.[inv.Method]

                            match resolveArguments state.Bindings entry inv with
                            | Error bindErr ->
                                return Error(inv.StepId, entry.Name, StepFailure.ArgumentBindingFailed bindErr, state)
                            | Ok(concreteArgs, canonicalReq) ->
                                match
                                    checkConcreteStepPolicy
                                        normPolicy
                                        policyHash
                                        context
                                        verifiedGrantOpt
                                        state.WindowCounters
                                        entry
                                        concreteArgs
                                        canonicalReq
                                with
                                | Error guidance ->
                                    return
                                        Error(inv.StepId, entry.Name, StepFailure.DynamicPolicyDenied guidance, state)
                                | Ok nextCounters ->
                                    let! rawReply = invoker entry.Descriptor canonicalReq

                                    match rawReply with
                                    | Error callErr ->
                                        return Error(inv.StepId, entry.Name, StepFailure.RpcFailed callErr, state)
                                    | Ok replyOpt ->
                                        match decodeValidatedReply entry replyOpt with
                                        | Error decodeErr ->
                                            return Error(inv.StepId, entry.Name, StepFailure.RpcFailed decodeErr, state)
                                        | Ok decodedOpt ->
                                            match
                                                prepareCompensation vocabulary entry inv.StepId concreteArgs decodedOpt
                                            with
                                            | Error compBindErr ->
                                                // The forward mutation already ran; still refuse cleanly without corrupting the journal
                                                return
                                                    Error(
                                                        inv.StepId,
                                                        entry.Name,
                                                        StepFailure.ArgumentBindingFailed compBindErr,
                                                        state
                                                    )
                                            | Ok preparedCompOpt ->
                                                let nextBindings =
                                                    match decodedOpt with
                                                    | Some valJson -> Map.add inv.StepId valJson state.Bindings
                                                    | None -> state.Bindings

                                                let nextCompensations =
                                                    match preparedCompOpt with
                                                    | Some comp when entry.HostEffect = HostEffect.WritesHost ->
                                                        comp :: state.Compensations
                                                    | _ -> state.Compensations

                                                return
                                                    Ok {
                                                        Bindings = nextBindings
                                                        ExecutedSteps = state.ExecutedSteps @ [ inv.StepId ]
                                                        WindowCounters = nextCounters
                                                        Compensations = nextCompensations
                                                    }
                        }

                    let rec runSteps
                        (state: ExecutionState)
                        (steps: PlanStep list)
                        : Async<Result<ExecutionState, string * string * StepFailure * ExecutionState>> =
                        async {
                            match steps with
                            | [] -> return Ok state
                            | step :: rest ->
                                match step with
                                | PlanStep.Call inv ->
                                    let! stepRes = executeSingleCall state inv

                                    match stepRes with
                                    | Error fault -> return Error fault
                                    | Ok nextState -> return! runSteps nextState rest
                                | PlanStep.ParallelReads invs ->
                                    // Pre-bind and policy-check every parallel read sequentially on `state` first,
                                    // then dispatch all validated read RPCs concurrently up to `MaxReadConcurrency`.
                                    let prepared =
                                        (Ok(state.WindowCounters, []), invs)
                                        ||> List.fold (fun acc inv ->
                                            match acc with
                                            | Error e -> Error e
                                            | Ok(counters, items) ->
                                                let entry = vocabulary.Methods.[inv.Method]

                                                match resolveArguments state.Bindings entry inv with
                                                | Error bindErr ->
                                                    Error(
                                                        inv.StepId,
                                                        entry.Name,
                                                        StepFailure.ArgumentBindingFailed bindErr
                                                    )
                                                | Ok(concreteArgs, canonicalReq) ->
                                                    match
                                                        checkConcreteStepPolicy
                                                            normPolicy
                                                            policyHash
                                                            context
                                                            verifiedGrantOpt
                                                            counters
                                                            entry
                                                            concreteArgs
                                                            canonicalReq
                                                    with
                                                    | Error guidance ->
                                                        Error(
                                                            inv.StepId,
                                                            entry.Name,
                                                            StepFailure.DynamicPolicyDenied guidance
                                                        )
                                                    | Ok updatedCounters ->
                                                        Ok(updatedCounters, items @ [ inv, entry, canonicalReq ]))

                                    match prepared with
                                    | Error(sid, mname, failure) -> return Error(sid, mname, failure, state)
                                    | Ok(afterCounters, readyCalls) ->
                                        let tasks =
                                            readyCalls
                                            |> List.map (fun (inv, entry, canonicalReq) -> async {
                                                let! raw = invoker entry.Descriptor canonicalReq
                                                return inv, entry, raw
                                            })

                                        let! outcomes = runBoundedParallel context.Budget.MaxReadConcurrency tasks

                                        let merged =
                                            (Ok(state.Bindings, state.ExecutedSteps), outcomes)
                                            ||> List.fold (fun acc (inv, entry, raw) ->
                                                match acc with
                                                | Error e -> Error e
                                                | Ok(bMap, execIds) ->
                                                    match raw with
                                                    | Error callErr ->
                                                        Error(inv.StepId, entry.Name, StepFailure.RpcFailed callErr)
                                                    | Ok replyOpt ->
                                                        match decodeValidatedReply entry replyOpt with
                                                        | Error decodeErr ->
                                                            Error(
                                                                inv.StepId,
                                                                entry.Name,
                                                                StepFailure.RpcFailed decodeErr
                                                            )
                                                        | Ok decodedOpt ->
                                                            let nextMap =
                                                                match decodedOpt with
                                                                | Some v -> Map.add inv.StepId v bMap
                                                                | None -> bMap

                                                            Ok(nextMap, execIds @ [ inv.StepId ]))

                                        match merged with
                                        | Error(sid, mname, failure) -> return Error(sid, mname, failure, state)
                                        | Ok(mergedBindings, mergedExec) ->
                                            let nextState = {
                                                state with
                                                    Bindings = mergedBindings
                                                    ExecutedSteps = mergedExec
                                                    WindowCounters = afterCounters
                                            }

                                            return! runSteps nextState rest
                                | PlanStep.Choose(cond, whenTrue, whenFalse) ->
                                    match resolveExpr state.Bindings cond with
                                    | Error err ->
                                        return
                                            Error("<choose>", "<choose>", StepFailure.ArgumentBindingFailed err, state)
                                    | Ok(JBool true) -> return! runSteps state (whenTrue @ rest)
                                    | Ok(JBool false) -> return! runSteps state (whenFalse @ rest)
                                    | Ok other ->
                                        return
                                            Error(
                                                "<choose>",
                                                "<choose>",
                                                StepFailure.ArgumentBindingFailed
                                                    $"Choose condition evaluated to non-boolean {JVal.kindName other}",
                                                state
                                            )
                        }

                    let scheduledSteps =
                        if context.Budget.MaxReadConcurrency > 1 then
                            groupConcurrentReadWaves vocabulary.Methods plan.Steps
                        else
                            plan.Steps

                    let initialState: ExecutionState = {
                        Bindings = Map.empty
                        ExecutedSteps = []
                        WindowCounters = context.WindowCounters
                        Compensations = []
                    }

                    let! runResult = runSteps initialState scheduledSteps

                    match runResult with
                    | Error(failedStepId, failedMethod, failure, stateAtFault) ->
                        let! receipts = runCompensations invoker stateAtFault.Compensations

                        return
                            PlanOutcome.Faulted {
                                FailedStepId = failedStepId
                                FailedMethod = failedMethod
                                Failure = failure
                                ExecutedSteps = stateAtFault.ExecutedSteps
                                Compensations = receipts
                                PlanDigest = digest
                            }
                    | Ok finalState ->
                        let projectedResult =
                            (Ok [], plan.Outputs)
                            ||> List.fold (fun acc (outName, expr) ->
                                match acc with
                                | Error e -> Error e
                                | Ok fields ->
                                    resolveExpr finalState.Bindings expr
                                    |> Result.map (fun v -> (outName, v) :: fields))

                        match projectedResult with
                        | Error outErr ->
                            let! receipts = runCompensations invoker finalState.Compensations

                            return
                                PlanOutcome.Faulted {
                                    FailedStepId = "<outputs>"
                                    FailedMethod = "<outputs>"
                                    Failure = StepFailure.ArgumentBindingFailed outErr
                                    ExecutedSteps = finalState.ExecutedSteps
                                    Compensations = receipts
                                    PlanDigest = digest
                                }
                        | Ok outPairs ->
                            let finalOutput =
                                JObj(outPairs |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b)))

                            return
                                PlanOutcome.Settled {
                                    Output = finalOutput
                                    ExecutedSteps = finalState.ExecutedSteps
                                    PlanDigest = digest
                                    PolicyHash = policyHash
                                    UpdatedCounters = finalState.WindowCounters
                                    Footprint = fp
                                }
        }
