// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

/// Version negotiation (specification section 7): the header a request states its schema version in, what a server
/// answers, and what a caller sends.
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
