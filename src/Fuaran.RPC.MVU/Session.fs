// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.MVU

/// The session a caller's idempotency keys are made in: a nonce drawn at random when the session began, and the
/// number of times the session has been loaded. A page that reloads keeps its nonce where it keeps the session and
/// loads the next incarnation; a page that kept nothing begins a new session with a new nonce. Either way no key of
/// an earlier load is made again.
type Session = private {
    nonce: string
    incarnation: int
} with

    /// The session's nonce.
    member this.Nonce = this.nonce

    /// Which load of the session this is, from one.
    member this.Incarnation = this.incarnation

/// Beginning, restoring and reloading a session.
[<RequireQualifiedAccess>]
module Session =

    let private admitted (c: char) : bool =
        (c >= 'a' && c <= 'z')
        || (c >= 'A' && c <= 'Z')
        || (c >= '0' && c <= '9')
        || c = '-'
        || c = '_'

    /// The session with this nonce at this incarnation: what a host that stored both reads back. The nonce is at
    /// least one of the ASCII letters, the digits, `-` and `_`, which is what keeps a key's four parts apart; the
    /// incarnation is at least one.
    let restore (nonce: string) (incarnation: int) : Result<Session, string> =
        if nonce = "" then
            Error "a session's nonce is not empty"
        elif not (Seq.forall admitted nonce) then
            Error "a session's nonce holds only ASCII letters, digits, '-' and '_'"
        elif incarnation < 1 then
            Error "a session's incarnation is at least one"
        else
            Ok {
                nonce = nonce
                incarnation = incarnation
            }

    /// A session that begins now: a nonce drawn from `nonce`, at its first incarnation. The source is the host's,
    /// and how hard its draws are to guess or to repeat is the source's to answer for.
    let start (nonce: unit -> string) : Result<Session, string> = restore (nonce ()) 1

    /// The same session, loaded again: its next incarnation.
    let reload (session: Session) : Session = {
        session with
            incarnation = session.incarnation + 1
    }

/// The key a call is recognised by when it is sent again: one per call, the same on every attempt.
[<RequireQualifiedAccess>]
module IdempotencyKey =

    /// The key of the call at `position` in `step` of a session: the nonce, the incarnation, the step and the
    /// position, joined by full stops. No part holds a full stop, so two keys are equal only when all four parts
    /// are.
    let make (session: Session) (step: int64) (position: int) : string =
        session.Nonce
        + "."
        + string session.Incarnation
        + "."
        + string step
        + "."
        + string position
