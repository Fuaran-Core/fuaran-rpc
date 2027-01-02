// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Host-neutral tests for `Fuaran.RPC.Program`, executed on .NET 10 and under Fable 5 / Node 22:
///   (a) projection of a multi-method `ReadsHost` / `WritesHost` (`MutatesHost`) / `ExternalEgress` contract into a
///       closed `Fuaran.Program.Bounded` witness + companion `Fuaran.Core.Idl` vocabulary,
///   (b) 3-step dataflow-hole execution with zero raw intermediate exposure and parallel read fan-out,
///   (c) pre-execution refusal of over-budget or `Deny`-floor plans before step 1 runs,
///   (d) single atomic `ApprovalGrant` admission across multi-mutation plans (and refusal of tampered plan digests or
///       worker-role keys),
///   (e) reverse-order saga compensation on mid-plan fault.
module Fuaran.RPC.Tests.ProgramProjectorTests

open System
open System.Threading
open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.Policy
open Fuaran.Program.Bounded
open Fuaran.Program.Runtime
open Fuaran.RPC
open Fuaran.RPC.Program
open Fuaran.RPC.Tests.Check

/// Multi-contract fixture covering `ReadsHost`, `WritesHost`, `ExternalEgress` (`destination: true`), `author`
/// (`host`, unstated, and `party`), record fields for typed dataflow holes, and a `stream` method excluded from
/// synchronous zero-loop plan leaves.
let private commerceContractJson =
    """{
  "version": 1,
  "kinds": [],
  "unions": [],
  "enums": [],
  "nodeFields": [],
  "defaults": [],
  "records": [
    {
      "name": "OrderRecord",
      "fields": [
        { "name": "customerId", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
        { "name": "internalSecretNote", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
        { "name": "quantity", "type": { "$type": "int" }, "optionality": { "$type": "required" } },
        { "name": "sku", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
      ]
    },
    {
      "name": "PriceQuote",
      "fields": [
        { "name": "sku", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
        { "name": "unitCents", "type": { "$type": "int" }, "optionality": { "$type": "required" } }
      ]
    },
    {
      "name": "LoyaltyTier",
      "fields": [
        { "name": "discountPercent", "type": { "$type": "int" }, "optionality": { "$type": "required" } },
        { "name": "tier", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
      ]
    },
    {
      "name": "ReservationReceipt",
      "fields": [
        { "name": "confirmedQty", "type": { "$type": "int" }, "optionality": { "$type": "required" } },
        { "name": "reservationId", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
      ]
    },
    {
      "name": "ChargeReceipt",
      "fields": [
        { "name": "chargeId", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
        { "name": "chargedCents", "type": { "$type": "int" }, "optionality": { "$type": "required" } }
      ]
    }
  ],
  "contracts": [
    {
      "name": "Orders",
      "methods": [
        {
          "id": "getOrder",
          "arguments": [
            { "name": "orderId", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "OrderRecord" },
          "author": { "$type": "host" },
          "authority": [ "orders.read" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "readsHost" },
          "idempotent": true,
          "readPolicy": { "$type": "cached", "seconds": 30 },
          "record": { "arguments": true, "result": false },
          "serves": [ 1 ]
        },
        {
          "id": "getPrice",
          "arguments": [
            { "name": "sku", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "PriceQuote" },
          "authority": [ "catalog.read" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "readsHost" },
          "idempotent": true,
          "readPolicy": { "$type": "cached", "seconds": 60 },
          "record": { "arguments": true, "result": true },
          "serves": [ 1 ]
        },
        {
          "id": "getTier",
          "arguments": [
            { "name": "customerId", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "LoyaltyTier" },
          "author": { "$type": "party", "name": "partner-loyalty" },
          "authority": [ "loyalty.read" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "readsHost" },
          "idempotent": true,
          "record": { "arguments": true, "result": false },
          "serves": [ 1 ]
        },
        {
          "id": "watchFeed",
          "shape": "stream",
          "arguments": [],
          "result": { "$type": "str" },
          "authority": [ "orders.read" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "readsHost" },
          "serves": [ 1 ]
        }
      ]
    },
    {
      "name": "Fulfilment",
      "methods": [
        {
          "id": "reserve",
          "arguments": [
            { "name": "sku", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
            {
              "name": "qty",
              "type": { "$type": "int" },
              "optionality": { "$type": "required" },
              "constraint": { "$type": "intBetween", "min": 1, "max": 100 }
            }
          ],
          "result": { "$type": "record", "name": "ReservationReceipt" },
          "author": { "$type": "host" },
          "authority": [ "inventory.write" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "idempotent": false,
          "record": { "arguments": true, "result": true },
          "serves": [ 1 ]
        },
        {
          "id": "release",
          "arguments": [
            { "name": "reservationId", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
            { "name": "reason", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "nothing" },
          "authority": [ "inventory.write" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "idempotent": true,
          "record": { "arguments": true, "result": false },
          "serves": [ 1 ]
        },
        {
          "id": "charge",
          "arguments": [
            { "name": "customerId", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
            { "name": "amountCents", "type": { "$type": "int" }, "optionality": { "$type": "required" } },
            { "name": "reservationId", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "ChargeReceipt" },
          "authority": [ "billing.charge" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "idempotent": false,
          "record": { "arguments": true, "result": true },
          "serves": [ 1 ]
        },
        {
          "id": "refund",
          "arguments": [
            { "name": "chargeId", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
            { "name": "amountCents", "type": { "$type": "int" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "nothing" },
          "authority": [ "billing.charge" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "idempotent": true,
          "record": { "arguments": true, "result": false },
          "serves": [ 1 ]
        },
        {
          "id": "notifyPartner",
          "arguments": [
            { "name": "reservationId", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
            { "name": "chargeId", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "nothing" },
          "authority": [ "partner.egress" ],
          "destination": true,
          "effect": { "determinism": "network", "host": "writesHost" },
          "idempotent": false,
          "record": { "arguments": true, "result": false },
          "serves": [ 1 ]
        }
      ]
    }
  ]
}"""

let private commerceDocument () : ContractDocument =
    match ContractDocument.read commerceContractJson with
    | Ok doc -> doc
    | Error fault -> failwithf "fixture contract document failed to parse: %A" fault

let private creditUnit: UnitOfMeasure = Unit.dimensionless

let private defaultProjectionConfig () : ProjectionConfig =
    let reserveComp: CompensationSpec = {
        CompensatingMethod = "Fulfilment.release"
        Arguments =
            Map.ofList [
                "reservationId", CompensationValue.FromResult [ "reservationId" ]
                "reason", CompensationValue.Literal(JStr "mid-plan-rollback")
            ]
    }

    let chargeComp: CompensationSpec = {
        CompensatingMethod = "Fulfilment.refund"
        Arguments =
            Map.ofList [
                "chargeId", CompensationValue.FromResult [ "chargeId" ]
                "amountCents", CompensationValue.FromArgument [ "amountCents" ]
            ]
    }

    {
        ProjectionConfig.defaults with
            Annotations =
                Map.ofList [
                    "Orders.getOrder",
                    {
                        MethodAnnotation.empty with
                            Quantities = [
                                {
                                    Name = "spend"
                                    Unit = creditUnit
                                    Amount = 1
                                }
                            ]
                    }
                    "Orders.getPrice",
                    {
                        MethodAnnotation.empty with
                            Quantities = [
                                {
                                    Name = "spend"
                                    Unit = creditUnit
                                    Amount = 1
                                }
                            ]
                    }
                    "Fulfilment.reserve",
                    {
                        MethodAnnotation.empty with
                            Quantities = [
                                {
                                    Name = "spend"
                                    Unit = creditUnit
                                    Amount = 5
                                }
                            ]
                            Compensation = Some reserveComp
                    }
                    "Fulfilment.charge",
                    {
                        MethodAnnotation.empty with
                            Quantities = [
                                {
                                    Name = "spend"
                                    Unit = creditUnit
                                    Amount = 10
                                }
                            ]
                            Compensation = Some chargeComp
                    }
                    "Fulfilment.notifyPartner",
                    {
                        MethodAnnotation.empty with
                            Quantities = [
                                {
                                    Name = "spend"
                                    Unit = creditUnit
                                    Amount = 3
                                }
                            ]
                            Destination = Some(RequestDestination.Remote "hooks.partner.example")
                    }
                ]
    }

let private projectFixture () : ContractVocabulary =
    match ProgramProjector.projectWith (defaultProjectionConfig ()) [ commerceDocument () ] with
    | Ok vocab -> vocab
    | Error fault -> failwithf "expected clean contract projection, got: %A" fault

let private principal: EntityRef = {
    EntityType = "User"
    Id = "operator-alice"
}

let private approverEntity: EntityRef = {
    EntityType = "SecurityApprover"
    Id = "approver-bob"
}

let private resource: EntityRef = {
    EntityType = "Workspace"
    Id = "ws-prod"
}

let private permissivePolicy () : PolicyDocument = {
    FormatVersion = 1
    PolicyId = "commerce-open"
    PermitUndeclared = false
    HostCeiling = EffectCeiling.Unbounded
    RequireApprovalClasses = []
    PrincipalCeilings = []
    Egress = {
        AllowAnyOrigin = false
        AllowLocal = true
        AllowNonNetwork = false
        Rules = [
            {
                Origin = DestinationPattern.ExactHost "hooks.partner.example"
                Actions = [ "Fulfilment.notifyPartner" ]
            }
        ]
    }
    Actions = [
        {
            ActionId = "Orders.getOrder"
            Classes = []
            RequireApproval = false
            Clauses = []
        }
        {
            ActionId = "Orders.getPrice"
            Classes = []
            RequireApproval = false
            Clauses = []
        }
        {
            ActionId = "Orders.getTier"
            Classes = []
            RequireApproval = false
            Clauses = []
        }
        {
            ActionId = "Fulfilment.reserve"
            Classes = []
            RequireApproval = false
            Clauses = []
        }
        {
            ActionId = "Fulfilment.release"
            Classes = []
            RequireApproval = false
            Clauses = []
        }
        {
            ActionId = "Fulfilment.charge"
            Classes = []
            RequireApproval = false
            Clauses = []
        }
        {
            ActionId = "Fulfilment.refund"
            Classes = []
            RequireApproval = false
            Clauses = []
        }
        {
            ActionId = "Fulfilment.notifyPartner"
            Classes = []
            RequireApproval = false
            Clauses = []
        }
    ]
}

let private approvalGatedMutationsPolicy () : PolicyDocument = {
    permissivePolicy () with
        PolicyId = "commerce-gated-mutations"
        RequireApprovalClasses = [ "rpc:mutates-host"; "rpc:external-egress" ]
}

let private keyEntries: KeyEntry list = [
    {
        KeyId = "approver-key-1"
        Algorithm = KeyAlgorithm.Ed25519
        PublicKeyBytes = [| 1uy .. 32uy |]
        Role = KeyRole.Approver
        RevokedAfter = None
    }
    {
        KeyId = "worker-key-1"
        Algorithm = KeyAlgorithm.Ed25519
        PublicKeyBytes = [| 33uy .. 64uy |]
        Role = KeyRole.Worker
        RevokedAfter = None
    }
]

let private keyLookup () : KeyLookup =
    match CapabilityEnvelopes.tryBuildKeyTable keyEntries with
    | Ok lookup -> lookup
    | Error err -> failwith err

let private signGrant
    (keyId: string)
    (keyBytes: byte[])
    (requestDigest: string)
    (policyHash: PolicyHash)
    (scope: string)
    (nonce: string)
    : ApprovalGrant =
    let claims: ApprovalGrantClaims = {
        RequestDigest = requestDigest
        PolicyHash = PolicyHash.value policyHash
        Scope = scope
        IssuedAt = 1_000L
        ExpiresAt = 2_000L
        Nonce = nonce
        ApproverKeyId = keyId
    }

    let preimage =
        match CapabilityEnvelopes.grantSigningPreimage claims with
        | Ok bytes -> bytes
        | Error err -> failwith err

    let sigBytes =
        CapabilityEnvelopes.conformanceTestSign KeyAlgorithm.Ed25519 keyBytes preimage

    {
        Claims = claims
        SignatureBytes = sigBytes
        UntrustedHeader = None
    }

let private grantContext
    (consumedNonces: Set<string>)
    (approverOfKey: string -> EntityRef option)
    : GrantVerifierContext =
    {
        KeyLookup = keyLookup ()
        VerifySignature = CapabilityEnvelopes.conformanceTestVerifier
        ExpectedScope = "rpc.plan.execute"
        Now = 1_500L
        MaxSkew = 30L
        NonceObserved = fun nonce -> consumedNonces.Contains nonce
        ResolveApprover = approverOfKey
    }

let private baseExecutionContext (policy: PolicyDocument) : PlanExecutionContext = {
    Principal = principal
    Resource = resource
    Policy = policy
    Budget = PlanBudget.defaults
    WindowCounters = Map.empty
    ConsumedGrantIds = Set.empty
    Now = Some 1_500L
    Grant = None
}

let cases: Case list = [
    // (a) Contract-to-Placement Vocabulary & Idl Schema Projection
    case
        "(a) projects ReadsHost, WritesHost, ExternalEgress, and Author trust lowering into a closed Program witness and CheckedIdl"
    <| fun expect ->
        let vocab = projectFixture ()

        equal
            expect
            "callable method names in canonical ordinal order"
            [
                "Fulfilment.charge"
                "Fulfilment.notifyPartner"
                "Fulfilment.refund"
                "Fulfilment.release"
                "Fulfilment.reserve"
                "Orders.getOrder"
                "Orders.getPrice"
                "Orders.getTier"
            ]
            (vocab.Methods |> Map.toList |> List.map fst)

        equal expect "non-call stream excluded" [ "Orders.watchFeed" ] vocab.ExcludedNonCallMethods

        let getOrder = vocab.Methods.["Orders.getOrder"]
        equal expect "ReadsHost classification" HostEffect.ReadsHost getOrder.HostEffect
        equal expect "getOrder non-egress" false getOrder.ExternalEgress
        equal expect "Author.Host preserves FirstParty ceiling" AnswerTrust.FirstParty getOrder.AnswerTrust
        equal expect "getOrder effect kind" "fuaran.rpc/Orders.getOrder" getOrder.EffectKind

        let getTier = vocab.Methods.["Orders.getTier"]

        equal
            expect
            "Author.Party lowers FirstParty ceiling to Untrusted party and never raises"
            (AnswerTrust.Untrusted "partner-loyalty")
            getTier.AnswerTrust

        expect "party author class attached" (List.contains "rpc:party-author" getTier.ActionClasses)

        // Verify lowering also lowers Agent ceiling and never raises Untrusted ceiling
        equal
            expect
            "Author.Party lowers Agent ceiling to Untrusted party"
            (AnswerTrust.Untrusted "partner-loyalty")
            (AnswerTrust.lower (AnswerTrust.Agent("m", "1", "a1")) Author.Unstated
             |> fun t -> AnswerTrust.lower t (Author.Party "partner-loyalty"))

        equal
            expect
            "Author.Host never raises Untrusted service ceiling"
            (AnswerTrust.Untrusted "ext-service")
            (AnswerTrust.lower (AnswerTrust.Untrusted "ext-service") Author.Host)

        let reserve = vocab.Methods.["Fulfilment.reserve"]
        equal expect "WritesHost classification" HostEffect.WritesHost reserve.HostEffect
        expect "mutates-host class attached" (List.contains "rpc:mutates-host" reserve.ActionClasses)
        expect "reserve has validated compensation" reserve.Compensation.IsSome

        let notify = vocab.Methods.["Fulfilment.notifyPartner"]
        equal expect "ExternalEgress classification" true notify.ExternalEgress

        equal
            expect
            "classified remote destination"
            (RequestDestination.Remote "hooks.partner.example")
            notify.Destination

        expect "external-egress class attached" (List.contains "rpc:external-egress" notify.ActionClasses)

        // Companion Fuaran.Core.Idl vocabulary is CheckedIdl-valid and declares one closed RpcCall union case per callable method
        equal expect "Declare.check over PlanIdl has zero faults" [] (Declare.errors vocab.PlanIdl)

        let rpcCallUnion =
            vocab.PlanIdl.Unions |> List.tryFind (fun u -> u.Name = "RpcCall")

        expect "PlanIdl contains closed RpcCall union" rpcCallUnion.IsSome

        match rpcCallUnion with
        | None -> ()
        | Some u ->
            equal
                expect
                "RpcCall union cases match callable methods 1-to-1"
                (vocab.Methods |> Map.toList |> List.map (fun (_, m) -> m.CaseTag) |> List.sort)
                (u.Cases |> List.map _.Tag |> List.sort)

        // Witness refusal reading is Halts (actuator all-or-nothing semantics) and Undo classifies reads, compensated writes, and one-way writes
        equal
            expect
            "ActionWitness.Refusals is RefusalReading.Halts"
            RefusalReading.Halts
            vocab.Witness.Dispatch.Action.Refusals

        let readUndo =
            vocab.Witness.State.Undo {
                StepId = "s1"
                Method = "Orders.getOrder"
                IsCompensation = false
            }

        let compUndo =
            vocab.Witness.State.Undo {
                StepId = "s2"
                Method = "Fulfilment.reserve"
                IsCompensation = false
            }

        let oneWayUndo =
            vocab.Witness.State.Undo {
                StepId = "s3"
                Method = "Fulfilment.notifyPartner"
                IsCompensation = false
            }

        expect
            "ReadsHost op classifies as UndoClass.Inverse"
            (match readUndo with
             | UndoClass.Inverse _ -> true
             | _ -> false)

        expect
            "WritesHost op with CompensationSpec classifies as UndoClass.Compensate"
            (match compUndo with
             | UndoClass.Compensate _ -> true
             | _ -> false)

        expect
            "WritesHost op without CompensationSpec classifies as UndoClass.OneWay"
            (match oneWayUndo with
             | UndoClass.OneWay _ -> true
             | _ -> false)

        // EffectRegistry integration gates registered effects through Fuaran.Policy
        let performed = ResizeArray<string>()

        let registry =
            ProgramProjector.effectRegistry vocab (permissivePolicy ()) principal resource (fun eff ->
                performed.Add eff.Method)

        equal
            expect
            "EffectRegistry registers all 8 callable effect kinds"
            8
            (EffectRegistry.registered registry |> List.length)

        let allowedEffect: RpcEffect = {
            StepId = "s1"
            Method = "Orders.getOrder"
            EffectKind = "fuaran.rpc/Orders.getOrder"
            Destination = Some "local"
            CanonicalArguments = """{"orderId":"ORD-1"}"""
            ProgramAuthors = []
        }

        EffectRegistry.performWith vocab.Witness.Dispatch.Effect (Some 1_500L) None registry allowedEffect
        equal expect "EffectRegistry performs policy-admitted effect" [ "Orders.getOrder" ] (List.ofSeq performed)

    // (b) 3-step dataflow-hole execution with zero raw intermediate exposure + parallel read fan-out
    case "(b) executes a 3-step dataflow-hole plan in one turn with zero raw intermediate payload exposure"
    <| fun expect ->
        let vocab = projectFixture ()
        let callLog = ResizeArray<string * string>()

        let invoker =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Orders.getOrder",
                    (fun args ->
                        callLog.Add("Orders.getOrder", Canonical.write Rendering.CrossHost args)

                        async.Return(
                            Ok(
                                Some(
                                    JObj [
                                        "customerId", JStr "CUST-77"
                                        "internalSecretNote", JStr "TOP-SECRET-PII-DO-NOT-EXPOSE"
                                        "quantity", JInt 3
                                        "sku", JStr "SKU-BOLT"
                                    ]
                                )
                            )
                        ))
                    "Orders.getPrice",
                    (fun args ->
                        callLog.Add("Orders.getPrice", Canonical.write Rendering.CrossHost args)

                        async.Return(Ok(Some(JObj [ "sku", JStr "SKU-BOLT"; "unitCents", JInt 450 ]))))
                    "Fulfilment.reserve",
                    (fun args ->
                        callLog.Add("Fulfilment.reserve", Canonical.write Rendering.CrossHost args)

                        async.Return(Ok(Some(JObj [ "confirmedQty", JInt 3; "reservationId", JStr "RES-900" ]))))
                ]
            )

        let plan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "fetchOrder"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-42") ]
                }
                PlanStep.Call {
                    StepId = "fetchQuote"
                    Method = "Orders.getPrice"
                    Arguments = Map.ofList [ "sku", ValueExpr.Hole("fetchOrder", [ "sku" ]) ]
                }
                PlanStep.Call {
                    StepId = "reserveStock"
                    Method = "Fulfilment.reserve"
                    Arguments =
                        Map.ofList [
                            "sku", ValueExpr.Hole("fetchQuote", [ "sku" ])
                            "qty", ValueExpr.Hole("fetchOrder", [ "quantity" ])
                        ]
                }
            ]
            Outputs = [
                "reservationId", ValueExpr.Hole("reserveStock", [ "reservationId" ])
                "unitCents", ValueExpr.Hole("fetchQuote", [ "unitCents" ])
            ]
        }

        let outcome =
            now (ProgramExecutor.execute vocab invoker (baseExecutionContext (permissivePolicy ())) plan)

        match outcome with
        | PlanOutcome.Settled settled ->
            equal expect "executed step ids" [ "fetchOrder"; "fetchQuote"; "reserveStock" ] settled.ExecutedSteps

            equal
                expect
                "projected final output contains only declared Outputs"
                (JObj [ "reservationId", JStr "RES-900"; "unitCents", JInt 450 ])
                settled.Output

            let serializedOutput = Canonical.write Rendering.CrossHost settled.Output

            expect
                "raw intermediate secret payload never appears in settled output"
                (not (serializedOutput.Contains "TOP-SECRET-PII-DO-NOT-EXPOSE")
                 && not (serializedOutput.Contains "CUST-77"))

            equal
                expect
                "downstream calls received hole-bound arguments"
                [
                    "Orders.getOrder", """{"orderId":"ORD-42"}"""
                    "Orders.getPrice", """{"sku":"SKU-BOLT"}"""
                    "Fulfilment.reserve", """{"qty":3,"sku":"SKU-BOLT"}"""
                ]
                (List.ofSeq callLog)
        | other -> expect $"expected Settled outcome, got {other}" false

    case
        "(b2) fans out independent ReadsHost branches concurrently and statically refuses WritesHost inside ParallelReads"
    <| fun expect ->
        let vocab = projectFixture ()

        // Static refusal when a WritesHost method is placed inside ParallelReads
        let illegalParallelPlan: RpcPlan = {
            Steps = [
                PlanStep.ParallelReads [
                    {
                        StepId = "r1"
                        Method = "Orders.getOrder"
                        Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-1") ]
                    }
                    {
                        StepId = "w1"
                        Method = "Fulfilment.reserve"
                        Arguments =
                            Map.ofList [ "sku", ValueExpr.Literal(JStr "SKU-1"); "qty", ValueExpr.Literal(JInt 1) ]
                    }
                ]
            ]
            Outputs = []
        }

        match PlanGate.validate vocab illegalParallelPlan with
        | Error faults ->
            expect
                "ParallelReads containing WritesHost is statically refused"
                (faults
                 |> List.exists (function
                     | PlanValidationFault.InvalidParallelReads _ -> true
                     | _ -> false))
        | Ok _ -> expect "expected static refusal for WritesHost in ParallelReads" false

        // Deferred transport proving both ReadsHost branches are concurrently in-flight before either resolves
        let pending = ResizeArray<string * (Result<string option, CallError> -> unit)>()

        let deferredInvoker: RpcInvoker =
            fun descriptor _body ->
                Async.FromContinuations(fun (resume, _, _) -> pending.Add(MethodDescriptor.name descriptor, resume))

        let parallelPlan: RpcPlan = {
            Steps = [
                PlanStep.ParallelReads [
                    {
                        StepId = "orderRead"
                        Method = "Orders.getOrder"
                        Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-9") ]
                    }
                    {
                        StepId = "priceRead"
                        Method = "Orders.getPrice"
                        Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "SKU-9") ]
                    }
                ]
            ]
            Outputs = [
                "sku", ValueExpr.Hole("orderRead", [ "sku" ])
                "unitCents", ValueExpr.Hole("priceRead", [ "unitCents" ])
            ]
        }

        let finished = ref None

        Async.StartImmediate(
            async {
                let! res =
                    ProgramExecutor.execute
                        vocab
                        deferredInvoker
                        (baseExecutionContext (permissivePolicy ()))
                        parallelPlan

                finished.Value <- Some res
            }
        )

        equal
            expect
            "both ReadsHost calls are concurrently in-flight before either answers"
            [ "Orders.getOrder"; "Orders.getPrice" ]
            (pending |> Seq.map fst |> List.ofSeq)

        equal expect "plan has not settled while reads are in-flight" None finished.Value

        // Answer in reverse completion order (second call finishes before first call)
        let _, resumeSecond = pending.[1]
        resumeSecond (Ok(Some """{"sku":"SKU-9","unitCents":999}"""))
        equal expect "plan still awaits first read" None finished.Value

        let _, resumeFirst = pending.[0]

        resumeFirst (Ok(Some """{"customerId":"C-9","internalSecretNote":"HIDDEN","quantity":2,"sku":"SKU-9"}"""))

        match finished.Value with
        | Some(PlanOutcome.Settled settled) ->
            equal
                expect
                "parallel reads merge deterministically in declaration order"
                [ "orderRead"; "priceRead" ]
                settled.ExecutedSteps

            equal
                expect
                "parallel read outputs bound cleanly"
                (JObj [ "sku", JStr "SKU-9"; "unitCents", JInt 999 ])
                settled.Output
        | other -> expect $"expected Settled after both concurrent reads completed, got {other}" false

    // (c) Pre-execution refusal of over-budget or Deny-floor plans before step 1 runs
    case "(c) refuses over-budget plans (call cap and custom spend ceiling across branches) before step 1 runs"
    <| fun expect ->
        let vocab = projectFixture ()
        let invocations = ref 0

        let countingInvoker: RpcInvoker =
            fun _ _ ->
                invocations.Value <- invocations.Value + 1
                async.Return(Error(CallError.Rejected(Category.System, "must never be called")))

        let plan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-1") ]
                }
                PlanStep.Choose(
                    ValueExpr.Literal(JBool false),
                    [
                        // Untaken expensive arm: reserve (5) + charge (10) = 15 spend, total 16
                        PlanStep.Call {
                            StepId = "s2"
                            Method = "Fulfilment.reserve"
                            Arguments =
                                Map.ofList [ "sku", ValueExpr.Hole("s1", [ "sku" ]); "qty", ValueExpr.Literal(JInt 1) ]
                        }
                        PlanStep.Call {
                            StepId = "s3"
                            Method = "Fulfilment.charge"
                            Arguments =
                                Map.ofList [
                                    "customerId", ValueExpr.Hole("s1", [ "customerId" ])
                                    "amountCents", ValueExpr.Literal(JInt 500)
                                    "reservationId", ValueExpr.Hole("s2", [ "reservationId" ])
                                ]
                        }
                    ],
                    [
                        PlanStep.Call {
                            StepId = "s2Cheap"
                            Method = "Orders.getPrice"
                            Arguments = Map.ofList [ "sku", ValueExpr.Hole("s1", [ "sku" ]) ]
                        }
                    ]
                )
            ]
            Outputs = []
        }

        // Tight spend ceiling of 10 credits (worst case across Choose is 1 + max(15, 1) = 16 > 10)
        let ctxOverSpend = {
            baseExecutionContext (permissivePolicy ()) with
                Budget = {
                    PlanBudget.defaults with
                        QuantityCeilings = [
                            {
                                Name = "spend"
                                Unit = creditUnit
                                Ceiling = 10
                            }
                        ]
                }
        }

        match now (ProgramExecutor.execute vocab countingInvoker ctxOverSpend plan) with
        | PlanOutcome.Refused(PlanRefusal.OverBudget(_, footprint)) ->
            equal expect "zero RPC calls executed on spend ceiling breach" 0 invocations.Value
            equal expect "worst-case calls across Choose" 3 footprint.WorstCaseCalls
            equal expect "worst-case mutations across Choose" 2 footprint.WorstCaseMutations
        | other -> expect $"expected OverBudget refusal on spend ceiling, got {other}" false

        // Tight MaxCalls = 2 (plan worst-case calls = 3)
        let ctxOverCalls = {
            baseExecutionContext (permissivePolicy ()) with
                Budget = {
                    PlanBudget.defaults with
                        MaxCalls = 2
                }
        }

        match now (ProgramExecutor.execute vocab countingInvoker ctxOverCalls plan) with
        | PlanOutcome.Refused(PlanRefusal.OverBudget _) ->
            equal expect "zero RPC calls executed on MaxCalls breach" 0 invocations.Value
        | other -> expect $"expected OverBudget refusal on MaxCalls, got {other}" false

    case "(c2) refuses Deny-floor plans (egress deny and Author.Party ceiling deny) before step 1 runs"
    <| fun expect ->
        let vocab = projectFixture ()
        let invocations = ref 0

        let countingInvoker: RpcInvoker =
            fun _ _ ->
                invocations.Value <- invocations.Value + 1
                async.Return(Error(CallError.Rejected(Category.System, "must never be called")))

        // Step 1 is an allowed read, Step 2 is an ExternalEgress call denied by EgressPolicy.denyNonLocal
        let egressPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "step1AllowedRead"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-1") ]
                }
                PlanStep.Call {
                    StepId = "step2DeniedEgress"
                    Method = "Fulfilment.notifyPartner"
                    Arguments =
                        Map.ofList [
                            "reservationId", ValueExpr.Literal(JStr "RES-1")
                            "chargeId", ValueExpr.Literal(JStr "CHG-1")
                        ]
                }
            ]
            Outputs = []
        }

        let noRemoteEgressPolicy = {
            permissivePolicy () with
                Egress = EgressPolicy.denyNonLocal
        }

        match
            now (ProgramExecutor.execute vocab countingInvoker (baseExecutionContext noRemoteEgressPolicy) egressPlan)
        with
        | PlanOutcome.Refused(PlanRefusal.PolicyDenied(stepId, methodName, _, _)) ->
            equal expect "step 1 never ran when step 2 hit Egress Deny" 0 invocations.Value
            equal expect "denied step id" "step2DeniedEgress" stepId
            equal expect "denied method name" "Fulfilment.notifyPartner" methodName
        | other -> expect $"expected PolicyDenied on egress, got {other}" false

        // Author.Party ("partner-loyalty") lowered ProgramAuthor hits ForeignParty ceiling Deny before step 1 runs
        let foreignDeniedPolicy = {
            permissivePolicy () with
                PrincipalCeilings = [
                    {
                        PrincipalType = "ForeignParty"
                        PrincipalId = Some "partner-loyalty"
                        Ceiling = EffectCeiling.Bounded []
                        RequireApprovalClasses = []
                    }
                ]
        }

        let partyPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-1") ]
                }
                PlanStep.Call {
                    StepId = "s2Foreign"
                    Method = "Orders.getTier"
                    Arguments = Map.ofList [ "customerId", ValueExpr.Hole("s1", [ "customerId" ]) ]
                }
            ]
            Outputs = []
        }

        match
            now (ProgramExecutor.execute vocab countingInvoker (baseExecutionContext foreignDeniedPolicy) partyPlan)
        with
        | PlanOutcome.Refused(PlanRefusal.PolicyDenied(stepId, methodName, _, _)) ->
            equal expect "step 1 never ran when step 2 ForeignParty author ceiling hit Deny" 0 invocations.Value
            equal expect "denied foreign-author step" "s2Foreign" stepId
            equal expect "denied foreign-author method" "Orders.getTier" methodName
        | other -> expect $"expected PolicyDenied on ForeignParty ceiling, got {other}" false

    // (d) Single atomic ApprovalGrant admission across multi-mutation plans (and refusal of tampered digests / worker keys)
    case
        "(d) pauses once on multi-mutation plan, admits all gated leaves under one ApprovalGrant, and refuses tampered digests or worker keys"
    <| fun expect ->
        let vocab = projectFixture ()
        let executedCalls = ResizeArray<string>()

        let invoker =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Orders.getOrder",
                    (fun _ ->
                        executedCalls.Add "Orders.getOrder"

                        async.Return(
                            Ok(
                                Some(
                                    JObj [
                                        "customerId", JStr "CUST-1"
                                        "internalSecretNote", JStr "SECRET"
                                        "quantity", JInt 2
                                        "sku", JStr "SKU-1"
                                    ]
                                )
                            )
                        ))
                    "Fulfilment.reserve",
                    (fun _ ->
                        executedCalls.Add "Fulfilment.reserve"
                        async.Return(Ok(Some(JObj [ "confirmedQty", JInt 2; "reservationId", JStr "RES-10" ]))))
                    "Fulfilment.charge",
                    (fun _ ->
                        executedCalls.Add "Fulfilment.charge"
                        async.Return(Ok(Some(JObj [ "chargeId", JStr "CHG-10"; "chargedCents", JInt 900 ]))))
                    "Fulfilment.notifyPartner",
                    (fun _ ->
                        executedCalls.Add "Fulfilment.notifyPartner"
                        async.Return(Ok None))
                ]
            )

        let makeMultiMutationPlan (chargeAmount: int) : RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1Read"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-10") ]
                }
                PlanStep.Call {
                    StepId = "s2Reserve"
                    Method = "Fulfilment.reserve"
                    Arguments =
                        Map.ofList [
                            "sku", ValueExpr.Hole("s1Read", [ "sku" ])
                            "qty", ValueExpr.Hole("s1Read", [ "quantity" ])
                        ]
                }
                PlanStep.Call {
                    StepId = "s3Charge"
                    Method = "Fulfilment.charge"
                    Arguments =
                        Map.ofList [
                            "customerId", ValueExpr.Hole("s1Read", [ "customerId" ])
                            "amountCents", ValueExpr.Literal(JInt chargeAmount)
                            "reservationId", ValueExpr.Hole("s2Reserve", [ "reservationId" ])
                        ]
                }
                PlanStep.Call {
                    StepId = "s4Notify"
                    Method = "Fulfilment.notifyPartner"
                    Arguments =
                        Map.ofList [
                            "reservationId", ValueExpr.Hole("s2Reserve", [ "reservationId" ])
                            "chargeId", ValueExpr.Hole("s3Charge", [ "chargeId" ])
                        ]
                }
            ]
            Outputs = [
                "chargeId", ValueExpr.Hole("s3Charge", [ "chargeId" ])
                "reservationId", ValueExpr.Hole("s2Reserve", [ "reservationId" ])
            ]
        }

        let plan = makeMultiMutationPlan 900
        let gatedCtx = baseExecutionContext (approvalGatedMutationsPolicy ())

        // 1. Without a grant: pauses ONCE with a single planDigest covering all 3 gated steps, executing 0 calls
        let pausedOutcome = now (ProgramExecutor.execute vocab invoker gatedCtx plan)

        match pausedOutcome with
        | PlanOutcome.NeedsApproval paused ->
            let planDigest = paused.PlanDigest
            let policyHash = paused.PolicyHash
            let gatedSteps = paused.GatedSteps
            equal expect "zero calls ran when NeedsApproval paused" [] (List.ofSeq executedCalls)
            equal expect "paused ConsumedGrantNonce is None" None paused.ConsumedGrantNonce
            equal expect "paused UpdatedCounters unchanged" Map.empty paused.UpdatedCounters

            equal
                expect
                "all 3 gated mutation/egress steps named in one pause"
                [ "s2Reserve"; "s3Charge"; "s4Notify" ]
                gatedSteps

            expect "planDigest is sha256:" (planDigest.StartsWith "sha256:")

            // 2. Worker-role key signing the exact planDigest is refused with ForbiddenKeyRole before step 1 runs
            let workerGrant =
                signGrant "worker-key-1" [| 33uy .. 64uy |] planDigest policyHash "rpc.plan.execute" "nonce-worker-1"

            let workerCtx = {
                gatedCtx with
                    Grant = Some(workerGrant, grantContext Set.empty (fun _ -> Some approverEntity))
            }

            match now (ProgramExecutor.execute vocab invoker workerCtx plan) with
            | PlanOutcome.Refused(PlanRefusal.GrantRefused(reason, _)) ->
                equal expect "worker key refused as ForbiddenKeyRole" GrantRefusalReason.ForbiddenKeyRole reason
                equal expect "zero calls ran on worker-signed grant" [] (List.ofSeq executedCalls)
            | other -> expect $"expected GrantRefused(ForbiddenKeyRole), got {other}" false

            // 3. Valid Approver-role grant signed for planDigest, presented against a TAMPERED plan (amount 900 -> 9900)
            let validGrant =
                signGrant "approver-key-1" [| 1uy .. 32uy |] planDigest policyHash "rpc.plan.execute" "nonce-approver-1"

            let tamperedPlan = makeMultiMutationPlan 9900

            let validGrantCtx = {
                gatedCtx with
                    Grant = Some(validGrant, grantContext Set.empty (fun _ -> Some approverEntity))
            }

            match now (ProgramExecutor.execute vocab invoker validGrantCtx tamperedPlan) with
            | PlanOutcome.Refused(PlanRefusal.GrantRefused(reason, _)) ->
                equal
                    expect
                    "tampered plan refused with RequestDigestMismatch"
                    GrantRefusalReason.RequestDigestMismatch
                    reason

                equal expect "zero calls ran on tampered plan" [] (List.ofSeq executedCalls)
            | other -> expect $"expected GrantRefused(RequestDigestMismatch), got {other}" false

            // 4. Replayed nonce refused with NonceReplayed before step 1 runs
            let replayedCtx = {
                gatedCtx with
                    Grant =
                        Some(
                            validGrant,
                            grantContext (Set.ofList [ "nonce-approver-1" ]) (fun _ -> Some approverEntity)
                        )
            }

            match now (ProgramExecutor.execute vocab invoker replayedCtx plan) with
            | PlanOutcome.Refused(PlanRefusal.GrantRefused(reason, _)) ->
                equal expect "replayed nonce refused" GrantRefusalReason.NonceReplayed reason
                equal expect "zero calls ran on replayed grant" [] (List.ofSeq executedCalls)
            | other -> expect $"expected GrantRefused(NonceReplayed), got {other}" false

            // 5. Self-approval refused before step 1 runs
            let selfApprovedCtx = {
                gatedCtx with
                    Grant = Some(validGrant, grantContext Set.empty (fun _ -> Some principal))
            }

            match now (ProgramExecutor.execute vocab invoker selfApprovedCtx plan) with
            | PlanOutcome.Refused(PlanRefusal.SelfApprovalRefused(approver, _)) ->
                equal expect "self-approving principal named" principal approver
                equal expect "zero calls ran on self-approval" [] (List.ofSeq executedCalls)
            | other -> expect $"expected SelfApprovalRefused, got {other}" false

            // 6. Single valid Approver-signed grant admits ALL 3 gated mutation/egress steps atomically in one turn
            match now (ProgramExecutor.execute vocab invoker validGrantCtx plan) with
            | PlanOutcome.Settled settled ->
                equal
                    expect
                    "all 4 steps (read + 3 gated mutations/egress) executed in one turn under one grant"
                    [
                        "Orders.getOrder"
                        "Fulfilment.reserve"
                        "Fulfilment.charge"
                        "Fulfilment.notifyPartner"
                    ]
                    (List.ofSeq executedCalls)

                equal expect "settled planDigest matches co-signed digest" planDigest settled.PlanDigest

                equal
                    expect
                    "settled ConsumedGrantNonce reports spent grant"
                    (Some "nonce-approver-1")
                    settled.ConsumedGrantNonce

                equal
                    expect
                    "settled output"
                    (JObj [ "chargeId", JStr "CHG-10"; "reservationId", JStr "RES-10" ])
                    settled.Output
            | other -> expect $"expected Settled under valid single ApprovalGrant, got {other}" false
        | other -> expect $"expected NeedsApproval pause without grant, got {other}" false

    // (e) Reverse-order saga compensation on mid-plan fault
    case "(e) compensates only the committed WritesHost prefix in strict reverse order on mid-plan fault"
    <| fun expect ->
        let vocab = projectFixture ()
        let callHistory = ResizeArray<string * string>()

        let invoker =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Orders.getOrder",
                    (fun args ->
                        callHistory.Add("Orders.getOrder", Canonical.write Rendering.CrossHost args)

                        async.Return(
                            Ok(
                                Some(
                                    JObj [
                                        "customerId", JStr "CUST-55"
                                        "internalSecretNote", JStr "INTERNAL"
                                        "quantity", JInt 4
                                        "sku", JStr "SKU-GEAR"
                                    ]
                                )
                            )
                        ))
                    "Fulfilment.reserve",
                    (fun args ->
                        callHistory.Add("Fulfilment.reserve", Canonical.write Rendering.CrossHost args)
                        async.Return(Ok(Some(JObj [ "confirmedQty", JInt 4; "reservationId", JStr "RES-55" ]))))
                    "Fulfilment.charge",
                    (fun args ->
                        callHistory.Add("Fulfilment.charge", Canonical.write Rendering.CrossHost args)
                        async.Return(Ok(Some(JObj [ "chargeId", JStr "CHG-55"; "chargedCents", JInt 1800 ]))))
                    "Fulfilment.notifyPartner",
                    (fun args ->
                        callHistory.Add("Fulfilment.notifyPartner", Canonical.write Rendering.CrossHost args)
                        async.Return(Error(CallError.Transport("partner webhook unreachable", None))))
                    "Fulfilment.refund",
                    (fun args ->
                        callHistory.Add("Fulfilment.refund", Canonical.write Rendering.CrossHost args)
                        async.Return(Ok None))
                    "Fulfilment.release",
                    (fun args ->
                        callHistory.Add("Fulfilment.release", Canonical.write Rendering.CrossHost args)
                        async.Return(Ok None))
                ]
            )

        let sagaPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "step1Read"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-55") ]
                }
                PlanStep.Call {
                    StepId = "step2Reserve"
                    Method = "Fulfilment.reserve"
                    Arguments =
                        Map.ofList [
                            "sku", ValueExpr.Hole("step1Read", [ "sku" ])
                            "qty", ValueExpr.Hole("step1Read", [ "quantity" ])
                        ]
                }
                PlanStep.Call {
                    StepId = "step3Charge"
                    Method = "Fulfilment.charge"
                    Arguments =
                        Map.ofList [
                            "customerId", ValueExpr.Hole("step1Read", [ "customerId" ])
                            "amountCents", ValueExpr.Literal(JInt 1800)
                            "reservationId", ValueExpr.Hole("step2Reserve", [ "reservationId" ])
                        ]
                }
                PlanStep.Call {
                    StepId = "step4FaultingWebhook"
                    Method = "Fulfilment.notifyPartner"
                    Arguments =
                        Map.ofList [
                            "reservationId", ValueExpr.Hole("step2Reserve", [ "reservationId" ])
                            "chargeId", ValueExpr.Hole("step3Charge", [ "chargeId" ])
                        ]
                }
                PlanStep.Call {
                    StepId = "step5UnreachedReserve"
                    Method = "Fulfilment.reserve"
                    Arguments =
                        Map.ofList [ "sku", ValueExpr.Literal(JStr "SKU-NEVER"); "qty", ValueExpr.Literal(JInt 1) ]
                }
            ]
            Outputs = [ "chargeId", ValueExpr.Hole("step3Charge", [ "chargeId" ]) ]
        }

        match now (ProgramExecutor.execute vocab invoker (baseExecutionContext (permissivePolicy ())) sagaPlan) with
        | PlanOutcome.Faulted faulted ->
            equal expect "failed step id" "step4FaultingWebhook" faulted.FailedStepId
            equal expect "failed method" "Fulfilment.notifyPartner" faulted.FailedMethod

            equal
                expect
                "completed prefix before fault"
                [ "step1Read"; "step2Reserve"; "step3Charge" ]
                faulted.ExecutedSteps

            equal
                expect
                "reverse-order compensation receipts (step3Charge refunded first, then step2Reserve released)"
                [
                    {
                        ForStepId = "step3Charge"
                        CompensatingMethod = "Fulfilment.refund"
                        Outcome = Ok()
                    }
                    {
                        ForStepId = "step2Reserve"
                        CompensatingMethod = "Fulfilment.release"
                        Outcome = Ok()
                    }
                ]
                faulted.Compensations

            equal
                expect
                "exact RPC call sequence: forward prefix -> faulting step -> reverse compensations, step 5 never called"
                [
                    "Orders.getOrder", """{"orderId":"ORD-55"}"""
                    "Fulfilment.reserve", """{"qty":4,"sku":"SKU-GEAR"}"""
                    "Fulfilment.charge", """{"amountCents":1800,"customerId":"CUST-55","reservationId":"RES-55"}"""
                    "Fulfilment.notifyPartner", """{"chargeId":"CHG-55","reservationId":"RES-55"}"""
                    "Fulfilment.refund", """{"amountCents":1800,"chargeId":"CHG-55"}"""
                    "Fulfilment.release", """{"reason":"mid-plan-rollback","reservationId":"RES-55"}"""
                ]
                (List.ofSeq callHistory)
        | other -> expect $"expected Faulted outcome with reverse-order compensations, got {other}" false

    case
        "(f) statically refuses forward hole references and hole type mismatches, and dynamically compensates when a hole-resolved value breaches a policy clause"
    <| fun expect ->
        let vocab = projectFixture ()

        // 1. Forward hole reference refused statically before step 1
        let forwardHolePlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1"
                    Method = "Orders.getPrice"
                    Arguments = Map.ofList [ "sku", ValueExpr.Hole("s2Future", [ "sku" ]) ]
                }
                PlanStep.Call {
                    StepId = "s2Future"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-1") ]
                }
            ]
            Outputs = []
        }

        match PlanGate.validate vocab forwardHolePlan with
        | Error faults ->
            expect
                "forward hole reference produces UnboundHoleStep"
                (List.contains (PlanValidationFault.UnboundHoleStep("s1", "s2Future")) faults)
        | Ok _ -> expect "expected UnboundHoleStep on forward hole" false

        // 2. Static IDL type mismatch on hole (string field `sku` bound to `int` argument `qty`)
        let mismatchedHolePlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-1") ]
                }
                PlanStep.Call {
                    StepId = "s2"
                    Method = "Fulfilment.reserve"
                    Arguments =
                        Map.ofList [
                            "sku", ValueExpr.Hole("s1", [ "sku" ])
                            "qty", ValueExpr.Hole("s1", [ "sku" ])
                        ]
                }
            ]
            Outputs = []
        }

        match PlanGate.validate vocab mismatchedHolePlan with
        | Error faults ->
            expect
                "type-mismatched hole produces HoleTypeMismatch"
                (faults
                 |> List.exists (function
                     | PlanValidationFault.HoleTypeMismatch("s2", "qty", "s1", _) -> true
                     | _ -> false))
        | Ok _ -> expect "expected HoleTypeMismatch when binding string field to int argument" false

        // 3. Dynamic hole-resolved policy clause breach (`AtMost("qty", 5L)` when step 1 returns `quantity = 20`)
        //    blocks the step unsent and compensates any already-committed mutation before it.
        let calls = ResizeArray<string>()

        let invoker =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Fulfilment.reserve",
                    (fun _ ->
                        calls.Add "Fulfilment.reserve"
                        async.Return(Ok(Some(JObj [ "confirmedQty", JInt 1; "reservationId", JStr "RES-EARLY" ]))))
                    "Orders.getOrder",
                    (fun _ ->
                        calls.Add "Orders.getOrder"

                        async.Return(
                            Ok(
                                Some(
                                    JObj [
                                        "customerId", JStr "CUST-9"
                                        "internalSecretNote", JStr "NONE"
                                        "quantity", JInt 20
                                        "sku", JStr "SKU-OVER"
                                    ]
                                )
                            )
                        ))
                    "Fulfilment.release",
                    (fun _ ->
                        calls.Add "Fulfilment.release"
                        async.Return(Ok None))
                ]
            )

        let cappedReservePolicy = {
            permissivePolicy () with
                Actions =
                    (permissivePolicy ()).Actions
                    |> List.map (fun ap ->
                        if ap.ActionId = "Fulfilment.reserve" then
                            {
                                ap with
                                    Clauses = [ PolicyClause.AtMost("qty", 5L) ]
                            }
                        else
                            ap)
        }

        let dynamicPolicyPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "earlyReserve"
                    Method = "Fulfilment.reserve"
                    Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "SKU-OK"); "qty", ValueExpr.Literal(JInt 1) ]
                }
                PlanStep.Call {
                    StepId = "readOverLimitOrder"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-BIG") ]
                }
                PlanStep.Call {
                    StepId = "secondReserveBlocked"
                    Method = "Fulfilment.reserve"
                    Arguments =
                        Map.ofList [
                            "sku", ValueExpr.Hole("readOverLimitOrder", [ "sku" ])
                            "qty", ValueExpr.Hole("readOverLimitOrder", [ "quantity" ])
                        ]
                }
            ]
            Outputs = []
        }

        match
            now (ProgramExecutor.execute vocab invoker (baseExecutionContext cappedReservePolicy) dynamicPolicyPlan)
        with
        | PlanOutcome.Faulted faulted ->
            equal expect "blocked at secondReserveBlocked" "secondReserveBlocked" faulted.FailedStepId

            expect
                "failure is DynamicPolicyDenied"
                (match faulted.Failure with
                 | StepFailure.DynamicPolicyDenied _ -> true
                 | _ -> false)

            // secondReserveBlocked was NEVER sent over RpcInvoker, and earlyReserve was compensated!
            equal
                expect
                "calls sent: earlyReserve, readOverLimitOrder, then compensating Fulfilment.release"
                [ "Fulfilment.reserve"; "Orders.getOrder"; "Fulfilment.release" ]
                (List.ofSeq calls)
        | other -> expect $"expected Faulted(DynamicPolicyDenied) with compensation, got {other}" false

    // (g) Transitive data-hole and Choose-condition provenance taint propagation (ForeignParty + Agent + self-approval + EffectRegistry)
    case
        "(g) propagates ForeignParty and AnswerTrust.Agent taint across data holes and Choose conditions into policy ceilings, EffectRegistry, and self-approval checks"
    <| fun expect ->
        let agentFlagContractJson =
            """{
  "version": 1,
  "kinds": [],
  "unions": [],
  "enums": [],
  "nodeFields": [],
  "defaults": [],
  "records": [
    {
      "name": "DecisionFlag",
      "fields": [
        { "name": "shouldAct", "type": { "$type": "bool" }, "optionality": { "$type": "required" } }
      ]
    }
  ],
  "contracts": [
    {
      "name": "Planner",
      "methods": [
        {
          "id": "decide",
          "arguments": [
            { "name": "orderId", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "DecisionFlag" },
          "authority": [ "planner.decide" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "readsHost" },
          "idempotent": true,
          "serves": [ 1 ]
        }
      ]
    }
  ]
}"""

        let plannerDoc =
            match ContractDocument.read agentFlagContractJson with
            | Ok d -> d
            | Error e -> failwithf "planner contract failed to parse: %A" e

        let cfg = {
            defaultProjectionConfig () with
                ContractTrust = Map.ofList [ "Planner", AnswerTrust.Agent("planner-model", "2", "agent-7") ]
        }

        let vocab =
            match ProgramProjector.projectWith cfg [ commerceDocument (); plannerDoc ] with
            | Ok v -> v
            | Error e -> failwithf "expected clean projection with Planner contract, got: %A" e

        let basePol = {
            permissivePolicy () with
                Actions =
                    (permissivePolicy ()).Actions
                    @ [
                        {
                            ActionId = "Planner.decide"
                            Classes = []
                            RequireApproval = false
                            Clauses = []
                        }
                    ]
        }

        let calls = ref 0

        let neverCalledInvoker: RpcInvoker =
            fun _ _ ->
                calls.Value <- calls.Value + 1
                async.Return(Error(CallError.Rejected(Category.System, "must not execute")))

        // 1. Data-hole taint laundering blocked: ForeignParty (`Orders.getTier`) output hole flows into FirstParty `Fulfilment.reserve`
        let foreignNoMutatePolicy = {
            basePol with
                PrincipalCeilings = [
                    {
                        PrincipalType = "ForeignParty"
                        PrincipalId = Some "partner-loyalty"
                        Ceiling = EffectCeiling.Bounded [ "loyalty.read"; "rpc:party-author"; "rpc:reads-host" ]
                        RequireApprovalClasses = []
                    }
                ]
        }

        let dataTaintedPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1ForeignTier"
                    Method = "Orders.getTier"
                    Arguments = Map.ofList [ "customerId", ValueExpr.Literal(JStr "CUST-1") ]
                }
                PlanStep.Call {
                    StepId = "s2TaintedReserve"
                    Method = "Fulfilment.reserve"
                    Arguments =
                        Map.ofList [
                            "sku", ValueExpr.Literal(JStr "SKU-1")
                            "qty", ValueExpr.Hole("s1ForeignTier", [ "discountPercent" ])
                        ]
                }
            ]
            Outputs = []
        }

        match
            now (
                ProgramExecutor.execute
                    vocab
                    neverCalledInvoker
                    (baseExecutionContext foreignNoMutatePolicy)
                    dataTaintedPlan
            )
        with
        | PlanOutcome.Refused(PlanRefusal.PolicyDenied(stepId, methodName, _, _)) ->
            equal expect "zero calls ran when ForeignParty data-hole tainted FirstParty mutation" 0 calls.Value
            equal expect "denied downstream FirstParty step id" "s2TaintedReserve" stepId
            equal expect "denied downstream FirstParty method" "Fulfilment.reserve" methodName
        | other -> expect $"expected PolicyDenied on ForeignParty-tainted downstream mutation, got {other}" false

        // 2. EffectRegistry + lowered PlanAction.Invoke / RpcEffect.ProgramAuthors also enforce transitive taint
        match ProgramProjector.lowerPlanAction vocab dataTaintedPlan with
        | Error faults -> expect $"expected valid plan lowering, got {faults}" false
        | Ok(PlanAction.Sequence actions) ->
            let taintedInvokeAuthors =
                actions
                |> List.choose (function
                    | PlanAction.Invoke(inv, _, authors) when inv.StepId = "s2TaintedReserve" -> Some authors
                    | _ -> None)

            equal
                expect
                "lowered PlanAction.Invoke carries transitive ForeignParty author"
                [
                    [
                        {
                            EntityType = "ForeignParty"
                            Id = "partner-loyalty"
                        }
                    ]
                ]
                taintedInvokeAuthors

            let performed = ResizeArray<string>()

            let reg =
                ProgramProjector.effectRegistry vocab foreignNoMutatePolicy principal resource (fun eff ->
                    performed.Add eff.StepId)

            let taintedEffect: RpcEffect = {
                StepId = "s2TaintedReserve"
                Method = "Fulfilment.reserve"
                EffectKind = "fuaran.rpc/Fulfilment.reserve"
                Destination = Some "local"
                CanonicalArguments = """{"qty":5,"sku":"SKU-1"}"""
                ProgramAuthors = [
                    {
                        EntityType = "ForeignParty"
                        Id = "partner-loyalty"
                    }
                ]
            }

            let encodedEff = vocab.Witness.Dispatch.Effect.Encode taintedEffect

            match Canonical.read encodedEff |> Result.mapError DecodeError.render with
            | Error err -> expect $"failed to parse encoded RpcEffect: {err}" false
            | Ok effJson ->
                equal
                    expect
                    "EffectWitness round-trips ProgramAuthors"
                    (Ok taintedEffect)
                    (vocab.Witness.Dispatch.Effect.Decode effJson)

            let gateDecision =
                reg.PrimaryGate.Decide (Some 1_500L) taintedEffect.EffectKind taintedEffect

            expect
                "EffectRegistry primary gate denies ForeignParty-tainted FirstParty mutation"
                (match gateDecision with
                 | PolicyDecision.Deny _ -> true
                 | _ -> false)
        | Ok other -> expect $"expected Sequence PlanAction, got {other}" false

        // 3. Choose-condition control-flow taint (`AnswerTrust.Agent`) + multi-author (`Agent` + `ForeignParty`) self-approval refusal
        let agentNoEgressPolicy = {
            basePol with
                PrincipalCeilings = [
                    {
                        PrincipalType = "Agent"
                        PrincipalId = None
                        Ceiling =
                            EffectCeiling.Bounded [
                                "planner.decide"
                                "loyalty.read"
                                "inventory.write"
                                "rpc:party-author"
                                "rpc:reads-host"
                                "rpc:mutates-host"
                            ]
                        RequireApprovalClasses = [ "rpc:mutates-host" ]
                    }
                ]
        }

        let chooseEgressPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1AgentDecide"
                    Method = "Planner.decide"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-9") ]
                }
                PlanStep.Choose(
                    ValueExpr.Hole("s1AgentDecide", [ "shouldAct" ]),
                    [
                        PlanStep.Call {
                            StepId = "s2BranchEgress"
                            Method = "Fulfilment.notifyPartner"
                            Arguments =
                                Map.ofList [
                                    "reservationId", ValueExpr.Literal(JStr "RES-9")
                                    "chargeId", ValueExpr.Literal(JStr "CHG-9")
                                ]
                        }
                    ],
                    []
                )
            ]
            Outputs = []
        }

        match
            now (
                ProgramExecutor.execute
                    vocab
                    neverCalledInvoker
                    (baseExecutionContext agentNoEgressPolicy)
                    chooseEgressPlan
            )
        with
        | PlanOutcome.Refused(PlanRefusal.PolicyDenied(stepId, methodName, _, _)) ->
            equal expect "Choose-controlled FirstParty egress step denied by Agent ceiling" "s2BranchEgress" stepId
            equal expect "denied method inside Choose" "Fulfilment.notifyPartner" methodName
        | other -> expect $"expected PolicyDenied on Agent-steered Choose egress, got {other}" false

        // Multi-author taint: Choose steered by Agent (`Planner.decide`) AND consuming data hole from ForeignParty (`Orders.getTier`)
        let multiTaintApprovalPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1Agent"
                    Method = "Planner.decide"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-9") ]
                }
                PlanStep.Call {
                    StepId = "s2Party"
                    Method = "Orders.getTier"
                    Arguments = Map.ofList [ "customerId", ValueExpr.Literal(JStr "CUST-9") ]
                }
                PlanStep.Choose(
                    ValueExpr.Hole("s1Agent", [ "shouldAct" ]),
                    [
                        PlanStep.Call {
                            StepId = "s3Reserve"
                            Method = "Fulfilment.reserve"
                            Arguments =
                                Map.ofList [
                                    "sku", ValueExpr.Literal(JStr "SKU-9")
                                    "qty", ValueExpr.Hole("s2Party", [ "discountPercent" ])
                                ]
                        }
                    ],
                    []
                )
            ]
            Outputs = []
        }

        let liveInvoker =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Planner.decide", (fun _ -> async.Return(Ok(Some(JObj [ "shouldAct", JBool true ]))))
                    "Orders.getTier",
                    (fun _ -> async.Return(Ok(Some(JObj [ "discountPercent", JInt 10; "tier", JStr "gold" ]))))
                    "Fulfilment.reserve",
                    (fun _ -> async.Return(Ok(Some(JObj [ "confirmedQty", JInt 10; "reservationId", JStr "RES-99" ]))))
                ]
            )

        match
            now (
                ProgramExecutor.execute
                    vocab
                    liveInvoker
                    (baseExecutionContext agentNoEgressPolicy)
                    multiTaintApprovalPlan
            )
        with
        | PlanOutcome.NeedsApproval paused ->
            equal
                expect
                "Choose-steered FirstParty mutation requires approval due to Agent taint"
                [ "s3Reserve" ]
                paused.GatedSteps

            let agentEntity: EntityRef = {
                EntityType = "Agent"
                Id = "planner-model:2:agent-7"
            }

            let partyEntity: EntityRef = {
                EntityType = "ForeignParty"
                Id = "partner-loyalty"
            }

            let grant =
                signGrant
                    "approver-key-1"
                    [| 1uy .. 32uy |]
                    paused.PlanDigest
                    paused.PolicyHash
                    "rpc.plan.execute"
                    "nonce-multi-taint-1"

            // Self-approval by upstream Agent refused
            let agentApproverCtx = {
                baseExecutionContext agentNoEgressPolicy with
                    Grant = Some(grant, grantContext Set.empty (fun _ -> Some agentEntity))
            }

            match now (ProgramExecutor.execute vocab liveInvoker agentApproverCtx multiTaintApprovalPlan) with
            | PlanOutcome.Refused(PlanRefusal.SelfApprovalRefused(approver, _)) ->
                equal expect "Agent self-approval refused" agentEntity approver
            | other -> expect $"expected SelfApprovalRefused for Agent approver, got {other}" false

            // Self-approval by upstream ForeignParty refused
            let partyApproverCtx = {
                baseExecutionContext agentNoEgressPolicy with
                    Grant = Some(grant, grantContext Set.empty (fun _ -> Some partyEntity))
            }

            match now (ProgramExecutor.execute vocab liveInvoker partyApproverCtx multiTaintApprovalPlan) with
            | PlanOutcome.Refused(PlanRefusal.SelfApprovalRefused(approver, _)) ->
                equal expect "ForeignParty self-approval refused" partyEntity approver
            | other -> expect $"expected SelfApprovalRefused for ForeignParty approver, got {other}" false

            // Independent human approver admitted
            let humanApproverCtx = {
                baseExecutionContext agentNoEgressPolicy with
                    Grant = Some(grant, grantContext Set.empty (fun _ -> Some approverEntity))
            }

            match now (ProgramExecutor.execute vocab liveInvoker humanApproverCtx multiTaintApprovalPlan) with
            | PlanOutcome.Settled settled ->
                equal
                    expect
                    "executed multi-taint steps under human grant"
                    [ "s1Agent"; "s2Party"; "s3Reserve" ]
                    settled.ExecutedSteps

                equal expect "ConsumedGrantNonce recorded" (Some "nonce-multi-taint-1") settled.ConsumedGrantNonce
            | other -> expect $"expected Settled under independent human grant, got {other}" false
        | other -> expect $"expected NeedsApproval pause on Agent-tainted Choose branch, got {other}" false

    // (h) Exact (IdlType, ArgumentConstraint) literal validation and directional optionality subtyping
    case
        "(h) validates ValueExpr.Literal and CompensationValue.Literal against exact (IdlType, ArgumentConstraint) rules and enforces directional optionality subtyping"
    <| fun expect ->
        let optContractJson =
            """{
  "version": 1,
  "kinds": [],
  "enums": [],
  "nodeFields": [],
  "defaults": [],
  "unions": [
    {
      "name": "Option",
      "params": [ "T" ],
      "cases": [
        { "tag": "Some", "fields": [ { "name": "value", "type": { "$type": "var", "name": "T" }, "optionality": { "$type": "required" } } ] },
        { "tag": "None", "fields": [] }
      ]
    }
  ],
  "records": [
    {
      "name": "Profile",
      "fields": [
        { "name": "handle", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
        { "name": "nickname", "type": { "$type": "str" }, "optionality": { "$type": "optional" } },
        { "name": "taggedBio", "type": { "$type": "union", "name": "Option", "args": [ { "$type": "str" } ] }, "optionality": { "$type": "required" } },
        { "name": "optFlag", "type": { "$type": "bool" }, "optionality": { "$type": "optional" } }
      ]
    }
  ],
  "contracts": [
    {
      "name": "Accounts",
      "methods": [
        {
          "id": "getProfile",
          "arguments": [
            {
              "name": "userId",
              "type": { "$type": "str" },
              "optionality": { "$type": "required" },
              "constraint": { "$type": "lengthBetween", "min": 2, "max": 8 }
            }
          ],
          "result": { "$type": "record", "name": "Profile" },
          "authority": [ "accounts.read" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "readsHost" },
          "idempotent": true,
          "serves": [ 1 ]
        },
        {
          "id": "requireLabel",
          "arguments": [
            { "name": "label", "type": { "$type": "str" }, "optionality": { "$type": "required" } },
            {
              "name": "ratio",
              "type": { "$type": "float" },
              "optionality": { "$type": "required" },
              "constraint": { "$type": "floatBetween", "min": 0.0, "max": 1.0 }
            }
          ],
          "result": { "$type": "str" },
          "authority": [ "accounts.write" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "idempotent": false,
          "serves": [ 1 ]
        },
        {
          "id": "acceptOptional",
          "arguments": [
            { "name": "optWire", "type": { "$type": "str" }, "optionality": { "$type": "optional" } },
            { "name": "optTagged", "type": { "$type": "union", "name": "Option", "args": [ { "$type": "str" } ] }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "str" },
          "authority": [ "accounts.read" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "readsHost" },
          "idempotent": true,
          "serves": [ 1 ]
        },
        {
          "id": "undoConstrained",
          "arguments": [
            {
              "name": "code",
              "type": { "$type": "int" },
              "optionality": { "$type": "required" },
              "constraint": { "$type": "intBetween", "min": 10, "max": 20 }
            },
            { "name": "note", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "nothing" },
          "authority": [ "accounts.write" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "idempotent": true,
          "serves": [ 1 ]
        }
      ]
    }
  ]
}"""

        let optDoc =
            match ContractDocument.read optContractJson with
            | Ok d -> d
            | Error e -> failwithf "optContractJson failed to parse: %A" e

        // 1. Out-of-constraint CompensationValue.Literal (`code = 5` outside `IntBetween(10, 20)`) refused at projection
        let badLiteralCompCfg = {
            ProjectionConfig.defaults with
                Annotations =
                    Map.ofList [
                        "Accounts.requireLabel",
                        {
                            MethodAnnotation.empty with
                                Compensation =
                                    Some {
                                        CompensatingMethod = "Accounts.undoConstrained"
                                        Arguments =
                                            Map.ofList [
                                                "code", CompensationValue.Literal(JInt 5)
                                                "note", CompensationValue.Literal(JStr "rollback")
                                            ]
                                    }
                        }
                    ]
        }

        match ProgramProjector.projectWith badLiteralCompCfg [ optDoc ] with
        | Error(ProjectionFault.InvalidCompensationBinding("Accounts.requireLabel", "Accounts.undoConstrained", _)) ->
            ()
        | other ->
            expect $"expected InvalidCompensationBinding on out-of-range CompensationValue.Literal, got {other}" false

        // 2. Option<T> -> T compensation binding refused at projection (`Profile.nickname` optional -> `undoConstrained.note` required)
        let optToReqCompDocJson =
            optContractJson.Replace(
                """          "id": "requireLabel",""",
                """          "id": "createProfile",
          "arguments": [ { "name": "userId", "type": { "$type": "str" }, "optionality": { "$type": "optional" } } ],
          "result": { "$type": "record", "name": "Profile" },
          "authority": [ "accounts.write" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "idempotent": false,
          "serves": [ 1 ]
        },
        {
          "id": "requireLabel","""
            )

        let optToReqDoc =
            match ContractDocument.read optToReqCompDocJson with
            | Ok d -> d
            | Error e -> failwithf "optToReqCompDocJson failed: %A" e

        let badOptFromResultCfg = {
            ProjectionConfig.defaults with
                Annotations =
                    Map.ofList [
                        "Accounts.createProfile",
                        {
                            MethodAnnotation.empty with
                                Compensation =
                                    Some {
                                        CompensatingMethod = "Accounts.undoConstrained"
                                        Arguments =
                                            Map.ofList [
                                                "code", CompensationValue.Literal(JInt 15)
                                                "note", CompensationValue.FromResult [ "nickname" ]
                                            ]
                                    }
                        }
                    ]
        }

        match ProgramProjector.projectWith badOptFromResultCfg [ optToReqDoc ] with
        | Error(ProjectionFault.InvalidCompensationBinding("Accounts.createProfile", "Accounts.undoConstrained", _)) ->
            ()
        | other -> expect $"expected InvalidCompensationBinding on FromResult Option<T> -> T, got {other}" false

        let badOptFromArgCfg = {
            ProjectionConfig.defaults with
                Annotations =
                    Map.ofList [
                        "Accounts.createProfile",
                        {
                            MethodAnnotation.empty with
                                Compensation =
                                    Some {
                                        CompensatingMethod = "Accounts.undoConstrained"
                                        Arguments =
                                            Map.ofList [
                                                "code", CompensationValue.Literal(JInt 15)
                                                "note", CompensationValue.FromArgument [ "userId" ]
                                            ]
                                    }
                        }
                    ]
        }

        match ProgramProjector.projectWith badOptFromArgCfg [ optToReqDoc ] with
        | Error(ProjectionFault.InvalidCompensationBinding("Accounts.createProfile", "Accounts.undoConstrained", _)) ->
            ()
        | other -> expect $"expected InvalidCompensationBinding on FromArgument Option<T> -> T, got {other}" false

        // 3. Plan literal constraint violations caught directly even alongside sibling holes or missing required args
        let optVocab =
            match ProgramProjector.project [ optDoc ] with
            | Ok v -> v
            | Error e -> failwithf "optDoc projection failed: %A" e

        let badLiteralsPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1ShortStr"
                    Method = "Accounts.getProfile"
                    Arguments = Map.ofList [ "userId", ValueExpr.Literal(JStr "x") ]
                }
                PlanStep.Call {
                    StepId = "s2BadFloat"
                    Method = "Accounts.requireLabel"
                    Arguments =
                        Map.ofList [
                            "label", ValueExpr.Hole("s1ShortStr", [ "handle" ])
                            "ratio", ValueExpr.Literal(JFloat 1.5)
                        ]
                }
            ]
            Outputs = []
        }

        match PlanGate.validate optVocab badLiteralsPlan with
        | Error faults ->
            expect
                "LengthBetween literal violation reported on s1ShortStr"
                (faults
                 |> List.exists (function
                     | PlanValidationFault.InvalidLiteralArgument("s1ShortStr", "Accounts.getProfile", _) -> true
                     | _ -> false))

            expect
                "FloatBetween literal violation reported on s2BadFloat alongside sibling hole"
                (faults
                 |> List.exists (function
                     | PlanValidationFault.InvalidLiteralArgument("s2BadFloat", "Accounts.requireLabel", _) -> true
                     | _ -> false))
        | Ok _ -> expect "expected InvalidLiteralArgument faults" false

        // 4. Option<T> -> T refused on plan holes (both omitted-member Optional and tagged Option<T> union)
        let badOptToReqPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1"
                    Method = "Accounts.getProfile"
                    Arguments = Map.ofList [ "userId", ValueExpr.Literal(JStr "usr1") ]
                }
                PlanStep.Call {
                    StepId = "s2WireOptToReq"
                    Method = "Accounts.requireLabel"
                    Arguments =
                        Map.ofList [
                            "label", ValueExpr.Hole("s1", [ "nickname" ])
                            "ratio", ValueExpr.Literal(JFloat 0.5)
                        ]
                }
                PlanStep.Call {
                    StepId = "s3UnionOptToReq"
                    Method = "Accounts.requireLabel"
                    Arguments =
                        Map.ofList [
                            "label", ValueExpr.Hole("s1", [ "taggedBio" ])
                            "ratio", ValueExpr.Literal(JFloat 0.5)
                        ]
                }
                PlanStep.Choose(ValueExpr.Hole("s1", [ "optFlag" ]), [], [])
            ]
            Outputs = [ "badOut", ValueExpr.Hole("s1", [ "nickname" ]) ]
        }

        match PlanGate.validate optVocab badOptToReqPlan with
        | Error faults ->
            expect
                "Optionality.Optional -> Required refused as HoleTypeMismatch"
                (faults
                 |> List.exists (function
                     | PlanValidationFault.HoleTypeMismatch("s2WireOptToReq", "label", "s1", _) -> true
                     | _ -> false))

            expect
                "Option<str> union -> Required str refused as HoleTypeMismatch"
                (faults
                 |> List.exists (function
                     | PlanValidationFault.HoleTypeMismatch("s3UnionOptToReq", "label", "s1", _) -> true
                     | _ -> false))

            expect
                "optional boolean Choose condition refused as NonBooleanCondition"
                (faults
                 |> List.exists (function
                     | PlanValidationFault.NonBooleanCondition _ -> true
                     | _ -> false))

            expect
                "optional omitted field projected directly into required output refused"
                (faults
                 |> List.exists (function
                     | PlanValidationFault.InvalidOutputProjection("badOut", _) -> true
                     | _ -> false))
        | Ok _ -> expect "expected Option<T> -> T validation refusals" false

        // 5. Directional T -> Option<T> and Option<T> -> Option<T> admitted and executed end-to-end
        let validDirectionalPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1"
                    Method = "Accounts.getProfile"
                    Arguments = Map.ofList [ "userId", ValueExpr.Literal(JStr "usr1") ]
                }
                // T -> Option<T> on both wire-optional and tagged Option<str>
                PlanStep.Call {
                    StepId = "s2ReqToOpt"
                    Method = "Accounts.acceptOptional"
                    Arguments =
                        Map.ofList [
                            "optWire", ValueExpr.Hole("s1", [ "handle" ])
                            "optTagged", ValueExpr.Hole("s1", [ "handle" ])
                        ]
                }
                // Option<T> -> Option<T> (absent optional field -> omitted wire arg & None union)
                PlanStep.Call {
                    StepId = "s3OptToOpt"
                    Method = "Accounts.acceptOptional"
                    Arguments =
                        Map.ofList [
                            "optWire", ValueExpr.Hole("s1", [ "nickname" ])
                            "optTagged", ValueExpr.Hole("s1", [ "nickname" ])
                        ]
                }
            ]
            Outputs = [
                "first", ValueExpr.Hole("s2ReqToOpt", [])
                "second", ValueExpr.Hole("s3OptToOpt", [])
            ]
        }

        let seenRequests = ResizeArray<string>()

        let optInvoker =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Accounts.getProfile",
                    (fun _ ->
                        // `nickname` omitted on wire!
                        async.Return(
                            Ok(Some(JObj [ "handle", JStr "ada"; "taggedBio", JObj [ "$type", JStr "None" ] ]))
                        ))
                    "Accounts.acceptOptional",
                    (fun req ->
                        let rendered = Canonical.write Rendering.CrossHost req
                        seenRequests.Add rendered
                        async.Return(Ok(Some(JStr rendered))))
                ]
            )

        let openPol: PolicyDocument = {
            FormatVersion = 1
            PolicyId = "opt-open"
            PermitUndeclared = true
            HostCeiling = EffectCeiling.Unbounded
            RequireApprovalClasses = []
            PrincipalCeilings = []
            Egress = {
                AllowAnyOrigin = false
                AllowLocal = true
                AllowNonNetwork = false
                Rules = []
            }
            Actions = []
        }

        match now (ProgramExecutor.execute optVocab optInvoker (baseExecutionContext openPol) validDirectionalPlan) with
        | PlanOutcome.Settled _ ->
            equal
                expect
                "T -> Option<T> wraps Some and Option<T> -> Option<T> maps absent field to omitted/None"
                [
                    """{"optTagged":{"$type":"Some","value":"ada"},"optWire":"ada"}"""
                    """{"optTagged":{"$type":"None"}}"""
                ]
                (List.ofSeq seenRequests)
        | other -> expect $"expected Settled on valid directional optionality plan, got {other}" false

    // (i) WindowCounters advancement on NeedsApproval + pointwise-max Choose + UTF-8 PayloadBytes
    case
        "(i) advances WindowCounters across NeedsApproval leaves, takes pointwise maxima across Choose branches, and counts UTF-8 PayloadBytes"
    <| fun expect ->
        let vocab = projectFixture ()

        // 1. Two NeedsApproval mutations under CountPerWindow(maxCount = 1) must be refused BEFORE step 1 runs
        let approvalWindowPolicy = {
            approvalGatedMutationsPolicy () with
                Actions =
                    (approvalGatedMutationsPolicy ()).Actions
                    |> List.map (fun ap ->
                        if ap.ActionId = "Fulfilment.reserve" then
                            {
                                ap with
                                    Clauses = [ PolicyClause.CountPerWindow("reserve-cap", 1, 60) ]
                            }
                        else
                            ap)
        }

        let twoGatedReservesPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "r1"
                    Method = "Fulfilment.reserve"
                    Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "A"); "qty", ValueExpr.Literal(JInt 1) ]
                }
                PlanStep.Call {
                    StepId = "r2"
                    Method = "Fulfilment.reserve"
                    Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "B"); "qty", ValueExpr.Literal(JInt 1) ]
                }
            ]
            Outputs = []
        }

        match PlanGate.evaluatePolicy vocab (baseExecutionContext approvalWindowPolicy) twoGatedReservesPlan with
        | Error(PlanRefusal.PolicyDenied(stepId, _, guidance, _)) ->
            equal expect "second NeedsApproval reserve breaches simulated CountPerWindow at preflight" "r2" stepId
            equal expect "denial code is count-over-window" "count-over-window" guidance.Code
        | other -> expect $"expected PolicyDenied(count-over-window) across two NeedsApproval steps, got {other}" false

        // 2. Choose branches take pointwise maximum (one call in whenTrue and one in whenFalse under maxCount = 1 + MinDwell = 10 is ALLOWED with max Count = 1)
        let chooseWindowPolicy = {
            permissivePolicy () with
                Actions =
                    (permissivePolicy ()).Actions
                    |> List.map (fun ap ->
                        if ap.ActionId = "Fulfilment.reserve" then
                            {
                                ap with
                                    Clauses = [
                                        PolicyClause.CountPerWindow("reserve-cap", 1, 60)
                                        PolicyClause.MinDwell("reserve-dwell", 10)
                                    ]
                            }
                        else
                            ap)
        }

        let mutuallyExclusiveChoosePlan: RpcPlan = {
            Steps = [
                PlanStep.Choose(
                    ValueExpr.Literal(JBool true),
                    [
                        PlanStep.Call {
                            StepId = "rTrue"
                            Method = "Fulfilment.reserve"
                            Arguments =
                                Map.ofList [ "sku", ValueExpr.Literal(JStr "A"); "qty", ValueExpr.Literal(JInt 1) ]
                        }
                    ],
                    [
                        PlanStep.Call {
                            StepId = "rFalse"
                            Method = "Fulfilment.reserve"
                            Arguments =
                                Map.ofList [ "sku", ValueExpr.Literal(JStr "B"); "qty", ValueExpr.Literal(JInt 1) ]
                        }
                    ]
                )
            ]
            Outputs = []
        }

        match PlanGate.evaluatePolicy vocab (baseExecutionContext chooseWindowPolicy) mutuallyExclusiveChoosePlan with
        | Ok(_, PlanGateVerdict.Allow(_, _, updatedCounters)) ->
            equal expect "pointwise-max Choose counter Count is 1, not 2" 1 updatedCounters.["reserve-cap"].Count
        | other -> expect $"expected Allow with pointwise-max Count = 1 across Choose arms, got {other}" false

        // Adding a sequential reserve AFTER Choose exceeds max(1, 1) + 1 = 2 > 1
        let chooseThenSequentialPlan: RpcPlan = {
            Steps =
                mutuallyExclusiveChoosePlan.Steps
                @ [
                    PlanStep.Call {
                        StepId = "rAfter"
                        Method = "Fulfilment.reserve"
                        Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "C"); "qty", ValueExpr.Literal(JInt 1) ]
                    }
                ]
            Outputs = []
        }

        match PlanGate.evaluatePolicy vocab (baseExecutionContext chooseWindowPolicy) chooseThenSequentialPlan with
        | Error(PlanRefusal.PolicyDenied("rAfter", _, _, _)) -> ()
        | other -> expect $"expected PolicyDenied on rAfter following Choose, got {other}" false

        // 3. UTF-8 PayloadBytes vs UTF-16 String.Length: `{"orderId":"€€€€€🚀"}` is 20 UTF-16 code units but 32 UTF-8 bytes
        let multiByteOrderId = "\u20AC\u20AC\u20AC\u20AC\u20AC\uD83D\uDE80"

        let byteCeiling25Policy = {
            permissivePolicy () with
                Actions =
                    (permissivePolicy ()).Actions
                    |> List.map (fun ap ->
                        if ap.ActionId = "Orders.getOrder" then
                            {
                                ap with
                                    Clauses = [ PolicyClause.ByteCeiling 25 ]
                            }
                        else
                            ap)
        }

        let utf8Plan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "sUtf8"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr multiByteOrderId) ]
                }
            ]
            Outputs = []
        }

        match PlanGate.evaluatePolicy vocab (baseExecutionContext byteCeiling25Policy) utf8Plan with
        | Error(PlanRefusal.PolicyDenied("sUtf8", "Orders.getOrder", guidance, _)) ->
            equal expect "32 UTF-8 bytes refused against ByteCeiling 25" "payload-over-ceiling" guidance.Code
        | other -> expect $"expected payload-over-ceiling on 32 UTF-8 byte payload, got {other}" false

        let reg25 =
            ProgramProjector.effectRegistry vocab byteCeiling25Policy principal resource ignore

        let utf8Eff: RpcEffect = {
            StepId = "sUtf8"
            Method = "Orders.getOrder"
            EffectKind = "fuaran.rpc/Orders.getOrder"
            Destination = Some "local"
            CanonicalArguments = Canonical.write Rendering.CrossHost (JObj [ "orderId", JStr multiByteOrderId ])
            ProgramAuthors = []
        }

        expect
            "EffectRegistry also refuses 32 UTF-8 bytes against ByteCeiling 25"
            (match reg25.PrimaryGate.Decide (Some 1_500L) utf8Eff.EffectKind utf8Eff with
             | PolicyDecision.Deny _ -> true
             | _ -> false)

    // (j) Dynamic runtime NeedsApproval grant verification + ConsumedGrantNonce & partial UpdatedCounters across outcomes
    case
        "(j) verifies context.Grant on dynamic hole-resolved NeedsApproval clauses and reports ConsumedGrantNonce plus partial UpdatedCounters across Settled, NeedsApproval, and Faulted outcomes"
    <| fun expect ->
        let vocab = projectFixture ()

        let windowedPolicy = {
            permissivePolicy () with
                Actions =
                    (permissivePolicy ()).Actions
                    |> List.map (fun ap ->
                        if ap.ActionId = "Orders.getOrder" then
                            {
                                ap with
                                    Clauses = [ PolicyClause.CountPerWindow("read-win", 10, 60) ]
                            }
                        elif ap.ActionId = "Fulfilment.reserve" then
                            {
                                ap with
                                    Clauses = [ PolicyClause.CountPerWindow("write-win", 10, 60) ]
                            }
                        else
                            ap)
        }

        // Secondary gate escalates `Fulfilment.reserve` to `NeedsApproval` dynamically when hole-resolved `qty > 5`
        let dynamicQtyGate (req: PolicyRequest) : PolicyVerdict =
            if req.Action.Id = "Fulfilment.reserve" then
                match req.Context.Arguments with
                | JObj fields ->
                    match fields |> List.tryFind (fun (k, _) -> k = "qty") with
                    | Some(_, JInt q) when q > 5 -> PolicyVerdict.NeedsApproval("sha256:" + String.replicate 64 "a")
                    | _ -> PolicyVerdict.Allow
                | _ -> PolicyVerdict.Allow
            else
                PolicyVerdict.Allow

        let makeInvoker (orderQty: int) (failWebhook: bool) =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Orders.getOrder",
                    (fun _ ->
                        async.Return(
                            Ok(
                                Some(
                                    JObj [
                                        "customerId", JStr "CUST-77"
                                        "internalSecretNote", JStr "N"
                                        "quantity", JInt orderQty
                                        "sku", JStr "SKU-77"
                                    ]
                                )
                            )
                        ))
                    "Fulfilment.reserve",
                    (fun _ ->
                        async.Return(Ok(Some(JObj [ "confirmedQty", JInt orderQty; "reservationId", JStr "RES-77" ]))))
                    "Fulfilment.release", (fun _ -> async.Return(Ok None))
                    "Fulfilment.notifyPartner",
                    (fun _ ->
                        if failWebhook then
                            async.Return(Error(CallError.Transport("webhook down", None)))
                        else
                            async.Return(Ok None))
                ]
            )

        let dynPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1Read"
                    Method = "Orders.getOrder"
                    Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-77") ]
                }
                PlanStep.Call {
                    StepId = "s2Reserve"
                    Method = "Fulfilment.reserve"
                    Arguments =
                        Map.ofList [
                            "sku", ValueExpr.Hole("s1Read", [ "sku" ])
                            "qty", ValueExpr.Hole("s1Read", [ "quantity" ])
                        ]
                }
                PlanStep.Call {
                    StepId = "s3Webhook"
                    Method = "Fulfilment.notifyPartner"
                    Arguments =
                        Map.ofList [
                            "reservationId", ValueExpr.Hole("s2Reserve", [ "reservationId" ])
                            "chargeId", ValueExpr.Literal(JStr "CHG-NONE")
                        ]
                }
            ]
            Outputs = [ "reservationId", ValueExpr.Hole("s2Reserve", [ "reservationId" ]) ]
        }

        let baseCtx = baseExecutionContext windowedPolicy

        // 1. Without a grant when s1Read returns qty = 8 (> 5): pauses cleanly after s1Read (zero mutations!), preserving read-win = 1
        match now (ProgramExecutor.executeWithSecondary dynamicQtyGate vocab (makeInvoker 8 false) baseCtx dynPlan) with
        | PlanOutcome.NeedsApproval paused ->
            equal expect "dynamically gated step named" [ "s2Reserve" ] paused.GatedSteps
            equal expect "no grant consumed on pause" None paused.ConsumedGrantNonce
            equal expect "read counter preserved on dynamic pause" 1 paused.UpdatedCounters.["read-win"].Count
            expect "write counter untouched on dynamic pause" (not (paused.UpdatedCounters.ContainsKey "write-win"))

            // 2. Worker-signed grant refused dynamically via verifyAtomicGrant
            let badWorkerGrant =
                signGrant
                    "worker-key-1"
                    [| 33uy .. 64uy |]
                    paused.PlanDigest
                    paused.PolicyHash
                    "rpc.plan.execute"
                    "dyn-worker-nonce"

            let badWorkerCtx = {
                baseCtx with
                    Grant = Some(badWorkerGrant, grantContext Set.empty (fun _ -> Some approverEntity))
            }

            match
                now (
                    ProgramExecutor.executeWithSecondary dynamicQtyGate vocab (makeInvoker 8 false) badWorkerCtx dynPlan
                )
            with
            | PlanOutcome.Refused(PlanRefusal.GrantRefused(GrantRefusalReason.ForbiddenKeyRole, _)) -> ()
            | other -> expect $"expected dynamic GrantRefused(ForbiddenKeyRole), got {other}" false

            // 3. Valid Approver-signed grant dynamically verified via verifyAtomicGrant -> settles and reports ConsumedGrantNonce
            let validDynGrant =
                signGrant
                    "approver-key-1"
                    [| 1uy .. 32uy |]
                    paused.PlanDigest
                    paused.PolicyHash
                    "rpc.plan.execute"
                    "dyn-approver-nonce-1"

            let grantedCtx = {
                baseCtx with
                    Grant = Some(validDynGrant, grantContext Set.empty (fun _ -> Some approverEntity))
            }

            match
                now (ProgramExecutor.executeWithSecondary dynamicQtyGate vocab (makeInvoker 8 false) grantedCtx dynPlan)
            with
            | PlanOutcome.Settled settled ->
                equal
                    expect
                    "dynamic grant consumed nonce reported on SettledPlan"
                    (Some "dyn-approver-nonce-1")
                    settled.ConsumedGrantNonce

                equal expect "settled read-win counter" 1 settled.UpdatedCounters.["read-win"].Count
                equal expect "settled write-win counter" 1 settled.UpdatedCounters.["write-win"].Count
            | other -> expect $"expected Settled under valid dynamic ApprovalGrant, got {other}" false

            // 4. When s1Read returns qty = 2 (<= 5), no step hits NeedsApproval so attached grant stays unconsumed (None)
            match
                now (ProgramExecutor.executeWithSecondary dynamicQtyGate vocab (makeInvoker 2 false) grantedCtx dynPlan)
            with
            | PlanOutcome.Settled settledNoApproval ->
                equal expect "unused grant reports ConsumedGrantNonce = None" None settledNoApproval.ConsumedGrantNonce
            | other -> expect $"expected Settled without consuming grant when qty <= 5, got {other}" false

            // 5. When s3Webhook faults AFTER s2Reserve committed under the grant, FaultedPlan reports ConsumedGrantNonce AND partial UpdatedCounters
            match
                now (ProgramExecutor.executeWithSecondary dynamicQtyGate vocab (makeInvoker 8 true) grantedCtx dynPlan)
            with
            | PlanOutcome.Faulted faulted ->
                equal expect "faulted at s3Webhook" "s3Webhook" faulted.FailedStepId

                equal
                    expect
                    "FaultedPlan reports consumed grant nonce to prevent replay"
                    (Some "dyn-approver-nonce-1")
                    faulted.ConsumedGrantNonce

                equal
                    expect
                    "FaultedPlan preserves partial read-win counter"
                    1
                    faulted.UpdatedCounters.["read-win"].Count

                equal
                    expect
                    "FaultedPlan preserves partial write-win counter from committed s2Reserve"
                    1
                    faulted.UpdatedCounters.["write-win"].Count

                equal
                    expect
                    "s2Reserve compensated cleanly on s3Webhook fault"
                    [
                        {
                            ForStepId = "s2Reserve"
                            CompensatingMethod = "Fulfilment.release"
                            Outcome = Ok()
                        }
                    ]
                    faulted.Compensations
            | other -> expect $"expected Faulted with ConsumedGrantNonce and partial UpdatedCounters, got {other}" false
        | other -> expect $"expected dynamic NeedsApproval pause when qty = 8 and Grant = None, got {other}" false

    case
        "(l) runBoundedParallel and RpcInvoker settle throwing and cancelled branches without hanging on .NET and Fable/Node"
    <| fun expect ->
        let vocab = projectFixture ()

        let parallelPlan: RpcPlan = {
            Steps = [
                PlanStep.ParallelReads [
                    {
                        StepId = "r1"
                        Method = "Orders.getOrder"
                        Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-1") ]
                    }
                    {
                        StepId = "r2"
                        Method = "Orders.getPrice"
                        Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "SKU-1") ]
                    }
                ]
            ]
            Outputs = [ "sku", ValueExpr.Hole("r1", [ "sku" ]) ]
        }

        // 1. Custom raw RpcInvoker throwing synchronously inside ParallelReads settles as FaultedPlan without hanging
        let syncThrowingRawInvoker: RpcInvoker =
            fun descriptor _ ->
                if MethodDescriptor.name descriptor = "Orders.getOrder" then
                    failwith "sync raw invoker boom"
                else
                    async.Return(Ok(Some """{"sku":"SKU-1","unitCents":500}"""))

        match
            now (
                ProgramExecutor.execute
                    vocab
                    syncThrowingRawInvoker
                    (baseExecutionContext (permissivePolicy ()))
                    parallelPlan
            )
        with
        | PlanOutcome.Faulted faulted ->
            equal expect "sync throw in ParallelReads names faulting step" "r1" faulted.FailedStepId

            expect
                "sync throw in ParallelReads maps to System CallError"
                (match faulted.Failure with
                 | StepFailure.RpcFailed(CallError.Rejected(Category.System, msg)) ->
                     msg.Contains "sync raw invoker boom"
                 | _ -> false)
        | other -> expect $"expected Faulted for sync-throwing ParallelReads invoker, got {other}" false

        // 2. Custom raw RpcInvoker throwing asynchronously inside ParallelReads settles as FaultedPlan without hanging
        let asyncThrowingRawInvoker: RpcInvoker =
            fun descriptor _ -> async {
                if MethodDescriptor.name descriptor = "Orders.getPrice" then
                    return failwith "async raw invoker boom"
                else
                    return Ok(Some """{"customerId":"C-1","internalSecretNote":"X","quantity":1,"sku":"SKU-1"}""")
            }

        match
            now (
                ProgramExecutor.execute
                    vocab
                    asyncThrowingRawInvoker
                    (baseExecutionContext (permissivePolicy ()))
                    parallelPlan
            )
        with
        | PlanOutcome.Faulted faulted ->
            equal expect "async throw in ParallelReads names faulting step" "r2" faulted.FailedStepId

            expect
                "async throw in ParallelReads maps to System CallError"
                (match faulted.Failure with
                 | StepFailure.RpcFailed(CallError.Rejected(Category.System, msg)) ->
                     msg.Contains "async raw invoker boom"
                 | _ -> false)
        | other -> expect $"expected Faulted for async-throwing ParallelReads invoker, got {other}" false

        // 3. RpcInvoker.ofHandlers throwing synchronously and asynchronously settles as typed CallError / FaultedPlan
        let handlerThrowInvoker =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Orders.getOrder", (fun _ -> failwith "sync handler boom")
                    "Orders.getPrice", (fun _ -> async { return failwith "async handler boom" })
                ]
            )

        match
            now (
                ProgramExecutor.execute
                    vocab
                    handlerThrowInvoker
                    (baseExecutionContext (permissivePolicy ()))
                    parallelPlan
            )
        with
        | PlanOutcome.Faulted faulted ->
            equal expect "ofHandlers sync throw names step r1" "r1" faulted.FailedStepId

            expect
                "ofHandlers sync throw maps to System CallError"
                (match faulted.Failure with
                 | StepFailure.RpcFailed(CallError.Rejected(Category.System, msg)) -> msg.Contains "sync handler boom"
                 | _ -> false)
        | other -> expect $"expected Faulted for throwing ofHandlers, got {other}" false

        let singleAsyncThrowPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "p1"
                    Method = "Orders.getPrice"
                    Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "SKU-1") ]
                }
            ]
            Outputs = [ "unitCents", ValueExpr.Hole("p1", [ "unitCents" ]) ]
        }

        match
            now (
                ProgramExecutor.execute
                    vocab
                    handlerThrowInvoker
                    (baseExecutionContext (permissivePolicy ()))
                    singleAsyncThrowPlan
            )
        with
        | PlanOutcome.Faulted faulted ->
            equal expect "ofHandlers async throw on Call names step p1" "p1" faulted.FailedStepId

            expect
                "ofHandlers async throw maps to System CallError"
                (match faulted.Failure with
                 | StepFailure.RpcFailed(CallError.Rejected(Category.System, msg)) -> msg.Contains "async handler boom"
                 | _ -> false)
        | other -> expect $"expected Faulted for async-throwing Call handler, got {other}" false

        // 4. Internal branch cancellation inside ParallelReads (outer ct NOT cancelled) settles as FaultedPlan(CallError.Cancelled)
        let internalCancelInvoker: RpcInvoker =
            fun descriptor _ ->
                if MethodDescriptor.name descriptor = "Orders.getOrder" then
                    Async.FromContinuations(fun (_, _, ccont) -> ccont (OperationCanceledException()))
                else
                    async.Return(Ok(Some """{"sku":"SKU-1","unitCents":500}"""))

        match
            now (
                ProgramExecutor.execute
                    vocab
                    internalCancelInvoker
                    (baseExecutionContext (permissivePolicy ()))
                    parallelPlan
            )
        with
        | PlanOutcome.Faulted faulted ->
            equal expect "internally cancelled ParallelReads branch names r1" "r1" faulted.FailedStepId

            equal
                expect
                "internally cancelled branch maps to CallError.Cancelled"
                (StepFailure.RpcFailed CallError.Cancelled)
                faulted.Failure
        | other -> expect $"expected Faulted(CallError.Cancelled) for internally cancelled branch, got {other}" false

        // 5. Outer CancellationToken cancellation while ParallelReads branches are suspended settles immediately via ccont
        let suspendedCalls = ResizeArray<string>()

        let neverResolvingInvoker: RpcInvoker =
            fun descriptor _ ->
                suspendedCalls.Add(MethodDescriptor.name descriptor)
                Async.FromContinuations(fun _ -> ())

        use cts = new CancellationTokenSource()
        let mutable okOutcome: PlanOutcome option = None
        let mutable exnOutcome: exn option = None
        let mutable cancelledOutcome = false

        Async.StartWithContinuations(
            ProgramExecutor.execute
                vocab
                neverResolvingInvoker
                (baseExecutionContext (permissivePolicy ()))
                parallelPlan,
            (fun o -> okOutcome <- Some o),
            (fun e -> exnOutcome <- Some e),
            (fun _ -> cancelledOutcome <- true),
            cts.Token
        )

        equal
            expect
            "both parallel branches started before outer cancel"
            [ "Orders.getOrder"; "Orders.getPrice" ]
            (List.ofSeq suspendedCalls)

        equal expect "not yet cancelled before Cancel()" false cancelledOutcome
        cts.Cancel()
        equal expect "outer Cancel() settles ParallelReads promptly via ccont" true cancelledOutcome
        equal expect "outer Cancel() produces no Ok outcome" None okOutcome
        equal expect "outer Cancel() produces no unhandled exn" None exnOutcome

        // 6. Pre-cancelled token dispatches zero RPCs and settles immediately via ccont
        let preCancelCalls = ref 0

        let countingInvoker: RpcInvoker =
            fun _ _ ->
                preCancelCalls.Value <- preCancelCalls.Value + 1
                async.Return(Ok None)

        use preCancelled = new CancellationTokenSource()
        preCancelled.Cancel()
        let mutable preCancelledFlag = false

        Async.StartWithContinuations(
            ProgramExecutor.execute vocab countingInvoker (baseExecutionContext (permissivePolicy ())) parallelPlan,
            (fun _ -> ()),
            (fun _ -> ()),
            (fun _ -> preCancelledFlag <- true),
            preCancelled.Token
        )

        equal expect "pre-cancelled token settles via ccont" true preCancelledFlag
        equal expect "pre-cancelled token dispatches zero RPCs" 0 preCancelCalls.Value

        // 7. A throwing compensation handler records a failed CompensationReceipt and still runs earlier compensations
        let compLog = ResizeArray<string>()

        let throwingCompInvoker =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Fulfilment.reserve",
                    (fun _ -> async.Return(Ok(Some(JObj [ "confirmedQty", JInt 2; "reservationId", JStr "RES-T1" ]))))
                    "Fulfilment.charge",
                    (fun _ -> async.Return(Ok(Some(JObj [ "chargeId", JStr "CHG-T1"; "chargedCents", JInt 500 ]))))
                    "Fulfilment.notifyPartner",
                    (fun _ -> async.Return(Error(CallError.Transport("webhook fault", None))))
                    "Fulfilment.refund",
                    (fun _ ->
                        compLog.Add "Fulfilment.refund"
                        failwith "refund gateway crashed")
                    "Fulfilment.release",
                    (fun _ ->
                        compLog.Add "Fulfilment.release"
                        async.Return(Ok None))
                ]
            )

        let sagaPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "s1Reserve"
                    Method = "Fulfilment.reserve"
                    Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "SKU-T1"); "qty", ValueExpr.Literal(JInt 2) ]
                }
                PlanStep.Call {
                    StepId = "s2Charge"
                    Method = "Fulfilment.charge"
                    Arguments =
                        Map.ofList [
                            "customerId", ValueExpr.Literal(JStr "CUST-T1")
                            "amountCents", ValueExpr.Literal(JInt 500)
                            "reservationId", ValueExpr.Hole("s1Reserve", [ "reservationId" ])
                        ]
                }
                PlanStep.Call {
                    StepId = "s3Webhook"
                    Method = "Fulfilment.notifyPartner"
                    Arguments =
                        Map.ofList [
                            "reservationId", ValueExpr.Hole("s1Reserve", [ "reservationId" ])
                            "chargeId", ValueExpr.Hole("s2Charge", [ "chargeId" ])
                        ]
                }
            ]
            Outputs = [ "chargeId", ValueExpr.Hole("s2Charge", [ "chargeId" ]) ]
        }

        match
            now (
                ProgramExecutor.execute vocab throwingCompInvoker (baseExecutionContext (permissivePolicy ())) sagaPlan
            )
        with
        | PlanOutcome.Faulted faulted ->
            equal
                expect
                "both compensations attempted in reverse order despite first compensation throwing"
                [ "Fulfilment.refund"; "Fulfilment.release" ]
                (List.ofSeq compLog)

            equal expect "two compensation receipts recorded" 2 faulted.Compensations.Length
            equal expect "first receipt is for s2Charge" "s2Charge" faulted.Compensations.[0].ForStepId

            expect
                "throwing refund compensation captured as System CallError"
                (match faulted.Compensations.[0].Outcome with
                 | Error(CallError.Rejected(Category.System, msg)) -> msg.Contains "refund gateway crashed"
                 | _ -> false)

            equal
                expect
                "earlier s1Reserve still compensated cleanly after refund threw"
                {
                    ForStepId = "s1Reserve"
                    CompensatingMethod = "Fulfilment.release"
                    Outcome = Ok()
                }
                faulted.Compensations.[1]
        | other -> expect $"expected Faulted with captured compensation failure, got {other}" false

    case
        "(m) committed WritesHost step is recorded in FaultedPlan.ExecutedSteps even when prepareCompensation or reply decode fails"
    <| fun expect ->
        // Contract where `Billing.refund` constrains `chargeCode` with `intBetween [100, 999]`, while `Billing.charge`
        // returns an unconstrained integer `chargeCode`: static projection succeeds, and at runtime if `charge` commits
        // on the wire returning `chargeCode = 5`, `prepareCompensation` fails `Request.ofJson` AFTER the mutation ran.
        let strictRefundContractJson =
            """{
  "version": 1,
  "kinds": [],
  "unions": [],
  "enums": [],
  "nodeFields": [],
  "defaults": [],
  "records": [
    {
      "name": "ReserveOut",
      "fields": [
        { "name": "reservationId", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
      ]
    },
    {
      "name": "ChargeOut",
      "fields": [
        { "name": "chargeCode", "type": { "$type": "int" }, "optionality": { "$type": "required" } }
      ]
    }
  ],
  "contracts": [
    {
      "name": "Billing",
      "methods": [
        {
          "id": "reserve",
          "arguments": [
            { "name": "sku", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "ReserveOut" },
          "authority": [ "billing.write" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "serves": [ 1 ]
        },
        {
          "id": "release",
          "arguments": [
            { "name": "reservationId", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "nothing" },
          "authority": [ "billing.write" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "serves": [ 1 ]
        },
        {
          "id": "charge",
          "arguments": [
            { "name": "reservationId", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "record", "name": "ChargeOut" },
          "authority": [ "billing.write" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "serves": [ 1 ]
        },
        {
          "id": "refund",
          "arguments": [
            {
              "name": "chargeCode",
              "type": { "$type": "int" },
              "optionality": { "$type": "required" },
              "constraint": { "$type": "intBetween", "min": 100, "max": 999 }
            }
          ],
          "result": { "$type": "nothing" },
          "authority": [ "billing.write" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "writesHost" },
          "serves": [ 1 ]
        }
      ]
    }
  ]
}"""

        let doc =
            match ContractDocument.read strictRefundContractJson with
            | Ok d -> d
            | Error e -> failwithf "strictRefundContractJson failed: %A" e

        let cfg: ProjectionConfig = {
            DefaultTrust = AnswerTrust.FirstParty
            ContractTrust = Map.empty
            Annotations =
                Map.ofList [
                    "Billing.reserve",
                    {
                        MethodAnnotation.empty with
                            Compensation =
                                Some {
                                    CompensatingMethod = "Billing.release"
                                    Arguments =
                                        Map.ofList [ "reservationId", CompensationValue.FromResult [ "reservationId" ] ]
                                }
                    }
                    "Billing.charge",
                    {
                        MethodAnnotation.empty with
                            Compensation =
                                Some {
                                    CompensatingMethod = "Billing.refund"
                                    Arguments =
                                        Map.ofList [ "chargeCode", CompensationValue.FromResult [ "chargeCode" ] ]
                                }
                    }
                ]
        }

        let vocab =
            match ProgramProjector.projectWith cfg [ doc ] with
            | Ok v -> v
            | Error e -> failwithf "projectWith failed: %A" e

        let billingPlan: RpcPlan = {
            Steps = [
                PlanStep.Call {
                    StepId = "step1Reserve"
                    Method = "Billing.reserve"
                    Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "SKU-9") ]
                }
                PlanStep.Call {
                    StepId = "step2Charge"
                    Method = "Billing.charge"
                    Arguments = Map.ofList [ "reservationId", ValueExpr.Hole("step1Reserve", [ "reservationId" ]) ]
                }
            ]
            Outputs = [ "chargeCode", ValueExpr.Hole("step2Charge", [ "chargeCode" ]) ]
        }

        let openPolicy: PolicyDocument = {
            FormatVersion = 1
            PolicyId = "billing-open"
            PermitUndeclared = false
            HostCeiling = EffectCeiling.Unbounded
            RequireApprovalClasses = []
            PrincipalCeilings = []
            Egress = {
                AllowAnyOrigin = false
                AllowLocal = true
                AllowNonNetwork = false
                Rules = []
            }
            Actions = [
                {
                    ActionId = "Billing.reserve"
                    Classes = []
                    RequireApproval = false
                    Clauses = [ PolicyClause.CountPerWindow("billing-writes", 10, 60) ]
                }
                {
                    ActionId = "Billing.release"
                    Classes = []
                    RequireApproval = false
                    Clauses = []
                }
                {
                    ActionId = "Billing.charge"
                    Classes = []
                    RequireApproval = false
                    Clauses = [ PolicyClause.CountPerWindow("billing-writes", 10, 60) ]
                }
                {
                    ActionId = "Billing.refund"
                    Classes = []
                    RequireApproval = false
                    Clauses = []
                }
            ]
        }

        // 1. step2Charge commits on the wire returning chargeCode = 5 (outside [100, 999] for Billing.refund),
        //    so prepareCompensation fails: ExecutedSteps MUST still include BOTH step1Reserve and step2Charge,
        //    and step1Reserve must compensate cleanly.
        let prepFailInvoker =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Billing.reserve", (fun _ -> async.Return(Ok(Some(JObj [ "reservationId", JStr "RES-9" ]))))
                    "Billing.charge", (fun _ -> async.Return(Ok(Some(JObj [ "chargeCode", JInt 5 ]))))
                    "Billing.release", (fun _ -> async.Return(Ok None))
                    "Billing.refund", (fun _ -> async.Return(Ok None))
                ]
            )

        match now (ProgramExecutor.execute vocab prepFailInvoker (baseExecutionContext openPolicy) billingPlan) with
        | PlanOutcome.Faulted faulted ->
            equal expect "faulted step is step2Charge" "step2Charge" faulted.FailedStepId

            expect
                "failure is ArgumentBindingFailed from prepareCompensation"
                (match faulted.Failure with
                 | StepFailure.ArgumentBindingFailed _ -> true
                 | _ -> false)

            equal
                expect
                "committed step2Charge is present in FaultedPlan.ExecutedSteps"
                [ "step1Reserve"; "step2Charge" ]
                faulted.ExecutedSteps

            equal
                expect
                "earlier step1Reserve compensated cleanly"
                [
                    {
                        ForStepId = "step1Reserve"
                        CompensatingMethod = "Billing.release"
                        Outcome = Ok()
                    }
                ]
                faulted.Compensations

            equal
                expect
                "UpdatedCounters accounts for both committed writes"
                2
                faulted.UpdatedCounters.["billing-writes"].Count
        | other -> expect $"expected Faulted with step2Charge in ExecutedSteps, got {other}" false

        // 2. When step2Charge succeeds on the wire with a malformed reply body (failing decodeValidatedReply),
        //    the committed WritesHost step is still recorded in FaultedPlan.ExecutedSteps.
        let badReplyInvoker: RpcInvoker =
            fun descriptor _ ->
                match MethodDescriptor.name descriptor with
                | "Billing.reserve" -> async.Return(Ok(Some """{"reservationId":"RES-10"}"""))
                | "Billing.charge" -> async.Return(Ok(Some """{"wrongField":123}"""))
                | "Billing.release" -> async.Return(Ok None)
                | other -> async.Return(Error(CallError.Rejected(Category.NotFound, other)))

        match now (ProgramExecutor.execute vocab badReplyInvoker (baseExecutionContext openPolicy) billingPlan) with
        | PlanOutcome.Faulted faulted ->
            equal expect "malformed-reply faulted step is step2Charge" "step2Charge" faulted.FailedStepId

            equal
                expect
                "malformed-reply WritesHost step still recorded in ExecutedSteps"
                [ "step1Reserve"; "step2Charge" ]
                faulted.ExecutedSteps

            equal
                expect
                "earlier step1Reserve compensated cleanly on reply-decode fault"
                [
                    {
                        ForStepId = "step1Reserve"
                        CompensatingMethod = "Billing.release"
                        Outcome = Ok()
                    }
                ]
                faulted.Compensations
        | other -> expect $"expected Faulted on malformed write reply, got {other}" false

        // 3. When prepareCompensation succeeds, step2Charge appears in SettledPlan.ExecutedSteps exactly once
        let happyInvoker =
            RpcInvoker.ofHandlers (
                Map.ofList [
                    "Billing.reserve", (fun _ -> async.Return(Ok(Some(JObj [ "reservationId", JStr "RES-11" ]))))
                    "Billing.charge", (fun _ -> async.Return(Ok(Some(JObj [ "chargeCode", JInt 250 ]))))
                    "Billing.release", (fun _ -> async.Return(Ok None))
                    "Billing.refund", (fun _ -> async.Return(Ok None))
                ]
            )

        match now (ProgramExecutor.execute vocab happyInvoker (baseExecutionContext openPolicy) billingPlan) with
        | PlanOutcome.Settled settled ->
            equal
                expect
                "happy path records each step once (no duplicate)"
                [ "step1Reserve"; "step2Charge" ]
                settled.ExecutedSteps
        | other -> expect $"expected Settled on valid chargeId, got {other}" false

    case
        "(n) ProgramProjector.encodePlan and decodePlan round-trip CheckedPlanIdl JSON across all PlanStep and ValueExpr constructors and resume NeedsApproval across processes"
    <| fun expect ->
        let vocab = projectFixture ()

        let richPlan: RpcPlan = {
            Steps = [
                PlanStep.ParallelReads [
                    {
                        StepId = "rOrder"
                        Method = "Orders.getOrder"
                        Arguments = Map.ofList [ "orderId", ValueExpr.Literal(JStr "ORD-200") ]
                    }
                    {
                        StepId = "rPrice"
                        Method = "Orders.getPrice"
                        Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "SKU-200") ]
                    }
                ]
                PlanStep.Choose(
                    ValueExpr.Literal(JBool true),
                    [
                        PlanStep.Call {
                            StepId = "wReserve"
                            Method = "Fulfilment.reserve"
                            Arguments =
                                Map.ofList [
                                    "sku", ValueExpr.Hole("rOrder", [ "sku" ])
                                    "qty", ValueExpr.Hole("rOrder", [ "quantity" ])
                                ]
                        }
                        PlanStep.Choose(
                            ValueExpr.Literal(JBool false),
                            [],
                            [
                                PlanStep.Call {
                                    StepId = "wCharge"
                                    Method = "Fulfilment.charge"
                                    Arguments =
                                        Map.ofList [
                                            "customerId", ValueExpr.Hole("rOrder", [ "customerId" ])
                                            "amountCents", ValueExpr.Literal(JInt 2500)
                                            "reservationId", ValueExpr.Hole("wReserve", [ "reservationId" ])
                                        ]
                                }
                            ]
                        )
                    ],
                    [
                        PlanStep.Call {
                            StepId = "rFallback"
                            Method = "Orders.getPrice"
                            Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "FALLBACK") ]
                        }
                    ]
                )
            ]
            Outputs = [
                "wholeOrder", ValueExpr.Hole("rOrder", [])
                "sku", ValueExpr.Hole("rOrder", [ "sku" ])
                "literalBool", ValueExpr.Literal(JBool false)
                "literalStr", ValueExpr.Literal(JStr "hello")
                "literalFloat", ValueExpr.Literal(JFloat 12.5)
                "literalArr", ValueExpr.Literal(JArr [ JInt 1; JStr "two"; JBool true ])
                "literalObj", ValueExpr.Literal(JObj [ "a", JInt 1; "b", JStr "ok" ])
            ]
        }

        // 1. Encoded CheckedPlanIdl JSON validates directly against vocab.PlanIdl's RpcPlan record
        match ProgramProjector.encodePlanJson vocab richPlan with
        | Error err -> expect $"encodePlanJson failed: {err}" false
        | Ok encodedJVal ->
            match Decode.valueStrictDetailed vocab.PlanIdl (TRecord("RpcPlan", [])) encodedJVal with
            | Error err -> expect $"encoded plan failed CheckedPlanIdl strict decode: {DecodeError.render err}" false
            | Ok _ -> ()

            equal
                expect
                "decodePlanJson(encodePlanJson plan) = Ok plan"
                (Ok richPlan)
                (ProgramProjector.decodePlanJson vocab encodedJVal)

        // 2. Canonical string round-trip: decodePlan(encodePlan plan) = Ok plan
        match ProgramProjector.encodePlan vocab richPlan with
        | Error err -> expect $"encodePlan failed: {err}" false
        | Ok canonicalJson ->
            equal
                expect
                "decodePlan(encodePlan plan) = Ok plan"
                (Ok richPlan)
                (ProgramProjector.decodePlan vocab canonicalJson)

            // Cross-process NeedsApproval pause -> persist encoded JSON -> decode -> verify identical PlanDigest -> execute with grant
            let approvalPolicy: PolicyDocument = {
                permissivePolicy () with
                    PolicyId = "resume-approval"
                    RequireApprovalClasses = [ "rpc:mutates-host" ]
            }

            let invoker =
                RpcInvoker.ofHandlers (
                    Map.ofList [
                        "Orders.getOrder",
                        (fun _ ->
                            async.Return(
                                Ok(
                                    Some(
                                        JObj [
                                            "customerId", JStr "CUST-200"
                                            "internalSecretNote", JStr "SECRET"
                                            "quantity", JInt 3
                                            "sku", JStr "SKU-200"
                                        ]
                                    )
                                )
                            ))
                        "Orders.getPrice",
                        (fun _ -> async.Return(Ok(Some(JObj [ "sku", JStr "SKU-200"; "unitCents", JInt 800 ]))))
                        "Fulfilment.reserve",
                        (fun _ ->
                            async.Return(Ok(Some(JObj [ "confirmedQty", JInt 3; "reservationId", JStr "RES-200" ]))))
                        "Fulfilment.charge",
                        (fun _ ->
                            async.Return(Ok(Some(JObj [ "chargeId", JStr "CHG-200"; "chargedCents", JInt 2500 ]))))
                    ]
                )

            let ctx = baseExecutionContext approvalPolicy

            match now (ProgramExecutor.execute vocab invoker ctx richPlan) with
            | PlanOutcome.NeedsApproval paused ->
                match ProgramProjector.decodePlan vocab canonicalJson with
                | Error err -> expect $"decodePlan on resume failed: {err}" false
                | Ok resumedPlan ->
                    let resumedDigest =
                        PlanGate.planDigest vocab paused.PolicyHash ctx.Principal ctx.Resource resumedPlan

                    equal expect "resumed plan reproduces identical PlanDigest" (Ok paused.PlanDigest) resumedDigest

                    let grant =
                        signGrant
                            "approver-key-1"
                            [| 1uy .. 32uy |]
                            paused.PlanDigest
                            paused.PolicyHash
                            "rpc.plan.execute"
                            "resume-nonce-200"

                    let grantedCtx = {
                        ctx with
                            Grant = Some(grant, grantContext Set.empty (fun _ -> Some approverEntity))
                    }

                    match now (ProgramExecutor.execute vocab invoker grantedCtx resumedPlan) with
                    | PlanOutcome.Settled settled ->
                        equal
                            expect
                            "resumed execution settles with matching PlanDigest"
                            paused.PlanDigest
                            settled.PlanDigest

                        equal
                            expect
                            "resumed execution reports ConsumedGrantNonce"
                            (Some "resume-nonce-200")
                            settled.ConsumedGrantNonce
                    | other -> expect $"expected Settled on resumed plan, got {other}" false
            | other -> expect $"expected NeedsApproval pause before cross-process resume, got {other}" false

        // 3. Total error handling on malformed inputs (no exceptions)
        expect
            "invalid JSON returns InvalidJson"
            (match ProgramProjector.decodePlan vocab "{not-json" with
             | Error(PlanDecodeError.InvalidJson _) -> true
             | _ -> false)

        expect
            "missing outputs key returns InvalidStructure"
            (match ProgramProjector.decodePlan vocab """{"steps":[]}""" with
             | Error(PlanDecodeError.InvalidStructure("$", _)) -> true
             | _ -> false)

        expect
            "unexpected root field returns InvalidStructure"
            (match ProgramProjector.decodePlan vocab """{"extra":1,"outputs":[],"steps":[]}""" with
             | Error(PlanDecodeError.InvalidStructure("$", _)) -> true
             | _ -> false)

        expect
            "unknown RpcPlanStep tag returns InvalidStructure"
            (match ProgramProjector.decodePlan vocab """{"outputs":[],"steps":[{"$type":"Loop"}]}""" with
             | Error(PlanDecodeError.InvalidStructure("$.steps[0]", _)) -> true
             | _ -> false)

        expect
            "unknown RpcCall CaseTag returns UnknownCallTag"
            (match
                ProgramProjector.decodePlan
                    vocab
                    """{"outputs":[],"steps":[{"$type":"Call","invocation":{"call":{"$type":"NoSuch_call"},"stepId":"s1"}}]}"""
             with
             | Error(PlanDecodeError.UnknownCallTag("$.steps[0].invocation.call", "NoSuch_call")) -> true
             | _ -> false)

        expect
            "undeclared argument on known RpcCall returns UnknownArgument"
            (match
                ProgramProjector.decodePlan
                    vocab
                    """{"outputs":[],"steps":[{"$type":"Call","invocation":{"call":{"$type":"Orders_getOrder","bogus":{"$type":"Literal","value":"x"}},"stepId":"s1"}}]}"""
             with
             | Error(PlanDecodeError.UnknownArgument("$.steps[0].invocation.call.bogus", "Orders.getOrder", "bogus")) ->
                 true
             | _ -> false)

        expect
            "non-string Hole path segment returns InvalidStructure"
            (match
                ProgramProjector.decodePlan
                    vocab
                    """{"outputs":[{"name":"o","value":{"$type":"Hole","path":[42],"stepId":"s1"}}],"steps":[]}"""
             with
             | Error(PlanDecodeError.InvalidStructure("$.outputs[0].value.path[0]", _)) -> true
             | _ -> false)

        expect
            "encodePlan refuses unknown method cleanly"
            (match
                ProgramProjector.encodePlan vocab {
                    Steps = [
                        PlanStep.Call {
                            StepId = "s1"
                            Method = "Missing.op"
                            Arguments = Map.empty
                        }
                    ]
                    Outputs = []
                }
             with
             | Error _ -> true
             | Ok _ -> false)

    case
        "(o) iterative CaseTag disambiguation produces zero duplicates on chained collisions and mergeHardenPolicy is commutative, associative, idempotent, and order-independent"
    <| fun expect ->
        // 1. Adversarial multi-round CaseTag collision set:
        //    - A.B_c and A_B.c both produce raw tag "A_B_c" -> round 1 yields "M1_A_B_c" and "M3_A_B_c"
        //    - M1_A.B_c has raw tag "M1_A_B_c" -> round 2 collides with A.B_c's pass-1 tag -> yields "M1_A_B_c_1" and "M1_A_B_c_2"
        //    - M1_A_B.c_1 has raw tag "M1_A_B_c_1" -> round 3 collides with A.B_c's pass-2 tag -> yields distinct tags!
        let makeSingleMethodDoc (contractName: string) (methodId: string) =
            let json =
                sprintf
                    """{
  "version": 1,
  "kinds": [],
  "unions": [],
  "enums": [],
  "nodeFields": [],
  "defaults": [],
  "records": [],
  "contracts": [
    {
      "name": "%s",
      "methods": [
        {
          "id": "%s",
          "arguments": [
            { "name": "x", "type": { "$type": "str" }, "optionality": { "$type": "required" } }
          ],
          "result": { "$type": "str" },
          "authority": [ "billing.write" ],
          "destination": false,
          "effect": { "determinism": "network", "host": "pure" },
          "serves": [ 1 ]
        }
      ]
    }
  ]
}"""
                    contractName
                    methodId

            match ContractDocument.read json with
            | Ok d -> d
            | Error e -> failwithf "failed reading %s.%s: %A" contractName methodId e

        let d1 = makeSingleMethodDoc "A" "B_c"
        let d2 = makeSingleMethodDoc "A_B" "c"
        let d3 = makeSingleMethodDoc "M1_A" "B_c"
        let d4 = makeSingleMethodDoc "M1_A_B" "c_1"

        match ProgramProjector.project [ d1; d2; d3; d4 ], ProgramProjector.project [ d4; d2; d1; d3 ] with
        | Ok vocabFwd, Ok vocabPerm ->
            equal expect "PlanIdl passes Declare.check with zero faults" [] (Declare.errors vocabFwd.PlanIdl)

            let fwdTags = vocabFwd.Methods |> Map.map (fun _ e -> e.CaseTag)
            let permTags = vocabPerm.Methods |> Map.map (fun _ e -> e.CaseTag)

            let distinctTagCount =
                fwdTags |> Map.toList |> List.map snd |> Set.ofList |> Set.count

            equal expect "all 4 adversarial CaseTags are strictly distinct" 4 distinctTagCount
            equal expect "CaseTag assignment is invariant to document ordering" fwdTags permTags

            // Round-trip a plan calling all 4 colliding methods through encodePlan/decodePlan
            let collidingPlan: RpcPlan = {
                Steps = [
                    PlanStep.Call {
                        StepId = "c1"
                        Method = "A.B_c"
                        Arguments = Map.ofList [ "x", ValueExpr.Literal(JStr "1") ]
                    }
                    PlanStep.Call {
                        StepId = "c2"
                        Method = "A_B.c"
                        Arguments = Map.ofList [ "x", ValueExpr.Literal(JStr "2") ]
                    }
                    PlanStep.Call {
                        StepId = "c3"
                        Method = "M1_A.B_c"
                        Arguments = Map.ofList [ "x", ValueExpr.Literal(JStr "3") ]
                    }
                    PlanStep.Call {
                        StepId = "c4"
                        Method = "M1_A_B.c_1"
                        Arguments = Map.ofList [ "x", ValueExpr.Literal(JStr "4") ]
                    }
                ]
                Outputs = [ "last", ValueExpr.Hole("c4", []) ]
            }

            match ProgramProjector.encodePlan vocabFwd collidingPlan with
            | Error err -> expect $"encodePlan on colliding tags failed: {err}" false
            | Ok encoded ->
                equal
                    expect
                    "decodePlan round-trips all 4 disambiguated methods cleanly"
                    (Ok collidingPlan)
                    (ProgramProjector.decodePlan vocabFwd encoded)
        | other ->
            expect $"expected both permutations of adversarial CaseTag docs to project cleanly, got {other}" false

        // 2. Algebraic laws of ProgramProjector.mergeHardenPolicy (identity, idempotence, commutativity, associativity)
        let hA: HardenPolicy = {
            HardenPolicy.Undeclared with
                GatedKind = "ExternalWidget"
                PlaceholderKind = "SafeLabel"
                TransparentUnions = [ "BetaText", "Lit"; "AlphaText", "Raw" ]
        }

        let hB: HardenPolicy = {
            HardenPolicy.Undeclared with
                PlaceholderKind = "SafeLabel"
                PlaceholderField = "text"
                TextLiteralCase = "Lit"
                TransparentUnions = [ "GammaText", "Inline"; "AlphaText", "Raw" ]
        }

        let hC: HardenPolicy = {
            HardenPolicy.Undeclared with
                TextLiteralField = "value"
                ValueLiteralCase = "ValLit"
                ValueLiteralField = "raw"
                TransparentUnions = [ "DeltaText", "Plain" ]
        }

        let hConflictField: HardenPolicy = {
            HardenPolicy.Undeclared with
                GatedKind = "OtherWidget"
        }

        let hConflictUnion: HardenPolicy = {
            HardenPolicy.Undeclared with
                TransparentUnions = [ "AlphaText", "DifferentCase" ]
        }

        // Identity & idempotence
        let normA = {
            hA with
                TransparentUnions = [ "AlphaText", "Raw"; "BetaText", "Lit" ]
        }

        equal
            expect
            "left identity with HardenPolicy.Undeclared"
            (Ok normA)
            (ProgramProjector.mergeHardenPolicy HardenPolicy.Undeclared hA)

        equal
            expect
            "right identity with HardenPolicy.Undeclared"
            (Ok normA)
            (ProgramProjector.mergeHardenPolicy hA HardenPolicy.Undeclared)

        equal expect "idempotence merge a a = Ok (norm a)" (Ok normA) (ProgramProjector.mergeHardenPolicy hA hA)

        // Commutativity (compatible + conflicting string field + conflicting transparent union)
        equal
            expect
            "commutativity on compatible policies: merge a b = merge b a"
            (ProgramProjector.mergeHardenPolicy hA hB)
            (ProgramProjector.mergeHardenPolicy hB hA)

        equal
            expect
            "commutativity on conflicting string field"
            (ProgramProjector.mergeHardenPolicy hA hConflictField)
            (ProgramProjector.mergeHardenPolicy hConflictField hA)

        equal
            expect
            "commutativity on conflicting TransparentUnions"
            (ProgramProjector.mergeHardenPolicy hA hConflictUnion)
            (ProgramProjector.mergeHardenPolicy hConflictUnion hA)

        // Associativity across 3 partial policies
        let leftAssoc =
            ProgramProjector.mergeHardenPolicy hA hB
            |> Result.bind (fun ab -> ProgramProjector.mergeHardenPolicy ab hC)

        let rightAssoc =
            ProgramProjector.mergeHardenPolicy hB hC
            |> Result.bind (fun bc -> ProgramProjector.mergeHardenPolicy hA bc)

        equal expect "associativity: merge (merge a b) c = merge a (merge b c)" leftAssoc rightAssoc

        // 3. End-to-end order-independent HardenPolicy merging in ProgramProjector.projectWith
        let withHarden (h: HardenPolicy) (doc: ContractDocument) : ContractDocument = {
            doc with
                Declaration = { doc.Declaration with Harden = h }
        }

        let docH1 =
            withHarden
                {
                    HardenPolicy.Undeclared with
                        GatedKind = "ExternalWidget"
                        PlaceholderKind = "SafeLabel"
                }
                d1

        let docH2 =
            withHarden
                {
                    HardenPolicy.Undeclared with
                        PlaceholderField = "text"
                        TextLiteralCase = "Lit"
                        TextLiteralField = "value"
                }
                d2

        match ProgramProjector.project [ docH1; docH2 ], ProgramProjector.project [ docH2; docH1 ] with
        | Ok v12, Ok v21 ->
            equal
                expect
                "PlanIdl.Harden is identical regardless of document order"
                v12.PlanIdl.Harden
                v21.PlanIdl.Harden

            equal expect "merged GatedKind retained from docH1" "ExternalWidget" v12.PlanIdl.Harden.GatedKind
            equal expect "merged PlaceholderField retained from docH2" "text" v12.PlanIdl.Harden.PlaceholderField

            equal
                expect
                "ContractIdentities identical regardless of order"
                v12.ContractIdentities
                v21.ContractIdentities
        | other -> expect $"expected order-independent projection with merged HardenPolicy, got {other}" false

        let docHConflict = withHarden hConflictField d2

        match ProgramProjector.project [ docH1; docHConflict ] with
        | Error(ProjectionFault.ConflictingTypeDeclaration "HardenPolicy.GatedKind") -> ()
        | other -> expect $"expected ConflictingTypeDeclaration HardenPolicy.GatedKind (fwd), got {other}" false

        match ProgramProjector.project [ docHConflict; docH1 ] with
        | Error(ProjectionFault.ConflictingTypeDeclaration "HardenPolicy.GatedKind") -> ()
        | other -> expect $"expected ConflictingTypeDeclaration HardenPolicy.GatedKind (rev), got {other}" false
]
