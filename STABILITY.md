# Stability

The version record of this repository's packages, `Fuaran.RPC`, `Fuaran.RPC.Generator`, `Fuaran.RPC.Client`,
`Fuaran.RPC.Server`, `Fuaran.RPC.MVU` and `Fuaran.RPC.Program`. All six ship at the one `<Version>` in
`Directory.Build.props`. Newest first.

## How a change moves the version

The public surface of `Fuaran.RPC` is every public type and module of the package: `RefusalReason`, `DecodeSubject`,
`Category`, `CallError` (the type and the module), `Envelope`, `Negotiation`, `Author`, `DocumentFault`,
`ContractDocument` (the type and the module), `MethodDescriptor` (the type and the module), `Arguments`, `Request`,
`Reply`, and the binding seam: `ResultBinding`, `MethodBinding`, `Call`, `ReadCall`, `DispatchEntry` and
`MethodRegistration` (each the type and the module); for the binary profile, `CborItem`, `Cbor`, `Utf8`, `Encoding`
(the type and the module) and `BinaryCodec` (the type and the module); and, for the further profiles, `BatchCall`,
`CallReply`, `Batch`, `Frame`, `FrameReader`, `Stream`, `JobState`, `Job`, `ReadStream`, `StreamEntry` (the type and the
module), `ReadJob` and `JobEntry` (the type and the module).

The public surface of `Fuaran.RPC.Generator` is what a build depends on: the command line of `fuaran-rpc`, its exit
codes, the names of the refusals, the names of the files it writes, and every name in those files that code written
against them uses (the modules, members and types of `Contract.fs`, and the exports of `client.ts`). The text of a
generated file is not surface beyond that: a build that holds committed output with `--check` regenerates it when it
takes a new version of the tool.

The public surface of `Fuaran.RPC.Client` is the records `Client` and `BatchItem`, the type `StreamStop` and the module
`Client`. The public surface of `Fuaran.RPC.Server` is the records
`ServerRequest`, `ServerReply`, `BinaryServerReply`, `CallAdmission`, `Admission`, `StreamingReply`, `JobSnapshot`,
`JobRecord` (the type and the module) and `JobStore`, `ServerHost` (the type and the module), the unions
`BodyLimit`, `AdmissionKind`, `RecordedReply`, `AdmissionResult`, `CallOutcome`, `RegistrationFault`, `ServerAnswer`
and `JobMoveRefusal`, the types `ServerTable` (whose representation is private) and `JobMemory` (the type and the
module), and the module `Server`. What either
sends or answers on the wire is surface too, under the rule for readers and writers below.

The public surface of `Fuaran.RPC.MVU` is the type `Session` (whose representation is private) and the modules
`Session` and `IdempotencyKey`; the records `BatchElement` and `BatchSender`, the abbreviation `ElementReply` and the
module `BatchSender`; the type `ReadCache`; the module `MethodKind`; the union `PerformerReport`; the record
`PerformerOptions`; and the type and the module `Performer`. The text of an idempotency key and the ids of the kinds
are surface too: a host's stored grants and a server's records name them.

The public surface of `Fuaran.RPC.Program` is the unions `AnswerTrust`, `CompensationValue`, `ValueExpr`, `PlanStep`,
`PlanAction`, `ProjectionFault`, `PlanValidationFault`, `PlanUndoPosture`, `PlanGateVerdict`, `PlanRefusal`,
`StepFailure` and `PlanOutcome`; the records `CompensationSpec`, `MethodAnnotation`, `ProjectionConfig`,
`RpcInvocation`, `RpcPlan`, `MethodEntry`, `RpcEffect`, `RpcOp`, `PlanNode`, `ContractVocabulary`, `PlanFootprint`,
`PlanBudget`, `GrantVerifierContext`, `PlanExecutionContext`, `CompensationReceipt`, `SettledPlan` and `FaultedPlan`;
the type `PlanStore` (whose representation is internal) and the abbreviation `RpcInvoker`; and the modules
`AnswerTrust`, `MethodAnnotation`, `ProjectionConfig`, `PlanBudget`, `ProgramProjector`, `PlanGate`, `RpcInvoker` and
`ProgramExecutor`. The effect-kind prefix (`fuaran.rpc/`) and the plan-digest domain separator (`fuaran-core-v1\0`) are
surface too: stored policy documents and signed approval grants bind to them.

- **A new case of a closed union** (`CallError`, `RefusalReason`, `DecodeSubject`, `Category`, `Author`,
  `DocumentFault`, `ResultBinding`, `CborItem`, `Encoding`, `Frame`, `JobState`, `BodyLimit`, `AdmissionKind`,
  `RecordedReply`, `AdmissionResult`, `CallOutcome`, `RegistrationFault`, `ServerAnswer`, `JobMoveRefusal`,
  `PerformerReport`, `AnswerTrust`,
  `CompensationValue`, `ValueExpr`, `PlanStep`, `PlanAction`, `ProjectionFault`, `PlanValidationFault`,
  `PlanUndoPosture`, `PlanGateVerdict`, `PlanRefusal`, `StepFailure`, `PlanOutcome`) breaks every exhaustive match over
  it, and **a new field of a record** (`ContractDocument`, `MethodDescriptor`, `MethodBinding`, `Call`, `ReadCall`,
  `DispatchEntry`, `MethodRegistration`, `BinaryCodec`, `BatchCall`, `Job`, `ReadStream`, `StreamEntry`, `ReadJob`,
  `JobEntry`, `Client`, `BatchItem`,
  `ServerRequest`, `ServerReply`, `BinaryServerReply`, `CallAdmission`, `Admission`, `ServerHost`, `StreamingReply`,
  `JobSnapshot`, `JobRecord`, `JobStore`, `BatchElement`,
  `BatchSender`, `PerformerOptions`, `CompensationSpec`, `MethodAnnotation`, `ProjectionConfig`, `RpcInvocation`,
  `RpcPlan`, `MethodEntry`, `RpcEffect`, `RpcOp`, `PlanNode`, `ContractVocabulary`, `PlanFootprint`, `PlanBudget`,
  `GrantVerifierContext`, `PlanExecutionContext`, `CompensationReceipt`, `SettledPlan`, `FaultedPlan`) breaks every
  construction of it. Both are breaking, though both are additions, and move the minor version while this repository
  is on 0.x. A new field of a seam record also breaks every file an earlier generator wrote, so it is taken together
  with the generator that writes it.
- **A generated name that is renamed or removed, a generated member whose signature changes, a refusal that is renamed,
  or an exit code that changes meaning** is breaking for the generator. A new file, a new member beside the existing
  ones, or a new refusal is additive.
- **A change to what a reader accepts or refuses, or to the text a writer writes,** changes the wire: breaking, and
  recorded in `DECISIONS.md` beside the specification version it follows. For the server core that includes the
  order of its checks and the status it answers each with; for the client, when it sends a call again.
- **A move of the specification pin** (`<FuaranRpcSpecificationCommit>`) is the version's class of the specification
  change it adopts.
- **A new function beside the existing ones** is additive.
- **A fix that moves no public name and no wire text,** a dependency's floor that moves for a fix included, moves the
  patch version: a released version names one set of packages, so even this cannot ride it.

A draft slot (untagged, unpublished) carries an additive change without moving its number; a change of a higher class
than the slot already holds advances it.

## 0.4.0

Draft (untagged, unreleased), all seven packages (`Fuaran.RPC.AspNetCore` added). Breaking on 0.x: `Fuaran.RPC` adds `Envelope.tryToJson`, the `ReadJob`
and `JobEntry` binding seam, bounded linear `Stream` framing (`DefaultMaxFrameBytes`, `feedWithMaxBytes`,
`readWithMaxBytes`), and the total W3C Trace Context v00 reader (`Trace`),
`Fuaran.RPC.Client` adds `Client.MaxFrameBytes`, `Client.withMaxFrameBytes`, `Client.readStreamWithMaxBytes`,
`Client.withTraceparent`, `Client.HeaderProvider`, `Client.withHeaderProvider`, and `Client.withDynamicHeaders`
(with reserved-header protection, ambient `Async.CancellationToken` retry linking, total stream `Abandon` cleanup, and
`MaxFrameBytes`-bounded non-200 error draining),
`Fuaran.RPC.Generator` changes the generated F# server member signature and `<Contract>.jobs` type for methods of shape
`job`, adds `Refresh` to generated `<Contract>Query` unions and routes it through `Performer.refreshQuery`, and fixes
large-payload CBOR encoding, canonical float re-encoding, `"__proto__"` record decoding, and empty
`serves` handling in `Templates/client-runtime.ts`, `Fuaran.RPC.MVU` changes `Performer.Query` / `Performer.query` so
a query started while an answer is held within its cache lifetime sends no request (adding `Performer.RefreshQuery` and
`Performer.refreshQuery` for the opt-in), and `Fuaran.RPC.Server` changes `ServerHost.MaxBodyBytes` from `int option` to `BodyLimit` (`Bytes` or `Unbounded`,
required by `ServerHost.defaults`), splits `Admission` into `Method`, `Kind` (`AdmissionKind.Call` with
`CallAdmission`, or `AdmissionKind.Watch`), and `Traceparent: string option`, admits every `$watch` through `ServerHost.Admit` before reading job state,
changes `ServerHost.Admit` to return
`AdmissionResult<'Context>` (`Run`, `Refuse`, or `Replay` of a `RecordedReply`), adds `ServerHost.Complete` (taking
`CallOutcome`), `ServerHost.noComplete`, and `ServerHost.withComplete`, adds `ServerHost.OnFault` (`string -> 'Principal -> string option -> exn -> unit`, `ServerHost.noFault`,
`ServerHost.withOnFault`) and `Server.statedTraceparent`, guards every host-supplied argument decoder (`Decode(Arguments, InvalidJson)`) and host call,
and stops cancelled calls, batches, and streams as cancelled without invoking `OnFault`, adds
`ServerHost.BatchConcurrency` (and the `ServerHost` module) to overlap contiguous read-only `$batch` calls across
`WritesHost` barriers, renders `Server.errorReply` in a single pass, replaces the concrete `JobStore` class with the
four-act `JobStore<'Principal>` record port (`JobSnapshot`, `JobRecord`, `JobMoveRefusal`) and its bounded thread-safe
in-memory witness `JobMemory<'Principal>` (`Jobs.fs`, with $O(1)$ waiter unsubscription, isolated callback wakeup, and
optional `maxActive` active-job ceilings) while moving job computation scheduling onto
`ServerHost.ScheduleJob` (`ServerHost.scheduleBackground` by default, `ServerHost.scheduleNow`,
`ServerHost.withScheduleJob`), awaiting `ServerHost.Complete` on the initial `Queued` job document before scheduling
off-thread `ExecutionContext`-isolated job work, refreshing `pumpProgress` snapshots on `Conflict`, reporting
`JobStore` errors to `ServerHost.OnFault`, validating all call, batch, job, watch, and replayed replies totally and
sanitising forbidden `Decode(DecodeSubject.Reply, _)` errors, replacing `'Principal: equality` on `$watch` with
`ServerHost.SameOwner` (`defaultsWithSameOwner`, `withSameOwner`, `structuralOwner`, `ownerBy`), adding
server-abandonment `Frame.Failed CallError.Cancelled` stream termination (`ServerHost.ServerAbandon`,
`ServerHost.withServerAbandon`, `StreamingReply.BodyWithServerAbandon`, `StreamingReply.write`), exposing
`BinaryServerAnswer`, `Server.serveAll`, `Server.contracts`, and `Server.routes`, updating `Server.registerProfiles` and `RegistrationFault`, and adds the `.NET`-only
`Fuaran.RPC.AspNetCore` HTTP adapter package (`IdentifyResult`, `RpcAdapter`, including `writeBinaryAnswer`,
`claimsOwnerKey`, `sameClaimsOwner`, Kestrel `Unbounded` body-limit preservation, `int64`/negative `BodyLimit.Bytes`
handling, pre-body checks and `ContentLength` fast-fail, `Connection: close` on unread `413`, query/fragment-safe
`rawRequestPath` and `X-Forwarded-Prefix` `PathBase` routing, `ClaimsPrincipal` `$watch` identity, `ApplicationStopping`
graceful stream termination, `Response.HasStarted` guards, `ILoggerFactory` logging, and root `"/"` contract-prefix
route scoping) over `Fuaran.RPC.Server`, and raises the specification pin
to `0.6.0` with closed parameterised `records` and `unions` (`Option<T>`, `Page<T>`), RFC 9110 `Accept` / `Content-Type`
grammar and CBOR depth-513 check-order alignment, `request/traceparent` corpus certification, and strict wire-subset
validation at `ContractDocument.read`, and hardens `Fuaran.RPC.Program` with transitive data/control-flow provenance
taint (`PlanAction.Invoke`, `RpcEffect.ProgramAuthors`), direct `(IdlType, ArgumentConstraint)` literal and directional
optionality validation, `NeedsApproval` and pointwise-max `Choose` `WindowCounters` accounting, UTF-8 `PayloadBytes`,
dynamic `executeWithSecondary` / `evaluatePolicyWithSecondary` grant verification, `PausedPlan`,
`ConsumedGrantNonce`, and partial `FaultedPlan.UpdatedCounters` outcome reporting, fault- and cancellation-total
`runBoundedParallel` and guarded `RpcInvoker` execution, pre-compensation `ExecutedSteps` recording for committed
`WritesHost` calls, public `CheckedPlanIdl` `ProgramProjector.encodePlan` / `decodePlan` (`PlanDecodeError`),
iterative `CaseTag` disambiguation, and commutative/associative `ProgramProjector.mergeHardenPolicy`
(DECISIONS D60, D61, D62, D63, D64, D65, D66, D67, D68, D69, D70, D71, D72, D73, D74, D75, D76, D77). No existing
monomorphic method or corpus-pinned wire value changes its bytes.

- **`Fuaran.RPC.Client` — dynamic per-call header / `traceparent` provider, reserved-header protection, ambient `Async.CancellationToken` retry linking, total stream `Abandon` cleanup, and `MaxFrameBytes`-bounded non-200 error draining**
  (`fuaran-core#1034`, DECISIONS D77, amending D14 and D69). Additive on the untagged `0.4.0` draft (requires zero
  `Fuaran.Transport` pin raise; `Client` gains `HeaderProvider: (unit -> Async<(string * string) list>) option`
  defaulting to `None` in `Client.create`): `Client.withHeaderProvider` and `Client.withDynamicHeaders` invoke a
  per-call header provider once per logical request across `send`, `sendBinary`, `sendBatch`, `startJob`, `stream`,
  and `watch`, validating `traceparent` through `Trace.tryRead` (clearing stale or malformed values), deduplicating
  caller headers case-insensitively (dynamic overrides static), and preventing static or dynamic user headers from
  overriding or duplicating protocol-owned `Content-Type`, `Accept`, `Fuaran-Rpc-Schema`, and reserved `Fuaran-Rpc-*`
  headers (plus stripping `Fuaran-Rpc-Idempotency-Key` on `$batch`, `stream`, `$watch`, `startJob`, and `sendBatch`'s
  alone sends while deduplicating it on direct unary `request`/`binaryRequest`). `Client.create`'s default retry sleep
  and `Client`'s retry execution link the calling workflow's ambient `Async.CancellationToken` so cancelling the
  caller aborts in-flight backoff waits immediately on `.NET` and Fable / Node. `Client.readStreamWithMaxBytes`
  attaches `StreamStop` before branching on `StatusCode`, runs `response.Abandon()` in `finally` on every non-200,
  wrong-media-type, limit-exceeded, stopped, or throwing exit, and bounds non-200 `drained` error-body reading by
  `maxFrameBytes` (`Stream.DefaultMaxFrameBytes` = 4 MB by default) with `stop.IsStopped` checks and total
  `response.Next()` exception catching (`Decode(Reply, LimitExceeded)` / `Transport`).

- **`Fuaran.RPC.Program` — fault- and cancellation-total `runBoundedParallel` and `RpcInvoker`, pre-compensation `ExecutedSteps` recording, `ProgramProjector.encodePlan`/`decodePlan`, iterative `CaseTag` disambiguation, and order-independent `HardenPolicy` merging**
  (`fuaran-core#1033`, DECISIONS D76, amending D59 and D75). Strictly additive on the untagged `0.4.0` draft (zero
  existing types or signatures broken): `Types.fs` adds `PlanDecodeError`, and `ProgramProjector` adds
  `encodePlanJson`, `encodePlan`, `decodePlanJson`, `decodePlan` (canonical `CheckedPlanIdl` JSON round-tripping all
  `PlanStep` and `ValueExpr` constructors for cross-process `NeedsApproval` resumption), and `mergeHardenPolicy`
  (commutative, associative, idempotent `Fuaran.Core.Idl.HardenPolicy` lattice merge folded across all input documents
  in `projectWith`, alongside iterative fixed-point `CaseTag` disambiguation and canonically sorted `Defaults`).
  `ProgramExecutor`'s `runBoundedParallel` is rewritten over `Async.StartWithContinuations` plus
  `CancellationToken.Register` under one completion latch so throwing or cancelled parallel branches settle promptly
  on `.NET` and Fable / Node; `RpcInvoker.ofHandlers` and all `ProgramExecutor` invocation sites (including
  `runCompensations`) guard synchronous/asynchronous throws into typed `CallError.Rejected(Category.System, ...)` and
  internal branch cancellations into `CallError.Cancelled`; and committed `WritesHost` steps are appended to
  `ExecutedSteps` immediately on wire `Ok` before reply decoding and `prepareCompensation`.

- **`Fuaran.RPC.Program` — transitive data and `Choose` provenance taint, exact `(IdlType, ArgumentConstraint)` literal and directional optionality validation, `NeedsApproval`/`Choose` `WindowCounters` accounting, UTF-8 `PayloadBytes`, dynamic grant verification, and consumed-nonce / partial-counter outcome reporting**
  (`fuaran-core#1032`, DECISIONS D75, amending D59 and D72). Breaking on the untagged `0.4.0` draft: `RpcEffect` gains
  `ProgramAuthors: EntityRef list`, `PlanAction.Invoke` widens to
  `Invoke of invocation: RpcInvocation * declaration: LeafDeclaration * programAuthors: EntityRef list`,
  `PlanOutcome.NeedsApproval` changes from a 4-tuple to `NeedsApproval of PausedPlan` (`PlanDigest`, `PolicyHash`,
  `GatedSteps`, `Footprint`, `UpdatedCounters`, `ConsumedGrantNonce`), `SettledPlan` gains
  `ConsumedGrantNonce: string option`, `FaultedPlan` gains `UpdatedCounters: Map<string, WindowCounter>` and
  `ConsumedGrantNonce: string option`, and unsound plans or compensations previously admitted through placeholder
  sampling, `Option<T> -> T` bindings, laundered upstream `ForeignParty`/`Agent` taint, unadvanced `NeedsApproval`
  window counters, or UTF-16 `PayloadBytes` under-counting are now refused before step 1 runs (while mutually exclusive
  `PlanStep.Choose` branches combine `WindowCounters` by pointwise maximum instead of summing sequentially). Additive:
  `PlanGate.evaluatePolicyWithSecondary` and `ProgramExecutor.executeWithSecondary` compose a tighten-only secondary
  `PolicyRequest -> PolicyVerdict` gate on concrete runtime arguments and verify `context.Grant` lazily via
  `verifyAtomicGrant` when dynamic hole evaluation triggers `NeedsApproval`.

- **`Fuaran.RPC.AspNetCore` and `Fuaran.RPC.Server` — Kestrel body-limit safety, raw-path `?`/`#` and `X-Forwarded-Prefix` routing, `ClaimsPrincipal` `$watch` identity, `401` + `WWW-Authenticate` challenges, `ApplicationStopping` graceful streaming, `Response.HasStarted` / `ILoggerFactory` hardening, and root `"/"` multi-table route scoping**
  (`fuaran-core#1031`, DECISIONS D74, amending D71 and D73). Breaking on the untagged `0.4.0` draft:
  `RpcAdapter.mapAsync`'s `identify` callback changes from `HttpContext -> Async<Result<'Principal, CallError>>` to
  `HttpContext -> Async<IdentifyResult<'Principal>>` (`IdentifyResult.Principal`,
  `IdentifyResult.Unauthenticated of message: string * challenge: string option` answering HTTP `401` with a canonical
  `Auth` envelope and optional `WWW-Authenticate` header, and `IdentifyResult.Refuse of CallError` sanitising forbidden
  `Decode(DecodeSubject.Reply, _)`). Under `BodyLimit.Unbounded`, `IHttpMaxRequestBodySizeFeature.MaxRequestBodySize`
  is preserved intact (catching Kestrel `BadHttpRequestException` `413` as canonical `413 LimitExceeded` +
  `Connection: close` on HTTP/1.x); under `BodyLimit.Bytes limit`, negative values clamp to `0`, cap arithmetic widens
  to `int64` (`int64 (max 0 limit) + 1L` for `Int32.MaxValue`), checks 1 to 5 and
  `Request.ContentLength > Nullable(int64 limit)` fast-fail before buffering, and unread `413` replies set
  `Connection: close` on HTTP/1.x. `rawRequestPath` strips `?` and `#` before scanning authority slashes, and
  `RpcAdapter.tryRoute` handles both `UsePathBase` and reverse-proxy `X-Forwarded-Prefix` `PathBase`. Additive:
  `RpcAdapter.claimsOwnerKey` and `RpcAdapter.sameClaimsOwner` (auto-upgraded on `ClaimsPrincipal` hosts carrying
  reference-equality `SameOwner`, never matching unauthenticated/anonymous principals), `IHostApplicationLifetime.ApplicationStopping`
  wired into `StreamingReply.write` (`BodyWithServerAbandon`) so graceful shutdown emits `Frame.Failed CallError.Cancelled`,
  `Response.HasStarted` fallback guards and `ILoggerFactory` error logging for unhandled `identify`, response-write, and
  mid-stream write exceptions, `Server.contracts` and `Server.routes` in `Fuaran.RPC.Server`, and root `"/"` endpoint
  scoping to `/<Contract>/{**route}` (plus single root `/$batch` and `/$watch` registration per `IEndpointRouteBuilder`)
  so multiple `RpcAdapter.map*` tables and sibling endpoints compose without `AmbiguousMatchException`.

- **`Fuaran.RPC.Server` and `Fuaran.RPC.AspNetCore` — job durability ordering, off-thread `ExecutionContext` isolation, total reply/replay validation, `ServerHost.SameOwner`, server-abandonment `cancelled` frames, `Server.serveAll`, and `JobMemory` hardening**
  (`fuaran-core#1030`, DECISIONS D73, amending D15, D16, D65, D66, D67, D68, D70 and D71). Breaking on 0.x:
  `ServerHost<'Principal, 'Context>` gains `SameOwner: 'Principal -> 'Principal -> bool` and
  `ServerAbandon: CancellationToken`, `ServerHost.defaults` changes its default `ScheduleJob` from
  `ServerHost.scheduleNow` to `ServerHost.scheduleBackground` (hopping off the calling thread via
  `ThreadPool.UnsafeQueueUserWorkItem` with suppressed `ExecutionContext` flow on `.NET` and yielding via
  `Async.Sleep 0` under Fable so job prefixes neither block HTTP responses nor capture request `AsyncLocal`s;
  `ServerHost.scheduleNow` remains for deterministic synchronous tests), `StreamingReply` gains
  `BodyWithServerAbandon: CancellationToken -> (byte[] -> Async<bool>) -> Async<unit>` (with `StreamingReply.write`),
  and `Server.serveProfiles`, `Server.serveAll`, and `RpcAdapter` (`serve`, `mapProfiles`, `mapAsync`, `map`) drop the
  `'Principal: equality` constraint and compare `$watch` ownership through guarded `ServerHost.SameOwner`
  (`ServerHost.defaultsWithSameOwner`, `ServerHost.withSameOwner`, `ServerHost.structuralOwner`, `ServerHost.ownerBy`).
  On job creation, `ServerHost.Complete` is awaited on the initial `JobState.Queued` document strictly before
  `ServerHost.ScheduleJob` runs, cleaning up the unscheduled record to terminal `JobState.Failed` without running job
  work if `Complete` throws or cancels; `pumpProgress` re-reads `JobStore.Read` on `JobMoveRefusal.Conflict`; and
  non-cancelled `JobStore` `Result.Error`, `Unavailable`, and unexpected `InvalidTransition` outcomes report once to
  `ServerHost.OnFault`. Every call, `$batch` member, job terminal outcome, `$watch` frame, `stream` item, `entry.Read`
  refusal, `AdmissionResult.Refuse`, and `AdmissionResult.Replay` (`Result`, `Job`, `Error`) validates canonical JSON
  renderability and sanitises forbidden `CallError.Decode(DecodeSubject.Reply, _)` errors per call to
  `CallError.Rejected(Category.System, ...)`. Cancelling `ServerHost.ServerAbandon` or
  `StreamingReply.BodyWithServerAbandon` while the caller remains connected stops in-flight stream producers and watch
  waiters without faulting, emits `Frame.Failed CallError.Cancelled`, and leaves watched jobs running. Additive:
  `BinaryServerAnswer`, `Server.serveAll`, `RpcAdapter.writeBinaryAnswer`, and `JobMemory` `$O(1)$` dictionary waiters,
  `try/finally`-isolated callback notifications, and optional `maxActive` ceilings (`5`-argument `JobMemory`
  constructor, `JobMemory.storeWithMaxActive`, `JobMemory.storeWithLimits`).

- **`Fuaran.RPC`, `Fuaran.RPC.Generator`, and `Fuaran.RPC.Program` — specification `0.6.0` pin, `request/traceparent` corpus certification, closed parameterised `records` and `unions` on `Fuaran.Core 0.48.0`, and strict wire-subset admission**
  (`fuaran-core#1029`, DECISIONS D72, amending D9, D49, D50 and D63). `<FuaranRpcSpecificationCommit>` advances from
  `0.4.0` (`f6e92944`) across `0.5.0` to `0.6.0` (`efa39379`). `Corpus.fs` adds `StatedTraceparent` (`"request",
  "table"`) certifying `Trace.tryRead` and `Server.statedTraceparent` against `corpus/request/traceparent.json`.
  `Negotiation.encoding` and `Negotiation.admits` (`Negotiation.fs`) enforce RFC 9110 section 12.5.1 specificity-first
  `q=0` exclusion, section 12.4.2 `0*3DIGIT` unquoted `qvalue` grammar, single `charset=utf-8` on `Content-Type`, and
  refusal of unclosed quotes, duplicate `charset`, and duplicate `q` across `Content-Type` and `Accept` (`41` corpus
  cases). `Cbor.read` (`Cbor.fs`) and the TypeScript client runtime's `readItem` (`Templates/client-runtime.ts`) check
  nesting depth `513` (`LimitExceeded`) immediately on opening an array or map head before reading item bytes
  (`corpus/binary/reject-nesting-truncated.cbor`). Closed instantiations of parameterised `TRecord(name, args)` and
  `TUnion(name, args)` (including non-field `Option<T>` and `Page<T>`) now bind and substitute `TypeParams` end to end
  across JSON, CBOR (`BinaryImage.toWire`/`ofWire`), `Fuaran.RPC.Program` (`PlanSchema.resolveTypePath` and
  `sampleJsonForType`), F# and MVU codegen (`FSharpBinding.hostType`), and the TypeScript client runtime
  (`Templates/client-runtime.ts`, with `tests/goldens/inventory/client.ts` regenerated). Breaking on 0.x for previously
  admitted non-wire documents: `ContractDocument.read` (`ContractDocument.fs`) now substitutes bound type parameters up
  to `MaxTypeDepth` (`64`) and exhaustively refuses `THosted`, `TJson`, `TNode`, `TKind`, `TOp`, `TClosure`, `TFn`,
  `TOpaque`, unbound `TVar`, type-argument arity mismatches, and `Optionality.HostOnly` record or union-case fields at
  load time (`DocumentFault.NoWireForm` / `DocumentFault.Unreadable` `SchemaFault`).

- **`Fuaran.RPC.AspNetCore` — thin ASP.NET Core endpoint adapter for `Fuaran.RPC.Server`**
  (`fuaran-core#822`, DECISIONS D71). Additive new `.NET`-only package (`namespace Fuaran.RPC.AspNetCore`,
  `<FrameworkReference Include="Microsoft.AspNetCore.App" />`, depending on `FSharp.Core`, `Fuaran.RPC`, and
  `Fuaran.RPC.Server` only and shipping no `fable/` sources; `Fuaran.RPC.Server` continues to reference zero web
  frameworks). `RpcAdapter` maps `HttpContext` to `ServerRequest` (`tryRoute`, RFC 9110 OWS-only `readHeaders`, and
  `ServerHost.MaxBodyBytes`-bounded `readRequest`) and writes `ServerReply`, `BinaryServerReply`, `StreamingReply`, and
  `ServerAnswer` back (`writeReply`, `writeBinaryReply`, `writeStreamingReply`, `writeAnswer`, `serve`), disabling
  response buffering (`IHttpResponseBodyFeature.DisableBuffering`), flushing each `stream` and `$watch` frame as it is
  produced, and linking `HttpContext.RequestAborted` so reader disconnects stop stream producers and clean up watch
  waiters without faulting. `RpcAdapter.map` (plus `mapAsync`, `mapCore`, `mapBinary`, and `mapProfiles`) maps a route
  prefix onto a registered `ServerTable` across the core JSON, binary CBOR, `$batch`, `stream`, `job` start, and
  `$watch` profiles while leaving principal identification, authority, policy, audit, rate limits, replay records, and
  job storage to the host.

- **`Fuaran.RPC.Server` — four-act `JobStore<'Principal>` port, `JobMemory<'Principal>` witness, and `ServerHost.ScheduleJob`**
  (`fuaran-core#995`, DECISIONS D70, amending D15, D35, D60 and D68). Breaking on 0.x: `JobStore<'Principal>` moves to
  `src/Fuaran.RPC.Server/Jobs.fs` (packed under `fable/Jobs.fs`) and changes from a concrete class holding computation
  and a `Dictionary` to a four-act record port (`Start`, conditional `Move` over `JobSnapshot` answering
  `Result<JobSnapshot, JobMoveRefusal>`, `Read` answering `JobRecord<'Principal> option` without comparing `'Principal`,
  and `Wait` advancing past a seen `JobSnapshot` with `CancellationToken` waiter cleanup). `JobMemory<'Principal>` (and
  `JobMemory.store`, `JobMemory.storeWith`, `JobMemory.DefaultFinishedHold` = 15 minutes,
  `JobMemory.DefaultMaxFinished` = `1024`, and `memory.Forget`) provides the thread-safe, retention-bounded in-memory
  witness. `ServerHost<'Principal, 'Context>` gains `ScheduleJob: (unit -> unit) -> unit` (`ServerHost.scheduleNow` in
  `ServerHost.defaults`, `ServerHost.withScheduleJob`), and `Server.serveProfiles` takes the host-filled
  `JobStore<'Principal>` port without constructing a store of its own, runs job work and serialised progress updates in
  the server core (leaving any terminal state another mover landed first intact), and compares `record.Owner = principal`
  on `$watch`.

- **`Fuaran.RPC`, `Fuaran.RPC.Server`, and `Fuaran.RPC.Client` — W3C `traceparent` reader, server propagation to `Admission`, `Complete`, and `OnFault`, and `Client.withTraceparent`**
  (`fuaran-core#987`, DECISIONS D69, amending D15, D16, D65, D66 and D67). Additive in `Fuaran.RPC` (`Trace` module in
  `src/Fuaran.RPC/Trace.fs`: `Header`, `Length`, `isTraceparent`, `tryRead`, `tryFromHeaders`, total on .NET and
  Fable) and `Fuaran.RPC.Client` (`Client.withTraceparent: string -> Client -> Result<Client, string>`, validating via
  `Trace.tryRead` and replacing any existing `traceparent` header case-insensitively). Breaking on 0.x in
  `Fuaran.RPC.Server`: `Admission` gains `Traceparent: string option` (handed to both `ServerHost.Admit` and
  `ServerHost.Complete`), `ServerHost.OnFault` changes from `string -> 'Principal -> exn -> unit` to
  `string -> 'Principal -> string option -> exn -> unit` (with `ServerHost.noFault` and `ServerHost.withOnFault`
  updated), and `Server.statedTraceparent` is added beside `statedVersion` and `statedKey`. Every single call (JSON and
  CBOR), `$batch` member (sharing the batch request's header), `job` start and background job work, `stream` opening
  and frame producer, and `$watch` (carrying its own request's header) passes the validated `traceparent` (or `None`
  when absent, malformed, or repeated) to admission, completion, and fault reporting without altering a single wire
  reply byte.

- **`Fuaran.RPC.Server` — bounded finished-job hold duration and count on `JobStore`** (`fuaran-core#966`, DECISIONS
  D68, amending D39 and D60). Additive (source- and binary-compatible with existing 2-argument callers):
  `JobStore<'Principal>` gains a 5-argument constructor
  `(mint: unit -> string, schedule: (unit -> unit) -> unit, clock: unit -> TimeSpan, holdDuration: TimeSpan, maxFinished: int)`
  and a companion `JobStore` module with `DefaultFinishedHold` (15 minutes) and `DefaultMaxFinished` (`1024`). The
  existing 2-argument constructor `(mint, schedule)` now delegates to the 5-argument constructor using an elapsed clock
  from construction and those defaults, so every `JobStore` bounds finished-job retention. Finished (`Job.isTerminal`)
  jobs past `holdDuration` or exceeding `maxFinished` are evicted oldest-first on `Start`, completion, `Find`, and
  `$watch` lookup, releasing each evicted `HeldJob` outside the store's lock; queued and running jobs are never
  evicted; `Forget` stays and frees its finished-count slot immediately; and a `$watch` on an evicted handle answers
  `404` `Rejected(Category.NotFound, ...)` without calling `ServerHost.Admit`.

- **`Fuaran.RPC.Server` — `$watch` admission through `ServerHost.Admit` and explicit `BodyLimit` on `ServerHost`**
  (`fuaran-core#965`, DECISIONS D67, amending D15, D16, D64, D65 and D66). Breaking on 0.x:
  `ServerHost.MaxBodyBytes` changes from `int option` to `BodyLimit` (`BodyLimit.Bytes of bytes: int` or
  `BodyLimit.Unbounded`), `ServerHost.defaults` now requires `maxBodyBytes: BodyLimit` as its first parameter (no
  constructor or default silently leaves bodies unbounded), and `ServerHost.withMaxBodyBytes` takes `BodyLimit`;
  `Admission` changes from `{ Method; Version; Arguments; Key }` to `{ Method; Kind: AdmissionKind }` where
  `AdmissionKind` is `Call of CallAdmission` (`{ Version; Arguments; Key }`) or `Watch of handle: string`. On `$watch`,
  unknown and foreign-principal handles still answer `404` `Rejected(NotFound, ...)` without calling `Admit` per
  specification sections 13.2 and 13.5, while every watch of a held job passes `host.Admit` (inside `guardAdmit`, so
  faults reach `OnFault` and request cancellation ends via `ccont`) with `held.Method` and `AdmissionKind.Watch handle`
  before any job state is read. A refusal ends the watch as it ends a call without reading job state; `RecordedReply`
  carries no watch case and `AdmissionKind.Watch` carries no idempotency key or arguments (and any
  `AdmissionResult.Replay _` returned for a watch is rejected as a host fault `500`); `ServerHost.Complete` is not
  called for watches.

- **`Fuaran.RPC.Server` — `ServerHost.OnFault` fault sink, guarded decoders and host calls, and request cancellation**
  (`fuaran-core#964`, DECISIONS D66, amending D15, D16, D64 and D65). Breaking on 0.x (`ServerHost` gains
  `OnFault: string -> 'Principal -> exn -> unit`; additive `ServerHost.noFault` and `ServerHost.withOnFault`, with
  `ServerHost.defaults` setting `OnFault = noFault`). Every host-supplied function — argument decoder (`entry.Read`),
  `Admit`, method handler, result encoder, `job.Run` / `JobStore` `mint` / `schedule` / job work, `stream.Run` /
  stream producer / item encoder, and `Complete` — now runs inside the server's guard. Any exception raised while the
  request's own `Async.CancellationToken` is not cancelled reaches `OnFault` once with `(methodName, principal, ex)`
  (exceptions thrown by `OnFault` itself are contained and never alter the reply). A throwing argument decoder at any
  of the four entry sites (`serve`/`serveBinary`, `$batch`, `job` start, `stream` open) now answers
  `CallError.Decode(DecodeSubject.Arguments, [ { Code = DecodeCode.InvalidJson; Path = []; ... } ])` (HTTP 400 in JSON,
  or that member's slot in `$batch`, with no exception text leaked). When the request's own `Async.CancellationToken` is
  cancelled, calls, batches, job starts, and stream bodies end as cancelled (`ccont`) even when host code raises
  `OperationCanceledException` / `TaskCanceledException`, without calling `OnFault` or `Complete` and without running
  any further `$batch` member across concurrent `ReadSpan`s or serial `WritesHost` / unresolved barriers.

- **`Fuaran.RPC.Server` — three-way `AdmissionResult<'Context>`, `RecordedReply`, `CallOutcome`, and `ServerHost.Complete`**
  (`fuaran-core#963`, DECISIONS D65, amending D15, D16, D34 and D64). Breaking on 0.x (`ServerHost.Admit` changes from
  `'Principal -> Admission -> Async<Result<'Context, CallError>>` to
  `'Principal -> Admission -> Async<AdmissionResult<'Context>>`, and `ServerHost` gains
  `Complete: 'Principal -> Admission -> CallOutcome -> Async<unit>`; additive `RecordedReply`, `AdmissionResult`,
  `CallOutcome`, `ServerHost.noComplete`, and `ServerHost.withComplete`). Admission can now answer
  `AdmissionResult.Run context`, `AdmissionResult.Refuse error`, or `AdmissionResult.Replay reply` (`RecordedReply.Result`,
  `RecordedReply.Job`, or `RecordedReply.Error`), answering byte-identical wire output across single calls (JSON and
  CBOR), `$batch` members, `202` job starts, and opening error envelopes without re-running the method or minting a
  second job handle. `ServerHost.Complete` is called once for each call or `$batch` member admitted with `Run` (`Replied`
  for settled calls, job starts, and opening errors; `StreamOpened` for an opened stream with no stream frames handed to
  the hook) and completes before the reply leaves; an exception raised by `Complete` answers
  `CallError.Rejected(Category.System, "the host failed")` (HTTP 500, or isolated to that `$batch` member's slot)
  without leaking exception text.

- **`Fuaran.RPC.Server` — `ServerHost.BatchConcurrency`, `ServerHost` module, bounded parallel `$batch` read spans across `WritesHost` barriers, and single-pass `Server.errorReply`**
  (`fuaran-core#863`, DECISIONS D64, amending D15). Breaking on 0.x (`ServerHost` gains `BatchConcurrency: int`, and
  contiguous `Pure` / `ReadsHost` calls in `$batch` overlap up to `max 1 host.BatchConcurrency` rather than executing
  strictly one by one; additive `ServerHost` module with `DefaultBatchConcurrency = 8`, `defaults`, `withMaxBodyBytes`,
  and `withBatchConcurrency`). `WritesHost` and unknown-method batch items execute strictly serially between read spans,
  replies always match input index order, `BatchConcurrency <= 1` clamps to `1` (strictly serial execution), `alone`
  methods in `$batch` continue to be served per specification section 11.8, per-call exceptions and internal async
  cancellations isolate to their own reply slot while outer request cancellation aborts the batch, and
  `Server.errorReply` renders canonical JSON text in a single pass via `Envelope.tryToJson`.
- **`Fuaran.RPC` — `Envelope.tryToJson` and single-pass `Envelope.write` / profile error writers** (`fuaran-core#863`,
  DECISIONS D64, amending D2). Additive (`Envelope.tryToJson : CallError -> Result<JVal, string>`): validates
  `CallError` structural invariants and unpaired UTF-16 surrogates directly in memory without serialising to text and
  reparsing. `Envelope.write` renders `Envelope.tryToJson` in one pass, and `Batch.writeReplies`, `Stream.writeFrame`,
  and `Job.toJson` embed the validated `JVal` directly without intermediate string round-trips.

- **`Fuaran.RPC` — total `BinaryImage.ofWire` and RFC 9110 `Negotiation.admits` precedence** (`fuaran-core#862`,
  DECISIONS D63). Non-breaking bug fix: `BinaryImage.ofWire` (`Cbor.fs`) replaces throwing `uint64`,
  `Convert.FromBase64String`, and unguarded `timeOfDay`/`duration` substring conversions with total parsers returning
  `Result.Error` with zero thrown exceptions on both .NET and Fable (including RFC 4648 base64 unused-bit and padding
  validation, 64-bit signed integer bounds, and canonical `timeOfDay`/`duration` range checks); `Negotiation.admits`
  (`Negotiation.fs`) splits `,` and `;` quote-aware (respecting `\"` escapes) and applies RFC 9110 section 12.5.1
  most-specific matching media-range precedence (`type/subtype` > `type/*` > `*/*`) before testing `q > 0`.
- **`Fuaran.RPC.Generator` — empty-method contracts and `global.Fuaran.*` identifier hygiene** (`fuaran-core#862`,
  DECISIONS D63). Non-breaking for existing contracts: `FSharpBinding` omits the empty `module Methods =` block and
  emits `let registrations: MethodRegistration list = []` for contracts declaring zero methods (which the specification
  admits), and `FSharpBinding` and `MvuEffects` root generated runtime opens and references with `global.Fuaran.*` and
  `global.Microsoft.FSharp.Core.Result.mapError` so user namespaces, contract modules, or vocabulary types named
  `Calls`, `Jobs`, `Streams`, `Result`, `Fuaran`, or `RPC` never shadow runtime namespaces. `tests/goldens/inventory/`
  (`Types.fs`, `Contract.fs`, `Effects.fs`) is regenerated.

- **`Fuaran.RPC.MVU` — a query sends no request while a held answer is fresh, plus `Performer.RefreshQuery` / `Performer.refreshQuery`**
  (`fuaran-core#823`, DECISIONS D62, amending D23). Breaking on 0.x for a change of runtime behaviour (and additive for
  the new refresh members): `Performer.Query` and `Performer.query` now deliver a held answer within its declared cache
  lifetime (`now < until`) under the caller's identity with no request, matching `Performer.Call`, rather than sending
  a request on every start; with no held answer, or one past its lifetime, they fetch as before; while listed, the
  passing of the held answer's lifetime does not fetch on its own, and an invalidating write still fetches again as
  before. `Performer.RefreshQuery` and `Performer.refreshQuery` are added beside `Performer.Query` and `Performer.query`
  to opt in to the earlier behaviour (deliver any fresh held answer, then fetch fresh).
- **`Fuaran.RPC.Generator` — `<Contract>Query.Refresh` opt-in case and updated query comments** (`fuaran-core#823`,
  DECISIONS D62). Breaking on 0.x for exhaustive matches over `<Contract>Query` (source-compatible for existing query
  constructions and `<Contract>Effects.start` wiring): each generated `<Contract>Query` union gains
  `| Refresh of query: <Contract>Query`, `<Contract>Effects.start` unwraps `Refresh` and dispatches through
  `Fuaran.RPC.MVU.Performer.refreshQuery`, and a cached method whose case name would also be `Refresh` is refused with
  `Refusal.NameTaken("Refresh", …)`. The generated comment on `<Contract>Query` documents the no-request default and
  the `Refresh` opt-in; `tests/goldens/inventory/Effects.fs` is regenerated.
- **`Fuaran.RPC` — linear bounded `Stream.feed`, `Stream.DefaultMaxFrameBytes`, `Stream.feedWithMaxBytes`, and `Stream.readWithMaxBytes`**
  (`fuaran-core#860`, DECISIONS D61). Additive in `Fuaran.RPC` (`Profiles.fs`): `FrameReader` accumulates open RFC 7464
  frames in linear time over persistent byte slices with incremental JSON lexical depth tracking rather than per-byte
  `Array.append`, and enforces a 4 MB (`4_194_304` bytes) default per-frame byte ceiling (`Stream.DefaultMaxFrameBytes`)
  with immediate `DecodeCode.LimitExceeded` refusal at `[PathSegment.Index position]` when exceeded.
  `Stream.feedWithMaxBytes` and `Stream.readWithMaxBytes` expose an explicit per-frame byte ceiling beside `Stream.feed`
  and `Stream.read`.
- **`Fuaran.RPC.Client` — `Client.MaxFrameBytes`, `Client.withMaxFrameBytes`, and `Client.readStreamWithMaxBytes`**
  (`fuaran-core#860`, DECISIONS D61). Breaking for direct `Client` record literals (source-compatible for callers using
  `Client.create`): `Client` gains `MaxFrameBytes: int` (defaulting to `Stream.DefaultMaxFrameBytes` in `Client.create`),
  `Client.withMaxFrameBytes` sets it, and `Client.stream` and `Client.watch` read through `Client.readStreamWithMaxBytes`
  so an oversized frame abandons the response stream immediately without draining further chunks.
- **`Fuaran.RPC.Generator` — TypeScript client runtime fixes (`Templates/client-runtime.ts`)** (`fuaran-core#860`,
  DECISIONS D61). CBOR encoding and non-200 stream error draining use a resizable `Uint8Array` `ByteWriter` instead of
  array-spread `push(...bytes)` (eliminating `RangeError` past 65 KB); `binaryResult`, `readBatchReply`, `itemReader`,
  and `jobAt` re-encode decoded values through canonical `encJson` instead of `JSON.stringify` so whole floats in
  `[10^17, 10^21)` round-trip through `codec.js`; `fieldsOf` defines properties via `Object.defineProperty` so a record
  field named `"__proto__"` does not trigger `Object.prototype.__proto__`; and `negotiated` and `sendBatchOf` guard
  empty `serves` lists unsent as `versionUnsupported` rather than sending `-Infinity`. No exported TypeScript name or
  signature moves; `tests/goldens/inventory/client.ts` is regenerated.

- **`Fuaran.RPC` — `ReadJob`, `JobEntry`, and `JobEntry.ofBinding`** (`fuaran-core#818`, DECISIONS D60). Additive in
  `Fuaran.RPC` (`Profiles.fs`): the binding seam for a method of shape `job`, handing the host's implementation a
  progress reporter `(float -> unit)` beside `ReadStream` and `StreamEntry`.
- **`Fuaran.RPC.Generator` — generated `job` server member signature and `<Contract>.jobs`** (`fuaran-core#818`,
  DECISIONS D60). Breaking: in `Contract.fs`, each method of shape `job` on `<Contract>.Server<'Context>` changes from
  `'Context -> 'Arguments -> Async<Result<'Result, CallError>>` to
  `'Context -> 'Arguments -> (float -> unit) -> Async<Result<'Result, CallError>>`, and `<Contract>.jobs` changes from
  `DispatchEntry<'Context> list` to `JobEntry<'Context> list` (built with `JobEntry.ofBinding`); the committed golden
  `tests/goldens/inventory/Contract.fs` is regenerated. Generated client proxies (`Calls`), `Effects.fs`, and
  TypeScript outputs are unchanged.
- **`Fuaran.RPC.Server` — per-job progress reporter, `Server.registerProfiles`, and multi-threaded `JobStore` safety**
  (`fuaran-core#818`, DECISIONS D60). Breaking: `JobStore.Start` now takes
  `work: (float -> unit) -> Async<Result<string option, CallError>>` and hands each job's work a store-built reporter
  bound to that job alone; `Server.registerProfiles` now takes
  `(entries: DispatchEntry<'Context> list) (jobs: JobEntry<'Context> list) (streams: StreamEntry<'Context> list)`;
  `RegistrationFault` gains `NotAJob of methodName: string`; and `Server.tryJob` is added beside `tryEntry` and
  `tryStream`. `JobStore` and `HeldJob` are now synchronised for concurrent threads (`Operators.lock`, zero cost under
  Fable), `HeldJob.After` removes cancelled `$watch` waiters via `Async.CancellationToken` and disposes its
  registration on wakeup, `JobStore.Forget` wakes active watches cleanly (ending non-terminal watched jobs with a
  `notFound` `error` frame), and watcher continuations resume strictly outside locks.
- **`Fuaran.RPC` — `Cbor.write` returns a `Uint8Array` under Fable** (`fuaran-core#817`). `Cbor.write` now allocates
  its returned `byte[]` via `Array.init` rather than `ResizeArray<byte>.ToArray()`, so under Fable every binary
  request body (`Client.sendBinary`), binary reply body (`Server.serveBinary`), and `BinaryCodec` output is a
  `Uint8Array` rather than a plain JavaScript `Array`. .NET is unchanged.
- **`Fuaran.RPC` and `Fuaran.RPC.Client` — binary decode refusals name CBOR** (`fuaran-core#817`). Unreadable binary
  bodies in `Cbor.read` and non-binary 200 replies in `Client.readBinary` keep the specification-pinned
  `DecodeCode.InvalidJson` at the empty path while wording `Expected` and `Message` in CBOR terms (`not valid CBOR: …`)
  instead of inheriting `not valid JSON: …`.
- **`Fuaran.RPC.Generator` — contracts with no `call` method generate valid F#** (`fuaran-core#817`). `FSharpBinding`
  writes `entries` through the same `listed` helper as `jobs` and `streams`, emitting `let entries (_: Server<'Context>) : DispatchEntry<'Context> list = []`
  when a contract has no method of shape `call` instead of a multi-line `[` / `]` that fails with `FS0058`. Contracts
  that declare at least one `call` method are unchanged byte for byte.

**Migration.** Regenerate committed generated files with `fuaran-rpc generate` (picking up generic `TRecord`/`TUnion`
CBOR substitution and depth-513 container-head check priority in `client.ts`), and remove any non-wire `IdlType` shapes
(`THosted`, `TJson`, `TNode`, `TKind`, `TOp`, `HostOnly` fields, or open type parameters) from contract documents passed
to `ContractDocument.read` or `fuaran-rpc generate`. On a caller that relied on a generated
query always sending a request on start even while a held answer is within its cache lifetime, wrap the query in
`<Contract>Query.Refresh` (or call `Performer.RefreshQuery` / `Performer.refreshQuery` directly), and add `Refresh` to
any hand-written exhaustive match over `<Contract>Query`. On a caller that constructs a `Client`
record literal directly rather than through `Client.create`, add `MaxFrameBytes = Stream.DefaultMaxFrameBytes` (callers
using `Client.create` need no change). On a server, update `ServerHost.MaxBodyBytes` from `Some n` / `None` to `BodyLimit.Bytes n` / `BodyLimit.Unbounded`
(and pass `BodyLimit` as the first argument to `ServerHost.defaults maxBodyBytes admit` and
`ServerHost.withMaxBodyBytes`), update `ServerHost.Admit` functions to return
`AdmissionResult.Run context` in place of `Ok context` and `AdmissionResult.Refuse error` in place of `Error error` (or
`AdmissionResult.Replay reply` to answer a `RecordedReply` without running the method for `AdmissionKind.Call`), match
`admission.Kind` (`AdmissionKind.Call call` vs `AdmissionKind.Watch handle`) wherever `Version`, `Arguments`, or `Key`
is read (hosts that inspect only `admission.Method` need no change there; any test or host constructing an `Admission`
record literal adds `Traceparent = None` or `Some tp`), and on any direct `ServerHost`
record literal add `BatchConcurrency = ServerHost.DefaultBatchConcurrency` (`8`, or `1` when read handlers or admission
must run strictly one at a time within a batch), `Complete = ServerHost.noComplete`, and `OnFault = ServerHost.noFault`
(or build the host with `ServerHost.defaults maxBodyBytes admit` and attach hooks via `ServerHost.withScheduleJob schedule`, `ServerHost.withSameOwner sameOwner`,
`ServerHost.withServerAbandon stoppingToken`, `ServerHost.withComplete complete`
and `ServerHost.withOnFault (fun methodName principal traceparent ex -> ...)` — adding
`ScheduleJob = ServerHost.scheduleBackground` (or `ServerHost.scheduleNow` for synchronous in-process test harnesses),
`SameOwner = ServerHost.structuralOwner` (or a claim/key predicate via `ServerHost.ownerBy` /
`ServerHost.defaultsWithSameOwner` for per-request reference types such as `ClaimsPrincipal` or `[<NoEquality>]`
principals), and `ServerAbandon = CancellationToken.None` on any direct `ServerHost` record literal, and updating any
custom `OnFault` handler to take `traceparent: string option` before `exn`). On a server that implements a contract
declaring a `job` method, add the `(float -> unit)` progress reporter parameter to each `job` field of
`<Contract>.Server<'Context>` (calling it with values in `[0.0, 1.0]` to report progress, or ignoring it with `_`),
pass `<Contract>.jobs server` as the second argument to
`Server.registerProfiles (entries server) (jobs server) (streams server)` instead of concatenating it onto `entries`,
add `RegistrationFault.NotAJob` to exhaustive matches over `RegistrationFault`, and supply a `JobStore<'Principal>` port
to `Server.serveProfiles` (for single-process memory storage, replace `JobStore<'Principal>(mint, schedule)` with
`JobMemory.store mint` — or `JobMemory<'Principal>(mint)` / `JobMemory<'Principal>(mint, clock, holdDuration, maxFinished)`
when `memory.Forget` or custom retention bounds are used — and pass any custom scheduler via
`ServerHost.withScheduleJob schedule`; replace direct `JobStore.Find`, `Progress`, and `Complete` calls with
`jobs.Read` and conditional `jobs.Move`). On an ASP.NET Core host calling `RpcAdapter.mapAsync`, update the `identify`
callback to return `IdentifyResult.Principal`, `IdentifyResult.Unauthenticated(message, challenge)`, or
`IdentifyResult.Refuse error` in place of `Ok` / `Error`.

## 0.3.0

Released: tagged `v0.3.0` and published to nuget.org on 2026-12-20, all six packages. Breaking on 0.x, for a change of
behaviour in `Fuaran.RPC.MVU`, for the `Fuaran.Core.*` and `Fuaran.MVU` dependency floors, and for the new
`Fuaran.RPC.Program` package (DECISIONS D57, D58, D59). No existing public name of the five 0.2.x packages, no generated
name or signature, and no wire text changes.

- **`Fuaran.RPC.MVU` — a contract's `author` lowers an answer's trust and never raises it** (DECISIONS D58, superseding
  D48). `MethodKind.answersOf` (and `MethodKind.call`, `query`, `stream`, `job` and `watch` over it) now answers the
  `answers: Fuaran.MVU.Trust` the calling application passed when a method's contract declares `author` as `host`, as it
  already did when `author` is unstated, instead of raising `host` to `Trust.FirstParty`. A `party` declaration still
  answers `Trust.Untrusted` under that party's name whatever `answers` is (`FirstParty`, `Untrusted`, or `FromModel`).
  Breaking in behaviour for any caller that passed a non-`FirstParty` `answers` and relied on a contract's `host`
  declaration to answer `FirstParty`; unchanged for an application that passes `FirstParty` for its own service.
- **`Fuaran.RPC.Generator` — generated `kinds` comment** (DECISIONS D58). The doc comment on `<Contract>Effects.kinds`
  states that `answers` is the application's word for the service, which a method's `author` can lower and never
  raises. No generated name or signature moves; a build using `--check` regenerates `Effects.fs`.
- **`Fuaran.RPC.Program` — new package** (DECISIONS D59). Deterministic projection of a `Fuaran.RPC` contract set into
  a closed `Fuaran.Program.Bounded` placement witness (`RefusalReading.Halts`), `Fuaran.Program.Runtime.EffectRegistry`
  wiring, and companion `Fuaran.Core.Idl` plan schema (`CheckedIdl`) with typed dataflow holes (`ValueExpr.Hole`);
  pre-execution worst-case `Budget` and whole-plan `Fuaran.Policy` evaluation; single atomic digest-bound
  `Fuaran.Policy.ApprovalGrant` plan co-signing (`fuaran-core-v1\0` / `fuaran-grant-v1\0`); bounded concurrent
  `ReadsHost` fan-out; sealed intermediate store returning only declared `Outputs`; and prefix-only reverse-order saga
  compensation on mid-plan fault. Depends on `FSharp.Core`, `Fuaran.RPC`, `Fuaran.Program.Bounded` `0.21.0`,
  `Fuaran.Program.Runtime` `0.21.0`, and `Fuaran.Policy` `0.1.0`; Fable-clean.
- **`Fuaran.Core.*` and `Fuaran.MVU` dependency floors** (DECISIONS D57, D59). `FuaranCoreVersion` is `0.48.0` (was
  `0.47.1`) and `FuaranMvuVersion` is `0.5.0` (was `0.4.0`, built on `Fuaran.Core` `0.48.0`), so every package in the
  restore graph resolves one `Fuaran.Core` version (`0.48.0`).
- The other three packages (`Fuaran.RPC`, `Fuaran.RPC.Client`, `Fuaran.RPC.Server`) keep their public names and wire
  unchanged (`Fuaran.RPC`'s `Fuaran.Core.*` floor moves to `0.48.0`).

**Migration.** A consumer raises its own `Fuaran.Core.*` pin to `0.48.0` or later and its `Fuaran.MVU` pin to `0.5.0`
or later, so one runtime and Core version are in its graph, and regenerates committed generated files if its build
holds them with `--check`. An application calling its own service passes `Trust.FirstParty` to `<Contract>Effects.kinds`
(or `MethodKind.*`) and gets the kinds 0.2.x produced.

## 0.2.1

A fix. Released: tagged `v0.2.1` and published to nuget.org on 2026-12-08, all five packages. The public surface and
the wire are those of 0.2.0.

- **`Fuaran.RPC.Client` — the `Fuaran.Transport` dependency is 0.2.1.** `Fuaran.Transport` 0.2.0 holds an internal
  helper module named `Utf8`. Under Fable a package compiles from its sources and `internal` is not enforced, so in a
  consumer compiled under Fable that opens `Fuaran.Transport` after `Fuaran.RPC`, a bare `Utf8.decode` resolved to the
  transport's helper and not to this library's public `Utf8`: a type error, since the two return different types.
  0.2.1 renames the helper. A dependency's version is a floor and restore takes the lowest version a range admits,
  so a consumer of 0.2.0 got the fix only by pinning `Fuaran.Transport` itself.

## 0.2.0

Released: tagged `v0.2.0` and published to nuget.org on 2026-12-08, all five packages. What follows records how the
version was built up while it was a draft slot. From the tag on, 0.2.0 names this one contract, and a change of any
class takes a later version.

fuaran-core#787 opened the slot at 0.1.1 with an additive change, and fuaran-core#788 advanced it to 0.2.0 with a
breaking one, against a moved specification pin; fuaran-core#786 and fuaran-core#790 rode it with further breaking
changes, and the number did not move.

### The generated TypeScript `sendBatch` checks keys over the whole list

A behaviour change in the generated client, with no change to any generated type (DECISIONS D56).
`Fuaran.RPC.Generator`: the generated `sendBatch` refuses unsent, `decode` with subject `arguments`, a call whose key
is malformed or repeats one an earlier call of the same list carries, before it splits a run of more than 32 calls.
Before, each batch of 32 was checked on its own, so a key repeated across two of them was sent twice. The split is
now made over the calls that are sent. The F# `Client.sendBatch` does the same (D55).

### A batch's call with a malformed or repeated idempotency key is refused unsent, alone

A behaviour change, with no change to any public type (DECISIONS D55). `Fuaran.RPC.Client`: `Client.sendBatch` now
refuses unsent, `Decode` with subject `Arguments`, each call whose key is not of the form of specification section
11.4, and each call whose key repeats one an earlier call of the same `sendBatch` carries; every other call is sent
and every outcome stays at its index. Before, a lone call or a call of a method declared `alone` was sent with the
malformed key in its field, a batch with one malformed key failed whole with `Transport` and sent nothing, and a
repeated key was sent. `Fuaran.RPC.MVU` makes its keys unique and well formed, so its drains are unaffected.

### A job started with a malformed idempotency key is refused unsent

A behaviour change, with no change to any public type (DECISIONS D54). `Fuaran.RPC.Client`: `Client.startJob` given a
key not of the form of specification section 11.4 now answers `Decode` with subject `Arguments` and sends nothing;
before, it dropped the key and started the job with none. A key of that form is sent as before. The generated
TypeScript `startJob` already refused such a key (D42). The other packages are unchanged.

### fuaran-core#790: the runtime enforces replies and places every effect

Breaking under the rules above: a closed union loses a case, a record field changes type, the text of an idempotency
key changes, and the `Fuaran.MVU` pin moves to 0.3.0, whose `Handled` and `Started` an application's interpreter
holds. The specification pin does not move. The `Fuaran.MVU` runtime now does three things the performer stood in for
(DECISIONS D53):

- `Fuaran.RPC.MVU`, removed: the case `PerformerReport.ReplyRefused`, and the dependency on `Fuaran.Core.AiSurface`.
  The package depends on FSharp.Core, `Fuaran.RPC`, `Fuaran.RPC.Client` and `Fuaran.MVU` only; `Fuaran.MVU` 0.3.0 is
  built on the `Fuaran.Core` version this repository pins, so the closure still holds one.
- `Fuaran.RPC.MVU`, changed: `BatchElement.Key` is `string option`. A call's key is `Some`; a query's fetch carries
  `None`, because the runtime hands a resource no placement. A sender of a host's own, and a `fields` function given to
  `BatchSender.singlyWith`, handle `None`; `BatchSender.batched` sends no key for such an element.
- `Fuaran.RPC.MVU`, changed: the text of a key. Its third part is the sequence number of the step that emitted the
  call, as the runtime hands it, and its fourth the call's position among that step's effects; it was the performer's
  count of drains and the position in the drain. A boot's calls are keyed under step zero. A job's start is keyed the
  same way. A host that restores the runtime from its log restores the `Session` at the same incarnation, and an
  outstanding call the restore sends again carries the key its first attempt carried; a host that boots the runtime
  afresh calls `Session.reload`, as before.
- `Fuaran.RPC.MVU`, added: `MethodKind.reply`, the label every message the performer hands over for a method carries.
- What a caller sees of a reply of an undeclared kind. Before, the performer dropped it and reported
  `ReplyRefused(method, replyKind)` through `PerformerOptions.Report`. Now the performer hands it over labelled with
  its kind and the runtime refuses it: the application still receives no message for the call, and the host learns of
  it from the runtime's report, `EnvelopeNotAccepted(ReplyUndeclared(kindId, replyKind), _, _)`, no longer from the
  performer's. The refused answer spends the call's one answer. A stream's item and a job's start and watch event are
  now checked the same way; the performer labels each with `MethodKind.reply`, so none is refused.
- `Fuaran.RPC.Generator`: the generated `replyKind`'s comment says the runtime refuses another kind. No generated name
  changes.
- `Fuaran.RPC`, `Fuaran.RPC.Client` and `Fuaran.RPC.Server`: unchanged.

### fuaran-core#786: the client uses the one transport

Breaking under the rules above: public types, a parameter and a record field are removed, and the client sends some
calls again that it sent once before. The specification pin does not move. The `Fuaran.Transport` pin moves to 0.2.0,
whose `IHttpTransport` carries bytes and abandons a stream (DECISIONS D51, D52):

- `Fuaran.RPC.Client`, removed: the records `BinaryHttpRequest`, `BinaryHttpResponse` and `StreamResponse`, and the
  abbreviations `BinaryEgress` and `StreamEgress`. `Client.sendBinary` loses its first parameter, the `BinaryEgress`,
  and sends through the transport's `SendBytes`; `Client.stream` and `Client.watch` lose theirs, the `StreamEgress`,
  and read through its `StreamBytes`; `Client.binaryRequest` answers an `HttpByteRequest`, `Client.readBinary` reads
  an `HttpByteResponse` and `Client.readStream` an `HttpByteStream` (D51).
- `Fuaran.RPC.Client`, added: `Client.classify`, the client's reading of a reply for the transport's retry loop.
  Changed on the wire: an envelope `cancelled` or `transport` that arrives with a status other than 429 or a 5xx is
  sent again for a method declared idempotent, where it was sent once (D52).
- `Fuaran.RPC.MVU`, removed: the field `PerformerOptions.Egress`. A stream and a watch are read through
  `PerformerOptions.Client`, and no longer end at once when a host gave no egress (D51).
- `Fuaran.RPC.Generator`, `Fuaran.RPC` and `Fuaran.RPC.Server`: unchanged. No generated file changes.

### fuaran-core#788: the Fuaran.RPC specification 0.4.0

Breaking under the rules above: records gain fields, a closed union gains a case, and a reader refuses documents it
read before. The specification pin moves to the Fuaran.RPC specification 0.4.0, whose five additions this version
follows (DECISIONS D46 to D50):

- `Fuaran.RPC`: the union `Author` (`Unstated`, `Host`, `Party`). `ContractDocument` gains `Alone` and `Authors`, and
  `MethodDescriptor` gains `Alone` and `Author`, read from a method's `alone` and `author` (D46). `DocumentFault` gains
  `NoWireForm`: a document whose methods reach a type with no wire form in the specification, or that declares
  `alone` beyond a call or a party author with no name, is refused (D49). A document that declares neither member
  reads as before and keeps its identity.
- `Fuaran.RPC.Client`: `Client.sendBatch` sends a call of a method declared `alone` alone, its outcome in its place
  (D47).
- `Fuaran.RPC.MVU`: the performer sends such a call alone, as it does a method named in `PerformerOptions.Unbatched`,
  which stays the host's option (D47). `MethodKind.answersOf` is new, and every `MethodKind` function takes whose
  content an answer is from the method's `author`, and from `answers` where it is unstated (D48).
- `Fuaran.RPC.Generator`: the generated TypeScript `sendBatch` sends a call of a method its embedded contract declares
  `alone` alone. The generated `kinds` keeps its signature; its comment says what `answers` now means. No generated
  name is renamed or removed.
- `Fuaran.RPC.Server`: unchanged in its surface; it answers a call of a method declared `alone` in a batch as any
  other (section 11.8).

### fuaran-core#787: the TypeScript client's further profiles

Additive, against the specification pin it found, the Fuaran.RPC specification 0.3.0. It adds to `Fuaran.RPC.Generator`, whose generated `client.ts`
gains, beside its existing exports:

- Per method of shape `stream` a member answering a `StreamCall`, and per method of shape `job` a member answering a
  `JobCall`, in `<Contract>Calls`; and `<Contract>Jobs`, the reader of each job's result (DECISIONS D42).
- In the runtime: `stream`, `startJob` and `watch`, with the types `StreamCall`, `JobCall`, `JobReader`, `Job`,
  `JobState`, `Frame`, `StreamHttp`, `StreamHttpResponse`, `StopSignal`, `Running` and `Read` (D42); `sendBatch`,
  with `BatchItem` and `BatchReplies` (D43); `sendBinary`, with `BinaryHttp`, `BinaryHttpRequest` and
  `BinaryHttpResponse` (D41, D44); and the readers and writers they are built on, `frameReader`, `FrameReader`,
  `readJob`, `handleText`, `batchText`, `readBatchReply`, `binaryArguments` and `binaryResult`.

No export is renamed or removed, and what `send` sends and reads is unchanged. The other four packages were
unchanged by it.

## 0.1.0

Released: tagged `v0.1.0` and published to nuget.org on 2026-12-07, all five packages. What follows records how the
version was built up while it was a draft slot. From the tag on, 0.1.0 names this one contract, and a change of any
class takes a later version.

The first version, cut by fuaran-core#771, against the Fuaran.RPC specification 0.1.0 at the pinned commit, with no
release requested by that change. It holds:

- `CallError`, the one error a call ends in, with its seven cases, `CallError.ofReply` and `CallError.defaultStatus`
  (DECISIONS D2).
- `Envelope.toJson`, `.ofJson`, `.read` and `.write`: the error envelope of the core profile (D2, D5).
- `Request.ofJson`, `.read`, `.write` and `Reply.ofJson`, `.read`, `.write`: the arguments document and the reply,
  read and written at a method's declared types (D4, D5).
- `Negotiation.Header`, `.version`, `.serve`, `.first` and `.choose`: version negotiation.
- `ContractDocument.read`, `.contractIdentity`, `.methods`, `.tryMethod` and `MethodDescriptor.name`, `.route`: the
  contract document a host reads at run time, with its canonical text and identity (D6).

Added to the draft by fuaran-core#772, additively:

- The binding seam: `ResultBinding` (with `ResultBinding.ofRecord`), `MethodBinding` (with `.writeArguments`,
  `.readArguments`, `.writeResult`, `.readResult`), `Call.ofBinding`, `ReadCall`, `DispatchEntry.ofBinding`, and
  `MethodRegistration.ofMethod` and `.register` (D7).
- `Fuaran.RPC.Generator` 0.1.0, the command `fuaran-rpc generate --contract <file> --namespace <Namespace> --out
  <directory> [--check]` (D8 to D13). Exit 0: written, or held. Exit 1: refused, or not held. Exit 2: the command
  line is wrong.

Added to the draft by fuaran-core#773, which requests the release of 0.1.0 for all four packages; the slot stays a
draft until the tag is pushed:

- `Fuaran.RPC.Client` 0.1.0: `Client` (the record a caller builds: base, transport, header fields, retry host, policy
  and deadline), `Client.create`, `.request`, `.read`, `.resendVersion` and `.send` (D14, D17).
- `Fuaran.RPC.Server` 0.1.0: `ServerRequest`, `ServerReply`, `Admission`, `ServerHost`, `RegistrationFault`,
  `ServerTable`, and `Server.MediaType`, `.register`, `.tryEntry`, `.statedVersion`, `.errorReply` and `.serve` (D14,
  D15, D16).
- In `Fuaran.RPC`, a fix: `ContractDocument.read` reads the declaration from the canonical text, so two spellings of
  one document give equal descriptors (D19). No name changed.

Added to the draft by fuaran-core#774, additively, which requests the release of 0.1.0 for all five packages; the
slot stays a draft until the tag is pushed:

- `Fuaran.RPC.MVU` 0.1.0, a new package: `Session` (`.Nonce`, `.Incarnation`) with `Session.restore`, `.start` and
  `.reload`, and `IdempotencyKey.make` (D22); `BatchElement`, `ElementReply`, `BatchSender`, and
  `BatchSender.singly` and `.singlyWith` (D21); `ReadCache` (`.Count`, `.Find`, `.Store`, `.Invalidate`) (D23);
  `MethodKind.Prefix`, `.QuerySuffix`, `.callId`, `.queryId`, `.replies`, `.call` and `.query` (D24);
  `PerformerReport`; `PerformerOptions`; and `Performer` (`.DrainEnded`, `.Call`, `.Query`) with `Performer.call`,
  `.query`, `.originOf` and `.optionsOver` (D20, D21).
- In `Fuaran.RPC.Generator`, a new file, `Effects.fs` (the projection `mvu-effects` in the manifest): per contract
  with a method of shape `call`, the types `<Contract>Call` and `<Contract>Reply`, the type `<Contract>Query` when a
  method declares a cache lifetime, and the module `<Contract>Effects` with `replyKind`, `error`, `kinds`, `perform`
  and, with a query type, `start` (D20). Two documents the generator wrote before are now refused, by the existing
  name `NameTaken`: one with a contract named as another contract's name followed by `Call`, `Reply`, `Query` or
  `Effects`, and one with two methods of a contract whose ids differ only in the case of the first letter, or as
  `_x` differs from `M_x`. No version of the generator was released without that refusal.

Added to the draft by fuaran-core#776, additively, which requests the release of 0.1.0 for all five packages again;
the slot stays a draft until the tag is pushed. The specification pin moves to the Fuaran.RPC specification 0.2.0,
whose change is the binary profile (its section 10), an addition a 0.1.0 caller and server are unchanged by:

- In `Fuaran.RPC`: `CborItem` and `Cbor.MaxDepth`, `.read` and `.write`, the items of the profile and their one
  spelling (D25); `Request.ofBinary`, `.toBinary`, `.readBinary`, `.writeBinary`, `.textOfBinary` and `.binaryOfText`,
  and the same six on `Reply` (D25, D26); `Encoding` with `Encoding.mediaType`, and `Negotiation.encoding`, checks 3
  and 4 of a request as one function (D27); `MethodBinding.writeBinaryArguments`, `.readBinaryArguments`,
  `.writeBinaryResult` and `.readBinaryResult`, and `BinaryCodec` with `BinaryCodec.ofBinding` (D28); and `Utf8.decode`,
  the strict UTF-8 reader the server core held privately, now here and public because the binary reader needs it
  (D29).
- In `Fuaran.RPC.Generator`: `Contract.fs` gains, per contract, the module `<Contract>.Binary` with a `BinaryCodec`
  per method of shape `call`, beside the existing names (D28). No name changed, and no other file changed.
- In `Fuaran.RPC.Client`: `BinaryHttpRequest`, `BinaryHttpResponse`, `BinaryEgress`, and `Client.binaryRequest`,
  `.readBinary` and `.sendBinary` (D27). `Client.send` sends what it sent.
- In `Fuaran.RPC.Server`: `BinaryServerReply` and `Server.serveBinary` (D27). `Server.serve` answers what it
  answered: a request in the binary encoding is refused at check 3 with status 415, as before.
- `Fuaran.RPC.MVU` is unchanged: its sender sends through `Client.send`, in JSON.

No decode theorem is instantiated for the binary reader, and the repository gains no proof stage: D30 says what was
found and what the reader does instead.

Added to the draft by fuaran-core#775, which requests the release of 0.1.0 for all five packages again; the slot
stays a draft until the tag is pushed. The specification pin moves to the Fuaran.RPC specification 0.3.0, whose
change is the batching, streaming and jobs profiles (its sections 11 to 13), additions a 0.2.0 caller and server are
unchanged by. Some of what follows would be breaking against a released 0.1.0, and is listed as such: no 0.1.0 had
been tagged, so the draft carried it (D33).

- In `Fuaran.RPC`, added: `BatchCall`, `CallReply`, `Frame`, `JobState`, `Job`; `Batch.Route`, `.MaxCalls`,
  `.KeyHeader`, `.isKey`, `.isMethodName`, `.toJson`, `.write`, `.ofJson`, `.read`, `.writeReplies`, `.readReplies` and
  `.outcomes`; `FrameReader` and `Stream.MediaType`, `.frameValue`, `.writeFrame`, `.itemValue`, `.reader`,
  `.position`, `.ended`, `.feed`, `.finish`, `.read` and `.items`; `Job.WatchRoute`, `.Accepted`, `.isHandle`,
  `.isTerminal`, `.toJson`, `.write`, `.ofJson`, `.read`, `.writeHandle`, `.handleOfJson` and `.readHandle`;
  `ReadStream`, `StreamEntry` and `StreamEntry.ofBinding`; and `Negotiation.admits` (D33).
- In `Fuaran.RPC.Client`, added: `BatchItem`, whose labels are written qualified (D40), `StreamResponse`,
  `StreamEgress`, `StreamStop`, and `Client.batchRequest`, `.readBatch`, `.sendBatch`, `.streamRequest`,
  `.watchRequest`, `.readStream`, `.stream`, `.watch`, `.readJob` and `.startJob` (D36, D37). `Client.send` and `Client.sendBinary` send what they sent.
- In `Fuaran.RPC.Server`, added: `StreamingReply`, `ServerAnswer`, `JobStore`, and `Server.registerProfiles`,
  `.tryStream`, `.statedKey`, `.jobReply` and `.serveProfiles` (D33, D35). Breaking against a released 0.1.0:
  `Admission` gains the field `Key` (D34), and `RegistrationFault` the case `NotAStream`. `Server.serve` and
  `Server.register` answer and refuse what they did before.
- In `Fuaran.RPC.MVU`, added: `BatchSender.batched`; `MethodKind.WatchSuffix`, `.watchId`, `.stream`, `.job` and
  `.watch`; `StreamEvent`; `Performer.Stream`, `.StartJob` and `.Watch`, with `Performer.stream`, `.startJob` and
  `.watch` (D38). Breaking against a released 0.1.0: `PerformerOptions` gains the fields `Client` and `Egress`, and
  `Performer.optionsOver` chooses `BatchSender.batched`, so a performer built from it sends a drain as one batch
  request where it sent each call alone.
- In `Fuaran.RPC.Generator` (D39): `Contract.fs` gains a call and a server slot per stream and per job, and the
  lists `<Contract>.jobs` and `<Contract>.streams`; a host's `<Contract>.Server` record therefore has a slot per
  stream and per job to fill, which is breaking for a host of a contract that declares either. `Effects.fs` gains
  the types `<Contract>Stream`, `<Contract>StreamEvent`, `<Contract>Job`, `<Contract>Started`, `<Contract>Watch` and
  `<Contract>JobEvent`, their kinds in `kinds`, and the lines `stream`, `startJob` and `watch`; a contract with no
  call and a stream or a job now gets the file. `NameTaken` now refuses a contract named as another's name followed
  by any of those six suffixes. `client.ts` is unchanged.

Dependencies of `Fuaran.RPC`: FSharp.Core, `Fuaran.Core.Wire`, `Fuaran.Core.Idl`, `Fuaran.Core.Function` and
`Fuaran.Core.Text` (D1, D7). `Fuaran.RPC.Generator` is a tool package: it carries its closure and declares no
dependency (D8). `Fuaran.RPC.Client`: FSharp.Core, `Fuaran.RPC` and `Fuaran.Transport`. `Fuaran.RPC.Server`:
FSharp.Core and `Fuaran.RPC` (D14). `Fuaran.RPC.MVU`: FSharp.Core, `Fuaran.RPC`, `Fuaran.RPC.Client`, `Fuaran.MVU`
and `Fuaran.Core.AiSurface`, the last used by no source and named to hold the closure on one `Fuaran.Core` version
(D20).
