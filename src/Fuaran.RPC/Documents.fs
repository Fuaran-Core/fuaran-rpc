// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open Fuaran.Core
open Fuaran.Core.Idl

/// A method's arguments, keyed by argument name, in declared order. A `required` argument is always present; an
/// `optional` one is present when it has a value; an `omitDefault` one may be left out when written, and is present,
/// at its default if the document left it out, when read.
type Arguments = (string * IdlValue) list

/// A value at a declared type, read and written by `Fuaran.Core.Idl`'s typed decoder and encoder. The encoder is
/// reached through the one public entry point that takes a typed field, `Encode.encodeNode`: the value rides as the
/// only field of a kind added to the vocabulary for the purpose, and is taken back out of the node (DECISIONS.md D4).
module internal Typed =

    /// The names the runtime adds to a vocabulary. Neither is an identifier, so neither can be a name the document
    /// declares (section 3.9).
    let private carrierKind = "$rpc.value"

    let private argumentsRecord = "$rpc.arguments"

    let private field (name: string) (t: IdlType) (opt: Optionality) : IdlField = {
        Name = name
        Type = t
        Opt = opt
        Aliases = []
        Presence = None
        Annotations = Annotations.Empty
        Keyed = false
    }

    /// The vocabulary a method's values are read and written in: the document's, with a record whose fields are the
    /// method's arguments (section 5.3: the arguments document is read and written exactly as that record) and a
    /// one-field kind that carries a value of any type to the encoder.
    let vocabulary (d: MethodDescriptor) (carried: IdlType) : Idl =
        let declared = d.Document.Declaration

        let arguments: IdlRecord = {
            Name = argumentsRecord
            Params = []
            Fields = d.Method.Arguments |> List.map (fun a -> field a.Name a.Type a.Opt)
            Annotations = Annotations.Empty
            Inline = false
        }

        let carrier: IdlKind = {
            Tag = carrierKind
            Category = carrierKind
            Fields = [ field "value" carried Required ]
            Annotations = Annotations.Empty
        }

        {
            declared with
                Records = arguments :: declared.Records
                Kinds = carrier :: declared.Kinds
                Wire = {
                    declared.Wire with
                        NodeEnvelope = NodeEnvelopeShape.NestedKind
                }
        }

    /// The type of the arguments document.
    let argumentsType: IdlType = TRecord(argumentsRecord, [])

    /// A value of `t` as its wire value.
    let toJson (vocabulary: Idl) (v: IdlValue) : Result<JVal, string> =
        let memberOf (name: string) (members: (string * JVal) list) =
            members |> List.tryFind (fun (k, _) -> k = name) |> Option.map snd

        match Encode.encodeNode vocabulary "" carrierKind [ "value", v ] with
        | Error reason -> Error reason
        | Ok(JObj node) ->
            match memberOf "kind" node with
            | Some(JObj kind) ->
                match memberOf "value" kind with
                | Some j -> Ok j
                | None -> Error "the value's type lays its members out inline, which the wire of a call does not"
            | _ -> Error "the encoder laid the carrying node out in an unexpected shape"
        | Ok _ -> Error "the encoder laid the carrying node out in an unexpected shape"

    /// A wire value as canonical text (section 2). A float that is not finite is the quoted token its slot reads back
    /// (section 2.5); a string holding an unpaired surrogate has no canonical text and is refused (section 2.4).
    let render (j: JVal) : Result<string, string> =
        match Json.firstRenderFault true j with
        | Some fault -> Error(RenderFault.describe fault)
        | None -> Ok(Canonical.write Rendering.CrossHost j)

    /// Whether a value lies inside an argument's declared constraint (section 3.4): both ends inclusive, a string's
    /// length counted in UTF-16 code units.
    let inside (c: ArgumentConstraint) (v: IdlValue) : bool =
        match c, v with
        | ArgumentConstraint.IntBetween(lo, hi), VInt i -> lo <= i && i <= hi
        | ArgumentConstraint.FloatBetween(lo, hi), VFloat f -> lo <= f && f <= hi
        | ArgumentConstraint.LengthBetween(lo, hi), VStr s -> lo <= s.Length && s.Length <= hi
        | _ -> false

    /// What was found outside a constraint, for the refusal's sentence.
    let shown (v: IdlValue) : string =
        match v with
        | VInt i -> string i
        | VFloat f -> string f
        | VStr s -> $"a string of {s.Length} UTF-16 code units"
        | _ -> "a value of another type"

    let describeConstraint (c: ArgumentConstraint) : string =
        match c with
        | ArgumentConstraint.IntBetween(lo, hi) -> $"an integer from {lo} to {hi}"
        | ArgumentConstraint.FloatBetween(lo, hi) -> $"a number from {lo} to {hi}"
        | ArgumentConstraint.LengthBetween(lo, hi) -> $"a string of {lo} to {hi} UTF-16 code units"

/// The arguments document: the body of a request (specification section 5.3).
[<RequireQualifiedAccess>]
module Request =

    /// The first argument whose value lies outside its constraint, as the refusal at the argument's path.
    let private constraints (d: MethodDescriptor) (arguments: Arguments) : Result<Arguments, DecodeError> =
        let outside =
            d.Method.Arguments
            |> List.tryPick (fun a ->
                match a.Constraint, arguments |> List.tryFind (fun (n, _) -> n = a.Name) with
                | Some c, Some(_, v) when not (Typed.inside c v) ->
                    Some(
                        DecodeError.make DecodeCode.OutOfRange (Typed.describeConstraint c) (Typed.shown v)
                        |> DecodeError.under (PathSegment.Key a.Name)
                    )
                | _ -> None)

        match outside with
        | Some refusal -> Error refusal
        | None -> Ok arguments

    /// The arguments a wire value holds, read exactly as a record whose fields are the method's arguments (section
    /// 5.3): a body that is not an object is refused `WrongKind` at the empty path, an absent `required` argument
    /// `MissingField` at its name, a member that names no argument `UndeclaredMember` at the member, a value its type
    /// does not admit at its path below the argument's name, and then a value outside its constraint `OutOfRange` at
    /// the argument's name. The first fault is answered.
    let ofJson (d: MethodDescriptor) (body: JVal) : Result<Arguments, DecodeError> =
        match Decode.valueStrictDetailed (Typed.vocabulary d Typed.argumentsType) Typed.argumentsType body with
        | Error refusal -> Error refusal
        | Ok(VRecord fields) -> fields |> List.filter (fun (_, v) -> v <> VAbsent) |> constraints d
        | Ok _ -> Error(DecodeError.make DecodeCode.SchemaFault "a record of the arguments" "another value")

    /// Read a request's body: the text by section 2.6, then the arguments document.
    let read (d: MethodDescriptor) (text: string) : Result<Arguments, DecodeError> =
        Decoder.parse ReadOptions.strict text |> Result.bind (ofJson d)

    /// Write a request's body in canonical text. Arguments a server would refuse (an absent `required` argument, a name
    /// the method does not declare, a value its type or constraint does not admit) are refused with the reason. An
    /// `omitDefault` argument at its default is left out.
    let write (d: MethodDescriptor) (arguments: Arguments) : Result<string, string> =
        match constraints d arguments with
        | Error refusal -> Error(DecodeError.render refusal)
        | Ok _ ->
            Typed.toJson (Typed.vocabulary d Typed.argumentsType) (VRecord arguments)
            |> Result.bind Typed.render

/// The body of a successful reply: the result, bare (specification section 5.4). A method that declares `nothing`
/// answers no document, so neither direction has one to read or write for it.
[<RequireQualifiedAccess>]
module Reply =

    let private nothing =
        "a method that answers nothing has no reply document (section 5.4)"

    /// The result a wire value holds, at the method's declared result type.
    let ofJson (d: MethodDescriptor) (body: JVal) : Result<IdlValue, DecodeError> =
        match d.Method.Result with
        | None -> Error(DecodeError.make DecodeCode.SchemaFault "a declared result type" nothing)
        | Some t -> Decode.valueStrictDetailed (Typed.vocabulary d t) t body

    /// Read a successful reply's body: the text by section 2.6, then the result. An empty body is `InvalidJson` at the
    /// empty path (section 5.7).
    let read (d: MethodDescriptor) (text: string) : Result<IdlValue, DecodeError> =
        Decoder.parse ReadOptions.strict text |> Result.bind (ofJson d)

    /// Write a successful reply's body in canonical text: the result value itself, with no wrapper.
    let write (d: MethodDescriptor) (result: IdlValue) : Result<string, string> =
        match d.Method.Result with
        | None -> Error nothing
        | Some t -> Typed.toJson (Typed.vocabulary d t) result |> Result.bind Typed.render
