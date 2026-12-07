// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Generator

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC

/// The TypeScript client, from the same document: three files.
///
///   * `codec.js` and `codec.d.ts`: the encoder, the decoder and the type declarations `Gen.typescriptModule` and
///     `Gen.typescriptDeclarations` write for the vocabulary in which each method's arguments and result are a kind.
///   * `client.ts`: what this generator adds. The client runtime (Templates/client-runtime.ts, copied unchanged),
///     then per method the types of its arguments and result, and per method of shape `call` a member that builds
///     the call.
///
/// As in F#, a method of shape `stream` or `job` gets its types and no member.
module internal TypeScriptClient =

    /// A text as a JavaScript string literal: its JSON spelling.
    let private js (s: string) : string =
        Canonical.write Rendering.CrossHost (JStr s)

    /// A text inside a documentation comment.
    let private doc (s: string) : string = (Text.oneLine s).Replace("*/", "* /")

    let private template (name: string) : string =
        let assembly = System.Reflection.Assembly.GetExecutingAssembly()

        match assembly.GetManifestResourceStream("Templates/" + name) with
        | null -> failwith $"the generator was built without its template {name}"
        | stream ->
            use reader = new System.IO.StreamReader(stream, System.Text.UTF8Encoding(false))
            Text.lf (reader.ReadToEnd())

    let private methodDoc (indent: string) (m: MethodPlan) : string list =
        let d = m.Descriptor

        let said =
            match d.Method.Doc with
            | Some text -> ": " + doc text
            | None -> "."

        [
            $"{indent}/**"
            $"{indent} * `{MethodDescriptor.name d}`, a {Text.shape d.Method}{said}"
            $"{indent} * {doc (Text.declares d.Method)}"
            $"{indent} */"
        ]

    /// The types of one method's arguments and result, and their names for the member that follows.
    let private methodTypes (discriminator: string) (m: MethodPlan) : string list =
        let name = MethodDescriptor.name m.Descriptor

        [
            match m.ArgumentsName with
            | Some arguments ->
                $"/** The arguments of `{name}`. */"
                $"export type {arguments} = Omit<{arguments}Spec, {js discriminator}>;"
            | None -> ()
            match m.ResultName with
            | Some result ->
                $"/** The result of `{name}`. */"
                $"export type {result} = {result}Spec[\"result\"];"
            | None -> ()
        ]

    let private call (m: MethodPlan) : string list =
        let d = m.Descriptor
        let serves = d.Method.Serves |> List.sort |> List.map string |> String.concat ", "
        let result = defaultArg m.ResultName "void"
        let idempotent = if d.Method.Idempotent then "true" else "false"

        let parameters, body =
            match m.ArgumentsName with
            | Some arguments -> $"args: {arguments}", $"argumentsText({js arguments}, args)"
            | None -> "", "\"{}\""

        let read =
            match m.ResultName with
            | Some name -> $"(body) => resultOf<{name}>({js name}, body)"
            | None -> "nothing"

        methodDoc "  " m
        @ [
            $"  {d.Method.Id}: ({parameters}): Call<{result}> => ({{"
            $"    contract: {js d.Contract},"
            $"    method: {js d.Method.Id},"
            $"    route: {js (MethodDescriptor.route d)},"
            $"    serves: [{serves}],"
            $"    idempotent: {idempotent},"
            $"    body: {body},"
            $"    read: {read},"
            "  }),"
        ]

    let private contractBlock (discriminator: string) (contract: IdlContract) (methods: MethodPlan list) : string list =
        let calls, others =
            methods
            |> List.partition (fun m -> m.Descriptor.Method.Shape = MethodShape.Call)

        let said =
            match contract.Doc with
            | Some text -> ": " + doc text
            | None -> "."

        let unbound =
            others
            |> List.map (fun m -> $"`{m.Descriptor.Method.Id}` ({Text.shape m.Descriptor.Method})")
            |> String.concat ", "

        let types = methods |> List.collect (methodTypes discriminator)

        (if List.isEmpty types then [] else "" :: types)
        @ [
            ""
            "/**"
            $" * The calls of the contract `{contract.Name}`{said}"
            " * One member per method of shape `call`; each builds a call, and `send` sends it."
            if not (List.isEmpty others) then
                $" * No member is generated for {unbound}: how such a method travels is not part of the core profile."
            " */"
            $"export const {contract.Name}Calls = {{"
        ]
        @ (calls |> List.collect call)
        @ [ "} as const;" ]

    /// The TypeScript files.
    let files (plan: Plan) : Result<GeneratedFile list, Refusal> =
        let idl = Plan.withKinds plan
        let tags = Plan.added plan
        let discriminator = idl.Wire.Discriminator

        match Gen.typescriptModule idl tags, Gen.typescriptDeclarations idl tags with
        | Error e, _ -> Error(Refusal.Emitter("the TypeScript codec", e))
        | _, Error e -> Error(Refusal.Emitter("the TypeScript declarations", e))
        | Ok codec, Ok declarations ->
            let specs = tags |> List.map (fun t -> t + "Spec")

            let client =
                Text.header "//" plan "The TypeScript client: the client runtime, then the calls of each contract."
                @ [
                    "import { decodeNode, encodeNode } from \"./codec.js\";"
                    "import type { "
                    + String.concat ", " ([ "DecodeRefusal"; "NodeKind" ] @ specs)
                    + " } from \"./codec.js\";"
                    ""
                    "/** The identity of the contract document this client is generated from. */"
                    $"export const contractIdentity = {js plan.Document.Identity};"
                    ""
                    "/** The member that tags a kind in the codec's documents. */"
                    $"const discriminator = {js discriminator};"
                    ""
                    (template "client-runtime.ts").TrimEnd('\n')
                    ""
                    "// ---------------------------------------------------------------------------------------------------------------"
                    "// The contracts."
                    "// ---------------------------------------------------------------------------------------------------------------"
                ]
                @ (Plan.contracts plan
                   |> List.collect (fun (c, methods) -> contractBlock discriminator c methods))

            Ok [
                {
                    Name = "codec.js"
                    Text = (Text.lf codec).TrimEnd('\n') + "\n"
                }
                {
                    Name = "codec.d.ts"
                    Text = (Text.lf declarations).TrimEnd('\n') + "\n"
                }
                {
                    Name = "client.ts"
                    Text = Text.lines client
                }
            ]
