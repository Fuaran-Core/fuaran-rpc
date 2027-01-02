// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The generated F# for the sample contract (tests/goldens/inventory/), compiled into this project and used as a
/// host would use it: calls built, served in process, and read back. Host-neutral: the Node runner compiles the
/// same goldens and runs the same cases under Fable.
module Fuaran.RPC.Generator.Tests.BindingTests

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC
open Fuaran.RPC.Tests.Check
open Sample.Stock

let private line: Types.StockLine = {
    Sku = "A-1"
    OnHand = 3
    UnitPrice = "12.5"
    Status = Types.Status.Available
    Bins = Set.ofList [ "B2"; "A1" ]
    Label = None
}

let private lineText =
    """{"bins":["A1","B2"],"onHand":3,"sku":"A-1","status":"Available","unitPrice":"12.5"}"""

/// A moment past the range of a 32-bit integer, so that the int64 codec carries it on both hosts.
let private heldUntil = 1765108800000L

/// A host's implementation of the contract. Its context is the caller's name.
let private server: Inventory.Server<string> = {
    count = fun _ () -> async { return Ok 7 }
    find = fun _ _ -> async { return Ok [ line ] }
    get =
        fun _ arguments -> async {
            return
                if arguments.Sku = line.Sku then
                    Ok line
                else
                    Error(CallError.Rejected(Category.NotFound, "no such stock line"))
        }
    put = fun _ _ -> async { return Ok() }
    export =
        fun _ () report -> async {
            report 0.5
            return Ok [| 1uy; 2uy; 3uy |]
        }
    watch =
        fun _ _ deliver -> async {
            let! _ = deliver line
            return Ok()
        }
    reserve =
        fun _ arguments -> async {
            return
                if arguments.Quantity > line.OnHand then
                    // The method's own error: not a second result inside the first.
                    Error(CallError.Declined $"only {line.OnHand} on hand")
                else
                    Ok {
                        Reference = "R-1"
                        Sku = arguments.Sku
                        Quantity = arguments.Quantity
                        HeldUntil = heldUntil
                    }
        }
}

let private entryOf (entries: DispatchEntry<string> list) (d: MethodDescriptor) : DispatchEntry<string> =
    match
        entries
        |> List.tryFind (fun e -> MethodDescriptor.name e.Method = MethodDescriptor.name d)
    with
    | Some entry -> entry
    | None -> failwith $"no dispatch entry for {MethodDescriptor.name d}"

/// A call made and served in one process: the body the call writes, read and run by the method's dispatch entry,
/// and the reply read back by the call. What a transport does, without the transport.
let private serveWith (served: Inventory.Server<string>) (call: Call<'Result>) : Result<'Result, CallError> =
    match call.Body with
    | Error unsent -> Error unsent
    | Ok body ->
        match (entryOf (Inventory.entries served) call.Method).Read body with
        | Error refused -> Error refused
        | Ok read ->
            match now (read.Run "a caller") with
            | Error ended -> Error ended
            | Ok reply -> call.Read reply

let private serve (call: Call<'Result>) : Result<'Result, CallError> = serveWith server call

let private names (methods: MethodDescriptor list) : string list =
    methods |> List.map MethodDescriptor.name

let private declared = ContractDocument.methods Declaration.document

/// Bytes as lowercase hexadecimal, so that a difference prints as what it is on both hosts.
let private hex (bytes: byte[]) : string =
    bytes
    |> Array.map (fun b ->
        "0123456789abcdef".[int b >>> 4].ToString()
        + "0123456789abcdef".[int b &&& 15].ToString())
    |> String.concat ""

let cases: Case list = [
    case "the generated declaration reads to the document it names"
    <| fun expect ->
        equal expect "the identity" Declaration.Identity Declaration.document.Identity
        equal expect "the canonical text" Declaration.Text Declaration.document.Text
        expect "the document declares methods" (not declared.IsEmpty)

    case "a call's body is the arguments by name, in the text the runtime writes"
    <| fun expect ->
        let get = Inventory.Calls.get { Sku = "A-1" }
        equal expect "get" (Ok """{"sku":"A-1"}""") get.Body

        equal
            expect
            "get, against the runtime's own writer"
            (Request.write get.Method [ "sku", VStr "A-1" ]
             |> Result.mapError (fun reason -> CallError.Transport(reason, None)))
            get.Body

        equal expect "a method with no argument sends the empty object" (Ok "{}") (Inventory.Calls.count ()).Body

        equal
            expect
            "an argument at its declared default is left out, and an absent optional one is too"
            (Ok """{"filter":{"$type":"All"}}""")
            (Inventory.Calls.find {
                Filter = Types.Filter.All
                Limit = 25
                After = None
            })
                .Body

        equal
            expect
            "members in canonical order"
            (Ok """{"after":"A-1","filter":{"$type":"ByStatus","status":"Held"},"limit":50}""")
            (Inventory.Calls.find {
                Filter = Types.Filter.ByStatus Types.Status.Held
                Limit = 50
                After = Some "A-1"
            })
                .Body

    case "arguments a server would refuse are refused unsent, with the runtime's refusal"
    <| fun expect ->
        let empty = Inventory.Calls.get { Sku = "" }

        let runtime =
            match Request.ofJson empty.Method (JObj [ "sku", JStr "" ]) with
            | Error refusal -> refusal
            | Ok _ -> failwith "the runtime admits an empty stock code, so this case shows nothing"

        equal expect "a constraint" (Error(CallError.Decode(DecodeSubject.Arguments, [ runtime ]))) empty.Body

        match (Inventory.Calls.reserve { Sku = "A-1"; Quantity = 0 }).Body with
        | Error(CallError.Decode(DecodeSubject.Arguments, [ refusal ])) ->
            equal expect "where" [ PathSegment.Key "quantity" ] refusal.Path
        | other -> expect $"a quantity below its bound was not refused: {other}" false

    case "a reply is read at the declared result type, and refused as the runtime refuses it"
    <| fun expect ->
        let get = Inventory.Calls.get { Sku = "A-1" }
        equal expect "a stock line" (Ok line) (get.Read(Some lineText))

        let undeclared = lineText.Replace("{\"bins\"", "{\"colour\":\"red\",\"bins\"")

        let runtime =
            match Reply.read get.Method undeclared with
            | Error refusal -> refusal
            | Ok _ -> failwith "the runtime admits a member the type does not declare, so this case shows nothing"

        equal expect "the refusal is one the code names" DecodeCode.UndeclaredMember runtime.Code

        equal
            expect
            "a member the type does not declare"
            (Error(CallError.Decode(DecodeSubject.Reply, [ runtime ])))
            (get.Read(Some undeclared))

        match get.Read None with
        | Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])) ->
            equal expect "no body where a value is declared" (DecodeCode.InvalidJson, []) (refusal.Code, refusal.Path)
        | other -> expect $"no body was read as {other}" false

        equal expect "a bare scalar" (Ok 7) ((Inventory.Calls.count ()).Read(Some "7"))

        equal
            expect
            "a method that answers nothing succeeds with no body"
            (Ok())
            ((Inventory.Calls.put { Line = line; Note = None }).Read None)

    case "a generated binary codec writes the image of the call's text, and reads it back"
    <| fun expect ->
        equal
            expect
            "a method with no argument sends the empty map"
            (Ok "a0")
            (Inventory.Binary.count.EncodeArguments() |> Result.map hex)

        equal
            expect
            "a bare scalar"
            (Ok(Some "07"))
            (Inventory.Binary.count.EncodeResult 7 |> Result.map (Option.map hex))

        equal
            expect
            "get, one entry by name"
            (Ok "a163736b7563412d31")
            (Inventory.Binary.get.EncodeArguments { Sku = "A-1" } |> Result.map hex)

        let page: Types.InventoryFindArguments = {
            Filter = Types.Filter.ByStatus Types.Status.Held
            Limit = 50
            After = Some "A-1"
        }

        match (Inventory.Calls.find page).Body, Inventory.Binary.find.EncodeArguments page with
        | Ok text, Ok bytes ->
            equal
                expect
                "find, against the runtime's image of the call's text"
                (Request.binaryOfText Inventory.Binary.find.Method text |> Result.map hex)
                (Ok(hex bytes))

            equal
                expect
                "find, read back at the host's types"
                (Ok page)
                (Inventory.Binary.find.DecodeArguments bytes |> Result.map snd)
        | text, bytes -> expect $"find was not written: {text}, {bytes}" false

        match Inventory.Binary.get.EncodeResult line with
        | Ok(Some bytes) ->
            equal
                expect
                "a stock line, against the runtime's image of the reply's text"
                (Reply.binaryOfText Inventory.Binary.get.Method lineText |> Result.map hex)
                (Ok(hex bytes))

            equal expect "a stock line, read back" (Ok line) (Inventory.Binary.get.DecodeResult(Some bytes))
        | other -> expect $"a stock line was not written: {other}" false

        let held: Types.Reservation = {
            Reference = "R-1"
            Sku = "A-1"
            Quantity = 2
            HeldUntil = heldUntil
        }

        equal
            expect
            "an integer past 32 bits, written and read back"
            (Ok held)
            (match Inventory.Binary.reserve.EncodeResult held with
             | Ok body -> Inventory.Binary.reserve.DecodeResult body
             | Error reason -> failwith reason)

        equal
            expect
            "a method that answers nothing has no body to write"
            (Ok None)
            (Inventory.Binary.put.EncodeResult() |> Result.map (Option.map hex))

        equal expect "and none to read" (Ok()) (Inventory.Binary.put.DecodeResult None)

    case "a generated binary codec refuses what the text codec refuses, with the same refusal"
    <| fun expect ->
        let get = Inventory.Binary.get

        let missing =
            match Request.ofJson get.Method (JObj []) with
            | Error refusal -> refusal
            | Ok _ -> failwith "the runtime admits a call with no stock code, so this case shows nothing"

        equal expect "a required argument left out" (Error missing) (get.DecodeArguments [| 0xA0uy |] |> Result.map snd)

        let constrained =
            match Request.ofJson get.Method (JObj [ "sku", JStr "" ]) with
            | Error refusal -> refusal
            | Ok _ -> failwith "the runtime admits an empty stock code, so this case shows nothing"

        equal expect "a constraint, refused unsent" (Error constrained) (get.EncodeArguments { Sku = "" })

        equal
            expect
            "a constraint, refused when read"
            (Error constrained)
            (get.DecodeArguments [| 0xA1uy; 0x63uy; 0x73uy; 0x6Buy; 0x75uy; 0x60uy |]
             |> Result.map snd)

        match get.DecodeArguments [| 0xA1uy; 0x63uy; 0x73uy; 0x6Buy; 0x75uy; 0x01uy |] with
        | Error refusal ->
            equal
                expect
                "an integer where text is declared"
                (DecodeCode.WrongKind, [ PathSegment.Key "sku" ])
                (refusal.Code, refusal.Path)
        | Ok read -> expect $"an integer was read as a stock code: {read}" false

        match Inventory.Binary.count.DecodeArguments [| 0xA0uy; 0x00uy |] with
        | Error refusal ->
            equal expect "a byte after the item" (DecodeCode.InvalidJson, []) (refusal.Code, refusal.Path)
        | Ok read -> expect $"bytes after the item were read: {read}" false

        match get.DecodeResult None with
        | Error refusal ->
            equal expect "no body where a value is declared" (DecodeCode.InvalidJson, []) (refusal.Code, refusal.Path)
        | Ok read -> expect $"no body was read as {read}" false

        match Inventory.Binary.count.DecodeResult(Some [| 0x18uy; 0x07uy |]) with
        | Error refusal ->
            equal expect "a second spelling of a number" (DecodeCode.InvalidJson, []) (refusal.Code, refusal.Path)
        | Ok read -> expect $"a number in a longer head was read as {read}" false

    case "a call served in process answers what the host's function answers"
    <| fun expect ->
        equal expect "get" (Ok line) (serve (Inventory.Calls.get { Sku = "A-1" }))
        equal expect "count" (Ok 7) (serve (Inventory.Calls.count ()))
        equal expect "put" (Ok()) (serve (Inventory.Calls.put { Line = line; Note = Some "recount" }))

        equal
            expect
            "find"
            (Ok [ line ])
            (serve (
                Inventory.Calls.find {
                    Filter = Types.Filter.ByStatus Types.Status.Available
                    Limit = 10
                    After = None
                }
            ))

        equal
            expect
            "an error a category names"
            (Error(CallError.Rejected(Category.NotFound, "no such stock line")))
            (serve (Inventory.Calls.get { Sku = "Z-9" }))

    case "the method's own error is the call's error, one level deep"
    <| fun expect ->
        let reserved: Result<Types.Reservation, CallError> =
            serve (Inventory.Calls.reserve { Sku = "A-1"; Quantity = 5 })

        equal expect "declined" (Error(CallError.Declined "only 3 on hand")) reserved

        equal
            expect
            "reserved"
            (Ok(
                {
                    Reference = "R-1"
                    Sku = "A-1"
                    Quantity = 2
                    HeldUntil = heldUntil
                }
                : Types.Reservation
            ))
            (serve (Inventory.Calls.reserve { Sku = "A-1"; Quantity = 2 }))

        equal
            expect
            "an int64 travels as its decimal text"
            (Ok(Some """{"heldUntil":"1765108800000","quantity":2,"reference":"R-1","sku":"A-1"}"""))
            (match
                (entryOf (Inventory.entries server) Inventory.Methods.reserve.Method).Read
                    """{"quantity":2,"sku":"A-1"}"""
             with
             | Ok read -> now (read.Run "a caller")
             | Error refused -> Error refused)

        // What the entry hands the transport is the envelope's error itself, with no reply body beside it.
        let entry = entryOf (Inventory.entries server) Inventory.Methods.reserve.Method

        match entry.Read """{"quantity":5,"sku":"A-1"}""" with
        | Ok read ->
            equal expect "the entry's answer" (Error(CallError.Declined "only 3 on hand")) (now (read.Run "a caller"))
        | Error refused -> expect $"the entry refused arguments the method admits: {refused}" false

    case "a dispatch entry reads the arguments by name and refuses a body the method does not admit"
    <| fun expect ->
        let entry = entryOf (Inventory.entries server) Inventory.Methods.get.Method

        match entry.Read """{"sku":"A-1"}""" with
        | Ok read -> equal expect "the arguments a gate judges" [ "sku", VStr "A-1" ] read.Arguments
        | Error refused -> expect $"the entry refused arguments the method admits: {refused}" false

        let refusalOf (body: string) =
            match entry.Read body with
            | Error(CallError.Decode(DecodeSubject.Arguments, [ refusal ])) -> Some(refusal.Code, refusal.Path)
            | _ -> None

        equal
            expect
            "a value of another type"
            (Some(DecodeCode.WrongKind, [ PathSegment.Key "sku" ]))
            (refusalOf """{"sku":1}""")

        equal
            expect
            "a name the method does not declare"
            (Some(DecodeCode.UndeclaredMember, [ PathSegment.Key "colour" ]))
            (refusalOf """{"colour":"red","sku":"A-1"}""")

        equal expect "positional arguments" (Some(DecodeCode.WrongKind, [])) (refusalOf """["A-1"]""")

    case "a result the declared type does not admit is the server's fault"
    <| fun expect ->
        // A decimal that is not in its canonical spelling has no place in a reply.
        let wrong = {
            server with
                get = fun _ _ -> async { return Ok { line with UnitPrice = "12.50" } }
        }

        match serveWith wrong (Inventory.Calls.get { Sku = "A-1" }) with
        | Error(CallError.Rejected(Category.System, _)) -> ()
        | other -> expect $"an unwritable result ended as {other}" false

    case "a stream and a job are bound and registered, and apart from the entries of the core profile"
    <| fun expect ->
        let calls = declared |> List.filter (fun d -> d.Method.Shape = MethodShape.Call)
        let others = declared |> List.filter (fun d -> d.Method.Shape <> MethodShape.Call)

        expect "the sample declares a stream" (others |> List.exists (fun d -> d.Method.Shape = MethodShape.Stream))
        expect "the sample declares a job" (others |> List.exists (fun d -> d.Method.Shape = MethodShape.Job))

        equal
            expect
            "the entries are the methods of shape call"
            (names calls)
            (Inventory.entries server |> List.map _.Method |> names)

        equal
            expect
            "the registrations are every method"
            (names declared)
            (Inventory.registrations |> List.map _.Method |> names)

        equal expect "the stream is bound" "Inventory.watch" (MethodDescriptor.name Inventory.Methods.watch.Method)
        equal expect "the job is bound" "Inventory.export" (MethodDescriptor.name Inventory.Methods.export.Method)

        equal
            expect
            "the job's work, an entry run under a job store"
            [ "Inventory.export" ]
            (Inventory.jobs server |> List.map _.Method |> names)

        equal expect "the stream entries" [ "Inventory.watch" ] (Inventory.streams server |> List.map _.Method |> names)

        equal expect "a call of each, built" [ "Inventory.watch"; "Inventory.export" ] [
            MethodDescriptor.name (Inventory.Calls.watch { Filter = Types.Filter.All }).Method
            MethodDescriptor.name (Inventory.Calls.export ()).Method
        ]

    case "a generated stream entry hands over each result the host's function streams, in canonical text"
    <| fun expect ->
        let entry =
            match Inventory.streams server with
            | [ one ] -> one
            | all -> failwithf "%d stream entries" all.Length

        match
            (Inventory.Calls.watch { Filter = Types.Filter.All }).Body
            |> Result.bind entry.Read
        with
        | Error e -> expect $"the call was refused: {e}" false
        | Ok read ->
            let handed = ResizeArray<string>()

            let outcome =
                now (
                    read.Run "clerk" (fun text -> async {
                        handed.Add text
                        return true
                    })
                )

            equal expect "the outcome" (Ok()) outcome
            equal expect "what was handed over" [ lineText ] (List.ofSeq handed)

    case "a generated job entry hands the host's function its progress reporter and writes its result in canonical text"
    <| fun expect ->
        let entry =
            match Inventory.jobs server with
            | [ one ] -> one
            | all -> failwithf "%d job entries" all.Length

        let call = Inventory.Calls.export ()

        match call.Body |> Result.bind entry.Read with
        | Error e -> expect $"the call was refused: {e}" false
        | Ok read ->
            let reported = ResizeArray<float>()
            let outcome = now (read.Run "clerk" reported.Add)
            equal expect "progress reported by the job's work" [ 0.5 ] (List.ofSeq reported)
            equal expect "the result, read back by the call" (Ok [| 1uy; 2uy; 3uy |]) (outcome |> Result.bind call.Read)

    case "every registration carries the declared result, effect class and authority, and registers"
    <| fun expect ->
        for r in Inventory.registrations do
            let name = MethodDescriptor.name r.Method
            equal expect $"{name}: the capability's id" name r.Capability.Id
            equal expect $"{name}: the effect class" r.Method.Method.Effect r.Capability.Signature.Effect
            equal expect $"{name}: the authority" r.Method.Method.Authority r.Authority
            expect $"{name}: declares an authority" (not r.Authority.IsEmpty)

            match r.Method.Method.Result, r.Capability.Result with
            | None, Returns.Nothing
            | Some _, Returns.Value _ -> ()
            | declaredResult, projected -> expect $"{name}: declares {declaredResult} and registers {projected}" false

        equal
            expect
            "put declares both authorities"
            [ "stock.read"; "stock.write" ]
            (Inventory.registrations
             |> List.find (fun r -> MethodDescriptor.name r.Method = "Inventory.put"))
                .Authority

        match MethodRegistration.register Inventory.registrations CapabilityRegistry.empty<string> with
        | Ok registry ->
            equal
                expect
                "what the registry holds"
                (names declared |> List.sort)
                (CapabilityRegistry.enumerate registry |> List.map _.Id |> List.sort)

            match MethodRegistration.register Inventory.registrations registry with
            | Error _ -> ()
            | Ok _ -> expect "a second registration under the same names was admitted" false
        | Error refused -> expect $"the registry refused a registration: {refused}" false

    case "MethodBinding, BinaryCodec, Call, and DispatchEntry round-trip closed generic Option<T> and Page<T>"
    <| fun expect ->
        let genericDocText =
            """{"version":1,"kinds":[],"nodeFields":[],"defaults":[],"enums":[],"records":[{"name":"Page","params":["T"],"fields":[{"name":"items","type":{"$type":"list","of":{"$type":"var","name":"T"}},"optionality":{"$type":"required"}},{"name":"next","type":{"$type":"union","name":"Option","args":[{"$type":"str"}]},"optionality":{"$type":"required"}}]}],"unions":[{"name":"Option","params":["T"],"cases":[{"tag":"Some","fields":[{"name":"value","type":{"$type":"var","name":"T"},"optionality":{"$type":"required"}}]},{"tag":"None","fields":[]}]}],"harden":{"gatedKind":"","placeholderField":"","placeholderKind":"","textLiteralCase":"","textLiteralField":"","transparentUnions":[],"valueLiteralCase":"","valueLiteralField":""},"contracts":[{"name":"Generic","methods":[{"id":"page","arguments":[{"name":"cursor","type":{"$type":"union","name":"Option","args":[{"$type":"str"}]},"optionality":{"$type":"required"}}],"result":{"$type":"record","name":"Page","args":[{"$type":"str"}]},"effect":{"host":"readsHost","determinism":"deterministic"},"authority":["generic.read"],"serves":[1]}]}]}"""

        match ContractDocument.read genericDocText with
        | Error fault -> expect $"generic contract failed to read: {fault}" false
        | Ok doc ->
            let methodDesc = (ContractDocument.tryMethod doc "Generic" "page").Value

            let encOpt (opt: string option) : JVal =
                match opt with
                | Some v -> JObj [ "$type", JStr "Some"; "value", JStr v ]
                | None -> JObj [ "$type", JStr "None" ]

            let decOpt (j: JVal) : Result<string option, DecodeError> =
                match j with
                | JObj fields ->
                    match List.tryFind (fun (k, _) -> k = "$type") fields with
                    | Some(_, JStr "Some") ->
                        match List.tryFind (fun (k, _) -> k = "value") fields with
                        | Some(_, JStr v) -> Ok(Some v)
                        | _ -> Error(DecodeError.make DecodeCode.MissingField "value" "missing")
                    | Some(_, JStr "None") -> Ok None
                    | _ -> Error(DecodeError.make DecodeCode.UnknownTag "Some or None" "other")
                | _ -> Error(DecodeError.make DecodeCode.WrongKind "an object" "other")

            let binding: MethodBinding<string option, string list * string option> = {
                Method = methodDesc
                EncodeArguments = fun cursor -> JObj [ "cursor", encOpt cursor ]
                DecodeArguments =
                    function
                    | JObj fields ->
                        match List.tryFind (fun (k, _) -> k = "cursor") fields with
                        | Some(_, c) -> decOpt c
                        | None -> Error(DecodeError.make DecodeCode.MissingField "cursor" "missing")
                    | _ -> Error(DecodeError.make DecodeCode.WrongKind "an object" "other")
                Result =
                    ResultBinding.Value(
                        (fun (items, next) -> JObj [ "items", JArr(List.map JStr items); "next", encOpt next ]),
                        function
                        | JObj fields ->
                            match
                                List.tryFind (fun (k, _) -> k = "items") fields,
                                List.tryFind (fun (k, _) -> k = "next") fields
                            with
                            | Some(_, JArr xs), Some(_, n) ->
                                let strs =
                                    xs
                                    |> List.choose (function
                                        | JStr s -> Some s
                                        | _ -> None)

                                decOpt n |> Result.map (fun next -> strs, next)
                            | _ -> Error(DecodeError.make DecodeCode.MissingField "items/next" "missing")
                        | _ -> Error(DecodeError.make DecodeCode.WrongKind "an object" "other")
                    )
            }

            let entry =
                DispatchEntry.ofBinding binding (fun _ cursor -> async { return Ok([ "a"; "b" ], cursor) })

            let call = Call.ofBinding binding (Some "c-1")

            match call.Body |> Result.bind entry.Read with
            | Error e -> expect $"JSON entry read failed: {e}" false
            | Ok read ->
                equal
                    expect
                    "JSON round-trip over generic Option<str> and Page<str>"
                    (Ok([ "a"; "b" ], Some "c-1"))
                    (now (read.Run "caller") |> Result.bind call.Read)

            let bin = BinaryCodec.ofBinding binding

            match bin.EncodeArguments(Some "c-1") with
            | Error why -> expect $"CBOR EncodeArguments failed: {why}" false
            | Ok bytes ->
                equal expect "CBOR DecodeArguments" (Ok(Some "c-1")) (bin.DecodeArguments bytes |> Result.map snd)

            match bin.EncodeResult([ "a"; "b" ], None) with
            | Error why -> expect $"CBOR EncodeResult failed: {why}" false
            | Ok bytesOpt -> equal expect "CBOR DecodeResult" (Ok([ "a"; "b" ], None)) (bin.DecodeResult bytesOpt)
]
