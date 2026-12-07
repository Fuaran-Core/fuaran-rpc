// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The generator's package as it ships, read from the nupkg the gate's pack stage writes. .NET only.
module Fuaran.RPC.Generator.Tests.PackageTests

open System
open System.IO
open Fuaran.RPC.Tests
open Fuaran.RPC.Tests.Check

/// The package's id, which the publish workflow's push filter names too.
[<Literal>]
let PackageId = "Fuaran.RPC.Generator"

/// The command the tool installs.
[<Literal>]
let Command = "fuaran-rpc"

let cases: Case list = [
    case "the generator's package is a tool that carries its own closure, and declares no dependency"
    <| fun expect ->
        let package = Packed.nupkg PackageId
        let spec = Packed.document package $"{PackageId}.nuspec"

        equal
            expect
            "the package types"
            [ "DotnetTool" ]
            (Packed.elements "packageType" spec |> List.map (Packed.attribute "name"))

        // A tool package ships what it runs on inside itself: installing it adds no version to the restore graph
        // of the build that calls it.
        equal expect "the dependencies it declares" Set.empty (Packed.dependencyIds spec)

        let shipped = Packed.entries package

        for assembly in
            [
                "Fuaran.RPC.Generator.dll"
                "Fuaran.RPC.dll"
                "Fuaran.Core.Idl.dll"
                "Fuaran.Core.Idl.Codegen.dll"
                "Fuaran.Core.Function.dll"
                "Fuaran.Core.Wire.dll"
                "FSharp.Core.dll"
            ] do
            expect
                $"the tool does not carry {assembly}"
                (shipped
                 |> List.exists (fun e ->
                     e.StartsWith("tools/", StringComparison.Ordinal)
                     && Path.GetFileName e = assembly))

    case "the generator's package installs the command and ships no Fable source"
    <| fun expect ->
        let package = Packed.nupkg PackageId
        let shipped = Packed.entries package

        match shipped |> List.filter (fun e -> Path.GetFileName e = "DotnetToolSettings.xml") with
        | [ settings ] ->
            equal
                expect
                "the command"
                [ Command ]
                (Packed.elements "Command" (Packed.document package settings)
                 |> List.map (Packed.attribute "Name"))
        | other -> expect $"the package holds {other.Length} tool settings files" false

        expect
            "the package ships sources under fable/"
            (not (
                shipped
                |> List.exists (fun e -> e.StartsWith("fable/", StringComparison.Ordinal))
            ))

        expect "the package ships its readme" (List.contains "README.md" shipped)
]
