// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The generated effects of the sample contract in a `Fuaran.MVU` application, case by case: a call as an effect
/// value and its typed reply; the kinds and the reply kind a method's kind lists; a drain's calls sent together and
/// answered as one drain; which calls share an element; the cache, held per identity; a query kept fresh; and the
/// calls sent again. Host-neutral: the Node runner compiles it too.
module Fuaran.RPC.MVU.Tests.PerformerTests

open Fuaran.MVU
open Fuaran.RPC
open Fuaran.RPC.MVU
open Fuaran.RPC.Tests.Check
open Fuaran.RPC.MVU.Tests.Rig
open Sample.Stock

let private got (sku: string) (onHand: int) : InventoryReply = InventoryReply.Get(Ok(line sku onHand))

let private counted: InventoryReply = InventoryReply.Count(Ok 7)

let private query (sku: string) : InventoryQuery =
    InventoryQuery.Get({ Sku = sku }: Types.InventoryGetArguments)

/// A rig whose sender answers every batch with what `answer` makes of it, and sends nothing.
let private answeredBy (answer: BatchElement list -> Result<ElementReply list, CallError>) : Rig =
    build {
        setup with
            Options =
                fun options -> {
                    options with
                        Sender = {
                            Send = fun elements -> async { return answer elements }
                        }
                }
    }

let private effects: Case list = [
    case "a component makes a generated call as an effect value and receives its typed reply"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1" ]
        equal expect "replies before the call is answered" [] (replies rig)
        equal expect "the request" [ "Inventory/get" ] (routes rig)
        rig.Wire.AnswerAll()
        equal expect "the reply" [ got "A-1" 3 ] (replies rig)
        equal expect "its error" [ None ] (replies rig |> List.map InventoryEffects.error)

    case "a call that ends in an error is delivered as that error, and `error` reads it from any reply"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "missing"; reserve "A-1" 500 ]
        rig.Wire.AnswerAll()

        equal
            expect
            "the errors"
            [
                Some(CallError.Rejected(Category.NotFound, "no such stock line"))
                Some(CallError.Declined "only 100 on hand")
            ]
            (replies rig |> List.map InventoryEffects.error)

    case "a call is decided as an invocation of its kind: the arguments document and where it goes"
    <| fun expect ->
        let rig = build setup
        let handled = InventoryEffects.perform rig.Performer Got (get "A-1")

        equal
            expect
            "the invocation"
            {
                Kind = "fuaran.rpc/Inventory.get"
                Args = Some "{\"sku\":\"A-1\"}"
                Destination = Remote "https://stock.test"
            }
            handled.Invocation

        let started = InventoryEffects.start rig.Performer Got (query "A-1")
        equal expect "the query's kind" "fuaran.rpc/Inventory.get/query" started.Invocation.Kind

    case "the origin of a base address is its scheme and authority"
    <| fun expect ->
        equal expect "a path" "https://stock.test" (Performer.originOf "https://stock.test/rpc")
        equal expect "a port and a query" "https://stock.test:8443" (Performer.originOf "HTTPS://Stock.Test:8443?x=1")
        equal expect "no path" "http://localhost" (Performer.originOf "http://localhost")
        equal expect "no scheme" "stock" (Performer.originOf "stock")

    case "the kinds: one per call, query and stream, two per job, each listing the one reply kind it may produce"
    <| fun expect ->
        let kinds = InventoryEffects.kinds (Untrusted "stock.test")

        equal
            expect
            "the ids"
            [
                "fuaran.rpc/Inventory.count"
                "fuaran.rpc/Inventory.find"
                "fuaran.rpc/Inventory.get"
                "fuaran.rpc/Inventory.put"
                "fuaran.rpc/Inventory.reserve"
                "fuaran.rpc/Inventory.get/query"
                "fuaran.rpc/Inventory.watch"
                "fuaran.rpc/Inventory.export"
                "fuaran.rpc/Inventory.export/watch"
            ]
            (kinds |> List.map _.Id)

        equal
            expect
            "the reply kinds"
            [
                [ "Inventory.count" ]
                [ "Inventory.find" ]
                [ "Inventory.get" ]
                [ "Inventory.put" ]
                [ "Inventory.reserve" ]
                [ "Inventory.get" ]
                [ "Inventory.watch" ]
                [ "Inventory.export" ]
                [ "Inventory.export" ]
            ]
            (kinds |> List.map _.Replies)

        equal
            expect
            "the shapes"
            [ Call; Call; Call; Call; Call; Stream; Stream; Call; Stream ]
            (kinds |> List.map _.Shape)

        for kind in kinds do
            equal expect $"whose content {kind.Id} answers with" (Untrusted "stock.test") kind.Answers
            expect $"{kind.Id} does not say it reads the network" (kind.Determinism.Contains Network)

        let put = kinds |> List.find (fun kind -> kind.Id = "fuaran.rpc/Inventory.put")
        equal expect "the classes of put: the authority it declares" (set [ "stock.read"; "stock.write" ]) put.Classes
        equal expect "what put's answer depends on" (set [ Clock; Network ]) put.Determinism

        // The reply kind of every reply value is one its method's kind lists.
        let named = [
            counted, "Inventory.count"
            InventoryReply.Find(Ok []), "Inventory.find"
            got "A-1" 3, "Inventory.get"
            InventoryReply.Put(Ok()), "Inventory.put"
            InventoryReply.Reserve(Ok(reservation "A-1" 1)), "Inventory.reserve"
        ]

        for reply, name in named do
            equal expect "the kind of a reply" name (InventoryEffects.replyKind reply)

    case "a reply of a kind its method's kind does not declare is refused by the runtime, and reported to the host"
    <| fun expect ->
        // The generated line cannot mislabel a reply, so this interpreter is written by hand: it answers `get` with
        // a reply of the kind `Inventory.count`, which the kind of `get` does not declare. The performer hands it over
        // labelled as it is; the runtime refuses it at acceptance and tells the host, and the application receives
        // nothing for the call, as it received nothing when the performer refused it.
        let rig =
            build {
                setup with
                    Perform =
                        fun performer call ->
                            match call with
                            | InventoryCall.Get arguments ->
                                Performer.call
                                    performer
                                    (Inventory.Calls.get arguments)
                                    (fun _ -> InventoryReply.Count(Ok 0))
                                    InventoryEffects.replyKind
                                    Got
                            | other -> InventoryEffects.perform performer Got other
            }

        emit rig [ get "A-1"; InventoryCall.Count ]
        rig.Wire.AnswerAll()
        equal expect "the replies delivered" [ counted ] (replies rig)

        equal
            expect
            "what the runtime refused, as it told the host"
            [ ReplyUndeclared("fuaran.rpc/Inventory.get", "Inventory.count") ]
            (refusedAtAcceptance rig)

        equal expect "the performer's reports" [] (List.ofSeq rig.Reports)

    case "every reply a call or a query hands over is labelled with a kind its kind declares"
    <| fun expect ->
        let rig = build setup
        watch rig [ query "A-1" ]
        emit rig [ InventoryCall.Count; find; get "A-1"; put "A-1"; reserve "A-1" 1 ]
        rig.Wire.AnswerAll()
        // The query's fetch, its fetch again after the write, and one reply per call.
        equal expect "the replies delivered" 7 (replies rig).Length
        equal expect "what the runtime refused" [] (refusedAtAcceptance rig)
]

let private batches: Case list = [
    case "the calls of one drain go to the sender together, in emission order, when the drain ends"
    <| fun expect ->
        let rig =
            build {
                setup with
                    Boot = [ InventoryCall.Count; get "A-1" ]
            }

        equal expect "the boot drain's send" [ [ "Inventory.count"; "Inventory.get" ] ] (batched rig)
        emit rig [ reserve "A-1" 2; find; put "B-2" ]

        equal
            expect
            "the sends"
            [
                [ "Inventory.count"; "Inventory.get" ]
                [ "Inventory.reserve"; "Inventory.find"; "Inventory.put" ]
            ]
            (batched rig)

        equal
            expect
            "the keys: the sequence of the step that emitted the call, the boot's zero, then the position in it"
            [ "n0nce.1.0.0"; "n0nce.1.0.1"; "n0nce.1.1.0"; "n0nce.1.1.1"; "n0nce.1.1.2" ]
            (rig.Batches |> Seq.collect (List.choose _.Key) |> List.ofSeq)

        equal
            expect
            "the keys the requests carried"
            (rig.Batches |> Seq.collect (List.choose _.Key) |> List.ofSeq)
            (keysSent rig)

    case "equal reads share one element, and each still receives its reply"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1"; InventoryCall.Count; get "A-1"; get "B-2"; InventoryCall.Count ]
        equal expect "the send" [ [ "Inventory.get"; "Inventory.count"; "Inventory.get" ] ] (batched rig)
        rig.Wire.AnswerAll()
        equal expect "the replies" [ got "A-1" 3; counted; got "A-1" 3; got "B-2" 3; counted ] (replies rig)

    case "a write is never merged with an equal write"
    <| fun expect ->
        let rig = build setup
        emit rig [ reserve "A-1" 2; reserve "A-1" 2; put "B-2"; put "B-2" ]

        equal
            expect
            "the send"
            [
                [ "Inventory.reserve"; "Inventory.reserve"; "Inventory.put"; "Inventory.put" ]
            ]
            (batched rig)

        equal expect "the requests" 4 rig.Wire.Sent.Length
        equal expect "distinct keys" 4 (List.distinct (keysSent rig)).Length
        rig.Wire.AnswerAll()

        equal
            expect
            "the replies"
            [
                InventoryReply.Reserve(Ok(reservation "A-1" 2))
                InventoryReply.Reserve(Ok(reservation "A-1" 2))
                InventoryReply.Put(Ok())
                InventoryReply.Put(Ok())
            ]
            (replies rig)

    case "a read after a write is not merged with an equal read before it"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1"; put "A-1"; get "A-1"; get "A-1" ]
        equal expect "the send" [ [ "Inventory.get"; "Inventory.put"; "Inventory.get" ] ] (batched rig)

    case "replies are delivered in emission order as one drain, whatever order they complete in"
    <| fun expect ->
        let rig = build setup
        emit rig [ InventoryCall.Count; get "A-1"; get "B-2" ]
        let renders = rig.Views.Count
        rig.Wire.Answer 2
        rig.Wire.Answer 0
        equal expect "the replies while one call waits" [] (replies rig)
        equal expect "the renders while one call waits" renders rig.Views.Count
        rig.Wire.Answer 0
        equal expect "the replies" [ counted; got "A-1" 3; got "B-2" 3 ] (replies rig)
        equal expect "the renders the replies took" (renders + 1) rig.Views.Count
        equal expect "times an answer entered the host" 1 rig.Entered.Value

    case "a method that opts out is sent alone and delivered as soon as it is answered"
    <| fun expect ->
        let rig =
            build {
                setup with
                    Options =
                        fun options -> {
                            options with
                                Unbatched = set [ "Inventory.count" ]
                        }
            }

        emit rig [ get "A-1"; InventoryCall.Count; get "B-2" ]
        equal expect "the sends" [ [ "Inventory.get"; "Inventory.get" ]; [ "Inventory.count" ] ] (batched rig)

        equal
            expect
            "the keys: each call's position in the step that emitted it"
            [ "n0nce.1.1.0"; "n0nce.1.1.2"; "n0nce.1.1.1" ]
            (keysSent rig)

        rig.Wire.Answer 2
        equal expect "the replies when only the call that opted out is answered" [ counted ] (replies rig)
        rig.Wire.AnswerAll()
        equal expect "the replies" [ counted; got "A-1" 3; got "B-2" 3 ] (replies rig)

    case "a method its contract declares alone is sent alone, with no option naming it"
    <| fun expect ->
        // The fixture contract declares no method alone, so `count` is read here as a contract that declares it would
        // read: the descriptor is the one `ContractDocument.read` gives such a method.
        let rig =
            build {
                setup with
                    Perform =
                        fun performer call ->
                            match call with
                            | InventoryCall.Count ->
                                let count = Inventory.Calls.count ()

                                Performer.call
                                    performer
                                    {
                                        count with
                                            Method = { count.Method with Alone = true }
                                    }
                                    InventoryReply.Count
                                    InventoryEffects.replyKind
                                    Got
                            | other -> InventoryEffects.perform performer Got other
            }

        emit rig [ get "A-1"; InventoryCall.Count; get "B-2" ]
        equal expect "the sends" [ [ "Inventory.get"; "Inventory.get" ]; [ "Inventory.count" ] ] (batched rig)
        rig.Wire.Answer 2
        equal expect "the replies when only the call sent alone is answered" [ counted ] (replies rig)
        rig.Wire.AnswerAll()
        equal expect "the replies" [ counted; got "A-1" 3; got "B-2" 3 ] (replies rig)

    case "whose content an answer is: the application's word, which a contract's author can lower and never raises"
    <| fun expect ->
        let count = (Inventory.Calls.count ()).Method
        let fromModel = FromModel("model-a", "1.0", "agent-1")

        // Premise test (t1), now holding the rule: an untrusted word passed for a method declared `host` stays at the
        // application's word and is never raised to first-party.
        equal
            expect
            "host with an untrusted word keeps the application's word"
            (Untrusted "feed")
            (MethodKind.answersOf (Untrusted "feed") { count with Author = Author.Host })

        let builders = [
            "call", MethodKind.call
            "query", MethodKind.query
            "stream", MethodKind.stream
            "job", MethodKind.job
            "watch", MethodKind.watch
        ]

        let matrix = [
            "unstated", Author.Unstated, FirstParty, FirstParty
            "unstated", Author.Unstated, Untrusted "feed", Untrusted "feed"
            "unstated", Author.Unstated, fromModel, fromModel
            "host", Author.Host, FirstParty, FirstParty
            "host", Author.Host, Untrusted "feed", Untrusted "feed"
            "host", Author.Host, fromModel, fromModel
            "party", Author.Party "supplier", FirstParty, Untrusted "supplier"
            "party", Author.Party "supplier", Untrusted "feed", Untrusted "supplier"
            "party", Author.Party "supplier", fromModel, Untrusted "supplier"
        ]

        for label, author, word, expected in matrix do
            let method = { count with Author = author }
            equal expect $"answersOf ({label}, {word})" expected (MethodKind.answersOf word method)

            for shape, build in builders do
                equal expect $"{shape} kind ({label}, {word})" expected (build word method).Answers

        // Passing first-party for a method declared `host` gives the exact kinds an unstated author gives.
        for shape, build in builders do
            equal
                expect
                $"first-party {shape} kind: host equals unstated"
                (build FirstParty { count with Author = Author.Unstated })
                (build FirstParty { count with Author = Author.Host })

    case "a call whose arguments cannot be written ends unsent, in its place among the replies"
    <| fun expect ->
        let rig = build setup
        emit rig [ reserve "A-1" 5000; InventoryCall.Count ]
        equal expect "the send" [ [ "Inventory.count" ] ] (batched rig)
        rig.Wire.AnswerAll()

        match replies rig with
        | [ InventoryReply.Reserve(Error(CallError.Decode(DecodeSubject.Arguments, _))); InventoryReply.Count(Ok 7) ] ->
            ()
        | other -> expect (sprintf "the replies were %A" other) false

    case "a drain whose calls all end unsent is answered at once, with nothing sent"
    <| fun expect ->
        let rig = build setup
        emit rig [ reserve "A-1" 5000; reserve "B-2" 5000 ]
        equal expect "the sends" [] (batched rig)
        equal expect "the replies" 2 (replies rig).Length

    for answered, replied in [ "short", 1; "long", 3 ] do
        case $"a batch answered {answered} ends every call in the one failure, and is reported"
        <| fun expect ->
            let rig = answeredBy (fun _ -> Ok(List.replicate replied (Ok(Some "7"))))
            emit rig [ InventoryCall.Count; get "A-1" ]

            let failure =
                CallError.Transport($"a batch of 2 calls was answered with {replied} replies", None)

            equal
                expect
                "the replies"
                [ InventoryReply.Count(Error failure); InventoryReply.Get(Error failure) ]
                (replies rig)

            equal expect "the reports" [ BatchMiscounted(2, replied) ] (List.ofSeq rig.Reports)

    case "a batch that fails as a whole ends every call in its failure"
    <| fun expect ->
        let failure = CallError.Rejected(Category.System, "the host is restarting")
        let rig = answeredBy (fun _ -> Error failure)
        emit rig [ InventoryCall.Count; put "A-1" ]

        equal
            expect
            "the replies"
            [ InventoryReply.Count(Error failure); InventoryReply.Put(Error failure) ]
            (replies rig)

        equal expect "the reports" [] (List.ofSeq rig.Reports)
]

let private cache: Case list = [
    case "a cached read under one principal is never delivered under another"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1" ]
        rig.Wire.AnswerAll()
        rig.Shelf.OnHand <- 9

        // Another identity reads the same line: the answer held for the first is not its answer.
        rig.Who.Value <- "bob"
        emit rig [ get "A-1" ]
        equal expect "the requests after the second identity's read" 2 rig.Wire.Sent.Length
        equal expect "the replies before that read is answered" [ got "A-1" 3 ] (replies rig)
        rig.Wire.AnswerAll()

        // A third starts a query on it: no held answer is its to see.
        rig.Who.Value <- "cy"
        watch rig [ query "A-1" ]

        equal
            expect
            "the replies before the third identity's query is answered"
            [ got "A-1" 3; got "A-1" 9 ]
            (replies rig)

        rig.Wire.AnswerAll()
        watch rig []

        // The first identity still has its own.
        rig.Who.Value <- "ann"
        emit rig [ get "A-1" ]
        equal expect "the requests in all" 3 rig.Wire.Sent.Length
        equal expect "the replies" [ got "A-1" 3; got "A-1" 9; got "A-1" 9; got "A-1" 3 ] (replies rig)

    case "a cached read is answered with no request while its declared lifetime lasts, and sent again after"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1" ]
        rig.Wire.AnswerAll()
        rig.Shelf.OnHand <- 9
        rig.Time.Value <- 59999L
        emit rig [ get "A-1"; get "B-2" ]
        equal expect "the send inside the lifetime" [ "Inventory.get" ] (batched rig |> List.last)
        rig.Wire.AnswerAll()
        equal expect "the replies inside the lifetime" [ got "A-1" 3; got "A-1" 3; got "B-2" 9 ] (replies rig)
        rig.Time.Value <- 60000L
        emit rig [ get "A-1" ]
        rig.Wire.AnswerAll()
        equal expect "the reply after it" (got "A-1" 9) (replies rig |> List.last)
        equal expect "the requests in all" 3 rig.Wire.Sent.Length

    case "a method that declares no lifetime is never answered from the cache"
    <| fun expect ->
        let rig = build setup
        emit rig [ InventoryCall.Count ]
        rig.Wire.AnswerAll()
        emit rig [ InventoryCall.Count ]
        equal expect "the requests" 2 rig.Wire.Sent.Length

    case "a write the contract names drops the answers it makes stale, under every identity"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1" ]
        rig.Wire.AnswerAll()
        rig.Who.Value <- "bob"
        emit rig [ put "B-2" ]
        rig.Wire.AnswerAll()
        rig.Who.Value <- "ann"
        emit rig [ get "A-1" ]
        equal expect "the routes" [ "Inventory/get"; "Inventory/put"; "Inventory/get" ] (routes rig)

    case "a write whose outcome is unknown drops them too, and one that was declined does not"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1" ]
        rig.Wire.AnswerAll()
        emit rig [ reserve "A-1" 500 ]
        rig.Wire.AnswerAll()
        emit rig [ get "A-1" ]
        equal expect "the routes after the declined write" [ "Inventory/get"; "Inventory/reserve" ] (routes rig)
        emit rig [ reserve "A-1" 2 ]
        rig.Wire.Lose 0
        emit rig [ get "A-1" ]

        equal
            expect
            "the routes after the lost write"
            [ "Inventory/get"; "Inventory/reserve"; "Inventory/reserve"; "Inventory/get" ]
            (routes rig)

    case "a read sent beside a write that makes it stale is not kept"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1"; put "A-1" ]
        rig.Wire.AnswerAll()
        emit rig [ get "A-1" ]
        equal expect "the routes" [ "Inventory/get"; "Inventory/put"; "Inventory/get" ] (routes rig)

    case "only an answer that read at the method's type is held, and one whose time has passed is dropped"
    <| fun expect ->
        let held = ReadCache()

        let holding (options: PerformerOptions) : PerformerOptions = { options with Cache = held }
        let rig = build { setup with Options = holding }
        emit rig [ get "A-1"; get "missing" ]
        rig.Wire.AnswerAll()
        equal expect "the answers held after a result and an error" 1 held.Count
        rig.Time.Value <- 60000L
        emit rig [ get "B-2" ]
        rig.Wire.AnswerAll()
        equal expect "the answers held once the first one's time has passed" 1 held.Count

        // A reply that does not read as the method's result is the call's error, and is not held either.
        let unread = ReadCache()

        let garbled =
            build {
                setup with
                    Options =
                        fun options -> {
                            options with
                                Cache = unread
                                Sender = {
                                    Send =
                                        fun elements -> async {
                                            return Ok(elements |> List.map (fun _ -> Ok(Some "7")))
                                        }
                                }
                        }
            }

        emit garbled [ get "A-1" ]

        match replies garbled with
        | [ InventoryReply.Get(Error(CallError.Decode(DecodeSubject.Reply, _))) ] -> ()
        | other -> expect (sprintf "the replies were %A" other) false

        equal expect "the answers held after a reply that did not read" 0 unread.Count

    case "a query started while an answer is held within its lifetime delivers it and sends no request, matching a call"
    <| fun expect ->
        // Premise test (t1), now holding the rule: with a fresh held answer, neither a call nor a query sends a
        // request.
        let rig = build setup
        emit rig [ get "A-1" ]
        rig.Wire.AnswerAll()
        equal expect "the initial request that populated the cache" 1 rig.Wire.Sent.Length

        rig.Shelf.OnHand <- 5
        rig.Time.Value <- 30000L

        // A call of the same method in the same state sends no request.
        emit rig [ get "A-1" ]
        equal expect "requests after a call inside the lifetime" 1 rig.Wire.Sent.Length
        equal expect "replies after the call" [ got "A-1" 3; got "A-1" 3 ] (replies rig)

        // A query of the same method in the same state delivers the held answer and sends no request.
        watch rig [ query "A-1" ]
        equal expect "requests after starting a query inside the lifetime" 1 rig.Wire.Sent.Length
        equal expect "replies after starting the query" [ got "A-1" 3; got "A-1" 3; got "A-1" 3 ] (replies rig)

        // A write that makes the answer stale still fetches it again for the listed query.
        rig.Shelf.OnHand <- 8
        emit rig [ put "B-2" ]
        rig.Wire.AnswerAll()

        equal
            expect
            "the replies after the write"
            [ got "A-1" 3; got "A-1" 3; got "A-1" 3; InventoryReply.Put(Ok()); got "A-1" 8 ]
            (replies rig)

        // The model lists the query no longer: a later write fetches nothing.
        watch rig []
        emit rig [ put "B-2" ]
        rig.Wire.AnswerAll()
        equal expect "the last route" "Inventory/put" (routes rig |> List.last)
        equal expect "the last reply" (InventoryReply.Put(Ok())) (replies rig |> List.last)

    case "a query with no held answer delivers the fresh one only"
    <| fun expect ->
        let rig = build setup
        watch rig [ query "A-1" ]
        equal expect "the replies before the fetch is answered" [] (replies rig)
        equal expect "the request sent" 1 rig.Wire.Sent.Length
        rig.Wire.AnswerAll()
        equal expect "the replies" [ got "A-1" 3 ] (replies rig)

    case "a query started with a held answer past its lifetime fetches fresh"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1" ]
        rig.Wire.AnswerAll()
        rig.Shelf.OnHand <- 9
        rig.Time.Value <- 60000L
        watch rig [ query "A-1" ]
        equal expect "no stale answer delivered before the fetch answers" [ got "A-1" 3 ] (replies rig)
        equal expect "the fetch sent" 2 rig.Wire.Sent.Length
        rig.Wire.AnswerAll()
        equal expect "the fresh reply delivered" [ got "A-1" 3; got "A-1" 9 ] (replies rig)

    case "two queries of one method under two identities hold and reuse their own fresh answers"
    <| fun expect ->
        let shared = ReadCache()
        let time = ref 0L

        let rigFor (who: string) =
            build {
                setup with
                    Options =
                        fun options -> {
                            options with
                                Cache = shared
                                Principal = fun () -> who
                                Clock = fun () -> time.Value
                        }
            }

        let ann = rigFor "ann"
        let bob = rigFor "bob"
        ann.Shelf.OnHand <- 3
        bob.Shelf.OnHand <- 9

        // Ann starts a query with no held answer: fetches and holds under ann.
        watch ann [ query "A-1" ]
        equal expect "ann's requests after starting" 1 ann.Wire.Sent.Length
        ann.Wire.AnswerAll()
        equal expect "ann's reply" [ got "A-1" 3 ] (replies ann)

        // Bob starts the same query while ann's answer is fresh: bob must fetch its own.
        time.Value <- 10000L
        watch bob [ query "A-1" ]
        equal expect "bob sees nothing before its own fetch answers" [] (replies bob)
        equal expect "bob's requests after starting" 1 bob.Wire.Sent.Length
        bob.Wire.AnswerAll()
        equal expect "bob's reply" [ got "A-1" 9 ] (replies bob)

        // Both stop and restart inside the lifetime: each reuses its own held answer with no request.
        ann.Shelf.OnHand <- 12
        bob.Shelf.OnHand <- 12
        time.Value <- 20000L
        watch ann []
        watch bob []
        watch ann [ query "A-1" ]
        watch bob [ query "A-1" ]
        equal expect "ann sends no request when restarting inside lifetime" 1 ann.Wire.Sent.Length
        equal expect "bob sends no request when restarting inside lifetime" 1 bob.Wire.Sent.Length
        equal expect "ann's replies" [ got "A-1" 3; got "A-1" 3 ] (replies ann)
        equal expect "bob's replies" [ got "A-1" 9; got "A-1" 9 ] (replies bob)

    case "a query that opts in with Refresh delivers the held answer and still asks again"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1" ]
        rig.Wire.AnswerAll()
        rig.Shelf.OnHand <- 5
        rig.Time.Value <- 30000L

        let refreshing = InventoryQuery.Refresh(query "A-1")
        let started = InventoryEffects.start rig.Performer Got refreshing

        equal
            expect
            "a Refresh query keeps the method's query kind"
            "fuaran.rpc/Inventory.get/query"
            started.Invocation.Kind

        watch rig [ refreshing ]
        equal expect "the held answer delivered at once" [ got "A-1" 3; got "A-1" 3 ] (replies rig)
        equal expect "the fresh request still sent" [ "Inventory/get"; "Inventory/get" ] (routes rig)
        rig.Wire.AnswerAll()
        equal expect "the fresh answer delivered" [ got "A-1" 3; got "A-1" 3; got "A-1" 5 ] (replies rig)

        // A write that makes the answer stale still fetches again for the opted-in query.
        rig.Shelf.OnHand <- 8
        emit rig [ put "B-2" ]
        rig.Wire.AnswerAll()

        equal
            expect
            "the replies after the write"
            [ got "A-1" 3; got "A-1" 3; got "A-1" 5; InventoryReply.Put(Ok()); got "A-1" 8 ]
            (replies rig)

        // Nested Refresh is idempotent: delivers the held answer once and sends one request.
        let beforeNested = rig.Wire.Sent.Length
        rig.Shelf.OnHand <- 11
        watch rig [ InventoryQuery.Refresh(InventoryQuery.Refresh(query "A-1")) ]
        equal expect "requests after nested Refresh" (beforeNested + 1) rig.Wire.Sent.Length
        rig.Wire.AnswerAll()
        equal expect "the reply after nested Refresh" (got "A-1" 11) (replies rig |> List.last)

        // Opting in with no held answer sends one request and delivers the fresh answer once.
        let empty = build setup
        watch empty [ InventoryQuery.Refresh(query "A-1") ]
        equal expect "no reply before answer when nothing is held" [] (replies empty)
        equal expect "one request sent when nothing is held" 1 empty.Wire.Sent.Length
        empty.Wire.AnswerAll()
        equal expect "one reply when nothing is held" [ got "A-1" 3 ] (replies empty)

    case "a listed query sends no request when its held answer's lifetime passes until it is next started or made stale"
    <| fun expect ->
        let rig = build setup
        watch rig [ query "A-1" ]
        rig.Wire.AnswerAll()
        equal expect "initial fetch" 1 rig.Wire.Sent.Length
        equal expect "initial reply" [ got "A-1" 3 ] (replies rig)

        // Advance well past the 60-second lifetime while the query stays listed.
        rig.Shelf.OnHand <- 9
        rig.Time.Value <- 120000L
        // Even an unrelated drain does not cause the still-listed query to refetch on expiry.
        emit rig [ InventoryCall.Count ]
        rig.Wire.AnswerAll()

        equal
            expect
            "routes while query stayed listed past lifetime"
            [ "Inventory/get"; "Inventory/count" ]
            (routes rig)

        equal expect "replies while query stayed listed past lifetime" [ got "A-1" 3; counted ] (replies rig)

        // Stopping and starting the query again after the lifetime has passed fetches fresh.
        watch rig []
        watch rig [ query "A-1" ]

        equal
            expect
            "routes after restarting past lifetime"
            [ "Inventory/get"; "Inventory/count"; "Inventory/get" ]
            (routes rig)

        rig.Wire.AnswerAll()
        equal expect "replies after restarting past lifetime" [ got "A-1" 3; counted; got "A-1" 9 ] (replies rig)
]

let private retries: Case list = [
    case "an idempotent call is sent again with the same key on every attempt"
    <| fun expect ->
        let rig = build setup
        emit rig [ get "A-1" ]
        rig.Wire.Lose 0
        rig.Wire.Lose 0
        equal expect "the attempts" 3 rig.Wire.Sent.Length
        rig.Wire.AnswerAll()
        equal expect "the reply" [ got "A-1" 3 ] (replies rig)
        equal expect "the key each attempt carried" [ "n0nce.1.1.0"; "n0nce.1.1.0"; "n0nce.1.1.0" ] (keysSent rig)

    case "a call of a method that is not idempotent is never sent again"
    <| fun expect ->
        let rig = build setup
        emit rig [ reserve "A-1" 2 ]
        rig.Wire.Lose 0
        equal expect "the attempts" 1 rig.Wire.Sent.Length

        equal
            expect
            "the reply"
            [ InventoryReply.Reserve(Error(CallError.Transport("connection reset", None))) ]
            (replies rig)

    case "the sender over a client states no key unless it is told how"
    <| fun expect ->
        // The specification reserves the key's header for a later profile, so the sender a host gets by default
        // sends no such field.
        let wire = Wire(fun _ -> 200, "7")

        let sender =
            BatchSender.singly {
                Client.create Base wire.Transport with
                    Retry = virtualHost ()
            }

        let element: BatchElement = {
            Method = Inventory.Methods.count.Method
            Body = "{}"
            Key = Some "n0nce.1.1.0"
        }

        let answer = ref None

        Async.StartImmediate(
            async {
                let! replies = sender.Send [ element; element ]
                answer.Value <- Some replies
            }
        )

        equal expect "the requests" 2 wire.Sent.Length
        wire.Answer 1
        equal expect "the answer while one request waits" None answer.Value
        wire.Answer 0
        equal expect "the answer" (Some(Ok [ Ok(Some "7"); Ok(Some "7") ])) answer.Value

        equal
            expect
            "the key fields sent"
            []
            (wire.Sent
             |> List.collect _.Headers
             |> List.filter (fun (name, _) -> name = KeyHeader))
]

let cases: Case list = effects @ batches @ cache @ retries
