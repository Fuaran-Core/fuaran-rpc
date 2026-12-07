// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Generator

open System.IO
open Fuaran.Core
open Fuaran.Core.Idl

/// The command: `fuaran-rpc generate --contract <file> --namespace <Namespace> --out <directory> [--check]`.
///
/// Without `--check` it writes the files, and removes a file an earlier run's manifest lists that this run no longer
/// generates. With `--check` it writes nothing and answers whether the directory holds exactly what a run would
/// write, byte for byte. Exit 0: written, or held. Exit 1: refused, or not held. Exit 2: the command line is wrong.
module Program =

    let private usage =
        "usage: fuaran-rpc generate --contract <file> --namespace <Namespace> --out <directory> [--check]"

    type private Options = {
        Contract: string option
        Namespace: string option
        Out: string option
        Check: bool
    }

    let rec private parse (options: Options) (args: string list) : Result<Options, string> =
        match args with
        | [] -> Ok options
        | "--contract" :: value :: rest -> parse { options with Contract = Some value } rest
        | "--namespace" :: value :: rest -> parse { options with Namespace = Some value } rest
        | "--out" :: value :: rest -> parse { options with Out = Some value } rest
        | "--check" :: rest -> parse { options with Check = true } rest
        | other :: _ -> Error $"'{other}' is not understood here"

    let private utf8 = System.Text.UTF8Encoding(false)

    let private fileName (path: string) : string =
        match Path.GetFileName path with
        | null -> ""
        | name -> name

    /// The files an earlier run's manifest lists, when the directory holds one that reads.
    let private listed (directory: string) : string list =
        let path = Path.Combine(directory, Generate.ManifestName)

        if not (File.Exists path) then
            []
        else
            match Decoder.parse ReadOptions.strict (File.ReadAllText(path, utf8)) with
            | Ok(JObj members) ->
                match members |> List.tryFind (fun (k, _) -> k = "projections") with
                | Some(_, JArr projections) -> [
                    for projection in projections do
                        match projection with
                        | JObj p ->
                            match p |> List.tryFind (fun (k, _) -> k = "files") with
                            | Some(_, JArr files) ->
                                for file in files do
                                    match file with
                                    // A manifest is the generator's own, but it is still a file on a disk: a
                                    // name that is not a plain file name is never followed.
                                    | JStr name when name = fileName name && name <> "" -> name
                                    | _ -> ()
                            | _ -> ()
                        | _ -> ()
                  ]
                | _ -> []
            | _ -> []

    let private write (directory: string) (files: GeneratedFile list) : int =
        Directory.CreateDirectory directory |> ignore
        let names = files |> List.map _.Name

        for stale in listed directory |> List.filter (fun name -> not (List.contains name names)) do
            File.Delete(Path.Combine(directory, stale))

        for file in files do
            File.WriteAllText(Path.Combine(directory, file.Name), file.Text, utf8)

        printfn "fuaran-rpc: %d files written to %s" (List.length files) directory
        0

    let private check (directory: string) (files: GeneratedFile list) : int =
        let names = files |> List.map _.Name

        let differing =
            files
            |> List.choose (fun file ->
                let path = Path.Combine(directory, file.Name)

                if not (File.Exists path) then
                    Some $"{file.Name}: missing"
                elif File.ReadAllBytes path <> utf8.GetBytes file.Text then
                    Some $"{file.Name}: differs from what the document generates"
                else
                    None)

        let unlisted =
            if Directory.Exists directory then
                Directory.GetFiles directory
                |> Array.map fileName
                |> Array.filter (fun name -> not (List.contains name names))
                |> Array.sort
                |> Array.map (fun name -> $"{name}: not generated from the document")
                |> List.ofArray
            else
                []

        match differing @ unlisted with
        | [] ->
            printfn "fuaran-rpc: %d files in %s are what the document generates" (List.length files) directory
            0
        | faults ->
            for fault in faults do
                eprintfn "fuaran-rpc: not held: %s" fault

            eprintfn "fuaran-rpc: regenerate with the same command without --check"
            1

    [<EntryPoint>]
    let main (argv: string array) : int =
        let empty = {
            Contract = None
            Namespace = None
            Out = None
            Check = false
        }

        match List.ofArray argv with
        | "generate" :: rest ->
            match parse empty rest with
            | Ok {
                     Contract = Some contract
                     Namespace = Some ns
                     Out = Some out
                     Check = checking
                 } ->
                if not (File.Exists contract) then
                    eprintfn "fuaran-rpc: no contract document at %s" contract
                    2
                else
                    match Generate.run ns (File.ReadAllText(contract, utf8)) with
                    | Error refusal ->
                        eprintfn "fuaran-rpc: refused: %s" (Refusal.describe refusal)
                        1
                    | Ok files -> if checking then check out files else write out files
            | Ok _ ->
                eprintfn "fuaran-rpc: --contract, --namespace and --out are all required"
                eprintfn "%s" usage
                2
            | Error problem ->
                eprintfn "fuaran-rpc: %s" problem
                eprintfn "%s" usage
                2
        | _ ->
            eprintfn "%s" usage
            2
