// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open System

/// W3C Trace Context `traceparent` header at version `00`: a total reader shared by the server and the client.
[<RequireQualifiedAccess>]
module Trace =

    /// The HTTP request header field that carries a W3C Trace Context `traceparent` value.
    [<Literal>]
    let Header = "traceparent"

    /// The exact character length of a version-`00` `traceparent` value: `00-<32 hex>-<16 hex>-<2 hex>`.
    [<Literal>]
    let Length = 55

    let private isLowerHex (c: char) : bool =
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')

    let private isNonZeroHexSpan (value: string) (start: int) (length: int) : bool =
        let mutable ok = true
        let mutable anyNonZero = false
        let mutable i = 0

        while ok && i < length do
            let c = value.[start + i]

            if not (isLowerHex c) then
                ok <- false
            elif c <> '0' then
                anyNonZero <- true

            i <- i + 1

        ok && anyNonZero

    /// Whether `value` is a well-formed W3C Trace Context `traceparent` at version `00`: fifty-five characters
    /// `00-<32 lower-case hex>-<16 lower-case hex>-<2 lower-case hex>`, with neither the trace id nor the parent id
    /// all zeros. Total: raises nothing for any input on .NET or under Fable.
    let isTraceparent (value: string) : bool =
        not (String.IsNullOrEmpty value)
        && value.Length = Length
        && value.[0] = '0'
        && value.[1] = '0'
        && value.[2] = '-'
        && value.[35] = '-'
        && value.[52] = '-'
        && isNonZeroHexSpan value 3 32
        && isNonZeroHexSpan value 36 16
        && isLowerHex value.[53]
        && isLowerHex value.[54]

    /// Read a single `traceparent` header field value (white space already removed as HTTP gives it): `Some value`
    /// when it is well formed at version `00`, or `None` otherwise. Total: raises nothing for any input on .NET or
    /// under Fable.
    let tryRead (value: string) : string option =
        if isTraceparent value then Some value else None

    /// Read the `traceparent` carried by a request's header list: `Some value` when the headers contain exactly one
    /// `traceparent` field (matched ASCII case-insensitively) whose value is well formed at version `00`, and `None`
    /// when the field is absent, repeated, or not well formed. Total: raises nothing for any input on .NET or under
    /// Fable.
    let tryFromHeaders (headers: (string * string) list) : string option =
        let mutable found: string option = None
        let mutable count = 0

        for name, value in headers do
            if
                not (String.IsNullOrEmpty name)
                && String.Equals(name, Header, StringComparison.OrdinalIgnoreCase)
            then
                count <- count + 1

                if count = 1 then
                    found <- Some value

        if count = 1 then found |> Option.bind tryRead else None
