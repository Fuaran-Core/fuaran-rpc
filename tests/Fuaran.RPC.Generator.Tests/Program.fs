// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto host. Every case list becomes one Expecto test per case; the binding list runs under Fable too
/// (Node/Main.fs), the generator and package lists on .NET only.
module Fuaran.RPC.Generator.Tests.Program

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

// The command's cases redirect the console, so the cases run one at a time.
let private tests =
    testSequenced
    <| testList "Fuaran.RPC.Generator" [
        ofCases "Binding" BindingTests.cases
        ofCases "Generator" GeneratorTests.cases
        ofCases "Package" PackageTests.cases
    ]

[<EntryPoint>]
let main argv = runTestsWithCLIArgs [] argv tests
