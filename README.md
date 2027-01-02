# Fuaran.RPC

Typed invocation for the Fuaran stack: a contract declared once as data and projected, by generation, to a client,
a server dispatch table and the evidence that ties them together. The protocol is defined by the Fuaran.RPC
specification and its conformance corpus, which live in a repository of their own:
[fuaran-rpc-specification](https://github.com/Fuaran-Core/fuaran-rpc-specification).

[Read a typed RPC rejection](docs/getting-started.md) - A runnable F# example.

Apache-2.0. See `LICENSE` and `NOTICE`.

## The packages

**`Fuaran.RPC`** is the contract runtime the rest builds on. It is pure types and codecs, over `Fuaran.Core.Wire`,
`Fuaran.Core.Idl` and `Fuaran.Core.Function`, and runs on .NET and under Fable:

- `CallError`, the one error a call ends in: `Refused`, `Decode`, `Rejected`, `Transport`, `VersionUnsupported`,
  `Cancelled` and `Declined`. A reply is `Result<'T, CallError>`; `CallError.ofReply` takes the error out of a reply of
  any result type, and `CallError.defaultStatus` is the status a server sends it with.
- `Envelope`: the error envelope, read by the specification's rules, validated directly as a wire value
  (`Envelope.tryToJson`), and written in canonical text in a single pass (`Envelope.write`).
- `Request` and `Reply`: the arguments document of a call and its result, read and written at the method's declared
  types.
- `Negotiation`: the `Fuaran-Rpc-Schema` header, what a server answers a version it does not serve, and what a caller
  sends.
- `Trace`: a total W3C Trace Context `traceparent` version-`00` reader (`Trace.Header`, `Trace.isTraceparent`,
  `Trace.tryRead`, `Trace.tryFromHeaders`) shared by the server and the client; absent, malformed, or repeated headers
  read as `None` without throwing.
- `ContractDocument` and `MethodDescriptor`: a contract document read at run time, with its canonical text, its
  identity and a descriptor per method (including closed instantiations of parameterised `records` and `unions` such as
  `Option<T>` and `Page<T>`). A method's `alone` and `author`, which the specification declares and the
  interface-definition language does not yet, are read here; a document whose methods reach a type outside the
  specification's closed wire subset (`THosted`, `TJson`, `TNode`, `HostOnly` fields, open type parameters, or wire-form
  overrides) is refused at load time.
- The binding seam generated code is written against, and a client and a server are built over: `MethodBinding` (a
  method bound to host types), `Call` (one call as a caller holds it before it is sent), `DispatchEntry` and
  `ReadCall` (what a server's table holds for a method, and a call it has read and not yet run), and
  `MethodRegistration` (a method in `Fuaran.Core.Function`'s capability registry, with the authority it declares).
  They are values and pure functions: nothing here sends or serves.
- The binary profile (section 10 of the specification): `Cbor.read` and `Cbor.write`, a strict reader and the one
  writer of deterministic CBOR items (`CborItem`); `Request.readBinary`, `.writeBinary`, `.textOfBinary` and
  `.binaryOfText`, and the same four on `Reply`, which read and write the two documents the profile encodes;
  `Negotiation.encoding`, which answers the encoding a request asks for from its `Content-Type` and `Accept`; and
  `BinaryCodec`, a method's two binary documents at the host's types. A binary document is the image of the JSON
  one: it is judged by the reader that judges the text, so a value has one meaning and a fault one refusal, at the
  same path, in both encodings. The contract document, its identity and the error envelope stay JSON.
- The batching, streaming and jobs profiles (sections 11 to 13), all three JSON only: `Batch` reads and writes a
  batch request (`BatchCall`, up to 32 calls, each with its version and its optional idempotency key) and its
  replies, and answers each call's outcome; `Stream` writes and reads the frames of an `application/json-seq` body
  (`Frame`: an item, `end`, or `error`), a piece at a time as it arrives; `Job` reads and writes the job document
  (`Job`, `JobState`: queued, running with its progress, succeeded with its result, or failed) and the handle a watch
  names. `StreamEntry` and `JobEntry` are what a server's table holds for methods of shape `stream` and `job`.

```fsharp
open Fuaran.RPC

match ContractDocument.read contractText with
| Ok document ->
    let get = (ContractDocument.tryMethod document "Catalogue" "get").Value
    MethodDescriptor.route get                    // "Catalogue/get"
    Request.read get """{"id":"i-1"}"""           // Ok [ "id", VStr "i-1" ]
    Envelope.write (CallError.Declined "taken")   // Ok """{"$type":"declined","message":"taken"}"""
| Error fault -> failwithf "%A" fault
```

**`Fuaran.RPC.Generator`** is the contract generator, a dotnet tool whose command is `fuaran-rpc`. A build runs it
over a contract document; it reads that document and nothing else, and never loads a built assembly:

```
dotnet tool install Fuaran.RPC.Generator
dotnet fuaran-rpc generate --contract shop.contract.json --namespace Shop.Contracts --out generated
dotnet fuaran-rpc generate --contract shop.contract.json --namespace Shop.Contracts --out generated --check
```

The first form writes the files. The second writes nothing and exits non-zero unless the directory holds exactly
what the first would write, byte for byte, which is how a build holds committed output to its document. What it
writes, from the one document:

| Files | What they are |
|---|---|
| `Types.fs`, `Codec.fs` | The document's types and a record per method for its arguments and for its result, with the encoder and strict decoder of each, as `Fuaran.Core.Idl.Codegen` emits them. |
| `Contract.fs` | The document's canonical text and identity; per method a `MethodBinding`, a client proxy member (`<Contract>.Calls.<method>`, answering a `Call`) and a slot in the record a host implements (`<Contract>.Server`); per method of shape `call` its binary codec (`<Contract>.Binary.<method>`, a `BinaryCodec`) and its dispatch entry in `<Contract>.entries`; per job its entry in `<Contract>.jobs`, which a server runs under its job store; per stream its entry in `<Contract>.streams`; and `<Contract>.registrations`, every method's registration in the capability registry, carrying the declared result, the effect class and the declared authority. |
| `Effects.fs` | Each contract's methods as effects of a `Fuaran.MVU` application: per contract a call type, a reply type, a query type for the methods that declare a cache lifetime, a stream type for its streams, a job type and a watch type for its jobs, and `<Contract>Effects`, with the kinds to register, the projection from any reply to its `CallError`, and the lines an interpreter writes. It compiles against `Fuaran.RPC.MVU`; a build that does not use it leaves the file out. |
| `client.ts`, `codec.js`, `codec.d.ts` | A TypeScript client: the types of each method's arguments and result, a member per method that builds its call, and the functions that send one through an HTTP function the caller supplies: `send` a call, `sendBinary` a call in the binary encoding (falling back to JSON once on 415), `sendBatch` calls as batches of at most 32, `stream` a stream, and `startJob` and `watch` a job. A stream or a watch is stopped by aborting its request, and stopping a watch never cancels the job. `<Contract>Jobs` holds the reader of each job's result, for a handle kept across a reload. |
| `contract.json`, `capabilities.json`, `schema.json`, `arguments.schema.json` | The evidence as documents: the canonical text whose SHA-256 is the contract identity, the capability each method projects to, and the JSON Schema of the declarations and of each method's arguments. |
| `<Namespace>.Model.fst`, `<Namespace>.ModelProofs.fst` | The F* model of each method's arguments and result and the round-trip theorems over it, as `Fuaran.Core.Idl.Codegen` emits them. Checking them needs the proof kit of `Fuaran.Core`; this repository's gate holds their text and does not run a prover. |
| `manifest.json` | Which document, which files, which methods are callable, and which kinds the F* model covers and which it refuses, with the reason. |

The generated F# compiles on .NET and under Fable. A reply is `Result<'Result, CallError>`, one level deep: a
method whose own answer is "a value, or my own error" answers `CallError.Declined`.

- **A method that declares no authority is refused**, by the name `NoAuthority`, and no file is written. Every
  refusal has a name (`Refusal.name`): `NoAuthority`, `Document`, `Namespace`, `NameTaken`, `UnsupportedType`,
  `Emitter`, `EmitterShape`.
- **A method of shape `stream` or `job` travels by its own profile.** In F# it gets a call, a slot in the server's
  record, and an entry in `jobs` or `streams`, never in `entries`: the core profile does not carry it, and no binary
  codec is written for it, because the three further profiles are JSON only. The TypeScript client gives it a
  member of its shape: a `StreamCall` that `stream` sends, or a `JobCall` that `startJob` sends.
- **Two spellings of one document generate the same bytes**: what is written is a function of the contract identity.
- **The TypeScript client is not a conformance claim.** It writes arguments in canonical text and reads results at
  their declared types through the codec `Fuaran.Core.Idl.Codegen` emits, and it is more lenient than the
  specification in what it reads: a member a result's type does not declare is ignored where section 3.5 refuses it,
  and `JSON.parse` reads a repeated member and an integer past 2^53. The generated file says so where it happens.
  Its binary, batching, streaming and jobs paths are held to the corpus's caller vectors of those profiles (below).

**`Fuaran.RPC.Client`** sends a call. A caller builds a `Client` over the transport it supplies (an
`IHttpTransport` from `Fuaran.Transport`) and passes it to every send; the client keeps nothing between calls:

```fsharp
open Fuaran.RPC
open Fuaran.Transport

let client = Client.create "https://shop.example/rpc" (HttpTransport.ofSend mySend)
let! outcome = Client.send client (Shop.Contracts.Catalogue.Calls.get { Id = "i-1" })   // Result<Item, CallError>
```

It sends the call under the highest schema version the method serves and, after `versionUnsupported`, once more
under the version negotiation chooses, never a third time. It sends a call again on an unknown outcome (no reply,
`transport`, or `cancelled` by the server) only for a method declared `idempotent`, under the transport's retry
policy, backoff and deadline; any other method is sent once, and a known outcome is never retried.

Whether an outcome is unknown is the error envelope's to say, never the reply's status: an envelope `transport` or
`cancelled` is sent again (for an idempotent method) whatever status it came with, any other envelope is the outcome
whatever its status, and only a reply that is no envelope is judged by its status. `Client.classify` is that reading,
which the client hands the transport's retry loop.

`Client.sendBinary` sends the same call in the binary encoding, through the same transport (its `SendBytes`);
versions and retries are as above. A server that does not serve the profile answers status 415 before it runs
anything, and the call is then sent once more in JSON. A caller that never calls `sendBinary` sends what it sent
before. The transport must carry bytes: build it with `HttpTransport.ofSendBytes`, or over an HTTP client that
implements all four members; one built with `HttpTransport.ofSend` carries text alone.

```fsharp
let client = Client.create "https://shop.example/rpc" (HttpTransport.ofSendBytes myByteSend)
let! outcome = Client.sendBinary client (Shop.Contracts.Catalogue.Calls.get { Id = "i-1" })
```

`Client.sendBatch` sends several calls as one request of the batching profile, each with its key, and answers each
call's outcome in their order; a run of more than 32 calls goes as several batches, one call goes alone, a call of a
method declared `alone` goes alone, and a server that serves no batches is sent each call alone. A call whose key is
not of the form of section 11.4, or repeats an earlier call's key, is refused unsent and the others are sent. The generated
TypeScript `sendBatch` refuses the same calls. `Client.stream` and `Client.watch` read a stream, or a job's watch,
through the transport's `StreamBytes`, whose response body is read piece by piece as it arrives, and hand each item
over as its frame is read; a `StreamStop` abandons the transport's stream, and stopping a watch never cancels its job.
`Client.startJob` starts a job and answers it with its handle. `Client.withTraceparent` attaches a validated W3C Trace
Context version-`00` `traceparent` header to a `Client` (replacing any existing `traceparent` field
case-insensitively) and returns `Error` on malformed text without throwing. `Client.withHeaderProvider` (and its
synchronous convenience `Client.withDynamicHeaders`) supplies rotating per-call headers — such as short-lived bearer
tokens and per-request `traceparent` values — on one shared `Client` across unary, binary, `$batch`, `job`, `stream`,
and `$watch` calls, validating `traceparent` via `Trace.tryRead`, deduplicating caller headers case-insensitively
(dynamic overriding static), and preventing caller headers from overriding or duplicating protocol-owned wire headers
(`Content-Type`, `Accept`, `Fuaran-Rpc-Schema`, reserved `Fuaran-Rpc-*`, and explicit `Fuaran-Rpc-Idempotency-Key`
headers on `$batch`, `stream`, `$watch`, `startJob`, and `sendBatch`). Retries link the calling workflow's ambient
`Async.CancellationToken` so cancelling the caller aborts in-flight retry backoff waits immediately on both `.NET` and
Fable / Node. Stream and watch readers attach `StreamStop` before checking the HTTP status, always invoke
`response.Abandon()` on non-200 or abnormal exits, catch `response.Next()` exceptions as `CallError.Transport`, and
bound both stream frames and non-200 error-body draining by `Client.MaxFrameBytes` (`Stream.DefaultMaxFrameBytes` =
4 MB by default, configurable via `Client.withMaxFrameBytes`).

**`Fuaran.RPC.Server`** is the server core, with no web framework in it. A table is built from dispatch entries,
and refuses a method that declares no authority, a method that is not a call and a duplicate route; `Server.serve`
takes a request as data and answers a reply as data, running the specification's checks in their order (the route,
the HTTP method, the media types, the schema version, the body's size, the arguments, then the host's admission and
the method). A route the table does not hold is refused by name. What the core does not decide, the host supplies
through `ServerHost`: the largest body it reads (`MaxBodyBytes: BodyLimit`, explicitly stated as either
`BodyLimit.Bytes n` or `BodyLimit.Unbounded` with no default filling it), the maximum concurrency of contiguous
read-only calls in a `$batch` request (`BatchConcurrency`, defaulting to `8` in `ServerHost.defaults`; `1` runs every
batch call strictly serially), how a started job's computation is scheduled (`ScheduleJob: (unit -> unit) -> unit`,
defaulting to `ServerHost.scheduleBackground` in `ServerHost.defaults` — off the request thread with a clean
`ExecutionContext` on `.NET`, or off the calling stack under Fable, with `ServerHost.scheduleNow` for deterministic
synchronous tests — and set with `ServerHost.withScheduleJob`), how two principals are compared for `$watch` handle
ownership (`SameOwner: 'Principal -> 'Principal -> bool`, defaulting to `ServerHost.structuralOwner` in
`ServerHost.defaults`, supplied without `'Principal: equality` via `ServerHost.defaultsWithSameOwner`, or set with
`ServerHost.withSameOwner` and `ServerHost.ownerBy` for per-request reference types), an optional host-wide
server-abandonment token for open streams and watches (`ServerAbandon: CancellationToken`, defaulting to
`CancellationToken.None` and set with `ServerHost.withServerAbandon`),
the admission of each call or job watch (`Admit`, handed `Admission` with `Method`, `Kind`:
`AdmissionKind.Call { Version; Arguments; Key }` for a call, `$batch` member, job start, or stream opening, or
`AdmissionKind.Watch handle` for a `$watch`, and `Traceparent: string option` read from the request's `traceparent`
header — shared by every member of a `$batch`, carried from the opening request to a job or stream, and taken from a
`$watch`'s own request; returning `AdmissionResult.Run context`, `AdmissionResult.Refuse error`, or
— for calls only — `AdmissionResult.Replay reply` to answer a `RecordedReply` from the host's record without running the
method), where the
authority the method declares, policy, replay records and rate limits are judged, a completion hook (`Complete`,
defaulting to `ServerHost.noComplete` and set with `ServerHost.withComplete`) handed each admitted call's `Admission`
and `CallOutcome`
(`CallOutcome.Replied reply` or `CallOutcome.StreamOpened`, once per call and once per `$batch` member) and awaited
before the reply leaves, and a fault sink (`OnFault`, defaulting to `ServerHost.noFault` and set with
`ServerHost.withOnFault`) called once with `(methodName, principal, traceparent, ex)` whenever any host-supplied function (argument
decoder, admission, method handler, result encoder, job start or job work, stream opening or producer, or completion hook)
raises an exception while the request's own `Async.CancellationToken` is not cancelled (exceptions raised by `OnFault`
itself are contained and never alter the reply):

```fsharp
let table = Server.register (Shop.Contracts.Catalogue.entries implementation) |> Result.defaultWith (failwithf "%A")
let host =
    ServerHost.defaults (BodyLimit.Bytes 65536) (fun principal admission -> admit principal admission)
    |> ServerHost.withComplete (fun principal admission outcome -> recordOutcome principal admission outcome)
    |> ServerHost.withOnFault (fun methodName principal traceparent ex -> logError methodName principal traceparent ex)
let! reply = Server.serve host table principal { Method = "POST"; Route = route; Headers = headers; Body = bytes }
```

Every host-supplied argument decoder runs inside the guard across single calls, binary calls, `$batch` members, job
starts and stream openings: a throwing decoder reports to `OnFault` once and answers `CallError.Decode` with subject
`Arguments` (`InvalidJson` at the empty path, HTTP 400) without leaking exception text. When the request's own
`Async.CancellationToken` is cancelled, calls, batches, job starts and stream bodies end as cancelled without invoking
`OnFault` or `Complete`, and a `$batch` stops without running any further member.

The host's HTTP adapter turns its framework's request into a `ServerRequest` (the route below where the methods are
mounted, header values with the white space around them removed) and writes the `ServerReply` back.

`Server.serveBinary` is the same function for a host that serves the binary profile: it takes the same request and
answers a `BinaryServerReply`, whose body is bytes. A request that asks in JSON is answered exactly as `Server.serve`
answers it; one whose `Content-Type` is `application/cbor` is read from its binary document and, when the method
ran, answered in one. Every failure is the error envelope in JSON. `Server.serve` does not serve the profile, and
answers such a request with status 415 before it runs anything, as it did before the profile existed.

`Server.serveProfiles` answers the three further profiles beside the core one, from a table that
`Server.registerProfiles` builds from call entries, job entries and stream entries: a batch executes contiguous
read-only (`Pure` and `ReadsHost`) calls concurrently up to `host.BatchConcurrency` while treating `WritesHost` (and
unregistered) calls as strict serial barriers, and assembles every call's reply in exact request order as `Server.serve`
answers each (continuing to serve `alone` methods per specification section 11.8); a stream's frames are written as the
host's function hands its results over;
a job's record is kept behind a four-act `JobStore<'Principal>` port the host supplies (`Start`, conditional `Move`
from an expected `JobSnapshot` answering `Result<JobSnapshot, JobMoveRefusal>`, `Read` answering `JobRecord<'Principal>`,
and `Wait` advancing past a seen `JobSnapshot`; the server constructs no store of its own), while the server core runs
the job's computation under `host.ScheduleJob` with a progress reporter `(float -> unit)` built for that job alone (out-of-band
movers read and conditionally move the record through `JobStore.Read` and `JobStore.Move`, and two movers cannot both
end one job), answers 202 with its handle, and streams `$watch` once admitted. `JobMemory<'Principal>` (with
`JobMemory.store`, `JobMemory.storeWithMaxActive`, `JobMemory.storeWith`, `JobMemory.storeWithLimits`,
`JobMemory.DefaultFinishedHold` = 15 minutes,
`JobMemory.DefaultMaxFinished` = 1024, and `JobMemory.Forget`) is the single-process in-memory witness: finished jobs
past either `holdDuration` or `maxFinished` are evicted oldest-first on an injected or elapsed clock while queued and
running jobs are never evicted (and an optional `maxActive` ceiling bounds concurrent non-terminal jobs), and a `$watch`
on an evicted handle answers `notFound` as an unknown handle does.
Cancelling a watch's workflow removes its waiter in $O(1)$ at once while the job runs on, and `JobMemory.Forget` drops the handle
and wakes any active watch (ending a watched non-terminal job with an `error` frame, `notFound`). When a server abandons
an open stream or watch (via `ServerHost.ServerAbandon` or `StreamingReply.BodyWithServerAbandon` /
`StreamingReply.write`) while the caller remains connected, it stops the producer or waiter without invoking `OnFault`,
writes a terminal `Frame.Failed CallError.Cancelled` (sections 12.6 and 13.5), closes the body cleanly, and leaves
watched jobs running (section 13.6). The port stores each
job's `Owner` and the server compares it against the caller through `host.SameOwner`, so a watch by another principal is answered `rejected`,
category `notFound`, as one of a handle the store does not hold, without calling `Admit` so a leaked handle reveals
nothing. Every watch of a held job passes `host.Admit` with the job's
`MethodDescriptor` and `AdmissionKind.Watch handle` (inside the fault/cancellation guard, with no `RecordedReply`
replayed and no `Complete` call) before any job state is streamed. The host's
admission is handed each call's idempotency key and may return `AdmissionResult.Replay` with a `RecordedReply` (`Result`
for a call, `Job` for a job start's handle and opening state, or `Error` for an error envelope) so a retried keyed call,
batch member, or job start runs once and answers byte-identical wire output, while `ServerHost.Complete` receives every
admitted call's `CallOutcome` before the reply leaves (and before `ScheduleJob` runs on a job start, cleaning up the
unscheduled record if `Complete` fails or cancels; recording a stream's opening as `CallOutcome.StreamOpened` with
no stream frames handed to the hook); whether to keep keys is the host's to decide. `Server.serveAll` (`BinaryServerAnswer`)
dispatches every profile — core JSON, binary CBOR on `call` routes, `$batch`, `stream`, `job` start, and `$watch` — from
one entry point. `Server.serve` and
`Server.register` keep their signatures.

`ServerTable`, `Server.serve`, `Server.serveBinary`, `Server.serveProfiles`, `Server.serveAll` and `JobMemory` are safe to call from any
number of threads (and pay no lock cost under single-threaded Fable): `JobMemory` runs `mint` and `clock` under its
lock, and `host.ScheduleJob`, the job's work and woken watch continuations run outside every lock. A host's `mint` and
`clock` must therefore not block waiting on another thread to enter `JobMemory`, and `ServerHost.Admit`,
`ServerHost.Complete`, custom `JobStore` witnesses and the methods' handlers must synchronise any shared host state of
their own.

Both packages run on .NET and under Fable.

**`Fuaran.RPC.AspNetCore`** is the thin ASP.NET Core HTTP adapter for `Fuaran.RPC.Server` (.NET only, over
`Microsoft.AspNetCore.App`; `Fuaran.RPC.Server` itself references no web framework). One call maps a route prefix onto a
registered `ServerTable` across every profile (core JSON, binary CBOR, `$batch`, `stream`, `job` start, and `$watch`),
preserving Kestrel's body ceiling under `BodyLimit.Unbounded`, closing HTTP/1.x connections cleanly on unread `413`
bodies, handling `UsePathBase` and reverse-proxy `X-Forwarded-Prefix` mounts, comparing `ClaimsPrincipal` `$watch`
owners by authenticated claims (`RpcAdapter.sameClaimsOwner`), disabling response buffering and flushing each stream
or watch frame as it is produced while propagating `HttpContext.RequestAborted` on reader disconnects and
`IHostApplicationLifetime.ApplicationStopping` as a terminal `cancelled` frame on graceful shutdown, logging unhandled
adapter exceptions to `ILoggerFactory`, and scoping root `"/"` mounts by each table's declared contract prefixes
(`Server.contracts`) so multiple tables compose without route ambiguity; who the caller is, authority, policy, audit,
rate limits, replay records, and job storage stay with the host:

```fsharp
open Fuaran.RPC
open Fuaran.RPC.AspNetCore

let table =
    Server.registerProfiles
        (Shop.Contracts.Catalogue.entries implementation)
        (Shop.Contracts.Catalogue.jobs implementation)
        (Shop.Contracts.Catalogue.streams implementation)
    |> Result.defaultWith (failwithf "%A")

let jobs = JobMemory.store newJobHandle
RpcAdapter.map "/rpc" host jobs table principalOf app |> ignore
```

`RpcAdapter.mapAsync` accepts an asynchronous or pre-route-refusing caller identifier
(`HttpContext -> Async<IdentifyResult<'Principal>>`, supporting `IdentifyResult.Unauthenticated` for `401` with an
optional `WWW-Authenticate` challenge as well as `IdentifyResult.Refuse`), `RpcAdapter.mapCore`, `mapBinary`, and
`mapProfiles` mount a subset of profiles, `RpcAdapter.claimsOwnerKey` and `RpcAdapter.sameClaimsOwner` expose the
authenticated `ClaimsPrincipal` owner rule, and `RpcAdapter.tryRoute`, `readHeaders`, `readRequest`, `writeReply`,
`writeBinaryReply`, `writeStreamingReply`, `writeAnswer`, `writeBinaryAnswer`, and `serve` expose the `HttpContext`
mapping primitives directly for custom middleware.

**`Fuaran.RPC.MVU`** makes a contract's calls effects of a [`Fuaran.MVU`](https://www.nuget.org/packages/Fuaran.MVU)
application. The generator writes the types (`Effects.fs`, above); this package holds the performer behind them. An
`update` returns a call as a value, and receives its reply as a message:

```fsharp
open Fuaran.MVU
open Fuaran.RPC.MVU
open Shop.Contracts

type Effect = Catalogue of CatalogueCall
type Resource = Shown of CatalogueQuery
type Msg = Answered of CatalogueReply            // CatalogueReply.Get (Ok item), or the one CallError it ended in

let session = Session.start newNonce |> Result.defaultWith failwith   // newNonce: the host's random source
let performer = Performer(Performer.optionsOver session currentUser clock client)

let interpreter: Interpreter<Msg, Effect, Resource> = {
    Interpreter.create
        (CatalogueEffects.kinds (Untrusted "shop.example"))
        (fun (Catalogue call) -> CatalogueEffects.perform performer Answered call)
        (fun _ (Shown query) -> CatalogueEffects.start performer Answered query) with
        DrainEnded = performer.DrainEnded
}
```

- **A drain is a batch.** The calls one drain emits are handed to the performer's sender together when the drain
  ends, and their replies are delivered in the order the calls were emitted, as one drain, whatever order they
  complete in. A method its contract declares `alone`, or one named in `Unbatched`, is sent alone and delivered as
  soon as it is answered. The sender is a parameter (`BatchSender`); the one `Performer.optionsOver` chooses,
  `BatchSender.batched`, sends a drain's calls as one request of the batching profile. `BatchSender.singly` sends
  each call alone, for a server that serves no batches.
- **Only reads share an element.** Equal reads emitted since the last write of the drain are sent once and each
  receives the reply. A write is always sent on its own, and is never merged with an equal write.
- **Every call has an idempotency key**: the session's nonce, the session's incarnation, and the placement the
  `Fuaran.MVU` runtime hands the call's effect, the sequence of the step that emitted it and its position in that
  step. A restore of the runtime's log sends an outstanding call again under the placement it was first emitted
  under, so a host that restores the session at the same incarnation sends it with the key its first attempt
  carried. A host that boots the runtime afresh keeps the nonce and calls `Session.reload`, which advances the
  incarnation, so a reload reproduces no earlier key. A query's fetch is a resource's, which the runtime places
  nowhere, and carries no key. The key is handed to the sender with the call; `BatchSender.batched` states it in the
  batch, and `BatchSender.singlyWith` in the header field the host names.
- **A cached read is held per identity, and sends no request while fresh.** A method that declares a cache lifetime
  is answered from the answer held under the caller's identity with no request while that lifetime lasts, and never
  from one held under another. A call that the contract says makes a method's answers stale drops them when it ran or
  may have run. The same method is also a query (`<Contract>Query`), a resource that honours the same lifetime:
  starting it while a held answer is within its lifetime delivers that answer and sends no request; with no held
  answer, or one past its lifetime, it fetches; and it fetches again whenever a call that makes it stale has run.
  While a query remains listed, the passing of the held answer's lifetime does not fetch on its own — it stays as it
  is until next started or made stale. To opt in to delivering a fresh held answer and still asking the server again,
  wrap the query in `<Contract>Query.Refresh` (or call `Performer.RefreshQuery` / `Performer.refreshQuery`).
- **`answers` is the application's word for the service, and a contract's `author` can only lower it.**
  `<Contract>Effects.kinds` (and each `MethodKind` function) takes the `Trust` the application gives the service:
  `FirstParty` for its own service, `Untrusted` for an outside one, `FromModel` for a model. A method whose contract
  declares `author` as `host` or leaves it unstated answers at that trust; one that declares a `party` lowers it to
  `Untrusted` under that party's name, whatever the application passed. A service's contract can never label its own
  answers `FirstParty` in a caller's runtime.
- **A kind declares the reply it may produce**, and the performer hands every answer, query reply, stream item and
  job event over labelled with its kind. The runtime refuses a message of a kind the kind does not declare and
  reports it to the host (`EnvelopeNotAccepted` with `ReplyUndeclared`); the application receives nothing for it.
- **Streams and jobs are resources.** A stream is a resource the model lists (`<Contract>Stream`): each item is
  handed over as it arrives, and when the model stops listing it, its request is abandoned. A job is started as an
  effect (`<Contract>Job`), and answered with its handle; the model keeps the handle, and a watch
  (`<Contract>Watch`) is a resource keyed by it. Stopping a watch never cancels the job, and a session restored from
  the model watches the job again by its handle. Both read through the transport of the client the performer is built
  with.
- **Threads.** The performer is not synchronised: a host with one thread, such as a browser, needs nothing, and a host
  with several sets `Enter` so that a sender's answer runs under the lock that guards its runtime. On the server,
  `ServerTable` and `JobStore` synchronise their own state across threads (`mint` runs under `JobStore`'s lock;
  `schedule`, the work and woken watches run outside it), while shared host state reached from `Admit`, `Complete` or a
  method's handler stays the host's to guard.

It runs on .NET and under Fable.

**`Fuaran.RPC.Program`** projects a `Fuaran.RPC` contract set into a closed `Fuaran.Program.Bounded` placement witness,
`Fuaran.Program.Runtime.EffectRegistry` wiring, and a companion `Fuaran.Core.Idl` plan vocabulary (`CheckedIdl`),
executing multi-step typed dataflow plans in a single turn under `Fuaran.Policy`:

```fsharp
open Fuaran.Core
open Fuaran.Policy
open Fuaran.RPC
open Fuaran.RPC.Program

let vocabulary =
    ProgramProjector.projectWith ProjectionConfig.defaults [ document ]
    |> Result.defaultWith (failwithf "%A")

let plan: RpcPlan = {
    Steps = [
        PlanStep.Call {
            StepId = "getLine"
            Method = "Inventory.get"
            Arguments = Map.ofList [ "sku", ValueExpr.Literal(JStr "SKU-1") ]
        }
        PlanStep.Call {
            StepId = "holdStock"
            Method = "Inventory.reserve"
            Arguments =
                Map.ofList [
                    "sku", ValueExpr.Hole("getLine", [ "sku" ])
                    "quantity", ValueExpr.Literal(JInt 2)
                ]
        }
    ]
    Outputs = [ "reference", ValueExpr.Hole("holdStock", [ "reference" ]) ]
}

let! outcome = ProgramExecutor.execute vocabulary invoker context plan
```

- **Closed witness, exact preflight validation, order-independent projection, and `CheckedPlanIdl` plan codec.**
  Callable (`call`) methods project deterministically to `fuaran.rpc/<Contract>.<method>` effect kinds, structural
  policy classes (`rpc:pure`, `rpc:reads-host`, `rpc:mutates-host`, `rpc:external-egress`, `rpc:party-author` plus
  declared `Authority`), `AnswerTrust` provenance lowered by the method's `author` (never raised), and a checked
  `Fuaran.Core.Idl` plan schema with typed `RpcHoleOrLiteral<'T>` holes, iterative collision-free `CaseTag`
  disambiguation, and commutative/associative `ProgramProjector.mergeHardenPolicy` across multi-contract inputs.
  `ProgramProjector.encodePlan` and `ProgramProjector.decodePlan` (with `PlanDecodeError`) round-trip `RpcPlan` to and
  from canonical `CheckedPlanIdl` JSON for storage, transport, or cross-process `NeedsApproval` resumption. Every
  `ValueExpr.Literal` and `CompensationValue.Literal` is validated directly against `(IdlType, ArgumentConstraint)`
  and canonical renderability before step 1 runs, and hole/compensation bindings enforce directional optionality
  subtyping (`T -> T`, `T -> Option<T>`, and `Option<T> -> Option<T>`, refusing `Option<T> -> T`).
- **Transitive provenance taint and zero raw intermediate exposure.** Upstream `Author.Party` (`ForeignParty`) and
  `AnswerTrust.Agent` (`Agent`) provenance propagates transitively across both `ValueExpr.Hole` data dependencies and
  enclosing `PlanStep.Choose` condition holes into `Fuaran.Policy` evaluations (`ProgramAuthors`), `EffectRegistry`
  gates, and non-self-approval checks. Intermediate step answers stay sealed inside `PlanStore` to satisfy downstream
  holes and compensations; `SettledPlan.Output` carries only the plan's declared `Outputs`.
- **Pre-execution `Budget`, `WindowCounters`, UTF-8 `PayloadBytes`, and single atomic `ApprovalGrant` gate.**
  Worst-case step, call, mutation, egress and host-declared unit ceilings (`Fuaran.Program.Bounded.Budget`) and
  `Fuaran.Policy` (counting UTF-8 `PayloadBytes`, advancing simulated `WindowCounters` across both `Allow` and
  `NeedsApproval` leaves, and combining mutually exclusive `Choose` arms by pointwise maximum) are evaluated across
  every reachable branch before step 1 runs. Any `Deny` leaf refuses the plan before step 1; one or more `NeedsApproval`
  leaves pause as `PlanOutcome.NeedsApproval` (`PausedPlan`) and admit execution under one digest-bound
  `Fuaran.Policy.ApprovalGrant` (`fuaran-core-v1\0` / `fuaran-grant-v1\0`, verified statically or lazily on dynamic
  hole clauses via `ProgramExecutor.executeWithSecondary`), refusing worker keys, tampered digests, replayed nonces and
  self-approvals and reporting `ConsumedGrantNonce` and `UpdatedCounters` across `SettledPlan`, `PausedPlan`, and
  `FaultedPlan`.
- **Fault- and cancellation-total bounded parallel read fan-out and prefix-only reverse-order compensation.**
  Independent `ReadsHost` branches run concurrently up to `MaxReadConcurrency` under `Async.StartWithContinuations`
  and `CancellationToken` registration, settling throwing or cancelled branches promptly on `.NET` and Fable / Node
  and merging in declaration order (`WritesHost` inside `ParallelReads` is statically refused). `RpcInvoker.ofHandlers`
  and `ProgramExecutor` guard unexpected handler exceptions into typed `CallError` / `FaultedPlan` outcomes; committed
  `WritesHost` steps are recorded in `ExecutedSteps` immediately on wire `Ok` prior to `prepareCompensation`; and when
  a later step faults, committed `WritesHost` steps with a declared `CompensationSpec` run their compensating RPC
  endpoints in strict reverse completion order.

It runs on .NET and under Fable.

### The goldens

`tests/goldens/inventory.contract.json` is a small contract with a call, a stream and a job, a read policy, an
idempotent write and a method that declines. `tests/goldens/inventory/` holds what the generator writes for it. The
gate holds those files to a fresh generation byte for byte, compiles the golden F# into the generator's suite and,
for `Effects.fs`, into the suite of `Fuaran.RPC.MVU`, on .NET and under Fable, and type-checks and runs the golden
TypeScript client. After a change to the generator or to
the sample contract, regenerate them with the one command:

```
dotnet run --project src/Fuaran.RPC.Generator -- generate --contract tests/goldens/inventory.contract.json --namespace Sample.Stock --out tests/goldens/inventory
```

## Building and testing

`pwsh ./run.ps1` runs every check, in eleven stages: tool restore, the publication-boundary sweep, the corpus, a
Fantomas check, the build, the package and its suite on .NET, the suite under Fable on Node, the generator (the
goldens held to a fresh generation, the tool packed, its suite on .NET, the golden F# under Fable, and the golden
TypeScript client type-checked and run, and the client the generator writes for the corpus's fixture contract run
against the corpus's caller vectors of the binary, batching, streaming and jobs profiles), the conformance stage (the client and the server core packed, each run
against every corpus vector of its role, each on its own, and the two against each other in process, on .NET and
under Fable), the mvu stage (`Fuaran.RPC.MVU` packed, and the generated effects run in a `Fuaran.MVU` runtime
over a virtual transport, with the batcher's ordering property over listed seeds, on .NET and under Fable), and the
aspnetcore stage (`Fuaran.RPC.AspNetCore` packed, and the sample contract's generated client run over an in-memory
ASP.NET Core `TestServer` and live Kestrel HTTP/1.1 loopback `HttpClient` across JSON and binary calls, batches,
refusals, `401` challenges, body-limit and keep-alive framing, `X-Forwarded-Prefix` routing, `ClaimsPrincipal`
`$watch`, streams, reader disconnects, graceful `ApplicationStopping` shutdown, concurrent jobs, and multi-table root
composition). It needs PowerShell 7, git, the .NET SDK `global.json` pins, Node 22 or
later with npm, and a checkout of the specification at the commit `Directory.Build.props` pins in
`<FuaranRpcSpecificationCommit>`:

```
git clone https://github.com/Fuaran-Core/fuaran-rpc-specification ../Fuaran-RPC-Specification
git -C ../Fuaran-RPC-Specification checkout <the pinned commit>
```

or anywhere else, named by the `FUARAN_RPC_SPEC` variable. The suites run every vector of the core and the binary
profiles for the caller and the server roles, through the runtime and through the client and the server core, and
fail when the corpus is absent: they never skip. A binary vector is a pair, the bytes and the JSON text they are the
image of, and the harness crosses each pair both ways. The generator stage also writes the TypeScript client of the
corpus's fixture contract to `artifacts/catalogue/` and runs every caller vector of the binary, batching, streaming
and jobs profiles against it, each count held to the manifest's. It also writes the TypeScript client of
`tests/Fuaran.RPC.Generator.Tests/ts/alone.contract.json`, a small contract with a method declared `alone`, to
`artifacts/alone/`, and runs `alone.ts` against it: `sendBatch` sends each such call in its own request, batches the
rest, and answers every outcome at its call's index. It installs one
npm package, the TypeScript compiler, at the version and integrity hash
`tests/Fuaran.RPC.Generator.Tests/ts/package-lock.json` records; that install is the stage's only use of the network.

`STABILITY.md` records each version and how a change moves it; `DECISIONS.md` records the design decisions.
[`docs/request-cost-of-typed-calls.md`](docs/request-cost-of-typed-calls.md) measures what one typed call costs a
server: the core behind Kestrel, behind a table of 100 patterns, and with its handler a typed function or a program.
[`docs/page-cost-of-typed-calls.md`](docs/page-cost-of-typed-calls.md) measures what typed calls cost a Fable browser
page: bundle bytes by package and module (with binary, stream and `Fuaran.RPC.MVU` additions) and module-load startup
CPU time.
