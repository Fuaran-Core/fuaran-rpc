// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto host of the conformance suite. Every case list becomes one Expecto test per case; the shared lists run
/// under Fable too (Node/Main.fs), the package list on .NET only.
module Fuaran.RPC.Conformance.Tests.Program

open Expecto
open Fuaran.RPC.Tests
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

    testList "Fuaran.RPC.Conformance" [
        ofCases "Client corpus" (Corpus.casesFor host [ "caller", Subjects.client ])
        ofCases "Server corpus" (Corpus.casesFor host [ "server", Subjects.server ])
        ofCases "Client corpus, binary profile" (Corpus.binaryCasesFor host [ "caller", Subjects.binaryClient ])
        ofCases "Server corpus, binary profile" (Corpus.binaryCasesFor host [ "server", Subjects.binaryServer ])
        ofCases "Client corpus, further profiles" (Corpus.profileCasesOver host [ "caller", Subjects.profileClient ])
        ofCases "Server corpus, further profiles" (Corpus.profileCasesOver host [ "server", Subjects.profileServer ])
        ofCases "Client" ClientTests.cases
        ofCases "Server" ServerTests.cases
        ofCases "End to end" (EndToEndTests.cases host)
        ofCases "Package" PackageTests.cases
    ]

[<EntryPoint>]
let main argv = runTestsWithCLIArgs [] argv tests
