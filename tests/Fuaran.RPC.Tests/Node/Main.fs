// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Node runner: the shared cases under Fable, the corpus read through NodeHost.fs. A failure ends in an uncaught
/// exception, so the process exits non-zero.
module Fuaran.RPC.Tests.NodeMain

open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Tests.NodeHost

let private failed =
    runAll "corpus" (Corpus.cases host)
    + runAll "corpus, further profiles" (Corpus.profileCases host)
    + runAll "harness" (HarnessTests.cases host)
    + runAll "runtime" RuntimeTests.cases
    + runAll "contract" (RuntimeTests.fixtureCases host)
    + runAll "program-projector" ProgramProjectorTests.cases

if failed > 0 then
    failwithf "%d case(s) failed under Fable" failed

printfn "fable: every shared case passed"
