// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The client and the server packages as they ship, read from the nupkg files the gate's pack stage writes. .NET only:
/// it reads files.
module Fuaran.RPC.Conformance.Tests.PackageTests

open Fuaran.RPC.Tests
open Fuaran.RPC.Tests.Check

/// What each package depends on (DECISIONS.md D14): the server core nothing beyond the contract runtime, the client
/// the transport besides.
let private expected = [
    "Fuaran.RPC.Server", set [ "FSharp.Core"; "Fuaran.RPC" ]
    "Fuaran.RPC.Client", set [ "FSharp.Core"; "Fuaran.RPC"; "Fuaran.Transport" ]
]

let cases: Case list = [
    for id, dependencies in expected do
        let named = String.concat ", " dependencies

        case $"{id} depends on {named} and on nothing else"
        <| fun expect ->
            let nuspec = Packed.document (Packed.nupkg id) $"{id}.nuspec"
            equal expect "dependencies" dependencies (Packed.dependencyIds nuspec)

            let runtime =
                Packed.elements "dependency" nuspec
                |> List.filter (fun d -> Packed.attribute "id" d = "Fuaran.RPC")
                |> List.map (Packed.attribute "version")

            equal expect "the version of Fuaran.RPC it depends on" [ Packed.version () ] runtime

        case $"{id} ships its sources and project file under fable/"
        <| fun expect ->
            let compiled, missing = Packed.fableSources id
            expect "the project compiles sources" (not compiled.IsEmpty)
            equal expect "the entries missing from the package" [] missing

    case
        "Fuaran.RPC.Server packs Jobs.fs and Server.fs under fable/ and exports BinaryServerAnswer, Server.serveAll, ServerHost.SameOwner and JobMemory.storeWithLimits"
    <| fun expect ->
        let compiled, missing = Packed.fableSources "Fuaran.RPC.Server"
        equal expect "Fuaran.RPC.Server packed fable sources" [ "Jobs.fs"; "Server.fs" ] compiled
        equal expect "Fuaran.RPC.Server missing fable entries" [] missing

        let serverAsm = typeof<Fuaran.RPC.BinaryServerAnswer>.Assembly
        expect "BinaryServerAnswer is public" typeof<Fuaran.RPC.BinaryServerAnswer>.IsPublic

        expect
            "StreamingReply.BodyWithServerAbandon exists"
            (typeof<Fuaran.RPC.StreamingReply>.GetProperty("BodyWithServerAbandon") <> null)

        expect
            "ServerHost.SameOwner exists"
            (typeof<Fuaran.RPC.ServerHost<string, string>>.GetProperty("SameOwner") <> null)

        expect
            "ServerHost.ServerAbandon exists"
            (typeof<Fuaran.RPC.ServerHost<string, string>>.GetProperty("ServerAbandon")
             <> null)

        match serverAsm.GetType("Fuaran.RPC.Server") with
        | null -> expect "Fuaran.RPC.Server module exists" false
        | m -> expect "Server.serveAll is public" (m.GetMethod("serveAll") <> null)

        match serverAsm.GetType("Fuaran.RPC.JobMemory") with
        | null -> expect "Fuaran.RPC.JobMemory module exists" false
        | m ->
            expect "JobMemory.storeWithLimits is public" (m.GetMethod("storeWithLimits") <> null)
            expect "JobMemory.storeWithMaxActive is public" (m.GetMethod("storeWithMaxActive") <> null)

    case
        "Fuaran.RPC.Client packs Client.fs under fable/ and exports Client.HeaderProvider, Client.withHeaderProvider, Client.withDynamicHeaders, Client.withMaxFrameBytes, Client.withTraceparent, and Client.readStreamWithMaxBytes"
    <| fun expect ->
        let compiled, missing = Packed.fableSources "Fuaran.RPC.Client"
        equal expect "Fuaran.RPC.Client packed fable sources" [ "Client.fs" ] compiled
        equal expect "Fuaran.RPC.Client missing fable entries" [] missing

        let clientType = typeof<Fuaran.RPC.Client>
        expect "Client type is public" clientType.IsPublic
        expect "Client.HeaderProvider exists" (clientType.GetProperty("HeaderProvider") <> null)
        expect "Client.MaxFrameBytes exists" (clientType.GetProperty("MaxFrameBytes") <> null)

        match clientType.Assembly.GetType("Fuaran.RPC.ClientModule") with
        | null -> expect "Fuaran.RPC.Client module exists" false
        | m ->
            expect "Client.withHeaderProvider is public" (m.GetMethod("withHeaderProvider") <> null)
            expect "Client.withDynamicHeaders is public" (m.GetMethod("withDynamicHeaders") <> null)
            expect "Client.withMaxFrameBytes is public" (m.GetMethod("withMaxFrameBytes") <> null)
            expect "Client.withTraceparent is public" (m.GetMethod("withTraceparent") <> null)
            expect "Client.readStreamWithMaxBytes is public" (m.GetMethod("readStreamWithMaxBytes") <> null)
]
