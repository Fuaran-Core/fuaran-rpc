// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open Fuaran.Core

/// The error envelope (specification section 6): a `CallError` as the one JSON document a failed call is answered
/// with, written in canonical text and read by the rules of section 6.9. The values inside it are read and written by
/// `Fuaran.Core.Wire`: the reader, the decode layer, the refusal object (`DecodeError`) and the canonical writer.
[<RequireQualifiedAccess>]
module Envelope =

    let private reasons = [
        "unknownMethod", RefusalReason.UnknownMethod
        "policy", RefusalReason.Policy
        "approval", RefusalReason.Approval
    ]

    let private subjects = [ "arguments", DecodeSubject.Arguments; "reply", DecodeSubject.Reply ]

    /// The category names. `rateLimit` names the case that carries its seconds, which are read beside it.
    let private categories = [
        "user", Some Category.User
        "validation", Some Category.Validation
        "auth", Some Category.Auth
        "notFound", Some Category.NotFound
        "rateLimit", None
        "system", Some Category.System
    ]

    let private spell (table: (string * 'T) list) (value: 'T) : string =
        table |> List.find (fun (_, v) -> v = value) |> fst

    let private categoryName (c: Category) : string =
        match c with
        | Category.RateLimit _ -> "rateLimit"
        | other -> spell categories (Some other)

    /// The envelope as a wire value. Members are laid out as section 6.1 names them; the canonical writer orders them.
    let toJson (e: CallError) : JVal =
        let typed (tag: string) (members: (string * JVal) list) = JObj(("$type", JStr tag) :: members)

        match e with
        | CallError.Refused(reason, message) ->
            typed "refused" [ "message", JStr message; "reason", JStr(spell reasons reason) ]
        | CallError.Decode(subject, errors) ->
            typed "decode" [
                "errors", JArr(errors |> List.map DecodeError.toJson)
                "subject", JStr(spell subjects subject)
            ]
        | CallError.Rejected(category, message) ->
            typed "rejected" [
                "category", JStr(categoryName category)
                "message", JStr message
                match category with
                | Category.RateLimit seconds -> "retryAfterSeconds", JInt seconds
                | _ -> ()
            ]
        | CallError.Transport(message, status) ->
            typed "transport" [
                "message", JStr message
                match status with
                | Some s -> "status", JInt s
                | None -> ()
            ]
        | CallError.VersionUnsupported(requested, served) ->
            typed "versionUnsupported" [
                match requested with
                | Some r -> "requested", JInt r
                | None -> ()
                "served", JArr(served |> List.map JInt)
            ]
        | CallError.Cancelled -> typed "cancelled" []
        | CallError.Declined message -> typed "declined" [ "message", JStr message ]

    // ---- reading (section 6.9) ----

    /// A check on a value already read, refused `OutOfRange` at the value.
    let private within (expected: string) (holds: 'T -> bool) (show: 'T -> string) : 'T -> Result<'T, _> =
        fun v ->
            if holds v then
                Ok v
            else
                Error(RootDecodeCode.OutOfRange, expected, show v)

    let private positive = within "a positive integer" (fun n -> n > 0) string

    let private message = Decoder.field "message" Decoder.str

    /// One item of `errors`: the refusal object `Fuaran.Core.Wire` writes and reads (`DecodeError.toJson` /
    /// `DecodeError.decoder`), located as section 6.9 locates a fault in a path: an item that is neither a string nor
    /// an integer is refused `WrongKind` at the item, and an index below zero `OutOfRange` at the item.
    let private refusal: Decoder<DecodeError> =
        let pathItem (step: JVal) : Result<unit, DecodeError> =
            match step with
            | JStr _ -> Ok()
            | JInt i when i >= 0 -> Ok()
            | JInt i -> Error(DecodeError.make DecodeCode.OutOfRange "an index of zero or more" (string i))
            | other -> Error(Decoder.wrongKind "a member name or an item index" other)

        let path =
            Decoder.optField "path" (Decoder.mapListIndexed (fun _ -> pathItem))
            |> Decoder.map ignore

        fun item ->
            match DecodeError.decoder item with
            | Ok d -> path item |> Result.map (fun () -> d)
            | Error e when e.Path = [ PathSegment.Key "path" ] ->
                match path item with
                | Error located -> Error located
                | Ok() -> Error e
            | Error e -> Error e

    let private refusals: Decoder<DecodeError list> =
        Decoder.mapListIndexed (fun _ -> refusal)
        |> Decoder.andThen (within "one refusal or more" (not << List.isEmpty) (fun _ -> "no refusal"))

    let private served: Decoder<int list> =
        let ascending (xs: int list) =
            List.forall (fun n -> n > 0) xs
            && (xs |> List.pairwise |> List.forall (fun (a, b) -> a < b))

        Decoder.mapListIndexed (fun _ -> Decoder.int)
        |> Decoder.andThen (
            within
                "positive integers, ascending, at least one"
                (fun xs -> not (List.isEmpty xs) && ascending xs)
                (fun xs -> "[" + (xs |> List.map string |> String.concat ",") + "]")
        )

    let private map2 (f: 'A -> 'B -> 'C) (a: Decoder<'A>) (b: Decoder<'B>) : Decoder<'C> =
        fun el -> a el |> Result.bind (fun x -> b el |> Result.map (f x))

    let private rejected: Decoder<CallError> =
        Decoder.field "category" (Decoder.oneOf categories)
        |> Decoder.bind (fun category ->
            let named: Decoder<Category> =
                match category with
                | Some c -> Decoder.succeed c
                | None ->
                    Decoder.field "retryAfterSeconds" (Decoder.int |> Decoder.andThen positive)
                    |> Decoder.map Category.RateLimit

            map2 (fun c m -> CallError.Rejected(c, m)) named message)

    /// The envelope a wire value holds, by section 6.9: a member this version does not define is ignored, in the
    /// envelope and in each object inside it, and everything else is read strictly. The first fault is answered.
    let ofJson: Decoder<CallError> =
        Decoder.tagDispatch "$type" [
            "refused",
            map2 (fun r m -> CallError.Refused(r, m)) (Decoder.field "reason" (Decoder.oneOf reasons)) message
            "decode",
            map2
                (fun es s -> CallError.Decode(s, es))
                (Decoder.field "errors" refusals)
                (Decoder.field "subject" (Decoder.oneOf subjects))
            "rejected", rejected
            "transport",
            map2
                (fun m s -> CallError.Transport(m, s))
                message
                (Decoder.optField
                    "status"
                    (Decoder.int
                     |> Decoder.andThen (within "an HTTP status from 100 to 599" (fun s -> s >= 100 && s <= 599) string)))
            "versionUnsupported",
            map2
                (fun r s -> CallError.VersionUnsupported(r, s))
                (Decoder.optField "requested" (Decoder.int |> Decoder.andThen positive))
                (Decoder.field "served" served)
            "cancelled", Decoder.succeed CallError.Cancelled
            "declined", message |> Decoder.map CallError.Declined
        ]

    /// Read an envelope from its text: the text by section 2.6 (`Reading.parse`), then the
    /// envelope by section 6.9. A caller that cannot read an error reply does not report this refusal as the call's
    /// outcome: section 5.7 makes that outcome `Transport` with the reply's status.
    let read (text: string) : Result<CallError, DecodeError> =
        Reading.parse text |> Result.bind ofJson

    let private hasUnpairedSurrogate (s: string) : bool =
        let len = s.Length
        let mutable i = 0
        let mutable unpaired = false

        while i < len && not unpaired do
            let u = int s.[i]

            if u >= 0xD800 && u <= 0xDBFF then
                if i + 1 < len && int s.[i + 1] >= 0xDC00 && int s.[i + 1] <= 0xDFFF then
                    i <- i + 2
                else
                    unpaired <- true
            elif u >= 0xDC00 && u <= 0xDFFF then
                unpaired <- true
            else
                i <- i + 1

        unpaired

    let private validText (s: string) : Result<unit, string> =
        if hasUnpairedSurrogate s then
            Error "the envelope holds an unpaired surrogate"
        else
            Ok()

    let private validDecodeError (d: DecodeError) : Result<unit, string> =
        let rec checkPath (segments: PathSegment list) =
            match segments with
            | [] -> Ok()
            | PathSegment.Key k :: rest ->
                if hasUnpairedSurrogate k then
                    Error "the envelope holds an unpaired surrogate"
                else
                    checkPath rest
            | PathSegment.Index idx :: rest ->
                if idx < 0 then
                    Error $"a path index must be zero or more, got {idx}"
                else
                    checkPath rest

        validText d.Expected
        |> Result.bind (fun () -> validText d.Message)
        |> Result.bind (fun () -> checkPath d.Path)

    let private validate (e: CallError) : Result<unit, string> =
        match e with
        | CallError.Refused(_, message) -> validText message
        | CallError.Decode(_, []) -> Error "decode errors must hold one refusal or more"
        | CallError.Decode(_, errors) ->
            let rec checkAll =
                function
                | [] -> Ok()
                | err :: rest -> validDecodeError err |> Result.bind (fun () -> checkAll rest)

            checkAll errors
        | CallError.Rejected(Category.RateLimit seconds, _) when seconds <= 0 ->
            Error $"retryAfterSeconds must be a positive integer, got {seconds}"
        | CallError.Rejected(_, message) -> validText message
        | CallError.Transport(_, Some status) when status < 100 || status > 599 ->
            Error $"transport status must be an HTTP status from 100 to 599, got {status}"
        | CallError.Transport(message, _) -> validText message
        | CallError.VersionUnsupported(Some requested, _) when requested <= 0 ->
            Error $"requested version must be a positive integer, got {requested}"
        | CallError.VersionUnsupported(_, servedVersions) ->
            let strictlyAscending =
                not (List.isEmpty servedVersions)
                && List.forall (fun n -> n > 0) servedVersions
                && (servedVersions |> List.pairwise |> List.forall (fun (a, b) -> a < b))

            if strictlyAscending then
                Ok()
            else
                Error "served must be positive integers, ascending, at least one"
        | CallError.Cancelled -> Ok()
        | CallError.Declined message -> validText message

    /// The envelope as a validated wire value without serialising or reparsing text. Refuses any `CallError` a reader
    /// of this version would refuse (no refusal under `Decode`, a status outside 100 to 599, a retry-after or a version
    /// that is not positive, `served` empty or not ascending, a path index below zero) or whose text would not read
    /// back as itself (a string holding an unpaired surrogate).
    let tryToJson (e: CallError) : Result<JVal, string> =
        validate e |> Result.map (fun () -> toJson e)

    /// Write an envelope in canonical text in a single pass. A `CallError` a reader of this version would refuse (no
    /// refusal under `Decode`, a status outside 100 to 599, a retry-after or a version that is not positive, `served`
    /// empty or not ascending, a path index below zero) or whose text would not read back as itself (a string holding
    /// an unpaired surrogate) is refused with the reason, so a host never writes an envelope a caller cannot read.
    let write (e: CallError) : Result<string, string> =
        tryToJson e |> Result.bind (Canonical.tryWrite Rendering.CrossHost)
