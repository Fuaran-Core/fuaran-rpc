// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open Fuaran.Core
open Fuaran.Core.Idl

/// Why a text is not a contract document a host may register a method from (specification sections 3.1 and 3.6).
[<RequireQualifiedAccess>]
type DocumentFault =
    /// The text is not an interface-definition artefact `Fuaran.Core.Idl` reads.
    | Unreadable of errors: DecodeError list
    /// The document declares no contract.
    | NoContract
    /// The declaration has no canonical text, so it has no identity (section 2.4: a string holding an unpaired
    /// surrogate is not a value).
    | NoCanonicalText of reason: string
    /// The vocabulary's own declarations are at fault: a type a method names is not declared, a default is not a value
    /// of its type, and the like.
    | Vocabulary of faults: VocabularyFault list
    /// A contract is not well-formed (section 3.6), each fault at its path in the document.
    | NotWellFormed of faults: (PathSegment list * ContractFault) list

/// A contract document as a host holds it at run time: the declaration as `Fuaran.Core.Idl` reads it, its canonical
/// text, and its identity.
type ContractDocument = {
    /// The declaration: the contracts, their methods, and the types they use.
    Declaration: Idl
    /// The canonical text of the declaration (sections 2 and 3.7), whatever spelling it was read from.
    Text: string
    /// `sha256:` and the lower-case hexadecimal SHA-256 digest of `Text`'s UTF-8 bytes (section 3.8).
    Identity: string
}

/// One method as a host reads it at run time: the contract that declares it and its declaration, as data. The
/// declaration carries everything section 3.3 declares once: the method's id, its arguments and result, its shape,
/// effect, destination, read policy, idempotency, authority, what may be recorded, its audit kind, its rate limit and
/// the schema versions it serves.
type MethodDescriptor = {
    /// The document the method is declared in; its vocabulary holds the types the method uses.
    Document: ContractDocument
    /// The name of the contract that declares the method.
    Contract: string
    /// The method's declaration.
    Method: IdlMethod
}

/// Reading a contract document and finding its methods.
[<RequireQualifiedAccess>]
module ContractDocument =

    /// Read a contract document in any spelling section 2.6 reads. The document must declare a contract and be
    /// well-formed by its vocabulary's rules and by section 3.6; its identity is computed over the canonical text
    /// written for the declaration, never over the text it was given (section 3.8). The declaration is the one the
    /// canonical text reads to, so two spellings of one identity hold their sets in one order (section 3.7) and give
    /// equal descriptors.
    let read (text: string) : Result<ContractDocument, DocumentFault> =
        match Artifact.parseDetailed (Reading.replaceUnpairedEscapes text) with
        | Error errors -> Error(DocumentFault.Unreadable errors)
        | Ok idl when List.isEmpty idl.Contracts -> Error DocumentFault.NoContract
        | Ok idl ->
            match Declare.errors idl, Contract.faults idl with
            | (_ :: _ as faults), _ -> Error(DocumentFault.Vocabulary faults)
            | [], (_ :: _ as faults) -> Error(DocumentFault.NotWellFormed faults)
            | [], [] ->
                match Canonical.tryWrite Rendering.CrossHost (Artifact.json idl) with
                | Error reason -> Error(DocumentFault.NoCanonicalText reason)
                | Ok canonical ->
                    // The canonical text was written from a declaration that read, so it reads too.
                    match Artifact.parseDetailed canonical with
                    | Error errors -> Error(DocumentFault.Unreadable errors)
                    | Ok declaration ->
                        Ok {
                            Declaration = declaration
                            Text = canonical
                            Identity = "sha256:" + Hash.sha256Hex canonical
                        }

    /// The identity of a contract the document declares, `<name>@<document identity>` (section 3.8), or `None` when
    /// it declares no contract of that name.
    let contractIdentity (document: ContractDocument) (contract: string) : string option =
        if document.Declaration.Contracts |> List.exists (fun c -> c.Name = contract) then
            Some(contract + "@" + document.Identity)
        else
            None

    /// Every method of every contract the document declares, in canonical order: by contract name, then by method id.
    let methods (document: ContractDocument) : MethodDescriptor list =
        document.Declaration.Contracts
        |> List.sortWith (fun a b -> System.String.CompareOrdinal(a.Name, b.Name))
        |> List.collect (fun c ->
            c.Methods
            |> List.sortWith (fun a b -> System.String.CompareOrdinal(a.Id, b.Id))
            |> List.map (fun m -> {
                Document = document
                Contract = c.Name
                Method = m
            }))

    /// The method `methodId` of `contract`, compared exactly, or `None`. An unknown contract and an unknown method of a
    /// known contract are not told apart (section 6.2).
    let tryMethod (document: ContractDocument) (contract: string) (methodId: string) : MethodDescriptor option =
        methods document
        |> List.tryFind (fun d -> d.Contract = contract && d.Method.Id = methodId)

/// What a method's descriptor names.
[<RequireQualifiedAccess>]
module MethodDescriptor =

    /// The method's name, `<contract>.<method>` (section 3.9).
    let name (d: MethodDescriptor) : string =
        Contract.methodName d.Contract d.Method.Id

    /// The path after the base a call is posted to, `<contract>/<method>` (section 5.1).
    let route (d: MethodDescriptor) : string = d.Contract + "/" + d.Method.Id
