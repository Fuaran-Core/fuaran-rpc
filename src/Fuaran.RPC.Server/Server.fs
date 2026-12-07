// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC

open System
open Fuaran.Core


/// A request as the host's HTTP adapter hands it to the server core. The adapter owns the framework: it strips the
/// base the methods are mounted at and any query component (section 5.1), and passes the rest as data.
type ServerRequest = {
    /// The HTTP method, as the request sent it.
    Method: string
    /// The path after the base, `<contract>/<method>` (section 5.1): no leading solidus, no query component.
    Route: string
    /// The request's header fields as HTTP gives them: names in any case, each value with the white space around it
    /// removed, one entry per field line.
    Headers: (string * string) list
    /// The body's bytes, exactly as they arrived.
    Body: byte[]
}

/// The reply the server core answers, for the host's adapter to write.
type ServerReply = {
    /// The HTTP status.
    Status: int
    /// The header fields to send.
    Headers: (string * string) list
    /// The body, as text to send as UTF-8; `None` for a reply with no body (a 204).
    Body: string option
}

/// The reply of a server that serves the binary profile (specification section 10.5), for the host's adapter to
/// write: the same reply, with a body that is bytes. The body of a call that ran in the binary encoding is its binary
/// document; every other body is the UTF-8 bytes of the text `ServerReply` would carry.
type BinaryServerReply = {
    /// The HTTP status.
    Status: int
    /// The header fields to send.
    Headers: (string * string) list
    /// The body's bytes; `None` for a reply with no body (a 204).
    Body: byte[] option
}

/// What a host decides a call on at check 8 of section 5.6: the method, the schema version the request is read under
/// and the arguments as the method's declared types read them.
type Admission = {
    /// The method called. Its declaration carries what the host judges: its authority, effect, destination, what it
    /// may record, its audit kind and its rate limit.
    Method: MethodDescriptor
    /// The schema version the request states and the method serves (section 7.3).
    Version: int
    /// The arguments, by name, at their declared types.
    Arguments: Arguments
}

/// The seam the host fills: everything the server core does not decide. The principal, who the caller is, is the
/// host's to establish from the request before it is served (a credential, a cookie, a client certificate: section
/// 5.2), and is passed to every admission.
type ServerHost<'Principal, 'Context> = {
    /// The largest body the host reads, in bytes (section 5.6, check 6). `None` sets no limit of the host's.
    MaxBodyBytes: int option
    /// Admit a call the server core has read (section 5.6, check 8), before the method runs: enforce the authority
    /// the method declares, the host's policy, any approval the call needs and the method's rate limit. Answer the
    /// context the method runs under, or the error that ends the call: `Rejected` with category `Auth` for authority
    /// the principal does not hold, `Refused` with reason `Policy` or `Approval`, `Rejected` with category `RateLimit`.
    Admit: 'Principal -> Admission -> Async<Result<'Context, CallError>>
}

/// Why a table does not register a dispatch entry (section 5.6, check 1, and section 8.2).
[<RequireQualifiedAccess>]
type RegistrationFault =
    /// The method declares no authority, so no host could say who may call it (section 3.6).
    | NoAuthority of methodName: string
    /// The method's shape is not `call`, which is the one shape the core profile serves (section 8.2).
    | NotACall of methodName: string
    /// A second entry for a route the table already holds.
    | Duplicate of methodName: string

/// The methods a server serves, by route: built by `Server.register`, which refuses what it may not hold.
type ServerTable<'Context> = private {
    Entries: Map<string, DispatchEntry<'Context>>
}

/// The server core.
[<RequireQualifiedAccess>]
module Server =

    /// The media type of every document of this binding (section 5.2).
    [<Literal>]
    let MediaType = "application/json"

    let private sameName (a: string) (b: string) =
        String.Equals(a, b, StringComparison.OrdinalIgnoreCase)

    let private fields (name: string) (headers: (string * string) list) : string list =
        headers |> List.filter (fun (n, _) -> sameName n name) |> List.map snd

    /// A table of dispatch entries: every entry, or every fault. An entry whose method declares no authority, whose
    /// shape is not `call`, or whose route the table already holds is refused by name; nothing is registered unless
    /// everything is.
    let register (entries: DispatchEntry<'Context> list) : Result<ServerTable<'Context>, RegistrationFault list> =
        let faults, table =
            (([], Map.empty), entries)
            ||> List.fold (fun (faults, table) entry ->
                let name = MethodDescriptor.name entry.Method
                let route = MethodDescriptor.route entry.Method

                if List.isEmpty entry.Method.Method.Authority then
                    RegistrationFault.NoAuthority name :: faults, table
                elif entry.Method.Method.Shape <> Fuaran.Core.Idl.MethodShape.Call then
                    RegistrationFault.NotACall name :: faults, table
                elif Map.containsKey route table then
                    RegistrationFault.Duplicate name :: faults, table
                else
                    faults, Map.add route entry table)

        if List.isEmpty faults then
            Ok { Entries = table }
        else
            Error(List.rev faults)

    /// The entry a table holds at a route, compared exactly and case-sensitively (section 5.1), or `None`.
    let tryEntry (table: ServerTable<'Context>) (route: string) : DispatchEntry<'Context> option =
        Map.tryFind route table.Entries

    /// The schema version a request states (section 7.2): its `Fuaran-Rpc-Schema` field, when it carries exactly one.
    let statedVersion (headers: (string * string) list) : int option =
        match fields Negotiation.Header headers with
        | [ value ] -> Negotiation.version value
        | _ -> None

    /// The reply that carries an envelope (section 5.5), with the status section 6.8 gives it, `Content-Type`,
    /// `Cache-Control: no-store` (section 5.4) and, on a rate-limited rejection, `Retry-After`. An envelope with no
    /// canonical text (a message holding an unpaired surrogate) is sent as a `system` rejection with no message; a
    /// `decode` of a reply, which only a caller constructs, has no status of its own and is sent with 500.
    let errorReply (e: CallError) : ServerReply =
        let e, body =
            match Envelope.write e with
            | Ok body -> e, body
            | Error _ ->
                let fallback = CallError.Rejected(Category.System, "")

                match Envelope.write fallback with
                | Ok body -> fallback, body
                | Error reason -> failwith $"the system rejection has no canonical text: {reason}"

        let retryAfter =
            match e with
            | CallError.Rejected(Category.RateLimit seconds, _) -> [ "Retry-After", string seconds ]
            | _ -> []

        {
            Status = CallError.defaultStatus e |> Option.defaultValue 500
            Headers = [ "Content-Type", MediaType; "Cache-Control", "no-store" ] @ retryAfter
            Body = Some body
        }

    /// A request that is not of this binding (section 5.6, checks 2 to 4): `rejected`, category `user`, at its own
    /// status, with any field that status names.
    let private notOfThisBinding (status: int) (extra: (string * string) list) (message: string) : ServerReply =
        let reply = errorReply (CallError.Rejected(Category.User, message))

        {
            reply with
                Status = status
                Headers = reply.Headers @ extra
        }

    /// The reply to a call that ran (section 5.4), or the envelope of a run that ended in an error. An answer that
    /// does not match what the method declares (a body for a method that answers nothing, none for one that answers a
    /// value) is the host's fault, and so is a `decode` of a reply, which a server never sends (section 6.3): each is
    /// answered `rejected`, category `system`.
    let private ran (d: MethodDescriptor) (answer: Result<string option, CallError>) : ServerReply =
        let noStore = "Cache-Control", "no-store"

        match answer, d.Method.Result with
        | Ok(Some body), Some _ -> {
            Status = 200
            Headers = [ "Content-Type", MediaType; noStore ]
            Body = Some body
          }
        | Ok None, None -> {
            Status = 204
            Headers = [ noStore ]
            Body = None
          }
        | Ok _, _ ->
            errorReply (
                CallError.Rejected(
                    Category.System,
                    $"the answer of {MethodDescriptor.name d} does not match what the method declares it answers"
                )
            )
        | Error(CallError.Decode(DecodeSubject.Reply, _)), _ ->
            errorReply (CallError.Rejected(Category.System, "a reply the host relied on could not be read"))
        | Error e, _ -> errorReply e

    /// What the host's own code raised is the host's fault, and its text stays on the server.
    let private failed: ServerReply =
        errorReply (CallError.Rejected(Category.System, "the host failed"))

    /// A reply as a server of the binary profile sends it (section 10.5). `ranIn` is the method of a call that ran in
    /// the binary encoding: its result is sent as its binary document under `Content-Type: application/cbor`. Every
    /// other reply is the one already written, as bytes: a 204 has no body, and a call that failed is answered in
    /// JSON whatever the request's encoding. A result whose text has no binary document is the host's fault.
    let private inBinary (ranIn: MethodDescriptor option) (reply: ServerReply) : BinaryServerReply =
        let asText (r: ServerReply) : BinaryServerReply = {
            Status = r.Status
            Headers = r.Headers
            Body = r.Body |> Option.map Text.Encoding.UTF8.GetBytes
        }

        match ranIn, reply.Status, reply.Body with
        | Some d, 200, Some text ->
            match Reply.binaryOfText d text with
            | Ok bytes -> {
                Status = 200
                Headers = [
                    "Content-Type", Encoding.mediaType Encoding.Binary
                    "Cache-Control", "no-store"
                ]
                Body = Some bytes
              }
            | Error _ ->
                asText (
                    errorReply (
                        CallError.Rejected(
                            Category.System,
                            $"the result of {MethodDescriptor.name d} could not be written in the binary encoding"
                        )
                    )
                )
        | _ -> asText reply

    /// One request served in the encoding it chooses, by a server that serves the binary profile or does not. The
    /// reply is the text reply of the core profile, and, for a call that ran in the binary encoding, its method, so that
    /// the result can be sent as its binary document.
    let private answer
        (servesBinary: bool)
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (request: ServerRequest)
        : Async<ServerReply * MethodDescriptor option> =
        async {
            match tryEntry table request.Route with
            | None ->
                return
                    errorReply (
                        CallError.Refused(RefusalReason.UnknownMethod, $"no method is registered at {request.Route}")
                    ),
                    None
            | Some entry ->
                let d = entry.Method

                let refusedAt (subject: DecodeError) : ServerReply * MethodDescriptor option =
                    errorReply (CallError.Decode(DecodeSubject.Arguments, [ subject ])), None

                if request.Method <> "POST" then
                    return notOfThisBinding 405 [ "Allow", "POST" ] "a call is sent with POST", None
                else
                    match
                        Negotiation.encoding
                            servesBinary
                            (fields "Content-Type" request.Headers)
                            (fields "Accept" request.Headers)
                    with
                    | Error 406 ->
                        let excluded =
                            if servesBinary then
                                "a reply is in the encoding of its request, which Accept excludes"
                            else
                                "a reply of this binding is application/json"

                        return notOfThisBinding 406 [] excluded, None
                    | Error status ->
                        let served =
                            if servesBinary then
                                "application/json or application/cbor"
                            else
                                "application/json"

                        return notOfThisBinding status [] $"a call's body is {served}", None
                    | Ok encoding ->
                        match Negotiation.serve d.Method.Serves (statedVersion request.Headers) with
                        | Error unsupported -> return errorReply unsupported, None
                        | Ok version ->
                            match host.MaxBodyBytes with
                            | Some limit when request.Body.Length > limit ->
                                return
                                    refusedAt (
                                        DecodeError.make
                                            DecodeCode.LimitExceeded
                                            $"a body of at most {limit} bytes"
                                            $"a body of {request.Body.Length} bytes"
                                    )
                            | _ ->
                                // The arguments document's text: the body's, or the text a binary body is the image of.
                                let text =
                                    match encoding with
                                    | Encoding.Binary -> Request.textOfBinary d request.Body
                                    | Encoding.Json ->
                                        match Utf8.decode request.Body with
                                        | Some text -> Ok text
                                        | None ->
                                            Error(
                                                DecodeError.make
                                                    DecodeCode.InvalidJson
                                                    "UTF-8 text"
                                                    "the bytes are not UTF-8"
                                            )

                                match text with
                                | Error refusal -> return refusedAt refusal
                                | Ok text ->
                                    match entry.Read text with
                                    | Error refused -> return errorReply refused, None
                                    | Ok call ->
                                        try
                                            let! admitted =
                                                host.Admit principal {
                                                    Method = d
                                                    Version = version
                                                    Arguments = call.Arguments
                                                }

                                            match admitted with
                                            | Error refused -> return errorReply refused, None
                                            | Ok context ->
                                                let! answer = call.Run context

                                                return
                                                    ran d answer, (if encoding = Encoding.Binary then Some d else None)
                                        with _ ->
                                            return failed, None
        }

    /// Serve one request (section 5.6). The checks run in the specification's order and the first that fails is the
    /// answer: (1) the route names a method the table holds, else `refused`, reason `unknownMethod`, never a
    /// fallthrough; (2) the HTTP method is `POST`, else 405 with `Allow: POST`; (3) the `Content-Type`, else 415;
    /// (4) the `Accept`, else 406; (5) the schema version, by `Negotiation.serve`; (6) the body's size, else
    /// `LimitExceeded` at the empty path, 413; (7) the body as UTF-8 and then as the method's arguments document, by
    /// the entry; (8) the host's admission, then the method. Whatever the host's own code raises is answered
    /// `rejected`, category `system`, without its text.
    ///
    /// This server does not serve the binary profile: a request in the binary encoding is answered at check 3, as
    /// section 5.6 says, and was not run.
    let serve
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (request: ServerRequest)
        : Async<ServerReply> =
        async {
            let! reply, _ = answer false host table principal request
            return reply
        }

    /// Serve one request as a server of the binary profile (section 10.5): every request `serve` serves, with the
    /// same answer, and a request whose `Content-Type` is `application/cbor` as well. Such a request's body is read
    /// as the binary document of the arguments, with the refusals the text it is the image of would have, and a call
    /// that ran is answered in the binary encoding; a call that failed is answered in JSON, as every failure is.
    let serveBinary
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (request: ServerRequest)
        : Async<BinaryServerReply> =
        async {
            let! reply, binary = answer true host table principal request

            return inBinary binary reply
        }
