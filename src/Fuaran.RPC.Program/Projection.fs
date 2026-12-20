// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Program

open System
open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.Policy
open Fuaran.Program.Bounded
open Fuaran.Program.Runtime
open Fuaran.RPC

/// Internal IDL type-path navigation and plan lowering helpers shared across projection, validation, and execution.
module internal PlanSchema =

    let sortStringsOrdinal (items: string seq) : string list =
        items
        |> Seq.distinct
        |> List.ofSeq
        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))

    /// Navigate a field path through a declared `IdlType` in `idl`, resolving record fields at each segment.
    let rec resolveTypePath (idl: Idl) (rootType: IdlType) (path: string list) : Result<IdlType, string> =
        match path with
        | [] -> Ok rootType
        | segment :: rest ->
            match rootType with
            | TJson -> Ok TJson
            | TRecord(recordName, typeArgs) ->
                match idl.Records |> List.tryFind (fun r -> r.Name = recordName) with
                | None -> Error $"record '{recordName}' is not declared in the vocabulary"
                | Some record ->
                    if record.Params.Length <> typeArgs.Length then
                        Error
                            $"record '{recordName}' expects {record.Params.Length} type argument(s), got {typeArgs.Length}"
                    else
                        let bindings = List.zip record.Params typeArgs |> Map.ofList

                        let rec substitute (t: IdlType) : IdlType =
                            match t with
                            | TVar v -> bindings |> Map.tryFind v |> Option.defaultValue t
                            | TList item -> TList(substitute item)
                            | TSet item -> TSet(substitute item)
                            | TMap value -> TMap(substitute value)
                            | TKeyedMap(k, v) -> TKeyedMap(substitute k, substitute v)
                            | TTuple items -> TTuple(items |> List.map substitute)
                            | TRecord(n, args) -> TRecord(n, args |> List.map substitute)
                            | TUnion(n, args) -> TUnion(n, args |> List.map substitute)
                            | other -> other

                        match record.Fields |> List.tryFind (fun f -> f.Name = segment) with
                        | None -> Error $"record '{recordName}' declares no field '{segment}'"
                        | Some field ->
                            let fieldType = substitute field.Type

                            if field.Opt = Optionality.Optional && not rest.IsEmpty then
                                Error
                                    $"field '{segment}' of record '{recordName}' is optional and cannot be dereferenced further"
                            else
                                resolveTypePath idl fieldType rest
            | other ->
                let rendered =
                    ContractProjection.typeText other |> Option.defaultValue (sprintf "%A" other)

                Error $"cannot select field '{segment}' from non-record type {rendered}"

    /// Check whether a producer `IdlType` can flow into a consumer `IdlType`.
    let typesCompatible (producer: IdlType) (consumer: IdlType) : bool = consumer = TJson || producer = consumer

    /// Navigate a runtime `JVal` along `path`.
    let rec readJsonPath (value: JVal) (path: string list) : Result<JVal, string> =
        match path with
        | [] -> Ok value
        | segment :: rest ->
            match value with
            | JObj fields ->
                match fields |> List.tryFind (fun (k, _) -> k = segment) with
                | Some(_, child) -> readJsonPath child rest
                | None -> Error $"missing field '{segment}' in step value"
            | _ -> Error $"cannot read field '{segment}' from non-object value ({JVal.kindName value})"

    /// Encode a `ValueExpr` canonically as `JVal`.
    let encodeValueExpr (expr: ValueExpr) : JVal =
        match expr with
        | ValueExpr.Literal v -> Canonical.typed "Literal" [ "value", v ]
        | ValueExpr.Hole(stepId, path) ->
            Canonical.typed "Hole" [ "path", JArr(path |> List.map JStr); "stepId", JStr stepId ]

    /// Encode an `RpcInvocation` canonically as `JVal`.
    let encodeInvocation (inv: RpcInvocation) : JVal =
        let args =
            inv.Arguments
            |> Map.toList
            |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
            |> List.map (fun (k, v) -> k, encodeValueExpr v)

        JObj [ "arguments", JObj args; "method", JStr inv.Method; "stepId", JStr inv.StepId ]

    /// Encode a `PlanStep` canonically as `JVal`.
    let rec encodePlanStep (step: PlanStep) : JVal =
        match step with
        | PlanStep.Call inv -> Canonical.typed "Call" [ "invocation", encodeInvocation inv ]
        | PlanStep.ParallelReads invs ->
            Canonical.typed "ParallelReads" [ "invocations", JArr(invs |> List.map encodeInvocation) ]
        | PlanStep.Choose(cond, whenTrue, whenFalse) ->
            Canonical.typed "Choose" [
                "condition", encodeValueExpr cond
                "whenFalse", JArr(whenFalse |> List.map encodePlanStep)
                "whenTrue", JArr(whenTrue |> List.map encodePlanStep)
            ]

    /// Encode a `RpcPlan` canonically as `JVal`.
    let encodePlan (plan: RpcPlan) : JVal =
        let outputs =
            plan.Outputs
            |> List.map (fun (name, expr) -> JObj [ "name", JStr name; "value", encodeValueExpr expr ])

        JObj [
            "outputs", JArr outputs
            "steps", JArr(plan.Steps |> List.map encodePlanStep)
        ]

    /// Encode a `PlanAction` canonically as `JVal`.
    let rec encodePlanAction (action: PlanAction) : JVal =
        match action with
        | PlanAction.Sequence xs -> Canonical.typed "Sequence" [ "members", JArr(xs |> List.map encodePlanAction) ]
        | PlanAction.Assign(key, expr) -> Canonical.typed "Assign" [ "expr", encodeValueExpr expr; "key", JStr key ]
        | PlanAction.Choose(cond, t, f) ->
            Canonical.typed "Choose" [
                "condition", encodeValueExpr cond
                "whenFalse", encodePlanAction f
                "whenTrue", encodePlanAction t
            ]
        | PlanAction.Invoke(inv, _) -> Canonical.typed "Invoke" [ "invocation", encodeInvocation inv ]

    /// Validate a `RpcPlan` against a `Methods` map and `PlanIdl`, returning the lowered `PlanAction` or all faults.
    let validateAndLower
        (idl: Idl)
        (methods: Map<string, MethodEntry>)
        (plan: RpcPlan)
        : Result<PlanAction, PlanValidationFault list> =
        let faults = ResizeArray<PlanValidationFault>()
        let seenStepIds = System.Collections.Generic.HashSet<string>()

        let checkExprType
            (consumerStepId: string)
            (argumentName: string)
            (inScope: Map<string, IdlType option>)
            (expectedType: IdlType)
            (expr: ValueExpr)
            : JVal option =
            match expr with
            | ValueExpr.Literal lit -> Some lit
            | ValueExpr.Hole(refStepId, path) ->
                match inScope |> Map.tryFind refStepId with
                | None ->
                    faults.Add(PlanValidationFault.UnboundHoleStep(consumerStepId, refStepId))
                    None
                | Some None ->
                    faults.Add(
                        PlanValidationFault.HoleTypeMismatch(
                            consumerStepId,
                            argumentName,
                            refStepId,
                            $"referenced step '{refStepId}' produces no result value"
                        )
                    )

                    None
                | Some(Some prodType) ->
                    match resolveTypePath idl prodType path with
                    | Error reason ->
                        faults.Add(
                            PlanValidationFault.HoleTypeMismatch(consumerStepId, argumentName, refStepId, reason)
                        )
                    | Ok resolvedType ->
                        if not (typesCompatible resolvedType expectedType) then
                            let gotText =
                                ContractProjection.typeText resolvedType
                                |> Option.defaultValue (sprintf "%A" resolvedType)

                            let expText =
                                ContractProjection.typeText expectedType
                                |> Option.defaultValue (sprintf "%A" expectedType)

                            faults.Add(
                                PlanValidationFault.HoleTypeMismatch(
                                    consumerStepId,
                                    argumentName,
                                    refStepId,
                                    $"hole resolves to {gotText}, expected {expText}"
                                )
                            )

                    None

        /// Synthesize a dummy schema-valid `JVal` for an `IdlArgument` used only when checking sibling literal arguments via `Request.ofJson`.
        let rec sampleJsonForType (depth: int) (t: IdlType) (cOpt: ArgumentConstraint option) : JVal option =
            if depth > 12 then
                None
            else
                match t, cOpt with
                | TStr, Some(ArgumentConstraint.LengthBetween(lo, _)) -> Some(JStr(String.replicate (max lo 0) "a"))
                | TStr, _ -> Some(JStr "a")
                | TInt, Some(ArgumentConstraint.IntBetween(lo, _)) -> Some(JInt lo)
                | TInt, _ -> Some(JInt 1)
                | TFloat, Some(ArgumentConstraint.FloatBetween(lo, _)) -> Some(JFloat lo)
                | TFloat, _ -> Some(JFloat 1.0)
                | TBool, _ -> Some(JBool true)
                | TInt64, _ -> Some(JStr "1")
                | TDecimal, _ -> Some(JStr "1")
                | TBytes, _ -> Some(JStr "")
                | TEnum enumName, _ ->
                    idl.Enums
                    |> List.tryFind (fun e -> e.Name = enumName)
                    |> Option.bind (fun e -> e.WireCases |> List.tryHead |> Option.map JStr)
                | TList _, _
                | TSet _, _ -> Some(JArr [])
                | TMap _, _ -> Some(JObj [])
                | TJson, _ -> Some(JObj [])
                | TTuple items, _ ->
                    let sampled =
                        items |> List.choose (fun item -> sampleJsonForType (depth + 1) item None)

                    if sampled.Length = items.Length then
                        Some(JArr sampled)
                    else
                        None
                | TRecord(recName, _), _ ->
                    match idl.Records |> List.tryFind (fun r -> r.Name = recName) with
                    | None -> None
                    | Some recDecl ->
                        let reqFields =
                            recDecl.Fields |> List.filter (fun f -> f.Opt = Optionality.Required)

                        let built =
                            reqFields
                            |> List.choose (fun f ->
                                sampleJsonForType (depth + 1) f.Type None |> Option.map (fun v -> f.Name, v))

                        if built.Length = reqFields.Length then
                            Some(JObj built)
                        else
                            None
                | TUnion(uName, _), _ ->
                    match idl.Unions |> List.tryFind (fun u -> u.Name = uName) with
                    | None -> None
                    | Some uDecl ->
                        uDecl.Cases
                        |> List.tryPick (fun c ->
                            let reqFields = c.Fields |> List.filter (fun f -> f.Opt = Optionality.Required)

                            let built =
                                reqFields
                                |> List.choose (fun f ->
                                    sampleJsonForType (depth + 1) f.Type None |> Option.map (fun v -> f.Name, v))

                            if built.Length = reqFields.Length then
                                Some(JObj(("$type", JStr(uDecl.WireTagOf c.Tag)) :: built))
                            else
                                None)
                | _ -> None

        let checkInvocation
            (inScope: Map<string, IdlType option>)
            (inv: RpcInvocation)
            : (PlanAction * (string * IdlType option)) option =
            if String.IsNullOrWhiteSpace inv.StepId then
                faults.Add PlanValidationFault.EmptyStepId
            elif not (seenStepIds.Add inv.StepId) then
                faults.Add(PlanValidationFault.DuplicateStepId inv.StepId)

            match methods |> Map.tryFind inv.Method with
            | None ->
                faults.Add(PlanValidationFault.UnknownMethod(inv.StepId, inv.Method))
                None
            | Some entry ->
                let declaredArgs = entry.Descriptor.Method.Arguments
                let declaredMap = declaredArgs |> List.map (fun a -> a.Name, a) |> Map.ofList

                let missingRequired =
                    declaredArgs
                    |> List.filter (fun a -> a.Opt = Optionality.Required && not (inv.Arguments.ContainsKey a.Name))
                    |> List.map _.Name

                if not missingRequired.IsEmpty then
                    faults.Add(PlanValidationFault.MissingRequiredArguments(inv.StepId, inv.Method, missingRequired))

                let unknownSupplied =
                    inv.Arguments
                    |> Map.toList
                    |> List.map fst
                    |> List.filter (fun k -> not (declaredMap.ContainsKey k))

                if not unknownSupplied.IsEmpty then
                    faults.Add(PlanValidationFault.UnknownArguments(inv.StepId, inv.Method, unknownSupplied))

                let literalPairs = ResizeArray<string * JVal>()

                let mutable canValidateRequestWhole =
                    missingRequired.IsEmpty && unknownSupplied.IsEmpty

                for arg in declaredArgs do
                    match inv.Arguments |> Map.tryFind arg.Name with
                    | None -> ()
                    | Some expr ->
                        match checkExprType inv.StepId arg.Name inScope arg.Type expr with
                        | Some lit -> literalPairs.Add(arg.Name, lit)
                        | None ->
                            match sampleJsonForType 0 arg.Type arg.Constraint with
                            | Some sample -> literalPairs.Add(arg.Name, sample)
                            | None -> canValidateRequestWhole <- false

                let hasLiteral =
                    inv.Arguments
                    |> Map.exists (fun _ v ->
                        match v with
                        | ValueExpr.Literal _ -> true
                        | ValueExpr.Hole _ -> false)

                if hasLiteral && canValidateRequestWhole then
                    match Request.ofJson entry.Descriptor (JObj(List.ofSeq literalPairs)) with
                    | Ok admitted ->
                        match Request.write entry.Descriptor admitted with
                        | Ok _ -> ()
                        | Error reason ->
                            faults.Add(PlanValidationFault.InvalidLiteralArgument(inv.StepId, inv.Method, reason))
                    | Error decodeErr ->
                        faults.Add(
                            PlanValidationFault.InvalidLiteralArgument(
                                inv.StepId,
                                inv.Method,
                                DecodeError.render decodeErr
                            )
                        )

                let leafDecl: LeafDeclaration = {
                    LeafDeclaration.none with
                        EffectKinds = [ entry.EffectKind ]
                        HostCalls = [
                            {
                                Channel = Demanded.CallChannel
                                Name = entry.Name
                            }
                        ]
                        Quantities = entry.Quantities
                }

                Some(PlanAction.Invoke(inv, leafDecl), (inv.StepId, entry.Descriptor.Method.Result))

        let rec checkSteps
            (inScope: Map<string, IdlType option>)
            (steps: PlanStep list)
            : PlanAction list * Map<string, IdlType option> =
            steps
            |> List.fold
                (fun (accActions, scope) step ->
                    match step with
                    | PlanStep.Call inv ->
                        match checkInvocation scope inv with
                        | Some(act, (sid, resType)) -> accActions @ [ act ], Map.add sid resType scope
                        | None -> accActions, scope
                    | PlanStep.ParallelReads invs ->
                        if invs.IsEmpty then
                            faults.Add(
                                PlanValidationFault.InvalidParallelReads
                                    "ParallelReads must contain at least one invocation"
                            )

                            accActions, scope
                        else
                            // Every member of ParallelReads resolves holes against `scope` BEFORE the group (no sibling dependencies)
                            let memberResults =
                                invs
                                |> List.map (fun inv ->
                                    match methods |> Map.tryFind inv.Method with
                                    | Some entry when entry.HostEffect = HostEffect.WritesHost ->
                                        faults.Add(
                                            PlanValidationFault.InvalidParallelReads
                                                $"ParallelReads step '{inv.StepId}' invokes mutating method '{inv.Method}'"
                                        )
                                    | _ -> ()

                                    checkInvocation scope inv)

                            let actions = memberResults |> List.choose (Option.map fst)

                            let nextScope =
                                memberResults
                                |> List.choose (Option.map snd)
                                |> List.fold (fun s (sid, rt) -> Map.add sid rt s) scope

                            accActions @ [ PlanAction.Sequence actions ], nextScope
                    | PlanStep.Choose(cond, whenTrue, whenFalse) ->
                        match cond with
                        | ValueExpr.Literal(JBool _) -> ()
                        | ValueExpr.Literal other ->
                            faults.Add(
                                PlanValidationFault.NonBooleanCondition
                                    $"Choose condition literal must be boolean, got {JVal.kindName other}"
                            )
                        | ValueExpr.Hole(refStepId, path) ->
                            match scope |> Map.tryFind refStepId with
                            | None -> faults.Add(PlanValidationFault.UnboundHoleStep("<choose>", refStepId))
                            | Some None ->
                                faults.Add(
                                    PlanValidationFault.NonBooleanCondition
                                        $"Choose condition references void step '{refStepId}'"
                                )
                            | Some(Some prodType) ->
                                match resolveTypePath idl prodType path with
                                | Error reason -> faults.Add(PlanValidationFault.NonBooleanCondition reason)
                                | Ok TBool -> ()
                                | Ok other ->
                                    let rendered =
                                        ContractProjection.typeText other |> Option.defaultValue (sprintf "%A" other)

                                    faults.Add(
                                        PlanValidationFault.NonBooleanCondition
                                            $"Choose condition hole resolves to {rendered}, expected boolean"
                                    )

                        let trueActions, trueScope = checkSteps scope whenTrue
                        let falseActions, falseScope = checkSteps scope whenFalse

                        // Only steps present in BOTH arms with matching result types remain in scope after Choose;
                        // steps before Choose remain in scope.
                        let mergedAfter =
                            trueScope
                            |> Map.filter (fun k v -> scope.ContainsKey k || (falseScope |> Map.tryFind k = Some v))

                        let act =
                            PlanAction.Choose(cond, PlanAction.Sequence trueActions, PlanAction.Sequence falseActions)

                        accActions @ [ act ], mergedAfter)
                ([], inScope)

        let loweredSteps, finalScope = checkSteps Map.empty plan.Steps

        let seenOutputs = System.Collections.Generic.HashSet<string>()

        let outputAssigns =
            plan.Outputs
            |> List.map (fun (outName, expr) ->
                if String.IsNullOrWhiteSpace outName then
                    faults.Add(PlanValidationFault.InvalidOutputProjection(outName, "output field name is empty"))
                elif not (seenOutputs.Add outName) then
                    faults.Add(
                        PlanValidationFault.InvalidOutputProjection(outName, $"duplicate output field '{outName}'")
                    )

                match expr with
                | ValueExpr.Literal _ -> ()
                | ValueExpr.Hole(refStepId, path) ->
                    match finalScope |> Map.tryFind refStepId with
                    | None ->
                        faults.Add(
                            PlanValidationFault.InvalidOutputProjection(
                                outName,
                                $"output '{outName}' references unknown or out-of-scope step '{refStepId}'"
                            )
                        )
                    | Some None ->
                        faults.Add(
                            PlanValidationFault.InvalidOutputProjection(
                                outName,
                                $"output '{outName}' references void step '{refStepId}'"
                            )
                        )
                    | Some(Some prodType) ->
                        match resolveTypePath idl prodType path with
                        | Error reason -> faults.Add(PlanValidationFault.InvalidOutputProjection(outName, reason))
                        | Ok _ -> ()

                PlanAction.Assign("out." + outName, expr))

        if faults.Count > 0 then
            Error(List.ofSeq faults)
        else
            Ok(PlanAction.Sequence(loweredSteps @ outputAssigns))

/// Deterministic projection of a `Fuaran.RPC` contract set into a closed `Fuaran.Program.Bounded` witness and
/// companion `Fuaran.Core.Idl` plan schema.
[<RequireQualifiedAccess>]
module ProgramProjector =

    /// Namespace prefix under which every RPC method's effect kind is registered.
    [<Literal>]
    let EffectPrefix = "fuaran.rpc/"

    [<Literal>]
    let private ReservedStorePrefix = "__fuaran_reserved."

    let private destinationLabel (dest: RequestDestination) : string option =
        match dest with
        | RequestDestination.Absent -> None
        | RequestDestination.Local -> Some "local"
        | RequestDestination.Remote host -> Some host
        | RequestDestination.NonNetwork scheme -> Some("non-network:" + scheme)
        | RequestDestination.Rejected -> Some "rejected"

    let private reqField (name: string) (t: IdlType) : IdlField = {
        Name = name
        Type = t
        Opt = Optionality.Required
        Aliases = []
        Presence = None
        Annotations = Annotations.Empty
        Keyed = false
    }

    let private optField (name: string) (t: IdlType) : IdlField = {
        Name = name
        Type = t
        Opt = Optionality.Optional
        Aliases = []
        Presence = None
        Annotations = Annotations.Empty
        Keyed = false
    }

    let private buildPlanIdl
        (harden: HardenPolicy)
        (enums: IdlEnum list)
        (unions: IdlUnion list)
        (records: IdlRecord list)
        (defaults: IdlDefault list)
        (entries: MethodEntry list)
        : Result<Idl * CheckedIdl, ProjectionFault> =
        let reservedNames =
            set [
                "RpcHoleOrLiteral"
                "RpcCall"
                "RpcInvocationNode"
                "RpcPlanStep"
                "RpcOutputBinding"
                "RpcPlan"
            ]

        let existingNames =
            (enums |> List.map _.Name)
            @ (unions |> List.map _.Name)
            @ (records |> List.map _.Name)

        match existingNames |> List.tryFind reservedNames.Contains with
        | Some clash -> Error(ProjectionFault.ConflictingTypeDeclaration clash)
        | None ->
            let holeOrLiteralUnion: IdlUnion = {
                Name = "RpcHoleOrLiteral"
                Params = [ "a" ]
                Cases = [
                    {
                        Tag = "Literal"
                        Fields = [ reqField "value" (TVar "a") ]
                        Annotations = Annotations.Empty
                        Hosted = None
                    }
                    {
                        Tag = "Hole"
                        Fields = [ reqField "stepId" TStr; reqField "path" (TList TStr) ]
                        Annotations = Annotations.Empty
                        Hosted = None
                    }
                ]
                Annotations = Annotations.Empty
                TagRule = UnionTagRule.CaseName
                Discrimination = UnionDiscrimination.Tagged
            }

            let rpcCallCases: IdlUnionCase list =
                entries
                |> List.map (fun entry ->
                    let fields =
                        entry.Descriptor.Method.Arguments
                        |> List.map (fun arg ->
                            let wrapped = TUnion("RpcHoleOrLiteral", [ arg.Type ])

                            match arg.Opt with
                            | Optionality.Required -> reqField arg.Name wrapped
                            | Optionality.Optional
                            | Optionality.OmitDefault _
                            | Optionality.HostOnly -> optField arg.Name wrapped)

                    {
                        Tag = entry.CaseTag
                        Fields = fields
                        Annotations = Annotations.Empty
                        Hosted = None
                    })

            let rpcCallUnion: IdlUnion = {
                Name = "RpcCall"
                Params = []
                Cases = rpcCallCases
                Annotations = Annotations.Empty
                TagRule = UnionTagRule.CaseName
                Discrimination = UnionDiscrimination.Tagged
            }

            let invocationRecord: IdlRecord = {
                Name = "RpcInvocationNode"
                Params = []
                Fields = [ reqField "stepId" TStr; reqField "call" (TUnion("RpcCall", [])) ]
                Annotations = Annotations.Empty
                Inline = false
            }

            let planStepUnion: IdlUnion = {
                Name = "RpcPlanStep"
                Params = []
                Cases = [
                    {
                        Tag = "Call"
                        Fields = [ reqField "invocation" (TRecord("RpcInvocationNode", [])) ]
                        Annotations = Annotations.Empty
                        Hosted = None
                    }
                    {
                        Tag = "ParallelReads"
                        Fields = [ reqField "invocations" (TList(TRecord("RpcInvocationNode", []))) ]
                        Annotations = Annotations.Empty
                        Hosted = None
                    }
                    {
                        Tag = "Choose"
                        Fields = [
                            reqField "condition" (TUnion("RpcHoleOrLiteral", [ TBool ]))
                            reqField "whenTrue" (TList(TUnion("RpcPlanStep", [])))
                            reqField "whenFalse" (TList(TUnion("RpcPlanStep", [])))
                        ]
                        Annotations = Annotations.Empty
                        Hosted = None
                    }
                ]
                Annotations = Annotations.Empty
                TagRule = UnionTagRule.CaseName
                Discrimination = UnionDiscrimination.Tagged
            }

            let outputBindingRecord: IdlRecord = {
                Name = "RpcOutputBinding"
                Params = []
                Fields = [
                    reqField "name" TStr
                    reqField "value" (TUnion("RpcHoleOrLiteral", [ TJson ]))
                ]
                Annotations = Annotations.Empty
                Inline = false
            }

            let planRecord: IdlRecord = {
                Name = "RpcPlan"
                Params = []
                Fields = [
                    reqField "steps" (TList(TUnion("RpcPlanStep", [])))
                    reqField "outputs" (TList(TRecord("RpcOutputBinding", [])))
                ]
                Annotations = Annotations.Empty
                Inline = false
            }

            let planIdl: Idl = {
                Kinds = []
                Unions = unions @ [ holeOrLiteralUnion; rpcCallUnion; planStepUnion ]
                Enums = enums
                Records = records @ [ invocationRecord; outputBindingRecord; planRecord ]
                Defaults = defaults
                NodeFields = []
                Ops = []
                Contracts = []
                Wire = WireShape.Default
                Harden = harden
            }

            match Declare.check planIdl with
            | Ok checkedIdl -> Ok(planIdl, checkedIdl)
            | Error faults -> Error(ProjectionFault.PlanIdlInvalid faults)

    let private buildWitness
        (methods: Map<string, MethodEntry>)
        : FullWitness<PlanNode, PlanAction, ValueExpr, PlanStore, RpcOp, RpcEffect> =
        let encodeOp (op: RpcOp) : string =
            Canonical.write
                Rendering.CrossHost
                (JObj [
                    "isCompensation", JBool op.IsCompensation
                    "method", JStr op.Method
                    "stepId", JStr op.StepId
                ])

        let decodeOp (text: string) : Result<RpcOp, string> =
            match Canonical.read text with
            | Error err -> Error(DecodeError.render err)
            | Ok(JObj fields) ->
                let find k =
                    fields |> List.tryPick (fun (name, v) -> if name = k then Some v else None)

                match find "stepId", find "method", find "isCompensation" with
                | Some(JStr sid), Some(JStr m), Some(JBool comp) ->
                    Ok {
                        StepId = sid
                        Method = m
                        IsCompensation = comp
                    }
                | _ -> Error "malformed RpcOp object"
            | Ok _ -> Error "expected RpcOp object"

        let streamWitness: StreamWitness<RpcOp, PlanNode, string> = {
            Apply =
                fun op node ->
                    match methods |> Map.tryFind op.Method with
                    | None -> Error $"unknown method '{op.Method}'"
                    | Some _ ->
                        let child: PlanNode = {
                            Id = op.StepId
                            Kind = op.Method
                            Action = None
                            Children = []
                        }

                        Ok {
                            node with
                                Children = node.Children @ [ child ]
                        }
            Encode = encodeOp
            Decode = decodeOp
        }

        let stateWitness: StateWitness<PlanNode, RpcOp> = {
            Stream = streamWitness
            Reach =
                fun op ->
                    match methods |> Map.tryFind op.Method with
                    | None -> OpReach.nothing
                    | Some entry -> {
                        Arguments = [ "method", entry.Name; "step", op.StepId ]
                        Destination = destinationLabel entry.Destination
                      }
            AbsoluteTarget = fun op -> Some op.StepId
            Canonical =
                fun node ->
                    let rec encodeNode (n: PlanNode) : JVal =
                        JObj [
                            "children", JArr(n.Children |> List.map encodeNode)
                            "id", JStr n.Id
                            "kind", JStr n.Kind
                        ]

                    Canonical.write Rendering.CrossHost (encodeNode node)
            Diff = fun _ _ -> []
            View = OpView.edits
            Undo =
                fun op ->
                    match methods |> Map.tryFind op.Method with
                    | None -> UndoClass.OneWay("unknown-method:" + op.Method)
                    | Some entry ->
                        match entry.HostEffect, entry.Compensation with
                        | (HostEffect.Pure | HostEffect.ReadsHost), _ -> UndoClass.Inverse(fun _ -> [])
                        | HostEffect.WritesHost, Some comp ->
                            UndoClass.Compensate(fun _ -> [
                                {
                                    StepId = op.StepId + ":compensate"
                                    Method = comp.CompensatingMethod
                                    IsCompensation = true
                                }
                            ])
                        | HostEffect.WritesHost, None -> UndoClass.OneWay("uncompensated-mutation:" + entry.Name)
            Substitute = fun _ _ op -> op
            Placeholders = fun _ -> []
        }

        let nodeWitness: NodeWitness<PlanNode, string> = {
            Id = _.Id
            KindTag = _.Kind
            Children = _.Children
            ReplaceChildren = fun n cs -> { n with Children = cs }
        }

        let walkWitness: WalkWitness<PlanNode> = {
            Nodes = nodeWitness
            Traverse = _.Children
            Cost = fun _ -> 0
            QueryReaders = fun _ -> []
        }

        let exprWitness: ExprWitness<ValueExpr, PlanStore> = {
            Resolve =
                fun (PlanStore bindings) expr ->
                    match expr with
                    | ValueExpr.Literal v -> ExprResolution.Resolved v
                    | ValueExpr.Hole(stepId, path) ->
                        match bindings |> Map.tryFind stepId with
                        | None -> ExprResolution.NotResolved
                        | Some stepVal ->
                            match PlanSchema.readJsonPath stepVal path with
                            | Ok resolved -> ExprResolution.Resolved resolved
                            | Error err -> ExprResolution.Errored err
            Uses =
                fun expr ->
                    match expr with
                    | ValueExpr.Literal _ -> []
                    | ValueExpr.Hole(stepId, _) -> [ BindingUse.State stepId ]
        }

        let storeWitness: StoreWitness<PlanStore> = {
            Assign = fun key value (PlanStore bindings) -> PlanStore(Map.add key value bindings)
            Read = fun key (PlanStore bindings) -> Map.tryFind key bindings
            LandQuery = fun _ _ store -> store
            IsReserved = fun key -> key.StartsWith(ReservedStorePrefix, StringComparison.Ordinal)
            ReservedPrefix = ReservedStorePrefix
        }

        let actionWitness: ActionWitness<PlanAction, ValueExpr, PlanStore, RpcEffect> = {
            View =
                fun action ->
                    match action with
                    | PlanAction.Sequence xs -> ActionView.Sequence xs
                    | PlanAction.Assign(key, ValueExpr.Literal v) -> ActionView.Assign(key, Some v, None)
                    | PlanAction.Assign(key, hole) -> ActionView.Assign(key, None, Some hole)
                    | PlanAction.Choose(cond, t, f) -> ActionView.Choose(cond, t, f, None)
                    | PlanAction.Invoke(_, decl) -> ActionView.Leaf decl
            Lower =
                fun _ action (PlanStore bindings) ->
                    match action with
                    | PlanAction.Invoke(inv, _) ->
                        match methods |> Map.tryFind inv.Method with
                        | None -> LeafOutcome.Refuse("unknown-method:" + inv.Method)
                        | Some entry ->
                            let resolvedArgs =
                                (Ok [], inv.Arguments |> Map.toList)
                                ||> List.fold (fun acc (argName, expr) ->
                                    match acc with
                                    | Error e -> Error e
                                    | Ok pairs ->
                                        match expr with
                                        | ValueExpr.Literal v -> Ok((argName, v) :: pairs)
                                        | ValueExpr.Hole(sid, path) ->
                                            match bindings |> Map.tryFind sid with
                                            | None -> Error $"unbound hole step '{sid}'"
                                            | Some sv ->
                                                PlanSchema.readJsonPath sv path
                                                |> Result.map (fun rv -> (argName, rv) :: pairs))

                            match resolvedArgs with
                            | Error reason -> LeafOutcome.Refuse reason
                            | Ok pairs ->
                                match Request.ofJson entry.Descriptor (JObj pairs) with
                                | Error err -> LeafOutcome.Refuse(DecodeError.render err)
                                | Ok admitted ->
                                    match Request.write entry.Descriptor admitted with
                                    | Error reason -> LeafOutcome.Refuse reason
                                    | Ok canonicalBody ->
                                        LeafOutcome.Emit {
                                            StepId = inv.StepId
                                            Method = entry.Name
                                            EffectKind = entry.EffectKind
                                            Destination = destinationLabel entry.Destination
                                            CanonicalArguments = canonicalBody
                                        }
                    | _ -> LeafOutcome.Decline
            Describe =
                fun action ->
                    match action with
                    | PlanAction.Sequence xs -> $"sequence({xs.Length})"
                    | PlanAction.Assign(key, _) -> $"assign({key})"
                    | PlanAction.Choose _ -> "choose"
                    | PlanAction.Invoke(inv, _) -> $"rpc({inv.StepId}:{inv.Method})"
            Encode = PlanSchema.encodePlanAction
            Decode =
                fun _ ->
                    Error {
                        Class = "unsupported-direct-action-decode"
                        Detail = "decode plans via RpcPlan and PlanGate.validate"
                    }
            Substitute = fun _ _ a -> a
            Placeholders = fun _ -> []
            Refusals = RefusalReading.Halts
        }

        let effectWitness: EffectWitness<RpcEffect> = {
            Kind = _.EffectKind
            Destination = _.Destination
            Encode =
                fun eff ->
                    let fields = [
                        yield "arguments", JStr eff.CanonicalArguments
                        match eff.Destination with
                        | Some d -> yield "destination", JStr d
                        | None -> ()
                        yield "kind", JStr eff.EffectKind
                        yield "method", JStr eff.Method
                        yield "stepId", JStr eff.StepId
                    ]

                    Canonical.write Rendering.CrossHost (JObj fields)
            Decode =
                fun j ->
                    match j with
                    | JObj fields ->
                        let find k =
                            fields |> List.tryPick (fun (name, v) -> if name = k then Some v else None)

                        match find "stepId", find "method", find "kind", find "arguments" with
                        | Some(JStr sid), Some(JStr m), Some(JStr k), Some(JStr args) ->
                            let dest =
                                match find "destination" with
                                | Some(JStr d) -> Some d
                                | _ -> None

                            Ok {
                                StepId = sid
                                Method = m
                                EffectKind = k
                                Destination = dest
                                CanonicalArguments = args
                            }
                        | _ ->
                            Error {
                                Class = "malformed-effect"
                                Detail = "missing required RpcEffect fields"
                            }
                    | _ ->
                        Error {
                            Class = "malformed-effect"
                            Detail = "expected RpcEffect object"
                        }
        }

        let dispatchWitness: DispatchWitness<PlanNode, PlanAction, ValueExpr, PlanStore, RpcEffect> = {
            Handlers =
                fun node ->
                    match node.Action with
                    | Some act -> [ "run", act ]
                    | None -> []
            Events = fun node -> if node.Action.IsSome then [ "run" ] else []
            Resolve = fun _ node -> node
            Action = actionWitness
            Expr = exprWitness
            Store = storeWitness
            Effect = effectWitness
        }

        {
            State = stateWitness
            Walk = walkWitness
            Dispatch = dispatchWitness
        }

    let private mergeDecls<'T when 'T: equality>
        (getName: 'T -> string)
        (items: 'T list)
        : Result<'T list, ProjectionFault> =
        (Ok Map.empty, items)
        ||> List.fold (fun acc item ->
            match acc with
            | Error e -> Error e
            | Ok seen ->
                let name = getName item

                match seen |> Map.tryFind name with
                | None -> Ok(Map.add name item seen)
                | Some existing when existing = item -> Ok seen
                | Some _ -> Error(ProjectionFault.ConflictingTypeDeclaration name))
        |> Result.map (fun m -> m |> Map.toList |> List.map snd)

    /// Project a list of `Fuaran.RPC` contract documents under `config` into a closed `ContractVocabulary`.
    let projectWith
        (config: ProjectionConfig)
        (documents: ContractDocument list)
        : Result<ContractVocabulary, ProjectionFault> =
        if documents.IsEmpty then
            Error ProjectionFault.NoContracts
        else
            let seenContracts = System.Collections.Generic.HashSet<string>()

            let duplicateContract =
                documents
                |> List.collect (fun doc -> doc.Declaration.Contracts |> List.map _.Name)
                |> List.tryFind (fun name -> not (seenContracts.Add name))

            match duplicateContract with
            | Some dup -> Error(ProjectionFault.DuplicateContract dup)
            | None ->
                let baseHarden = documents.Head.Declaration.Harden
                let allEnums = documents |> List.collect (fun d -> d.Declaration.Enums)
                let allUnions = documents |> List.collect (fun d -> d.Declaration.Unions)
                let allRecords = documents |> List.collect (fun d -> d.Declaration.Records)

                let allDefaults =
                    documents |> List.collect (fun d -> d.Declaration.Defaults) |> List.distinct

                match
                    mergeDecls<IdlEnum> _.Name allEnums,
                    mergeDecls<IdlUnion> _.Name allUnions,
                    mergeDecls<IdlRecord> _.Name allRecords
                with
                | Error e, _, _
                | _, Error e, _
                | _, _, Error e -> Error e
                | Ok mergedEnums, Ok mergedUnions, Ok mergedRecords ->
                    let allDescriptors =
                        documents
                        |> List.collect ContractDocument.methods
                        |> List.sortWith (fun a b ->
                            let c = String.CompareOrdinal(a.Contract, b.Contract)

                            if c <> 0 then
                                c
                            else
                                String.CompareOrdinal(a.Method.Id, b.Method.Id))

                    let callableDescriptors, nonCallableDescriptors =
                        allDescriptors |> List.partition (fun d -> d.Method.Shape = MethodShape.Call)

                    if callableDescriptors.IsEmpty then
                        Error ProjectionFault.NoCallableMethods
                    else
                        let callableNames =
                            callableDescriptors |> List.map MethodDescriptor.name |> Set.ofList

                        let unknownAnnotated =
                            config.Annotations
                            |> Map.toList
                            |> List.map fst
                            |> List.tryFind (fun name -> not (callableNames.Contains name))

                        match unknownAnnotated with
                        | Some unknown -> Error(ProjectionFault.UnknownAnnotatedMethod unknown)
                        | None ->
                            // Assign unique identifier-safe CaseTags
                            let rawTagCounts =
                                callableDescriptors
                                |> List.countBy (fun d -> d.Contract + "_" + d.Method.Id)
                                |> Map.ofList

                            let caseTagOf (d: MethodDescriptor) : string =
                                let raw = d.Contract + "_" + d.Method.Id

                                if (rawTagCounts |> Map.tryFind raw |> Option.defaultValue 0) > 1 then
                                    "M" + string d.Contract.Length + "_" + raw
                                else
                                    raw

                            let mergedTypeIdl: Idl = {
                                Kinds = []
                                Unions = mergedUnions
                                Enums = mergedEnums
                                Records = mergedRecords
                                Defaults = allDefaults
                                NodeFields = []
                                Ops = []
                                Contracts = []
                                Wire = WireShape.Default
                                Harden = baseHarden
                            }

                            let provisionalEntries =
                                callableDescriptors
                                |> List.map (fun d ->
                                    let name = MethodDescriptor.name d
                                    let registration = MethodRegistration.ofMethod Placement.Server d

                                    let ceiling =
                                        config.ContractTrust
                                        |> Map.tryFind d.Contract
                                        |> Option.defaultValue config.DefaultTrust

                                    let answerTrust = AnswerTrust.lower ceiling d.Author

                                    let ann =
                                        config.Annotations
                                        |> Map.tryFind name
                                        |> Option.defaultValue MethodAnnotation.empty

                                    let dest =
                                        match ann.Destination with
                                        | Some explicitDest -> explicitDest
                                        | None ->
                                            if d.Method.Destination then
                                                RequestDestination.Remote "external"
                                            else
                                                RequestDestination.Local

                                    let externalEgress =
                                        d.Method.Destination
                                        || (match dest with
                                            | RequestDestination.Remote _ -> true
                                            | _ -> false)

                                    let hostEffect = d.Method.Effect.Host

                                    let determinism =
                                        Set.add DeterminismFactor.NetworkFactor d.Method.Effect.Determinism

                                    let structuralClasses = [
                                        yield
                                            match hostEffect with
                                            | HostEffect.Pure -> "rpc:pure"
                                            | HostEffect.ReadsHost -> "rpc:reads-host"
                                            | HostEffect.WritesHost -> "rpc:mutates-host"
                                        if externalEgress then
                                            yield "rpc:external-egress"
                                        match d.Author with
                                        | Author.Party _ -> yield "rpc:party-author"
                                        | Author.Host
                                        | Author.Unstated -> ()
                                    ]

                                    let actionClasses =
                                        PlanSchema.sortStringsOrdinal (d.Method.Authority @ structuralClasses)

                                    let structuralQuantities = [
                                        yield {
                                            Name = "rpc.calls"
                                            Unit = Unit.dimensionless
                                            Amount = 1
                                        }
                                        if hostEffect = HostEffect.WritesHost then
                                            yield {
                                                Name = "rpc.mutations"
                                                Unit = Unit.dimensionless
                                                Amount = 1
                                            }
                                        if externalEgress then
                                            yield {
                                                Name = "rpc.egress"
                                                Unit = Unit.dimensionless
                                                Amount = 1
                                            }
                                    ]

                                    {
                                        Name = name
                                        CaseTag = caseTagOf d
                                        Descriptor = d
                                        Capability = registration.Capability
                                        EffectKind = EffectPrefix + name
                                        HostEffect = hostEffect
                                        Determinism = determinism
                                        ExternalEgress = externalEgress
                                        Destination = dest
                                        AnswerTrust = answerTrust
                                        ActionClasses = actionClasses
                                        Quantities = structuralQuantities @ ann.Quantities
                                        Compensation = ann.Compensation
                                    })

                            let provisionalMap =
                                provisionalEntries |> List.map (fun e -> e.Name, e) |> Map.ofList

                            let validateCompensation (entry: MethodEntry) : Result<unit, ProjectionFault> =
                                match entry.Compensation with
                                | None -> Ok()
                                | Some comp ->
                                    if entry.HostEffect <> HostEffect.WritesHost then
                                        Error(ProjectionFault.CompensationOnNonMutatingMethod entry.Name)
                                    else
                                        match provisionalMap |> Map.tryFind comp.CompensatingMethod with
                                        | None ->
                                            Error(
                                                ProjectionFault.InvalidCompensatingMethod(
                                                    entry.Name,
                                                    comp.CompensatingMethod,
                                                    "compensating method is not declared among callable methods"
                                                )
                                            )
                                        | Some target ->
                                            let targetArgs =
                                                target.Descriptor.Method.Arguments
                                                |> List.map (fun a -> a.Name, a)
                                                |> Map.ofList

                                            let missingReq =
                                                target.Descriptor.Method.Arguments
                                                |> List.filter (fun a ->
                                                    a.Opt = Optionality.Required
                                                    && not (comp.Arguments.ContainsKey a.Name))
                                                |> List.map _.Name

                                            let undeclared =
                                                comp.Arguments
                                                |> Map.toList
                                                |> List.map fst
                                                |> List.filter (fun k -> not (targetArgs.ContainsKey k))

                                            if not missingReq.IsEmpty then
                                                let missingList = String.concat ", " missingReq

                                                Error(
                                                    ProjectionFault.InvalidCompensationBinding(
                                                        entry.Name,
                                                        comp.CompensatingMethod,
                                                        $"missing required compensating argument(s): {missingList}"
                                                    )
                                                )
                                            elif not undeclared.IsEmpty then
                                                let unknownList = String.concat ", " undeclared

                                                Error(
                                                    ProjectionFault.InvalidCompensationBinding(
                                                        entry.Name,
                                                        comp.CompensatingMethod,
                                                        $"undeclared compensating argument(s): {unknownList}"
                                                    )
                                                )
                                            else
                                                let forwardArgs =
                                                    entry.Descriptor.Method.Arguments
                                                    |> List.map (fun a -> a.Name, a.Type)
                                                    |> Map.ofList

                                                (Ok(), comp.Arguments |> Map.toList)
                                                ||> List.fold (fun acc (targetArgName, binding) ->
                                                    match acc with
                                                    | Error e -> Error e
                                                    | Ok() ->
                                                        let expectedType = targetArgs.[targetArgName].Type

                                                        match binding with
                                                        | CompensationValue.Literal _ -> Ok()
                                                        | CompensationValue.FromArgument [] ->
                                                            Error(
                                                                ProjectionFault.InvalidCompensationBinding(
                                                                    entry.Name,
                                                                    comp.CompensatingMethod,
                                                                    $"FromArgument for '{targetArgName}' requires a non-empty argument field path"
                                                                )
                                                            )
                                                        | CompensationValue.FromArgument(argHead :: argTail) ->
                                                            match forwardArgs |> Map.tryFind argHead with
                                                            | None ->
                                                                Error(
                                                                    ProjectionFault.InvalidCompensationBinding(
                                                                        entry.Name,
                                                                        comp.CompensatingMethod,
                                                                        $"forward method '{entry.Name}' has no argument '{argHead}'"
                                                                    )
                                                                )
                                                            | Some headType ->
                                                                match
                                                                    PlanSchema.resolveTypePath
                                                                        mergedTypeIdl
                                                                        headType
                                                                        argTail
                                                                with
                                                                | Error reason ->
                                                                    Error(
                                                                        ProjectionFault.InvalidCompensationBinding(
                                                                            entry.Name,
                                                                            comp.CompensatingMethod,
                                                                            reason
                                                                        )
                                                                    )
                                                                | Ok resolved when
                                                                    PlanSchema.typesCompatible resolved expectedType
                                                                    ->
                                                                    Ok()
                                                                | Ok _ ->
                                                                    Error(
                                                                        ProjectionFault.InvalidCompensationBinding(
                                                                            entry.Name,
                                                                            comp.CompensatingMethod,
                                                                            $"argument path '{argHead}' type does not match compensating parameter '{targetArgName}'"
                                                                        )
                                                                    )
                                                        | CompensationValue.FromResult resPath ->
                                                            match entry.Descriptor.Method.Result with
                                                            | None ->
                                                                Error(
                                                                    ProjectionFault.InvalidCompensationBinding(
                                                                        entry.Name,
                                                                        comp.CompensatingMethod,
                                                                        $"forward method '{entry.Name}' answers nothing, so FromResult cannot bind '{targetArgName}'"
                                                                    )
                                                                )
                                                            | Some resType ->
                                                                match
                                                                    PlanSchema.resolveTypePath
                                                                        mergedTypeIdl
                                                                        resType
                                                                        resPath
                                                                with
                                                                | Error reason ->
                                                                    Error(
                                                                        ProjectionFault.InvalidCompensationBinding(
                                                                            entry.Name,
                                                                            comp.CompensatingMethod,
                                                                            reason
                                                                        )
                                                                    )
                                                                | Ok resolved when
                                                                    PlanSchema.typesCompatible resolved expectedType
                                                                    ->
                                                                    Ok()
                                                                | Ok _ ->
                                                                    Error(
                                                                        ProjectionFault.InvalidCompensationBinding(
                                                                            entry.Name,
                                                                            comp.CompensatingMethod,
                                                                            $"result path type does not match compensating parameter '{targetArgName}'"
                                                                        )
                                                                    ))

                            let compCheck =
                                (Ok(), provisionalEntries)
                                ||> List.fold (fun acc e -> acc |> Result.bind (fun () -> validateCompensation e))

                            match compCheck with
                            | Error fault -> Error fault
                            | Ok() ->
                                match
                                    buildPlanIdl
                                        baseHarden
                                        mergedEnums
                                        mergedUnions
                                        mergedRecords
                                        allDefaults
                                        provisionalEntries
                                with
                                | Error fault -> Error fault
                                | Ok(planIdl, checkedPlanIdl) ->
                                    let witness = buildWitness provisionalMap

                                    let identities = documents |> List.map _.Identity |> PlanSchema.sortStringsOrdinal

                                    let excluded =
                                        nonCallableDescriptors
                                        |> List.map MethodDescriptor.name
                                        |> PlanSchema.sortStringsOrdinal

                                    Ok {
                                        ContractIdentities = identities
                                        Methods = provisionalMap
                                        ExcludedNonCallMethods = excluded
                                        PlanIdl = planIdl
                                        CheckedPlanIdl = checkedPlanIdl
                                        Witness = witness
                                    }

    /// Project a list of `Fuaran.RPC` contract documents under default options (`AnswerTrust.FirstParty`).
    let project (documents: ContractDocument list) : Result<ContractVocabulary, ProjectionFault> =
        projectWith ProjectionConfig.defaults documents

    /// Lower a `RpcPlan` into its `Fuaran.Program.Bounded` `PlanAction` tree after structural validation.
    let lowerPlanAction
        (vocabulary: ContractVocabulary)
        (plan: RpcPlan)
        : Result<PlanAction, PlanValidationFault list> =
        PlanSchema.validateAndLower vocabulary.PlanIdl vocabulary.Methods plan

    /// Build a `Fuaran.Program.Runtime.EffectRegistry` pre-populated with every callable method in `vocabulary` and
    /// gated by `Fuaran.Policy.PolicyEvaluator.toCoreGate`.
    let effectRegistry
        (vocabulary: ContractVocabulary)
        (policy: PolicyDocument)
        (principal: EntityRef)
        (resource: EntityRef)
        (perform: RpcEffect -> unit)
        : EffectRegistry<int64 option, RpcEffect> =
        let withPerformers =
            vocabulary.Methods
            |> Map.toList
            |> List.fold
                (fun reg (_, entry) -> EffectRegistry.register entry.EffectKind perform reg)
                EffectRegistry.denyAll<int64 option, RpcEffect>

        let coreGate =
            PolicyEvaluator.toCoreGate<int64 option, string, RpcEffect> policy (fun nowOpt _kind eff ->
                let argsVal =
                    match Canonical.read eff.CanonicalArguments with
                    | Ok j -> j
                    | Error _ -> JObj []

                let classes, dest, author =
                    match vocabulary.Methods |> Map.tryFind eff.Method with
                    | Some entry ->
                        entry.ActionClasses, entry.Destination, AnswerTrust.toProgramAuthor entry.AnswerTrust
                    | None -> [], RequestDestination.Absent, None

                {
                    Principal = principal
                    Action = { Id = eff.Method; Classes = classes }
                    Resource = resource
                    Context = {
                        Arguments = argsVal
                        Destination = dest
                        PayloadBytes = eff.CanonicalArguments.Length
                        Now = nowOpt
                        ProgramAuthor = author
                    }
                    WindowCounters = Map.empty
                    Grant = None
                    ConsumedGrantIds = Set.empty
                })

        EffectRegistry.withPolicyGate coreGate withPerformers
