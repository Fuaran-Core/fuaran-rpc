// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Node runner: the shared cases under Fable, the corpus read through Node's fs, and UTF-8 read by a TextDecoder
/// that refuses a malformed sequence. A failure ends in an uncaught exception, so the process exits non-zero.
module Fuaran.RPC.Tests.NodeMain

open Fable.Core
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Tests.Corpus

[<Import("readFileSync", "fs")>]
let private readFileSync (_path: string) : obj = jsNative

[<Import("existsSync", "fs")>]
let private exists (_path: string) : bool = jsNative

[<Import("resolve", "path")>]
let private resolve (_path: string) : string = jsNative

[<Emit("new Uint8Array($0)")>]
let private asBytes (_buffer: obj) : byte[] = jsNative

[<Emit("(process.env[$0] ?? '')")>]
let private variable (_name: string) : string = jsNative

[<Emit("process.cwd()")>]
let private cwd () : string = jsNative

[<Emit("(() => { try { return new TextDecoder('utf-8', { fatal: true, ignoreBOM: true }).decode($0); } catch { return undefined; } })()")>]
let private decodeUtf8 (_bytes: byte[]) : string option = jsNative

let private readBytes (path: string) : byte[] = asBytes (readFileSync path)

/// A path made absolute, with `/` between its parts.
let private absolute (path: string) : string =
    (resolve path).Replace(string (char 92), "/")

/// The repository's root: the nearest directory above the working directory that holds the solution.
let rec private findRoot (dir: string) : string option =
    if exists (dir + "/Fuaran.RPC.slnx") then
        Some dir
    else
        let parent = absolute (dir + "/..")
        if parent = dir then None else findRoot parent

let private specification () : Result<string, string> =
    let has (dir: string) = exists (dir + "/corpus/manifest.json")

    match variable Variable with
    | "" ->
        match findRoot (absolute (cwd ())) with
        | Some root ->
            let sibling = absolute (root + "/" + Sibling)

            if has sibling then
                Ok sibling
            else
                Error(absent $"{Variable} is not set, and {sibling} holds no corpus/manifest.json")
        | None -> Error(absent $"{Variable} is not set, and no Fuaran.RPC.slnx is above the working directory")
    | named ->
        if has named then
            Ok(absolute named)
        else
            Error(absent $"{Variable} is {named}, which holds no corpus/manifest.json")

let private host: Host = {
    Specification = specification ()
    ReadBytes = readBytes
    Utf8 = decodeUtf8
}

let private failed =
    runAll "corpus" (Corpus.cases host)
    + runAll "harness" (HarnessTests.cases host)
    + runAll "runtime" RuntimeTests.cases
    + runAll "contract" (RuntimeTests.fixtureCases host)

if failed > 0 then
    failwithf "%d case(s) failed under Fable" failed

printfn "fable: every shared case passed"
