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
    /// The egress the caller supplies.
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
}

/// One request of the binary profile, as the caller's egress sends it: a `POST` to `Url` whose body is bytes
/// (specification section 10.5).
type BinaryHttpRequest = {
    Url: string
    Headers: (string * string) list
    Body: byte[]
}

/// The response to a request of the binary profile: every header the host received, and the body's bytes as they
/// arrived.
type BinaryHttpResponse = {
    StatusCode: int
    Headers: (string * string) list
    Body: byte[]
}

/// The egress a caller of the binary profile supplies beside its transport, whose bodies are text: one request whose
/// body is bytes, sent, and its response. A failure to get a response is raised as an exception, as a transport's is.
type BinaryEgress = BinaryHttpRequest -> Async<BinaryHttpResponse>

/// Sending a call and reading its reply (specification sections 5.2, 5.7, 7.4 and 10.5).
[<RequireQualifiedAccess>]
module Client =

    /// A client over a transport, for methods mounted at `baseUrl`: no header fields of the caller's, the system's
    /// clock, timer and random source with no cancellation, the transport's default retry policy and no deadline.
    let create (baseUrl: string) (transport: IHttpTransport) : Client = {
        Base = baseUrl
        Transport = transport
        Headers = []
        Retry = RetryHost.system CancellationToken.None
        Policy = RetryPolicy.defaults
        Deadline = RetryDecision.longest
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

    /// Whether an outcome leaves the caller not knowing if the call ran (section 5.7): `transport`, or `cancelled` by
    /// the server. Every other outcome says the call ran, or that it did not.
    let private unknown (outcome: Result<'Result, CallError>) : bool =
        match outcome with
        | Error(CallError.Transport _)
        | Error CallError.Cancelled -> true
        | _ -> false

    /// Send one request under the retry loop and read what came back. `exchange` sends it once and answers the
    /// response, with its body as text, and the outcome read from it. An attempt is retried only when its outcome is
    /// unknown and the transport finds the failure retry-worthy (no response, a 429 or a 5xx), and only for a method
    /// declared idempotent: any other method is sent once (section 5.7). When the loop stops short: the caller's
    /// cancellation is `cancelled`; a reply that arrived is read as any reply is; no reply is `transport` with no
    /// status.
    let private attempt
        (client: Client)
        (call: Call<'Result>)
        (exchange: unit -> Async<HttpResponse * Result<'Result, CallError>>)
        : Async<Result<'Result, CallError>> =
        async {
            let policy =
                if call.Method.Method.Idempotent then
                    client.Policy
                else
                    RetryPolicy.noRetry

            let! sent =
                RetryLoop.run client.Retry policy client.Deadline (fun _ -> async {
                    let! response, outcome = exchange ()

                    if unknown outcome && not (HttpResponse.isSuccess response) then
                        return Error(TransportError.classify response)
                    else
                        return Ok outcome
                })

            return
                match sent with
                | Ok outcome -> outcome
                | Error failure ->
                    match failure.Reason, failure.LastError with
                    | StopReason.Cancelled, _
                    | _, None -> Error CallError.Cancelled
                    | _, Some(TransportError.Transient(response, _))
                    | _, Some(TransportError.Permanent response) -> read call.Read response
                    | _, Some(TransportError.Network message) -> Error(CallError.Transport(message, None))
                    | _, Some(TransportError.Refused reason) -> Error(CallError.Transport(reason, None))
        }

    /// One attempt sequence under the highest schema version the caller speaks for the method, and after
    /// `versionUnsupported` one more under `resendVersion`, the first request not having run; the answer to that
    /// second request is the outcome, whatever it is (section 7.4). `under` sends the call under a version.
    let private negotiated
        (call: Call<'Result>)
        (under: int -> Async<Result<'Result, CallError>>)
        : Async<Result<'Result, CallError>> =
        async {
            let spoken = call.Method.Method.Serves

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
                attempt client call (fun () -> async {
                    let! response = client.Transport.Send(request client call.Method version body)
                    return response, read call.Read response
                })

            return! negotiated call under
    }

    /// The request of one call in the binary encoding (section 10.5): the request of section 5.2 with
    /// `Content-Type: application/cbor`, `Accept: application/cbor`, and the binary document of the arguments as the
    /// body.
    let binaryRequest (client: Client) (d: MethodDescriptor) (version: int) (body: byte[]) : BinaryHttpRequest =
        let media = Encoding.mediaType Encoding.Binary

        {
            Url = client.Base + "/" + MethodDescriptor.route d
            Headers =
                client.Headers
                @ [ "Content-Type", media; Negotiation.Header, string version; "Accept", media ]
            Body = body
        }

    /// A response of the binary profile with its body as text: the body of an error reply is an envelope in JSON
    /// (section 10.5), and bytes that are not UTF-8 are no envelope.
    let private asText (response: BinaryHttpResponse) : HttpResponse = {
        StatusCode = response.StatusCode
        Headers = response.Headers
        Body = Utf8.decode response.Body |> Option.defaultValue ""
    }

    /// The outcome of a reply to a request sent in the binary encoding (section 10.5). A 200 whose `Content-Type` is
    /// `application/cbor` is read as the binary document of the result, and a fault in it is `decode` with subject
    /// `reply`; a 200 of any other media type is `decode` with subject `reply` and `InvalidJson` at the empty path,
    /// because its body is not a document of the encoding the caller asked for. For a method that answers nothing the
    /// call succeeded and no body is read. Every other status is read as `read` reads it: an error envelope in JSON.
    let readBinary (call: Call<'Result>) (response: BinaryHttpResponse) : Result<'Result, CallError> =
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
            refused (
                DecodeError.make DecodeCode.InvalidJson "a reply in the binary encoding" "a reply of another media type"
            )
        | _ -> read call.Read (asText response)

    /// Send a call in the binary encoding and answer its outcome (section 10.5). The arguments document the call
    /// holds as canonical text is sent as its binary document, through `egress`, and a reply to a call that ran is
    /// read from its binary document; versions are negotiated and an idempotent method retried as `send` does. A
    /// failure is read from its envelope in JSON, as always.
    ///
    /// When the server answers `rejected`, category `user`, with status 415, it does not serve the profile and did
    /// not run the call: the call is then sent once more by `send`, in JSON, whatever the method declares, and that
    /// is the outcome.
    let sendBinary (egress: BinaryEgress) (client: Client) (call: Call<'Result>) : Async<Result<'Result, CallError>> = async {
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

            let under (version: int) =
                attempt client call (fun () -> async {
                    let! response = egress (binaryRequest client call.Method version body)
                    status.Value <- response.StatusCode
                    return asText response, readBinary call response
                })

            let! outcome = negotiated call under

            match outcome with
            | Error(CallError.Rejected(Category.User, _)) when status.Value = 415 -> return! send client call
            | _ -> return outcome
    }
