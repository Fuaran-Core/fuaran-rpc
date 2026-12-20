// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto host. Every case list becomes one Expecto test per case; the shared lists run under Fable too
/// (Node/Main.fs), the package list on .NET only.
module Fuaran.RPC.Tests.Program

open System.Threading
open Expecto
open Fuaran.RPC.Tests.Check

[<Sealed>]
type private AtOnce() =
    inherit SynchronizationContext()
    override _.Post(callback: SendOrPostCallback, state: obj | null) = callback.Invoke state
    override _.Send(callback: SendOrPostCallback, state: obj | null) = callback.Invoke state

let private onOneThread (c: Case) : string list =
    let previous = SynchronizationContext.Current
    SynchronizationContext.SetSynchronizationContext(AtOnce())

    try
        c.Run()
    finally
        SynchronizationContext.SetSynchronizationContext previous

let private ofCases (label: string) (cases: Case list) =
    testList label [
        for c in cases ->
            testCase c.Name (fun () ->
                match onOneThread c with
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
        ofCases "ProgramProjector" ProgramProjectorTests.cases
        ofCases "Package" PackageTests.cases
        ofCases "ProgramPackage" PackageTests.programCases
    ]

[<EntryPoint>]
let main argv = runTestsWithCLIArgs [] argv tests
