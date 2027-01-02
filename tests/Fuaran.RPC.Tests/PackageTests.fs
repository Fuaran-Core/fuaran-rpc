// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The package as it ships, read from the nupkg the gate's pack stage writes. .NET only: it reads files, which the
/// shared cases leave to the host.
module Fuaran.RPC.Tests.PackageTests

open System
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Text.Json
open System.Xml.Linq
open Fuaran.RPC.Tests.Check

[<Literal>]
let private PackageId = "Fuaran.RPC"

[<Literal>]
let private ProgramPackageId = "Fuaran.RPC.Program"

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

let private programExpected =
    set [
        "FSharp.Core"
        "Fuaran.RPC"
        "Fuaran.Program.Bounded"
        "Fuaran.Program.Runtime"
        "Fuaran.Policy"
    ]

let private pinned (property: string) : string =
    XDocument.Load(Path.Combine(Packed.root.Value, "Directory.Packages.props")).Descendants(XName.Get property)
    |> Seq.map _.Value.Trim()
    |> Seq.exactlyOne

let private versionsOf (nuspec: XDocument) (id: string) : string list =
    Packed.elements "dependency" nuspec
    |> List.filter (fun d -> Packed.attribute "id" d = id)
    |> List.map (Packed.attribute "version")

let private packLock = obj ()
let private packedInSession = System.Collections.Generic.HashSet<string>()

let private ensurePacked (id: string) : string =
    lock packLock (fun () ->
        let packOut = Path.Combine(Packed.root.Value, "artifacts", "pack")

        if packedInSession.Add id then
            Directory.CreateDirectory packOut |> ignore
            let project = Path.Combine(Packed.root.Value, "src", id, $"{id}.fsproj")

            let builtDll =
                Path.Combine(Packed.root.Value, "src", id, "bin", "Debug", "net10.0", $"{id}.dll")

            let noBuild = if File.Exists builtDll then " --no-build" else ""

            let psi =
                ProcessStartInfo(
                    FileName = "dotnet",
                    Arguments = $"pack \"{project}\" -c Debug -o \"{packOut}\" --nologo{noBuild}",
                    WorkingDirectory = Packed.root.Value,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                )

            match Process.Start psi with
            | null -> failwith $"could not start dotnet pack for {id}"
            | proc ->
                use proc = proc
                let stdout = proc.StandardOutput.ReadToEnd()
                let stderr = proc.StandardError.ReadToEnd()
                proc.WaitForExit()

                if proc.ExitCode <> 0 then
                    failwith $"dotnet pack {id} exited {proc.ExitCode}:\n{stdout}\n{stderr}"

        Packed.nupkg id)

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

let programCases: Case list = [
    case
        $"""{ProgramPackageId} depends on {String.concat ", " programExpected} at their pinned versions and on nothing else"""
    <| fun expect ->
        let nupkg = ensurePacked ProgramPackageId
        let nuspec = Packed.document nupkg $"{ProgramPackageId}.nuspec"
        equal expect "dependencies" programExpected (Packed.dependencyIds nuspec)
        equal expect "the version of Fuaran.RPC" [ Packed.version () ] (versionsOf nuspec "Fuaran.RPC")

        equal
            expect
            "the version of Fuaran.Program.Bounded"
            [ pinned "FuaranProgramVersion" ]
            (versionsOf nuspec "Fuaran.Program.Bounded")

        equal
            expect
            "the version of Fuaran.Program.Runtime"
            [ pinned "FuaranProgramVersion" ]
            (versionsOf nuspec "Fuaran.Program.Runtime")

        equal expect "the version of Fuaran.Policy" [ pinned "FuaranPolicyVersion" ] (versionsOf nuspec "Fuaran.Policy")

    case $"{ProgramPackageId}'s restore graph resolves one Fuaran.Core version, the pinned one"
    <| fun expect ->
        let _ = ensurePacked ProgramPackageId

        let assets =
            Path.Combine(Packed.root.Value, "src", ProgramPackageId, "obj", "project.assets.json")
            |> File.ReadAllText
            |> JsonDocument.Parse

        let core = [
            for library in assets.RootElement.GetProperty("libraries").EnumerateObject() do
                match library.Name.Split '/' with
                | [| name; version |] when name.StartsWith("Fuaran.Core.", StringComparison.Ordinal) ->
                    yield name, version
                | _ -> ()
        ]

        expect "Fuaran.Core packages are in the restore graph" (not core.IsEmpty)

        equal
            expect
            "the Fuaran.Core versions resolved"
            [ pinned "FuaranCoreVersion" ]
            (core |> List.map snd |> List.distinct)

    case $"{ProgramPackageId} ships its sources and project file under fable/ with forward-slash zip entries"
    <| fun expect ->
        let nupkg = ensurePacked ProgramPackageId
        let entries = Packed.entries nupkg
        let backslashes = entries |> List.filter (fun e -> e.Contains('\\'))
        equal expect "entries containing backslashes" [] backslashes
        let compiled, missing = Packed.fableSources ProgramPackageId

        equal
            expect
            "Fuaran.RPC.Program packed fable sources in compile order"
            [ "Types.fs"; "Projection.fs"; "CoSigning.fs"; "Execution.fs" ]
            compiled

        equal expect "the entries missing from the package" [] missing

    case $"{ProgramPackageId}'s packed fable/ sources match the compiled sources and expose the plan codec"
    <| fun expect ->
        let nupkg = ensurePacked ProgramPackageId
        use zip = ZipFile.OpenRead nupkg

        let readEntry (name: string) : string =
            match zip.Entries |> Seq.tryFind (fun e -> e.FullName = name) with
            | None -> failwith $"missing entry {name} in {nupkg}"
            | Some entry ->
                use reader = new StreamReader(entry.Open())
                reader.ReadToEnd()

        let typesSrc = readEntry "fable/Types.fs"
        let projectionSrc = readEntry "fable/Projection.fs"
        let executionSrc = readEntry "fable/Execution.fs"

        expect "fable/Types.fs defines PlanDecodeError" (typesSrc.Contains "type PlanDecodeError")
        expect "fable/Projection.fs defines encodePlan" (projectionSrc.Contains "let encodePlan ")
        expect "fable/Projection.fs defines decodePlan" (projectionSrc.Contains "let decodePlan ")
        expect "fable/Projection.fs defines mergeHardenPolicy" (projectionSrc.Contains "let mergeHardenPolicy ")

        expect
            "fable/Execution.fs uses StartWithContinuations in bounded parallel execution"
            (executionSrc.Contains "Async.StartWithContinuations")
]
