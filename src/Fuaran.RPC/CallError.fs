// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open Fuaran.Core

/// Why a call was not admitted (specification section 6.2).
[<RequireQualifiedAccess>]
type RefusalReason =
    /// The route names no method the server has registered.
    | UnknownMethod
    /// The host's policy does not admit the call.
    | Policy
    /// The call needed an approval on the server's side, and it was not given.
    | Approval

/// Which document could not be read (section 6.3): a request's arguments, read by a server, or a reply, read by a
/// caller.
[<RequireQualifiedAccess>]
type DecodeSubject =
    | Arguments
    | Reply

/// The closed set of categories a rejected call names (section 6.4). `RateLimit` carries the seconds after which a call
/// may succeed, so a rate-limited rejection without them cannot be built.
[<RequireQualifiedAccess>]
type Category =
    | User
    | Validation
    | Auth
    | NotFound
    | RateLimit of retryAfterSeconds: int
    | System

/// The one error a call can end in: the seven cases of the error envelope (section 6.1). A reply is
/// `Result<'T, CallError>`, one level deep: a method whose own answer is "a value, or my own error" answers its value
/// as the result and its error as `Declined`, so a reply never nests a second result inside the first.
[<RequireQualifiedAccess>]
type CallError =
    /// The call was not admitted (section 6.2).
    | Refused of reason: RefusalReason * message: string
    /// A document could not be read (section 6.3). `errors` holds one refusal or more, as `Fuaran.Core.Wire` writes
    /// them.
    | Decode of subject: DecodeSubject * errors: DecodeError list
    /// The method, or the host on its behalf, turned the call down for a reason a category names (section 6.4).
    | Rejected of category: Category * message: string
    /// A party could not be reached, or did not answer in this binding (section 6.5). `status` is an HTTP status, from
    /// 100 to 599, when there was one.
    | Transport of message: string * status: int option
    /// The request's schema version is not served (section 6.6). `requested` is absent when the request stated none
    /// that could be read; `served` is the method's versions, ascending.
    | VersionUnsupported of requested: int option * served: int list
    /// The call was abandoned before it finished (section 6.7).
    | Cancelled
    /// The method ran and answered an error of its own, which no category names (section 6.7): its message, passed on
    /// unclassified.
    | Declined of message: string

/// Projections of a call's outcome.
[<RequireQualifiedAccess>]
module CallError =

    /// The error of any reply, whatever its result type: the projection that lets one branch handle the failure of
    /// every call, however many result types the calls have.
    let ofReply (reply: Result<'T, CallError>) : CallError option =
        match reply with
        | Ok _ -> None
        | Error e -> Some e

    /// The status a server sends an envelope with by default (section 6.8), or `None` for a `Decode` of a reply, which
    /// a caller constructs and a server never sends. An `Auth` rejection is 403 here; a server that sends a challenge
    /// the caller can answer sends 401, which the table also admits.
    let defaultStatus (e: CallError) : int option =
        match e with
        | CallError.Refused(RefusalReason.UnknownMethod, _) -> Some 404
        | CallError.Refused((RefusalReason.Policy | RefusalReason.Approval), _) -> Some 403
        | CallError.Decode(DecodeSubject.Reply, _) -> None
        | CallError.Decode(DecodeSubject.Arguments, errors) ->
            if
                errors
                |> List.exists (fun d -> d.Code = DecodeCode.LimitExceeded && List.isEmpty d.Path)
            then
                Some 413
            else
                Some 400
        | CallError.Rejected(category, _) ->
            match category with
            | Category.User -> Some 400
            | Category.Validation -> Some 422
            | Category.Auth -> Some 403
            | Category.NotFound -> Some 404
            | Category.RateLimit _ -> Some 429
            | Category.System -> Some 500
        | CallError.Transport _ -> Some 502
        | CallError.VersionUnsupported _ -> Some 400
        | CallError.Cancelled -> Some 503
        | CallError.Declined _ -> Some 422
