// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.MVU

open Fuaran.RPC

/// One call of a batch as a sender is handed it: the method, its arguments document, and the key the call is
/// recognised by when it is sent again, when it has one.
type BatchElement = {
    /// The method called.
    Method: MethodDescriptor
    /// The arguments document, in canonical text.
    Body: string
    /// The call's idempotency key (`IdempotencyKey.make`), made from the placement the runtime handed its effect: the
    /// same on every attempt, and no other call's. `None` for a query's fetch, which the runtime places nowhere: a read,
    /// sent with no key (specification section 11.4). Equal reads share the element, and the key, of the first.
    Key: string option
}

/// What came back for one element: `Some` body of a call that answered a value, `None` for one that answered
/// nothing, or the error the call ended in.
type ElementReply = Result<string option, CallError>

/// How the calls of one drain are sent. The performer hands it the elements in emission order and takes one reply
/// per element, in the same order; `Error` is the failure of the batch as a whole, which every call of it then ends
/// in. A reply list of any other length is treated as such a failure. This is the seam a batching wire attaches at:
/// what is generated and what an application writes see only the performer.
type BatchSender = {
    Send: BatchElement list -> Async<Result<ElementReply list, CallError>>
}

/// The senders this package supplies.
[<RequireQualifiedAccess>]
module BatchSender =

    /// Every work started at once on the caller's thread, and the answers in the works' order once the last has
    /// finished, whenever each finishes.
    let private together (works: Async<'T> list) : Async<'T list> =
        match works with
        | [] -> async.Return []
        | _ ->
            Async.FromContinuations(fun (resume, _, _) ->
                let answers: 'T option array = Array.create (List.length works) None
                let waiting = ref (List.length works)

                works
                |> List.iteri (fun index work ->
                    Async.StartImmediate(
                        async {
                            let! answer = work

                            let finished =
                                lock answers (fun () ->
                                    answers.[index] <- Some answer
                                    waiting.Value <- waiting.Value - 1
                                    waiting.Value = 0)

                            if finished then
                                resume (answers |> Array.choose id |> List.ofArray)
                        }
                    )))

    /// Each element sent on its own, as one call of the core profile through `client`, all at once: the batch's
    /// replies are complete when the slowest call has answered. `fields` says which header fields an element's
    /// request carries beside the client's own; they are fixed before the first attempt, so every attempt of a
    /// retried call carries the same ones. A call is retried as `Client.send` retries it: only when its outcome is
    /// unknown, and only for a method declared idempotent.
    let singlyWith (fields: BatchElement -> (string * string) list) (client: Client) : BatchSender = {
        Send =
            fun elements -> async {
                let! replies =
                    elements
                    |> List.map (fun element -> async {
                        let call: Call<string option> = {
                            Method = element.Method
                            Body = Ok element.Body
                            Read = Ok
                        }

                        try
                            return!
                                Client.send
                                    {
                                        client with
                                            Headers = client.Headers @ fields element
                                    }
                                    call
                        with ex ->
                            return Error(CallError.Transport(ex.Message, None))
                    })
                    |> together

                return Ok replies
            }
    }

    /// `singlyWith`, each request carrying no field for its key: one request per call, for a server that should
    /// not see the keys. The key is still made, and still the element's on every attempt.
    let singly (client: Client) : BatchSender = singlyWith (fun _ -> []) client

    /// A drain's calls as one request of the batching profile (specification section 11), through `client`: each
    /// element carries its key when it has one, and the replies come back in the elements' order. A drain of one call
    /// is sent alone, with its key in `Fuaran-Rpc-Idempotency-Key`; more than 32 travel as several batches; a server that serves no
    /// batches is sent each call alone. This is the sender `Performer.optionsOver` chooses.
    let batched (client: Client) : BatchSender = {
        Send =
            fun elements -> async {
                let! replies =
                    Client.sendBatch client [
                        for element in elements ->
                            {
                                BatchItem.Method = element.Method
                                BatchItem.Body = element.Body
                                BatchItem.Key = element.Key
                            }
                    ]

                return Ok replies
            }
    }
