// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Generator

open Fuaran.Core.Idl
open Fuaran.Core.Idl.Codegen.Types
open Fuaran.RPC

/// The wire binding in F# (projection 2) with the capability registrations (projection 1): three sources, compiled
/// in this order.
///
///   * `Types.fs`: the types of the document's vocabulary and one record per method for its arguments and for its
///     result, as `Gen.fsharpTypes` writes them.
///   * `Codec.fs`: the encoder and the strict decoder of each of those records, as `Gen.fsharpCodecModule` writes
///     them over those types.
///   * `Contract.fs`: what this generator adds. The document's text and identity; per method a binding of its
///     descriptor to those codecs; per method a client proxy member and a slot in the record a host implements;
///     per method of shape `call` a binary codec and a dispatch entry, per job a dispatch entry its server runs
///     under a job store, and per stream a stream entry; and every method's registration in the capability
///     registry.
module internal FSharpBinding =

    /// The words F# keeps or reserves: an identifier that is one is written between double backticks.
    let private keywords =
        set [
            "abstract"
            "and"
            "as"
            "asr"
            "assert"
            "atomic"
            "base"
            "begin"
            "break"
            "checked"
            "class"
            "component"
            "const"
            "constraint"
            "constructor"
            "continue"
            "default"
            "delegate"
            "do"
            "done"
            "downcast"
            "downto"
            "elif"
            "else"
            "end"
            "event"
            "exception"
            "extern"
            "external"
            "false"
            "finally"
            "fixed"
            "for"
            "fun"
            "function"
            "functor"
            "global"
            "if"
            "in"
            "include"
            "inherit"
            "inline"
            "interface"
            "internal"
            "land"
            "lazy"
            "let"
            "lor"
            "lsl"
            "lsr"
            "lxor"
            "match"
            "member"
            "method"
            "mixin"
            "mod"
            "module"
            "mutable"
            "namespace"
            "new"
            "null"
            "object"
            "of"
            "open"
            "or"
            "override"
            "parallel"
            "private"
            "process"
            "protected"
            "public"
            "pure"
            "rec"
            "return"
            "sealed"
            "select"
            "sig"
            "static"
            "struct"
            "tailcall"
            "then"
            "to"
            "trait"
            "true"
            "try"
            "type"
            "upcast"
            "use"
            "val"
            "virtual"
            "void"
            "volatile"
            "when"
            "while"
            "with"
            "yield"
        ]

    /// A method id as an F# identifier.
    let ident (id: string) : string =
        if keywords.Contains id then "``" + id + "``" else id

    /// The host type `Gen.fsharpTypes` gives a value of a type of section 3.5, a declared name qualified by the
    /// types module; `None` for a type outside that set.
    let rec private hostType (t: IdlType) : string option =
        let all (ts: IdlType list) =
            let named = ts |> List.map hostType

            if List.forall Option.isSome named then
                Some(List.choose id named)
            else
                None

        match t with
        | TStr
        | TDecimal
        | TTimeOfDay
        | TDuration -> Some "string"
        | TInt -> Some "int"
        | TFloat -> Some "float"
        | TBool -> Some "bool"
        | TInt64 -> Some "int64"
        | TBytes -> Some "byte[]"
        | TEnum name
        | TRecord(name, [])
        | TUnion(name, []) -> Some("Types." + name)
        | TList item -> hostType item |> Option.map (fun i -> i + " list")
        | TSet item -> hostType item |> Option.map (fun i -> $"Set<{i}>")
        | TMap value -> hostType value |> Option.map (fun v -> $"Map<string, {v}>")
        | TKeyedMap(key, value) -> all [ key; value ] |> Option.map (fun kv -> $"Map<{kv.[0]}, {kv.[1]}>")
        | TTuple components -> all components |> Option.map (fun cs -> "(" + String.concat " * " cs + ")")
        | _ -> None

    /// The host types of a method's arguments and of its result: the record's name or `unit`, and the result's
    /// type or `unit`.
    let signature (m: MethodPlan) : Result<string * string, Refusal> =
        let arguments =
            match m.ArgumentsName with
            | Some name -> "Types." + name
            | None -> "unit"

        let unsupported (position: string) (t: IdlType) =
            Refusal.UnsupportedType(
                MethodDescriptor.name m.Descriptor,
                position,
                ContractProjection.typeText t |> Option.defaultValue (sprintf "%A" t)
            )

        // An argument's type is held to the same set as the result's, though only the result's is printed here:
        // a method is inside the set or outside it, whichever position the type stands in.
        match
            m.Descriptor.Method.Arguments
            |> List.tryFind (fun a -> Option.isNone (hostType a.Type))
        with
        | Some a -> Error(unsupported $"the argument '{a.Name}'" a.Type)
        | None ->
            match m.Descriptor.Method.Result with
            | None -> Ok(arguments, "unit")
            | Some t ->
                match hostType t with
                | Some host -> Ok(arguments, host)
                | None -> Error(unsupported "the result" t)

    /// A text inside an XML documentation comment.
    let xml (s: string) : string =
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")

    /// A text as an F# string literal.
    let private literal (s: string) : string =
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""

    /// The documentation of a method: its name and shape with its description, then what it declares.
    let methodDoc (indent: string) (m: MethodPlan) : string list =
        let d = m.Descriptor

        let said =
            match d.Method.Doc with
            | Some doc -> ": " + xml (Text.oneLine doc)
            | None -> "."

        [
            $"{indent}/// `{MethodDescriptor.name d}`, a {Text.shape d.Method}{said}"
            $"{indent}/// {xml (Text.declares d.Method)}"
        ]

    let isCall (m: MethodPlan) : bool =
        m.Descriptor.Method.Shape = MethodShape.Call

    /// The declarations a vocabulary holds beside its kinds.
    let private declarations (idl: Idl) : string list =
        (idl.Records |> List.map _.Name)
        @ (idl.Unions |> List.map _.Name)
        @ (idl.Enums |> List.map _.Name)

    /// Where `Gen.fsharpTypes` starts the node types it writes after a vocabulary's declarations. For a vocabulary
    /// that declares no kind they are a union with no case, which does not compile and which a call never uses, so
    /// the types end there.
    let private nodeTypes = "\n\nand [<RequireQualifiedAccess>] NodeKind ="

    /// `Types.fs`, or nothing when neither the document nor its methods declare a type.
    let private types (plan: Plan) : Result<GeneratedFile list, Refusal> =
        let idl = Plan.withRecords plan

        if List.isEmpty (declarations idl) && List.isEmpty idl.Kinds then
            Ok []
        else
            match Gen.fsharpTypes idl with
            | Error e -> Error(Refusal.Emitter("the F# types", e))
            | Ok emitted ->
                let emitted = Text.lf emitted

                let body =
                    if not (List.isEmpty idl.Kinds) then
                        Ok emitted
                    else
                        match emitted.IndexOf(nodeTypes, System.StringComparison.Ordinal) with
                        | -1 ->
                            Error(
                                Refusal.EmitterShape(
                                    "the F# types",
                                    "the emitted types do not end with the node types of a vocabulary that declares no kind"
                                )
                            )
                        | at -> Ok(emitted.Substring(0, at))

                body
                |> Result.map (fun body -> [
                    {
                        Name = "Types.fs"
                        Text =
                            Text.lines (
                                Text.header
                                    "//"
                                    plan
                                    "The types of the document's vocabulary, and a record per method for its arguments and for its result."
                                @ [
                                    $"module {plan.Namespace}.Types"
                                    ""
                                    "open Fuaran.Core"
                                    ""
                                    body.TrimEnd('\n')
                                ]
                            )
                    }
                ])

    /// The one line of the emitted codec module that Fable refuses to compile: `Int64.Parse` handed a culture, which
    /// Fable's library has no parameter for and reports as an error. The text it parses has already been held to
    /// the canonical spelling of an int64 (an optional hyphen-minus and ASCII digits), and under Fable there is no
    /// culture to depend on, so the Fable arm parses it bare; the .NET arm is the line as emitted.
    let private int64Parse =
        "    |> Result.map (fun s -> System.Int64.Parse(s, System.Globalization.CultureInfo.InvariantCulture))"

    let private int64ParseOnBothHosts =
        String.concat "\n" [
            "#if FABLE_COMPILER"
            "    |> Result.map (fun s -> System.Int64.Parse s)"
            "#else"
            int64Parse
            "#endif"
        ]

    /// `Codec.fs`, or nothing when no method takes an argument or answers a value.
    let private codec (plan: Plan) : Result<GeneratedFile list, Refusal> =
        let idl = Plan.withRecords plan

        match Plan.added plan with
        | [] -> Ok []
        | roots ->
            let request: CodecOnly = {
                Roots = roots
                HostTypes =
                    declarations idl
                    |> List.map (fun name -> name, $"{plan.Namespace}.Types.{name}")
                    |> Map.ofList
            }

            match Gen.fsharpCodecModule GenSupport.Empty request (plan.Namespace + ".Codec") idl with
            | Error e -> Error(Refusal.Emitter("the F# codecs", e))
            | Ok emitted ->
                Ok [
                    {
                        Name = "Codec.fs"
                        Text =
                            Text.lines (
                                Text.header
                                    "//"
                                    plan
                                    "The encoder and the strict decoder of each method's arguments and result."
                            )
                            + (Text.lf emitted).TrimEnd('\n').Replace(int64Parse, int64ParseOnBothHosts)
                            + "\n"
                    }
                ]

    /// The binding of one method, inside the contract's `Methods` module.
    let private binding (m: MethodPlan) (arguments: string) (result: string) : string list =
        let d = m.Descriptor
        let i = "        "

        let argumentCodecs =
            match m.ArgumentsName with
            | Some name -> [
                $"{i}    EncodeArguments = Codec.encode{name}"
                $"{i}    DecodeArguments = Codec.decode{name}Strict"
              ]
            | None -> [
                $"{i}    EncodeArguments = (fun () -> JObj [])"
                $"{i}    DecodeArguments = (fun _ -> Ok())"
              ]

        let resultCodec =
            match m.ResultName with
            | Some name -> [
                $"{i}    Result ="
                $"{i}        ResultBinding.ofRecord"
                $"{i}            (fun result -> ({{ Result = result }}: Types.{name}))"
                $"{i}            (fun (holder: Types.{name}) -> holder.Result)"
                $"{i}            Codec.encode{name}"
                $"{i}            Codec.decode{name}Strict"
              ]
            | None -> [ $"{i}    Result = ResultBinding.Nothing()" ]

        methodDoc i m
        @ (match d.Method.Shape with
           | MethodShape.Call -> []
           | MethodShape.Stream -> [
               $"{i}/// A stream travels by the streaming profile (specification section 12): a caller sends it with"
               $"{i}/// `Client.stream`, and a server serves it with `Server.serveProfiles`."
             ]
           | MethodShape.Job -> [
               $"{i}/// A job travels by the jobs profile (specification section 13): a caller starts it with"
               $"{i}/// `Client.startJob` and watches it with `Client.watch`, and a server serves it with `Server.serveProfiles`."
             ])
        @ [
            $"{i}let {ident d.Method.Id}: MethodBinding<{arguments}, {result}> = {{"
            $"{i}    Method = Declaration.find {literal d.Contract} {literal d.Method.Id}"
        ]
        @ argumentCodecs
        @ resultCodec
        @ [ $"{i}}}"; "" ]

    /// One contract's module.
    let private contractModule (contract: IdlContract) (methods: (MethodPlan * string * string) list) : string list =
        let calls = methods |> List.filter (fun (m, _, _) -> isCall m)

        let shaped (shape: MethodShape) =
            methods |> List.filter (fun (m, _, _) -> m.Descriptor.Method.Shape = shape)

        let streams = shaped MethodShape.Stream
        let jobs = shaped MethodShape.Job

        let said =
            match contract.Doc with
            | Some doc -> ": " + xml (Text.oneLine doc)
            | None -> "."

        let proxy = [
            for m, arguments, result in methods do
                let id = ident m.Descriptor.Method.Id
                yield! methodDoc "        " m

                if arguments = "unit" then
                    $"        let {id} () : Call<{result}> = Call.ofBinding Methods.{id} ()"
                else
                    $"        let {id} (arguments: {arguments}) : Call<{result}> = Call.ofBinding Methods.{id} arguments"

                ""
        ]

        let binary =
            if List.isEmpty calls then
                []
            else
                [
                    "    /// The binary encoding of each call's two documents (specification section 10): one codec per method"
                    "    /// of shape `call`, between the host's types and the bytes of a request or of a reply in that encoding."
                    "    /// Each document is the image of the one the method's binding writes as text. A caller that sends with"
                    "    /// `Client.sendBinary` and a server that serves with `Server.serveBinary` need none of these: they are"
                    "    /// for a host that carries the bytes itself."
                    "    [<RequireQualifiedAccess>]"
                    "    module Binary ="
                    ""
                ]
                @ [
                    for m, arguments, result in calls do
                        let id = ident m.Descriptor.Method.Id
                        yield! methodDoc "        " m
                        $"        let {id}: BinaryCodec<{arguments}, {result}> = BinaryCodec.ofBinding Methods.{id}"
                        ""
                ]

        let listed (doc: string list) (name: string) (entry: string) (constructor: string) members =
            if List.isEmpty members then
                []
            else
                doc
                @ [ $"    let {name} (server: Server<'Context>) : {entry}<'Context> list = [" ]
                @ [
                    for m, _, _ in members do
                        let id = ident m.Descriptor.Method.Id
                        $"        {constructor} Methods.{id} server.{id}"
                ]
                @ [ "    ]"; "" ]

        let served =
            if List.isEmpty methods then
                []
            else
                [
                    "    /// The calls a caller makes: one member per method. Each answers a value, the call ready to send;"
                    "    /// building it sends nothing. A reply is `Result<'Result, CallError>`, one level deep. A call of a"
                    "    /// method of shape `stream` is sent with `Client.stream`, and one of shape `job` with `Client.startJob`."
                    "    [<RequireQualifiedAccess>]"
                    "    module Calls ="
                    ""
                ]
                @ proxy
                @ binary
                @ [
                    "    /// What a host implements to serve the contract: one function per method, given the host's context and"
                    "    /// the arguments. A call or a job answers its result, or the one error it ends in: `CallError.Declined`"
                    "    /// for an error of the method's own, `CallError.Rejected` for one a category names. A stream hands each"
                    "    /// result to the function it is given, which answers `false` once the caller has gone, and answers the"
                    "    /// outcome the stream ends in."
                    "    type Server<'Context> = {"
                ]
                @ [
                    for m, arguments, result in methods do
                        yield! methodDoc "        " m
                        let id = ident m.Descriptor.Method.Id

                        match m.Descriptor.Method.Shape with
                        | MethodShape.Stream ->
                            $"        {id}: 'Context -> {arguments} -> ({result} -> Async<bool>) -> Async<Result<unit, CallError>>"
                        | _ -> $"        {id}: 'Context -> {arguments} -> Async<Result<{result}, CallError>>"
                ]
                @ [
                    "    }"
                    ""
                    "    /// The server's dispatch entries: one per method of shape `call`, in the order of the method ids."
                    "    let entries (server: Server<'Context>) : DispatchEntry<'Context> list = ["
                ]
                @ [
                    for m, _, _ in calls do
                        let id = ident m.Descriptor.Method.Id
                        $"        DispatchEntry.ofBinding Methods.{id} server.{id}"
                ]
                @ [ "    ]"; "" ]
                @ listed
                    [
                        "    /// The work of each method of shape `job`, as dispatch entries a server runs under its job store:"
                        "    /// `Server.registerProfiles (entries server @ jobs server) (streams server)`."
                    ]
                    "jobs"
                    "DispatchEntry"
                    "DispatchEntry.ofBinding"
                    jobs
                @ listed
                    [
                        "    /// The server's stream entries: one per method of shape `stream`, in the order of the method ids."
                    ]
                    "streams"
                    "StreamEntry"
                    "StreamEntry.ofBinding"
                    streams

        [
            $"/// The contract `{contract.Name}`{said}"
            "[<RequireQualifiedAccess>]"
            $"module {ident contract.Name} ="
            ""
            "    /// The methods, each bound to its host types: its descriptor, and the codecs of its arguments and of its"
            "    /// result."
            "    [<RequireQualifiedAccess>]"
            "    module Methods ="
            ""
        ]
        @ (methods
           |> List.collect (fun (m, arguments, result) -> binding m arguments result))
        @ served
        @ [
            "    /// Every method's registration in the capability registry, whatever its shape: the capability, which"
            "    /// carries the declared result and the effect class, and the declared authority. Each runs on a server."
            "    let registrations: MethodRegistration list = ["
        ]
        @ [
            for m, _, _ in methods do
                $"        MethodRegistration.ofMethod Placement.Server Methods.{ident m.Descriptor.Method.Id}.Method"
        ]
        @ [ "    ]" ]

    /// `Contract.fs`.
    let private contract (plan: Plan) : Result<GeneratedFile list, Refusal> =
        let signed =
            (Ok [], plan.Methods)
            ||> List.fold (fun acc m ->
                match acc, signature m with
                | Error e, _
                | _, Error e -> Error e
                | Ok done_, Ok(arguments, result) -> Ok(done_ @ [ m, arguments, result ]))

        signed
        |> Result.map (fun signed ->
            let modules =
                Plan.contracts plan
                |> List.map (fun (c, _) ->
                    contractModule c (signed |> List.filter (fun (m, _, _) -> m.Descriptor.Contract = c.Name)))
                |> List.reduce (fun a b -> a @ [ "" ] @ b)

            [
                {
                    Name = "Contract.fs"
                    Text =
                        Text.lines (
                            Text.header
                                "//"
                                plan
                                "The document, each method's binding, the client's calls, their binary codecs, the server's entries and the capability registrations."
                            @ [
                                $"namespace {plan.Namespace}"
                                ""
                                "open Fuaran.Core"
                                "open Fuaran.RPC"
                                ""
                                "/// The contract document this code is generated from."
                                "[<RequireQualifiedAccess>]"
                                "module Declaration ="
                                ""
                                "    /// The document's identity: `sha256:` and the digest of its canonical text."
                                "    [<Literal>]"
                                $"    let Identity = {literal plan.Document.Identity}"
                                ""
                                "    /// The document's canonical text."
                                "    [<Literal>]"
                                $"    let Text = {literal plan.Document.Text}"
                                ""
                                "    /// The document as the runtime reads it. Reading computes the identity again, so a text edited by hand"
                                "    /// does not load."
                                "    let document: ContractDocument ="
                                "        match ContractDocument.read Text with"
                                "        | Ok read when read.Identity = Identity -> read"
                                "        | Ok read -> failwith (\"the generated contract text reads to \" + read.Identity + \", not to \" + Identity)"
                                "        | Error _ -> failwith \"the generated contract text is not a contract document\""
                                ""
                                "    /// A method of the document, by its contract's name and its id."
                                "    let find (contract: string) (id: string) : MethodDescriptor ="
                                "        match ContractDocument.tryMethod document contract id with"
                                "        | Some found -> found"
                                "        | None -> failwith (\"the generated contract text declares no method \" + contract + \".\" + id)"
                                ""
                            ]
                            @ modules
                        )
                }
            ])

    /// The F# sources, in the order they compile.
    let files (plan: Plan) : Result<GeneratedFile list, Refusal> =
        types plan
        |> Result.bind (fun t ->
            codec plan
            |> Result.bind (fun c -> contract plan |> Result.map (fun k -> t @ c @ k)))
