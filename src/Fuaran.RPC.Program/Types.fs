// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.RPC.Program

open Fuaran.Core
open Fuaran.Core.Idl
open Fuaran.Policy
open Fuaran.Program.Bounded
open Fuaran.RPC

/// Provenance ceiling a calling host assigns to a service before per-method `Author` lowering (DECISIONS.md D58, D59).
[<RequireQualifiedAccess>]
type AnswerTrust =
    /// Content from the calling host's own first-party boundary.
    | FirstParty
    /// Content produced by a model or agent (`model`, `version`, `id`).
    | Agent of model: string * version: string * id: string
    /// Content supplied by a party outside the calling host's trust boundary.
    | Untrusted of party: string

/// Lowering a service's provenance ceiling by a method's declared `Author`.
[<RequireQualifiedAccess>]
module AnswerTrust =

    /// A contract's `Author` lowers the calling host's ceiling and never raises it (DECISIONS.md D58, D59).
    let lower (serviceCeiling: AnswerTrust) (author: Author) : AnswerTrust =
        match author, serviceCeiling with
        | (Author.Host | Author.Unstated), (AnswerTrust.FirstParty | AnswerTrust.Agent _ | AnswerTrust.Untrusted _) ->
            serviceCeiling
        | Author.Party name, (AnswerTrust.FirstParty | AnswerTrust.Agent _ | AnswerTrust.Untrusted _) ->
            AnswerTrust.Untrusted name

    /// Project lowered answer provenance to `Fuaran.Policy`'s `RequestContext.ProgramAuthor` entity reference.
    let toProgramAuthor (trust: AnswerTrust) : EntityRef option =
        match trust with
        | AnswerTrust.FirstParty -> None
        | AnswerTrust.Agent(model, version, id) ->
            Some {
                EntityType = "Agent"
                Id = model + ":" + version + ":" + id
            }
        | AnswerTrust.Untrusted party ->
            Some {
                EntityType = "ForeignParty"
                Id = party
            }

/// Declarative source for one argument of a compensating RPC invocation.
[<RequireQualifiedAccess>]
type CompensationValue =
    /// Fixed canonical wire value.
    | Literal of value: JVal
    /// Field path read from the forward step's validated arguments object.
    | FromArgument of path: string list
    /// Field path read from the forward step's validated result value (`[]` reads the whole result).
    | FromResult of path: string list

/// Declared compensating RPC endpoint for a `WritesHost` method.
type CompensationSpec = {
    /// Target compensating method name (`<Contract>.<method>`) declared in the projected contract set.
    CompensatingMethod: string
    /// Argument bindings keyed by the compensating method's declared argument names.
    Arguments: Map<string, CompensationValue>
}

/// Optional host metadata attached to one `<Contract>.<method>` during projection.
type MethodAnnotation = {
    /// Declared worst-case quantity or spend weights beyond structural `rpc.calls`, `rpc.mutations`, and `rpc.egress`.
    Quantities: QuantityDeclaration list
    /// Classified destination for `Fuaran.Policy` egress evaluation.
    Destination: RequestDestination option
    /// Optional compensating RPC endpoint for a `WritesHost` method.
    Compensation: CompensationSpec option
}

/// Defaults for `MethodAnnotation`.
[<RequireQualifiedAccess>]
module MethodAnnotation =

    /// No custom quantities, default destination classification, and no declared compensation.
    let empty: MethodAnnotation = {
        Quantities = []
        Destination = None
        Compensation = None
    }

/// Host options controlling contract-set projection.
type ProjectionConfig = {
    /// Default provenance ceiling for contracts not listed in `ContractTrust`.
    DefaultTrust: AnswerTrust
    /// Per-contract provenance ceiling keyed by contract name.
    ContractTrust: Map<string, AnswerTrust>
    /// Per-method annotations keyed by `<Contract>.<method>`.
    Annotations: Map<string, MethodAnnotation>
}

/// Defaults for `ProjectionConfig`.
[<RequireQualifiedAccess>]
module ProjectionConfig =

    /// First-party default ceiling with no overrides or custom annotations.
    let defaults: ProjectionConfig = {
        DefaultTrust = AnswerTrust.FirstParty
        ContractTrust = Map.empty
        Annotations = Map.empty
    }

/// Typed operand inside a zero-loop RPC plan: either a literal wire value or an hygienic dataflow hole bound to a
/// strictly preceding `stepId` and field `path`.
[<RequireQualifiedAccess>]
type ValueExpr =
    /// Inline wire value validated against the target argument's declared `IdlType`.
    | Literal of value: JVal
    /// Hygienic reference to an earlier completed step's result (`path = []` for the whole result, or field path).
    | Hole of stepId: string * path: string list

/// One RPC method invocation inside a zero-loop plan.
type RpcInvocation = {
    /// Unique identifier of this step within the plan.
    StepId: string
    /// Canonical method name `<Contract>.<method>`.
    Method: string
    /// Named arguments, each bound to a literal value or an earlier step's output hole.
    Arguments: Map<string, ValueExpr>
}

/// Closed control structure of a zero-loop `Fuaran.RPC.Program` plan.
[<RequireQualifiedAccess>]
type PlanStep =
    /// Single RPC invocation (`Pure`, `ReadsHost`, or `WritesHost`).
    | Call of invocation: RpcInvocation
    /// Bounded concurrent fan-out of independent non-mutating (`Pure` or `ReadsHost`) invocations.
    | ParallelReads of invocations: RpcInvocation list
    /// Deterministic conditional branch over a boolean expression or hole.
    | Choose of condition: ValueExpr * whenTrue: PlanStep list * whenFalse: PlanStep list

/// Single-turn zero-loop RPC execution plan. Raw intermediate step outputs stay sealed inside the internal store; only
/// `Outputs` are projected into the settled answer.
type RpcPlan = {
    /// Ordered plan steps.
    Steps: PlanStep list
    /// Named final outputs projected from literals or completed step holes.
    Outputs: (string * ValueExpr) list
}

/// Projected entry for one callable `<Contract>.<method>` in a closed `ContractVocabulary`.
type MethodEntry = {
    /// Canonical method name `<Contract>.<method>`.
    Name: string
    /// Identifier-safe union case tag in the companion `Fuaran.Core.Idl` plan schema.
    CaseTag: string
    /// Underlying `Fuaran.RPC` method descriptor.
    Descriptor: MethodDescriptor
    /// Projected `Fuaran.Core.Function` capability at `Placement.Server`.
    Capability: Capability
    /// Effective `Fuaran.Program` effect discriminator (`fuaran.rpc/<Contract>.<method>`).
    EffectKind: string
    /// Host effect axis (`Pure`, `ReadsHost`, or `WritesHost`).
    HostEffect: HostEffect
    /// Determinism factors (`NetworkFactor` plus any declared method determinism factors).
    Determinism: DeterminismSource
    /// Whether the method declares external egress (`Method.Destination` or remote `RequestDestination`).
    ExternalEgress: bool
    /// Classified destination handed to `Fuaran.Policy`.
    Destination: RequestDestination
    /// Effective answer provenance after lowering the host's service ceiling by `Descriptor.Author`.
    AnswerTrust: AnswerTrust
    /// Policy action classes (declared `Authority` unioned with structural `rpc:*` footprint classes).
    ActionClasses: string list
    /// Worst-case leaf quantities (structural `rpc.calls`, `rpc.mutations`, `rpc.egress`, plus host quantities).
    Quantities: QuantityDeclaration list
    /// Optional validated compensating RPC specification for `WritesHost` methods.
    Compensation: CompensationSpec option
}

/// Emitted effect carrier for the `Fuaran.Program.Bounded` witness over `Fuaran.RPC` invocations.
type RpcEffect = {
    StepId: string
    Method: string
    EffectKind: string
    Destination: string option
    CanonicalArguments: string
    /// Effective transitive `Fuaran.Policy` `ProgramAuthor` entities (`Agent` and `ForeignParty`) inherited from the
    /// invoked method, its dataflow-hole dependencies, and any enclosing `Choose` condition holes.
    ProgramAuthors: EntityRef list
}

/// State-axis operation carrier for `Fuaran.Program.Bounded` plan verification and undo classification.
type RpcOp = {
    StepId: string
    Method: string
    IsCompensation: bool
}

/// Sealed execution binding store holding intermediate step results during a single-turn run.
/// Keeping the map internal guarantees intermediate step payloads are never exposed outside the executor.
type PlanStore = internal PlanStore of bindings: Map<string, JVal>

/// Node carrier for `Fuaran.Program.Bounded` tree/walk witnesses over an RPC plan.
type PlanNode = {
    Id: string
    Kind: string
    Action: PlanAction option
    Children: PlanNode list
}

/// Action carrier lowered onto `Fuaran.Program.Bounded.ActionView` for worst-case budget and demanded analysis.
and [<RequireQualifiedAccess>] PlanAction =
    | Sequence of members: PlanAction list
    | Assign of key: string * expr: ValueExpr
    | Choose of condition: ValueExpr * whenTrue: PlanAction * whenFalse: PlanAction
    | Invoke of invocation: RpcInvocation * declaration: LeafDeclaration * programAuthors: EntityRef list

/// Closed projected vocabulary pairing the `Fuaran.Program.Bounded` full witness and companion `Fuaran.Core.Idl` schema.
type ContractVocabulary = {
    /// Canonical contract document identities (`sha256:...`) in ordinal order.
    ContractIdentities: string list
    /// Admitted callable (`MethodShape.Call`) methods keyed by `<Contract>.<method>`.
    Methods: Map<string, MethodEntry>
    /// Non-call (`Stream` or `Job`) method names excluded from synchronous zero-loop plan leaves.
    ExcludedNonCallMethods: string list
    /// Merged `Fuaran.Core.Idl` declaration containing the contract types and closed `RpcPlan` grammar types.
    PlanIdl: Idl
    /// Checked `Fuaran.Core.Idl` witness ready for `Fuaran.Core.Idl.Grammar` constrained-decoding compilation.
    CheckedPlanIdl: CheckedIdl
    /// Closed `Fuaran.Program.Bounded` three-axis witness (`RefusalReading.Halts`).
    Witness: FullWitness<PlanNode, PlanAction, ValueExpr, PlanStore, RpcOp, RpcEffect>
}

/// Why a contract set could not be projected into a closed `ContractVocabulary`.
[<RequireQualifiedAccess>]
type ProjectionFault =
    /// No contract document was supplied.
    | NoContracts
    /// No callable (`MethodShape.Call`) method exists across the supplied contracts.
    | NoCallableMethods
    /// Two contract documents declare the same contract name.
    | DuplicateContract of contract: string
    /// Two contract documents declare incompatible definitions for the same type name.
    | ConflictingTypeDeclaration of typeName: string
    /// An annotation references a method `<Contract>.<method>` absent from the callable contract set.
    | UnknownAnnotatedMethod of methodName: string
    /// A `CompensationSpec` was attached to a non-mutating (`Pure` or `ReadsHost`) method.
    | CompensationOnNonMutatingMethod of methodName: string
    /// A `CompensationSpec` names an unknown or non-callable compensating method.
    | InvalidCompensatingMethod of forwardMethod: string * compensatingMethod: string * reason: string
    /// A `CompensationSpec` leaves required arguments unbound or binds an undeclared argument or invalid path.
    | InvalidCompensationBinding of forwardMethod: string * compensatingMethod: string * detail: string
    /// Merged companion `Fuaran.Core.Idl` schema failed `Declare.check`.
    | PlanIdlInvalid of faults: VocabularyFault list

/// Why a canonical `CheckedPlanIdl` JSON plan document could not be decoded into an `RpcPlan`.
[<RequireQualifiedAccess>]
type PlanDecodeError =
    /// Input text is not valid JSON.
    | InvalidJson of error: DecodeError
    /// JSON structure violates the `CheckedPlanIdl` `RpcPlan` schema at `path`.
    | InvalidStructure of path: string * detail: string
    /// An `RpcCall` case tag does not correspond to any callable method in the projected `ContractVocabulary`.
    | UnknownCallTag of path: string * caseTag: string
    /// An `RpcCall` case carries an argument not declared by the target method.
    | UnknownArgument of path: string * methodName: string * argumentName: string

/// Why a `RpcPlan` is structurally ill-formed before budget or policy evaluation.
[<RequireQualifiedAccess>]
type PlanValidationFault =
    /// A step carries an empty `StepId`.
    | EmptyStepId
    /// Two steps declare the same `StepId`.
    | DuplicateStepId of stepId: string
    /// A step targets an unknown or non-callable method.
    | UnknownMethod of stepId: string * methodName: string
    /// Required arguments of the target method were omitted.
    | MissingRequiredArguments of stepId: string * methodName: string * missing: string list
    /// Undeclared argument names were supplied to the target method.
    | UnknownArguments of stepId: string * methodName: string * unknown: string list
    /// A literal argument fails `Fuaran.RPC` schema or constraint validation.
    | InvalidLiteralArgument of stepId: string * methodName: string * detail: string
    /// A `ValueExpr.Hole` names a step that has not completed strictly before this position.
    | UnboundHoleStep of consumerStepId: string * referencedStepId: string
    /// A `ValueExpr.Hole` navigates a field path incompatible with the producer step's declared result `IdlType`, or
    /// binds a producer type incompatible with the consumer's declared `IdlType`.
    | HoleTypeMismatch of consumerStepId: string * argumentName: string * referencedStepId: string * detail: string
    /// `PlanStep.ParallelReads` contains an empty list or a mutating (`WritesHost`) invocation.
    | InvalidParallelReads of detail: string
    /// A `Choose` branch condition is not a boolean literal or boolean-typed hole.
    | NonBooleanCondition of detail: string
    /// Final `Outputs` contain duplicate field names or an invalid hole reference.
    | InvalidOutputProjection of fieldName: string * detail: string

/// Static undo classification of a validated `RpcPlan` (`Undo.fst` vocabulary).
[<RequireQualifiedAccess>]
type PlanUndoPosture =
    /// Plan performs no uncompensated mutations (`Pure` and `ReadsHost` only).
    | Reversible
    /// Plan performs `WritesHost` mutations and every reachable mutation declares a valid `CompensationSpec`.
    | Compensable
    /// At least one reachable `WritesHost` step declares no `CompensationSpec` (names the first such step).
    | OneWay of firstOneWayStepId: string * methodName: string

/// Pre-execution worst-case resource footprint of a validated `RpcPlan`.
type PlanFootprint = {
    /// Worst-case `Fuaran.Program.Bounded.Budget.actionCascadeCost` step count.
    WorstCaseSteps: int
    /// Worst-case RPC call count (`rpc.calls`).
    WorstCaseCalls: int
    /// Worst-case host-mutating RPC call count (`rpc.mutations`).
    WorstCaseMutations: int
    /// Worst-case external-egress RPC call count (`rpc.egress`).
    WorstCaseEgress: int
    /// Worst-case totals for every custom declared `(name, unit)` quantity across the plan.
    WorstCaseQuantities: (string * UnitOfMeasure * int) list
    /// Complete static `Fuaran.Program.Bounded.DemandedProjection`.
    Demanded: DemandedProjection
    /// Static undo posture (`Reversible`, `Compensable`, or `OneWay`).
    UndoPosture: PlanUndoPosture
}

/// Caller-declared pre-execution budget caps enforced before step 1 runs.
type PlanBudget = {
    MaxSteps: int
    MaxCalls: int
    MaxMutations: int
    MaxEgress: int
    /// Named unit ceilings checked via `Fuaran.Program.Bounded.Demanded.checkProjection`.
    QuantityCeilings: QuantityCeiling list
    /// Maximum concurrent in-flight `ReadsHost` / `Pure` calls during parallel read fan-out (clamped to `>= 1`).
    MaxReadConcurrency: int
}

/// Standard `PlanBudget` presets.
[<RequireQualifiedAccess>]
module PlanBudget =

    /// Conservative multi-tenant defaults (64 steps, 32 calls, 16 mutations, 16 egress calls, 8 parallel reads).
    let defaults: PlanBudget = {
        MaxSteps = 64
        MaxCalls = 32
        MaxMutations = 16
        MaxEgress = 16
        QuantityCeilings = []
        MaxReadConcurrency = 8
    }

/// Offline `Fuaran.Policy.ApprovalGrant` verification context for digest-bound atomic plan co-signing.
type GrantVerifierContext = {
    /// Trusted `kid`-pinned key lookup (`KeyRole.Approver` required; `KeyRole.Worker` and `KeyRole.Issuer` refused).
    KeyLookup: KeyLookup
    /// Cryptographic signature verification witness over `fuaran-grant-v1\0` canonical claims bytes.
    VerifySignature: SignatureVerifier
    /// Expected grant scope token (for example `"rpc.plan.execute"`).
    ExpectedScope: string
    /// Current host clock reading in the grant's timestamp unit.
    Now: int64
    /// Maximum tolerated clock skew (`>= 0L`).
    MaxSkew: int64
    /// Replay-prevention predicate returning `true` when a grant nonce has already been consumed.
    NonceObserved: string -> bool
    /// Optional entity reference of the human/service approver associated with a verified key id (checked against
    /// self-approval by `Principal` or `ProgramAuthor`).
    ResolveApprover: string -> EntityRef option
}

/// Request context for pre-evaluating and executing a `RpcPlan` under `Fuaran.Policy`.
type PlanExecutionContext = {
    /// Calling principal evaluated against `Fuaran.Policy`.
    Principal: EntityRef
    /// Target resource evaluated against `Fuaran.Policy`.
    Resource: EntityRef
    /// Active `Fuaran.Policy` document.
    Policy: PolicyDocument
    /// Pre-execution resource caps and read fan-out concurrency limit.
    Budget: PlanBudget
    /// Current fixed-window policy counters.
    WindowCounters: Map<string, WindowCounter>
    /// Already-consumed grant identifiers.
    ConsumedGrantIds: Set<string>
    /// Optional host clock reading forwarded into `Fuaran.Policy` `RequestContext.Now`.
    Now: int64 option
    /// Optional single atomic `ApprovalGrant` co-signing the whole plan's `planDigest`.
    Grant: (ApprovalGrant * GrantVerifierContext) option
}

/// Whole-plan pre-execution policy verdict computed before step 1 runs.
[<RequireQualifiedAccess>]
type PlanGateVerdict =
    /// Every reachable step is admitted under `Fuaran.Policy` without requiring human approval.
    | Allow of policyHash: PolicyHash * planDigest: string * updatedCounters: Map<string, WindowCounter>
    /// At least one reachable step requires approval and none is denied; pauses once with a single whole-plan digest.
    | NeedsApproval of planDigest: string * policyHash: PolicyHash * gatedSteps: string list
    /// At least one reachable step is denied by `Fuaran.Policy` (names the first denied step and guidance).
    | Deny of stepId: string * methodName: string * guidance: DenialGuidance * policyHash: PolicyHash

/// Why a plan was refused before step 1 executed.
[<RequireQualifiedAccess>]
type PlanRefusal =
    /// Structural, typing, or dataflow-hole scope fault.
    | Validation of faults: PlanValidationFault list
    /// Worst-case step, call, mutation, egress, or custom quantity ceiling exceeded before step 1.
    | OverBudget of detail: string * footprint: PlanFootprint
    /// `Fuaran.Policy` denied a reachable step before step 1.
    | PolicyDenied of stepId: string * methodName: string * guidance: DenialGuidance * policyHash: PolicyHash
    /// Presented `Fuaran.Policy.ApprovalGrant` failed `kid`-pinned signature, role, digest, policy, scope, window, or replay checks.
    | GrantRefused of reason: GrantRefusalReason * planDigest: string
    /// Approver key resolved to the same entity as the calling `Principal` or a step's `ProgramAuthor`.
    | SelfApprovalRefused of approver: EntityRef * planDigest: string

/// Why an admitted plan faulted mid-execution at a concrete step.
[<RequireQualifiedAccess>]
type StepFailure =
    /// Underlying RPC invocation returned a `CallError`, or its reply failed declared `Idl` result decoding.
    | RpcFailed of error: CallError
    /// Concrete hole-resolved arguments violated a dynamic `Fuaran.Policy` clause before the step was sent.
    | DynamicPolicyDenied of guidance: DenialGuidance
    /// Runtime hole path extraction or request encoding failed.
    | ArgumentBindingFailed of reason: string

/// Log-safe record of one reverse-order saga compensation call executed after a mid-plan fault.
type CompensationReceipt = {
    /// Identifier of the committed forward `WritesHost` step being compensated.
    ForStepId: string
    /// Canonical name `<Contract>.<method>` of the compensating RPC endpoint invoked.
    CompensatingMethod: string
    /// Outcome of the compensating RPC call (`Ok ()` when compensated cleanly, `Error callError` on residual failure).
    Outcome: Result<unit, CallError>
}

/// Settled result of a completed zero-loop plan. Raw intermediate step outputs are excluded by construction.
type SettledPlan = {
    /// Projected final output object containing only the plan's declared `Outputs`.
    Output: JVal
    /// Ordered identifiers of steps that executed (never their raw intermediate payloads).
    ExecutedSteps: string list
    /// Domain-separated `sha256:` digest of the executed plan, contracts, policy hash, principal, and resource.
    PlanDigest: string
    /// Content hash of the `Fuaran.Policy` document under which the plan executed.
    PolicyHash: PolicyHash
    /// Updated fixed-window policy counters after admission.
    UpdatedCounters: Map<string, WindowCounter>
    /// Single-use `ApprovalGrant` nonce consumed during admission or dynamic step authorization (`None` when no grant was consumed).
    ConsumedGrantNonce: string option
    /// Pre-evaluated worst-case footprint of the plan.
    Footprint: PlanFootprint
}

/// Structured report when plan execution pauses awaiting a single atomic `ApprovalGrant` before any host mutation runs.
type PausedPlan = {
    /// Domain-separated `sha256:` whole-plan digest to be co-signed by an `ApprovalGrant`.
    PlanDigest: string
    /// Content hash of the `Fuaran.Policy` document under which the plan was evaluated.
    PolicyHash: PolicyHash
    /// Identifiers of steps requiring approval.
    GatedSteps: string list
    /// Pre-evaluated worst-case footprint of the plan.
    Footprint: PlanFootprint
    /// Fixed-window policy counters reflecting any read-only prefix admitted before the pause.
    UpdatedCounters: Map<string, WindowCounter>
    /// Single-use `ApprovalGrant` nonce consumed (`None` while paused awaiting approval).
    ConsumedGrantNonce: string option
}

/// Structured report when an admitted plan faults mid-run and triggers reverse-order prefix compensation.
type FaultedPlan = {
    /// Identifier of the step that faulted.
    FailedStepId: string
    /// Canonical method name of the step that faulted (or branch step identifier).
    FailedMethod: string
    /// Typed mid-plan failure reason.
    Failure: StepFailure
    /// Identifiers of steps that completed (or committed on the wire as `WritesHost` before reply-decode or
    /// compensation-preparation failure).
    ExecutedSteps: string list
    /// Reverse-order compensation receipts for all committed `WritesHost` steps in the prefix before the fault.
    Compensations: CompensationReceipt list
    /// Whole-plan digest.
    PlanDigest: string
    /// Updated fixed-window policy counters reflecting steps admitted before the fault.
    UpdatedCounters: Map<string, WindowCounter>
    /// Single-use `ApprovalGrant` nonce consumed before the fault (`None` when no grant was consumed).
    ConsumedGrantNonce: string option
}

/// Complete outcome of single-turn `Fuaran.RPC.Program` execution.
[<RequireQualifiedAccess>]
type PlanOutcome =
    /// Plan passed all pre-execution checks and settled to its projected final `Output` in one turn.
    | Settled of SettledPlan
    /// Plan contains one or more approval-gated leaves and no grant was supplied; zero `WritesHost` mutations ran.
    | NeedsApproval of PausedPlan
    /// Plan failed validation, budget, policy, or `ApprovalGrant` verification before any `WritesHost` mutation ran.
    | Refused of refusal: PlanRefusal
    /// Plan was admitted, faulted at a step mid-run, and executed reverse-order compensation over the committed prefix.
    | Faulted of FaultedPlan

/// Transport-neutral invocation seam for executing one validated `Fuaran.RPC` call (`MethodDescriptor -> canonicalRequestJson -> Async<Result<replyJsonOption, CallError>>`).
type RpcInvoker = MethodDescriptor -> string -> Async<Result<string option, CallError>>
