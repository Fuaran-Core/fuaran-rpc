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
///   * `client.ts`: what this generator adds. The contract document in canonical text, the client runtime
///     (Templates/client-runtime.ts, copied unchanged), then per method the types of its arguments and result, and
///     per method a member that builds its call: a `Call` for a method of shape `call`, a `StreamCall` for one of
///     shape `stream` and a `JobCall` for one of shape `job`. The readers of each job's result are also listed on
///     their own, so that a job whose handle was kept can be watched without its call.
///
/// The binary encoding is not generated per method: the runtime reads and writes it from the declared types of the
/// contract document it is given (DECISIONS D41).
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

    /// The reader of a method's result, as a function of the reply's body.
    let private reader (m: MethodPlan) : string =
        match m.ResultName with
        | Some name -> $"(body) => resultOf<{name}>({js name}, body)"
        | None -> "nothing"

    /// The member that builds a call of a method: what every call holds, then how its reply is read.
    let private call (contract: string) (m: MethodPlan) : string list =
        let d = m.Descriptor
        let serves = d.Method.Serves |> List.sort |> List.map string |> String.concat ", "
        let result = defaultArg m.ResultName "void"
        let idempotent = if d.Method.Idempotent then "true" else "false"

        let parameters, body =
            match m.ArgumentsName with
            | Some arguments -> $"args: {arguments}", $"argumentsText({js arguments}, args)"
            | None -> "", "\"{}\""

        let built, reading =
            match d.Method.Shape with
            | MethodShape.Stream -> "StreamCall", $"    readItem: {reader m},"
            | MethodShape.Job -> "JobCall", $"    ...{contract}Jobs.{d.Method.Id},"
            | _ -> "Call", $"    read: {reader m},"

        methodDoc "  " m
        @ [
            $"  {d.Method.Id}: ({parameters}): {built}<{result}> => ({{"
            $"    contract: {js d.Contract},"
            $"    method: {js d.Method.Id},"
            $"    route: {js (MethodDescriptor.route d)},"
            $"    serves: [{serves}],"
            $"    idempotent: {idempotent},"
            $"    body: {body},"
            reading
            "  }),"
        ]

    /// The reader of the result of each job of a contract, by its method's id.
    let private jobs (contract: IdlContract) (methods: MethodPlan list) : string list =
        match methods |> List.filter (fun m -> m.Descriptor.Method.Shape = MethodShape.Job) with
        | [] -> []
        | found ->
            [
                ""
                "/**"
                $" * How the result of each job of the contract `{contract.Name}` is read, by its method's id: what `watch`"
                " * needs of a job whose handle was kept, its call long gone."
                " */"
                $"export const {contract.Name}Jobs = {{"
            ]
            @ (found
               |> List.map (fun m ->
                   let result = defaultArg m.ResultName "void"
                   $"  {m.Descriptor.Method.Id}: {{ readResult: {reader m} }} as JobReader<{result}>,"))
            @ [ "} as const;" ]

    let private contractBlock (discriminator: string) (contract: IdlContract) (methods: MethodPlan list) : string list =
        let said =
            match contract.Doc with
            | Some text -> ": " + doc text
            | None -> "."

        let types = methods |> List.collect (methodTypes discriminator)

        (if List.isEmpty types then [] else "" :: types)
        @ jobs contract methods
        @ [
            ""
            "/**"
            $" * The calls of the contract `{contract.Name}`{said}"
            " * One member per method; each builds a call and sends nothing. `send` sends a `Call`, `stream` a"
            " * `StreamCall` and `startJob` a `JobCall`."
            " */"
            $"export const {contract.Name}Calls = {{"
        ]
        @ (methods |> List.collect (call contract.Name))
        @ [ "} as const;" ]

    /// The TypeScript files.
    let files (plan: Plan) : Result<GeneratedFile list, Refusal> =
        let idl = Plan.withKinds plan
        let tags = Plan.added plan
        let discriminator = idl.Wire.Discriminator

        Plan.checkedVocabulary idl
        |> Result.bind (fun checkedIdl ->
            match Gen.typescriptModule checkedIdl tags, Gen.typescriptDeclarations checkedIdl tags with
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
                        "/** The contract document in canonical text: the declared types the binary encoding is read and written by. */"
                        $"const contractDocument = {js plan.Document.Text};"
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
                ])
