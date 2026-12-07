// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Node runner of the conformance suite: the shared cases under Fable, the corpus read through NodeHost.fs. A
/// failure ends in an uncaught exception, so the process exits non-zero.
module Fuaran.RPC.Conformance.Tests.NodeMain

open Fuaran.RPC.Tests
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Tests.NodeHost
open Fuaran.RPC.Conformance.Tests

let private failed =
    runAll "client corpus" (Corpus.casesFor host [ "caller", Subjects.client ])
    + runAll "server corpus" (Corpus.casesFor host [ "server", Subjects.server ])
    + runAll "client corpus, binary profile" (Corpus.binaryCasesFor host [ "caller", Subjects.binaryClient ])
    + runAll "server corpus, binary profile" (Corpus.binaryCasesFor host [ "server", Subjects.binaryServer ])
    + runAll "client corpus, further profiles" (Corpus.profileCasesOver host [ "caller", Subjects.profileClient ])
    + runAll "server corpus, further profiles" (Corpus.profileCasesOver host [ "server", Subjects.profileServer ])
    + runAll "client" ClientTests.cases
    + runAll "server" ServerTests.cases
    + runAll "end to end" (EndToEndTests.cases host)

if failed > 0 then
    failwithf "%d case(s) failed under Fable" failed

printfn "fable: every conformance case passed"
