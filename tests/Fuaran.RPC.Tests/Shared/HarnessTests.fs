// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The harness fails on a changed copy of a vector (section 8.6: a harness that can only pass proves nothing), and the
/// suite fails without a corpus.
module Fuaran.RPC.Tests.HarnessTests

open Fuaran.Core
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Tests.Corpus

/// The host with one file's bytes replaced; with `followDigest`, the manifest states the new bytes' digest too, so
/// only the vector's own rule can catch the change.
let private changed (host: Host) (file: string) (bytes: byte[]) (followDigest: bool) : Host =
    let target (path: string) = path.EndsWith("/corpus/" + file)

    {
        host with
            ReadBytes =
                fun path ->
                    if target path then
                        bytes
                    elif followDigest && path.EndsWith "/corpus/manifest.json" then
                        let original = host.ReadBytes path

                        let before =
                            Hash.sha256HexOfBytes (host.ReadBytes(path.Replace("manifest.json", file)))

                        match host.Utf8 original with
                        | Some t -> Hash.utf8Bytes (t.Replace(before, Hash.sha256HexOfBytes bytes))
                        | None -> original
                    else
                        host.ReadBytes path
    }

let private failuresOf (host: Host) (id: string) : string list =
    match load host with
    | Error why -> [ why ]
    | Ok c ->
        match vectors c |> List.tryFind (fun v -> v.Id = id) with
        | Some v -> (run (runtime host) runtimeBinary c v).Failures
        | None -> [ $"no vector {id}" ]

let cases (host: Host) : Case list = [
    case "the harness fails on a reply vector whose bytes changed, digest and all"
    <| fun expect ->
        let failures =
            failuresOf (changed host "reply/count.json" (Hash.utf8Bytes "4") true)

        expect "the changed copy of reply/count passed" (not (List.isEmpty (failures "reply/count")))

        expect
            "the changed copy failed only on its digest"
            (failures "reply/count" |> List.exists (fun f -> not (f.Contains "digest")))

    case "the harness fails on an error vector whose bytes changed, digest and all"
    <| fun expect ->
        let changedHost =
            changed host "error/cancelled.json" (Hash.utf8Bytes """{"$type":"declined","message":""}""") true

        expect
            "the changed copy of error/cancelled passed"
            (not (List.isEmpty (failuresOf changedHost "error/cancelled")))

    case "the harness fails on a request vector whose bytes changed, digest and all"
    <| fun expect ->
        let changedHost =
            changed host "request/get.json" (Hash.utf8Bytes """{"id":"i-2"}""") true

        expect "the changed copy of request/get passed" (not (List.isEmpty (failuresOf changedHost "request/get")))

    case "the harness fails on a vector whose bytes are not the manifest's digest"
    <| fun expect ->
        let failures =
            failuresOf (changed host "reply/count.json" (Hash.utf8Bytes "3 ") false) "reply/count"

        expect "the digest went unchecked" (failures |> List.exists (fun f -> f.Contains "digest"))

    case "the harness fails on a binary vector whose bytes changed, digest and all"
    <| fun expect ->
        let failures =
            failuresOf (changed host "binary/result-count.cbor" [| 0x04uy |] true) "binary/result-count"

        expect "the changed copy of binary/result-count passed" (not (List.isEmpty failures))

        expect
            "the changed copy failed only on its digest"
            (failures |> List.exists (fun f -> not (f.Contains "digest")))

    case "the harness fails on a binary vector whose paired text changed, digest and all"
    <| fun expect ->
        let failures =
            failuresOf (changed host "binary/result-count.json" (Hash.utf8Bytes "4") true) "binary/result-count"

        expect
            "the changed pair of binary/result-count passed"
            (failures |> List.exists (fun f -> f.Contains "paired text"))

    case "the harness fails on a binary vector in a second spelling of the same value"
    <| fun expect ->
        // The integer three in a following byte: the value the vector states, in bytes no writer writes.
        let failures =
            failuresOf (changed host "binary/result-count.cbor" [| 0x18uy; 0x03uy |] true) "binary/result-count"

        expect "a second spelling of binary/result-count passed" (not (List.isEmpty failures))

    case "a subject that performs nothing in the binary encoding runs no vector, and the count fails"
    <| fun expect ->
        let idle = binaryCasesFor host [ "server", noBinarySubject ]
        expect "there are no cases" (not idle.IsEmpty)
        expect "the count passed with nothing run" (idle |> List.exists (fun c -> not (c.Run().IsEmpty)))
        expect "the count case passed" (not (idle.Head.Run().IsEmpty))

    case "with no corpus, the suite fails and names both places it looks"
    <| fun expect ->
        let none =
            Corpus.cases {
                host with
                    Specification = Error(absent "a test removed it")
            }

        equal expect "cases" 1 none.Length

        for c in none do
            let failures = c.Run()
            expect "the absent corpus passed" (not failures.IsEmpty)
            let said = String.concat " " failures
            expect $"the failure does not name {Variable}" (said.Contains Variable)
            expect $"the failure does not name {Sibling}" (said.Contains Sibling)
]
