// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open Fuaran.Core
open Fuaran.Core.Idl

/// Whose content a method's answer is (specification section 3.3, the member `author`). It says who wrote what the
/// answer carries, not how far that content may be trusted.
[<RequireQualifiedAccess>]
type Author =
    /// The contract does not say, and it is the host's to say. The default, never written.
    | Unstated
    /// The host's own content: what it computed, holds or decided.
    | Host
    /// Content a party beyond the host supplied, which the host passes on. The name is the host's, as an authority
    /// value is.
    | Party of name: string

/// Why a text is not a contract document a host may register a method from (specification sections 3.1 and 3.6).
[<RequireQualifiedAccess>]
type DocumentFault =
    /// The text is not an interface-definition artefact `Fuaran.Core.Idl` reads, or a method's `alone` or `author`
    /// is not written as section 3.3 says.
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
    /// A rule of section 3.6 that is this specification's own fails, each fault at the path of the method in the
    /// document and said in a sentence: the method reaches a type the language writes in a wire form section 3.5 does
    /// not give, declares `alone` and is not of shape `call`, or names a party author with no name.
    | NoWireForm of faults: (PathSegment list * string) list

/// A contract document as a host holds it at run time: the declaration as `Fuaran.Core.Idl` reads it, the members of
/// its methods that are this specification's own, its canonical text, and its identity.
type ContractDocument = {
    /// The declaration: the contracts, their methods, and the types they use.
    Declaration: Idl
    /// The methods (`<contract>.<method>`) that declare `alone` (section 3.3): each call of one is sent alone, never
    /// in a batch (section 11.8).
    Alone: Set<string>
    /// The methods (`<contract>.<method>`) that state an `author` (section 3.3), and what it is. A method not here
    /// leaves it unstated.
    Authors: Map<string, Author>
    /// The canonical text of the declaration (sections 2 and 3.7), whatever spelling it was read from.
    Text: string
    /// `sha256:` and the lower-case hexadecimal SHA-256 digest of `Text`'s UTF-8 bytes (section 3.8).
    Identity: string
}

/// One method as a host reads it at run time: the contract that declares it and its declaration, as data. The
/// declaration carries everything section 3.3 declares once: the method's id, its arguments and result, its shape,
/// effect, destination, read policy, idempotency, authority, what may be recorded, its audit kind, its rate limit and
/// the schema versions it serves; `Alone` and `Author` carry the two members that are this specification's own.
type MethodDescriptor = {
    /// The document the method is declared in; its vocabulary holds the types the method uses.
    Document: ContractDocument
    /// The name of the contract that declares the method.
    Contract: string
    /// The method's declaration.
    Method: IdlMethod
    /// Whether every call of the method is sent alone, never in a batch (sections 3.3 and 11.8).
    Alone: bool
    /// Whose content the method's answer is (section 3.3).
    Author: Author
}

/// Reading a contract document and finding its methods.
[<RequireQualifiedAccess>]
module ContractDocument =

    /// One method's members that are this specification's own, read off its object, and where the object is.
    type private Own = {
        Contract: string
        Method: string
        Alone: bool
        Author: Author
    }

    let private refused (path: PathSegment list) (code: DecodeCode) (expected: string) (detail: string) =
        DecodeError.within path (DecodeError.make code expected detail)

    /// `author` as section 3.3 writes it: a union tagged by `$type`.
    let private author (at: PathSegment list) (j: JVal) : Result<Author, DecodeError> =
        let partyOf (members: (string * JVal) list) =
            match List.tryFind (fun (k, _) -> k = "name") members with
            | Some(_, JStr name) -> Ok(Author.Party name)
            | Some(_, other) ->
                Error(refused (at @ [ PathSegment.Key "name" ]) DecodeCode.WrongKind "a string" (JVal.kindName other))
            | None -> Error(refused at DecodeCode.MissingField "a member 'name'" "name")

        match j with
        | JObj members ->
            let expectOnly (allowed: string list) =
                members
                |> List.tryFind (fun (k, _) -> not (List.contains k allowed))
                |> Option.map (fun (k, _) ->
                    refused (at @ [ PathSegment.Key k ]) DecodeCode.UndeclaredMember "a declared member" k)

            match List.tryFind (fun (k, _) -> k = "$type") members with
            | Some(_, JStr "unstated") ->
                expectOnly [ "$type" ]
                |> Option.map Error
                |> Option.defaultValue (Ok Author.Unstated)
            | Some(_, JStr "host") ->
                expectOnly [ "$type" ]
                |> Option.map Error
                |> Option.defaultValue (Ok Author.Host)
            | Some(_, JStr "party") ->
                expectOnly [ "$type"; "name" ]
                |> Option.map Error
                |> Option.defaultValue (partyOf members)
            | Some(_, JStr tag) ->
                Error(refused (at @ [ PathSegment.Key "$type" ]) DecodeCode.UnknownTag "unstated, host or party" tag)
            | Some(_, other) ->
                Error(refused (at @ [ PathSegment.Key "$type" ]) DecodeCode.WrongKind "a string" (JVal.kindName other))
            | None -> Error(refused at DecodeCode.MissingField "a member '$type'" "$type")
        | other -> Error(refused at DecodeCode.WrongKind "an object" (JVal.kindName other))

    /// A method object without `alone` and `author`, and what they held: the object is then the language's.
    let private ownOf
        (at: PathSegment list)
        (contract: string option)
        (members: (string * JVal) list)
        : (string * JVal) list * Result<Own option, DecodeError> =
        let rest = members |> List.filter (fun (k, _) -> k <> "alone" && k <> "author")

        let alone =
            match List.tryFind (fun (k, _) -> k = "alone") members with
            | None -> Ok false
            | Some(_, JBool b) -> Ok b
            | Some(_, other) ->
                Error(refused (at @ [ PathSegment.Key "alone" ]) DecodeCode.WrongKind "a boolean" (JVal.kindName other))

        let stated =
            match List.tryFind (fun (k, _) -> k = "author") members with
            | None -> Ok Author.Unstated
            | Some(_, j) -> author (at @ [ PathSegment.Key "author" ]) j

        let id =
            match List.tryFind (fun (k, _) -> k = "id") members with
            | Some(_, JStr id) -> Some id
            | _ -> None

        let own =
            match alone, stated, contract, id with
            | Error e, _, _, _
            | _, Error e, _, _ -> Error e
            | Ok alone, Ok stated, Some contract, Some id ->
                Ok(
                    Some {
                        Contract = contract
                        Method = id
                        Alone = alone
                        Author = stated
                    }
                )
            // A method with no name is the language's to refuse.
            | Ok _, Ok _, _, _ -> Ok None

        rest, own

    /// The document with every method's `alone` and `author` taken out, and what each method declared of them. A
    /// member that is not where section 3.3 puts it is left for the language to refuse.
    let private separate (root: JVal) : JVal * Result<Own list, DecodeError list> =
        let errors = ResizeArray<DecodeError>()
        let found = ResizeArray<Own>()

        let methodsOf (contractAt: PathSegment list) (contract: (string * JVal) list) =
            let name =
                match List.tryFind (fun (k, _) -> k = "name") contract with
                | Some(_, JStr n) -> Some n
                | _ -> None

            contract
            |> List.map (fun (k, v) ->
                match k, v with
                | "methods", JArr methods ->
                    let each =
                        methods
                        |> List.mapi (fun i m ->
                            match m with
                            | JObj members ->
                                let at = contractAt @ [ PathSegment.Key "methods"; PathSegment.Index i ]
                                let rest, own = ownOf at name members

                                match own with
                                | Ok(Some o) -> found.Add o
                                | Ok None -> ()
                                | Error e -> errors.Add e

                                JObj rest
                            | other -> other)

                    k, JArr each
                | _ -> k, v)

        let stripped =
            match root with
            | JObj members ->
                members
                |> List.map (fun (k, v) ->
                    match k, v with
                    | "contracts", JArr contracts ->
                        let each =
                            contracts
                            |> List.mapi (fun i c ->
                                match c with
                                | JObj contract ->
                                    JObj(methodsOf [ PathSegment.Key "contracts"; PathSegment.Index i ] contract)
                                | other -> other)

                        k, JArr each
                    | _ -> k, v)
                |> JObj
            | other -> other

        stripped,
        (if errors.Count = 0 then
             Ok(List.ofSeq found)
         else
             Error(List.ofSeq errors))

    /// The members of section 3.3 that are this specification's own, written into the language's canonical value of
    /// the declaration where they differ from their defaults (section 3.7).
    let private withOwn (own: Own list) (root: JVal) : JVal =
        let ofMethod (contract: string) (members: (string * JVal) list) =
            let id =
                members
                |> List.tryPick (fun (k, v) ->
                    match k, v with
                    | "id", JStr id -> Some id
                    | _ -> None)

            match own |> List.tryFind (fun o -> Some o.Method = id && o.Contract = contract) with
            | None -> members
            | Some o ->
                let alone = if o.Alone then [ "alone", JBool true ] else []

                let author =
                    match o.Author with
                    | Author.Unstated -> []
                    | Author.Host -> [ "author", JObj [ "$type", JStr "host" ] ]
                    | Author.Party name -> [ "author", JObj [ "$type", JStr "party"; "name", JStr name ] ]

                members @ alone @ author

        let ofContract (members: (string * JVal) list) =
            let name =
                members
                |> List.tryPick (fun (k, v) ->
                    match k, v with
                    | "name", JStr n -> Some n
                    | _ -> None)
                |> Option.defaultValue ""

            members
            |> List.map (fun (k, v) ->
                match k, v with
                | "methods", JArr ms ->
                    k,
                    JArr(
                        ms
                        |> List.map (fun m ->
                            match m with
                            | JObj mm -> JObj(ofMethod name mm)
                            | other -> other)
                    )
                | _ -> k, v)

        match root with
        | JObj members ->
            members
            |> List.map (fun (k, v) ->
                match k, v with
                | "contracts", JArr cs ->
                    k,
                    JArr(
                        cs
                        |> List.map (fun c ->
                            match c with
                            | JObj cm -> JObj(ofContract cm)
                            | other -> other)
                    )
                | _ -> k, v)
            |> JObj
        | other -> other

    [<Literal>]
    let private MaxTypeDepth = 64

    /// What a type declares that changes its wire form or falls outside the wire subset of section 3.5, as a
    /// sentence; `None` when it is inside the wire subset.
    let private wireMember (idl: Idl) (t: IdlType) : string option =
        let enumOf name =
            idl.Enums |> List.tryFind (fun e -> e.Name = name)

        let fieldMember (owner: string) (f: IdlField) =
            if f.Opt = Optionality.HostOnly then
                Some $"the field '{f.Name}' of {owner} is host-only"
            elif not f.Aliases.IsEmpty then
                Some $"the field '{f.Name}' of {owner} declares aliases"
            elif f.Presence.IsSome then
                Some $"the field '{f.Name}' of {owner} declares a presence rule"
            else
                None

        match t with
        | TStr
        | TInt
        | TBool
        | TFloat
        | TInt64
        | TDecimal
        | TBytes
        | TTimeOfDay
        | TDuration
        | TList _
        | TSet _
        | TMap _
        | TKeyedMap _
        | TTuple _ -> None
        | TEnum name ->
            enumOf name
            |> Option.filter (fun e -> not e.Aliases.IsEmpty)
            |> Option.map (fun _ -> $"the enumeration '{name}' declares aliases")
        | TRecord(name, args) ->
            idl.Records
            |> List.tryFind (fun r -> r.Name = name)
            |> Option.bind (fun r ->
                if r.Params.Length <> args.Length then
                    Some
                        $"the record '{name}' declares {r.Params.Length} type parameter(s) and is applied to {args.Length}"
                elif r.Inline then
                    Some $"the record '{name}' is declared inline"
                else
                    r.Fields |> List.tryPick (fieldMember $"the record '{name}'"))
        | TUnion(name, args) ->
            idl.Unions
            |> List.tryFind (fun u -> u.Name = name)
            |> Option.bind (fun u ->
                if u.Params.Length <> args.Length then
                    Some
                        $"the union '{name}' declares {u.Params.Length} type parameter(s) and is applied to {args.Length}"
                elif u.Discrimination <> UnionDiscrimination.Tagged then
                    Some $"the union '{name}' tells its cases apart by presence"
                elif u.TagRule <> UnionTagRule.CaseName then
                    Some $"the union '{name}' declares a tag rule"
                elif idl.Harden.TransparentUnions |> List.exists (fun (union, _) -> union = name) then
                    Some $"the union '{name}' has a transparent case"
                else
                    u.Cases
                    |> List.tryPick (fun c ->
                        if c.Hosted.IsSome then
                            Some $"the case '{c.Tag}' of the union '{name}' is hosted"
                        else
                            c.Fields
                            |> List.tryPick (fieldMember $"the case '{c.Tag}' of the union '{name}'")))
        | TVar name -> Some $"the type parameter '{name}' is not bound"
        | THosted codec -> Some $"the hosted type '{codec.FSharp}' has no wire form"
        | TJson -> Some "arbitrary JSON ('json') has no declared wire schema"
        | TNode -> Some "a tree node ('node') is not a contract wire type"
        | TKind -> Some "a bare node kind ('kind') is not a contract wire type"
        | TOp -> Some "a tree operation ('op') is not a contract wire type"
        | TClosure -> Some "a closure ('closure') has no wire form"
        | TFn _ -> Some "a host function ('fn') has no wire form"
        | TOpaque -> Some "an opaque host value ('opaque') has no wire form"

    /// The types an instantiated type names directly: its type arguments and its substituted fields, cases, items, or
    /// keys.
    let private named (idl: Idl) (t: IdlType) : IdlType list =
        match t with
        | TRecord(name, args) ->
            let fields =
                match idl.Records |> List.tryFind (fun r -> r.Name = name) with
                | None -> []
                | Some r ->
                    match TypeParams.bindRecord r args with
                    | Some subst -> r.Fields |> List.map (fun f -> TypeParams.substitute subst f.Type)
                    | None -> []

            args @ fields
        | TUnion(name, args) ->
            let fields =
                match idl.Unions |> List.tryFind (fun u -> u.Name = name) with
                | None -> []
                | Some u ->
                    match TypeParams.bind u args with
                    | Some subst ->
                        u.Cases
                        |> List.collect (fun c -> c.Fields |> List.map (fun f -> TypeParams.substitute subst f.Type))
                    | None -> []

            args @ fields
        | TList item
        | TSet item -> [ item ]
        | TMap values -> [ values ]
        | TKeyedMap(keys, values) -> [ keys; values ]
        | TTuple components -> components
        | _ -> []

    /// Every instantiated type a method reaches up to `MaxTypeDepth` (section 3.5), each once, and whether expansion
    /// exceeded `MaxTypeDepth`.
    let private reached (idl: Idl) (m: IdlMethod) : IdlType list * bool =
        let roots =
            (m.Arguments |> List.map (fun a -> 0, a.Type))
            @ (m.Result |> Option.toList |> List.map (fun r -> 0, r))

        let rec walk (seen: IdlType list) (exceeded: bool) (pending: (int * IdlType) list) =
            match pending with
            | [] -> List.rev seen, exceeded
            | (_, t) :: rest when List.contains t seen -> walk seen exceeded rest
            | (depth, _) :: rest when depth > MaxTypeDepth -> walk seen true rest
            | (depth, t) :: rest ->
                let children = named idl t |> List.map (fun child -> depth + 1, child)
                walk (t :: seen) exceeded (rest @ children)

        walk [] false roots

    /// The faults of section 3.6's rules that are this specification's own, each at its method's path.
    let private ownFaults (idl: Idl) (own: Own list) : (PathSegment list * string) list = [
        if idl.Wire <> WireShape.Default then
            [], "the document declares a wire shape"

        for ci, c in List.indexed idl.Contracts do
            for mi, m in List.indexed c.Methods do
                let at = [
                    PathSegment.Key "contracts"
                    PathSegment.Index ci
                    PathSegment.Key "methods"
                    PathSegment.Index mi
                ]

                let name = Contract.methodName c.Name m.Id
                let types, exceeded = reached idl m

                if exceeded then
                    at, $"the method '{name}' reaches a type nested deeper than {MaxTypeDepth} levels"

                for t in types do
                    match wireMember idl t with
                    | Some what -> at, $"the method '{name}' reaches a type with no wire form here: {what}"
                    | None -> ()

                match own |> List.tryFind (fun o -> o.Contract = c.Name && o.Method = m.Id) with
                | Some o ->
                    if o.Alone && m.Shape <> MethodShape.Call then
                        at, $"the method '{name}' declares alone and is not of shape call"

                    match o.Author with
                    | Author.Party "" -> at, $"the method '{name}' names a party author with no name"
                    | _ -> ()
                | None -> ()
    ]

    /// The declaration a text holds, read by the language once this specification's own members are taken out, and
    /// what those members declared.
    let private declared (text: string) : Result<Idl * Own list, DocumentFault> =
        match Reading.parse text with
        | Error e -> Error(DocumentFault.Unreadable [ e ])
        | Ok root ->
            match separate root with
            | _, Error errors -> Error(DocumentFault.Unreadable errors)
            | stripped, Ok own ->
                match Artifact.ofJsonDetailed stripped with
                | Error errors -> Error(DocumentFault.Unreadable errors)
                | Ok checkedIdl -> Ok(checkedIdl.Idl, own)

    /// Read a contract document in any spelling section 2.6 reads. The document must declare a contract and be
    /// well-formed by its vocabulary's rules and by section 3.6; its identity is computed over the canonical text
    /// written for the declaration, never over the text it was given (section 3.8). The declaration is the one the
    /// canonical text reads to, so two spellings of one identity hold their sets in one order (section 3.7) and give
    /// equal descriptors. A method's `alone` and `author` are read here and the rest by the language, whose reader
    /// does not declare them (section 3.1); written at their defaults, they leave the identity as it was.
    let read (text: string) : Result<ContractDocument, DocumentFault> =
        match declared text with
        | Error fault -> Error fault
        | Ok(idl, _) when List.isEmpty idl.Contracts -> Error DocumentFault.NoContract
        | Ok(idl, own) ->
            match Declare.errors idl, Contract.faults idl, ownFaults idl own with
            | (_ :: _ as faults), _, _ -> Error(DocumentFault.Vocabulary faults)
            | [], (_ :: _ as faults), _ -> Error(DocumentFault.NotWellFormed faults)
            | [], [], (_ :: _ as faults) -> Error(DocumentFault.NoWireForm faults)
            | [], [], [] ->
                match Canonical.tryWrite Rendering.CrossHost (withOwn own (Artifact.json idl)) with
                | Error reason -> Error(DocumentFault.NoCanonicalText reason)
                | Ok canonical ->
                    // The canonical text was written from a declaration that read, so it reads too.
                    match declared canonical with
                    | Error fault -> Error fault
                    | Ok(declaration, own) ->
                        Ok {
                            Declaration = declaration
                            Alone =
                                own
                                |> List.filter _.Alone
                                |> List.map (fun o -> Contract.methodName o.Contract o.Method)
                                |> Set.ofList
                            Authors =
                                own
                                |> List.filter (fun o -> o.Author <> Author.Unstated)
                                |> List.map (fun o -> Contract.methodName o.Contract o.Method, o.Author)
                                |> Map.ofList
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
            |> List.map (fun m ->
                let name = Contract.methodName c.Name m.Id

                {
                    Document = document
                    Contract = c.Name
                    Method = m
                    Alone = document.Alone.Contains name
                    Author = document.Authors.TryFind name |> Option.defaultValue Author.Unstated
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
