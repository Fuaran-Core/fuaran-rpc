// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open System
open Fuaran.Core
open Fuaran.Core.Idl

/// One item of the binary encoding (specification section 10.2): the seven kinds of CBOR data item the encoding
/// uses, and no other.
[<RequireQualifiedAccess>]
type CborItem =
    /// An integer from 0 to 2^64 - 1.
    | Unsigned of uint64
    /// An integer below zero, held as CBOR holds it: `Negative n` is -1 - n, so the least is -2^64.
    | Negative of uint64
    /// A float. Its width on the wire is the shortest that holds it, so the value does not carry one.
    | Float of float
    /// A text string.
    | Text of string
    /// A byte string.
    | Bytes of byte[]
    /// `true` or `false`.
    | Bool of bool
    /// An array: items in order.
    | Array of CborItem list
    /// A map from text strings to items. The order here is not the order written: the writer sorts.
    | Map of (string * CborItem) list

/// The bytes of an item (specification section 10.2): the one spelling a writer writes, and a reader that reads that
/// spelling and refuses every other. Written out over bytes and integers alone, so that .NET and Fable agree.
[<RequireQualifiedAccess>]
module Cbor =

    /// How deep arrays and maps may nest, counting the outermost as one (sections 2.6 and 10.2).
    [<Literal>]
    let MaxDepth = 512

    let private singleBits (x: float32) : uint32 =
        BitConverter.ToUInt32(BitConverter.GetBytes x, 0)

    let private singleOfBits (bits: uint32) : float32 =
        BitConverter.ToSingle(BitConverter.GetBytes bits, 0)

    /// The 16 bits of the half-precision float that holds exactly the value these 32 bits hold, when there is one.
    let private halfOfSingle (bits: uint32) : int option =
        let sign = int (bits >>> 31) <<< 15
        let exponent = int ((bits >>> 23) &&& 0xFFu)
        let mantissa = int (bits &&& 0x7FFFFFu)

        if exponent = 0xFF then
            if mantissa = 0 then Some(sign ||| 0x7C00) else None
        elif exponent = 0 then
            if mantissa = 0 then Some sign else None
        else
            let e = exponent - 127

            if e >= -14 && e <= 15 then
                if mantissa &&& 0x1FFF = 0 then
                    Some(sign ||| ((e + 15) <<< 10) ||| (mantissa >>> 13))
                else
                    None
            elif e >= -24 && e < -14 then
                // A half-precision subnormal: a whole number of units of 2^-24.
                let whole = 0x800000 ||| mantissa
                let shift = -e - 1

                if whole &&& ((1 <<< shift) - 1) = 0 then
                    Some(sign ||| (whole >>> shift))
                else
                    None
            else
                None

    /// The value 16 bits of half precision hold.
    let private halfValue (h: int) : float =
        let exponent = (h >>> 10) &&& 0x1F
        let mantissa = h &&& 0x3FF

        let magnitude =
            if exponent = 0 then
                float mantissa * (2.0 ** -24.0)
            elif exponent = 31 then
                (if mantissa = 0 then Double.PositiveInfinity else Double.NaN)
            else
                (1.0 + float mantissa / 1024.0) * (2.0 ** float (exponent - 15))

        if h >>> 15 = 1 then -magnitude else magnitude

    let private add (out: ResizeArray<byte>) (width: int) (n: uint64) =
        for k in width - 1 .. -1 .. 0 do
            out.Add(byte ((n >>> (8 * k)) &&& 0xFFUL))

    /// A head: the major type and its argument, in the shortest of the five forms.
    let private writeHead (out: ResizeArray<byte>) (major: int) (n: uint64) =
        let m = major <<< 5

        if n < 24UL then
            out.Add(byte (m ||| int n))
        elif n < 0x100UL then
            out.Add(byte (m ||| 24))
            add out 1 n
        elif n < 0x10000UL then
            out.Add(byte (m ||| 25))
            add out 2 n
        elif n < 0x100000000UL then
            out.Add(byte (m ||| 26))
            add out 4 n
        else
            out.Add(byte (m ||| 27))
            add out 8 n

    /// A float in the shortest of its three widths: one not-a-number, and one zero.
    let private writeFloat (out: ResizeArray<byte>) (value: float) =
        if Double.IsNaN value then
            out.Add 0xF9uy
            add out 2 0x7E00UL
        else
            let x = if value = 0.0 then 0.0 else value
            let bits = singleBits (float32 x)

            if float (singleOfBits bits) = x then
                match halfOfSingle bits with
                | Some h ->
                    out.Add 0xF9uy
                    add out 2 (uint64 h)
                | None ->
                    out.Add 0xFAuy
                    add out 4 (uint64 bits)
            else
                out.Add 0xFBuy
                add out 8 (uint64 (BitConverter.DoubleToInt64Bits x))

    let private compareBytes (a: byte[]) (b: byte[]) : int =
        let shared = min a.Length b.Length
        let mutable k = 0

        while k < shared && a.[k] = b.[k] do
            k <- k + 1

        if k < shared then
            compare a.[k] b.[k]
        else
            compare a.Length b.Length

    let private writeText (out: ResizeArray<byte>) (s: string) =
        let utf8 = Text.Encoding.UTF8.GetBytes s
        writeHead out 3 (uint64 utf8.Length)
        out.AddRange utf8

    let rec private writeItem (out: ResizeArray<byte>) (value: CborItem) =
        match value with
        | CborItem.Unsigned n -> writeHead out 0 n
        | CborItem.Negative n -> writeHead out 1 n
        | CborItem.Float f -> writeFloat out f
        | CborItem.Text s -> writeText out s
        | CborItem.Bytes b ->
            writeHead out 2 (uint64 b.Length)
            out.AddRange b
        | CborItem.Bool b -> out.Add(if b then 0xF5uy else 0xF4uy)
        | CborItem.Array items ->
            writeHead out 4 (uint64 items.Length)

            for e in items do
                writeItem out e
        | CborItem.Map entries ->
            let keyed =
                entries
                |> List.map (fun (key, e) ->
                    let spelt = ResizeArray<byte>()
                    writeText spelt key
                    spelt.ToArray(), e)
                |> List.sortWith (fun (a, _) (b, _) -> compareBytes a b)

            writeHead out 5 (uint64 keyed.Length)

            for key, e in keyed do
                out.AddRange key
                writeItem out e

    /// The one spelling of an item (section 10.2): heads in their shortest form, every length stated, a float in the
    /// shortest width that holds it, and a map's entries in the order of their keys' bytes. A map that holds a key
    /// twice is written with both entries, and no reader reads it: a caller builds a map with each key once.
    let write (value: CborItem) : byte[] =
        let out = ResizeArray<byte>()
        writeItem out value
        Array.init out.Count (fun i -> out.[i])

    exception private Refusal of DecodeError

    /// Bytes read as one item in its one spelling (section 10.2). Bytes that are not that are refused `InvalidJson`
    /// at the empty path, the code of a document that was not read at all: no bytes, bytes that end inside an item,
    /// bytes after it, a length that is not stated, a head or a float in a longer form than it needs, negative zero,
    /// a second not-a-number, a tag, a simple value other than `true` and `false`, a map key that is not a text
    /// string, a map's keys out of order or repeated, and a text string that is not UTF-8. Nesting past `MaxDepth`
    /// is refused `LimitExceeded` at the path of the first array or map that exceeds it.
    let read (bytes: byte[]) : Result<CborItem, DecodeError> =
        // The next byte to read.
        let at = ref 0

        let invalid (what: string) : 'a =
            raise (
                Refusal {
                    Code = DecodeCode.InvalidJson
                    Path = []
                    Expected = "one CBOR item in its one spelling"
                    Message = $"not valid CBOR: {what} at byte {at.Value}"
                }
            )

        let need (n: int) =
            if n > bytes.Length - at.Value then
                invalid "the bytes end inside an item"

        let unsigned (width: int) : uint64 =
            need width
            let mutable n = 0UL

            for k in 0 .. width - 1 do
                n <- (n <<< 8) ||| uint64 bytes.[at.Value + k]

            at.Value <- at.Value + width
            n

        // The argument of a head whose additional information is `info`, refused unless it is in its shortest form.
        let argument (info: int) : uint64 =
            if info < 24 then
                uint64 info
            else
                let width, least =
                    match info with
                    | 24 -> 1, 24UL
                    | 25 -> 2, 0x100UL
                    | 26 -> 4, 0x10000UL
                    | 27 -> 8, 0x100000000UL
                    | 31 -> invalid "an indefinite length"
                    | _ -> invalid "a reserved head"

                let n = unsigned width

                if n < least then
                    at.Value <- at.Value - width
                    invalid "a head that is not in its shortest form"

                n

        // A byte length the bytes left can hold: a byte string's or a text string's.
        let length (info: int) : int =
            let n = argument info

            if n > uint64 (bytes.Length - at.Value) then
                invalid "the bytes end inside an item"

            int n

        // Checked immediately after reading an array or map head, before reading item bytes (section 10.2).
        let enter (path: PathSegment list) (depth: int) =
            if depth + 1 > MaxDepth then
                raise (
                    Refusal(
                        DecodeError.make
                            DecodeCode.LimitExceeded
                            $"at most {MaxDepth} levels of nesting"
                            "an array or a map nested deeper"
                        |> DecodeError.within (List.rev path)
                    )
                )

        let slice (n: int) : byte[] =
            let taken = Array.sub bytes at.Value n
            at.Value <- at.Value + n
            taken

        let textOf (n: int) : string =
            match Utf8.decode (Array.sub bytes at.Value n) with
            | Some s ->
                at.Value <- at.Value + n
                s
            | None -> invalid "a text string that is not UTF-8"

        // `path` is the item's path, innermost step first; `depth` is how many arrays and maps enclose it.
        let rec read (path: PathSegment list) (depth: int) : CborItem =
            need 1
            let start = at.Value
            let major = int bytes.[start] >>> 5
            let info = int bytes.[start] &&& 31
            at.Value <- start + 1

            match major with
            | 0 -> CborItem.Unsigned(argument info)
            | 1 -> CborItem.Negative(argument info)
            | 2 -> CborItem.Bytes(slice (length info))
            | 3 -> CborItem.Text(textOf (length info))
            | 4 ->
                let n = argument info
                enter path depth
                let items = ResizeArray<CborItem>()
                let mutable k = 0UL

                while k < n do
                    items.Add(read (PathSegment.Index(int k) :: path) (depth + 1))
                    k <- k + 1UL

                CborItem.Array(List.ofSeq items)
            | 5 ->
                let n = argument info
                enter path depth
                let entries = ResizeArray<string * CborItem>()
                // The spelling of the key before the one being read.
                let mutable before: byte[] option = None
                let mutable k = 0UL

                while k < n do
                    need 1
                    let from = at.Value

                    if int bytes.[from] >>> 5 <> 3 then
                        invalid "a map key that is not a text string"

                    at.Value <- from + 1
                    let key = textOf (length (int bytes.[from] &&& 31))
                    let spelt = Array.sub bytes from (at.Value - from)

                    match before with
                    | Some earlier when compareBytes earlier spelt >= 0 ->
                        let twice = compareBytes earlier spelt = 0
                        at.Value <- from

                        invalid (
                            if twice then
                                "a map key written twice"
                            else
                                "map keys out of order"
                        )
                    | _ -> ()

                    before <- Some spelt
                    entries.Add(key, read (PathSegment.Key key :: path) (depth + 1))
                    k <- k + 1UL

                CborItem.Map(List.ofSeq entries)
            | 6 -> invalid "a tag"
            | _ ->
                match info with
                | 20 -> CborItem.Bool false
                | 21 -> CborItem.Bool true
                | 25
                | 26
                | 27 ->
                    let width = 1 <<< (info - 24)
                    let n = unsigned width

                    let value =
                        if width = 2 then halfValue (int n)
                        elif width = 4 then float (singleOfBits (uint32 n))
                        else BitConverter.Int64BitsToDouble(int64 n)

                    let one = ResizeArray<byte>()
                    writeFloat one value

                    if compareBytes (one.ToArray()) (Array.sub bytes start (at.Value - start)) <> 0 then
                        at.Value <- start
                        invalid "a float that is not in its one spelling"

                    CborItem.Float value
                | _ -> invalid "a simple value this encoding does not use"

        try
            let whole = read [] 0

            if at.Value <> bytes.Length then
                invalid "bytes after the item"

            Ok whole
        with Refusal e ->
            Error e

/// A binary document as the image of a JSON document (specification section 10.1): `toWire` takes an item, at a
/// declared type, to the wire value whose canonical text it stands for, and `ofWire` takes a wire value back to its
/// item. Neither judges a value. `toWire` refuses only what it must know to go on (an item of another kind than the
/// type takes, a member or a case the declaration does not name, an integer outside what the type's text can
/// spell), with the code and at the path section 4 gives the same fault; everything else is left to the one decoder
/// that judges the wire value, so a fault has one judge in both encodings.
module internal BinaryImage =

    let private ticksPerSecond = 10000000UL
    let private ticksPerDay = 864000000000UL
    let private int64Max = 9223372036854775807UL

    let private kindName (item: CborItem) : string =
        match item with
        | CborItem.Unsigned _
        | CborItem.Negative _ -> "an integer"
        | CborItem.Float _ -> "a float"
        | CborItem.Text _ -> "a text string"
        | CborItem.Bytes _ -> "a byte string"
        | CborItem.Bool _ -> "a bool"
        | CborItem.Array _ -> "an array"
        | CborItem.Map _ -> "a map"

    let private wrongKind (expected: string) (item: CborItem) : Result<'a, DecodeError> =
        Error(DecodeError.make DecodeCode.WrongKind expected (kindName item))

    let private outOfRange (expected: string) (found: string) : Result<'a, DecodeError> =
        Error(DecodeError.make DecodeCode.OutOfRange expected found)

    let private schemaFault (what: string) : Result<'a, DecodeError> =
        Error(DecodeError.make DecodeCode.SchemaFault "a type the binary encoding has an item for" what)

    let private under (step: PathSegment) (r: Result<'a, DecodeError>) : Result<'a, DecodeError> =
        r |> Result.mapError (DecodeError.under step)

    /// Every element's result in order, or the first refusal.
    let private all (results: Result<'a, 'e> list) : Result<'a list, 'e> =
        (results, Ok [])
        ||> List.foldBack (fun r acc ->
            match r, acc with
            | Error e, _ -> Error e
            | Ok _, Error e -> Error e
            | Ok v, Ok vs -> Ok(v :: vs))

    /// The fraction of a second a count of 100-nanosecond units below one second is: nothing when it is zero, else a
    /// point and one to seven digits, the last not zero (section 4.6).
    let private fraction (ticks: uint64) : string =
        if ticks = 0UL then
            ""
        else
            "." + (string ticks).PadLeft(7, '0').TrimEnd('0')

    let private timeOfDayText (ticks: uint64) : string =
        let seconds = ticks / ticksPerSecond
        let two (n: uint64) = (string n).PadLeft(2, '0')

        two (seconds / 3600UL)
        + ":"
        + two ((seconds / 60UL) % 60UL)
        + ":"
        + two (seconds % 60UL)
        + fraction (ticks % ticksPerSecond)

    let private durationText (negative: bool) (magnitude: uint64) : string =
        (if negative then "-" else "")
        + string (magnitude / ticksPerSecond)
        + fraction (magnitude % ticksPerSecond)
        + "s"

    /// An integer item as a sign and a magnitude, when the magnitude is at most 2^63.
    let private signed (item: CborItem) : (bool * uint64) option =
        match item with
        | CborItem.Unsigned n when n <= int64Max -> Some(false, n)
        | CborItem.Negative n when n <= int64Max -> Some(true, n + 1UL)
        | _ -> None

    let private isInteger (item: CborItem) : bool =
        match item with
        | CborItem.Unsigned _
        | CborItem.Negative _ -> true
        | _ -> false

    let private field (fields: IdlField list) (name: string) : IdlField option =
        fields |> List.tryFind (fun f -> f.Name = name)

    let private instantiateFields (subst: Map<string, IdlType>) (fields: IdlField list) : IdlField list =
        if Map.isEmpty subst then
            fields
        else
            fields
            |> List.map (fun f -> {
                f with
                    Type = TypeParams.substitute subst f.Type
            })

    let rec toWire (idl: Idl) (t: IdlType) (item: CborItem) : Result<JVal, DecodeError> =
        match t, item with
        | (TStr | TEnum _ | TDecimal), CborItem.Text s -> Ok(JStr s)
        | (TStr | TEnum _ | TDecimal), _ -> wrongKind "a text string" item
        | TInt, CborItem.Unsigned n when n <= 2147483647UL -> Ok(JInt(int n))
        | TInt, CborItem.Negative n when n <= 2147483647UL -> Ok(JInt(-1 - int n))
        | TInt, _ when isInteger item ->
            Error(DecodeError.make DecodeCode.WrongKind "an integer in the 32-bit range" "an integer outside it")
        | TInt, _ -> wrongKind "an integer" item
        | TFloat, CborItem.Float f ->
            Ok(
                match JVal.nonFiniteToken f with
                | Some token -> JStr token
                | None -> JFloat f
            )
        | TFloat, _ -> wrongKind "a float" item
        | TBool, CborItem.Bool b -> Ok(JBool b)
        | TBool, _ -> wrongKind "a bool" item
        | TInt64, _ when isInteger item ->
            match signed item with
            | Some(false, n) -> Ok(JStr(string n))
            | Some(true, n) -> Ok(JStr("-" + string n))
            | None -> outOfRange "an integer in the 64-bit range" "an integer outside it"
        | TInt64, _ -> wrongKind "an integer" item
        | TBytes, CborItem.Bytes b -> Ok(JStr(Convert.ToBase64String b))
        | TBytes, _ -> wrongKind "a byte string" item
        | TTimeOfDay, CborItem.Unsigned n when n < ticksPerDay -> Ok(JStr(timeOfDayText n))
        | TTimeOfDay, _ when isInteger item ->
            outOfRange "a count of 100-nanosecond units within one day" "an integer outside it"
        | TTimeOfDay, _ -> wrongKind "an integer" item
        | TDuration, _ when isInteger item ->
            match signed item with
            | Some(negative, magnitude) -> Ok(JStr(durationText negative magnitude))
            | None -> outOfRange "a count of 100-nanosecond units in the 64-bit range" "an integer outside it"
        | TDuration, _ -> wrongKind "an integer" item
        | TRecord(name, args), CborItem.Map entries ->
            match idl.Records |> List.tryFind (fun r -> r.Name = name) with
            | None -> schemaFault $"a record '{name}' the document does not declare"
            | Some r ->
                match TypeParams.bindRecord r args with
                | None ->
                    schemaFault
                        $"the record '{name}' declares {r.Params.Length} type parameter(s) and is applied to {args.Length}"
                | Some subst -> members idl (instantiateFields subst r.Fields) entries |> Result.map JObj
        | TUnion(name, args), CborItem.Map entries ->
            match idl.Unions |> List.tryFind (fun u -> u.Name = name) with
            | None -> schemaFault $"a union '{name}' the document does not declare"
            | Some u ->
                match TypeParams.bind u args with
                | None ->
                    schemaFault
                        $"the union '{name}' declares {u.Params.Length} type parameter(s) and is applied to {args.Length}"
                | Some subst ->
                    let discriminator = idl.Wire.Discriminator
                    let at = under (PathSegment.Key discriminator)

                    match entries |> List.tryFind (fun (key, _) -> key = discriminator) with
                    | None ->
                        at (Error(DecodeError.make DecodeCode.MissingField $"a member '{discriminator}'" discriminator))
                    | Some(_, CborItem.Text tag) ->
                        match u.Cases |> List.tryFind (fun c -> c.Tag = tag) with
                        | None ->
                            let cases = u.Cases |> List.map (fun c -> c.Tag) |> String.concat ", "
                            at (Error(DecodeError.make DecodeCode.UnknownTag $"one of {cases}" $"tag '{tag}'"))
                        | Some c ->
                            entries
                            |> List.filter (fun (key, _) -> key <> discriminator)
                            |> members idl (instantiateFields subst c.Fields)
                            |> Result.map (fun fields -> JObj((discriminator, JStr tag) :: fields))
                    | Some(_, other) -> at (wrongKind "a text string" other)
        | (TList element | TSet element), CborItem.Array items ->
            items
            |> List.mapi (fun k e -> toWire idl element e |> under (PathSegment.Index k))
            |> all
            |> Result.map JArr
        | TTuple components, CborItem.Array items ->
            if items.Length <> components.Length then
                outOfRange $"an array of {components.Length} items" $"an array of {items.Length} items"
            else
                List.zip components items
                |> List.mapi (fun k (part, e) -> toWire idl part e |> under (PathSegment.Index k))
                |> all
                |> Result.map JArr
        | TMap value, CborItem.Map entries ->
            entries
            |> List.map (fun (key, e) ->
                toWire idl value e
                |> under (PathSegment.Key key)
                |> Result.map (fun j -> key, j))
            |> all
            |> Result.map JObj
        | TKeyedMap(key, value), CborItem.Array entries ->
            entries
            |> List.mapi (fun k entry ->
                (match entry with
                 | CborItem.Array [ a; b ] ->
                     toWire idl key a
                     |> under (PathSegment.Index 0)
                     |> Result.bind (fun a ->
                         toWire idl value b
                         |> under (PathSegment.Index 1)
                         |> Result.map (fun b -> JArr [ a; b ]))
                 | CborItem.Array other -> outOfRange "an array of 2 items" $"an array of {other.Length} items"
                 | other -> wrongKind "an array" other)
                |> under (PathSegment.Index k))
            |> all
            |> Result.map JArr
        | (TRecord _ | TUnion _ | TMap _), _ -> wrongKind "a map" item
        | (TList _ | TSet _ | TTuple _ | TKeyedMap _), _ -> wrongKind "an array" item
        | TVar name, _ -> schemaFault $"an unbound type parameter '{name}'"
        | _ -> schemaFault "a type of another kind"

    /// The entries of a record, a union case or an arguments document, each lowered at its field's type. An entry
    /// that names no field is refused `UndeclaredMember` at the entry (section 4.7).
    and private members
        (idl: Idl)
        (fields: IdlField list)
        (entries: (string * CborItem) list)
        : Result<(string * JVal) list, DecodeError> =
        entries
        |> List.map (fun (name, e) ->
            (match field fields name with
             | Some f -> toWire idl f.Type e |> Result.map (fun j -> name, j)
             | None -> Error(DecodeError.make DecodeCode.UndeclaredMember "a declared member" name))
            |> under (PathSegment.Key name))
        |> all

    let private int64MinMag = 9223372036854775808UL
    let private uint64Max = 18446744073709551615UL

    let private tryParseUInt64 (allowLeadingZero: bool) (s: string) : uint64 option =
        if s.Length = 0 || (not allowLeadingZero && s.Length > 1 && s.[0] = '0') then
            None
        else
            let mutable n = 0UL
            let mutable ok = true
            let mutable i = 0

            while ok && i < s.Length do
                let c = s.[i]

                if c >= '0' && c <= '9' then
                    let d = uint64 (int c - int '0')

                    if n > (uint64Max - d) / 10UL then
                        ok <- false
                    else
                        n <- n * 10UL + d
                else
                    ok <- false

                i <- i + 1

            if ok then Some n else None

    let private tryParseFraction (digits: string) : uint64 option =
        if digits.Length < 1 || digits.Length > 7 || digits.[digits.Length - 1] = '0' then
            None
        else
            tryParseUInt64 true (digits.PadRight(7, '0'))

    let private ofSigned (negative: bool) (magnitude: uint64) : CborItem =
        if negative && magnitude > 0UL then
            CborItem.Negative(magnitude - 1UL)
        else
            CborItem.Unsigned magnitude

    let private tryParseInt64 (s: string) : CborItem option =
        if s.StartsWith "-" then
            match tryParseUInt64 false (s.Substring 1) with
            | Some mag when mag > 0UL && mag <= int64MinMag -> Some(ofSigned true mag)
            | _ -> None
        else
            match tryParseUInt64 false s with
            | Some mag when mag <= int64Max -> Some(CborItem.Unsigned mag)
            | _ -> None

    let private base64Digit (c: char) : int =
        if c >= 'A' && c <= 'Z' then int c - int 'A'
        elif c >= 'a' && c <= 'z' then int c - int 'a' + 26
        elif c >= '0' && c <= '9' then int c - int '0' + 52
        elif c = '+' then 62
        elif c = '/' then 63
        else -1

    let private tryDecodeBase64 (s: string) : byte[] option =
        if s.Length = 0 then
            Some [||]
        elif s.Length % 4 <> 0 then
            None
        else
            let pad =
                if s.[s.Length - 1] = '=' then
                    if s.[s.Length - 2] = '=' then 2 else 1
                else
                    0

            let out = Array.zeroCreate<byte> ((s.Length / 4) * 3 - pad)
            let mutable ok = true
            let mutable i = 0
            let mutable o = 0

            while ok && i < s.Length do
                let last = i + 4 = s.Length
                let v0 = base64Digit s.[i]
                let v1 = base64Digit s.[i + 1]

                if v0 < 0 || v1 < 0 then
                    ok <- false
                elif last && pad = 2 then
                    if s.[i + 2] <> '=' || s.[i + 3] <> '=' || (v1 &&& 0x0F) <> 0 then
                        ok <- false
                    else
                        out.[o] <- byte ((v0 <<< 2) ||| (v1 >>> 4))
                elif last && pad = 1 then
                    let v2 = base64Digit s.[i + 2]

                    if v2 < 0 || s.[i + 3] <> '=' || (v2 &&& 0x03) <> 0 then
                        ok <- false
                    else
                        out.[o] <- byte ((v0 <<< 2) ||| (v1 >>> 4))
                        out.[o + 1] <- byte (((v1 &&& 0x0F) <<< 4) ||| (v2 >>> 2))
                else
                    let v2 = base64Digit s.[i + 2]
                    let v3 = base64Digit s.[i + 3]

                    if v2 < 0 || v3 < 0 then
                        ok <- false
                    else
                        out.[o] <- byte ((v0 <<< 2) ||| (v1 >>> 4))
                        out.[o + 1] <- byte (((v1 &&& 0x0F) <<< 4) ||| (v2 >>> 2))
                        out.[o + 2] <- byte (((v2 &&& 0x03) <<< 6) ||| v3)
                        o <- o + 3

                i <- i + 4

            if ok then Some out else None

    let private tryParseTimeOfDay (s: string) : uint64 option =
        if s.Length < 8 || s.[2] <> ':' || s.[5] <> ':' then
            None
        else
            match
                tryParseUInt64 true (s.Substring(0, 2)),
                tryParseUInt64 true (s.Substring(3, 2)),
                tryParseUInt64 true (s.Substring(6, 2))
            with
            | Some hh, Some mm, Some ss when hh < 24UL && mm < 60UL && ss < 60UL ->
                let frac =
                    if s.Length = 8 then Some 0UL
                    elif s.[8] = '.' then tryParseFraction (s.Substring 9)
                    else None

                frac
                |> Option.map (fun f -> (hh * 3600UL + mm * 60UL + ss) * ticksPerSecond + f)
            | _ -> None

    let private tryParseDuration (s: string) : CborItem option =
        if s.Length < 2 || not (s.EndsWith "s") then
            None
        else
            let negative = s.[0] = '-'

            let body =
                s.Substring((if negative then 1 else 0), s.Length - (if negative then 2 else 1))

            let parsed =
                match body.IndexOf '.' with
                | -1 -> tryParseUInt64 false body |> Option.map (fun whole -> whole, 0UL)
                | dot ->
                    match tryParseUInt64 false (body.Substring(0, dot)), tryParseFraction (body.Substring(dot + 1)) with
                    | Some whole, Some frac -> Some(whole, frac)
                    | _ -> None

            match parsed with
            | Some(whole, frac) ->
                let maxMag = if negative then int64MinMag else int64Max

                if whole <= maxMag / ticksPerSecond && whole * ticksPerSecond <= maxMag - frac then
                    let mag = whole * ticksPerSecond + frac

                    if negative && mag = 0UL then
                        None
                    else
                        Some(ofSigned negative mag)
                else
                    None
            | None -> None

    let private unraised (t: IdlType) (j: JVal) : Result<'a, string> =
        Error $"a wire value of kind {JVal.kindName j} is not the canonical value of the type {t}"

    /// The item of a wire value that the decoder has admitted at `t`, or that the encoder wrote at it. A value that
    /// is not one of those has no item, and the reason is answered.
    let rec ofWire (idl: Idl) (t: IdlType) (j: JVal) : Result<CborItem, string> =
        match t, j with
        | (TStr | TEnum _ | TDecimal), JStr s -> Ok(CborItem.Text s)
        | TInt, JInt n -> Ok(ofSigned (n < 0) (uint64 (abs (int64 n))))
        | TFloat, JInt n -> Ok(CborItem.Float(float n))
        | TFloat, JFloat f -> Ok(CborItem.Float f)
        | TFloat, JStr "NaN" -> Ok(CborItem.Float Double.NaN)
        | TFloat, JStr "Infinity" -> Ok(CborItem.Float Double.PositiveInfinity)
        | TFloat, JStr "-Infinity" -> Ok(CborItem.Float Double.NegativeInfinity)
        | TBool, JBool b -> Ok(CborItem.Bool b)
        | TInt64, JStr s ->
            match tryParseInt64 s with
            | Some item -> Ok item
            | None -> Error $"'{s}' is not a canonical 64-bit integer"
        | TBytes, JStr s ->
            match tryDecodeBase64 s with
            | Some bytes -> Ok(CborItem.Bytes bytes)
            | None -> Error $"'{s}' is not canonical RFC 4648 base64"
        | TTimeOfDay, JStr s ->
            match tryParseTimeOfDay s with
            | Some ticks -> Ok(CborItem.Unsigned ticks)
            | None -> Error $"'{s}' is not a canonical time of day"
        | TDuration, JStr s ->
            match tryParseDuration s with
            | Some item -> Ok item
            | None -> Error $"'{s}' is not a canonical duration"
        | TRecord(name, args), JObj fields ->
            match idl.Records |> List.tryFind (fun r -> r.Name = name) with
            | None -> Error $"the document declares no record '{name}'"
            | Some r ->
                match TypeParams.bindRecord r args with
                | None ->
                    Error
                        $"the record '{name}' declares {r.Params.Length} type parameter(s) and is applied to {args.Length}"
                | Some subst -> itemsOf idl (instantiateFields subst r.Fields) fields |> Result.map CborItem.Map
        | TUnion(name, args), JObj fields ->
            let discriminator = idl.Wire.Discriminator

            match
                idl.Unions |> List.tryFind (fun u -> u.Name = name),
                fields |> List.tryFind (fun (key, _) -> key = discriminator)
            with
            | Some u, Some(_, JStr tag) ->
                match TypeParams.bind u args with
                | None ->
                    Error
                        $"the union '{name}' declares {u.Params.Length} type parameter(s) and is applied to {args.Length}"
                | Some subst ->
                    match u.Cases |> List.tryFind (fun c -> c.Tag = tag) with
                    | Some c ->
                        fields
                        |> List.filter (fun (key, _) -> key <> discriminator)
                        |> itemsOf idl (instantiateFields subst c.Fields)
                        |> Result.map (fun entries -> CborItem.Map((discriminator, CborItem.Text tag) :: entries))
                    | None -> Error $"the union '{name}' declares no case '{tag}'"
            | _ -> Error $"a value of the union '{name}' names no case the document declares"
        | TVar name, _ -> Error $"an unbound type parameter '{name}'"
        | (TList element | TSet element), JArr items ->
            items |> List.map (ofWire idl element) |> all |> Result.map CborItem.Array
        | TTuple components, JArr items when items.Length = components.Length ->
            List.map2 (ofWire idl) components items |> all |> Result.map CborItem.Array
        | TMap value, JObj fields ->
            fields
            |> List.map (fun (key, v) -> ofWire idl value v |> Result.map (fun item -> key, item))
            |> all
            |> Result.map CborItem.Map
        | TKeyedMap(key, value), JArr entries ->
            entries
            |> List.map (fun entry ->
                match entry with
                | JArr [ a; b ] ->
                    ofWire idl key a
                    |> Result.bind (fun a -> ofWire idl value b |> Result.map (fun b -> CborItem.Array [ a; b ]))
                | other -> unraised t other)
            |> all
            |> Result.map CborItem.Array
        | _ -> unraised t j

    and private itemsOf
        (idl: Idl)
        (fields: IdlField list)
        (written: (string * JVal) list)
        : Result<(string * CborItem) list, string> =
        written
        |> List.map (fun (name, v) ->
            match field fields name with
            | Some f -> ofWire idl f.Type v |> Result.map (fun item -> name, item)
            | None -> Error $"a member '{name}' the declaration does not name")
        |> all
