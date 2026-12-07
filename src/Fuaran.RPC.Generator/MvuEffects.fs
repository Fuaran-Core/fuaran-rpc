// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Generator

open Fuaran.Core.Idl
open Fuaran.RPC

/// The effect for `Fuaran.MVU` (projection 3): one source, `Effects.fs`, compiled after `Contract.fs`. Per contract
/// that has a method of shape `call` it holds a call type and a reply type with one case per such method, a query
/// type with one case per method that declares a cache lifetime, and a module with the kinds to register, the
/// projection from a reply to its error, and the two functions an interpreter calls. Everything behind them is
/// `Fuaran.RPC.MVU`'s performer, which the application builds and passes in.
///
/// A method of shape `stream` or `job` gets nothing here, as it gets no call in the binding.
module internal MvuEffects =

    open FSharpBinding

    let private isQuery (m: MethodPlan) : bool =
        match m.Descriptor.Method.ReadPolicy with
        | MethodReadPolicy.Cached _ -> isCall m
        | _ -> false

    let private literal (s: string) : string = "\"" + s + "\""

    /// One contract's types and module; nothing for a contract with no method of shape `call`.
    let private section (contract: IdlContract) (methods: (MethodPlan * string * string) list) : string list =
        let calls = methods |> List.filter (fun (m, _, _) -> isCall m)
        let queries = calls |> List.filter (fun (m, _, _) -> isQuery m)
        let c = contract.Name
        let name (m: MethodPlan) = MethodDescriptor.name m.Descriptor
        let id (m: MethodPlan) = ident m.Descriptor.Method.Id

        let carrying (m: MethodPlan) (arguments: string) =
            if arguments = "unit" then
                $"    | {m.CaseName}"
            else
                $"    | {m.CaseName} of arguments: {arguments}"

        // The call a case of the call type, or of the query type, builds.
        let built (union: string) (m: MethodPlan) (arguments: string) =
            if arguments = "unit" then
                $"        | {union}.{m.CaseName} ->", $"{ident c}.Calls.{id m} ()"
            else
                $"        | {union}.{m.CaseName} arguments ->", $"{ident c}.Calls.{id m} arguments"

        let handed (union: string) (through: string) = [
            for m, arguments, _ in (if union = c + "Call" then calls else queries) do
                let case, call = built union m arguments
                case

                $"            Fuaran.RPC.MVU.Performer.{through} performer ({call}) {c}Reply.{m.CaseName} replyKind toMsg"
        ]

        let callType =
            [
                $"/// A call of the contract `{c}` as an effect value: one case per method of shape `call`. An application"
                "/// holds it in one case of its own effect type; building it sends nothing."
                "[<RequireQualifiedAccess>]"
                $"type {c}Call ="
            ]
            @ [
                for m, arguments, _ in calls do
                    yield! methodDoc "    " m
                    carrying m arguments
            ]

        let replyType =
            [
                $"/// The one reply to a call of the contract `{c}`: the case of the method called, holding its result or the"
                "/// one error the call ended in. An application holds it in one case of its own message type."
                "[<RequireQualifiedAccess>]"
                $"type {c}Reply ="
            ]
            @ [
                for m, _, result in calls do
                    $"    /// The reply to `{name m}`."
                    $"    | {m.CaseName} of Result<{result}, CallError>"
            ]

        let queryType =
            if List.isEmpty queries then
                []
            else
                [
                    ""
                    $"/// A read of the contract `{c}` kept fresh as a resource: one case per method that declares a cache"
                    "/// lifetime. While the model lists it, its reply is delivered from the answer held under the caller's"
                    "/// identity when one may still be reused, then fresh, and fresh again whenever a call that the contract"
                    "/// says makes it stale has run. An application holds it in one case of its own resource type."
                    "[<RequireQualifiedAccess>]"
                    $"type {c}Query ="
                ]
                @ [
                    for m, arguments, _ in queries do
                        yield! methodDoc "    " m
                        carrying m arguments
                ]

        let start =
            if List.isEmpty queries then
                []
            else
                [
                    ""
                    "    /// The interpreter's line for the contract's queries: the resource a query starts, its replies as the"
                    "    /// application's message `toMsg` makes of them."
                    "    let start"
                    "        (performer: Fuaran.RPC.MVU.Performer)"
                    $"        (toMsg: {c}Reply -> 'msg)"
                    $"        (query: {c}Query)"
                    "        : Fuaran.MVU.Started<'msg> ="
                    "        match query with"
                ]
                @ handed (c + "Query") "query"

        if List.isEmpty calls then
            []
        else
            callType
            @ [ "" ]
            @ replyType
            @ queryType
            @ [
                ""
                $"/// The contract `{c}` in a `Fuaran.MVU` interpreter: the kinds to register, and one line for its calls"
                + (if List.isEmpty queries then "." else " and one")
            ]
            @ (if List.isEmpty queries then
                   []
               else
                   [ "/// for its queries." ])
            @ [
                "[<RequireQualifiedAccess>]"
                $"module {c}Effects ="
                ""
                "    /// The kind of a reply: the name of the method it answers. A method's kind lists it, and the performer"
                "    /// delivers a reply of no other kind."
                $"    let replyKind (reply: {c}Reply) : string ="
                "        match reply with"
            ]
            @ [
                for m, _, _ in calls do
                    $"        | {c}Reply.{m.CaseName} _ -> {literal (name m)}"
            ]
            @ [
                ""
                "    /// The error a reply carries, when its call ended in one."
                $"    let error (reply: {c}Reply) : CallError option ="
                "        match reply with"
            ]
            @ [
                for m, _, _ in calls do
                    $"        | {c}Reply.{m.CaseName} outcome -> CallError.ofReply outcome"
            ]
            @ [
                ""
                "    /// The kinds an interpreter registers: one per call, and one per query. `answers` says whose content a"
                "    /// reply is, which is the host's to say."
                "    let kinds (answers: Fuaran.MVU.Trust) : Fuaran.MVU.EffectKind list = ["
            ]
            @ [
                for m, _, _ in calls do
                    $"        Fuaran.RPC.MVU.MethodKind.call answers {ident c}.Methods.{id m}.Method"
                for m, _, _ in queries do
                    $"        Fuaran.RPC.MVU.MethodKind.query answers {ident c}.Methods.{id m}.Method"
            ]
            @ [
                "    ]"
                ""
                "    /// The interpreter's line for the contract's calls: the call as a handled effect, its one reply as the"
                "    /// application's message `toMsg` makes of it. The performer carries the transport."
                "    let perform"
                "        (performer: Fuaran.RPC.MVU.Performer)"
                $"        (toMsg: {c}Reply -> 'msg)"
                $"        (call: {c}Call)"
                "        : Fuaran.MVU.Handled<'msg> ="
                "        match call with"
            ]
            @ handed (c + "Call") "call"
            @ start

    /// `Effects.fs`, or nothing when no contract has a method of shape `call`.
    let files (plan: Plan) : Result<GeneratedFile list, Refusal> =
        let signed =
            (Ok [], plan.Methods)
            ||> List.fold (fun acc m ->
                match acc, signature m with
                | Error e, _
                | _, Error e -> Error e
                | Ok done_, Ok(arguments, result) -> Ok(done_ @ [ m, arguments, result ]))

        signed
        |> Result.map (fun signed ->
            let sections =
                Plan.contracts plan
                |> List.map (fun (c, _) ->
                    section c (signed |> List.filter (fun (m, _, _) -> m.Descriptor.Contract = c.Name)))
                |> List.filter (fun lines -> not (List.isEmpty lines))

            match sections with
            | [] -> []
            | sections -> [
                {
                    Name = "Effects.fs"
                    Text =
                        Text.lines (
                            Text.header
                                "//"
                                plan
                                "Each contract's calls as effects of a Fuaran.MVU application: the call, reply and query types, the kinds, and the lines an interpreter writes."
                            @ [ $"namespace {plan.Namespace}"; ""; "open Fuaran.RPC"; "" ]
                            @ (sections |> List.reduce (fun a b -> a @ [ "" ] @ b))
                        )
                }
              ])
