// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Program

open System
open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.Policy
open Fuaran.RPC

/// Helpers for constructing transport-neutral `RpcInvoker` seams.
[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module RpcInvoker =

    let internal toOce (ex: exn) : OperationCanceledException =
        match ex with
        | :? OperationCanceledException as oce -> oce
        | _ -> OperationCanceledException()

    let internal cancelAsync (oce: OperationCanceledException) : Async<'T> =
        Async.FromContinuations(fun (_, _, ccont) -> ccont oce)

    /// Guard a single invocation producer against synchronous throws, async exceptions, internal cancellations, and
    /// outer `ct` cancellation on both `.NET` and Fable / Node: outer `ct` cancellation propagates via `ccont`,
    /// internal cancellation settles as `Error CallError.Cancelled`, and any other exception settles as
    /// `Error(CallError.Rejected(Category.System, ...))`.
    let internal guardCall
        (ct: Threading.CancellationToken)
        (methodName: string)
        (act: unit -> Async<Result<'T, CallError>>)
        : Async<Result<'T, CallError>> =
        if ct.IsCancellationRequested then
            cancelAsync (OperationCanceledException())
        else
            let callAsync =
                try
                    Ok(act ())
                with
                | :? OperationCanceledException as oce ->
                    if ct.IsCancellationRequested then
                        Error(Choice1Of2 oce)
                    else
                        Error(Choice2Of2 CallError.Cancelled)
                | ex ->
                    if ct.IsCancellationRequested then
                        Error(Choice1Of2(toOce ex))
                    else
                        Error(
                            Choice2Of2(
                                CallError.Rejected(
                                    Category.System,
                                    $"invoker failed for method '{methodName}': {ex.Message}"
                                )
                            )
                        )

            match callAsync with
            | Error(Choice1Of2 oce) -> cancelAsync oce
            | Error(Choice2Of2 err) -> async.Return(Error err)
            | Ok work ->
                Async.FromContinuations(fun (resume, _, ccont) ->
                    if ct.IsCancellationRequested then
                        ccont (OperationCanceledException())
                    else
                        let sync = obj ()
                        let mutable settled = false
                        let mutable registration: IDisposable option = None

                        let disposeReg (reg: IDisposable option) =
                            match reg with
                            | Some r -> r.Dispose()
                            | None -> ()

                        let tryClaim () =
                            lock sync (fun () ->
                                if settled then
                                    ValueNone
                                else
                                    settled <- true
                                    let reg = registration
                                    registration <- None
                                    ValueSome reg)

                        let finishCancel (oce: OperationCanceledException) =
                            match tryClaim () with
                            | ValueNone -> ()
                            | ValueSome reg ->
                                disposeReg reg
                                ccont oce

                        let finishOk (res: Result<'T, CallError>) =
                            match tryClaim () with
                            | ValueNone -> ()
                            | ValueSome reg ->
                                disposeReg reg

                                if ct.IsCancellationRequested then
                                    ccont (OperationCanceledException())
                                else
                                    resume res

                        Async.StartWithContinuations(
                            work,
                            finishOk,
                            (fun ex ->
                                if ct.IsCancellationRequested then
                                    finishCancel (toOce ex)
                                else
                                    match ex with
                                    | :? OperationCanceledException -> finishOk (Error CallError.Cancelled)
                                    | _ ->
                                        finishOk (
                                            Error(
                                                CallError.Rejected(
                                                    Category.System,
                                                    $"invoker failed for method '{methodName}': {ex.Message}"
                                                )
                                            )
                                        )),
                            (fun oce ->
                                if ct.IsCancellationRequested then
                                    finishCancel oce
                                else
                                    finishOk (Error CallError.Cancelled)),
                            ct
                        )

                        let stillPending = lock sync (fun () -> not settled)

                        if stillPending then
                            let onCancel () =
                                finishCancel (OperationCanceledException())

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

    /// Build a schema-enforcing `RpcInvoker` from in-process `JVal` method handlers keyed by `<Contract>.<method>`.
    let ofHandlers (handlers: Map<string, JVal -> Async<Result<JVal option, CallError>>>) : RpcInvoker =
        fun descriptor canonicalRequest -> async {
            let! ct = Async.CancellationToken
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
                        let! outcome = guardCall ct methodName (fun () -> handler reqJson)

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
        Bindings: Map<string, IdlType * JVal>
        StepTaints: Map<string, Set<EntityRef>>
        ExecutedSteps: string list
        WindowCounters: Map<string, WindowCounter>
        VerifiedGrant: (VerifiedApprovalGrant * EntityRef option) option
        ConsumedGrantNonce: string option
        HasCommittedMutation: bool
        /// Stack in reverse completion order (`head` = most recently committed `WritesHost` step).
        Compensations: PreparedCompensation list
    }

    type private ConcretePolicyResult =
        | StepAdmitted of
            updatedCounters: Map<string, WindowCounter> *
            verifiedGrant: (VerifiedApprovalGrant * EntityRef option) option *
            consumedNonce: string option
        | StepNeedsApprovalPause of stepId: string
        | StepGrantRefused of refusal: PlanRefusal
        | StepPolicyDenied of guidance: DenialGuidance

    type private StepAbort =
        | MidRunFault of
            failedStepId: string *
            failedMethod: string *
            failure: StepFailure *
            stateAtFault: ExecutionState
        | DynamicApprovalPause of gatedSteps: string list * stateAtPause: ExecutionState
        | DynamicPreMutationRefusal of refusal: PlanRefusal

    type private ParallelClaim =
        | Run of index: int
        | Stop
        | Cancel

    /// Host-neutral (.NET + Fable / Node) fault- and cancellation-total bounded concurrent async fan-out without
    /// recursion stack growth.
    let private runBoundedParallel (maxConcurrency: int) (works: Async<'T> list) : Async<'T list> = async {
        let! ct = Async.CancellationToken

        if ct.IsCancellationRequested then
            return! RpcInvoker.cancelAsync (OperationCanceledException())
        else
            match works with
            | [] -> return []
            | _ ->
                let limit = max 1 maxConcurrency
                let items = Array.ofList works
                let total = items.Length

                return!
                    Async.FromContinuations(fun (resume, econt, ccont) ->
                        if ct.IsCancellationRequested then
                            ccont (OperationCanceledException())
                        else
                            let sync = obj ()
                            let answers: 'T option array = Array.create total None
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

                            let failOuter (ex: exn) =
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
                                        ccont (RpcInvoker.toOce ex)
                                    else
                                        econt ex

                            let rec pump () =
                                let mutable keepGoing = true

                                while keepGoing do
                                    let claim =
                                        lock sync (fun () ->
                                            if settled then
                                                pumping <- false
                                                ParallelClaim.Stop
                                            elif ct.IsCancellationRequested then
                                                pumping <- false
                                                ParallelClaim.Cancel
                                            elif active < limit && nextIndex < total then
                                                let idx = nextIndex
                                                nextIndex <- idx + 1
                                                active <- active + 1
                                                ParallelClaim.Run idx
                                            else
                                                pumping <- false
                                                ParallelClaim.Stop)

                                    match claim with
                                    | ParallelClaim.Stop -> keepGoing <- false
                                    | ParallelClaim.Cancel ->
                                        keepGoing <- false
                                        cancelOuter (OperationCanceledException())
                                    | ParallelClaim.Run idx ->
                                        Async.StartWithContinuations(
                                            items.[idx],
                                            (fun ans ->
                                                let mutable regToDispose: IDisposable option = None

                                                let postAction =
                                                    lock sync (fun () ->
                                                        if settled then
                                                            0
                                                        elif ct.IsCancellationRequested then
                                                            settled <- true
                                                            regToDispose <- registration
                                                            registration <- None
                                                            3
                                                        else
                                                            answers.[idx] <- Some ans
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

                                                if postAction = 1 then
                                                    disposeRegistration regToDispose
                                                    resume (answers |> Array.choose id |> List.ofArray)
                                                elif postAction = 2 then
                                                    pump ()
                                                elif postAction = 3 then
                                                    disposeRegistration regToDispose
                                                    ccont (OperationCanceledException())),
                                            failOuter,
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
    }

    let private resolveRequiredExpr
        (planIdl: Idl)
        (bindings: Map<string, IdlType * JVal>)
        (expr: ValueExpr)
        : Result<JVal, string> =
        match expr with
        | ValueExpr.Literal v -> Ok v
        | ValueExpr.Hole(stepId, path) ->
            match bindings |> Map.tryFind stepId with
            | None -> Error $"unbound hole referencing step '{stepId}'"
            | Some(prodType, stepValue) ->
                match PlanSchema.readTypedPath planIdl prodType stepValue path with
                | Error err -> Error err
                | Ok(_, Some v) -> Ok v
                | Ok(_, None) -> Error $"absent optional field along path in step '{stepId}'"

    let private resolveArguments
        (planIdl: Idl)
        (bindings: Map<string, IdlType * JVal>)
        (entry: MethodEntry)
        (inv: RpcInvocation)
        : Result<JVal * string, string> =
        let declaredMap =
            entry.Descriptor.Method.Arguments |> List.map (fun a -> a.Name, a) |> Map.ofList

        let pairsResult =
            (Ok [], inv.Arguments |> Map.toList)
            ||> List.fold (fun acc (argName, expr) ->
                match acc with
                | Error e -> Error e
                | Ok pairs ->
                    match declaredMap |> Map.tryFind argName with
                    | None -> Error $"undeclared argument '{argName}'"
                    | Some argDecl ->
                        match expr with
                        | ValueExpr.Literal v -> Ok((argName, v) :: pairs)
                        | ValueExpr.Hole(stepId, path) ->
                            match bindings |> Map.tryFind stepId with
                            | None -> Error $"unbound hole referencing step '{stepId}'"
                            | Some(prodType, stepValue) ->
                                PlanSchema.readTypedPath planIdl prodType stepValue path
                                |> Result.bind (fun (prodSlot, valOpt) ->
                                    PlanSchema.adaptSlotValue planIdl prodSlot valOpt argDecl.Type argDecl.Opt)
                                |> Result.map (function
                                    | Some v -> (argName, v) :: pairs
                                    | None -> pairs))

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

    let private refusalToDenialGuidance (refusal: PlanRefusal) : DenialGuidance =
        match refusal with
        | PlanRefusal.GrantRefused(reason, _) -> {
            Code = "grant-refused"
            Message = $"Presented ApprovalGrant was refused: {reason}"
            Alternatives = []
          }
        | PlanRefusal.SelfApprovalRefused(approver, _) -> {
            Code = "grant-self-approval"
            Message = $"Approver '{approver.EntityType}::{approver.Id}' cannot self-approve a restricted action."
            Alternatives = []
          }
        | PlanRefusal.PolicyDenied(_, _, guidance, _) -> guidance
        | PlanRefusal.OverBudget(detail, _) -> {
            Code = "over-budget"
            Message = detail
            Alternatives = []
          }
        | PlanRefusal.Validation _ -> {
            Code = "plan-invalid"
            Message = "Plan failed validation."
            Alternatives = []
          }

    let private checkConcreteStepPolicy
        (vocabulary: ContractVocabulary)
        (plan: RpcPlan)
        (planDigest: string)
        (normPolicy: PolicyDocument)
        (policyHash: PolicyHash)
        (secondaryGateOpt: (PolicyRequest -> PolicyVerdict) option)
        (context: PlanExecutionContext)
        (verifiedGrantOpt: (VerifiedApprovalGrant * EntityRef option) option)
        (consumedNonceOpt: string option)
        (hasCommittedMutation: bool)
        (counters: Map<string, WindowCounter>)
        (stepId: string)
        (entry: MethodEntry)
        (stepTaint: Set<EntityRef>)
        (concreteArgs: JVal)
        (canonicalJson: string)
        : ConcretePolicyResult =
        let payloadBytes = PlanSchema.utf8PayloadBytes canonicalJson
        let sortedAuthors = PlanSchema.sortEntityRefs stepTaint

        let authorSlots =
            if sortedAuthors.IsEmpty then
                [ None ]
            else
                sortedAuthors |> List.map Some

        let rec checkSlots
            (curGrant: (VerifiedApprovalGrant * EntityRef option) option)
            (curNonce: string option)
            (resolvedCounters: Map<string, WindowCounter>)
            (remainingSlots: EntityRef option list)
            : ConcretePolicyResult =
            match remainingSlots with
            | [] -> StepAdmitted(resolvedCounters, curGrant, curNonce)
            | authorOpt :: restSlots ->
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
                        PayloadBytes = payloadBytes
                        Now = context.Now
                        ProgramAuthor = authorOpt
                    }
                    WindowCounters = counters
                    Grant = None
                    ConsumedGrantIds = context.ConsumedGrantIds
                }

                let primaryEval = PolicyEvaluator.evaluateWithCounters normPolicy baseRequest

                let effectiveVerdict =
                    match secondaryGateOpt with
                    | Some secGate -> PolicyVerdict.join primaryEval.Verdict (secGate baseRequest)
                    | None -> primaryEval.Verdict

                match effectiveVerdict with
                | PolicyVerdict.Allow -> checkSlots curGrant curNonce primaryEval.UpdatedCounters restSlots
                | PolicyVerdict.Deny guidance -> StepPolicyDenied guidance
                | PolicyVerdict.NeedsApproval _ ->
                    let obtainVerifiedGrant
                        ()
                        : Result<VerifiedApprovalGrant * EntityRef option, ConcretePolicyResult> =
                        match curGrant with
                        | Some pair -> Ok pair
                        | None ->
                            match context.Grant with
                            | None ->
                                if not hasCommittedMutation then
                                    Error(StepNeedsApprovalPause stepId)
                                else
                                    Error(
                                        StepPolicyDenied {
                                            Code = "approval-required"
                                            Message = $"Step '{entry.Name}' requires an ApprovalGrant."
                                            Alternatives = []
                                        }
                                    )
                            | Some(grant, verifier) ->
                                match
                                    PlanGate.verifyAtomicGrantWithAuthors
                                        vocabulary
                                        context
                                        plan
                                        stepTaint
                                        planDigest
                                        policyHash
                                        grant
                                        verifier
                                with
                                | Ok pair -> Ok pair
                                | Error refusal ->
                                    if not hasCommittedMutation then
                                        Error(StepGrantRefused refusal)
                                    else
                                        Error(StepPolicyDenied(refusalToDenialGuidance refusal))

                    match obtainVerifiedGrant () with
                    | Error immediate -> immediate
                    | Ok(verifiedGrant, approverOpt) ->
                        let nextGrant = Some(verifiedGrant, approverOpt)
                        let nextNonce = Some verifiedGrant.Claims.Nonce

                        let selfApproved =
                            match approverOpt with
                            | None -> false
                            | Some approver ->
                                approver = context.Principal
                                || (match authorOpt with
                                    | Some author -> approver = author
                                    | None -> false)

                        if selfApproved then
                            let selfRefusal = PlanRefusal.SelfApprovalRefused(approverOpt.Value, planDigest)

                            if not hasCommittedMutation then
                                StepGrantRefused selfRefusal
                            else
                                StepPolicyDenied(refusalToDenialGuidance selfRefusal)
                        else
                            match primaryEval.Verdict with
                            | PolicyVerdict.NeedsApproval primaryPreviewDigest ->
                                // Project the verified atomic whole-plan grant onto this step's primary previewDigest
                                // so `Fuaran.Policy` enforces every clause, expiry, replay, and self-approval rule.
                                let presentation: ApprovalGrantPresentation = {
                                    GrantId = verifiedGrant.Claims.Nonce
                                    PreviewDigest = primaryPreviewDigest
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
                                | PolicyVerdict.Allow ->
                                    checkSlots nextGrant nextNonce grantedEval.UpdatedCounters restSlots
                                | PolicyVerdict.Deny guidance -> StepPolicyDenied guidance
                                | PolicyVerdict.NeedsApproval _ ->
                                    StepPolicyDenied {
                                        Code = "approval-unsatisfied"
                                        Message = $"Step '{entry.Name}' remained unapproved after grant presentation."
                                        Alternatives = []
                                    }
                            | PolicyVerdict.Allow ->
                                // Primary policy admitted (recording `primaryEval.UpdatedCounters`) and `secondaryGate`
                                // escalated to `NeedsApproval`; enforce replay and expiry on the verified atomic grant.
                                if context.ConsumedGrantIds.Contains verifiedGrant.Claims.Nonce then
                                    StepPolicyDenied {
                                        Code = "grant-replayed"
                                        Message = "Presented single-use approval grant has already been consumed."
                                        Alternatives = []
                                    }
                                else
                                    match context.Now with
                                    | Some now when now > verifiedGrant.Claims.ExpiresAt ->
                                        StepPolicyDenied {
                                            Code = "grant-expired"
                                            Message = "Presented approval grant has expired."
                                            Alternatives = []
                                        }
                                    | _ -> checkSlots nextGrant nextNonce primaryEval.UpdatedCounters restSlots
                            | PolicyVerdict.Deny guidance -> StepPolicyDenied guidance

        checkSlots verifiedGrantOpt consumedNonceOpt counters authorSlots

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

            let targetArgMap =
                target.Descriptor.Method.Arguments
                |> List.map (fun a -> a.Name, a)
                |> Map.ofList

            let forwardArgMap =
                entry.Descriptor.Method.Arguments |> List.map (fun a -> a.Name, a) |> Map.ofList

            let forwardFields =
                match forwardArgs with
                | JObj fs -> fs
                | _ -> []

            let boundPairsResult =
                (Ok [], comp.Arguments |> Map.toList)
                ||> List.fold (fun acc (argName, source) ->
                    match acc with
                    | Error e -> Error e
                    | Ok pairs ->
                        match targetArgMap |> Map.tryFind argName with
                        | None -> Error $"undeclared compensating argument '{argName}'"
                        | Some targetArg ->
                            let resolvedOpt =
                                match source with
                                | CompensationValue.Literal v -> Ok(Some v)
                                | CompensationValue.FromArgument [] ->
                                    Error $"FromArgument for '{argName}' requires a non-empty argument field path"
                                | CompensationValue.FromArgument(argHead :: argTail) ->
                                    match forwardArgMap |> Map.tryFind argHead with
                                    | None -> Error $"forward method '{entry.Name}' has no argument '{argHead}'"
                                    | Some fwdArg ->
                                        match forwardFields |> List.tryFind (fun (k, _) -> k = argHead) with
                                        | Some(_, headVal) ->
                                            if argTail.IsEmpty then
                                                let prodSlot =
                                                    PlanSchema.classifySlot vocabulary.PlanIdl fwdArg.Type fwdArg.Opt

                                                PlanSchema.adaptSlotValue
                                                    vocabulary.PlanIdl
                                                    prodSlot
                                                    (Some headVal)
                                                    targetArg.Type
                                                    targetArg.Opt
                                            else
                                                PlanSchema.readTypedPath vocabulary.PlanIdl fwdArg.Type headVal argTail
                                                |> Result.bind (fun (prodSlot, valOpt) ->
                                                    PlanSchema.adaptSlotValue
                                                        vocabulary.PlanIdl
                                                        prodSlot
                                                        valOpt
                                                        targetArg.Type
                                                        targetArg.Opt)
                                        | None ->
                                            match fwdArg.Opt with
                                            | Optionality.Optional when argTail.IsEmpty ->
                                                PlanSchema.adaptSlotValue
                                                    vocabulary.PlanIdl
                                                    (PlanSchema.SlotShape.OmittedOptional fwdArg.Type)
                                                    None
                                                    targetArg.Type
                                                    targetArg.Opt
                                            | Optionality.OmitDefault defaultIdlVal ->
                                                PlanSchema.encodeTypedIdlValue
                                                    vocabulary.PlanIdl
                                                    fwdArg.Type
                                                    defaultIdlVal
                                                |> Result.bind (fun defaultJVal ->
                                                    if argTail.IsEmpty then
                                                        let prodSlot =
                                                            PlanSchema.classifySlot
                                                                vocabulary.PlanIdl
                                                                fwdArg.Type
                                                                fwdArg.Opt

                                                        PlanSchema.adaptSlotValue
                                                            vocabulary.PlanIdl
                                                            prodSlot
                                                            (Some defaultJVal)
                                                            targetArg.Type
                                                            targetArg.Opt
                                                    else
                                                        PlanSchema.readTypedPath
                                                            vocabulary.PlanIdl
                                                            fwdArg.Type
                                                            defaultJVal
                                                            argTail
                                                        |> Result.bind (fun (prodSlot, valOpt) ->
                                                            PlanSchema.adaptSlotValue
                                                                vocabulary.PlanIdl
                                                                prodSlot
                                                                valOpt
                                                                targetArg.Type
                                                                targetArg.Opt))
                                            | _ -> Error $"missing field '{argHead}' in step value"
                                | CompensationValue.FromResult path ->
                                    match entry.Descriptor.Method.Result, forwardResultOpt with
                                    | Some resType, Some resVal ->
                                        PlanSchema.readTypedPath vocabulary.PlanIdl resType resVal path
                                        |> Result.bind (fun (prodSlot, valOpt) ->
                                            PlanSchema.adaptSlotValue
                                                vocabulary.PlanIdl
                                                prodSlot
                                                valOpt
                                                targetArg.Type
                                                targetArg.Opt)
                                    | _ -> Error $"step '{stepId}' returned no value for FromResult"

                            resolvedOpt
                            |> Result.map (function
                                | Some v -> (argName, v) :: pairs
                                | None -> pairs))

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
                    let! reply =
                        RpcInvoker.guardCall Threading.CancellationToken.None comp.Target.Name (fun () ->
                            invoker comp.Target.Descriptor comp.CanonicalArguments)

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
                let deps = PlanSchema.invocationHoleSteps inv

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

    let private executeCore
        (secondaryGateOpt: (PolicyRequest -> PolicyVerdict) option)
        (vocabulary: ContractVocabulary)
        (invoker: RpcInvoker)
        (context: PlanExecutionContext)
        (plan: RpcPlan)
        : Async<PlanOutcome> =
        async {
            let preflightResult =
                match secondaryGateOpt with
                | Some secGate -> PlanGate.evaluatePolicyWithSecondary secGate vocabulary context plan
                | None -> PlanGate.evaluatePolicy vocabulary context plan

            match preflightResult with
            | Error refusal -> return PlanOutcome.Refused refusal
            | Ok(fp, verdict) ->
                let admission =
                    match verdict with
                    | PlanGateVerdict.Deny(sid, mname, guidance, ph) ->
                        Error(PlanOutcome.Refused(PlanRefusal.PolicyDenied(sid, mname, guidance, ph)))
                    | PlanGateVerdict.Allow(policyHash, digest, _) -> Ok(policyHash, digest, None, None)
                    | PlanGateVerdict.NeedsApproval(digest, policyHash, gatedSteps) ->
                        match context.Grant with
                        | None ->
                            Error(
                                PlanOutcome.NeedsApproval {
                                    PlanDigest = digest
                                    PolicyHash = policyHash
                                    GatedSteps = gatedSteps
                                    Footprint = fp
                                    UpdatedCounters = context.WindowCounters
                                    ConsumedGrantNonce = None
                                }
                            )
                        | Some(grant, verifier) ->
                            match
                                PlanGate.verifyAtomicGrant vocabulary context plan digest policyHash grant verifier
                            with
                            | Error refusal -> Error(PlanOutcome.Refused refusal)
                            | Ok(verified, approverOpt) ->
                                Ok(policyHash, digest, Some(verified, approverOpt), Some verified.Claims.Nonce)

                match admission with
                | Error immediateOutcome -> return immediateOutcome
                | Ok(policyHash, digest, initialVerifiedGrant, initialConsumedNonce) ->
                    let normPolicy =
                        match PolicyCodec.normalizeDocument context.Policy with
                        | Ok p -> p
                        | Error _ -> context.Policy

                    let executeSingleCall
                        (enclosingTaint: Set<EntityRef>)
                        (state: ExecutionState)
                        (inv: RpcInvocation)
                        : Async<Result<ExecutionState, StepAbort>> =
                        async {
                            let entry = vocabulary.Methods.[inv.Method]

                            let stepTaint =
                                PlanSchema.computeInvocationTaint entry enclosingTaint state.StepTaints inv

                            match resolveArguments vocabulary.PlanIdl state.Bindings entry inv with
                            | Error bindErr ->
                                return
                                    Error(
                                        MidRunFault(
                                            inv.StepId,
                                            entry.Name,
                                            StepFailure.ArgumentBindingFailed bindErr,
                                            state
                                        )
                                    )
                            | Ok(concreteArgs, canonicalReq) ->
                                match
                                    checkConcreteStepPolicy
                                        vocabulary
                                        plan
                                        digest
                                        normPolicy
                                        policyHash
                                        secondaryGateOpt
                                        context
                                        state.VerifiedGrant
                                        state.ConsumedGrantNonce
                                        state.HasCommittedMutation
                                        state.WindowCounters
                                        inv.StepId
                                        entry
                                        stepTaint
                                        concreteArgs
                                        canonicalReq
                                with
                                | StepNeedsApprovalPause gatedStepId ->
                                    return Error(DynamicApprovalPause([ gatedStepId ], state))
                                | StepGrantRefused refusal -> return Error(DynamicPreMutationRefusal refusal)
                                | StepPolicyDenied guidance ->
                                    return
                                        Error(
                                            MidRunFault(
                                                inv.StepId,
                                                entry.Name,
                                                StepFailure.DynamicPolicyDenied guidance,
                                                state
                                            )
                                        )
                                | StepAdmitted(nextCounters, nextVerifiedGrant, nextConsumedNonce) ->
                                    let stateWithGrant = {
                                        state with
                                            VerifiedGrant = nextVerifiedGrant
                                            ConsumedGrantNonce = nextConsumedNonce
                                    }

                                    let! ct = Async.CancellationToken

                                    let! rawReply =
                                        RpcInvoker.guardCall ct entry.Name (fun () ->
                                            invoker entry.Descriptor canonicalReq)

                                    match rawReply with
                                    | Error callErr ->
                                        return
                                            Error(
                                                MidRunFault(
                                                    inv.StepId,
                                                    entry.Name,
                                                    StepFailure.RpcFailed callErr,
                                                    stateWithGrant
                                                )
                                            )
                                    | Ok replyOpt ->
                                        let isWrite = entry.HostEffect = HostEffect.WritesHost

                                        let stateOnWireCommit =
                                            if isWrite then
                                                {
                                                    stateWithGrant with
                                                        WindowCounters = nextCounters
                                                        HasCommittedMutation = true
                                                        ExecutedSteps = stateWithGrant.ExecutedSteps @ [ inv.StepId ]
                                                }
                                            else
                                                stateWithGrant

                                        match decodeValidatedReply entry replyOpt with
                                        | Error decodeErr ->
                                            return
                                                Error(
                                                    MidRunFault(
                                                        inv.StepId,
                                                        entry.Name,
                                                        StepFailure.RpcFailed decodeErr,
                                                        stateOnWireCommit
                                                    )
                                                )
                                        | Ok decodedOpt ->
                                            let stateAfterWire =
                                                if isWrite then
                                                    stateOnWireCommit
                                                else
                                                    {
                                                        stateWithGrant with
                                                            WindowCounters = nextCounters
                                                            ExecutedSteps =
                                                                stateWithGrant.ExecutedSteps @ [ inv.StepId ]
                                                    }

                                            match
                                                prepareCompensation vocabulary entry inv.StepId concreteArgs decodedOpt
                                            with
                                            | Error compBindErr ->
                                                // The forward mutation already ran; stateAfterWire already records
                                                // inv.StepId in ExecutedSteps while earlier WritesHost steps compensate.
                                                return
                                                    Error(
                                                        MidRunFault(
                                                            inv.StepId,
                                                            entry.Name,
                                                            StepFailure.ArgumentBindingFailed compBindErr,
                                                            stateAfterWire
                                                        )
                                                    )
                                            | Ok preparedCompOpt ->
                                                let nextBindings =
                                                    match decodedOpt, entry.Descriptor.Method.Result with
                                                    | Some valJson, Some resType ->
                                                        Map.add inv.StepId (resType, valJson) stateAfterWire.Bindings
                                                    | _ -> stateAfterWire.Bindings

                                                let nextCompensations =
                                                    match preparedCompOpt with
                                                    | Some comp when isWrite -> comp :: stateAfterWire.Compensations
                                                    | _ -> stateAfterWire.Compensations

                                                return
                                                    Ok {
                                                        stateAfterWire with
                                                            Bindings = nextBindings
                                                            StepTaints =
                                                                Map.add inv.StepId stepTaint stateAfterWire.StepTaints
                                                            Compensations = nextCompensations
                                                    }
                        }

                    let rec runSteps
                        (enclosingTaint: Set<EntityRef>)
                        (state: ExecutionState)
                        (steps: PlanStep list)
                        : Async<Result<ExecutionState, StepAbort>> =
                        async {
                            let! ct = Async.CancellationToken

                            match ct.IsCancellationRequested, steps with
                            | true, _ -> return! RpcInvoker.cancelAsync (OperationCanceledException())
                            | false, [] -> return Ok state
                            | false, step :: rest ->
                                match step with
                                | PlanStep.Call inv ->
                                    let! stepRes = executeSingleCall enclosingTaint state inv

                                    match stepRes with
                                    | Error abort -> return Error abort
                                    | Ok nextState -> return! runSteps enclosingTaint nextState rest
                                | PlanStep.ParallelReads invs ->
                                    // Pre-bind and policy-check every parallel read sequentially on `state` first,
                                    // then dispatch all validated read RPCs concurrently up to `MaxReadConcurrency`.
                                    let preWaveTaints = state.StepTaints

                                    let prepared =
                                        (Ok(state.WindowCounters, state.VerifiedGrant, state.ConsumedGrantNonce, []),
                                         invs)
                                        ||> List.fold (fun acc inv ->
                                            match acc with
                                            | Error e -> Error e
                                            | Ok(counters, curGrant, curNonce, items) ->
                                                let entry = vocabulary.Methods.[inv.Method]

                                                let stepTaint =
                                                    PlanSchema.computeInvocationTaint
                                                        entry
                                                        enclosingTaint
                                                        preWaveTaints
                                                        inv

                                                match resolveArguments vocabulary.PlanIdl state.Bindings entry inv with
                                                | Error bindErr ->
                                                    Error(
                                                        MidRunFault(
                                                            inv.StepId,
                                                            entry.Name,
                                                            StepFailure.ArgumentBindingFailed bindErr,
                                                            state
                                                        )
                                                    )
                                                | Ok(concreteArgs, canonicalReq) ->
                                                    match
                                                        checkConcreteStepPolicy
                                                            vocabulary
                                                            plan
                                                            digest
                                                            normPolicy
                                                            policyHash
                                                            secondaryGateOpt
                                                            context
                                                            curGrant
                                                            curNonce
                                                            state.HasCommittedMutation
                                                            counters
                                                            inv.StepId
                                                            entry
                                                            stepTaint
                                                            concreteArgs
                                                            canonicalReq
                                                    with
                                                    | StepNeedsApprovalPause gatedStepId ->
                                                        Error(DynamicApprovalPause([ gatedStepId ], state))
                                                    | StepGrantRefused refusal ->
                                                        Error(DynamicPreMutationRefusal refusal)
                                                    | StepPolicyDenied guidance ->
                                                        Error(
                                                            MidRunFault(
                                                                inv.StepId,
                                                                entry.Name,
                                                                StepFailure.DynamicPolicyDenied guidance,
                                                                state
                                                            )
                                                        )
                                                    | StepAdmitted(updatedCounters, nextGrant, nextNonce) ->
                                                        Ok(
                                                            updatedCounters,
                                                            nextGrant,
                                                            nextNonce,
                                                            items
                                                            @ [ inv, entry, stepTaint, canonicalReq, updatedCounters ]
                                                        ))

                                    match prepared with
                                    | Error abort -> return Error abort
                                    | Ok(afterCounters, afterGrant, afterNonce, readyCalls) ->
                                        let stateDispatched = {
                                            state with
                                                VerifiedGrant = afterGrant
                                                ConsumedGrantNonce = afterNonce
                                        }

                                        let tasks =
                                            readyCalls
                                            |> List.map (fun (inv, entry, stepTaint, canonicalReq, itemCounters) -> async {
                                                let! branchCt = Async.CancellationToken

                                                let! raw =
                                                    RpcInvoker.guardCall branchCt entry.Name (fun () ->
                                                        invoker entry.Descriptor canonicalReq)

                                                return inv, entry, stepTaint, itemCounters, raw
                                            })

                                        let! outcomes = runBoundedParallel context.Budget.MaxReadConcurrency tasks

                                        let merged =
                                            (Ok(
                                                stateDispatched.Bindings,
                                                stateDispatched.StepTaints,
                                                stateDispatched.ExecutedSteps,
                                                stateDispatched.WindowCounters
                                             ),
                                             outcomes)
                                            ||> List.fold (fun acc (inv, entry, stepTaint, itemCounters, raw) ->
                                                match acc with
                                                | Error e -> Error e
                                                | Ok(bMap, tMap, execIds, cMap) ->
                                                    match raw with
                                                    | Error callErr ->
                                                        Error(
                                                            inv.StepId,
                                                            entry.Name,
                                                            StepFailure.RpcFailed callErr,
                                                            cMap
                                                        )
                                                    | Ok replyOpt ->
                                                        match decodeValidatedReply entry replyOpt with
                                                        | Error decodeErr ->
                                                            Error(
                                                                inv.StepId,
                                                                entry.Name,
                                                                StepFailure.RpcFailed decodeErr,
                                                                cMap
                                                            )
                                                        | Ok decodedOpt ->
                                                            let nextMap =
                                                                match decodedOpt, entry.Descriptor.Method.Result with
                                                                | Some v, Some resType ->
                                                                    Map.add inv.StepId (resType, v) bMap
                                                                | _ -> bMap

                                                            Ok(
                                                                nextMap,
                                                                Map.add inv.StepId stepTaint tMap,
                                                                execIds @ [ inv.StepId ],
                                                                itemCounters
                                                            ))

                                        match merged with
                                        | Error(sid, mname, failure, partialCounters) ->
                                            return
                                                Error(
                                                    MidRunFault(
                                                        sid,
                                                        mname,
                                                        failure,
                                                        {
                                                            stateDispatched with
                                                                WindowCounters = partialCounters
                                                        }
                                                    )
                                                )
                                        | Ok(mergedBindings, mergedTaints, mergedExec, _) ->
                                            let nextState = {
                                                stateDispatched with
                                                    Bindings = mergedBindings
                                                    StepTaints = mergedTaints
                                                    ExecutedSteps = mergedExec
                                                    WindowCounters = afterCounters
                                            }

                                            return! runSteps enclosingTaint nextState rest
                                | PlanStep.Choose(cond, whenTrue, whenFalse) ->
                                    let condTaint = PlanSchema.computeExprTaint state.StepTaints cond
                                    let branchEnclosing = Set.union enclosingTaint condTaint

                                    match resolveRequiredExpr vocabulary.PlanIdl state.Bindings cond with
                                    | Error err ->
                                        return
                                            Error(
                                                MidRunFault(
                                                    "<choose>",
                                                    "<choose>",
                                                    StepFailure.ArgumentBindingFailed err,
                                                    state
                                                )
                                            )
                                    | Ok(JBool true) ->
                                        let! branchRes = runSteps branchEnclosing state whenTrue

                                        match branchRes with
                                        | Error abort -> return Error abort
                                        | Ok afterBranch -> return! runSteps enclosingTaint afterBranch rest
                                    | Ok(JBool false) ->
                                        let! branchRes = runSteps branchEnclosing state whenFalse

                                        match branchRes with
                                        | Error abort -> return Error abort
                                        | Ok afterBranch -> return! runSteps enclosingTaint afterBranch rest
                                    | Ok other ->
                                        return
                                            Error(
                                                MidRunFault(
                                                    "<choose>",
                                                    "<choose>",
                                                    StepFailure.ArgumentBindingFailed
                                                        $"Choose condition evaluated to non-boolean {JVal.kindName other}",
                                                    state
                                                )
                                            )
                        }

                    let scheduledSteps =
                        if context.Budget.MaxReadConcurrency > 1 then
                            groupConcurrentReadWaves vocabulary.Methods plan.Steps
                        else
                            plan.Steps

                    let initialState: ExecutionState = {
                        Bindings = Map.empty
                        StepTaints = Map.empty
                        ExecutedSteps = []
                        WindowCounters = context.WindowCounters
                        VerifiedGrant = initialVerifiedGrant
                        ConsumedGrantNonce = initialConsumedNonce
                        HasCommittedMutation = false
                        Compensations = []
                    }

                    let! runResult = runSteps Set.empty initialState scheduledSteps

                    match runResult with
                    | Error(DynamicApprovalPause(gatedSteps, stateAtPause)) ->
                        return
                            PlanOutcome.NeedsApproval {
                                PlanDigest = digest
                                PolicyHash = policyHash
                                GatedSteps = gatedSteps
                                Footprint = fp
                                UpdatedCounters = stateAtPause.WindowCounters
                                ConsumedGrantNonce = stateAtPause.ConsumedGrantNonce
                            }
                    | Error(DynamicPreMutationRefusal refusal) -> return PlanOutcome.Refused refusal
                    | Error(MidRunFault(failedStepId, failedMethod, failure, stateAtFault)) ->
                        let! receipts = runCompensations invoker stateAtFault.Compensations

                        return
                            PlanOutcome.Faulted {
                                FailedStepId = failedStepId
                                FailedMethod = failedMethod
                                Failure = failure
                                ExecutedSteps = stateAtFault.ExecutedSteps
                                Compensations = receipts
                                PlanDigest = digest
                                UpdatedCounters = stateAtFault.WindowCounters
                                ConsumedGrantNonce = stateAtFault.ConsumedGrantNonce
                            }
                    | Ok finalState ->
                        let projectedResult =
                            (Ok [], plan.Outputs)
                            ||> List.fold (fun acc (outName, expr) ->
                                match acc with
                                | Error e -> Error e
                                | Ok fields ->
                                    resolveRequiredExpr vocabulary.PlanIdl finalState.Bindings expr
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
                                    UpdatedCounters = finalState.WindowCounters
                                    ConsumedGrantNonce = finalState.ConsumedGrantNonce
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
                                    ConsumedGrantNonce = finalState.ConsumedGrantNonce
                                    Footprint = fp
                                }
        }

    /// Validate, budget-check, policy-gate (composing an optional tighten-only `secondaryGate` on concrete step
    /// arguments and verifying at most one atomic `ApprovalGrant` statically or dynamically), and execute `plan` in a
    /// single turn with zero raw intermediate payload exposure.
    let executeWithSecondary
        (secondaryGate: PolicyRequest -> PolicyVerdict)
        (vocabulary: ContractVocabulary)
        (invoker: RpcInvoker)
        (context: PlanExecutionContext)
        (plan: RpcPlan)
        : Async<PlanOutcome> =
        executeCore (Some secondaryGate) vocabulary invoker context plan

    /// Validate, budget-check, policy-gate (verifying at most one atomic `ApprovalGrant` when `NeedsApproval`), and
    /// execute `plan` in a single turn with zero raw intermediate payload exposure.
    let execute
        (vocabulary: ContractVocabulary)
        (invoker: RpcInvoker)
        (context: PlanExecutionContext)
        (plan: RpcPlan)
        : Async<PlanOutcome> =
        executeCore None vocabulary invoker context plan
