// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The generator's package as it ships, read from the nupkg the gate's pack stage writes. .NET only.
module Fuaran.RPC.Generator.Tests.PackageTests

open System.IO
open System.IO.Compression
open System.Xml.Linq
open Fuaran.RPC.Tests.Check

/// The package's id, which the publish workflow's push filter names too.
[<Literal>]
let PackageId = "Fuaran.RPC.Generator"

/// The command the tool installs.
[<Literal>]
let Command = "fuaran-rpc"

let private root = GeneratorTests.root

/// The version `Directory.Build.props` declares: the repository's one version, which every package it produces
/// carries.
let private version () =
    let props = XDocument.Load(Path.Combine(root.Value, "Directory.Build.props"))

    props.Descendants(XName.Get "Version")
    |> Seq.map _.Value.Trim()
    |> Seq.tryHead
    |> Option.defaultWith (fun () -> failwith "Directory.Build.props declares no <Version>")

/// The package the pack stage wrote: `artifacts/pack/Fuaran.RPC.Generator.<Version>.nupkg`. Absent, the case
/// fails: `pwsh ./run.ps1` packs before it tests.
let private nupkg () =
    let path =
        Path.Combine(root.Value, "artifacts", "pack", $"{PackageId}.{version ()}.nupkg")

    if not (File.Exists path) then
        failwith $"no package at {path}: run the pack stage first (pwsh ./run.ps1 packs before it tests)"

    path

let private entries (path: string) : string list =
    use zip = ZipFile.OpenRead path
    [ for entry in zip.Entries -> entry.FullName ]

let private read (path: string) (name: string) : XDocument =
    use zip = ZipFile.OpenRead path

    match zip.Entries |> Seq.tryFind (fun e -> e.FullName = name) with
    | Some entry ->
        use stream = entry.Open()
        XDocument.Load stream
    | None -> failwith $"the package holds no {name}"

let private locals (name: string) (document: XDocument) : XElement list =
    document.Descendants()
    |> Seq.filter (fun e -> e.Name.LocalName = name)
    |> List.ofSeq

let private attribute (name: string) (element: XElement) : string =
    match element.Attribute(XName.Get name) with
    | null -> failwith $"<{element.Name.LocalName}> has no {name} attribute"
    | found -> found.Value

let cases: Case list = [
    case "the generator's package is a tool that carries its own closure, and declares no dependency"
    <| fun expect ->
        let spec = read (nupkg ()) $"{PackageId}.nuspec"

        equal expect "the package types" [ "DotnetTool" ] (locals "packageType" spec |> List.map (attribute "name"))

        // A tool package ships what it runs on inside itself: installing it adds no version to the restore graph
        // of the build that calls it.
        equal expect "the dependencies it declares" [] (locals "dependency" spec |> List.map (attribute "id"))

        let shipped = entries (nupkg ())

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
                     e.StartsWith("tools/", System.StringComparison.Ordinal)
                     && Path.GetFileName e = assembly))

    case "the generator's package installs the command and ships no Fable source"
    <| fun expect ->
        let shipped = entries (nupkg ())

        let settings =
            shipped |> List.filter (fun e -> Path.GetFileName e = "DotnetToolSettings.xml")

        match settings with
        | [ path ] ->
            equal
                expect
                "the command"
                [ Command ]
                (locals "Command" (read (nupkg ()) path) |> List.map (attribute "Name"))
        | other -> expect $"the package holds {other.Length} tool settings files" false

        expect
            "the package ships sources under fable/"
            (not (
                shipped
                |> List.exists (fun e -> e.StartsWith("fable/", System.StringComparison.Ordinal))
            ))

        expect "the package ships its readme" (List.contains "README.md" shipped)
]
