// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

/// The encoding of a call's two documents, its arguments and its result: the text of the core profile, or the binary
/// encoding of the binary profile (specification sections 5.2 and 10).
[<RequireQualifiedAccess>]
type Encoding =
    | Json
    | Binary

/// The media type that names each encoding.
[<RequireQualifiedAccess>]
module Encoding =

    /// `application/json` (section 5.2) or `application/cbor` (section 10.5).
    let mediaType (encoding: Encoding) : string =
        match encoding with
        | Encoding.Json -> "application/json"
        | Encoding.Binary -> "application/cbor"

/// Negotiation: the schema version a request states, what a server answers and what a caller sends (specification
/// section 7), and the encoding a request chooses (sections 5.6 and 10.5).
[<RequireQualifiedAccess>]
module Negotiation =

    /// The request field that states the schema version a body is written under (section 7.2).
    [<Literal>]
    let Header = "Fuaran-Rpc-Schema"

    /// The greatest schema version, 2147483647, as text: a version is at most ten digits and, at ten, at most this.
    let private greatest = "2147483647"

    /// The version a field value states (section 7.2), or `None` when it states none: the value is decimal digits with
    /// no sign, no leading zero and nothing else, from 1 to 2147483647. Pass the value as HTTP gives it, with the white
    /// space around it removed. A request with no field states no version; two fields, which HTTP joins with a comma,
    /// state none either.
    let version (field: string) : int option =
        let digits = field |> Seq.forall (fun c -> c >= '0' && c <= '9')

        if
            field.Length = 0
            || field.Length > greatest.Length
            || not digits
            || field.[0] = '0'
            || (field.Length = greatest.Length
                && System.String.CompareOrdinal(field, greatest) > 0)
        then
            None
        else
            Some(field |> Seq.fold (fun n c -> n * 10 + int c - int '0') 0)

    /// What a server does at check 5 of section 5.6, the method resolved (section 7.3): read the request under the
    /// version it states when the method serves it; otherwise answer `VersionUnsupported`, with `requested` when the
    /// request stated a version and without it when it stated none, and `served` the method's versions, ascending.
    let serve (serves: int list) (stated: int option) : Result<int, CallError> =
        match stated with
        | Some v when List.contains v serves -> Ok v
        | _ -> Error(CallError.VersionUnsupported(stated, serves |> List.distinct |> List.sort))

    /// The version a caller sends first: the highest it speaks for the method (section 7.4).
    let first (spoken: int list) : int option =
        if List.isEmpty spoken then None else Some(List.max spoken)

    /// The version a caller chooses after `VersionUnsupported` (section 7.4): the greatest version that is both
    /// spoken and served, or `None`, when the envelope is the call's outcome. A caller that has already sent the
    /// chosen version for this call does not send it again.
    let choose (spoken: int list) (served: int list) : int option =
        spoken |> List.filter (fun v -> List.contains v served) |> first

    let private trimOws (s: string) : string = s.Trim([| ' '; '\t' |])

    let private isTokenChar (c: char) : bool =
        (c >= '0' && c <= '9')
        || (c >= 'A' && c <= 'Z')
        || (c >= 'a' && c <= 'z')
        || c = '!'
        || c = '#'
        || c = '$'
        || c = '%'
        || c = '&'
        || c = '\''
        || c = '*'
        || c = '+'
        || c = '-'
        || c = '.'
        || c = '^'
        || c = '_'
        || c = '`'
        || c = '|'
        || c = '~'

    let private isToken (s: string) : bool =
        s.Length > 0 && (s |> Seq.forall isTokenChar)

    /// Split `value` on `sep` outside RFC 9110 double-quoted strings, answering `None` when any quote or escape is
    /// unclosed.
    let private splitOutsideQuotes (sep: char) (value: string) : string list option =
        let parts = ResizeArray<string>()
        let mutable start = 0
        let mutable inQuotes = false
        let mutable ok = true
        let mutable i = 0

        while ok && i < value.Length do
            let c = value.[i]

            if inQuotes then
                if c = '\\' then
                    if i + 1 >= value.Length then ok <- false else i <- i + 1
                elif c = '"' then
                    inQuotes <- false
            elif c = '"' then
                inQuotes <- true
            elif c = sep then
                parts.Add(value.Substring(start, i - start))
                start <- i + 1

            i <- i + 1

        if not ok || inQuotes then
            None
        else
            parts.Add(value.Substring start)
            Some(List.ofSeq parts)

    /// Parse one RFC 9110 parameter value (token or quoted-string), answering `(value, quoted)` or `None`.
    let private parseParamValue (raw: string) : (string * bool) option =
        if raw.Length = 0 then
            None
        elif raw.[0] = '"' then
            let out = System.Text.StringBuilder(raw.Length)
            let mutable i = 1
            let mutable result: (string * bool) option = None
            let mutable failed = false

            while not failed && result.IsNone && i < raw.Length do
                let c = raw.[i]

                if c = '\\' then
                    if i + 1 >= raw.Length then
                        failed <- true
                    else
                        out.Append raw.[i + 1] |> ignore
                        i <- i + 2
                elif c = '"' then
                    if i = raw.Length - 1 then
                        result <- Some(out.ToString(), true)
                    else
                        failed <- true
                else
                    out.Append c |> ignore
                    i <- i + 1

            result
        elif isToken raw then
            Some(raw, false)
        else
            None

    /// Parse one media type or media range and its `;`-separated parameters, answering `None` when malformed.
    let private parseMediaRange (value: string) : (string * (string * string * bool) list) option =
        match splitOutsideQuotes ';' value with
        | None
        | Some [] -> None
        | Some(first :: rawParams) ->
            let media = (trimOws first).ToLowerInvariant()
            let slash = media.IndexOf '/'

            let validMedia =
                slash > 0
                && media.IndexOf('/', slash + 1) = -1
                && isToken (media.Substring(0, slash))
                && isToken (media.Substring(slash + 1))
                && (media.Substring(0, slash) <> "*" || media = "*/*")

            if not validMedia then
                None
            else
                let rec readParams acc remaining =
                    match remaining with
                    | [] -> Some(media, List.rev acc)
                    | raw :: rest ->
                        let seg = trimOws raw
                        let eq = seg.IndexOf '='

                        if eq <= 0 then
                            None
                        else
                            let name = seg.Substring(0, eq).ToLowerInvariant()

                            if not (isToken name) then
                                None
                            else
                                match parseParamValue (seg.Substring(eq + 1)) with
                                | None -> None
                                | Some(v, quoted) -> readParams ((name, v, quoted) :: acc) rest

                readParams [] rawParams

    /// Whether an unquoted `q` parameter value satisfies RFC 9110 section 12.4.2 (`0` with up to three digits, or `1`
    /// with up to three zeros) and represents a positive weight (> 0), or `None` when it is not a valid qvalue.
    let private qPositive (v: string) : bool option =
        if v.Length = 0 then
            None
        elif v.[0] = '0' then
            if v.Length = 1 then
                Some false
            elif v.[1] = '.' then
                let rest = v.Substring 2

                if rest.Length <= 3 && (rest |> Seq.forall (fun c -> c >= '0' && c <= '9')) then
                    Some(rest |> Seq.exists (fun c -> c <> '0'))
                else
                    None
            else
                None
        elif v.[0] = '1' then
            if v.Length = 1 then
                Some true
            elif v.[1] = '.' then
                let rest = v.Substring 2

                if rest.Length <= 3 && (rest |> Seq.forall (fun c -> c = '0')) then
                    Some true
                else
                    None
            else
                None
        else
            None

    /// Whether `Accept` fields admit a media type (check 4 of section 5.6, RFC 9110 section 12.5.1): no field admits
    /// every type; otherwise every range must be well formed (no unclosed quotes, no duplicate `charset` or `q`, and
    /// unquoted RFC 9110 section 12.4.2 qvalues), and the most specific matching media range (exact media type, then
    /// type wildcard, then catch-all wildcard) decides, admitting the type when its weight is greater than zero.
    /// Several fields are read as one list, as HTTP joins them.
    let admits (media: string) (accept: string list) : bool =
        if List.isEmpty accept then
            true
        else
            let target = (trimOws media).ToLowerInvariant()

            let typeWildcard =
                match target.IndexOf '/' with
                | -1 -> None
                | slash -> Some(target.Substring(0, slash) + "/*")

            let splitAll =
                (Some [], accept)
                ||> List.fold (fun acc line ->
                    match acc, splitOutsideQuotes ',' line with
                    | Some prev, Some parts -> Some(prev @ parts)
                    | _ -> None)

            match splitAll with
            | None -> false
            | Some rawRanges ->
                let rec evalRanges matches remaining =
                    match remaining with
                    | [] -> Some(List.rev matches)
                    | rawRange :: rest ->
                        let trimmed = trimOws rawRange

                        if trimmed.Length = 0 then
                            evalRanges matches rest
                        else
                            match parseMediaRange trimmed with
                            | None -> None
                            | Some(t, parameters) ->
                                let charsets =
                                    parameters |> List.filter (fun (n, _, _) -> n = "charset") |> List.length

                                let qs = parameters |> List.filter (fun (n, _, _) -> n = "q")

                                let weight =
                                    if charsets > 1 then
                                        None
                                    else
                                        match qs with
                                        | [] -> Some true
                                        | [ (_, qv, false) ] -> qPositive qv
                                        | _ -> None

                                match weight with
                                | None -> None
                                | Some positive ->
                                    let specificity =
                                        if t = target then 3
                                        elif typeWildcard = Some t then 2
                                        elif t = "*/*" then 1
                                        else 0

                                    let nextMatches =
                                        if specificity > 0 then
                                            (specificity, positive) :: matches
                                        else
                                            matches

                                    evalRanges nextMatches rest

                match evalRanges [] rawRanges with
                | None
                | Some [] -> false
                | Some matches ->
                    let best = matches |> List.map fst |> List.max
                    matches |> List.exists (fun (spec, ok) -> spec = best && ok)

    /// The encoding a request is read and answered in, or the status it is refused with: checks 3 and 4 of section
    /// 5.6, as section 10.5 reads them for a server that serves the binary profile and as section 5.6 states them for
    /// one that does not. `contentType` and `accept` are the values of the request's fields of those names, one per
    /// field line.
    ///
    /// Check 3: exactly one `Content-Type`, which is `application/json` with at most one `charset=utf-8` parameter and
    /// no other parameter, or, when the binary profile is served, `application/cbor` with no parameter; otherwise
    /// `Error 415`. Check 4: an `Accept` field, when present, admits the media type of that encoding: a media range of
    /// it, of every `application` type or of every type, whose weight is not zero; otherwise `Error 406`. Several
    /// fields are read as one list, as HTTP joins them.
    let encoding (servesBinary: bool) (contentType: string list) (accept: string list) : Result<Encoding, int> =
        let sent =
            match contentType with
            | [ value ] ->
                match parseMediaRange value with
                | Some("application/json", []) -> Some Encoding.Json
                | Some("application/json", [ ("charset", v, _) ]) when
                    System.String.Equals(v, "utf-8", System.StringComparison.OrdinalIgnoreCase)
                    ->
                    Some Encoding.Json
                | Some("application/cbor", []) when servesBinary -> Some Encoding.Binary
                | _ -> None
            | _ -> None

        match sent with
        | None -> Error 415
        | Some encoding ->
            if admits (Encoding.mediaType encoding) accept then
                Ok encoding
            else
                Error 406
