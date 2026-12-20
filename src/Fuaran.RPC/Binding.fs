// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open Fuaran.Core
open Fuaran.Core.Idl

/// How a method's result is held at a host type.
[<RequireQualifiedAccess>]
type ResultBinding<'Result> =
    /// The method answers nothing (specification section 5.4), so a reply has no document: `value` is what a call
    /// that finished is worth.
    | Nothing of value: 'Result
    /// The method answers a value of its declared type: the value as its wire value, and a wire value read back.
    | Value of encode: ('Result -> JVal) * decode: (JVal -> Result<'Result, DecodeError>)

/// One method bound to host types: its descriptor, and the codecs that carry its arguments and its result between
/// the host's types and their wire values. A generator writes one per method; nothing here sends or serves.
///
/// The codecs carry values and judge nothing. Every document that crosses is judged by `Request` and `Reply` at the
/// method's declared types, so a refusal is the one the runtime gives and the bytes written are the ones it writes.
type MethodBinding<'Arguments, 'Result> = {
    /// The method.
    Method: MethodDescriptor
    /// The arguments as the arguments document's wire value (section 5.3). A method with no argument takes `unit`
    /// and writes the empty object.
    EncodeArguments: 'Arguments -> JVal
    /// The arguments an arguments document holds. It is handed only a document `Request.ofJson` has admitted.
    DecodeArguments: JVal -> Result<'Arguments, DecodeError>
    /// The result.
    Result: ResultBinding<'Result>
}

/// One call as a caller holds it before it is sent: what a generated client proxy member answers. It is a value:
/// building it sends nothing.
type Call<'Result> = {
    /// The method called.
    Method: MethodDescriptor
    /// The request's body, the arguments document in canonical text (section 5.3); or the error the call ends in
    /// unsent, when the arguments are ones a server would refuse or have no canonical text.
    Body: Result<string, CallError>
    /// Read a reply to a call that ran (section 5.7, steps 2 and 3): `Some` body of a 200, `None` for a 204. A body
    /// that does not read at the declared result type is `Decode` with subject `Reply`.
    Read: string option -> Result<'Result, CallError>
}

/// A call a server has read and not yet run: what stands between check 7 and check 8 of section 5.6.
type ReadCall<'Context> = {
    /// The arguments, by name, at their declared types: what a host's gate judges the call on.
    Arguments: Arguments
    /// Run the method under the host's context. `Ok(Some body)` is the canonical text of the result, for a 200;
    /// `Ok None` is the answer of a method that answers nothing, for a 204; `Error` is the envelope to send.
    Run: 'Context -> Async<Result<string option, CallError>>
}

/// What a server's table holds for one method: its descriptor, and how a request's body becomes a call to run.
type DispatchEntry<'Context> = {
    /// The method served.
    Method: MethodDescriptor
    /// Read a request's body as the method's arguments document (section 5.6, check 7). A body that does not read is
    /// `Decode` with subject `Arguments`.
    Read: string -> Result<ReadCall<'Context>, CallError>
}

/// One method as a host registers it in `Fuaran.Core.Function`'s capability registry: the capability, which carries
/// the declared result and the effect class, and the authority a caller needs, which a capability does not carry.
type MethodRegistration = {
    /// The method registered.
    Method: MethodDescriptor
    /// The method as a capability: `ContractProjection.capabilityOf`'s projection, whose id is the method's name.
    Capability: Capability
    /// The authority the method declares, in the host's vocabulary: a caller needs every value. Never empty for a
    /// method read from a contract document (section 3.6).
    Authority: string list
}

/// Building a result's binding.
[<RequireQualifiedAccess>]
module ResultBinding =

    /// A result carried by a record whose one member, `result`, holds it: how a generated codec, which is written
    /// for declared records, carries a value of any type. The reply's body is the member's value, bare (section
    /// 5.4), and a refusal's path starts at that value.
    let ofRecord
        (hold: 'Result -> 'Holder)
        (held: 'Holder -> 'Result)
        (encode: 'Holder -> JVal)
        (decode: JVal -> Result<'Holder, DecodeError>)
        : ResultBinding<'Result> =
        ResultBinding.Value(
            (fun result ->
                match encode (hold result) with
                | JObj [ "result", value ] -> value
                | other -> other),
            (fun reply ->
                match decode (JObj [ "result", reply ]) with
                | Ok holder -> Ok(held holder)
                | Error refusal ->
                    match refusal.Path with
                    | PathSegment.Key "result" :: rest -> Error { refusal with Path = rest }
                    | _ -> Error refusal)
        )

/// Carrying a bound method's documents.
[<RequireQualifiedAccess>]
module MethodBinding =

    let private mismatch (b: MethodBinding<'Arguments, 'Result>) : string =
        $"the binding of {MethodDescriptor.name b.Method} and the method's declaration disagree on whether it answers a value"

    /// The request's body for these arguments, in canonical text. Arguments a server would refuse are refused here
    /// with the refusal it would give; arguments with no canonical text (section 2.4) are `OutOfRange`.
    let writeArguments (b: MethodBinding<'Arguments, 'Result>) (arguments: 'Arguments) : Result<string, DecodeError> =
        b.EncodeArguments arguments
        |> Request.ofJson b.Method
        |> Result.bind (fun admitted ->
            Request.write b.Method admitted
            |> Result.mapError (DecodeError.make DecodeCode.OutOfRange "arguments that have a canonical text"))

    /// Read a request's body: the arguments by name, as a gate judges them, and at the host's types, as the method
    /// takes them.
    let readArguments
        (b: MethodBinding<'Arguments, 'Result>)
        (text: string)
        : Result<Arguments * 'Arguments, DecodeError> =
        Reading.parse text
        |> Result.bind (fun body ->
            Request.ofJson b.Method body
            |> Result.bind (fun admitted -> b.DecodeArguments body |> Result.map (fun typed -> admitted, typed)))

    /// The body of a reply that answers this result: `Some` canonical text, or `None` for a method that answers
    /// nothing. A value its declared type does not admit is refused with the reason.
    let writeResult (b: MethodBinding<'Arguments, 'Result>) (result: 'Result) : Result<string option, string> =
        match b.Result, b.Method.Method.Result with
        | ResultBinding.Nothing _, None -> Ok None
        | ResultBinding.Value(encode, _), Some _ ->
            encode result
            |> Reply.ofJson b.Method
            |> Result.mapError DecodeError.render
            |> Result.bind (Reply.write b.Method)
            |> Result.map Some
        | _ -> Error(mismatch b)

    /// Read a reply to a call that ran (section 5.7): `Some` body of a 200, `None` for a 204. For a method that
    /// answers nothing the call succeeded and no body is read; for one that answers a value, no body is
    /// `InvalidJson` at the empty path, as an empty one is.
    let readResult (b: MethodBinding<'Arguments, 'Result>) (body: string option) : Result<'Result, DecodeError> =
        match b.Result, b.Method.Method.Result with
        | ResultBinding.Nothing value, None -> Ok value
        | ResultBinding.Value(_, decode), Some _ ->
            Reading.parse (defaultArg body "")
            |> Result.bind (fun reply -> Reply.ofJson b.Method reply |> Result.bind (fun _ -> decode reply))
        | _ -> Error(DecodeError.make DecodeCode.SchemaFault "a binding that agrees with its method" (mismatch b))

    /// The request's body for these arguments in the binary encoding (section 10.4): the binary document of the
    /// arguments `writeArguments` writes the text of, refused where it refuses.
    let writeBinaryArguments
        (b: MethodBinding<'Arguments, 'Result>)
        (arguments: 'Arguments)
        : Result<byte[], DecodeError> =
        b.EncodeArguments arguments
        |> Request.ofJson b.Method
        |> Result.bind (fun admitted ->
            Request.writeBinary b.Method admitted
            |> Result.mapError (DecodeError.make DecodeCode.OutOfRange "arguments that have a binary document"))

    /// Read a request's body in the binary encoding: what `readArguments` reads from the text the bytes are the image
    /// of, with the same refusals.
    let readBinaryArguments
        (b: MethodBinding<'Arguments, 'Result>)
        (bytes: byte[])
        : Result<Arguments * 'Arguments, DecodeError> =
        Request.ofBinary b.Method bytes
        |> Result.bind (fun body ->
            Request.ofJson b.Method body
            |> Result.bind (fun admitted -> b.DecodeArguments body |> Result.map (fun typed -> admitted, typed)))

    /// The body of a reply that answers this result in the binary encoding: `Some` binary document, or `None` for a
    /// method that answers nothing.
    let writeBinaryResult (b: MethodBinding<'Arguments, 'Result>) (result: 'Result) : Result<byte[] option, string> =
        match b.Result, b.Method.Method.Result with
        | ResultBinding.Nothing _, None -> Ok None
        | ResultBinding.Value(encode, _), Some _ ->
            encode result
            |> Reply.ofJson b.Method
            |> Result.mapError DecodeError.render
            |> Result.bind (Reply.writeBinary b.Method)
            |> Result.map Some
        | _ -> Error(mismatch b)

    /// Read a reply to a call that ran, in the binary encoding: `Some` body of a 200, `None` for a 204. No body, for a
    /// method that answers a value, is `InvalidJson` at the empty path, as no bytes are.
    let readBinaryResult (b: MethodBinding<'Arguments, 'Result>) (body: byte[] option) : Result<'Result, DecodeError> =
        match b.Result, b.Method.Method.Result with
        | ResultBinding.Nothing value, None -> Ok value
        | ResultBinding.Value(_, decode), Some _ ->
            Reply.ofBinary b.Method (defaultArg body [||])
            |> Result.bind (fun reply -> Reply.ofJson b.Method reply |> Result.bind (fun _ -> decode reply))
        | _ -> Error(DecodeError.make DecodeCode.SchemaFault "a binding that agrees with its method" (mismatch b))

/// One method's two documents in the binary encoding (specification section 10), at the host's types: what a
/// generator writes beside each method's binding. Each function goes between the host's value and the bytes through
/// the wire value alone; no text is written or read on the way.
type BinaryCodec<'Arguments, 'Result> = {
    /// The method.
    Method: MethodDescriptor
    /// The binary document of these arguments, or the refusal a server would give them.
    EncodeArguments: 'Arguments -> Result<byte[], DecodeError>
    /// The arguments a binary document holds: by name, as a gate judges them, and at the host's types.
    DecodeArguments: byte[] -> Result<Arguments * 'Arguments, DecodeError>
    /// The body of a reply that answers this result: `Some` binary document, or `None` for a method that answers
    /// nothing.
    EncodeResult: 'Result -> Result<byte[] option, string>
    /// The result of a reply to a call that ran: `Some` body of a 200, `None` for a 204.
    DecodeResult: byte[] option -> Result<'Result, DecodeError>
}

/// Building a method's binary codec.
[<RequireQualifiedAccess>]
module BinaryCodec =

    /// The binary codec of a bound method: its documents are the images of the ones the binding writes and reads as
    /// text, so a value has one meaning and a fault one refusal in both encodings (section 10.1).
    let ofBinding (b: MethodBinding<'Arguments, 'Result>) : BinaryCodec<'Arguments, 'Result> = {
        Method = b.Method
        EncodeArguments = MethodBinding.writeBinaryArguments b
        DecodeArguments = MethodBinding.readBinaryArguments b
        EncodeResult = MethodBinding.writeBinaryResult b
        DecodeResult = MethodBinding.readBinaryResult b
    }

/// Building a call from a bound method.
[<RequireQualifiedAccess>]
module Call =

    /// The call of a bound method with these arguments. Arguments that cannot be sent make a call whose `Body` is
    /// `Decode` with subject `Arguments`: the call did not run, and the caller knows it.
    let ofBinding (b: MethodBinding<'Arguments, 'Result>) (arguments: 'Arguments) : Call<'Result> = {
        Method = b.Method
        Body =
            MethodBinding.writeArguments b arguments
            |> Result.mapError (fun refusal -> CallError.Decode(DecodeSubject.Arguments, [ refusal ]))
        Read =
            fun body ->
                MethodBinding.readResult b body
                |> Result.mapError (fun refusal -> CallError.Decode(DecodeSubject.Reply, [ refusal ]))
    }

/// Building a server's entry from a bound method.
[<RequireQualifiedAccess>]
module DispatchEntry =

    /// The entry that serves a bound method with `handler`, the host's implementation. The handler answers the
    /// result, or the one error the call ends in: `Declined` for an error of its own, `Rejected` for one a category
    /// names. A result the declared type does not admit is the server's fault, and is answered `Rejected` with
    /// category `System`.
    let ofBinding
        (b: MethodBinding<'Arguments, 'Result>)
        (handler: 'Context -> 'Arguments -> Async<Result<'Result, CallError>>)
        : DispatchEntry<'Context> =
        {
            Method = b.Method
            Read =
                fun text ->
                    match MethodBinding.readArguments b text with
                    | Error refusal -> Error(CallError.Decode(DecodeSubject.Arguments, [ refusal ]))
                    | Ok(admitted, typed) ->
                        Ok {
                            Arguments = admitted
                            Run =
                                fun context -> async {
                                    let! answer = handler context typed

                                    return
                                        match answer with
                                        | Error e -> Error e
                                        | Ok result ->
                                            MethodBinding.writeResult b result
                                            |> Result.mapError (fun reason ->
                                                CallError.Rejected(
                                                    Category.System,
                                                    $"the result of {MethodDescriptor.name b.Method} could not be written: {reason}"
                                                ))
                                }
                        }
        }

/// A method's registration in the capability registry.
[<RequireQualifiedAccess>]
module MethodRegistration =

    /// The registration of a method whose body runs at `placement`: `Server` for a method a server serves.
    let ofMethod (placement: Placement) (d: MethodDescriptor) : MethodRegistration =
        let contract: IdlContract = {
            Name = d.Contract
            Methods = [ d.Method ]
            Doc = None
        }

        let capability =
            match Declare.check d.Document.Declaration with
            | Ok vocabulary -> ContractProjection.capabilityOf vocabulary placement contract d.Method
            | Error _ ->
                let idl = d.Document.Declaration
                let name = Contract.methodName contract.Name d.Method.Id

                let hole (a: IdlArgument) : SigEntry = {
                    Addr = a.Name
                    Name = a.Name
                    Kind = ValueHole(ContractProjection.spaceOf idl a.Type a.Constraint)
                    Required = (a.Opt = Required)
                }

                Capability.create
                    name
                    {
                        Name = name
                        Holes = d.Method.Arguments |> List.map hole
                        Effect = d.Method.Effect
                    }
                    placement
                    (match d.Method.Result with
                     | Some t -> Returns.Value(ContractProjection.spaceOf idl t None)
                     | None -> Returns.Nothing)

        {
            Method = d
            Capability = capability
            Authority = d.Method.Authority
        }

    /// Register every method's capability, in order. The first one the registry refuses (a second registration
    /// under one name, a signature it does not admit) is the answer, and nothing is registered.
    let register
        (registrations: MethodRegistration list)
        (registry: CapabilityRegistry<'Context>)
        : Result<CapabilityRegistry<'Context>, InvokeError> =
        (Ok registry, registrations)
        ||> List.fold (fun acc r -> acc |> Result.bind (CapabilityRegistry.register r.Capability))
