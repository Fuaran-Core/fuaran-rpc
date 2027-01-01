// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open Fuaran.Core

/// One call of a batch (specification section 11.2): the method by its name, the schema version its arguments are
/// written under, the arguments document as a wire value, and its idempotency key when it has one.
type BatchCall = {
    /// The method's name, `<contract>.<method>` (section 3.9).
    Method: string
    /// The schema version the arguments are written under: a positive integer.
    Schema: int
    /// The arguments document (section 5.3), as a wire value.
    Arguments: JVal
    /// The call's idempotency key (section 11.4), when it has one.
    Key: string option
}

/// What a call ended in, as a reply carries it: `Ok(Some text)` a result, in canonical text; `Ok None` the answer of
/// a method that answers nothing; `Error` the envelope.
type CallReply = Result<string option, CallError>

/// One frame of a stream (section 12.3): an item, or one of the two terminal frames.
[<RequireQualifiedAccess>]
type Frame<'Item> =
    /// One result.
    | Item of item: 'Item
    /// The stream ended, and every result was sent.
    | End
    /// The stream ended in failure, with the envelope that says why.
    | Failed of error: CallError

/// The state of a job (section 13.3).
[<RequireQualifiedAccess>]
type JobState<'Result> =
    /// Has not begun.
    | Queued
    /// Has begun; `progress`, when the server says, is how much of the work is done, from 0 to 1.
    | Running of progress: float option
    /// Ended, and its result is ready.
    | Succeeded of result: 'Result
    /// Ended without a result, with the envelope that says why.
    | Failed of error: CallError

/// A job document (section 13.3): the job's handle and its state.
type Job<'Result> = {
    /// The handle the server minted for the job (section 13.2).
    Handle: string
    /// The job's state.
    State: JobState<'Result>
}

/// The checks the three further profiles share: refusals at a path, and members read strictly.
module internal Strictly =

    let refuse (code: DecodeCode) (path: PathSegment list) (expected: string) (detail: string) : DecodeError = {
        DecodeError.make code expected detail with
            Path = path
    }

    /// A refusal a reader made of a value, moved below `prefix`.
    let under (prefix: PathSegment list) (e: DecodeError) : DecodeError = { e with Path = prefix @ e.Path }

    let members (path: PathSegment list) (j: JVal) : Result<(string * JVal) list, DecodeError> =
        match j with
        | JObj members -> Ok members
        | other ->
            Error {
                Decoder.wrongKind "object" other with
                    Path = path
            }

    let tryMember (name: string) (members: (string * JVal) list) : JVal option =
        members |> List.tryFind (fun (k, _) -> k = name) |> Option.map snd

    let required (path: PathSegment list) (name: string) (members: (string * JVal) list) : Result<JVal, DecodeError> =
        match tryMember name members with
        | Some v -> Ok v
        | None -> Error(refuse DecodeCode.MissingField (path @ [ PathSegment.Key name ]) $"a member '{name}'" name)

    let text (path: PathSegment list) (j: JVal) : Result<string, DecodeError> =
        match j with
        | JStr s -> Ok s
        | other ->
            Error {
                Decoder.wrongKind "string" other with
                    Path = path
            }

    let integer (path: PathSegment list) (j: JVal) : Result<int, DecodeError> =
        match j with
        | JInt i -> Ok i
        | other ->
            Error {
                Decoder.wrongKind "int" other with
                    Path = path
            }

    let formed
        (holds: string -> bool)
        (path: PathSegment list)
        (what: string)
        (s: string)
        : Result<string, DecodeError> =
        if holds s then
            Ok s
        else
            Error(refuse DecodeCode.OutOfRange path what $"'{s}'")

    /// The first member not in `declared`, as `UndeclaredMember` at it.
    let undeclared
        (path: PathSegment list)
        (declared: string list)
        (what: string)
        (members: (string * JVal) list)
        : Result<unit, DecodeError> =
        match members |> List.tryFind (fun (k, _) -> not (List.contains k declared)) with
        | Some(k, _) -> Error(refuse DecodeCode.UndeclaredMember (path @ [ PathSegment.Key k ]) what k)
        | None -> Ok()

    let tag
        (path: PathSegment list)
        (cases: string list)
        (members: (string * JVal) list)
        : Result<string, DecodeError> =
        let at = path @ [ PathSegment.Key "$type" ]

        required path "$type" members
        |> Result.bind (text at)
        |> Result.bind (fun t ->
            if List.contains t cases then
                Ok t
            else
                Error(refuse DecodeCode.UnknownTag at (String.concat ", " cases) $"'{t}'"))

    let rec all (results: Result<'T, 'E> list) : Result<'T list, 'E> =
        match results with
        | [] -> Ok []
        | Ok x :: rest -> all rest |> Result.map (fun xs -> x :: xs)
        | Error e :: _ -> Error e

    let isAsciiLetter (c: char) =
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')

    let isDigit (c: char) = c >= '0' && c <= '9'

    /// A result read at its method's declared type, as its canonical text: what a caller's code is handed.
    let resultText (d: MethodDescriptor) (j: JVal) : Result<string, DecodeError> =
        Reply.ofJson d j
        |> Result.bind (fun v ->
            Reply.write d v
            |> Result.mapError (DecodeError.make DecodeCode.OutOfRange "a result that has a canonical text"))

    /// The wire value of a document in canonical text.
    let parsed (what: string) (text: string) : Result<JVal, string> =
        Reading.parse text
        |> Result.mapError (fun e -> $"{what} does not read: {DecodeError.render e}")

/// The profile `batching` (specification section 11): the batch, the batch reply and the idempotency key.
[<RequireQualifiedAccess>]
module Batch =

    /// The path after the base a batch is posted to (section 11.1).
    [<Literal>]
    let Route = "$batch"

    /// The most calls one batch carries, for every host (section 11.2).
    [<Literal>]
    let MaxCalls = 32

    /// The request field that carries the key of a call sent alone (section 11.4).
    [<Literal>]
    let KeyHeader = "Fuaran-Rpc-Idempotency-Key"

    /// Whether a text is an idempotency key (section 11.4): one to 256 characters, each an ASCII letter, a digit,
    /// `-`, `.`, `_` or `~`.
    let isKey (s: string) : bool =
        s.Length >= 1
        && s.Length <= 256
        && s
           |> Seq.forall (fun c ->
               Strictly.isAsciiLetter c
               || Strictly.isDigit c
               || c = '-'
               || c = '.'
               || c = '_'
               || c = '~')

    /// Whether a text is a method's name (section 3.9): two identifiers joined by a full stop.
    let isMethodName (s: string) : bool =
        let identifier (part: string) =
            part.Length > 0
            && (Strictly.isAsciiLetter part.[0] || part.[0] = '_')
            && part
               |> Seq.forall (fun c -> Strictly.isAsciiLetter c || Strictly.isDigit c || c = '_')

        match s.Split('.') with
        | [| contract; methodId |] -> identifier contract && identifier methodId
        | _ -> false

    /// A batch as its wire value.
    let toJson (calls: BatchCall list) : JVal =
        JObj [
            "calls",
            JArr [
                for c in calls ->
                    JObj [
                        "arguments", c.Arguments
                        "method", JStr c.Method
                        "schema", JInt c.Schema
                        match c.Key with
                        | Some key -> "key", JStr key
                        | None -> ()
                    ]
            ]
        ]

    /// Write a batch in canonical text. A batch a server would refuse (no call, more than 32, a name that is not a
    /// method's, a version that is not positive, a key not of the form of section 11.4) is refused with the reason.
    let write (calls: BatchCall list) : Result<string, string> =
        if List.isEmpty calls then
            Error "a batch carries one call or more"
        elif calls.Length > MaxCalls then
            Error $"a batch carries at most {MaxCalls} calls"
        else
            match
                calls
                |> List.tryPick (fun c ->
                    if not (isMethodName c.Method) then
                        Some $"'{c.Method}' is not a method's name"
                    elif c.Schema < 1 then
                        Some $"the schema version of {c.Method} is not positive"
                    else
                        match c.Key with
                        | Some key when not (isKey key) -> Some $"'{key}' is not an idempotency key"
                        | _ -> None)
            with
            | Some fault -> Error fault
            | None -> Typed.render (toJson calls)

    let private call (index: int) (j: JVal) : Result<BatchCall, DecodeError> =
        let at = [ PathSegment.Key "calls"; PathSegment.Index index ]
        let below name = at @ [ PathSegment.Key name ]

        Strictly.members at j
        |> Result.bind (fun members ->
            Strictly.required at "method" members
            |> Result.bind (Strictly.text (below "method"))
            |> Result.bind (Strictly.formed isMethodName (below "method") "a method's name")
            |> Result.bind (fun methodName ->
                Strictly.required at "schema" members
                |> Result.bind (Strictly.integer (below "schema"))
                |> Result.bind (fun schema ->
                    if schema < 1 then
                        Error(
                            Strictly.refuse
                                DecodeCode.OutOfRange
                                (below "schema")
                                "a positive integer"
                                (string schema)
                        )
                    else
                        Ok schema)
                |> Result.bind (fun schema ->
                    Strictly.required at "arguments" members
                    |> Result.bind (fun arguments ->
                        let key =
                            match Strictly.tryMember "key" members with
                            | None -> Ok None
                            | Some k ->
                                Strictly.text (below "key") k
                                |> Result.bind (Strictly.formed isKey (below "key") "an idempotency key")
                                |> Result.map Some

                        key
                        |> Result.bind (fun key ->
                            Strictly.undeclared
                                at
                                [ "arguments"; "key"; "method"; "schema" ]
                                "only method, schema, arguments and key"
                                members
                            |> Result.map (fun () -> {
                                Method = methodName
                                Schema = schema
                                Arguments = arguments
                                Key = key
                            }))))))

    /// The calls a wire value holds, read strictly as a batch (section 11.2); the first fault, at its path from the
    /// root of the batch, is answered. Whether a method exists, serves the version or reads its arguments is not a
    /// fault of the batch: it is each call's own answer (section 11.3).
    let ofJson (body: JVal) : Result<BatchCall list, DecodeError> =
        Strictly.members [] body
        |> Result.bind (fun members ->
            Strictly.undeclared [] [ "calls" ] "only the member 'calls'" members
            |> Result.bind (fun () -> Strictly.required [] "calls" members)
            |> Result.bind (fun calls ->
                let at = [ PathSegment.Key "calls" ]

                match calls with
                | JArr [] -> Error(Strictly.refuse DecodeCode.OutOfRange at "one call or more" "an empty array")
                | JArr items when items.Length > MaxCalls ->
                    Error(
                        Strictly.refuse
                            DecodeCode.LimitExceeded
                            at
                            $"at most {MaxCalls} calls"
                            $"{items.Length} calls"
                    )
                | JArr items -> items |> List.mapi call |> Strictly.all
                | other ->
                    Error {
                        Decoder.wrongKind "array" other with
                            Path = at
                    }))

    /// Read a batch: the text by section 2.6, then the batch.
    let read (text: string) : Result<BatchCall list, DecodeError> =
        Reading.parse text |> Result.bind ofJson

    /// Write a batch reply in canonical text (section 11.5): one reply per call, in the order of the calls. An
    /// envelope or a result that has no canonical text is refused with the reason.
    let writeReplies (replies: CallReply list) : Result<string, string> =
        replies
        |> List.map (fun reply ->
            match reply with
            | Ok(Some text) ->
                Strictly.parsed "a result" text
                |> Result.map (fun value -> JObj [ "$type", JStr "result"; "value", value ])
            | Ok None -> Ok(JObj [ "$type", JStr "done" ])
            | Error e ->
                Envelope.tryToJson e
                |> Result.map (fun err -> JObj [ "$type", JStr "error"; "error", err ]))
        |> Strictly.all
        |> Result.bind (fun items -> Typed.render (JObj [ "replies", JArr items ]))

    /// A batch reply read against the methods of the calls sent: the frame (everything outside a reply's `value`
    /// or `error`), whose fault is every call's; then each reply, whose fault is its own call's. Paths are from the
    /// root of the batch reply.
    let private judged
        (methods: MethodDescriptor list)
        (body: JVal)
        : Result<Result<CallReply, DecodeError> list, DecodeError> =
        Strictly.members [] body
        |> Result.bind (fun members ->
            let at = [ PathSegment.Key "replies" ]

            Strictly.required [] "replies" members
            |> Result.bind (fun replies ->
                match replies with
                | JArr items when items.Length <> methods.Length ->
                    Error(
                        Strictly.refuse
                            DecodeCode.OutOfRange
                            at
                            $"{methods.Length} replies, one for each call"
                            $"{items.Length} replies"
                    )
                | JArr items ->
                    items
                    |> List.mapi (fun i item ->
                        let path = at @ [ PathSegment.Index i ]

                        Strictly.members path item
                        |> Result.bind (fun reply ->
                            Strictly.tag path [ "result"; "done"; "error" ] reply
                            |> Result.bind (fun t ->
                                match t with
                                | "result" -> Strictly.required path "value" reply |> Result.map (fun v -> t, v)
                                | "error" -> Strictly.required path "error" reply |> Result.map (fun v -> t, v)
                                | _ -> Ok(t, JObj []))))
                    |> Strictly.all
                    |> Result.map (fun frame ->
                        List.zip3 methods frame [ 0 .. items.Length - 1 ]
                        |> List.map (fun (d, (t, inner), i) ->
                            let below name = [
                                PathSegment.Key "replies"
                                PathSegment.Index i
                                PathSegment.Key name
                            ]

                            match t, d.Method.Result with
                            | "result", Some _ ->
                                Strictly.resultText d inner
                                |> Result.map (Some >> Ok)
                                |> Result.mapError (Strictly.under (below "value"))
                            | "result", None
                            | "done", None -> Ok(Ok None)
                            | "done", Some _ ->
                                Error(
                                    Strictly.refuse
                                        DecodeCode.InvalidJson
                                        (below "value")
                                        "a result"
                                        "a reply of a call that answers nothing"
                                )
                            | _ ->
                                Envelope.ofJson inner
                                |> Result.map Error
                                |> Result.mapError (Strictly.under (below "error"))))
                | other ->
                    Error {
                        Decoder.wrongKind "array" other with
                            Path = at
                    }))

    /// Read a batch reply to calls of these methods, in order (section 11.5): each call's reply, or the first fault,
    /// at its path from the root of the batch reply.
    let readReplies (methods: MethodDescriptor list) (text: string) : Result<CallReply list, DecodeError> =
        Reading.parse text |> Result.bind (judged methods) |> Result.bind Strictly.all

    /// What a caller makes of a `200` to a batch of calls of these methods (section 11.6): a fault outside every reply
    /// is `Error`, and every call's outcome; otherwise each call's outcome, a fault inside its reply being its own
    /// `decode` with subject `reply`, at its path from the root of the value or the envelope.
    let outcomes (methods: MethodDescriptor list) (text: string) : Result<CallReply list, DecodeError> =
        Reading.parse text
        |> Result.bind (judged methods)
        |> Result.map (
            List.map (fun judgedReply ->
                match judgedReply with
                | Ok reply -> reply
                | Error refusal ->
                    let inner = refusal.Path |> List.skip (min 3 refusal.Path.Length)
                    Error(CallError.Decode(DecodeSubject.Reply, [ { refusal with Path = inner } ])))
        )

/// The bytes accumulated inside an open stream frame since its `1E` record separator, together with its JSON
/// container/string depth so embedded `0A` white space inside an incomplete container or string never forces a
/// linear re-parse of the prefix.
type internal PendingFrame = {
    SegmentsRev: byte[] list
    TotalBytes: int
    InString: bool
    Escaped: bool
    Depth: int
    SawToken: bool
    Dead: bool
}

/// The frames of a stream as they arrive (section 12.4): the text of the frame being read, the position of the
/// next frame, and whether a terminal frame has been read.
type FrameReader = private {
    /// The bytes after the record separator of the frame being read, or `None` between frames.
    Pending: PendingFrame option
    Position: int
    Ended: bool
}

/// The profile `streaming` (specification section 12): frames, written and read.
[<RequireQualifiedAccess>]
module Stream =

    /// The media type of a stream's body (section 12.2).
    [<Literal>]
    let MediaType = "application/json-seq"

    /// The default ceiling on the bytes of one frame's JSON text between `1E` and `0A`: 4 MB (`4_194_304` bytes).
    [<Literal>]
    let DefaultMaxFrameBytes = 4_194_304

    let private separator = 0x1Euy
    let private lineFeed = 0x0Auy

    let private emptyPending: PendingFrame = {
        SegmentsRev = []
        TotalBytes = 0
        InString = false
        Escaped = false
        Depth = 0
        SawToken = false
        Dead = false
    }

    let private materialize (frame: PendingFrame) : byte[] =
        match frame.SegmentsRev with
        | [] -> [||]
        | [ single ] -> single
        | segmentsRev -> Array.concat (List.rev segmentsRev)

    /// A frame at a position as its wire value.
    let frameValue (position: int) (frame: Frame<JVal>) : JVal =
        match frame with
        | Frame.Item value -> JObj [ "$type", JStr "item"; "id", JInt position; "value", value ]
        | Frame.End -> JObj [ "$type", JStr "end"; "id", JInt position ]
        | Frame.Failed e -> JObj [ "$type", JStr "error"; "error", Envelope.toJson e; "id", JInt position ]

    /// The bytes of one frame at its position (section 12.3): `1E`, the canonical text of the frame, `0A`. A value
    /// or an envelope that has no canonical text is refused with the reason.
    let writeFrame (position: int) (frame: Frame<JVal>) : Result<byte[], string> =
        let value =
            match frame with
            | Frame.Failed e ->
                Envelope.tryToJson e
                |> Result.map (fun err -> JObj [ "$type", JStr "error"; "error", err; "id", JInt position ])
            | other -> Ok(frameValue position other)

        value
        |> Result.bind Typed.render
        |> Result.map (fun text -> Array.concat [ [| separator |]; Hash.utf8Bytes text; [| lineFeed |] ])

    /// An item's value in canonical text, as a frame carries it.
    let itemValue (text: string) : Result<JVal, string> = Strictly.parsed "an item" text

    /// A reader before the first byte of a stream.
    let reader: FrameReader = {
        Pending = None
        Position = 0
        Ended = false
    }

    /// How many frames a reader has read.
    let position (r: FrameReader) : int = r.Position

    /// Whether a reader has read a terminal frame.
    let ended (r: FrameReader) : bool = r.Ended

    let private judge
        (itemOf: JVal -> Result<'Item, DecodeError>)
        (k: int)
        (j: JVal)
        : Result<Frame<'Item>, DecodeError> =
        let at = [ PathSegment.Index k ]
        let below name = at @ [ PathSegment.Key name ]

        Strictly.members at j
        |> Result.bind (fun members ->
            Strictly.tag at [ "item"; "end"; "error" ] members
            |> Result.bind (fun t ->
                Strictly.required at "id" members
                |> Result.bind (Strictly.integer (below "id"))
                |> Result.bind (fun id ->
                    if id <> k then
                        Error(
                            Strictly.refuse
                                DecodeCode.OutOfRange
                                (below "id")
                                $"the frame's position, {k}"
                                (string id)
                        )
                    else
                        match t with
                        | "item" ->
                            Strictly.required at "value" members
                            |> Result.bind (fun v -> itemOf v |> Result.mapError (Strictly.under (below "value")))
                            |> Result.map Frame.Item
                        | "end" -> Ok Frame.End
                        | _ ->
                            Strictly.required at "error" members
                            |> Result.bind (fun e ->
                                Envelope.ofJson e |> Result.mapError (Strictly.under (below "error")))
                            |> Result.map Frame.Failed)))

    let private invalid (k: int) (detail: string) : DecodeError =
        Strictly.refuse DecodeCode.InvalidJson [ PathSegment.Index k ] "a frame: 1E, a JSON text, 0A" detail

    let private limitExceeded (k: int) (maxFrameBytes: int) : DecodeError =
        Strictly.refuse
            DecodeCode.LimitExceeded
            [ PathSegment.Index k ]
            $"a frame of at most {maxFrameBytes} bytes"
            $"a frame exceeding {maxFrameBytes} bytes"

    /// Read the next bytes of a stream with an explicit per-frame byte ceiling `maxFrameBytes`: the frames they
    /// complete, in order, and the reader after them; or `LimitExceeded` at the frame's position as soon as a
    /// frame's buffered bytes exceed `maxFrameBytes` without buffering more; or the first refusal of section 12.4.
    let feedWithMaxBytes
        (maxFrameBytes: int)
        (itemOf: JVal -> Result<'Item, DecodeError>)
        (chunk: byte[])
        (r: FrameReader)
        : Result<FrameReader * Frame<'Item> list, DecodeError> =
        let mutable state = r
        let mutable fault: DecodeError option = None
        let frames = ResizeArray<Frame<'Item>>()
        let mutable i = 0

        while fault.IsNone && i < chunk.Length do
            match state.Pending with
            | None ->
                let b = chunk.[i]

                if b = separator then
                    if state.Ended then
                        fault <-
                            Some(
                                Strictly.refuse
                                    DecodeCode.OutOfRange
                                    [ PathSegment.Index state.Position ]
                                    "nothing after a terminal frame"
                                    "a frame after the stream ended"
                            )
                    elif maxFrameBytes < 0 then
                        fault <- Some(limitExceeded state.Position maxFrameBytes)
                    else
                        state <- {
                            state with
                                Pending = Some emptyPending
                        }
                else
                    fault <- Some(invalid (max 0 (state.Position - 1)) "bytes outside a frame")

                i <- i + 1
            | Some frame ->
                let maxAllowed = maxFrameBytes - frame.TotalBytes

                if maxAllowed < 0 then
                    fault <- Some(limitExceeded state.Position maxFrameBytes)
                else
                    let mutable j = i
                    let mutable inString = frame.InString
                    let mutable escaped = frame.Escaped
                    let mutable depth = frame.Depth
                    let mutable sawToken = frame.SawToken

                    while j < chunk.Length
                          && chunk.[j] <> separator
                          && chunk.[j] <> lineFeed
                          && (j - i) < maxAllowed do
                        let c = chunk.[j]

                        if inString then
                            if escaped then
                                escaped <- false
                            elif c = 0x5Cuy then
                                escaped <- true
                            elif c = 0x22uy then
                                inString <- false
                        else
                            if not (c = 0x20uy || c = 0x09uy || c = 0x0Duy) then
                                sawToken <- true

                            if c = 0x22uy then
                                inString <- true
                            elif c = 0x7Buy || c = 0x5Buy then
                                depth <- depth + 1
                            elif c = 0x7Duy || c = 0x5Duy then
                                depth <- depth - 1

                        j <- j + 1

                    let runLen = j - i

                    let advanced =
                        if runLen = 0 then
                            frame
                        else
                            let slice = Array.sub chunk i runLen

                            {
                                frame with
                                    SegmentsRev = slice :: frame.SegmentsRev
                                    TotalBytes = frame.TotalBytes + runLen
                                    InString = inString
                                    Escaped = escaped
                                    Depth = depth
                                    SawToken = sawToken
                            }

                    i <- j

                    if i >= chunk.Length then
                        state <- { state with Pending = Some advanced }
                    else
                        let b = chunk.[i]

                        if b = separator then
                            fault <- Some(invalid state.Position "a frame that is not a JSON text ending 0A")
                            i <- i + 1
                        elif b = lineFeed then
                            let canComplete =
                                not advanced.Dead
                                && advanced.SawToken
                                && not advanced.InString
                                && advanced.Depth = 0

                            let parsed =
                                if not canComplete then
                                    None
                                else
                                    Utf8.decode (materialize advanced)
                                    |> Option.bind (fun t ->
                                        match Reading.parse t with
                                        | Ok j -> Some j
                                        | Error _ -> None)

                            match parsed with
                            | Some jval ->
                                match judge itemOf state.Position jval with
                                | Error e -> fault <- Some e
                                | Ok completed ->
                                    frames.Add completed

                                    state <- {
                                        Pending = None
                                        Position = state.Position + 1
                                        Ended =
                                            (match completed with
                                             | Frame.Item _ -> false
                                             | _ -> true)
                                    }
                            | None ->
                                if advanced.TotalBytes + 1 > maxFrameBytes then
                                    fault <- Some(limitExceeded state.Position maxFrameBytes)
                                else
                                    state <- {
                                        state with
                                            Pending =
                                                Some {
                                                    advanced with
                                                        SegmentsRev = [| lineFeed |] :: advanced.SegmentsRev
                                                        TotalBytes = advanced.TotalBytes + 1
                                                        Escaped = false
                                                        Dead = advanced.Dead || canComplete || advanced.InString
                                                }
                                    }

                            i <- i + 1
                        else
                            fault <- Some(limitExceeded state.Position maxFrameBytes)

        match fault with
        | Some e -> Error e
        | None -> Ok(state, List.ofSeq frames)

    /// Read the next bytes of a stream under `DefaultMaxFrameBytes` (4 MB): the frames they complete, in order, and
    /// the reader after them; or the first refusal of section 12.4, at a path whose first step is the frame's
    /// position. `itemOf` reads an item's value, at paths from the value. A frame is complete at the line feed that
    /// ends a text the reader of section 2.6 reads, so an item is handed over as soon as its frame has arrived.
    let feed
        (itemOf: JVal -> Result<'Item, DecodeError>)
        (chunk: byte[])
        (r: FrameReader)
        : Result<FrameReader * Frame<'Item> list, DecodeError> =
        feedWithMaxBytes DefaultMaxFrameBytes itemOf chunk r

    /// The end of a stream's body: `Ok` after a terminal frame; a frame left unfinished is `InvalidJson` at its
    /// position; a body that ended with no terminal frame is `MissingField` at the position the terminal frame would
    /// have had.
    let finish (r: FrameReader) : Result<unit, DecodeError> =
        match r.Pending with
        | Some _ -> Error(invalid r.Position "a frame that is not a JSON text ending 0A")
        | None when not r.Ended ->
            Error(
                Strictly.refuse
                    DecodeCode.MissingField
                    [ PathSegment.Index r.Position ]
                    "a terminal frame"
                    "the body ended with no terminal frame"
            )
        | None -> Ok()

    /// Read a whole stream's body with an explicit per-frame byte ceiling `maxFrameBytes`: every frame, or
    /// `LimitExceeded` when a frame exceeds `maxFrameBytes`, or the first refusal of section 12.4.
    let readWithMaxBytes
        (maxFrameBytes: int)
        (itemOf: JVal -> Result<'Item, DecodeError>)
        (body: byte[])
        : Result<Frame<'Item> list, DecodeError> =
        feedWithMaxBytes maxFrameBytes itemOf body reader
        |> Result.bind (fun (r, frames) -> finish r |> Result.map (fun () -> frames))

    /// Read a whole stream's body under `DefaultMaxFrameBytes` (4 MB): every frame, or the first refusal of section 12.4.
    let read (itemOf: JVal -> Result<'Item, DecodeError>) (body: byte[]) : Result<Frame<'Item> list, DecodeError> =
        readWithMaxBytes DefaultMaxFrameBytes itemOf body

    /// The items of a stream of a method of shape `stream`: each value read at the method's result type, as its
    /// canonical text.
    let items (d: MethodDescriptor) : JVal -> Result<string, DecodeError> = Strictly.resultText d

/// The profile `jobs` (specification section 13): the job document, the handle and the handle document.
[<RequireQualifiedAccess>]
module Job =

    /// The path after the base a watch is posted to (section 13.5).
    [<Literal>]
    let WatchRoute = "$watch"

    /// The status a job's start is answered with (section 13.1).
    [<Literal>]
    let Accepted = 202

    /// Whether a text is a handle (section 13.2): one to 128 characters, each an ASCII letter, a digit, `-` or `_`.
    let isHandle (s: string) : bool =
        s.Length >= 1
        && s.Length <= 128
        && s
           |> Seq.forall (fun c -> Strictly.isAsciiLetter c || Strictly.isDigit c || c = '-' || c = '_')

    /// Whether a state is terminal: a job that reaches one never leaves it.
    let isTerminal (state: JobState<'Result>) : bool =
        match state with
        | JobState.Succeeded _
        | JobState.Failed _ -> true
        | JobState.Queued
        | JobState.Running _ -> false

    /// A job document of a job of a method as its wire value: the result, in canonical text, written at the
    /// method's result type, and absent for a method that answers nothing.
    let toJson (d: MethodDescriptor) (job: Job<string option>) : Result<JVal, string> =
        let handle = "handle", JStr job.Handle

        if not (isHandle job.Handle) then
            Error $"'{job.Handle}' is not a handle"
        else
            match job.State with
            | JobState.Queued -> Ok(JObj [ "$type", JStr "queued"; handle ])
            | JobState.Running None -> Ok(JObj [ "$type", JStr "running"; handle ])
            | JobState.Running(Some p) when p >= 0.0 && p <= 1.0 ->
                Ok(JObj [ "$type", JStr "running"; handle; "progress", JFloat p ])
            | JobState.Running(Some p) -> Error $"a progress is from 0 to 1, not {p}"
            | JobState.Succeeded result ->
                match d.Method.Result, result with
                | Some _, Some text ->
                    Strictly.parsed "a result" text
                    |> Result.map (fun value -> JObj [ "$type", JStr "succeeded"; handle; "result", value ])
                | None, None -> Ok(JObj [ "$type", JStr "succeeded"; handle ])
                | Some _, None -> Error $"{MethodDescriptor.name d} answers a value, and the job holds none"
                | None, Some _ -> Error $"{MethodDescriptor.name d} answers nothing, and the job holds a result"
            | JobState.Failed e ->
                Envelope.tryToJson e
                |> Result.map (fun err -> JObj [ "$type", JStr "failed"; "error", err; handle ])

    /// Write a job document in canonical text.
    let write (d: MethodDescriptor) (job: Job<string option>) : Result<string, string> =
        toJson d job |> Result.bind Typed.render

    /// The job a wire value holds, read as section 13.3 says: strictly in what it requires, a member it does not
    /// define ignored; the result read at the method's result type, as its canonical text. The first fault is
    /// answered, at its path from the root of the document.
    let ofJson (d: MethodDescriptor) (j: JVal) : Result<Job<string option>, DecodeError> =
        let below name = [ PathSegment.Key name ]

        Strictly.members [] j
        |> Result.bind (fun members ->
            Strictly.tag [] [ "queued"; "running"; "succeeded"; "failed" ] members
            |> Result.bind (fun t ->
                Strictly.required [] "handle" members
                |> Result.bind (Strictly.text (below "handle"))
                |> Result.bind (Strictly.formed isHandle (below "handle") "a handle")
                |> Result.bind (fun handle ->
                    let state =
                        match t with
                        | "queued" -> Ok JobState.Queued
                        | "running" ->
                            match Strictly.tryMember "progress" members with
                            | None -> Ok(JobState.Running None)
                            | Some p ->
                                Decoder.float p
                                |> Result.mapError (fun e -> { e with Path = below "progress" })
                                |> Result.bind (fun p ->
                                    if p >= 0.0 && p <= 1.0 then
                                        Ok(JobState.Running(Some p))
                                    else
                                        Error(
                                            Strictly.refuse
                                                DecodeCode.OutOfRange
                                                (below "progress")
                                                "a number from 0 to 1"
                                                (string p)
                                        ))
                        | "succeeded" ->
                            match d.Method.Result with
                            | None -> Ok(JobState.Succeeded None)
                            | Some _ ->
                                Strictly.required [] "result" members
                                |> Result.bind (fun r ->
                                    Strictly.resultText d r |> Result.mapError (Strictly.under (below "result")))
                                |> Result.map (Some >> JobState.Succeeded)
                        | _ ->
                            Strictly.required [] "error" members
                            |> Result.bind (fun e ->
                                Envelope.ofJson e |> Result.mapError (Strictly.under (below "error")))
                            |> Result.map JobState.Failed

                    state |> Result.map (fun s -> { Handle = handle; State = s }))))

    /// Read a job document: the text by section 2.6, then the document.
    let read (d: MethodDescriptor) (text: string) : Result<Job<string option>, DecodeError> =
        Reading.parse text |> Result.bind (ofJson d)

    /// Write a handle document, `{"handle":H}`, in canonical text (section 13.4).
    let writeHandle (handle: string) : Result<string, string> =
        if isHandle handle then
            Typed.render (JObj [ "handle", JStr handle ])
        else
            Error $"'{handle}' is not a handle"

    /// The handle a wire value holds, read strictly as a handle document (section 13.4).
    let handleOfJson (j: JVal) : Result<string, DecodeError> =
        let at = [ PathSegment.Key "handle" ]

        Strictly.members [] j
        |> Result.bind (fun members ->
            Strictly.required [] "handle" members
            |> Result.bind (Strictly.text at)
            |> Result.bind (Strictly.formed isHandle at "a handle")
            |> Result.bind (fun handle ->
                Strictly.undeclared [] [ "handle" ] "only the member 'handle'" members
                |> Result.map (fun () -> handle)))

    /// Read a handle document: the text by section 2.6, then the document.
    let readHandle (text: string) : Result<string, DecodeError> =
        Reading.parse text |> Result.bind handleOfJson

/// A stream a server has read and not yet run: what stands between check 7 and the first frame (section 12.1).
type ReadStream<'Context> = {
    /// The arguments, by name, at their declared types: what a host's gate judges the call on.
    Arguments: Arguments
    /// Run the method under the host's context. `emit` hands one result, in canonical text, to the caller, and
    /// answers `false` once the caller has gone, when the method stops producing. `Ok` ends the stream with an `end`
    /// frame; `Error` with an `error` frame carrying the envelope.
    Run: 'Context -> (string -> Async<bool>) -> Async<Result<unit, CallError>>
}

/// What a server's table holds for one method of shape `stream`: its descriptor, and how a request's body becomes a
/// stream to run.
type StreamEntry<'Context> = {
    /// The method served.
    Method: MethodDescriptor
    /// Read a request's body as the method's arguments document (section 5.6, check 7). A body that does not read is
    /// `Decode` with subject `Arguments`.
    Read: string -> Result<ReadStream<'Context>, CallError>
}

/// Building a server's stream entry from a bound method.
[<RequireQualifiedAccess>]
module StreamEntry =

    /// The entry that serves a bound method of shape `stream` with `handler`, the host's implementation. The handler
    /// emits each result through the function it is handed, which answers `false` once the caller has gone, and
    /// answers how the stream ended. A result the declared type does not admit is the server's fault: the stream
    /// stops, and ends `rejected` with category `System`.
    let ofBinding
        (b: MethodBinding<'Arguments, 'Result>)
        (handler: 'Context -> 'Arguments -> ('Result -> Async<bool>) -> Async<Result<unit, CallError>>)
        : StreamEntry<'Context> =
        {
            Method = b.Method
            Read =
                fun text ->
                    match MethodBinding.readArguments b text with
                    | Error refusal -> Error(CallError.Decode(DecodeSubject.Arguments, [ refusal ]))
                    | Ok(admitted, typed) ->
                        Ok {
                            Arguments = admitted
                            Run =
                                fun context emit -> async {
                                    let mutable fault: string option = None

                                    let send (result: 'Result) = async {
                                        match MethodBinding.writeResult b result with
                                        | Ok(Some text) -> return! emit text
                                        | Ok None ->
                                            fault <- Some "a stream's items are values of its result type"
                                            return false
                                        | Error reason ->
                                            fault <- Some reason
                                            return false
                                    }

                                    let! outcome = handler context typed send

                                    return
                                        match fault with
                                        | Some reason ->
                                            Error(
                                                CallError.Rejected(
                                                    Category.System,
                                                    $"a result of {MethodDescriptor.name b.Method} could not be written: {reason}"
                                                )
                                            )
                                        | None -> outcome
                                }
                        }
        }

/// A job a server has read and not yet started: what stands between check 7 and check 8 of section 5.6 for a method
/// of shape `job` (section 13.1).
type ReadJob<'Context> = {
    /// The arguments, by name, at their declared types: what a host's gate judges the call on.
    Arguments: Arguments
    /// Run the job's work under the host's context, given a reporter of its progress from 0 to 1. `Ok(Some body)` is
    /// the canonical text of the result; `Ok None` is the answer of a method that answers nothing; `Error` is the
    /// envelope the job fails with.
    Run: 'Context -> (float -> unit) -> Async<Result<string option, CallError>>
}

/// What a server's table holds for one method of shape `job`: its descriptor, and how a request's body becomes a job
/// to start.
type JobEntry<'Context> = {
    /// The method served.
    Method: MethodDescriptor
    /// Read a request's body as the method's arguments document (section 5.6, check 7). A body that does not read is
    /// `Decode` with subject `Arguments`.
    Read: string -> Result<ReadJob<'Context>, CallError>
}

/// Building a server's job entry from a bound method.
[<RequireQualifiedAccess>]
module JobEntry =

    /// The entry that serves a bound method of shape `job` with `handler`, the host's implementation. The handler
    /// reports how much of the work is done, from 0 to 1, through the function it is handed, and answers the result,
    /// or the one error the job ends in: `Declined` for an error of its own, `Rejected` for one a category names. A
    /// result the declared type does not admit is the server's fault, and fails the job `Rejected` with category
    /// `System`.
    let ofBinding
        (b: MethodBinding<'Arguments, 'Result>)
        (handler: 'Context -> 'Arguments -> (float -> unit) -> Async<Result<'Result, CallError>>)
        : JobEntry<'Context> =
        {
            Method = b.Method
            Read =
                fun text ->
                    match MethodBinding.readArguments b text with
                    | Error refusal -> Error(CallError.Decode(DecodeSubject.Arguments, [ refusal ]))
                    | Ok(admitted, typed) ->
                        Ok {
                            Arguments = admitted
                            Run =
                                fun context report -> async {
                                    let! answer = handler context typed report

                                    return
                                        match answer with
                                        | Error e -> Error e
                                        | Ok result ->
                                            MethodBinding.writeResult b result
                                            |> Result.mapError (fun reason ->
                                                CallError.Rejected(
                                                    Category.System,
                                                    $"the result of {MethodDescriptor.name b.Method} could not be written: {reason}"
                                                ))
                                }
                        }
        }
