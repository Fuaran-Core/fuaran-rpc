// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The further profiles in a `Fuaran.MVU` application: a drain's calls sent as one batch by the sender the performer
/// is built with by default; a stream as a resource, stopped by the model; and a job whose handle the model keeps,
/// watched as a resource keyed by it. Host-neutral: the Node runner compiles it too.
module Fuaran.RPC.MVU.Tests.ProfileTests

open System
open System.Collections.Generic
open Fuaran.MVU
open Fuaran.RPC
open Fuaran.RPC.MVU
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.MVU.Tests.Rig
open Fuaran.Transport
open Sample.Stock

let private batching: Case list = [
    case "a drain's calls travel as one request"
    <| fun expect ->
        let rig = build { setup with DefaultSender = true }
        emit rig [ get "A-1"; InventoryCall.Count; reserve "A-1" 2 ]
        equal expect "the requests on the wire" [ "$batch" ] (routes rig)

        let keys =
            match rig.Wire.Sent with
            | [ request ] ->
                match Batch.read (defaultArg request.Body "") with
                | Ok calls -> calls |> List.choose _.Key
                | Error refusal -> failwithf "the batch sent does not read: %A" refusal
            | sent -> failwithf "%d requests were sent" sent.Length

        equal expect "every call carries a key of its own" 3 (List.distinct keys).Length
        rig.Wire.AnswerAll()
        equal expect "the requests on the wire, once answered" 1 rig.Wire.Sent.Length

        equal
            expect
            "the replies, in emission order"
            [
                InventoryReply.Get(Ok(line "A-1" 3))
                InventoryReply.Count(Ok 7)
                InventoryReply.Reserve(Ok(reservation "A-1" 2))
            ]
            (replies rig)
]

// --- a stream and a job, as resources ---

/// One response whose body arrives as the case pushes it, and which records being abandoned.
[<Sealed>]
type private Held(request: HttpByteRequest) =
    let ready = Queue<byte[] option>()
    let mutable waiting: (byte[] option -> unit) option = None
    let mutable abandoned = false

    member _.Request = request
    member _.Abandoned = abandoned

    /// The handle a watch's request names.
    member _.Handle: string =
        match
            request.Body
            |> Option.bind Fuaran.RPC.Utf8.decode
            |> Option.defaultValue ""
            |> Job.readHandle
        with
        | Ok handle -> handle
        | Error refusal -> failwithf "the watch's request names no handle: %A" refusal

    member _.Push(piece: byte[] option) =
        match waiting with
        | Some resume ->
            waiting <- None
            resume piece
        | None -> ready.Enqueue piece

    member _.Response: HttpByteStream = {
        HttpByteStream.StatusCode = 200
        Headers = [ "Content-Type", Stream.MediaType ]
        Next =
            fun () ->
                if ready.Count > 0 then
                    async.Return(ready.Dequeue())
                else
                    Async.FromContinuations(fun (resume, _, _) -> waiting <- Some resume)
        Abandon = fun () -> abandoned <- true
    }

/// The responses a case's transport reads as they arrive: every request it was sent, each held open.
[<Sealed>]
type private Pipes() =
    let held = ResizeArray<Held>()

    member _.All: Held list = List.ofSeq held

    member _.Open(request: HttpByteRequest) : Async<HttpByteStream> = async {
        let one = Held request
        held.Add one
        return one.Response
    }

let private frame (position: int) (f: Frame<Fuaran.Core.JVal>) : byte[] option =
    match Stream.writeFrame position f with
    | Ok bytes -> Some bytes
    | Error reason -> failwith reason

let private lineFrame (position: int) (onHand: int) : byte[] option =
    match Stream.itemValue (lineText "A-1" onHand) with
    | Ok value -> frame position (Frame.Item value)
    | Error reason -> failwith reason

let private exportMethod = Inventory.Methods.export.Method

let private exported: Call<byte[]> = Call.ofBinding Inventory.Methods.export ()

let private jobFrame (position: int) (job: Job<string option>) : byte[] option =
    match Job.toJson exportMethod job with
    | Ok value -> frame position (Frame.Item value)
    | Error reason -> failwith reason

let private jobText (job: Job<string option>) : string =
    match Job.write exportMethod job with
    | Ok text -> text
    | Error reason -> failwith reason

type private Effect = | StartExport

type private Resource =
    | Lines
    | Watching of handle: string

type private Msg =
    | Listen of bool
    | Line of StreamEvent<Types.StockLine>
    | Export
    | Started of Result<Job<byte[]>, CallError>
    | Follow of bool
    | State of StreamEvent<Job<byte[]>>

type private Model = {
    Listening: bool
    Lines: StreamEvent<Types.StockLine> list
    /// The handle of the job the application started: the one thing a restored session needs to watch it again.
    Handle: string option
    Following: bool
    States: StreamEvent<Job<byte[]>> list
}

let private fresh: Model = {
    Listening = false
    Lines = []
    Handle = None
    Following = false
    States = []
}

let private app: Component<Model, Model, Msg, Effect, Resource, Model> =
    Component.plain
        (fun boot -> boot, [])
        (fun msg model ->
            match msg with
            | Listen on -> { model with Listening = on }, []
            | Line event ->
                {
                    model with
                        Lines = model.Lines @ [ event ]
                },
                []
            | Export -> model, [ Do StartExport ]
            | Started(Ok job) ->
                {
                    model with
                        Handle = Some job.Handle
                        Following = true
                },
                []
            | Started(Error _) -> model, []
            | Follow on -> { model with Following = on }, []
            | State event ->
                {
                    model with
                        States = model.States @ [ event ]
                },
                [])
        (fun model ->
            Map.ofList [
                if model.Listening then
                    ResourceKey.named "stream" "lines", Lines
                match model.Handle with
                | Some handle when model.Following -> ResourceKey.named "watch" handle, Watching handle
                | _ -> ()
            ])
        id

type private Running = {
    Runtime: Runtime<Model, Model, Msg, Effect, Resource, Model>
    Pipes: Pipes
    /// Every request that started a job.
    Starts: ResizeArray<HttpRequest>
    /// What the runtime reported to the host.
    Reports: ResizeArray<Report<Msg, Effect, Resource>>
}

/// A runtime over the application, restored from `boot`, whose jobs the server starts under `handle`.
let private run (incarnation: int) (handle: string) (boot: Model) : Running =
    let pipes = Pipes()
    let starts = ResizeArray<HttpRequest>()
    let reports = ResizeArray<Report<Msg, Effect, Resource>>()

    // The one transport: a job's start is sent whole, and a stream's or a watch's response is read as it arrives.
    let transport =
        { new IHttpTransport with
            member _.Send request = async {
                starts.Add request

                return {
                    StatusCode = Job.Accepted
                    Headers = [ "Content-Type", "application/json" ]
                    Body =
                        jobText {
                            Handle = handle
                            State = JobState.Queued
                        }
                }
            }

            member _.Stream(_, _) = async { return failwith "a reply was read as text chunks" }

            member _.SendBytes _ = async { return failwith "a request was sent with a byte body" }

            member _.StreamBytes request = pipes.Open request
        }

    let client = {
        Client.create Base transport with
            Retry = virtualHost ()
    }

    let performer =
        Performer(Performer.optionsOver (sessionAt incarnation) (fun () -> "ann") (fun () -> 0L) client)

    // The generated lines: the kinds, the start of a job, a stream and a job's watch.
    let interpreter: Interpreter<Msg, Effect, Resource> = {
        Interpreter.create
            (InventoryEffects.kinds FirstParty)
            (fun StartExport ->
                InventoryEffects.startJob performer (fun (InventoryStarted.Export r) -> Started r) InventoryJob.Export)
            (fun _ resource ->
                match resource with
                | Lines ->
                    InventoryEffects.stream
                        performer
                        (fun (InventoryStreamEvent.Watch event) -> Line event)
                        (InventoryStream.Watch { Filter = Types.Filter.All })
                | Watching h ->
                    InventoryEffects.watch
                        performer
                        (fun (InventoryJobEvent.Export event) -> State event)
                        (InventoryWatch.Export h)) with
            DrainEnded = performer.DrainEnded
    }

    let decide =
        match Gate.create interpreter.Kinds [] (fun _ -> []) Gate.allowAll with
        | Error reason -> failwith reason
        | Ok gate ->
            match Gate.mount gate interpreter with
            | Ok decide -> decide
            | Error missing -> failwithf "kinds the gate does not cover: %A" missing

    let ticks = ref 0L

    let host: Host<Model, Msg, Effect, Resource, Model> = {
        Host.create
            (fun () ->
                ticks.Value <- ticks.Value + 1L
                ticks.Value)
            7UL
            ignore with
            Decide = decide
            Report = reports.Add
    }

    let runtime = Runtime(app, interpreter, host, boot)
    runtime.Start()

    {
        Runtime = runtime
        Pipes = pipes
        Starts = starts
        Reports = reports
    }

let private send (r: Running) (msg: Msg) : unit =
    r.Runtime.Dispatch(msg, User "clerk") |> ignore

let private running (progress: float) : Job<string option> = {
    Handle = "J-1"
    State = JobState.Running(Some progress)
}

let private succeeded: Job<string option> = {
    Handle = "J-1"
    State = JobState.Succeeded(Some "\"AQID\"")
}

let private resources: Case list = [
    case "stopping a stream aborts its request"
    <| fun expect ->
        let r = run 1 "J-1" fresh
        send r (Listen true)

        let held =
            match r.Pipes.All with
            | [ one ] -> one
            | all -> failwithf "%d requests were sent" all.Length

        equal expect "the stream's route" (Base + "/Inventory/watch") held.Request.Url
        held.Push(lineFrame 0 3)
        equal expect "the item, handed over" [ StreamEvent.Item(line "A-1" 3) ] r.Runtime.Model.Lines
        equal expect "abandoned while listed" false held.Abandoned
        send r (Listen false)
        equal expect "the request, abandoned once the model stops listing the stream" true held.Abandoned
        held.Push(lineFrame 1 4)
        equal expect "nothing handed over after the stop" [ StreamEvent.Item(line "A-1" 3) ] r.Runtime.Model.Lines
        equal expect "no request sent again" 1 r.Pipes.All.Length

    case "stopping a job's watch never cancels the job"
    <| fun expect ->
        let r =
            run 1 "J-1" {
                fresh with
                    Handle = Some "J-1"
                    Following = true
            }

        let first =
            match r.Pipes.All with
            | [ one ] -> one
            | all -> failwithf "%d requests were sent" all.Length

        equal expect "the watch's route" (Base + "/" + Job.WatchRoute) first.Request.Url
        equal expect "the handle watched" "J-1" first.Handle
        first.Push(jobFrame 0 (running 0.25))
        send r (Follow false)
        equal expect "the watch, abandoned" true first.Abandoned
        // The job runs on at the server: no request but the watch was ever sent, and watching again finds it finished.
        equal expect "requests that start or touch a job other than its watch" 0 r.Starts.Count
        send r (Follow true)

        let second =
            match r.Pipes.All with
            | [ _; two ] -> two
            | all -> failwithf "%d requests were sent" all.Length

        equal expect "the handle watched again" "J-1" second.Handle
        second.Push(jobFrame 0 succeeded)
        second.Push(frame 1 Frame.End)
        second.Push None

        equal
            expect
            "what the watches handed over"
            [
                StreamEvent.Item {
                    Handle = "J-1"
                    State = JobState.Running(Some 0.25)
                }
                StreamEvent.Item {
                    Handle = "J-1"
                    State = JobState.Succeeded [| 1uy; 2uy; 3uy |]
                }
                StreamEvent.Ended(Ok())
            ]
            r.Runtime.Model.States

    case "a restored session re-attaches because the handle is in the model"
    <| fun expect ->
        let before = run 1 "J-1" fresh
        send before Export
        equal expect "the job started once" 1 before.Starts.Count
        equal expect "the handle the model keeps" (Some "J-1") before.Runtime.Model.Handle

        equal expect "the handle the first session watches" [ "J-1" ] (before.Pipes.All |> List.map _.Handle)

        // A new session, restored from the model alone: nothing else of the first is kept.
        let after = run 2 "J-2" before.Runtime.Model
        equal expect "no job started again" 0 after.Starts.Count

        let watched =
            match after.Pipes.All with
            | [ one ] -> one
            | all -> failwithf "%d requests were sent" all.Length

        equal expect "the handle the restored session watches" "J-1" watched.Handle
        watched.Push(jobFrame 0 succeeded)
        watched.Push(frame 1 Frame.End)
        watched.Push None

        equal
            expect
            "what the restored watch handed over"
            [
                StreamEvent.Item {
                    Handle = "J-1"
                    State = JobState.Succeeded [| 1uy; 2uy; 3uy |]
                }
                StreamEvent.Ended(Ok())
            ]
            after.Runtime.Model.States
]

let private labels: Case list = [
    case "every event a stream, a job's start and a job's watch hands over is labelled with a kind its kind declares"
    <| fun expect ->
        let r = run 1 "J-1" fresh
        send r (Listen true)
        let stream = List.exactlyOne r.Pipes.All
        stream.Push(lineFrame 0 3)
        stream.Push(frame 1 Frame.End)
        stream.Push None
        send r Export
        let watched = List.last r.Pipes.All
        watched.Push(jobFrame 0 succeeded)
        watched.Push(frame 1 Frame.End)
        watched.Push None

        equal
            expect
            "what the stream handed over"
            [ StreamEvent.Item(line "A-1" 3); StreamEvent.Ended(Ok()) ]
            r.Runtime.Model.Lines

        equal expect "the handle the job's start handed over" (Some "J-1") r.Runtime.Model.Handle
        equal expect "what the watch handed over" 2 r.Runtime.Model.States.Length

        let refused =
            r.Reports
            |> Seq.filter (fun report ->
                match report with
                | EnvelopeNotAccepted _ -> true
                | _ -> false)
            |> Seq.length

        equal expect "what the runtime refused" 0 refused

    case "a job's start is keyed by the placement the runtime hands it"
    <| fun expect ->
        let r = run 1 "J-1" fresh
        send r (Listen true)
        send r Export

        let keys =
            r.Starts
            |> Seq.collect _.Headers
            |> Seq.filter (fun (name, _) -> name = KeyHeader)
            |> Seq.map snd
            |> List.ofSeq

        // The boot is step zero and `Listen` step one: the start is the first effect of step two.
        equal expect "the key the start carried" [ "n0nce.1.2.0" ] keys
]

let cases: Case list = batching @ resources @ labels
