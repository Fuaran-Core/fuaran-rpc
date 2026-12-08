// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The idempotency key: one per call, made of the session's nonce, the session's incarnation, the step and the
/// call's position in it. No two calls share one, across a reload included. Host-neutral: the Node runner compiles
/// it too.
module Fuaran.RPC.MVU.Tests.KeyTests

open Fuaran.RPC.MVU
// Opened after the MVU namespace on purpose: the label test below holds that its record labels name no type here.
open Fuaran.RPC
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.MVU.Tests.Rig
open Sample.Stock

/// What an application does in a session: three drains, with equal reads, equal writes and a read after a write.
let private session (rig: Rig) : unit =
    emit rig [ get "A-1"; reserve "A-1" 2; reserve "A-1" 2 ]
    rig.Wire.AnswerAll()
    emit rig [ put "B-2"; get "A-1"; InventoryCall.Count ]
    emit rig [ reserve "C-3" 1 ]
    rig.Wire.AnswerAll()

let cases: Case list = [
    case "a record of a method, a body and a key is a batch element, where the runtime's namespace is open too"
    <| fun expect ->
        // No annotation: the labels must infer `BatchElement` even with `Fuaran.RPC` opened last.
        let element = {
            Method = Inventory.Methods.count.Method
            Body = "{}"
            Key = Some(IdempotencyKey.make (sessionAt 1) 1L 0)
        }

        let elements: BatchElement list = [ element ]
        equal expect "the key" (Some "n0nce.1.1.0") elements.Head.Key

    case "a key is the nonce, the incarnation, the step and the position"
    <| fun expect -> equal expect "the key" "n0nce.3.4.2" (IdempotencyKey.make (sessionAt 3) 4L 2)

    case "a session starts at incarnation one, from the nonce source it is handed, read once"
    <| fun expect ->
        let asked = ref 0

        let started =
            Session.start (fun () ->
                asked.Value <- asked.Value + 1
                "Zq-_81")

        equal
            expect
            "the nonce and incarnation"
            (Ok("Zq-_81", 1))
            (started |> Result.map (fun s -> s.Nonce, s.Incarnation))

        equal expect "times the source was read" 1 asked.Value

    case "a nonce that could be read as another key's parts is refused, and so is an incarnation below one"
    <| fun expect ->
        for nonce in [ ""; "a.b"; "a b"; "nønce" ] do
            expect $"the nonce '{nonce}' was admitted" (Result.isError (Session.restore nonce 1))

        expect "incarnation zero was admitted" (Result.isError (Session.restore "n0nce" 0))

    case "keys differ whenever the incarnation, the step or the position differs"
    <| fun expect ->
        let keys = [
            for incarnation in 1..12 do
                for step in 1L .. 12L do
                    for position in 0..12 -> IdempotencyKey.make (sessionAt incarnation) step position
        ]

        equal expect "distinct keys" keys.Length (List.distinct keys).Length

    case "no two calls of a session share a key"
    <| fun expect ->
        let rig = build setup
        session rig
        let keys = keysSent rig
        expect "the session sent no call" (not keys.IsEmpty)
        equal expect "distinct keys" keys.Length (List.distinct keys).Length

    case "a call's key is the session's and the placement the runtime handed its effect"
    <| fun expect ->
        let rig = build setup
        session rig

        equal
            expect
            "the keys sent"
            [
                for placement in rig.Placements ->
                    IdempotencyKey.make setup.Session placement.Sequence placement.Position
            ]
            (keysSent rig)

    case
        "a call a restore sends again carries the key its first attempt carried, and the restored session makes no earlier key"
    <| fun expect ->
        // Two drains answered, then a read that is never answered: it is outstanding when the session is restored.
        let before = build setup
        emit before [ InventoryCall.Count ]
        before.Wire.AnswerAll()
        emit before [ find; put "B-2" ]
        before.Wire.AnswerAll()
        emit before [ get "A-1" ]
        let outstanding = Seq.last before.Placements

        // Restored from the log at the same incarnation: the read sent again under the placement it was first
        // emitted under, and the steps after it numbered past the last the log recorded.
        let after =
            build {
                setup with
                    Resumed =
                        Some(
                            before.Runtime.Model,
                            [ Fuaran.MVU.ResumedStep.Again(outstanding, Stock(get "A-1")) ],
                            before.Runtime.Sequence
                        )
            }

        equal expect "the key the read was sent again with" [ List.last (keysSent before) ] (keysSent after)
        emit after [ InventoryCall.Count; find; put "B-2" ]
        after.Wire.AnswerAll()
        let earlier = set (keysSent before)
        let fresh = keysSent after |> List.skip 1
        equal expect "the calls the restored session sent" 4 (keysSent after).Length
        equal expect "earlier keys the restored session's own calls made" [] (fresh |> List.filter earlier.Contains)

    case "a reload does not reproduce an earlier key"
    <| fun expect ->
        // A reload starts the application again from the top: the same nonce read back from where the host keeps
        // it, the same calls, and steps counted again from one. Only the incarnation the reload advanced differs.
        let before = build setup
        session before

        let after =
            build {
                setup with
                    Session = Session.reload setup.Session
            }

        session after

        let earlier = set (keysSent before)
        let reproduced = keysSent after |> List.filter earlier.Contains
        expect "the session sent no call" (not earlier.IsEmpty)
        equal expect "the calls sent after the reload" (keysSent before).Length (keysSent after).Length
        equal expect "keys the reload reproduced" [] reproduced
]
