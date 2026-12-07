// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The corpus's value notation (specification section 8.5), read at a declared type into the values the runtime reads
/// and writes, and the normal form two such values are compared in. Written for the harness, independently of the
/// runtime's own readers, so that the corpus checks the runtime rather than the runtime checking itself.
module Fuaran.RPC.Tests.Notation

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC

/// A member of an object, if present.
let memberOf (name: string) (j: JVal) : JVal option =
    match j with
    | JObj members -> members |> List.tryFind (fun (k, _) -> k = name) |> Option.map snd
    | _ -> None

/// A member that must be present.
let required (name: string) (j: JVal) : JVal =
    match memberOf name j with
    | Some v -> v
    | None -> failwith $"the notation has no member '{name}'"

let private hexDigit (c: char) : int =
    match c with
    | c when c >= '0' && c <= '9' -> int c - int '0'
    | c when c >= 'a' && c <= 'f' -> int c - int 'a' + 10
    | _ -> failwith $"'{c}' is not a lower-case hexadecimal digit"

/// Lower-case hexadecimal, two digits a byte, as the base64 text a `bytes` value is (section 2 of the IDL's wire).
let base64OfHex (hex: string) : string =
    if hex.Length % 2 <> 0 then
        failwith $"'{hex}' is not whole bytes"

    Array.init (hex.Length / 2) (fun i -> byte (hexDigit hex.[2 * i] * 16 + hexDigit hex.[2 * i + 1]))
    |> System.Convert.ToBase64String

let private record (idl: Idl) (name: string) : IdlRecord =
    match idl.Records |> List.tryFind (fun r -> r.Name = name) with
    | Some r -> r
    | None -> failwith $"the contract declares no record '{name}'"

let private union (idl: Idl) (name: string) : IdlUnion =
    match idl.Unions |> List.tryFind (fun u -> u.Name = name) with
    | Some u -> u
    | None -> failwith $"the contract declares no union '{name}'"

/// A type with its type variables replaced by what they are bound to.
let rec private subst (env: Map<string, IdlType>) (t: IdlType) : IdlType =
    match t with
    | TVar p ->
        match env.TryFind p with
        | Some bound -> bound
        | None -> failwith $"the type variable '{p}' is unbound"
    | TList i -> TList(subst env i)
    | TSet i -> TSet(subst env i)
    | TMap v -> TMap(subst env v)
    | TKeyedMap(k, v) -> TKeyedMap(subst env k, subst env v)
    | TTuple cs -> TTuple(List.map (subst env) cs)
    | TRecord(n, args) -> TRecord(n, List.map (subst env) args)
    | TUnion(n, args) -> TUnion(n, List.map (subst env) args)
    | other -> other

let private bind (parameters: string list) (args: IdlType list) : Map<string, IdlType> =
    if parameters.Length <> args.Length then
        failwith "a generic type is applied to the wrong number of arguments"

    List.zip parameters args |> Map.ofList

/// The fields of a record or union case, their types bound, read from an object of the notation: a field the object
/// leaves out is left out.
let rec private fields (idl: Idl) (env: Map<string, IdlType>) (declared: IdlField list) (j: JVal) =
    match j with
    | JObj members ->
        for (k, _) in members do
            if not (declared |> List.exists (fun f -> f.Name = k)) then
                failwith $"the notation holds '{k}', which the type does not declare"

        declared
        |> List.choose (fun f ->
            memberOf f.Name j
            |> Option.map (fun v -> f.Name, value idl (subst env f.Type) v))
    | _ -> failwith "a record or a union case is an object in the notation"

/// The value the notation `j` states at type `t`.
and value (idl: Idl) (t: IdlType) (j: JVal) : IdlValue =
    match t, j with
    | (TStr | TInt64 | TDecimal | TTimeOfDay | TDuration), JStr s -> VStr s
    | TBytes, JStr hex -> VStr(base64OfHex hex)
    | TInt, JInt i -> VInt i
    | TBool, JBool b -> VBool b
    | TFloat, JInt i -> VFloat(float i)
    | TFloat, JFloat f -> VFloat f
    | TFloat, JStr "NaN" -> VFloat nan
    | TFloat, JStr "Infinity" -> VFloat infinity
    | TFloat, JStr "-Infinity" -> VFloat -infinity
    | TEnum _, JStr s -> VEnum s
    | (TList item | TSet item), JArr xs -> VList(xs |> List.map (value idl item))
    | TTuple components, JArr xs when components.Length = xs.Length -> VList(List.map2 (value idl) components xs)
    | TKeyedMap(k, v), JArr xs ->
        VList [
            for x in xs ->
                match x with
                | JArr [ key; item ] -> VList [ value idl k key; value idl v item ]
                | _ -> failwith "a keyed map's entry is a [key, value] pair in the notation"
        ]
    | TMap v, JObj members -> VMap [ for (k, x) in members -> k, value idl v x ]
    | TRecord(name, args), JObj _ ->
        let r = record idl name
        VRecord(fields idl (bind r.Params args) r.Fields j)
    | TUnion(name, args), JObj _ ->
        let u = union idl name

        let tag =
            match required "case" j with
            | JStr tag -> tag
            | _ -> failwith "a union's case is a string in the notation"

        match u.CaseByWireTag tag with
        | Some c -> VUnion(tag, fields idl (bind u.Params args) c.Fields (required "fields" j))
        | None -> failwith $"the union '{name}' has no case '{tag}'"
    | TJson, _ -> VJson j
    | _ -> failwith $"the notation {Canonical.write Rendering.CrossHost j} is not a value of the declared type"

/// A method's arguments from the notation of an arguments document (section 8.5): an object keyed by argument name.
let arguments (d: MethodDescriptor) (j: JVal) : Arguments =
    match j with
    | JObj members ->
        for (k, _) in members do
            if not (d.Method.Arguments |> List.exists (fun a -> a.Name = k)) then
                failwith $"the notation holds '{k}', which {MethodDescriptor.name d} does not declare"

        d.Method.Arguments
        |> List.choose (fun a ->
            memberOf a.Name j
            |> Option.map (fun v -> a.Name, value d.Document.Declaration a.Type v))
    | _ -> failwith "an arguments document is an object in the notation"

/// A value in the form two values are compared in: a float that is not a number equal to itself, an integer at a
/// float slot a float, fields and map entries in name order, and a set's elements and a keyed map's entries sorted,
/// because the notation states them in any order.
let rec normal (idl: Idl) (t: IdlType) (v: IdlValue) : IdlValue =
    let sorted (xs: IdlValue list) =
        xs |> List.sortBy (fun x -> Canonical.write Rendering.CrossHost (shape x))

    match t, v with
    | TFloat, VInt i -> normal idl t (VFloat(float i))
    | TFloat, VFloat f when System.Double.IsNaN f -> VStr "NaN"
    | TList item, VList xs -> VList(xs |> List.map (normal idl item))
    | TSet item, VList xs -> VList(xs |> List.map (normal idl item) |> sorted)
    | TTuple components, VList xs when components.Length = xs.Length -> VList(List.map2 (normal idl) components xs)
    | TKeyedMap(k, item), VList xs ->
        VList(
            xs
            |> List.map (fun x ->
                match x with
                | VList [ key; it ] -> VList [ normal idl k key; normal idl item it ]
                | other -> other)
            |> sorted
        )
    | TMap item, VMap entries -> VMap(entries |> List.map (fun (k, x) -> k, normal idl item x) |> List.sortBy fst)
    | TRecord(name, args), VRecord fs ->
        let r = record idl name
        VRecord(normalFields idl (bind r.Params args) r.Fields fs)
    | TUnion(name, args), VUnion(tag, fs) ->
        let u = union idl name

        match u.CaseByWireTag tag with
        | Some c -> VUnion(tag, normalFields idl (bind u.Params args) c.Fields fs)
        | None -> v
    | _ -> v

and private normalFields idl env (declared: IdlField list) (fs: (string * IdlValue) list) =
    fs
    |> List.filter (fun (_, x) -> x <> VAbsent)
    |> List.map (fun (k, x) ->
        match declared |> List.tryFind (fun f -> f.Name = k) with
        | Some f -> k, normal idl (subst env f.Type) x
        | None -> k, x)
    |> List.sortBy fst

/// A normal value as a JSON value, only to order and to show it: not the wire form.
and shape (v: IdlValue) : JVal =
    match v with
    | VStr s -> JArr [ JStr "str"; JStr s ]
    | VInt i -> JArr [ JStr "int"; JInt i ]
    | VBool b -> JBool b
    | VFloat f -> JArr [ JStr "float"; JStr(string f) ]
    | VEnum s -> JArr [ JStr "enum"; JStr s ]
    | VUnion(tag, fs) -> JArr [ JStr "union"; JStr tag; JObj(fs |> List.map (fun (k, x) -> k, shape x)) ]
    | VList xs -> JArr(JStr "list" :: List.map shape xs)
    | VRecord fs -> JArr [ JStr "record"; JObj(fs |> List.map (fun (k, x) -> k, shape x)) ]
    | VMap es -> JArr [ JStr "map"; JObj(es |> List.map (fun (k, x) -> k, shape x)) ]
    | VJson j -> JArr [ JStr "json"; j ]
    | other -> JStr(string other)

/// A method's arguments in normal form.
let normalArguments (d: MethodDescriptor) (args: Arguments) : (string * IdlValue) list =
    args
    |> List.filter (fun (_, x) -> x <> VAbsent)
    |> List.map (fun (k, x) ->
        match d.Method.Arguments |> List.tryFind (fun a -> a.Name = k) with
        | Some a -> k, normal d.Document.Declaration a.Type x
        | None -> k, x)
    |> List.sortBy fst

/// A refusal from the notation `{code, expected, message, path}` (section 4.13).
let decodeError (j: JVal) : DecodeError =
    let text name =
        match required name j with
        | JStr s -> s
        | _ -> failwith $"'{name}' is a string in the notation"

    let code =
        let name = text "code"

        match DecodeError.tryCodeOfName name with
        | Some c -> c
        | None -> failwith $"'{name}' is not a refusal code"

    let path =
        match required "path" j with
        | JArr steps ->
            steps
            |> List.map (fun s ->
                match s with
                | JStr k -> PathSegment.Key k
                | JInt i -> PathSegment.Index i
                | _ -> failwith "a path step is a member name or an index")
        | _ -> failwith "a path is an array"

    {
        Code = code
        Path = path
        Expected = text "expected"
        Message = text "message"
    }
    : DecodeError

/// A `CallError` from the notation of an error envelope: a union, `{case, fields}` (section 8.5).
let callError (j: JVal) : CallError =
    let fs = required "fields" j
    let opt name = memberOf name fs

    let text name =
        match opt name with
        | Some(JStr s) -> s
        | _ -> failwith $"'{name}' is a string in the notation"

    let int name =
        match opt name with
        | Some(JInt i) -> i
        | _ -> failwith $"'{name}' is an integer in the notation"

    let ints name =
        match opt name with
        | Some(JArr xs) ->
            xs
            |> List.map (fun x ->
                match x with
                | JInt i -> i
                | _ -> failwith $"'{name}' holds integers in the notation")
        | _ -> failwith $"'{name}' is an array in the notation"

    match required "case" j with
    | JStr "refused" ->
        let reason =
            match text "reason" with
            | "unknownMethod" -> RefusalReason.UnknownMethod
            | "policy" -> RefusalReason.Policy
            | "approval" -> RefusalReason.Approval
            | other -> failwith $"'{other}' is not a refusal reason"

        CallError.Refused(reason, text "message")
    | JStr "decode" ->
        let subject =
            match text "subject" with
            | "arguments" -> DecodeSubject.Arguments
            | "reply" -> DecodeSubject.Reply
            | other -> failwith $"'{other}' is not a decode subject"

        let errors =
            match opt "errors" with
            | Some(JArr xs) -> List.map decodeError xs
            | _ -> failwith "'errors' is an array in the notation"

        CallError.Decode(subject, errors)
    | JStr "rejected" ->
        let category =
            match text "category" with
            | "user" -> Category.User
            | "validation" -> Category.Validation
            | "auth" -> Category.Auth
            | "notFound" -> Category.NotFound
            | "rateLimit" -> Category.RateLimit(int "retryAfterSeconds")
            | "system" -> Category.System
            | other -> failwith $"'{other}' is not a category"

        CallError.Rejected(category, text "message")
    | JStr "transport" -> CallError.Transport(text "message", opt "status" |> Option.map (fun _ -> int "status"))
    | JStr "versionUnsupported" ->
        CallError.VersionUnsupported(opt "requested" |> Option.map (fun _ -> int "requested"), ints "served")
    | JStr "cancelled" -> CallError.Cancelled
    | JStr "declined" -> CallError.Declined(text "message")
    | other -> failwith $"{Canonical.write Rendering.CrossHost other} is not a case of CallError"
