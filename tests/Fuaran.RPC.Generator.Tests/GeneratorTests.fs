// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The generator itself: what it refuses and by what name, the goldens held byte for byte to a fresh generation, and
/// what the evidence says. .NET only: the generator is a .NET command, and these cases read files.
module Fuaran.RPC.Generator.Tests.GeneratorTests

open System
open System.IO
open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC
open Fuaran.RPC.Generator
open Fuaran.RPC.Tests.Check

let private root = Fuaran.RPC.Tests.Packed.root

let private utf8 = Text.UTF8Encoding(false)

/// The namespace the sample contract is generated into.
[<Literal>]
let SampleNamespace = "Sample.Stock"

let private samplePath =
    lazy (Path.Combine(root.Value, "tests", "goldens", "inventory.contract.json"))

let private goldens =
    lazy (Path.Combine(root.Value, "tests", "goldens", "inventory"))

/// The sample contract's text, as its author wrote it.
let private sample = lazy (File.ReadAllText(samplePath.Value, utf8))

/// The sample with one piece of its text replaced. A replacement that changes nothing fails the case: it would
/// otherwise show nothing.
let private changed (find: string) (put: string) : string =
    let text = sample.Value.Replace(find, put)

    if text = sample.Value then
        failwith $"the sample contract does not hold the text {find}"

    text

let private files (text: string) : Map<string, string> =
    match Generate.run SampleNamespace text with
    | Ok files -> files |> List.map (fun f -> f.Name, f.Text) |> Map.ofList
    | Error refusal -> failwith $"the sample was refused: {Refusal.describe refusal}"

let private readJson (text: string) : JVal =
    match Decoder.parse ReadOptions.strict text with
    | Ok value -> value
    | Error e -> failwith $"not JSON: {DecodeError.render e}"

let private memberOf (name: string) (value: JVal) : JVal =
    match value with
    | JObj members ->
        match members |> List.tryFind (fun (k, _) -> k = name) with
        | Some(_, found) -> found
        | None -> failwith $"no member {name}"
    | _ -> failwith $"not an object, so it has no member {name}"

let private items (value: JVal) : JVal list =
    match value with
    | JArr items -> items
    | _ -> failwith "not an array"

let private strings (value: JVal) : string list =
    items value
    |> List.map (fun item ->
        match item with
        | JStr s -> s
        | _ -> failwith "not a string")

/// The same document in another spelling: every object's members the other way round, every array whose order
/// the document does not mean reversed too, and white space between tokens.
let rec private respelt (key: string) (value: JVal) : string =
    let unordered =
        set [ "authority"; "serves"; "methods"; "contracts"; "records"; "unions"; "enums" ]

    match value with
    | JObj members ->
        let written =
            members
            |> List.rev
            |> List.map (fun (k, v) -> Canonical.write Rendering.CrossHost (JStr k) + " :\t" + respelt k v)

        "{ " + String.concat " ,\n" written + " }"
    | JArr items ->
        let ordered = if unordered.Contains key then List.rev items else items
        "[ " + String.concat " , " (ordered |> List.map (respelt "")) + " ]"
    | scalar -> Canonical.write Rendering.CrossHost scalar

/// A directory that does not exist yet, under the system's temporary directory.
let private scratch () : string =
    Path.Combine(Path.GetTempPath(), "fuaran-rpc-generator-" + Guid.NewGuid().ToString("N"))

let cases: Case list = [
    case "a method that declares no authority is refused by name"
    <| fun expect ->
        let emptied = changed "\"authority\": [\"stock.export\"]" "\"authority\": []"

        equal
            expect
            "an empty authority"
            (Error(Refusal.NoAuthority [ "Inventory.export" ]))
            (Generate.run SampleNamespace emptied)

        let absent = changed "\"authority\": [\"stock.export\"],\n" "\n"
        expect "the member is gone from the text" (not (absent.Contains "stock.export"))

        equal
            expect
            "an absent authority"
            (Error(Refusal.NoAuthority [ "Inventory.export" ]))
            (Generate.run SampleNamespace absent)

        let two =
            (changed "\"authority\": [\"stock.export\"]" "\"authority\": []")
                .Replace("\"authority\": [\"stock.write\"]", "\"authority\": []")

        match Generate.run SampleNamespace two with
        | Error refusal ->
            equal expect "the refusal's name" "NoAuthority" (Refusal.name refusal)

            equal
                expect
                "every method without one is named, in the document's order"
                (Refusal.NoAuthority [ "Inventory.reserve"; "Inventory.export" ])
                refusal

            let said = Refusal.describe refusal

            expect
                $"the sentence leads with the name: {said}"
                (said.StartsWith("NoAuthority: ", StringComparison.Ordinal))

            expect
                $"the sentence names the methods: {said}"
                (said.Contains "'Inventory.reserve'" && said.Contains "'Inventory.export'")
        | Ok _ -> expect "a document with two methods open to every caller was generated" false

    case "the command writes no file for a document it refuses, and says the refusal's name"
    <| fun expect ->
        let directory = scratch ()
        let contract = directory + ".contract.json"
        File.WriteAllText(contract, changed "\"authority\": [\"stock.export\"]" "\"authority\": []", utf8)

        let previous = Console.Error
        use captured = new StringWriter()

        let exit =
            try
                Console.SetError captured

                Program.main [|
                    "generate"
                    "--contract"
                    contract
                    "--namespace"
                    SampleNamespace
                    "--out"
                    directory
                |]
            finally
                Console.SetError previous
                File.Delete contract

        equal expect "the exit code" 1 exit
        expect "no directory was made" (not (Directory.Exists directory))
        let said = captured.ToString()
        expect $"the refusal is named on the error stream: {said}" (said.Contains "refused: NoAuthority: ")

    case "every other refusal has its name"
    <| fun expect ->
        let nameOf (ns: string) (text: string) =
            match Generate.run ns text with
            | Error refusal -> Refusal.name refusal
            | Ok _ -> "generated"

        equal expect "a namespace that is not one" "Namespace" (nameOf "Sample..Stock" sample.Value)
        equal expect "an empty namespace" "Namespace" (nameOf "" sample.Value)
        equal expect "a text that is not JSON" "Document" (nameOf SampleNamespace "{")

        equal
            expect
            "a document with no contract"
            "Document"
            (nameOf SampleNamespace (changed "\"name\": \"Inventory\"" "\"name\": \"Inventory\", \"methods\": []"))

        // A record of the document that already has the name the generator gives a method's arguments.
        equal
            expect
            "a name the generator would declare twice"
            "NameTaken"
            (nameOf SampleNamespace (sample.Value.Replace("\"Reservation\"", "\"InventoryGetArguments\"")))

        // A type outside section 3.5 in the JSON text is now refused at ContractDocument.read (`DocumentFault.NoWireForm`),
        // while `Generate.files` over a synthetic `Plan` still answers `Refusal.UnsupportedType`.
        equal
            expect
            "a result of a type outside section 3.5 is refused at ContractDocument.read"
            "Document"
            (nameOf SampleNamespace (changed "\"result\": { \"$type\": \"int\" }" "\"result\": { \"$type\": \"json\" }"))

        match
            Generate.run
                SampleNamespace
                (changed
                    "\"name\": \"note\",
              \"type\": { \"$type\": \"str\" }"
                    "\"name\": \"note\",
              \"type\": { \"$type\": \"json\" }")
        with
        | Error(Refusal.Document(DocumentFault.NoWireForm _)) -> ()
        | other -> expect $"expected Refusal.Document(NoWireForm), got {other}" false

        match Plan.make SampleNamespace sample.Value with
        | Error refusal -> expect $"sample Plan.make failed: {Refusal.describe refusal}" false
        | Ok validPlan ->
            let syntheticMethods =
                validPlan.Methods
                |> List.map (fun mp ->
                    if MethodDescriptor.name mp.Descriptor = "Inventory.put" then
                        let badArgs =
                            mp.Descriptor.Method.Arguments
                            |> List.map (fun a -> if a.Name = "note" then { a with Type = TJson } else a)

                        {
                            mp with
                                Descriptor = {
                                    mp.Descriptor with
                                        Method = {
                                            mp.Descriptor.Method with
                                                Arguments = badArgs
                                        }
                                }
                        }
                    else
                        mp)

            equal
                expect
                "Generate.files refuses an unmapped IdlType on a synthetic Plan as UnsupportedType"
                (Error(Refusal.UnsupportedType("Inventory.put", "the argument 'note'", """{"$type":"json"}""")))
                (Generate.files {
                    validPlan with
                        Methods = syntheticMethods
                })

        // A contract named as one of the modules the generator always writes.
        equal
            expect
            "a contract named as a generated module"
            "NameTaken"
            (nameOf SampleNamespace (changed "\"name\": \"Inventory\"" "\"name\": \"Codec\""))

    case "the goldens are what the sample contract generates, byte for byte"
    <| fun expect ->
        let generated = files sample.Value
        expect "something is generated" (not generated.IsEmpty)

        for KeyValue(name, text) in generated do
            let path = Path.Combine(goldens.Value, name)

            if not (File.Exists path) then
                expect $"{name} is generated and is not among the goldens" false
            else
                expect
                    $"{name} differs from what the sample contract generates: regenerate the goldens (README, 'The goldens')"
                    (File.ReadAllBytes path = utf8.GetBytes text)

        for path in Directory.GetFiles goldens.Value do
            let name = Path.GetFileName path |> string
            expect $"{name} is among the goldens and is not generated" (generated.ContainsKey name)

    case "every generated text ends its lines with a line feed and holds no byte-order mark"
    <| fun expect ->
        for KeyValue(name, text) in files sample.Value do
            expect $"{name} holds a carriage return" (not (text.Contains "\r"))
            expect $"{name} does not end in a line feed" (text.EndsWith("\n", StringComparison.Ordinal))
            expect $"{name} starts with a byte-order mark" (not (text.StartsWith("﻿", StringComparison.Ordinal)))

    case "another spelling of the same document generates the same bytes"
    <| fun expect ->
        let other = respelt "" (readJson sample.Value)
        expect "the spelling differs" (other <> sample.Value)

        match ContractDocument.read sample.Value, ContractDocument.read other with
        | Ok a, Ok b -> equal expect "the two spellings are one document" a.Identity b.Identity
        | _ -> expect "a spelling does not read" false

        equal expect "the generated files" (files sample.Value) (files other)

    case "the manifest lists every file, and names what the model leaves out"
    <| fun expect ->
        let generated = files sample.Value
        let manifest = readJson generated.[Generate.ManifestName]

        let listed =
            items (memberOf "projections" manifest)
            |> List.collect (fun p -> strings (memberOf "files" p))

        equal
            expect
            "the files the manifest lists, with the manifest"
            (generated |> Map.toList |> List.map fst |> List.sort)
            (Generate.ManifestName :: listed |> List.sort)

        equal
            expect
            "one projection an entry of the generator's list"
            (Generate.projections |> List.map _.Name)
            (items (memberOf "projections" manifest)
             |> List.map (fun p ->
                 match memberOf "name" p with
                 | JStr name -> name
                 | _ -> ""))

        let model = memberOf "model" manifest
        let modelled = strings (memberOf "modelled" model)

        let refused =
            items (memberOf "refused" model)
            |> List.map (fun r ->
                match memberOf "kind" r, memberOf "reason" r with
                | JStr kind, JStr reason -> kind, reason
                | _ -> failwith "a refused kind without a name or a reason")

        // Named, never dropped: every kind a method adds is either modelled or refused with a reason.
        match Plan.make SampleNamespace sample.Value with
        | Ok plan ->
            equal
                expect
                "every kind is modelled or refused"
                (Plan.added plan |> List.sort)
                (modelled @ List.map fst refused |> List.sort)
        | Error refusal -> expect $"the sample was refused: {Refusal.describe refusal}" false

        expect "the sample has a kind the model covers" (not modelled.IsEmpty)

        // The sample's `find` has an argument with a numeric default, which the F* target does not model.
        equal expect "the kinds the model refuses" [ "InventoryFindArguments" ] (refused |> List.map fst)

        for kind, reason in refused do
            expect $"{kind} is refused without a reason" (reason <> "")

        let stem = "Sample.Stock"
        expect "the model is generated" (generated.ContainsKey(stem + ".Model.fst"))
        expect "the theorems are generated" (generated.ContainsKey(stem + ".ModelProofs.fst"))

        for kind in modelled do
            expect $"the model does not mention {kind}" (generated.[stem + ".Model.fst"].Contains kind)

    case "the capabilities written as evidence are the ones the generated code registers"
    <| fun expect ->
        let written = items (readJson (files sample.Value).["capabilities.json"])

        equal
            expect
            "one entry a registration, in order"
            (Sample.Stock.Inventory.registrations
             |> List.map (fun r -> MethodDescriptor.name r.Method))
            (written
             |> List.map (fun entry ->
                 match memberOf "method" entry with
                 | JStr name -> name
                 | _ -> ""))

        for r, entry in List.zip Sample.Stock.Inventory.registrations written do
            let name = MethodDescriptor.name r.Method
            // In canonical text on both sides: the evidence is written with its members sorted.
            equal
                expect
                $"{name}: the capability"
                (Canonical.write Rendering.CrossHost (CapabilityCodec.encodeJson r.Capability))
                (Canonical.write Rendering.CrossHost (memberOf "capability" entry))

            equal expect $"{name}: the authority" r.Authority (strings (memberOf "authority" entry))

    case "the contract written as evidence is the canonical text the generated code holds"
    <| fun expect ->
        let generated = files sample.Value
        equal expect "contract.json" (Sample.Stock.Declaration.Text + "\n") generated.["contract.json"]

        equal
            expect
            "its digest is the identity"
            Sample.Stock.Declaration.Identity
            ("sha256:" + Fuaran.Core.Hash.sha256Hex Sample.Stock.Declaration.Text)

    case
        "a method of shape stream or job gets an F# call and server slot, a TypeScript call of its shape, and no binary codec or core entry"
    <| fun expect ->
        let generated = files sample.Value
        let manifest = readJson generated.[Generate.ManifestName]

        let callable =
            items (memberOf "methods" manifest)
            |> List.map (fun m ->
                match memberOf "method" m, memberOf "shape" m, memberOf "callable" m with
                | JStr name, JStr shape, JBool callable -> name, shape, callable
                | _ -> failwith "a method of the manifest is not as expected")

        for name, shape, isCallable in callable do
            equal expect $"{name} ({shape}) is callable" (shape = "call") isCallable

        let fsharp = generated.["Contract.fs"]
        let typescript = generated.["client.ts"]

        // The core entries: the list `entries` builds, up to its end.
        let entries =
            let from =
                fsharp.IndexOf("    let entries (server: Server<'Context>)", StringComparison.Ordinal)

            fsharp.Substring(from, fsharp.IndexOf("    ]", from, StringComparison.Ordinal) - from)

        for id in [ "watch"; "export" ] do
            expect $"the F# client has no call for {id}" (fsharp.Contains $"        let {id} (")
            expect $"the F# server has no slot for {id}" (fsharp.Contains $"        {id}: 'Context")
            expect $"the F# binary codec of {id} is written" (not (fsharp.Contains $"        let {id}: BinaryCodec<"))
            expect $"the F# core entry of {id} is written" (not (entries.Contains $"Methods.{id} "))
            expect $"the F# binding of {id} is missing" (fsharp.Contains $"        let {id}: MethodBinding<")

        expect
            "the TypeScript client builds a StreamCall for watch"
            (typescript.Contains "): StreamCall<InventoryWatchResult> => ({")

        expect
            "the TypeScript client builds a JobCall for export"
            (typescript.Contains "  export: (): JobCall<InventoryExportResult> => ({")

        expect
            "the TypeScript client lists the reader of export's result"
            (typescript.Contains "export const InventoryJobs = {")

        expect
            "the job's server slot hands it a progress reporter"
            (fsharp.Contains "        export: 'Context -> unit -> (float -> unit) -> Async<Result<byte[], CallError>>")

        expect
            "the job's entry"
            (fsharp.Contains "    let jobs (server: Server<'Context>) : JobEntry<'Context> list = ["
             && fsharp.Contains "        JobEntry.ofBinding Methods.export server.export")

        expect "the stream's entry" (fsharp.Contains "        StreamEntry.ofBinding Methods.watch server.watch")

        // The checks above would pass on a text that held no binary codec at all.
        expect "the F# binary codec of get" (fsharp.Contains "        let get: BinaryCodec<")
        expect "the core entry of get" (entries.Contains "Methods.get ")
        expect "the F# client has a call for get" (fsharp.Contains "        let get (")
        expect "the F# server has a slot for get" (fsharp.Contains "        get: 'Context")
        expect "the TypeScript client has a call for get" (typescript.Contains "  get: (")

    case "a contract's calls are written as effects: its call, reply and query types and the interpreter's lines"
    <| fun expect ->
        let generated = files sample.Value
        let effects = generated.["Effects.fs"]

        for declared in
            [
                "type InventoryCall ="
                "type InventoryReply ="
                "type InventoryQuery ="
                "module InventoryEffects ="
                "    let replyKind (reply: InventoryReply) : string ="
                "    let error (reply: InventoryReply) : CallError option ="
                "    /// start and its watch. `answers` is the application's word for this service, which a method's `author` can"
                "    /// lower to a party's untrusted content and never raises."
                "    let kinds (answers: global.Fuaran.MVU.Trust) : global.Fuaran.MVU.EffectKind list = ["
                "    let perform"
                "    let start"
            ] do
            expect $"Effects.fs does not hold: {declared}" (effects.Contains declared)

        // A method of shape stream or job is no call, so the call type has no case for it; and only a method that
        // declares a cache lifetime is a query.
        let callType =
            let from = effects.IndexOf("type InventoryCall =", StringComparison.Ordinal)
            effects.Substring(from, effects.IndexOf("type InventoryReply =", StringComparison.Ordinal) - from)

        for id in [ "Watch"; "Export" ] do
            expect $"the call type has a case for {id}" (not (callType.Contains $"    | {id}"))

        for declared in
            [
                "type InventoryStream ="
                "    | Watch of arguments: Types.InventoryWatchArguments"
                "type InventoryJob ="
                "type InventoryWatch ="
                "    | Export of handle: string"
                "    let stream"
                "    let startJob"
                "    let watch"
            ] do
            expect $"Effects.fs does not hold: {declared}" (effects.Contains declared)

        let queries =
            let from = effects.IndexOf("type InventoryQuery =", StringComparison.Ordinal)
            effects.Substring(from, effects.IndexOf("type InventoryStream =", StringComparison.Ordinal) - from)

        expect
            "the query type has no case for get"
            (queries.Contains "    | Get of arguments: Types.InventoryGetArguments")

        expect "the query type has no Refresh opt-in case" (queries.Contains "    | Refresh of query: InventoryQuery")

        expect
            "the query comment does not state that a fresh held answer sends no request"
            (effects.Contains "with no request while that answer")

        expect "the query comment does not name Refresh as the opt-in" (effects.Contains "Wrap a query in `Refresh`")

        expect
            "start does not dispatch Refresh through Performer.refreshQuery"
            (effects.Contains "Fuaran.RPC.MVU.Performer.refreshQuery")

        for id in [ "Count"; "Find"; "Put"; "Reserve" ] do
            expect $"the query type has a case for {id}" (not (queries.Contains $"    | {id}"))

        let projection =
            items (memberOf "projections" (readJson generated.[Generate.ManifestName]))
            |> List.filter (fun p -> memberOf "name" p = JStr "mvu-effects")
            |> List.map (fun p -> strings (memberOf "files" p))

        equal expect "the files of the projection mvu-effects" [ [ "Effects.fs" ] ] projection

    case "a cached method named refresh clashes with the query Refresh case, while an uncached one does not"
    <| fun expect ->
        let withMethod (method: string) =
            """{"version":1,"contracts":[{"name":"Clock","methods":["""
            + method
            + """]}],"enums":[],"records":[],"unions":[],"kinds":[],"nodeFields":[],"defaults":[],"harden":{"gatedKind":"","placeholderField":"","placeholderKind":"","textLiteralCase":"","textLiteralField":"","transparentUnions":[],"valueLiteralCase":"","valueLiteralField":""}}"""

        let uncached =
            """{"id":"refresh","arguments":[],"result":{"$type":"nothing"},"effect":{"determinism":"clock","host":"writesHost"},"authority":["anyone"],"serves":[1]}"""

        let cached =
            """{"id":"refresh","arguments":[],"result":{"$type":"nothing"},"effect":{"determinism":"clock","host":"readsHost"},"authority":["anyone"],"serves":[1],"readPolicy":{"$type":"cached","seconds":30}}"""

        match Generate.run "Tiny" (withMethod uncached) with
        | Ok written ->
            let effects = written |> List.find (fun f -> f.Name = "Effects.fs")
            expect "the uncached call case is written" (effects.Text.Contains "    | Refresh")
            expect "no query type is written" (not (effects.Text.Contains "ClockQuery"))
        | Error refusal -> expect $"an uncached method named refresh was refused: {Refusal.describe refusal}" false

        match Generate.run "Tiny" (withMethod cached) with
        | Error(Refusal.NameTaken(name, _)) -> equal expect "the clashing case name" "Refresh" name
        | Error other -> expect $"expected NameTaken, got {Refusal.name other}" false
        | Ok _ -> expect "a cached method named refresh was admitted despite clashing with ClockQuery.Refresh" false

    case "a contract with no cached method has no query type, and one with no call has effects for its job alone"
    <| fun expect ->
        let withMethod (method: string) =
            """{"version":1,"contracts":[{"name":"Clock","methods":["""
            + method
            + """]}],"enums":[],"records":[],"unions":[],"kinds":[],"nodeFields":[],"defaults":[],"harden":{"gatedKind":"","placeholderField":"","placeholderKind":"","textLiteralCase":"","textLiteralField":"","transparentUnions":[],"valueLiteralCase":"","valueLiteralField":""}}"""

        let tick (extra: string) =
            """{"id":"tick","arguments":[],"result":{"$type":"nothing"},"effect":{"determinism":"clock","host":"writesHost"},"authority":["anyone"],"serves":[1]"""
            + extra
            + "}"

        let names (text: string) =
            match Generate.run "Tiny" text with
            | Ok written -> written |> List.map (fun f -> f.Name, f.Text) |> Map.ofList
            | Error refusal -> failwith $"refused: {Refusal.describe refusal}"

        let called = names (withMethod (tick ""))
        expect "Effects.fs is written for a contract with a call" (called.ContainsKey "Effects.fs")
        expect "the call's case" (called.["Effects.fs"].Contains "    | Tick")
        expect "a query type with no cached method" (not (called.["Effects.fs"].Contains "ClockQuery"))
        expect "a line for queries with no cached method" (not (called.["Effects.fs"].Contains "let start"))

        // An id that begins with an underscore cannot begin a case's name as it stands.
        let underscored =
            names (withMethod ((tick "").Replace("\"id\":\"tick\"", "\"id\":\"_tick\"")))

        expect
            "the case of a method whose id begins with an underscore"
            (underscored.["Effects.fs"].Contains "    | M_tick")

        let job = names (withMethod (tick ",\"shape\":\"job\""))
        expect "Contract.fs is written for a contract with no call" (job.ContainsKey "Contract.fs")
        expect "Effects.fs is not written for a contract whose one method is a job" (job.ContainsKey "Effects.fs")
        expect "the job's case" (job.["Effects.fs"].Contains "type ClockJob =")
        expect "a call type with no call" (not (job.["Effects.fs"].Contains "ClockCall"))

        // The names the effects add are refused where the document already has them: a second contract named as
        // the first's reply type, and two methods whose cases would have one name.
        let nameOf (text: string) =
            match Generate.run "Tiny" text with
            | Error refusal -> Refusal.name refusal
            | Ok _ -> "generated"

        let two = withMethod (tick "")

        equal
            expect
            "a contract named as another's reply type"
            "NameTaken"
            (nameOf (
                two.Replace("]}],\"enums\"", "]},{\"name\":\"ClockReply\",\"methods\":[" + tick "" + "]}],\"enums\"")
            ))

        for suffix in [ "Stream"; "StreamEvent"; "Job"; "Started"; "Watch"; "JobEvent" ] do
            equal
                expect
                $"a contract named as another's {suffix} type"
                "NameTaken"
                (nameOf (
                    two.Replace(
                        "]}],\"enums\"",
                        "]},{\"name\":\"Clock" + suffix + "\",\"methods\":[" + tick "" + "]}],\"enums\""
                    )
                ))

        equal
            expect
            "two methods whose cases would have one name"
            "NameTaken"
            (nameOf (withMethod (tick "" + "," + (tick "").Replace("\"id\":\"tick\"", "\"id\":\"Tick\""))))

    case "a contract with no declared type and no argument generates, and writes no types or codec"
    <| fun expect ->
        let tiny =
            """{"version":1,"contracts":[{"name":"Clock","methods":[{"id":"tick","arguments":[],"result":{"$type":"nothing"},"effect":{"determinism":"clock","host":"writesHost"},"authority":["anyone"],"serves":[1]}]}],"enums":[],"records":[],"unions":[],"kinds":[],"nodeFields":[],"defaults":[],"harden":{"gatedKind":"","placeholderField":"","placeholderKind":"","textLiteralCase":"","textLiteralField":"","transparentUnions":[],"valueLiteralCase":"","valueLiteralField":""}}"""

        match Generate.run "Tiny" tiny with
        | Error refusal -> expect $"refused: {Refusal.describe refusal}" false
        | Ok written ->
            let names = written |> List.map _.Name
            expect "Contract.fs is written" (List.contains "Contract.fs" names)
            expect "client.ts is written" (List.contains "client.ts" names)
            expect "no Types.fs" (not (List.contains "Types.fs" names))
            expect "no Codec.fs" (not (List.contains "Codec.fs" names))

            expect
                "no model: there is no kind to model"
                (not (names |> List.exists (fun n -> n.EndsWith(".fst", StringComparison.Ordinal))))

    case "a method id that F# keeps as a word is written between backticks, and a description is escaped"
    <| fun expect ->
        let odd =
            """{"version":1,"contracts":[{"name":"Odd","methods":[{"id":"match","doc":"A <b>bold</b> claim & a comment end */ here.","arguments":[{"name":"type","type":{"$type":"str"},"optionality":{"$type":"required"}}],"result":{"$type":"tuple","of":[{"$type":"str"},{"$type":"int64"}]},"effect":{"determinism":"deterministic","host":"pure"},"authority":["anyone"],"serves":[1]}]}],"enums":[],"records":[],"unions":[],"kinds":[],"nodeFields":[],"defaults":[],"harden":{"gatedKind":"","placeholderField":"","placeholderKind":"","textLiteralCase":"","textLiteralField":"","transparentUnions":[],"valueLiteralCase":"","valueLiteralField":""}}"""

        match Generate.run "Odd.Names" odd with
        | Error refusal -> expect $"refused: {Refusal.describe refusal}" false
        | Ok written ->
            let text (name: string) =
                (written |> List.find (fun f -> f.Name = name)).Text

            let fsharp = text "Contract.fs"
            let typescript = text "client.ts"

            expect
                "the binding's name"
                (fsharp.Contains "let ``match``: MethodBinding<Types.OddMatchArguments, (string * int64)> = {")

            expect "the call's name" (fsharp.Contains "let ``match`` (arguments: Types.OddMatchArguments)")
            expect "the server's slot" (fsharp.Contains "``match``: 'Context -> Types.OddMatchArguments -> ")

            expect
                "the description in F#"
                (fsharp.Contains "A &lt;b&gt;bold&lt;/b&gt; claim &amp; a comment end */ here.")

            expect "the description in TypeScript" (typescript.Contains "A <b>bold</b> claim & a comment end * / here.")

            expect
                "the TypeScript member"
                (typescript.Contains "  match: (args: OddMatchArguments): Call<OddMatchResult> => ({")

    case "the command holds a directory to a fresh generation, and says which file is not held"
    <| fun expect ->
        let directory = scratch ()

        let run (extra: string list) : int * string =
            let previousOut = Console.Out
            let previousError = Console.Error
            use out = new StringWriter()
            use error = new StringWriter()

            try
                Console.SetOut out
                Console.SetError error

                let exit =
                    Program.main (
                        Array.ofList (
                            [
                                "generate"
                                "--contract"
                                samplePath.Value
                                "--namespace"
                                SampleNamespace
                                "--out"
                                directory
                            ]
                            @ extra
                        )
                    )

                exit, error.ToString()
            finally
                Console.SetOut previousOut
                Console.SetError previousError

        try
            equal expect "a check of a directory that is not there" 1 (fst (run [ "--check" ]))
            equal expect "writing" 0 (fst (run []))
            equal expect "a check of what was just written" 0 (fst (run [ "--check" ]))

            let client = Path.Combine(directory, "client.ts")
            File.AppendAllText(client, "// edited by hand\n")
            let exit, said = run [ "--check" ]
            equal expect "a check after a hand edit" 1 exit
            expect $"the edited file is named: {said}" (said.Contains "client.ts: differs")

            File.WriteAllText(Path.Combine(directory, "stray.txt"), "x")
            equal expect "writing again" 0 (fst (run []))
            let exit, said = run [ "--check" ]
            equal expect "a check with a file the document does not generate" 1 exit
            expect $"the stray file is named: {said}" (said.Contains "stray.txt: not generated")
        finally
            if Directory.Exists directory then
                Directory.Delete(directory, true)

    case "a contract with one stream, one job and no call generates F# that compiles"
    <| fun expect ->
        let contractText =
            """{
  "version": 1,
  "contracts": [
    {
      "name": "Workers",
      "doc": "A contract with one stream, one job, and no call.",
      "methods": [
        {
          "id": "events",
          "doc": "A stream of events.",
          "shape": "stream",
          "arguments": [],
          "result": { "$type": "str" },
          "effect": { "determinism": "clock", "host": "readsHost" },
          "authority": ["workers.read"],
          "serves": [1]
        },
        {
          "id": "export",
          "doc": "A background export job.",
          "shape": "job",
          "arguments": [],
          "result": { "$type": "str" },
          "effect": { "determinism": "clock", "host": "writesHost" },
          "authority": ["workers.write"],
          "serves": [1]
        }
      ]
    }
  ],
  "enums": [],
  "records": [],
  "unions": [],
  "kinds": [],
  "nodeFields": [],
  "defaults": [],
  "harden": {
    "gatedKind": "",
    "placeholderField": "",
    "placeholderKind": "",
    "textLiteralCase": "",
    "textLiteralField": "",
    "transparentUnions": [],
    "valueLiteralCase": "",
    "valueLiteralField": ""
  }
}"""

        match Generate.run "Probe.Workers" contractText with
        | Error refusal -> expect $"refused: {Refusal.describe refusal}" false
        | Ok written ->
            let contractFs = (written |> List.find (fun f -> f.Name = "Contract.fs")).Text

            expect
                "entries is emitted as an empty list"
                (contractFs.Contains "let entries (_: Server<'Context>) : DispatchEntry<'Context> list = []")

            let directory = scratch ()

            try
                Directory.CreateDirectory directory |> ignore

                for file in written do
                    File.WriteAllText(Path.Combine(directory, file.Name), file.Text, utf8)

                let rpcProject = Path.Combine(root.Value, "src", "Fuaran.RPC", "Fuaran.RPC.fsproj")

                let fsproj =
                    $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Types.fs" />
    <Compile Include="Codec.fs" />
    <Compile Include="Contract.fs" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="{rpcProject}" />
  </ItemGroup>
</Project>
"""

                let projectPath = Path.Combine(directory, "Probe.fsproj")
                File.WriteAllText(projectPath, fsproj, utf8)

                let psi =
                    Diagnostics.ProcessStartInfo(
                        "dotnet",
                        $"build \"{projectPath}\" --nologo",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        WorkingDirectory = directory
                    )

                match Diagnostics.Process.Start psi with
                | null -> expect "could not start dotnet build" false
                | proc ->
                    use proc = proc
                    let stdout = proc.StandardOutput.ReadToEnd()
                    let stderr = proc.StandardError.ReadToEnd()
                    proc.WaitForExit()

                    expect
                        $"generated F# did not compile (exit {proc.ExitCode}):\n{stdout}\n{stderr}"
                        (proc.ExitCode = 0)
            finally
                if Directory.Exists directory then
                    Directory.Delete(directory, true)

    case "an empty-method contract generates F# that compiles"
    <| fun expect ->
        let contractText =
            """{
  "version": 1,
  "contracts": [
    {
      "name": "Empty",
      "doc": "A contract with no methods.",
      "methods": []
    }
  ],
  "enums": [],
  "records": [],
  "unions": [],
  "kinds": [],
  "nodeFields": [],
  "defaults": [],
  "harden": {
    "gatedKind": "",
    "placeholderField": "",
    "placeholderKind": "",
    "textLiteralCase": "",
    "textLiteralField": "",
    "transparentUnions": [],
    "valueLiteralCase": "",
    "valueLiteralField": ""
  }
}"""

        match Generate.run "Probe.Empty" contractText with
        | Error refusal -> expect $"refused: {Refusal.describe refusal}" false
        | Ok written ->
            let directory = scratch ()

            try
                Directory.CreateDirectory directory |> ignore

                for file in written do
                    File.WriteAllText(Path.Combine(directory, file.Name), file.Text, utf8)

                let compileItems =
                    [ "Types.fs"; "Codec.fs"; "Contract.fs"; "Effects.fs" ]
                    |> List.filter (fun name -> written |> List.exists (fun f -> f.Name = name))
                    |> List.map (fun name -> $"    <Compile Include=\"{name}\" />")
                    |> String.concat "\n"

                let rpcProject = Path.Combine(root.Value, "src", "Fuaran.RPC", "Fuaran.RPC.fsproj")

                let mvuProject =
                    Path.Combine(root.Value, "src", "Fuaran.RPC.MVU", "Fuaran.RPC.MVU.fsproj")

                let fsproj =
                    $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
{compileItems}
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="{rpcProject}" />
    <ProjectReference Include="{mvuProject}" />
  </ItemGroup>
</Project>
"""

                let projectPath = Path.Combine(directory, "ProbeEmpty.fsproj")
                File.WriteAllText(projectPath, fsproj, utf8)

                let psi =
                    Diagnostics.ProcessStartInfo(
                        "dotnet",
                        $"build \"{projectPath}\" --nologo",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        WorkingDirectory = directory
                    )

                match Diagnostics.Process.Start psi with
                | null -> expect "could not start dotnet build" false
                | proc ->
                    use proc = proc
                    let stdout = proc.StandardOutput.ReadToEnd()
                    let stderr = proc.StandardError.ReadToEnd()
                    proc.WaitForExit()

                    expect
                        $"generated F# for empty contract did not compile (exit {proc.ExitCode}):\n{stdout}\n{stderr}"
                        (proc.ExitCode = 0)
            finally
                if Directory.Exists directory then
                    Directory.Delete(directory, true)

    case "vocabulary types named Calls, Jobs, Streams, Result and Fuaran generate F# that compiles"
    <| fun expect ->
        let contractText =
            """{
  "version": 1,
  "contracts": [
    {
      "name": "Service",
      "doc": "A contract whose vocabulary types use colliding names.",
      "methods": [
        {
          "id": "run",
          "doc": "A call using colliding vocabulary types.",
          "arguments": [
            { "name": "calls", "type": { "$type": "record", "name": "Calls" }, "optionality": { "$type": "required" } },
            { "name": "jobs", "type": { "$type": "record", "name": "Jobs" }, "optionality": { "$type": "required" } },
            { "name": "streams", "type": { "$type": "record", "name": "Streams" }, "optionality": { "$type": "required" } },
            { "name": "fuaran", "type": { "$type": "record", "name": "Fuaran" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "Result" },
          "effect": { "determinism": "deterministic", "host": "readsHost" },
          "readPolicy": { "$type": "cached", "seconds": 10 },
          "authority": ["service.read"],
          "serves": [1]
        },
        {
          "id": "watch",
          "doc": "A stream returning Result.",
          "shape": "stream",
          "arguments": [],
          "result": { "$type": "record", "name": "Result" },
          "effect": { "determinism": "network", "host": "readsHost" },
          "authority": ["service.read"],
          "serves": [1]
        },
        {
          "id": "export",
          "doc": "A job returning Fuaran.",
          "shape": "job",
          "arguments": [],
          "result": { "$type": "record", "name": "Fuaran" },
          "effect": { "determinism": "clock", "host": "writesHost" },
          "authority": ["service.write"],
          "serves": [1]
        }
      ]
    },
    {
      "name": "Fuaran",
      "doc": "A contract named Fuaran.",
      "methods": [
        {
          "id": "ping",
          "arguments": [],
          "result": { "$type": "str" },
          "effect": { "determinism": "deterministic", "host": "readsHost" },
          "authority": ["fuaran.read"],
          "serves": [1]
        }
      ]
    },
    {
      "name": "Result",
      "doc": "A contract named Result.",
      "methods": [
        {
          "id": "check",
          "arguments": [],
          "result": { "$type": "str" },
          "effect": { "determinism": "deterministic", "host": "readsHost" },
          "authority": ["result.read"],
          "serves": [1]
        }
      ]
    },
    {
      "name": "Calls",
      "doc": "A contract named Calls.",
      "methods": [
        {
          "id": "list",
          "arguments": [],
          "result": { "$type": "str" },
          "effect": { "determinism": "deterministic", "host": "readsHost" },
          "authority": ["calls.read"],
          "serves": [1]
        }
      ]
    },
    {
      "name": "RPC",
      "doc": "A contract named RPC inside a namespace ending in Fuaran.",
      "methods": [
        {
          "id": "status",
          "arguments": [],
          "result": { "$type": "str" },
          "effect": { "determinism": "deterministic", "host": "readsHost" },
          "authority": ["rpc.read"],
          "serves": [1]
        }
      ]
    }
  ],
  "enums": [],
  "records": [
    { "name": "Calls", "fields": [{ "name": "count", "type": { "$type": "int" }, "optionality": { "$type": "required" } }] },
    { "name": "Jobs", "fields": [{ "name": "label", "type": { "$type": "str" }, "optionality": { "$type": "required" } }] },
    { "name": "Streams", "fields": [{ "name": "active", "type": { "$type": "bool" }, "optionality": { "$type": "required" } }] },
    { "name": "Result", "fields": [{ "name": "value", "type": { "$type": "str" }, "optionality": { "$type": "required" } }] },
    { "name": "Fuaran", "fields": [{ "name": "tag", "type": { "$type": "str" }, "optionality": { "$type": "required" } }] }
  ],
  "unions": [],
  "kinds": [],
  "nodeFields": [],
  "defaults": [],
  "harden": {
    "gatedKind": "",
    "placeholderField": "",
    "placeholderKind": "",
    "textLiteralCase": "",
    "textLiteralField": "",
    "transparentUnions": [],
    "valueLiteralCase": "",
    "valueLiteralField": ""
  }
}"""

        match Generate.run "MyApp.Fuaran" contractText with
        | Error refusal -> expect $"refused: {Refusal.describe refusal}" false
        | Ok written ->
            let directory = scratch ()

            try
                Directory.CreateDirectory directory |> ignore

                for file in written do
                    File.WriteAllText(Path.Combine(directory, file.Name), file.Text, utf8)

                let compileItems =
                    [ "Types.fs"; "Codec.fs"; "Contract.fs"; "Effects.fs" ]
                    |> List.filter (fun name -> written |> List.exists (fun f -> f.Name = name))
                    |> List.map (fun name -> $"    <Compile Include=\"{name}\" />")
                    |> String.concat "\n"

                let rpcProject = Path.Combine(root.Value, "src", "Fuaran.RPC", "Fuaran.RPC.fsproj")

                let mvuProject =
                    Path.Combine(root.Value, "src", "Fuaran.RPC.MVU", "Fuaran.RPC.MVU.fsproj")

                let fsproj =
                    $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
{compileItems}
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="{rpcProject}" />
    <ProjectReference Include="{mvuProject}" />
  </ItemGroup>
</Project>
"""

                let projectPath = Path.Combine(directory, "ProbeHygiene.fsproj")
                File.WriteAllText(projectPath, fsproj, utf8)

                let psi =
                    Diagnostics.ProcessStartInfo(
                        "dotnet",
                        $"build \"{projectPath}\" --nologo",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        WorkingDirectory = directory
                    )

                match Diagnostics.Process.Start psi with
                | null -> expect "could not start dotnet build" false
                | proc ->
                    use proc = proc
                    let stdout = proc.StandardOutput.ReadToEnd()
                    let stderr = proc.StandardError.ReadToEnd()
                    proc.WaitForExit()

                    expect
                        $"generated F# for hygiene contract did not compile (exit {proc.ExitCode}):\n{stdout}\n{stderr}"
                        (proc.ExitCode = 0)
            finally
                if Directory.Exists directory then
                    Directory.Delete(directory, true)

    case
        "closed parameterised records and unions (Option<T>, Page<T>, Outcome<T, E>) generate F#, MVU effects, and TypeScript that compile and round-trip"
    <| fun expect ->
        let contractText =
            """{
  "version": 1,
  "contracts": [
    {
      "name": "Catalogue",
      "doc": "Generic pagination and optional cursors.",
      "methods": [
        {
          "id": "page",
          "doc": "Fetch a page of items.",
          "arguments": [
            { "name": "cursor", "type": { "$type": "union", "name": "Option", "args": [{ "$type": "str" }] }, "optionality": { "$type": "required" } },
            { "name": "filter", "type": { "$type": "union", "name": "Outcome", "args": [{ "$type": "int" }, { "$type": "str" }] }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "Page", "args": [{ "$type": "record", "name": "Item" }] },
          "effect": { "determinism": "deterministic", "host": "readsHost" },
          "readPolicy": { "$type": "cached", "seconds": 30 },
          "authority": ["catalogue.read"],
          "serves": [1]
        },
        {
          "id": "watch",
          "shape": "stream",
          "arguments": [
            { "name": "cursor", "type": { "$type": "union", "name": "Option", "args": [{ "$type": "str" }] }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "union", "name": "Option", "args": [{ "$type": "record", "name": "Item" }] },
          "effect": { "determinism": "network", "host": "readsHost" },
          "authority": ["catalogue.read"],
          "serves": [1]
        },
        {
          "id": "snapshot",
          "shape": "job",
          "arguments": [],
          "result": { "$type": "record", "name": "Page", "args": [{ "$type": "record", "name": "Item" }] },
          "effect": { "determinism": "clock", "host": "readsHost" },
          "authority": ["catalogue.read"],
          "serves": [1]
        }
      ]
    }
  ],
  "enums": [],
  "records": [
    {
      "name": "Item",
      "fields": [
        { "name": "id", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
      ]
    },
    {
      "name": "Page",
      "params": ["T"],
      "fields": [
        { "name": "items", "type": { "$type": "list", "of": { "$type": "var", "name": "T" } }, "optionality": { "$type": "required" } },
        { "name": "next", "type": { "$type": "union", "name": "Option", "args": [{ "$type": "str" }] }, "optionality": { "$type": "required" } },
        { "name": "featured", "type": { "$type": "union", "name": "Option", "args": [{ "$type": "var", "name": "T" }] }, "optionality": { "$type": "required" } }
      ]
    }
  ],
  "unions": [
    {
      "name": "Option",
      "params": ["T"],
      "cases": [
        { "tag": "Some", "fields": [{ "name": "value", "type": { "$type": "var", "name": "T" }, "optionality": { "$type": "required" } }] },
        { "tag": "None", "fields": [] }
      ]
    },
    {
      "name": "Outcome",
      "params": ["T", "E"],
      "cases": [
        { "tag": "Good", "fields": [{ "name": "value", "type": { "$type": "var", "name": "T" }, "optionality": { "$type": "required" } }] },
        { "tag": "Bad", "fields": [{ "name": "err", "type": { "$type": "var", "name": "E" }, "optionality": { "$type": "required" } }] }
      ]
    }
  ],
  "kinds": [],
  "nodeFields": [],
  "defaults": [],
  "harden": {
    "gatedKind": "",
    "placeholderField": "",
    "placeholderKind": "",
    "textLiteralCase": "",
    "textLiteralField": "",
    "transparentUnions": [],
    "valueLiteralCase": "",
    "valueLiteralField": ""
  }
}"""

        match Generate.run "Probe.Generics" contractText with
        | Error refusal -> expect $"refused: {Refusal.describe refusal}" false
        | Ok written ->
            let byName = written |> List.map (fun f -> f.Name, f.Text) |> Map.ofList

            expect
                "Contract.fs binds Types.Page<Types.Item>"
                (byName.["Contract.fs"].Contains "MethodBinding<Types.CataloguePageArguments, Types.Page<Types.Item>>")

            expect
                "Effects.fs binds Types.Page<Types.Item> and Types.Option<Types.Item>"
                (byName.["Effects.fs"].Contains "Result<Types.Page<Types.Item>, CallError>"
                 && byName.["Effects.fs"].Contains "StreamEvent<Types.Option<Types.Item>>")

            expect
                "codec.d.ts emits generic Page<T> and Option<T>"
                (byName.["codec.d.ts"].Contains "export type Page<T> ="
                 && byName.["codec.d.ts"].Contains "export type Option<T> =")

            let directory = scratch ()

            try
                Directory.CreateDirectory directory |> ignore

                for file in written do
                    File.WriteAllText(Path.Combine(directory, file.Name), file.Text, utf8)

                let harness =
                    """module Probe.Generics.Harness

open Fuaran.RPC
open Probe.Generics

[<EntryPoint>]
let main _ =
    let item: Types.Item = { Id = "i-1" }
    let pageVal: Types.Page<Types.Item> = {
        Items = [ item ]
        Next = Types.Option.None
        Featured = Types.Option.Some item
    }
    let args: Types.CataloguePageArguments = {
        Cursor = Types.Option.Some "c-0"
        Filter = Types.Outcome.Good 5
    }
    let server: Catalogue.Server<string> = {
        page = fun _ _ -> async { return Ok pageVal }
        watch = fun _ _ deliver -> async {
            let! _ = deliver (Types.Option.Some item)
            return Ok()
        }
        snapshot = fun _ () _ -> async { return Ok pageVal }
    }
    let call = Catalogue.Calls.page args
    let body =
        match call.Body with
        | Ok b -> b
        | Error e -> failwithf "call.Body: %A" e
    let entry = Catalogue.entries server |> List.head
    let reply =
        match entry.Read body with
        | Error e -> failwithf "entry.Read: %A" e
        | Ok r ->
            match Async.RunSynchronously(r.Run "u") with
            | Ok ans -> ans
            | Error e -> failwithf "r.Run: %A" e
    let decoded =
        match call.Read reply with
        | Ok v -> v
        | Error e -> failwithf "call.Read: %A" e
    if decoded <> pageVal then failwithf "JSON mismatch: %A" decoded
    let binArgs =
        match Catalogue.Binary.page.EncodeArguments args with
        | Ok b -> b
        | Error e -> failwithf "EncodeArguments: %A" e
    let backArgs =
        match Catalogue.Binary.page.DecodeArguments binArgs with
        | Ok(_, a) -> a
        | Error e -> failwithf "DecodeArguments: %A" e
    if backArgs <> args then failwithf "CBOR args mismatch: %A" backArgs
    let binRes =
        match Catalogue.Binary.page.EncodeResult pageVal with
        | Ok(Some b) -> b
        | other -> failwithf "EncodeResult: %A" other
    let backRes =
        match Catalogue.Binary.page.DecodeResult(Some binRes) with
        | Ok r -> r
        | Error e -> failwithf "DecodeResult: %A" e
    if backRes <> pageVal then failwithf "CBOR result mismatch: %A" backRes
    let _effectCall = CatalogueCall.Page args
    let _effectReply = CatalogueReply.Page(Ok pageVal)
    0
"""

                File.WriteAllText(Path.Combine(directory, "Harness.fs"), harness, utf8)

                let rpcProject = Path.Combine(root.Value, "src", "Fuaran.RPC", "Fuaran.RPC.fsproj")

                let mvuProject =
                    Path.Combine(root.Value, "src", "Fuaran.RPC.MVU", "Fuaran.RPC.MVU.fsproj")

                let fsproj =
                    $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Types.fs" />
    <Compile Include="Codec.fs" />
    <Compile Include="Contract.fs" />
    <Compile Include="Effects.fs" />
    <Compile Include="Harness.fs" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="{rpcProject}" />
    <ProjectReference Include="{mvuProject}" />
  </ItemGroup>
</Project>
"""

                let projectPath = Path.Combine(directory, "ProbeGenerics.fsproj")
                File.WriteAllText(projectPath, fsproj, utf8)

                let psi =
                    Diagnostics.ProcessStartInfo(
                        "dotnet",
                        $"run --project \"{projectPath}\" --nologo",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        WorkingDirectory = directory
                    )

                match Diagnostics.Process.Start psi with
                | null -> expect "could not start dotnet run" false
                | proc ->
                    use proc = proc
                    let stdout = proc.StandardOutput.ReadToEnd()
                    let stderr = proc.StandardError.ReadToEnd()
                    proc.WaitForExit()

                    expect
                        $"generated generic F# harness failed (exit {proc.ExitCode}):\n{stdout}\n{stderr}"
                        (proc.ExitCode = 0)
            finally
                if Directory.Exists directory then
                    Directory.Delete(directory, true)
]
