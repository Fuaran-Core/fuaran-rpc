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
        | Some v -> (run (runtime host) c v).Failures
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
