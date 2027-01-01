// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open System
open System.Threading
open Fuaran.Core
open Fuaran.Transport

/// What a caller sends calls with: where the methods are mounted, the transport it sends through and how a call is
/// retried. A value the caller builds and passes to every send; the client keeps nothing between calls.
type Client = {
    /// Where the host mounts its methods: a URL with no trailing solidus (section 5.1). A call goes to
    /// `{Base}/{contract}/{method}`.
    Base: string
    /// The egress the caller supplies: every profile's requests go through it, a body of text or of bytes, whole or
    /// read as it arrives.
    Transport: IHttpTransport
    /// The header fields every request carries beside the binding's own: how the caller identifies itself, which is the
    /// host's to say (section 5.2).
    Headers: (string * string) list
    /// The retry loop's effects: its clock, its sleep, its jitter source and the caller's cancellation.
    Retry: RetryHost
    /// How the call of a method declared idempotent is retried when its outcome is unknown (section 5.7). A method not
    /// declared idempotent is sent once.
    Policy: RetryPolicy
    /// Each attempt sequence's overall budget, from its start.
    Deadline: TimeSpan
    /// The maximum number of buffered bytes admitted in one stream or watch frame between `1E` and `0A` before the
    /// stream is abandoned with `LimitExceeded` (`Stream.DefaultMaxFrameBytes` = 4 MB by default).
    MaxFrameBytes: int
}

/// One call to send in a batch (specification section 11): the method, its arguments document in canonical text, and
/// its idempotency key, when it has one. Its labels are written qualified (`BatchItem.Method`), so a record of the same
/// labels elsewhere is never inferred as one.
[<RequireQualifiedAccess>]
type BatchItem = {
    /// The method called: of shape `call`.
    Method: MethodDescriptor
    /// The arguments document, in canonical text.
    Body: string
    /// The call's idempotency key (section 11.4): the same on every attempt, and no other call's.
    Key: string option
}

/// What stops a stream or a watch: the caller's side of abandoning it (section 12.6). Stopping abandons the request
/// in flight; to the caller, the stream's outcome is then `cancelled`. Stopping a watch never cancels its job.
[<Sealed>]
type StreamStop() =
    let mutable stopped = false
    let mutable abandon: (unit -> unit) option = None

    /// Whether the stream has been stopped.
    member _.IsStopped = stopped

    /// Stop the stream: abandon the request in flight, if there is one, and any that would follow.
    member _.Stop() =
        if not stopped then
            stopped <- true
            abandon |> Option.iter (fun f -> f ())

    /// The response to abandon when the stream is stopped: at once, if it already has been.
    member internal _.Attach(f: unit -> unit) =
        abandon <- Some f

        if stopped then
            f ()

/// Sending a call and reading its reply (specification sections 5.2, 5.7, 7.4 and 10.5).
[<RequireQualifiedAccess>]
module Client =

    /// A client over a transport, for methods mounted at `baseUrl`: no header fields of the caller's, the system's
    /// clock, timer and random source with no cancellation, the transport's default retry policy, no deadline and
    /// `Stream.DefaultMaxFrameBytes` (4 MB) per stream frame.
    let create (baseUrl: string) (transport: IHttpTransport) : Client = {
        Base = baseUrl
        Transport = transport
        Headers = []
        Retry = RetryHost.system CancellationToken.None
        Policy = RetryPolicy.defaults
        Deadline = RetryDecision.longest
        MaxFrameBytes = Stream.DefaultMaxFrameBytes
    }

    /// A copy of `client` whose per-frame byte ceiling on streams and watches is `maxFrameBytes`.
    let withMaxFrameBytes (maxFrameBytes: int) (client: Client) : Client = {
        client with
            MaxFrameBytes = maxFrameBytes
    }

    /// A copy of `client` whose requests carry the W3C Trace Context `traceparent` field set to `traceparent`,
    /// replacing any existing `traceparent` field on `client.Headers` (matched ASCII case-insensitively) so repeated
    /// calls never emit a duplicate header. Refuses any value `Trace.tryRead` does not accept with `Error`, without
    /// throwing.
    let withTraceparent (traceparent: string) (client: Client) : Result<Client, string> =
        match Trace.tryRead traceparent with
        | None ->
            Error
                "traceparent must be a 55-character W3C Trace Context version-00 value (00-<32 lower-case hex>-<16 lower-case hex>-<2 lower-case hex>, with non-zero trace and parent ids)"
        | Some valid ->
            let kept =
                client.Headers
                |> List.filter (fun (name, _) ->
                    not (String.Equals(name, Trace.Header, StringComparison.OrdinalIgnoreCase)))

            Ok {
                client with
                    Headers = kept @ [ Trace.Header, valid ]
            }

    /// The request of one call (section 5.2): `POST` to the method's route, `Content-Type: application/json`, the
    /// schema version the body is written under, `Accept: application/json`, the caller's own fields, and the
    /// arguments document as the body, always present.
    let request (client: Client) (d: MethodDescriptor) (version: int) (body: string) : HttpRequest =
        HttpRequest.post
            (client.Base + "/" + MethodDescriptor.route d)
            (client.Headers
             @ [
                 "Content-Type", "application/json"
                 Negotiation.Header, string version
                 "Accept", "application/json"
             ])
            body

    /// The outcome of a reply that arrived (section 5.7, steps 2 to 4). 200 and 204 are read by the call's reader,
    /// which reads a 200's body at the declared result type and knows what a 204 means for its method. Any other
    /// status is read as an error envelope, and the envelope is the outcome; a body that does not read as one is
    /// `transport` with the reply's status, never the read's refusal, because a reply this binding did not write came
    /// from something between the two sides.
    let read
        (readBody: string option -> Result<'Result, CallError>)
        (response: HttpResponse)
        : Result<'Result, CallError> =
        match response.StatusCode with
        | 200 -> readBody (Some response.Body)
        | 204 -> readBody None
        | status ->
            match Envelope.read response.Body with
            | Ok envelope -> Error envelope
            | Error _ ->
                let known = if status >= 100 && status <= 599 then Some status else None
                Error(CallError.Transport($"a reply with status {status} that is not an error envelope", known))

    /// The version to send again after `versionUnsupported` (section 7.4): the greatest version both spoken and served,
    /// when the call has not been sent under it yet; otherwise `None`, and the envelope is the call's outcome.
    let resendVersion (spoken: int list) (sent: int list) (served: int list) : int option =
        Negotiation.choose spoken served
        |> Option.filter (fun v -> not (List.contains v sent))

    /// How the transport reads a reply that is not a success, to decide whether to send the call again: the error
    /// envelope decides, never the status, which is a courtesy to the machinery between the two sides (sections 5.5,
    /// 5.7 and 6.8). An envelope that leaves the caller not knowing whether the call ran, `transport` or `cancelled`
    /// by the server, is worth another attempt whatever its status: `Transient`, with the server's `Retry-After`. Any
    /// other envelope says the call ran or that it did not, and is `Permanent` whatever its status, so it is the
    /// outcome. A reply that is not an envelope came from something between the two sides and its outcome is
    /// `transport` with its status; with no envelope to decide, the status is all there is, and the transport's own
    /// rule reads it (`TransportError.classify`: a 429 or a 5xx `Transient`, any other `Permanent`), as it reads the
    /// marker of a call an outbound budget refused before it was sent.
    let classify (response: HttpResponse) : TransportError =
        match Headers.tryFind TransportError.RefusedHeader response.Headers, Envelope.read response.Body with
        | None, Ok(CallError.Transport _)
        | None, Ok CallError.Cancelled ->
            TransportError.Transient(response, TransportError.tryRetryAfter response.Headers)
        | None, Ok _ -> TransportError.Permanent response
        | _ -> TransportError.classify response

    /// The retry policy a call is sent under: the client's for a method declared idempotent, and none for any other,
    /// which is sent once (section 5.7).
    let private policyFor (client: Client) (idempotent: bool) : RetryPolicy =
        if idempotent then client.Policy else RetryPolicy.noRetry

    /// The outcome of a call from what the retry loop answered. A success is read by `readReply`. When the loop stopped
    /// short: the caller's cancellation is `cancelled`; a reply that arrived is read as any reply is; no reply is
    /// `transport` with no status.
    let private settled
        (readReply: HttpResponse -> Result<'Result, CallError>)
        (sent: Result<HttpResponse, RetryFailure>)
        : Result<'Result, CallError> =
        match sent with
        | Ok response -> readReply response
        | Error failure ->
            match failure.Reason, failure.LastError with
            | StopReason.Cancelled, _
            | _, None -> Error CallError.Cancelled
            | _, Some(TransportError.Transient(response, _))
            | _, Some(TransportError.Permanent response) -> readReply response
            | _, Some(TransportError.Network message) -> Error(CallError.Transport(message, None))
            | _, Some(TransportError.Refused reason) -> Error(CallError.Transport(reason, None))

    /// Send one request through the client's transport, under the transport's retry loop with the client's
    /// classification (`classify`), and read what came back with `readReply`. An attempt is sent again only when the
    /// classification finds it worth another (no reply, an envelope whose outcome is unknown, or a reply that is not an
    /// envelope with a 429 or a 5xx), and only for a method declared idempotent.
    let private attempt
        (client: Client)
        (idempotent: bool)
        (readReply: HttpResponse -> Result<'Result, CallError>)
        (request: HttpRequest)
        : Async<Result<'Result, CallError>> =
        async {
            let! sent =
                HttpCall.sendWith classify client.Retry (policyFor client idempotent) client.Transport {
                    Request = request
                    IdempotencyKey = None
                    Deadline = client.Deadline
                }

            return settled readReply sent
        }

    /// One attempt sequence under the highest schema version the caller speaks for the method, and after
    /// `versionUnsupported` one more under `resendVersion`, the first request not having run; the answer to that
    /// second request is the outcome, whatever it is (section 7.4). `under` sends the call under a version.
    let private negotiated
        (spoken: int list)
        (under: int -> Async<Result<'Result, CallError>>)
        : Async<Result<'Result, CallError>> =
        async {

            match Negotiation.first spoken with
            | None -> return Error(CallError.VersionUnsupported(None, []))
            | Some version ->
                let! outcome = under version

                match outcome with
                | Error(CallError.VersionUnsupported(_, served)) ->
                    match resendVersion spoken [ version ] served with
                    | Some next -> return! under next
                    | None -> return outcome
                | _ -> return outcome
        }

    /// Send a call and answer its outcome: the result, or the one error it ended in. A call whose arguments could not
    /// be written ends in that error unsent. The call is sent first under the highest schema version the caller speaks
    /// for the method, which is every version the declaration it was generated from serves. After
    /// `versionUnsupported` it is sent once more, under `resendVersion`, the first request not having run; the answer
    /// to that second request is the outcome, whatever it is (section 7.4).
    let send (client: Client) (call: Call<'Result>) : Async<Result<'Result, CallError>> = async {
        match call.Body with
        | Error unsent -> return Error unsent
        | Ok body ->
            let under (version: int) =
                attempt client call.Method.Method.Idempotent (read call.Read) (request client call.Method version body)

            return! negotiated call.Method.Method.Serves under
    }

    /// The request of one call in the binary encoding (section 10.5): the request of section 5.2 with
    /// `Content-Type: application/cbor`, `Accept: application/cbor`, and the binary document of the arguments as the
    /// body.
    let binaryRequest (client: Client) (d: MethodDescriptor) (version: int) (body: byte[]) : HttpByteRequest =
        let media = Encoding.mediaType Encoding.Binary

        HttpByteRequest.post
            (client.Base + "/" + MethodDescriptor.route d)
            (client.Headers
             @ [ "Content-Type", media; Negotiation.Header, string version; "Accept", media ])
            body

    /// A response of the binary profile with its body as text: the body of an error reply is an envelope in JSON
    /// (section 10.5), and bytes that are not UTF-8 are no envelope. The client's own strict reading, not the
    /// transport's `HttpByteResponse.toText`, which reads such bytes as U+FFFD. Named in full, because under Fable the
    /// transport's own internal `Utf8` is in scope too.
    let private asText (response: HttpByteResponse) : HttpResponse = {
        StatusCode = response.StatusCode
        Headers = response.Headers
        Body = Fuaran.RPC.Utf8.decode response.Body |> Option.defaultValue ""
    }

    /// The outcome of a reply to a request sent in the binary encoding (section 10.5). A 200 whose `Content-Type` is
    /// `application/cbor` is read as the binary document of the result, and a fault in it is `decode` with subject
    /// `reply`; a 200 of any other media type is `decode` with subject `reply` and `InvalidJson` at the empty path,
    /// because its body is not a document of the encoding the caller asked for. For a method that answers nothing the
    /// call succeeded and no body is read. Every other status is read as `read` reads it: an error envelope in JSON.
    let readBinary (call: Call<'Result>) (response: HttpByteResponse) : Result<'Result, CallError> =
        let refused (refusal: DecodeError) =
            Error(CallError.Decode(DecodeSubject.Reply, [ refusal ]))

        let media =
            response.Headers
            |> Headers.tryFind "Content-Type"
            |> Option.map (fun value -> value.Split(';').[0].Trim().ToLowerInvariant())

        match response.StatusCode, call.Method.Method.Result with
        | 200, None -> call.Read None
        | 200, Some _ when media = Some(Encoding.mediaType Encoding.Binary) ->
            match Reply.textOfBinary call.Method response.Body with
            | Ok text -> call.Read(Some text)
            | Error refusal -> refused refusal
        | 200, Some _ ->
            refused {
                Code = DecodeCode.InvalidJson
                Path = []
                Expected = "a reply in the binary encoding"
                Message = "not valid CBOR: a reply of another media type"
            }
        | _ -> read call.Read (asText response)

    /// Send a call in the binary encoding and answer its outcome (section 10.5). The arguments document the call
    /// holds as canonical text is sent as its binary document, through the client's transport (`SendBytes`), and a
    /// reply to a call that ran is read from its binary document; versions are negotiated and an idempotent method
    /// retried as `send` does, under the transport's retry loop with the client's classification. A failure is read
    /// from its envelope in JSON, as always, the body read strictly as UTF-8.
    ///
    /// When the server answers `rejected`, category `user`, with status 415, it does not serve the profile and did
    /// not run the call: the call is then sent once more by `send`, in JSON, whatever the method declares, and that
    /// is the outcome.
    let sendBinary (client: Client) (call: Call<'Result>) : Async<Result<'Result, CallError>> = async {
        match
            call.Body
            |> Result.bind (fun text ->
                Request.binaryOfText call.Method text
                |> Result.mapError (fun refusal -> CallError.Decode(DecodeSubject.Arguments, [ refusal ])))
        with
        | Error unsent -> return Error unsent
        | Ok body ->
            // The status of the last reply read: what tells a refusal at check 3 from another `user` rejection.
            let status = ref 0

            let under (version: int) = async {
                let request = binaryRequest client call.Method version body

                // The transport's loop with the client's classification, as `attempt` sends a call: the loop is driven
                // here so that the classification, and the reply the outcome is read from, see the body as the
                // client reads it, strictly.
                let! sent =
                    RetryLoop.run
                        client.Retry
                        (policyFor client call.Method.Method.Idempotent)
                        client.Deadline
                        (fun _ -> async {
                            let! response = client.Transport.SendBytes request
                            status.Value <- response.StatusCode

                            if HttpByteResponse.isSuccess response then
                                return Ok response
                            else
                                return Error(classify (asText response))
                        })

                return
                    match sent with
                    | Ok response -> readBinary call response
                    | Error failure -> settled (read call.Read) (Error failure)
            }

            let! outcome = negotiated call.Method.Method.Serves under

            match outcome with
            | Error(CallError.Rejected(Category.User, _)) when status.Value = 415 -> return! send client call
            | _ -> return outcome
    }

    // ---- the further profiles (sections 11 to 13), each JSON only ----

    /// A call alone, under one version, with the header fields `extra` beside the client's own.
    let private alone
        (client: Client)
        (extra: (string * string) list)
        (call: Call<'Result>)
        (body: string)
        (version: int)
        : Async<Result<'Result, CallError>> =
        let withExtra = {
            client with
                Headers = client.Headers @ extra
        }

        attempt withExtra call.Method.Method.Idempotent (read call.Read) (request withExtra call.Method version body)

    /// The request of a batch (section 11.1): `POST` to `{Base}/$batch`, `Content-Type` and `Accept`
    /// `application/json`, the caller's own fields, and the batch as the body; or why the calls are no batch.
    let batchRequest (client: Client) (calls: BatchCall list) : Result<HttpRequest, string> =
        Batch.write calls
        |> Result.map (fun body ->
            HttpRequest.post
                (client.Base + "/" + Batch.Route)
                (client.Headers
                 @ [ "Content-Type", "application/json"; "Accept", "application/json" ])
                body)

    /// The outcome of each call of a batch of calls of these methods, from the reply that arrived (section 11.6): a
    /// `200` read as a batch reply, a fault outside every reply being every call's `decode`; any other status read as
    /// an error envelope, as `read` reads it, whose one outcome is every call's. `Error` is that one outcome.
    let readBatch (methods: MethodDescriptor list) (response: HttpResponse) : Result<CallReply list, CallError> =
        match response.StatusCode with
        | 200 ->
            match Batch.outcomes methods response.Body with
            | Ok replies -> Ok replies
            | Error refusal ->
                Ok(
                    methods
                    |> List.map (fun _ -> Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])))
                )
        | _ ->
            match
                read
                    (fun _ ->
                        Error(
                            CallError.Decode(
                                DecodeSubject.Reply,
                                [
                                    DecodeError.make DecodeCode.InvalidJson "a batch reply" "a reply with no body"
                                ]
                            )
                        ))
                    response
            with
            | Error e -> Error e
            | Ok() -> Error(CallError.Transport("a batch was answered with no batch reply", Some response.StatusCode))

    /// Whether the server said it serves no batches, and ran none of the calls (section 11.7).
    let private noBatches (outcome: Result<CallReply list, CallError>) : bool =
        match outcome with
        | Error(CallError.Refused(RefusalReason.UnknownMethod, _)) -> true
        | _ -> false

    /// One batch of calls, each under its version, sent once and sent again under the retry loop only when its
    /// outcome is unknown and every call in it is of a method declared idempotent (section 11.7).
    let private batchOnce (client: Client) (items: (BatchItem * int) list) : Async<Result<CallReply list, CallError>> =
        let calls = [
            for item, version in items ->
                {
                    Method = MethodDescriptor.name item.Method
                    Schema = version
                    Arguments =
                        match Decoder.parse ReadOptions.strict item.Body with
                        | Ok j -> j
                        | Error _ -> JObj []
                    Key = item.Key
                }
        ]

        let methods = items |> List.map (fun (item, _) -> item.Method)

        match batchRequest client calls with
        | Error reason -> async.Return(Error(CallError.Transport(reason, None)))
        | Ok batchRequest ->
            attempt
                client
                (items |> List.forall (fun (item, _) -> item.Method.Method.Idempotent))
                (readBatch methods)
                batchRequest

    /// A call that reads a reply as its text: what a batch's call is sent alone as.
    let private asCall (item: BatchItem) : Call<string option> = {
        Method = item.Method
        Body = Ok item.Body
        Read = Ok
    }

    /// The refusal of a key not of the form of section 11.4, or not the call's own: the call is sent nowhere.
    let private keyRefused (key: string) : Result<'T, CallError> =
        Error(
            CallError.Decode(
                DecodeSubject.Arguments,
                [
                    DecodeError.make
                        DecodeCode.OutOfRange
                        "an idempotency key (section 11.4), no other call's"
                        $"'{key}' is not an idempotency key, or is another call's"
                ]
            )
        )

    let private keyFields (item: BatchItem) : (string * string) list =
        match item.Key with
        | Some key -> [ Batch.KeyHeader, key ]
        | None -> []

    /// One call sent alone, with its key in `Fuaran-Rpc-Idempotency-Key` (section 11.4), its version negotiated as
    /// `send` negotiates it.
    let private sendItem (client: Client) (item: BatchItem) : Async<CallReply> =
        let call = asCall item

        negotiated item.Method.Method.Serves (alone client (keyFields item) call item.Body)

    /// The calls of `sendBatch` whose keys are good, sent: as batches, alone where a method declares it, in order.
    let rec private sendKeyed (client: Client) (items: BatchItem list) : Async<CallReply list> = async {
        match items with
        | [] -> return []
        | _ when items |> List.exists _.Method.Alone ->
            let alone, together =
                items |> List.indexed |> List.partition (fun (_, item) -> item.Method.Alone)

            let! batched = sendKeyed client (List.map snd together)
            let replies = ResizeArray(List.zip (List.map fst together) batched)

            for at, item in alone do
                let! reply = sendItem client item
                replies.Add((at, reply))

            return replies |> List.ofSeq |> List.sortBy fst |> List.map snd
        | [ one ] ->
            let! reply = sendItem client one
            return [ reply ]
        | _ when items.Length > Batch.MaxCalls ->
            let! first = sendKeyed client (List.take Batch.MaxCalls items)
            let! rest = sendKeyed client (List.skip Batch.MaxCalls items)
            return first @ rest
        | _ ->
            // Each call by its position, so that an answer finds its call whatever the calls hold.
            let sendable =
                items
                |> List.indexed
                |> List.choose (fun (at, item) ->
                    Negotiation.first item.Method.Method.Serves
                    |> Option.map (fun v -> (at, item), v))

            let! outcome =
                match sendable with
                | [] -> async.Return(Ok [])
                | [ (_, one), version ] -> async {
                    let! reply = alone client (keyFields one) (asCall one) one.Body version
                    return Ok [ reply ]
                  }
                | _ -> batchOnce client (sendable |> List.map (fun ((_, item), v) -> item, v))

            if noBatches outcome && sendable.Length > 1 then
                let replies = ResizeArray<CallReply>()

                for item in items do
                    let! reply = sendItem client item
                    replies.Add reply

                return List.ofSeq replies
            else
                let answered =
                    match outcome with
                    | Ok replies -> List.zip sendable replies
                    | Error e -> sendable |> List.map (fun sent -> sent, Error e)

                // The calls answered `versionUnsupported` that another version may serve, sent once more together.
                let again =
                    answered
                    |> List.choose (fun (((at, item), version), reply) ->
                        match reply with
                        | Error(CallError.VersionUnsupported(_, served)) ->
                            resendVersion item.Method.Method.Serves [ version ] served
                            |> Option.map (fun next -> (at, item), next)
                        | _ -> None)

                let! resent =
                    match again with
                    | [] -> async.Return []
                    | [ (at, item), version ] -> async {
                        let! reply = alone client (keyFields item) (asCall item) item.Body version
                        return [ at, reply ]
                      }
                    | _ -> async {
                        let! outcome = batchOnce client (again |> List.map (fun ((_, item), v) -> item, v))

                        return
                            match outcome with
                            | Ok replies -> List.zip (again |> List.map (fst >> fst)) replies
                            | Error e -> again |> List.map (fun ((at, _), _) -> at, Error e)
                      }

                return
                    items
                    |> List.mapi (fun at _ ->
                        match resent |> List.tryFind (fun (i, _) -> i = at) with
                        | Some(_, reply) -> reply
                        | None ->
                            match answered |> List.tryFind (fun (((i, _), _), _) -> i = at) with
                            | Some(_, reply) -> reply
                            | None -> Error(CallError.VersionUnsupported(None, [])))
    }

    /// Send calls as batches and answer each call's outcome, in their order (section 11). A run of more than 32 calls
    /// is sent as several batches, one after another; one call is sent alone, as section 11.8 says a lone call should
    /// be. Each call is sent under the highest version its method serves and carries its key; a call answered
    /// `versionUnsupported` is sent once more, under the version section 7.4 chooses, in a later batch. A batch whose
    /// outcome is unknown is sent again only when every call in it may be. A server that answers `refused`, reason
    /// `unknownMethod`, serves no batches and ran nothing: each call is then sent alone. A call of a method that
    /// declares `alone` is never put in a batch: it is sent alone, after the batch of the others, and its outcome keeps
    /// its place among theirs.
    /// Each call carries its key, which must be of the form of section 11.4 and no other call's: a call whose key is
    /// not, or repeats a key an earlier call of the same `sendBatch` carries, is refused unsent, `Decode` with subject
    /// `Arguments`, and the others are sent.
    let sendBatch (client: Client) (items: BatchItem list) : Async<CallReply list> = async {
        let refused =
            items
            |> List.indexed
            |> List.fold
                (fun (seen, refused) (at, item) ->
                    match item.Key with
                    | Some key when not (Batch.isKey key) || Set.contains key seen ->
                        seen, Map.add at (keyRefused key) refused
                    | Some key -> Set.add key seen, refused
                    | None -> seen, refused)
                (Set.empty, Map.empty)
            |> snd

        let sendable =
            items
            |> List.indexed
            |> List.filter (fun (at, _) -> not (Map.containsKey at refused))

        let! sent = sendKeyed client (List.map snd sendable)
        let answered = Map.ofList (List.zip (List.map fst sendable) sent)

        return
            items
            |> List.mapi (fun at _ ->
                match Map.tryFind at refused with
                | Some refusal -> refusal
                | None -> answered[at])
    }

    /// The request of a stream (section 12.1): the request of section 5.2 with `Accept: application/json-seq`.
    let streamRequest (client: Client) (d: MethodDescriptor) (version: int) (body: string) : HttpRequest =
        HttpRequest.post
            (client.Base + "/" + MethodDescriptor.route d)
            (client.Headers
             @ [
                 "Content-Type", "application/json"
                 Negotiation.Header, string version
                 "Accept", Stream.MediaType
             ])
            body

    /// The request of a watch (section 13.5): `POST` to `{Base}/$watch` with the handle document as the body.
    let watchRequest (client: Client) (handle: string) : Result<HttpRequest, string> =
        Job.writeHandle handle
        |> Result.map (fun body ->
            HttpRequest.post
                (client.Base + "/" + Job.WatchRoute)
                (client.Headers
                 @ [ "Content-Type", "application/json"; "Accept", Stream.MediaType ])
                body)

    /// The response to a request of a stream or a watch, read as it arrives through the client's transport
    /// (`StreamBytes`), with the reader's guarantees held (`HttpByteStream.guard`): nothing is answered after it is
    /// abandoned, and the host's abandon is reached once.
    let private opened (client: Client) (request: HttpRequest) : Async<HttpByteStream> = async {
        let! response = client.Transport.StreamBytes(HttpByteRequest.ofText request)
        return HttpByteStream.guard response
    }

    /// The whole body of a response read as it arrives, for a reply that is not a stream.
    let private drained (response: HttpByteStream) : Async<byte[]> = async {
        let pieces = ResizeArray<byte[]>()
        let mutable reading = true

        while reading do
            let! piece = response.Next()

            match piece with
            | Some bytes -> pieces.Add bytes
            | None -> reading <- false

        return Array.concat pieces
    }

    let private refusalOf (e: CallError) : DecodeError =
        match e with
        | CallError.Decode(_, refusal :: _) -> refusal
        | other -> DecodeError.make DecodeCode.SchemaFault "an item the caller's code reads" (sprintf "%A" other)

    /// The outcome of a reply read as a stream (section 12.5) under `maxFrameBytes` per frame, its items handed to
    /// `deliver` as each frame is read. Status `200` with `Content-Type: application/json-seq` is read frame by frame
    /// to the end of the body: the outcome is success at `end` and the envelope at `error`, the server having ended
    /// the body there; a refusal of section 12.4 or a frame exceeding `maxFrameBytes` abandons the response and is
    /// `decode`, subject `reply`, without reading further chunks, while a body that ended with no terminal frame is
    /// `transport` with no status. `200` of another media type is `decode`, subject `reply`, `InvalidJson` at the
    /// empty path; any other status is read as `read` reads it. A stream stopped by the caller is `cancelled`.
    let readStreamWithMaxBytes
        (maxFrameBytes: int)
        (itemOf: JVal -> Result<'Item, DecodeError>)
        (stop: StreamStop)
        (deliver: 'Item -> unit)
        (response: HttpByteStream)
        : Async<Result<unit, CallError>> =
        async {
            let media =
                response.Headers
                |> Headers.tryFind "Content-Type"
                |> Option.map (fun value -> value.Split(';').[0].Trim().ToLowerInvariant())

            match response.StatusCode with
            | 200 when media = Some Stream.MediaType ->
                stop.Attach response.Abandon
                let mutable reader = Stream.reader
                let mutable outcome: Result<unit, CallError> option = None
                // The outcome a terminal frame states: the stream's once the body has ended with nothing after it.
                let mutable terminal: Result<unit, CallError> option = None

                while outcome.IsNone do
                    if stop.IsStopped then
                        outcome <- Some(Error CallError.Cancelled)
                    else
                        let! piece = async {
                            try
                                let! piece = response.Next()
                                return Ok piece
                            with ex ->
                                return Error ex.Message
                        }

                        match piece with
                        | _ when stop.IsStopped -> outcome <- Some(Error CallError.Cancelled)
                        | Error message -> outcome <- Some(Error(CallError.Transport(message, None)))
                        | Ok None ->
                            match Stream.finish reader with
                            | Ok() -> outcome <- Some(terminal |> Option.defaultValue (Ok()))
                            | Error refusal when refusal.Code = DecodeCode.MissingField ->
                                outcome <-
                                    Some(Error(CallError.Transport("the stream ended with no terminal frame", None)))
                            | Error refusal ->
                                outcome <- Some(Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])))
                        | Ok(Some bytes) ->
                            match Stream.feedWithMaxBytes maxFrameBytes itemOf bytes reader with
                            | Error refusal ->
                                response.Abandon()
                                outcome <- Some(Error(CallError.Decode(DecodeSubject.Reply, [ refusal ])))
                            | Ok(next, frames) ->
                                reader <- next

                                for frame in frames do
                                    if not stop.IsStopped then
                                        match frame with
                                        | Frame.Item item -> deliver item
                                        | Frame.End -> terminal <- Some(Ok())
                                        | Frame.Failed e -> terminal <- Some(Error e)

                return outcome |> Option.defaultValue (Error CallError.Cancelled)
            | 200 ->
                response.Abandon()

                return
                    Error(
                        CallError.Decode(
                            DecodeSubject.Reply,
                            [
                                DecodeError.make
                                    DecodeCode.InvalidJson
                                    "a stream, application/json-seq"
                                    "a reply of another media type"
                            ]
                        )
                    )
            | status ->
                let! body = drained response

                return
                    read (fun _ -> Error(CallError.Transport("a stream was answered with no stream", Some status))) {
                        StatusCode = status
                        Headers = response.Headers
                        Body = Fuaran.RPC.Utf8.decode body |> Option.defaultValue ""
                    }
        }

    /// The outcome of a reply read as a stream (section 12.5) under `Stream.DefaultMaxFrameBytes` (4 MB) per frame.
    let readStream
        (itemOf: JVal -> Result<'Item, DecodeError>)
        (stop: StreamStop)
        (deliver: 'Item -> unit)
        (response: HttpByteStream)
        : Async<Result<unit, CallError>> =
        readStreamWithMaxBytes Stream.DefaultMaxFrameBytes itemOf stop deliver response

    /// Send a call of a method of shape `stream` through the client's transport and hand each result to `deliver` as
    /// its frame arrives (section 12): `call.Read` reads one result. The outcome is success at the stream's `end`, the envelope
    /// at an `error` frame, and `cancelled` once `stop` has stopped it, which abandons the request. A request
    /// answered `versionUnsupported` before the stream began is sent once more, as `send` sends a call; a stream is
    /// otherwise not sent again, since calling it again begins it again.
    let stream
        (client: Client)
        (call: Call<'Item>)
        (stop: StreamStop)
        (deliver: 'Item -> unit)
        : Async<Result<unit, CallError>> =
        async {
            match call.Body with
            | Error unsent -> return Error unsent
            | Ok body ->
                let itemOf (j: JVal) =
                    Stream.items call.Method j
                    |> Result.bind (fun text -> call.Read(Some text) |> Result.mapError refusalOf)

                let under (version: int) = async {
                    if stop.IsStopped then
                        return Error CallError.Cancelled
                    else
                        try
                            let! response = opened client (streamRequest client call.Method version body)
                            return! readStreamWithMaxBytes client.MaxFrameBytes itemOf stop deliver response
                        with ex ->
                            return Error(CallError.Transport(ex.Message, None))
                }

                return! negotiated call.Method.Method.Serves under
        }

    /// Retype a job of a method whose result is held as its canonical text, with `read`, the call's reader.
    let private typedJob
        (readResult: string option -> Result<'Result, CallError>)
        (job: Job<string option>)
        : Result<Job<'Result>, CallError> =
        match job.State with
        | JobState.Queued ->
            Ok {
                Handle = job.Handle
                State = JobState.Queued
            }
        | JobState.Running progress ->
            Ok {
                Handle = job.Handle
                State = JobState.Running progress
            }
        | JobState.Failed e ->
            Ok {
                Handle = job.Handle
                State = JobState.Failed e
            }
        | JobState.Succeeded result ->
            readResult result
            |> Result.map (fun r -> {
                Handle = job.Handle
                State = JobState.Succeeded r
            })

    /// Watch a job by its handle through the client's transport (section 13.5), handing each state to `deliver` as it arrives: the
    /// job as it stands, each change, then its terminal state. `read` reads the job's result, as the call that
    /// started it reads one. The outcome is success at the watch's `end`; stopping it with `stop` abandons the watch
    /// and never the job, which runs on under its handle, so watching again takes it up where it is.
    let watch
        (client: Client)
        (d: MethodDescriptor)
        (readResult: string option -> Result<'Result, CallError>)
        (handle: string)
        (stop: StreamStop)
        (deliver: Job<'Result> -> unit)
        : Async<Result<unit, CallError>> =
        async {
            match watchRequest client handle with
            | Error reason ->
                return
                    Error(
                        CallError.Decode(
                            DecodeSubject.Arguments,
                            [ DecodeError.make DecodeCode.OutOfRange "a handle" reason ]
                        )
                    )
            | Ok request when stop.IsStopped -> return Error CallError.Cancelled
            | Ok request ->
                let itemOf (j: JVal) =
                    Job.ofJson d j
                    |> Result.bind (fun job -> typedJob readResult job |> Result.mapError refusalOf)

                try
                    let! response = opened client request
                    return! readStreamWithMaxBytes client.MaxFrameBytes itemOf stop deliver response
                with ex ->
                    return Error(CallError.Transport(ex.Message, None))
        }

    /// The outcome of a reply to the start of a job (section 13.1): a `202` read as the job document, a fault in it
    /// being `decode` with subject `reply`; a `200` or a `204` is `decode`, subject `reply`, `InvalidJson` at the
    /// empty path, since a job is answered 202; any other status is read as `read` reads it.
    let readJob (call: Call<'Result>) (response: HttpResponse) : Result<Job<'Result>, CallError> =
        match response.StatusCode with
        | Job.Accepted ->
            Job.read call.Method response.Body
            |> Result.mapError (fun refusal -> CallError.Decode(DecodeSubject.Reply, [ refusal ]))
            |> Result.bind (typedJob call.Read)
        | _ ->
            read
                (fun _ ->
                    Error(
                        CallError.Decode(
                            DecodeSubject.Reply,
                            [
                                DecodeError.make DecodeCode.InvalidJson "a job document, status 202" "another status"
                            ]
                        )
                    ))
                response

    /// Start a job: send a call of a method of shape `job` and answer the job as the server started it, with its
    /// handle (section 13.1). The call is sent as `send` sends one: its version negotiated, and sent again only when
    /// its outcome is unknown and its method is declared idempotent. `key`, when given, is sent in
    /// `Fuaran-Rpc-Idempotency-Key`, so that a server that keeps keys starts one job however many times it is sent. A
    /// key not of the form of section 11.4 is no key, so the call is refused unsent, `Decode` with subject `Arguments`.
    let startJob (client: Client) (key: string option) (call: Call<'Result>) : Async<Result<Job<'Result>, CallError>> = async {
        match call.Body, key with
        | Error unsent, _ -> return Error unsent
        | Ok _, Some k when not (Batch.isKey k) -> return keyRefused k
        | Ok body, _ ->
            let withKey = {
                client with
                    Headers =
                        client.Headers
                        @ (key |> Option.map (fun k -> Batch.KeyHeader, k) |> Option.toList)
            }

            let under (version: int) =
                attempt withKey call.Method.Method.Idempotent (readJob call) (request withKey call.Method version body)

            return! negotiated call.Method.Method.Serves under
    }
