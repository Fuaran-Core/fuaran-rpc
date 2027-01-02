// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.AspNetCore

open System
open System.Buffers
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Fuaran.RPC
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.Routing
open Microsoft.Extensions.Primitives

/// Thin ASP.NET Core HTTP adapter for `Fuaran.RPC.Server`.
///
/// Maps an `HttpContext` to `ServerRequest` and writes `ServerReply`, `BinaryServerReply`, and `StreamingReply` back
/// across the core JSON, binary CBOR, batching, streaming, and jobs profiles, while leaving principal resolution,
/// authority, policy, audit, rate limits, replay stores, and job storage to the host.
[<RequireQualifiedAccess>]
module RpcAdapter =

    let private hostFailedReply: ServerReply =
        Server.errorReply (CallError.Rejected(Category.System, "the host failed"))

    let private normalizePrefix (prefix: string) : string =
        let trimmed = prefix.Trim().TrimEnd '/'

        if trimmed = "" then ""
        elif trimmed.StartsWith '/' then trimmed
        else "/" + trimmed

    let private routePatternOf (prefix: string) : string =
        let normalized = normalizePrefix prefix

        if normalized = "" then
            "/{**route}"
        else
            normalized + "/{**route}"

    let private rawRequestPath (context: HttpContext) : string =
        let rawTarget =
            match context.Features.Get<IHttpRequestFeature>() with
            | null -> ""
            | feature -> feature.RawTarget

        let targetWithoutScheme =
            if
                rawTarget.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || rawTarget.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            then
                let afterScheme = rawTarget.IndexOf("://", StringComparison.Ordinal) + 3

                match rawTarget.IndexOf('/', afterScheme) with
                | -1 -> "/"
                | slash -> rawTarget.Substring slash
            else
                rawTarget

        let pathOnly =
            if targetWithoutScheme = "" then
                let pathBase =
                    match context.Request.PathBase.Value with
                    | null -> ""
                    | pb -> pb

                let path =
                    match context.Request.Path.Value with
                    | null -> ""
                    | p -> p

                pathBase + path
            else
                match targetWithoutScheme.IndexOf '?' with
                | -1 -> targetWithoutScheme
                | q -> targetWithoutScheme.Substring(0, q)

        match pathOnly.IndexOf '#' with
        | -1 -> pathOnly
        | h -> pathOnly.Substring(0, h)

    /// Extract the raw route below `prefix` from `context` (specification section 5.1): accounts for
    /// `context.Request.PathBase`, strips any query component, and preserves exact case, percent-encoding, and any
    /// trailing solidus. Answers `None` when the request path does not lie under `prefix`.
    let tryRoute (prefix: string) (context: HttpContext) : string option =
        let pathBase =
            match context.Request.PathBase.Value with
            | null -> ""
            | pb -> pb.TrimEnd '/'

        let effectivePrefix = pathBase + normalizePrefix prefix
        let rawPath = rawRequestPath context

        if effectivePrefix = "" then
            if rawPath = "" || rawPath = "/" then
                Some ""
            elif rawPath.StartsWith("/", StringComparison.Ordinal) then
                Some(rawPath.Substring 1)
            else
                None
        elif String.Equals(rawPath, effectivePrefix, StringComparison.OrdinalIgnoreCase) then
            Some ""
        elif
            rawPath.Length > effectivePrefix.Length
            && rawPath.[effectivePrefix.Length] = '/'
            && rawPath.StartsWith(effectivePrefix, StringComparison.OrdinalIgnoreCase)
        then
            Some(rawPath.Substring(effectivePrefix.Length + 1))
        else
            None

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

    let private readBodyBytes
        (maxBodyBytes: BodyLimit)
        (contentLength: Nullable<int64>)
        (body: Stream)
        (ct: CancellationToken)
        : Task<byte[]> =
        task {
            match maxBodyBytes with
            | BodyLimit.Bytes limit when limit < 0 -> return Array.empty
            | BodyLimit.Bytes limit when limit < Int32.MaxValue ->
                let cap = limit + 1

                let initialCapacity =
                    if contentLength.HasValue && contentLength.Value >= 0L then
                        int (min (int64 (min cap 4096)) contentLength.Value)
                    else
                        min cap 256

                let bufferSize = max 1 (min cap 8192)
                let rented = ArrayPool<byte>.Shared.Rent bufferSize

                try
                    use ms = new MemoryStream(initialCapacity)
                    let mutable reading = true

                    while reading && int ms.Length < cap do
                        let toRead = min bufferSize (cap - int ms.Length)
                        let! n = body.ReadAsync(Memory<byte>(rented, 0, toRead), ct)

                        if n <= 0 then reading <- false else ms.Write(rented, 0, n)

                    return ms.ToArray()
                finally
                    ArrayPool<byte>.Shared.Return rented
            | BodyLimit.Bytes _
            | BodyLimit.Unbounded ->
                use ms = new MemoryStream()
                do! body.CopyToAsync(ms, ct)
                return ms.ToArray()
        }

    let private readRequestTask
        (maxBodyBytes: BodyLimit)
        (route: string)
        (context: HttpContext)
        (ct: CancellationToken)
        : Task<ServerRequest> =
        task {
            // Clear Kestrel's transport-level body ceiling when writable so Fuaran.RPC.Server checks 1 to 6 run in
            // specification section 5.6 order and answer 413 with the canonical LimitExceeded error envelope, while
            // readBodyBytes still bounds buffered bytes to at most limit + 1.
            match context.Features.Get<IHttpMaxRequestBodySizeFeature>() with
            | null -> ()
            | feature when feature.IsReadOnly -> ()
            | feature -> feature.MaxRequestBodySize <- Nullable()

            let! body = readBodyBytes maxBodyBytes context.Request.ContentLength context.Request.Body ct

            return {
                Method = context.Request.Method
                Route = route
                Headers = readHeaders context.Request
                Body = body
            }
        }

    /// Build a `ServerRequest` from `context` at `route`, bounding the buffered request body to `maxBodyBytes`
    /// (`limit + 1` bytes when `BodyLimit.Bytes limit`, or the whole stream when `BodyLimit.Unbounded`).
    let readRequest (maxBodyBytes: BodyLimit) (route: string) (context: HttpContext) : Async<ServerRequest> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        return! readRequestTask maxBodyBytes route context linked.Token |> Async.AwaitTask
    }

    let private setStatusAndHeaders (response: HttpResponse) (status: int) (headers: (string * string) list) : unit =
        response.StatusCode <- status

        for name, _ in headers do
            response.Headers.Remove name |> ignore

        for name, value in headers do
            response.Headers.[name] <- StringValues.Concat(response.Headers.[name], StringValues value)

    let private writeBytesReplyTask
        (context: HttpContext)
        (status: int)
        (headers: (string * string) list)
        (body: byte[] option)
        (ct: CancellationToken)
        : Task =
        task {
            setStatusAndHeaders context.Response status headers

            match body with
            | None -> ()
            | Some bytes ->
                context.Response.ContentLength <- Nullable(int64 bytes.Length)

                if bytes.Length > 0 then
                    do! context.Response.Body.WriteAsync(ReadOnlyMemory<byte>(bytes), ct).AsTask()
        }

    let private writeReplyTask (context: HttpContext) (reply: ServerReply) (ct: CancellationToken) : Task =
        let bodyBytes = reply.Body |> Option.map Encoding.UTF8.GetBytes
        writeBytesReplyTask context reply.Status reply.Headers bodyBytes ct

    let private writeBinaryReplyTask (context: HttpContext) (reply: BinaryServerReply) (ct: CancellationToken) : Task =
        writeBytesReplyTask context reply.Status reply.Headers reply.Body ct

    /// Write a `ServerReply` (status, header fields, and optional UTF-8 body) to `context.Response`.
    let writeReply (context: HttpContext) (reply: ServerReply) : Async<unit> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        do! writeReplyTask context reply linked.Token |> Async.AwaitTask
    }

    /// Write a `BinaryServerReply` (status, header fields, and optional byte body) to `context.Response`.
    let writeBinaryReply (context: HttpContext) (reply: BinaryServerReply) : Async<unit> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        do! writeBinaryReplyTask context reply linked.Token |> Async.AwaitTask
    }

    let private writeStreamingReplyTask (context: HttpContext) (reply: StreamingReply) (ct: CancellationToken) : Task = task {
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
                with _ ->
                    return false
        }

        if not headSent then
            context.Abort()
        else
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
                        with _ ->
                            return false
                }
                |> Async.AwaitTask

            try
                do! Async.StartAsTask(reply.Body writeFrame, cancellationToken = ct)
            with
            | :? OperationCanceledException when ct.IsCancellationRequested -> context.Abort()
            | :? IOException when ct.IsCancellationRequested -> context.Abort()
            | :? ObjectDisposedException when ct.IsCancellationRequested -> context.Abort()
    }

    /// Write a `StreamingReply` (`stream` or `$watch`) to `context.Response`: disables response buffering, flushes the
    /// response head and each frame as it is produced, and runs `reply.Body` under `context.RequestAborted` so
    /// disconnecting the reader stops the stream or watch work promptly.
    let writeStreamingReply (context: HttpContext) (reply: StreamingReply) : Async<unit> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        do! writeStreamingReplyTask context reply linked.Token |> Async.AwaitTask
    }

    let private writeAnswerTask (context: HttpContext) (answer: ServerAnswer) (ct: CancellationToken) : Task =
        match answer with
        | ServerAnswer.Reply reply -> writeReplyTask context reply ct
        | ServerAnswer.Streaming reply -> writeStreamingReplyTask context reply ct

    let private writeBinaryAnswerTask
        (context: HttpContext)
        (answer: BinaryServerAnswer)
        (ct: CancellationToken)
        : Task =
        match answer with
        | BinaryServerAnswer.Reply reply -> writeBinaryReplyTask context reply ct
        | BinaryServerAnswer.Streaming reply -> writeStreamingReplyTask context reply ct

    /// Write a `ServerAnswer` (`Reply` or `Streaming`) to `context.Response`.
    let writeAnswer (context: HttpContext) (answer: ServerAnswer) : Async<unit> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        do! writeAnswerTask context answer linked.Token |> Async.AwaitTask
    }

    /// Write a `BinaryServerAnswer` (`Reply` or `Streaming`) to `context.Response`.
    let writeBinaryAnswer (context: HttpContext) (answer: BinaryServerAnswer) : Async<unit> = async {
        let! ambientCt = Async.CancellationToken

        use linked =
            CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

        do! writeBinaryAnswerTask context answer linked.Token |> Async.AwaitTask
    }

    let private serveAllTask<'Principal, 'Context>
        (host: ServerHost<'Principal, 'Context>)
        (jobs: JobStore<'Principal>)
        (table: ServerTable<'Context>)
        (principal: 'Principal)
        (route: string)
        (context: HttpContext)
        (ct: CancellationToken)
        : Task =
        task {
            let! request = readRequestTask host.MaxBodyBytes route context ct
            let! answer = Async.StartAsTask(Server.serveAll host jobs table principal request, cancellationToken = ct)
            do! writeBinaryAnswerTask context answer ct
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

            use linked =
                CancellationTokenSource.CreateLinkedTokenSource(ambientCt, context.RequestAborted)

            do!
                serveAllTask host jobs table principal route context linked.Token
                |> Async.AwaitTask
        }

    let private runEndpoint<'Principal>
        (prefix: string)
        (identify: HttpContext -> Async<Result<'Principal, CallError>>)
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
                        | _ when not ct.IsCancellationRequested ->
                            return Some(Error(CallError.Rejected(Category.System, "the host failed")))
                    }

                    match who with
                    | None -> context.Abort()
                    | Some(Error err) -> do! writeReplyTask context (Server.errorReply err) ct
                    | Some(Ok principal) -> do! runForPrincipal principal route context ct
                with
                | :? OperationCanceledException when ct.IsCancellationRequested -> context.Abort()
                | :? IOException when ct.IsCancellationRequested -> context.Abort()
                | :? ObjectDisposedException when ct.IsCancellationRequested -> context.Abort()
                | _ when not ct.IsCancellationRequested && not context.Response.HasStarted ->
                    do! writeReplyTask context hostFailedReply ct
        }

    /// Map `prefix` onto `table` serving the core JSON profile (`Server.serve`).
    let mapCore<'Principal, 'Context>
        (prefix: string)
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principalOf: HttpContext -> 'Principal)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        let identify (ctx: HttpContext) = async { return Ok(principalOf ctx) }

        let run principal route ctx ct : Task = task {
            let! request = readRequestTask host.MaxBodyBytes route ctx ct
            let! reply = Async.StartAsTask(Server.serve host table principal request, cancellationToken = ct)
            do! writeReplyTask ctx reply ct
        }

        endpoints.Map(routePatternOf prefix, RequestDelegate(runEndpoint prefix identify run))

    /// Map `prefix` onto `table` serving the core JSON and binary CBOR profiles (`Server.serveBinary`).
    let mapBinary<'Principal, 'Context>
        (prefix: string)
        (host: ServerHost<'Principal, 'Context>)
        (table: ServerTable<'Context>)
        (principalOf: HttpContext -> 'Principal)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        let identify (ctx: HttpContext) = async { return Ok(principalOf ctx) }

        let run principal route ctx ct : Task = task {
            let! request = readRequestTask host.MaxBodyBytes route ctx ct

            let! reply = Async.StartAsTask(Server.serveBinary host table principal request, cancellationToken = ct)

            do! writeBinaryReplyTask ctx reply ct
        }

        endpoints.Map(routePatternOf prefix, RequestDelegate(runEndpoint prefix identify run))

    /// Map `prefix` onto `table` serving the core JSON, batching, streaming, and jobs profiles without the binary CBOR
    /// profile (`Server.serveProfiles`).
    let mapProfiles<'Principal, 'Context>
        (prefix: string)
        (host: ServerHost<'Principal, 'Context>)
        (jobs: JobStore<'Principal>)
        (table: ServerTable<'Context>)
        (principalOf: HttpContext -> 'Principal)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        let identify (ctx: HttpContext) = async { return Ok(principalOf ctx) }

        let run principal route ctx ct : Task = task {
            let! request = readRequestTask host.MaxBodyBytes route ctx ct

            let! answer =
                Async.StartAsTask(Server.serveProfiles host jobs table principal request, cancellationToken = ct)

            do! writeAnswerTask ctx answer ct
        }

        endpoints.Map(routePatternOf prefix, RequestDelegate(runEndpoint prefix identify run))

    /// Map `prefix` onto `table` across every profile (core JSON, binary CBOR, `$batch`, `stream`, `job` start, and
    /// `$watch`) when establishing the caller's principal is asynchronous or can refuse the request with a `CallError`
    /// before route lookup (specification section 5.6).
    let mapAsync<'Principal, 'Context>
        (prefix: string)
        (host: ServerHost<'Principal, 'Context>)
        (jobs: JobStore<'Principal>)
        (table: ServerTable<'Context>)
        (identify: HttpContext -> Async<Result<'Principal, CallError>>)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        let run principal route ctx ct =
            serveAllTask host jobs table principal route ctx ct

        endpoints.Map(routePatternOf prefix, RequestDelegate(runEndpoint prefix identify run))

    /// Map `prefix` onto `table` serving every profile of the specification: core JSON, binary CBOR, `$batch`,
    /// `stream`, `job` start, and `$watch`.
    let map<'Principal, 'Context>
        (prefix: string)
        (host: ServerHost<'Principal, 'Context>)
        (jobs: JobStore<'Principal>)
        (table: ServerTable<'Context>)
        (principalOf: HttpContext -> 'Principal)
        (endpoints: IEndpointRouteBuilder)
        : IEndpointConventionBuilder =
        mapAsync prefix host jobs table (fun ctx -> async { return Ok(principalOf ctx) }) endpoints
