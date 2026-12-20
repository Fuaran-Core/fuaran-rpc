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
        | PlanOutcome.NeedsApproval(planDigest, policyHash, gatedSteps, _) ->
            equal expect "zero calls ran when NeedsApproval paused" [] (List.ofSeq executedCalls)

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
]
