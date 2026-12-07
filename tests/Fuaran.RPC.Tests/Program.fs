// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto host. Every case list becomes one Expecto test per case; the shared lists run under Fable too
/// (Node/Main.fs), the package list on .NET only.
module Fuaran.RPC.Tests.Program

open Expecto
open Fuaran.RPC.Tests.Check

let private ofCases (label: string) (cases: Case list) =
    testList label [
        for c in cases ->
            testCase c.Name (fun () ->
                match c.Run() with
                | [] -> ()
                | failures -> failtestf "%s" (String.concat "\n" failures))
    ]

let private tests =
    let host = Host.host ()

    testList "Fuaran.RPC" [
        ofCases "Corpus" (Corpus.cases host)
        ofCases "Corpus, further profiles" (Corpus.profileCases host)
        ofCases "Harness" (HarnessTests.cases host)
        ofCases "Runtime" RuntimeTests.cases
        ofCases "Contract" (RuntimeTests.fixtureCases host)
        ofCases "Package" PackageTests.cases
    ]

[<EntryPoint>]
let main argv = runTestsWithCLIArgs [] argv tests
