// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The package as it ships, read from the nupkg file the gate's pack stage writes. .NET only: it reads files.
module Fuaran.RPC.MVU.Tests.PackageTests

open System.IO
open System.Text.Json
open System.Xml.Linq
open Fuaran.RPC.Tests
open Fuaran.RPC.Tests.Check

[<Literal>]
let private Id = "Fuaran.RPC.MVU"

/// What the package depends on (DECISIONS.md D20), and nothing else.
let private dependencies =
    set [ "FSharp.Core"; "Fuaran.RPC"; "Fuaran.RPC.Client"; "Fuaran.MVU" ]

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

    case $"{Id} depends on Fuaran.MVU at the one pinned version"
    <| fun expect ->
        let nuspec = Packed.document (Packed.nupkg Id) $"{Id}.nuspec"
        equal expect "the version of Fuaran.MVU" [ pinned "FuaranMvuVersion" ] (versionsOf nuspec "Fuaran.MVU")

    case $"{Id}'s restore graph holds one Fuaran.Core version, the pinned one, with no Core package of its own"
    <| fun expect ->
        // Measured from the restore NuGet wrote for the project, not from the pins: every package the closure
        // resolved, Fuaran.MVU's own Core dependencies among them.
        let assets =
            Path.Combine(Packed.root.Value, "src", Id, "obj", "project.assets.json")
            |> File.ReadAllText
            |> JsonDocument.Parse

        let core = [
            for library in assets.RootElement.GetProperty("libraries").EnumerateObject() do
                match library.Name.Split '/' with
                | [| name; version |] when name.StartsWith "Fuaran.Core." -> yield name, version
                | _ -> ()
        ]

        expect "Fuaran.MVU's Core dependency is in the graph" (core |> List.exists (fst >> (=) "Fuaran.Core.AiSurface"))

        equal
            expect
            "the Fuaran.Core versions resolved"
            [ pinned "FuaranCoreVersion" ]
            (core |> List.map snd |> List.distinct)

    case $"{Id} ships its sources and project file under fable/"
    <| fun expect ->
        let compiled, missing = Packed.fableSources Id
        expect "the project compiles sources" (not compiled.IsEmpty)
        equal expect "the entries missing from the package" [] missing
]
