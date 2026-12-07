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

    /// A media type and its parameters: the type in lower case, each parameter as a lower-case name and its value.
    let private mediaType (value: string) : string * (string * string) list =
        match value.Split(';') |> List.ofArray with
        | [] -> "", []
        | first :: parameters ->
            first.Trim().ToLowerInvariant(),
            parameters
            |> List.map (fun p ->
                match p.IndexOf '=' with
                | -1 -> p.Trim().ToLowerInvariant(), ""
                | at -> p.Substring(0, at).Trim().ToLowerInvariant(), p.Substring(at + 1).Trim())

    /// Whether `Accept` fields admit a media type (check 4 of section 5.6): no field admits every type; otherwise a
    /// media range of it, of every `application` type or of every type, whose weight is not zero. Several fields are
    /// read as one list, as HTTP joins them.
    let admits (media: string) (accept: string list) : bool =
        List.isEmpty accept
        || accept
           |> List.collect (fun v -> v.Split(',') |> List.ofArray)
           |> List.exists (fun range ->
               let t, parameters = mediaType range

               let weightZero =
                   parameters
                   |> List.exists (fun (name, v) ->
                       name = "q" && v.Length > 0 && v |> Seq.forall (fun c -> c = '0' || c = '.'))

               not weightZero && (t = media || t = "application/*" || t = "*/*"))

    /// The encoding a request is read and answered in, or the status it is refused with: checks 3 and 4 of section
    /// 5.6, as section 10.5 reads them for a server that serves the binary profile and as section 5.6 states them for
    /// one that does not. `contentType` and `accept` are the values of the request's fields of those names, one per
    /// field line.
    ///
    /// Check 3: exactly one `Content-Type`, which is `application/json` with `charset=utf-8` and no other parameter,
    /// or, when the binary profile is served, `application/cbor` with no parameter; otherwise `Error 415`. Check 4:
    /// an `Accept` field, when present, admits the media type of that encoding: a media range of it, of every
    /// `application` type or of every type, whose weight is not zero; otherwise `Error 406`. Several fields are read
    /// as one list, as HTTP joins them.
    let encoding (servesBinary: bool) (contentType: string list) (accept: string list) : Result<Encoding, int> =
        let sent =
            match contentType with
            | [ value ] ->
                match mediaType value with
                | "application/json", parameters when
                    parameters
                    |> List.forall (fun (name, v) ->
                        name = "charset"
                        && System.String.Equals(v.Trim('"'), "utf-8", System.StringComparison.OrdinalIgnoreCase))
                    ->
                    Some Encoding.Json
                | "application/cbor", [] when servesBinary -> Some Encoding.Binary
                | _ -> None
            | _ -> None

        match sent with
        | None -> Error 415
        | Some encoding ->
            if admits (Encoding.mediaType encoding) accept then
                Ok encoding
            else
                Error 406
