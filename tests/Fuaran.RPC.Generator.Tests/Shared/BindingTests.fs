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

/// The answer of work that finishes without waiting, which is all a handler here does.
let private now (work: Async<'T>) : 'T =
    let answer = ref None

    Async.StartImmediate(
        async {
            let! value = work
            answer.Value <- Some value
        }
    )

    match answer.Value with
    | Some value -> value
    | None -> failwith "the work did not finish at once"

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

    case "a stream and a job are bound and registered, and have no dispatch entry"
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
]
