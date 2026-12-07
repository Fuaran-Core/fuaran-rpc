// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The package as it ships, read from the nupkg the gate's pack stage writes. .NET only: it reads files, which the
/// shared cases leave to the host.
module Fuaran.RPC.Tests.PackageTests

open System
open Fuaran.RPC.Tests.Check

[<Literal>]
let private PackageId = "Fuaran.RPC"

/// The dependency ceiling (DECISIONS.md D1): the package may depend on FSharp.Core and on Fuaran.Core.* packages, and
/// on nothing else.
let withinCeiling (id: string) : bool =
    id = "FSharp.Core" || id.StartsWith("Fuaran.Core.", StringComparison.Ordinal)

/// What it depends on today (DECISIONS.md D1, D7).
let private expected =
    set [
        "FSharp.Core"
        "Fuaran.Core.Function"
        "Fuaran.Core.Idl"
        "Fuaran.Core.Text"
        "Fuaran.Core.Wire"
    ]

let cases: Case list = [
    case "the package depends on FSharp.Core and Fuaran.Core.* and on nothing else"
    <| fun expect ->
        let ids =
            Packed.dependencyIds (Packed.document (Packed.nupkg PackageId) $"{PackageId}.nuspec")

        for id in ids do
            expect $"the dependency {id} goes beyond the ceiling of FSharp.Core and Fuaran.Core.*" (withinCeiling id)

        equal expect "dependencies" expected ids

    case "the package ships its sources and project file under fable/"
    <| fun expect ->
        let compiled, missing = Packed.fableSources PackageId
        expect "the project compiles sources" (not compiled.IsEmpty)
        equal expect "the entries missing from the package" [] missing
]
