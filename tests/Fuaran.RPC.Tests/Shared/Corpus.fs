// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The corpus harness (specification sections 8.4 to 8.6): read the manifest, run every core-profile vector whose
/// roles include the role, by its kind, through a subject, and fail when the number run is not the number the manifest
/// lists. A subject is what one role does on the wire (the runtime's codecs here; the client and the server core in the
/// conformance suite, which compiles this file too). The host supplies only what differs between .NET and JavaScript:
/// where the specification checkout is, reading a file's bytes, and reading bytes as UTF-8 that refuses a malformed
/// sequence.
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

/// A request as a role puts it on the wire: the route after the base, the header fields and the body.
type Sent = {
    Route: string
    Headers: (string * string) list
    Body: string
}

/// What one role does on the wire, as one host performs it: each operation the harness runs a vector through. `None`
/// is a direction the subject does not perform (section 8.6: a role runs at least the direction it performs, and a
/// host that has both directions runs both). A vector no direction of the subject runs is not run, and the count then
/// differs from the manifest's.
type Subject = {
    /// Write a request for these arguments, stated under this schema version (a caller).
    WriteRequest: (MethodDescriptor -> int -> Arguments -> Result<Sent, string>) option
    /// Read a request to this route, with these header fields and these body bytes (a server): the arguments, or the
    /// refusal answered.
    ReadRequest:
        (MethodDescriptor -> string -> (string * string) list -> byte[] -> Result<Arguments, DecodeError>) option
    /// Write a reply's body for this result (a server).
    WriteReply: (MethodDescriptor -> IdlValue -> Result<string, string>) option
    /// Read a 200 reply's body (a caller): the result, or the refusal.
    ReadReply: (MethodDescriptor -> string -> Result<IdlValue, DecodeError>) option
    /// Write an envelope (a server): its body and the status it is sent with, when it has one.
    WriteError: (CallError -> Result<string * int option, string>) option
    /// Read an error reply with this status and body (a caller): the envelope, or the refusal.
    ReadError: (int -> string -> Result<CallError, DecodeError>) option
    /// The version a `Fuaran-Rpc-Schema` field value states (a server).
    StatedVersion: (string -> int option) option
    /// The version a caller sends again, from what it speaks and what the envelope says is served (a caller).
    Choose: (int list -> int list -> int option) option
}

/// The runtime as its own subject, in both roles: the codecs every host builds on, with both directions of each
/// document.
let runtime (host: Host) : Subject = {
    WriteRequest =
        Some(fun d schema arguments ->
            Request.write d arguments
            |> Result.map (fun body -> {
                Route = MethodDescriptor.route d
                Headers = [ "Content-Type", "application/json"; Negotiation.Header, string schema ]
                Body = body
            }))
    ReadRequest = Some(fun d _ _ bytes -> decodeText host bytes |> Result.bind (Request.read d))
    WriteReply = Some Reply.write
    ReadReply = Some Reply.read
    WriteError = Some(fun e -> Envelope.write e |> Result.map (fun body -> body, CallError.defaultStatus e))
    ReadError = Some(fun _ text -> Envelope.read text)
    StatedVersion = Some Negotiation.version
    Choose = Some Negotiation.choose
}

/// The outcome of one vector: whether a rule of its kind ran, and what failed.
type Ran = { Ran: bool; Failures: string list }

/// Run one vector through a subject. `expect what holds` records a failure; a vector whose family and kind the subject
/// performs no direction of is not run, and the count then differs from the manifest's.
let run (subject: Subject) (c: Corpus) (v: Vector) : Ran =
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

    /// Text the subject is handed: the bytes as UTF-8, or the refusal of bytes that are not.
    let withText (f: string -> Result<'T, DecodeError>) : Result<'T, DecodeError> =
        decodeText host bytes |> Result.bind f

    let ran =
        try
            expect $"the file's digest is not the manifest's {v.Sha256}" (Hash.sha256HexOfBytes bytes = v.Sha256)

            match v.Family, v.Kind with
            | "contract", ("hash" | "accept") ->
                let identity = text "identity" entry

                match
                    decodeText host bytes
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
                let route = text "route" http
                let contentType = text "Content-Type" headers
                let stated = text Negotiation.Header headers

                let schema =
                    match required "schema" entry with
                    | JInt i -> i
                    | _ -> failwith "the manifest's 'schema' is not an integer"

                equal expect "route" route (MethodDescriptor.route d)
                equal expect "Content-Type" "application/json" contentType
                equal expect "the schema version the header states" (Some schema) (Negotiation.version stated)

                equal
                    expect
                    "what the server does at check 5"
                    (Ok schema)
                    (Negotiation.serve d.Method.Serves (Some schema))

                let normal = normalArguments d
                let fields = [ "Content-Type", contentType; Negotiation.Header, stated ]

                /// What the subject sends, held to the vector: the route, the two fields and the body.
                let sent (what: string) (expectedBody: byte[]) (s: Sent) =
                    equal expect $"{what}: the route" route s.Route

                    let field name =
                        s.Headers
                        |> List.filter (fun (n, _) ->
                            System.String.Equals(n, name, System.StringComparison.OrdinalIgnoreCase))
                        |> List.map snd

                    equal expect $"{what}: Content-Type" [ contentType ] (field "Content-Type")
                    equal expect $"{what}: {Negotiation.Header}" [ stated ] (field Negotiation.Header)
                    sameText what s.Body expectedBody

                let reencode (what: string) (back: Arguments) (expectedBody: byte[]) =
                    subject.WriteRequest
                    |> Option.iter (fun write -> ok what (write d schema back) |> Option.iter (sent what expectedBody))

                let readBack () =
                    subject.ReadRequest
                    |> Option.map (fun readRequest -> readRequest d route fields bytes)

                match v.Kind with
                | "round-trip" ->
                    let expected = arguments d (required "value" entry)

                    subject.WriteRequest
                    |> Option.iter (fun write ->
                        ok "encode the value" (write d schema expected)
                        |> Option.iter (sent "encode the value" bytes))

                    match readBack () with
                    | Some outcome ->
                        read "decode the file" outcome
                        |> Option.iter (fun back ->
                            equal expect "the decoded value" (normal expected) (normal back)
                            reencode "re-encode" back bytes)
                    | None -> ()

                    subject.WriteRequest.IsSome || subject.ReadRequest.IsSome
                | "accept" ->
                    let expected = arguments d (required "value" entry)

                    match readBack () with
                    | Some outcome ->
                        read "decode the file" outcome
                        |> Option.iter (fun back ->
                            equal expect "the decoded value" (normal expected) (normal back)
                            reencode "re-encode" back (canonicalBytes ()))

                        true
                    | None -> false
                | "reject" ->
                    match readBack () with
                    | Some outcome ->
                        refusal "decode the file" outcome
                        true
                    | None -> false
                | _ -> false
            | "reply", "round-trip" ->
                let d = methodOf ()

                match d.Method.Result with
                | Some t ->
                    let idl = d.Document.Declaration
                    let expected = value idl t (required "value" entry)

                    subject.WriteReply
                    |> Option.iter (fun write ->
                        ok "encode the value" (write d expected)
                        |> Option.iter (fun w -> sameText "encode the value" w bytes))

                    subject.ReadReply
                    |> Option.iter (fun readReply ->
                        read "decode the file" (withText (readReply d))
                        |> Option.iter (fun back ->
                            equal expect "the decoded value" (normal idl t expected) (normal idl t back)

                            subject.WriteReply
                            |> Option.iter (fun write ->
                                ok "re-encode" (write d back)
                                |> Option.iter (fun w -> sameText "re-encode" w bytes))))
                | None -> failures.Add $"{MethodDescriptor.name d} answers nothing, and a reply vector names it"

                subject.WriteReply.IsSome || subject.ReadReply.IsSome
            | "error", _ ->
                let status =
                    match memberOf "status" entry with
                    | Some(JInt s) -> Some s
                    | _ -> None

                let defaultStatus () =
                    status
                    |> Option.iter (fun s ->
                        let expected = callError (required "value" entry)
                        equal expect "the default status" (Some s) (CallError.defaultStatus expected))

                let write (what: string) (e: CallError) (expectedBody: byte[]) =
                    subject.WriteError
                    |> Option.iter (fun writeError ->
                        ok what (writeError e)
                        |> Option.iter (fun (body, sentWith) ->
                            sameText what body expectedBody

                            if status.IsSome then
                                equal expect $"{what}: the status" status sentWith))

                // A caller is handed the reply with the status a server sends the envelope with, or, for an envelope
                // only a caller constructs and for bytes no server writes, with 500.
                let readError () =
                    subject.ReadError
                    |> Option.map (fun readError -> withText (readError (defaultArg status 500)))

                match v.Kind with
                | "round-trip" ->
                    let expected = callError (required "value" entry)
                    write "encode the value" expected bytes

                    match readError () with
                    | Some outcome ->
                        read "decode the file" outcome
                        |> Option.iter (fun back ->
                            equal expect "the decoded value" expected back
                            write "re-encode" back bytes)
                    | None -> ()

                    defaultStatus ()
                    subject.WriteError.IsSome || subject.ReadError.IsSome
                | "accept" ->
                    let expected = callError (required "value" entry)

                    match readError () with
                    | Some outcome ->
                        read "decode the file" outcome
                        |> Option.iter (fun back ->
                            equal expect "the decoded value" expected back
                            write "re-encode" back (canonicalBytes ()))

                        defaultStatus ()
                        true
                    | None -> false
                | "reject" ->
                    match readError () with
                    | Some outcome ->
                        refusal "decode the file" outcome
                        true
                    | None -> false
                | _ -> false
            | "negotiation", "table" ->
                let cases =
                    match decodeText host bytes |> Result.bind (Decoder.parse ReadOptions.strict) with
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

                match v.Id, subject.StatedVersion, subject.Choose with
                | "negotiation/header", Some stated, _ ->
                    for case in cases do
                        let field = text "field" case

                        equal expect $"the version field \"{field}\" states" (optionalInt "version" case) (stated field)

                    true
                | "negotiation/choose", _, Some choose ->
                    for case in cases do
                        let spoken = ints (required "spoken" case)
                        let served = ints (required "served" case)

                        equal
                            expect
                            $"the version chosen from {spoken} and {served}"
                            (optionalInt "chosen" case)
                            (choose spoken served)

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

/// Run every vector of the core profile whose roles include `role`, through a subject.
let runRole (subject: Subject) (c: Corpus) (role: string) : Outcome = {
    Results = forRole c role |> List.map (fun v -> v.Id, run subject c v)
    Listed = listed c role
}

/// The number of vectors a role ran.
let ranCount (o: Outcome) : int =
    o.Results |> List.filter (fun (_, r) -> r.Ran) |> List.length

/// The cases for each role a host claims, each run through that role's subject: one per vector the role runs, and one
/// that holds the count to the manifest's and states the claim (section 8.7). With no corpus, one case, which fails
/// and says where the corpus is looked for.
let casesFor (host: Host) (roles: (string * Subject) list) : Case list =
    match load host with
    | Error why -> [ case "the corpus is present" (fun expect -> expect why false) ]
    | Ok c -> [
        for role, subject in roles do
            let outcome = lazy (runRole subject c role)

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
                        expect $"no direction of the subject runs a {v.Family} {v.Kind} vector" r.Ran

                        for f in r.Failures do
                            expect f false
                    | None -> expect "the vector did not run" false
      ]

/// The runtime's cases, in both roles.
let cases (host: Host) : Case list =
    casesFor host [ "caller", runtime host; "server", runtime host ]
