// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

/// Bytes read as UTF-8 that refuses a malformed sequence (specification section 2.1), written out so that .NET and
/// Fable read the same bytes the same way: an overlong form, an encoded surrogate, a code point past U+10FFFF, a
/// stray continuation byte and a sequence cut short are all refused. A byte order mark is kept, as the character it is,
/// for the reader to refuse (section 2.6). A server reads a request's body with it, and the binary reader a text
/// string (section 10.2).
[<RequireQualifiedAccess>]
module Utf8 =

    let private continuation (b: byte) = b &&& 0xC0uy = 0x80uy

    /// The text the bytes encode, or `None` when they are not UTF-8.
    let decode (bytes: byte[]) : string option =
        let out = System.Text.StringBuilder(bytes.Length)
        let mutable i = 0
        let mutable ok = true

        let append (codePoint: int) =
            if codePoint < 0x10000 then
                out.Append(char codePoint) |> ignore
            else
                let v = codePoint - 0x10000

                out.Append(char (0xD800 + (v >>> 10))).Append(char (0xDC00 + (v &&& 0x3FF)))
                |> ignore

        while ok && i < bytes.Length do
            let lead = int bytes.[i]

            // The length of the sequence, the bits the lead byte carries, and the least code point it may encode.
            let length, initial, least =
                if lead < 0x80 then
                    1, lead, 0
                elif lead >= 0xC2 && lead <= 0xDF then
                    2, lead &&& 0x1F, 0x80
                elif lead >= 0xE0 && lead <= 0xEF then
                    3, lead &&& 0x0F, 0x800
                elif lead >= 0xF0 && lead <= 0xF4 then
                    4, lead &&& 0x07, 0x10000
                else
                    0, 0, 0

            if length = 0 || i + length > bytes.Length then
                ok <- false
            else
                let mutable codePoint = initial
                let mutable k = 1

                while ok && k < length do
                    let b = bytes.[i + k]

                    if continuation b then
                        codePoint <- (codePoint <<< 6) ||| (int b &&& 0x3F)
                        k <- k + 1
                    else
                        ok <- false

                if
                    ok
                    && (codePoint < least
                        || codePoint > 0x10FFFF
                        || (codePoint >= 0xD800 && codePoint <= 0xDFFF))
                then
                    ok <- false

                if ok then
                    append codePoint
                    i <- i + length

        if ok then Some(out.ToString()) else None
