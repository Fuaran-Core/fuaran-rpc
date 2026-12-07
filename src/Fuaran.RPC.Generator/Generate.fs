// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Generator

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC

/// One projection of a contract document: a name, and the files it writes for a plan.
type Projection = {
    /// The projection's name, as the manifest lists it.
    Name: string
    /// The files the projection writes, or why it writes none.
    Files: Plan -> Result<GeneratedFile list, Refusal>
}

/// The generator: a contract document in, a set of files out, or one refusal and no file.
[<RequireQualifiedAccess>]
module Generate =

    /// The projections, in the order their files are listed. A projection added to the family is one entry more
    /// here: it reads the same plan and its files join the same manifest.
    let projections: Projection list = [
        {
            Name = "fsharp-binding"
            Files = FSharpBinding.files
        }
        {
            Name = "mvu-effects"
            Files = MvuEffects.files
        }
        {
            Name = "typescript-client"
            Files = TypeScriptClient.files
        }
        {
            Name = "evidence"
            Files = Evidence.files
        }
    ]

    /// The name of the file that lists the others.
    [<Literal>]
    let ManifestName = "manifest.json"

    /// The manifest: what was generated from which document, and what was deliberately not.
    let private manifest (plan: Plan) (written: (string * GeneratedFile list) list) : GeneratedFile =
        let verdict = Evidence.verdict plan

        let method (m: MethodPlan) : JVal =
            let d = m.Descriptor

            JObj [
                "method", JStr(MethodDescriptor.name d)
                "shape", JStr(Text.shape d.Method)
                // A method of shape `call` travels by the core profile: it gets a binary codec and a dispatch entry
                // in `entries`. A stream or a job travels by a profile of its own, and is not callable by the core one.
                "callable", JBool(d.Method.Shape = MethodShape.Call)
            ]

        let value =
            JObj [
                "generator", JStr "Fuaran.RPC.Generator"
                "contractIdentity", JStr plan.Document.Identity
                "namespace", JStr plan.Namespace
                "projections",
                JArr(
                    written
                    |> List.map (fun (name, files) ->
                        JObj [ "name", JStr name; "files", JArr(files |> List.map (fun f -> JStr f.Name)) ])
                )
                "methods", JArr(plan.Methods |> List.map method)
                "model",
                JObj [
                    "modelled", JArr(verdict.Modelled |> List.map JStr)
                    "refused",
                    JArr(
                        verdict.Refused
                        |> List.map (fun (kind, why) -> JObj [ "kind", JStr kind; "reason", JStr why ])
                    )
                ]
            ]

        {
            Name = ManifestName
            Text = Artifact.renderJson value
        }

    /// Every file a plan generates, the manifest last.
    let files (plan: Plan) : Result<GeneratedFile list, Refusal> =
        (Ok [], projections)
        ||> List.fold (fun acc projection ->
            match acc with
            | Error e -> Error e
            | Ok written ->
                projection.Files plan
                |> Result.map (fun files -> written @ [ projection.Name, files ]))
        |> Result.map (fun written -> (written |> List.collect snd) @ [ manifest plan written ])

    /// Generate from the text of a contract document into the namespace `ns`: every file, or one refusal.
    let run (ns: string) (text: string) : Result<GeneratedFile list, Refusal> = Plan.make ns text |> Result.bind files
