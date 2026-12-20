// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Program

open System
open Fuaran.Core
open Fuaran.Policy
open Fuaran.Program.Bounded
open Fuaran.RPC

/// Pre-execution plan validation, worst-case `Budget` footprint evaluation, canonical plan digesting, and atomic
/// `Fuaran.Policy.ApprovalGrant` verification.
[<RequireQualifiedAccess>]
module PlanGate =

    /// Domain separator bound into every canonical zero-loop RPC plan digest.
    [<Literal>]
    let PlanDigestDomainSeparator = "fuaran-core-v1\u0000"

    let rec internal reachableInvocations (steps: PlanStep list) : RpcInvocation list =
        steps
        |> List.collect (fun step ->
            match step with
            | PlanStep.Call inv -> [ inv ]
            | PlanStep.ParallelReads invs -> invs
            | PlanStep.Choose(_, whenTrue, whenFalse) -> reachableInvocations whenTrue @ reachableInvocations whenFalse)

    let private classifyUndoPosture (methods: Map<string, MethodEntry>) (steps: PlanStep list) : PlanUndoPosture =
        let mutating =
            reachableInvocations steps
            |> List.choose (fun inv ->
                methods
                |> Map.tryFind inv.Method
                |> Option.bind (fun entry ->
                    if entry.HostEffect = HostEffect.WritesHost then
                        Some(inv, entry)
                    else
                        None))

        if mutating.IsEmpty then
            PlanUndoPosture.Reversible
        else
            match mutating |> List.tryFind (fun (_, entry) -> entry.Compensation.IsNone) with
            | Some(inv, entry) -> PlanUndoPosture.OneWay(inv.StepId, entry.Name)
            | None -> PlanUndoPosture.Compensable

    /// Validate a `RpcPlan` against `vocabulary`, checking step ids, method existence, required/declared arguments,
    /// literal schemas, acyclic dataflow-hole scoping, static hole field-path types, and non-mutating parallel reads.
    let validate (vocabulary: ContractVocabulary) (plan: RpcPlan) : Result<PlanAction, PlanValidationFault list> =
        ProgramProjector.lowerPlanAction vocabulary plan

    /// Compute the static worst-case step, call, mutation, egress, quantity, demanded, and undo footprint of `plan`.
    let footprint (vocabulary: ContractVocabulary) (plan: RpcPlan) : Result<PlanFootprint, PlanValidationFault list> =
        validate vocabulary plan
        |> Result.map (fun lowered ->
            let stepsCost = Budget.actionCascadeCost vocabulary.Witness lowered

            let callsCost =
                Budget.quantityCost vocabulary.Witness "rpc.calls" Unit.dimensionless lowered

            let mutationsCost =
                Budget.quantityCost vocabulary.Witness "rpc.mutations" Unit.dimensionless lowered

            let egressCost =
                Budget.quantityCost vocabulary.Witness "rpc.egress" Unit.dimensionless lowered

            let customQuantities =
                Budget.declaredQuantities vocabulary.Witness lowered
                |> List.filter (fun (name, _) ->
                    name <> "rpc.calls" && name <> "rpc.mutations" && name <> "rpc.egress")
                |> List.map (fun (name, unit) -> name, unit, Budget.quantityCost vocabulary.Witness name unit lowered)

            let demanded = Demanded.ofAction vocabulary.Witness lowered
            let undoPosture = classifyUndoPosture vocabulary.Methods plan.Steps

            {
                WorstCaseSteps = stepsCost
                WorstCaseCalls = callsCost
                WorstCaseMutations = mutationsCost
                WorstCaseEgress = egressCost
                WorstCaseQuantities = customQuantities
                Demanded = demanded
                UndoPosture = undoPosture
            })

    /// Compute the domain-separated `sha256:` whole-plan digest binding contract identities, policy hash, principal,
    /// resource, and canonical plan structure.
    let planDigest
        (vocabulary: ContractVocabulary)
        (policyHash: PolicyHash)
        (principal: EntityRef)
        (resource: EntityRef)
        (plan: RpcPlan)
        : Result<string, string> =
        let preimageObj =
            JObj [
                "contracts", JArr(vocabulary.ContractIdentities |> List.map JStr)
                "plan", PlanSchema.encodePlan plan
                "policyHash", JStr(PolicyHash.value policyHash)
                "principal", PolicyCodec.encodeEntityRef principal
                "resource", PolicyCodec.encodeEntityRef resource
            ]

        Canonical.tryWrite Rendering.CrossHost preimageObj
        |> Result.bind (fun canonicalJson ->
            match Hash.trySha256Hex (PlanDigestDomainSeparator + canonicalJson) with
            | Ok hex -> Ok("sha256:" + hex)
            | Error ill -> Error("ill-formed UTF-16 at index " + string ill.Index))

    let private checkBudgetCeilings
        (vocabulary: ContractVocabulary)
        (budget: PlanBudget)
        (fp: PlanFootprint)
        : Result<unit, PlanRefusal> =
        if fp.WorstCaseSteps > budget.MaxSteps then
            Error(
                PlanRefusal.OverBudget(
                    $"worst-case steps ({fp.WorstCaseSteps}) exceed MaxSteps ({budget.MaxSteps})",
                    fp
                )
            )
        elif fp.WorstCaseCalls > budget.MaxCalls then
            Error(
                PlanRefusal.OverBudget(
                    $"worst-case calls ({fp.WorstCaseCalls}) exceed MaxCalls ({budget.MaxCalls})",
                    fp
                )
            )
        elif fp.WorstCaseMutations > budget.MaxMutations then
            Error(
                PlanRefusal.OverBudget(
                    $"worst-case mutations ({fp.WorstCaseMutations}) exceed MaxMutations ({budget.MaxMutations})",
                    fp
                )
            )
        elif fp.WorstCaseEgress > budget.MaxEgress then
            Error(
                PlanRefusal.OverBudget(
                    $"worst-case egress calls ({fp.WorstCaseEgress}) exceed MaxEgress ({budget.MaxEgress})",
                    fp
                )
            )
        elif budget.QuantityCeilings.IsEmpty then
            Ok()
        else
            let registeredEffects =
                vocabulary.Methods |> Map.toList |> List.map (fun (_, e) -> e.EffectKind)

            let coverage =
                HostCoverage.nothing
                |> HostCoverage.withEffects registeredEffects
                |> HostCoverage.permissive
                |> HostCoverage.withQuantityCeilings budget.QuantityCeilings

            let quantityFindings =
                Demanded.checkProjection coverage fp.Demanded
                |> List.choose (fun finding ->
                    match finding with
                    | CoverageFinding.QuantityOverCeiling(name, unit, worst, ceiling) ->
                        Some $"quantity '{name}' ({unit}) worst-case {worst} exceeds ceiling {ceiling}"
                    | CoverageFinding.QuantityUnitMismatch(name, demandedUnit, declaredUnit) ->
                        Some
                            $"quantity '{name}' unit mismatch: plan demands '{demandedUnit}', ceiling declares '{declaredUnit}'"
                    | _ -> None)

            match quantityFindings with
            | [] -> Ok()
            | detail :: _ -> Error(PlanRefusal.OverBudget(detail, fp))

    let private filterDynamicHoleClauses
        (holeArgs: Set<string>)
        (policy: PolicyDocument)
        (actionId: string)
        : PolicyDocument =
        if holeArgs.IsEmpty then
            policy
        else
            let keepClause (clause: PolicyClause) : bool =
                match clause with
                | PolicyClause.AllowList(arg, _)
                | PolicyClause.DenyList(arg, _)
                | PolicyClause.AllowPrefix(arg, _)
                | PolicyClause.AtMost(arg, _)
                | PolicyClause.AtLeast(arg, _)
                | PolicyClause.Required arg
                | PolicyClause.QuantityPerWindow(_, arg, _, _) -> not (holeArgs.Contains arg)
                | PolicyClause.ByteCeiling _
                | PolicyClause.Destination _
                | PolicyClause.CountPerWindow _
                | PolicyClause.MinDwell _
                | PolicyClause.Label _ -> true

            {
                policy with
                    Actions =
                        policy.Actions
                        |> List.map (fun ap ->
                            if ap.ActionId = actionId then
                                {
                                    ap with
                                        Clauses = ap.Clauses |> List.filter keepClause
                                }
                            else
                                ap)
            }

    /// Pre-evaluate structural validity, `PlanBudget` ceilings, and whole-plan `Fuaran.Policy` verdict before step 1.
    let evaluatePolicy
        (vocabulary: ContractVocabulary)
        (context: PlanExecutionContext)
        (plan: RpcPlan)
        : Result<PlanFootprint * PlanGateVerdict, PlanRefusal> =
        match footprint vocabulary plan with
        | Error faults -> Error(PlanRefusal.Validation faults)
        | Ok fp ->
            match checkBudgetCeilings vocabulary context.Budget fp with
            | Error budgetRefusal -> Error budgetRefusal
            | Ok() ->
                match PolicyCodec.normalizeDocument context.Policy with
                | Error reason ->
                    let zeroHash =
                        match PolicyHash.tryParse ("fuaran-policy-sha256-v1:" + String.replicate 64 "0") with
                        | Ok h -> h
                        | Error _ -> failwith "unreachable fallback policy hash"

                    Error(
                        PlanRefusal.PolicyDenied(
                            "<policy>",
                            "<policy>",
                            {
                                Code = "policy-invalid"
                                Message = "Invalid policy document: " + reason
                                Alternatives = []
                            },
                            zeroHash
                        )
                    )
                | Ok normPolicy ->
                    match PolicyCodec.contentHash normPolicy with
                    | Error reason ->
                        let zeroHash =
                            match PolicyHash.tryParse ("fuaran-policy-sha256-v1:" + String.replicate 64 "0") with
                            | Ok h -> h
                            | Error _ -> failwith "unreachable fallback policy hash"

                        Error(
                            PlanRefusal.PolicyDenied(
                                "<policy>",
                                "<policy>",
                                {
                                    Code = "policy-unencodable"
                                    Message = reason
                                    Alternatives = []
                                },
                                zeroHash
                            )
                        )
                    | Ok policyHash ->
                        match planDigest vocabulary policyHash context.Principal context.Resource plan with
                        | Error reason ->
                            Error(
                                PlanRefusal.PolicyDenied(
                                    "<plan>",
                                    "<plan>",
                                    {
                                        Code = "plan-unencodable"
                                        Message = reason
                                        Alternatives = []
                                    },
                                    policyHash
                                )
                            )
                        | Ok digest ->
                            let invocations = reachableInvocations plan.Steps

                            let stepEvaluation =
                                (Ok(context.WindowCounters, []), invocations)
                                ||> List.fold (fun state inv ->
                                    match state with
                                    | Error denied -> Error denied
                                    | Ok(counters, gatedAcc) ->
                                        let entry = vocabulary.Methods.[inv.Method]

                                        let literalFields, holeNames =
                                            inv.Arguments
                                            |> Map.toList
                                            |> List.fold
                                                (fun (lits, holes) (k, expr) ->
                                                    match expr with
                                                    | ValueExpr.Literal v -> (k, v) :: lits, holes
                                                    | ValueExpr.Hole _ -> lits, Set.add k holes)
                                                ([], Set.empty)

                                        let argsObj =
                                            JObj(
                                                literalFields
                                                |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
                                            )

                                        let payloadLen = (Canonical.write Rendering.CrossHost argsObj).Length

                                        let req: PolicyRequest = {
                                            Principal = context.Principal
                                            Action = {
                                                Id = entry.Name
                                                Classes = entry.ActionClasses
                                            }
                                            Resource = context.Resource
                                            Context = {
                                                Arguments = argsObj
                                                Destination = entry.Destination
                                                PayloadBytes = payloadLen
                                                Now = context.Now
                                                ProgramAuthor = AnswerTrust.toProgramAuthor entry.AnswerTrust
                                            }
                                            WindowCounters = counters
                                            Grant = None
                                            ConsumedGrantIds = context.ConsumedGrantIds
                                        }

                                        let prePolicy = filterDynamicHoleClauses holeNames normPolicy entry.Name
                                        let evalResult = PolicyEvaluator.evaluateWithCounters prePolicy req

                                        match evalResult.Verdict with
                                        | PolicyVerdict.Allow -> Ok(evalResult.UpdatedCounters, gatedAcc)
                                        | PolicyVerdict.NeedsApproval _ -> Ok(counters, gatedAcc @ [ inv.StepId ])
                                        | PolicyVerdict.Deny guidance -> Error(inv.StepId, entry.Name, guidance))

                            match stepEvaluation with
                            | Error(deniedStepId, deniedMethod, guidance) ->
                                Error(PlanRefusal.PolicyDenied(deniedStepId, deniedMethod, guidance, policyHash))
                            | Ok(updatedCounters, []) ->
                                Ok(fp, PlanGateVerdict.Allow(policyHash, digest, updatedCounters))
                            | Ok(_, gatedSteps) ->
                                Ok(fp, PlanGateVerdict.NeedsApproval(digest, policyHash, List.distinct gatedSteps))

    /// Verify a presented single atomic `ApprovalGrant` against the whole-plan `planDigest` and `policyHash`,
    /// refusing worker/issuer keys, tampered plan digests, mismatched policy/scope, expired windows, replayed nonces,
    /// and self-approvals.
    let internal verifyAtomicGrant
        (vocabulary: ContractVocabulary)
        (context: PlanExecutionContext)
        (plan: RpcPlan)
        (planDigest: string)
        (policyHash: PolicyHash)
        (grant: ApprovalGrant)
        (verifier: GrantVerifierContext)
        : Result<VerifiedApprovalGrant * EntityRef option, PlanRefusal> =
        let expected: ApprovalGrantExpectation = {
            RequestDigest = planDigest
            PolicyHash = PolicyHash.value policyHash
            Scope = verifier.ExpectedScope
            Now = verifier.Now
            MaxSkew = verifier.MaxSkew
            NonceObserved = fun nonce -> context.ConsumedGrantIds.Contains nonce || verifier.NonceObserved nonce
        }

        match CapabilityEnvelopes.verifyGrant verifier.KeyLookup verifier.VerifySignature expected grant with
        | GrantVerificationResult.Refused reason -> Error(PlanRefusal.GrantRefused(reason, planDigest))
        | GrantVerificationResult.Verified verified ->
            let approverOpt = verifier.ResolveApprover verified.ApproverKeyId

            let forbiddenEntities =
                let authors =
                    reachableInvocations plan.Steps
                    |> List.choose (fun inv ->
                        vocabulary.Methods
                        |> Map.tryFind inv.Method
                        |> Option.bind (fun entry -> AnswerTrust.toProgramAuthor entry.AnswerTrust))

                context.Principal :: authors

            match approverOpt with
            | Some approver when List.contains approver forbiddenEntities ->
                Error(PlanRefusal.SelfApprovalRefused(approver, planDigest))
            | _ -> Ok(verified, approverOpt)
