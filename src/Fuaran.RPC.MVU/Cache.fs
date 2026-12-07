// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.MVU

open Fuaran.Core.Idl
open Fuaran.RPC

/// The answers a caller may reuse: those of methods that declare a cache lifetime (`readPolicy` `cached`), each for
/// that long. An answer is held under the identity the call was made under, the method and the arguments document, so
/// a lookup under another identity finds nothing. Times are the caller's clock, in milliseconds from any fixed
/// origin. One cache may serve several performers. It is not safe to share between threads without the host's lock.
[<Sealed>]
type ReadCache() =
    // The reply body and the time it stops being reusable.
    let mutable entries: Map<string * string * string, string option * int64> =
        Map.empty

    let lifetime (d: MethodDescriptor) : int option =
        match d.Method.ReadPolicy with
        | MethodReadPolicy.Cached seconds -> Some seconds
        | _ -> None

    /// How many answers are held.
    member _.Count: int = entries.Count

    /// The answer held for these arguments of this method under this identity, while it may still be reused.
    member _.Find(principal: string, d: MethodDescriptor, body: string, now: int64) : string option option =
        match entries.TryFind((principal, MethodDescriptor.name d, body)) with
        | Some(reply, until) when now < until -> Some reply
        | _ -> None

    /// Hold an answer, from `now` for the method's declared lifetime; a method that declares none holds nothing.
    /// Answers whose time has passed are dropped as this one is added.
    member _.Store(principal: string, d: MethodDescriptor, body: string, reply: string option, now: int64) : unit =
        match lifetime d with
        | None -> ()
        | Some seconds ->
            entries <-
                entries
                |> Map.filter (fun _ (_, until) -> now < until)
                |> Map.add (principal, MethodDescriptor.name d, body) (reply, now + int64 seconds * 1000L)

    /// Drop every answer of the named methods (`<contract>.<method>`), under every identity: what a write that
    /// makes them stale asks for.
    member _.Invalidate(methods: Set<string>) : unit =
        entries <- entries |> Map.filter (fun (_, name, _) _ -> not (methods.Contains name))
