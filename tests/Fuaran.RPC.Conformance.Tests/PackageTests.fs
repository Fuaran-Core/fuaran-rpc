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
]
