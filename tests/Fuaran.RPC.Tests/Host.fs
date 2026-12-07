// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The corpus host on .NET: the specification checkout named by FUARAN_RPC_SPEC, or beside the repository; a file's
/// bytes; and UTF-8 that refuses a malformed sequence.
module Fuaran.RPC.Tests.Host

open System
open System.IO
open System.Text
open Fuaran.RPC.Tests.Corpus

let rec private findRoot (dir: DirectoryInfo) : DirectoryInfo option =
    if File.Exists(Path.Combine(dir.FullName, "Fuaran.RPC.slnx")) then
        Some dir
    else
        match dir.Parent with
        | null -> None
        | parent -> findRoot parent

/// Where the specification checkout is: the variable when it is set, else the sibling of the repository's root.
let specification () : Result<string, string> =
    let has (dir: string) =
        File.Exists(Path.Combine(dir, "corpus", "manifest.json"))

    match Environment.GetEnvironmentVariable Variable with
    | null
    | "" ->
        match findRoot (DirectoryInfo AppContext.BaseDirectory) with
        | Some root ->
            let sibling = Path.GetFullPath(Path.Combine(root.FullName, Sibling))

            if has sibling then
                Ok(sibling.Replace(Path.DirectorySeparatorChar, '/'))
            else
                Error(absent $"{Variable} is not set, and {sibling} holds no corpus/manifest.json")
        | None -> Error(absent $"{Variable} is not set, and no Fuaran.RPC.slnx is above the test's directory")
    | named ->
        if has named then
            Ok(Path.GetFullPath(named).Replace(Path.DirectorySeparatorChar, '/'))
        else
            Error(absent $"{Variable} is {named}, which holds no corpus/manifest.json")

let private strict = UTF8Encoding(false, true)

/// The host.
let host () : Host = {
    Specification = specification ()
    ReadBytes = File.ReadAllBytes
    Utf8 =
        fun bytes ->
            try
                Some(strict.GetString bytes)
            with :? DecoderFallbackException ->
                None
}
