// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto host of the suite. Every case list becomes one Expecto test per case; the shared lists run under
/// Fable too (Node/Main.fs), the package list on .NET only.
module Fuaran.RPC.MVU.Tests.Program

open System.Threading
open Expecto
open Fuaran.RPC.Tests.Check

/// A synchronization context that runs what is posted to it at once, on the thread that posts it. On .NET an F#
/// async whose continuation is resumed from inside another async's run goes through the thread's synchronization
/// context, or to the thread pool when the thread has none; Expecto runs every test inside an async. Under this
/// context a case's virtual transport resumes a call on the case's own thread, so a case is one thread from its
/// first line to its last, as it is under Node. It stands in for the host's `Enter` (Shared/OrderingTests.fs,
/// premise a).
[<Sealed>]
type private AtOnce() =
    inherit SynchronizationContext()
    override _.Post(callback: SendOrPostCallback, state: obj) = callback.Invoke state
    override _.Send(callback: SendOrPostCallback, state: obj) = callback.Invoke state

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
    testList "Fuaran.RPC.MVU" [
        ofCases "Keys" KeyTests.cases
        ofCases "Performer" PerformerTests.cases
        ofCases "Ordering" OrderingTests.cases
        ofCases "Profiles" ProfileTests.cases
        ofCases "Package" PackageTests.cases
    ]

[<EntryPoint>]
let main argv = runTestsWithCLIArgs [] argv tests
