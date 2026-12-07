// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The package as it ships, read from the nupkg the gate's pack stage writes. .NET only: it reads files, which the
/// shared cases leave to the host.
module Fuaran.RPC.Tests.PackageTests

open System
open System.IO
open System.IO.Compression
open System.Xml.Linq
open Fuaran.RPC.Tests.Check

/// The dependency ceiling (DECISIONS.md D1): the package may depend on FSharp.Core and on Fuaran.Core.* packages, and
/// on nothing else.
let withinCeiling (id: string) : bool =
    id = "FSharp.Core" || id.StartsWith("Fuaran.Core.", StringComparison.Ordinal)

/// What it depends on today.
let private expected =
    set [
        "FSharp.Core"
        "Fuaran.Core.Function"
        "Fuaran.Core.Idl"
        "Fuaran.Core.Text"
        "Fuaran.Core.Wire"
    ]

let rec private findRoot (dir: DirectoryInfo) : DirectoryInfo =
    if File.Exists(Path.Combine(dir.FullName, "Fuaran.RPC.slnx")) then
        dir
    else
        match dir.Parent with
        | null -> failwith "no Fuaran.RPC.slnx above the test's directory"
        | parent -> findRoot parent

/// An attribute's value; an element without it fails the case.
let private attribute (name: string) (element: XElement) : string =
    match element.Attribute(XName.Get name) with
    | null -> failwith $"<{element.Name.LocalName}> has no {name} attribute"
    | found -> found.Value

let private root = lazy (findRoot (DirectoryInfo AppContext.BaseDirectory))

/// The version `Directory.Build.props` declares.
let private version () =
    let props =
        XDocument.Load(Path.Combine(root.Value.FullName, "Directory.Build.props"))

    props.Descendants(XName.Get "Version")
    |> Seq.map _.Value.Trim()
    |> Seq.tryHead
    |> Option.defaultWith (fun () -> failwith "Directory.Build.props declares no <Version>")

/// The package the pack stage wrote: `artifacts/pack/Fuaran.RPC.<Version>.nupkg`. Absent, the case fails:
/// `pwsh ./run.ps1` packs before it tests.
let private nupkg () =
    let path =
        Path.Combine(root.Value.FullName, "artifacts", "pack", $"Fuaran.RPC.{version ()}.nupkg")

    if not (File.Exists path) then
        failwith $"no package at {path}: run the pack stage first (pwsh ./run.ps1 packs before it tests)"

    path

let private entries (path: string) : string list =
    use zip = ZipFile.OpenRead path
    [ for entry in zip.Entries -> entry.FullName ]

let private nuspec (path: string) : XDocument =
    use zip = ZipFile.OpenRead path

    let entry = zip.Entries |> Seq.find (fun e -> e.FullName = "Fuaran.RPC.nuspec")

    use stream = entry.Open()
    XDocument.Load stream

/// Every package id the nuspec declares a dependency on, in any target group.
let dependencyIds (spec: XDocument) : Set<string> =
    spec.Descendants()
    |> Seq.filter (fun e -> e.Name.LocalName = "dependency")
    |> Seq.map (attribute "id")
    |> Set.ofSeq

let cases: Case list = [
    case "the package depends on FSharp.Core and Fuaran.Core.* and on nothing else"
    <| fun expect ->
        let ids = dependencyIds (nuspec (nupkg ()))

        for id in ids do
            expect $"the dependency {id} goes beyond the ceiling of FSharp.Core and Fuaran.Core.*" (withinCeiling id)

        equal expect "dependencies" expected ids

    case "the package ships its sources and project file under fable/"
    <| fun expect ->
        let shipped = entries (nupkg ()) |> Set.ofList

        let project =
            Path.Combine(root.Value.FullName, "src", "Fuaran.RPC", "Fuaran.RPC.fsproj")

        let compiled =
            XDocument.Load(project).Descendants(XName.Get "Compile")
            |> Seq.map (attribute "Include")
            |> List.ofSeq

        expect "the project compiles sources" (not compiled.IsEmpty)

        for file in "Fuaran.RPC.fsproj" :: compiled do
            expect $"fable/{file} is missing from the package" (shipped.Contains $"fable/{file}")
]
