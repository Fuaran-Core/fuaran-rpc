// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Node runner of the suite: the shared cases under Fable. A failure ends in an uncaught exception, so the
/// process exits non-zero.
module Fuaran.RPC.MVU.Tests.NodeMain

open Fuaran.RPC.Tests.Check
open Fuaran.RPC.MVU.Tests

let private failed =
    runAll "keys" KeyTests.cases
    + runAll "performer" PerformerTests.cases
    + runAll "ordering" OrderingTests.cases
    + runAll "profiles" ProfileTests.cases

if failed > 0 then
    failwithf "%d case(s) failed under Fable" failed

printfn "fable: every case of the MVU suite passed"
