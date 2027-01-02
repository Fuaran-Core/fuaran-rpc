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

    /// Count the exact UTF-8 byte length of `text` on .NET and Fable/Node, saturating at `Int32.MaxValue`.
    let utf8PayloadBytes (text: string) : int =
        let count = Hash.utf8ByteCount text

        if count > int64 Int32.MaxValue then
            Int32.MaxValue
        else
            int count

    let compareEntityRef (a: EntityRef) (b: EntityRef) : int =
        let c = String.CompareOrdinal(a.EntityType, b.EntityType)
        if c <> 0 then c else String.CompareOrdinal(a.Id, b.Id)

    let sortEntityRefs (items: EntityRef seq) : EntityRef list =
        items |> Seq.distinct |> List.ofSeq |> List.sortWith compareEntityRef

    let intrinsicAuthors (entry: MethodEntry) : Set<EntityRef> =
        match AnswerTrust.toProgramAuthor entry.AnswerTrust with
        | Some author -> Set.singleton author
        | None -> Set.empty

    let exprHoleSteps (expr: ValueExpr) : Set<string> =
        match expr with
        | ValueExpr.Literal _ -> Set.empty
        | ValueExpr.Hole(sid, _) -> Set.singleton sid

    let invocationHoleSteps (inv: RpcInvocation) : Set<string> =
        inv.Arguments
        |> Map.toList
        |> List.fold (fun acc (_, expr) -> Set.union acc (exprHoleSteps expr)) Set.empty

    let computeExprTaint (inScopeTaint: Map<string, Set<EntityRef>>) (expr: ValueExpr) : Set<EntityRef> =
        exprHoleSteps expr
        |> Set.fold
            (fun acc sid ->
                match inScopeTaint |> Map.tryFind sid with
                | Some t -> Set.union acc t
                | None -> acc)
            Set.empty

    let computeInvocationTaint
        (entry: MethodEntry)
        (enclosingTaint: Set<EntityRef>)
        (inScopeTaint: Map<string, Set<EntityRef>>)
        (inv: RpcInvocation)
        : Set<EntityRef> =
        let argTaint =
            invocationHoleSteps inv
            |> Set.fold
                (fun acc sid ->
                    match inScopeTaint |> Map.tryFind sid with
                    | Some t -> Set.union acc t
                    | None -> acc)
                Set.empty

        intrinsicAuthors entry |> Set.union enclosingTaint |> Set.union argTaint

    let allReachableAuthors (methods: Map<string, MethodEntry>) (steps: PlanStep list) : Set<EntityRef> =
        let rec walk
            (enclosingTaint: Set<EntityRef>)
            (inScopeTaint: Map<string, Set<EntityRef>>)
            (accAll: Set<EntityRef>)
            (rem: PlanStep list)
            : Map<string, Set<EntityRef>> * Set<EntityRef> =
            rem
            |> List.fold
                (fun (scope, allSet) step ->
                    match step with
                    | PlanStep.Call inv ->
                        let stepTaint =
                            match methods |> Map.tryFind inv.Method with
                            | Some entry -> computeInvocationTaint entry enclosingTaint scope inv
                            | None -> enclosingTaint

                        Map.add inv.StepId stepTaint scope, Set.union allSet stepTaint
                    | PlanStep.ParallelReads invs ->
                        let memberTaints =
                            invs
                            |> List.map (fun inv ->
                                let stepTaint =
                                    match methods |> Map.tryFind inv.Method with
                                    | Some entry -> computeInvocationTaint entry enclosingTaint scope inv
                                    | None -> enclosingTaint

                                inv.StepId, stepTaint)

                        let nextScope = memberTaints |> List.fold (fun s (sid, t) -> Map.add sid t s) scope

                        let nextAll = memberTaints |> List.fold (fun a (_, t) -> Set.union a t) allSet

                        nextScope, nextAll
                    | PlanStep.Choose(cond, whenTrue, whenFalse) ->
                        let condTaint = computeExprTaint scope cond
                        let branchEnclosing = Set.union enclosingTaint condTaint

                        let trueScope, trueAll =
                            walk branchEnclosing scope (Set.union allSet condTaint) whenTrue

                        let falseScope, falseAll = walk branchEnclosing scope trueAll whenFalse

                        let mergedScope =
                            trueScope
                            |> Map.toList
                            |> List.fold
                                (fun s (k, tVal) ->
                                    if scope.ContainsKey k then
                                        s
                                    else
                                        match falseScope |> Map.tryFind k with
                                        | Some fVal -> Map.add k (Set.union tVal fVal) s
                                        | None -> s)
                                scope

                        mergedScope, falseAll)
                (inScopeTaint, accAll)

        walk Set.empty Map.empty Set.empty steps |> snd

    let renderType (t: IdlType) : string =
        ContractProjection.typeText t |> Option.defaultValue (sprintf "%A" t)

    /// Recognize an applied `Option<T>` tagged union (`Some { value: T } | None`) declared in `idl.Unions`.
    let tryUnwrapOptionUnion (idl: Idl) (t: IdlType) : IdlType option =
        match t with
        | TUnion("Option", [ inner ]) ->
            match idl.Unions |> List.tryFind (fun u -> u.Name = "Option") with
            | Some u when
                u.Params.Length = 1
                && u.Discrimination = UnionDiscrimination.Tagged
                && u.TagRule = UnionTagRule.CaseName
                && u.Cases.Length = 2
                ->
                let paramName = u.Params.Head

                let hasSome =
                    u.Cases
                    |> List.exists (fun c ->
                        u.WireTagOf c.Tag = "Some"
                        && (match c.Fields with
                            | [ f ] -> f.Name = "value" && f.Opt = Optionality.Required && f.Type = TVar paramName
                            | _ -> false))

                let hasNone =
                    u.Cases |> List.exists (fun c -> u.WireTagOf c.Tag = "None" && c.Fields.IsEmpty)

                if hasSome && hasNone then Some inner else None
            | _ -> None
        | _ -> None

    /// Optionality-classified wire shape of a producer field path or consumer parameter.
    [<RequireQualifiedAccess>]
    type SlotShape =
        /// Guaranteed-present non-option wire value of type `inner`.
        | Required of inner: IdlType
        /// Wire member with `Optionality.Optional` whose present payload has type `inner` (omitted when absent).
        | OmittedOptional of inner: IdlType
        /// Guaranteed-present wire union value encoded as `Option<inner>` (`{"$type":"Some","value":...}` or `{"$type":"None"}`).
        | TaggedOption of inner: IdlType

    let classifySlot (idl: Idl) (t: IdlType) (opt: Optionality) : SlotShape =
        match opt with
        | Optionality.Optional -> SlotShape.OmittedOptional t
        | Optionality.Required
        | Optionality.OmitDefault _
        | Optionality.HostOnly ->
            match tryUnwrapOptionUnion idl t with
            | Some inner -> SlotShape.TaggedOption inner
            | None -> SlotShape.Required t

    let describeSlot (slot: SlotShape) : string =
        match slot with
        | SlotShape.Required t -> renderType t
        | SlotShape.OmittedOptional t -> $"optional {renderType t}"
        | SlotShape.TaggedOption t -> $"Option<{renderType t}>"

    /// Directional optionality subtyping: admits `T -> T`, `T -> Option<T>`, and `Option<T> -> Option<T>`, while
    /// refusing `Option<T> -> T`.
    let slotsCompatible (producer: SlotShape) (consumer: SlotShape) : bool =
        match producer, consumer with
        | SlotShape.OmittedOptional _, SlotShape.Required TJson -> false
        | _, (SlotShape.Required TJson | SlotShape.OmittedOptional TJson | SlotShape.TaggedOption TJson) -> true
        | SlotShape.Required p, SlotShape.Required c -> p = c
        | SlotShape.Required p, (SlotShape.OmittedOptional c | SlotShape.TaggedOption c) -> p = c
        | SlotShape.OmittedOptional p, (SlotShape.OmittedOptional c | SlotShape.TaggedOption c) -> p = c
        | SlotShape.TaggedOption p, SlotShape.TaggedOption c -> p = c
        | SlotShape.TaggedOption p, SlotShape.OmittedOptional c -> p = c || TUnion("Option", [ p ]) = c
        | (SlotShape.OmittedOptional _ | SlotShape.TaggedOption _), SlotShape.Required _ -> false

    /// Navigate a field path through a declared `(IdlType, Optionality)` in `idl`, preserving terminal optionality and
    /// refusing further dereference past any optional field or `Option<T>` union.
    let rec resolveSlotPath
        (idl: Idl)
        (rootType: IdlType)
        (rootOpt: Optionality)
        (path: string list)
        : Result<SlotShape, string> =
        match path with
        | [] -> Ok(classifySlot idl rootType rootOpt)
        | segment :: rest ->
            if rootOpt = Optionality.Optional then
                Error $"cannot select field '{segment}' from an optional value"
            else
                match rootType with
                | TJson -> Ok(SlotShape.Required TJson)
                | TRecord(recordName, typeArgs) ->
                    match idl.Records |> List.tryFind (fun r -> r.Name = recordName) with
                    | None -> Error $"record '{recordName}' is not declared in the vocabulary"
                    | Some record ->
                        match TypeParams.bindRecord record typeArgs with
                        | None ->
                            Error
                                $"record '{recordName}' expects {record.Params.Length} type argument(s), got {typeArgs.Length}"
                        | Some bindings ->
                            match record.Fields |> List.tryFind (fun f -> f.Name = segment) with
                            | None -> Error $"record '{recordName}' declares no field '{segment}'"
                            | Some field ->
                                let fieldType = TypeParams.substitute bindings field.Type

                                if
                                    (field.Opt = Optionality.Optional || (tryUnwrapOptionUnion idl fieldType).IsSome)
                                    && not rest.IsEmpty
                                then
                                    Error
                                        $"field '{segment}' of record '{recordName}' is optional and cannot be dereferenced further"
                                else
                                    resolveSlotPath idl fieldType field.Opt rest
                | other -> Error $"cannot select field '{segment}' from non-record type {renderType other}"

    let encodeTypedIdlValue (baseIdl: Idl) (carriedType: IdlType) (v: IdlValue) : Result<JVal, string> =
        let carrierTag = "$rpc.program.value"

        let carrier: IdlKind = {
            Tag = carrierTag
            Category = carrierTag
            Fields = [
                {
                    Name = "value"
                    Type = carriedType
                    Opt = Optionality.Required
                    Aliases = []
                    Presence = None
                    Annotations = Annotations.Empty
                    Keyed = false
                }
            ]
            Annotations = Annotations.Empty
        }

        let vocab = {
            baseIdl with
                Kinds = carrier :: baseIdl.Kinds
                Wire = {
                    baseIdl.Wire with
                        NodeEnvelope = NodeEnvelopeShape.NestedKind
                }
        }

        match Encode.encodeNode vocab "" carrierTag [ "value", v ] with
        | Error reason -> Error reason
        | Ok(JObj node) ->
            match node |> List.tryFind (fun (k, _) -> k = "kind") with
            | Some(_, JObj kindFields) ->
                match kindFields |> List.tryFind (fun (k, _) -> k = "value") with
                | Some(_, j) ->
                    match Json.firstRenderFault true j with
                    | Some fault -> Error(RenderFault.describe fault)
                    | None -> Ok j
                | None -> Error "encoded carrier omitted required value field"
            | _ -> Error "encoded carrier produced unexpected envelope shape"
        | Ok _ -> Error "encoded carrier produced unexpected non-object node"

    let private insideConstraint (c: ArgumentConstraint) (v: IdlValue) : bool =
        match c, v with
        | ArgumentConstraint.IntBetween(lo, hi), VInt i -> lo <= i && i <= hi
        | ArgumentConstraint.FloatBetween(lo, hi), VFloat f -> lo <= f && f <= hi
        | ArgumentConstraint.LengthBetween(lo, hi), VStr s -> lo <= s.Length && s.Length <= hi
        | _ -> false

    let private shownConstraintValue (v: IdlValue) : string =
        match v with
        | VInt i -> string i
        | VFloat f -> string f
        | VStr s -> $"a string of {s.Length} UTF-16 code units"
        | _ -> "a value of another type"

    let private describeConstraint (c: ArgumentConstraint) : string =
        match c with
        | ArgumentConstraint.IntBetween(lo, hi) -> $"an integer from {lo} to {hi}"
        | ArgumentConstraint.FloatBetween(lo, hi) -> $"a number from {lo} to {hi}"
        | ArgumentConstraint.LengthBetween(lo, hi) -> $"a string of {lo} to {hi} UTF-16 code units"

    /// Validate a literal wire value directly against `(arg.Type, arg.Constraint)` and canonical JSON renderability.
    let validateArgumentLiteral (typeIdl: Idl) (arg: IdlArgument) (literal: JVal) : Result<unit, string> =
        match Json.firstRenderFault true literal with
        | Some fault -> Error(RenderFault.describe fault)
        | None ->
            match Decode.valueStrictDetailed typeIdl arg.Type literal with
            | Error decodeErr -> Error(decodeErr |> DecodeError.under (PathSegment.Key arg.Name) |> DecodeError.render)
            | Ok decoded ->
                match arg.Constraint with
                | Some c when not (insideConstraint c decoded) ->
                    Error(
                        DecodeError.make DecodeCode.OutOfRange (describeConstraint c) (shownConstraintValue decoded)
                        |> DecodeError.under (PathSegment.Key arg.Name)
                        |> DecodeError.render
                    )
                | _ -> encodeTypedIdlValue typeIdl arg.Type decoded |> Result.map ignore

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
        | PlanAction.Invoke(inv, _, authors) ->
            let fields = [
                yield "invocation", encodeInvocation inv
                if not authors.IsEmpty then
                    yield "programAuthors", JArr(authors |> List.map PolicyCodec.encodeEntityRef)
            ]

            Canonical.typed "Invoke" fields

    /// Navigate a typed runtime `JVal` along `path`, restoring `OmitDefault` values and returning `None` when a
    /// terminal `Optionality.Optional` record member is absent.
    let rec readTypedPath
        (idl: Idl)
        (rootType: IdlType)
        (rootVal: JVal)
        (path: string list)
        : Result<SlotShape * JVal option, string> =
        match path with
        | [] -> Ok(classifySlot idl rootType Optionality.Required, Some rootVal)
        | segment :: rest ->
            match rootType, rootVal with
            | TRecord(recName, typeArgs), JObj jfields ->
                match idl.Records |> List.tryFind (fun r -> r.Name = recName) with
                | None -> Error $"record '{recName}' is not declared in the vocabulary"
                | Some record ->
                    match TypeParams.bindRecord record typeArgs with
                    | None ->
                        Error
                            $"record '{recName}' expects {record.Params.Length} type argument(s), got {typeArgs.Length}"
                    | Some subst ->
                        match record.Fields |> List.tryFind (fun f -> f.Name = segment) with
                        | None -> Error $"record '{recName}' declares no field '{segment}'"
                        | Some field ->
                            let fieldType = TypeParams.substitute subst field.Type

                            match jfields |> List.tryFind (fun (k, _) -> k = segment) with
                            | Some(_, childVal) ->
                                if rest.IsEmpty then
                                    Ok(classifySlot idl fieldType field.Opt, Some childVal)
                                else
                                    readTypedPath idl fieldType childVal rest
                            | None ->
                                match field.Opt with
                                | Optionality.Optional when rest.IsEmpty ->
                                    Ok(SlotShape.OmittedOptional fieldType, None)
                                | Optionality.OmitDefault defaultIdlVal ->
                                    match encodeTypedIdlValue idl fieldType defaultIdlVal with
                                    | Error err -> Error err
                                    | Ok defaultJVal ->
                                        if rest.IsEmpty then
                                            Ok(classifySlot idl fieldType field.Opt, Some defaultJVal)
                                        else
                                            readTypedPath idl fieldType defaultJVal rest
                                | _ -> Error $"missing field '{segment}' in step value"
            | _, JObj jfields ->
                match jfields |> List.tryFind (fun (k, _) -> k = segment) with
                | Some(_, childVal) ->
                    if rest.IsEmpty then
                        Ok(SlotShape.Required TJson, Some childVal)
                    else
                        readTypedPath idl TJson childVal rest
                | None -> Error $"missing field '{segment}' in step value"
            | _, _ -> Error $"cannot read field '{segment}' from non-object value ({JVal.kindName rootVal})"

    /// Adapt a resolved producer `(SlotShape, JVal option)` value to a consumer `(IdlType, Optionality)` slot.
    /// Returns `Ok None` when an optional wire argument should be omitted from the request `JObj`.
    let adaptSlotValue
        (idl: Idl)
        (producerSlot: SlotShape)
        (valOpt: JVal option)
        (consumerType: IdlType)
        (consumerOpt: Optionality)
        : Result<JVal option, string> =
        let consumerSlot = classifySlot idl consumerType consumerOpt

        match producerSlot, consumerSlot with
        | _, SlotShape.Required _ ->
            match valOpt with
            | Some v -> Ok(Some v)
            | None -> Error "absent optional value cannot bind to a required parameter"
        | SlotShape.Required _, SlotShape.OmittedOptional _ -> Ok valOpt
        | SlotShape.OmittedOptional _, SlotShape.OmittedOptional _ -> Ok valOpt
        | (SlotShape.Required _ | SlotShape.OmittedOptional _), SlotShape.TaggedOption _ ->
            match valOpt with
            | Some v -> Ok(Some(JObj [ "$type", JStr "Some"; "value", v ]))
            | None -> Ok(Some(JObj [ "$type", JStr "None" ]))
        | SlotShape.TaggedOption _, SlotShape.TaggedOption _ -> Ok valOpt
        | SlotShape.TaggedOption innerP, SlotShape.OmittedOptional consumerInner ->
            if TUnion("Option", [ innerP ]) = consumerInner then
                Ok valOpt
            else
                match valOpt with
                | None -> Ok None
                | Some(JObj fields) ->
                    let tagOpt =
                        fields
                        |> List.tryPick (fun (k, v) ->
                            if k = "$type" then
                                match v with
                                | JStr s -> Some s
                                | _ -> None
                            else
                                None)

                    match tagOpt with
                    | Some "None" -> Ok None
                    | Some "Some" ->
                        match fields |> List.tryFind (fun (k, _) -> k = "value") with
                        | Some(_, innerVal) -> Ok(Some innerVal)
                        | None -> Error "Option 'Some' union value is missing field 'value'"
                    | _ -> Error "expected Option union with '$type' of 'Some' or 'None'"
                | Some other -> Error $"expected Option union object, got {JVal.kindName other}"

    /// Resolve a `PlanStore` untyped value along `path` for `ActionWitness.Lower`, adapting optional omission and
    /// `Option<T>` wrapping cleanly.
    let resolveUntypedStoreArg
        (idl: Idl)
        (stepVal: JVal)
        (path: string list)
        (arg: IdlArgument)
        : Result<JVal option, string> =
        let rec walk (v: JVal) (rem: string list) : Result<JVal option, string> =
            match rem with
            | [] -> Ok(Some v)
            | [ lastSeg ] ->
                match v with
                | JObj fields ->
                    match fields |> List.tryFind (fun (k, _) -> k = lastSeg) with
                    | Some(_, child) -> Ok(Some child)
                    | None when arg.Opt = Optionality.Optional || (tryUnwrapOptionUnion idl arg.Type).IsSome -> Ok None
                    | None -> Error $"missing field '{lastSeg}' in step value"
                | _ -> Error $"cannot read field '{lastSeg}' from non-object value ({JVal.kindName v})"
            | seg :: tail ->
                match v with
                | JObj fields ->
                    match fields |> List.tryFind (fun (k, _) -> k = seg) with
                    | Some(_, child) -> walk child tail
                    | None -> Error $"missing field '{seg}' in step value"
                | _ -> Error $"cannot read field '{seg}' from non-object value ({JVal.kindName v})"

        let isOptionObject (j: JVal) : (string * JVal option) option =
            match j with
            | JObj fields ->
                match fields |> List.tryFind (fun (k, _) -> k = "$type") with
                | Some(_, JStr "None") when fields.Length = 1 -> Some("None", None)
                | Some(_, JStr "Some") when fields.Length = 2 ->
                    fields
                    |> List.tryFind (fun (k, _) -> k = "value")
                    |> Option.map (fun (_, inner) -> "Some", Some inner)
                | _ -> None
            | _ -> None

        match walk stepVal path with
        | Error err -> Error err
        | Ok foundOpt ->
            match classifySlot idl arg.Type arg.Opt, foundOpt with
            | SlotShape.Required _, Some v -> Ok(Some v)
            | SlotShape.Required _, None -> Error $"missing value for required argument '{arg.Name}'"
            | SlotShape.OmittedOptional inner, None ->
                let _ = inner
                Ok None
            | SlotShape.OmittedOptional inner, Some v ->
                if (tryUnwrapOptionUnion idl inner).IsSome then
                    Ok(Some v)
                else
                    match isOptionObject v with
                    | Some("None", _) -> Ok None
                    | Some("Some", innerOpt) -> Ok innerOpt
                    | _ -> Ok(Some v)
            | SlotShape.TaggedOption _, None -> Ok(Some(JObj [ "$type", JStr "None" ]))
            | SlotShape.TaggedOption _, Some v ->
                match isOptionObject v with
                | Some _ -> Ok(Some v)
                | None -> Ok(Some(JObj [ "$type", JStr "Some"; "value", v ]))

    /// Validate a `RpcPlan` against a `Methods` map and `PlanIdl`, returning the lowered `PlanAction` or all faults.
    let validateAndLower
        (idl: Idl)
        (methods: Map<string, MethodEntry>)
        (plan: RpcPlan)
        : Result<PlanAction, PlanValidationFault list> =
        let faults = ResizeArray<PlanValidationFault>()
        let seenStepIds = System.Collections.Generic.HashSet<string>()

        let checkArgumentExpr
            (consumerStepId: string)
            (methodName: string)
            (typeIdl: Idl)
            (inScope: Map<string, IdlType option>)
            (arg: IdlArgument)
            (expr: ValueExpr)
            : unit =
            let expectedSlot = classifySlot idl arg.Type arg.Opt

            match expr with
            | ValueExpr.Literal lit ->
                match validateArgumentLiteral typeIdl arg lit with
                | Ok() -> ()
                | Error detail ->
                    faults.Add(PlanValidationFault.InvalidLiteralArgument(consumerStepId, methodName, detail))
            | ValueExpr.Hole(refStepId, path) ->
                match inScope |> Map.tryFind refStepId with
                | None -> faults.Add(PlanValidationFault.UnboundHoleStep(consumerStepId, refStepId))
                | Some None ->
                    faults.Add(
                        PlanValidationFault.HoleTypeMismatch(
                            consumerStepId,
                            arg.Name,
                            refStepId,
                            $"referenced step '{refStepId}' produces no result value"
                        )
                    )
                | Some(Some prodType) ->
                    match resolveSlotPath idl prodType Optionality.Required path with
                    | Error reason ->
                        faults.Add(PlanValidationFault.HoleTypeMismatch(consumerStepId, arg.Name, refStepId, reason))
                    | Ok resolvedSlot ->
                        if not (slotsCompatible resolvedSlot expectedSlot) then
                            faults.Add(
                                PlanValidationFault.HoleTypeMismatch(
                                    consumerStepId,
                                    arg.Name,
                                    refStepId,
                                    $"hole resolves to {describeSlot resolvedSlot}, expected {describeSlot expectedSlot}"
                                )
                            )

        let checkInvocation
            (enclosingTaint: Set<EntityRef>)
            (inScope: Map<string, IdlType option>)
            (inScopeTaint: Map<string, Set<EntityRef>>)
            (inv: RpcInvocation)
            : (PlanAction * (string * IdlType option * Set<EntityRef>)) option =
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

                for arg in declaredArgs do
                    match inv.Arguments |> Map.tryFind arg.Name with
                    | None -> ()
                    | Some expr ->
                        checkArgumentExpr inv.StepId inv.Method entry.Descriptor.Document.Declaration inScope arg expr

                let stepTaint = computeInvocationTaint entry enclosingTaint inScopeTaint inv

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

                Some(
                    PlanAction.Invoke(inv, leafDecl, sortEntityRefs stepTaint),
                    (inv.StepId, entry.Descriptor.Method.Result, stepTaint)
                )

        let rec checkSteps
            (enclosingTaint: Set<EntityRef>)
            (inScope: Map<string, IdlType option>)
            (inScopeTaint: Map<string, Set<EntityRef>>)
            (steps: PlanStep list)
            : PlanAction list * Map<string, IdlType option> * Map<string, Set<EntityRef>> =
            steps
            |> List.fold
                (fun (accActions, scope, taintScope) step ->
                    match step with
                    | PlanStep.Call inv ->
                        match checkInvocation enclosingTaint scope taintScope inv with
                        | Some(act, (sid, resType, stepTaint)) ->
                            accActions @ [ act ], Map.add sid resType scope, Map.add sid stepTaint taintScope
                        | None -> accActions, scope, taintScope
                    | PlanStep.ParallelReads invs ->
                        if invs.IsEmpty then
                            faults.Add(
                                PlanValidationFault.InvalidParallelReads
                                    "ParallelReads must contain at least one invocation"
                            )

                            accActions, scope, taintScope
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

                                    checkInvocation enclosingTaint scope taintScope inv)

                            let actions = memberResults |> List.choose (Option.map fst)

                            let nextScope, nextTaint =
                                memberResults
                                |> List.choose (Option.map snd)
                                |> List.fold
                                    (fun (s, ts) (sid, rt, st) -> Map.add sid rt s, Map.add sid st ts)
                                    (scope, taintScope)

                            accActions @ [ PlanAction.Sequence actions ], nextScope, nextTaint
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
                                match resolveSlotPath idl prodType Optionality.Required path with
                                | Error reason -> faults.Add(PlanValidationFault.NonBooleanCondition reason)
                                | Ok(SlotShape.Required TBool) -> ()
                                | Ok otherSlot ->
                                    faults.Add(
                                        PlanValidationFault.NonBooleanCondition
                                            $"Choose condition hole resolves to {describeSlot otherSlot}, expected boolean"
                                    )

                        let condTaint = computeExprTaint taintScope cond
                        let branchEnclosing = Set.union enclosingTaint condTaint

                        let trueActions, trueScope, trueTaint =
                            checkSteps branchEnclosing scope taintScope whenTrue

                        let falseActions, falseScope, falseTaint =
                            checkSteps branchEnclosing scope taintScope whenFalse

                        // Only steps present in BOTH arms with matching result types remain in scope after Choose;
                        // steps before Choose remain in scope.
                        let mergedAfter =
                            trueScope
                            |> Map.filter (fun k v -> scope.ContainsKey k || (falseScope |> Map.tryFind k = Some v))

                        let mergedTaintAfter =
                            mergedAfter
                            |> Map.map (fun k _ ->
                                match taintScope |> Map.tryFind k with
                                | Some preTaint -> preTaint
                                | None ->
                                    let lt = trueTaint |> Map.tryFind k |> Option.defaultValue Set.empty
                                    let rt = falseTaint |> Map.tryFind k |> Option.defaultValue Set.empty
                                    Set.union lt rt)

                        let act =
                            PlanAction.Choose(cond, PlanAction.Sequence trueActions, PlanAction.Sequence falseActions)

                        accActions @ [ act ], mergedAfter, mergedTaintAfter)
                ([], inScope, inScopeTaint)

        let loweredSteps, finalScope, _ =
            checkSteps Set.empty Map.empty Map.empty plan.Steps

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
                | ValueExpr.Literal lit ->
                    match Json.firstRenderFault true lit with
                    | Some fault ->
                        faults.Add(PlanValidationFault.InvalidOutputProjection(outName, RenderFault.describe fault))
                    | None -> ()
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
                        match resolveSlotPath idl prodType Optionality.Required path with
                        | Error reason -> faults.Add(PlanValidationFault.InvalidOutputProjection(outName, reason))
                        | Ok(SlotShape.OmittedOptional inner) ->
                            faults.Add(
                                PlanValidationFault.InvalidOutputProjection(
                                    outName,
                                    $"output '{outName}' cannot bind optional field ({renderType inner}) to a required output slot"
                                )
                            )
                        | Ok(SlotShape.Required _ | SlotShape.TaggedOption _) -> ()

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
        (planIdl: Idl)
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
                    | PlanAction.Invoke(_, decl, _) -> ActionView.Leaf decl
            Lower =
                fun _ action (PlanStore bindings) ->
                    match action with
                    | PlanAction.Invoke(inv, _, programAuthors) ->
                        match methods |> Map.tryFind inv.Method with
                        | None -> LeafOutcome.Refuse("unknown-method:" + inv.Method)
                        | Some entry ->
                            let declaredMap =
                                entry.Descriptor.Method.Arguments |> List.map (fun a -> a.Name, a) |> Map.ofList

                            let resolvedArgs =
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
                                            | ValueExpr.Hole(sid, path) ->
                                                match bindings |> Map.tryFind sid with
                                                | None -> Error $"unbound hole step '{sid}'"
                                                | Some sv ->
                                                    PlanSchema.resolveUntypedStoreArg planIdl sv path argDecl
                                                    |> Result.map (function
                                                        | Some rv -> (argName, rv) :: pairs
                                                        | None -> pairs))

                            match resolvedArgs with
                            | Error reason -> LeafOutcome.Refuse reason
                            | Ok pairs ->
                                let sortedPairs =
                                    pairs |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))

                                match Request.ofJson entry.Descriptor (JObj sortedPairs) with
                                | Error err -> LeafOutcome.Refuse(DecodeError.render err)
                                | Ok admitted ->
                                    match Request.write entry.Descriptor admitted with
                                    | Error reason -> LeafOutcome.Refuse reason
                                    | Ok canonicalBody ->
                                        let effectiveAuthors =
                                            Set.union (Set.ofList programAuthors) (PlanSchema.intrinsicAuthors entry)
                                            |> PlanSchema.sortEntityRefs

                                        LeafOutcome.Emit {
                                            StepId = inv.StepId
                                            Method = entry.Name
                                            EffectKind = entry.EffectKind
                                            Destination = destinationLabel entry.Destination
                                            CanonicalArguments = canonicalBody
                                            ProgramAuthors = effectiveAuthors
                                        }
                    | _ -> LeafOutcome.Decline
            Describe =
                fun action ->
                    match action with
                    | PlanAction.Sequence xs -> $"sequence({xs.Length})"
                    | PlanAction.Assign(key, _) -> $"assign({key})"
                    | PlanAction.Choose _ -> "choose"
                    | PlanAction.Invoke(inv, _, _) -> $"rpc({inv.StepId}:{inv.Method})"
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
                    let sortedAuthors = PlanSchema.sortEntityRefs eff.ProgramAuthors

                    let fields = [
                        yield "arguments", JStr eff.CanonicalArguments
                        match eff.Destination with
                        | Some d -> yield "destination", JStr d
                        | None -> ()
                        yield "kind", JStr eff.EffectKind
                        yield "method", JStr eff.Method
                        if not sortedAuthors.IsEmpty then
                            yield "programAuthors", JArr(sortedAuthors |> List.map PolicyCodec.encodeEntityRef)
                        yield "stepId", JStr eff.StepId
                    ]

                    Canonical.write Rendering.CrossHost (JObj fields)
            Decode =
                fun j ->
                    match j with
                    | JObj fields ->
                        let find k =
                            fields |> List.tryPick (fun (name, v) -> if name = k then Some v else None)

                        let decodeAuthors () =
                            match find "programAuthors" with
                            | None -> Ok []
                            | Some(JArr items) ->
                                (Ok [], items)
                                ||> List.fold (fun acc item ->
                                    match acc with
                                    | Error e -> Error e
                                    | Ok refs ->
                                        match PolicyCodec.decodeEntityRef "$.programAuthors" item with
                                        | Ok r -> Ok(r :: refs)
                                        | Error detail ->
                                            Error {
                                                Class = "malformed-effect"
                                                Detail = detail
                                            })
                                |> Result.map PlanSchema.sortEntityRefs
                            | Some _ ->
                                Error {
                                    Class = "malformed-effect"
                                    Detail = "programAuthors must be an array of EntityRef objects"
                                }

                        match find "stepId", find "method", find "kind", find "arguments", decodeAuthors () with
                        | Some(JStr sid), Some(JStr m), Some(JStr k), Some(JStr args), Ok authors ->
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
                                ProgramAuthors = authors
                            }
                        | _, _, _, _, Error err -> Error err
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

    /// Merge two `Fuaran.Core.Idl.HardenPolicy` declarations commutatively and associatively: undeclared (`""`)
    /// string fields act as the identity element, identical non-empty declarations collapse idempotently, conflicting
    /// non-empty declarations refuse with the field name, and `TransparentUnions` combines as an ordinal-sorted union
    /// refusing conflicting transparent cases for the same union name.
    let mergeHardenPolicy (a: HardenPolicy) (b: HardenPolicy) : Result<HardenPolicy, string> =
        let mergeField (fieldName: string) (x: string) (y: string) : Result<string, string> =
            if String.IsNullOrEmpty x then Ok y
            elif String.IsNullOrEmpty y then Ok x
            elif String.Equals(x, y, StringComparison.Ordinal) then Ok x
            else Error $"HardenPolicy.{fieldName}"

        let mergeTransparentUnions
            (xs: (string * string) list)
            (ys: (string * string) list)
            : Result<(string * string) list, string> =
            let combined =
                (xs @ ys)
                |> List.sortWith (fun (u1, c1) (u2, c2) ->
                    let cu = String.CompareOrdinal(u1, u2)
                    if cu <> 0 then cu else String.CompareOrdinal(c1, c2))

            let rec loop (seen: Map<string, string>) (acc: (string * string) list) (rest: (string * string) list) =
                match rest with
                | [] -> Ok(List.rev acc)
                | (u, c) :: tail ->
                    match seen |> Map.tryFind u with
                    | None -> loop (Map.add u c seen) ((u, c) :: acc) tail
                    | Some prev when String.Equals(prev, c, StringComparison.Ordinal) -> loop seen acc tail
                    | Some _ -> Error $"HardenPolicy.TransparentUnions:{u}"

            loop Map.empty [] combined

        mergeField "GatedKind" a.GatedKind b.GatedKind
        |> Result.bind (fun gatedKind ->
            mergeField "PlaceholderKind" a.PlaceholderKind b.PlaceholderKind
            |> Result.bind (fun placeholderKind ->
                mergeField "PlaceholderField" a.PlaceholderField b.PlaceholderField
                |> Result.bind (fun placeholderField ->
                    mergeField "TextLiteralCase" a.TextLiteralCase b.TextLiteralCase
                    |> Result.bind (fun textLiteralCase ->
                        mergeField "TextLiteralField" a.TextLiteralField b.TextLiteralField
                        |> Result.bind (fun textLiteralField ->
                            mergeField "ValueLiteralCase" a.ValueLiteralCase b.ValueLiteralCase
                            |> Result.bind (fun valueLiteralCase ->
                                mergeField "ValueLiteralField" a.ValueLiteralField b.ValueLiteralField
                                |> Result.bind (fun valueLiteralField ->
                                    mergeTransparentUnions a.TransparentUnions b.TransparentUnions
                                    |> Result.map (fun transparentUnions -> {
                                        GatedKind = gatedKind
                                        PlaceholderKind = placeholderKind
                                        PlaceholderField = placeholderField
                                        TextLiteralCase = textLiteralCase
                                        TextLiteralField = textLiteralField
                                        ValueLiteralCase = valueLiteralCase
                                        ValueLiteralField = valueLiteralField
                                        TransparentUnions = transparentUnions
                                    }))))))))

    /// Assign unique identifier-safe `CaseTag` values across `descriptors` (sorted ordinally by `(Contract,
    /// Method.Id)`), iterating until every emitted tag in the `RpcCall` union is strictly distinct.
    let private assignUniqueCaseTags (descriptors: MethodDescriptor list) : Map<string, string> =
        let mutable tags =
            descriptors
            |> List.map (fun d -> MethodDescriptor.name d, d, d.Contract + "_" + d.Method.Id)

        let mutable round = 0
        let mutable hasDuplicates = true

        while hasDuplicates do
            let colliding =
                tags
                |> List.countBy (fun (_, _, tag) -> tag)
                |> List.filter (fun (_, count) -> count > 1)
                |> List.map fst
                |> Set.ofList

            if Set.isEmpty colliding then
                hasDuplicates <- false
            else
                round <- round + 1

                let _, nextTags =
                    ((Map.empty<string, int>, []), tags)
                    ||> List.fold (fun (groupCounts, acc) (fullName, d, tag) ->
                        if Set.contains tag colliding then
                            let nextTag, nextCounts =
                                if round = 1 then
                                    "M" + string d.Contract.Length + "_" + d.Contract + "_" + d.Method.Id, groupCounts
                                else
                                    let rank = (groupCounts |> Map.tryFind tag |> Option.defaultValue 0) + 1
                                    tag + "_" + string rank, Map.add tag rank groupCounts

                            nextCounts, (fullName, d, nextTag) :: acc
                        else
                            groupCounts, (fullName, d, tag) :: acc)

                tags <- List.rev nextTags

        tags |> List.map (fun (fullName, _, tag) -> fullName, tag) |> Map.ofList

    /// Project a list of `Fuaran.RPC` contract documents under `config` into a closed `ContractVocabulary`.
    let projectWith
        (config: ProjectionConfig)
        (documents: ContractDocument list)
        : Result<ContractVocabulary, ProjectionFault> =
        if documents.IsEmpty then
            Error ProjectionFault.NoContracts
        else
            let orderedDocuments =
                documents
                |> List.sortWith (fun a b -> String.CompareOrdinal(a.Identity, b.Identity))

            let seenContracts = System.Collections.Generic.HashSet<string>()

            let duplicateContract =
                orderedDocuments
                |> List.collect (fun doc -> doc.Declaration.Contracts |> List.map _.Name)
                |> List.tryFind (fun name -> not (seenContracts.Add name))

            match duplicateContract with
            | Some dup -> Error(ProjectionFault.DuplicateContract dup)
            | None ->
                let mergedHardenResult =
                    (Ok HardenPolicy.Undeclared, orderedDocuments)
                    ||> List.fold (fun acc doc ->
                        acc |> Result.bind (fun cur -> mergeHardenPolicy cur doc.Declaration.Harden))
                    |> Result.mapError ProjectionFault.ConflictingTypeDeclaration

                let allEnums = orderedDocuments |> List.collect (fun d -> d.Declaration.Enums)
                let allUnions = orderedDocuments |> List.collect (fun d -> d.Declaration.Unions)
                let allRecords = orderedDocuments |> List.collect (fun d -> d.Declaration.Records)

                let allDefaults =
                    orderedDocuments
                    |> List.collect (fun d -> d.Declaration.Defaults)
                    |> List.distinct
                    |> List.sortWith (fun a b ->
                        let ck = String.CompareOrdinal(a.Kind, b.Kind)

                        if ck <> 0 then
                            ck
                        else
                            String.CompareOrdinal(a.Field, b.Field))

                match
                    mergedHardenResult,
                    mergeDecls<IdlEnum> _.Name allEnums,
                    mergeDecls<IdlUnion> _.Name allUnions,
                    mergeDecls<IdlRecord> _.Name allRecords
                with
                | Error e, _, _, _
                | _, Error e, _, _
                | _, _, Error e, _
                | _, _, _, Error e -> Error e
                | Ok baseHarden, Ok mergedEnums, Ok mergedUnions, Ok mergedRecords ->
                    let allDescriptors =
                        orderedDocuments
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
                            // Assign unique identifier-safe CaseTags iteratively until zero collisions remain
                            let caseTagsByMethod = assignUniqueCaseTags callableDescriptors

                            let caseTagOf (d: MethodDescriptor) : string =
                                caseTagsByMethod.[MethodDescriptor.name d]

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
                                                    |> List.map (fun a -> a.Name, a)
                                                    |> Map.ofList

                                                (Ok(), comp.Arguments |> Map.toList)
                                                ||> List.fold (fun acc (targetArgName, binding) ->
                                                    match acc with
                                                    | Error e -> Error e
                                                    | Ok() ->
                                                        let targetArg = targetArgs.[targetArgName]

                                                        let expectedSlot =
                                                            PlanSchema.classifySlot
                                                                mergedTypeIdl
                                                                targetArg.Type
                                                                targetArg.Opt

                                                        match binding with
                                                        | CompensationValue.Literal lit ->
                                                            match
                                                                PlanSchema.validateArgumentLiteral
                                                                    target.Descriptor.Document.Declaration
                                                                    targetArg
                                                                    lit
                                                            with
                                                            | Ok() -> Ok()
                                                            | Error detail ->
                                                                Error(
                                                                    ProjectionFault.InvalidCompensationBinding(
                                                                        entry.Name,
                                                                        comp.CompensatingMethod,
                                                                        detail
                                                                    )
                                                                )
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
                                                            | Some forwardArg ->
                                                                if
                                                                    (forwardArg.Opt = Optionality.Optional
                                                                     || (PlanSchema.tryUnwrapOptionUnion
                                                                             mergedTypeIdl
                                                                             forwardArg.Type)
                                                                         .IsSome)
                                                                    && not argTail.IsEmpty
                                                                then
                                                                    Error(
                                                                        ProjectionFault.InvalidCompensationBinding(
                                                                            entry.Name,
                                                                            comp.CompensatingMethod,
                                                                            $"forward argument '{argHead}' is optional and cannot be dereferenced further"
                                                                        )
                                                                    )
                                                                else
                                                                    match
                                                                        PlanSchema.resolveSlotPath
                                                                            mergedTypeIdl
                                                                            forwardArg.Type
                                                                            forwardArg.Opt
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
                                                                    | Ok resolvedSlot when
                                                                        PlanSchema.slotsCompatible
                                                                            resolvedSlot
                                                                            expectedSlot
                                                                        ->
                                                                        Ok()
                                                                    | Ok resolvedSlot ->
                                                                        Error(
                                                                            ProjectionFault.InvalidCompensationBinding(
                                                                                entry.Name,
                                                                                comp.CompensatingMethod,
                                                                                $"argument path '{argHead}' ({PlanSchema.describeSlot resolvedSlot}) does not match compensating parameter '{targetArgName}' ({PlanSchema.describeSlot expectedSlot})"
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
                                                                    PlanSchema.resolveSlotPath
                                                                        mergedTypeIdl
                                                                        resType
                                                                        Optionality.Required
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
                                                                | Ok resolvedSlot when
                                                                    PlanSchema.slotsCompatible
                                                                        resolvedSlot
                                                                        expectedSlot
                                                                    ->
                                                                    Ok()
                                                                | Ok resolvedSlot ->
                                                                    Error(
                                                                        ProjectionFault.InvalidCompensationBinding(
                                                                            entry.Name,
                                                                            comp.CompensatingMethod,
                                                                            $"result path ({PlanSchema.describeSlot resolvedSlot}) does not match compensating parameter '{targetArgName}' ({PlanSchema.describeSlot expectedSlot})"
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
                                    let witness = buildWitness planIdl provisionalMap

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

    /// Encode an `RpcPlan` as a `CheckedPlanIdl`-conforming canonical `JVal` using `vocabulary`'s `RpcCall` case tags.
    let encodePlanJson (vocabulary: ContractVocabulary) (plan: RpcPlan) : Result<JVal, string> =
        let encodeInvocation (inv: RpcInvocation) : Result<JVal, string> =
            match vocabulary.Methods |> Map.tryFind inv.Method with
            | None -> Error $"unknown method '{inv.Method}' in vocabulary on step '{inv.StepId}'"
            | Some entry ->
                let declaredArgs =
                    entry.Descriptor.Method.Arguments |> List.map _.Name |> Set.ofList

                let sortedArgs =
                    inv.Arguments
                    |> Map.toList
                    |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))

                let encodedArgsResult =
                    (Ok [], sortedArgs)
                    ||> List.fold (fun acc (argName, expr) ->
                        match acc with
                        | Error e -> Error e
                        | Ok fields ->
                            if argName = "$type" then
                                Error $"invalid argument name '$type' on step '{inv.StepId}'"
                            elif not (Set.contains argName declaredArgs) then
                                Error
                                    $"undeclared argument '{argName}' for method '{entry.Name}' on step '{inv.StepId}'"
                            else
                                Ok((argName, PlanSchema.encodeValueExpr expr) :: fields))

                encodedArgsResult
                |> Result.map (fun revFields ->
                    let callObj = Canonical.typed entry.CaseTag (List.rev revFields)
                    JObj [ "call", callObj; "stepId", JStr inv.StepId ])

        let encodeList (f: 'A -> Result<JVal, string>) (xs: 'A list) : Result<JVal list, string> =
            (Ok [], xs)
            ||> List.fold (fun acc x ->
                match acc with
                | Error e -> Error e
                | Ok ys -> f x |> Result.map (fun y -> y :: ys))
            |> Result.map List.rev

        let rec encodeStep (step: PlanStep) : Result<JVal, string> =
            match step with
            | PlanStep.Call inv ->
                encodeInvocation inv
                |> Result.map (fun node -> Canonical.typed "Call" [ "invocation", node ])
            | PlanStep.ParallelReads invs ->
                encodeList encodeInvocation invs
                |> Result.map (fun nodes -> Canonical.typed "ParallelReads" [ "invocations", JArr nodes ])
            | PlanStep.Choose(cond, whenTrue, whenFalse) ->
                encodeList encodeStep whenTrue
                |> Result.bind (fun tNodes ->
                    encodeList encodeStep whenFalse
                    |> Result.map (fun fNodes ->
                        Canonical.typed "Choose" [
                            "condition", PlanSchema.encodeValueExpr cond
                            "whenFalse", JArr fNodes
                            "whenTrue", JArr tNodes
                        ]))

        encodeList encodeStep plan.Steps
        |> Result.map (fun stepNodes ->
            let outputNodes =
                plan.Outputs
                |> List.map (fun (name, expr) -> JObj [ "name", JStr name; "value", PlanSchema.encodeValueExpr expr ])

            JObj [ "outputs", JArr outputNodes; "steps", JArr stepNodes ])

    /// Encode an `RpcPlan` as canonical `CheckedPlanIdl` JSON text for storage, transport, or cross-process
    /// `NeedsApproval` resumption.
    let encodePlan (vocabulary: ContractVocabulary) (plan: RpcPlan) : Result<string, string> =
        encodePlanJson vocabulary plan
        |> Result.bind (Canonical.tryWrite Rendering.CrossHost)

    /// Totally decode a `CheckedPlanIdl` `JVal` back into an `RpcPlan` using `vocabulary`'s closed `RpcCall` tag map.
    let decodePlanJson (vocabulary: ContractVocabulary) (value: JVal) : Result<RpcPlan, PlanDecodeError> =
        let byCaseTag =
            vocabulary.Methods
            |> Map.toList
            |> List.map (fun (_, entry) -> entry.CaseTag, entry)
            |> Map.ofList

        let readObjectMap (path: string) (jval: JVal) : Result<Map<string, JVal>, PlanDecodeError> =
            match jval with
            | JObj fields ->
                (Ok Map.empty, fields)
                ||> List.fold (fun acc (k, v) ->
                    match acc with
                    | Error e -> Error e
                    | Ok m ->
                        if m.ContainsKey k then
                            Error(PlanDecodeError.InvalidStructure(path, $"duplicate field '{k}'"))
                        else
                            Ok(Map.add k v m))
            | other -> Error(PlanDecodeError.InvalidStructure(path, $"expected JSON object, got {JVal.kindName other}"))

        let readExactObject
            (path: string)
            (requiredKeys: string list)
            (jval: JVal)
            : Result<Map<string, JVal>, PlanDecodeError> =
            readObjectMap path jval
            |> Result.bind (fun m ->
                let expectedSet = Set.ofList requiredKeys

                let unexpected =
                    m
                    |> Map.toList
                    |> List.map fst
                    |> List.tryFind (fun k -> not (Set.contains k expectedSet))

                match unexpected with
                | Some extra -> Error(PlanDecodeError.InvalidStructure(path, $"unexpected field '{extra}'"))
                | None ->
                    match requiredKeys |> List.tryFind (fun k -> not (m.ContainsKey k)) with
                    | Some missing ->
                        Error(PlanDecodeError.InvalidStructure(path, $"missing required field '{missing}'"))
                    | None -> Ok m)

        let readString (path: string) (jval: JVal) : Result<string, PlanDecodeError> =
            match jval with
            | JStr s -> Ok s
            | other -> Error(PlanDecodeError.InvalidStructure(path, $"expected string, got {JVal.kindName other}"))

        let readArrayWith
            (path: string)
            (decodeItem: string -> JVal -> Result<'A, PlanDecodeError>)
            (jval: JVal)
            : Result<'A list, PlanDecodeError> =
            match jval with
            | JArr items ->
                let rec loop (idx: int) (acc: 'A list) (rest: JVal list) =
                    match rest with
                    | [] -> Ok(List.rev acc)
                    | item :: tail ->
                        match decodeItem $"{path}[{idx}]" item with
                        | Error e -> Error e
                        | Ok decoded -> loop (idx + 1) (decoded :: acc) tail

                loop 0 [] items
            | other -> Error(PlanDecodeError.InvalidStructure(path, $"expected array, got {JVal.kindName other}"))

        let decodeValueExpr (path: string) (jval: JVal) : Result<ValueExpr, PlanDecodeError> =
            readObjectMap path jval
            |> Result.bind (fun m ->
                match m |> Map.tryFind "$type" with
                | Some(JStr "Literal") ->
                    readExactObject path [ "$type"; "value" ] jval
                    |> Result.map (fun exact -> ValueExpr.Literal exact.["value"])
                | Some(JStr "Hole") ->
                    readExactObject path [ "$type"; "path"; "stepId" ] jval
                    |> Result.bind (fun exact ->
                        readString (path + ".stepId") exact.["stepId"]
                        |> Result.bind (fun stepId ->
                            readArrayWith (path + ".path") readString exact.["path"]
                            |> Result.map (fun segments -> ValueExpr.Hole(stepId, segments))))
                | Some(JStr unknownTag) ->
                    Error(PlanDecodeError.InvalidStructure(path, $"unknown RpcHoleOrLiteral '$type' '{unknownTag}'"))
                | _ ->
                    Error(
                        PlanDecodeError.InvalidStructure(path, "expected RpcHoleOrLiteral object with string '$type'")
                    ))

        let decodeInvocation (path: string) (jval: JVal) : Result<RpcInvocation, PlanDecodeError> =
            readExactObject path [ "call"; "stepId" ] jval
            |> Result.bind (fun nodeMap ->
                readString (path + ".stepId") nodeMap.["stepId"]
                |> Result.bind (fun stepId ->
                    let callPath = path + ".call"

                    readObjectMap callPath nodeMap.["call"]
                    |> Result.bind (fun callMap ->
                        match callMap |> Map.tryFind "$type" with
                        | Some(JStr caseTag) ->
                            match byCaseTag |> Map.tryFind caseTag with
                            | None -> Error(PlanDecodeError.UnknownCallTag(callPath, caseTag))
                            | Some entry ->
                                let declaredArgs =
                                    entry.Descriptor.Method.Arguments |> List.map _.Name |> Set.ofList

                                (Ok Map.empty, callMap |> Map.toList)
                                ||> List.fold (fun acc (argName, argVal) ->
                                    match acc with
                                    | Error e -> Error e
                                    | Ok args ->
                                        if argName = "$type" then
                                            Ok args
                                        elif not (Set.contains argName declaredArgs) then
                                            Error(
                                                PlanDecodeError.UnknownArgument(
                                                    callPath + "." + argName,
                                                    entry.Name,
                                                    argName
                                                )
                                            )
                                        else
                                            decodeValueExpr (callPath + "." + argName) argVal
                                            |> Result.map (fun expr -> Map.add argName expr args))
                                |> Result.map (fun args -> {
                                    StepId = stepId
                                    Method = entry.Name
                                    Arguments = args
                                })
                        | _ ->
                            Error(
                                PlanDecodeError.InvalidStructure(
                                    callPath,
                                    "expected RpcCall object with string '$type'"
                                )
                            ))))

        let rec decodeStep (path: string) (jval: JVal) : Result<PlanStep, PlanDecodeError> =
            readObjectMap path jval
            |> Result.bind (fun m ->
                match m |> Map.tryFind "$type" with
                | Some(JStr "Call") ->
                    readExactObject path [ "$type"; "invocation" ] jval
                    |> Result.bind (fun exact ->
                        decodeInvocation (path + ".invocation") exact.["invocation"]
                        |> Result.map PlanStep.Call)
                | Some(JStr "ParallelReads") ->
                    readExactObject path [ "$type"; "invocations" ] jval
                    |> Result.bind (fun exact ->
                        readArrayWith (path + ".invocations") decodeInvocation exact.["invocations"]
                        |> Result.map PlanStep.ParallelReads)
                | Some(JStr "Choose") ->
                    readExactObject path [ "$type"; "condition"; "whenFalse"; "whenTrue" ] jval
                    |> Result.bind (fun exact ->
                        decodeValueExpr (path + ".condition") exact.["condition"]
                        |> Result.bind (fun cond ->
                            readArrayWith (path + ".whenTrue") decodeStep exact.["whenTrue"]
                            |> Result.bind (fun whenTrue ->
                                readArrayWith (path + ".whenFalse") decodeStep exact.["whenFalse"]
                                |> Result.map (fun whenFalse -> PlanStep.Choose(cond, whenTrue, whenFalse)))))
                | Some(JStr unknownTag) ->
                    Error(PlanDecodeError.InvalidStructure(path, $"unknown RpcPlanStep '$type' '{unknownTag}'"))
                | _ -> Error(PlanDecodeError.InvalidStructure(path, "expected RpcPlanStep object with string '$type'")))

        let decodeOutput (path: string) (jval: JVal) : Result<string * ValueExpr, PlanDecodeError> =
            readExactObject path [ "name"; "value" ] jval
            |> Result.bind (fun exact ->
                readString (path + ".name") exact.["name"]
                |> Result.bind (fun name ->
                    decodeValueExpr (path + ".value") exact.["value"]
                    |> Result.map (fun expr -> name, expr)))

        readExactObject "$" [ "outputs"; "steps" ] value
        |> Result.bind (fun root ->
            readArrayWith "$.steps" decodeStep root.["steps"]
            |> Result.bind (fun steps ->
                readArrayWith "$.outputs" decodeOutput root.["outputs"]
                |> Result.map (fun outputs -> { Steps = steps; Outputs = outputs })))

    /// Totally decode a canonical `CheckedPlanIdl` JSON string back into an `RpcPlan` using `vocabulary`.
    let decodePlan (vocabulary: ContractVocabulary) (json: string) : Result<RpcPlan, PlanDecodeError> =
        Canonical.read json
        |> Result.mapError PlanDecodeError.InvalidJson
        |> Result.bind (decodePlanJson vocabulary)

    /// Lower a `RpcPlan` into its `Fuaran.Program.Bounded` `PlanAction` tree after structural validation.
    let lowerPlanAction
        (vocabulary: ContractVocabulary)
        (plan: RpcPlan)
        : Result<PlanAction, PlanValidationFault list> =
        PlanSchema.validateAndLower vocabulary.PlanIdl vocabulary.Methods plan

    /// Build a `Fuaran.Program.Runtime.EffectRegistry` pre-populated with every callable method in `vocabulary` and
    /// gated by `Fuaran.Policy` across all transitive `ProgramAuthors` and UTF-8 `PayloadBytes`.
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

        let coreGate: PolicyGate<int64 option, string, RpcEffect> = {
            Policy = policy.PolicyId
            Decide =
                fun nowOpt _kind eff ->
                    let argsVal =
                        match Canonical.read eff.CanonicalArguments with
                        | Ok j -> j
                        | Error _ -> JObj []

                    let classes, dest, intrinsicSet =
                        match vocabulary.Methods |> Map.tryFind eff.Method with
                        | Some entry -> entry.ActionClasses, entry.Destination, PlanSchema.intrinsicAuthors entry
                        | None -> [], RequestDestination.Absent, Set.empty

                    let effectiveAuthors =
                        Set.union (Set.ofList eff.ProgramAuthors) intrinsicSet
                        |> PlanSchema.sortEntityRefs

                    let authorSlots =
                        if effectiveAuthors.IsEmpty then
                            [ None ]
                        else
                            effectiveAuthors |> List.map Some

                    let payloadBytes = PlanSchema.utf8PayloadBytes eff.CanonicalArguments

                    let verdicts =
                        authorSlots
                        |> List.map (fun authorOpt ->
                            let req: PolicyRequest = {
                                Principal = principal
                                Action = { Id = eff.Method; Classes = classes }
                                Resource = resource
                                Context = {
                                    Arguments = argsVal
                                    Destination = dest
                                    PayloadBytes = payloadBytes
                                    Now = nowOpt
                                    ProgramAuthor = authorOpt
                                }
                                WindowCounters = Map.empty
                                Grant = None
                                ConsumedGrantIds = Set.empty
                            }

                            PolicyEvaluator.evaluate policy req)

                    PolicyVerdict.all verdicts |> PolicyVerdict.toCoreDecision
        }

        EffectRegistry.withPolicyGate coreGate withPerformers
