// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.AspNetCore

open System
open System.Buffers
open System.Collections.Concurrent
open System.IO
open System.Runtime.CompilerServices
open System.Security.Claims
open System.Text
open System.Threading
open System.Threading.Tasks
open Fuaran.Core
open Fuaran.RPC
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.Routing
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Primitives

/// Result of identifying the caller for an incoming ASP.NET Core request before route lookup (specification
/// sections 5.6 and 6.8).
[<RequireQualifiedAccess>]
type IdentifyResult<'Principal> =
    /// The caller was established as `principal`; proceed to route lookup and server dispatch.
    | Principal of principal: 'Principal
    /// The caller is unauthenticated; answer HTTP `401` with a canonical `Auth` rejection envelope and an optional
    /// `WWW-Authenticate` challenge header value.
    | Unauthenticated of message: string * challenge: string option
    /// Refuse the request before route lookup with a canonical `CallError` reply (for example `403` `Auth` or
    /// `429` `RateLimit`).
    | Refuse of error: CallError

/// Thin ASP.NET Core HTTP adapter for `Fuaran.RPC.Server`.
///
/// Maps an `HttpContext` to `ServerRequest` and writes `ServerReply`, `BinaryServerReply`, and `StreamingReply` back
/// across the core JSON, binary CBOR, batching, streaming, and jobs profiles, while leaving principal resolution,
/// authority, policy, audit, rate limits, replay stores, and job storage to the host.
[<RequireQualifiedAccess>]
module RpcAdapter =

    let private loggerCategory = "Fuaran.RPC.AspNetCore.RpcAdapter"

    let private hostFailedError = CallError.Rejected(Category.System, "the host failed")

    let private hostFailedReply: ServerReply = Server.errorReply hostFailedError

    let private replyDecodeFallbackError =
        CallError.Rejected(Category.System, "a reply the host relied on could not be read")

    let private bodyLimitExceededReply (expected: string) (actual: string) : ServerReply =
        Server.errorReply (
            CallError.Decode(DecodeSubject.Arguments, [ DecodeError.make DecodeCode.LimitExceeded expected actual ])
        )

    let private unauthenticatedReply (message: string) (challenge: string option) : ServerReply =
        let err = CallError.Rejected(Category.Auth, message)

        let baseReply =
            match Envelope.tryToJson err with
            | Ok _ -> Server.errorReply err
            | Error _ -> Server.errorReply (CallError.Rejected(Category.Auth, ""))

        let challengeHeader =
            match challenge with
            | Some value when not (String.IsNullOrWhiteSpace value) -> [ "WWW-Authenticate", value ]
            | _ -> []

        {
            baseReply with
                Status = StatusCodes.Status401Unauthorized
                Headers = baseReply.Headers @ challengeHeader
        }

    let private refusalReply (err: CallError) : ServerReply =
        match err with
        | CallError.Decode(DecodeSubject.Reply, _) -> Server.errorReply replyDecodeFallbackError
        | _ -> Server.errorReply err

    let private tryLoggerFromProvider (services: obj | null) : ILogger option =
        match services with
        | :? IServiceProvider as sp ->
            match sp.GetService(typeof<ILoggerFactory>) with
            | :? ILoggerFactory as factory -> Some(factory.CreateLogger loggerCategory)
            | _ -> None
        | _ -> None

    let private tryLogger (context: HttpContext) : ILogger option =
        tryLoggerFromProvider (box context.RequestServices)

    let private logError (logger: ILogger option) (context: HttpContext) (ex: exn) (message: string) (route: string) =
        let target =
            match logger with
            | Some _ -> logger
            | None -> tryLogger context

        match target with
        | None -> ()
        | Some log ->
            try
                log.LogError(ex, message, route)
            with _ ->
                ()

    let private applicationStoppingOf (context: HttpContext) : CancellationToken =
        match box context.RequestServices with
        | :? IServiceProvider as services ->
            match services.GetService(typeof<IHostApplicationLifetime>) with
            | :? IHostApplicationLifetime as lifetime -> lifetime.ApplicationStopping
            | _ -> CancellationToken.None
        | _ -> CancellationToken.None

    let private normalizePrefix (prefix: string) : string =
        let trimmed = prefix.Trim().TrimEnd '/'

        if trimmed = "" then ""
        elif trimmed.StartsWith '/' then trimmed
        else "/" + trimmed

    let private stripQueryAndFragment (target: string) : string =
        let q = target.IndexOf '?'
        let h = target.IndexOf '#'

        let cut =
            match q, h with
            | -1, -1 -> -1
            | -1, h -> h
            | q, -1 -> q
            | q, h -> min q h

        if cut = -1 then target else target.Substring(0, cut)

    let private rawRequestPathFromTarget (rawTarget: string) : string =
        let withoutQuery = stripQueryAndFragment rawTarget

        if
            withoutQuery.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || withoutQuery.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        then
            let afterScheme = withoutQuery.IndexOf("://", StringComparison.Ordinal) + 3

            match withoutQuery.IndexOf('/', afterScheme) with
            | -1 -> "/"
            | slash -> withoutQuery.Substring slash
        else
            withoutQuery

    let private tryStripSegmentPrefix (prefix: string) (path: string) : string option =
        if prefix = "" then
            if path = "" || path = "/" then
                Some ""
            elif path.StartsWith("/", StringComparison.Ordinal) then
                Some(path.Substring 1)
            else
                None
        elif String.Equals(path, prefix, StringComparison.OrdinalIgnoreCase) then
            Some ""
        elif
            path.Length > prefix.Length
            && path.[prefix.Length] = '/'
            && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        then
            Some(path.Substring(prefix.Length + 1))
        else
            None

    let private unescapeSafe (value: string) : string =
        try
            Uri.UnescapeDataString value
        with _ ->
            value

    let private pathBaseSuffixes (pathBase: string) : string list =
        if pathBase = "" then
            [ "" ]
        else
            let rec collect (idx: int) (acc: string list) =
                if idx >= pathBase.Length then
                    List.rev ("" :: acc)
                else
                    let nextSlash = pathBase.IndexOf('/', idx + 1)

                    if nextSlash = -1 then
                        List.rev ("" :: pathBase.Substring idx :: acc)
                    else
                        collect nextSlash (pathBase.Substring idx :: acc)

            if pathBase.StartsWith '/' then
                collect 0 []
            else
                [ "/" + pathBase; "" ]

    let private rawPathBelowPathBase (context: HttpContext) : string =
        let rawTarget =
            match context.Features.Get<IHttpRequestFeature>() with
            | null -> ""
            | feature ->
                match box feature.RawTarget with
                | :? string as t -> t
                | _ -> ""

        let reqPath =
            match context.Request.Path.Value with
            | null -> ""
            | p -> p

        if rawTarget = "" then
            reqPath
        else
            let rawPath = rawRequestPathFromTarget rawTarget

            let pathBase =
                match context.Request.PathBase.Value with
                | null -> ""
                | pb -> pb.TrimEnd '/'

            if pathBase = "" then
                rawPath
            else
                let suffixes = pathBaseSuffixes pathBase

                let stripLongestSuffix () =
                    suffixes
                    |> List.tryPick (fun suffix ->
                        if suffix = "" then
                            Some rawPath
                        else
                            tryStripSegmentPrefix suffix rawPath
                            |> Option.map (fun rest -> if rest = "" then "/" else "/" + rest))
                    |> Option.defaultValue rawPath

                if reqPath <> "" then
                    let decodedReqPath = unescapeSafe reqPath

                    let matched =
                        suffixes
                        |> List.tryPick (fun suffix ->
                            if suffix = "" then
                                if
                                    String.Equals(
                                        unescapeSafe rawPath,
                                        decodedReqPath,
                                        StringComparison.OrdinalIgnoreCase
                                    )
                                then
                                    Some rawPath
                                else
                                    None
                            else
                                match tryStripSegmentPrefix suffix rawPath with
                                | None -> None
                                | Some rest ->
                                    let candidate = if rest = "" then "/" else "/" + rest

                                    if
                                        String.Equals(
                                            unescapeSafe candidate,
                                            decodedReqPath,
                                            StringComparison.OrdinalIgnoreCase
                                        )
                                    then
                                        Some candidate
                                    else
                                        None)

                    match matched with
                    | Some candidate -> candidate
                    | None -> stripLongestSuffix ()
                else
                    stripLongestSuffix ()

    /// Extract the raw route below `prefix` from `context` (specification section 5.1): strips any `?` query or `#`
    /// fragment before inspecting path segments, accounts for `context.Request.PathBase` (both `UsePathBase` and
    /// reverse-proxy `X-Forwarded-Prefix`), and preserves exact case, percent-encoding, and any trailing solidus.
    /// Answers `None` when the request path does not lie under `prefix`.
    let tryRoute (prefix: string) (context: HttpContext) : string option =
        let normalizedPrefix = normalizePrefix prefix
        let rawPath = rawPathBelowPathBase context
        tryStripSegmentPrefix normalizedPrefix rawPath

    /// Read the request's header fields as `(name, value)` pairs, one per field line, trimming only leading and
    /// trailing HTTP optional white space (`' '` and `'\t'`, RFC 9110 section 5.5 and specification section 5.6).
    let readHeaders (request: HttpRequest) : (string * string) list = [
        for KeyValue(name, values) in request.Headers do
            let count = values.Count

            for i = 0 to count - 1 do
                let trimmed =
                    match values.[i] with
                    | null -> ""
                    | raw -> raw.Trim(' ', '\t')

                yield name, trimmed
    ]

    let private tryNonEmptyClaim (identity: ClaimsIdentity) (claimType: string) : string option =
        match identity.FindFirst claimType with
        | null -> None
        | claim when String.IsNullOrWhiteSpace claim.Value -> None
        | claim -> Some claim.Value

    let private tryNonEmptyString (value: string | null) : string option =
        match value with
        | null -> None
        | s when String.IsNullOrWhiteSpace s -> None
        | s -> Some s

    /// Extract a stable `(AuthenticationType, subject)` owner key from an authenticated `ClaimsPrincipal`, checking
    /// `ClaimTypes.NameIdentifier`, `"sub"`, `ClaimTypes.Name`, and `ClaimsIdentity.Name` in order. Answers `None`
    /// for `null`, unauthenticated, or claim-less principals so anonymous callers never match as the same owner.
    let claimsOwnerKey (principal: ClaimsPrincipal) : (string * string) option =
        if isNull (box principal) then
            None
        else
            let tryAuthenticated (ci: ClaimsIdentity) : (ClaimsIdentity * string) option =
                if ci.IsAuthenticated then
                    tryNonEmptyString ci.AuthenticationType
                    |> Option.map (fun authType -> ci, authType)
                else
                    None

            let primary =
                match principal.Identity with
                | :? ClaimsIdentity as ci ->
                    tryAuthenticated ci
                    |> Option.orElseWith (fun () ->
                        principal.Identities
                        |> Seq.tryPick (fun id -> if isNull (box id) then None else tryAuthenticated id))
                | _ ->
                    principal.Identities
                    |> Seq.tryPick (fun id -> if isNull (box id) then None else tryAuthenticated id)

            match primary with
            | None -> None
            | Some(ci, authType) ->
                let subject =
                    tryNonEmptyClaim ci ClaimTypes.NameIdentifier
                    |> Option.orElseWith (fun () -> tryNonEmptyClaim ci "sub")
                    |> Option.orElseWith (fun () -> tryNonEmptyClaim ci ClaimTypes.Name)
                    |> Option.orElseWith (fun () -> tryNonEmptyString ci.Name)

                subject |> Option.map (fun sub -> authType, sub)

    /// Compare two `ClaimsPrincipal` values for `$watch` job ownership by authenticated `(AuthenticationType, subject)`
    /// identity. Unauthenticated or anonymous principals never match — even when compared with themselves.
    let sameClaimsOwner (owner: ClaimsPrincipal) (caller: ClaimsPrincipal) : bool =
        match claimsOwnerKey owner, claimsOwnerKey caller with
        | Some(ownerAuth, ownerSub), Some(callerAuth, callerSub) ->
            String.Equals(ownerAuth, callerAuth, StringComparison.Ordinal)
            && String.Equals(ownerSub, callerSub, StringComparison.Ordinal)
        | _ -> false

    let private normalizeBodyLimit (limit: BodyLimit) : BodyLimit =
        match limit with
        | BodyLimit.Bytes n when n < 0 -> BodyLimit.Bytes 0
        | other -> other

    let private isClaimsReferenceEquality (sameOwner: ClaimsPrincipal -> ClaimsPrincipal -> bool) : bool =
        try
            let p1 =
                ClaimsPrincipal(ClaimsIdentity([ Claim(ClaimTypes.NameIdentifier, "probe") ], "Probe"))

            let p2 =
                ClaimsPrincipal(ClaimsIdentity([ Claim(ClaimTypes.NameIdentifier, "probe") ], "Probe"))

            let unauth = ClaimsPrincipal()
            sameOwner p1 p1 && not (sameOwner p1 p2) && sameOwner unauth unauth
        with _ ->
            false

    let private normalizeHost<'Principal, 'Context>
        (host: ServerHost<'Principal, 'Context>)
        : ServerHost<'Principal, 'Context> =
        let normalizedLimit = normalizeBodyLimit host.MaxBodyBytes

        let hostWithLimit =
            if normalizedLimit = host.MaxBodyBytes then
                host
            else
                {
                    host with
                        MaxBodyBytes = normalizedLimit
                }

        if typeof<'Principal> = typeof<ClaimsPrincipal> then
            let typedSameOwner (a: ClaimsPrincipal) (b: ClaimsPrincipal) =
                hostWithLimit.SameOwner (unbox<'Principal> a) (unbox<'Principal> b)

            if isClaimsReferenceEquality typedSameOwner then
                {
                    hostWithLimit with
                        SameOwner =
                            fun owner caller ->
                                match box owner, box caller with
                                | (:? ClaimsPrincipal as o), (:? ClaimsPrincipal as c) -> sameClaimsOwner o c
                                | _ -> false
                }
            else
                hostWithLimit
        else
            hostWithLimit

    let private readBodyBytes
        (maxBodyBytes: BodyLimit)
        (contentLength: Nullable<int64>)
        (body: Stream)
        (ct: CancellationToken)
        : Task<byte[] * bool> =
        task {
            match normalizeBodyLimit maxBodyBytes with
            | BodyLimit.Bytes limit ->
                let effectiveLimit = int64 limit
                let cap = effectiveLimit + 1L

                let initialCapacity =
                    if contentLength.HasValue && contentLength.Value >= 0L then
                        int (min (min cap 4096L) contentLength.Value)
                    else
                        int (min cap 256L)

                let bufferSize = int (max 1L (min cap 8192L))
                let rented = ArrayPool<byte>.Shared.Rent bufferSize

                try
                    use ms = new MemoryStream(initialCapacity)
                    let mutable reading = true
                    let mutable reachedEof = false

                    while reading && ms.Length < cap do
                        let remaining = cap - ms.Length
                        let toRead = int (min (int64 bufferSize) remaining)
                        let! n = body.ReadAsync(Memory<byte>(rented, 0, toRead), ct)

                        if n <= 0 then
                            reading <- false
                            reachedEof <- true
                        else
                            ms.Write(rented, 0, n)

                    return ms.ToArray(), not reachedEof
                finally
                    ArrayPool<byte>.Shared.Return rented
            | BodyLimit.Unbounded ->
                use ms = new MemoryStream()
                do! body.CopyToAsync(ms, ct)
                return ms.ToArray(), false
        }

    let private configureTransportBodyLimit (maxBodyBytes: BodyLimit) (context: HttpContext) : unit =
        // Preserve Kestrel's transport-level body ceiling under BodyLimit.Unbounded so the host's default OOM guard
        // remains intact. Under BodyLimit.Bytes, clear Kestrel's transport-level throw when writable so
        // Fuaran.RPC.Server checks 1 to 6 run in specification section 5.6 order and answer 413 with the canonical
        // LimitExceeded JSON envelope while readBodyBytes bounds buffered bytes to at most int64(max 0 limit) + 1L.
        match maxBodyBytes with
        | BodyLimit.Unbounded -> ()
        | BodyLimit.Bytes _ ->
            match context.Features.Get<IHttpMaxRequestBodySizeFeature>() with
            | null -> ()
            | feature when feature.IsReadOnly -> ()
            | feature -> feature.MaxRequestBodySize <- Nullable()

    let private readRequestWithStatusTask
        (maxBodyBytes: BodyLimit)
        (route: string)
        (headers: (string * string) list)
        (context: HttpContext)
        (ct: CancellationToken)
        : Task<ServerRequest * bool> =
        task {
            configureTransportBodyLimit maxBodyBytes context
            let! body, mayHaveUnread = readBodyBytes maxBodyBytes context.Request.ContentLength context.Request.Body ct

            return
                {
                    Method = context.Request.Method
                    Route = route
                    Headers = headers
                    Body = body
                },
                mayHaveUnread
        }

    /// Build a `ServerRequest` from `context` at `route`, bounding the buffered request body to `maxBodyBytes`
    /// (`int64 (max 0 limit) + 1L` bytes when `BodyLimit.Bytes limit`, or preserving Kestrel's configured
    /// `IHttpMaxRequestBodySizeFeature.MaxRequestBodySize` when `BodyLimit.Unbounded`).
    let readRequest (maxBodyBytes: BodyLimit) (route: string) (context: HttpContext) : Async<ServerRequest> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        let headers = readHeaders context.Request

        let! request, _ =
            readRequestWithStatusTask maxBodyBytes route headers context linked.Token
            |> Async.AwaitTask

        return request
    }

    [<RequireQualifiedAccess>]
    type private BodyPreparation =
        | SkipBody of request: ServerRequest
        | FastFailTooLarge of limit: int64 * actual: int64
        | ReadBody of headers: (string * string) list

    let private headerValues (name: string) (headers: (string * string) list) : string list =
        headers
        |> List.filter (fun (n, _) -> String.Equals(n, name, StringComparison.OrdinalIgnoreCase))
        |> List.map snd

    let private precheckBeforeBody
        (servesBinary: bool)
        (servesProfiles: bool)
        (maxBodyBytes: BodyLimit)
        (table: ServerTable<'Context>)
        (route: string)
        (context: HttpContext)
        : BodyPreparation =
        let headers = readHeaders context.Request

        let skip () =
            BodyPreparation.SkipBody {
                Method = context.Request.Method
                Route = route
                Headers = headers
                Body = Array.empty
            }

        let contentTypes = headerValues "Content-Type" headers
        let accepts = headerValues "Accept" headers

        let framedJsonOk (responseMedia: string) : bool =
            context.Request.Method = "POST"
            && (match Negotiation.encoding false contentTypes [] with
                | Ok _ -> Negotiation.admits responseMedia accepts
                | Error _ -> false)

        let check1To5Ok =
            if servesProfiles && route = Batch.Route then
                framedJsonOk Server.MediaType
            elif servesProfiles && route = Job.WatchRoute then
                framedJsonOk Stream.MediaType
            else
                match
                    (if servesProfiles then Server.tryJob table route else None),
                    (if servesProfiles then
                         Server.tryStream table route
                     else
                         None),
                    Server.tryEntry table route
                with
                | Some entry, _, _ ->
                    framedJsonOk Server.MediaType
                    && (match Negotiation.serve entry.Method.Method.Serves (Server.statedVersion headers) with
                        | Ok _ -> true
                        | Error _ -> false)
                | _, Some entry, _ ->
                    framedJsonOk Stream.MediaType
                    && (match Negotiation.serve entry.Method.Method.Serves (Server.statedVersion headers) with
                        | Ok _ -> true
                        | Error _ -> false)
                | _, _, Some entry ->
                    context.Request.Method = "POST"
                    && (match Negotiation.encoding servesBinary contentTypes accepts with
                        | Ok _ ->
                            match Negotiation.serve entry.Method.Method.Serves (Server.statedVersion headers) with
                            | Ok _ -> true
                            | Error _ -> false
                        | Error _ -> false)
                | None, None, None -> false

        if not check1To5Ok then
            skip ()
        else
            match normalizeBodyLimit maxBodyBytes with
            | BodyLimit.Bytes limit ->
                let effectiveLimit = int64 limit

                if
                    context.Request.ContentLength.HasValue
                    && context.Request.ContentLength.Value > effectiveLimit
                then
                    BodyPreparation.FastFailTooLarge(effectiveLimit, context.Request.ContentLength.Value)
                else
                    BodyPreparation.ReadBody headers
            | BodyLimit.Unbounded -> BodyPreparation.ReadBody headers

    let private setStatusAndHeaders (response: HttpResponse) (status: int) (headers: (string * string) list) : unit =
        response.StatusCode <- status

        for name, _ in headers do
            response.Headers.Remove name |> ignore

        for name, value in headers do
            response.Headers.[name] <- StringValues.Concat(response.Headers.[name], StringValues value)

    let private setConnectionCloseIfHttp1 (context: HttpContext) : unit =
        let protocol = context.Request.Protocol

        if not (HttpProtocol.IsHttp2 protocol) && not (HttpProtocol.IsHttp3 protocol) then
            context.Response.Headers.Connection <- StringValues "close"

    let private writeBytesReplyTask
        (context: HttpContext)
        (status: int)
        (headers: (string * string) list)
        (body: byte[] option)
        (closeConnection: bool)
        (ct: CancellationToken)
        : Task =
        task {
            setStatusAndHeaders context.Response status headers

            if closeConnection then
                setConnectionCloseIfHttp1 context

            match body with
            | None -> ()
            | Some bytes ->
                context.Response.ContentLength <- Nullable(int64 bytes.Length)

                if bytes.Length > 0 then
                    do! context.Response.Body.WriteAsync(ReadOnlyMemory<byte>(bytes), ct).AsTask()

            if closeConnection then
                do! context.Response.Body.FlushAsync ct
        }

    let private writeReplyTask
        (context: HttpContext)
        (reply: ServerReply)
        (closeConnection: bool)
        (ct: CancellationToken)
        : Task =
        let bodyBytes = reply.Body |> Option.map Encoding.UTF8.GetBytes
        writeBytesReplyTask context reply.Status reply.Headers bodyBytes closeConnection ct

    let private writeBinaryReplyTask
        (context: HttpContext)
        (reply: BinaryServerReply)
        (closeConnection: bool)
        (ct: CancellationToken)
        : Task =
        writeBytesReplyTask context reply.Status reply.Headers reply.Body closeConnection ct

    /// Write a `ServerReply` (status, header fields, and optional UTF-8 body) to `context.Response`.
    let writeReply (context: HttpContext) (reply: ServerReply) : Async<unit> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        do! writeReplyTask context reply false linked.Token |> Async.AwaitTask
    }

    /// Write a `BinaryServerReply` (status, header fields, and optional byte body) to `context.Response`.
    let writeBinaryReply (context: HttpContext) (reply: BinaryServerReply) : Async<unit> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        do! writeBinaryReplyTask context reply false linked.Token |> Async.AwaitTask
    }

    let private writeStreamingReplyTask
        (logger: ILogger option)
        (route: string)
        (context: HttpContext)
        (reply: StreamingReply)
        (ct: CancellationToken)
        : Task =
        task {
            match context.Features.Get<IHttpResponseBodyFeature>() with
            | null -> ()
            | feature -> feature.DisableBuffering()

            setStatusAndHeaders context.Response reply.Status reply.Headers

            let! headSent = task {
                if ct.IsCancellationRequested then
                    return false
                else
                    try
                        do! context.Response.StartAsync ct
                        do! context.Response.Body.FlushAsync ct
                        return not ct.IsCancellationRequested
                    with ex ->
                        if not ct.IsCancellationRequested then
                            logError
                                logger
                                context
                                ex
                                "Failed to send streaming response head for RPC route {Route}"
                                route

                        return false
            }

            if not headSent then
                context.Abort()
            else
                let serverAbandon = applicationStoppingOf context

                let writeFrame (bytes: byte[]) : Async<bool> =
                    task {
                        if ct.IsCancellationRequested then
                            return false
                        else
                            try
                                if bytes.Length > 0 then
                                    do! context.Response.Body.WriteAsync(ReadOnlyMemory<byte>(bytes), ct).AsTask()

                                do! context.Response.Body.FlushAsync ct
                                return not ct.IsCancellationRequested
                            with ex ->
                                if not ct.IsCancellationRequested then
                                    logError
                                        logger
                                        context
                                        ex
                                        "Failed to write stream frame for RPC route {Route}"
                                        route

                                return false
                    }
                    |> Async.AwaitTask

                try
                    do! Async.StartAsTask(StreamingReply.write serverAbandon writeFrame reply, cancellationToken = ct)
                with
                | :? OperationCanceledException when ct.IsCancellationRequested -> context.Abort()
                | :? IOException when ct.IsCancellationRequested -> context.Abort()
                | :? ObjectDisposedException when ct.IsCancellationRequested -> context.Abort()
                | ex ->
                    if not ct.IsCancellationRequested then
                        logError
                            logger
                            context
                            ex
                            "Unhandled exception while streaming RPC response for route {Route}"
                            route

                    context.Abort()
        }

    /// Write a `StreamingReply` (`stream` or `$watch`) to `context.Response`: disables response buffering, flushes the
    /// response head and each frame as it is produced, propagates `IHostApplicationLifetime.ApplicationStopping` into
    /// `StreamingReply.BodyWithServerAbandon` so graceful host shutdown emits a terminal `cancelled` frame, and runs
    /// under `context.RequestAborted` so disconnecting the reader stops the stream or watch work promptly.
    let writeStreamingReply (context: HttpContext) (reply: StreamingReply) : Async<unit> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        do! writeStreamingReplyTask None "" context reply linked.Token |> Async.AwaitTask
    }

    let private writeAnswerTask
        (logger: ILogger option)
        (route: string)
        (context: HttpContext)
        (answer: ServerAnswer)
        (mayHaveUnread: bool)
        (ct: CancellationToken)
        : Task =
        match answer with
        | ServerAnswer.Reply reply ->
            let close = mayHaveUnread && reply.Status = StatusCodes.Status413PayloadTooLarge
            writeReplyTask context reply close ct
        | ServerAnswer.Streaming reply -> writeStreamingReplyTask logger route context reply ct

    let private writeBinaryAnswerTask
        (logger: ILogger option)
        (route: string)
        (context: HttpContext)
        (answer: BinaryServerAnswer)
        (mayHaveUnread: bool)
        (ct: CancellationToken)
        : Task =
        match answer with
        | BinaryServerAnswer.Reply reply ->
            let close = mayHaveUnread && reply.Status = StatusCodes.Status413PayloadTooLarge
            writeBinaryReplyTask context reply close ct
        | BinaryServerAnswer.Streaming reply -> writeStreamingReplyTask logger route context reply ct

    /// Write a `ServerAnswer` (`Reply` or `Streaming`) to `context.Response`.
    let writeAnswer (context: HttpContext) (answer: ServerAnswer) : Async<unit> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        do! writeAnswerTask None "" context answer false linked.Token |> Async.AwaitTask
    }

    /// Write a `BinaryServerAnswer` (`Reply` or `Streaming`) to `context.Response`.
    let writeBinaryAnswer (context: HttpContext) (answer: BinaryServerAnswer) : Async<unit> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        do!
            writeBinaryAnswerTask None "" context answer false linked.Token
            |> Async.AwaitTask
    }

    let private readPreparedRequestTask
        (servesBinary: bool)
        (servesProfiles: bool)
        (maxBodyBytes: BodyLimit)
        (table: ServerTable<'Context>)
        (route: string)
        (context: HttpContext)
        (ct: CancellationToken)
        : Task<Result<ServerRequest * bool, ServerReply>> =
        task {
            match precheckBeforeBody servesBinary servesProfiles maxBodyBytes table route context with
            | BodyPreparation.SkipBody request -> return Ok(request, false)
            | BodyPreparation.FastFailTooLarge(limit, actual) ->
                return Error(bodyLimitExceededReply $"a body of at most {limit} bytes" $"a body of {actual} bytes")
            | BodyPreparation.ReadBody headers ->
                try
                    let! req, mayHaveUnread = readRequestWithStatusTask maxBodyBytes route headers context ct
                    return Ok(req, mayHaveUnread)
                with :? BadHttpRequestException as ex when ex.StatusCode = StatusCodes.Status413PayloadTooLarge ->
                    return
                        Error(
                            bodyLimitExceededReply
                                "a body within the server limit"
                                "the request body exceeds the server limit"
                        )
        }

    let private serveAllTask<'Principal, 'Context>
        (logger: ILogger option)
        (host: ServerHost<'Principal, 'Context>)
        (jobs: JobStore<'Principal>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (route: string)
        (context: HttpContext)
        (ct: CancellationToken)
        : Task =
        task {
            let! prepared = readPreparedRequestTask true true host.MaxBodyBytes table route context ct

            match prepared with
            | Error tooLargeReply -> do! writeReplyTask context tooLargeReply true ct
            | Ok(request, mayHaveUnread) ->
                let! answer =
                    Async.StartAsTask(Server.serveAll host jobs table principal request, cancellationToken = ct)

                do! writeBinaryAnswerTask logger route context answer mayHaveUnread ct
        }

    /// Serve one HTTP request at `route` across every profile (core JSON, binary CBOR, `$batch`, `stream`, `job` start,
    /// and `$watch`) and write the answer to `context.Response`.
    let serve<'Principal, 'Context>
        (host: ServerHost<'Principal, 'Context>)
        (jobs: JobStore<'Principal>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (route: string)
        (context: HttpContext)
        : Async<unit> =
        async {
            let! ambientCt = Async.CancellationToken
            let effectiveHost = normalizeHost host

            use linked =
                CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

            do!
                serveAllTask None effectiveHost jobs table principal route context linked.Token
                |> Async.AwaitTask
        }

    let private runEndpoint<'Principal>
        (logger: ILogger option)
        (prefix: string)
        (identify: HttpContext -> Async<IdentifyResult<'Principal>>)
        (runForPrincipal: 'Principal -> string -> HttpContext -> CancellationToken -> Task)
        (context: HttpContext)
        : Task =
        task {
            let ct = context.RequestAborted

            if ct.IsCancellationRequested then
                context.Abort()
            else
                let route = tryRoute prefix context |> Option.defaultValue ""

                try
                    let! who = task {
                        try
                            let! resolved = Async.StartAsTask(identify context, cancellationToken = ct)
                            return Some resolved
                        with
                        | :? OperationCanceledException when ct.IsCancellationRequested -> return None
                        | ex when not ct.IsCancellationRequested ->
                            logError
                                logger
                                context
                                ex
                                "Unhandled exception while identifying caller for RPC route {Route}"
                                route

                            return Some(IdentifyResult.Refuse hostFailedError)
                        | _ -> return None
                    }

                    match who with
                    | None -> context.Abort()
                    | Some(IdentifyResult.Unauthenticated(message, challenge)) ->
                        if not context.Response.HasStarted then
                            do! writeReplyTask context (unauthenticatedReply message challenge) false ct
                    | Some(IdentifyResult.Refuse err) ->
                        if not context.Response.HasStarted then
                            do! writeReplyTask context (refusalReply err) false ct
                    | Some(IdentifyResult.Principal principal) -> do! runForPrincipal principal route context ct
                with
                | :? OperationCanceledException when ct.IsCancellationRequested -> context.Abort()
                | :? IOException when ct.IsCancellationRequested -> context.Abort()
                | :? ObjectDisposedException when ct.IsCancellationRequested -> context.Abort()
                | ex ->
                    if not ct.IsCancellationRequested then
                        logError logger context ex "Unhandled exception while serving RPC route {Route}" route

                        if not context.Response.HasStarted then
                            try
                                do! writeReplyTask context hostFailedReply false ct
                            with writeEx ->
                                logError
                                    logger
                                    context
                                    writeEx
                                    "Failed to write fallback error reply for RPC route {Route}"
                                    route

                                context.Abort()
                        else
                            context.Abort()
                    else
                        context.Abort()
        }

    type private CompositeEndpointConventionBuilder(builders: IEndpointConventionBuilder list) =
        interface IEndpointConventionBuilder with
            member _.Add(convention) =
                for b in builders do
                    b.Add convention

            member _.Finally(convention) =
                for b in builders do
                    b.Finally convention

    let private rootProfileEndpoints =
        ConditionalWeakTable<IEndpointRouteBuilder, ConcurrentDictionary<string, byte>>()

    let private claimRootRoute (endpoints: IEndpointRouteBuilder) (routePattern: string) : bool =
        let claimed =
            rootProfileEndpoints.GetValue(
                endpoints,
                ConditionalWeakTable<_, _>.CreateValueCallback(fun _ ->
                    ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase))
            )

        claimed.TryAdd(routePattern, 0uy)

    let private mapEndpoints
        (prefix: string)
        (servesProfiles: bool)
        (table: ServerTable<'Context>)
        (handler: RequestDelegate)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        let normalized = normalizePrefix prefix

        if normalized <> "" then
            endpoints.Map(normalized + "/{**route}", handler)
        else
            let contractBuilders =
                Server.contracts table
                |> List.map (fun contract -> endpoints.Map($"/{contract}/{{**route}}", handler))

            let profileBuilders =
                if servesProfiles then
                    [
                        if claimRootRoute endpoints "/$batch" then
                            yield endpoints.Map("/$batch", handler)
                        if claimRootRoute endpoints "/$watch" then
                            yield endpoints.Map("/$watch", handler)
                    ]
                else
                    []

            match contractBuilders @ profileBuilders with
            | [ single ] -> single
            | many -> CompositeEndpointConventionBuilder(many) :> IEndpointConventionBuilder

    /// Map `prefix` onto `table` serving the core JSON profile (`Server.serve`). When `prefix` is `"/"`, endpoints
    /// are scoped to each declared contract prefix (`/<Contract>/{**route}`) so multiple tables compose without route
    /// ambiguity.
    let mapCore<'Principal, 'Context>
        (prefix: string)
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principalOf: HttpContext -> 'Principal)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        let effectiveHost = normalizeHost host
        let logger = tryLoggerFromProvider endpoints.ServiceProvider
        let identify (ctx: HttpContext) = async { return IdentifyResult.Principal(principalOf ctx) }

        let run principal route ctx ct : Task = task {
            let! prepared = readPreparedRequestTask false false effectiveHost.MaxBodyBytes table route ctx ct

            match prepared with
            | Error tooLargeReply -> do! writeReplyTask ctx tooLargeReply true ct
            | Ok(request, mayHaveUnread) ->
                let! reply =
                    Async.StartAsTask(Server.serve effectiveHost table principal request, cancellationToken = ct)

                let close = mayHaveUnread && reply.Status = StatusCodes.Status413PayloadTooLarge
                do! writeReplyTask ctx reply close ct
        }

        mapEndpoints prefix false table (RequestDelegate(runEndpoint logger prefix identify run)) endpoints

    /// Map `prefix` onto `table` serving the core JSON and binary CBOR profiles (`Server.serveBinary`). When `prefix`
    /// is `"/"`, endpoints are scoped to each declared contract prefix (`/<Contract>/{**route}`) so multiple tables
    /// compose without route ambiguity.
    let mapBinary<'Principal, 'Context>
        (prefix: string)
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principalOf: HttpContext -> 'Principal)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        let effectiveHost = normalizeHost host
        let logger = tryLoggerFromProvider endpoints.ServiceProvider
        let identify (ctx: HttpContext) = async { return IdentifyResult.Principal(principalOf ctx) }

        let run principal route ctx ct : Task = task {
            let! prepared = readPreparedRequestTask true false effectiveHost.MaxBodyBytes table route ctx ct

            match prepared with
            | Error tooLargeReply -> do! writeReplyTask ctx tooLargeReply true ct
            | Ok(request, mayHaveUnread) ->
                let! reply =
                    Async.StartAsTask(Server.serveBinary effectiveHost table principal request, cancellationToken = ct)

                let close = mayHaveUnread && reply.Status = StatusCodes.Status413PayloadTooLarge
                do! writeBinaryReplyTask ctx reply close ct
        }

        mapEndpoints prefix false table (RequestDelegate(runEndpoint logger prefix identify run)) endpoints

    /// Map `prefix` onto `table` serving the core JSON, batching, streaming, and jobs profiles without the binary CBOR
    /// profile (`Server.serveProfiles`). When `prefix` is `"/"`, endpoints are scoped to each declared contract prefix
    /// (`/<Contract>/{**route}`) plus root `/$batch` and `/$watch` so multiple tables compose without route ambiguity.
    let mapProfiles<'Principal, 'Context>
        (prefix: string)
        (host: ServerHost<'Principal, 'Context>)
        (jobs: JobStore<'Principal>)
        (table: ServerTable<'Context>)
        (principalOf: HttpContext -> 'Principal)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        let effectiveHost = normalizeHost host
        let logger = tryLoggerFromProvider endpoints.ServiceProvider
        let identify (ctx: HttpContext) = async { return IdentifyResult.Principal(principalOf ctx) }

        let run principal route ctx ct : Task = task {
            let! prepared = readPreparedRequestTask false true effectiveHost.MaxBodyBytes table route ctx ct

            match prepared with
            | Error tooLargeReply -> do! writeReplyTask ctx tooLargeReply true ct
            | Ok(request, mayHaveUnread) ->
                let! answer =
                    Async.StartAsTask(
                        Server.serveProfiles effectiveHost jobs table principal request,
                        cancellationToken = ct
                    )

                do! writeAnswerTask logger route ctx answer mayHaveUnread ct
        }

        mapEndpoints prefix true table (RequestDelegate(runEndpoint logger prefix identify run)) endpoints

    /// Map `prefix` onto `table` across every profile (core JSON, binary CBOR, `$batch`, `stream`, `job` start, and
    /// `$watch`) when establishing the caller's principal is asynchronous or can refuse the request with `401`
    /// (`WWW-Authenticate`) or another canonical `CallError` before route lookup (specification sections 5.6 and 6.8).
    /// When `prefix` is `"/"`, endpoints are scoped to each declared contract prefix (`/<Contract>/{**route}`) plus
    /// root `/$batch` and `/$watch` so multiple tables compose without route ambiguity.
    let mapAsync<'Principal, 'Context>
        (prefix: string)
        (host: ServerHost<'Principal, 'Context>)
        (jobs: JobStore<'Principal>)
        (table: ServerTable<'Context>)
        (identify: HttpContext -> Async<IdentifyResult<'Principal>>)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        let effectiveHost = normalizeHost host
        let logger = tryLoggerFromProvider endpoints.ServiceProvider

        let run principal route ctx ct =
            serveAllTask logger effectiveHost jobs table principal route ctx ct

        mapEndpoints prefix true table (RequestDelegate(runEndpoint logger prefix identify run)) endpoints

    /// Map `prefix` onto `table` serving every profile of the specification: core JSON, binary CBOR, `$batch`,
    /// `stream`, `job` start, and `$watch`. When `prefix` is `"/"`, endpoints are scoped to each declared contract
    /// prefix (`/<Contract>/{**route}`) plus root `/$batch` and `/$watch` so multiple tables compose without route
    /// ambiguity.
    let map<'Principal, 'Context>
        (prefix: string)
        (host: ServerHost<'Principal, 'Context>)
        (jobs: JobStore<'Principal>)
        (table: ServerTable<'Context>)
        (principalOf: HttpContext -> 'Principal)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        mapAsync
            prefix
            host
            jobs
            table
            (fun ctx -> async { return IdentifyResult.Principal(principalOf ctx) })
            endpoints
