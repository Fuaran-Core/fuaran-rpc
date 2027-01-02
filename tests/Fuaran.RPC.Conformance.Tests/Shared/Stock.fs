// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// A host of the sample contract (tests/goldens/inventory/), as a host would write one over the generated code: its
/// implementation, and its admission, which enforces the authority each method declares against what the principal
/// holds. Host-neutral: the Node runner compiles it too.
module Fuaran.RPC.Conformance.Tests.Stock

open Fuaran.RPC
open Sample.Stock

let line: Types.StockLine = {
    Sku = "A-1"
    OnHand = 3
    UnitPrice = "12.5"
    Status = Types.Status.Available
    Bins = Set.ofList [ "B2"; "A1" ]
    Label = None
}

/// The canonical text of `line`.
let lineText =
    """{"bins":["A1","B2"],"onHand":3,"sku":"A-1","status":"Available","unitPrice":"12.5"}"""

/// A moment past the range of a 32-bit integer.
let heldUntil = 1765108800000L

/// The implementation. Its context is the caller's name.
let implementation: Inventory.Server<string> = {
    count = fun _ () -> async { return Ok 7 }
    find = fun _ _ -> async { return Ok [ line ] }
    get =
        fun _ arguments -> async {
            return
                if arguments.Sku = line.Sku then
                    Ok line
                else
                    Error(CallError.Rejected(Category.NotFound, "no such stock line"))
        }
    put = fun _ _ -> async { return Ok() }
    export =
        fun _ () report -> async {
            report 0.5
            return Ok [| 1uy; 2uy; 3uy |]
        }
    watch =
        fun _ _ deliver -> async {
            let! _ = deliver line
            return Ok()
        }
    reserve =
        fun caller arguments -> async {
            return
                if arguments.Quantity > line.OnHand then
                    Error(CallError.Declined $"only {line.OnHand} on hand")
                else
                    Ok {
                        Reference = $"R-1 for {caller}"
                        Sku = arguments.Sku
                        Quantity = arguments.Quantity
                        HeldUntil = heldUntil
                    }
        }
}

/// Who calls: a name, and the authority the host has established the caller holds.
type Principal = { Name: string; Holds: string list }

/// The admission a host writes: every authority the method declares must be held (section 3.3), and the method then
/// runs as the caller's name.
let admit (principal: Principal) (admission: Admission) : Async<AdmissionResult<string>> = async {
    let missing =
        admission.Method.Method.Authority
        |> List.filter (fun a -> not (List.contains a principal.Holds))

    return
        if List.isEmpty missing then
            AdmissionResult.Run principal.Name
        else
            AdmissionResult.Refuse(
                CallError.Rejected(Category.Auth, $"""{principal.Name} lacks {String.concat ", " missing}""")
            )
}

/// The host's seam, filled: no body over 4096 bytes, default batch concurrency, immediate job scheduling, structural
/// owner comparison, no server-abandonment signal, no completion record, no fault sink, and the admission above.
let host: ServerHost<Principal, string> = {
    MaxBodyBytes = BodyLimit.Bytes 4096
    BatchConcurrency = ServerHost.DefaultBatchConcurrency
    ScheduleJob = ServerHost.scheduleNow
    SameOwner = ServerHost.structuralOwner
    ServerAbandon = System.Threading.CancellationToken.None
    Admit = admit
    Complete = ServerHost.noComplete
    OnFault = ServerHost.noFault
}

/// The generated entries over the implementation, registered.
let table: ServerTable<string> =
    match Server.register (Inventory.entries implementation) with
    | Ok table -> table
    | Error faults -> failwith (sprintf "the generated entries do not register: %A" faults)

/// A principal who holds every authority the sample declares.
let clerk: Principal = {
    Name = "clerk"
    Holds = [ "stock.read"; "stock.write"; "stock.export" ]
}

/// A principal who may only read.
let reader: Principal = {
    Name = "reader"
    Holds = [ "stock.read" ]
}
