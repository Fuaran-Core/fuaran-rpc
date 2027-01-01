// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto host of the ASP.NET Core adapter suite.
module Fuaran.RPC.AspNetCore.Tests.Program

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
    testList "Fuaran.RPC.AspNetCore" [
        ofCases "Adapter" AdapterTests.adapterCases
        ofCases "Package" AdapterTests.packageCases
    ]

[<EntryPoint>]
let main argv = runTestsWithCLIArgs [] argv tests
