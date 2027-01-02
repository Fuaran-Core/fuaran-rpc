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

[<Sealed; NoEquality; NoComparison>]
type private NoEqualityPrincipal(authenticated: bool, subjectId: string, requestId: int, holds: string list) =
    member _.Authenticated = authenticated
    member _.SubjectId = subjectId
    member _.RequestId = requestId
    member _.Holds = holds

[<Sealed>]
type private ReferencePrincipal(authenticated: bool, subjectId: string, holds: string list) =
    member _.Authenticated = authenticated
    member _.SubjectId = subjectId
    member _.Holds = holds

let private findJobFor (jobs: JobStore<'Principal>) (owner: 'Principal) (handle: string) : Job<string option> option =
    match now (jobs.Read handle) with
    | Ok(Some record) when record.Owner = owner -> Some(JobRecord.toJob record)
    | _ -> None

let private progressJob (jobs: JobStore<'Principal>) (handle: string) (progress: float) : unit =
    match now (jobs.Read handle) with
    | Ok(Some record) ->
        let _ = now (jobs.Move handle record.Snapshot (JobState.Running(Some progress)))
        ()
    | _ -> ()

let private completeJob
    (jobs: JobStore<'Principal>)
    (handle: string)
    (outcome: Result<string option, CallError>)
    : unit =
    let terminal =
        match outcome with
        | Ok result -> JobState.Succeeded result
        | Error err -> JobState.Failed err

    match now (jobs.Read handle) with
    | Ok(Some record) ->
        let _ = now (jobs.Move handle record.Snapshot terminal)
        ()
    | _ -> ()

let private startJobOnPort
    (schedule: (unit -> unit) -> unit)
    (jobs: JobStore<'Principal>)
    (owner: 'Principal)
    (d: MethodDescriptor)
    (work: (float -> unit) -> Async<Result<string option, CallError>>)
    : Result<Job<string option>, string> =
    match now (jobs.Start owner (MethodDescriptor.name d)) with
    | Error reason -> Error reason
    | Ok started ->
        let current = ref started.Snapshot

        let report (p: float) =
            if p >= 0.0 && p <= 1.0 then
                let p = if p = 0.0 then 0.0 else p
                let next = JobState.Running(Some p)

                match current.Value.State with
                | JobState.Running _ when next <> current.Value.State ->
                    match now (jobs.Move started.Handle current.Value next) with
                    | Ok moved -> current.Value <- moved
                    | Error _ -> ()
                | _ -> ()

        schedule (fun () ->
            Async.StartImmediate(
                async {
                    let! entered = jobs.Move started.Handle current.Value (JobState.Running None)

                    match entered with
                    | Error _ -> ()
                    | Ok runningSnap ->
                        current.Value <- runningSnap
                        let! outcome = work report

                        let terminal =
                            match outcome with
                            | Ok result -> JobState.Succeeded result
                            | Error err -> JobState.Failed err

                        let! finished = jobs.Move started.Handle current.Value terminal

                        match finished with
                        | Ok doneSnap -> current.Value <- doneSnap
                        | Error _ -> ()
                }
            ))

        Ok {
            Handle = started.Handle
            State = current.Value.State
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
                        match admission.Kind with
                        | AdmissionKind.Call call ->
                            seen.Value <-
                                Some(
                                    principal.Name,
                                    MethodDescriptor.name admission.Method,
                                    call.Version,
                                    call.Arguments
                                )
                        | AdmissionKind.Watch _ -> ()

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
            JobMemory.store<Principal> (fun () ->
                next.Value <- next.Value + 1
                $"job-{next.Value}")

        let control1 = ref ((ignore: float -> unit), (ignore: unit -> unit))
        let control2 = ref ((ignore: float -> unit), (ignore: unit -> unit))

        let work (slot: ((float -> unit) * (unit -> unit)) ref) (report: float -> unit) =
            Async.FromContinuations(fun (resume, _, _) ->
                slot.Value <- (report, fun () -> resume (Ok(Some "\"AQID\""))))

        let slots = [| control1; control2 |]
        let slotIdx = ref 0

        let entry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun _ report ->
                                let idx = slotIdx.Value
                                slotIdx.Value <- idx + 1
                                work slots.[idx] report
                    }
        }

        let profiles =
            match Server.registerProfiles [] [ entry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let scheduledHost = host |> ServerHost.withScheduleJob scheduled.Add

        let startViaServer () =
            match now (Server.serveProfiles scheduledHost jobs profiles clerk (request "Inventory/export" "{}")) with
            | ServerAnswer.Reply r when r.Status = Job.Accepted ->
                Job.read d (defaultArg r.Body "") |> Result.mapError (sprintf "%A")
            | other -> Error(sprintf "unexpected start answer: %A" other)

        match startViaServer (), startViaServer () with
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
                (findJobFor jobs clerk j1.Handle |> Option.map _.State)

            report1 0.25
            report2 0.75

            equal
                expect
                "first job keeps its own progress"
                (Some(JobState.Running(Some 0.25)))
                (findJobFor jobs clerk j1.Handle |> Option.map _.State)

            equal
                expect
                "second job keeps its own progress"
                (Some(JobState.Running(Some 0.75)))
                (findJobFor jobs clerk j2.Handle |> Option.map _.State)

            report1 0.5
            finish1 ()

            let settledFirst =
                awaitSettled (fun () ->
                    match findJobFor jobs clerk j1.Handle with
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
                (findJobFor jobs clerk j1.Handle |> Option.map _.State)

            equal
                expect
                "second job unaffected by first completing"
                (Some(JobState.Running(Some 0.75)))
                (findJobFor jobs clerk j2.Handle |> Option.map _.State)

            finish2 ()
        | other -> expect (sprintf "jobs did not start: %A" other) false

    case "cancelling an in-flight watch removes its waiter while the job remains parked"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let jobs = JobMemory.store<Principal> (fun () -> "job-cancel-1")
        let parkedHost = host |> ServerHost.withScheduleJob ignore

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
            now (Server.serveProfiles parkedHost jobs profiles clerk (request "Inventory/export" "{}"))

        let watchReq: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes """{"handle":"job-cancel-1"}"""
        }

        match now (Server.serveProfiles parkedHost jobs profiles clerk watchReq) with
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
                (findJobFor jobs clerk "job-cancel-1" |> Option.map _.State)

            assertCancelledWatchReclaimed expect jobs profiles watchReq

            completeJob jobs "job-cancel-1" (Ok(Some "\"AQID\""))
            equal expect "cancelled watch receives no further frame when job completes" 1 framesWritten.Value
        | ServerAnswer.Reply r -> expect $"expected streaming watch, got {r.Status}" false

    case "forgetting a job wakes an active watch cleanly instead of hanging it"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let memory = JobMemory<Principal>(fun () -> "job-forget-1")
        let jobs = memory.Store
        let parkedHost = host |> ServerHost.withScheduleJob ignore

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
            now (Server.serveProfiles parkedHost jobs profiles clerk (request "Inventory/export" "{}"))

        let watchReq: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes """{"handle":"job-forget-1"}"""
        }

        match now (Server.serveProfiles parkedHost jobs profiles clerk watchReq) with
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
            memory.Forget "job-forget-1"
            awaitSettled (fun () -> if finished.Value then Some() else None)
            equal expect "watch woke and ended when job was forgotten" true finished.Value
            equal expect "forgotten handle is no longer found" None (findJobFor jobs clerk "job-forget-1")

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

        let jobs = JobMemory.store<Principal> (fun () -> "unused")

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
        let host6 =
            ServerHost.defaults BodyLimit.Unbounded admit
            |> ServerHost.withBatchConcurrency 6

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
                                match a.Kind with
                                | AdmissionKind.Call { Arguments = [ "sku", VStr s ] } -> s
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

        let jobs = JobMemory.store<Principal> (fun () -> "unused")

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

        let jobs = JobMemory.store<Principal> (fun () -> "unused")

        let throwingAdmitHost: ServerHost<Principal, string> = {
            host with
                BatchConcurrency = 8
                Admit =
                    fun p a ->
                        match a.Kind with
                        | AdmissionKind.Call {
                                                 Arguments = [ "sku", VStr "throw-admit" ]
                                             } -> failwith "admit secret failure"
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

        let jobs = JobMemory.store<Principal> (fun () -> "unused")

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

    case
        "a recording host answers a repeated keyed call once with byte-identical replies across JSON, 204, errors and binary"
    <| fun expect ->
        let getRuns = ref 0
        let putRuns = ref 0
        let reserveRuns = ref 0

        let dynamicImpl: Inventory.Server<string> = {
            implementation with
                get =
                    fun _ args -> async {
                        getRuns.Value <- getRuns.Value + 1

                        return
                            Ok {
                                line with
                                    Sku = args.Sku
                                    OnHand = line.OnHand + getRuns.Value
                            }
                    }
                put =
                    fun _ _ -> async {
                        putRuns.Value <- putRuns.Value + 1
                        return Ok()
                    }
                reserve =
                    fun caller args -> async {
                        reserveRuns.Value <- reserveRuns.Value + 1

                        return
                            if args.Quantity > line.OnHand then
                                Error(CallError.Declined $"attempt {reserveRuns.Value}: only {line.OnHand} on hand")
                            else
                                Ok {
                                    Reference = $"R-{reserveRuns.Value} for {caller}"
                                    Sku = args.Sku
                                    Quantity = args.Quantity
                                    HeldUntil = heldUntil
                                }
                    }
        }

        let dynamicTable =
            match Server.register (Inventory.entries dynamicImpl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let records =
            System.Collections.Generic.Dictionary<string * string, string * string * RecordedReply>()

        let completions = ResizeArray<string * string * string option * CallOutcome>()

        let canonicalArgs (d: MethodDescriptor) (args: Arguments) : string =
            match Request.write d args with
            | Ok text -> text
            | Error reason -> failwith reason

        let recordingHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) (fun (principal: Principal) (admission: Admission) -> async {
                let! baseDecision = admit principal admission

                match baseDecision with
                | AdmissionResult.Refuse err -> return AdmissionResult.Refuse err
                | AdmissionResult.Replay r -> return AdmissionResult.Replay r
                | AdmissionResult.Run caller ->
                    match admission.Kind with
                    | AdmissionKind.Watch _ -> return AdmissionResult.Run caller
                    | AdmissionKind.Call call ->
                        let methodName = MethodDescriptor.name admission.Method
                        let argsText = canonicalArgs admission.Method call.Arguments

                        match call.Key with
                        | None -> return AdmissionResult.Run caller
                        | Some key ->
                            match records.TryGetValue((principal.Name, key)) with
                            | false, _ -> return AdmissionResult.Run caller
                            | true, (recordedMethod, recordedArgs, recordedReply) ->
                                if recordedMethod = methodName && recordedArgs = argsText then
                                    return AdmissionResult.Replay recordedReply
                                else
                                    return
                                        AdmissionResult.Refuse(
                                            CallError.Rejected(
                                                Category.User,
                                                "idempotency key was already used for another method or arguments"
                                            )
                                        )
            })
            |> ServerHost.withComplete (fun principal admission outcome -> async {
                match admission.Kind with
                | AdmissionKind.Watch _ -> ()
                | AdmissionKind.Call call ->
                    completions.Add(principal.Name, MethodDescriptor.name admission.Method, call.Key, outcome)

                    match call.Key, outcome with
                    | Some key, CallOutcome.Replied reply ->
                        records.[(principal.Name, key)] <-
                            (MethodDescriptor.name admission.Method,
                             canonicalArgs admission.Method call.Arguments,
                             reply)
                    | _, CallOutcome.StreamOpened
                    | None, _ -> ()
            })

        // 1. Keyed JSON value call runs once and answers identical bytes on retry.
        let reserveReq =
            request "Inventory/reserve" """{"quantity":2,"sku":"A-1"}"""
            |> withHeader Batch.KeyHeader "k-res-1"

        let firstReserve = now (Server.serve recordingHost dynamicTable clerk reserveReq)
        let secondReserve = now (Server.serve recordingHost dynamicTable clerk reserveReq)

        equal expect "reserve ran once across two attempts" 1 reserveRuns.Value
        equal expect "Complete called once for first attempt only" 1 completions.Count
        equal expect "first reserve status" 200 firstReserve.Status
        equal expect "replayed reserve reply equals first reply" firstReserve secondReserve

        equal
            expect
            "replayed reserve body bytes are identical"
            (firstReserve.Body |> Option.map Hash.utf8Bytes)
            (secondReserve.Body |> Option.map Hash.utf8Bytes)

        // Another caller with the same key does not receive clerk's recorded reply (section 11.4).
        let secondClerk: Principal = {
            Name = "clerk-2"
            Holds = clerk.Holds
        }

        let otherPrincipalReserve =
            now (Server.serve recordingHost dynamicTable secondClerk reserveReq)

        equal expect "other principal ran its own call" 2 reserveRuns.Value
        expect "other principal received its own reference" (otherPrincipalReserve.Body <> firstReserve.Body)

        // 2. Keyed 204 (`nothing`) call runs once and replays 204 with no body.
        let putReq =
            request "Inventory/put" $"""{{"line":{lineText}}}"""
            |> withHeader Batch.KeyHeader "k-put-1"

        let firstPut = now (Server.serve recordingHost dynamicTable clerk putReq)
        let secondPut = now (Server.serve recordingHost dynamicTable clerk putReq)

        equal expect "put ran once" 1 putRuns.Value
        equal expect "put status 204" 204 firstPut.Status
        equal expect "replayed 204 reply equals first reply" firstPut secondPut

        // 3. Keyed call whose handler returns an error records and replays the exact error envelope bytes.
        let declinedReq =
            request "Inventory/reserve" """{"quantity":99,"sku":"A-1"}"""
            |> withHeader Batch.KeyHeader "k-dec-1"

        let firstDeclined = now (Server.serve recordingHost dynamicTable clerk declinedReq)
        let secondDeclined = now (Server.serve recordingHost dynamicTable clerk declinedReq)

        equal expect "declined reserve ran once (total 3)" 3 reserveRuns.Value
        equal expect "declined status 422" 422 firstDeclined.Status
        equal expect "replayed declined reply equals first reply" firstDeclined secondDeclined

        // 4. Keyed binary call (`Server.serveBinary`) runs once and replays byte-identical CBOR bytes, and replays in JSON when asked in JSON.
        let cborBody =
            match Request.writeBinary Inventory.Methods.get.Method [ "sku", VStr "A-1" ] with
            | Ok bytes -> bytes
            | Error reason -> failwith reason

        let cborReq: ServerRequest = {
            Method = "POST"
            Route = "Inventory/get"
            Headers = [
                "Content-Type", Encoding.mediaType Encoding.Binary
                Negotiation.Header, "2"
                Batch.KeyHeader, "k-cbor-1"
            ]
            Body = cborBody
        }

        let firstBinary = now (Server.serveBinary recordingHost dynamicTable clerk cborReq)
        let secondBinary = now (Server.serveBinary recordingHost dynamicTable clerk cborReq)

        equal expect "binary get ran once" 1 getRuns.Value
        equal expect "binary status 200" 200 firstBinary.Status
        equal expect "replayed binary headers match" firstBinary.Headers secondBinary.Headers
        equal expect "replayed binary body bytes are byte-identical" firstBinary.Body secondBinary.Body

        let crossJsonReq =
            request "Inventory/get" """{"sku":"A-1"}"""
            |> withHeader Batch.KeyHeader "k-cbor-1"

        let crossJsonReply =
            now (Server.serve recordingHost dynamicTable clerk crossJsonReq)

        equal expect "cross-encoding JSON replay did not re-run get" 1 getRuns.Value
        equal expect "cross-encoding JSON replay status" 200 crossJsonReply.Status

        expect
            "cross-encoding JSON replay carries first run's OnHand=4"
            (crossJsonReply.Body.Value.Contains "\"onHand\":4")

    case
        "a recording host replays a keyed batch member without running it while its siblings run, and across single and batch routes"
    <| fun expect ->
        let testSync = obj ()
        let getRuns = ref 0
        let countRuns = ref 0
        let reserveRuns = ref 0

        let dynamicImpl: Inventory.Server<string> = {
            implementation with
                get =
                    fun _ args -> async {
                        let n =
                            lock testSync (fun () ->
                                getRuns.Value <- getRuns.Value + 1
                                getRuns.Value)

                        return
                            Ok {
                                line with
                                    Sku = args.Sku
                                    OnHand = 10 + n
                            }
                    }
                count =
                    fun _ () -> async {
                        let n =
                            lock testSync (fun () ->
                                countRuns.Value <- countRuns.Value + 1
                                countRuns.Value)

                        return Ok(100 + n)
                    }
                reserve =
                    fun caller args -> async {
                        let n =
                            lock testSync (fun () ->
                                reserveRuns.Value <- reserveRuns.Value + 1
                                reserveRuns.Value)

                        return
                            Ok {
                                Reference = $"RB-{n} for {caller}"
                                Sku = args.Sku
                                Quantity = args.Quantity
                                HeldUntil = heldUntil
                            }
                    }
        }

        let profiles =
            match Server.registerProfiles (Inventory.entries dynamicImpl) [] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobMemory.store<Principal> (fun () -> "unused")

        let records =
            System.Collections.Generic.Dictionary<string * string, string * string * RecordedReply>()

        let completedKeys = ResizeArray<string * string option>()

        let canonicalArgs (d: MethodDescriptor) (args: Arguments) : string =
            match Request.write d args with
            | Ok text -> text
            | Error reason -> failwith reason

        let recordingHost =
            ServerHost.defaults BodyLimit.Unbounded (fun (principal: Principal) (admission: Admission) -> async {
                let! baseDecision = admit principal admission

                match baseDecision with
                | AdmissionResult.Refuse err -> return AdmissionResult.Refuse err
                | AdmissionResult.Replay r -> return AdmissionResult.Replay r
                | AdmissionResult.Run caller ->
                    match admission.Kind with
                    | AdmissionKind.Watch _ -> return AdmissionResult.Run caller
                    | AdmissionKind.Call call ->
                        let methodName = MethodDescriptor.name admission.Method
                        let argsText = canonicalArgs admission.Method call.Arguments

                        match call.Key with
                        | None -> return AdmissionResult.Run caller
                        | Some key ->
                            return
                                lock testSync (fun () ->
                                    match records.TryGetValue((principal.Name, key)) with
                                    | false, _ -> AdmissionResult.Run caller
                                    | true, (rm, ra, rr) when rm = methodName && ra = argsText ->
                                        AdmissionResult.Replay rr
                                    | true, _ ->
                                        AdmissionResult.Refuse(
                                            CallError.Rejected(Category.User, "key reused with different call")
                                        ))
            })
            |> ServerHost.withBatchConcurrency 4
            |> ServerHost.withComplete (fun principal admission outcome -> async {
                match admission.Kind with
                | AdmissionKind.Watch _ -> ()
                | AdmissionKind.Call call ->
                    lock testSync (fun () ->
                        completedKeys.Add(MethodDescriptor.name admission.Method, call.Key)

                        match call.Key, outcome with
                        | Some key, CallOutcome.Replied reply ->
                            records.[(principal.Name, key)] <-
                                (MethodDescriptor.name admission.Method,
                                 canonicalArgs admission.Method call.Arguments,
                                 reply)
                        | _, CallOutcome.StreamOpened
                        | None, _ -> ())
            })

        let batchRequest (calls: BatchCall list) : ServerRequest =
            let bytes =
                match Batch.write calls with
                | Ok text -> Hash.utf8Bytes text
                | Error reason -> failwith reason

            {
                Method = "POST"
                Route = Batch.Route
                Headers = [ "Content-Type", "application/json" ]
                Body = bytes
            }

        let unaryReplyOf (ans: ServerAnswer) : ServerReply =
            match ans with
            | ServerAnswer.Reply r -> r
            | ServerAnswer.Streaming _ -> failwith "unexpected streaming answer"

        let batch1 =
            unaryReplyOf (
                now (
                    Server.serveProfiles
                        recordingHost
                        jobs
                        profiles
                        clerk
                        (batchRequest [
                            {
                                Method = "Inventory.get"
                                Schema = 2
                                Arguments = JObj [ "sku", JStr "A-1" ]
                                Key = Some "kb-1"
                            }
                            {
                                Method = "Inventory.reserve"
                                Schema = 2
                                Arguments = JObj [ "quantity", JInt 1; "sku", JStr "A-1" ]
                                Key = Some "kb-2"
                            }
                            {
                                Method = "Inventory.count"
                                Schema = 2
                                Arguments = JObj []
                                Key = None
                            }
                        ])
                )
            )

        equal expect "batch 1 ran get once" 1 getRuns.Value
        equal expect "batch 1 ran reserve once" 1 reserveRuns.Value
        equal expect "batch 1 ran count once" 1 countRuns.Value
        equal expect "batch 1 called Complete once per member" 3 completedKeys.Count

        // Batch 2 replays `kb-2` (reserve) while running a new keyed `get` (`kb-3`) and an unkeyed `count`.
        let batch2 =
            unaryReplyOf (
                now (
                    Server.serveProfiles
                        recordingHost
                        jobs
                        profiles
                        clerk
                        (batchRequest [
                            {
                                Method = "Inventory.get"
                                Schema = 2
                                Arguments = JObj [ "sku", JStr "A-1" ]
                                Key = Some "kb-3"
                            }
                            {
                                Method = "Inventory.reserve"
                                Schema = 2
                                Arguments = JObj [ "quantity", JInt 1; "sku", JStr "A-1" ]
                                Key = Some "kb-2"
                            }
                            {
                                Method = "Inventory.count"
                                Schema = 2
                                Arguments = JObj []
                                Key = None
                            }
                        ])
                )
            )

        equal expect "batch 2 ran sibling get" 2 getRuns.Value
        equal expect "batch 2 did NOT re-run replayed reserve" 1 reserveRuns.Value
        equal expect "batch 2 ran sibling count" 2 countRuns.Value
        equal expect "batch 2 called Complete only for the two siblings that ran" 5 completedKeys.Count

        let batchMethods = [
            Inventory.Methods.get.Method
            Inventory.Methods.reserve.Method
            Inventory.Methods.count.Method
        ]

        match
            batch1.Body |> Option.map (Batch.outcomes batchMethods),
            batch2.Body |> Option.map (Batch.outcomes batchMethods)
        with
        | Some(Ok [ Ok(Some g1); Ok(Some r1); Ok(Some c1) ]), Some(Ok [ Ok(Some g2); Ok(Some r2); Ok(Some c2) ]) ->
            expect "sibling get produced fresh value in batch 2" (g1 <> g2)
            equal expect "replayed batch member reserve bytes are byte-identical" r1 r2
            equal expect "sibling count advanced from 101 to 102" ("101", "102") (c1, c2)
        | other -> expect (sprintf "unexpected batch outcomes: %A" other) false

        // Parallel read span (BatchConcurrency = 4): replayed read members (`kb-1`, `kb-3`) mix cleanly with fresh read members (`kb-4`, `kb-5`).
        let spanReply =
            unaryReplyOf (
                now (
                    Server.serveProfiles
                        recordingHost
                        jobs
                        profiles
                        clerk
                        (batchRequest [
                            {
                                Method = "Inventory.get"
                                Schema = 2
                                Arguments = JObj [ "sku", JStr "A-1" ]
                                Key = Some "kb-4"
                            }
                            {
                                Method = "Inventory.get"
                                Schema = 2
                                Arguments = JObj [ "sku", JStr "A-1" ]
                                Key = Some "kb-1"
                            }
                            {
                                Method = "Inventory.get"
                                Schema = 2
                                Arguments = JObj [ "sku", JStr "A-1" ]
                                Key = Some "kb-5"
                            }
                            {
                                Method = "Inventory.get"
                                Schema = 2
                                Arguments = JObj [ "sku", JStr "A-1" ]
                                Key = Some "kb-3"
                            }
                        ])
                )
            )

        equal expect "parallel read span ran only the two fresh gets (total 4)" 4 getRuns.Value

        match
            spanReply.Body
            |> Option.map (Batch.outcomes (List.replicate 4 Inventory.Methods.get.Method))
        with
        | Some(Ok [ Ok(Some _); Ok(Some replayKb1); Ok(Some _); Ok(Some replayKb3) ]) ->
            expect "kb-1 replayed first get OnHand=11" (replayKb1.Contains "\"onHand\":11")
            expect "kb-3 replayed second get OnHand=12" (replayKb3.Contains "\"onHand\":12")
        | other -> expect (sprintf "unexpected span outcomes: %A" other) false

        // Cross-route replay (section 11.7): `kb-2` recorded inside `$batch` replays alone via `serveProfiles`, and `kb-solo` recorded alone replays inside `$batch`.
        let soloReplay =
            unaryReplyOf (
                now (
                    Server.serveProfiles
                        recordingHost
                        jobs
                        profiles
                        clerk
                        (request "Inventory/reserve" """{"quantity":1,"sku":"A-1"}"""
                         |> withHeader Batch.KeyHeader "kb-2")
                )
            )

        equal expect "solo replay of batch-recorded key did not re-run reserve" 1 reserveRuns.Value
        equal expect "solo replay status 200" 200 soloReplay.Status
        expect "solo replay answered RB-1" (soloReplay.Body.Value.Contains "\"RB-1 for clerk\"")

        let soloFirst =
            unaryReplyOf (
                now (
                    Server.serveProfiles
                        recordingHost
                        jobs
                        profiles
                        clerk
                        (request "Inventory/reserve" """{"quantity":2,"sku":"A-1"}"""
                         |> withHeader Batch.KeyHeader "kb-solo")
                )
            )

        equal expect "solo first call ran reserve (total 2)" 2 reserveRuns.Value

        let batchFromSolo =
            unaryReplyOf (
                now (
                    Server.serveProfiles
                        recordingHost
                        jobs
                        profiles
                        clerk
                        (batchRequest [
                            {
                                Method = "Inventory.reserve"
                                Schema = 2
                                Arguments = JObj [ "quantity", JInt 2; "sku", JStr "A-1" ]
                                Key = Some "kb-solo"
                            }
                            {
                                Method = "Inventory.count"
                                Schema = 2
                                Arguments = JObj []
                                Key = None
                            }
                        ])
                )
            )

        equal expect "batch replay of solo-recorded key did not re-run reserve" 2 reserveRuns.Value
        equal expect "sibling count ran (total 3)" 3 countRuns.Value

        match
            batchFromSolo.Body
            |> Option.map (Batch.outcomes [ Inventory.Methods.reserve.Method; Inventory.Methods.count.Method ])
        with
        | Some(Ok [ Ok(Some replayedReserveText); Ok(Some "103") ]) ->
            equal expect "batch member matches solo reply body byte-for-byte" soloFirst.Body (Some replayedReserveText)
        | other -> expect (sprintf "unexpected cross-route batch outcomes: %A" other) false

    case
        "a refused call runs nothing and leaves earlier records intact, and a job start or stream opening records its opening answer"
    <| fun expect ->
        let reserveRuns = ref 0
        let exportRuns = ref 0
        let watchRuns = ref 0
        let mintCount = ref 0
        let scheduled = ResizeArray<unit -> unit>()

        let dynamicImpl: Inventory.Server<string> = {
            implementation with
                reserve =
                    fun caller args -> async {
                        reserveRuns.Value <- reserveRuns.Value + 1

                        return
                            Ok {
                                Reference = $"REF-{reserveRuns.Value}-{caller}"
                                Sku = args.Sku
                                Quantity = args.Quantity
                                HeldUntil = heldUntil
                            }
                    }
                export =
                    fun _ () report -> async {
                        exportRuns.Value <- exportRuns.Value + 1
                        report 0.5
                        return Ok [| 1uy; 2uy; 3uy |]
                    }
                watch =
                    fun _ _ deliver -> async {
                        watchRuns.Value <- watchRuns.Value + 1
                        let! _ = deliver line
                        return Ok()
                    }
        }

        let profiles =
            match
                Server.registerProfiles
                    (Inventory.entries dynamicImpl)
                    (Inventory.jobs dynamicImpl)
                    (Inventory.streams dynamicImpl)
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs =
            JobMemory.store<Principal> (fun () ->
                mintCount.Value <- mintCount.Value + 1
                $"job-h-{mintCount.Value}")

        let records =
            System.Collections.Generic.Dictionary<string * string, string * string * RecordedReply>()

        let completedOutcomes = ResizeArray<string * string option * CallOutcome>()

        let canonicalArgs (d: MethodDescriptor) (args: Arguments) : string =
            match Request.write d args with
            | Ok text -> text
            | Error reason -> failwith reason

        let recordingHost =
            ServerHost.defaults BodyLimit.Unbounded (fun (principal: Principal) (admission: Admission) -> async {
                let! baseDecision = admit principal admission

                match baseDecision with
                | AdmissionResult.Refuse err -> return AdmissionResult.Refuse err
                | AdmissionResult.Replay r -> return AdmissionResult.Replay r
                | AdmissionResult.Run caller ->
                    match admission.Kind with
                    | AdmissionKind.Watch _ -> return AdmissionResult.Run caller
                    | AdmissionKind.Call call ->
                        let methodName = MethodDescriptor.name admission.Method
                        let argsText = canonicalArgs admission.Method call.Arguments

                        match call.Key with
                        | None -> return AdmissionResult.Run caller
                        | Some key ->
                            match records.TryGetValue((principal.Name, key)) with
                            | false, _ -> return AdmissionResult.Run caller
                            | true, (rm, ra, rr) when rm = methodName && ra = argsText ->
                                return AdmissionResult.Replay rr
                            | true, _ ->
                                return
                                    AdmissionResult.Refuse(
                                        CallError.Rejected(
                                            Category.User,
                                            "idempotency key reused with different method or arguments"
                                        )
                                    )
            })
            |> ServerHost.withScheduleJob scheduled.Add
            |> ServerHost.withComplete (fun principal admission outcome -> async {
                match admission.Kind with
                | AdmissionKind.Watch _ -> ()
                | AdmissionKind.Call call ->
                    completedOutcomes.Add(MethodDescriptor.name admission.Method, call.Key, outcome)

                    match call.Key, outcome with
                    | Some key, CallOutcome.Replied reply ->
                        records.[(principal.Name, key)] <-
                            (MethodDescriptor.name admission.Method,
                             canonicalArgs admission.Method call.Arguments,
                             reply)
                    | _, CallOutcome.StreamOpened
                    | None, _ -> ()
            })

        let unaryOf (ans: ServerAnswer) : ServerReply =
            match ans with
            | ServerAnswer.Reply r -> r
            | ServerAnswer.Streaming _ -> failwith "unexpected streaming answer"

        // 1. Call refused by authority at admission neither runs the method nor calls Complete nor poisons the key.
        let authRefusedReq =
            request "Inventory/reserve" """{"quantity":1,"sku":"A-1"}"""
            |> withHeader Batch.KeyHeader "k-auth-1"

        let authRefusedReply =
            unaryOf (now (Server.serveProfiles recordingHost jobs profiles reader authRefusedReq))

        equal expect "auth-refused status 403" 403 authRefusedReply.Status
        equal expect "auth-refused did not run reserve" 0 reserveRuns.Value
        equal expect "auth-refused did not invoke Complete" 0 completedOutcomes.Count

        // 2. Key reused with different arguments or different method is refused Rejected(Category.User) and leaves original record intact (section 11.4).
        let validKeyedReq =
            request "Inventory/reserve" """{"quantity":1,"sku":"A-1"}"""
            |> withHeader Batch.KeyHeader "k-conflict-1"

        let originalReply =
            unaryOf (now (Server.serveProfiles recordingHost jobs profiles clerk validKeyedReq))

        equal expect "original keyed call ran once" 1 reserveRuns.Value
        equal expect "original keyed call completed once" 1 completedOutcomes.Count

        let wrongArgsReq =
            request "Inventory/reserve" """{"quantity":2,"sku":"A-1"}"""
            |> withHeader Batch.KeyHeader "k-conflict-1"

        let wrongArgsReply =
            unaryOf (now (Server.serveProfiles recordingHost jobs profiles clerk wrongArgsReq))

        equal expect "key conflict with different arguments status 400" 400 wrongArgsReply.Status

        equal
            expect
            "key conflict envelope is Rejected User"
            (Ok(CallError.Rejected(Category.User, "idempotency key reused with different method or arguments")))
            (envelope wrongArgsReply)

        equal expect "key conflict did not run reserve" 1 reserveRuns.Value
        equal expect "key conflict did not invoke Complete" 1 completedOutcomes.Count

        let wrongMethodReq =
            request "Inventory/get" """{"sku":"A-1"}"""
            |> withHeader Batch.KeyHeader "k-conflict-1"

        let wrongMethodReply =
            unaryOf (now (Server.serveProfiles recordingHost jobs profiles clerk wrongMethodReq))

        equal expect "key conflict with different method status 400" 400 wrongMethodReply.Status
        equal expect "key conflict with different method did not invoke Complete" 1 completedOutcomes.Count

        let replayedAfterConflict =
            unaryOf (now (Server.serveProfiles recordingHost jobs profiles clerk validKeyedReq))

        equal
            expect
            "original key still replays byte-identically after refused conflicts"
            originalReply
            replayedAfterConflict

        equal expect "reserve still ran once" 1 reserveRuns.Value

        // 3. Job start answered twice with one handle, even after the job moves to Succeeded.
        let jobReq = request "Inventory/export" "{}" |> withHeader Batch.KeyHeader "k-job-1"

        let firstJobReply =
            unaryOf (now (Server.serveProfiles recordingHost jobs profiles clerk jobReq))

        equal expect "first job start status 202" 202 firstJobReply.Status
        equal expect "one job handle minted" 1 mintCount.Value
        equal expect "one job scheduled" 1 scheduled.Count

        equal
            expect
            "Complete received RecordedReply.Job with handle job-h-1"
            ("Inventory.export",
             Some "k-job-1",
             CallOutcome.Replied(
                 RecordedReply.Job {
                     Handle = "job-h-1"
                     State = JobState.Queued
                 }
             ))
            completedOutcomes.[1]

        // Run the scheduled job so its state in JobStore moves to Succeeded, then replay the job start.
        scheduled.[0] ()
        equal expect "export job work ran once" 1 exportRuns.Value

        let secondJobReply =
            unaryOf (now (Server.serveProfiles recordingHost jobs profiles clerk jobReq))

        equal expect "replayed job start minted no second handle" 1 mintCount.Value
        equal expect "replayed job start ran no second export" 1 exportRuns.Value
        equal expect "replayed job start did not call Complete again" 2 completedOutcomes.Count
        equal expect "replayed job start reply is byte-identical with the same handle" firstJobReply secondJobReply

        // 4. Stream opening hands CallOutcome.StreamOpened to Complete before frames run, and hands no frame to Complete.
        let streamReq: ServerRequest = {
            Method = "POST"
            Route = "Inventory/watch"
            Headers = [
                "Content-Type", "application/json"
                "Accept", Stream.MediaType
                Negotiation.Header, "2"
            ]
            Body = Hash.utf8Bytes """{"filter":{"$type":"All"}}"""
        }

        match now (Server.serveProfiles recordingHost jobs profiles clerk streamReq) with
        | ServerAnswer.Reply r -> expect $"expected stream to open, got {r.Status}" false
        | ServerAnswer.Streaming streaming ->
            equal expect "Complete already called when stream opened before Body runs" 3 completedOutcomes.Count
            equal expect "watch handler has not produced frames yet" 0 watchRuns.Value

            equal
                expect
                "Complete received CallOutcome.StreamOpened"
                ("Inventory.watch", None, CallOutcome.StreamOpened)
                completedOutcomes.[2]

            let writtenChunks = ResizeArray<byte[]>()

            now (
                streaming.Body(fun chunk -> async {
                    writtenChunks.Add chunk
                    return true
                })
            )

            equal expect "watch handler ran once when stream body was read" 1 watchRuns.Value
            equal expect "frames wrote item and terminal end" 2 writtenChunks.Count
            equal expect "no stream frame was handed to Complete" 3 completedOutcomes.Count

    case
        "the completion hook finishes before the reply leaves, and a failed hook or mismatched replay answers system failure"
    <| fun expect ->
        let testSync = obj ()
        let parkedCompletes = ResizeArray<string * (unit -> unit)>()
        let singleSettled = ref (None: ServerReply option)

        let gatedHost =
            ServerHost.defaults BodyLimit.Unbounded admit
            |> ServerHost.withComplete (fun _ admission _ ->
                Async.FromContinuations(fun (resume, _, _) ->
                    lock testSync (fun () -> parkedCompletes.Add(MethodDescriptor.name admission.Method, resume))))

        // 1. Single call does not settle until Complete finishes.
        Async.StartWithContinuations(
            Server.serve gatedHost table clerk (request "Inventory/count" "{}"),
            (fun reply -> lock testSync (fun () -> singleSettled.Value <- Some reply)),
            (fun ex -> failwith ex.Message),
            ignore
        )

        awaitSettled (fun () -> lock testSync (fun () -> if parkedCompletes.Count = 1 then Some() else None))

        equal
            expect
            "single reply has NOT left while Complete is in flight"
            None
            (lock testSync (fun () -> singleSettled.Value))

        let methodSeen, releaseSingle =
            lock testSync (fun () ->
                let item = parkedCompletes.[0]
                parkedCompletes.Clear()
                item)

        equal expect "Complete parked on Inventory.count" "Inventory.count" methodSeen
        releaseSingle ()

        let singleReply =
            awaitSettled (fun () -> lock testSync (fun () -> singleSettled.Value))

        equal expect "single reply leaves after Complete finishes" 200 singleReply.Status
        equal expect "single reply body" (Some "7") singleReply.Body

        // 2. Batch reply does not settle until every running member's Complete finishes.
        let profiles =
            match
                Server.registerProfiles
                    (Inventory.entries implementation)
                    (Inventory.jobs implementation)
                    (Inventory.streams implementation)
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobMemory.store<Principal> (fun () -> "job-fail-hook-1")

        let batchBytes =
            match
                Batch.write [
                    {
                        Method = "Inventory.count"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "A-1" ]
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
            Body = batchBytes
        }

        let batchSettled = ref (None: ServerAnswer option)

        Async.StartWithContinuations(
            Server.serveProfiles gatedHost jobs profiles clerk batchReq,
            (fun ans -> lock testSync (fun () -> batchSettled.Value <- Some ans)),
            (fun ex -> failwith ex.Message),
            ignore
        )

        awaitSettled (fun () -> lock testSync (fun () -> if parkedCompletes.Count = 2 then Some() else None))

        equal
            expect
            "batch reply has NOT left while members' Complete hooks are in flight"
            true
            (lock testSync (fun () -> batchSettled.Value.IsNone))

        let releaseFirst = lock testSync (fun () -> snd parkedCompletes.[0])

        releaseFirst ()

        equal
            expect
            "batch reply still waits for second member's Complete"
            true
            (lock testSync (fun () -> batchSettled.Value.IsNone))

        let releaseSecond =
            lock testSync (fun () ->
                let r = snd parkedCompletes.[1]
                parkedCompletes.Clear()
                r)

        releaseSecond ()

        match awaitSettled (fun () -> lock testSync (fun () -> batchSettled.Value)) with
        | ServerAnswer.Reply r -> equal expect "batch reply leaves once all Complete hooks finish" 200 r.Status
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        // 3. A failed Complete hook answers Rejected(Category.System, "the host failed") without leaking exception text,
        //    and isolates per member inside a batch.
        let throwingCompleteHost =
            ServerHost.defaults BodyLimit.Unbounded admit
            |> ServerHost.withComplete (fun _ admission _ -> async {
                if MethodDescriptor.name admission.Method = "Inventory.count" then
                    failwith "secret-replay-store-connection-string"
            })

        let expectedSystemFail = CallError.Rejected(Category.System, "the host failed")

        let failedUnary =
            now (Server.serve throwingCompleteHost table clerk (request "Inventory/count" "{}"))

        equal expect "failed hook unary status 500" 500 failedUnary.Status
        equal expect "failed hook unary envelope" (Ok expectedSystemFail) (envelope failedUnary)

        expect "failed hook unary leaks no secret text" (not (failedUnary.Body.Value.Contains "secret-replay-store"))

        let cborCountBody =
            match Request.writeBinary Inventory.Methods.count.Method [] with
            | Ok b -> b
            | Error reason -> failwith reason

        let failedBinary =
            now (
                Server.serveBinary throwingCompleteHost table clerk {
                    Method = "POST"
                    Route = "Inventory/count"
                    Headers = [ "Content-Type", Encoding.mediaType Encoding.Binary; Negotiation.Header, "2" ]
                    Body = cborCountBody
                }
            )

        equal expect "failed hook binary status 500" 500 failedBinary.Status

        equal
            expect
            "failed hook binary JSON envelope"
            (Some(Ok expectedSystemFail))
            (failedBinary.Body |> Option.bind Utf8.decode |> Option.map Envelope.read)

        match now (Server.serveProfiles throwingCompleteHost jobs profiles clerk batchReq) with
        | ServerAnswer.Reply r ->
            equal expect "batch with one failed Complete hook still status 200" 200 r.Status

            match
                r.Body
                |> Option.map (Batch.outcomes [ Inventory.Methods.count.Method; Inventory.Methods.get.Method ])
            with
            | Some(Ok [ firstSlot; Ok(Some secondBody) ]) ->
                equal expect "failed Complete isolated to member 1" (Error expectedSystemFail) firstSlot
                equal expect "sibling member 2 succeeded" lineText secondBody
            | other -> expect (sprintf "unexpected batch failed-hook outcomes: %A" other) false
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        let jobFailHost =
            ServerHost.defaults BodyLimit.Unbounded admit
            |> ServerHost.withScheduleJob ignore
            |> ServerHost.withComplete (fun _ _ _ -> async { failwith "secret-hook-failure" })

        match now (Server.serveProfiles jobFailHost jobs profiles clerk (request "Inventory/export" "{}")) with
        | ServerAnswer.Reply r ->
            equal expect "failed hook on job start status 500" 500 r.Status
            equal expect "failed hook on job start envelope" (Ok expectedSystemFail) (envelope r)
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        let streamReq: ServerRequest = {
            Method = "POST"
            Route = "Inventory/watch"
            Headers = [
                "Content-Type", "application/json"
                "Accept", Stream.MediaType
                Negotiation.Header, "2"
            ]
            Body = Hash.utf8Bytes """{"filter":{"$type":"All"}}"""
        }

        match now (Server.serveProfiles jobFailHost jobs profiles clerk streamReq) with
        | ServerAnswer.Reply r ->
            equal expect "failed hook on stream opening status 500 (never opens stream)" 500 r.Status
            equal expect "failed hook on stream opening envelope" (Ok expectedSystemFail) (envelope r)
        | ServerAnswer.Streaming _ -> expect "stream must not open when Complete fails" false

        // 4. Mismatched RecordedReply shapes (e.g. Job replayed on call/stream, Result replayed on job/stream) answer system failure,
        //    and RecordedReply.Error replays cleanly on job and stream routes.
        let mismatchJobOnCallHost =
            ServerHost.defaults BodyLimit.Unbounded (fun _ _ -> async {
                return
                    AdmissionResult.Replay(
                        RecordedReply.Job {
                            Handle = "h-wrong"
                            State = JobState.Queued
                        }
                    )
            })

        let wrongCallReply =
            now (Server.serve mismatchJobOnCallHost table clerk (request "Inventory/count" "{}"))

        equal expect "Job replayed on call route answers 500" 500 wrongCallReply.Status

        let mismatchResultOnJobOrStreamHost =
            ServerHost.defaults BodyLimit.Unbounded (fun _ _ -> async {
                return AdmissionResult.Replay(RecordedReply.Result(Some "7"))
            })

        match
            now (
                Server.serveProfiles
                    mismatchResultOnJobOrStreamHost
                    jobs
                    profiles
                    clerk
                    (request "Inventory/export" "{}")
            )
        with
        | ServerAnswer.Reply r -> equal expect "Result replayed on job route answers 500" 500 r.Status
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        match now (Server.serveProfiles mismatchResultOnJobOrStreamHost jobs profiles clerk streamReq) with
        | ServerAnswer.Reply r -> equal expect "Result replayed on stream route answers 500" 500 r.Status
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        let recordedPolicyError = CallError.Refused(RefusalReason.Policy, "recorded denial")

        let errorReplayHost =
            ServerHost.defaults BodyLimit.Unbounded (fun _ _ -> async {
                return AdmissionResult.Replay(RecordedReply.Error recordedPolicyError)
            })

        match now (Server.serveProfiles errorReplayHost jobs profiles clerk (request "Inventory/export" "{}")) with
        | ServerAnswer.Reply r ->
            equal expect "recorded error replayed on job route status 403" 403 r.Status
            equal expect "recorded error replayed on job route envelope" (Ok recordedPolicyError) (envelope r)
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        match now (Server.serveProfiles errorReplayHost jobs profiles clerk streamReq) with
        | ServerAnswer.Reply r ->
            equal expect "recorded error replayed on stream route status 403" 403 r.Status
            equal expect "recorded error replayed on stream route envelope" (Ok recordedPolicyError) (envelope r)
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

    case
        "host fault sink receives every host-function exception once across single, binary, batch, job and stream calls"
    <| fun expect ->
        let testSync = obj ()
        let faults = ResizeArray<string * Principal * exn>()

        let recordFault (methodName: string) (principal: Principal) (_: string option) (ex: exn) =
            lock testSync (fun () -> faults.Add(methodName, principal, ex))

        let drainFaults () =
            lock testSync (fun () ->
                let items = List.ofSeq faults
                faults.Clear()
                items)

        let expectedSystemFail = CallError.Rejected(Category.System, "the host failed")
        let syncBoom = System.InvalidOperationException("secret-sync-boom")
        let asyncBoom = System.InvalidOperationException("secret-async-boom")
        let encodeBoom = System.InvalidOperationException("secret-encode-boom")
        let admitBoom = System.InvalidOperationException("secret-admit-boom")
        let completeBoom = System.InvalidOperationException("secret-complete-boom")
        let jobWorkBoom = System.InvalidOperationException("secret-job-work-boom")
        let jobMintBoom = System.InvalidOperationException("secret-mint-boom")
        let jobScheduleBoom = System.InvalidOperationException("secret-schedule-boom")
        let streamOpenBoom = System.InvalidOperationException("secret-stream-open-boom")
        let streamProdBoom = System.InvalidOperationException("secret-stream-prod-boom")
        let streamEncodeBoom = System.InvalidOperationException("secret-stream-encode-boom")

        let raisingImpl: Inventory.Server<string> = {
            implementation with
                count = fun _ () -> raise syncBoom
                get =
                    fun _ args ->
                        match args.Sku with
                        | "async-boom" -> async { return raise asyncBoom }
                        | "sync-boom" -> raise syncBoom
                        | "declined" -> async { return Error(CallError.Declined "plain business decline") }
                        | "internal-cancel" ->
                            Async.FromContinuations(fun (_, _, ccont) -> ccont (System.OperationCanceledException()))
                        | _ -> async { return Ok line }
                export = fun _ () _ -> async { return raise jobWorkBoom }
                watch = fun _ _ _ -> async { return raise streamProdBoom }
        }

        let recordingHost =
            ServerHost.defaults BodyLimit.Unbounded admit
            |> ServerHost.withScheduleJob ServerHost.scheduleNow
            |> ServerHost.withOnFault recordFault

        // 1. Single call (JSON): sync throw, async throw, and non-throwing decline / refusal / decode.
        let raisingTable =
            match Server.register (Inventory.entries raisingImpl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let syncReply =
            now (Server.serve recordingHost raisingTable clerk (request "Inventory/count" "{}"))

        equal expect "sync throw status" 500 syncReply.Status
        equal expect "sync throw envelope" (Ok expectedSystemFail) (envelope syncReply)
        expect "sync throw leaks no secret" (not (syncReply.Body.Value.Contains "secret-sync-boom"))

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "sync throw method" "Inventory.count" m
            equal expect "sync throw principal" clerk p
            equal expect "sync throw exception" syncBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 sync fault, got %d" other.Length) false

        let asyncReply =
            now (Server.serve recordingHost raisingTable clerk (request "Inventory/get" """{"sku":"async-boom"}"""))

        equal expect "async throw status" 500 asyncReply.Status
        equal expect "async throw envelope" (Ok expectedSystemFail) (envelope asyncReply)

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "async throw method" "Inventory.get" m
            equal expect "async throw principal" clerk p
            equal expect "async throw exception" asyncBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 async fault, got %d" other.Length) false

        // Non-throwing failures (Declined, Auth refusal, normal Decode refusal, internal ccont cancel) do NOT reach OnFault.
        let _ =
            now (Server.serve recordingHost raisingTable clerk (request "Inventory/get" """{"sku":"declined"}"""))

        let _ =
            now (Server.serve recordingHost raisingTable reader (request "Inventory/put" "{}"))

        let _ =
            now (Server.serve recordingHost raisingTable clerk (request "Inventory/get" """{"sku":123}"""))

        let internalCancelSingle =
            now (
                Server.serve recordingHost raisingTable clerk (request "Inventory/get" """{"sku":"internal-cancel"}""")
            )

        equal
            expect
            "internal ccont cancel on single call answers Cancelled"
            (Ok CallError.Cancelled)
            (envelope internalCancelSingle)

        equal expect "non-throwing failures produce zero faults" 0 (drainFaults ()).Length

        // 2. Single call (CBOR binary): throwing handler reports once and answers JSON 500.
        let cborCountBody =
            match Request.writeBinary Inventory.Methods.count.Method [] with
            | Ok b -> b
            | Error reason -> failwith reason

        let binaryReply =
            now (
                Server.serveBinary recordingHost raisingTable clerk {
                    Method = "POST"
                    Route = "Inventory/count"
                    Headers = [ "Content-Type", Encoding.mediaType Encoding.Binary; Negotiation.Header, "2" ]
                    Body = cborCountBody
                }
            )

        equal expect "binary throw status" 500 binaryReply.Status

        equal
            expect
            "binary throw JSON envelope"
            (Some(Ok expectedSystemFail))
            (binaryReply.Body |> Option.bind Utf8.decode |> Option.map Envelope.read)

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "binary throw method" "Inventory.count" m
            equal expect "binary throw principal" clerk p
            equal expect "binary throw exception" syncBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 binary fault, got %d" other.Length) false

        // 3. Throwing result encoder (via MethodBinding.Result) reports once.
        let throwingEncoderBinding: MethodBinding<unit, int> = {
            Inventory.Methods.count with
                Result = ResultBinding.Value((fun _ -> raise encodeBoom), (fun _ -> Ok 0))
        }

        let encodeTable =
            match
                Server.register [
                    DispatchEntry.ofBinding throwingEncoderBinding (fun _ () -> async { return Ok 7 })
                ]
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let encodeReply =
            now (Server.serve recordingHost encodeTable clerk (request "Inventory/count" "{}"))

        equal expect "throwing encoder status" 500 encodeReply.Status
        equal expect "throwing encoder envelope" (Ok expectedSystemFail) (envelope encodeReply)

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "throwing encoder method" "Inventory.count" m
            equal expect "throwing encoder principal" clerk p
            equal expect "throwing encoder exception" encodeBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 encoder fault, got %d" other.Length) false

        // 4. Throwing Admit and throwing Complete each report once on single calls.
        let admitCompleteCalled = ref 0

        let throwingAdmitHost =
            ServerHost.defaults BodyLimit.Unbounded (fun _ _ -> async { return raise admitBoom })
            |> ServerHost.withComplete (fun _ _ _ -> async {
                admitCompleteCalled.Value <- admitCompleteCalled.Value + 1
            })
            |> ServerHost.withOnFault recordFault

        let admitReply =
            now (Server.serve throwingAdmitHost table clerk (request "Inventory/count" "{}"))

        equal expect "throwing admit status" 500 admitReply.Status
        equal expect "throwing admit skips Complete" 0 admitCompleteCalled.Value

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "throwing admit method" "Inventory.count" m
            equal expect "throwing admit principal" clerk p
            equal expect "throwing admit exception" admitBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 admit fault, got %d" other.Length) false

        let throwingCompleteHost =
            ServerHost.defaults BodyLimit.Unbounded admit
            |> ServerHost.withComplete (fun _ _ _ -> async { return raise completeBoom })
            |> ServerHost.withOnFault recordFault

        let completeReply =
            now (Server.serve throwingCompleteHost table clerk (request "Inventory/count" "{}"))

        equal expect "throwing complete status" 500 completeReply.Status

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "throwing complete method" "Inventory.count" m
            equal expect "throwing complete principal" clerk p
            equal expect "throwing complete exception" completeBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 complete fault, got %d" other.Length) false

        // 5. Batch: throwing handler, throwing Admit, throwing Complete each report once while healthy member succeeds.
        let batchProfiles =
            match
                Server.registerProfiles
                    (Inventory.entries raisingImpl)
                    (Inventory.jobs raisingImpl)
                    (Inventory.streams raisingImpl)
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let batchHost =
            ServerHost.defaults BodyLimit.Unbounded (fun p a ->
                match a.Kind with
                | AdmissionKind.Call {
                                         Arguments = [ "sku", VStr "admit-boom" ]
                                     } -> async { return raise admitBoom }
                | _ -> admit p a)
            |> ServerHost.withComplete (fun _ a _ -> async {
                match a.Kind with
                | AdmissionKind.Call {
                                         Arguments = [ "sku", VStr "complete-boom" ]
                                     } -> return raise completeBoom
                | _ -> ()
            })
            |> ServerHost.withOnFault recordFault

        let batchBytes =
            match
                Batch.write [
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "A-1" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "async-boom" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "admit-boom" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "complete-boom" ]
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let dummyJobs = JobMemory.store<Principal> (fun () -> "job-unused")

        match
            now (
                Server.serveProfiles batchHost dummyJobs batchProfiles clerk {
                    Method = "POST"
                    Route = Batch.Route
                    Headers = [ "Content-Type", "application/json" ]
                    Body = batchBytes
                }
            )
        with
        | ServerAnswer.Reply r ->
            equal expect "batch with faults status 200" 200 r.Status

            match
                r.Body
                |> Option.map (Batch.outcomes (List.replicate 4 Inventory.Methods.get.Method))
            with
            | Some(Ok [ Ok(Some okBody); f1; f2; f3 ]) ->
                equal expect "healthy batch member succeeded" lineText okBody
                equal expect "handler fault slot" (Error expectedSystemFail) f1
                equal expect "admit fault slot" (Error expectedSystemFail) f2
                equal expect "complete fault slot" (Error expectedSystemFail) f3
            | other -> expect (sprintf "unexpected batch fault outcomes: %A" other) false
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        let batchFaultMsgs =
            drainFaults ()
            |> List.map (fun (m, p, ex) -> m, p.Name, ex.Message)
            |> List.sort

        equal
            expect
            "each faulted batch member reported exactly once"
            (List.sort [
                "Inventory.get", "clerk", asyncBoom.Message
                "Inventory.get", "clerk", admitBoom.Message
                "Inventory.get", "clerk", completeBoom.Message
            ])
            batchFaultMsgs

        // 6. Job: throwing background work, throwing mint, throwing schedule, throwing Admit and Complete each report once.
        let runJobs = JobMemory.store<Principal> (fun () -> "job-fault-1")

        match
            now (Server.serveProfiles recordingHost runJobs batchProfiles clerk (request "Inventory/export" "{}"))
        with
        | ServerAnswer.Reply r ->
            equal expect "job started with 202" 202 r.Status

            match findJobFor runJobs clerk "job-fault-1" with
            | Some j -> equal expect "failed job state" (JobState.Failed expectedSystemFail) j.State
            | None -> expect "expected job in store" false
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "job work fault method" "Inventory.export" m
            equal expect "job work fault principal" clerk p
            equal expect "job work fault exception" jobWorkBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 job work fault, got %d" other.Length) false

        let throwingMintJobs = JobMemory.store<Principal> (fun () -> raise jobMintBoom)

        match
            now (
                Server.serveProfiles
                    recordingHost
                    throwingMintJobs
                    batchProfiles
                    clerk
                    (request "Inventory/export" "{}")
            )
        with
        | ServerAnswer.Reply r ->
            equal expect "throwing mint status 500" 500 r.Status
            equal expect "throwing mint envelope" (Ok expectedSystemFail) (envelope r)
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "throwing mint method" "Inventory.export" m
            equal expect "throwing mint principal" clerk p
            equal expect "throwing mint exception" jobMintBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 mint fault, got %d" other.Length) false

        let throwingScheduleJobs = JobMemory.store<Principal> (fun () -> "job-sched-1")

        let throwingScheduleHost =
            recordingHost |> ServerHost.withScheduleJob (fun _ -> raise jobScheduleBoom)

        match
            now (
                Server.serveProfiles
                    throwingScheduleHost
                    throwingScheduleJobs
                    batchProfiles
                    clerk
                    (request "Inventory/export" "{}")
            )
        with
        | ServerAnswer.Reply r -> equal expect "throwing schedule status 500" 500 r.Status
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "throwing schedule method" "Inventory.export" m
            equal expect "throwing schedule principal" clerk p
            equal expect "throwing schedule exception" jobScheduleBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 schedule fault, got %d" other.Length) false

        let _ =
            now (Server.serveProfiles throwingAdmitHost dummyJobs batchProfiles clerk (request "Inventory/export" "{}"))

        equal
            expect
            "job admit fault reported once"
            [ "Inventory.export", admitBoom.Message ]
            (drainFaults () |> List.map (fun (m, _, ex) -> m, ex.Message))

        let _ =
            now (
                Server.serveProfiles
                    (throwingCompleteHost |> ServerHost.withScheduleJob ignore)
                    dummyJobs
                    batchProfiles
                    clerk
                    (request "Inventory/export" "{}")
            )

        equal
            expect
            "job complete fault reported once"
            [ "Inventory.export", completeBoom.Message ]
            (drainFaults () |> List.map (fun (m, _, ex) -> m, ex.Message))

        // 7. Stream: throwing producer, throwing item encoder, throwing stream.Run opening, throwing Admit/Complete.
        let streamReq: ServerRequest = {
            Method = "POST"
            Route = "Inventory/watch"
            Headers = [
                "Content-Type", "application/json"
                "Accept", Stream.MediaType
                Negotiation.Header, "2"
            ]
            Body = Hash.utf8Bytes """{"filter":{"$type":"All"}}"""
        }

        match now (Server.serveProfiles recordingHost dummyJobs batchProfiles clerk streamReq) with
        | ServerAnswer.Streaming streaming ->
            let chunks = ResizeArray<byte[]>()

            now (
                streaming.Body(fun bytes -> async {
                    chunks.Add bytes
                    return true
                })
            )

            let frames =
                chunks
                |> Seq.collect id
                |> Seq.toArray
                |> Stream.read Ok
                |> Result.defaultWith (fun e -> failwithf "%A" e)

            equal expect "throwing stream producer emits Failed frame" [ Frame.Failed expectedSystemFail ] frames
        | ServerAnswer.Reply r -> expect $"expected streaming answer, got {r.Status}" false

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "stream producer fault method" "Inventory.watch" m
            equal expect "stream producer fault principal" clerk p
            equal expect "stream producer fault exception" streamProdBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 stream producer fault, got %d" other.Length) false

        let throwingStreamEncoderBinding = {
            Inventory.Methods.watch with
                Result = ResultBinding.Value((fun _ -> raise streamEncodeBoom), (fun _ -> Ok line))
        }

        let streamEncodeTable =
            match
                Server.registerProfiles [] [] [
                    StreamEntry.ofBinding throwingStreamEncoderBinding (fun _ _ emit -> async {
                        let! _ = emit line
                        return Ok()
                    })
                ]
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        match now (Server.serveProfiles recordingHost dummyJobs streamEncodeTable clerk streamReq) with
        | ServerAnswer.Streaming streaming ->
            let chunks = ResizeArray<byte[]>()

            now (
                streaming.Body(fun bytes -> async {
                    chunks.Add bytes
                    return true
                })
            )

            let frames =
                chunks
                |> Seq.collect id
                |> Seq.toArray
                |> Stream.read Ok
                |> Result.defaultWith (fun e -> failwithf "%A" e)

            equal expect "throwing stream item encoder emits Failed frame" [ Frame.Failed expectedSystemFail ] frames
        | ServerAnswer.Reply r -> expect $"expected streaming answer, got {r.Status}" false

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "stream item encoder fault method" "Inventory.watch" m
            equal expect "stream item encoder fault principal" clerk p
            equal expect "stream item encoder fault exception" streamEncodeBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 stream encoder fault, got %d" other.Length) false

        let throwingStreamOpenEntry: StreamEntry<string> = {
            Method = Inventory.Methods.watch.Method
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run = fun _ -> raise streamOpenBoom
                    }
        }

        let streamOpenTable =
            match Server.registerProfiles [] [] [ throwingStreamOpenEntry ] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        match now (Server.serveProfiles recordingHost dummyJobs streamOpenTable clerk streamReq) with
        | ServerAnswer.Reply r ->
            equal expect "throwing stream.Run opening status 500" 500 r.Status
            equal expect "throwing stream.Run opening envelope" (Ok expectedSystemFail) (envelope r)
        | ServerAnswer.Streaming _ -> expect "stream must not open when stream.Run raises" false

        match drainFaults () with
        | [ m, p, ex ] ->
            equal expect "stream open fault method" "Inventory.watch" m
            equal expect "stream open fault principal" clerk p
            equal expect "stream open fault exception" streamOpenBoom.Message ex.Message
        | other -> expect (sprintf "expected 1 stream open fault, got %d" other.Length) false

        let _ =
            now (Server.serveProfiles throwingAdmitHost dummyJobs batchProfiles clerk streamReq)

        equal
            expect
            "stream admit fault reported once"
            [ "Inventory.watch", admitBoom.Message ]
            (drainFaults () |> List.map (fun (m, _, ex) -> m, ex.Message))

        let _ =
            now (Server.serveProfiles throwingCompleteHost dummyJobs batchProfiles clerk streamReq)

        equal
            expect
            "stream complete fault reported once"
            [ "Inventory.watch", completeBoom.Message ]
            (drainFaults () |> List.map (fun (m, _, ex) -> m, ex.Message))

    case
        "a throwing argument decoder is guarded at all four sites and answers Decode(Arguments, InvalidJson) without leaking exception text"
    <| fun expect ->
        let faults = ResizeArray<string * Principal * exn>()

        let drainFaults () =
            let items = List.ofSeq faults
            faults.Clear()
            items

        let admitCalled = ref 0
        let completeCalled = ref 0

        let watchingHost =
            ServerHost.defaults BodyLimit.Unbounded (fun p a ->
                admitCalled.Value <- admitCalled.Value + 1
                admit p a)
            |> ServerHost.withComplete (fun _ _ _ -> async { completeCalled.Value <- completeCalled.Value + 1 })
            |> ServerHost.withOnFault (fun m p _ ex -> faults.Add(m, p, ex))

        let decoderBoom = System.InvalidOperationException("secret-decoder-boom")

        let throwingCallBinding: MethodBinding<unit, int> = {
            Inventory.Methods.count with
                DecodeArguments = fun _ -> raise decoderBoom
        }

        let throwingCallEntry =
            DispatchEntry.ofBinding throwingCallBinding (fun _ () -> async { return Ok 7 })

        let healthyGetEntry =
            DispatchEntry.ofBinding Inventory.Methods.get implementation.get

        let throwingJobEntry: JobEntry<string> = {
            Method = Inventory.Methods.export.Method
            Read = fun _ -> raise decoderBoom
        }

        let throwingStreamEntry: StreamEntry<string> = {
            Method = Inventory.Methods.watch.Method
            Read = fun _ -> raise decoderBoom
        }

        let profiles =
            match
                Server.registerProfiles [ throwingCallEntry; healthyGetEntry ] [ throwingJobEntry ] [
                    throwingStreamEntry
                ]
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let assertArgumentsDecode (label: string) (err: CallError) =
            match err with
            | CallError.Decode(DecodeSubject.Arguments, [ d ]) ->
                equal expect $"{label}: code is InvalidJson" DecodeCode.InvalidJson d.Code
                equal expect $"{label}: empty path" [] d.Path
                expect $"{label}: message leaks no secret" (not (d.Message.Contains "secret-decoder-boom"))
                expect $"{label}: expected leaks no secret" (not (d.Expected.Contains "secret-decoder-boom"))
            | other -> expect (sprintf "%s: expected Decode(Arguments, [InvalidJson]), got %A" label other) false

        // Site 1a: Server.serve (JSON)
        let singleReply =
            now (Server.serve watchingHost profiles clerk (request "Inventory/count" "{}"))

        equal expect "single JSON throwing decoder status 400" 400 singleReply.Status

        match envelope singleReply with
        | Ok err -> assertArgumentsDecode "single JSON" err
        | Error reason -> expect $"single JSON envelope unreadable: {reason}" false

        equal expect "single JSON throwing decoder skipped Admit" 0 admitCalled.Value
        equal expect "single JSON throwing decoder skipped Complete" 0 completeCalled.Value

        equal
            expect
            "single JSON throwing decoder reached sink once"
            [ "Inventory.count", decoderBoom.Message ]
            (drainFaults () |> List.map (fun (m, _, ex) -> m, ex.Message))

        // Site 1b: Server.serveBinary (CBOR)
        let cborCountBody =
            match Request.writeBinary Inventory.Methods.count.Method [] with
            | Ok b -> b
            | Error reason -> failwith reason

        let binaryReply =
            now (
                Server.serveBinary watchingHost profiles clerk {
                    Method = "POST"
                    Route = "Inventory/count"
                    Headers = [ "Content-Type", Encoding.mediaType Encoding.Binary; Negotiation.Header, "2" ]
                    Body = cborCountBody
                }
            )

        equal expect "single CBOR throwing decoder status 400" 400 binaryReply.Status

        match binaryReply.Body |> Option.bind Utf8.decode |> Option.map Envelope.read with
        | Some(Ok err) -> assertArgumentsDecode "single CBOR" err
        | other -> expect (sprintf "single CBOR envelope unexpected: %A" other) false

        equal
            expect
            "single CBOR throwing decoder reached sink once"
            [ "Inventory.count", decoderBoom.Message ]
            (drainFaults () |> List.map (fun (m, _, ex) -> m, ex.Message))

        // Site 2: $batch (member slot carries Decode(Arguments, InvalidJson); sibling member still succeeds)
        let batchBytes =
            match
                Batch.write [
                    {
                        Method = "Inventory.count"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "A-1" ]
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let mintCount = ref 0

        let jobs =
            JobMemory.store<Principal> (fun () ->
                mintCount.Value <- mintCount.Value + 1
                $"job-dec-{mintCount.Value}")

        match
            now (
                Server.serveProfiles watchingHost jobs profiles clerk {
                    Method = "POST"
                    Route = Batch.Route
                    Headers = [ "Content-Type", "application/json" ]
                    Body = batchBytes
                }
            )
        with
        | ServerAnswer.Reply r ->
            equal expect "batch throwing decoder status 200" 200 r.Status

            match
                r.Body
                |> Option.map (Batch.outcomes [ Inventory.Methods.count.Method; Inventory.Methods.get.Method ])
            with
            | Some(Ok [ Error err; Ok(Some okBody) ]) ->
                assertArgumentsDecode "batch member" err
                equal expect "healthy batch sibling still ran" lineText okBody
            | other -> expect (sprintf "unexpected batch throwing decoder outcomes: %A" other) false
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        equal
            expect
            "batch throwing decoder reached sink once"
            [ "Inventory.count", decoderBoom.Message ]
            (drainFaults () |> List.map (fun (m, _, ex) -> m, ex.Message))

        // Site 3: job route (Server.serveProfiles)
        admitCalled.Value <- 0
        completeCalled.Value <- 0

        match now (Server.serveProfiles watchingHost jobs profiles clerk (request "Inventory/export" "{}")) with
        | ServerAnswer.Reply r ->
            equal expect "job throwing decoder status 400" 400 r.Status

            match envelope r with
            | Ok err -> assertArgumentsDecode "job start" err
            | Error reason -> expect $"job start envelope unreadable: {reason}" false
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        equal expect "job throwing decoder minted no job" 0 mintCount.Value
        equal expect "job throwing decoder skipped Admit" 0 admitCalled.Value
        equal expect "job throwing decoder skipped Complete" 0 completeCalled.Value

        equal
            expect
            "job throwing decoder reached sink once"
            [ "Inventory.export", decoderBoom.Message ]
            (drainFaults () |> List.map (fun (m, _, ex) -> m, ex.Message))

        // Site 4: stream route (Server.serveProfiles)
        let streamReq: ServerRequest = {
            Method = "POST"
            Route = "Inventory/watch"
            Headers = [
                "Content-Type", "application/json"
                "Accept", Stream.MediaType
                Negotiation.Header, "2"
            ]
            Body = Hash.utf8Bytes """{"filter":{"$type":"All"}}"""
        }

        match now (Server.serveProfiles watchingHost jobs profiles clerk streamReq) with
        | ServerAnswer.Reply r ->
            equal expect "stream throwing decoder status 400" 400 r.Status

            match envelope r with
            | Ok err -> assertArgumentsDecode "stream open" err
            | Error reason -> expect $"stream open envelope unreadable: {reason}" false
        | ServerAnswer.Streaming _ -> expect "stream must not open when decoder throws" false

        equal expect "stream throwing decoder skipped Admit" 0 admitCalled.Value
        equal expect "stream throwing decoder skipped Complete" 0 completeCalled.Value

        equal
            expect
            "stream throwing decoder reached sink once"
            [ "Inventory.watch", decoderBoom.Message ]
            (drainFaults () |> List.map (fun (m, _, ex) -> m, ex.Message))

    case "a fault sink that throws is contained and changes no reply across calls, decoders, batches, jobs and streams"
    <| fun expect ->
        let sinkHits = ref 0

        let explodingSinkHost =
            ServerHost.defaults BodyLimit.Unbounded admit
            |> ServerHost.withScheduleJob ServerHost.scheduleNow
            |> ServerHost.withOnFault (fun _ _ _ _ ->
                sinkHits.Value <- sinkHits.Value + 1
                failwith "sink-itself-exploded")

        let expectedSystemFail = CallError.Rejected(Category.System, "the host failed")

        let badImpl: Inventory.Server<string> = {
            implementation with
                count = fun _ () -> async { return failwith "method-boom" }
                export = fun _ () _ -> async { return failwith "job-boom" }
                watch = fun _ _ _ -> async { return failwith "stream-boom" }
        }

        let badDecoderGet: DispatchEntry<string> = {
            Method = Inventory.Methods.get.Method
            Read = fun _ -> failwith "decoder-boom"
        }

        let entries =
            Inventory.entries badImpl
            |> List.map (fun e ->
                if MethodDescriptor.name e.Method = "Inventory.get" then
                    badDecoderGet
                else
                    e)

        let profiles =
            match Server.registerProfiles entries (Inventory.jobs badImpl) (Inventory.streams badImpl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let singleReply =
            now (Server.serve explodingSinkHost profiles clerk (request "Inventory/count" "{}"))

        equal expect "throwing sink single status 500" 500 singleReply.Status
        equal expect "throwing sink single envelope unchanged" (Ok expectedSystemFail) (envelope singleReply)
        expect "throwing sink leaks no sink text" (not (singleReply.Body.Value.Contains "sink-itself-exploded"))

        let decoderReply =
            now (Server.serve explodingSinkHost profiles clerk (request "Inventory/get" """{"sku":"A-1"}"""))

        equal expect "throwing sink decoder status 400" 400 decoderReply.Status

        match envelope decoderReply with
        | Ok(CallError.Decode(DecodeSubject.Arguments, [ d ])) ->
            equal expect "throwing sink decoder code" DecodeCode.InvalidJson d.Code
        | other -> expect (sprintf "unexpected decoder reply with throwing sink: %A" other) false

        let batchBytes =
            match
                Batch.write [
                    {
                        Method = "Inventory.count"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                    {
                        Method = "Inventory.find"
                        Schema = 2
                        Arguments = JObj [ "filter", JObj [ "$type", JStr "All" ] ]
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let jobs = JobMemory.store<Principal> (fun () -> "job-sink-1")

        match
            now (
                Server.serveProfiles explodingSinkHost jobs profiles clerk {
                    Method = "POST"
                    Route = Batch.Route
                    Headers = [ "Content-Type", "application/json" ]
                    Body = batchBytes
                }
            )
        with
        | ServerAnswer.Reply r ->
            equal expect "throwing sink batch status 200" 200 r.Status

            match
                r.Body
                |> Option.map (Batch.outcomes [ Inventory.Methods.count.Method; Inventory.Methods.find.Method ])
            with
            | Some(Ok [ Error e; Ok(Some _) ]) -> equal expect "throwing sink batch member error" expectedSystemFail e
            | other -> expect (sprintf "unexpected batch outcomes with throwing sink: %A" other) false
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        match now (Server.serveProfiles explodingSinkHost jobs profiles clerk (request "Inventory/export" "{}")) with
        | ServerAnswer.Reply r ->
            equal expect "throwing sink job started 202" 202 r.Status

            match findJobFor jobs clerk "job-sink-1" with
            | Some j -> equal expect "throwing sink job moved to Failed" (JobState.Failed expectedSystemFail) j.State
            | None -> expect "expected job in store" false
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        let streamReq: ServerRequest = {
            Method = "POST"
            Route = "Inventory/watch"
            Headers = [
                "Content-Type", "application/json"
                "Accept", Stream.MediaType
                Negotiation.Header, "2"
            ]
            Body = Hash.utf8Bytes """{"filter":{"$type":"All"}}"""
        }

        match now (Server.serveProfiles explodingSinkHost jobs profiles clerk streamReq) with
        | ServerAnswer.Streaming streaming ->
            let chunks = ResizeArray<byte[]>()

            now (
                streaming.Body(fun bytes -> async {
                    chunks.Add bytes
                    return true
                })
            )

            let frames =
                chunks
                |> Seq.collect id
                |> Seq.toArray
                |> Stream.read Ok
                |> Result.defaultWith (fun e -> failwithf "%A" e)

            equal expect "throwing sink stream emits Failed frame" [ Frame.Failed expectedSystemFail ] frames
        | ServerAnswer.Reply r -> expect $"expected streaming answer, got {r.Status}" false

        equal expect "exploding sink was actually invoked for every fault" 5 sinkHits.Value

    case
        "a cancelled request ends as cancelled without calling the fault sink, and a cancelled batch runs no further member"
    <| fun expect ->
        let testSync = obj ()
        let faults = ResizeArray<string * Principal * exn>()

        let recordFault m p _ ex =
            lock testSync (fun () -> faults.Add(m, p, ex))

        let runExpectingCancelled (label: string) (ct: System.Threading.CancellationToken) (work: Async<'T>) =
            let outcome = ref (None: string option)

            Async.StartWithContinuations(
                work,
                (fun _ -> lock testSync (fun () -> outcome.Value <- Some "replied")),
                (fun ex -> lock testSync (fun () -> outcome.Value <- Some $"errored:{ex.Message}")),
                (fun _ -> lock testSync (fun () -> outcome.Value <- Some "cancelled")),
                ct
            )

            equal
                expect
                $"{label}: ended as cancelled"
                "cancelled"
                (awaitSettled (fun () -> lock testSync (fun () -> outcome.Value)))

        // 1. Single call (JSON & CBOR): handler raises OperationCanceledException when request token is cancelled.
        let completeCalled = ref 0

        let runSingleCancel (cancelIn: string) =
            use cts = new System.Threading.CancellationTokenSource()
            completeCalled.Value <- 0

            let cancelImpl: Inventory.Server<string> = {
                implementation with
                    count =
                        fun _ () -> async {
                            if cancelIn = "handler" then
                                cts.Cancel()
                                return raise (System.OperationCanceledException())
                            else
                                return Ok 7
                        }
            }

            let cancelEntry: DispatchEntry<string> =
                if cancelIn = "decoder" then
                    {
                        Method = Inventory.Methods.count.Method
                        Read =
                            fun _ ->
                                cts.Cancel()
                                raise (System.OperationCanceledException())
                    }
                else
                    DispatchEntry.ofBinding Inventory.Methods.count cancelImpl.count

            let cancelTable =
                match Server.register [ cancelEntry ] with
                | Ok t -> t
                | Error e -> failwithf "%A" e

            let cancelHost =
                ServerHost.defaults BodyLimit.Unbounded (fun p a -> async {
                    if cancelIn = "admit" then
                        cts.Cancel()
                        return raise (System.OperationCanceledException())
                    else
                        return! admit p a
                })
                |> ServerHost.withComplete (fun _ _ _ -> async {
                    completeCalled.Value <- completeCalled.Value + 1

                    if cancelIn = "complete" then
                        cts.Cancel()
                        return raise (System.OperationCanceledException())
                })
                |> ServerHost.withOnFault recordFault

            if cancelIn = "pre" then
                cts.Cancel()

            runExpectingCancelled
                $"single cancel ({cancelIn})"
                cts.Token
                (Server.serve cancelHost cancelTable clerk (request "Inventory/count" "{}"))

            if cancelIn <> "complete" then
                equal expect $"single cancel ({cancelIn}) skipped Complete" 0 completeCalled.Value

        for where in [ "pre"; "decoder"; "admit"; "handler"; "complete" ] do
            runSingleCancel where

        // Binary single call cancellation
        do
            use cts = new System.Threading.CancellationTokenSource()

            let cancelImpl: Inventory.Server<string> = {
                implementation with
                    count =
                        fun _ () -> async {
                            cts.Cancel()
                            return raise (System.OperationCanceledException())
                        }
            }

            let cancelTable =
                match Server.register (Inventory.entries cancelImpl) with
                | Ok t -> t
                | Error e -> failwithf "%A" e

            let cancelHost =
                ServerHost.defaults BodyLimit.Unbounded admit
                |> ServerHost.withOnFault recordFault

            let cborCountBody =
                match Request.writeBinary Inventory.Methods.count.Method [] with
                | Ok b -> b
                | Error reason -> failwith reason

            runExpectingCancelled
                "binary cancel (handler)"
                cts.Token
                (Server.serveBinary cancelHost cancelTable clerk {
                    Method = "POST"
                    Route = "Inventory/count"
                    Headers = [ "Content-Type", Encoding.mediaType Encoding.Binary; Negotiation.Header, "2" ]
                    Body = cborCountBody
                })

        // 2. Serial batch (BatchConcurrency = 1): cancelling in member 1 (decoder, admit, handler, or complete) runs no later member.
        let lineJson =
            JObj [
                "bins", JArr [ JStr "A1"; JStr "B2" ]
                "onHand", JInt 3
                "sku", JStr "A-1"
                "status", JStr "Available"
                "unitPrice", JStr "12.5"
            ]

        let runSerialBatchCancel (cancelIn: string) =
            use cts = new System.Threading.CancellationTokenSource()
            let ranLater = ref false

            let impl: Inventory.Server<string> = {
                implementation with
                    get =
                        fun _ args -> async {
                            if args.Sku = "first" && cancelIn = "handler" then
                                cts.Cancel()
                                return raise (System.OperationCanceledException())
                            elif args.Sku = "second" then
                                ranLater.Value <- true
                                return Ok line
                            else
                                return Ok line
                        }
                    put =
                        fun _ _ -> async {
                            ranLater.Value <- true
                            return Ok()
                        }
            }

            let getEntry =
                if cancelIn = "decoder" then
                    let orig = DispatchEntry.ofBinding Inventory.Methods.get impl.get

                    {
                        orig with
                            Read =
                                fun text ->
                                    if text.Contains "\"first\"" then
                                        cts.Cancel()
                                        raise (System.OperationCanceledException())
                                    else
                                        orig.Read text
                    }
                else
                    DispatchEntry.ofBinding Inventory.Methods.get impl.get

            let profiles =
                match
                    Server.registerProfiles [ getEntry; DispatchEntry.ofBinding Inventory.Methods.put impl.put ] [] []
                with
                | Ok t -> t
                | Error e -> failwithf "%A" e

            let batchHost =
                ServerHost.defaults BodyLimit.Unbounded (fun p a -> async {
                    match a.Kind with
                    | AdmissionKind.Call { Arguments = [ "sku", VStr "first" ] } when cancelIn = "admit" ->
                        cts.Cancel()
                        return raise (System.OperationCanceledException())
                    | _ -> return! admit p a
                })
                |> ServerHost.withBatchConcurrency 1
                |> ServerHost.withComplete (fun _ a _ -> async {
                    match a.Kind with
                    | AdmissionKind.Call { Arguments = [ "sku", VStr "first" ] } when cancelIn = "complete" ->
                        cts.Cancel()
                        return raise (System.OperationCanceledException())
                    | _ -> ()
                })
                |> ServerHost.withOnFault recordFault

            let body =
                match
                    Batch.write [
                        {
                            Method = "Inventory.get"
                            Schema = 2
                            Arguments = JObj [ "sku", JStr "first" ]
                            Key = None
                        }
                        {
                            Method = "Inventory.get"
                            Schema = 2
                            Arguments = JObj [ "sku", JStr "second" ]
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

            let jobs = JobMemory.store<Principal> (fun () -> "unused")

            runExpectingCancelled
                $"serial batch cancel ({cancelIn})"
                cts.Token
                (Server.serveProfiles batchHost jobs profiles clerk {
                    Method = "POST"
                    Route = Batch.Route
                    Headers = [ "Content-Type", "application/json" ]
                    Body = body
                })

            equal expect $"serial batch cancel ({cancelIn}) ran no later member" false ranLater.Value

        for where in [ "decoder"; "admit"; "handler"; "complete" ] do
            runSerialBatchCancel where

        // 3. Concurrent ReadSpan (BatchConcurrency = 2) followed by WritesHost barrier and trailing read:
        //    cancelling read 1 via OCE stops reads 3, 4, the WritesHost barrier, and the trailing read.
        do
            use cts = new System.Threading.CancellationTokenSource()
            let started = ResizeArray<string>()

            let impl: Inventory.Server<string> = {
                implementation with
                    get =
                        fun _ args -> async {
                            lock testSync (fun () -> started.Add args.Sku)

                            if args.Sku = "R1" then
                                cts.Cancel()
                                return raise (System.OperationCanceledException())
                            else
                                return Ok line
                        }
                    put =
                        fun _ _ -> async {
                            lock testSync (fun () -> started.Add "PUT")
                            return Ok()
                        }
            }

            let profiles =
                match Server.registerProfiles (Inventory.entries impl) [] [] with
                | Ok t -> t
                | Error e -> failwithf "%A" e

            let concurrentHost =
                ServerHost.defaults BodyLimit.Unbounded admit
                |> ServerHost.withBatchConcurrency 2
                |> ServerHost.withOnFault recordFault

            let body =
                match
                    Batch.write [
                        {
                            Method = "Inventory.get"
                            Schema = 2
                            Arguments = JObj [ "sku", JStr "R1" ]
                            Key = None
                        }
                        {
                            Method = "Inventory.get"
                            Schema = 2
                            Arguments = JObj [ "sku", JStr "R2" ]
                            Key = None
                        }
                        {
                            Method = "Inventory.get"
                            Schema = 2
                            Arguments = JObj [ "sku", JStr "R3" ]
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
                            Arguments = JObj [ "sku", JStr "R4" ]
                            Key = None
                        }
                    ]
                with
                | Ok text -> Hash.utf8Bytes text
                | Error reason -> failwith reason

            let jobs = JobMemory.store<Principal> (fun () -> "unused")

            runExpectingCancelled
                "concurrent ReadSpan cancel stops remaining reads and WritesHost barrier"
                cts.Token
                (Server.serveProfiles concurrentHost jobs profiles clerk {
                    Method = "POST"
                    Route = Batch.Route
                    Headers = [ "Content-Type", "application/json" ]
                    Body = body
                })

            let ran = lock testSync (fun () -> List.ofSeq started)
            equal expect "only R1 ran before concurrent span cancelled" [ "R1" ] ran

        // 4. Job start cancellation (Admit raises OCE when request token is cancelled) and stream producer cancellation.
        do
            use jobCts = new System.Threading.CancellationTokenSource()

            let profiles =
                match
                    Server.registerProfiles
                        (Inventory.entries implementation)
                        (Inventory.jobs implementation)
                        (Inventory.streams implementation)
                with
                | Ok t -> t
                | Error e -> failwithf "%A" e

            let cancelJobHost =
                ServerHost.defaults BodyLimit.Unbounded (fun _ _ -> async {
                    jobCts.Cancel()
                    return raise (System.OperationCanceledException())
                })
                |> ServerHost.withOnFault recordFault

            let jobs = JobMemory.store<Principal> (fun () -> "unused")

            runExpectingCancelled
                "job start cancel in Admit"
                jobCts.Token
                (Server.serveProfiles cancelJobHost jobs profiles clerk (request "Inventory/export" "{}"))

        do
            use streamCts = new System.Threading.CancellationTokenSource()
            let chunks = ResizeArray<byte[]>()

            let cancelStreamImpl: Inventory.Server<string> = {
                implementation with
                    watch =
                        fun _ _ _ -> async {
                            streamCts.Cancel()
                            return raise (System.OperationCanceledException())
                        }
            }

            let streamProfiles =
                match Server.registerProfiles [] [] (Inventory.streams cancelStreamImpl) with
                | Ok t -> t
                | Error e -> failwithf "%A" e

            let streamHost =
                ServerHost.defaults BodyLimit.Unbounded admit
                |> ServerHost.withOnFault recordFault

            let jobs = JobMemory.store<Principal> (fun () -> "unused")

            let streamReq: ServerRequest = {
                Method = "POST"
                Route = "Inventory/watch"
                Headers = [
                    "Content-Type", "application/json"
                    "Accept", Stream.MediaType
                    Negotiation.Header, "2"
                ]
                Body = Hash.utf8Bytes """{"filter":{"$type":"All"}}"""
            }

            match now (Server.serveProfiles streamHost jobs streamProfiles clerk streamReq) with
            | ServerAnswer.Streaming streaming ->
                runExpectingCancelled
                    "stream producer cancel via OCE"
                    streamCts.Token
                    (streaming.Body(fun bytes -> async {
                        chunks.Add bytes
                        return true
                    }))

                equal expect "cancelled stream wrote no Failed frame" 0 chunks.Count
            | ServerAnswer.Reply r -> expect $"expected streaming answer, got {r.Status}" false

        equal expect "no cancellation path reached OnFault" 0 (lock testSync (fun () -> faults.Count))

    case
        "watching a job passes host.Admit naming the job's method, refuses without reading, and excludes recorded replies"
    <| fun expect ->
        let profiles =
            match
                Server.registerProfiles
                    (Inventory.entries implementation)
                    (Inventory.jobs implementation)
                    (Inventory.streams implementation)
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let memory = JobMemory<Principal>(fun () -> "job-admit-1")
        let jobs = memory.Store
        let seenAdmissions = ResizeArray<Principal * Admission>()
        let completions = ResizeArray<Admission>()
        let faults = ResizeArray<string * Principal * exn>()

        let mutable nextWatchDecision: (Principal -> Admission -> Async<AdmissionResult<string>>) option =
            None

        let watchHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) (fun principal admission -> async {
                seenAdmissions.Add(principal, admission)

                match admission.Kind, nextWatchDecision with
                | AdmissionKind.Watch _, Some decide -> return! decide principal admission
                | _ -> return! admit principal admission
            })
            |> ServerHost.withScheduleJob ServerHost.scheduleNow
            |> ServerHost.withComplete (fun _ admission _ -> async { completions.Add admission })
            |> ServerHost.withOnFault (fun m p _ ex -> faults.Add(m, p, ex))

        let watchReq (handle: string) : ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes $"""{{"handle":"{handle}"}}"""
        }

        // Start a job as clerk; it completes immediately with [| 1uy; 2uy; 3uy |].
        match now (Server.serveProfiles watchHost jobs profiles clerk (request "Inventory/export" "{}")) with
        | ServerAnswer.Reply r -> equal expect "job start status" 202 r.Status
        | ServerAnswer.Streaming _ -> expect "job start must not stream" false

        seenAdmissions.Clear()
        completions.Clear()

        // 1. Unknown handle and foreign principal's handle both answer 404 NotFound without calling Admit (spec 13.2/13.5).
        match now (Server.serveProfiles watchHost jobs profiles clerk (watchReq "no-such-handle")) with
        | ServerAnswer.Reply r ->
            equal expect "unknown handle status" 404 r.Status

            equal
                expect
                "unknown handle envelope"
                (Ok(CallError.Rejected(Category.NotFound, "no job is held under this handle")))
                (envelope r)
        | ServerAnswer.Streaming _ -> expect "unknown handle must not stream" false

        match now (Server.serveProfiles watchHost jobs profiles reader (watchReq "job-admit-1")) with
        | ServerAnswer.Reply r ->
            equal expect "foreign principal status" 404 r.Status

            equal
                expect
                "foreign principal envelope"
                (Ok(CallError.Rejected(Category.NotFound, "no job is held under this handle")))
                (envelope r)
        | ServerAnswer.Streaming _ -> expect "foreign principal must not stream" false

        equal expect "neither unknown nor foreign handle called Admit" 0 seenAdmissions.Count

        // 2. A watch the host refuses (e.g. authority withdrawn after start) is refused and reads nothing.
        let authRefusal = CallError.Rejected(Category.Auth, "stock.export was revoked")

        nextWatchDecision <- Some(fun _ _ -> async { return AdmissionResult.Refuse authRefusal })

        match now (Server.serveProfiles watchHost jobs profiles clerk (watchReq "job-admit-1")) with
        | ServerAnswer.Reply r ->
            equal expect "refused watch status" 403 r.Status
            equal expect "refused watch envelope" (Ok authRefusal) (envelope r)
            expect "refused watch leaks no job state" (not (r.Body.Value.Contains "succeeded"))
        | ServerAnswer.Streaming _ -> expect "refused watch must not stream" false

        equal expect "refused watch called Admit once" 1 seenAdmissions.Count

        equal
            expect
            "refused watch passed job method and Watch kind"
            (clerk, "Inventory.export", AdmissionKind.Watch "job-admit-1")
            (let p, a = seenAdmissions.[0] in p, MethodDescriptor.name a.Method, a.Kind)

        equal expect "refused watch did not call Complete" 0 completions.Count
        seenAdmissions.Clear()

        // 3. Rate-limit refusal on $watch answers 429 and reads nothing.
        let rateRefusal = CallError.Rejected(Category.RateLimit 30, "too many watches")
        nextWatchDecision <- Some(fun _ _ -> async { return AdmissionResult.Refuse rateRefusal })

        match now (Server.serveProfiles watchHost jobs profiles clerk (watchReq "job-admit-1")) with
        | ServerAnswer.Reply r ->
            equal expect "rate-limited watch status" 429 r.Status
            equal expect "rate-limited watch envelope" (Ok rateRefusal) (envelope r)
        | ServerAnswer.Streaming _ -> expect "rate-limited watch must not stream" false

        seenAdmissions.Clear()

        // 4. RecordedReply is never replayed for a watch: any Replay case answers 500 host fault and reads nothing.
        for label, recorded in
            [
                "Result", RecordedReply.Result(Some "7")
                "Job",
                RecordedReply.Job {
                    Handle = "job-admit-1"
                    State = JobState.Queued
                }
                "Error", RecordedReply.Error(CallError.Refused(RefusalReason.Policy, "recorded"))
            ] do
            nextWatchDecision <- Some(fun _ _ -> async { return AdmissionResult.Replay recorded })

            match now (Server.serveProfiles watchHost jobs profiles clerk (watchReq "job-admit-1")) with
            | ServerAnswer.Reply r -> equal expect $"Replay({label}) on watch answers 500" 500 r.Status
            | ServerAnswer.Streaming _ -> expect $"Replay({label}) on watch must not stream" false

        seenAdmissions.Clear()

        // 5. Throwing Admit on $watch reports once to OnFault and answers 500 without leaking exception text.
        let watchBoom = System.InvalidOperationException("secret-watch-admit-boom")
        nextWatchDecision <- Some(fun _ _ -> async { return raise watchBoom })

        match now (Server.serveProfiles watchHost jobs profiles clerk (watchReq "job-admit-1")) with
        | ServerAnswer.Reply r ->
            equal expect "throwing watch admit status" 500 r.Status

            equal
                expect
                "throwing watch admit envelope"
                (Ok(CallError.Rejected(Category.System, "the host failed")))
                (envelope r)

            expect "throwing watch admit leaks no secret" (not (r.Body.Value.Contains "secret-watch-admit-boom"))
        | ServerAnswer.Streaming _ -> expect "throwing watch admit must not stream" false

        equal expect "throwing watch admit reported once to OnFault" 1 faults.Count

        equal
            expect
            "throwing watch admit fault details"
            ("Inventory.export", clerk, "secret-watch-admit-boom")
            (let m, p, ex = faults.[0] in m, p, ex.Message)

        faults.Clear()
        seenAdmissions.Clear()

        // 6. Request cancellation during watch Admit ends as cancelled without calling OnFault.
        use watchCts = new System.Threading.CancellationTokenSource()

        nextWatchDecision <-
            Some(fun _ _ -> async {
                watchCts.Cancel()
                return raise (System.OperationCanceledException())
            })

        let cancelOutcome = ref (None: string option)

        Async.StartWithContinuations(
            Server.serveProfiles watchHost jobs profiles clerk (watchReq "job-admit-1"),
            (fun _ -> cancelOutcome.Value <- Some "ok"),
            (fun ex -> cancelOutcome.Value <- Some $"ex:{ex.Message}"),
            (fun _ -> cancelOutcome.Value <- Some "cancelled"),
            watchCts.Token
        )

        equal expect "cancelled watch admit ended via ccont" (Some "cancelled") cancelOutcome.Value
        equal expect "cancelled watch admit did not call OnFault" 0 faults.Count
        seenAdmissions.Clear()

        // 7. A watch the host admits behaves as today: streams the terminal job document and end frame, without Complete.
        nextWatchDecision <- None

        match now (Server.serveProfiles watchHost jobs profiles clerk (watchReq "job-admit-1")) with
        | ServerAnswer.Reply r -> expect $"admitted watch should stream, got {r.Status}" false
        | ServerAnswer.Streaming streaming ->
            equal expect "admitted watch status" 200 streaming.Status
            let chunks = ResizeArray<byte[]>()

            now (
                streaming.Body(fun bytes -> async {
                    chunks.Add bytes
                    return true
                })
            )

            let body = chunks |> Seq.collect id |> Array.ofSeq

            match Stream.read (Job.ofJson Inventory.Methods.export.Method) body with
            | Ok frames ->
                equal expect "admitted watch frame count" 2 frames.Length

                match frames.[0] with
                | Frame.Item job ->
                    equal expect "watched handle" "job-admit-1" job.Handle
                    equal expect "watched terminal state" (JobState.Succeeded(Some "\"AQID\"")) job.State
                | other -> expect (sprintf "expected item frame, got %A" other) false

                equal expect "admitted watch ends with Frame.End" Frame.End frames.[1]
            | Error e -> expect (sprintf "watch stream read failed: %A" e) false

        equal expect "admitted watch called Admit once" 1 seenAdmissions.Count
        equal expect "admitted watch did not call Complete" 0 completions.Count

        // 8. A job forgotten while Admit is awaiting answers 404 NotFound once Admit returns Run.
        nextWatchDecision <-
            Some(fun _ _ -> async {
                memory.Forget "job-admit-1"
                return AdmissionResult.Run "clerk"
            })

        match now (Server.serveProfiles watchHost jobs profiles clerk (watchReq "job-admit-1")) with
        | ServerAnswer.Reply r ->
            equal expect "forgotten during admit status" 404 r.Status

            equal
                expect
                "forgotten during admit envelope"
                (Ok(CallError.Rejected(Category.NotFound, "no job is held under this handle")))
                (envelope r)
        | ServerAnswer.Streaming _ -> expect "forgotten during admit must not stream" false

    case "a ServerHost states its BodyLimit explicitly and enforces Bytes vs Unbounded"
    <| fun expect ->
        // Compile-time signature check: ServerHost.defaults requires a BodyLimit argument.
        let defaultsFn
            : BodyLimit -> (Principal -> Admission -> Async<AdmissionResult<string>>) -> ServerHost<Principal, string> =
            ServerHost.defaults

        let boundedHost = defaultsFn (BodyLimit.Bytes 20) admit
        let unboundedHost = defaultsFn BodyLimit.Unbounded admit
        let resizedHost = boundedHost |> ServerHost.withMaxBodyBytes (BodyLimit.Bytes 128)

        equal expect "bounded host stores Bytes" (BodyLimit.Bytes 20) boundedHost.MaxBodyBytes
        equal expect "unbounded host stores Unbounded" BodyLimit.Unbounded unboundedHost.MaxBodyBytes
        equal expect "withMaxBodyBytes updates limit" (BodyLimit.Bytes 128) resizedHost.MaxBodyBytes

        // Body > 20 bytes is refused 413 under BodyLimit.Bytes 20 and accepted under BodyLimit.Unbounded.
        let bigBody = """{"quantity":1,"sku":"A-1"}"""
        expect "test body exceeds 20 bytes" (bigBody.Length > 20)

        let refusedReply =
            now (Server.serve boundedHost table clerk (request "Inventory/reserve" bigBody))

        equal expect "bounded host refuses oversized body with 413" 413 refusedReply.Status

        match envelope refusedReply with
        | Ok(CallError.Decode(DecodeSubject.Arguments, [ err ])) ->
            equal expect "oversized body decode code" DecodeCode.LimitExceeded err.Code
        | other -> expect (sprintf "expected LimitExceeded decode error, got %A" other) false

        let acceptedReply =
            now (Server.serve unboundedHost table clerk (request "Inventory/reserve" bigBody))

        equal expect "unbounded host accepts body" 200 acceptedReply.Status

        // Bounded host also enforces BodyLimit on $watch.
        let profiles =
            match Server.registerProfiles [] (Inventory.jobs implementation) [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobMemory.store<Principal> (fun () -> "unused")

        let bigWatchReq: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes """{"handle":"a-handle-longer-than-twenty-bytes"}"""
        }

        match now (Server.serveProfiles boundedHost jobs profiles clerk bigWatchReq) with
        | ServerAnswer.Reply r -> equal expect "bounded host refuses oversized $watch with 413" 413 r.Status
        | ServerAnswer.Streaming _ -> expect "oversized $watch must not stream" false

    case "finished job is evicted after its hold time on a virtual clock and watch answers unknown"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let mutable clockNow = System.TimeSpan.Zero
        let mutable seqNo = 0

        let mint () =
            seqNo <- seqNo + 1
            $"job-ttl-{seqNo}"

        let jobs =
            JobMemory.storeWith<Principal> mint (fun () -> clockNow) (System.TimeSpan.FromSeconds 30.0) 16

        let admitCalls = ref 0

        let countingHost =
            ServerHost.defaults BodyLimit.Unbounded (fun p a -> async {
                admitCalls.Value <- admitCalls.Value + 1
                return! host.Admit p a
            })

        let profiles =
            match Server.registerProfiles [] (Inventory.jobs implementation) [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        // Start a job that finishes immediately at t = 0, and another that finishes with a failure at t = 10s.
        let r1 =
            startJobOnPort ServerHost.scheduleNow jobs clerk d (fun _ -> async.Return(Ok(Some "\"AQID\"")))

        clockNow <- System.TimeSpan.FromSeconds 10.0

        let r2 =
            startJobOnPort ServerHost.scheduleNow jobs clerk d (fun _ -> async.Return(Error(CallError.Declined "nope")))

        match r1, r2 with
        | Ok j1, Ok j2 ->
            // At t = 29.999s, j1 is still within its 30s hold time.
            clockNow <- System.TimeSpan.FromMilliseconds 29999.0
            expect "j1 still held just before hold duration" ((findJobFor jobs clerk j1.Handle).IsSome)
            expect "j2 still held" ((findJobFor jobs clerk j2.Handle).IsSome)

            // At t = 30.0s, j1 has reached its hold duration and is evicted; j2 (finished at 10s) remains.
            clockNow <- System.TimeSpan.FromSeconds 30.0
            equal expect "j1 gone at hold duration" None (findJobFor jobs clerk j1.Handle)
            expect "j2 still held at t=30s" ((findJobFor jobs clerk j2.Handle).IsSome)

            // Watching the evicted job answers 404 NotFound without calling host.Admit.
            let watchReq (handle: string) : ServerRequest = {
                Method = "POST"
                Route = Job.WatchRoute
                Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
                Body = Hash.utf8Bytes ($"""{{"handle":"{handle}"}}""")
            }

            let beforeAdmit = admitCalls.Value

            match now (Server.serveProfiles countingHost jobs profiles clerk (watchReq j1.Handle)) with
            | ServerAnswer.Reply r ->
                equal expect "watch on expired job answers 404" 404 r.Status

                match envelope r with
                | Ok(CallError.Rejected(Category.NotFound, _)) -> ()
                | other -> expect (sprintf "expected NotFound envelope, got %A" other) false

                equal expect "watch on expired job did not call Admit" beforeAdmit admitCalls.Value
            | ServerAnswer.Streaming _ -> expect "watch on expired job must not stream" false

            // At t = 40.0s, failed job j2 is also evicted.
            clockNow <- System.TimeSpan.FromSeconds 40.0
            equal expect "failed job j2 gone after its hold duration" None (findJobFor jobs clerk j2.Handle)
        | other -> expect (sprintf "jobs did not start: %A" other) false

    case "finished job count bound holds under a burst and Forget frees a slot"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let mutable clockNow = System.TimeSpan.Zero
        let mutable seqNo = 0

        let mint () =
            seqNo <- seqNo + 1
            $"job-cap-{seqNo}"

        let memory =
            JobMemory<Principal>(mint, (fun () -> clockNow), System.TimeSpan.FromHours 1.0, 3)

        let jobs = memory.Store

        let profiles =
            match Server.registerProfiles [] (Inventory.jobs implementation) [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let handles = ResizeArray<string>()

        for _ in 1..20 do
            match startJobOnPort ServerHost.scheduleNow jobs clerk d (fun _ -> async.Return(Ok(Some "\"AQID\""))) with
            | Ok j -> handles.Add j.Handle
            | Error e -> expect $"start failed: {e}" false

        // Oldest 17 finished jobs must be evicted; newest 3 must remain.
        for i in 0..16 do
            equal expect $"evicted burst job {handles.[i]}" None (findJobFor jobs clerk handles.[i])

        for i in 17..19 do
            expect $"retained burst job {handles.[i]}" ((findJobFor jobs clerk handles.[i]).IsSome)

        // Watching a count-evicted job answers 404 NotFound.
        let watchOld: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes ($"""{{"handle":"{handles.[0]}"}}""")
        }

        match now (Server.serveProfiles host jobs profiles clerk watchOld) with
        | ServerAnswer.Reply r ->
            equal expect "watch on count-evicted job answers 404" 404 r.Status

            match envelope r with
            | Ok(CallError.Rejected(Category.NotFound, _)) -> ()
            | other -> expect (sprintf "expected NotFound envelope, got %A" other) false
        | ServerAnswer.Streaming _ -> expect "watch on count-evicted job must not stream" false

        // Forgetting one of the 3 retained finished jobs frees its slot so starting one more keeps all 3 live ones.
        memory.Forget handles.[18]
        equal expect "forgotten job is gone" None (findJobFor jobs clerk handles.[18])

        match startJobOnPort ServerHost.scheduleNow jobs clerk d (fun _ -> async.Return(Ok(Some "\"AQID\""))) with
        | Ok j21 ->
            expect "oldest remaining survives when Forget freed a slot" ((findJobFor jobs clerk handles.[17]).IsSome)
            expect "newest before Forget survives" ((findJobFor jobs clerk handles.[19]).IsSome)
            expect "newly finished job is held" ((findJobFor jobs clerk j21.Handle).IsSome)
        | Error e -> expect $"start failed: {e}" false

    case "queued and running jobs survive both hold time and finished-count bursts"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let mutable clockNow = System.TimeSpan.Zero
        let mutable seqNo = 0

        let mint () =
            seqNo <- seqNo + 1
            $"job-live-{seqNo}"

        let pending = ResizeArray<unit -> unit>()

        let jobs =
            JobMemory.storeWith<Principal> mint (fun () -> clockNow) (System.TimeSpan.FromSeconds 10.0) 2

        let finishRunning = ref ignore

        let queuedJob =
            match startJobOnPort pending.Add jobs clerk d (fun _ -> Async.FromContinuations(fun _ -> ())) with
            | Ok j -> j
            | Error e -> failwith e

        let runningJob =
            match
                startJobOnPort pending.Add jobs clerk d (fun _ ->
                    Async.FromContinuations(fun (resume, _, _) ->
                        finishRunning.Value <- fun () -> resume (Ok(Some "\"AQID\""))))
            with
            | Ok j -> j
            | Error e -> failwith e

        // Start only the second job so queuedJob stays Queued and runningJob stays Running.
        pending.[1] ()

        equal
            expect
            "queuedJob is Queued"
            (Some JobState.Queued)
            (findJobFor jobs clerk queuedJob.Handle |> Option.map _.State)

        equal
            expect
            "runningJob is Running"
            (Some(JobState.Running None))
            (findJobFor jobs clerk runningJob.Handle |> Option.map _.State)

        // Advance clock far past holdDuration and run a burst of finished jobs exceeding maxFinished.
        clockNow <- System.TimeSpan.FromHours 2.0

        for _ in 1..10 do
            match startJobOnPort pending.Add jobs clerk d (fun _ -> async.Return(Ok(Some "\"AQID\""))) with
            | Ok j ->
                pending.[pending.Count - 1] ()
                let _ = j
                ()
            | Error e -> expect $"burst start failed: {e}" false

        clockNow <- System.TimeSpan.FromHours 3.0

        equal
            expect
            "queued job survives time and count eviction"
            (Some JobState.Queued)
            (findJobFor jobs clerk queuedJob.Handle |> Option.map _.State)

        equal
            expect
            "running job survives time and count eviction"
            (Some(JobState.Running None))
            (findJobFor jobs clerk runningJob.Handle |> Option.map _.State)

        // Now finish the running job at t = 3h: its hold time starts from finish time (3h), not start time (0).
        finishRunning.Value()

        let settledRunning =
            awaitSettled (fun () ->
                match findJobFor jobs clerk runningJob.Handle with
                | Some({ State = JobState.Succeeded _ } as j) -> Some j.State
                | _ -> None)

        equal expect "running job finished at 3h" (JobState.Succeeded(Some "\"AQID\"")) settledRunning
        expect "running job is held right after finishing at 3h" ((findJobFor jobs clerk runningJob.Handle).IsSome)

        clockNow <- System.TimeSpan.FromHours 3.0 + System.TimeSpan.FromSeconds 9.0
        expect "finished running job still held 9s after finish" ((findJobFor jobs clerk runningJob.Handle).IsSome)

        clockNow <- System.TimeSpan.FromHours 3.0 + System.TimeSpan.FromSeconds 10.0
        equal expect "finished running job evicted 10s after finish" None (findJobFor jobs clerk runningJob.Handle)

        // Queued job still survives even after runningJob was evicted.
        equal
            expect
            "queued job still survives"
            (Some JobState.Queued)
            (findJobFor jobs clerk queuedJob.Handle |> Option.map _.State)

    case "active watch still receives terminal state and end when maxFinished is zero"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let mutable clockNow = System.TimeSpan.Zero

        let jobs =
            JobMemory.storeWith<Principal>
                (fun () -> "job-zero-cap-1")
                (fun () -> clockNow)
                (System.TimeSpan.FromSeconds 30.0)
                0

        let parkedHost = host |> ServerHost.withScheduleJob ignore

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
            now (Server.serveProfiles parkedHost jobs profiles clerk (request "Inventory/export" "{}"))

        let watchReq: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes """{"handle":"job-zero-cap-1"}"""
        }

        match now (Server.serveProfiles parkedHost jobs profiles clerk watchReq) with
        | ServerAnswer.Streaming reply ->
            let finished = ref false
            let chunks = ResizeArray<byte[]>()

            Async.StartWithContinuations(
                reply.Body(fun chunk -> async {
                    chunks.Add chunk
                    return true
                }),
                (fun () -> finished.Value <- true),
                ignore,
                ignore
            )

            completeJob jobs "job-zero-cap-1" (Ok(Some "\"AQID\""))
            awaitSettled (fun () -> if finished.Value then Some() else None)
            equal expect "active watch completed cleanly" true finished.Value

            equal
                expect
                "finished job immediately evicted at maxFinished=0"
                None
                (findJobFor jobs clerk "job-zero-cap-1")

            let frames = Stream.read (Job.ofJson d) (Array.concat chunks)

            equal
                expect
                "active watch received terminal succeeded frame and Frame.End"
                (Ok [
                    Frame.Item {
                        Handle = "job-zero-cap-1"
                        State = JobState.Queued
                    }
                    Frame.Item {
                        Handle = "job-zero-cap-1"
                        State = JobState.Succeeded(Some "\"AQID\"")
                    }
                    Frame.End
                ])
                frames
        | ServerAnswer.Reply r -> expect $"expected streaming watch, got {r.Status}" false

    case
        "Trace.tryRead, Trace.isTraceparent and Trace.tryFromHeaders accept every well-formed v00 shape, reject every malformed class and never throw"
    <| fun expect ->
        let validCases = [
            "standard", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "flags 00", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-00"
            "flags 02", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-02"
            "flags ff", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-ff"
            "min trace trailing 1", "00-00000000000000000000000000000001-0000000000000001-00"
            "min trace leading 1", "00-10000000000000000000000000000000-1000000000000000-01"
            "all hex digits", "00-0123456789abcdef0123456789abcdef-fedcba9876543210-a9"
            "max hex digits", "00-ffffffffffffffffffffffffffffffff-ffffffffffffffff-ff"
        ]

        for label, value in validCases do
            equal expect $"isTraceparent ({label})" true (Trace.isTraceparent value)
            equal expect $"tryRead ({label})" (Some value) (Trace.tryRead value)

        let malformedCases = [
            "empty", ""
            "short (54 chars)", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-0"
            "long (56 chars)", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-010"
            "trailing extension", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01-extra"
            "leading space", " 00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "trailing space", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01 "
            "leading tab", "\t00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "trailing crlf", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01\r\n"
            "version ff", "ff-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "version 01", "01-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "version 0a", "0a-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "version 10", "10-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "version uppercase", "0A-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "uppercase trace start", "00-Abf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "uppercase trace mid", "00-4bf92f3577b34da6A3ce929d0e0e4736-00f067aa0ba902b7-01"
            "uppercase trace end", "00-4bf92f3577b34da6a3ce929d0e0e473F-00f067aa0ba902b7-01"
            "uppercase parent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00F067aa0ba902b7-01"
            "uppercase flags", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-0A"
            "all-zero trace id", "00-00000000000000000000000000000000-00f067aa0ba902b7-01"
            "all-zero parent id", "00-4bf92f3577b34da6a3ce929d0e0e4736-0000000000000000-01"
            "both ids all-zero", "00-00000000000000000000000000000000-0000000000000000-00"
            "wrong first delimiter", "00_4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "wrong second delimiter", "00-4bf92f3577b34da6a3ce929d0e0e4736_00f067aa0ba902b7-01"
            "wrong third delimiter", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7_01"
            "shifted delimiters 31/17", "00-4bf92f3577b34da6a3ce929d0e0e473-600f067aa0ba902b7-01"
            "shifted delimiters 33/15", "00-4bf92f3577b34da6a3ce929d0e0e47360-0f067aa0ba902b7-01"
            "non-hex g in trace", "00-4bf92f3577b34da6g3ce929d0e0e4736-00f067aa0ba902b7-01"
            "non-hex z in parent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067az0ba902b7-01"
            "non-hex g in flags", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-0g"
            "nul byte in trace", "00-4bf92f3577b34da6\u00003ce929d0e0e4736-00f067aa0ba902b7-01"
            "comma-joined pair",
            "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01, 00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            "unicode digits", "00-\u0664bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
        ]

        for label, value in malformedCases do
            equal expect $"isTraceparent rejects ({label})" false (Trace.isTraceparent value)
            equal expect $"tryRead rejects ({label})" None (Trace.tryRead value)

        // Arbitrary text and null inputs never throw on .NET or under Fable.
        let arbitraryInputs = [
            Unchecked.defaultof<string>
            ""
            "-"
            "---"
            String.replicate 200 "a"
            "\u0000\u0001\u001f\u007f"
            "{\"traceparent\":\"00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01\"}"
            string (char 0xD800) + "-not-a-traceparent"
            "00-😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀-00f067aa0ba902b7-01"
            String.replicate 55 "0"
            String.replicate 55 "-"
        ]

        for text in arbitraryInputs do
            equal expect "arbitrary input isTraceparent is false" false (Trace.isTraceparent text)
            equal expect "arbitrary input tryRead is None" None (Trace.tryRead text)

        // Header-list extraction: case-insensitive single header accepted; absent, malformed, or repeated -> None.
        let tp1 = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
        let tp2 = "00-11111111111111111111111111111111-2222222222222222-00"

        equal expect "absent header" None (Trace.tryFromHeaders [])
        equal expect "other headers only" None (Trace.tryFromHeaders [ "Content-Type", "application/json" ])
        equal expect "single lowercase" (Some tp1) (Trace.tryFromHeaders [ "traceparent", tp1 ])
        equal expect "single mixed-case" (Some tp1) (Trace.tryFromHeaders [ "Traceparent", tp1 ])
        equal expect "single uppercase" (Some tp1) (Trace.tryFromHeaders [ "TRACEPARENT", tp1 ])

        equal
            expect
            "single among other headers"
            (Some tp1)
            (Server.statedTraceparent [
                "Authorization", "Bearer tok"
                "Traceparent", tp1
                "Accept", "application/json"
            ])

        equal expect "single malformed" None (Trace.tryFromHeaders [ "traceparent", "not-valid" ])

        equal
            expect
            "repeated two valid same case"
            None
            (Trace.tryFromHeaders [ "traceparent", tp1; "traceparent", tp2 ])

        equal
            expect
            "repeated two valid mixed case"
            None
            (Trace.tryFromHeaders [ "traceparent", tp1; "Traceparent", tp2 ])

        equal
            expect
            "repeated valid then malformed"
            None
            (Trace.tryFromHeaders [ "traceparent", tp1; "Traceparent", "bad" ])

        equal
            expect
            "repeated malformed then valid"
            None
            (Trace.tryFromHeaders [ "traceparent", "bad"; "traceparent", tp1 ])

        equal
            expect
            "null header name/value never throws"
            None
            (Trace.tryFromHeaders [ Unchecked.defaultof<string>, Unchecked.defaultof<string> ])

    case
        "server threads the request traceparent to admission, completion and fault sink across single, binary, batch, job, stream and watch"
    <| fun expect ->
        let tpSingle = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
        let tpBinary = "00-11111111111111111111111111111111-aaaaaaaaaaaaaaaa-01"
        let tpBatch = "00-22222222222222222222222222222222-bbbbbbbbbbbbbbbb-00"
        let tpJob = "00-33333333333333333333333333333333-cccccccccccccccc-01"
        let tpWatch = "00-44444444444444444444444444444444-dddddddddddddddd-01"
        let tpStream = "00-55555555555555555555555555555555-eeeeeeeeeeeeeeee-00"

        let sync = obj ()
        let admissions = ResizeArray<string * AdmissionKind * string option>()
        let completions = ResizeArray<string * string option * CallOutcome>()
        let faults = ResizeArray<string * Principal * string option * string>()

        let clearAll () =
            lock sync (fun () ->
                admissions.Clear()
                completions.Clear()
                faults.Clear())

        let snapshot () =
            lock sync (fun () -> List.ofSeq admissions, List.ofSeq completions, List.ofSeq faults)

        let mutable failNextAdmit = false
        let mutable failNextComplete = false
        let mutable failNextHandler = false
        let mutable failNextJobWork = false
        let mutable failNextStreamProd = false

        let recordingHost =
            ServerHost.defaults BodyLimit.Unbounded (fun principal admission -> async {
                lock sync (fun () ->
                    admissions.Add(MethodDescriptor.name admission.Method, admission.Kind, admission.Traceparent))

                if failNextAdmit then
                    failNextAdmit <- false
                    return failwith "admit-trace-boom"
                else
                    return! admit principal admission
            })
            |> ServerHost.withComplete (fun _ admission outcome -> async {
                lock sync (fun () ->
                    completions.Add(MethodDescriptor.name admission.Method, admission.Traceparent, outcome))

                if failNextComplete then
                    failNextComplete <- false
                    return failwith "complete-trace-boom"
            })
            |> ServerHost.withOnFault (fun methodName principal tp ex ->
                lock sync (fun () -> faults.Add(methodName, principal, tp, ex.Message)))

        let impl: Inventory.Server<string> = {
            implementation with
                count =
                    fun _ () -> async {
                        if failNextHandler then
                            failNextHandler <- false
                            return failwith "handler-trace-boom"
                        else
                            return Ok 7
                    }
                export =
                    fun _ () report -> async {
                        if failNextJobWork then
                            failNextJobWork <- false
                            return failwith "job-work-trace-boom"
                        else
                            report 1.0
                            return Ok [| 1uy; 2uy; 3uy |]
                    }
                watch =
                    fun _ _ deliver -> async {
                        if failNextStreamProd then
                            failNextStreamProd <- false
                            return failwith "stream-prod-trace-boom"
                        else
                            let! _ = deliver line
                            return Ok()
                    }
        }

        let profiles =
            match Server.registerProfiles (Inventory.entries impl) (Inventory.jobs impl) (Inventory.streams impl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        // 1. Single JSON call: valid (mixed-case header), absent, malformed, repeated; plus admit/handler/complete/decoder faults.
        clearAll ()

        let singleOk =
            now (
                Server.serve
                    recordingHost
                    profiles
                    clerk
                    (request "Inventory/count" "{}" |> withHeader "Traceparent" tpSingle)
            )

        equal expect "single JSON ok status" 200 singleOk.Status
        let adm1, cmp1, flt1 = snapshot ()
        equal expect "single JSON admission traceparent" [ Some tpSingle ] (adm1 |> List.map (fun (_, _, tp) -> tp))
        equal expect "single JSON completion traceparent" [ Some tpSingle ] (cmp1 |> List.map (fun (_, tp, _) -> tp))
        equal expect "single JSON no faults" [] flt1

        // Absent, malformed, repeated headers all yield None at admission & completion.
        for label, extraHeaders in
            [
                "absent", []
                "malformed", [ Trace.Header, "00-00000000000000000000000000000000-00f067aa0ba902b7-01" ]
                "repeated", [ Trace.Header, tpSingle; "Traceparent", tpBinary ]
            ] do
            clearAll ()

            let r = {
                request "Inventory/count" "{}" with
                    Headers = (request "Inventory/count" "{}").Headers @ extraHeaders
            }

            let reply = now (Server.serve recordingHost profiles clerk r)
            equal expect $"single JSON ({label}) status" 200 reply.Status
            let a, c, _ = snapshot ()
            equal expect $"single JSON ({label}) admission traceparent" [ None ] (a |> List.map (fun (_, _, tp) -> tp))
            equal expect $"single JSON ({label}) completion traceparent" [ None ] (c |> List.map (fun (_, tp, _) -> tp))

        // Faults on single JSON call (admit, handler, complete, decoder) all carry tpSingle.
        clearAll ()
        failNextAdmit <- true

        let _ =
            now (
                Server.serve
                    recordingHost
                    profiles
                    clerk
                    (request "Inventory/count" "{}" |> withHeader Trace.Header tpSingle)
            )

        failNextHandler <- true

        let _ =
            now (
                Server.serve
                    recordingHost
                    profiles
                    clerk
                    (request "Inventory/count" "{}" |> withHeader Trace.Header tpSingle)
            )

        failNextComplete <- true

        let _ =
            now (
                Server.serve
                    recordingHost
                    profiles
                    clerk
                    (request "Inventory/count" "{}" |> withHeader Trace.Header tpSingle)
            )

        let throwingDecoderTable =
            match
                Server.register [
                    DispatchEntry.ofBinding
                        {
                            Inventory.Methods.count with
                                DecodeArguments = fun _ -> failwith "decoder-trace-boom"
                        }
                        impl.count
                ]
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let _ =
            now (
                Server.serve
                    recordingHost
                    throwingDecoderTable
                    clerk
                    (request "Inventory/count" "{}" |> withHeader Trace.Header tpSingle)
            )

        let _, _, fltSingle = snapshot ()

        equal
            expect
            "single JSON faults carry traceparent"
            [
                "Inventory.count", clerk, Some tpSingle, "admit-trace-boom"
                "Inventory.count", clerk, Some tpSingle, "handler-trace-boom"
                "Inventory.count", clerk, Some tpSingle, "complete-trace-boom"
                "Inventory.count", clerk, Some tpSingle, "decoder-trace-boom"
            ]
            fltSingle

        // 2. Single CBOR binary call: valid traceparent at admission, completion, and fault sink.
        clearAll ()

        let cborCountBody =
            match Request.writeBinary Inventory.Methods.count.Method [] with
            | Ok b -> b
            | Error reason -> failwith reason

        let binReq: ServerRequest = {
            Method = "POST"
            Route = "Inventory/count"
            Headers = [
                "Content-Type", Encoding.mediaType Encoding.Binary
                Negotiation.Header, "2"
                Trace.Header, tpBinary
            ]
            Body = cborCountBody
        }

        let binOk = now (Server.serveBinary recordingHost profiles clerk binReq)
        equal expect "binary call ok status" 200 binOk.Status
        let admBin, cmpBin, _ = snapshot ()
        equal expect "binary admission traceparent" [ Some tpBinary ] (admBin |> List.map (fun (_, _, tp) -> tp))
        equal expect "binary completion traceparent" [ Some tpBinary ] (cmpBin |> List.map (fun (_, tp, _) -> tp))

        clearAll ()
        failNextHandler <- true
        let binErr = now (Server.serveBinary recordingHost profiles clerk binReq)
        equal expect "binary fault status" 500 binErr.Status
        let _, _, fltBin = snapshot ()

        equal expect "binary fault traceparent" [ "Inventory.count", clerk, Some tpBinary, "handler-trace-boom" ] fltBin

        // 3. Batch: every member (concurrent ReadSpan AND serial WritesHost Barrier) shares the batch request's traceparent.
        clearAll ()

        let batchBody =
            match
                Batch.write [
                    {
                        Method = "Inventory.count"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                    {
                        Method = "Inventory.get"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "A-1" ]
                        Key = None
                    }
                    {
                        Method = "Inventory.reserve"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "A-1"; "quantity", JInt 1 ]
                        Key = Some "batch-tp-res"
                    }
                    {
                        Method = "Inventory.count"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        let batchReq: ServerRequest = {
            Method = "POST"
            Route = Batch.Route
            Headers = [
                "Content-Type", "application/json"
                "Accept", "application/json"
                Trace.Header, tpBatch
            ]
            Body = batchBody
        }

        let batchHost = recordingHost |> ServerHost.withBatchConcurrency 2

        let jobs =
            JobMemory.store<Principal> (
                let mutable n = 0 in

                fun () ->
                    n <- n + 1
                    $"job-tp-{n}"
            )

        match now (Server.serveProfiles batchHost jobs profiles clerk batchReq) with
        | ServerAnswer.Reply r -> equal expect "batch ok status" 200 r.Status
        | ServerAnswer.Streaming _ -> expect "expected batch Reply" false

        let admBatch, cmpBatch, fltBatch = snapshot ()
        equal expect "batch admitted 4 members" 4 admBatch.Length

        equal
            expect
            "batch every admission carries tpBatch"
            [ Some tpBatch; Some tpBatch; Some tpBatch; Some tpBatch ]
            (admBatch |> List.map (fun (_, _, tp) -> tp))

        equal expect "batch completed 4 members" 4 cmpBatch.Length

        equal
            expect
            "batch every completion carries tpBatch"
            [ Some tpBatch; Some tpBatch; Some tpBatch; Some tpBatch ]
            (cmpBatch |> List.map (fun (_, tp, _) -> tp))

        equal expect "batch no faults" [] fltBatch

        // Fault inside batch member carries batch request's traceparent.
        clearAll ()
        failNextHandler <- true
        let _ = now (Server.serveProfiles batchHost jobs profiles clerk batchReq)
        let _, _, fltBatchErr = snapshot ()

        equal
            expect
            "batch member fault carries tpBatch"
            [ "Inventory.count", clerk, Some tpBatch, "handler-trace-boom" ]
            fltBatchErr

        // 4. Job start & background job work carry tpJob; $watch carries its OWN tpWatch (distinct from tpJob).
        clearAll ()
        let pendingWork = ResizeArray<unit -> unit>()

        let deferredJobs =
            JobMemory.store<Principal> (
                let mutable n = 0 in

                fun () ->
                    n <- n + 1
                    $"job-def-{n}"
            )

        let deferredHost = recordingHost |> ServerHost.withScheduleJob pendingWork.Add
        let jobStartReq = request "Inventory/export" "{}" |> withHeader Trace.Header tpJob

        match now (Server.serveProfiles deferredHost deferredJobs profiles clerk jobStartReq) with
        | ServerAnswer.Reply r -> equal expect "job start status" 202 r.Status
        | ServerAnswer.Streaming _ -> expect "expected job start Reply" false

        let admJob, cmpJob, fltJobStart = snapshot ()
        equal expect "job start admission traceparent" [ Some tpJob ] (admJob |> List.map (fun (_, _, tp) -> tp))
        equal expect "job start completion traceparent" [ Some tpJob ] (cmpJob |> List.map (fun (_, tp, _) -> tp))
        equal expect "job start no faults" [] fltJobStart

        // Watch the started job with a DIFFERENT traceparent (tpWatch).
        clearAll ()

        let watchReqWithTp (handle: string) (extra: (string * string) list) : ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ] @ extra
            Body = Hash.utf8Bytes $"""{{"handle":"{handle}"}}"""
        }

        match
            now (
                Server.serveProfiles
                    recordingHost
                    deferredJobs
                    profiles
                    clerk
                    (watchReqWithTp "job-def-1" [ Trace.Header, tpWatch ])
            )
        with
        | ServerAnswer.Streaming _ -> ()
        | ServerAnswer.Reply r -> expect $"expected watch Streaming, got {r.Status}" false

        let admWatch, cmpWatch, fltWatch = snapshot ()

        equal
            expect
            "watch admission sees its own tpWatch"
            [ "Inventory.export", AdmissionKind.Watch "job-def-1", Some tpWatch ]
            admWatch

        equal expect "watch does not call Complete" [] cmpWatch
        equal expect "watch no faults" [] fltWatch

        // Watch admission fault sees watch's own tpWatch.
        clearAll ()
        failNextAdmit <- true

        let _ =
            now (
                Server.serveProfiles
                    recordingHost
                    deferredJobs
                    profiles
                    clerk
                    (watchReqWithTp "job-def-1" [ Trace.Header, tpWatch ])
            )

        let _, _, fltWatchAdmit = snapshot ()

        equal
            expect
            "watch admit fault sees tpWatch"
            [ "Inventory.export", clerk, Some tpWatch, "admit-trace-boom" ]
            fltWatchAdmit

        // Watch without traceparent sees None (does NOT inherit tpJob).
        clearAll ()

        let _ =
            now (Server.serveProfiles recordingHost deferredJobs profiles clerk (watchReqWithTp "job-def-1" []))

        let admWatchNone, _, _ = snapshot ()

        equal expect "watch without header sees None" [ Some tpWatch <> None, None ] [
            true, (admWatchNone |> List.head |> (fun (_, _, tp) -> tp))
        ]

        // Background job work faulting AFTER serveProfiles returned still carries tpJob (the request that opened the job).
        clearAll ()
        failNextJobWork <- true

        for work in pendingWork do
            work ()

        let _, _, fltJobWork = snapshot ()

        equal
            expect
            "background job work fault carries tpJob"
            [ "Inventory.export", clerk, Some tpJob, "job-work-trace-boom" ]
            fltJobWork

        // 5. Stream opening & stream producer fault carry tpStream.
        clearAll ()

        let streamReq: ServerRequest = {
            Method = "POST"
            Route = "Inventory/watch"
            Headers = [
                "Content-Type", "application/json"
                Negotiation.Header, "2"
                "Accept", Stream.MediaType
                Trace.Header, tpStream
            ]
            Body = Hash.utf8Bytes """{"filter":{"$type":"All"}}"""
        }

        match now (Server.serveProfiles recordingHost jobs profiles clerk streamReq) with
        | ServerAnswer.Streaming streaming ->
            let admStream, cmpStream, fltStreamOpen = snapshot ()

            equal
                expect
                "stream opening admission carries tpStream"
                [ Some tpStream ]
                (admStream |> List.map (fun (_, _, tp) -> tp))

            equal
                expect
                "stream opening completion carries tpStream"
                [ "Inventory.watch", Some tpStream, CallOutcome.StreamOpened ]
                cmpStream

            equal expect "stream opening no faults" [] fltStreamOpen

            // Drain normal stream.
            now (streaming.Body(fun _ -> async.Return true))
        | ServerAnswer.Reply r -> expect $"expected stream Streaming, got {r.Status}" false

        // Producer fault while streaming carries tpStream.
        clearAll ()
        failNextStreamProd <- true

        match now (Server.serveProfiles recordingHost jobs profiles clerk streamReq) with
        | ServerAnswer.Streaming streaming ->
            now (streaming.Body(fun _ -> async.Return true))
            let _, _, fltStreamProd = snapshot ()

            equal
                expect
                "stream producer fault carries tpStream"
                [ "Inventory.watch", clerk, Some tpStream, "stream-prod-trace-boom" ]
                fltStreamProd
        | ServerAnswer.Reply r -> expect $"expected stream Streaming, got {r.Status}" false

    case
        "every reply is byte-identical with a valid traceparent, without one, with a malformed one, and with repeated headers"
    <| fun expect ->
        let tpValid = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
        let tpOther = "00-11111111111111111111111111111111-2222222222222222-00"

        let variants: (string * (string * string) list) list = [
            "absent", []
            "valid", [ Trace.Header, tpValid ]
            "malformed uppercase", [ Trace.Header, "00-4BF92F3577B34DA6A3CE929D0E0E4736-00f067aa0ba902b7-01" ]
            "malformed all-zero", [ Trace.Header, "00-00000000000000000000000000000000-00f067aa0ba902b7-01" ]
            "malformed short", [ Trace.Header, "00-short" ]
            "repeated", [ Trace.Header, tpValid; "Traceparent", tpOther ]
        ]

        let replyBytes (r: ServerReply) : int * (string * string) list * byte[] option =
            r.Status, r.Headers, r.Body |> Option.map Hash.utf8Bytes

        let binaryBytes (r: BinaryServerReply) : int * (string * string) list * byte[] option =
            r.Status, r.Headers, r.Body

        let streamBytes (s: StreamingReply) : int * (string * string) list * byte[] =
            let chunks = ResizeArray<byte[]>()

            now (
                s.Body(fun chunk -> async {
                    chunks.Add chunk
                    return true
                })
            )

            s.Status, s.Headers, Array.concat chunks

        let assertSameAcrossVariants (label: string) (runVariant: (string * string) list -> 'T) =
            let baseline = runVariant (snd variants.Head)

            for vLabel, extra in variants.Tail do
                equal expect $"{label} ({vLabel} vs absent)" baseline (runVariant extra)

        let faultyImpl: Inventory.Server<string> = {
            implementation with
                count = fun _ () -> async { return failwith "boom-for-byte-check" }
        }

        let faultyTable =
            match Server.register (Inventory.entries faultyImpl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let profiles =
            match
                Server.registerProfiles
                    (Inventory.entries implementation)
                    (Inventory.jobs implementation)
                    (Inventory.streams implementation)
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        // 1. Single JSON 200 value
        assertSameAcrossVariants "single JSON 200" (fun extra ->
            let r = request "Inventory/get" """{"sku":"A-1"}"""

            now (Server.serve host table clerk { r with Headers = r.Headers @ extra })
            |> replyBytes)

        // 2. Single JSON 204 nothing
        assertSameAcrossVariants "single JSON 204" (fun extra ->
            let r = request "Inventory/put" $"""{{"line":{lineText}}}"""

            now (Server.serve host table clerk { r with Headers = r.Headers @ extra })
            |> replyBytes)

        // 3. Single JSON Declined
        assertSameAcrossVariants "single JSON Declined" (fun extra ->
            let r = request "Inventory/reserve" """{"quantity":99,"sku":"A-1"}"""

            now (Server.serve host table clerk { r with Headers = r.Headers @ extra })
            |> replyBytes)

        // 4. Single JSON Auth refusal
        assertSameAcrossVariants "single JSON Auth refusal" (fun extra ->
            let r = request "Inventory/put" $"""{{"line":{lineText}}}"""

            now (Server.serve host table reader { r with Headers = r.Headers @ extra })
            |> replyBytes)

        // 5. Single JSON Decode refusal
        assertSameAcrossVariants "single JSON Decode refusal" (fun extra ->
            let r = request "Inventory/get" """{"sku":123}"""

            now (Server.serve host table clerk { r with Headers = r.Headers @ extra })
            |> replyBytes)

        // 6. Single JSON 500 host fault
        assertSameAcrossVariants "single JSON 500" (fun extra ->
            let r = request "Inventory/count" "{}"

            now (Server.serve host faultyTable clerk { r with Headers = r.Headers @ extra })
            |> replyBytes)

        // 7. Single CBOR 200 binary reply
        let cborGetBody =
            match Request.writeBinary Inventory.Methods.get.Method [ "sku", VStr "A-1" ] with
            | Ok b -> b
            | Error reason -> failwith reason

        assertSameAcrossVariants "single CBOR 200" (fun extra ->
            now (
                Server.serveBinary host table clerk {
                    Method = "POST"
                    Route = "Inventory/get"
                    Headers =
                        [ "Content-Type", Encoding.mediaType Encoding.Binary; Negotiation.Header, "2" ]
                        @ extra
                    Body = cborGetBody
                }
            )
            |> binaryBytes)

        // 8. Single CBOR 500 host fault (JSON error bytes)
        let cborCountBody =
            match Request.writeBinary Inventory.Methods.count.Method [] with
            | Ok b -> b
            | Error reason -> failwith reason

        assertSameAcrossVariants "single CBOR 500" (fun extra ->
            now (
                Server.serveBinary host faultyTable clerk {
                    Method = "POST"
                    Route = "Inventory/count"
                    Headers =
                        [ "Content-Type", Encoding.mediaType Encoding.Binary; Negotiation.Header, "2" ]
                        @ extra
                    Body = cborCountBody
                }
            )
            |> binaryBytes)

        // 9. Batch reply (success + decline + unknown)
        let batchBody =
            match
                Batch.write [
                    {
                        Method = "Inventory.count"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                    {
                        Method = "Inventory.reserve"
                        Schema = 2
                        Arguments = JObj [ "sku", JStr "A-1"; "quantity", JInt 99 ]
                        Key = None
                    }
                    {
                        Method = "Inventory.nope"
                        Schema = 2
                        Arguments = JObj []
                        Key = None
                    }
                ]
            with
            | Ok text -> Hash.utf8Bytes text
            | Error reason -> failwith reason

        assertSameAcrossVariants "batch reply" (fun extra ->
            let jobs = JobMemory.store<Principal> (fun () -> "unused")

            match
                now (
                    Server.serveProfiles host jobs profiles clerk {
                        Method = "POST"
                        Route = Batch.Route
                        Headers = [ "Content-Type", "application/json"; "Accept", "application/json" ] @ extra
                        Body = batchBody
                    }
                )
            with
            | ServerAnswer.Reply r -> replyBytes r
            | ServerAnswer.Streaming _ -> failwith "expected batch Reply")

        // 10. Job start reply (202)
        assertSameAcrossVariants "job start 202" (fun extra ->
            let jobs = JobMemory.store<Principal> (fun () -> "job-fixed-id")
            let parkedHost = host |> ServerHost.withScheduleJob ignore
            let r = request "Inventory/export" "{}"

            match now (Server.serveProfiles parkedHost jobs profiles clerk { r with Headers = r.Headers @ extra }) with
            | ServerAnswer.Reply rep -> replyBytes rep
            | ServerAnswer.Streaming _ -> failwith "expected job Reply")

        // 11. Stream reply frames
        assertSameAcrossVariants "stream frames" (fun extra ->
            let jobs = JobMemory.store<Principal> (fun () -> "unused")

            match
                now (
                    Server.serveProfiles host jobs profiles clerk {
                        Method = "POST"
                        Route = "Inventory/watch"
                        Headers =
                            [
                                "Content-Type", "application/json"
                                Negotiation.Header, "2"
                                "Accept", Stream.MediaType
                            ]
                            @ extra
                        Body = Hash.utf8Bytes """{"filter":{"$type":"All"}}"""
                    }
                )
            with
            | ServerAnswer.Streaming s -> streamBytes s
            | ServerAnswer.Reply r -> failwith $"expected stream Streaming, got {r.Status}")

        // 12. Watch reply frames
        assertSameAcrossVariants "watch frames" (fun extra ->
            let jobs = JobMemory.store<Principal> (fun () -> "job-watch-fixed")

            let _ =
                now (Server.serveProfiles host jobs profiles clerk (request "Inventory/export" "{}"))

            match
                now (
                    Server.serveProfiles host jobs profiles clerk {
                        Method = "POST"
                        Route = Job.WatchRoute
                        Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ] @ extra
                        Body = Hash.utf8Bytes """{"handle":"job-watch-fixed"}"""
                    }
                )
            with
            | ServerAnswer.Streaming s -> streamBytes s
            | ServerAnswer.Reply r -> failwith $"expected watch Streaming, got {r.Status}")

    case "JobStore conditional move is refused when another move landed first or after a terminal state"
    <| fun expect ->
        let memory = JobMemory<Principal>(fun () -> "job-cond-1")
        let jobs = memory.Store

        match now (jobs.Start clerk "Inventory.export") with
        | Error reason -> expect $"start failed: {reason}" false
        | Ok started ->
            let s0 = started.Snapshot
            equal expect "initial state is Queued" JobState.Queued s0.State
            equal expect "initial owner recorded" clerk started.Owner
            equal expect "initial method recorded" "Inventory.export" started.Method

            // Invalid transitions are refused without advancing the record.
            match now (jobs.Move started.Handle s0 JobState.Queued) with
            | Error(JobMoveRefusal.InvalidTransition _) -> ()
            | other -> expect (sprintf "expected InvalidTransition to Queued, got %A" other) false

            for badProgress in [ -0.1; 1.1; System.Double.NaN ] do
                match now (jobs.Move started.Handle s0 (JobState.Running(Some badProgress))) with
                | Error(JobMoveRefusal.InvalidTransition _) -> ()
                | other -> expect (sprintf "expected InvalidTransition for progress %f, got %A" badProgress other) false

            // Unknown handle answers NotFound.
            equal
                expect
                "move on unknown handle answers NotFound"
                (Error JobMoveRefusal.NotFound)
                (now (jobs.Move "no-such-job" s0 (JobState.Running None)))

            // First valid move from s0 (Queued -> Running None) lands.
            match now (jobs.Move started.Handle s0 (JobState.Running None)) with
            | Error refusal -> expect (sprintf "expected first move to land, got %A" refusal) false
            | Ok s1 ->
                expect "s1 version advanced past s0" (s1.Version > s0.Version)
                equal expect "s1 state is Running None" (JobState.Running None) s1.State

                // Stale moves still naming s0 are refused with Conflict, leaving s1 intact.
                equal
                    expect
                    "stale progress move from s0 is refused"
                    (Error JobMoveRefusal.Conflict)
                    (now (jobs.Move started.Handle s0 (JobState.Running(Some 0.5))))

                equal
                    expect
                    "stale terminal move from s0 is refused"
                    (Error JobMoveRefusal.Conflict)
                    (now (jobs.Move started.Handle s0 (JobState.Failed CallError.Cancelled)))

                equal
                    expect
                    "read confirms s1 stands untouched after stale moves"
                    (Ok(
                        Some {
                            Handle = started.Handle
                            Owner = clerk
                            Method = "Inventory.export"
                            Snapshot = s1
                        }
                    ))
                    (now (jobs.Read started.Handle))

                // Moving to the identical state is refused as InvalidTransition.
                match now (jobs.Move started.Handle s1 (JobState.Running None)) with
                | Error(JobMoveRefusal.InvalidTransition _) -> ()
                | other -> expect (sprintf "expected InvalidTransition for same state, got %A" other) false

                // Advance s1 -> s2 (Running 0.5), then verify s1 is now stale.
                match now (jobs.Move started.Handle s1 (JobState.Running(Some 0.5))) with
                | Error refusal -> expect (sprintf "expected progress move to land, got %A" refusal) false
                | Ok s2 ->
                    equal
                        expect
                        "stale move from s1 after s2 landed is refused"
                        (Error JobMoveRefusal.Conflict)
                        (now (jobs.Move started.Handle s1 (JobState.Succeeded(Some "\"AQID\""))))

                    // Advance s2 -> s3 (terminal Succeeded).
                    match now (jobs.Move started.Handle s2 (JobState.Succeeded(Some "\"AQID\""))) with
                    | Error refusal -> expect (sprintf "expected terminal move to land, got %A" refusal) false
                    | Ok s3 ->
                        // Even naming the current terminal snapshot s3, any further move is refused with Conflict.
                        equal
                            expect
                            "move out of terminal state is refused even at current snapshot"
                            (Error JobMoveRefusal.Conflict)
                            (now (jobs.Move started.Handle s3 (JobState.Failed CallError.Cancelled)))

                        // Once forgotten, Move answers NotFound.
                        memory.Forget started.Handle

                        equal
                            expect
                            "move on forgotten handle answers NotFound"
                            (Error JobMoveRefusal.NotFound)
                            (now (jobs.Move started.Handle s3 (JobState.Failed CallError.Cancelled)))

    case
        "two movers on one job: the first lands and the second is refused, including when a running job finishes after another mover ended it"
    <| fun expect ->
        // 1. Two independent movers read the same running snapshot and both try to end the job.
        let mutable n = 0

        let jobs =
            JobMemory.store<Principal> (fun () ->
                n <- n + 1
                $"job-race-det-{n}")

        match now (jobs.Start clerk "Inventory.export") with
        | Error reason -> expect $"start failed: {reason}" false
        | Ok started ->
            match now (jobs.Move started.Handle started.Snapshot (JobState.Running(Some 0.5))) with
            | Error refusal -> expect (sprintf "move to running failed: %A" refusal) false
            | Ok _ ->
                let moverARead =
                    match now (jobs.Read started.Handle) with
                    | Ok(Some r) -> r
                    | other -> failwith (sprintf "mover A read failed: %A" other)

                let moverBRead =
                    match now (jobs.Read started.Handle) with
                    | Ok(Some r) -> r
                    | other -> failwith (sprintf "mover B read failed: %A" other)

                equal expect "both movers observed the same snapshot" moverARead.Snapshot moverBRead.Snapshot

                let firstOutcome =
                    now (jobs.Move started.Handle moverARead.Snapshot (JobState.Succeeded(Some "\"AQID\"")))

                let secondOutcome =
                    now (jobs.Move started.Handle moverBRead.Snapshot (JobState.Failed CallError.Cancelled))

                match firstOutcome with
                | Ok sEnd ->
                    equal expect "first mover landed Succeeded" (JobState.Succeeded(Some "\"AQID\"")) sEnd.State
                | Error refusal -> expect (sprintf "first mover unexpectedly refused: %A" refusal) false

                equal expect "second mover refused with Conflict" (Error JobMoveRefusal.Conflict) secondOutcome

                equal
                    expect
                    "stored terminal state is first mover's Succeeded"
                    (Some(JobState.Succeeded(Some "\"AQID\"")))
                    (findJobFor jobs clerk started.Handle |> Option.map _.State)

        // 2. Server's running job computation vs external mover ending the job as abandoned (Failed Cancelled) first.
        let d = Inventory.Methods.export.Method
        let resumeHandler = ref (ignore: Result<string option, CallError> -> unit)

        let entry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun _ report ->
                                Async.FromContinuations(fun (resume, _, _) ->
                                    report 0.25
                                    resumeHandler.Value <- resume)
                    }
        }

        let profiles =
            match Server.registerProfiles [] [ entry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        match now (Server.serveProfiles host jobs profiles clerk (request "Inventory/export" "{}")) with
        | ServerAnswer.Streaming _ -> expect "job start must not stream" false
        | ServerAnswer.Reply r ->
            equal expect "job started 202" 202 r.Status

            let handle =
                match Job.read d (defaultArg r.Body "") with
                | Ok j -> j.Handle
                | Error e -> failwith (sprintf "job start body unreadable: %A" e)

            // Another mover reads the running job and ends it with CallError.Cancelled before the handler returns.
            match now (jobs.Read handle) with
            | Ok(Some runningRecord) ->
                equal
                    expect
                    "running record has progress 0.25"
                    (JobState.Running(Some 0.25))
                    runningRecord.Snapshot.State

                match now (jobs.Move handle runningRecord.Snapshot (JobState.Failed CallError.Cancelled)) with
                | Ok _ -> ()
                | Error refusal -> expect (sprintf "external mover failed: %A" refusal) false
            | other -> expect (sprintf "expected running record, got %A" other) false

            // Now the slow handler finishes with Succeeded: its terminal move is refused and never overwrites Cancelled.
            resumeHandler.Value(Ok(Some "\"AQID\""))

            equal
                expect
                "external mover's Cancelled ending stands after slow handler finishes"
                (Some(JobState.Failed CallError.Cancelled))
                (findJobFor jobs clerk handle |> Option.map _.State)

    case "Server.serveProfiles runs over a host-filled custom JobStore port and compares Owner in the server"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let acts = ResizeArray<string>()
        let records = System.Collections.Generic.Dictionary<string, JobRecord<Principal>>()

        let waiters =
            System.Collections.Generic.Dictionary<string, ResizeArray<JobSnapshot option -> unit>>()

        let customPort: JobStore<Principal> = {
            Start =
                fun owner methodName -> async {
                    acts.Add $"start:{owner.Name}:{methodName}"

                    let rec0: JobRecord<Principal> = {
                        Handle = "custom-port-1"
                        Owner = owner
                        Method = methodName
                        Snapshot = {
                            Version = 1
                            Token = "h1"
                            State = JobState.Queued
                        }
                    }

                    records.[rec0.Handle] <- rec0
                    return Ok rec0
                }
            Move =
                fun handle expected next -> async {
                    acts.Add $"move:{handle}:{expected.Version}:{expected.Token}"

                    match records.TryGetValue handle with
                    | false, _ -> return Error JobMoveRefusal.NotFound
                    | true, current ->
                        if Job.isTerminal current.Snapshot.State || current.Snapshot <> expected then
                            return Error JobMoveRefusal.Conflict
                        else
                            let nextSnap: JobSnapshot = {
                                Version = expected.Version + 1
                                Token = $"h{expected.Version + 1}"
                                State = next
                            }

                            records.[handle] <- { current with Snapshot = nextSnap }

                            match waiters.TryGetValue handle with
                            | true, list ->
                                let copy = list.ToArray()
                                list.Clear()

                                for wake in copy do
                                    wake (Some nextSnap)
                            | false, _ -> ()

                            return Ok nextSnap
                }
            Read =
                fun handle -> async {
                    acts.Add $"read:{handle}"

                    return
                        match records.TryGetValue handle with
                        | true, record -> Ok(Some record)
                        | false, _ -> Ok None
                }
            Wait =
                fun handle seen ->
                    Async.FromContinuations(fun (resume, _, _) ->
                        acts.Add $"wait:{handle}:{seen.Version}:{seen.Token}"

                        match records.TryGetValue handle with
                        | false, _ -> resume (Ok None)
                        | true, current when current.Snapshot <> seen -> resume (Ok(Some current.Snapshot))
                        | true, _ ->
                            let list =
                                match waiters.TryGetValue handle with
                                | true, existing -> existing
                                | false, _ ->
                                    let created = ResizeArray()
                                    waiters.[handle] <- created
                                    created

                            list.Add(fun next -> resume (Ok next)))
        }

        let finishWork = ref (ignore: unit -> unit)
        let admitCalls = ref 0

        let customHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) (fun principal admission -> async {
                admitCalls.Value <- admitCalls.Value + 1
                return! admit principal admission
            })
            |> ServerHost.withScheduleJob ServerHost.scheduleNow

        let entry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun _ report ->
                                Async.FromContinuations(fun (resume, _, _) ->
                                    report 0.5
                                    finishWork.Value <- fun () -> resume (Ok(Some "\"AQID\"")))
                    }
        }

        let profiles =
            match Server.registerProfiles [] [ entry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        match now (Server.serveProfiles customHost customPort profiles clerk (request "Inventory/export" "{}")) with
        | ServerAnswer.Streaming _ -> expect "job start must not stream" false
        | ServerAnswer.Reply r -> equal expect "custom port job start status 202" 202 r.Status

        let watchReq: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes """{"handle":"custom-port-1"}"""
        }

        // Foreign principal watching clerk's job calls customPort.Read (which returns Owner = clerk without filtering),
        // and the server itself rejects with 404 NotFound without calling Admit.
        let admitsBeforeForeign = admitCalls.Value
        let actsBeforeForeign = acts.Count

        match now (Server.serveProfiles customHost customPort profiles reader watchReq) with
        | ServerAnswer.Reply r ->
            equal expect "foreign watch status 404" 404 r.Status

            equal
                expect
                "foreign watch envelope is NotFound"
                (Ok(CallError.Rejected(Category.NotFound, "no job is held under this handle")))
                (envelope r)

            equal expect "foreign watch did not call Admit" admitsBeforeForeign admitCalls.Value
            equal expect "foreign watch called Read once on custom port" (actsBeforeForeign + 1) acts.Count
        | ServerAnswer.Streaming _ -> expect "foreign watch must not stream" false

        // Owner watching receives running 0.5, then Succeeded + End once work finishes.
        match now (Server.serveProfiles customHost customPort profiles clerk watchReq) with
        | ServerAnswer.Reply r -> expect $"expected owner watch Streaming, got {r.Status}" false
        | ServerAnswer.Streaming reply ->
            let chunks = ResizeArray<byte[]>()
            let doneWatch = ref false

            Async.StartWithContinuations(
                reply.Body(fun bytes -> async {
                    chunks.Add bytes
                    return true
                }),
                (fun () -> doneWatch.Value <- true),
                ignore,
                ignore
            )

            finishWork.Value()
            awaitSettled (fun () -> if doneWatch.Value then Some() else None)

            equal
                expect
                "custom port watch frames"
                (Ok [
                    Frame.Item {
                        Handle = "custom-port-1"
                        State = JobState.Running(Some 0.5)
                    }
                    Frame.Item {
                        Handle = "custom-port-1"
                        State = JobState.Succeeded(Some "\"AQID\"")
                    }
                    Frame.End
                ])
                (Stream.read (Job.ofJson d) (Array.concat chunks))

    case
        "job start awaits Complete on initial Queued document before scheduling work, and cleans up unscheduled jobs on Complete failure or cancellation"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let mutable seqNo = 0

        let mint () =
            seqNo <- seqNo + 1
            $"job-order-{seqNo}"

        // 1. Complete runs strictly before ScheduleJob and sees State = Queued; work begins only after Complete resolves.
        let orderJobs = JobMemory.storeWithMaxActive<Principal> 1 mint
        let scheduled = ResizeArray<unit -> unit>()
        let workRuns = ref 0
        let resumeComplete = ref (fun () -> ())
        let completeSnapshot = ref None

        let orderEntry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun _ _ -> async {
                                workRuns.Value <- workRuns.Value + 1
                                return Ok(Some "\"AQID\"")
                            }
                    }
        }

        let orderProfiles =
            match Server.registerProfiles [] [ orderEntry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let deferredCompleteHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) admit
            |> ServerHost.withScheduleJob scheduled.Add
            |> ServerHost.withComplete (fun _ _ outcome ->
                Async.FromContinuations(fun (resume, _, _) ->
                    completeSnapshot.Value <- Some(scheduled.Count, workRuns.Value, outcome)
                    resumeComplete.Value <- fun () -> resume ()))

        let settledReply = ref None

        Async.StartWithContinuations(
            Server.serveProfiles deferredCompleteHost orderJobs orderProfiles clerk (request "Inventory/export" "{}"),
            (fun ans -> settledReply.Value <- Some ans),
            (fun ex -> failwith $"unexpected exception: {ex.Message}"),
            (fun _ -> failwith "unexpected cancellation")
        )

        equal
            expect
            "while Complete is suspended: ScheduleJob=0, workRuns=0, outcome is Queued"
            (Some(
                0,
                0,
                CallOutcome.Replied(
                    RecordedReply.Job {
                        Handle = "job-order-1"
                        State = JobState.Queued
                    }
                )
            ))
            completeSnapshot.Value

        equal expect "reply has not left while Complete is awaiting" true settledReply.Value.IsNone
        resumeComplete.Value()

        match awaitSettled (fun () -> settledReply.Value) with
        | ServerAnswer.Reply r ->
            equal expect "job start reply status 202" 202 r.Status

            equal
                expect
                "job start reply document is Queued"
                (Ok {
                    Handle = "job-order-1"
                    State = JobState.Queued
                })
                (Job.read d (defaultArg r.Body ""))
        | other -> expect (sprintf "expected 202 Reply after Complete resolved, got %A" other) false

        equal expect "ScheduleJob invoked once after Complete finished" 1 scheduled.Count
        equal expect "work has not run until scheduled callback executes" 0 workRuns.Value
        scheduled.[0] ()
        equal expect "scheduled callback executed job work once" 1 workRuns.Value

        // 2. Throwing Complete, internally cancelled Complete, and request-cancelled Complete under maxActive = 1:
        //    none calls ScheduleJob or runs work, and each cleans up its unscheduled Queued record so maxActive = 1 is free.
        let capJobs = JobMemory.storeWithMaxActive<Principal> 1 mint
        let capScheduled = ResizeArray<unit -> unit>()
        let capWorkRuns = ref 0
        let capFaults = ResizeArray<string * string>()

        let capEntry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun _ _ -> async {
                                capWorkRuns.Value <- capWorkRuns.Value + 1
                                return Ok(Some "\"AQID\"")
                            }
                    }
        }

        let capProfiles =
            match Server.registerProfiles [] [ capEntry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let throwCompleteHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) admit
            |> ServerHost.withScheduleJob capScheduled.Add
            |> ServerHost.withComplete (fun _ _ _ -> async { return failwith "complete-db-down" })
            |> ServerHost.withOnFault (fun m _ _ ex -> capFaults.Add(m, ex.Message))

        match
            now (Server.serveProfiles throwCompleteHost capJobs capProfiles clerk (request "Inventory/export" "{}"))
        with
        | ServerAnswer.Reply r ->
            equal expect "throwing Complete status 500" 500 r.Status

            equal
                expect
                "throwing Complete envelope is System"
                (Ok(CallError.Rejected(Category.System, "the host failed")))
                (envelope r)
        | ServerAnswer.Streaming _ -> expect "throwing Complete must not stream" false

        equal expect "throwing Complete scheduled nothing" 0 capScheduled.Count
        equal expect "throwing Complete ran no work" 0 capWorkRuns.Value

        equal
            expect
            "throwing Complete reported once to OnFault"
            [ "Inventory.export", "complete-db-down" ]
            (List.ofSeq capFaults)

        equal
            expect
            "unscheduled record after throwing Complete moved to terminal Failed"
            (Some(JobState.Failed(CallError.Rejected(Category.System, "the host failed"))))
            (findJobFor capJobs clerk "job-order-2" |> Option.map _.State)

        let internalCancelCompleteHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) admit
            |> ServerHost.withScheduleJob capScheduled.Add
            |> ServerHost.withComplete (fun _ _ _ ->
                Async.FromContinuations(fun (_, _, ccont) -> ccont (System.OperationCanceledException())))
            |> ServerHost.withOnFault (fun m _ _ ex -> capFaults.Add(m, ex.Message))

        match
            now (
                Server.serveProfiles
                    internalCancelCompleteHost
                    capJobs
                    capProfiles
                    clerk
                    (request "Inventory/export" "{}")
            )
        with
        | ServerAnswer.Reply r ->
            equal expect "internally cancelled Complete status 500" 500 r.Status

            equal
                expect
                "internally cancelled Complete envelope is System"
                (Ok(CallError.Rejected(Category.System, "the host failed")))
                (envelope r)
        | ServerAnswer.Streaming _ -> expect "internally cancelled Complete must not stream" false

        equal expect "internally cancelled Complete scheduled nothing" 0 capScheduled.Count
        equal expect "internally cancelled Complete ran no work" 0 capWorkRuns.Value

        use reqCts = new System.Threading.CancellationTokenSource()
        let reqCancelled = ref false

        let requestCancelCompleteHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) admit
            |> ServerHost.withScheduleJob capScheduled.Add
            |> ServerHost.withComplete (fun _ _ _ -> async {
                reqCts.Cancel()
                return raise (System.OperationCanceledException())
            })
            |> ServerHost.withOnFault (fun m _ _ ex -> capFaults.Add(m, ex.Message))

        Async.StartWithContinuations(
            Server.serveProfiles requestCancelCompleteHost capJobs capProfiles clerk (request "Inventory/export" "{}"),
            (fun _ -> expect "request-cancelled Complete must not return reply" false),
            (fun ex -> expect $"request-cancelled Complete must not error: {ex.Message}" false),
            (fun _ -> reqCancelled.Value <- true),
            reqCts.Token
        )

        equal expect "request-cancelled Complete ended via ccont" true reqCancelled.Value
        equal expect "request-cancelled Complete scheduled nothing" 0 capScheduled.Count
        equal expect "request-cancelled Complete added no fault" 1 capFaults.Count

        equal
            expect
            "unscheduled record after request-cancelled Complete moved to Failed Cancelled"
            (Some(JobState.Failed CallError.Cancelled))
            (findJobFor capJobs clerk "job-order-4" |> Option.map _.State)

        // Because all three failed/cancelled Complete attempts cleaned up their records, maxActive = 1 admits a new job!
        let healthyHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) admit
            |> ServerHost.withScheduleJob ServerHost.scheduleNow

        match now (Server.serveProfiles healthyHost capJobs capProfiles clerk (request "Inventory/export" "{}")) with
        | ServerAnswer.Reply r -> equal expect "subsequent job start under maxActive=1 succeeds with 202" 202 r.Status
        | ServerAnswer.Streaming _ -> expect "healthy job start must not stream" false

        equal expect "healthy job work ran once" 1 capWorkRuns.Value

    case
        "pumpProgress recovers from Conflict by re-reading JobStore.Read, and JobStore errors/Unavailable/InvalidTransition report to OnFault"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let faults = ResizeArray<string * Principal * string option * string>()
        let tp = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"

        // 1. pumpProgress conflict recovery: external version bump mid-progress triggers Conflict, safeRead refreshes
        //    currentSnap, retries the conflicted progress, lands subsequent progress updates, and finishes Succeeded.
        let backing = JobMemory<Principal>(fun () -> "job-conflict-1").Store
        let mutable injectConflictOnce = true
        let readCalls = ref 0

        let conflictPort: JobStore<Principal> = {
            Start = backing.Start
            Move =
                fun handle expected next -> async {
                    match next with
                    | JobState.Running(Some p) when injectConflictOnce && p = 0.25 ->
                        injectConflictOnce <- false
                        // External mover advances snapshot version first so the server's move sees Conflict.
                        let! _ = backing.Move handle expected (JobState.Running(Some 0.1))
                        return! backing.Move handle expected next
                    | _ -> return! backing.Move handle expected next
                }
            Read =
                fun handle -> async {
                    readCalls.Value <- readCalls.Value + 1
                    return! backing.Read handle
                }
            Wait = backing.Wait
        }

        let reportRef = ref ignore
        let finishRef = ref (fun () -> ())

        let conflictEntry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun _ report ->
                                Async.FromContinuations(fun (resume, _, _) ->
                                    reportRef.Value <- report
                                    finishRef.Value <- fun () -> resume (Ok(Some "\"AQID\"")))
                    }
        }

        let conflictProfiles =
            match Server.registerProfiles [] [ conflictEntry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let conflictHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) admit
            |> ServerHost.withScheduleJob ServerHost.scheduleNow
            |> ServerHost.withOnFault (fun m p t ex -> faults.Add(m, p, t, ex.Message))

        let startReq = request "Inventory/export" "{}" |> withHeader Trace.Header tp

        match now (Server.serveProfiles conflictHost conflictPort conflictProfiles clerk startReq) with
        | ServerAnswer.Reply r -> equal expect "conflict test job start 202" 202 r.Status
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        reportRef.Value 0.25
        equal expect "Conflict triggered JobStore.Read refresh" 1 readCalls.Value

        equal
            expect
            "conflicted progress 0.25 retried and landed over refreshed snapshot"
            (Some(JobState.Running(Some 0.25)))
            (findJobFor backing clerk "job-conflict-1" |> Option.map _.State)

        reportRef.Value 0.75

        equal
            expect
            "subsequent progress 0.75 landed cleanly after refresh"
            (Some(JobState.Running(Some 0.75)))
            (findJobFor backing clerk "job-conflict-1" |> Option.map _.State)

        finishRef.Value()

        let settledTerminal =
            awaitSettled (fun () ->
                match findJobFor backing clerk "job-conflict-1" with
                | Some({ State = JobState.Succeeded _ } as j) -> Some j.State
                | _ -> None)

        equal expect "terminal Succeeded landed cleanly" (JobState.Succeeded(Some "\"AQID\"")) settledTerminal

        equal expect "normal Conflict recovery produced zero OnFault reports" 0 faults.Count

        // 2. JobStore Start Error, Read Error, Wait Error, Move Unavailable, and Move InvalidTransition all report to OnFault.
        let failingStartPort: JobStore<Principal> = {
            Start = fun _ _ -> async.Return(Error "start-storage-offline")
            Move = fun _ _ _ -> async.Return(Error(JobMoveRefusal.Unavailable "unused"))
            Read = fun _ -> async.Return(Error "read-storage-offline")
            Wait = fun _ _ -> async.Return(Error "wait-storage-offline")
        }

        match now (Server.serveProfiles conflictHost failingStartPort conflictProfiles clerk startReq) with
        | ServerAnswer.Reply r ->
            equal expect "Start Error status 500" 500 r.Status

            expect
                "Start Error leaks no storage message"
                (not ((defaultArg r.Body "").Contains "start-storage-offline"))
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        let watchReq = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [
                "Content-Type", "application/json"
                "Accept", Stream.MediaType
                Trace.Header, tp
            ]
            Body = Hash.utf8Bytes """{"handle":"job-conflict-1"}"""
        }

        match now (Server.serveProfiles conflictHost failingStartPort conflictProfiles clerk watchReq) with
        | ServerAnswer.Reply r -> equal expect "Read Error on watch status 500" 500 r.Status
        | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        let activeRecord: JobRecord<Principal> = {
            Handle = "job-fault-port"
            Owner = clerk
            Method = "Inventory.export"
            Snapshot = {
                Version = 0
                Token = ""
                State = JobState.Queued
            }
        }

        let mutable moveStep = 0

        let moveAndWaitFaultPort: JobStore<Principal> = {
            Start = fun _ _ -> async.Return(Ok activeRecord)
            Move =
                fun _ _ _ -> async {
                    moveStep <- moveStep + 1

                    return
                        if moveStep = 1 then
                            Error(JobMoveRefusal.Unavailable "move-store-unavailable")
                        else
                            Error(JobMoveRefusal.InvalidTransition "move-bad-transition")
                }
            Read = fun _ -> async.Return(Ok(Some activeRecord))
            Wait = fun _ _ -> async.Return(Error "wait-broken-pipe")
        }

        let simpleEntry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run = fun _ _ -> async.Return(Ok(Some "\"AQID\""))
                    }
        }

        let simpleProfiles =
            match Server.registerProfiles [] [ simpleEntry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let _ =
            now (Server.serveProfiles conflictHost moveAndWaitFaultPort simpleProfiles clerk startReq)

        // Force InvalidTransition branch directly via a second start where step = 2.
        let _ =
            now (Server.serveProfiles conflictHost moveAndWaitFaultPort simpleProfiles clerk startReq)

        let faultWatchReq = {
            watchReq with
                Body = Hash.utf8Bytes """{"handle":"job-fault-port"}"""
        }

        match now (Server.serveProfiles conflictHost moveAndWaitFaultPort simpleProfiles clerk faultWatchReq) with
        | ServerAnswer.Reply r -> expect $"expected watch stream, got {r.Status}" false
        | ServerAnswer.Streaming s ->
            let chunks = ResizeArray<byte[]>()

            now (
                s.Body(fun b -> async {
                    chunks.Add b
                    return true
                })
            )

            match Stream.read (Job.ofJson d) (Array.concat chunks) with
            | Ok [ Frame.Item _; Frame.Failed(CallError.Rejected(Category.System, "the host failed")) ] -> ()
            | other -> expect (sprintf "expected item then system error frame on Wait Error, got %A" other) false

        equal
            expect
            "all five JobStore fault classes reported to OnFault with traceparent"
            [
                "Inventory.export", Some tp, "start-storage-offline"
                "$watch", Some tp, "read-storage-offline"
                "Inventory.export", Some tp, "move-store-unavailable"
                "Inventory.export", Some tp, "move-bad-transition"
                "Inventory.export", Some tp, "wait-broken-pipe"
            ]
            (faults |> Seq.map (fun (m, _, t, msg) -> m, t, msg) |> List.ofSeq)

    case
        "corrupt or unrenderable results and forbidden Decode(Reply) errors downgrade per-call to Rejected(System) across single, binary, batch, Complete, jobs, Replay and watch"
    <| fun expect ->
        let loneSurrogate = string (char 0xD800)
        let rawSurrogateJson = "\"" + loneSurrogate + "\""
        let escapedSurrogateJson = "\"\\uD800\""

        let forbiddenReplyDecode =
            CallError.Decode(DecodeSubject.Reply, [ DecodeError.make DecodeCode.InvalidJson "reply" "bad" ])

        let corruptCallError = CallError.Declined("bad-" + loneSurrogate)

        let customGetEntry: DispatchEntry<string> = {
            Method = Inventory.Methods.get.Method
            Read =
                fun text ->
                    match Request.read Inventory.Methods.get.Method text with
                    | Error refusal -> Error(CallError.Decode(DecodeSubject.Arguments, [ refusal ]))
                    | Ok [ "sku", VStr "decode-reply-in-read" ] -> Error forbiddenReplyDecode
                    | Ok([ "sku", VStr sku ] as args) ->
                        Ok {
                            Arguments = args
                            Run =
                                fun _ -> async {
                                    return
                                        match sku with
                                        | "raw-surrogate" -> Ok(Some rawSurrogateJson)
                                        | "escaped-surrogate" -> Ok(Some escapedSurrogateJson)
                                        | "malformed-json" -> Ok(Some "{not-json")
                                        | "wrong-schema" -> Ok(Some "123")
                                        | "decode-reply-err" -> Error forbiddenReplyDecode
                                        | "corrupt-err" -> Error corruptCallError
                                        | "A-1" -> Ok(Some lineText)
                                        | _ -> Error(CallError.Rejected(Category.NotFound, "no such stock line"))
                                }
                        }
                    | Ok _ -> Error(CallError.Rejected(Category.Validation, "missing sku"))
        }

        let customExportEntry: JobEntry<string> = {
            Method = Inventory.Methods.export.Method
            Read =
                fun text ->
                    if text.Contains "read-reply-decode" then
                        Error forbiddenReplyDecode
                    else
                        Ok {
                            Arguments = []
                            Run =
                                fun mode _ -> async {
                                    return
                                        match mode with
                                        | "job-raw-surrogate" -> Ok(Some rawSurrogateJson)
                                        | "job-escaped-surrogate" -> Ok(Some escapedSurrogateJson)
                                        | "job-wrong-schema" -> Ok(Some "123")
                                        | "job-decode-reply" -> Error forbiddenReplyDecode
                                        | "job-corrupt-err" -> Error corruptCallError
                                        | _ -> Ok(Some "\"AQID\"")
                                }
                        }
        }

        let customWatchStreamEntry: StreamEntry<string> = {
            Method = Inventory.Methods.watch.Method
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun mode emit -> async {
                                match mode with
                                | "stream-raw-surrogate" ->
                                    let! _ = emit rawSurrogateJson
                                    return Ok()
                                | "stream-decode-reply" -> return Error forbiddenReplyDecode
                                | _ ->
                                    let! _ = emit lineText
                                    return Ok()
                            }
                    }
        }

        let otherEntries =
            Inventory.entries implementation
            |> List.filter (fun e -> MethodDescriptor.name e.Method <> "Inventory.get")

        let profiles =
            match
                Server.registerProfiles (customGetEntry :: otherEntries) [ customExportEntry ] [
                    customWatchStreamEntry
                ]
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let recordedOutcomes = ResizeArray<string * CallOutcome>()
        let mutable nextMode = "ok"
        let mutable nextAdmitOverride: AdmissionResult<string> option = None

        let sanitisingHost =
            ServerHost.defaults BodyLimit.Unbounded (fun p a -> async {
                match nextAdmitOverride with
                | Some decision ->
                    nextAdmitOverride <- None
                    return decision
                | None ->
                    match! admit p a with
                    | AdmissionResult.Run _ -> return AdmissionResult.Run nextMode
                    | AdmissionResult.Refuse e -> return AdmissionResult.Refuse e
                    | AdmissionResult.Replay r -> return AdmissionResult.Replay r
            })
            |> ServerHost.withScheduleJob ServerHost.scheduleNow
            |> ServerHost.withComplete (fun _ a outcome -> async {
                recordedOutcomes.Add(MethodDescriptor.name a.Method, outcome)
            })

        let assertSystemRejection (label: string) (reply: ServerReply) =
            equal expect $"{label}: status 500" 500 reply.Status

            match envelope reply with
            | Ok(CallError.Rejected(Category.System, _)) -> ()
            | other -> expect (sprintf "%s: expected Rejected(System), got %A" label other) false

            expect
                $"{label}: never emits subject reply"
                (not ((defaultArg reply.Body "").Contains "\"subject\":\"reply\""))

        // 1. Single calls (JSON & CBOR) downgrade every corrupt/forbidden variant BEFORE Complete runs.
        for badSku in
            [
                "decode-reply-in-read"
                "raw-surrogate"
                "escaped-surrogate"
                "malformed-json"
                "wrong-schema"
                "decode-reply-err"
                "corrupt-err"
            ] do
            recordedOutcomes.Clear()

            let r =
                now (Server.serve sanitisingHost profiles clerk (request "Inventory/get" $"""{{"sku":"{badSku}"}}"""))

            assertSystemRejection $"single JSON {badSku}" r

            if badSku <> "decode-reply-in-read" then
                match List.ofSeq recordedOutcomes with
                | [ "Inventory.get", CallOutcome.Replied(RecordedReply.Error(CallError.Rejected(Category.System, _))) ] ->
                    ()
                | other -> expect (sprintf "Complete for %s received corrupt outcome: %A" badSku other) false

            let cborBody =
                match Request.writeBinary Inventory.Methods.get.Method [ "sku", VStr badSku ] with
                | Ok b -> b
                | Error reason -> failwith reason

            let binR =
                now (
                    Server.serveBinary sanitisingHost profiles clerk {
                        Method = "POST"
                        Route = "Inventory/get"
                        Headers = [ "Content-Type", Encoding.mediaType Encoding.Binary; Negotiation.Header, "2" ]
                        Body = cborBody
                    }
                )

            equal expect $"single CBOR {badSku} status 500" 500 binR.Status

        // 2. $batch with all corrupt/forbidden variants mixed alongside healthy A-1 and count calls answers 200 and isolates each bad slot.
        let batchCalls = [
            {
                Method = "Inventory.get"
                Schema = 2
                Arguments = JObj [ "sku", JStr "A-1" ]
                Key = None
            }
            {
                Method = "Inventory.get"
                Schema = 2
                Arguments = JObj [ "sku", JStr "raw-surrogate" ]
                Key = None
            }
            {
                Method = "Inventory.get"
                Schema = 2
                Arguments = JObj [ "sku", JStr "escaped-surrogate" ]
                Key = None
            }
            {
                Method = "Inventory.get"
                Schema = 2
                Arguments = JObj [ "sku", JStr "malformed-json" ]
                Key = None
            }
            {
                Method = "Inventory.get"
                Schema = 2
                Arguments = JObj [ "sku", JStr "wrong-schema" ]
                Key = None
            }
            {
                Method = "Inventory.get"
                Schema = 2
                Arguments = JObj [ "sku", JStr "decode-reply-err" ]
                Key = None
            }
            {
                Method = "Inventory.get"
                Schema = 2
                Arguments = JObj [ "sku", JStr "decode-reply-in-read" ]
                Key = None
            }
            {
                Method = "Inventory.count"
                Schema = 2
                Arguments = JObj []
                Key = None
            }
        ]

        let batchBody =
            match Batch.write batchCalls with
            | Ok t -> Hash.utf8Bytes t
            | Error e -> failwith e

        let jobs =
            let mutable n = 0

            JobMemory.store<Principal> (fun () ->
                n <- n + 1
                $"job-san-{n}")

        match
            now (
                Server.serveProfiles sanitisingHost jobs profiles clerk {
                    Method = "POST"
                    Route = Batch.Route
                    Headers = [ "Content-Type", "application/json" ]
                    Body = batchBody
                }
            )
        with
        | ServerAnswer.Streaming _ -> expect "batch must not stream" false
        | ServerAnswer.Reply r ->
            equal expect "batch with corrupt single replies still answers HTTP 200" 200 r.Status

            let methods =
                List.replicate 7 Inventory.Methods.get.Method
                @ [ Inventory.Methods.count.Method ]

            match r.Body |> Option.map (Batch.outcomes methods) with
            | Some(Ok [ Ok(Some firstOk); Error e1; Error e2; Error e3; Error e4; Error e5; Error e6; Ok(Some lastOk) ]) ->
                equal expect "healthy batch member 0" lineText firstOk
                equal expect "healthy batch member 7" "7" lastOk

                for idx, err in [ 1, e1; 2, e2; 3, e3; 4, e4; 5, e5; 6, e6 ] do
                    match err with
                    | CallError.Rejected(Category.System, _) -> ()
                    | other -> expect (sprintf "batch slot %d expected Rejected(System), got %A" idx other) false
            | other -> expect (sprintf "unexpected batch outcomes: %A" other) false

        // 3. AdmissionResult.Refuse(Decode(Reply)) and Replay(Result corrupt) sanitise to Rejected(System).
        nextAdmitOverride <- Some(AdmissionResult.Refuse forbiddenReplyDecode)

        assertSystemRejection
            "Refuse(Decode(Reply))"
            (now (Server.serve sanitisingHost profiles clerk (request "Inventory/count" "{}")))

        for badReplay in [ rawSurrogateJson; escapedSurrogateJson; "{bad"; "\"not-an-int\"" ] do
            nextAdmitOverride <- Some(AdmissionResult.Replay(RecordedReply.Result(Some badReplay)))

            assertSystemRejection
                $"Replay(Result {badReplay})"
                (now (Server.serve sanitisingHost profiles clerk (request "Inventory/count" "{}")))

        // 4. Job terminal outcomes and Replay(RecordedReply.Job) sanitise through settled / settledError.
        let watchJobFrames (handle: string) =
            match
                now (
                    Server.serveProfiles sanitisingHost jobs profiles clerk {
                        Method = "POST"
                        Route = Job.WatchRoute
                        Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
                        Body = Hash.utf8Bytes $"""{{"handle":"{handle}"}}"""
                    }
                )
            with
            | ServerAnswer.Streaming s ->
                let buf = ResizeArray<byte[]>()

                now (
                    s.Body(fun b -> async {
                        buf.Add b
                        return true
                    })
                )

                Stream.read (Job.ofJson Inventory.Methods.export.Method) (Array.concat buf)
            | ServerAnswer.Reply r -> failwith $"expected watch stream, got {r.Status}"

        for badJobMode in
            [
                "job-raw-surrogate"
                "job-escaped-surrogate"
                "job-wrong-schema"
                "job-decode-reply"
                "job-corrupt-err"
            ] do
            nextMode <- badJobMode

            match now (Server.serveProfiles sanitisingHost jobs profiles clerk (request "Inventory/export" "{}")) with
            | ServerAnswer.Reply r ->
                equal expect $"{badJobMode} started 202" 202 r.Status

                let startedJob =
                    match Job.read Inventory.Methods.export.Method (defaultArg r.Body "") with
                    | Ok j -> j
                    | Error e -> failwithf "%A" e

                match watchJobFrames startedJob.Handle with
                | Ok [ Frame.Item {
                                      State = JobState.Failed(CallError.Rejected(Category.System, _))
                                  }
                       Frame.End ] -> ()
                | other -> expect (sprintf "%s watch expected sanitised Failed(System), got %A" badJobMode other) false
            | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        nextMode <- "ok"

        // Replay(RecordedReply.Job) with Decode(Reply) or unrenderable error sanitises to Failed(System) 202;
        // invalid handle, invalid progress, or corrupt Succeeded result downgrades to 500 Rejected(System).
        for badFailedErr in [ forbiddenReplyDecode; corruptCallError ] do
            nextAdmitOverride <-
                Some(
                    AdmissionResult.Replay(
                        RecordedReply.Job {
                            Handle = "replay-job-err"
                            State = JobState.Failed badFailedErr
                        }
                    )
                )

            match now (Server.serveProfiles sanitisingHost jobs profiles clerk (request "Inventory/export" "{}")) with
            | ServerAnswer.Reply r ->
                equal expect "Replay(Job Failed) status 202" 202 r.Status

                match Job.read Inventory.Methods.export.Method (defaultArg r.Body "") with
                | Ok {
                         Handle = "replay-job-err"
                         State = JobState.Failed(CallError.Rejected(Category.System, _))
                     } -> ()
                | other -> expect (sprintf "expected sanitised Failed(System) job doc, got %A" other) false
            | ServerAnswer.Streaming _ -> expect "unexpected stream" false

        for corruptJob in
            [
                {
                    Handle = "invalid handle!"
                    State = JobState.Queued
                }
                {
                    Handle = "replay-job-bad-prog"
                    State = JobState.Running(Some 1.5)
                }
                {
                    Handle = "replay-job-bad-res"
                    State = JobState.Succeeded(Some rawSurrogateJson)
                }
                {
                    Handle = "replay-job-wrong-type"
                    State = JobState.Succeeded(Some "123")
                }
            ] do
            nextAdmitOverride <- Some(AdmissionResult.Replay(RecordedReply.Job corruptJob))

            match now (Server.serveProfiles sanitisingHost jobs profiles clerk (request "Inventory/export" "{}")) with
            | ServerAnswer.Reply r -> assertSystemRejection $"Replay(Job {corruptJob.Handle})" r
            | ServerAnswer.Streaming _ -> expect "unexpected stream" false

    case
        "ServerHost.SameOwner matches per-request reference-typed and NoEquality principals without structural equality, and contains SameOwner exceptions"
    <| fun expect ->
        // 1. NoEquality principal type over defaultsWithSameOwner.
        let sameNoEq (owner: NoEqualityPrincipal) (caller: NoEqualityPrincipal) : bool =
            owner.Authenticated
            && caller.Authenticated
            && owner.SubjectId = caller.SubjectId

        let admitNoEq (p: NoEqualityPrincipal) (a: Admission) : Async<AdmissionResult<string>> = async {
            let missing =
                a.Method.Method.Authority
                |> List.filter (fun auth -> not (List.contains auth p.Holds))

            return
                if List.isEmpty missing then
                    AdmissionResult.Run p.SubjectId
                else
                    AdmissionResult.Refuse(CallError.Rejected(Category.Auth, "missing authority"))
        }

        let noEqJobs = JobMemory.store<NoEqualityPrincipal> (fun () -> "job-noeq-1")

        let noEqHost =
            ServerHost.defaultsWithSameOwner (BodyLimit.Bytes 4096) sameNoEq admitNoEq
            |> ServerHost.withScheduleJob ServerHost.scheduleNow

        let profiles =
            match
                Server.registerProfiles
                    (Inventory.entries implementation)
                    (Inventory.jobs implementation)
                    (Inventory.streams implementation)
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let aliceReq1 = NoEqualityPrincipal(true, "user-alice", 1, clerk.Holds)
        let aliceReq2 = NoEqualityPrincipal(true, "user-alice", 2, clerk.Holds)
        let bobReq = NoEqualityPrincipal(true, "user-bob", 3, clerk.Holds)
        let anon1 = NoEqualityPrincipal(false, "", 4, clerk.Holds)
        let anon2 = NoEqualityPrincipal(false, "", 5, clerk.Holds)

        expect "aliceReq1 and aliceReq2 are distinct instances" (not (obj.ReferenceEquals(aliceReq1, aliceReq2)))

        match now (Server.serveAll noEqHost noEqJobs profiles aliceReq1 (request "Inventory/export" "{}")) with
        | BinaryServerAnswer.Reply r -> equal expect "NoEquality job start 202" 202 r.Status
        | BinaryServerAnswer.Streaming _ -> expect "unexpected stream" false

        let watchReq handle = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes $"""{{"handle":"{handle}"}}"""
        }

        match now (Server.serveAll noEqHost noEqJobs profiles aliceReq2 (watchReq "job-noeq-1")) with
        | BinaryServerAnswer.Streaming s ->
            let buf = ResizeArray<byte[]>()

            now (
                s.Body(fun b -> async {
                    buf.Add b
                    return true
                })
            )

            match Stream.read (Job.ofJson Inventory.Methods.export.Method) (Array.concat buf) with
            | Ok [ Frame.Item {
                                  State = JobState.Succeeded(Some "\"AQID\"")
                              }
                   Frame.End ] -> ()
            | other -> expect (sprintf "expected aliceReq2 watch Succeeded, got %A" other) false
        | BinaryServerAnswer.Reply r -> expect $"expected aliceReq2 watch Streaming, got {r.Status}" false

        match now (Server.serveAll noEqHost noEqJobs profiles bobReq (watchReq "job-noeq-1")) with
        | BinaryServerAnswer.Reply r -> equal expect "bobReq watch rejected 404" 404 r.Status
        | BinaryServerAnswer.Streaming _ -> expect "bobReq must not stream" false

        // Anonymous job cannot be watched even by another anonymous request when SameOwner requires Authenticated.
        let anonJobs = JobMemory.store<ReferencePrincipal> (fun () -> "job-anon-1")
        let faults = ResizeArray<string * string>()
        let mutable throwInSameOwner = false

        let refHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) (fun (p: ReferencePrincipal) a -> async {
                let missing =
                    a.Method.Method.Authority
                    |> List.filter (fun auth -> not (List.contains auth p.Holds))

                return
                    if List.isEmpty missing then
                        AdmissionResult.Run p.SubjectId
                    else
                        AdmissionResult.Refuse(CallError.Rejected(Category.Auth, "missing"))
            })
            |> ServerHost.withScheduleJob ServerHost.scheduleNow
            |> ServerHost.withSameOwner (fun owner caller ->
                if throwInSameOwner then
                    failwith "same-owner-boom"

                owner.Authenticated
                && caller.Authenticated
                && owner.SubjectId = caller.SubjectId)
            |> ServerHost.withOnFault (fun m _ _ ex -> faults.Add(m, ex.Message))

        let refAnon1 = ReferencePrincipal(false, "", clerk.Holds)
        let refAnon2 = ReferencePrincipal(false, "", clerk.Holds)
        expect "ReferencePrincipal instances differ by = (reference equality)" (refAnon1 <> refAnon2)

        let _ =
            now (Server.serveProfiles refHost anonJobs profiles refAnon1 (request "Inventory/export" "{}"))

        match now (Server.serveProfiles refHost anonJobs profiles refAnon2 (watchReq "job-anon-1")) with
        | ServerAnswer.Reply r -> equal expect "anonymous cross-request watch rejected 404" 404 r.Status
        | ServerAnswer.Streaming _ -> expect "anonymous watch must not stream" false

        throwInSameOwner <- true

        match now (Server.serveProfiles refHost anonJobs profiles refAnon2 (watchReq "job-anon-1")) with
        | ServerAnswer.Reply r ->
            equal expect "throwing SameOwner contained as 500" 500 r.Status
            expect "throwing SameOwner leaks no text" (not ((defaultArg r.Body "").Contains "same-owner-boom"))
        | ServerAnswer.Streaming _ -> expect "throwing SameOwner must not stream" false

        equal expect "throwing SameOwner reported once to OnFault" [ "$watch", "same-owner-boom" ] (List.ofSeq faults)

        // Also verify ServerHost.ownerBy projection helper over ReferencePrincipal.
        let byKey =
            ServerHost.ownerBy (fun (p: ReferencePrincipal) -> p.Authenticated, p.SubjectId)

        let refAlice1 = ReferencePrincipal(true, "alice", clerk.Holds)
        let refAlice2 = ReferencePrincipal(true, "alice", clerk.Holds)
        equal expect "ownerBy matches distinct instances for same key" true (byKey refAlice1 refAlice2)

    case
        "server abandonment emits Frame.Failed CallError.Cancelled on streams and watches without faulting or cancelling watched jobs"
    <| fun expect ->
        let faults = ResizeArray<string * string>()
        let streamTokenObserved = ref false
        let resumeStream = ref (fun () -> ())

        let impl: Inventory.Server<string> = {
            implementation with
                watch =
                    fun _ _ deliver -> async {
                        let! ok = deliver line
                        expect "first stream item delivered" ok
                        let! ct = Async.CancellationToken

                        return!
                            Async.FromContinuations(fun (resume, _, ccont) ->
                                let _ =
                                    ct.Register(
                                        System.Action(fun () ->
                                            streamTokenObserved.Value <- true
                                            ccont (System.OperationCanceledException()))
                                    )

                                resumeStream.Value <- fun () -> resume (Ok()))
                    }
        }

        let profiles =
            match Server.registerProfiles (Inventory.entries impl) (Inventory.jobs impl) (Inventory.streams impl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobMemory.store<Principal> (fun () -> "job-abandon-1")

        let streamReq: ServerRequest = {
            Method = "POST"
            Route = "Inventory/watch"
            Headers = [
                "Content-Type", "application/json"
                "Accept", Stream.MediaType
                Negotiation.Header, "2"
            ]
            Body = Hash.utf8Bytes """{"filter":{"$type":"All"}}"""
        }

        // 1. Per-stream StreamingReply.write / BodyWithServerAbandon cancels in-flight stream producer and writes Cancelled frame.
        let baseHost =
            ServerHost.defaults (BodyLimit.Bytes 4096) admit
            |> ServerHost.withOnFault (fun m _ _ ex -> faults.Add(m, ex.Message))

        match now (Server.serveAll baseHost jobs profiles clerk streamReq) with
        | BinaryServerAnswer.Reply r -> expect $"expected stream, got {r.Status}" false
        | BinaryServerAnswer.Streaming s ->
            use serverStop = new System.Threading.CancellationTokenSource()
            let chunks = ResizeArray<byte[]>()
            let finished = ref false

            Async.StartWithContinuations(
                StreamingReply.write
                    serverStop.Token
                    (fun bytes -> async {
                        chunks.Add bytes
                        return true
                    })
                    s,
                (fun () -> finished.Value <- true),
                (fun ex -> expect $"unexpected error: {ex.Message}" false),
                (fun _ -> expect "server abandonment must complete cleanly, not ccont caller" false)
            )

            equal expect "one item frame written before server abandonment" 1 chunks.Count
            equal expect "stream still open before serverStop.Cancel()" false finished.Value
            serverStop.Cancel()

            equal
                expect
                "stream body completed cleanly on server abandonment"
                true
                (awaitSettled (fun () -> if finished.Value then Some true else None))

            equal expect "stream producer observed cancellation" true streamTokenObserved.Value

            match Stream.read (Reply.ofJson Inventory.Methods.watch.Method) (Array.concat chunks) with
            | Ok [ Frame.Item _; Frame.Failed CallError.Cancelled ] -> ()
            | other -> expect (sprintf "expected [Item; Failed Cancelled], got %A" other) false

        // 2. Host-wide ServerHost.withServerAbandon works through plain StreamingReply.Body too.
        use hostShutdown = new System.Threading.CancellationTokenSource()
        let shutdownHost = baseHost |> ServerHost.withServerAbandon hostShutdown.Token

        // Watch an active parked job: server abandonment emits Failed Cancelled, unsubscribes waiter, and leaves job running!
        let jobFinish = ref (fun () -> ())

        let parkedJobEntry: JobEntry<string> = {
            Method = Inventory.Methods.export.Method
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun _ report ->
                                Async.FromContinuations(fun (resume, _, _) ->
                                    report 0.4
                                    jobFinish.Value <- fun () -> resume (Ok(Some "\"AQID\"")))
                    }
        }

        let jobProfiles =
            match Server.registerProfiles [] [ parkedJobEntry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let syncShutdownHost =
            shutdownHost |> ServerHost.withScheduleJob ServerHost.scheduleNow

        let _ =
            now (Server.serveProfiles syncShutdownHost jobs jobProfiles clerk (request "Inventory/export" "{}"))

        let watchReq: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes """{"handle":"job-abandon-1"}"""
        }

        match now (Server.serveProfiles syncShutdownHost jobs jobProfiles clerk watchReq) with
        | ServerAnswer.Reply r -> expect $"expected watch stream, got {r.Status}" false
        | ServerAnswer.Streaming watchStream ->
            let watchChunks = ResizeArray<byte[]>()
            let watchDone = ref false

            Async.StartWithContinuations(
                watchStream.Body(fun b -> async {
                    watchChunks.Add b
                    return true
                }),
                (fun () -> watchDone.Value <- true),
                (fun ex -> expect $"watch error: {ex.Message}" false),
                (fun _ -> expect "watch server abandonment must not ccont caller" false)
            )

            equal expect "initial Running(0.4) frame written" 1 watchChunks.Count
            equal expect "watch waiting before hostShutdown" false watchDone.Value
            hostShutdown.Cancel()

            equal
                expect
                "watch closed cleanly on hostShutdown"
                true
                (awaitSettled (fun () -> if watchDone.Value then Some true else None))

            match Stream.read (Job.ofJson Inventory.Methods.export.Method) (Array.concat watchChunks) with
            | Ok [ Frame.Item {
                                  Handle = "job-abandon-1"
                                  State = JobState.Running(Some 0.4)
                              }
                   Frame.Failed CallError.Cancelled ] -> ()
            | other -> expect (sprintf "expected Running(0.4) then Failed Cancelled, got %A" other) false

        // Background job was NOT cancelled by abandoning the watch: finishing it transitions to Succeeded, readable on a fresh host!
        jobFinish.Value()

        awaitSettled (fun () ->
            match findJobFor jobs clerk "job-abandon-1" with
            | Some { State = JobState.Succeeded _ } -> Some()
            | _ -> None)

        let freshHost = baseHost |> ServerHost.withScheduleJob ServerHost.scheduleNow

        match now (Server.serveProfiles freshHost jobs jobProfiles clerk watchReq) with
        | ServerAnswer.Streaming secondWatch ->
            let buf = ResizeArray<byte[]>()

            now (
                secondWatch.Body(fun b -> async {
                    buf.Add b
                    return true
                })
            )

            match Stream.read (Job.ofJson Inventory.Methods.export.Method) (Array.concat buf) with
            | Ok [ Frame.Item {
                                  Handle = "job-abandon-1"
                                  State = JobState.Succeeded(Some "\"AQID\"")
                              }
                   Frame.End ] -> ()
            | other -> expect (sprintf "expected job still Succeeded on re-watch, got %A" other) false
        | ServerAnswer.Reply r -> expect $"expected second watch stream, got {r.Status}" false

        equal expect "server abandonment produced zero OnFault calls" 0 faults.Count

    case
        "Server.serveAll dispatches JSON, CBOR, batch, job, watch and stream profiles, and JobMemory isolates throwing callbacks, scales waiters in O(1), and enforces maxActive"
    <| fun expect ->
        let profiles =
            match
                Server.registerProfiles
                    (Inventory.entries implementation)
                    (Inventory.jobs implementation)
                    (Inventory.streams implementation)
            with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let mutable seqNo = 0

        let jobs =
            JobMemory.store<Principal> (fun () ->
                seqNo <- seqNo + 1
                $"job-all-{seqNo}")

        let allHost = host |> ServerHost.withScheduleJob ServerHost.scheduleNow

        // 1. Server.serveAll across all five profiles + check-order on CBOR to JSON-only and unknown routes.
        match now (Server.serveAll allHost jobs profiles clerk (request "Inventory/count" "{}")) with
        | BinaryServerAnswer.Reply r ->
            equal expect "serveAll JSON call status 200" 200 r.Status
            equal expect "serveAll JSON call body" (Some "7") (r.Body |> Option.bind Utf8.decode)
        | BinaryServerAnswer.Streaming _ -> expect "unexpected stream" false

        let cborGetArgs =
            match Request.writeBinary Inventory.Methods.get.Method [ "sku", VStr "A-1" ] with
            | Ok b -> b
            | Error e -> failwith e

        match
            now (
                Server.serveAll allHost jobs profiles clerk {
                    Method = "POST"
                    Route = "Inventory/get"
                    Headers = [ "Content-Type", Encoding.mediaType Encoding.Binary; Negotiation.Header, "2" ]
                    Body = cborGetArgs
                }
            )
        with
        | BinaryServerAnswer.Reply r ->
            equal expect "serveAll CBOR call status 200" 200 r.Status

            equal
                expect
                "serveAll CBOR Content-Type"
                [ Encoding.mediaType Encoding.Binary ]
                (r.Headers |> List.filter (fun (k, _) -> k = "Content-Type") |> List.map snd)

            equal
                expect
                "serveAll CBOR body decodes to StockLine"
                (Ok line)
                (MethodBinding.readBinaryResult Inventory.Methods.get r.Body)
        | BinaryServerAnswer.Streaming _ -> expect "unexpected stream" false

        // Unknown route with CBOR Content-Type still fails Check 1 (404 unknownMethod), while JSON-only profile routes fail Check 3 (415).
        match
            now (
                Server.serveAll allHost jobs profiles clerk {
                    Method = "POST"
                    Route = "Inventory/noSuchMethod"
                    Headers = [ "Content-Type", Encoding.mediaType Encoding.Binary; Negotiation.Header, "2" ]
                    Body = [||]
                }
            )
        with
        | BinaryServerAnswer.Reply r -> equal expect "serveAll unknown route with CBOR is 404" 404 r.Status
        | BinaryServerAnswer.Streaming _ -> expect "unexpected stream" false

        for jsonOnlyRoute in [ Batch.Route; Job.WatchRoute; "Inventory/export"; "Inventory/watch" ] do
            match
                now (
                    Server.serveAll allHost jobs profiles clerk {
                        Method = "POST"
                        Route = jsonOnlyRoute
                        Headers = [ "Content-Type", Encoding.mediaType Encoding.Binary; Negotiation.Header, "2" ]
                        Body = [||]
                    }
                )
            with
            | BinaryServerAnswer.Reply r -> equal expect $"serveAll CBOR on {jsonOnlyRoute} is 415" 415 r.Status
            | BinaryServerAnswer.Streaming _ -> expect $"CBOR on {jsonOnlyRoute} must not stream" false

        // 2. JobMemory callback isolation in releaseAll and HeldJob notifications:
        //    even if waiter 1's continuation and econt throw synchronously, waiter 2 on the same job AND waiters on
        //    subsequent evicted jobs all wake cleanly without crashing Start/Move/Forget.
        let mutable clockSec = 0
        let mutable isoSeq = 0

        let isoMem =
            JobMemory<Principal>(
                (fun () ->
                    isoSeq <- isoSeq + 1
                    $"job-iso-{isoSeq}"),
                (fun () -> System.TimeSpan.FromSeconds(float clockSec)),
                System.TimeSpan.FromSeconds 10.0,
                1,
                None
            )

        let isoPort = isoMem.Store

        let r1 =
            match now (isoPort.Start clerk "Inventory.export") with
            | Ok r -> r
            | Error e -> failwith e

        let r2 =
            match now (isoPort.Start clerk "Inventory.export") with
            | Ok r -> r
            | Error e -> failwith e

        let wokenSameJob = ref false
        let waiter1Faulted = ref false

        let waiterEcont (ex: exn) =
            waiter1Faulted.Value <- true
#if FABLE_COMPILER
            raise ex
#else
            ignore ex
#endif

        // Waiter 1 on r1 throws when woken!
        Async.StartWithContinuations(
            async {
                let! _ = isoPort.Wait r1.Handle r1.Snapshot
                return failwith "waiter-1-cont-boom"
            },
            ignore,
            waiterEcont,
            ignore
        )

        Async.StartWithContinuations(
            isoPort.Wait r1.Handle r1.Snapshot,
            (fun res ->
                wokenSameJob.Value <-
                    match res with
                    | Ok(Some _) -> true
                    | _ -> false),
            ignore,
            ignore
        )

        match now (isoPort.Move r1.Handle r1.Snapshot (JobState.Succeeded(Some "\"AQID\""))) with
        | Ok _ -> ()
        | Error e -> expect (sprintf "r1 move failed: %A" e) false

        equal
            expect
            "second waiter on r1 still woke after waiter 1 threw"
            true
            (awaitSettled (fun () ->
                if wokenSameJob.Value && waiter1Faulted.Value then
                    Some true
                else
                    None))

        // Now move r1 and r2 to terminal and attach throwing + healthy waiters to test releaseAll eviction across multiple jobs.
        let r3 =
            match now (isoPort.Start clerk "Inventory.export") with
            | Ok r -> r
            | Error e -> failwith e

        let s2Done =
            match now (isoPort.Move r2.Handle r2.Snapshot (JobState.Succeeded(Some "\"AQID\""))) with
            | Ok s -> s
            | Error e -> failwithf "%A" e

        let s3Done =
            match now (isoPort.Move r3.Handle r3.Snapshot (JobState.Succeeded(Some "\"AQID\""))) with
            | Ok s -> s
            | Error e -> failwithf "%A" e

        // Re-create two fresh jobs in a maxFinished=2 store so both evict together via holdDuration in releaseAll.
        let mutable evSeq = 0
        let mutable evSec = 0

        let evPort =
            JobMemory.storeWithLimits<Principal>
                (fun () ->
                    evSeq <- evSeq + 1
                    $"job-ev-{evSeq}")
                (fun () -> System.TimeSpan.FromSeconds(float evSec))
                (System.TimeSpan.FromSeconds 5.0)
                10
                None

        let e1 =
            match now (evPort.Start clerk "Inventory.export") with
            | Ok r -> r
            | Error e -> failwith e

        let e2 =
            match now (evPort.Start clerk "Inventory.export") with
            | Ok r -> r
            | Error e -> failwith e

        let e1Term =
            match now (evPort.Move e1.Handle e1.Snapshot (JobState.Succeeded(Some "\"AQID\""))) with
            | Ok s -> s
            | Error e -> failwithf "%A" e

        let e2Term =
            match now (evPort.Move e2.Handle e2.Snapshot (JobState.Succeeded(Some "\"AQID\""))) with
            | Ok s -> s
            | Error e -> failwithf "%A" e

        ignore (s2Done, s3Done)
        let ev1Faulted = ref false
        let ev2WokeNone = ref false

        let ev1Econt (ex: exn) =
            ev1Faulted.Value <- true
#if FABLE_COMPILER
            raise ex
#else
            ignore ex
#endif

        Async.StartWithContinuations(
            async {
                let! _ = evPort.Wait e1.Handle e1Term
                return failwith "evicted-1-boom"
            },
            ignore,
            ev1Econt,
            ignore
        )

        Async.StartWithContinuations(
            evPort.Wait e2.Handle e2Term,
            (fun res -> ev2WokeNone.Value <- (res = Ok None)),
            ignore,
            ignore
        )

        evSec <- 20

        match now (evPort.Start clerk "Inventory.export") with
        | Ok e3 -> equal expect "Start succeeded cleanly despite throwing evicted waiter" "job-ev-3" e3.Handle
        | Error err -> expect $"Start failed during releaseAll: {err}" false

        equal
            expect
            "second evicted job's waiter still woke with Ok None"
            true
            (awaitSettled (fun () ->
                if ev2WokeNone.Value && ev1Faulted.Value then
                    Some true
                else
                    None))

        // 3. O(1) dictionary waiter unsubscription over 2,000 cancelled waiters + 1 live waiter.
        let dictJobs = JobMemory.store<Principal> (fun () -> "job-dict-waiters")

        let dictStarted =
            match now (dictJobs.Start clerk "Inventory.export") with
            | Ok r -> r
            | Error e -> failwith e

        let cancelledCount = ref 0

        for _ in 1..2000 do
            use cts = new System.Threading.CancellationTokenSource()

            Async.StartWithContinuations(
                dictJobs.Wait dictStarted.Handle dictStarted.Snapshot,
                (fun _ -> expect "cancelled waiter must not resume" false),
                ignore,
                (fun _ -> lock dictJobs (fun () -> cancelledCount.Value <- cancelledCount.Value + 1)),
                cts.Token
            )

            cts.Cancel()

        equal
            expect
            "all 2000 waiters cancelled cleanly"
            2000
            (awaitSettled (fun () ->
                let c = lock dictJobs (fun () -> cancelledCount.Value)
                if c = 2000 then Some c else None))

        let survivingWoke = ref None

        Async.StartWithContinuations(
            dictJobs.Wait dictStarted.Handle dictStarted.Snapshot,
            (fun res -> survivingWoke.Value <- Some res),
            ignore,
            ignore
        )

        match now (dictJobs.Move dictStarted.Handle dictStarted.Snapshot (JobState.Succeeded(Some "\"AQID\""))) with
        | Ok moved ->
            equal
                expect
                "surviving waiter received Succeeded snapshot"
                (Ok(Some moved))
                (awaitSettled (fun () -> survivingWoke.Value))
        | Error e -> expect (sprintf "move failed: %A" e) false

        // 4. Optional maxActive ceiling: enforces cap without calling mint, frees slots on terminal Move and Forget, clamps negative to 0.
        let mutable activeMints = 0

        let boundedMem =
            JobMemory<Principal>(
                (fun () ->
                    activeMints <- activeMints + 1
                    $"job-cap-{activeMints}"),
                (fun () -> System.TimeSpan.Zero),
                System.TimeSpan.FromMinutes 15.0,
                100,
                Some 2
            )

        let boundedPort = boundedMem.Store

        let a1 =
            match now (boundedPort.Start clerk "Inventory.export") with
            | Ok r -> r
            | Error e -> failwith e

        let a2 =
            match now (boundedPort.Start clerk "Inventory.export") with
            | Ok r -> r
            | Error e -> failwith e

        match now (boundedPort.Start clerk "Inventory.export") with
        | Error _ -> equal expect "rejected 3rd active job did not invoke mint" 2 activeMints
        | Ok r -> expect $"expected 3rd active job to be refused at maxActive=2, got {r.Handle}" false

        // Moving a1 to terminal Succeeded frees an active slot even while a1 remains held as a finished job.
        match now (boundedPort.Move a1.Handle a1.Snapshot (JobState.Succeeded(Some "\"AQID\""))) with
        | Ok _ -> ()
        | Error e -> expect (sprintf "a1 finish failed: %A" e) false

        let a3 =
            match now (boundedPort.Start clerk "Inventory.export") with
            | Ok r -> r
            | Error e -> failwith $"expected slot freed after a1 finished: {e}"

        equal expect "a3 minted handle 3" "job-cap-3" a3.Handle

        // Forgetting active job a2 also frees an active slot immediately.
        boundedMem.Forget a2.Handle

        match now (boundedPort.Start clerk "Inventory.export") with
        | Ok a4 -> equal expect "a4 started after Forget freed a2's active slot" "job-cap-4" a4.Handle
        | Error e -> expect $"expected slot freed after Forget: {e}" false

        let zeroActivePort =
            JobMemory.storeWithLimits<Principal>
                (fun () -> "never")
                (fun () -> System.TimeSpan.Zero)
                System.TimeSpan.Zero
                10
                (Some -5)

        match now (zeroActivePort.Start clerk "Inventory.export") with
        | Error _ -> ()
        | Ok r -> expect $"negative maxActive must clamp to 0 and refuse Start, got {r.Handle}" false
]

#if FABLE_COMPILER
let private threadedCases: Case list = []
#else
let private threadedCases: Case list = [
    case "woken watch continuations run outside JobStore and HeldJob locks"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let beginWork = ref ignore
        let memory = JobMemory<Principal>(fun () -> "job-lockfree-1")
        let jobs = memory.Store
        let gatedHost = host |> ServerHost.withScheduleJob (fun s -> beginWork.Value <- s)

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
            now (Server.serveProfiles gatedHost jobs profiles clerk (request "Inventory/export" "{}"))

        let watchReq: ServerRequest = {
            Method = "POST"
            Route = Job.WatchRoute
            Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
            Body = Hash.utf8Bytes """{"handle":"job-lockfree-1"}"""
        }

        match now (Server.serveProfiles gatedHost jobs profiles clerk watchReq) with
        | ServerAnswer.Streaming reply ->
            let reenteredFromOtherThread = ref 0
            let finished = ref false

            Async.StartWithContinuations(
                reply.Body(fun _ -> async {
                    // When woken by Move, Progress or Forget, block on a second thread calling back into JobStore: any
                    // lock still held during resume would deadlock here.
                    let probe =
                        System.Threading.Tasks.Task.Run(fun () ->
                            let _ = findJobFor jobs clerk "job-lockfree-1"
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
            progressJob jobs "job-lockfree-1" 0.5
            awaitSettled (fun () -> if reenteredFromOtherThread.Value >= 3 then Some() else None)
            memory.Forget "job-lockfree-1"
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
                let jobs = JobMemory.store<Principal> (fun () -> handle)
                let gatedHost = host |> ServerHost.withScheduleJob (fun s -> beginWork.Value <- s)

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
                    now (Server.serveProfiles gatedHost jobs profiles clerk (request "Inventory/export" "{}"))

                let watchReq: ServerRequest = {
                    Method = "POST"
                    Route = Job.WatchRoute
                    Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
                    Body = Hash.utf8Bytes $"""{{"handle":"{handle}"}}"""
                }

                match now (Server.serveProfiles gatedHost jobs profiles clerk watchReq) with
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

        let memory =
            JobMemory<Principal>(fun () ->
                next.Value <- next.Value + 1
                $"job-mt-{next.Value}")

        let jobs = memory.Store
        let parkedHost = host |> ServerHost.withScheduleJob ignore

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
                    match now (jobs.Start clerk (MethodDescriptor.name d)) with
                    | Ok job ->
                        if i % 2 = 0 then
                            memory.Forget job.Handle
                            forgotten.Add job.Handle
                        else
                            kept.Add job.Handle
                    | Error e -> failwith e)

        let watcherAndWriter =
            System.Threading.Tasks.Task.Run(fun () ->
                gate.Wait()

                for i in 1..2000 do
                    let probeHandle = $"job-mt-{i}"
                    let _ = findJobFor jobs clerk probeHandle

                    let watchReq: ServerRequest = {
                        Method = "POST"
                        Route = Job.WatchRoute
                        Headers = [ "Content-Type", "application/json"; "Accept", Stream.MediaType ]
                        Body = Hash.utf8Bytes $"""{{"handle":"{probeHandle}"}}"""
                    }

                    let _ = now (Server.serveProfiles parkedHost jobs profiles clerk watchReq)

                    match now (jobs.Start clerk (MethodDescriptor.name d)) with
                    | Ok job ->
                        if i % 3 = 0 then
                            memory.Forget job.Handle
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
            expect $"retained handle {h} is present" (Option.isSome (findJobFor jobs clerk h))

        for h in forgotten do
            expect $"forgotten handle {h} is absent" (Option.isNone (findJobFor jobs clerk h))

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

        let jobs = JobMemory.store<Principal> (fun () -> "unused")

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

    case
        "request cancellation surfacing as TaskCanceledException via Async.AwaitTask ends as cancelled without reaching OnFault"
    <| fun expect ->
        let testSync = obj ()
        let faults = ResizeArray<string * Principal * exn>()

        let recordFault m p _ ex =
            lock testSync (fun () -> faults.Add(m, p, ex))

        let faultHost =
            ServerHost.defaults BodyLimit.Unbounded admit
            |> ServerHost.withOnFault recordFault

        // 1. Single call awaiting a Task bound to the request's own CancellationToken.
        let started = new System.Threading.ManualResetEventSlim(false)
        let writeRan = ref false

        let taskCancelImpl: Inventory.Server<string> = {
            implementation with
                get =
                    fun _ args -> async {
                        let! ct = Async.CancellationToken

                        if args.Sku = "await-request-ct" then
                            started.Set()
                            do! Async.AwaitTask(System.Threading.Tasks.Task.Delay(10_000, ct))
                            return Ok line
                        elif args.Sku = "throw-if-cancelled" then
                            ct.ThrowIfCancellationRequested()
                            return Ok line
                        elif args.Sku = "await-local-ct" then
                            use localCts = new System.Threading.CancellationTokenSource()
                            localCts.Cancel()
                            do! Async.AwaitTask(System.Threading.Tasks.Task.FromCanceled localCts.Token)
                            return Ok line
                        else
                            return Ok line
                    }
                put =
                    fun _ _ -> async {
                        writeRan.Value <- true
                        return Ok()
                    }
                watch =
                    fun _ _ _ -> async {
                        let! ct = Async.CancellationToken
                        started.Set()
                        do! Async.AwaitTask(System.Threading.Tasks.Task.Delay(10_000, ct))
                        return Ok()
                    }
        }

        let profiles =
            match Server.registerProfiles (Inventory.entries taskCancelImpl) [] (Inventory.streams taskCancelImpl) with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let jobs = JobMemory.store<Principal> (fun () -> "unused")

        // Single call cancelled via Task.Delay(..., ct) -> ends as cancelled, zero faults.
        do
            use cts = new System.Threading.CancellationTokenSource()
            let outcome = ref (None: string option)

            Async.StartWithContinuations(
                Server.serve faultHost profiles clerk (request "Inventory/get" """{"sku":"await-request-ct"}"""),
                (fun _ -> lock testSync (fun () -> outcome.Value <- Some "replied")),
                (fun ex -> lock testSync (fun () -> outcome.Value <- Some $"errored:{ex.Message}")),
                (fun _ -> lock testSync (fun () -> outcome.Value <- Some "cancelled")),
                cts.Token
            )

            expect "single Task.Delay handler entered" (started.Wait 2000)
            cts.Cancel()

            equal
                expect
                "single TaskCanceledException on request ct ended as cancelled"
                "cancelled"
                (awaitSettled (fun () -> lock testSync (fun () -> outcome.Value)))

            equal
                expect
                "single TaskCanceledException on request ct produced zero faults"
                0
                (lock testSync (fun () -> faults.Count))

        // Batch with Task.Delay(..., ct) followed by WritesHost barrier -> ends as cancelled, barrier never runs, zero faults.
        do
            started.Reset()
            writeRan.Value <- false
            use cts = new System.Threading.CancellationTokenSource()
            let outcome = ref (None: string option)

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
                            Arguments = JObj [ "sku", JStr "await-request-ct" ]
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

            Async.StartWithContinuations(
                Server.serveProfiles faultHost jobs profiles clerk {
                    Method = "POST"
                    Route = Batch.Route
                    Headers = [ "Content-Type", "application/json" ]
                    Body = body
                },
                (fun _ -> lock testSync (fun () -> outcome.Value <- Some "replied")),
                (fun ex -> lock testSync (fun () -> outcome.Value <- Some $"errored:{ex.Message}")),
                (fun _ -> lock testSync (fun () -> outcome.Value <- Some "cancelled")),
                cts.Token
            )

            expect "batch Task.Delay handler entered" (started.Wait 2000)
            cts.Cancel()

            equal
                expect
                "batch TaskCanceledException on request ct ended as cancelled"
                "cancelled"
                (awaitSettled (fun () -> lock testSync (fun () -> outcome.Value)))

            equal expect "batch WritesHost barrier never ran after TaskCanceledException" false writeRan.Value

            equal
                expect
                "batch TaskCanceledException on request ct produced zero faults"
                0
                (lock testSync (fun () -> faults.Count))

        // Stream producer awaiting Task.Delay(..., ct) -> ends as cancelled, writes no Failed frame, zero faults.
        do
            started.Reset()
            use cts = new System.Threading.CancellationTokenSource()
            let chunks = ResizeArray<byte[]>()
            let outcome = ref (None: string option)

            let streamReq: ServerRequest = {
                Method = "POST"
                Route = "Inventory/watch"
                Headers = [
                    "Content-Type", "application/json"
                    "Accept", Stream.MediaType
                    Negotiation.Header, "2"
                ]
                Body = Hash.utf8Bytes """{"filter":{"$type":"All"}}"""
            }

            match Async.RunSynchronously(Server.serveProfiles faultHost jobs profiles clerk streamReq) with
            | ServerAnswer.Streaming streaming ->
                Async.StartWithContinuations(
                    streaming.Body(fun bytes -> async {
                        chunks.Add bytes
                        return true
                    }),
                    (fun () -> lock testSync (fun () -> outcome.Value <- Some "completed")),
                    (fun ex -> lock testSync (fun () -> outcome.Value <- Some $"errored:{ex.Message}")),
                    (fun _ -> lock testSync (fun () -> outcome.Value <- Some "cancelled")),
                    cts.Token
                )

                expect "stream Task.Delay handler entered" (started.Wait 2000)
                cts.Cancel()

                equal
                    expect
                    "stream TaskCanceledException on request ct ended as cancelled"
                    "cancelled"
                    (awaitSettled (fun () -> lock testSync (fun () -> outcome.Value)))

                equal expect "stream wrote no Failed frame" 0 chunks.Count

                equal
                    expect
                    "stream TaskCanceledException on request ct produced zero faults"
                    0
                    (lock testSync (fun () -> faults.Count))
            | ServerAnswer.Reply r -> expect $"expected streaming answer, got {r.Status}" false

        // Contrast: a TaskCanceledException from a local token while request ct is NOT cancelled IS a host fault.
        let localFaultReply =
            Async.RunSynchronously(
                Server.serve faultHost profiles clerk (request "Inventory/get" """{"sku":"await-local-ct"}""")
            )

        equal expect "local TaskCanceledException answers 500" 500 localFaultReply.Status
        equal expect "local TaskCanceledException reached OnFault once" 1 (lock testSync (fun () -> faults.Count))

    case "no public ServerHost builder returns a ServerHost without requiring a BodyLimit or an existing ServerHost"
    <| fun expect ->
        let hostType = typeof<ServerHost<Principal, string>>

        match hostType.GetProperty("MaxBodyBytes") with
        | null -> expect "ServerHost has MaxBodyBytes property" false
        | prop -> equal expect "MaxBodyBytes has type BodyLimit" typeof<BodyLimit> prop.PropertyType

        match hostType.Assembly.GetType("Fuaran.RPC.ServerHost") with
        | null -> expect "ServerHost module exists" false
        | serverHostModule ->
            for m in
                serverHostModule.GetMethods(
                    System.Reflection.BindingFlags.Public ||| System.Reflection.BindingFlags.Static
                ) do
                if
                    m.ReturnType.IsGenericType
                    && m.ReturnType.GetGenericTypeDefinition() = typedefof<ServerHost<_, _>>
                then
                    let ps = m.GetParameters()

                    let requiresLimitOrHost =
                        ps
                        |> Array.exists (fun p ->
                            p.ParameterType = typeof<BodyLimit>
                            || (p.ParameterType.IsGenericType
                                && p.ParameterType.GetGenericTypeDefinition() = typedefof<ServerHost<_, _>>))

                    expect $"ServerHost.{m.Name} must require BodyLimit or an existing ServerHost" requiresLimitOrHost

    case "concurrent JobStore bursts respect maxFinished and preserve running jobs"
    <| fun expect ->
        let d = Inventory.Methods.export.Method
        let mutable seqNo = 0
        let mutable ticksMs = 0L

        let mint () =
            let n = System.Threading.Interlocked.Increment(&seqNo)
            $"job-mt-evict-{n}"

        let schedulePool (start: unit -> unit) =
            System.Threading.Tasks.Task.Run(fun () -> start ()) |> ignore

        let jobs =
            JobMemory.storeWith<Principal>
                mint
                (fun () -> System.TimeSpan.FromMilliseconds(float (System.Threading.Volatile.Read(&ticksMs))))
                (System.TimeSpan.FromSeconds 60.0)
                5

        let finishLive = new System.Threading.ManualResetEventSlim(false)

        let liveJob =
            match
                startJobOnPort schedulePool jobs clerk d (fun _ -> async {
                    finishLive.Wait()
                    return Ok(Some "\"AQID\"")
                })
            with
            | Ok j -> j
            | Error e -> failwith e

        let burstHandles = System.Collections.Concurrent.ConcurrentBag<string>()

        let workers =
            Array.init 8 (fun _ ->
                System.Threading.Tasks.Task.Run(fun () ->
                    for _ in 1..25 do
                        match
                            startJobOnPort schedulePool jobs clerk d (fun _ -> async.Return(Ok(Some "\"AQID\"")))
                        with
                        | Ok j -> burstHandles.Add j.Handle
                        | Error e -> failwith e

                        let _ = findJobFor jobs clerk liveJob.Handle
                        ()))

        let doneOk =
            System.Threading.Tasks.Task.WaitAll(workers, System.TimeSpan.FromSeconds 10.0)

        expect "concurrent burst workers completed" doneOk

        // Wait until all 200 burst jobs have reached terminal state (at most 5 remain held).
        awaitSettled (fun () ->
            let remaining =
                burstHandles
                |> Seq.filter (fun h -> (findJobFor jobs clerk h).IsSome)
                |> Seq.length

            if remaining <= 5 then Some() else None)

        let remainingFinished =
            burstHandles
            |> Seq.filter (fun h -> (findJobFor jobs clerk h).IsSome)
            |> Seq.length

        expect $"at most 5 finished jobs remain after 200-job burst (got {remainingFinished})" (remainingFinished <= 5)
        expect "running job survived concurrent burst" ((findJobFor jobs clerk liveJob.Handle).IsSome)

        // Advance clock past holdDuration: all finished jobs expire, running job still survives.
        System.Threading.Interlocked.Add(&ticksMs, 120_000L) |> ignore

        let remainingAfterTtl =
            burstHandles
            |> Seq.filter (fun h -> (findJobFor jobs clerk h).IsSome)
            |> Seq.length

        equal expect "all finished jobs evicted past holdDuration" 0 remainingAfterTtl
        expect "running job still survives past holdDuration" ((findJobFor jobs clerk liveJob.Handle).IsSome)

        finishLive.Set()
        finishLive.Dispose()

    case "concurrent movers racing on one job across threads: exactly one lands and the other is refused"
    <| fun expect ->
        let mutable seqNo = 0

        let jobs =
            JobMemory.store<Principal> (fun () ->
                let n = System.Threading.Interlocked.Increment(&seqNo)
                $"job-mt-mover-{n}")

        let mutable failures = 0

        for i in 1..500 do
            if failures = 0 then
                let started =
                    match now (jobs.Start clerk "Inventory.export") with
                    | Ok r -> r
                    | Error e -> failwith e

                let runningSnap =
                    match now (jobs.Move started.Handle started.Snapshot (JobState.Running None)) with
                    | Ok s -> s
                    | Error e -> failwith (sprintf "%A" e)

                use gate = new System.Threading.ManualResetEventSlim(false)
                let winA = JobState.Succeeded(Some "\"AQID\"")
                let winB = JobState.Failed CallError.Cancelled

                let moverA =
                    System.Threading.Tasks.Task.Run(fun () ->
                        gate.Wait()
                        Async.RunSynchronously(jobs.Move started.Handle runningSnap winA))

                let moverB =
                    System.Threading.Tasks.Task.Run(fun () ->
                        gate.Wait()
                        Async.RunSynchronously(jobs.Move started.Handle runningSnap winB))

                gate.Set()

                let completed =
                    System.Threading.Tasks.Task.WaitAll([| moverA :> System.Threading.Tasks.Task; moverB |], 3000)

                if not completed then
                    failures <- i
                    expect $"iteration {i} timed out" false
                else
                    match moverA.Result, moverB.Result with
                    | Ok s, Error JobMoveRefusal.Conflict ->
                        let held = findJobFor jobs clerk started.Handle |> Option.map _.State

                        if s.State <> winA || held <> Some winA then
                            failures <- i
                            expect (sprintf "iteration %d: mover A won with %A, held %A" i s.State held) false
                    | Error JobMoveRefusal.Conflict, Ok s ->
                        let held = findJobFor jobs clerk started.Handle |> Option.map _.State

                        if s.State <> winB || held <> Some winB then
                            failures <- i
                            expect (sprintf "iteration %d: mover B won with %A, held %A" i s.State held) false
                    | resA, resB ->
                        failures <- i

                        expect
                            (sprintf "iteration %d: expected one Ok and one Conflict, got %A and %A" i resA resB)
                            false

        equal expect "every concurrent two-mover race settled with one winner and one Conflict" 0 failures

    case
        "background jobs launched by ServerHost.defaults run off the request thread and do not capture request AsyncLocal values"
    <| fun expect ->
        let requestScope = System.Threading.AsyncLocal<string option>()
        let d = Inventory.Methods.export.Method
        use allowPrefixFinish = new System.Threading.ManualResetEventSlim(false)
        use jobCompleted = new System.Threading.ManualResetEventSlim(false)
        let observedPrefixThread = ref 0
        let observedPrefixLocal = ref (Some "uninitialized")
        let observedAsyncLocal = ref (Some "uninitialized")

        let entry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun _ _ ->
                                // Synchronous prefix BEFORE returning Async workflow or hitting first let!:
                                observedPrefixThread.Value <- System.Environment.CurrentManagedThreadId
                                observedPrefixLocal.Value <- requestScope.Value
                                allowPrefixFinish.Wait(3000) |> ignore

                                async {
                                    do! Async.Sleep 10
                                    observedAsyncLocal.Value <- requestScope.Value
                                    jobCompleted.Set()
                                    return Ok(Some "\"AQID\"")
                                }
                    }
        }

        let profiles =
            match Server.registerProfiles [] [ entry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let mutable seqNo = 0

        let jobs =
            JobMemory.store<Principal> (fun () ->
                let n = System.Threading.Interlocked.Increment(&seqNo)
                $"job-asynclocal-{n}")

        let defaultHost = ServerHost.defaults (BodyLimit.Bytes 4096) admit
        let callingThread = System.Environment.CurrentManagedThreadId
        requestScope.Value <- Some "request-tenant-42"

        // Even though the job's synchronous prefix blocks on allowPrefixFinish, serveAll returns 202 immediately on callingThread!
        let reply =
            Async.RunSynchronously(Server.serveAll defaultHost jobs profiles clerk (request "Inventory/export" "{}"))

        match reply with
        | BinaryServerAnswer.Reply r ->
            equal expect "serveAll returned 202 before synchronous prefix unblocked" 202 r.Status
        | BinaryServerAnswer.Streaming _ -> expect "unexpected stream" false

        equal expect "calling thread kept its own AsyncLocal" (Some "request-tenant-42") requestScope.Value
        allowPrefixFinish.Set()
        expect "background job completed within 3s" (jobCompleted.Wait 3000)

        expect
            "background job ran on a different thread from the request thread"
            (observedPrefixThread.Value <> 0 && observedPrefixThread.Value <> callingThread)

        equal expect "background job synchronous prefix saw clean AsyncLocal (None)" None observedPrefixLocal.Value
        equal expect "background job async continuation saw clean AsyncLocal (None)" None observedAsyncLocal.Value

        // Custom Task.Run scheduler is ALSO isolated from request AsyncLocal flow via ExecutionContext.SuppressFlow.
        use customDone = new System.Threading.ManualResetEventSlim(false)
        let customObserved = ref (Some "uninitialized")

        let customTaskEntry: JobEntry<string> = {
            Method = d
            Read =
                fun _ ->
                    Ok {
                        Arguments = []
                        Run =
                            fun _ _ -> async {
                                customObserved.Value <- requestScope.Value
                                customDone.Set()
                                return Ok(Some "\"AQID\"")
                            }
                    }
        }

        let customProfiles =
            match Server.registerProfiles [] [ customTaskEntry ] [] with
            | Ok t -> t
            | Error e -> failwithf "%A" e

        let taskRunHost =
            defaultHost
            |> ServerHost.withScheduleJob (fun start -> System.Threading.Tasks.Task.Run(fun () -> start ()) |> ignore)

        let _ =
            Async.RunSynchronously(
                Server.serveAll taskRunHost jobs customProfiles clerk (request "Inventory/export" "{}")
            )

        expect "Task.Run custom scheduler completed within 3s" (customDone.Wait 3000)
        equal expect "Task.Run custom scheduler saw clean AsyncLocal (None)" None customObserved.Value
        requestScope.Value <- None
]
#endif

let cases: Case list = sharedCases @ threadedCases
