// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The server core over the generated entries of the sample contract: what registration refuses, the named refusal of
/// a route it does not hold, the checks of section 5.6 in their order, and how a call that ran is answered.
/// Host-neutral: the Node runner compiles it too.
module Fuaran.RPC.Conformance.Tests.ServerTests

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Conformance.Tests.Stock
open Sample.Stock

let private field (name: string) (reply: ServerReply) : string list =
    reply.Headers
    |> List.filter (fun (n, _) -> System.String.Equals(n, name, System.StringComparison.OrdinalIgnoreCase))
    |> List.map snd

/// A request to `route` that passes every check: POST, JSON, schema version 2, the body given.
let private request (route: string) (body: string) : ServerRequest = {
    Method = "POST"
    Route = route
    Headers = [ "Content-Type", "application/json"; Negotiation.Header, "2" ]
    Body = Hash.utf8Bytes body
}

let private serveAs (principal: Principal) (r: ServerRequest) : ServerReply =
    now (Server.serve host table principal r)

let private serve (r: ServerRequest) : ServerReply = serveAs clerk r

/// The envelope a reply carries, or why it carries none.
let private envelope (reply: ServerReply) : Result<CallError, string> =
    match reply.Body with
    | Some body -> Envelope.read body |> Result.mapError (sprintf "%A")
    | None -> Error "the reply has no body"

let private withHeader (name: string) (value: string) (r: ServerRequest) : ServerRequest = {
    r with
        Headers = (r.Headers |> List.filter (fun (n, _) -> n <> name)) @ [ name, value ]
}

let private without (name: string) (r: ServerRequest) : ServerRequest = {
    r with
        Headers = r.Headers |> List.filter (fun (n, _) -> n <> name)
}

let private noAuthority (d: MethodDescriptor) : MethodDescriptor = {
    d with
        Method = { d.Method with Authority = [] }
}

let cases: Case list = [
    case "registration refuses a method that declares no authority, and registers nothing"
    <| fun expect ->
        let entries =
            Inventory.entries implementation
            |> List.map (fun e ->
                if MethodDescriptor.name e.Method = "Inventory.get" then
                    { e with Method = noAuthority e.Method }
                else
                    e)

        match Server.register entries with
        | Error faults -> equal expect "the faults" [ RegistrationFault.NoAuthority "Inventory.get" ] faults
        | Ok _ -> expect "a method with no authority was registered" false

    case "registration refuses a stream, a job and a second entry for one route"
    <| fun expect ->
        let shaped (binding: MethodBinding<'A, 'R>) : DispatchEntry<string> = {
            Method = binding.Method
            Read = fun _ -> Error(CallError.Cancelled)
        }

        let get =
            Inventory.entries implementation
            |> List.find (fun e -> MethodDescriptor.name e.Method = "Inventory.get")

        match Server.register [ get; shaped Inventory.Methods.watch; shaped Inventory.Methods.export; get ] with
        | Error faults ->
            equal
                expect
                "the faults, in order"
                [
                    RegistrationFault.NotACall "Inventory.watch"
                    RegistrationFault.NotACall "Inventory.export"
                    RegistrationFault.Duplicate "Inventory.get"
                ]
                faults
        | Ok _ -> expect "the table admitted them" false

    case "a route the table does not hold is a named refusal, never a fallthrough"
    <| fun expect ->
        for route in
            [
                "Inventory/remove"
                "inventory/get"
                "Inventory/get/"
                "Inventory/watch"
                ""
                "Other/get"
            ] do
            let reply = serve (request route """{"sku":"A-1"}""")
            equal expect $"'{route}': the status" 404 reply.Status

            match envelope reply with
            | Ok(CallError.Refused(RefusalReason.UnknownMethod, message)) ->
                expect $"'{route}': the refusal does not name the route: {message}" (message.Contains route)
            | other -> expect (sprintf "'%s': answered %A" route other) false

        expect "the table holds an entry it was not given" (Option.isNone (Server.tryEntry table "Inventory/remove"))

    case "the checks run in the order of section 5.6, and the first that fails is the answer"
    <| fun expect ->
        // A request with a fault at every check from 2 to 7, mended one check at a time.
        let worst: ServerRequest = {
            Method = "GET"
            Route = "Inventory/get"
            Headers = [ "Content-Type", "text/plain"; "Accept", "text/html"; Negotiation.Header, "9" ]
            Body = Hash.utf8Bytes ("""{"sku":""" + String.replicate 5000 " " + "1}")
        }

        let statusOf r = (serve r).Status
        equal expect "check 2: the HTTP method" 405 (statusOf worst)
        equal expect "check 2 names what is allowed" [ "POST" ] (field "Allow" (serve worst))
        let r = { worst with Method = "POST" }
        equal expect "check 3: the Content-Type" 415 (statusOf r)
        let r = withHeader "Content-Type" "application/json" r
        equal expect "check 4: the Accept" 406 (statusOf r)
        let r = withHeader "Accept" "application/json" r

        equal
            expect
            "check 5: the schema version"
            (Ok(CallError.VersionUnsupported(Some 9, [ 1; 2 ])))
            (envelope (serve r))

        let r = withHeader Negotiation.Header "1" r

        match envelope (serve r) with
        | Ok(CallError.Decode(DecodeSubject.Arguments, [ refusal ])) ->
            equal expect "check 6: the size" (DecodeCode.LimitExceeded, []) (refusal.Code, refusal.Path)
            equal expect "check 6's status" 413 (statusOf r)
        | other -> expect (sprintf "check 6 answered %A" other) false

        let r = {
            r with
                Body = Hash.utf8Bytes """{"sku":1}"""
        }

        match envelope (serve r) with
        | Ok(CallError.Decode(DecodeSubject.Arguments, [ refusal ])) ->
            equal
                expect
                "check 7: the arguments"
                (DecodeCode.WrongKind, [ PathSegment.Key "sku" ])
                (refusal.Code, refusal.Path)
        | other -> expect (sprintf "check 7 answered %A" other) false

        let r = {
            r with
                Body = Hash.utf8Bytes """{"sku":"A-1"}"""
        }

        equal expect "check 8: the host's admission" 403 (serveAs { clerk with Holds = [] } r).Status
        equal expect "every check passed" 200 (statusOf r)

    case "a request of another media type is not of this binding"
    <| fun expect ->
        let get = request "Inventory/get" """{"sku":"A-1"}"""

        for contentType, status in
            [
                "application/json", 200
                "application/json; charset=utf-8", 200
                "Application/JSON;charset=UTF-8", 200
                "application/json; charset=\"utf-8\"", 200
                "application/json; charset=latin1", 415
                "application/json; profile=x", 415
                "text/plain", 415
            ] do
            equal
                expect
                $"Content-Type: {contentType}"
                status
                (serve (withHeader "Content-Type" contentType get)).Status

        equal expect "no Content-Type" 415 (serve (without "Content-Type" get)).Status

        for accept, status in
            [
                "application/json", 200
                "*/*", 200
                "application/*", 200
                "text/html, application/json;q=0.5", 200
                "text/html", 406
                "application/json;q=0", 406
                "application/json; q=0.000", 406
            ] do
            equal expect $"Accept: {accept}" status (serve (withHeader "Accept" accept get)).Status

        match envelope (serve (withHeader "Content-Type" "text/plain" get)) with
        | Ok(CallError.Rejected(Category.User, _)) -> ()
        | other -> expect (sprintf "a request of another media type was answered %A" other) false

    case "a request that states no version it can be read under is answered with what the method serves"
    <| fun expect ->
        let get = request "Inventory/get" """{"sku":"A-1"}"""

        equal
            expect
            "no field"
            (Ok(CallError.VersionUnsupported(None, [ 1; 2 ])))
            (envelope (serve (without Negotiation.Header get)))

        equal
            expect
            "two fields"
            (Ok(CallError.VersionUnsupported(None, [ 1; 2 ])))
            (envelope (
                serve {
                    get with
                        Headers = get.Headers @ [ Negotiation.Header, "1" ]
                }
            ))

        equal expect "the version the field states" (Some 2) (Server.statedVersion get.Headers)

        equal
            expect
            "a version reserve does not serve"
            (Ok(CallError.VersionUnsupported(Some 1, [ 2 ])))
            (envelope (serve (withHeader Negotiation.Header "1" (request "Inventory/reserve" "{}"))))

    case "bytes that are not UTF-8 are refused as InvalidJson at the empty path"
    <| fun expect ->
        for bytes in
            [
                [| 0xC3uy; 0x28uy |] // a lead byte with no continuation
                [| 0xC0uy; 0xAFuy |] // an overlong solidus
                [| 0xEDuy; 0xA0uy; 0x80uy |] // an encoded surrogate
                [| 0xF4uy; 0x90uy; 0x80uy; 0x80uy |] // past U+10FFFF
                [| 0x7Buy; 0xE2uy; 0x82uy |] // cut short
            ] do
            let reply =
                serve {
                    request "Inventory/get" "" with
                        Body = bytes
                }

            match envelope reply with
            | Ok(CallError.Decode(DecodeSubject.Arguments, [ refusal ])) ->
                equal expect (sprintf "%A" bytes) (DecodeCode.InvalidJson, []) (refusal.Code, refusal.Path)
            | other -> expect (sprintf "%A was answered %A" bytes other) false

        // A string outside the Basic Multilingual Plane is UTF-8, and reads: the method runs, and holds no such line.
        equal
            expect
            "a four-byte character"
            (Ok(CallError.Rejected(Category.NotFound, "no such stock line")))
            (envelope (serve (request "Inventory/get" "{\"sku\":\"\U0001F600\"}")))

    case "the host's admission is handed the method, the version and the arguments, and its refusal is the answer"
    <| fun expect ->
        let seen = ref None

        let watching: ServerHost<Principal, string> = {
            host with
                Admit =
                    fun principal admission ->
                        seen.Value <-
                            Some(
                                principal.Name,
                                MethodDescriptor.name admission.Method,
                                admission.Version,
                                admission.Arguments
                            )

                        admit principal admission
        }

        let reply =
            now (Server.serve watching table reader (request "Inventory/reserve" """{"quantity":2,"sku":"A-1"}"""))

        equal
            expect
            "what the admission saw"
            (Some("reader", "Inventory.reserve", 2, [ "sku", VStr "A-1"; "quantity", VInt 2 ]))
            seen.Value

        equal expect "the status" 403 reply.Status
        equal expect "the envelope" (Ok(CallError.Rejected(Category.Auth, "reader lacks stock.write"))) (envelope reply)

    case "a call that ran is answered as section 5.4 says, and an error as section 6.8 says"
    <| fun expect ->
        let get = serve (request "Inventory/get" """{"sku":"A-1"}""")
        equal expect "get: status" 200 get.Status
        equal expect "get: body" (Some lineText) get.Body
        equal expect "get: Content-Type" [ "application/json" ] (field "Content-Type" get)
        equal expect "get: Cache-Control" [ "no-store" ] (field "Cache-Control" get)

        let put = serve (request "Inventory/put" ("""{"line":""" + lineText + "}"))

        equal expect "put: status" 204 put.Status
        equal expect "put: no body" None put.Body
        equal expect "put: no Content-Type" [] (field "Content-Type" put)
        equal expect "put: Cache-Control" [ "no-store" ] (field "Cache-Control" put)

        let declined = serve (request "Inventory/reserve" """{"quantity":9,"sku":"A-1"}""")
        equal expect "declined: status" 422 declined.Status
        equal expect "declined: envelope" (Ok(CallError.Declined "only 3 on hand")) (envelope declined)
        equal expect "declined: Cache-Control" [ "no-store" ] (field "Cache-Control" declined)

        let limited =
            Server.errorReply (CallError.Rejected(Category.RateLimit 30, "thirty a minute"))

        equal expect "a rate limit: status" 429 limited.Status
        equal expect "a rate limit: Retry-After" [ "30" ] (field "Retry-After" limited)

    case "what the host's code raises, and a decode of a reply it relied on, are the host's failure"
    <| fun expect ->
        let raising: Inventory.Server<string> = {
            implementation with
                count = fun _ () -> async { return failwith "the store's password is hunter2" }
                find =
                    fun _ _ -> async {
                        return
                            Error(
                                CallError.Decode(DecodeSubject.Reply, [ DecodeError.make DecodeCode.InvalidJson "" "" ])
                            )
                    }
        }

        let raisingTable =
            match Server.register (Inventory.entries raising) with
            | Ok t -> t
            | Error faults -> failwith (sprintf "%A" faults)

        let count =
            now (Server.serve host raisingTable clerk (request "Inventory/count" "{}"))

        equal expect "raised: status" 500 count.Status

        match envelope count with
        | Ok(CallError.Rejected(Category.System, message)) ->
            expect "the raised text reached the caller" (not (message.Contains "hunter2"))
        | other -> expect (sprintf "raised: answered %A" other) false

        let find =
            now (Server.serve host raisingTable clerk (request "Inventory/find" """{"filter":{"$type":"All"}}"""))

        match envelope find with
        | Ok(CallError.Rejected(Category.System, _)) -> ()
        | other -> expect (sprintf "a decode of a reply was sent as %A" other) false

        let unwritable = Server.errorReply (CallError.Declined(string (char 0xD800)))

        equal
            expect
            "an envelope with no canonical text"
            (Ok(CallError.Rejected(Category.System, "")))
            (envelope unwritable)
]
