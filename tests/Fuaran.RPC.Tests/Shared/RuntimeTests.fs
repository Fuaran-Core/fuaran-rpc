// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The rules the corpus does not hold a vector for: a carriage return is white space (section 2.6), an escape of an
/// unpaired surrogate reads as U+FFFD and a string holding one is never written (section 2.4); and the runtime's own
/// choices, which DECISIONS.md records.
module Fuaran.RPC.Tests.RuntimeTests

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.Policy
open Fuaran.RPC
open Fuaran.RPC.Program
open Fuaran.RPC.Tests.Check

let private replacement = string (char 0xFFFD)

#if FABLE_COMPILER
let private startTimer () : unit -> int64 =
    let started = System.DateTime.UtcNow
    fun () -> int64 (System.DateTime.UtcNow - started).TotalMilliseconds
#else
let private startTimer () : unit -> int64 =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    fun () -> sw.ElapsedMilliseconds
#endif

/// The cases that need no corpus.
let cases: Case list = [
    case "a carriage return is white space between tokens"
    <| fun expect ->
        equal expect "an envelope" (Ok CallError.Cancelled) (Envelope.read "\r\n{\r\"$type\"\r:\r\"cancelled\"\r}\r")

        equal
            expect
            "beside a line feed and a tab"
            (Ok(CallError.Declined "x"))
            (Envelope.read "{\t\"message\" :\r\n \"x\",\r\n\"$type\":\"declined\"}")

    case "an escape of an unpaired surrogate reads as U+FFFD"
    <| fun expect ->
        equal
            expect
            "a lone high surrogate"
            (Ok(CallError.Declined replacement))
            (Envelope.read """{"$type":"declined","message":"\ud800"}""")

        equal
            expect
            "a lone low surrogate inside text"
            (Ok(CallError.Declined("a" + replacement + "b")))
            (Envelope.read """{"$type":"declined","message":"a\udc00b"}""")

        equal
            expect
            "a pair, which is one character"
            (Ok(CallError.Declined "\U0001F600"))
            (Envelope.read """{"$type":"declined","message":"\ud83d\ude00"}""")

    case "a string holding an unpaired surrogate is never written"
    <| fun expect ->
        let lone = string (char 0xD800)

        match Envelope.write (CallError.Declined lone) with
        | Ok w -> expect $"wrote {w}" false
        | Error _ -> ()

    case "an envelope the reader would refuse is never written"
    <| fun expect ->
        for e in
            [
                CallError.Rejected(Category.RateLimit 0, "")
                CallError.VersionUnsupported(None, [])
                CallError.VersionUnsupported(Some 0, [ 1 ])
                CallError.VersionUnsupported(None, [ 2; 1 ])
                CallError.Transport("", Some 99)
                CallError.Transport("", Some 600)
                CallError.Decode(DecodeSubject.Arguments, [])
            ] do
            match Envelope.write e with
            | Ok w -> expect $"{e} was written as {w}" false
            | Error _ -> ()

    case "the canonical envelope sorts members by UTF-16 code unit and omits what is absent"
    <| fun expect ->
        equal
            expect
            "transport"
            (Ok """{"$type":"transport","message":"m"}""")
            (Envelope.write (CallError.Transport("m", None)))

        equal
            expect
            "versionUnsupported"
            (Ok """{"$type":"versionUnsupported","served":[1,2]}""")
            (Envelope.write (CallError.VersionUnsupported(None, [ 1; 2 ])))

    case "the error of any reply, whatever its result type"
    <| fun expect ->
        let ofInt: Result<int, CallError> = Error CallError.Cancelled
        let ofText: Result<string, CallError> = Ok "x"
        equal expect "an error" (Some CallError.Cancelled) (CallError.ofReply ofInt)
        equal expect "a result" None (CallError.ofReply ofText)

    case "the default status of a refusal too large to read is 413, and a reply's decode has none"
    <| fun expect ->
        let tooLarge =
            DecodeError.make DecodeCode.LimitExceeded "a body within the host's limit" "too large"

        let deep =
            DecodeError.make DecodeCode.LimitExceeded "less nesting" "too deep"
            |> DecodeError.under (PathSegment.Key "id")

        equal
            expect
            "at the empty path"
            (Some 413)
            (CallError.defaultStatus (CallError.Decode(DecodeSubject.Arguments, [ tooLarge ])))

        equal
            expect
            "below it"
            (Some 400)
            (CallError.defaultStatus (CallError.Decode(DecodeSubject.Arguments, [ deep ])))

        equal expect "a reply" None (CallError.defaultStatus (CallError.Decode(DecodeSubject.Reply, [ tooLarge ])))

    case "a version field states a version only as decimal digits from 1 to 2147483647"
    <| fun expect ->
        for field, version in
            [
                "1", Some 1
                "2147483647", Some 2147483647
                "2147483648", None
                "9999999999", None
                "10000000000", None
                "00", None
                "-0", None
                "1e3", None
                "\t2", None
            ] do
            equal expect $"\"{field}\"" version (Negotiation.version field)

    case "a server answers a version it does not serve with what it serves, ascending"
    <| fun expect ->
        equal expect "served" (Ok 2) (Negotiation.serve [ 2; 1 ] (Some 2))

        equal
            expect
            "not served"
            (Error(CallError.VersionUnsupported(Some 3, [ 1; 2 ])))
            (Negotiation.serve [ 2; 1 ] (Some 3))

        equal expect "none stated" (Error(CallError.VersionUnsupported(None, [ 1 ]))) (Negotiation.serve [ 1 ] None)

    case "a caller sends the highest version it speaks first"
    <| fun expect ->
        equal expect "several" (Some 3) (Negotiation.first [ 1; 3; 2 ])
        equal expect "none" None (Negotiation.first [])

    case "a text that is not a contract document is refused as unreadable"
    <| fun expect ->
        match ContractDocument.read "not a document" with
        | Error(DocumentFault.Unreadable _) -> ()
        | other -> expect $"read as {other}" false

    case "a method's alone and author are read beside the language, and at their defaults leave the identity"
    <| fun expect ->
        let spelt (own: string) =
            $$"""{"version":1,"kinds":[],"unions":[],"enums":[],"records":[],"defaults":[],"nodeFields":[],"contracts":[{"name":"C","methods":[{"id":"m","arguments":[],"result":{"$type":"int"},"effect":{"determinism":"deterministic","host":"pure"},"authority":["a"],"serves":[1]{{own}}}]}]}"""

        match
            ContractDocument.read (spelt ""),
            ContractDocument.read (spelt ""","alone":false,"author":{"$type":"unstated"}"""),
            ContractDocument.read (spelt ""","author":{"name":"feed","$type":"party"},"alone":true""")
        with
        | Ok bare, Ok defaults, Ok declared ->
            equal expect "the identity of the defaults written out" bare.Identity defaults.Identity
            equal expect "the canonical text of the defaults written out" bare.Text defaults.Text
            expect "a declaration that says more has an identity of its own" (bare.Identity <> declared.Identity)

            expect
                $"the canonical text holds both members in order: {declared.Text}"
                (declared.Text.Contains
                    "\"alone\":true,\"arguments\":[],\"author\":{\"$type\":\"party\",\"name\":\"feed\"}")

            match ContractDocument.methods bare, ContractDocument.methods declared with
            | [ b ], [ d ] ->
                equal expect "unstated" (false, Author.Unstated) (b.Alone, b.Author)
                equal expect "declared" (true, Author.Party "feed") (d.Alone, d.Author)
            | b, d -> expect (sprintf "the methods: %A, %A" b d) false

            match ContractDocument.read declared.Text with
            | Ok again -> equal expect "the canonical text reads to itself" declared.Text again.Text
            | Error fault -> expect (sprintf "the canonical text does not read: %A" fault) false
        | bare, defaults, declared ->
            expect (sprintf "a spelling did not read: %A, %A, %A" bare defaults declared) false

        let refusedAt (own: string) (code: DecodeCode) (path: PathSegment list) =
            match ContractDocument.read (spelt own) with
            | Error(DocumentFault.Unreadable [ e ]) -> equal expect own (code, path) (e.Code, e.Path)
            | other -> expect (sprintf "%s read as %A" own other) false

        let at (rest: PathSegment list) =
            [
                PathSegment.Key "contracts"
                PathSegment.Index 0
                PathSegment.Key "methods"
                PathSegment.Index 0
            ]
            @ rest

        refusedAt ""","alone":"yes" """ DecodeCode.WrongKind (at [ PathSegment.Key "alone" ])

        refusedAt
            ""","author":{"$type":"model"}"""
            DecodeCode.UnknownTag
            (at [ PathSegment.Key "author"; PathSegment.Key "$type" ])

        refusedAt
            ""","author":{"$type":"host","name":"x"}"""
            DecodeCode.UndeclaredMember
            (at [ PathSegment.Key "author"; PathSegment.Key "name" ])

        refusedAt ""","author":{"$type":"party"}""" DecodeCode.MissingField (at [ PathSegment.Key "author" ])

        match ContractDocument.read (spelt ""","author":{"$type":"party","name":""}""") with
        | Error(DocumentFault.NoWireForm [ path, _ ]) -> equal expect "an unnamed party, at its method" (at []) path
        | other -> expect (sprintf "an unnamed party read as %A" other) false

    case "a method that reaches a type the language writes in another wire form is refused"
    <| fun expect ->
        let spelt (records: string) (field: string) =
            """{"version":1,"kinds":[],"unions":[],"enums":[],"records":[{"name":"R","fields":[{"name":"f","type":"""
            + field
            + ""","optionality":{"$type":"required"}}]}"""
            + records
            + """],"defaults":[],"nodeFields":[],"contracts":[{"name":"C","methods":[{"id":"m","arguments":[],"result":{"$type":"list","of":{"$type":"record","name":"R"}},"effect":{"determinism":"deterministic","host":"pure"},"authority":["a"],"serves":[1]}]}]}"""

        match ContractDocument.read (spelt "" """{"$type":"int"}""") with
        | Ok _ -> ()
        | Error fault -> expect (sprintf "the control does not read: %A" fault) false

        match
            ContractDocument.read (
                spelt
                    """,{"name":"S","fields":[{"name":"g","type":{"$type":"str"},"optionality":{"$type":"required"}}],"inline":true}"""
                    """{"$type":"record","name":"S"}"""
            )
        with
        | Error(DocumentFault.NoWireForm [ _, what ]) ->
            expect $"the fault names the inline record: {what}" (what.Contains "'S' is declared inline")
        | other -> expect (sprintf "a reached inline record read as %A" other) false

    case "two spellings of one declaration read to the same descriptors, sets in canonical order"
    <| fun expect ->
        let spelt (authority: string) (serves: string) =
            $$"""{"version":1,"kinds":[],"unions":[],"enums":[],"records":[],"defaults":[],"nodeFields":[],"contracts":[{"name":"C","methods":[{"id":"m","arguments":[],"result":{"$type":"int"},"effect":{"determinism":"deterministic","host":"pure"},"authority":{{authority}},"serves":{{serves}}}]}]}"""

        match
            ContractDocument.read (spelt """["b","a"]""" "[2,1]"), ContractDocument.read (spelt """["a","b"]""" "[1,2]")
        with
        | Ok first, Ok second ->
            equal expect "the identity" second.Identity first.Identity
            equal expect "the declaration" second.Declaration first.Declaration

            equal
                expect
                "the authority a host enforces"
                [ "a"; "b" ]
                (ContractDocument.methods first |> List.collect _.Method.Authority)

            equal expect "the versions served" [ 1; 2 ] (ContractDocument.methods first |> List.collect _.Method.Serves)
        | first, second -> expect (sprintf "a spelling did not read: %A, %A" first second) false

    case "Stream.feed refuses a single 0x0A byte immediately on byte 1 without waiting for further bytes"
    <| fun expect ->
        match Stream.feed Ok [| 0x0Auy |] Stream.reader with
        | Error refusal ->
            equal expect "code" DecodeCode.InvalidJson refusal.Code
            equal expect "path" [ PathSegment.Index 0 ] refusal.Path
        | Ok other -> expect (sprintf "expected immediate InvalidJson refusal on 0x0A, got %A" other) false

    case
        "Stream.feedWithMaxBytes enforces MaxFrameBytes per frame without buffering further bytes and resets across frames"
    <| fun expect ->
        equal expect "default ceiling is 4 MB" 4_194_304 Stream.DefaultMaxFrameBytes

        let frame0 =
            match Stream.writeFrame 0 (Frame.Item(JStr "alpha")) with
            | Ok bytes -> bytes
            | Error e -> failwith e

        let frame1 =
            match Stream.writeFrame 1 (Frame.Item(JStr "bravo")) with
            | Ok bytes -> bytes
            | Error e -> failwith e

        let endFrame =
            match Stream.writeFrame 2 Frame.End with
            | Ok bytes -> bytes
            | Error e -> failwith e

        // Each frame's wire bytes are 1E + text + 0A, so text length is bytes.Length - 2.
        let exactLimit = frame0.Length - 2

        // Admitted at the exact per-frame limit, even when three frames together exceed exactLimit * 2.
        let allThree = Array.concat [ frame0; frame1; endFrame ]

        match Stream.readWithMaxBytes exactLimit Ok allThree with
        | Ok frames ->
            equal
                expect
                "three frames admitted when each is within exactLimit"
                [ Frame.Item(JStr "alpha"); Frame.Item(JStr "bravo"); Frame.End ]
                frames
        | Error e -> expect (sprintf "exact limit refused valid stream: %s" (DecodeError.render e)) false

        // Refused immediately at position 1 when the second frame exceeds exactLimit - 1 by 1 byte, without needing 0A.
        let halfOpenOversized =
            Array.append frame0 (Array.append [| 0x1Euy |] (Array.create (exactLimit + 1) (byte 'x')))

        match Stream.feedWithMaxBytes exactLimit Ok halfOpenOversized Stream.reader with
        | Error refusal ->
            equal expect "limit exceeded code" DecodeCode.LimitExceeded refusal.Code
            equal expect "limit exceeded path at second frame" [ PathSegment.Index 1 ] refusal.Path
        | Ok other -> expect (sprintf "expected LimitExceeded on oversized frame, got %A" other) false

        // Default 4 MB ceiling refuses an unterminated frame once buffered bytes cross 4 MB + 1 byte.
        let over4MbPrefix =
            Array.append [| 0x1Euy |] (Array.create (Stream.DefaultMaxFrameBytes + 1) (byte 'a'))

        match Stream.feed Ok over4MbPrefix Stream.reader with
        | Error refusal ->
            equal expect "default 4 MB LimitExceeded code" DecodeCode.LimitExceeded refusal.Code
            equal expect "default 4 MB LimitExceeded path" [ PathSegment.Index 0 ] refusal.Path
        | Ok _ -> expect "expected default 4 MB LimitExceeded refusal" false

        // Multi-line pretty-printed JSON inside a frame and persistent FrameReader branching continue to work.
        let multiLinePart1 =
            Hash.utf8Bytes "\u001e{\n  \"$type\": \"item\",\n  \"id\": 0,\n"

        let multiLinePart2 =
            Hash.utf8Bytes "  \"value\": \"ok\"\n}\n\u001e{\"$type\":\"end\",\"id\":1}\n"

        match Stream.feed Ok multiLinePart1 Stream.reader with
        | Error e -> expect (sprintf "part 1 refused: %s" (DecodeError.render e)) false
        | Ok(branched, partial) ->
            equal expect "no frame yet after embedded newlines" [] partial

            match Stream.feed Ok multiLinePart2 branched, Stream.feed Ok [| 0x1Euy |] branched with
            | Ok(afterValid, completed), Error nestedFault ->
                equal expect "completed multi-line frames" [ Frame.Item(JStr "ok"); Frame.End ] completed
                equal expect "finished" (Ok()) (Stream.finish afterValid)
                equal expect "branched reader stays independent" DecodeCode.InvalidJson nestedFault.Code
            | other -> expect (sprintf "unexpected branched outcome: %A" other) false

    case "Stream.feed completes a 512 KB frame fed in 512-byte chunks in linear time"
    <| fun expect ->
        let payloadLen = 524_288
        let payload = System.String('a', payloadLen)

        let body =
            match Stream.writeFrame 0 (Frame.Item(JStr payload)), Stream.writeFrame 1 Frame.End with
            | Ok itemBytes, Ok endBytes -> Array.append itemBytes endBytes
            | other -> failwith (sprintf "writeFrame failed: %A" other)

        let chunkSize = 512
        let elapsedMs = startTimer ()
        let mutable reader = Stream.reader
        let delivered = ResizeArray<Frame<string>>()
        let mutable offset = 0

        let readStr =
            function
            | JStr s -> Ok s
            | other -> Error(DecodeError.make DecodeCode.WrongKind "a string" (sprintf "%A" other))

        while offset < body.Length do
            let take = min chunkSize (body.Length - offset)
            let chunk = Array.sub body offset take

            match Stream.feed readStr chunk reader with
            | Error e -> failwith (sprintf "Stream.feed failed at offset %d: %s" offset (DecodeError.render e))
            | Ok(next, frames) ->
                reader <- next
                delivered.AddRange frames
                offset <- offset + take

        equal expect "stream finished cleanly" (Ok()) (Stream.finish reader)
        let elapsed = elapsedMs ()

        equal expect "frames delivered" [ Frame.Item payload; Frame.End ] (List.ofSeq delivered)

        expect (sprintf "512 KB frame in 512-byte chunks took %d ms (expected < 1500 ms)" elapsed) (elapsed < 1500L)

    case "Reply.toBinary returns Error and never throws on mismatched or malformed wire values"
    <| fun expect ->
        let contractText =
            """{
  "version": 1,
  "contracts": [
    {
      "name": "Probe",
      "methods": [
        { "id": "tStr", "arguments": [], "result": { "$type": "str" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tEnum", "arguments": [], "result": { "$type": "enum", "name": "Kind" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tDecimal", "arguments": [], "result": { "$type": "decimal" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tInt", "arguments": [], "result": { "$type": "int" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tFloat", "arguments": [], "result": { "$type": "float" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tBool", "arguments": [], "result": { "$type": "bool" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tInt64", "arguments": [], "result": { "$type": "int64" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tBytes", "arguments": [], "result": { "$type": "bytes" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tTime", "arguments": [], "result": { "$type": "timeOfDay" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tDur", "arguments": [], "result": { "$type": "duration" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tRec", "arguments": [], "result": { "$type": "record", "name": "Item" }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tUnion", "arguments": [], "result": { "$type": "union", "name": "Choice", "args": [] }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tList", "arguments": [], "result": { "$type": "list", "of": { "$type": "int" } }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tSet", "arguments": [], "result": { "$type": "set", "of": { "$type": "str" } }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tTuple", "arguments": [], "result": { "$type": "tuple", "of": [{ "$type": "int" }, { "$type": "str" }] }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tMap", "arguments": [], "result": { "$type": "map", "values": { "$type": "int" } }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] },
        { "id": "tKMap", "arguments": [], "result": { "$type": "keyedMap", "keys": { "$type": "int" }, "values": { "$type": "str" } }, "effect": { "determinism": "deterministic", "host": "pure" }, "authority": ["a"], "serves": [1] }
      ]
    }
  ],
  "enums": [{ "name": "Kind", "cases": ["One", "Two"] }],
  "records": [{ "name": "Item", "fields": [{ "name": "name", "type": { "$type": "str" }, "optionality": { "$type": "required" } }] }],
  "unions": [{ "name": "Choice", "params": [], "cases": [{ "tag": "A", "fields": [{ "name": "n", "type": { "$type": "int" }, "optionality": { "$type": "required" } }] }, { "tag": "B", "fields": [] }] }],
  "kinds": [],
  "nodeFields": [],
  "defaults": [],
  "harden": { "gatedKind": "", "placeholderField": "", "placeholderKind": "", "textLiteralCase": "", "textLiteralField": "", "transparentUnions": [], "valueLiteralCase": "", "valueLiteralField": "" }
}"""

        let doc =
            match ContractDocument.read contractText with
            | Ok d -> d
            | Error e -> failwith (sprintf "probe contract failed: %A" e)

        let methodOf id =
            match ContractDocument.tryMethod doc "Probe" id with
            | Some d -> d
            | None -> failwith $"missing method {id}"

        let expectError (label: string) (id: string) (j: JVal) =
            try
                match Reply.toBinary (methodOf id) j with
                | Error _ -> ()
                | Ok bytes -> expect $"{label}: expected Error, got {bytes.Length} bytes" false
            with ex ->
                expect $"{label}: threw {ex.Message}" false

        let expectOk (label: string) (id: string) (j: JVal) =
            try
                match Reply.toBinary (methodOf id) j with
                | Ok _ -> ()
                | Error reason -> expect $"{label}: expected Ok, got Error '{reason}'" false
            with ex ->
                expect $"{label}: threw {ex.Message}" false

        // Primitive & composite shape mismatches
        expectError "TStr given int" "tStr" (JInt 1)
        expectError "TEnum given bool" "tEnum" (JBool true)
        expectError "TDecimal given int" "tDecimal" (JInt 1)
        expectError "TInt given str" "tInt" (JStr "1")
        expectError "TFloat given bad str" "tFloat" (JStr "nope")
        expectError "TBool given int" "tBool" (JInt 0)
        expectError "TInt64 given int" "tInt64" (JInt 1)
        expectError "TBytes given arr" "tBytes" (JArr [])
        expectError "TTimeOfDay given int" "tTime" (JInt 1)
        expectError "TDuration given int" "tDur" (JInt 1)
        expectError "TRecord given arr" "tRec" (JArr [])
        expectError "TRecord undeclared field" "tRec" (JObj [ "other", JStr "x" ])
        expectError "TUnion given str" "tUnion" (JStr "B")
        expectError "TUnion missing tag" "tUnion" (JObj [])
        expectError "TUnion non-string tag" "tUnion" (JObj [ "$type", JInt 1 ])
        expectError "TUnion unknown case" "tUnion" (JObj [ "$type", JStr "Z" ])
        expectError "TList given obj" "tList" (JObj [])
        expectError "TSet given str" "tSet" (JStr "a")
        expectError "TTuple wrong arity" "tTuple" (JArr [ JInt 1 ])
        expectError "TMap given arr" "tMap" (JArr [])
        expectError "TKeyedMap given obj" "tKMap" (JObj [])
        expectError "TKeyedMap bad pair" "tKMap" (JArr [ JArr [ JStr "a" ] ])

        // Malformed TInt64 tokens
        for bad in
            [
                ""
                "-"
                "-0"
                "01"
                "-01"
                "+1"
                "abc"
                "9223372036854775808"
                "-9223372036854775809"
                "999999999999999999999"
            ] do
            expectError $"TInt64 '{bad}'" "tInt64" (JStr bad)

        // Malformed TBytes tokens
        for bad in [ "not-base64!"; "AA"; "A==="; "AB=="; "A=B="; "AQ\nID" ] do
            expectError $"TBytes '{bad}'" "tBytes" (JStr bad)

        // Malformed TTimeOfDay tokens
        for bad in
            [
                ""
                "12:34"
                "ab:cd:ef"
                "12-34-56"
                "24:00:00"
                "12:60:00"
                "12:34:60"
                "12:34:56."
                "12:34:56.0"
                "12:34:56.10"
                "12:34:56.12345678"
                "12:34:56.12345678901234567890"
                "12:34:56.abc"
            ] do
            expectError $"TTimeOfDay '{bad}'" "tTime" (JStr bad)

        // Malformed TDuration tokens
        for bad in
            [
                ""
                "s"
                "-s"
                "-0s"
                "01s"
                "-01s"
                "+1s"
                "abcs"
                "1.s"
                "1.0s"
                "1.10s"
                "1.12345678s"
                "922337203685.4775808s"
                "-922337203685.4775809s"
                "99999999999999999999s"
            ] do
            expectError $"TDuration '{bad}'" "tDur" (JStr bad)

        // Valid boundary values still encode cleanly
        for good in [ "0"; "9223372036854775807"; "-9223372036854775808" ] do
            expectOk $"TInt64 '{good}'" "tInt64" (JStr good)

        for good in [ ""; "AQ=="; "AQI="; "AQID" ] do
            expectOk $"TBytes '{good}'" "tBytes" (JStr good)

        for good in [ "00:00:00"; "23:59:59"; "23:59:59.9999999" ] do
            expectOk $"TTimeOfDay '{good}'" "tTime" (JStr good)

        for good in [ "0s"; "1.5s"; "-1.5s"; "922337203685.4775807s"; "-922337203685.4775808s" ] do
            expectOk $"TDuration '{good}'" "tDur" (JStr good)

    case "Negotiation.admits honours RFC 9110 specificity for q=0 exclusions and quoted parameters"
    <| fun expect ->
        equal
            expect
            "q=0 excludes exact type over */*"
            false
            (Negotiation.admits "application/cbor" [ "application/cbor;q=0, */*;q=0.8" ])

        equal
            expect
            "*/* still admits other types"
            true
            (Negotiation.admits "application/json" [ "application/cbor;q=0, */*;q=0.8" ])

        equal
            expect
            "type/* q=0 excludes over */*"
            false
            (Negotiation.admits "application/cbor" [ "application/*;q=0, */*;q=0.8" ])

        equal
            expect
            "exact q>0 overrides type/* q=0"
            true
            (Negotiation.admits "application/cbor" [ "application/*;q=0, application/cbor;q=0.5" ])

        equal
            expect
            "quoted comma and semicolon in parameter"
            true
            (Negotiation.admits "application/json" [ """application/json; profile="a,b;c"; q=0.8""" ])

        equal
            expect
            "quoted q=0 inside parameter does not exclude"
            true
            (Negotiation.admits "application/json" [ """application/json; profile="a,b;q=0"; q=0.8""" ])

        equal
            expect
            "escaped quote inside parameter"
            false
            (Negotiation.admits "application/json" [
                """application/json; note="escaped \"quote\", still quoted"; q=0"""
            ])

        equal
            expect
            "media type inside quoted parameter is not a range"
            false
            (Negotiation.admits "application/json" [ """text/plain; note="x, application/json"; q=1.0""" ])

    case "Negotiation enforces RFC 9110 qvalue grammar, single charset=utf-8, and quote closure"
    <| fun expect ->
        equal
            expect
            "quoted charset=utf-8 admitted"
            (Ok Encoding.Json)
            (Negotiation.encoding true [ "application/json; charset=\"utf-8\"" ] [])

        for badContentType in
            [
                "application/json; charset=\"utf-8"
                "application/json; charset=utf-8\""
                "application/json; charset=utf-8; charset=utf-8"
                "application/json; charset=\"utf-8\\\""
            ] do
            equal
                expect
                $"malformed Content-Type '{badContentType}' refused 415"
                (Error 415)
                (Negotiation.encoding true [ badContentType ] [])

        for goodAccept in
            [
                "application/cbor;q=0.001"
                "application/cbor;q=1.000"
                "application/cbor;q=1."
                "application/cbor; ext=\"a;q=0\""
            ] do
            equal
                expect
                $"valid Accept '{goodAccept}' admitted"
                (Ok Encoding.Binary)
                (Negotiation.encoding true [ "application/cbor" ] [ goodAccept ])

        for badAccept in
            [
                "application/cbor;q=0., */*"
                "application/cbor;q=0.000, */*"
                "application/cbor;q=0.0001"
                "application/cbor;q=1.0000"
                "application/cbor;q=1.5"
                "application/cbor;q=+0.5"
                "application/cbor;q=abc"
                "application/cbor;q=\"0.5\""
                "application/cbor;q=0.5;q=0.8"
                "application/cbor; ext=\"unclosed"
                "application/cbor; charset=utf-8; charset=utf-8"
                "application/cbor; charset=utf-8; charset=utf-8, */*"
            ] do
            equal
                expect
                $"malformed or excluded Accept '{badAccept}' refused 406"
                (Error 406)
                (Negotiation.encoding true [ "application/cbor" ] [ badAccept ])

    case "Cbor.read checks depth-513 container limit immediately on container head ahead of truncated items"
    <| fun expect ->
        // 511 outer 1-element arrays (depth 1..511), a 2-element array at depth 512, and a truncated 1-element array
        // head at depth 513 with zero item bytes left.
        let truncatedArray = Array.create 513 0x81uy
        truncatedArray.[511] <- 0x82uy

        let expectedPath = List.replicate 512 (PathSegment.Index 0)

        match Cbor.read truncatedArray with
        | Error err ->
            equal expect "truncated depth-513 array code" DecodeCode.LimitExceeded err.Code
            equal expect "truncated depth-513 array path" expectedPath err.Path
        | Ok v -> expect $"truncated depth-513 array decoded: {v}" false

        // Same at depth 513 with a truncated map head (0xA1 = 1-entry map with zero entry bytes).
        let truncatedMap = Array.create 513 0x81uy
        truncatedMap.[512] <- 0xA1uy

        match Cbor.read truncatedMap with
        | Error err ->
            equal expect "truncated depth-513 map code" DecodeCode.LimitExceeded err.Code
            equal expect "truncated depth-513 map path" expectedPath err.Path
        | Ok v -> expect $"truncated depth-513 map decoded: {v}" false

    case
        "ContractDocument.read refuses THosted, TJson, TNode, HostOnly fields, arity mismatches, open TVar, and unbounded generic expansion"
    <| fun expect ->
        let docWith (recordsJson: string) (unionsJson: string) (resultJson: string) : string =
            sprintf
                """{"version":1,"kinds":[],"nodeFields":[],"defaults":[],"enums":[],"records":%s,"unions":%s,"harden":{"gatedKind":"","placeholderField":"","placeholderKind":"","textLiteralCase":"","textLiteralField":"","transparentUnions":[],"valueLiteralCase":"","valueLiteralField":""},"contracts":[{"name":"Probe","methods":[{"id":"call","arguments":[],"result":%s,"effect":{"host":"pure","determinism":"deterministic"},"authority":["anyone"],"serves":[1]}]}]}"""
                recordsJson
                unionsJson
                resultJson

        let expectNoWireForm (label: string) (json: string) =
            match ContractDocument.read json with
            | Error(DocumentFault.NoWireForm faults) ->
                expect $"{label}: expected non-empty NoWireForm faults" (not faults.IsEmpty)
            | other -> expect $"{label}: expected NoWireForm, got {other}" false

        let expectRefused (label: string) (json: string) =
            match ContractDocument.read json with
            | Error(DocumentFault.Unreadable errors) ->
                expect
                    $"{label}: expected SchemaFault in Unreadable, got {errors}"
                    (errors |> List.exists (fun e -> e.Code = DecodeCode.SchemaFault))
            | Error(DocumentFault.Vocabulary _ | DocumentFault.NotWellFormed _ | DocumentFault.NoWireForm _) -> ()
            | Error other -> expect (sprintf "%s: unexpected fault %A" label other) false
            | Ok doc -> expect $"{label}: expected typed refusal, got {doc.Identity}" false

        expectNoWireForm "TJson result" (docWith "[]" "[]" """{"$type":"json"}""")

        expectNoWireForm
            "THosted result"
            (docWith
                "[]"
                "[]"
                """{"$type":"hosted","hostSurface":{"fsharp":"MyDate","encode":"enc","decode":"dec"},"wire":{"$type":"str"}}""")

        expectNoWireForm "TNode result" (docWith "[]" "[]" """{"$type":"node"}""")
        expectNoWireForm "TKind result" (docWith "[]" "[]" """{"$type":"kind"}""")
        expectNoWireForm "TOp result" (docWith "[]" "[]" """{"$type":"op"}""")

        expectNoWireForm
            "TJson inside generic record argument"
            (docWith
                """[{"name":"Box","params":["T"],"fields":[{"name":"value","type":{"$type":"var","name":"T"},"optionality":{"$type":"required"}}]}]"""
                "[]"
                """{"$type":"record","name":"Box","args":[{"$type":"json"}]}""")

        expectNoWireForm
            "HostOnly field on record"
            (docWith
                """[{"name":"WithFn","fields":[{"name":"id","type":{"$type":"str"},"optionality":{"$type":"required"}},{"name":"cb","type":{"$type":"fn","hostSurface":{"fsharp":"int -> unit","typescript":"(n: number) => void","placeholder":"ignore"}},"optionality":{"$type":"hostOnly"}}]}]"""
                "[]"
                """{"$type":"record","name":"WithFn"}""")

        expectNoWireForm
            "HostOnly field on union case"
            (docWith
                "[]"
                """[{"name":"Action","params":[],"cases":[{"tag":"Run","fields":[{"name":"cb","type":{"$type":"fn","hostSurface":{"fsharp":"int -> unit","typescript":"(n: number) => void","placeholder":"ignore"}},"optionality":{"$type":"hostOnly"}}]}]}]"""
                """{"$type":"union","name":"Action","args":[]}""")

        expectNoWireForm
            "TOpaque field on record"
            (docWith
                """[{"name":"WithOpaque","fields":[{"name":"raw","type":{"$type":"opaque"},"optionality":{"$type":"required"}}]}]"""
                "[]"
                """{"$type":"record","name":"WithOpaque"}""")

        expectNoWireForm
            "non-regular expanding generic recursion past MaxTypeDepth"
            (docWith
                """[{"name":"Grow","params":["T"],"fields":[{"name":"next","type":{"$type":"list","of":{"$type":"record","name":"Grow","args":[{"$type":"list","of":{"$type":"var","name":"T"}}]}},"optionality":{"$type":"required"}}]}]"""
                "[]"
                """{"$type":"record","name":"Grow","args":[{"$type":"int"}]}""")

        expectRefused "open TVar directly on result" (docWith "[]" "[]" """{"$type":"var","name":"T"}""")

        expectRefused
            "open TVar inside generic record argument"
            (docWith
                """[{"name":"Box","params":["T"],"fields":[{"name":"value","type":{"$type":"var","name":"T"},"optionality":{"$type":"required"}}]}]"""
                "[]"
                """{"$type":"record","name":"Box","args":[{"$type":"var","name":"T"}]}""")

        expectRefused
            "record type-argument arity mismatch"
            (docWith
                """[{"name":"Box","params":["T"],"fields":[{"name":"value","type":{"$type":"var","name":"T"},"optionality":{"$type":"required"}}]}]"""
                "[]"
                """{"$type":"record","name":"Box","args":[{"$type":"int"},{"$type":"str"}]}""")

        expectRefused
            "union type-argument arity mismatch"
            (docWith
                "[]"
                """[{"name":"Option","params":["T"],"cases":[{"tag":"Some","fields":[{"name":"value","type":{"$type":"var","name":"T"},"optionality":{"$type":"required"}}]},{"tag":"None","fields":[]}]}]"""
                """{"$type":"union","name":"Option","args":[]}""")

    case "closed parameterised records and unions round-trip through JSON, CBOR, and Fuaran.RPC.Program dataflow plans"
    <| fun expect ->
        let contractText =
            """{
  "version": 1,
  "kinds": [],
  "nodeFields": [],
  "defaults": [],
  "enums": [],
  "records": [
    {
      "name": "Entry",
      "fields": [
        { "name": "key", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
        { "name": "score", "type": { "$type": "int" }, "optionality": { "$type": "required" } }
      ]
    },
    {
      "name": "Page",
      "params": ["T"],
      "fields": [
        { "name": "items", "type": { "$type": "list", "of": { "$type": "var", "name": "T" } }, "optionality": { "$type": "required" } },
        { "name": "next", "type": { "$type": "union", "name": "Option", "args": [{ "$type": "str" }] }, "optionality": { "$type": "required" } },
        { "name": "featured", "type": { "$type": "union", "name": "Option", "args": [{ "$type": "var", "name": "T" }] }, "optionality": { "$type": "required" } }
      ]
    },
    {
      "name": "Box",
      "params": ["A"],
      "fields": [
        { "name": "payload", "type": { "$type": "var", "name": "A" }, "optionality": { "$type": "required" } }
      ]
    }
  ],
  "unions": [
    {
      "name": "Option",
      "params": ["T"],
      "cases": [
        { "tag": "Some", "fields": [{ "name": "value", "type": { "$type": "var", "name": "T" }, "optionality": { "$type": "required" } }] },
        { "tag": "None", "fields": [] }
      ]
    },
    {
      "name": "Outcome",
      "params": ["T", "E"],
      "cases": [
        { "tag": "Good", "fields": [{ "name": "value", "type": { "$type": "var", "name": "T" }, "optionality": { "$type": "required" } }] },
        { "tag": "Bad", "fields": [{ "name": "err", "type": { "$type": "var", "name": "E" }, "optionality": { "$type": "required" } }] }
      ]
    }
  ],
  "harden": {
    "gatedKind": "",
    "placeholderField": "",
    "placeholderKind": "",
    "textLiteralCase": "",
    "textLiteralField": "",
    "transparentUnions": [],
    "valueLiteralCase": "",
    "valueLiteralField": ""
  },
  "contracts": [
    {
      "name": "Directory",
      "methods": [
        {
          "id": "head",
          "arguments": [
            { "name": "cursor", "type": { "$type": "union", "name": "Option", "args": [{ "$type": "str" }] }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "Box", "args": [{ "$type": "record", "name": "Entry" }] },
          "effect": { "host": "readsHost", "determinism": "deterministic" },
          "authority": ["dir.read"],
          "serves": [1]
        },
        {
          "id": "page",
          "arguments": [
            { "name": "afterKey", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
            { "name": "filter", "type": { "$type": "union", "name": "Outcome", "args": [{ "$type": "int" }, { "$type": "str" }] }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "Page", "args": [{ "$type": "record", "name": "Entry" }] },
          "effect": { "host": "readsHost", "determinism": "deterministic" },
          "authority": ["dir.read"],
          "serves": [1]
        }
      ]
    }
  ]
}"""

        match ContractDocument.read contractText with
        | Error fault -> expect $"generic contract failed to read: {fault}" false
        | Ok doc ->
            let pageMethod = (ContractDocument.tryMethod doc "Directory" "page").Value

            let argsVal: Arguments = [ "afterKey", VStr "k-1"; "filter", VUnion("Good", [ "value", VInt 10 ]) ]

            let expectedArgsJson = """{"afterKey":"k-1","filter":{"$type":"Good","value":10}}"""
            equal expect "generic arguments JSON write" (Ok expectedArgsJson) (Request.write pageMethod argsVal)
            equal expect "generic arguments JSON read" (Ok argsVal) (Request.read pageMethod expectedArgsJson)

            match Request.writeBinary pageMethod argsVal with
            | Error why -> expect $"generic arguments binary write failed: {why}" false
            | Ok cborArgs ->
                equal expect "generic arguments CBOR read" (Ok argsVal) (Request.readBinary pageMethod cborArgs)

                equal
                    expect
                    "generic arguments textOfBinary"
                    (Ok expectedArgsJson)
                    (Request.textOfBinary pageMethod cborArgs)

            let entryVal = VRecord [ "key", VStr "k-2"; "score", VInt 42 ]

            let pageVal =
                VRecord [
                    "items", VList [ entryVal ]
                    "next", VUnion("None", [])
                    "featured", VUnion("Some", [ "value", entryVal ])
                ]

            let expectedReplyJson =
                """{"featured":{"$type":"Some","value":{"key":"k-2","score":42}},"items":[{"key":"k-2","score":42}],"next":{"$type":"None"}}"""

            equal expect "generic result JSON write" (Ok expectedReplyJson) (Reply.write pageMethod pageVal)
            equal expect "generic result JSON read" (Ok pageVal) (Reply.read pageMethod expectedReplyJson)

            match Reply.writeBinary pageMethod pageVal with
            | Error why -> expect $"generic result binary write failed: {why}" false
            | Ok cborReply ->
                equal expect "generic result CBOR read" (Ok pageVal) (Reply.readBinary pageMethod cborReply)

                equal
                    expect
                    "generic result textOfBinary"
                    (Ok expectedReplyJson)
                    (Reply.textOfBinary pageMethod cborReply)

            // Project into Fuaran.RPC.Program and run a 2-step plan chaining Box<Entry>.payload.key -> Directory.page
            // alongside a literal Outcome<int, str> argument (exercising both resolveTypePath and sampleJsonForType).
            match ProgramProjector.project [ doc ] with
            | Error fault -> expect $"ProgramProjector.project failed: {fault}" false
            | Ok vocab ->
                let plan: RpcPlan = {
                    Steps = [
                        PlanStep.Call {
                            StepId = "s1"
                            Method = "Directory.head"
                            Arguments =
                                Map.ofList [
                                    "cursor", ValueExpr.Literal(JObj [ "$type", JStr "Some"; "value", JStr "start" ])
                                ]
                        }
                        PlanStep.Call {
                            StepId = "s2"
                            Method = "Directory.page"
                            Arguments =
                                Map.ofList [
                                    "afterKey", ValueExpr.Hole("s1", [ "payload"; "key" ])
                                    "filter", ValueExpr.Literal(JObj [ "$type", JStr "Bad"; "err", JStr "skip" ])
                                ]
                        }
                    ]
                    Outputs = [ "nextCursor", ValueExpr.Hole("s2", [ "next" ]) ]
                }

                match ProgramProjector.lowerPlanAction vocab plan with
                | Error faults -> expect $"lowerPlanAction failed: {faults}" false
                | Ok _ -> ()

                let invoker =
                    RpcInvoker.ofHandlers (
                        Map.ofList [
                            "Directory.head",
                            (fun _ ->
                                async.Return(Ok(Some(JObj [ "payload", JObj [ "key", JStr "k-1"; "score", JInt 7 ] ]))))
                            "Directory.page",
                            (fun req ->
                                match req with
                                | JObj fields when List.contains ("afterKey", JStr "k-1") fields ->
                                    async.Return(
                                        Ok(
                                            Some(
                                                JObj [
                                                    "featured", JObj [ "$type", JStr "None" ]
                                                    "items", JArr [ JObj [ "key", JStr "k-2"; "score", JInt 42 ] ]
                                                    "next", JObj [ "$type", JStr "Some"; "value", JStr "k-2" ]
                                                ]
                                            )
                                        )
                                    )
                                | other ->
                                    async.Return(
                                        Error(
                                            CallError.Declined
                                                $"unexpected request: {Canonical.write Rendering.CrossHost other}"
                                        )
                                    ))
                        ]
                    )

                let policy: PolicyDocument = {
                    FormatVersion = 1
                    PolicyId = "generic-open"
                    PermitUndeclared = true
                    HostCeiling = EffectCeiling.Unbounded
                    RequireApprovalClasses = []
                    PrincipalCeilings = []
                    Egress = {
                        AllowAnyOrigin = false
                        AllowLocal = true
                        AllowNonNetwork = false
                        Rules = []
                    }
                    Actions = []
                }

                let ctx: PlanExecutionContext = {
                    Principal = { EntityType = "User"; Id = "u-1" }
                    Resource = { EntityType = "Directory"; Id = "d-1" }
                    Policy = policy
                    Budget = PlanBudget.defaults
                    WindowCounters = Map.empty
                    ConsumedGrantIds = Set.empty
                    Now = Some 1_000L
                    Grant = None
                }

                match now (ProgramExecutor.execute vocab invoker ctx plan) with
                | PlanOutcome.Settled settled ->
                    equal expect "executed steps" [ "s1"; "s2" ] settled.ExecutedSteps

                    equal
                        expect
                        "generic output nextCursor"
                        (JObj [ "nextCursor", JObj [ "$type", JStr "Some"; "value", JStr "k-2" ] ])
                        settled.Output
                | other -> expect $"expected Settled, got {other}" false
]

/// The cases that read the fixture contract: the descriptor a host reads at run time, and the codecs' refusals of
/// values outside a method's declaration.
let contractCases (document: ContractDocument) : Case list =
    let methodOf (contract: string) (methodId: string) =
        match ContractDocument.tryMethod document contract methodId with
        | Some d -> d
        | None -> failwith $"no method {contract}.{methodId}"

    [
        case "the descriptor lists every method, by contract and method id"
        <| fun expect ->
            let names = ContractDocument.methods document |> List.map MethodDescriptor.name

            equal
                expect
                "methods"
                [
                    "Catalogue.count"
                    "Catalogue.export"
                    "Catalogue.find"
                    "Catalogue.get"
                    "Catalogue.page"
                    "Catalogue.probe"
                    "Catalogue.put"
                    "Catalogue.watch"
                ]
                names

            equal expect "the route of get" "Catalogue/get" (MethodDescriptor.route (methodOf "Catalogue" "get"))

            equal
                expect
                "an unknown method"
                None
                (ContractDocument.tryMethod document "Catalogue" "remove"
                 |> Option.map MethodDescriptor.name)

            equal
                expect
                "the contract's identity"
                (Some document.Identity)
                (ContractDocument.contractIdentity document "Catalogue"
                 |> Option.map (fun i -> i.Substring(i.IndexOf '@' + 1)))

        case "a request outside an argument's constraint is never written"
        <| fun expect ->
            let find = methodOf "Catalogue" "find"

            match Request.write find [ "filter", VUnion("All", []); "limit", VInt 0 ] with
            | Ok w -> expect $"wrote {w}" false
            | Error _ -> ()

            let get = methodOf "Catalogue" "get"

            match Request.write get [ "id", VStr "" ] with
            | Ok w -> expect $"wrote {w}" false
            | Error _ -> ()

        case "an omitted default is read back present, and written omitted"
        <| fun expect ->
            let find = methodOf "Catalogue" "find"

            match Request.read find """{"filter":{"$type":"All"}}""" with
            | Ok args ->
                equal
                    expect
                    "limit"
                    (Some(VInt 20))
                    (args |> List.tryFind (fun (n, _) -> n = "limit") |> Option.map snd)
            | Error e -> expect (DecodeError.render e) false

            equal
                expect
                "written"
                (Ok """{"filter":{"$type":"All"}}""")
                (Request.write find [ "filter", VUnion("All", []); "limit", VInt 20 ])

        case "a method that answers nothing has no reply document"
        <| fun expect ->
            let put = methodOf "Catalogue" "put"

            match Reply.write put (VStr "x") with
            | Ok w -> expect $"wrote {w}" false
            | Error _ -> ()

            match Reply.read put "null" with
            | Ok v -> expect $"read {v}" false
            | Error _ -> ()

        case "JobEntry.ofBinding passes the progress reporter, decodes arguments and refuses an unwritable result"
        <| fun expect ->
            let export = methodOf "Catalogue" "export"

            let binding: MethodBinding<unit, string> = {
                Method = export
                EncodeArguments = fun () -> JObj []
                DecodeArguments = fun _ -> Ok()
                Result =
                    ResultBinding.Value(
                        JStr,
                        function
                        | JStr s -> Ok s
                        | other -> Error(DecodeError.make DecodeCode.WrongKind "a string" (sprintf "%A" other))
                    )
            }

            let entry =
                JobEntry.ofBinding binding (fun (replyText: string) () report -> async {
                    report 0.3
                    report 0.8
                    return Ok replyText
                })

            match entry.Read "not json" with
            | Error(CallError.Decode(DecodeSubject.Arguments, _)) -> ()
            | other -> expect (sprintf "expected Decode Arguments, got %A" other) false

            match entry.Read "{}" with
            | Error e -> expect (sprintf "valid arguments refused: %A" e) false
            | Ok job ->
                let progress = ResizeArray<float>()
                equal expect "canonical result" (Ok(Some "\"done\"")) (now (job.Run "done" progress.Add))
                equal expect "reported progress" [ 0.3; 0.8 ] (List.ofSeq progress)

                match now (job.Run (string (char 0xD800)) ignore) with
                | Error(CallError.Rejected(Category.System, _)) -> ()
                | other -> expect (sprintf "expected System rejection on unwritable result, got %A" other) false
    ]

/// The contract cases over the corpus's fixture contract; without the corpus, one case that fails and says why.
let fixtureCases (host: Corpus.Host) : Case list =
    match Corpus.load host with
    | Ok c -> contractCases c.Contract
    | Error why -> [ case "the fixture contract is present" (fun expect -> expect why false) ]
