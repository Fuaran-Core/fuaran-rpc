// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The client and the server core against each other, in process: the generated calls of the sample contract sent by
/// `Client.send` through a transport that hands each request to `Server.serve` over the generated entries; and every
/// request vector the client writes, read back by the server. Then the harness's own guards: a subject that lacks a
/// direction its role needs fails the count, and so does an absent corpus. Host-neutral: the Node runner compiles it
/// too.
module Fuaran.RPC.Conformance.Tests.EndToEndTests

open Fuaran.Core
open Fuaran.RPC
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Tests.Corpus
open Fuaran.RPC.Conformance.Tests.Stock
open Fuaran.Transport
open Sample.Stock

[<Literal>]
let private Base = "https://stock.test/rpc"

/// A transport that serves each request in process, as `principal`: what a host's HTTP adapter would do, with no
/// network between.
let private inProcess (principal: Principal) : IHttpTransport =
    HttpTransport.ofSend (fun request -> async {
        let route =
            if request.Url.StartsWith(Base + "/") then
                request.Url.Substring(Base.Length + 1)
            else
                request.Url

        let! reply =
            Server.serve host table principal {
                Method = request.Method
                Route = route
                Headers = request.Headers
                Body = Hash.utf8Bytes (defaultArg request.Body "")
            }

        return {
            StatusCode = reply.Status
            Headers = reply.Headers
            Body = defaultArg reply.Body ""
        }
    })

let private call (principal: Principal) (c: Call<'R>) : Result<'R, CallError> =
    now (Client.send (Client.create Base (inProcess principal)) c)

/// The client's writer of a request, with the server core reading back every request it writes: what the client
/// sent must read, at the server, to the arguments it was given.
let private paired: Subject =
    let write = Option.get Subjects.client.WriteRequest
    let readBack = Option.get Subjects.server.ReadRequest

    {
        Subjects.client with
            WriteRequest =
                Some(fun d schema arguments ->
                    write d schema arguments
                    |> Result.bind (fun sent ->
                        match readBack d sent.Route sent.Headers (Hash.utf8Bytes sent.Body) with
                        | Error refusal ->
                            Error $"the server refused what the client sent: {DecodeError.render refusal}"
                        | Ok back ->
                            if Request.write d back = Request.write d arguments then
                                Ok sent
                            else
                                Error(sprintf "the server read %A from what the client sent" back)))
    }

/// The failures of the count case of a role run through a subject.
let private countFailures (host: Host) (role: string) (subject: Subject) : string list =
    casesFor host [ role, subject ]
    |> List.filter (fun c -> c.Name.EndsWith "every vector the manifest lists for the core profile ran")
    |> List.collect (fun c -> c.Run())

let cases (host: Host) : Case list = [
    case "every generated call of shape call, sent by the client and served by the server core"
    <| fun expect ->
        equal expect "count" (Ok 7) (call clerk (Inventory.Calls.count ()))

        equal
            expect
            "find"
            (Ok [ line ])
            (call
                clerk
                (Inventory.Calls.find (
                    {
                        Filter = Types.Filter.All
                        Limit = 25
                        After = None
                    }
                    : Types.InventoryFindArguments
                )))

        equal expect "get" (Ok line) (call clerk (Inventory.Calls.get ({ Sku = "A-1" }: Types.InventoryGetArguments)))

        equal
            expect
            "get, a line the warehouse does not hold"
            (Error(CallError.Rejected(Category.NotFound, "no such stock line")))
            (call clerk (Inventory.Calls.get ({ Sku = "B-9" }: Types.InventoryGetArguments)))

        equal
            expect
            "put"
            (Ok())
            (call clerk (Inventory.Calls.put ({ Line = line; Note = Some "recount" }: Types.InventoryPutArguments)))

        equal
            expect
            "reserve"
            (Ok {
                Types.Reservation.Reference = "R-1 for clerk"
                Types.Reservation.Sku = "A-1"
                Types.Reservation.Quantity = 2
                Types.Reservation.HeldUntil = heldUntil
            })
            (call clerk (Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 2 }: Types.InventoryReserveArguments)))

        equal
            expect
            "reserve, more than the warehouse holds"
            (Error(CallError.Declined "only 3 on hand"))
            (call clerk (Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 9 }: Types.InventoryReserveArguments)))

        equal
            expect
            "reserve, by a principal who may only read"
            (Error(CallError.Rejected(Category.Auth, "reader lacks stock.write")))
            (call reader (Inventory.Calls.reserve ({ Sku = "A-1"; Quantity = 2 }: Types.InventoryReserveArguments)))

    case "a method the server does not hold is refused by name, and the client reads the refusal"
    <| fun expect ->
        let watch: Call<Types.StockLine> =
            Call.ofBinding Inventory.Methods.watch ({ Filter = Types.Filter.All }: Types.InventoryWatchArguments)

        match call clerk watch with
        | Error(CallError.Refused(RefusalReason.UnknownMethod, message)) ->
            expect $"the refusal does not name the route: {message}" (message.Contains "Inventory/watch")
        | other -> expect (sprintf "answered %A" other) false

    case "every request vector the client writes, the server core reads back to the same arguments"
    <| fun expect ->
        match load host with
        | Error why -> expect why false
        | Ok c ->
            let written =
                forRole c "caller"
                |> List.filter (fun v -> v.Family = "request" && v.Kind = "round-trip")

            expect "the manifest lists no request the caller writes" (not written.IsEmpty)

            for v in written do
                let r = run paired c v
                expect $"{v.Id}: did not run" r.Ran

                for f in r.Failures do
                    expect $"{v.Id}: {f}" false

    case "a subject that lacks a direction its role needs fails the count"
    <| fun expect ->
        let failures =
            countFailures host "caller" {
                Subjects.client with
                    ReadReply = None
            }

        expect "a caller that reads no reply passed the count" (not failures.IsEmpty)

        expect
            (sprintf "the failure does not say how many ran: %A" failures)
            (failures |> List.exists (fun f -> f.Contains "the manifest lists"))

        let failures =
            countFailures host "server" {
                Subjects.server with
                    WriteError = None
            }

        expect "a server that writes no envelope passed the count" (not failures.IsEmpty)
        equal expect "the whole subjects pass" [] (countFailures host "caller" Subjects.client)

    case "with no corpus, the client's and the server's suites fail rather than skip"
    <| fun expect ->
        for role, subject in [ "caller", Subjects.client; "server", Subjects.server ] do
            let none =
                casesFor
                    {
                        host with
                            Specification = Error(absent "a test removed it")
                    }
                    [ role, subject ]

            equal expect $"{role}: cases" 1 none.Length

            for c in none do
                expect $"{role}: the absent corpus passed" (not (c.Run()).IsEmpty)
]
