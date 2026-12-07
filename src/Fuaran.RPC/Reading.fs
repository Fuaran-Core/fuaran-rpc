// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open Fuaran.Core

/// Reading a text by section 2.6 of the specification: `Fuaran.Core.Wire`'s strict reader, after one step it does
/// not take. The reader refuses an escape that names an unpaired surrogate, where the specification reads it as U+FFFD
/// (DECISIONS.md D5).
module internal Reading =

    let private hexDigit (c: char) : int =
        if c >= '0' && c <= '9' then int c - int '0'
        elif c >= 'a' && c <= 'f' then int c - int 'a' + 10
        elif c >= 'A' && c <= 'F' then int c - int 'A' + 10
        else -1

    /// The code unit a `\uXXXX` escape at `at` names, if one is there.
    let private escapeAt (text: string) (at: int) : int option =
        if at + 5 < text.Length && text.[at] = '\\' && text.[at + 1] = 'u' then
            let digits = [ for k in at + 2 .. at + 5 -> hexDigit text.[k] ]

            if List.forall (fun d -> d >= 0) digits then
                Some(digits |> List.fold (fun n d -> n * 16 + d) 0)
            else
                None
        else
            None

    let private isHigh (u: int) = u >= 0xD800 && u <= 0xDBFF
    let private isLow (u: int) = u >= 0xDC00 && u <= 0xDFFF

    /// The text with every escape of an unpaired surrogate inside a string replaced by the escape of U+FFFD, which has
    /// the same length, so a refusal's position is unchanged. Nothing else moves: an escaped pair stays a pair, and
    /// text outside a string, where an escape is already a refusal, is copied as it is.
    let replaceUnpairedEscapes (text: string) : string =
        if not (text.Contains "\\u") then
            text
        else
            let out = System.Text.StringBuilder(text.Length)
            let mutable i = 0
            let mutable inString = false

            while i < text.Length do
                let c = text.[i]

                if not inString then
                    if c = '"' then
                        inString <- true

                    out.Append c |> ignore
                    i <- i + 1
                elif c = '"' then
                    inString <- false
                    out.Append c |> ignore
                    i <- i + 1
                elif c = '\\' && i + 1 < text.Length then
                    match escapeAt text i with
                    | Some high when isHigh high ->
                        match escapeAt text (i + 6) with
                        | Some low when isLow low ->
                            out.Append(text.Substring(i, 12)) |> ignore
                            i <- i + 12
                        | _ ->
                            out.Append "\\uFFFD" |> ignore
                            i <- i + 6
                    | Some low when isLow low ->
                        out.Append "\\uFFFD" |> ignore
                        i <- i + 6
                    | _ ->
                        out.Append(text.Substring(i, 2)) |> ignore
                        i <- i + 2
                else
                    out.Append c |> ignore
                    i <- i + 1

            out.ToString()

    /// A text read by section 2.6: white space, member order and escapes as RFC 8259 allows them; `null`, a repeated
    /// member, a non-finite number and an integer past 2^53 refused `InvalidJson`; nesting past 512 refused
    /// `LimitExceeded`.
    let parse (text: string) : Result<JVal, DecodeError> =
        Decoder.parse ReadOptions.strict (replaceUnpairedEscapes text)
