// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Generator

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.Core.Idl.Codegen.Types
open Fuaran.RPC

/// What the F* target says of the kinds the methods add: which it models, and which it refuses and why.
type ModelVerdict = {
    /// The kinds the model and its theorems cover, in the plan's order.
    Modelled: string list
    /// The kinds the target cannot model, each with its reason. They are named, never dropped.
    Refused: (string * string) list
}

/// The evidence: what the document declares, as documents another tool can check. Every one is what
/// `Fuaran.Core.Idl` or `Fuaran.Core.Idl.Codegen` emits for the document; none is written by hand.
///
///   * `contract.json`: the document in its canonical text, whose SHA-256 is the contract identity.
///   * `capabilities.json`: per method, the capability `ContractProjection.capabilityOf` projects it to, with the
///     shape and the authority the capability does not carry.
///   * `schema.json`: the JSON Schema of the document's declarations.
///   * `arguments.schema.json`: the JSON Schema of each method's arguments, by method name.
///   * `<Module>.Model.fst` and `<Module>.ModelProofs.fst`: the F* model of each method's arguments and result, and the
///     round-trip theorems over it, for the kinds the F* target models.
module internal Evidence =

    let private readable (projection: string) (text: string) : Result<JVal, Refusal> =
        match Decoder.parse ReadOptions.strict text with
        | Ok value -> Ok value
        | Error e -> Error(Refusal.EmitterShape(projection, "what was emitted is not JSON: " + DecodeError.render e))

    let private emitted (projection: string) (r: Result<'T, CodegenError>) : Result<'T, Refusal> =
        r |> Result.mapError (fun e -> Refusal.Emitter(projection, e))

    let private contract (plan: Plan) : GeneratedFile = {
        Name = "contract.json"
        Text = plan.Document.Text + "\n"
    }

    let private capabilities (plan: Plan) : GeneratedFile =
        let idl = plan.Document.Declaration

        let entry (c: IdlContract) (m: MethodPlan) : JVal =
            let d = m.Descriptor

            JObj [
                "method", JStr(MethodDescriptor.name d)
                "shape", JStr(Text.shape d.Method)
                "authority", JArr(d.Method.Authority |> List.map JStr)
                "capability",
                CapabilityCodec.encodeJson (ContractProjection.capabilityOf idl Placement.Server c d.Method)
            ]

        {
            Name = "capabilities.json"
            Text =
                Plan.contracts plan
                |> List.collect (fun (c, methods) -> methods |> List.map (entry c))
                |> JArr
                |> Artifact.renderJson
        }

    let private schema (plan: Plan) : Result<GeneratedFile, Refusal> =
        let projection = "the JSON Schema of the declarations"

        emitted
            projection
            (Gen.jsonSchema {
                plan.Document.Declaration with
                    Contracts = []
            })
        |> Result.bind (readable projection)
        |> Result.map (fun value -> {
            Name = "schema.json"
            Text = Artifact.renderJson value
        })

    let private argumentSchemas (plan: Plan) : Result<GeneratedFile, Refusal> =
        let projection = "the JSON Schema of the methods' arguments"

        emitted projection (Gen.contractArgumentSchemas plan.Document.Declaration)
        |> Result.bind (fun schemas ->
            (Ok [], plan.Methods)
            ||> List.fold (fun acc m ->
                let name = MethodDescriptor.name m.Descriptor

                match acc, schemas |> List.tryFind (fun (n, _) -> n = name) with
                | Error e, _ -> Error e
                | Ok _, None -> Error(Refusal.EmitterShape(projection, $"no schema was emitted for '{name}'"))
                | Ok known, Some(_, text) ->
                    readable projection text |> Result.map (fun value -> known @ [ name, value ])))
        |> Result.map (fun members -> {
            Name = "arguments.schema.json"
            Text = Artifact.renderJson (JObj members)
        })

    /// The F* target's verdict on the kinds the methods add.
    let verdict (plan: Plan) : ModelVerdict =
        let added = Plan.added plan

        let verdicts =
            FStarTarget.partition (Plan.withKinds plan)
            |> List.filter (fun v -> List.contains v.Tag added)

        {
            Modelled = verdicts |> List.filter (fun v -> v.Refusal.IsNone) |> List.map _.Tag
            Refused =
                verdicts
                |> List.choose (fun v -> v.Refusal |> Option.map (fun why -> v.Tag, why))
        }

    /// The name of the F* modules' common stem: the namespace, each part capitalised as F* requires.
    let modelStem (plan: Plan) : string =
        plan.Namespace.Split('.') |> Array.map Plan.capitalised |> String.concat "."

    let private model (plan: Plan) : Result<GeneratedFile list, Refusal> =
        match (verdict plan).Modelled with
        | [] -> Ok []
        | tags ->
            let idl = Plan.withKinds plan
            let modelName = modelStem plan + ".Model"
            // The model's own header names its theorems' module `<model>Proofs`.
            let proofsName = modelName + "Proofs"

            let provenance: Provenance = {
                Origin = [
                    $"the contract document {plan.Document.Identity},"
                    "by Fuaran.RPC.Generator. DO NOT EDIT: regenerate it from that document and hold the"
                    "committed file to a fresh generation."
                ]
                Proves = [
                    "TYPES of the methods the contract document declares: each method's arguments and its result."
                ]
            }

            match
                emitted "the F* model" (FStarTarget.vocabularyModuleFrom provenance modelName idl tags),
                emitted "the F* theorems" (FStarTarget.proofsModuleFrom provenance proofsName modelName idl tags)
            with
            | Error e, _
            | _, Error e -> Error e
            | Ok modelText, Ok proofsText ->
                Ok [
                    {
                        Name = modelName + ".fst"
                        Text = (Text.lf modelText).TrimEnd('\n') + "\n"
                    }
                    {
                        Name = proofsName + ".fst"
                        Text = (Text.lf proofsText).TrimEnd('\n') + "\n"
                    }
                ]

    /// The evidence files.
    let files (plan: Plan) : Result<GeneratedFile list, Refusal> =
        match schema plan, argumentSchemas plan, model plan with
        | Error e, _, _
        | _, Error e, _
        | _, _, Error e -> Error e
        | Ok schema, Ok arguments, Ok fstar -> Ok([ contract plan; capabilities plan; schema; arguments ] @ fstar)
