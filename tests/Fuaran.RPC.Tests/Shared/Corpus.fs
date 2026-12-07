// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The corpus harness (specification sections 8.4 to 8.6): read the manifest, run every core-profile vector whose
/// roles include the role, by its kind, and fail when the number run is not the number the manifest lists. The host
/// supplies only what differs between .NET and JavaScript: where the specification checkout is, reading a file's bytes,
/// and reading bytes as UTF-8 that refuses a malformed sequence.
module Fuaran.RPC.Tests.Corpus

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Tests.Notation

/// The variable that names the specification checkout, and the checkout's place beside this repository when it is
/// not set.
[<Literal>]
let Variable = "FUARAN_RPC_SPEC"

[<Literal>]
let Sibling = "../Fuaran-RPC-Specification"

/// What a host supplies.
type Host = {
    /// The specification checkout's directory, or why there is none.
    Specification: Result<string, string>
    /// A file's bytes, by its path.
    ReadBytes: string -> byte[]
    /// Bytes as UTF-8 text, or `None` when they are not UTF-8. A byte order mark is kept, as the character it is.
    Utf8: byte[] -> string option
}

/// Why there is no corpus, naming both places it is looked for.
let absent (detail: string) : string =
    $"the corpus is absent ({detail}): set {Variable} to a checkout of the Fuaran.RPC specification, or clone it beside this repository at {Sibling}. The suite fails rather than skips without it."

/// The profile the runtime claims.
[<Literal>]
let Profile = "core"

/// One vector of the manifest, as the harness reads it.
type Vector = {
    Id: string
    Family: string
    Kind: string
    File: string
    Sha256: string
    Entry: JVal
}

/// The manifest, the fixture contract and the corpus directory.
type Corpus = {
    Directory: string
    Manifest: JVal
    Contract: ContractDocument
    Host: Host
}

let private text (name: string) (j: JVal) : string =
    match required name j with
    | JStr s -> s
    | _ -> failwith $"the manifest's '{name}' is not a string"

let private strings (name: string) (j: JVal) : string list =
    match required name j with
    | JArr xs ->
        xs
        |> List.map (fun x ->
            match x with
            | JStr s -> s
            | _ -> failwith $"the manifest's '{name}' holds a value that is not a string")
    | _ -> failwith $"the manifest's '{name}' is not an array"

let private bytesOf (c: Corpus) (file: string) : byte[] =
    c.Host.ReadBytes(c.Directory + "/" + file)

/// A body's text, or the refusal a reader answers for bytes that are not UTF-8 (section 2.6).
let private decodeText (host: Host) (bytes: byte[]) : Result<string, DecodeError> =
    match host.Utf8 bytes with
    | Some s -> Ok s
    | None -> Error(DecodeError.make DecodeCode.InvalidJson "UTF-8 text" "the bytes are not UTF-8")

/// Read the corpus: its manifest, and the fixture contract it names. Any failure is the reason there is no corpus.
let load (host: Host) : Result<Corpus, string> =
    match host.Specification with
    | Error why -> Error why
    | Ok spec ->
        try
            let directory = spec + "/corpus"

            let manifest =
                match host.Utf8(host.ReadBytes(directory + "/manifest.json")) with
                | None -> failwith "corpus/manifest.json is not UTF-8"
                | Some t ->
                    match Decoder.parse ReadOptions.strict t with
                    | Ok j -> j
                    | Error e -> failwith $"corpus/manifest.json does not read: {DecodeError.render e}"

            let contractFile = text "file" (required "contract" manifest)

            let contractText =
                match host.Utf8(host.ReadBytes(directory + "/" + contractFile)) with
                | Some t -> t
                | None -> failwith $"{contractFile} is not UTF-8"

            match ContractDocument.read contractText with
            | Ok document ->
                Ok {
                    Directory = directory
                    Manifest = manifest
                    Contract = document
                    Host = host
                }
            | Error fault -> Error $"the fixture contract does not read: {fault}"
        with ex ->
            Error(absent ex.Message)

/// Every vector of the manifest, in its order.
let vectors (c: Corpus) : Vector list =
    match required "vectors" c.Manifest with
    | JArr xs ->
        xs
        |> List.map (fun v -> {
            Id = text "id" v
            Family = text "family" v
            Kind = text "kind" v
            File = text "file" v
            Sha256 = text "sha256" v
            Entry = v
        })
    | _ -> failwith "the manifest's 'vectors' is not an array"

/// The number of vectors the manifest lists for the core profile and a role, counted from the manifest itself.
let listed (c: Corpus) (role: string) : int =
    match required "vectors" c.Manifest with
    | JArr xs ->
        xs
        |> List.filter (fun v -> text "profile" v = Profile && List.contains role (strings "roles" v))
        |> List.length
    | _ -> 0

/// The vectors a role runs.
let forRole (c: Corpus) (role: string) : Vector list =
    vectors c
    |> List.filter (fun v -> text "profile" v.Entry = Profile && List.contains role (strings "roles" v.Entry))

let private bytesEqual (a: byte[]) (b: byte[]) =
    a.Length = b.Length && Array.forall2 (=) a b

/// The outcome of one vector: whether a rule of its kind ran, and what failed.
type Ran = { Ran: bool; Failures: string list }

/// Run one vector. `expect what holds` records a failure; a vector whose family and kind the harness has no rule for
/// is not run, and the count then differs from the manifest's.
let run (c: Corpus) (v: Vector) : Ran =
    let failures = ResizeArray<string>()

    let expect (what: string) (holds: bool) =
        if not holds then
            failures.Add what

    let entry = v.Entry
    let bytes = bytesOf c v.File
    let host = c.Host

    let sameText (what: string) (written: string) (expected: byte[]) =
        if not (bytesEqual (Hash.utf8Bytes written) expected) then
            let shown =
                match host.Utf8 expected with
                | Some s -> s
                | None -> "bytes that are not UTF-8"

            failures.Add $"{what}: wrote {written}, the corpus holds {shown}"

    let canonicalBytes () =
        let id = text "canonical" entry

        match vectors c |> List.tryFind (fun x -> x.Id = id) with
        | Some target -> bytesOf c target.File
        | None -> failwith $"the canonical vector {id} is not in the manifest"

    let methodOf () =
        let name = text "method" entry

        match name.Split('.') with
        | [| contract; methodId |] ->
            match ContractDocument.tryMethod c.Contract contract methodId with
            | Some d -> d
            | None -> failwith $"the fixture contract has no method {name}"
        | _ -> failwith $"{name} is not a method name"

    let refusal (what: string) (outcome: Result<'T, DecodeError>) =
        match outcome with
        | Ok _ -> failures.Add $"{what}: the decode succeeded"
        | Error e ->
            let expected = required "expected" entry
            let written = DecodeError.toJson e

            let same name =
                memberOf name written = memberOf name expected

            expect
                $"{what}: refused {Canonical.write Rendering.CrossHost written}, expected {Canonical.write Rendering.CrossHost expected}"
                (same "code" && same "path")

    let ok (what: string) (outcome: Result<'T, string>) : 'T option =
        match outcome with
        | Ok x -> Some x
        | Error why ->
            failures.Add $"{what}: {why}"
            None

    let read (what: string) (outcome: Result<'T, DecodeError>) : 'T option =
        match outcome with
        | Ok x -> Some x
        | Error e ->
            failures.Add $"{what}: refused, {DecodeError.render e}"
            None

    let ran =
        try
            expect $"the file's digest is not the manifest's {v.Sha256}" (Hash.sha256HexOfBytes bytes = v.Sha256)

            let body () = decodeText host bytes

            match v.Family, v.Kind with
            | "contract", ("hash" | "accept") ->
                let identity = text "identity" entry

                match
                    body ()
                    |> Result.mapError DecodeError.render
                    |> Result.bind (fun t -> ContractDocument.read t |> Result.mapError string)
                with
                | Ok document ->
                    expect $"identity {document.Identity}, expected {identity}" (document.Identity = identity)

                    if v.Kind = "hash" then
                        sameText "the canonical text" document.Text bytes
                    else
                        sameText "the canonical text" document.Text (canonicalBytes ())
                | Error why -> failures.Add $"the document does not read: {why}"

                true
            | "request", _ ->
                let d = methodOf ()

                let http = required "http" entry
                let headers = required "headers" http

                let schema =
                    match required "schema" entry with
                    | JInt i -> i
                    | _ -> failwith "the manifest's 'schema' is not an integer"

                equal expect "route" (text "route" http) (MethodDescriptor.route d)
                equal expect "Content-Type" "application/json" (text "Content-Type" headers)

                equal
                    expect
                    "the schema version the header states"
                    (Some schema)
                    (Negotiation.version (text Negotiation.Header headers))

                equal
                    expect
                    "what the server does at check 5"
                    (Ok schema)
                    (Negotiation.serve d.Method.Serves (Some schema))

                let normal = normalArguments d

                match v.Kind with
                | "round-trip" ->
                    let expected = arguments d (required "value" entry)

                    ok "encode the value" (Request.write d expected)
                    |> Option.iter (fun w -> sameText "encode the value" w bytes)

                    match read "decode the file" (body () |> Result.bind (Request.read d)) with
                    | Some back ->
                        equal expect "the decoded value" (normal expected) (normal back)

                        ok "re-encode" (Request.write d back)
                        |> Option.iter (fun w -> sameText "re-encode" w bytes)
                    | None -> ()

                    true
                | "accept" ->
                    let expected = arguments d (required "value" entry)

                    match read "decode the file" (body () |> Result.bind (Request.read d)) with
                    | Some back ->
                        equal expect "the decoded value" (normal expected) (normal back)

                        ok "re-encode" (Request.write d back)
                        |> Option.iter (fun w -> sameText "re-encode" w (canonicalBytes ()))
                    | None -> ()

                    true
                | "reject" ->
                    refusal "decode the file" (body () |> Result.bind (Request.read d))
                    true
                | _ -> false
            | "reply", "round-trip" ->
                let d = methodOf ()

                match d.Method.Result with
                | Some t ->
                    let idl = d.Document.Declaration
                    let expected = value idl t (required "value" entry)

                    ok "encode the value" (Reply.write d expected)
                    |> Option.iter (fun w -> sameText "encode the value" w bytes)

                    match read "decode the file" (body () |> Result.bind (Reply.read d)) with
                    | Some back ->
                        equal expect "the decoded value" (normal idl t expected) (normal idl t back)

                        ok "re-encode" (Reply.write d back)
                        |> Option.iter (fun w -> sameText "re-encode" w bytes)
                    | None -> ()
                | None -> failures.Add $"{MethodDescriptor.name d} answers nothing, and a reply vector names it"

                true
            | "error", _ ->
                let status () =
                    match memberOf "status" entry with
                    | Some(JInt s) ->
                        let expected = callError (required "value" entry)
                        equal expect "the default status" (Some s) (CallError.defaultStatus expected)
                    | _ -> ()

                match v.Kind with
                | "round-trip" ->
                    let expected = callError (required "value" entry)

                    ok "encode the value" (Envelope.write expected)
                    |> Option.iter (fun w -> sameText "encode the value" w bytes)

                    match read "decode the file" (body () |> Result.bind Envelope.read) with
                    | Some back ->
                        equal expect "the decoded value" expected back

                        ok "re-encode" (Envelope.write back)
                        |> Option.iter (fun w -> sameText "re-encode" w bytes)
                    | None -> ()

                    status ()
                    true
                | "accept" ->
                    let expected = callError (required "value" entry)

                    match read "decode the file" (body () |> Result.bind Envelope.read) with
                    | Some back ->
                        equal expect "the decoded value" expected back

                        ok "re-encode" (Envelope.write back)
                        |> Option.iter (fun w -> sameText "re-encode" w (canonicalBytes ()))
                    | None -> ()

                    status ()
                    true
                | "reject" ->
                    refusal "decode the file" (body () |> Result.bind Envelope.read)
                    true
                | _ -> false
            | "negotiation", "table" ->
                let cases =
                    match body () |> Result.bind (Decoder.parse ReadOptions.strict) with
                    | Ok(JArr cases) -> cases
                    | _ -> failwith "the table is not an array"

                expect "the table has no cases" (not cases.IsEmpty)

                let ints (j: JVal) =
                    match j with
                    | JArr xs ->
                        xs
                        |> List.map (fun x ->
                            match x with
                            | JInt i -> i
                            | _ -> failwith "a table's versions are integers")
                    | _ -> failwith "a table's versions are an array"

                let optionalInt name case =
                    match memberOf name case with
                    | Some(JInt i) -> Some i
                    | None -> None
                    | Some _ -> failwith $"a case's '{name}' is not an integer"

                match v.Id with
                | "negotiation/header" ->
                    for case in cases do
                        let field = text "field" case

                        equal
                            expect
                            $"the version field \"{field}\" states"
                            (optionalInt "version" case)
                            (Negotiation.version field)

                    true
                | "negotiation/choose" ->
                    for case in cases do
                        let spoken = ints (required "spoken" case)
                        let served = ints (required "served" case)

                        equal
                            expect
                            $"the version chosen from {spoken} and {served}"
                            (optionalInt "chosen" case)
                            (Negotiation.choose spoken served)

                    true
                | _ -> false
            | _ -> false
        with ex ->
            failures.Add $"raised: {ex.Message}"
            true

    {
        Ran = ran
        Failures = List.ofSeq failures
    }

/// The outcome of a role: every vector it runs, with what failed, and the number run.
type Outcome = {
    Results: (string * Ran) list
    Listed: int
}

/// Run every vector of the core profile whose roles include `role`.
let runRole (c: Corpus) (role: string) : Outcome = {
    Results = forRole c role |> List.map (fun v -> v.Id, run c v)
    Listed = listed c role
}

/// The number of vectors a role ran.
let ranCount (o: Outcome) : int =
    o.Results |> List.filter (fun (_, r) -> r.Ran) |> List.length

/// The cases for both roles, from a host: one per vector a role runs, and one that holds the count to the manifest's
/// and states the claim (section 8.7). With no corpus, one case, which fails and says where the corpus is looked for.
let cases (host: Host) : Case list =
    match load host with
    | Error why -> [ case "the corpus is present" (fun expect -> expect why false) ]
    | Ok c -> [
        for role in [ "caller"; "server" ] do
            let outcome = lazy (runRole c role)

            case $"{role}: every vector the manifest lists for the core profile ran"
            <| fun expect ->
                let o = outcome.Force()
                let ran = ranCount o

                expect $"{role} ran {ran} vectors; the manifest lists {o.Listed}" (ran = o.Listed)
                expect "the manifest lists no vectors" (o.Listed > 0)

                expect
                    $"the computed identity {c.Contract.Identity} is not the manifest's"
                    (Some(JStr c.Contract.Identity) = (required "contract" c.Manifest |> memberOf "identity"))

            for v in forRole c role do
                case $"{role}: {v.Id}"
                <| fun expect ->
                    match outcome.Force().Results |> List.tryFind (fun (id, _) -> id = v.Id) with
                    | Some(_, r) ->
                        expect $"no rule of the harness runs a {v.Family} {v.Kind} vector" r.Ran

                        for f in r.Failures do
                            expect f false
                    | None -> expect "the vector did not run" false
      ]
