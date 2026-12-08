// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.MVU

/// The session a caller's idempotency keys are made in: a nonce drawn at random when the session began, and the
/// number of times the runtime has started counting its steps afresh in it. A key's other parts are the placement
/// the `Fuaran.MVU` runtime hands an effect, which runs on across a restore of the runtime's log and starts again
/// from zero when the runtime boots afresh. So a page that restores the runtime from its log restores the session at
/// the same incarnation, and an effect the restore sends again carries the key its first attempt carried; a page that
/// boots the runtime afresh keeps its nonce and loads the next incarnation (`reload`); a page that kept nothing begins
/// a new session with a new nonce. In no case is a key of an earlier load made for another call.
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

    /// The same session, its runtime booted afresh rather than restored from its log: its next incarnation.
    let reload (session: Session) : Session = {
        session with
            incarnation = session.incarnation + 1
    }

/// The key a call is recognised by when it is sent again: one per call, the same on every attempt.
[<RequireQualifiedAccess>]
module IdempotencyKey =

    /// The key of the call at `position` in `step` of a session: the nonce, the incarnation, the step and the
    /// position, joined by full stops. The performer passes the placement the runtime hands the call's effect: the
    /// sequence number of the step that emitted it, and its position among that step's effects. No part holds a full
    /// stop, so two keys are equal only when all four parts are.
    let make (session: Session) (step: int64) (position: int) : string =
        session.Nonce
        + "."
        + string session.Incarnation
        + "."
        + string step
        + "."
        + string position
