// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The server core over the generated entries of the sample contract: what registration refuses, the named refusal of
/// a route it does not hold, the checks of section 5.6 in their order, and how a call that ran is answered.
/// Host-neutral: the Node runner compiles it too.
module Fuaran.RPC.Conformance.Tests.ServerTests

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.RPC
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.Conformance.Tests.Stock
open Sample.Stock

let private field (name: string) (reply: ServerReply) : string list =
    reply.Headers
    |> List.filter (fun (n, _) -> System.String.Equals(n, name, System.StringComparison.OrdinalIgnoreCase))
    |> List.map snd

/// A request to `route` that passes every check: POST, JSON, schema version 2, the body given.
let private request (route: string) (body: string) : ServerRequest = {
    Method = "POST"
    Route = route
    Headers = [ "Content-Type", "application/json"; Negotiation.Header, "2" ]
    Body = Hash.utf8Bytes body
}

let private serveAs (principal: Principal) (r: ServerRequest) : ServerReply =
    now (Server.serve host table principal r)

let private serve (r: ServerRequest) : ServerReply = serveAs clerk r

/// The envelope a reply carries, or why it carries none.
let private envelope (reply: ServerReply) : Result<CallError, string> =
    match reply.Body with
    | Some body -> Envelope.read body |> Result.mapError (sprintf "%A")
    | None -> Error "the reply has no body"

let private withHeader (name: string) (value: string) (r: ServerRequest) : ServerRequest = {
    r with
        Headers = (r.Headers |> List.filter (fun (n, _) -> n <> name)) @ [ name, value ]
}

let private without (name: string) (r: ServerRequest) : ServerRequest = {
    r with
        Headers = r.Headers |> List.filter (fun (n, _) -> n <> name)
}

let private noAuthority (d: MethodDescriptor) : MethodDescriptor = {
    d with
        Method = { d.Method with Authority = [] }
}

#if FABLE_COMPILER
let private awaitSettled (read: unit -> 'T option) : 'T =
    match read () with
    | Some value -> value
    | None -> failwith "continuation did not settle under Fable"

let private assertCancelledWatchReclaimed
    (_expect: string -> bool -> unit)
    (_jobs: JobStore<Principal>)
    (_profiles: ServerTable<string>)
    (_watchReq: ServerRequest)
    : unit =
    ()
#else
let private awaitSettled (read: unit -> 'T option) : 'T =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let mutable found = read ()

    while found.IsNone && sw.ElapsedMilliseconds < 2000L do
        System.Threading.Thread.Sleep 1
        found <- read ()

    match found with
    | Some value -> value
    | None -> failwith "continuation did not settle within 2s"

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private startAndCancelWatch (reply: StreamingReply) : System.WeakReference =
    let sentinel = obj ()
    use cts = new System.Threading.CancellationTokenSource()
    let cancelled = ref false

    Async.StartWithContinuations(
        reply.Body(fun _ -> async {
            System.GC.KeepAlive sentinel
            return true
        }),
        (fun () -> System.GC.KeepAlive sentinel),
        (fun _ -> System.GC.KeepAlive sentinel),
        (fun _ -> cancelled.Value <- true),
        cts.Token
    )

    cts.Cancel()
    awaitSettled (fun () -> if cancelled.Value then Some() else None)
    System.WeakReference sentinel

let private assertCancelledWatchReclaimed
    (expect: string -> bool -> unit)
    (jobs: JobStore<Principal>)
    (profiles: ServerTable<string>)
    (watchReq: ServerRequest)
    : unit =
    match now (Server.serveProfiles host jobs profiles clerk watchReq) with
    | ServerAnswer.Streaming secondReply ->
        let weakRef = startAndCancelWatch secondReply
        System.GC.Collect()
        System.GC.WaitForPendingFinalizers()
        System.GC.Collect()
        equal expect "cancelled watch continuation is reclaimed while job stays parked" false weakRef.IsAlive
    | ServerAnswer.Reply r -> expect $"expected second streaming watch, got {r.Status}" false
#endif

let private sharedCases: Case list = [
    case "registration refuses a method that declares no authority, and registers nothing"
    <| fun expect ->
        let entries =
            Inventory.entries implementation
            |> List.map (fun e ->
                if MethodDescriptor.name e.Method = "Inventory.get" then
                    { e with Method = noAuthority e.Method }
                else
                    e)

        match Server.register entries with
        | Error faults -> equal expect "the faults" [ RegistrationFault.NoAuthority "Inventory.get" ] faults
        | Ok _ -> expect "a method with no authority was registered" false

    case "registration refuses a stream, a job and a second entry for one route"
    <| fun expect ->
        let shaped (binding: MethodBinding<'A, 'R>) : DispatchEntry<string> = {
            Method = binding.Method
            Read = fun _ -> Error(CallError.Cancelled)
        }

        let get =
            Inventory.entries implementation
            |> List.find (fun e -> MethodDescriptor.name e.Method = "Inventory.get")

        match Server.register [ get; shaped Inventory.Methods.watch; shaped Inventory.Methods.export; get ] with
        | Error faults ->
            equal
                expect
                "the faults, in order"
                [
                    RegistrationFault.NotACall "Inventory.watch"
                    RegistrationFault.NotACall "Inventory.export"
                    RegistrationFault.Duplicate "Inventory.get"
                ]
                faults
        | Ok _ -> expect "the table admitted them" false

    case "a route the table does not hold is a named refusal, never a fallthrough"
    <| fun expect ->
        for route in
            [
                "Inventory/remove"
                "inventory/get"
                "Inventory/get/"
                "Inventory/watch"
                ""
                "Other/get"
            ] do
            let reply = serve (request route """{"sku":"A-1"}""")
            equal expect $"'{route}': the status" 404 reply.Status

            match envelope reply with
            | Ok(CallError.Refused(RefusalReason.UnknownMethod, message)) ->
                expect $"'{route}': the refusal does not name the route: {message}" (message.Contains route)
            | other -> expect (sprintf "'%s': answered %A" route other) false

        expect "the table holds an entry it was not given" (Option.isNone (Server.tryEntry table "Inventory/remove"))

    case "the checks run in the order of section 5.6, and the first that fails is the answer"
    <| fun expect ->
        // A request with a fault at every check from 2 to 7, mended one check at a time.
        let worst: ServerRequest = {
            Method = "GET"
            Route = "Inventory/get"
            Headers = [ "Content-Type", "text/plain"; "Accept", "text/html"; Negotiation.Header, "9" ]
            Body = Hash.utf8Bytes ("""{"sku":""" + String.replicate 5000 " " + "1}")
        }

        let statusOf r = (serve r).Status
        equal expect "check 2: the HTTP method" 405 (statusOf worst)
        equal expect "check 2 names what is allowed" [ "POST" ] (field "Allow" (serve worst))
        let r = { worst with Method = "POST" }
        equal expect "check 3: the Content-Type" 415 (statusOf r)
        let r = withHeader "Content-Type" "application/json" r
        equal expect "check 4: the Accept" 406 (statusOf r)
        let r = withHeader "Accept" "application/json" r

        equal
            expect
            "check 5: the schema version"
            (Ok(CallError.VersionUnsupported(Some 9, [ 1; 2 ])))
            (envelope (serve r))

        let r = withHeader Negotiation.Header "1" r

        match envelope (serve r) with
        | Ok(CallError.Decode(DecodeSubject.Arguments, [ refusal ])) ->
            equal expect "check 6: the size" (DecodeCode.LimitExceeded, []) (refusal.Code, refusal.Path)
            equal expect "check 6's status" 413 (statusOf r)
        | other -> expect (sprintf "check 6 answered %A" other) false

        let r = {
            r with
                Body = Hash.utf8Bytes """{"sku":1}"""
        }

        match envelope (serve r) with
        | Ok(CallError.Decode(DecodeSubject.Arguments, [ refusal ])) ->
            equal
                expect
                "check 7: the arguments"
                (DecodeCode.WrongKind, [ PathSegment.Key "sku" ])
                (refusal.Code, refusal.Path)
        | other -> expect (sprintf "check 7 answered %A" other) false

        let r = {
            r with
                Body = Hash.utf8Bytes """{"sku":"A-1"}"""
        }

        equal expect "check 8: the host's admission" 403 (serveAs { clerk with Holds = [] } r).Status
        equal expect "every check passed" 200 (statusOf r)

    case "a request of another media type is not of this binding"
    <| fun expect ->
        let get = request "Inventory/get" """{"sku":"A-1"}"""

        for contentType, status in
            [
                "application/json", 200
                "application/json; charset=utf-8", 200
                "Application/JSON;charset=UTF-8", 200
                "application/json; charset=\"utf-8\"", 200
                "application/json; charset=latin1", 415
                "application/json; profile=x", 415
                "text/plain", 415
            ] do
            equal
                expect
                $"Content-Type: {contentType}"
                status
                (serve (withHeader "Content-Type" contentType get)).Status

        equal expect "no Content-Type" 415 (serve (without "Content-Type" get)).Status

        for accept, status in
            [
                "application/json", 200
                "*/*", 200
                "application/*", 200
                "text/html, application/json;q=0.5", 200
                "text/html", 406
                "application/json;q=0", 406
                "application/json; q=0.000", 406
            ] do
            equal expect $"Accept: {accept}" status (serve (withHeader "Accept" accept get)).Status

        match envelope (serve (withHeader "Content-Type" "text/plain" get)) with
        | Ok(CallError.Rejected(Category.User, _)) -> ()
        | other -> expect (sprintf "a request of another media type was answered %A" other) false

    case "a request that states no version it can be read under is answered with what the method serves"
    <| fun expect ->
        let get = request "Inventory/get" """{"sku":"A-1"}"""

        equal
            expect
            "no field"
            (Ok(CallError.VersionUnsupported(None, [ 1; 2 ])))
            (envelope (serve (without Negotiation.Header get)))

        equal
            expect
            "two fields"
            (Ok(CallError.VersionUnsupported(None, [ 1; 2 ])))
            (envelope (
                serve {
                    get with
                        Headers = get.Headers @ [ Negotiation.Header, "1" ]
                }
            ))

        equal expect "the version the field states" (Some 2) (Server.statedVersion get.Headers)

        equal
            expect
            "a version reserve does not serve"
            (Ok(CallError.VersionUnsupported(Some 1, [ 2 ])))
            (envelope (serve (withHeader Negotiation.Header "1" (request "Inventory/reserve" "{}"))))

    case "bytes that are not UTF-8 are refused as InvalidJson at the empty path"
    <| fun expect ->
        for bytes in
            [
                [| 0xC3uy; 0x28uy |] // a lead byte with no continuation
                [| 0xC0uy; 0xAFuy |] // an overlong solidus
                [| 0xEDuy; 0xA0uy; 0x80uy |] // an encoded surrogate
                [| 0xF4uy; 0x90uy; 0x80uy; 0x80uy |] // past U+10FFFF
                [| 0x7Buy; 0xE2uy; 0x82uy |] // cut short
            ] do
            let reply =
                serve {
                    request "Inventory/get" "" with
                        Body = bytes
                }

            match envelope reply with
            | Ok(CallError.Decode(DecodeSubject.Arguments, [ refusal ])) ->
                equal expect (sprintf "%A" bytes) (DecodeCode.InvalidJson, []) (refusal.Code, refusal.Path)
            | other -> expect (sprintf "%A was answered %A" bytes other) false

        // A string outside the Basic Multilingual Plane is UTF-8, and reads: the method runs, and holds no such line.
        equal
            expect
            "a four-byte character"
            (Ok(CallError.Rejected(Category.NotFound, "no such stock line")))
            (envelope (serve (request "Inventory/get" "{\"sku\":\"\U0001F600\"}")))

    case "the host's admission is handed the method, the version and the arguments, and its refusal is the answer"
    <| fun expect ->
        let seen = ref None

        let watching: ServerHost<Principal, string> = {
            host with
                Admit =
                    fun principal admission ->
                        seen.Value <-
                            Some(
                                principal.Name,
                                MethodDescriptor.name admission.Method,
                                admission.Version,
                                admission.Arguments
                            )

                        admit principal admission
        }

        let reply =
            now (Server.serve watching table reader (request "Inventory/reserve" """{"quantity":2,"sku":"A-1"}"""))

        equal
            expect
            "what the admission saw"
            (Some("reader", "Inventory.reserve", 2, [ "sku", VStr "A-1"; "quantity", VInt 2 ]))
            seen.Value

        equal expect "the status" 403 reply.Status

        equal expect "the envelope" (Ok(CallError.Rejected(Category.Auth, "reader lacks stock.write"))) (envelope reply)

    case "a call that ran is answered as section 5.4 says, and an error as section 6.8 says"
    <| fun expect ->
        let get = serve (request "Inventory/get" """{"sku":"A-1"}""")
        equal expect "get: status" 200 get.Status
        equal expect "get: body" (Some lineText) get.Body
        equal expect "get: Content-Type" [ "application/json" ] (field "Content-Type" get)
        equal expect "get: Cache-Control" [ "no-store" ] (field "Cache-Control" get)

        let put = serve (request "Inventory/put" ("""{"line":""" + lineText + "}"))

        equal expect "put: status" 204 put.Status
        equal expect "put: no body" None put.Body
        equal expect "put: no Content-Type" [] (field "Content-Type" put)
        equal expect "put: Cache-Control" [ "no-store" ] (field "Cache-Control" put)

        let declined = serve (request "Inventory/reserve" """{"quantity":9,"sku":"A-1"}""")
        equal expect "declined: status" 422 declined.Status
        equal expect "declined: envelope" (Ok(CallError.Declined "only 3 on hand")) (envelope declined)
        equal expect "declined: Cache-Control" [ "no-store" ] (field "Cache-Control" declined)

        let limited =
            Server.errorReply (CallError.Rejected(Category.RateLimit 30, "thirty a minute"))

        equal expect "a rate limit: status" 429 limited.Status
        equal expect "a rate limit: Retry-After" [ "30" ] (field "Retry-After" limited)

    case "what the host's code raises, and a decode of a reply it relied on, are the host's failure"
    <| fun expect ->
        let raising: Inventory.Server<string> = {
            implementation with
                count = fun _ () -> async { return failwith "the store's password is hunter2" }
                find =
                    fun _ _ -> async {
                        return
                            Error(
                                CallError.Decode(DecodeSubject.Reply, [ DecodeError.make DecodeCode.InvalidJson "" "" ])
                            )
                    }
        }

        let raisingTable =
            match Server.register (Inventory.entries raising) with
            | Ok t -> t
            | Error faults -> failwith (sprintf "%A" faults)

        let count =
            now (Server.serve host raisingTable clerk (request "Inventory/count" "{}"))

        equal expect "raised: status" 500 count.Status

        match envelope count with
        | Ok(CallError.Rejected(Category.System, message)) ->
            expect "the raised text reached the caller" (not (message.Contains "hunter2"))
        | other -> expect (sprintf "raised: answered %A" other) false

        let find =
            now (Server.serve host raisingTable clerk (request "Inventory/find" """{"filter":{"$type":"All"}}"""))

        match envelope find with
        | Ok(CallError.Rejected(Category.System, _)) -> ()
        | other -> expect (sprintf "a decode of a reply was sent as %A" other) false

        let unwritable = Server.errorReply (CallError.Declined(string (char 0xD800)))

        equal
            expect
            "an envelope with no canonical text"
            (Ok(CallError.Rejected(Category.System, "")))
            (envelope unwritable)

    case "registerProfiles checks call, job and stream shapes, authorities and duplicates across all three"
    <| fun expect ->
        let badCall: DispatchEntry<string> = {
            Method = Inventory.Methods.export.Method
            Read = fun _ -> Error CallError.Cancelled
        }

        let badJob: JobEntry<string> = {
            Method = Inventory.Methods.get.Method
            Read = fun _ -> Error CallError.Cancelled
        }

        let badStream: StreamEntry<string> = {
            Method = Inventory.Methods.get.Method
            Read = fun _ -> Error CallError.Cancelled
        }

        let unauthJob: JobEntry<string> = {
            Method = noAuthority Inventory.Methods.export.Method
            Read = fun _ -> Error CallError.Cancelled
        }

        let exportJob = Inventory.jobs implementation |> List.exactlyOne
        let watchStream = Inventory.streams implementation |> List.exactlyOne

        match
            Server.registerProfiles [ badCall ] [ badJob; unauthJob; exportJob; exportJob ] [
                badStream
                watchStream
                watchStream
            ]
        with
        | Error faults ->
            equal
                expect
                "registerProfiles faults in order"
                [
                    RegistrationFault.NotACall "Inventory.export"
                    RegistrationFault.NotAJob "Inventory.get"
                    RegistrationFault.NoAuthority "Inventory.export"
                    RegistrationFault.Duplicate "Inventory.export"
                    RegistrationFault.NotAStream "Inventory.get"
                    RegistrationFault.Duplicate "Inventory.watch"
                ]
                faults
        | Ok _ -> expect "registerProfiles admitted invalid entries" false

        match
            Server.registerProfiles
                (Inventory.entries implementation)
                (Inventory.jobs implementation)
                (Inventory.streams implementation)
        with
        | Error faults -> expect (sprintf "valid entries failed: %A" faults) false
        | Ok profiles ->
            expect "tryJob resolves registered job" (Option.isSome (Server.tryJob profiles "Inventory/export"))
            expect "tryEntry does not hold a job" (Option.isNone (Server.tryEntry profiles "Inventory/export"))

            expect "tryStream resolves registered stream" (Option.isSome (Server.tryStream profiles "Inventory/watch"))

    case "two overlapping jobs report their own progress with no handle remembered outside"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let next = ref 0
        let scheduled = ResizeArray<unit -> unit>()

        let jobs =
            JobStore<Principal>(
                (fun () ->
                    next.Value <- next.Value + 1
                    $"job-{next.Value}"),
                scheduled.Add
            )

        let control1 = ref ((ignore: float -> unit), (ignore: unit -> unit))
        let control2 = ref ((ignore: float -> unit), (ignore: unit -> unit))

        let work (slot: ((float -> unit) * (unit -> unit)) ref) (report: float -> unit) =
            Async.FromContinuations(fun (resume, _, _) ->
                slot.Value <- (report, fun () -> resume (Ok(Some "\"AQID\""))))

        match jobs.Start(clerk, d, work control1), jobs.Start(clerk, d, work control2) with
        | Ok j1, Ok j2 ->
            scheduled.[0] ()
            scheduled.[1] ()

            let report1, finish1 = control1.Value
            let report2, finish2 = control2.Value

            // Out-of-range progress values are ignored.
            report1 -0.1
            report1 1.1
            report1 System.Double.NaN

            equal
                expect
                "out-of-range progress ignored"
                (Some(JobState.Running None))
                (jobs.Find(clerk, j1.Handle) |> Option.map _.State)

            report1 0.25
            report2 0.75

            equal
                expect
                "first job keeps its own progress"
                (Some(JobState.Running(Some 0.25)))
                (jobs.Find(clerk, j1.Handle) |> Option.map _.State)

            equal
                expect
                "second job keeps its own progress"
                (Some(JobState.Running(Some 0.75)))
                (jobs.Find(clerk, j2.Handle) |> Option.map _.State)

            report1 0.5
            finish1 ()

            let settledFirst =
                awaitSettled (fun () ->
                    match jobs.Find(clerk, j1.Handle) with
                    | Some({ State = JobState.Succeeded _ } as j) -> Some j.State
                    | _ -> None)

            // Reporting progress after completion leaves terminal state untouched.
            report1 0.9

            equal
                expect
                "completed job ignores late progress"
                (Some(JobState.Succeeded(Some "\"AQID\"")))
                (Some settledFirst)

            equal
                expect
                "completed job still holds terminal state after late progress"
                (Some(JobState.Succeeded(Some "\"AQID\"")))
                (jobs.Find(clerk, j1.Handle) |> Option.map _.State)

            equal
                expect
                "second job unaffected by first completing"
                (Some(JobState.Running(Some 0.75)))
                (jobs.Find(clerk, j2.Handle) |> Option.map _.State)

            finish2 ()
        | other -> expect (sprintf "jobs did not start: %A" other) false

    case "cancelling an in-flight watch removes its waiter while the job remains parked"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let jobs = JobStore<Principal>((fun () -> "job-cancel-1"), ignore)

        let entry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run = fun _ _ -> Async.FromContinuations(fun _ -> ())
                    }
        }

        let profiles =
            match Server.registerProfiles [] [ entry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let _ =
            now (Server.serveProfiles host jobs profiles clerk (request "Inventory/export" "{}"))

        let watchReq: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes """{"handle":"job-cancel-1"}"""
        }

        match now (Server.serveProfiles host jobs profiles clerk watchReq) with
        | ServerAnswer.Streaming reply ->
            use cts = new System.Threading.CancellationTokenSource()
            let cancelled = ref false
            let framesWritten = ref 0

            Async.StartWithContinuations(
                reply.Body(fun _ -> async {
                    framesWritten.Value <- framesWritten.Value + 1
                    return true
                }),
                ignore,
                ignore,
                (fun _ -> cancelled.Value <- true),
                cts.Token
            )

            equal expect "initial queued frame written" 1 framesWritten.Value
            cts.Cancel()
            awaitSettled (fun () -> if cancelled.Value then Some() else None)
            equal expect "watch cancelled promptly while job remains parked" true cancelled.Value

            equal
                expect
                "job remains parked in queued"
                (Some JobState.Queued)
                (jobs.Find(clerk, "job-cancel-1") |> Option.map _.State)

            assertCancelledWatchReclaimed expect jobs profiles watchReq

            jobs.Complete("job-cancel-1", Ok(Some "\"AQID\""))
            equal expect "cancelled watch receives no further frame when job completes" 1 framesWritten.Value
        | ServerAnswer.Reply r -> expect $"expected streaming watch, got {r.Status}" false

    case "forgetting a job wakes an active watch cleanly instead of hanging it"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let jobs = JobStore<Principal>((fun () -> "job-forget-1"), ignore)

        let entry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run = fun _ _ -> Async.FromContinuations(fun _ -> ())
                    }
        }

        let profiles =
            match Server.registerProfiles [] [ entry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let _ =
            now (Server.serveProfiles host jobs profiles clerk (request "Inventory/export" "{}"))

        let watchReq: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes """{"handle":"job-forget-1"}"""
        }

        match now (Server.serveProfiles host jobs profiles clerk watchReq) with
        | ServerAnswer.Streaming reply ->
            let finished = ref false
            let chunks = ResizeArray<byte[]>()

            Async.StartWithContinuations(
                reply.Body(fun bytes -> async {
                    chunks.Add bytes
                    return true
                }),
                (fun () -> finished.Value <- true),
                ignore,
                ignore
            )

            equal expect "watch is parked waiting after first state" false finished.Value
            jobs.Forget "job-forget-1"
            awaitSettled (fun () -> if finished.Value then Some() else None)
            equal expect "watch woke and ended when job was forgotten" true finished.Value
            equal expect "forgotten handle is no longer found" None (jobs.Find(clerk, "job-forget-1"))

            let frames = Stream.read (Job.ofJson d) (Array.concat chunks)

            equal
                expect
                "watch frames end with a NotFound error frame"
                (Ok [
                    Frame.Item {
                        Handle = "job-forget-1"
                        State = JobState.Queued
                    }
                    Frame.Failed(CallError.Rejected(Category.NotFound, "no job is held under this handle"))
                ])
                frames
        | ServerAnswer.Reply r -> expect $"expected streaming watch, got {r.Status}" false

    case
        "contiguous Pure and ReadsHost batch calls overlap up to BatchConcurrency and preserve request order, while <= 1 runs serially"
    <| fun expect ->
        let getDesc = Inventory.Methods.get.Method

        let pureCountDesc: MethodDescriptor = {
            Inventory.Methods.count.Method with
                Method = {
                    Inventory.Methods.count.Method.Method with
                        Effect = {
                            Inventory.Methods.count.Method.Method.Effect with
                                Host = HostEffect.Pure
                        }
                }
        }

        let testSync = obj ()
        let parked = ResizeArray<string * (Result<Types.StockLine, CallError> -> unit)>()
        let inFlight = ref 0
        let peakInFlight = ref 0
        let trace = ResizeArray<string>()

        let controlled: Inventory.Server<string> = {
            implementation with
                get =
                    fun _ args ->
                        lock testSync (fun () ->
                            inFlight.Value <- inFlight.Value + 1

                            if inFlight.Value > peakInFlight.Value then
                                peakInFlight.Value <- inFlight.Value

                            trace.Add $"start:{args.Sku}")

                        Async.FromContinuations(fun (resume, _, _) ->
                            lock testSync (fun () ->
                                parked.Add(
                                    args.Sku,
                                    fun outcome ->
                                        lock testSync (fun () ->
                                            inFlight.Value <- inFlight.Value - 1
                                            trace.Add $"end:{args.Sku}")

                                        resume outcome
                                )))
        }

        let pureParked = ResizeArray<unit -> unit>()

        let pureCountEntry: DispatchEntry<string> = {
            Method = pureCountDesc
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun _ ->
                                lock testSync (fun () ->
                                    inFlight.Value <- inFlight.Value + 1

                                    if inFlight.Value > peakInFlight.Value then
                                        peakInFlight.Value <- inFlight.Value)

                                Async.FromContinuations(fun (resume, _, _) ->
                                    lock testSync (fun () ->
                                        pureParked.Add(fun () ->
                                            lock testSync (fun () -> inFlight.Value <- inFlight.Value - 1)
                                            resume (Ok(Some "42")))))
                    }
        }

        let entries =
            (Inventory.entries controlled
             |> List.filter (fun e -> MethodDescriptor.name e.Method <> "Inventory.count"))
            @ [ pureCountEntry ]

        let profiles =
            match Server.registerProfiles entries [] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobStore<Principal>((fun () -> "unused"), ignore)

        let sixReadsBody =
            match
                Batch.write [
                    for i in 1..6 ->
                        {
                            Method = "Inventory.get"
                            Schema = 2
                            Arguments = JObj [ "sku", JStr $"SKU-{i}" ]
                            Key = Some $"k-read-{i}"
                        }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let batchReq (body: byte[]) : ServerRequest = {
            Method = "POST"
            Route = Batch.Route
            Headers = [ "Content-Type", "application/json" ]
            Body = body
        }

        // (a) BatchConcurrency = 6: all 6 ReadsHost calls reach the barrier concurrently; complete in permuted order.
        let host6 = ServerHost.defaults admit |> ServerHost.withBatchConcurrency 6
        let settled6 = ref (None: ServerAnswer option)

        Async.StartWithContinuations(
            Server.serveProfiles host6 jobs profiles clerk (batchReq sixReadsBody),
            (fun ans -> lock testSync (fun () -> settled6.Value <- Some ans)),
            (fun ex -> failwith $"unexpected error: {ex.Message}"),
            ignore
        )

        awaitSettled (fun () -> lock testSync (fun () -> if parked.Count = 6 then Some() else None))
        equal expect "all 6 ReadsHost calls reached the barrier concurrently" 6 (lock testSync (fun () -> parked.Count))
        equal expect "peak in-flight count at barrier is 6" 6 (lock testSync (fun () -> peakInFlight.Value))

        let snapshot =
            lock testSync (fun () ->
                let s = parked.ToArray()
                parked.Clear()
                s)

        for idx in [ 5; 3; 1; 4; 2; 0 ] do
            let sku, finish = snapshot.[idx]

            finish (
                Ok {
                    line with
                        Sku = sku
                        OnHand = idx + 10
                }
            )

        match awaitSettled (fun () -> lock testSync (fun () -> settled6.Value)) with
        | ServerAnswer.Reply reply ->
            equal expect "batch status" 200 reply.Status

            let methods = List.replicate 6 getDesc

            match reply.Body |> Option.map (Batch.outcomes methods) with
            | Some(Ok outcomes) ->
                let decoded =
                    let readLine = (Inventory.Calls.get { Sku = "x" }).Read

                    outcomes
                    |> List.map (fun r ->
                        match r with
                        | Ok text -> readLine text |> Result.map (fun l -> l.Sku, l.OnHand)
                        | Error e -> Error e)

                equal
                    expect
                    "replies assembled in exact input index order despite permuted completion"
                    [ for i in 1..6 -> Ok($"SKU-{i}", i + 9) ]
                    decoded
            | other -> expect (sprintf "unexpected batch outcomes: %A" other) false
        | other -> expect (sprintf "expected settled batch reply, got %A" other) false

        // Bounded concurrency cap across mixed ReadsHost and Pure calls: 6 read-only calls under BatchConcurrency = 3.
        lock testSync (fun () ->
            inFlight.Value <- 0
            peakInFlight.Value <- 0
            parked.Clear()
            pureParked.Clear())

        let mixedReadsBody =
            match
                Batch.write [
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "M-1" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.count"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "M-2" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.count"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "M-3" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "M-4" ]
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let host3 = ServerHost.withBatchConcurrency 3 host6
        let settled3 = ref (None: ServerAnswer option)

        Async.StartWithContinuations(
            Server.serveProfiles host3 jobs profiles clerk (batchReq mixedReadsBody),
            (fun ans -> lock testSync (fun () -> settled3.Value <- Some ans)),
            (fun ex -> failwith $"unexpected error: {ex.Message}"),
            ignore
        )

        awaitSettled (fun () -> lock testSync (fun () -> if parked.Count + pureParked.Count = 3 then Some() else None))

        equal
            expect
            "mixed Pure/ReadsHost span capped at BatchConcurrency = 3"
            3
            (lock testSync (fun () -> parked.Count + pureParked.Count))

        equal expect "peak in-flight never exceeds 3" 3 (lock testSync (fun () -> peakInFlight.Value))

        for rem in 6..-1..1 do
            let expectedParked = min 3 rem

            awaitSettled (fun () ->
                lock testSync (fun () ->
                    if parked.Count + pureParked.Count = expectedParked then
                        Some()
                    else
                        None))

            let stepAction =
                lock testSync (fun () ->
                    if pureParked.Count > 0 then
                        let next = pureParked.[0]
                        pureParked.RemoveAt 0
                        Choice1Of2 next
                    else
                        let sku, finish = parked.[0]
                        parked.RemoveAt 0
                        Choice2Of2(sku, finish))

            match stepAction with
            | Choice1Of2 next -> next ()
            | Choice2Of2(sku, finish) -> finish (Ok { line with Sku = sku })

        let _ = awaitSettled (fun () -> lock testSync (fun () -> settled3.Value))

        equal
            expect
            "peak in-flight remained 3 across all 6 mixed reads"
            3
            (lock testSync (fun () -> peakInFlight.Value))

        // (b) BatchConcurrency = 1 (and <= 0 clamping to 1) runs strictly serially.
        for serialSetting in [ 1; 0; -2 ] do
            lock testSync (fun () ->
                inFlight.Value <- 0
                peakInFlight.Value <- 0
                trace.Clear()
                parked.Clear())

            let admitted = ResizeArray<string>()

            let serialHost: ServerHost<Principal, string> = {
                host6 with
                    BatchConcurrency = serialSetting
                    Admit =
                        fun p a ->
                            let sku =
                                match a.Arguments with
                                | [ "sku", VStr s ] -> s
                                | _ -> "?"

                            lock testSync (fun () -> admitted.Add $"admit:{sku}")
                            admit p a
            }

            let settledSerial = ref (None: ServerAnswer option)

            Async.StartWithContinuations(
                Server.serveProfiles serialHost jobs profiles clerk (batchReq sixReadsBody),
                (fun ans -> lock testSync (fun () -> settledSerial.Value <- Some ans)),
                (fun ex -> failwith $"unexpected error: {ex.Message}"),
                ignore
            )

            awaitSettled (fun () -> lock testSync (fun () -> if parked.Count = 1 then Some() else None))

            equal
                expect
                $"BatchConcurrency={serialSetting}: only first call in flight"
                1
                (lock testSync (fun () -> parked.Count))

            equal
                expect
                $"BatchConcurrency={serialSetting}: only first call admitted"
                [ "admit:SKU-1" ]
                (lock testSync (fun () -> List.ofSeq admitted))

            for step in 1..6 do
                awaitSettled (fun () -> lock testSync (fun () -> if parked.Count = 1 then Some() else None))

                equal
                    expect
                    $"BatchConcurrency={serialSetting} step {step}: one call parked"
                    1
                    (lock testSync (fun () -> parked.Count))

                let sku, finish =
                    lock testSync (fun () ->
                        let item = parked.[0]
                        parked.RemoveAt 0
                        item)

                finish (Ok { line with Sku = sku })

            let _ = awaitSettled (fun () -> lock testSync (fun () -> settledSerial.Value))

            equal
                expect
                $"BatchConcurrency={serialSetting}: peak in-flight is 1"
                1
                (lock testSync (fun () -> peakInFlight.Value))

            equal
                expect
                $"BatchConcurrency={serialSetting}: strict serial start/end trace"
                [
                    for i in 1..6 do
                        $"start:SKU-{i}"
                        $"end:SKU-{i}"
                ]
                (lock testSync (fun () -> List.ofSeq trace))

    case
        "WritesHost and unresolved batch items act as strict serial barriers between concurrent read spans, and alone methods still run"
    <| fun expect ->
        let testSync = obj ()
        let events = ResizeArray<string>()
        let activeReads = ref 0
        let activeWrites = ref 0
        let overlapFaults = ResizeArray<string>()
        let storeVersion = ref 0

        let parkedReads = ResizeArray<string * (int -> unit)>()
        let parkedWrites = ResizeArray<string * (unit -> unit)>()

        let barrierImpl: Inventory.Server<string> = {
            implementation with
                get =
                    fun _ args ->
                        lock testSync (fun () ->
                            if activeWrites.Value > 0 then
                                overlapFaults.Add $"read {args.Sku} started while write active"

                            activeReads.Value <- activeReads.Value + 1
                            events.Add $"start:{args.Sku}")

                        Async.FromContinuations(fun (resume, _, _) ->
                            lock testSync (fun () ->
                                parkedReads.Add(
                                    args.Sku,
                                    fun observedVersion ->
                                        lock testSync (fun () ->
                                            activeReads.Value <- activeReads.Value - 1
                                            events.Add $"end:{args.Sku}")

                                        resume (
                                            Ok {
                                                line with
                                                    Sku = args.Sku
                                                    OnHand = observedVersion
                                            }
                                        )
                                )))
                put =
                    fun _ args ->
                        let tag = args.Note |> Option.defaultValue "W"

                        lock testSync (fun () ->
                            if activeReads.Value > 0 || activeWrites.Value > 0 then
                                overlapFaults.Add
                                    $"write {tag} started with activeReads={activeReads.Value}, activeWrites={activeWrites.Value}"

                            activeWrites.Value <- activeWrites.Value + 1
                            events.Add $"start:{tag}")

                        Async.FromContinuations(fun (resume, _, _) ->
                            lock testSync (fun () ->
                                parkedWrites.Add(
                                    tag,
                                    fun () ->
                                        lock testSync (fun () ->
                                            storeVersion.Value <- storeVersion.Value + 10
                                            activeWrites.Value <- activeWrites.Value - 1
                                            events.Add $"end:{tag}")

                                        resume (Ok())
                                )))
                reserve =
                    fun caller args ->
                        let tag = args.Sku

                        lock testSync (fun () ->
                            if activeReads.Value > 0 || activeWrites.Value > 0 then
                                overlapFaults.Add
                                    $"write {tag} started with activeReads={activeReads.Value}, activeWrites={activeWrites.Value}"

                            activeWrites.Value <- activeWrites.Value + 1
                            events.Add $"start:{tag}")

                        Async.FromContinuations(fun (resume, _, _) ->
                            lock testSync (fun () ->
                                parkedWrites.Add(
                                    tag,
                                    fun () ->
                                        lock testSync (fun () ->
                                            storeVersion.Value <- storeVersion.Value + 100
                                            activeWrites.Value <- activeWrites.Value - 1
                                            events.Add $"end:{tag}")

                                        resume (
                                            Ok {
                                                Reference = $"ref-{caller}"
                                                Sku = args.Sku
                                                Quantity = args.Quantity
                                                HeldUntil = heldUntil
                                            }
                                        )
                                )))
        }

        // Mark `count` as `Alone = true` to verify section 11.8 continues to serve `alone` methods inside `$batch`.
        let aloneCountEntry: DispatchEntry<string> =
            let raw =
                Inventory.entries barrierImpl
                |> List.find (fun e -> MethodDescriptor.name e.Method = "Inventory.count")

            {
                raw with
                    Method = { raw.Method with Alone = true }
            }

        let entries =
            (Inventory.entries barrierImpl
             |> List.filter (fun e -> MethodDescriptor.name e.Method <> "Inventory.count"))
            @ [ aloneCountEntry ]

        let profiles =
            match Server.registerProfiles entries [] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobStore<Principal>((fun () -> "unused"), ignore)

        let lineJson =
            JObj [
                "bins", JArr [ JStr "A1"; JStr "B2" ]
                "onHand", JInt 3
                "sku", JStr "A-1"
                "status", JStr "Available"
                "unitPrice", JStr "12.5"
            ]

        // (c) [Read1; Read2; WriteA; Read3; Read4; WriteB; Read5]
        let batchBody =
            match
                Batch.write [
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "Read1" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "Read2" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.put"
                        Schema = 2
                        Arguments = JObj [ "line", lineJson; "note", JStr "WriteA" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "Read3" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "Read4" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.reserve"
                        Schema = 2
                        Arguments = JObj [ "quantity", JInt 2; "sku", JStr "WriteB" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "Read5" ]
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let req: ServerRequest = {
            Method = "POST"
            Route = Batch.Route
            Headers = [ "Content-Type", "application/json" ]
            Body = batchBody
        }

        let settled = ref (None: ServerAnswer option)

        Async.StartWithContinuations(
            Server.serveProfiles host jobs profiles clerk req,
            (fun ans -> lock testSync (fun () -> settled.Value <- Some ans)),
            (fun ex -> failwith $"unexpected error: {ex.Message}"),
            ignore
        )

        // Span 1: Read1 & Read2 overlap; WriteA has not started.
        awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 2 then Some() else None))

        equal
            expect
            "Read1 and Read2 overlap before WriteA"
            [ "Read1"; "Read2" ]
            (lock testSync (fun () -> [ for s, _ in parkedReads -> s ]))

        equal expect "WriteA has not started while Read1 and Read2 run" 0 (lock testSync (fun () -> parkedWrites.Count))

        // Complete Read2 first; WriteA still must not start until Read1 completes too.
        let finishR1, finishR2, v0 =
            lock testSync (fun () ->
                let _, f1 = parkedReads.[0]
                let _, f2 = parkedReads.[1]
                parkedReads.Clear()
                f1, f2, storeVersion.Value)

        finishR2 v0
        equal expect "WriteA waits until Read1 also finishes" 0 (lock testSync (fun () -> parkedWrites.Count))
        finishR1 v0

        // Barrier 1: WriteA now in flight alone; Read3 & Read4 have not started.
        awaitSettled (fun () -> lock testSync (fun () -> if parkedWrites.Count = 1 then Some() else None))

        equal
            expect
            "WriteA starts alone after Read1 and Read2 finish"
            [ "WriteA" ]
            (lock testSync (fun () -> [ for w, _ in parkedWrites -> w ]))

        equal expect "Read3 and Read4 wait for WriteA" 0 (lock testSync (fun () -> parkedReads.Count))

        let finishWA =
            lock testSync (fun () ->
                let _, f = parkedWrites.[0]
                parkedWrites.Clear()
                f)

        finishWA ()

        // Span 2: Read3 & Read4 now overlap concurrently; WriteB has not started.
        awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 2 then Some() else None))

        equal
            expect
            "Read3 and Read4 overlap after WriteA completes"
            [ "Read3"; "Read4" ]
            (lock testSync (fun () -> [ for s, _ in parkedReads -> s ]))

        equal expect "WriteB waits for Read3 and Read4" 0 (lock testSync (fun () -> parkedWrites.Count))

        let finishR3, finishR4, v1 =
            lock testSync (fun () ->
                let _, f3 = parkedReads.[0]
                let _, f4 = parkedReads.[1]
                parkedReads.Clear()
                f3, f4, storeVersion.Value)

        finishR4 v1
        equal expect "WriteB still waits while Read3 is in flight" 0 (lock testSync (fun () -> parkedWrites.Count))
        finishR3 v1

        // Barrier 2: WriteB now in flight alone; Read5 has not started.
        awaitSettled (fun () -> lock testSync (fun () -> if parkedWrites.Count = 1 then Some() else None))

        equal
            expect
            "WriteB starts alone after Read3 and Read4 finish"
            [ "WriteB" ]
            (lock testSync (fun () -> [ for w, _ in parkedWrites -> w ]))

        equal expect "Read5 waits for WriteB" 0 (lock testSync (fun () -> parkedReads.Count))

        let finishWB =
            lock testSync (fun () ->
                let _, f = parkedWrites.[0]
                parkedWrites.Clear()
                f)

        finishWB ()

        // Span 3: Read5 starts after WriteB completes.
        awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 1 then Some() else None))

        equal
            expect
            "Read5 starts after WriteB completes"
            [ "Read5" ]
            (lock testSync (fun () -> [ for s, _ in parkedReads -> s ]))

        let finishR5, v2 =
            lock testSync (fun () ->
                let _, f5 = parkedReads.[0]
                parkedReads.Clear()
                f5, storeVersion.Value)

        finishR5 v2

        let settledAnswer = awaitSettled (fun () -> lock testSync (fun () -> settled.Value))

        equal
            expect
            "no read/write or write/write overlap occurred"
            []
            (lock testSync (fun () -> List.ofSeq overlapFaults))

        equal
            expect
            "barriered event order"
            [
                "start:Read1"
                "start:Read2"
                "end:Read2"
                "end:Read1"
                "start:WriteA"
                "end:WriteA"
                "start:Read3"
                "start:Read4"
                "end:Read4"
                "end:Read3"
                "start:WriteB"
                "end:WriteB"
                "start:Read5"
                "end:Read5"
            ]
            (lock testSync (fun () -> List.ofSeq events))

        let expectedMethods = [
            Inventory.Methods.get.Method
            Inventory.Methods.get.Method
            Inventory.Methods.put.Method
            Inventory.Methods.get.Method
            Inventory.Methods.get.Method
            Inventory.Methods.reserve.Method
            Inventory.Methods.get.Method
        ]

        match settledAnswer with
        | ServerAnswer.Reply reply ->
            equal expect "barriered batch status" 200 reply.Status

            match reply.Body |> Option.map (Batch.outcomes expectedMethods) with
            | Some(Ok [ Ok(Some r1); Ok(Some r2); Ok None; Ok(Some r3); Ok(Some r4); Ok(Some wb); Ok(Some r5) ]) ->
                expect "Read1 saw version 0" (r1.Contains "\"onHand\":0")
                expect "Read2 saw version 0" (r2.Contains "\"onHand\":0")
                expect "Read3 saw WriteA's version 10" (r3.Contains "\"onHand\":10")
                expect "Read4 saw WriteA's version 10" (r4.Contains "\"onHand\":10")
                expect "WriteB answered reservation" (wb.Contains "\"reference\":\"ref-clerk\"")
                expect "Read5 saw WriteB's version 110" (r5.Contains "\"onHand\":110")
            | other -> expect (sprintf "unexpected barriered batch outcomes: %A" other) false
        | other -> expect (sprintf "expected settled barriered reply, got %A" other) false

        // Unresolved method acts as a serial barrier, and an `alone` method is still served per section 11.8.
        lock testSync (fun () -> parkedReads.Clear())

        let unresolvedAndAloneBody =
            match
                Batch.write [
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "BeforeUnknown" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.noSuchMethod"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                    {
                        Method = "Inventory.count"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "AfterUnknown" ]
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let settledMixed = ref (None: ServerAnswer option)

        Async.StartWithContinuations(
            Server.serveProfiles host jobs profiles clerk {
                req with
                    Body = unresolvedAndAloneBody
            },
            (fun ans -> lock testSync (fun () -> settledMixed.Value <- Some ans)),
            (fun ex -> failwith $"unexpected error: {ex.Message}"),
            ignore
        )

        awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 1 then Some() else None))

        equal
            expect
            "read after unknown-method barrier waits until read before barrier completes"
            [ "BeforeUnknown" ]
            (lock testSync (fun () -> [ for s, _ in parkedReads -> s ]))

        for _ in 1..2 do
            awaitSettled (fun () -> lock testSync (fun () -> if parkedReads.Count = 1 then Some() else None))

            let finish =
                lock testSync (fun () ->
                    let _, f = parkedReads.[0]
                    parkedReads.RemoveAt 0
                    f)

            finish 7

        match awaitSettled (fun () -> lock testSync (fun () -> settledMixed.Value)) with
        | ServerAnswer.Reply reply ->
            let methods4 = [
                Inventory.Methods.get.Method
                Inventory.Methods.count.Method
                aloneCountEntry.Method
                Inventory.Methods.get.Method
            ]

            match reply.Body |> Option.map (Batch.outcomes methods4) with
            | Some(Ok [ Ok(Some _); Error(CallError.Refused(RefusalReason.UnknownMethod, _)); Ok(Some "7"); Ok(Some _) ]) ->
                ()
            | other -> expect (sprintf "unexpected unknown/alone outcomes: %A" other) false
        | other -> expect (sprintf "expected reply for unknown/alone batch, got %A" other) false

    case
        "an exception or internal cancellation inside one batch call isolates to that call, while outer cancellation aborts the batch"
    <| fun expect ->
        let writeRan = ref false
        let parkedSlow = ResizeArray<unit -> unit>()

        let faultImpl: Inventory.Server<string> = {
            implementation with
                get =
                    fun _ args ->
                        match args.Sku with
                        | "throw-sync" -> failwith "secret stack detail"
                        | "throw-async" -> async { return failwith "async secret detail" }
                        | "cancel-internal" ->
                            Async.FromContinuations(fun (_, _, ccont) -> ccont (System.OperationCanceledException()))
                        | "park" ->
                            Async.FromContinuations(fun (resume, _, _) -> parkedSlow.Add(fun () -> resume (Ok line)))
                        | sku -> async { return Ok { line with Sku = sku } }
                put =
                    fun _ _ -> async {
                        writeRan.Value <- true
                        return Ok()
                    }
        }

        let profiles =
            match Server.registerProfiles (Inventory.entries faultImpl) [] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobStore<Principal>((fun () -> "unused"), ignore)

        let throwingAdmitHost: ServerHost<Principal, string> = {
            host with
                BatchConcurrency = 8
                Admit =
                    fun p a ->
                        match a.Arguments with
                        | [ "sku", VStr "throw-admit" ] -> failwith "admit secret failure"
                        | _ -> admit p a
        }

        let lineJson =
            JObj [
                "bins", JArr [ JStr "A1"; JStr "B2" ]
                "onHand", JInt 3
                "sku", JStr "A-1"
                "status", JStr "Available"
                "unitPrice", JStr "12.5"
            ]

        let body =
            match
                Batch.write [
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "ok-1" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "throw-sync" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "cancel-internal" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "throw-async" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "throw-admit" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.put"
                        Schema = 2
                        Arguments = JObj [ "line", lineJson ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "ok-2" ]
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let req: ServerRequest = {
            Method = "POST"
            Route = Batch.Route
            Headers = [ "Content-Type", "application/json" ]
            Body = body
        }

        match now (Server.serveProfiles throwingAdmitHost jobs profiles clerk req) with
        | ServerAnswer.Reply reply ->
            equal expect "faulted batch status is still 200 per section 11.5" 200 reply.Status
            equal expect "subsequent write still ran" true writeRan.Value

            let methods = [
                Inventory.Methods.get.Method
                Inventory.Methods.get.Method
                Inventory.Methods.get.Method
                Inventory.Methods.get.Method
                Inventory.Methods.get.Method
                Inventory.Methods.put.Method
                Inventory.Methods.get.Method
            ]

            let systemFail = Error(CallError.Rejected(Category.System, "the host failed"))

            match reply.Body |> Option.map (Batch.outcomes methods) with
            | Some(Ok [ Ok(Some r1); f1; c1; f2; f3; Ok None; Ok(Some r2) ]) ->
                expect "ok-1 succeeded" (r1.Contains "\"sku\":\"ok-1\"")
                equal expect "sync exception mapped to system failure without text" systemFail f1
                equal expect "internal cancellation mapped to Cancelled" (Error CallError.Cancelled) c1
                equal expect "async exception mapped to system failure without text" systemFail f2
                equal expect "admit exception mapped to system failure without text" systemFail f3
                expect "ok-2 succeeded after write barrier" (r2.Contains "\"sku\":\"ok-2\"")
            | other -> expect (sprintf "unexpected outcomes for faulted batch: %A" other) false
        | ServerAnswer.Streaming _ -> expect "unexpected streaming reply" false

        // Outer request cancellation cancels the batch workflow and runs no later barrier segment.
        writeRan.Value <- false
        parkedSlow.Clear()

        let cancelBody =
            match
                Batch.write [
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "park" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "park" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.put"
                        Schema = 2
                        Arguments = JObj [ "line", lineJson ]
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        use cts = new System.Threading.CancellationTokenSource()
        let outerCancelled = ref false

        Async.StartWithContinuations(
            Server.serveProfiles host jobs profiles clerk { req with Body = cancelBody },
            (fun _ -> expect "cancelled outer request should not complete with reply" false),
            (fun ex -> expect $"cancelled outer request should not fail with {ex.Message}" false),
            (fun _ -> outerCancelled.Value <- true),
            cts.Token
        )

        cts.Cancel()

        for wake in parkedSlow do
            wake ()

        awaitSettled (fun () -> if outerCancelled.Value then Some() else None)
        equal expect "outer cancellation invoked cancellation continuation" true outerCancelled.Value
        equal expect "write barrier after cancelled span never ran" false writeRan.Value

    case "Envelope.tryToJson, Server.errorReply, and batch error replies validate and render directly without reparsing"
    <| fun expect ->
        let validErrors = [
            CallError.Refused(RefusalReason.UnknownMethod, "no method")
            CallError.Refused(RefusalReason.Policy, "blocked \U0001F600")
            CallError.Decode(
                DecodeSubject.Arguments,
                [
                    {
                        DecodeError.make DecodeCode.WrongKind "string" "int" with
                            Path = [ PathSegment.Key "sku"; PathSegment.Index 0 ]
                    }
                ]
            )
            CallError.Rejected(Category.RateLimit 15, "slow down")
            CallError.Rejected(Category.NotFound, "missing")
            CallError.Transport("upstream failed", Some 502)
            CallError.Transport("no response", None)
            CallError.VersionUnsupported(Some 3, [ 1; 2 ])
            CallError.VersionUnsupported(None, [ 1; 2 ])
            CallError.Cancelled
            CallError.Declined "out of stock \U0001F4E6"
        ]

        for valid in validErrors do
            equal expect $"tryToJson accepts {valid}" (Ok(Envelope.toJson valid)) (Envelope.tryToJson valid)

            equal
                expect
                $"write round-trips {valid}"
                (Ok valid)
                (Envelope.write valid
                 |> Result.bind (Envelope.read >> Result.mapError DecodeError.render))

        let rateReply =
            Server.errorReply (CallError.Rejected(Category.RateLimit 12, "wait"))

        equal expect "rate-limit status" 429 rateReply.Status
        equal expect "rate-limit Retry-After header" [ "12" ] (field "Retry-After" rateReply)
        equal expect "rate-limit envelope" (Ok(CallError.Rejected(Category.RateLimit 12, "wait"))) (envelope rateReply)

        let loneHigh = string (char 0xD800)
        let loneLow = string (char 0xDC00)
        let reversedPair = loneLow + loneHigh

        let invalidErrors = [
            CallError.Declined loneHigh
            CallError.Refused(RefusalReason.Policy, "prefix" + loneLow)
            CallError.Rejected(Category.User, reversedPair)
            CallError.Rejected(Category.RateLimit 0, "zero")
            CallError.Rejected(Category.RateLimit -3, "negative")
            CallError.Transport("bad low status", Some 99)
            CallError.Transport("bad high status", Some 600)
            CallError.VersionUnsupported(None, [])
            CallError.VersionUnsupported(Some 0, [ 1 ])
            CallError.VersionUnsupported(None, [ 0; 1 ])
            CallError.VersionUnsupported(None, [ 2; 2 ])
            CallError.VersionUnsupported(None, [ 2; 1 ])
            CallError.Decode(DecodeSubject.Arguments, [])
            CallError.Decode(
                DecodeSubject.Arguments,
                [
                    {
                        DecodeError.make DecodeCode.OutOfRange "ok" "bad" with
                            Path = [ PathSegment.Index -1 ]
                    }
                ]
            )
            CallError.Decode(
                DecodeSubject.Arguments,
                [ DecodeError.make DecodeCode.OutOfRange ("bad" + loneHigh) "ok" ]
            )
            CallError.Decode(
                DecodeSubject.Arguments,
                [
                    {
                        DecodeError.make DecodeCode.OutOfRange "ok" "ok" with
                            Path = [ PathSegment.Key("k" + loneLow) ]
                    }
                ]
            )
        ]

        for bad in invalidErrors do
            expect $"tryToJson refuses {bad}" (Result.isError (Envelope.tryToJson bad))
            expect $"write refuses {bad}" (Result.isError (Envelope.write bad))
            expect $"Batch.writeReplies refuses {bad}" (Result.isError (Batch.writeReplies [ Error bad ]))

            let fallbackReply = Server.errorReply bad
            equal expect $"errorReply fallback status for {bad}" 500 fallbackReply.Status

            equal
                expect
                $"errorReply fallback body for {bad}"
                (Ok(CallError.Rejected(Category.System, "")))
                (envelope fallbackReply)

        // Inside Server.batch, an unsendable CallError returned by a handler degrades to a system rejection while valid errors render directly.
        let unsendableImpl: Inventory.Server<string> = {
            implementation with
                get =
                    fun _ args -> async {
                        return
                            if args.Sku = "unsendable" then
                                Error(CallError.Declined loneHigh)
                            else
                                Error(CallError.Declined $"clean-{args.Sku}")
                    }
        }

        let profiles =
            match Server.registerProfiles (Inventory.entries unsendableImpl) [] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobStore<Principal>((fun () -> "unused"), ignore)

        let batchBody =
            match
                Batch.write [
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "unsendable" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "valid" ]
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let batchReq: ServerRequest = {
            Method = "POST"
            Route = Batch.Route
            Headers = [ "Content-Type", "application/json" ]
            Body = batchBody
        }

        match now (Server.serveProfiles host jobs profiles clerk batchReq) with
        | ServerAnswer.Reply reply ->
            equal expect "batch with unsendable error status" 200 reply.Status

            match
                reply.Body
                |> Option.map (Batch.outcomes [ Inventory.Methods.get.Method; Inventory.Methods.get.Method ])
            with
            | Some(Ok outcomes) ->
                equal
                    expect
                    "unsendable batch error becomes system fallback while sibling error renders intact"
                    [
                        Error(CallError.Rejected(Category.System, ""))
                        Error(CallError.Declined "clean-valid")
                    ]
                    outcomes
            | other -> expect (sprintf "unexpected batch error outcomes: %A" other) false
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false
]

#if FABLE_COMPILER
let private threadedCases: Case list = []
#else
let private threadedCases: Case list = [
    case "woken watch continuations run outside JobStore and HeldJob locks"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let beginWork = ref ignore

        let jobs =
            JobStore<Principal>((fun () -> "job-lockfree-1"), (fun s -> beginWork.Value <- s))

        let entry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run = fun _ _ -> Async.FromContinuations(fun _ -> ())
                    }
        }

        let profiles =
            match Server.registerProfiles [] [ entry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let _ =
            now (Server.serveProfiles host jobs profiles clerk (request "Inventory/export" "{}"))

        let watchReq: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes """{"handle":"job-lockfree-1"}"""
        }

        match now (Server.serveProfiles host jobs profiles clerk watchReq) with
        | ServerAnswer.Streaming reply ->
            let reenteredFromOtherThread = ref 0
            let finished = ref false

            Async.StartWithContinuations(
                reply.Body(fun _ -> async {
                    // When woken by Move, Progress or Forget, block on a second thread calling back into JobStore: any
                    // lock still held during resume would deadlock here.
                    let probe =
                        System.Threading.Tasks.Task.Run(fun () ->
                            let _ = jobs.Find(clerk, "job-lockfree-1")
                            System.Threading.Interlocked.Increment reenteredFromOtherThread |> ignore)

                    let ok = probe.Wait(System.TimeSpan.FromSeconds 2.0)
                    expect "second thread entered JobStore while watcher continuation ran" ok
                    return true
                }),
                (fun () -> finished.Value <- true),
                ignore,
                ignore
            )

            awaitSettled (fun () -> if reenteredFromOtherThread.Value >= 1 then Some() else None)
            beginWork.Value()
            awaitSettled (fun () -> if reenteredFromOtherThread.Value >= 2 then Some() else None)
            jobs.Progress("job-lockfree-1", 0.5)
            awaitSettled (fun () -> if reenteredFromOtherThread.Value >= 3 then Some() else None)
            jobs.Forget "job-lockfree-1"
            awaitSettled (fun () -> if finished.Value then Some() else None)

            expect "callback ran on initial, running, progress and forget frames" (reenteredFromOtherThread.Value >= 4)
        | ServerAnswer.Reply r -> expect $"expected streaming watch, got {r.Status}" false

    case "watch and work on two threads lose no terminal state and keep states in order"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let mutable lostOrHung = 0

        let rankOf (s: JobState<string option>) : int =
            match s with
            | JobState.Queued -> 0
            | JobState.Running None -> 1
            | JobState.Running(Some p) when p < 0.5 -> 2
            | JobState.Running(Some _) -> 3
            | JobState.Succeeded _ -> 4
            | JobState.Failed _ -> 4

        for i in 1..500 do
            if lostOrHung = 0 then
                let handle = $"job-race-{i}"
                let beginWork = ref ignore
                let jobs = JobStore<Principal>((fun () -> handle), (fun s -> beginWork.Value <- s))

                let entry: JobEntry<string> = {
                    Method = d
                    Read =
                        fun _ ->
                            Ok {
                                Arguments = []
                                Run =
                                    fun _ report -> async {
                                        System.Threading.Thread.SpinWait 100
                                        report 0.25
                                        System.Threading.Thread.SpinWait 100
                                        report 0.75
                                        System.Threading.Thread.SpinWait 100
                                        return Ok(Some "\"AQID\"")
                                    }
                            }
                }

                let profiles =
                    match Server.registerProfiles [] [ entry ] [] with
                    | Ok t -> t
                    | Error e -> failwithf "%A" e

                let _ =
                    now (Server.serveProfiles host jobs profiles clerk (request "Inventory/export" "{}"))

                let watchReq: ServerRequest = {
                    Method = "POST"
                    Route = Job.WatchRoute
                    Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
                    Body = Hash.utf8Bytes $"""{{"handle":"{handle}"}}"""
                }

                match now (Server.serveProfiles host jobs profiles clerk watchReq) with
                | ServerAnswer.Streaming reply ->
                    use gate = new System.Threading.ManualResetEventSlim(false)
                    let chunks = ResizeArray<byte[]>()

                    let watcher =
                        System.Threading.Tasks.Task.Run(fun () ->
                            gate.Wait()

                            Async.RunSynchronously(
                                reply.Body(fun bytes -> async {
                                    chunks.Add bytes
                                    System.Threading.Thread.SpinWait 150
                                    return true
                                })
                            ))

                    let worker =
                        System.Threading.Tasks.Task.Run(fun () ->
                            gate.Wait()
                            beginWork.Value())

                    gate.Set()

                    let completed =
                        System.Threading.Tasks.Task.WaitAll([| watcher; worker |], System.TimeSpan.FromSeconds 3.0)

                    if not completed then
                        lostOrHung <- i
                    else
                        match Stream.read (Job.ofJson d) (Array.concat chunks) with
                        | Error e ->
                            expect $"run {i}: invalid watch stream: {e}" false
                            lostOrHung <- i
                        | Ok frames ->
                            let states =
                                frames
                                |> List.choose (fun f ->
                                    match f with
                                    | Frame.Item j -> Some j.State
                                    | _ -> None)

                            let ranks = states |> List.map rankOf
                            let monotonic = (ranks, List.sort ranks) ||> (=)
                            let uniqueRanks = (ranks |> List.distinct |> List.length) = ranks.Length
                            let endsSucceeded = List.tryLast states = Some(JobState.Succeeded(Some "\"AQID\""))
                            let endsFrame = List.tryLast frames = Some Frame.End

                            if not (monotonic && uniqueRanks && endsSucceeded && endsFrame) then
                                expect (sprintf "run %d: unexpected watch frames %A" i frames) false

                                lostOrHung <- i
                | ServerAnswer.Reply r -> failwithf "unexpected reply %d" r.Status

        equal expect "every two-thread watch saw ordered states and ended at the terminal frame" 0 lostOrHung

    case "concurrent Start, Forget and Held across threads are safe"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let next = ref 0

        let jobs =
            JobStore<Principal>(
                (fun () ->
                    next.Value <- next.Value + 1
                    $"job-mt-{next.Value}"),
                ignore
            )

        let entry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run = fun _ _ -> Async.FromContinuations(fun _ -> ())
                    }
        }

        let profiles =
            match Server.registerProfiles [] [ entry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let kept = System.Collections.Concurrent.ConcurrentBag<string>()
        let forgotten = System.Collections.Concurrent.ConcurrentBag<string>()
        use gate = new System.Threading.ManualResetEventSlim(false)

        let writer =
            System.Threading.Tasks.Task.Run(fun () ->
                gate.Wait()

                for i in 1..2000 do
                    match jobs.Start(clerk, d, fun _ -> async { return Ok(Some "\"AQID\"") }) with
                    | Ok job ->
                        if i % 2 = 0 then
                            jobs.Forget job.Handle
                            forgotten.Add job.Handle
                        else
                            kept.Add job.Handle
                    | Error e -> failwith e)

        let watcherAndWriter =
            System.Threading.Tasks.Task.Run(fun () ->
                gate.Wait()

                for i in 1..2000 do
                    let probeHandle = $"job-mt-{i}"
                    let _ = jobs.Find(clerk, probeHandle)

                    let watchReq: ServerRequest = {
                        Method = "POST"
                        Route = Job.WatchRoute
                        Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
                        Body = Hash.utf8Bytes $"""{{"handle":"{probeHandle}"}}"""
                    }

                    let _ = now (Server.serveProfiles host jobs profiles clerk watchReq)

                    match jobs.Start(clerk, d, fun _ -> async { return Ok(Some "\"AQID\"") }) with
                    | Ok job ->
                        if i % 3 = 0 then
                            jobs.Forget job.Handle
                            forgotten.Add job.Handle
                        else
                            kept.Add job.Handle
                    | Error e -> failwith e)

        gate.Set()

        let done' =
            System.Threading.Tasks.Task.WaitAll([| writer; watcherAndWriter |], System.TimeSpan.FromSeconds 15.0)

        equal expect "concurrent Start, Forget and Held finished in time" true done'
        writer.GetAwaiter().GetResult()
        watcherAndWriter.GetAwaiter().GetResult()

        for h in kept do
            expect $"retained handle {h} is present" (Option.isSome (jobs.Find(clerk, h)))

        for h in forgotten do
            expect $"forgotten handle {h} is absent" (Option.isNone (jobs.Find(clerk, h)))

    case
        "multi-threaded ReadsHost batch calls overlap on the .NET ThreadPool up to BatchConcurrency and bound peak concurrency"
    <| fun expect ->
        use latch6 = new System.Threading.CountdownEvent(6)
        let active = ref 0
        let maxActive = ref 0

        let threadedImpl: Inventory.Server<string> = {
            implementation with
                get =
                    fun _ args ->
                        match args.Sku with
                        | "async-cancel" ->
                            Async.FromContinuations(fun (_, _, ccont) -> ccont (System.OperationCanceledException()))
                        | "task-cancel" ->
                            use localCts = new System.Threading.CancellationTokenSource()
                            localCts.Cancel()

                            async {
                                do! Async.AwaitTask(System.Threading.Tasks.Task.FromCanceled localCts.Token)
                                return Ok line
                            }
                        | sku when sku.StartsWith "L6-" ->
                            let idx = int (sku.Substring 3)

                            Async.AwaitTask(
                                System.Threading.Tasks.Task.Run<Result<Types.StockLine, CallError>>(fun () ->
                                    latch6.Signal() |> ignore

                                    if not (latch6.Wait(System.TimeSpan.FromSeconds 2.0)) then
                                        Error(
                                            CallError.Declined "timed out waiting for 6 concurrent ReadsHost threads"
                                        )
                                    else
                                        // Stagger completion so higher indices finish earlier on the thread pool.
                                        System.Threading.Thread.SpinWait((6 - idx) * 500)
                                        Ok { line with Sku = sku; OnHand = idx })
                            )
                        | sku ->
                            Async.AwaitTask(
                                System.Threading.Tasks.Task.Run<Result<Types.StockLine, CallError>>(fun () ->
                                    let nowActive = System.Threading.Interlocked.Increment active

                                    let mutable prev = maxActive.Value

                                    while nowActive > prev
                                          && System.Threading.Interlocked.CompareExchange(maxActive, nowActive, prev)
                                             <> prev do
                                        prev <- maxActive.Value

                                    System.Threading.Thread.Sleep 15
                                    System.Threading.Interlocked.Decrement active |> ignore
                                    Ok { line with Sku = sku })
                            )
        }

        let profiles =
            match Server.registerProfiles (Inventory.entries threadedImpl) [] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobStore<Principal>((fun () -> "unused"), ignore)

        let sixBody =
            match
                Batch.write [
                    for i in 1..6 ->
                        {
                            Method = "Inventory.get"
                            Schema = 2
                            Arguments = JObj [ "sku", JStr $"L6-{i}" ]
                            Key = None
                        }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let req6: ServerRequest = {
            Method = "POST"
            Route = Batch.Route
            Headers = [ "Content-Type", "application/json" ]
            Body = sixBody
        }

        match Async.RunSynchronously(Server.serveProfiles host jobs profiles clerk req6) with
        | ServerAnswer.Reply reply ->
            equal expect "6-thread latch batch status" 200 reply.Status

            match
                reply.Body
                |> Option.map (Batch.outcomes (List.replicate 6 Inventory.Methods.get.Method))
            with
            | Some(Ok outcomes) ->
                let readLine = (Inventory.Calls.get { Sku = "x" }).Read

                let skus =
                    outcomes
                    |> List.map (fun o ->
                        match o with
                        | Ok text -> readLine text |> Result.map (fun l -> l.Sku, l.OnHand)
                        | Error e -> Error e)

                equal
                    expect
                    "all 6 threadpool ReadsHost calls overlapped past CountdownEvent(6) and returned in request order"
                    [ for i in 1..6 -> Ok($"L6-{i}", i) ]
                    skus
            | other -> expect (sprintf "unexpected 6-thread outcomes: %A" other) false
        | ServerAnswer.Streaming _ -> expect "unexpected streaming reply" false

        // 12 calls with BatchConcurrency = 4 and one internally cancelled Task: peak concurrency <= 4 and cancelled task isolated.
        let cappedHost = ServerHost.withBatchConcurrency 4 host

        let twelveBody =
            match
                Batch.write [
                    for i in 1..12 ->
                        let sku =
                            if i = 5 then "task-cancel"
                            elif i = 9 then "async-cancel"
                            else $"CAP-{i}"

                        {
                            Method = "Inventory.get"
                            Schema = 2
                            Arguments = JObj [ "sku", JStr sku ]
                            Key = None
                        }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        match
            Async.RunSynchronously(Server.serveProfiles cappedHost jobs profiles clerk { req6 with Body = twelveBody })
        with
        | ServerAnswer.Reply reply ->
            equal expect "12-call capped batch status" 200 reply.Status

            expect
                $"peak active threads ({maxActive.Value}) respected cap 4"
                (maxActive.Value >= 2 && maxActive.Value <= 4)

            match
                reply.Body
                |> Option.map (Batch.outcomes (List.replicate 12 Inventory.Methods.get.Method))
            with
            | Some(Ok outcomes) ->
                equal expect "12 outcomes returned" 12 outcomes.Length

                equal
                    expect
                    "slot 5 isolated faulted Task.FromCanceled as system failure matching Server.serve"
                    (Error(CallError.Rejected(Category.System, "the host failed")))
                    outcomes.[4]

                equal
                    expect
                    "slot 9 isolated internal async cancellation as CallError.Cancelled"
                    (Error CallError.Cancelled)
                    outcomes.[8]

                for idx in [ 0; 1; 2; 3; 5; 6; 7; 9; 10; 11 ] do
                    expect $"slot {idx + 1} succeeded" (Result.isOk outcomes.[idx])
            | other -> expect (sprintf "unexpected 12-call outcomes: %A" other) false
        | ServerAnswer.Streaming _ -> expect "unexpected streaming reply" false
]
#endif

let cases: Case list = sharedCases @ threadedCases
