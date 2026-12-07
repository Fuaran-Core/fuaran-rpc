// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The client and the server core as subjects of the corpus harness (specification section 8.6): each direction a
/// role performs on the wire, done by the package that performs it. The caller frames a request with
/// `Client.request` and reads a reply with `Client.read`; the server reads a request, and writes a reply and an
/// envelope, by `Server.serve` and `Server.errorReply`. Host-neutral: the Node runner compiles it too.
module Fuaran.RPC.Conformance.Tests.Subjects

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Tests.Corpus
open Fuaran.Transport

/// Where the harness's methods are mounted.
[<Literal>]
let Base = "https://catalogue.test/rpc"

/// The refusal a subject answers when the role did something other than the specification's rule, so the vector
/// fails and says what happened.
let mismatch (what: string) : DecodeError =
    DecodeError.make DecodeCode.SchemaFault "what the specification says a host does" what

let private field (name: string) (headers: (string * string) list) : string list =
    headers
    |> List.filter (fun (n, _) -> System.String.Equals(n, name, System.StringComparison.OrdinalIgnoreCase))
    |> List.map snd

/// The caller's reader of a 200 body at a method's result type, as a generated call reads it.
let private resultReader (d: MethodDescriptor) (body: string option) : Result<IdlValue, CallError> =
    Reply.read d (defaultArg body "")
    |> Result.mapError (fun e -> CallError.Decode(DecodeSubject.Reply, [ e ]))

/// The client, in the caller's role. It frames and reads; the harness sends nothing, so its transport is never
/// reached.
let client: Subject =
    let c =
        Client.create Base (HttpTransport.ofSend (fun _ -> failwith "the harness sends nothing"))

    let response (status: int) (body: string) : HttpResponse = {
        StatusCode = status
        Headers = [ "Content-Type", "application/json" ]
        Body = body
    }

    {
        WriteRequest =
            Some(fun d schema arguments ->
                Request.write d arguments
                |> Result.bind (fun body ->
                    let r = Client.request c d schema body

                    if r.Method <> "POST" then
                        Error $"the request is sent with {r.Method}"
                    elif not (r.Url.StartsWith(Base + "/")) then
                        Error $"the request is sent to {r.Url}, not below {Base}"
                    else
                        Ok {
                            Route = r.Url.Substring(Base.Length + 1)
                            Headers = r.Headers
                            Body = defaultArg r.Body ""
                        }))
        ReadRequest = None
        WriteReply = None
        ReadReply =
            Some(fun d text ->
                match Client.read (resultReader d) (response 200 text) with
                | Ok value -> Ok value
                | Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])) -> Error refusal
                | Error other -> Error(mismatch (sprintf "a 200 reply ended as %A" other)))
        WriteError = None
        // Section 5.7, step 4: an envelope that reads is the outcome; bytes that do not read are `transport` with the
        // status. The refusal the harness compares is the envelope reader's, and the client is held to have acted on
        // it as the rule says.
        ReadError =
            Some(fun status text ->
                let outcome =
                    Client.read (fun _ -> Error(CallError.Declined "not an error reply")) (response status text)

                match Envelope.read text, outcome with
                | Ok envelope, Error e when e = envelope -> Ok e
                | Error refusal, Error(CallError.Transport(_, Some s)) when s = status -> Error refusal
                | _, other -> Error(mismatch (sprintf "an error reply with status %d ended as %A" status other)))
        StatedVersion = None
        Choose = Some(fun spoken served -> Client.resendVersion spoken [] served)
    }

/// The client, in the caller's role, in the binary encoding (section 10.5). It frames a request as `sendBinary`
/// does, from the canonical text a call holds, and reads a reply as `sendBinary` does.
let binaryClient: BinarySubject =
    let c =
        Client.create Base (HttpTransport.ofSend (fun _ -> failwith "the harness sends nothing"))

    {
        WriteRequest =
            Some(fun d schema arguments ->
                Request.write d arguments
                |> Result.bind (fun text -> Request.binaryOfText d text |> Result.mapError DecodeError.render)
                |> Result.bind (fun body ->
                    let r = Client.binaryRequest c d schema body

                    if not (r.Url.StartsWith(Base + "/")) then
                        Error $"the request is sent to {r.Url}, not below {Base}"
                    else
                        Ok {
                            Route = r.Url.Substring(Base.Length + 1)
                            Headers = r.Headers
                            Body = r.Body
                        }))
        ReadRequest = None
        WriteReply = None
        ReadReply =
            Some(fun d bytes ->
                let call: Call<IdlValue> = {
                    Method = d
                    Body = Ok ""
                    Read = resultReader d
                }

                let response: BinaryHttpResponse = {
                    StatusCode = 200
                    Headers = [ "Content-Type", Encoding.mediaType Encoding.Binary ]
                    Body = bytes
                }

                match Client.readBinary call response with
                | Ok value -> Ok value
                | Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])) -> Error refusal
                | Error other -> Error(mismatch (sprintf "a 200 reply ended as %A" other)))
        Encoding = None
    }

/// A dispatch entry over a method's arguments at their declared types: what a generated entry reads, for the fixture
/// contract, which has no generated code. `run` answers the call.
let entryOf (d: MethodDescriptor) (run: Arguments -> Async<Result<string option, CallError>>) : DispatchEntry<unit> = {
    Method = d
    Read =
        fun text ->
            match Request.read d text with
            | Ok arguments ->
                Ok {
                    Arguments = arguments
                    Run = fun () -> run arguments
                }
            | Error refusal -> Error(CallError.Decode(DecodeSubject.Arguments, [ refusal ]))
}

/// The table of every method of shape `call` of a document.
let private tableOf (document: ContractDocument) (run: Arguments -> Async<Result<string option, CallError>>) =
    match
        ContractDocument.methods document
        |> List.filter (fun d -> d.Method.Shape = MethodShape.Call)
        |> List.map (fun d -> entryOf d run)
        |> Server.register
    with
    | Ok table -> table
    | Error faults -> failwith (sprintf "the fixture's methods do not register: %A" faults)

let private post (route: string) (headers: (string * string) list) (body: byte[]) : ServerRequest = {
    Method = "POST"
    Route = route
    Headers = headers
    Body = body
}

let private admitAll: ServerHost<unit, unit> = {
    MaxBodyBytes = None
    Admit = fun () _ -> async { return Ok() }
}

/// Every reply of the binding carries `Cache-Control: no-store` (section 5.4), and one with a body says it is JSON.
let private framed (reply: ServerReply) : bool =
    field "Cache-Control" reply.Headers = [ "no-store" ]
    && (reply.Body.IsNone || field "Content-Type" reply.Headers = [ Server.MediaType ])

/// What the server core answers a request it is to read and not run, served by `serve` to a table of the whole
/// fixture contract. A request that reads reaches the host's admission, which keeps what it was handed and admits
/// nothing; one that does not is answered with the envelope, whose one refusal is the answer.
let private readBy
    (serve: ServerHost<unit, unit> -> ServerTable<unit> -> ServerRequest -> ServerReply)
    (d: MethodDescriptor)
    (route: string)
    (headers: (string * string) list)
    (bytes: byte[])
    : Result<Arguments, DecodeError> =
    let admitted = ref None

    let host: ServerHost<unit, unit> = {
        MaxBodyBytes = None
        Admit =
            fun () admission ->
                admitted.Value <- Some admission
                async { return Error(CallError.Refused(RefusalReason.Policy, "the harness runs nothing")) }
    }

    let table =
        tableOf d.Document (fun _ -> async { return Error(CallError.Cancelled) })

    let reply = serve host table (post route headers bytes)

    match admitted.Value with
    | Some admission when MethodDescriptor.name admission.Method <> MethodDescriptor.name d ->
        Error(mismatch $"the server admitted {MethodDescriptor.name admission.Method}")
    | Some admission when Server.statedVersion headers <> Some admission.Version ->
        Error(mismatch $"the server read the request under version {admission.Version}")
    | Some admission -> Ok admission.Arguments
    | None ->
        match reply.Status, reply.Body |> Option.map Envelope.read with
        | 400, Some(Ok(CallError.Decode(DecodeSubject.Arguments, [ refusal ]))) when framed reply -> Error refusal
        | status, body -> Error(mismatch $"the server answered {status} with {body}")

/// The server core, in the server's role.
let server: Subject = {
    WriteRequest = None
    ReadRequest = Some(readBy (fun host table request -> now (Server.serve host table () request)))
    WriteReply =
        Some(fun d value ->
            let answer () = async {
                return
                    Reply.write d value
                    |> Result.map Some
                    |> Result.mapError (fun reason -> CallError.Rejected(Category.System, reason))
            }

            // The entry hands the server the body a generated entry writes; the request it answers is any the method
            // admits, so the entry here reads none.
            let entry: DispatchEntry<unit> = {
                Method = d
                Read =
                    fun _ ->
                        Ok {
                            Arguments = []
                            Run = fun () -> answer ()
                        }
            }

            match Server.register [ entry ] with
            | Error faults -> Error(sprintf "the method does not register: %A" faults)
            | Ok table ->
                let version = Negotiation.first d.Method.Serves |> Option.defaultValue 1 |> string

                let reply =
                    now (
                        Server.serve
                            admitAll
                            table
                            ()
                            (post
                                (MethodDescriptor.route d)
                                [ "Content-Type", "application/json"; Negotiation.Header, version ]
                                (Hash.utf8Bytes "{}"))
                    )

                match reply.Status, reply.Body with
                | 200, Some body when framed reply -> Ok body
                | status, body -> Error $"the server answered {status} with {body}")
    ReadReply = None
    WriteError =
        Some(fun e ->
            let reply = Server.errorReply e

            let retryAfter =
                match e with
                | CallError.Rejected(Category.RateLimit seconds, _) -> [ string seconds ]
                | _ -> []

            match reply.Body with
            | Some body when framed reply && field "Retry-After" reply.Headers = retryAfter ->
                Ok(body, Some reply.Status)
            | _ -> Error $"the envelope's reply is not framed as section 5.5 says: {reply}")
    ReadError = None
    StatedVersion = Some(fun value -> Server.statedVersion [ Negotiation.Header, value ])
    Choose = None
}

/// A reply of a server of the binary profile whose body is text, as the reply the core profile's rules read: an
/// error envelope is JSON whatever the request's encoding (section 10.5).
let private asText (reply: BinaryServerReply) : ServerReply = {
    Status = reply.Status
    Headers = reply.Headers
    Body =
        reply.Body
        |> Option.map (fun bytes -> Utf8.decode bytes |> Option.defaultValue "")
}

let private binaryMedia = Encoding.mediaType Encoding.Binary

/// The server core serving the binary profile, in the server's role (section 10.5).
let binaryServer: BinarySubject = {
    WriteRequest = None
    ReadRequest = Some(readBy (fun host table request -> asText (now (Server.serveBinary host table () request))))
    WriteReply =
        Some(fun d value ->
            // The method with its arguments taken away, so that the empty arguments document is a request it admits:
            // what is under test is the reply, which is written at the method's own result type.
            let bare = {
                d with
                    Method = { d.Method with Arguments = [] }
            }

            let entry: DispatchEntry<unit> = {
                Method = bare
                Read =
                    fun _ ->
                        Ok {
                            Arguments = []
                            Run =
                                fun () -> async {
                                    return
                                        Reply.write d value
                                        |> Result.map Some
                                        |> Result.mapError (fun reason -> CallError.Rejected(Category.System, reason))
                                }
                        }
            }

            match Server.register [ entry ] with
            | Error faults -> Error(sprintf "the method does not register: %A" faults)
            | Ok table ->
                let version = Negotiation.first d.Method.Serves |> Option.defaultValue 1 |> string

                let reply =
                    now (
                        Server.serveBinary
                            admitAll
                            table
                            ()
                            (post (MethodDescriptor.route d) [
                                "Content-Type", binaryMedia
                                Negotiation.Header, version
                            ] [| 0xA0uy |])
                    )

                match reply.Status, reply.Body with
                | 200, Some body when
                    field "Cache-Control" reply.Headers = [ "no-store" ]
                    && field "Content-Type" reply.Headers = [ binaryMedia ]
                    ->
                    Ok body
                | status, _ -> Error $"the server answered {status} with {(asText reply).Body}")
    ReadReply = None
    // A request to a method that takes nothing and answers an int, with the case's two fields, served by a server
    // that serves the profile or by one that does not. The encoding is the one the call ran and was answered in; a
    // refusal is the envelope of a request that is not of this binding, in JSON, at its status.
    Encoding =
        Some(fun d serves contentType accept ->
            let version = Negotiation.first d.Method.Serves |> Option.defaultValue 1 |> string

            let headers =
                (contentType |> Option.map (fun v -> "Content-Type", v) |> Option.toList)
                @ (accept |> Option.map (fun v -> "Accept", v) |> Option.toList)
                @ [ Negotiation.Header, version ]

            let inBinary =
                contentType
                |> Option.exists (fun v -> v.Trim().ToLowerInvariant().StartsWith binaryMedia)

            let request =
                post (MethodDescriptor.route d) headers (if inBinary then [| 0xA0uy |] else Hash.utf8Bytes "{}")

            let table = tableOf d.Document (fun _ -> async { return Ok(Some "3") })

            let reply =
                if serves then
                    now (Server.serveBinary admitAll table () request)
                else
                    let r = now (Server.serve admitAll table () request)

                    {
                        Status = r.Status
                        Headers = r.Headers
                        Body = r.Body |> Option.map Hash.utf8Bytes
                    }

            let body = reply.Body |> Option.map List.ofArray

            match reply.Status, field "Content-Type" reply.Headers with
            | 200, [ "application/json" ] when body = Some(List.ofArray (Hash.utf8Bytes "3")) -> Ok Encoding.Json
            | 200, [ media ] when media = binaryMedia && body = Some [ 3uy ] -> Ok Encoding.Binary
            | (415 | 406), _ when
                framed (asText reply)
                && (match (asText reply).Body |> Option.map Envelope.read with
                    | Some(Ok(CallError.Rejected(Category.User, _))) -> true
                    | _ -> false)
                ->
                Error reply.Status
            | status, _ -> failwith $"the server answered {status} with {(asText reply).Body}")
}
