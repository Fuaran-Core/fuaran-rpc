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
]
#endif

let cases: Case list = sharedCases @ threadedCases
