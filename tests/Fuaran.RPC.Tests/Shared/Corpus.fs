// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The corpus harness (specification sections 8.4 to 8.6): read the manifest, run every vector of a profile whose
/// roles include the role, by its kind, through a subject, and fail when the number run is not the number the manifest
/// lists. The core profile and the binary profile are run apart, each through its own subject, and counted apart. A subject is what one role does on the wire (the runtime's codecs here; the client and the server core in the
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

/// The profiles the runtime claims.
[<Literal>]
let Profile = "core"

[<Literal>]
let BinaryProfile = "binary"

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

/// The number of vectors the manifest lists for a profile and a role, counted from the manifest itself.
let listedIn (profile: string) (c: Corpus) (role: string) : int =
    match required "vectors" c.Manifest with
    | JArr xs ->
        xs
        |> List.filter (fun v -> text "profile" v = profile && List.contains role (strings "roles" v))
        |> List.length
    | _ -> 0

/// The vectors a role runs for a profile.
let forRoleIn (profile: string) (c: Corpus) (role: string) : Vector list =
    vectors c
    |> List.filter (fun v -> text "profile" v.Entry = profile && List.contains role (strings "roles" v.Entry))

/// The vectors a role runs for the core profile.
let forRole (c: Corpus) (role: string) : Vector list = forRoleIn Profile c role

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
    /// Write a reply's body for this result (a server): `Some` text, the body of a 200, or `None`, no document, for
    /// a method that declares nothing and so has no result (section 5.4).
    WriteReply: (MethodDescriptor -> IdlValue option -> Result<string option, string>) option
    /// Read a reply to a call that ran (a caller): `Some` body of a 200, or `None` for a 204. The result, `None` for a
    /// method that declares nothing, or the refusal (section 5.7).
    ReadReply: (MethodDescriptor -> string option -> Result<IdlValue option, DecodeError>) option
    /// Write an envelope (a server): its body and the status it is sent with, when it has one.
    WriteError: (CallError -> Result<string * int option, string>) option
    /// Read an error reply with this status and body (a caller): the envelope, or the refusal.
    ReadError: (int -> string -> Result<CallError, DecodeError>) option
    /// The version a `Fuaran-Rpc-Schema` field value states (a server).
    StatedVersion: (string -> int option) option
    /// The W3C Trace Context `traceparent` at version `00` a `traceparent` field value states (a server).
    StatedTraceparent: (string -> string option) option
    /// The version a caller sends again, from what it speaks and what the envelope says is served (a caller).
    Choose: (int list -> int list -> int option) option
}

/// A method bound at its declared result type in the harness's value model, as a generated binding binds it: a
/// reply is read and written by the runtime's `MethodBinding`, and `None` is the answer of a method that declares
/// nothing (section 5.4).
let resultBinding (d: MethodDescriptor) : MethodBinding<unit, IdlValue option> = {
    Method = d
    EncodeArguments = fun () -> JObj []
    DecodeArguments = fun _ -> Ok()
    Result =
        match d.Method.Result with
        | None -> ResultBinding.Nothing None
        | Some _ ->
            ResultBinding.Value(
                (fun result ->
                    // A value the type does not admit is written as one no reader takes, so `writeResult` refuses it.
                    match result |> Option.map (Reply.write d) with
                    | Some(Ok text) -> Decoder.parse ReadOptions.strict text |> Result.defaultValue (JStr "unwritable")
                    | _ -> JStr "unwritable"),
                (fun reply -> Reply.ofJson d reply |> Result.map Some)
            )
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
    WriteReply = Some(fun d result -> MethodBinding.writeResult (resultBinding d) result)
    ReadReply = Some(fun d body -> MethodBinding.readResult (resultBinding d) body)
    WriteError = Some(fun e -> Envelope.write e |> Result.map (fun body -> body, CallError.defaultStatus e))
    ReadError = Some(fun _ text -> Envelope.read text)
    StatedVersion = Some Negotiation.version
    StatedTraceparent = Some Trace.tryRead
    Choose = Some Negotiation.choose
}

/// A subject that performs nothing: what a harness of the binary profile hands the core rules.
let noSubject: Subject = {
    WriteRequest = None
    ReadRequest = None
    WriteReply = None
    ReadReply = None
    WriteError = None
    ReadError = None
    StatedVersion = None
    StatedTraceparent = None
    Choose = None
}

/// A request in the binary encoding as a role puts it on the wire (section 10.5).
type SentBinary = {
    Route: string
    Headers: (string * string) list
    Body: byte[]
}

/// What one role does on the wire in the binary encoding (section 10), as one host performs it. `None` is a
/// direction the subject does not perform.
type BinarySubject = {
    /// Write a request in the binary encoding for these arguments, stated under this schema version (a caller).
    WriteRequest: (MethodDescriptor -> int -> Arguments -> Result<SentBinary, string>) option
    /// Read a request in the binary encoding (a server): the arguments, or the refusal answered.
    ReadRequest:
        (MethodDescriptor -> string -> (string * string) list -> byte[] -> Result<Arguments, DecodeError>) option
    /// Write a reply's body in the binary encoding for this result (a server).
    WriteReply: (MethodDescriptor -> IdlValue -> Result<byte[], string>) option
    /// Read a 200 reply's body in the binary encoding (a caller): the result, or the refusal.
    ReadReply: (MethodDescriptor -> byte[] -> Result<IdlValue, DecodeError>) option
    /// The encoding a request is read and answered in, or the status it is refused with (a server): whether the
    /// profile is served, and the request's `Content-Type` and `Accept` fields when it carries them. The method is
    /// one that takes no argument and answers an `int`, for a subject that learns the answer by serving a request.
    Encoding: (MethodDescriptor -> bool -> string option -> string option -> Result<Encoding, int>) option
}

/// A subject that performs nothing in the binary encoding: what a harness of the core profile hands the binary
/// rules.
let noBinarySubject: BinarySubject = {
    WriteRequest = None
    ReadRequest = None
    WriteReply = None
    ReadReply = None
    Encoding = None
}

/// The runtime as its own subject in the binary encoding, in both roles.
let runtimeBinary: BinarySubject = {
    WriteRequest =
        Some(fun d schema arguments ->
            Request.writeBinary d arguments
            |> Result.map (fun body -> {
                Route = MethodDescriptor.route d
                Headers = [
                    "Content-Type", Encoding.mediaType Encoding.Binary
                    Negotiation.Header, string schema
                ]
                Body = body
            }))
    ReadRequest = Some(fun d _ _ bytes -> Request.readBinary d bytes)
    WriteReply = Some Reply.writeBinary
    ReadReply = Some Reply.readBinary
    Encoding =
        Some(fun _ serves contentType accept ->
            Negotiation.encoding serves (Option.toList contentType) (Option.toList accept))
}

/// The outcome of one vector: whether a rule of its kind ran, and what failed.
type Ran = { Ran: bool; Failures: string list }

let private hex (bytes: byte[]) : string =
    bytes |> Array.map (fun b -> (int b).ToString("x2")) |> String.concat ""

/// Run one vector through a subject: `subject` for a vector of the core profile's families, `binary` for a vector of
/// the binary profile's. `expect what holds` records a failure; a vector whose family and kind the subject performs
/// no direction of is not run, and the count then differs from the manifest's.
let run (subject: Subject) (binary: BinarySubject) (c: Corpus) (v: Vector) : Ran =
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

    let sameBytes (what: string) (written: byte[]) (expected: byte[]) =
        if not (bytesEqual written expected) then
            failures.Add $"{what}: wrote {hex written}, the corpus holds {hex expected}"

    let schemaOf () =
        match required "schema" entry with
        | JInt i -> i
        | _ -> failwith "the manifest's 'schema' is not an integer"

    /// The text a binary round-trip vector is paired with (section 8.4), held to the digest the manifest records.
    let pairedText () : byte[] =
        let json = required "json" entry
        let paired = bytesOf c (text "file" json)
        let digest = text "sha256" json
        expect $"the paired text's digest is not the manifest's {digest}" (Hash.sha256HexOfBytes paired = digest)
        paired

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
            | "contract", "reject" ->
                // A contract is refused whole, and the refusal does not cross the wire: the vector holds that the
                // document is refused, with no code or path to compare (section 3.6).
                match
                    decodeText host bytes
                    |> Result.mapError DecodeError.render
                    |> Result.bind (fun t -> ContractDocument.read t |> Result.mapError string)
                with
                | Ok document -> failures.Add $"the document reads, with identity {document.Identity}"
                | Error _ -> ()

                true
            | "request", "table" ->
                let cases =
                    match decodeText host bytes |> Result.bind (Decoder.parse ReadOptions.strict) with
                    | Ok(JArr cases) -> cases
                    | _ -> failwith "the table is not an array"

                expect "the table has no cases" (not cases.IsEmpty)

                let optionalText name case =
                    match memberOf name case with
                    | Some(JStr s) -> Some s
                    | None -> None
                    | Some _ -> failwith $"a case's '{name}' is not a string"

                match v.Id, subject.StatedTraceparent with
                | "request/traceparent", Some stated ->
                    for case in cases do
                        let field = text "field" case

                        equal
                            expect
                            $"the traceparent field \"{field}\" states"
                            (optionalText "traceparent" case)
                            (stated field)

                    true
                | _ -> false
            | "request", _ ->
                let d = methodOf ()

                let http = required "http" entry
                let headers = required "headers" http
                let route = text "route" http
                let contentType = text "Content-Type" headers
                let stated = text Negotiation.Header headers

                let schema = schemaOf ()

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
                let idl = d.Document.Declaration
                // `None` for a method that declares nothing: its reply is no document, and its file is empty (section
                // 5.4).
                let expected =
                    d.Method.Result |> Option.map (fun t -> value idl t (required "value" entry))

                let normalised (v: IdlValue option) =
                    match d.Method.Result, v with
                    | Some t, Some v -> Some(normal idl t v)
                    | _ -> v

                let written (what: string) (body: string option) =
                    sameText what (defaultArg body "") bytes

                    if d.Method.Result.IsNone then
                        expect $"{what}: wrote a document for a method that declares nothing" body.IsNone

                subject.WriteReply
                |> Option.iter (fun write ->
                    ok "encode the value" (write d expected)
                    |> Option.iter (written "encode the value"))

                subject.ReadReply
                |> Option.iter (fun readReply ->
                    // A caller reads the file as the body of a 200; the empty reply of a method that declares nothing
                    // also as a 204 (sections 5.7 and 8.6).
                    let reads = [
                        "the file as the body of a 200", withText (fun t -> readReply d (Some t))
                        if d.Method.Result.IsNone then
                            "a 204", readReply d None
                    ]

                    for what, outcome in reads do
                        read what outcome
                        |> Option.iter (fun back ->
                            equal expect $"{what}: the decoded value" (normalised expected) (normalised back)

                            subject.WriteReply
                            |> Option.iter (fun write ->
                                ok $"{what}: re-encode" (write d back)
                                |> Option.iter (written $"{what}: re-encode"))))

                subject.WriteReply.IsSome || subject.ReadReply.IsSome
            | "reply", "reject" ->
                let d = methodOf ()

                match subject.ReadReply with
                | Some readReply ->
                    // Read as the body of a 200; an empty file also as a 204, with the same refusal (section 8.6).
                    refusal "the file as the body of a 200" (withText (fun t -> readReply d (Some t)))

                    if bytes.Length = 0 then
                        refusal "a 204" (readReply d None)

                    true
                | None -> false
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

                let optionalText name case =
                    match memberOf name case with
                    | Some(JStr s) -> Some s
                    | None -> None
                    | Some _ -> failwith $"a case's '{name}' is not a string"

                match v.Id, subject.StatedVersion, subject.Choose with
                | "negotiation/encoding", _, _ ->
                    match binary.Encoding with
                    | Some encodingOf ->
                        let plain =
                            match
                                ContractDocument.methods c.Contract
                                |> List.tryFind (fun d ->
                                    d.Method.Shape = MethodShape.Call
                                    && d.Method.Arguments.IsEmpty
                                    && d.Method.Result = Some TInt)
                            with
                            | Some d -> d
                            | None -> failwith "the fixture contract has no call that takes nothing and answers an int"

                        for case in cases do
                            let serves = (required "serves" case = JBool true)
                            let contentType = optionalText "contentType" case
                            let accept = optionalText "accept" case

                            let expected =
                                match optionalText "encoding" case, optionalInt "status" case with
                                | Some "json", None -> Ok Encoding.Json
                                | Some "binary", None -> Ok Encoding.Binary
                                | None, Some status -> Error status
                                | _ -> failwith "a case states an encoding or a status"

                            equal
                                expect
                                $"the encoding of Content-Type {contentType} and Accept {accept}, the profile served: {serves}"
                                expected
                                (encodingOf plain serves contentType accept)

                        true
                    | None -> false
                | "negotiation/field-lines", Some stated, _ ->
                    // The line as it arrived: HTTP's layer removes the spaces and horizontal tabs after the colon and
                    // at the end, and nothing else (section 5.6); what is left is read as the field's value.
                    let prefix = Negotiation.Header + ":"

                    for case in cases do
                        let line = text "line" case

                        if not (line.StartsWith prefix) then
                            failwith $"the field line \"{line}\" is not one of {Negotiation.Header}"

                        let value = line.Substring(prefix.Length).Trim([| ' '; '\t' |])

                        equal
                            expect
                            $"the version the field line \"{line}\" states"
                            (optionalInt "version" case)
                            (stated value)

                    true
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
            | "binary", _ ->
                let d = methodOf ()
                let schema = schemaOf ()

                match text "document" entry with
                | "arguments" ->
                    let http = required "http" entry
                    let headers = required "headers" http
                    let route = text "route" http
                    let contentType = text "Content-Type" headers
                    let stated = text Negotiation.Header headers

                    equal expect "route" route (MethodDescriptor.route d)
                    equal expect "Content-Type" (Encoding.mediaType Encoding.Binary) contentType
                    equal expect "the schema version the header states" (Some schema) (Negotiation.version stated)

                    let normal = normalArguments d
                    let fields = [ "Content-Type", contentType; Negotiation.Header, stated ]

                    let sent (what: string) (s: SentBinary) =
                        equal expect $"{what}: the route" route s.Route

                        let field name =
                            s.Headers
                            |> List.filter (fun (n, _) ->
                                System.String.Equals(n, name, System.StringComparison.OrdinalIgnoreCase))
                            |> List.map snd

                        equal expect $"{what}: Content-Type" [ contentType ] (field "Content-Type")
                        equal expect $"{what}: {Negotiation.Header}" [ stated ] (field Negotiation.Header)
                        sameBytes what s.Body bytes

                    let write (what: string) (value: Arguments) =
                        binary.WriteRequest
                        |> Option.iter (fun write -> ok what (write d schema value) |> Option.iter (sent what))

                    match v.Kind with
                    | "round-trip" ->
                        let expected = arguments d (required "value" entry)
                        let paired = pairedText ()

                        // The value in both encodings (section 8.6): the text by the runtime, the bytes by the subject.
                        ok "encode the value as text" (Request.write d expected)
                        |> Option.iter (fun written -> sameText "the paired text" written paired)

                        write "encode the value" expected

                        binary.ReadRequest
                        |> Option.iter (fun readRequest ->
                            read "decode the file" (readRequest d route fields bytes)
                            |> Option.iter (fun back ->
                                equal expect "the decoded value" (normal expected) (normal back)

                                ok "write the text of what was read" (Request.write d back)
                                |> Option.iter (fun written -> sameText "the text of the binary file" written paired)

                                write "re-encode" back))

                        // The paired text, read by the runtime and written by the subject: the binary file.
                        if binary.WriteRequest.IsSome then
                            read "decode the paired text" (decodeText host paired |> Result.bind (Request.read d))
                            |> Option.iter (write "the binary document of the paired text")

                        binary.WriteRequest.IsSome || binary.ReadRequest.IsSome
                    | "reject" ->
                        match binary.ReadRequest with
                        | Some readRequest ->
                            refusal "decode the file" (readRequest d route fields bytes)
                            true
                        | None -> false
                    | _ -> false
                | "result" ->
                    match d.Method.Result with
                    | None ->
                        failures.Add $"{MethodDescriptor.name d} answers nothing, and a binary result vector names it"
                        true
                    | Some t ->
                        let idl = d.Document.Declaration

                        let write (what: string) (value: IdlValue) =
                            binary.WriteReply
                            |> Option.iter (fun write ->
                                ok what (write d value)
                                |> Option.iter (fun written -> sameBytes what written bytes))

                        match v.Kind with
                        | "round-trip" ->
                            let expected = value idl t (required "value" entry)
                            let paired = pairedText ()

                            ok "encode the value as text" (Reply.write d expected)
                            |> Option.iter (fun written -> sameText "the paired text" written paired)

                            write "encode the value" expected

                            binary.ReadReply
                            |> Option.iter (fun readReply ->
                                read "decode the file" (readReply d bytes)
                                |> Option.iter (fun back ->
                                    equal expect "the decoded value" (normal idl t expected) (normal idl t back)

                                    ok "write the text of what was read" (Reply.write d back)
                                    |> Option.iter (fun written ->
                                        sameText "the text of the binary file" written paired)

                                    write "re-encode" back))

                            if binary.WriteReply.IsSome then
                                read "decode the paired text" (decodeText host paired |> Result.bind (Reply.read d))
                                |> Option.iter (write "the binary document of the paired text")

                            binary.WriteReply.IsSome || binary.ReadReply.IsSome
                        | "reject" ->
                            match binary.ReadReply with
                            | Some readReply ->
                                refusal "decode the file" (readReply d bytes)
                                true
                            | None -> false
                        | _ -> false
                | other -> failwith $"a binary vector's document is 'arguments' or 'result', not '{other}'"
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

/// Run every vector of a profile whose roles include `role`, each through `run`.
let private runRole (profile: string) (run: Corpus -> Vector -> Ran) (c: Corpus) (role: string) : Outcome = {
    Results = forRoleIn profile c role |> List.map (fun v -> v.Id, run c v)
    Listed = listedIn profile c role
}

/// The number of vectors a role ran.
let ranCount (o: Outcome) : int =
    o.Results |> List.filter (fun (_, r) -> r.Ran) |> List.length

/// The cases of a profile for each role a host claims, each run through that role's rules: one per vector the role
/// runs, and one that holds the count to the manifest's and states the claim (section 8.7). With no corpus, one case,
/// which fails and says where the corpus is looked for.
let private casesIn (profile: string) (host: Host) (roles: (string * (Corpus -> Vector -> Ran)) list) : Case list =
    match load host with
    | Error why -> [ case "the corpus is present" (fun expect -> expect why false) ]
    | Ok c -> [
        for role, run in roles do
            let outcome = lazy (runRole profile run c role)

            case $"{role}: every vector the manifest lists for the {profile} profile ran"
            <| fun expect ->
                let o = outcome.Force()
                let ran = ranCount o

                expect $"{role} ran {ran} vectors; the manifest lists {o.Listed}" (ran = o.Listed)
                expect "the manifest lists no vectors" (o.Listed > 0)

                expect
                    $"the computed identity {c.Contract.Identity} is not the manifest's"
                    (Some(JStr c.Contract.Identity) = (required "contract" c.Manifest |> memberOf "identity"))

            for v in forRoleIn profile c role do
                case $"{role}: {v.Id}"
                <| fun expect ->
                    match outcome.Force().Results |> List.tryFind (fun (id, _) -> id = v.Id) with
                    | Some(_, r) ->
                        expect $"no direction of the subject runs a {v.Family} {v.Kind} vector" r.Ran

                        for f in r.Failures do
                            expect f false
                    | None -> expect "the vector did not run" false
      ]

/// The core profile's cases for each role a host claims, each run through that role's subject.
let casesFor (host: Host) (roles: (string * Subject) list) : Case list =
    casesIn Profile host [ for role, subject in roles -> role, run subject noBinarySubject ]

/// The binary profile's cases for each role a host claims, each run through that role's subject.
let binaryCasesFor (host: Host) (roles: (string * BinarySubject) list) : Case list =
    casesIn BinaryProfile host [ for role, subject in roles -> role, run noSubject subject ]

/// The runtime's cases, in both roles: the core profile, then the binary profile.
let cases (host: Host) : Case list =
    let core = casesFor host [ "caller", runtime host; "server", runtime host ]

    match load host with
    | Ok _ -> core @ binaryCasesFor host [ "caller", runtimeBinary; "server", runtimeBinary ]
    | Error _ -> core

// ---- the further profiles: batching, streaming and jobs (sections 11 to 13) ----

/// The profiles of sections 11 to 13, each run apart and counted apart.
let FurtherProfiles = [ "batching"; "streaming"; "jobs" ]

/// One call of a batch as the harness holds it: the method's name, the version, the arguments read at the method,
/// and the key.
type HeldCall = string * int * Arguments * string option

/// What one role does on the wire in the further profiles, as one host performs it. `None` is a direction the subject
/// does not perform.
type ProfileSubject = {
    /// Write a batch of these calls, each under its version with its key (a caller): the request it sends.
    WriteBatch: ((MethodDescriptor * int * Arguments * string option) list -> Result<Sent, string>) option
    /// Read a batch (a server): each call, or the refusal of the batch.
    ReadBatch: (byte[] -> Result<HeldCall list, DecodeError>) option
    /// How a server answers one call of a batch it has read, by its method's name, its version and its arguments
    /// document (a server): the arguments it runs the call with, or the envelope it answers instead.
    AnswerCall: (string -> int -> JVal -> Result<Arguments, CallError>) option
    /// Write the batch reply to calls of these methods (a server).
    WriteReplies: (MethodDescriptor list -> Result<IdlValue option, CallError> list -> Result<string, string>) option
    /// Read a batch reply to calls of these methods (a caller): each call's reply, or the first refusal, at its path
    /// from the root of the batch reply.
    ReadReplies:
        (MethodDescriptor list -> byte[] -> Result<Result<IdlValue option, CallError> list, DecodeError>) option
    /// Write the body of a stream of a method of shape `stream` (a server).
    WriteStream: (MethodDescriptor -> Frame<IdlValue> list -> Result<byte[], string>) option
    /// Read the body of a stream (a caller): every frame, or the first refusal.
    ReadStream: (MethodDescriptor -> byte[] -> Result<Frame<IdlValue> list, DecodeError>) option
    /// Write the body of the watch of a job of a method of shape `job` (a server).
    WriteWatch: (MethodDescriptor -> Frame<Job<IdlValue option>> list -> Result<byte[], string>) option
    /// Read the body of a watch (a caller).
    ReadWatch: (MethodDescriptor -> byte[] -> Result<Frame<Job<IdlValue option>> list, DecodeError>) option
    /// Write a job document (a server).
    WriteJob: (MethodDescriptor -> Job<IdlValue option> -> Result<string, string>) option
    /// Read a job document (a caller).
    ReadJob: (MethodDescriptor -> byte[] -> Result<Job<IdlValue option>, DecodeError>) option
    /// Write the handle document a watch sends (a caller).
    WriteHandle: (string -> Result<string, string>) option
    /// Read a handle document (a server).
    ReadHandle: (byte[] -> Result<string, DecodeError>) option
}

/// A subject that performs nothing in the further profiles.
let noProfileSubject: ProfileSubject = {
    WriteBatch = None
    ReadBatch = None
    AnswerCall = None
    WriteReplies = None
    ReadReplies = None
    WriteStream = None
    ReadStream = None
    WriteWatch = None
    ReadWatch = None
    WriteJob = None
    ReadJob = None
    WriteHandle = None
    ReadHandle = None
}

/// The method a name names in a contract document.
let methodNamed (document: ContractDocument) (name: string) : MethodDescriptor =
    match name.Split('.') with
    | [| contract; methodId |] ->
        match ContractDocument.tryMethod document contract methodId with
        | Some d -> d
        | None -> failwith $"the contract has no method {name}"
    | _ -> failwith $"{name} is not a method name"

let private canonicalText (j: JVal) : string = Canonical.write Rendering.CrossHost j

/// A result's canonical text read back at its method's type.
let resultValue (d: MethodDescriptor) (text: string) : Result<IdlValue, DecodeError> = Reply.read d text

/// A result's canonical text at its method's type, from a value.
let resultText (d: MethodDescriptor) (v: IdlValue) : Result<string, string> = Reply.write d v

/// A frame's item at a method's result type, as the runtime's codecs carry it.
let private itemValue (d: MethodDescriptor) (j: JVal) : Result<IdlValue, DecodeError> =
    Stream.items d j |> Result.bind (resultValue d)

/// A job whose result is a value, from one whose result is its canonical text.
let jobValue (d: MethodDescriptor) (job: Job<string option>) : Result<Job<IdlValue option>, DecodeError> =
    match job.State with
    | JobState.Succeeded(Some text) ->
        resultValue d text
        |> Result.map (fun v -> {
            Handle = job.Handle
            State = JobState.Succeeded(Some v)
        })
    | JobState.Succeeded None ->
        Ok {
            Handle = job.Handle
            State = JobState.Succeeded None
        }
    | JobState.Queued ->
        Ok {
            Handle = job.Handle
            State = JobState.Queued
        }
    | JobState.Running p ->
        Ok {
            Handle = job.Handle
            State = JobState.Running p
        }
    | JobState.Failed e ->
        Ok {
            Handle = job.Handle
            State = JobState.Failed e
        }

/// A job whose result is its canonical text, from one whose result is a value.
let jobText (d: MethodDescriptor) (job: Job<IdlValue option>) : Result<Job<string option>, string> =
    match job.State with
    | JobState.Succeeded(Some v) ->
        resultText d v
        |> Result.map (fun text -> {
            Handle = job.Handle
            State = JobState.Succeeded(Some text)
        })
    | JobState.Succeeded None ->
        Ok {
            Handle = job.Handle
            State = JobState.Succeeded None
        }
    | JobState.Queued ->
        Ok {
            Handle = job.Handle
            State = JobState.Queued
        }
    | JobState.Running p ->
        Ok {
            Handle = job.Handle
            State = JobState.Running p
        }
    | JobState.Failed e ->
        Ok {
            Handle = job.Handle
            State = JobState.Failed e
        }

let private allOk (results: Result<'T, 'E> list) : Result<'T list, 'E> =
    List.foldBack (fun r acc -> acc |> Result.bind (fun xs -> r |> Result.map (fun x -> x :: xs))) results (Ok [])

/// The runtime as its own subject in the further profiles, in both roles, over the methods of `document`: the codecs
/// every host builds on, and the rule of section 11.3 by which a server answers a call of a batch.
let runtimeProfiles (document: ContractDocument) : ProfileSubject =
    let call (d: MethodDescriptor, schema: int, args: Arguments, key: string option) : Result<BatchCall, string> =
        Request.write d args
        |> Result.bind (fun text ->
            Decoder.parse ReadOptions.strict text
            |> Result.mapError DecodeError.render
            |> Result.map (fun j -> {
                Method = MethodDescriptor.name d
                Schema = schema
                Arguments = j
                Key = key
            }))

    let reply (d: MethodDescriptor) (r: Result<IdlValue option, CallError>) : Result<CallReply, string> =
        match r with
        | Ok(Some v) -> resultText d v |> Result.map (Some >> Ok)
        | Ok None -> Ok(Ok None)
        | Error e -> Ok(Error e)

    let frame (write: 'V -> Result<JVal, string>) (frames: Frame<'V> list) : Result<byte[], string> =
        frames
        |> List.mapi (fun position f ->
            match f with
            | Frame.Item v -> write v |> Result.bind (fun j -> Stream.writeFrame position (Frame.Item j))
            | Frame.End -> Stream.writeFrame position Frame.End
            | Frame.Failed e -> Stream.writeFrame position (Frame.Failed e))
        |> allOk
        |> Result.map Array.concat

    {
        WriteBatch =
            Some(fun calls ->
                calls
                |> List.map call
                |> allOk
                |> Result.bind Batch.write
                |> Result.map (fun body -> {
                    Route = Batch.Route
                    Headers = [ "Content-Type", "application/json" ]
                    Body = body
                }))
        ReadBatch =
            Some(fun bytes ->
                match Utf8.decode bytes with
                | None -> Error(DecodeError.make DecodeCode.InvalidJson "UTF-8 text" "the bytes are not UTF-8")
                | Some text ->
                    Batch.read text
                    |> Result.bind (fun calls ->
                        calls
                        |> List.mapi (fun i c ->
                            ContractDocument.methods document
                            |> List.tryFind (fun d -> MethodDescriptor.name d = c.Method)
                            |> Option.map (fun d ->
                                Request.ofJson d c.Arguments
                                |> Result.map (fun args -> c.Method, c.Schema, args, c.Key)
                                |> Result.mapError (fun e -> {
                                    e with
                                        Path =
                                            [
                                                PathSegment.Key "calls"
                                                PathSegment.Index i
                                                PathSegment.Key "arguments"
                                            ]
                                            @ e.Path
                                }))
                            |> Option.defaultWith (fun () ->
                                Error(DecodeError.make DecodeCode.SchemaFault "a method of the contract" c.Method)))
                        |> allOk))
        AnswerCall =
            Some(fun name schema args ->
                match
                    ContractDocument.methods document
                    |> List.tryFind (fun d -> MethodDescriptor.name d = name && d.Method.Shape = MethodShape.Call)
                with
                | None -> Error(CallError.Refused(RefusalReason.UnknownMethod, ""))
                | Some d ->
                    Negotiation.serve d.Method.Serves (Some schema)
                    |> Result.bind (fun _ ->
                        Request.ofJson d args
                        |> Result.mapError (fun e -> CallError.Decode(DecodeSubject.Arguments, [ e ]))))
        WriteReplies =
            Some(fun methods replies -> List.map2 reply methods replies |> allOk |> Result.bind Batch.writeReplies)
        ReadReplies =
            Some(fun methods bytes ->
                match Utf8.decode bytes with
                | None -> Error(DecodeError.make DecodeCode.InvalidJson "UTF-8 text" "the bytes are not UTF-8")
                | Some text ->
                    Batch.readReplies methods text
                    |> Result.bind (fun replies ->
                        List.map2
                            (fun d (r: CallReply) ->
                                match r with
                                | Ok(Some text) -> resultValue d text |> Result.map (Some >> Ok)
                                | Ok None -> Ok(Ok None)
                                | Error e -> Ok(Error e))
                            methods
                            replies
                        |> allOk))
        WriteStream = Some(fun d frames -> frame (fun v -> resultText d v |> Result.bind Stream.itemValue) frames)
        ReadStream = Some(fun d bytes -> Stream.read (itemValue d) bytes)
        WriteWatch = Some(fun d frames -> frame (fun job -> jobText d job |> Result.bind (Job.toJson d)) frames)
        ReadWatch = Some(fun d bytes -> Stream.read (fun j -> Job.ofJson d j |> Result.bind (jobValue d)) bytes)
        WriteJob = Some(fun d job -> jobText d job |> Result.bind (Job.write d))
        ReadJob =
            Some(fun d bytes ->
                match Utf8.decode bytes with
                | None -> Error(DecodeError.make DecodeCode.InvalidJson "UTF-8 text" "the bytes are not UTF-8")
                | Some text -> Job.read d text |> Result.bind (jobValue d))
        WriteHandle = Some Job.writeHandle
        ReadHandle =
            Some(fun bytes ->
                match Utf8.decode bytes with
                | None -> Error(DecodeError.make DecodeCode.InvalidJson "UTF-8 text" "the bytes are not UTF-8")
                | Some text -> Job.readHandle text)
    }

/// An envelope with its sentences left free (section 8.6): the case and every member but a message, and of each
/// refusal its code and path.
let freeSentences (e: CallError) : CallError =
    match e with
    | CallError.Refused(reason, _) -> CallError.Refused(reason, "")
    | CallError.Decode(subject, errors) ->
        CallError.Decode(subject, errors |> List.map (fun d -> { d with Expected = ""; Message = "" }))
    | CallError.Rejected(category, _) -> CallError.Rejected(category, "")
    | CallError.Transport(_, status) -> CallError.Transport("", status)
    | CallError.Declined _ -> CallError.Declined ""
    | other -> other

/// Run one vector of the further profiles through a subject.
let runProfiles (p: ProfileSubject) (c: Corpus) (v: Vector) : Ran =
    let failures = ResizeArray<string>()

    let expect (what: string) (holds: bool) =
        if not holds then
            failures.Add what

    let entry = v.Entry
    let bytes = bytesOf c v.File
    let host = c.Host
    let idl = c.Contract.Declaration

    let sameBytes (what: string) (written: byte[]) =
        if not (bytesEqual written bytes) then
            let shown (b: byte[]) =
                host.Utf8 b |> Option.defaultValue (hex b)

            failures.Add $"{what}: wrote {shown written}, the corpus holds {shown bytes}"

    let refusal (what: string) (outcome: Result<'T, DecodeError>) =
        match outcome with
        | Ok _ -> failures.Add $"{what}: the decode succeeded"
        | Error e ->
            let expected = required "expected" entry
            let written = DecodeError.toJson e

            expect
                $"{what}: refused {canonicalText written}, expected {canonicalText expected}"
                (memberOf "code" written = memberOf "code" expected
                 && memberOf "path" written = memberOf "path" expected)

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

    let methodOf () =
        methodNamed c.Contract (text "method" entry)

    let cases (j: JVal) : (string * JVal) list =
        match j with
        | JArr items ->
            items
            |> List.map (fun i ->
                match required "case" i with
                | JStr t -> t, required "fields" i
                | _ -> failwith "a case is named by a string")
        | _ -> failwith "the notation of frames is an array"

    let resultOf (d: MethodDescriptor) (j: JVal) : IdlValue =
        match d.Method.Result with
        | Some t -> value idl t j
        | None -> failwith $"{MethodDescriptor.name d} answers nothing"

    let normalResult (d: MethodDescriptor) (v: IdlValue) : IdlValue =
        match d.Method.Result with
        | Some t -> normal idl t v
        | None -> v

    let jobOf (d: MethodDescriptor) (j: JVal) : Job<IdlValue option> =
        let t, fs =
            match required "case" j with
            | JStr t -> t, required "fields" j
            | _ -> failwith "a job's state is named by a string"

        let handle =
            match required "handle" fs with
            | JStr h -> h
            | _ -> failwith "a handle is a string"

        let state =
            match t with
            | "queued" -> JobState.Queued
            | "running" ->
                JobState.Running(
                    memberOf "progress" fs
                    |> Option.map (fun p ->
                        match p with
                        | JFloat f -> f
                        | JInt i -> float i
                        | _ -> failwith "a progress is a number")
                )
            | "succeeded" ->
                JobState.Succeeded(
                    match d.Method.Result with
                    | Some _ -> Some(resultOf d (required "result" fs))
                    | None -> None
                )
            | "failed" -> JobState.Failed(callError (required "error" fs))
            | other -> failwith $"no job state '{other}'"

        { Handle = handle; State = state }

    let normalJob (d: MethodDescriptor) (job: Job<IdlValue option>) : Job<IdlValue option> =
        match job.State with
        | JobState.Succeeded(Some v) -> {
            job with
                State = JobState.Succeeded(Some(normalResult d v))
          }
        | _ -> job

    let framesOf (item: JVal -> 'V) (j: JVal) : Frame<'V> list =
        cases j
        |> List.map (fun (t, fs) ->
            match t with
            | "item" -> Frame.Item(item (required "value" fs))
            | "end" -> Frame.End
            | "error" -> Frame.Failed(callError (required "error" fs))
            | other -> failwith $"no frame '{other}'")

    let normalFrames (normalItem: 'V -> 'V) (frames: Frame<'V> list) : Frame<'V> list =
        frames
        |> List.map (fun f ->
            match f with
            | Frame.Item v -> Frame.Item(normalItem v)
            | other -> other)

    /// A round trip through a writer and a reader: the value written is the file, the file reads as the value,
    /// and what was read writes the file again.
    let roundTrip
        (write: ('V -> Result<byte[], string>) option)
        (readBytes: (byte[] -> Result<'V, DecodeError>) option)
        (normalise: 'V -> 'V)
        (expected: 'V)
        : bool =
        write
        |> Option.iter (fun w -> ok "encode the value" (w expected) |> Option.iter (sameBytes "encode the value"))

        readBytes
        |> Option.iter (fun r ->
            read "decode the file" (r bytes)
            |> Option.iter (fun back ->
                equal expect "the decoded value" (normalise expected) (normalise back)

                write
                |> Option.iter (fun w -> ok "re-encode" (w back) |> Option.iter (sameBytes "re-encode"))))

        write.IsSome || readBytes.IsSome

    let rejected (readBytes: (byte[] -> Result<'V, DecodeError>) option) : bool =
        match readBytes with
        | Some r ->
            refusal "decode the file" (r bytes)
            true
        | None -> false

    let ran =
        try
            expect $"the file's digest is not the manifest's {v.Sha256}" (Hash.sha256HexOfBytes bytes = v.Sha256)

            match v.Family, v.Kind, memberOf "document" entry with
            | "batch", "table", _ ->
                match p.AnswerCall with
                | None -> false
                | Some answer ->
                    let table =
                        match decodeText host bytes |> Result.bind (Decoder.parse ReadOptions.strict) with
                        | Ok(JArr rows) -> rows
                        | _ -> failwith "the table is not an array"

                    expect "the table has no cases" (not table.IsEmpty)

                    for row in table do
                        let call = required "call" row
                        let name = text "method" call

                        let schema =
                            match required "schema" call with
                            | JInt i -> i
                            | _ -> failwith "a schema is an integer"

                        let answered = answer name schema (required "arguments" call)

                        match memberOf "arguments" row, memberOf "error" row, answered with
                        | Some expected, None, Ok back ->
                            let d = methodNamed c.Contract name

                            equal
                                expect
                                $"the arguments {name} runs with"
                                (normalArguments d (arguments d expected))
                                (normalArguments d back)
                        | None, Some expected, Error e ->
                            equal
                                expect
                                $"the envelope {name} is answered with"
                                (freeSentences (callError expected))
                                (freeSentences e)
                        | _, _, outcome ->
                            failures.Add $"{name}: answered {outcome}, the table says {canonicalText row}"

                    true
            | "batch", kind, Some(JStr "batch") ->
                let calls () =
                    match required "calls" (required "value" entry) with
                    | JArr items ->
                        items
                        |> List.map (fun i ->
                            let d = methodNamed c.Contract (text "method" i)

                            let schema =
                                match required "schema" i with
                                | JInt s -> s
                                | _ -> failwith "a schema is an integer"

                            let key =
                                match memberOf "key" i with
                                | Some(JStr k) -> Some k
                                | _ -> None

                            d, schema, arguments d (required "arguments" i), key)
                    | _ -> failwith "a batch's calls are an array"

                let held (calls: (MethodDescriptor * int * Arguments * string option) list) : HeldCall list =
                    calls
                    |> List.map (fun (d, schema, args, key) ->
                        MethodDescriptor.name d, schema, normalArguments d args, key)

                let normalHeld (calls: HeldCall list) : HeldCall list =
                    calls
                    |> List.map (fun (name, schema, args, key) ->
                        name, schema, normalArguments (methodNamed c.Contract name) args, key)

                let write =
                    p.WriteBatch
                    |> Option.map (fun w (calls: HeldCall list) ->
                        calls
                        |> List.map (fun (name, schema, args, key) -> methodNamed c.Contract name, schema, args, key)
                        |> w
                        |> Result.map (fun sent ->
                            expect $"the batch is sent to {sent.Route}" (sent.Route = Batch.Route)
                            Hash.utf8Bytes sent.Body))

                match kind with
                | "round-trip" -> roundTrip write p.ReadBatch normalHeld (held (calls ()))
                | "reject" -> rejected p.ReadBatch
                | _ -> false
            | "batch", kind, Some(JStr "replies") ->
                let methods =
                    match required "methods" entry with
                    | JArr names ->
                        names
                        |> List.map (fun n ->
                            match n with
                            | JStr name -> methodNamed c.Contract name
                            | _ -> failwith "a method is named by a string")
                    | _ -> failwith "'methods' is an array"

                let normalReplies (replies: Result<IdlValue option, CallError> list) =
                    List.map2
                        (fun d (r: Result<IdlValue option, CallError>) ->
                            match r with
                            | Ok(Some v) -> Ok(Some(normalResult d v))
                            | other -> other)
                        methods
                        replies

                match kind with
                | "round-trip" ->
                    let expected =
                        List.map2
                            (fun d (t, fs) ->
                                match t with
                                | "result" -> Ok(Some(resultOf d (required "value" fs)))
                                | "done" -> Ok None
                                | _ -> Error(callError (required "error" fs)))
                            methods
                            (cases (required "replies" (required "value" entry)))

                    roundTrip
                        (p.WriteReplies
                         |> Option.map (fun w replies -> w methods replies |> Result.map Hash.utf8Bytes))
                        (p.ReadReplies |> Option.map (fun r -> r methods))
                        normalReplies
                        expected
                | "reject" -> rejected (p.ReadReplies |> Option.map (fun r -> r methods))
                | _ -> false
            | "stream", kind, Some(JStr "stream") ->
                let d = methodOf ()

                match kind with
                | "round-trip" ->
                    roundTrip
                        (p.WriteStream |> Option.map (fun w -> w d))
                        (p.ReadStream |> Option.map (fun r -> r d))
                        (normalFrames (normalResult d))
                        (framesOf (resultOf d) (required "value" entry))
                | "reject" -> rejected (p.ReadStream |> Option.map (fun r -> r d))
                | _ -> false
            | "stream", kind, Some(JStr "watch") ->
                let d = methodOf ()

                match kind with
                | "round-trip" ->
                    roundTrip
                        (p.WriteWatch |> Option.map (fun w -> w d))
                        (p.ReadWatch |> Option.map (fun r -> r d))
                        (normalFrames (normalJob d))
                        (framesOf (jobOf d) (required "value" entry))
                | "reject" -> rejected (p.ReadWatch |> Option.map (fun r -> r d))
                | _ -> false
            | "job", kind, Some(JStr "job") ->
                let d = methodOf ()

                match kind with
                | "round-trip" ->
                    roundTrip
                        (p.WriteJob |> Option.map (fun w job -> w d job |> Result.map Hash.utf8Bytes))
                        (p.ReadJob |> Option.map (fun r -> r d))
                        (normalJob d)
                        (jobOf d (required "value" entry))
                | "reject" -> rejected (p.ReadJob |> Option.map (fun r -> r d))
                | _ -> false
            | "job", kind, Some(JStr "handle") ->
                match kind with
                | "round-trip" ->
                    let handle = text "handle" (required "value" entry)

                    roundTrip
                        (p.WriteHandle |> Option.map (fun w h -> w h |> Result.map Hash.utf8Bytes))
                        p.ReadHandle
                        id
                        handle
                | "reject" -> rejected p.ReadHandle
                | _ -> false
            | _ -> false
        with ex ->
            failures.Add $"raised: {ex.Message}"
            true

    {
        Ran = ran
        Failures = List.ofSeq failures
    }

/// The cases of the further profiles for each role a host claims: each profile run and counted apart.
let profileCasesFor (host: Host) (roles: (string * ProfileSubject) list) : Case list =
    FurtherProfiles
    |> List.collect (fun profile -> casesIn profile host [ for role, subject in roles -> role, runProfiles subject ])

/// The cases of the further profiles for each role a host claims, its subject built over the fixture contract.
/// With no corpus, the one case that says where it is looked for.
let profileCasesOver (host: Host) (roles: (string * (ContractDocument -> ProfileSubject)) list) : Case list =
    match load host with
    | Error why -> [ case "the corpus is present" (fun expect -> expect why false) ]
    | Ok c -> profileCasesFor host [ for role, subject in roles -> role, subject c.Contract ]

/// The runtime's cases in the further profiles, in both roles.
let profileCases (host: Host) : Case list =
    profileCasesOver host [ "caller", runtimeProfiles; "server", runtimeProfiles ]
