// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Generator

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC

/// One method as the generator writes it.
type MethodPlan = {
    /// The method, as the runtime reads it from the document.
    Descriptor: MethodDescriptor
    /// The name of the record that holds the method's arguments, `<Contract><Method>Arguments`, for a method that
    /// takes at least one; a method with no argument takes `unit`.
    ArgumentsName: string option
    /// The name of the record whose one member `result` holds the method's result, `<Contract><Method>Result`, for
    /// a method that answers a value.
    ResultName: string option
    /// The name of the method's case in its contract's call, reply and query types: the method's id with its first
    /// letter in upper case, or `M` and the id when the id begins with an underscore.
    CaseName: string
}

/// What one run of the generator works from: the document, read once, and every name the generator declares.
type Plan = {
    /// The namespace the F# is generated into, which also names the F* modules.
    Namespace: string
    /// The contract document.
    Document: ContractDocument
    /// Every method of every contract, in canonical order: by contract name, then by method id.
    Methods: MethodPlan list
}

[<RequireQualifiedAccess>]
module Plan =

    /// The modules the generator writes into the namespace beside one module a contract.
    let reservedModules = [ "Types"; "Codec"; "Declaration" ]

    /// What follows a contract's name in the names of the types its effects are written in, and of the module that
    /// hands them to an interpreter: for `Inventory`, `InventoryCall`, `InventoryReply`, `InventoryQuery`,
    /// `InventoryStream`, `InventoryStreamEvent`, `InventoryJob`, `InventoryStarted`, `InventoryWatch`,
    /// `InventoryJobEvent` and `InventoryEffects`.
    let effectSuffixes = [
        "Call"
        "Reply"
        "Query"
        "Stream"
        "StreamEvent"
        "Job"
        "Started"
        "Watch"
        "JobEvent"
        "Effects"
    ]

    let private isIdentifier (s: string) : bool =
        s <> ""
        && (System.Char.IsAsciiLetter s.[0] || s.[0] = '_')
        && s |> Seq.forall (fun c -> System.Char.IsAsciiLetterOrDigit c || c = '_')

    /// An identifier with its first character in upper case.
    let capitalised (id: string) : string =
        if id = "" then
            id
        else
            string (System.Char.ToUpperInvariant id.[0]) + id.Substring 1

    /// The methods of the text's contracts that declare no authority, as `<contract>.<method>`, read from the text
    /// as JSON and from nothing else, so that the refusal does not depend on the wording of another fault. A text
    /// that is not JSON, or not shaped as a contract document, names none here and is refused when it is read.
    let private withoutAuthority (text: string) : string list =
        let memberOf (name: string) (members: (string * JVal) list) =
            members |> List.tryFind (fun (k, _) -> k = name) |> Option.map snd

        match Decoder.parse ReadOptions.strict text with
        | Ok(JObj root) ->
            match memberOf "contracts" root with
            | Some(JArr contracts) -> [
                for contract in contracts do
                    match contract with
                    | JObj c ->
                        match memberOf "name" c, memberOf "methods" c with
                        | Some(JStr name), Some(JArr methods) ->
                            for method in methods do
                                match method with
                                | JObj m ->
                                    match memberOf "id" m, memberOf "authority" m with
                                    | Some(JStr id), (None | Some(JArr [])) -> name + "." + id
                                    | _ -> ()
                                | _ -> ()
                        | _ -> ()
                    | _ -> ()
              ]
            | _ -> []
        | _ -> []

    let private methodPlan (d: MethodDescriptor) : MethodPlan =
        let stem = d.Contract + capitalised d.Method.Id

        {
            Descriptor = d
            ArgumentsName =
                if List.isEmpty d.Method.Arguments then
                    None
                else
                    Some(stem + "Arguments")
            ResultName = d.Method.Result |> Option.map (fun _ -> stem + "Result")
            CaseName =
                if d.Method.Id.StartsWith "_" then
                    "M" + d.Method.Id
                else
                    capitalised d.Method.Id
        }

    /// The first name the generator would declare twice, with what already holds it.
    let private taken (document: ContractDocument) (methods: MethodPlan list) : (string * string) option =
        let idl = document.Declaration

        let declared = [
            for k in idl.Kinds -> k.Tag, "a kind of the document"
            for k in idl.Ops -> k.Tag, "an op of the document"
            for r in idl.Records -> r.Name, "a record of the document"
            for u in idl.Unions -> u.Name, "a union of the document"
            for e in idl.Enums -> e.Name, "an enumeration of the document"
        ]

        let contracts =
            idl.Contracts
            |> List.choose (fun c ->
                if List.contains c.Name reservedModules then
                    Some(c.Name, "a module the generator writes beside the contracts' own")
                else
                    None)

        let generated = [
            for m in methods do
                for name in List.choose id [ m.ArgumentsName; m.ResultName ] -> name, MethodDescriptor.name m.Descriptor
        ]

        let clash =
            generated
            |> List.tryPick (fun (name, method) ->
                // The TypeScript declarations name a method's record `<name>Spec`.
                match declared |> List.tryFind (fun (d, _) -> d = name || d = name + "Spec") with
                | Some(_, what) -> Some(name, what)
                | None ->
                    generated
                    |> List.tryFind (fun (other, by) -> other = name && by <> method)
                    |> Option.map (fun (_, by) -> name, $"the method '{by}'"))

        // A contract's effect types stand in the namespace beside the contracts' modules.
        let effects =
            idl.Contracts
            |> List.tryPick (fun c ->
                effectSuffixes
                |> List.map (fun suffix -> c.Name + suffix)
                |> List.tryFind (fun name -> idl.Contracts |> List.exists (fun other -> other.Name = name))
                |> Option.map (fun name -> name, $"the contract '{name}'"))

        // Two methods of one contract whose ids differ only in the case of the first letter would share a case.
        let cases =
            methods
            |> List.tryPick (fun m ->
                methods
                |> List.tryFind (fun other ->
                    other.Descriptor.Contract = m.Descriptor.Contract
                    && other.CaseName = m.CaseName
                    && other.Descriptor.Method.Id <> m.Descriptor.Method.Id)
                |> Option.map (fun other -> m.CaseName, $"the method '{MethodDescriptor.name other.Descriptor}'"))

        match contracts with
        | first :: _ -> Some first
        | [] -> clash |> Option.orElse effects |> Option.orElse cases

    /// Read a contract document and plan its generation into `ns`.
    let make (ns: string) (text: string) : Result<Plan, Refusal> =
        if ns = "" || not (ns.Split('.') |> Array.forall isIdentifier) then
            Error(Refusal.Namespace ns)
        else
            match withoutAuthority text with
            | _ :: _ as methods -> Error(Refusal.NoAuthority methods)
            | [] ->
                // The document is read a second time from its own canonical text, and the plan is made from that
                // reading: what is generated is then a function of the document's identity, and two spellings of
                // one document (members in another order, a set listed another way round) generate the same bytes.
                match
                    ContractDocument.read text
                    |> Result.bind (fun spelt -> ContractDocument.read spelt.Text)
                with
                | Error fault -> Error(Refusal.Document fault)
                | Ok document ->
                    let methods = ContractDocument.methods document |> List.map methodPlan

                    match taken document methods with
                    | Some(name, by) -> Error(Refusal.NameTaken(name, by))
                    | None ->
                        Ok {
                            Namespace = ns
                            Document = document
                            Methods = methods
                        }

    /// The plan's methods grouped by contract, contracts and methods in canonical order.
    let contracts (plan: Plan) : (IdlContract * MethodPlan list) list =
        plan.Document.Declaration.Contracts
        |> List.sortWith (fun a b -> System.String.CompareOrdinal(a.Name, b.Name))
        |> List.map (fun c -> c, plan.Methods |> List.filter (fun m -> m.Descriptor.Contract = c.Name))

    let private field (name: string) (t: IdlType) (opt: Optionality) : IdlField = {
        Name = name
        Type = t
        Opt = opt
        Aliases = []
        Presence = None
        Annotations = Annotations.Empty
        Keyed = false
    }

    /// The members of the two declarations a method adds to a vocabulary: its arguments as declared (name, type
    /// and optionality), and its result as the one required member `result`.
    let private members (m: MethodPlan) : (string * IdlField list) list =
        List.choose id [
            m.ArgumentsName
            |> Option.map (fun name ->
                name, m.Descriptor.Method.Arguments |> List.map (fun a -> field a.Name a.Type a.Opt))
            match m.ResultName, m.Descriptor.Method.Result with
            | Some name, Some t -> Some(name, [ field "result" t Required ])
            | _ -> None
        ]

    /// The names of the declarations the methods add, in the plan's order.
    let added (plan: Plan) : string list =
        plan.Methods |> List.collect members |> List.map fst

    /// The document's vocabulary with one RECORD more for each method's arguments and for each method's result: the
    /// vocabulary the F# types and codecs are generated from. The arguments document is read and written exactly as
    /// that record (section 5.3), and a result rides as the one member of its record. The contracts themselves are
    /// left out: the generators beneath read types.
    let withRecords (plan: Plan) : Idl =
        let idl = plan.Document.Declaration

        let records: IdlRecord list =
            plan.Methods
            |> List.collect members
            |> List.map (fun (name, fields) -> {
                Name = name
                Params = []
                Fields = fields
                Annotations = Annotations.Empty
                Inline = false
            })

        {
            idl with
                Records = idl.Records @ records
                Contracts = []
        }

    /// The document's vocabulary with one KIND more for each method's arguments and for each method's result, the
    /// node laid out with its kind nested: the vocabulary the TypeScript codec, and the F* model and its theorems,
    /// are generated from. It is `FStarTarget.contractTypes`' vocabulary with every contract's methods in it, each
    /// kind named for its contract so that two contracts may share a method id.
    let withKinds (plan: Plan) : Idl =
        let idl = plan.Document.Declaration

        let kinds: IdlKind list =
            plan.Methods
            |> List.collect members
            |> List.map (fun (name, fields) -> {
                Tag = name
                Category = "contract"
                Fields = fields
                Annotations = Annotations.Empty
            })

        {
            idl with
                Kinds = idl.Kinds @ kinds
                Contracts = []
                Wire = {
                    idl.Wire with
                        NodeEnvelope = NodeEnvelopeShape.NestedKind
                }
        }

    /// Admit an `Idl` vocabulary through `Declare.check`, mapping any fault to `Refusal.Document`.
    let checkedVocabulary (idl: Idl) : Result<CheckedIdl, Refusal> =
        Declare.check idl
        |> Result.mapError (DocumentFault.Vocabulary >> Refusal.Document)
