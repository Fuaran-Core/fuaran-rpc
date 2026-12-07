// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Node runner: the generated F# for the sample contract and the shared cases over it, under Fable. A failure
/// ends in an uncaught exception, so the process exits non-zero.
module Fuaran.RPC.Generator.Tests.NodeMain

open Fuaran.RPC.Tests.Check

let private failed = runAll "binding" Fuaran.RPC.Generator.Tests.BindingTests.cases

if failed > 0 then
    failwithf "%d case(s) failed under Fable" failed

printfn "fable: the generated F# compiled and every shared case passed"
