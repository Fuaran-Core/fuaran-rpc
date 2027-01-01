// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Generator

open Fuaran.Core.Idl
open Fuaran.RPC

/// The effect for `Fuaran.MVU` (projection 3): one source, `Effects.fs`, compiled after `Contract.fs`. Per contract
/// that has a method of shape `call` it holds a call type and a reply type with one case per such method, and a query
/// type with one case per method that declares a cache lifetime; per contract that has a stream, a stream type and
/// the type of what a stream hands over; per contract that has a job, a job type, the type of a job's start, a watch
/// type keyed by a job's handle and the type of what a watch hands over; and a module with the kinds to register,
/// the projection from a reply to its error, and the functions an interpreter calls. Everything behind them is
/// `Fuaran.RPC.MVU`'s performer, which the application builds and passes in.
module internal MvuEffects =

    open FSharpBinding

    let private isQuery (m: MethodPlan) : bool =
        match m.Descriptor.Method.ReadPolicy with
        | MethodReadPolicy.Cached _ -> isCall m
        | _ -> false

    let private literal (s: string) : string = "\"" + s + "\""

    /// One contract's types and module; nothing for a contract with no method.
    let private section (contract: IdlContract) (methods: (MethodPlan * string * string) list) : string list =
        let calls = methods |> List.filter (fun (m, _, _) -> isCall m)

        let shaped (shape: MethodShape) =
            methods |> List.filter (fun (m, _, _) -> m.Descriptor.Method.Shape = shape)

        let streams = shaped MethodShape.Stream
        let jobs = shaped MethodShape.Job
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

        let handedCalls = [
            for m, arguments, _ in calls do
                let case, call = built (c + "Call") m arguments
                case

                $"            global.Fuaran.RPC.MVU.Performer.call performer ({call}) {c}Reply.{m.CaseName} replyKind toMsg"
        ]

        let handedQueries = [
            for m, arguments, _ in queries do
                let pattern =
                    if arguments = "unit" then
                        $"            | {c}Query.{m.CaseName} ->"
                    else
                        $"            | {c}Query.{m.CaseName} arguments ->"

                let call =
                    if arguments = "unit" then
                        $"{ident c}.Calls.{id m} ()"
                    else
                        $"{ident c}.Calls.{id m} arguments"

                pattern
                "                if refresh then"

                $"                    global.Fuaran.RPC.MVU.Performer.refreshQuery performer ({call}) {c}Reply.{m.CaseName} replyKind toMsg"

                "                else"

                $"                    global.Fuaran.RPC.MVU.Performer.query performer ({call}) {c}Reply.{m.CaseName} replyKind toMsg"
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
                    "/// lifetime, plus `Refresh` to opt in to asking the server again. While the model lists a query, its"
                    "/// reply is delivered from the answer held under the caller's identity with no request while that answer"
                    "/// is within its declared lifetime; with no held answer, or one past its lifetime, it fetches; and it"
                    "/// fetches again whenever a call that the contract says makes it stale has run. Wrap a query in `Refresh`"
                    "/// to deliver a fresh held answer and still ask the server again. An application holds it in one case of"
                    "/// its own resource type."
                    "[<RequireQualifiedAccess>]"
                    $"type {c}Query ="
                ]
                @ [
                    for m, arguments, _ in queries do
                        yield! methodDoc "    " m
                        carrying m arguments
                ]
                @ [
                    "    /// Ask the server again on start: deliver the held answer if one is within its declared lifetime,"
                    "    /// then fetch fresh."
                    $"    | Refresh of query: {c}Query"
                ]

        let line (doc: string list) (fn: string) (toMsg: string) (input: string) (output: string) (cases: string list) =
            [ "" ]
            @ doc
            @ [
                $"    let {fn}"
                "        (performer: global.Fuaran.RPC.MVU.Performer)"
                $"        (toMsg: {toMsg} -> 'msg)"
                $"        ({input})"
                $"        : global.Fuaran.MVU.{output}<'msg> ="
            ]
            @ cases

        let start =
            if List.isEmpty queries then
                []
            else
                line
                    [
                        "    /// The interpreter's line for the contract's queries: the resource a query starts, its replies as the"
                        "    /// application's message `toMsg` makes of them."
                    ]
                    "start"
                    (c + "Reply")
                    $"query: {c}Query"
                    "Started"
                    ([
                        $"        let rec run (refresh: bool) (current: {c}Query) ="
                        "            match current with"
                        $"            | {c}Query.Refresh inner -> run true inner"
                     ]
                     @ handedQueries
                     @ [ ""; "        run false query" ])

        let union (doc: string list) (typeName: string) (cases: string list) =
            [ "" ] @ doc @ [ "[<RequireQualifiedAccess>]"; $"type {typeName} =" ] @ cases

        let profileTypes =
            (if List.isEmpty streams then
                 []
             else
                 union
                     [
                         $"/// A stream of the contract `{c}` as a resource: one case per method of shape `stream`. While the model"
                         "/// lists it, each result is handed over as it arrives, then the outcome the stream ended in; when the"
                         "/// model stops listing it, its request is abandoned."
                     ]
                     (c + "Stream")
                     [
                         for m, arguments, _ in streams do
                             yield! methodDoc "    " m
                             carrying m arguments
                     ]
                 @ union
                     [
                         $"/// What a stream of the contract `{c}` hands over: the case of the method streamed."
                     ]
                     (c + "StreamEvent")
                     [
                         for m, _, result in streams do
                             $"    /// What `{name m}` hands over."
                             $"    | {m.CaseName} of global.Fuaran.RPC.MVU.StreamEvent<{result}>"
                     ])
            @ (if List.isEmpty jobs then
                   []
               else
                   union
                       [
                           $"/// The start of a job of the contract `{c}` as an effect value: one case per method of shape `job`."
                       ]
                       (c + "Job")
                       [
                           for m, arguments, _ in jobs do
                               yield! methodDoc "    " m
                               carrying m arguments
                       ]
                   @ union
                       [
                           $"/// The answer to the start of a job of the contract `{c}`: the job as the server started it, its"
                           "/// handle among it. Keep the handle in the model: a watch is keyed by it."
                       ]
                       (c + "Started")
                       [
                           for m, _, result in jobs do
                               $"    /// The start of `{name m}`."
                               $"    | {m.CaseName} of Result<Job<{result}>, CallError>"
                       ]
                   @ union
                       [
                           $"/// A watch of a job of the contract `{c}` as a resource, keyed by the job's handle. Stopping it never"
                           "/// cancels the job."
                       ]
                       (c + "Watch")
                       [
                           for m, _, _ in jobs do
                               $"    /// A watch of a job of `{name m}`."
                               $"    | {m.CaseName} of handle: string"
                       ]
                   @ union
                       [
                           $"/// What a watch of a job of the contract `{c}` hands over: the job as it stands, as it changes."
                       ]
                       (c + "JobEvent")
                       [
                           for m, _, result in jobs do
                               $"    /// What a watch of `{name m}` hands over."
                               $"    | {m.CaseName} of global.Fuaran.RPC.MVU.StreamEvent<Job<{result}>>"
                       ])

        let profileLines =
            (if List.isEmpty streams then
                 []
             else
                 line
                     [
                         "    /// The interpreter's line for the contract's streams: the resource a stream starts."
                     ]
                     "stream"
                     (c + "StreamEvent")
                     $"stream: {c}Stream"
                     "Started"
                     [
                         "        match stream with"
                         for m, arguments, _ in streams do
                             let case, call = built (c + "Stream") m arguments
                             case

                             $"            global.Fuaran.RPC.MVU.Performer.stream performer ({call}) ({c}StreamEvent.{m.CaseName} >> toMsg)"
                     ])
            @ (if List.isEmpty jobs then
                   []
               else
                   line
                       [
                           "    /// The interpreter's line for the start of the contract's jobs: the start as a handled effect."
                       ]
                       "startJob"
                       (c + "Started")
                       $"job: {c}Job"
                       "Handled"
                       [
                           "        match job with"
                           for m, arguments, _ in jobs do
                               let case, call = built (c + "Job") m arguments
                               case

                               $"            global.Fuaran.RPC.MVU.Performer.startJob performer ({call}) ({c}Started.{m.CaseName} >> toMsg)"
                       ]
                   @ line
                       [
                           "    /// The interpreter's line for the watches of the contract's jobs: the resource a watch starts."
                       ]
                       "watch"
                       (c + "JobEvent")
                       $"watch: {c}Watch"
                       "Started"
                       [
                           "        match watch with"
                           for m, _, _ in jobs do
                               let method = $"{ident c}.Methods.{id m}"
                               $"        | {c}Watch.{m.CaseName} handle ->"

                               $"            global.Fuaran.RPC.MVU.Performer.watch performer {method}.Method (fun body -> MethodBinding.readResult {method} body |> global.Microsoft.FSharp.Core.Result.mapError (fun refusal -> CallError.Decode(DecodeSubject.Reply, [ refusal ]))) handle ({c}JobEvent.{m.CaseName} >> toMsg)"
                       ])

        let callTypes =
            if List.isEmpty calls then
                []
            else
                callType @ [ "" ] @ replyType @ queryType

        let callLines =
            if List.isEmpty calls then
                []
            else
                [
                    "    /// The kind of a reply: the name of the method it answers, the label the performer hands it over with."
                    "    /// A method's kind declares it, and the runtime accepts a reply of no other kind."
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
                @ [ "" ]

        let performLine =
            if List.isEmpty calls then
                []
            else
                line
                    [
                        "    /// The interpreter's line for the contract's calls: the call as a handled effect, its one reply as the"
                        "    /// application's message `toMsg` makes of it. The performer carries the transport."
                    ]
                    "perform"
                    (c + "Reply")
                    $"call: {c}Call"
                    "Handled"
                    ("        match call with" :: handedCalls)

        if List.isEmpty methods then
            []
        else
            (match callTypes with
             | [] -> List.tail profileTypes
             | _ -> callTypes @ profileTypes)
            @ [
                ""
                $"/// The contract `{c}` in a `Fuaran.MVU` interpreter: the kinds to register, and the lines an interpreter"
                "/// writes."
                "[<RequireQualifiedAccess>]"
                $"module {c}Effects ="
                ""
            ]
            @ callLines
            @ [
                "    /// The kinds an interpreter registers: one per call, one per query, one per stream, and two per job, its"
                "    /// start and its watch. `answers` is the application's word for this service, which a method's `author` can"
                "    /// lower to a party's untrusted content and never raises."
                "    let kinds (answers: global.Fuaran.MVU.Trust) : global.Fuaran.MVU.EffectKind list = ["
            ]
            @ [
                for m, _, _ in calls do
                    $"        global.Fuaran.RPC.MVU.MethodKind.call answers {ident c}.Methods.{id m}.Method"
                for m, _, _ in queries do
                    $"        global.Fuaran.RPC.MVU.MethodKind.query answers {ident c}.Methods.{id m}.Method"
                for m, _, _ in streams do
                    $"        global.Fuaran.RPC.MVU.MethodKind.stream answers {ident c}.Methods.{id m}.Method"
                for m, _, _ in jobs do
                    $"        global.Fuaran.RPC.MVU.MethodKind.job answers {ident c}.Methods.{id m}.Method"
                    $"        global.Fuaran.RPC.MVU.MethodKind.watch answers {ident c}.Methods.{id m}.Method"
            ]
            @ [ "    ]" ]
            @ performLine
            @ start
            @ profileLines

    /// `Effects.fs`, or nothing when no contract has a method.
    let files (plan: Plan) : Result<GeneratedFile list, Refusal> =
        let refreshClash =
            plan.Methods
            |> List.tryFind (fun m -> isQuery m && m.CaseName = "Refresh")
            |> Option.map (fun m -> Refusal.NameTaken("Refresh", $"the query type '{m.Descriptor.Contract}Query'"))

        match refreshClash with
        | Some refusal -> Error refusal
        | None ->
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
                                    "Each contract's methods as effects of a Fuaran.MVU application: the call, reply, query, stream and job types, the kinds, and the lines an interpreter writes."
                                @ [ $"namespace {plan.Namespace}"; ""; "open global.Fuaran.RPC"; "" ]
                                @ (sections |> List.reduce (fun a b -> a @ [ "" ] @ b))
                            )
                    }
                  ])
