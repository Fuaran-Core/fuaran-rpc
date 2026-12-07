// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The batcher's ordering property, on the tested rung: a property checked over generated runs, not a proof.
///
/// THE PROPERTY. Whatever the order and the moment each request completes in:
///   1. every call is settled exactly once: the application receives one reply per call it emitted, no more;
///   2. each with its own element: the reply a call receives is the reply of the method it called, and holds the
///      result of that very call when it holds a result;
///   3. the replies of the calls one drain emitted are delivered in the order the drain emitted them, as one drain:
///      between one render and the next the application receives the replies of one whole drain, or none;
///   4. a batch answered with fewer or more replies than it had elements, or that failed as a whole, settles every
///      one of its calls with the batch's one failure, and 1 and 3 still hold.
///
/// THE PREMISE. The property is checked, and claimed, only where all of this holds:
///   a. One thread. Every entry into the performer (a drain's end, an answer from the sender) runs to its end before
///      the next begins: the host's `Enter` serialises a sender's answers with the runtime's steps. A host on several
///      threads keeps the premise by running `Enter` under the lock that guards its runtime; these runs enter at once
///      on one thread.
///   b. The sender answers each batch once, with its replies in the order of the elements it was handed. Checks 1 to
///      3 run over the sender that sends each element singly through the client, which keeps that order by
///      construction; check 4 runs over a sender written here, which breaks the count on purpose.
///   c. The runtime is `Fuaran.MVU`'s: a message delivered while no drain is open opens one, a message delivered
///      inside a drain joins it, and the interpreter's `DrainEnded` is called each time a drain finds its queue
///      empty. The runs drive a real runtime, so a change to that behaviour fails them.
///   d. No method opts out of batching: a call of one that does is delivered alone, by design (3 is not claimed
///      for it; 1 and 2 are checked for it in a run of its own).
///   e. Completion times are arbitrary, but every request completes: the run ends by answering every request that
///      still waits. A request that never completes leaves its drain's replies undelivered.
///
/// THE RUNS. Each seed below starts a deterministic generator and gives `Rounds` runs. A run emits a few drains of
/// calls drawn from the sample contract (equal reads, equal writes, reads a write makes stale, cached reads), and
/// between and after them answers or loses the waiting requests in an order the generator chooses, so batches
/// overlap and complete out of order. The seeds are listed, so a failure names the seed and run that reproduces it.
/// No run reads a clock: time is the performer's `Clock` parameter, which a run moves by hand.
/// Host-neutral: the Node runner compiles it too.
module Fuaran.RPC.MVU.Tests.OrderingTests

open Fuaran.RPC
open Fuaran.RPC.MVU
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.MVU.Tests.Rig
open Fuaran.Transport
open Sample.Stock

/// The seeds. A seed that ever fails is added here and stays.
let Seeds: int list = [ 1; 2; 3; 5; 8; 13; 21; 34; 55; 89; 144; 233; 377; 610; 987; 1597 ]

/// How many runs each seed gives.
[<Literal>]
let Rounds = 25

let private codes = [ "A-1"; "B-2"; "C-3" ]

/// One call, drawn from the sample contract.
let private anyCall (random: Seeded) : InventoryCall =
    match random.Below 10 with
    | 0
    | 1
    | 2
    | 3 -> get (random.Pick codes)
    | 4 -> InventoryCall.Count
    | 5 -> find
    | 6 -> put (random.Pick codes)
    | 7
    | 8 -> reserve (random.Pick codes) (1 + random.Below 3)
    // A call that ends unsent: its arguments cannot be written.
    | _ -> reserve (random.Pick codes) 5000

/// A drain's calls. One of them is a read of a code only this drain uses, so its drain's replies can be told from
/// every other's when it is answered.
let private anyDrain (random: Seeded) (ordinal: int) : InventoryCall list =
    let calls = [ for _ in 1 .. 1 + random.Below 6 -> anyCall random ]
    let at = random.Below(calls.Length + 1)
    List.take at calls @ [ get $"D-{ordinal}" ] @ List.skip at calls

/// Whether every delivery is one whole drain: each delivery paired with a drain of its own, whose calls its replies
/// answer in order. A reply that holds an error could be the reply of any call of its method, so every pairing is
/// tried.
let rec private pairOff (deliveries: InventoryReply list list) (drains: InventoryCall list list) : bool =
    match deliveries with
    | [] -> drains.IsEmpty
    | delivered :: rest ->
        drains
        |> List.indexed
        |> List.exists (fun (index, calls) ->
            calls.Length = delivered.Length
            && List.forall2 answers calls delivered
            && pairOff rest (List.take index drains @ List.skip (index + 1) drains))

/// What a run checks at its end, over every render: each render's new replies are those of one whole drain, in the
/// order it emitted them, and every drain was answered once.
let private check
    (expect: string -> bool -> unit)
    (label: string)
    (rig: Rig)
    (emitted: InventoryCall list list)
    : unit =
    let mutable seen = 0

    let deliveries = [
        for view in rig.Views do
            let fresh = List.skip seen view.Replies
            seen <- view.Replies.Length

            if not fresh.IsEmpty then
                fresh
    ]

    equal expect $"{label}: the replies in all" (emitted |> List.sumBy _.Length) (replies rig).Length

    expect
        (sprintf
            "%s: the renders delivered %A, which are not the drains %A, each whole, once and in order"
            label
            deliveries
            emitted)
        (pairOff deliveries emitted)

/// Settle some of the waiting requests, in an order the generator chooses; now and then one is lost.
let private settleSome (random: Seeded) (rig: Rig) : unit =
    for _ in 1 .. random.Below 6 do
        if rig.Wire.Waiting > 0 then
            let index = random.Below rig.Wire.Waiting

            if random.Below 5 = 0 then
                rig.Wire.Lose index
            else
                rig.Wire.Answer index

/// Settle every waiting request, and every request that causes, in an order the generator chooses.
let private settleAll (random: Seeded) (rig: Rig) : unit =
    while rig.Wire.Waiting > 0 do
        rig.Wire.Answer(random.Below rig.Wire.Waiting)

let private run (expect: string -> bool -> unit) (label: string) (random: Seeded) : unit =
    let rig = build setup
    let emitted = ResizeArray<InventoryCall list>()

    for ordinal in 1 .. 1 + random.Below 5 do
        let calls = anyDrain random ordinal
        emitted.Add calls
        emit rig calls
        settleSome random rig

        // Time moves by hand, past a cached answer's lifetime now and then.
        rig.Time.Value <- rig.Time.Value + int64 (random.Below 40000)

    settleAll random rig
    check expect label rig (List.ofSeq emitted)
    equal expect $"{label}: the reports" [] (List.ofSeq rig.Reports)

/// A sender that holds every batch until the run settles it, and then answers it right, short, long, or with one
/// failure, as the run chooses.
[<Sealed>]
type private Held() =
    let waiting =
        ResizeArray<BatchElement list * (Result<ElementReply list, CallError> -> unit)>()

    member _.Waiting: int = waiting.Count

    member _.Sender: BatchSender = {
        Send = fun elements -> Async.FromContinuations(fun (resume, _, _) -> waiting.Add((elements, resume)))
    }

    /// Settle the batch waiting at `index` with what `answer` makes of its elements.
    member _.Settle(index: int, answer: BatchElement list -> Result<ElementReply list, CallError>) : unit =
        let elements, resume = waiting.[index]
        waiting.RemoveAt index
        resume (answer elements)

/// The reply of one element, as the warehouse of the rig would answer it.
let private elementReply (shelf: Shelf) (element: BatchElement) : ElementReply =
    let status, body =
        shelf.Answer {
            Method = "POST"
            Url = Base + "/" + MethodDescriptor.route element.Method
            Headers = []
            Body = Some element.Body
        }

    match status with
    | 200 -> Ok(Some body)
    | 204 -> Ok None
    | _ -> Error(CallError.Transport("the warehouse answered with no reply", Some status))

let private failure = CallError.Rejected(Category.System, "the host is restarting")

let private miscounted (expect: string -> bool -> unit) (label: string) (random: Seeded) : unit =
    let held = Held()

    let rig =
        build {
            setup with
                Options = fun options -> { options with Sender = held.Sender }
        }

    let emitted = ResizeArray<InventoryCall list>()
    // The drains whose batch was answered wrongly: every one of their sent calls ends in an error.
    let mutable broken = 0
    let mutable miscounts = 0

    let settle () =
        let index = random.Below held.Waiting

        held.Settle(
            index,
            fun elements ->
                let right = elements |> List.map (elementReply rig.Shelf)

                match random.Below 4 with
                | 0 ->
                    broken <- broken + 1
                    miscounts <- miscounts + 1
                    Ok(List.take (random.Below right.Length) right)
                | 1 ->
                    broken <- broken + 1
                    miscounts <- miscounts + 1
                    Ok(right @ List.replicate (1 + random.Below 3) (Ok None))
                | 2 ->
                    broken <- broken + 1
                    Error failure
                | _ -> Ok right
        )

    for ordinal in 1 .. 1 + random.Below 5 do
        let calls = anyDrain random ordinal
        emitted.Add calls
        emit rig calls

        if held.Waiting > 0 && random.Below 2 = 0 then
            settle ()

    while held.Waiting > 0 do
        settle ()

    check expect label rig (List.ofSeq emitted)

    // A drain whose batch was broken delivered no result: its marker read, which nothing else could answer, ended
    // in an error.
    let markersFailed =
        replies rig
        |> List.filter (fun reply ->
            match reply with
            | InventoryReply.Get(Error(CallError.Transport _))
            | InventoryReply.Get(Error(CallError.Rejected _)) -> true
            | _ -> false)
        |> List.length

    expect
        $"{label}: {broken} batches were broken, and only {markersFailed} reads ended in their failure"
        (markersFailed >= broken)

    let reported =
        rig.Reports
        |> Seq.filter (fun report ->
            match report with
            | BatchMiscounted _ -> true
            | _ -> false)
        |> Seq.length

    equal expect $"{label}: the miscounts reported" miscounts reported

let private optedOut (expect: string -> bool -> unit) (label: string) (random: Seeded) : unit =
    let rig =
        build {
            setup with
                Options =
                    fun options -> {
                        options with
                            Unbatched = set [ "Inventory.count"; "Inventory.reserve" ]
                    }
        }

    let emitted = ResizeArray<InventoryCall>()

    for ordinal in 1 .. 1 + random.Below 5 do
        let calls = anyDrain random ordinal
        emitted.AddRange calls
        emit rig calls
        settleSome random rig

    settleAll random rig

    // Every call was answered once by a reply of its own: the replies, in any order, pair off with the calls. A
    // reply that holds a result names its call, so those are paired first; one that holds an error is then the
    // reply of any call of its method still waiting.
    let mutable unanswered = List.ofSeq emitted

    let results, errors =
        replies rig
        |> List.partition (fun reply -> (InventoryEffects.error reply).IsNone)

    for reply in results @ errors do
        match unanswered |> List.tryFindIndex (fun call -> answers call reply) with
        | Some index -> unanswered <- List.take index unanswered @ List.skip (index + 1) unanswered
        | None -> expect (sprintf "%s: the reply %A answers no call still waiting" label reply) false

    equal expect $"{label}: the calls never answered" [] unanswered

let private over (name: string) (body: (string -> bool -> unit) -> string -> Seeded -> unit) : Case list = [
    for seed in Seeds ->
        case $"{name} (seed {seed}, {Rounds} runs)"
        <| fun expect ->
            let random = Seeded seed

            for round in 1..Rounds do
                body expect $"seed {seed}, run {round}" random
]

let cases: Case list =
    over "every call is settled once with its own element, a drain's replies in emission order as one drain" run
    @ over "a batch answered short, long or with one failure settles every call, in order, as one drain" miscounted
    @ over "with methods that opt out, every call is still settled once with its own element" optedOut
