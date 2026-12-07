// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Reading a package the gate's pack stages wrote to artifacts/pack/: what every suite's package cases share.
/// .NET only: it reads files.
module Fuaran.RPC.Tests.Packed

open System
open System.IO
open System.IO.Compression
open System.Xml.Linq

/// The repository's root: the nearest directory above the test's that holds the solution.
let root: Lazy<string> =
    let rec find (dir: DirectoryInfo) : string =
        if File.Exists(Path.Combine(dir.FullName, "Fuaran.RPC.slnx")) then
            dir.FullName
        else
            match dir.Parent with
            | null -> failwith "no Fuaran.RPC.slnx above the test's directory"
            | parent -> find parent

    lazy (find (DirectoryInfo AppContext.BaseDirectory))

/// An attribute's value; an element without it fails the case.
let attribute (name: string) (element: XElement) : string =
    match element.Attribute(XName.Get name) with
    | null -> failwith $"<{element.Name.LocalName}> has no {name} attribute"
    | found -> found.Value

/// The version `Directory.Build.props` declares: the repository's one version, which every package carries.
let version () : string =
    let props = XDocument.Load(Path.Combine(root.Value, "Directory.Build.props"))

    props.Descendants(XName.Get "Version")
    |> Seq.map _.Value.Trim()
    |> Seq.tryHead
    |> Option.defaultWith (fun () -> failwith "Directory.Build.props declares no <Version>")

/// The package of this id the pack stage wrote: `artifacts/pack/<id>.<Version>.nupkg`. Absent, the case fails:
/// `pwsh ./run.ps1` packs before it tests.
let nupkg (id: string) : string =
    let path = Path.Combine(root.Value, "artifacts", "pack", $"{id}.{version ()}.nupkg")

    if not (File.Exists path) then
        failwith $"no package at {path}: run the pack stage first (pwsh ./run.ps1 packs before it tests)"

    path

/// The name of every file in a package.
let entries (path: string) : string list =
    use zip = ZipFile.OpenRead path
    [ for entry in zip.Entries -> entry.FullName ]

/// One XML file of a package.
let document (path: string) (name: string) : XDocument =
    use zip = ZipFile.OpenRead path

    match zip.Entries |> Seq.tryFind (fun e -> e.FullName = name) with
    | Some entry ->
        use stream = entry.Open()
        XDocument.Load stream
    | None -> failwith $"the package holds no {name}"

/// Every element of this local name, whatever its namespace.
let elements (name: string) (xml: XDocument) : XElement list =
    xml.Descendants() |> Seq.filter (fun e -> e.Name.LocalName = name) |> List.ofSeq

/// Every package id a nuspec declares a dependency on, in any target group.
let dependencyIds (spec: XDocument) : Set<string> =
    elements "dependency" spec |> List.map (attribute "id") |> Set.ofList

/// The sources a library's package ships for Fable: the files its project compiles, and which entries the package
/// the pack stage wrote lacks, of the project file and each of those files under `fable/`. An entry's name is
/// written with a forward slash on every host.
let fableSources (id: string) : string list * string list =
    let shipped = entries (nupkg id) |> Set.ofList
    let project = Path.Combine(root.Value, "src", id, $"{id}.fsproj")

    let compiled =
        XDocument.Load(project).Descendants(XName.Get "Compile")
        |> Seq.map (attribute "Include")
        |> List.ofSeq

    let missing =
        $"{id}.fsproj" :: compiled
        |> List.map (fun file -> $"fable/{file}")
        |> List.filter (fun entry -> not (shipped.Contains entry))

    compiled, missing
