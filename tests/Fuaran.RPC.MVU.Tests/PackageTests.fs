// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The package as it ships, read from the nupkg file the gate's pack stage writes. .NET only: it reads files.
module Fuaran.RPC.MVU.Tests.PackageTests

open System.IO
open System.Xml.Linq
open Fuaran.RPC.Tests
open Fuaran.RPC.Tests.Check

[<Literal>]
let private Id = "Fuaran.RPC.MVU"

/// What the package depends on (DECISIONS.md D20), and nothing else.
let private dependencies =
    set [
        "FSharp.Core"
        "Fuaran.RPC"
        "Fuaran.RPC.Client"
        "Fuaran.MVU"
        "Fuaran.Core.AiSurface"
    ]

/// The value of a property `Directory.Packages.props` declares.
let private pinned (property: string) : string =
    XDocument.Load(Path.Combine(Packed.root.Value, "Directory.Packages.props")).Descendants(XName.Get property)
    |> Seq.map _.Value.Trim()
    |> Seq.exactlyOne

let private versionsOf (nuspec: XDocument) (id: string) : string list =
    Packed.elements "dependency" nuspec
    |> List.filter (fun d -> Packed.attribute "id" d = id)
    |> List.map (Packed.attribute "version")

let cases: Case list = [
    case $"""{Id} depends on {String.concat ", " dependencies} and on nothing else"""
    <| fun expect ->
        let nuspec = Packed.document (Packed.nupkg Id) $"{Id}.nuspec"
        equal expect "dependencies" dependencies (Packed.dependencyIds nuspec)

    case $"{Id} depends on this repository's packages at the repository's version"
    <| fun expect ->
        let nuspec = Packed.document (Packed.nupkg Id) $"{Id}.nuspec"

        for own in [ "Fuaran.RPC"; "Fuaran.RPC.Client" ] do
            equal expect $"the version of {own}" [ Packed.version () ] (versionsOf nuspec own)

    case $"{Id} depends on Fuaran.MVU at the one pinned version, and holds its closure on the pinned Fuaran.Core"
    <| fun expect ->
        let nuspec = Packed.document (Packed.nupkg Id) $"{Id}.nuspec"
        equal expect "the version of Fuaran.MVU" [ pinned "FuaranMvuVersion" ] (versionsOf nuspec "Fuaran.MVU")

        equal
            expect
            "the version of Fuaran.Core.AiSurface"
            [ pinned "FuaranCoreVersion" ]
            (versionsOf nuspec "Fuaran.Core.AiSurface")

    case $"{Id} ships its sources and project file under fable/"
    <| fun expect ->
        let shipped = Packed.entries (Packed.nupkg Id) |> Set.ofList
        let project = Path.Combine(Packed.root.Value, "src", Id, $"{Id}.fsproj")

        let compiled =
            XDocument.Load(project).Descendants(XName.Get "Compile")
            |> Seq.map (Packed.attribute "Include")
            |> List.ofSeq

        expect "the project compiles sources" (not compiled.IsEmpty)

        // An entry's name is written with a forward slash on every host.
        for file in $"{Id}.fsproj" :: compiled do
            expect $"fable/{file} is missing from the package" (shipped.Contains $"fable/{file}")
]
