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
        // Section 5.7, steps 2 and 3: a 200's body and a 204, each read by the call's reader, which is a generated
        // binding's.
        ReadReply =
            Some(fun d body ->
                let status = if body.IsSome then 200 else 204

                let readBody (b: string option) =
                    MethodBinding.readResult (resultBinding d) b
                    |> Result.mapError (fun e -> CallError.Decode(DecodeSubject.Reply, [ e ]))

                match Client.read readBody (response status (defaultArg body "")) with
                | Ok value -> Ok value
                | Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])) -> Error refusal
                | Error other -> Error(mismatch (sprintf "a %d reply ended as %A" status other)))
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
        StatedTraceparent = None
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
                            Body = defaultArg r.Body [||]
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

                let response: HttpByteResponse = {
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
    MaxBodyBytes = BodyLimit.Unbounded
    BatchConcurrency = ServerHost.DefaultBatchConcurrency
    ScheduleJob = ServerHost.scheduleNow
    SameOwner = ServerHost.structuralOwner
    ServerAbandon = System.Threading.CancellationToken.None
    Admit = fun () _ -> async { return AdmissionResult.Run() }
    Complete = ServerHost.noComplete
    OnFault = ServerHost.noFault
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
        MaxBodyBytes = BodyLimit.Unbounded
        BatchConcurrency = ServerHost.DefaultBatchConcurrency
        ScheduleJob = ServerHost.scheduleNow
        SameOwner = ServerHost.structuralOwner
        ServerAbandon = System.Threading.CancellationToken.None
        Admit =
            fun () admission ->
                admitted.Value <- Some admission

                async {
                    return AdmissionResult.Refuse(CallError.Refused(RefusalReason.Policy, "the harness runs nothing"))
                }
        Complete = ServerHost.noComplete
        OnFault = ServerHost.noFault
    }

    let table =
        tableOf d.Document (fun _ -> async { return Error(CallError.Cancelled) })

    let reply = serve host table (post route headers bytes)

    match admitted.Value with
    | Some admission when MethodDescriptor.name admission.Method <> MethodDescriptor.name d ->
        Error(mismatch $"the server admitted {MethodDescriptor.name admission.Method}")
    | Some { Kind = AdmissionKind.Call call } when Server.statedVersion headers <> Some call.Version ->
        Error(mismatch $"the server read the request under version {call.Version}")
    | Some { Kind = AdmissionKind.Call call } -> Ok call.Arguments
    | Some { Kind = AdmissionKind.Watch handle } -> Error(mismatch $"the server admitted a watch of {handle}")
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
                    MethodBinding.writeResult (resultBinding d) value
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
                | 200, Some body when framed reply -> Ok(Some body)
                | 204, None when framed reply -> Ok None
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
    StatedTraceparent = Some(fun value -> Server.statedTraceparent [ Trace.Header, value ])
    Choose = None
}

/// A reply of a server of the binary profile whose body is text, as the reply the core profile's rules read: an
/// error envelope is JSON whatever the request's encoding (section 10.5).
let private asText (reply: BinaryServerReply) : ServerReply = {
    Status = reply.Status
    Headers = reply.Headers
    Body =
        reply.Body
        |> Option.map (fun bytes -> Fuaran.RPC.Utf8.decode bytes |> Option.defaultValue "")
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

// ---- the further profiles: batching, streaming and jobs (sections 11 to 13) ----

/// A response of a stream whose body arrives `piece` bytes at a time, as a stream arrives over a connection: what a
/// host's transport answers from `StreamBytes`. Abandoning it is recorded.
let streamResponse (status: int) (media: string) (piece: int) (body: byte[]) (abandoned: bool ref) : HttpByteStream =
    let at = ref 0

    {
        HttpByteStream.StatusCode = status
        Headers = [ "Content-Type", media ]
        Next =
            fun () -> async {
                if abandoned.Value || at.Value >= body.Length then
                    return None
                else
                    let n = min piece (body.Length - at.Value)
                    let bytes = Array.sub body at.Value n
                    at.Value <- at.Value + n
                    return Some bytes
            }
        Abandon = fun () -> abandoned.Value <- true
    }

/// A transport that answers every request read as it arrives with `opened`, and every request sent whole with
/// `whole`: the one transport a caller of the further profiles hands the client.
let transportOf (whole: HttpRequest -> HttpResponse) (opened: HttpByteRequest -> HttpByteStream) : IHttpTransport =
    { new IHttpTransport with
        member _.Send request = async.Return(whole request)

        member _.Stream(_, _) = async { return failwith "a reply was read as text chunks" }

        member _.SendBytes _ = async { return failwith "a request was sent with a byte body" }

        member _.StreamBytes request = async.Return(opened request)
    }

/// The answer to a request the harness never sends that way.
let private unsent (_: 'Request) : 'Response =
    failwith "the harness sends nothing this way"

let private resultOf (d: MethodDescriptor) (text: string option) : Result<IdlValue option, CallError> =
    match text with
    | Some t ->
        Reply.read d t
        |> Result.map Some
        |> Result.mapError (fun e -> CallError.Decode(DecodeSubject.Reply, [ e ]))
    | None -> Ok None

/// What the client made of a body, held to the runtime's reading of it (section 12.5): the frames when it reads, the
/// refusal when it does not, and a mismatch when the client did otherwise than the rule says.
let private heldToRule
    (rule: Result<Frame<'Item> list, DecodeError>)
    (delivered: 'Item list)
    (outcome: Result<unit, CallError>)
    : Result<Frame<'Item> list, DecodeError> =
    let items =
        rule
        |> Result.map (
            List.choose (fun f ->
                match f with
                | Frame.Item i -> Some i
                | _ -> None)
        )

    match rule, outcome with
    | Ok frames, Ok() when frames |> List.last = Frame.End -> Ok((delivered |> List.map Frame.Item) @ [ Frame.End ])
    | Ok frames, Error e when frames |> List.last = Frame.Failed e ->
        Ok((delivered |> List.map Frame.Item) @ [ Frame.Failed e ])
    | Error refusal, Error(CallError.Transport(_, None)) when refusal.Code = DecodeCode.MissingField -> Error refusal
    | Error refusal, Error(CallError.Decode(DecodeSubject.Reply, [ r ])) when r = refusal -> Error refusal
    | _ ->
        Error(
            mismatch (
                sprintf
                    "the client ended a stream as %A, having delivered %d items; the rule reads %A"
                    outcome
                    delivered.Length
                    items
            )
        )

/// The client, in the caller's role of the further profiles: it frames a batch and reads a batch reply, reads a
/// stream and a watch as they arrive, a few bytes at a time, reads a job's start and frames a watch's handle.
let profileClient (document: ContractDocument) : ProfileSubject =
    let c =
        Client.create Base (HttpTransport.ofSend (fun _ -> failwith "the harness sends nothing"))

    {
        noProfileSubject with
            WriteBatch =
                Some(fun calls ->
                    calls
                    |> List.map (fun (d, schema, arguments, key) ->
                        Request.write d arguments
                        |> Result.bind (fun text ->
                            Decoder.parse ReadOptions.strict text |> Result.mapError DecodeError.render)
                        |> Result.map (fun j -> {
                            Method = MethodDescriptor.name d
                            Schema = schema
                            Arguments = j
                            Key = key
                        }))
                    |> List.fold
                        (fun acc r -> acc |> Result.bind (fun xs -> r |> Result.map (fun x -> xs @ [ x ])))
                        (Ok [])
                    |> Result.bind (Client.batchRequest c)
                    |> Result.bind (fun r ->
                        if r.Method <> "POST" || not (r.Url.StartsWith(Base + "/")) then
                            Error $"the batch is sent with {r.Method} to {r.Url}"
                        else
                            Ok {
                                Route = r.Url.Substring(Base.Length + 1)
                                Headers = r.Headers
                                Body = defaultArg r.Body ""
                            }))
            // Section 11.6: the refusal the harness compares is the batch reply reader's, and the client is held to
            // have made each call's outcome of it as the rule says.
            ReadReplies =
                Some(fun methods bytes ->
                    let text = Fuaran.RPC.Utf8.decode bytes |> Option.defaultValue ""

                    let outcomes =
                        Client.readBatch methods {
                            StatusCode = 200
                            Headers = [ "Content-Type", "application/json" ]
                            Body = text
                        }

                    let values (replies: CallReply list) =
                        List.map2
                            (fun d (r: CallReply) ->
                                match r with
                                | Ok text ->
                                    resultOf d text
                                    |> Result.map Ok
                                    |> Result.mapError (fun _ -> mismatch "a result did not read")
                                | Error e -> Ok(Error e))
                            methods
                            replies
                        |> List.fold
                            (fun acc r -> acc |> Result.bind (fun xs -> r |> Result.map (fun x -> xs @ [ x ])))
                            (Ok [])

                    match Batch.readReplies methods text, outcomes with
                    | Ok _, Ok replies -> values replies
                    | Error refusal, Ok replies ->
                        let inner = refusal.Path |> List.skip (min 3 refusal.Path.Length)
                        let whole = CallError.Decode(DecodeSubject.Reply, [ refusal ])
                        let own = CallError.Decode(DecodeSubject.Reply, [ { refusal with Path = inner } ])

                        if replies |> List.forall (fun r -> r = Error whole) then
                            Error refusal
                        elif replies |> List.exists (fun r -> r = Error own) then
                            Error refusal
                        else
                            Error(mismatch (sprintf "the client made %A of a reply refused %A" replies refusal))
                    | _, Error e -> Error(mismatch (sprintf "a 200 to a batch ended as %A" e)))
            ReadStream =
                Some(fun d bytes ->
                    let delivered = ResizeArray<IdlValue>()

                    let call: Call<IdlValue> = {
                        Method = d
                        Body = Ok "{}"
                        Read =
                            fun text ->
                                Reply.read d (defaultArg text "")
                                |> Result.mapError (fun e -> CallError.Decode(DecodeSubject.Reply, [ e ]))
                    }

                    let abandoned = ref false

                    let through =
                        Client.create
                            Base
                            (transportOf unsent (fun _ -> streamResponse 200 Stream.MediaType 3 bytes abandoned))

                    let outcome = now (Client.stream through call (StreamStop()) delivered.Add)

                    let rule =
                        Stream.read (fun j -> Stream.items d j |> Result.bind (Reply.read d)) bytes

                    heldToRule rule (List.ofSeq delivered) outcome)
            ReadWatch =
                Some(fun d bytes ->
                    let delivered = ResizeArray<Job<IdlValue option>>()
                    let abandoned = ref false

                    let through =
                        Client.create
                            Base
                            (transportOf unsent (fun _ -> streamResponse 200 Stream.MediaType 5 bytes abandoned))

                    let outcome =
                        now (Client.watch through d (resultOf d) "jQ7xL2r9mWvBn4KtZp0sYd" (StreamStop()) delivered.Add)

                    let rule = Stream.read (fun j -> Job.ofJson d j |> Result.bind (jobValue d)) bytes
                    heldToRule rule (List.ofSeq delivered) outcome)
            ReadJob =
                Some(fun d bytes ->
                    let call: Call<IdlValue option> = {
                        Method = d
                        Body = Ok "{}"
                        Read = resultOf d
                    }

                    let response: HttpResponse = {
                        StatusCode = Job.Accepted
                        Headers = [ "Content-Type", "application/json" ]
                        Body = Fuaran.RPC.Utf8.decode bytes |> Option.defaultValue ""
                    }

                    // The job is started through the transport, which answers the vector's 202.
                    match
                        now (Client.startJob (Client.create Base (transportOf (fun _ -> response) unsent)) None call)
                    with
                    | Ok job -> Ok job
                    | Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])) -> Error refusal
                    | Error other -> Error(mismatch (sprintf "a 202 ended as %A" other)))
            WriteHandle =
                Some(fun handle ->
                    Client.watchRequest c handle
                    |> Result.bind (fun r ->
                        if r.Url <> Base + "/" + Job.WatchRoute then
                            Error $"the watch is sent to {r.Url}"
                        else
                            Ok(defaultArg r.Body "")))
    }

/// The body of a reply written as it is produced, collected whole.
let collected (reply: StreamingReply) : byte[] =
    let pieces = ResizeArray<byte[]>()

    now (
        reply.Body(fun bytes -> async {
            pieces.Add bytes
            return true
        })
    )

    Array.concat pieces

let private batchRequestOf (body: byte[]) : ServerRequest =
    post Batch.Route [ "Content-Type", "application/json" ] body

/// The server core serving the further profiles, in the server's role.
let profileServer (document: ContractDocument) : ProfileSubject =
    let jobsOf (mint: unit -> string) = JobMemory.store<unit> mint

    let tableOf (entries: DispatchEntry<unit> list) (jobs: JobEntry<unit> list) (streams: StreamEntry<unit> list) =
        match Server.registerProfiles entries jobs streams with
        | Ok table -> table
        | Error faults -> failwith (sprintf "the methods do not register: %A" faults)

    let callTable =
        tableOf
            (ContractDocument.methods document
             |> List.filter (fun d -> d.Method.Shape = MethodShape.Call)
             |> List.map (fun d -> entryOf d (fun _ -> async { return Error CallError.Cancelled }))) [] []

    let unaryOf (answer: ServerAnswer) : ServerReply =
        match answer with
        | ServerAnswer.Reply reply -> reply
        | ServerAnswer.Streaming _ -> failwith "the server answered a stream"

    /// Serve a batch to the whole fixture contract with a host that keeps every admission and admits nothing.
    let served (body: byte[]) : ServerReply * Admission list =
        let admissions = ResizeArray<Admission>()

        let host: ServerHost<unit, unit> = {
            MaxBodyBytes = BodyLimit.Unbounded
            BatchConcurrency = 1
            ScheduleJob = ServerHost.scheduleNow
            SameOwner = ServerHost.structuralOwner
            ServerAbandon = System.Threading.CancellationToken.None
            Admit =
                fun () admission ->
                    admissions.Add admission

                    async {
                        return
                            AdmissionResult.Refuse(CallError.Refused(RefusalReason.Policy, "the harness runs nothing"))
                    }
            Complete = ServerHost.noComplete
            OnFault = ServerHost.noFault
        }

        let answer =
            now (Server.serveProfiles host (jobsOf (fun () -> "unused")) callTable () (batchRequestOf body))

        unaryOf answer, List.ofSeq admissions

    let refusalOf (reply: ServerReply) : DecodeError =
        match reply.Status, reply.Body |> Option.map Envelope.read with
        | 400, Some(Ok(CallError.Decode(DecodeSubject.Arguments, [ refusal ]))) when framed reply -> refusal
        | status, body -> mismatch $"the server answered {status} with {body}"

    {
        noProfileSubject with
            ReadBatch =
                Some(fun bytes ->
                    match served bytes with
                    | reply, admissions when reply.Status = 200 ->
                        Ok [
                            for a in admissions ->
                                match a.Kind with
                                | AdmissionKind.Call call ->
                                    MethodDescriptor.name a.Method, call.Version, call.Arguments, call.Key
                                | AdmissionKind.Watch handle ->
                                    failwith $"unexpected watch admission for {handle} in batch"
                        ]
                    | reply, _ -> Error(refusalOf reply))
            AnswerCall =
                Some(fun name schema arguments ->
                    let body =
                        Canonical.write
                            Rendering.CrossHost
                            (JObj [
                                "calls",
                                JArr [ JObj [ "arguments", arguments; "method", JStr name; "schema", JInt schema ] ]
                            ])

                    match served (Hash.utf8Bytes body) with
                    | _, [ { Kind = AdmissionKind.Call call } ] -> Ok call.Arguments
                    | _, [ { Kind = AdmissionKind.Watch handle } ] ->
                        failwith $"unexpected watch admission for {handle} in batch"
                    | reply, [] when reply.Status = 200 ->
                        match
                            reply.Body
                            |> Option.map (Batch.readReplies [ methodNamed document "Catalogue.count" ])
                        with
                        | Some(Ok [ Error e ]) -> Error e
                        | other -> failwith (sprintf "the batch's reply is %A" other)
                    | reply, _ -> failwith $"the server answered {reply.Status} with {reply.Body}")
            WriteReplies =
                Some(fun methods replies ->
                    // Each call answers what the vector says, in order: the entries read nothing and run the next
                    // answer.
                    let answers = System.Collections.Generic.Queue<Result<string option, CallError>>()

                    for d, r in List.zip methods replies do
                        answers.Enqueue(
                            match r with
                            | Ok(Some v) -> Reply.write d v |> Result.map Some |> Result.defaultWith failwith |> Ok
                            | Ok None -> Ok None
                            | Error e -> Error e
                        )

                    let table =
                        tableOf
                            (methods
                             |> List.distinctBy MethodDescriptor.name
                             |> List.map (fun d -> {
                                 Method = d
                                 Read =
                                     fun _ ->
                                         Ok {
                                             Arguments = []
                                             Run = fun () -> async { return answers.Dequeue() }
                                         }
                             })) [] []

                    let body =
                        Canonical.write
                            Rendering.CrossHost
                            (JObj [
                                "calls",
                                JArr [
                                    for d in methods ->
                                        JObj [
                                            "arguments", JObj []
                                            "method", JStr(MethodDescriptor.name d)
                                            "schema", JInt(Negotiation.first d.Method.Serves |> Option.defaultValue 1)
                                        ]
                                ]
                            ])

                    let host: ServerHost<unit, unit> = {
                        MaxBodyBytes = BodyLimit.Unbounded
                        BatchConcurrency = 1
                        ScheduleJob = ServerHost.scheduleNow
                        SameOwner = ServerHost.structuralOwner
                        ServerAbandon = System.Threading.CancellationToken.None
                        Admit = fun () _ -> async { return AdmissionResult.Run() }
                        Complete = ServerHost.noComplete
                        OnFault = ServerHost.noFault
                    }

                    match
                        unaryOf (
                            now (
                                Server.serveProfiles
                                    host
                                    (jobsOf (fun () -> "unused"))
                                    table
                                    ()
                                    (batchRequestOf (Hash.utf8Bytes body))
                            )
                        )
                    with
                    | reply when reply.Status = 200 && framed reply -> Ok(defaultArg reply.Body "")
                    | reply -> Error $"the server answered {reply.Status} with {reply.Body}")
            WriteStream =
                Some(fun d frames ->
                    let entry: StreamEntry<unit> = {
                        Method = d
                        Read =
                            fun _ ->
                                Ok {
                                    Arguments = []
                                    Run =
                                        fun () emit -> async {
                                            let mutable outcome = Ok()

                                            for f in frames do
                                                match f with
                                                | Frame.Item v ->
                                                    match Reply.write d v with
                                                    | Ok text ->
                                                        let! _ = emit text
                                                        ()
                                                    | Error reason -> failwith reason
                                                | Frame.End -> outcome <- Ok()
                                                | Frame.Failed e -> outcome <- Error e

                                            return outcome
                                        }
                                }
                    }

                    let version = Negotiation.first d.Method.Serves |> Option.defaultValue 1 |> string

                    match
                        now (
                            Server.serveProfiles
                                admitAll
                                (jobsOf (fun () -> "unused"))
                                (tableOf [] [] [ entry ])
                                ()
                                (post
                                    (MethodDescriptor.route d)
                                    [
                                        "Content-Type", "application/json"
                                        Negotiation.Header, version
                                        "Accept", Stream.MediaType
                                    ]
                                    (Hash.utf8Bytes "{}"))
                        )
                    with
                    | ServerAnswer.Streaming reply when
                        reply.Status = 200
                        && field "Content-Type" reply.Headers = [ Stream.MediaType ]
                        && field "Cache-Control" reply.Headers = [ "no-store" ]
                        ->
                        Ok(collected reply)
                    | ServerAnswer.Streaming reply -> Error $"the stream is framed {reply.Status} {reply.Headers}"
                    | ServerAnswer.Reply reply -> Error $"the server answered {reply.Status} with {reply.Body}")
            // The job moves as the vector says while its watch is written: each frame the server writes moves the
            // job to the state the next frame holds, so the server's frames are its own reading of each change.
            WriteWatch =
                Some(fun d frames ->
                    let states =
                        frames
                        |> List.choose (fun f ->
                            match f with
                            | Frame.Item job -> Some job
                            | _ -> None)

                    match states with
                    | [] -> Error "a watch holds the job's state"
                    | first :: _ ->
                        let jobs = JobMemory.store<unit> (fun () -> first.Handle)
                        let queuedHost = admitAll |> ServerHost.withScheduleJob ignore

                        // The work runs elsewhere and reports its moves to the store port, as a host's queue does.
                        let work = Async.FromContinuations(fun (_, _, _) -> ())

                        let entry: JobEntry<unit> = {
                            Method = d
                            Read =
                                fun _ ->
                                    Ok {
                                        Arguments = []
                                        Run = fun () _ -> work
                                    }
                        }

                        let table = tableOf [] [ entry ] []
                        let version = Negotiation.first d.Method.Serves |> Option.defaultValue 1 |> string

                        let started =
                            now (
                                Server.serveProfiles
                                    queuedHost
                                    jobs
                                    table
                                    ()
                                    (post
                                        (MethodDescriptor.route d)
                                        [ "Content-Type", "application/json"; Negotiation.Header, version ]
                                        (Hash.utf8Bytes "{}"))
                            )

                        match started with
                        | ServerAnswer.Reply reply when reply.Status = Job.Accepted ->
                            let moveTo (job: Job<IdlValue option>) =
                                let target =
                                    match job.State with
                                    | JobState.Queued -> None
                                    | JobState.Running p -> Some(JobState.Running p)
                                    | JobState.Succeeded r ->
                                        Some(
                                            JobState.Succeeded(
                                                r
                                                |> Option.map (fun v -> Reply.write d v |> Result.defaultWith failwith)
                                            )
                                        )
                                    | JobState.Failed e -> Some(JobState.Failed e)

                                match target with
                                | None -> ()
                                | Some nextState ->
                                    match now (jobs.Read job.Handle) with
                                    | Ok(Some record) ->
                                        match now (jobs.Move job.Handle record.Snapshot nextState) with
                                        | Ok _ -> ()
                                        | Error refusal -> failwith (sprintf "watch harness move refused: %A" refusal)
                                    | other -> failwith (sprintf "watch harness read failed: %A" other)

                            moveTo first

                            let watched =
                                Job.writeHandle first.Handle |> Result.defaultWith failwith |> Hash.utf8Bytes

                            match
                                now (
                                    Server.serveProfiles
                                        queuedHost
                                        jobs
                                        table
                                        ()
                                        (post
                                            Job.WatchRoute
                                            [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
                                            watched)
                                )
                            with
                            | ServerAnswer.Streaming reply ->
                                let pieces = ResizeArray<byte[]>()
                                let next = ref (List.tail states)

                                now (
                                    reply.Body(fun bytes -> async {
                                        pieces.Add bytes

                                        match next.Value with
                                        | job :: rest ->
                                            next.Value <- rest
                                            moveTo job
                                        | [] -> ()

                                        return true
                                    })
                                )

                                Ok(Array.concat pieces)
                            | ServerAnswer.Reply reply ->
                                Error $"the watch was answered {reply.Status} with {reply.Body}"
                        | ServerAnswer.Reply reply ->
                            Error $"the job's start was answered {reply.Status} with {reply.Body}"
                        | ServerAnswer.Streaming _ -> Error "the job's start was answered with a stream")
            WriteJob =
                Some(fun d job ->
                    jobText d job
                    |> Result.bind (fun job ->
                        let reply = Server.jobReply d job

                        if reply.Status = Job.Accepted && framed reply then
                            Ok(defaultArg reply.Body "")
                        else
                            Error $"the job's reply is {reply.Status} with {reply.Body}"))
            // The store holds a job under the handle the body names, when the runtime reads one, so that the server's
            // answer says which handle it read: a watch of that job, or the refusal of a body that is no handle
            // document.
            ReadHandle =
                Some(fun bytes ->
                    let named =
                        Fuaran.RPC.Utf8.decode bytes
                        |> Option.bind (fun text -> Job.readHandle text |> Result.toOption)

                    let d = methodNamed document "Catalogue.export"
                    let jobs = jobsOf (fun () -> defaultArg named "unheld")

                    let table =
                        tableOf [] [
                            {
                                Method = d
                                Read =
                                    fun _ ->
                                        Ok {
                                            Arguments = []
                                            Run = fun () _ -> async { return Ok(Some "\"\"") }
                                        }
                            }
                        ] []

                    named
                    |> Option.iter (fun _ ->
                        now (
                            Server.serveProfiles
                                admitAll
                                jobs
                                table
                                ()
                                (post
                                    (MethodDescriptor.route d)
                                    [ "Content-Type", "application/json"; Negotiation.Header, "1" ]
                                    (Hash.utf8Bytes "{}"))
                        )
                        |> ignore)

                    match
                        now (
                            Server.serveProfiles
                                admitAll
                                jobs
                                table
                                ()
                                (post Job.WatchRoute [ "Content-Type", "application/json" ] bytes)
                        )
                    with
                    | ServerAnswer.Streaming _ when named.IsSome -> Ok named.Value
                    | ServerAnswer.Streaming _ -> Error(mismatch "the server watched a job under no handle")
                    | ServerAnswer.Reply reply -> Error(refusalOf reply))
    }
