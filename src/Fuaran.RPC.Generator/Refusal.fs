// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Generator

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC

/// Why the generator wrote nothing. Each case has a name (`Refusal.name`) a build's log and a test can hold it by.
[<RequireQualifiedAccess>]
type Refusal =
    /// A method declares no authority (specification section 3.6): its `authority` is absent or empty. Named ahead
    /// of every other fault of the document, because generating a method any caller may call is the one thing the
    /// generator must never do by accident.
    | NoAuthority of methods: string list
    /// The text is not a contract document a host may register a method from.
    | Document of fault: DocumentFault
    /// The namespace to generate into is not identifiers joined by full stops.
    | Namespace of given: string
    /// A name the generator would declare is already taken: by a type the document declares, by a module the
    /// generator always writes, or by another method's.
    | NameTaken of name: string * takenBy: string
    /// A method's argument or result is of a type outside the set section 3.5 lists, so the binding has no host
    /// type to name for it.
    | UnsupportedType of method: string * position: string * typeText: string
    /// `Fuaran.Core.Idl.Codegen` refused to emit a projection.
    | Emitter of projection: string * error: CodegenError
    /// `Fuaran.Core.Idl.Codegen` emitted a projection in a shape the generator does not know how to place.
    | EmitterShape of projection: string * detail: string

[<RequireQualifiedAccess>]
module Refusal =

    /// The refusal's name, stable across versions.
    let name (r: Refusal) : string =
        match r with
        | Refusal.NoAuthority _ -> "NoAuthority"
        | Refusal.Document _ -> "Document"
        | Refusal.Namespace _ -> "Namespace"
        | Refusal.NameTaken _ -> "NameTaken"
        | Refusal.UnsupportedType _ -> "UnsupportedType"
        | Refusal.Emitter _ -> "Emitter"
        | Refusal.EmitterShape _ -> "EmitterShape"

    let private documentFault (fault: DocumentFault) : string =
        match fault with
        | DocumentFault.Unreadable errors ->
            "the text is not an interface-definition artefact: "
            + (errors |> List.map DecodeError.render |> String.concat "; ")
        | DocumentFault.NoContract -> "the document declares no contract"
        | DocumentFault.NoCanonicalText reason -> "the declaration has no canonical text: " + reason
        | DocumentFault.Vocabulary faults ->
            "the vocabulary is not well-formed: "
            + (faults |> List.map VocabularyFault.describe |> String.concat "; ")
        | DocumentFault.NotWellFormed faults ->
            "a contract is not well-formed: "
            + (faults
               |> List.map (fun (path, f) -> DecodePath.render path + ": " + ContractFault.describe f)
               |> String.concat "; ")
        | DocumentFault.NoWireForm faults ->
            "a contract is not well-formed by this specification: "
            + (faults
               |> List.map (fun (path, what) -> DecodePath.render path + ": " + what)
               |> String.concat "; ")

    /// The refusal in one sentence, led by its name.
    let describe (r: Refusal) : string =
        let detail =
            match r with
            | Refusal.NoAuthority methods ->
                let named = methods |> List.map (fun m -> "'" + m + "'") |> String.concat ", "

                $"no authority is declared by {named}; a method open to every caller says so with a value its host defines, and nothing is generated for a document that holds a method without one"
            | Refusal.Document fault -> documentFault fault
            | Refusal.Namespace given ->
                $"'{given}' is not a namespace: give identifiers joined by full stops, such as Shop.Contracts"
            | Refusal.NameTaken(name, takenBy) ->
                $"the generator would declare '{name}', which {takenBy} already names; rename the declaration, the method or the contract"
            | Refusal.UnsupportedType(method, position, typeText) ->
                $"{position} of '{method}' is of the type {typeText}, which is outside the types a method of this version of the specification uses (section 3.5)"
            | Refusal.Emitter(projection, error) -> $"{projection}: {CodegenError.describe error}"
            | Refusal.EmitterShape(projection, detail) -> $"{projection}: {detail}"

        name r + ": " + detail
