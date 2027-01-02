# Decisions

The design decisions of `Fuaran.RPC`, newest last. Each records what was decided, what was considered, and why. A later
decision that changes one says so and names it; an entry is never rewritten.

## D1 — The runtime is pure types and codecs over Fuaran.Core, and its package depends on FSharp.Core and Fuaran.Core.* alone (2026-12-07, fuaran-core#771)

**Decided.** `Fuaran.RPC` is the contract runtime every other package of this repository builds on: `CallError` and
the error envelope, the request and the reply of the core profile, version negotiation, and the contract document with
its identity and its method descriptors. It performs no I/O, holds no transport and starts nothing: a client, a server
and a generator take these values and add the effects.

**Dependencies: FSharp.Core and `Fuaran.Core.*`, and nothing else.** Today that is `Fuaran.Core.Wire` (the reader, the
decode layer, the refusal object and the canonical writer), `Fuaran.Core.Idl` (the contract declaration, the typed
decoder and encoder, contract well-formedness) and `Fuaran.Core.Text` (SHA-256), pinned by one `FuaranCoreVersion`
and restored from nuget.org. `Fuaran.Core.Wire` brings `Fable.Core` with it, as it does for every consumer. A test
reads the packed nuspec and fails when a dependency leaves the ceiling, or when the set is not exactly the four it is
today.

**Fable-clean.** The source ships under `fable/` in the package. The gate transpiles the shared suite, which reaches
the library by project reference, and runs it under Node, the corpus included: both hosts run the same cases. The Node
project compiles without nullness checking, because `Fuaran.Core.Idl` 0.47.1's `fable/` sources do not check under it;
the library's own build keeps it on.

## D2 — CallError has seven cases, and a method's own error is `Declined` (2026-12-07, fuaran-core#771)

**Decided.** A call ends in a value or in one `CallError`: `Refused`, `Decode`, `Rejected`, `Transport`,
`VersionUnsupported`, `Cancelled` or `Declined`, the seven cases of the error envelope. A reply is
`Result<'T, CallError>`, one level deep: a method whose answer is "a value, or an error of my own" answers its value as
the result and its error as `Declined`, so no reply nests a second result inside the first. `CallError.ofReply`
projects the error out of a reply of any result type, which lets one branch handle every call's failure.

`Category.RateLimit` carries its `retryAfterSeconds`, so a rate-limited rejection without them cannot be built. The
default status of each case is `CallError.defaultStatus`, the specification's table; an `Auth` rejection is 403 there,
and a `Decode` of a reply, which only a caller constructs, has none.

**The envelope never writes what its reader refuses.** `Envelope.write` reads back what it wrote and answers an error
when the reading differs, so an empty `served`, a non-positive version, a status outside 100 to 599, a refusal list
that is empty or a string holding an unpaired surrogate is refused at the writer rather than sent. Considered: smart
constructors for every constrained field. Rejected: they would turn the seven cases into opaque types for the sake of
four constraints, and a caller would lose the pattern match the cases exist for.

**The reader sharpens one Core behaviour.** `DecodeError.decoder` in `Fuaran.Core.Wire` places a malformed path step
at the `path` member and admits a negative index. The envelope reads a path itself: a step that is neither a member
name nor an index is `WrongKind` at that step, and a negative index is `OutOfRange` at that step.

## D3 — The corpus is the test, found by FUARAN_RPC_SPEC or beside the repository, at a pinned commit (2026-12-07, fuaran-core#771)

**Decided.** The suite reads the specification's conformance corpus and runs, from its manifest, every vector of the
core profile whose roles include `caller`, then every one that includes `server`, by its kind. It fails when the
number it ran is not the number the manifest lists for the profile and the role, counted from the manifest when it
runs, and it fails when the corpus is absent: a conformance check that passes without its oracle proves nothing. The
harness is shown to fail on changed copies of vectors, digest and all.

**Where the corpus is.** The variable `FUARAN_RPC_SPEC` names a checkout of the specification; without it, the
checkout beside this repository at `../Fuaran-RPC-Specification`. The suite's failure names both.

**Which corpus.** `Directory.Build.props` pins the specification commit in `<FuaranRpcSpecificationCommit>`, the one
place it is written. The publish workflow reads it and checks the specification out at that commit beside this
repository; `run.ps1`'s corpus stage refuses a checkout at another commit or one with changes under `corpus/` or
`spec/`, and sets `FUARAN_RPC_SPEC` for the stages after it. A change that adopts a new corpus moves the pin in the
same commit. Considered: a submodule. Rejected: it couples the two repositories' histories for one value, and a
checkout of this repository alone would then hold a stale copy rather than fail.

**The harness is written apart from the runtime.** The manifest's value notation is read into values by the harness's
own type-directed reader, and the notation of an error envelope into a `CallError` by its own reader, so a defect in
the runtime's readers cannot be matched by the same defect in the oracle. The host supplies only reading a file's bytes
and UTF-8 that refuses a malformed sequence: `UTF8Encoding` on .NET, `TextDecoder` with `fatal` under Node.

## D4 — A value at a declared type is written through Core's public node encoder (2026-12-07, fuaran-core#771)

**Decided.** `Fuaran.Core.Idl` reads a value at a declared type (`Decode.valueStrictDetailed`) but exposes no encoder
for one: the typed value encoder is internal, and the one public entry point that takes a typed field is
`Encode.encodeNode`. The runtime adds two names to the contract's vocabulary, neither of them an identifier, so
neither can collide with a declared name: a record whose fields are the method's arguments, and a kind with one field
of the type being written. A value is written as that kind's only field and taken back out of the node.

The arguments document is read and written exactly as that record (section 5.3 of the specification): `WrongKind` for
a body that is not an object, `MissingField` for an absent required argument, `UndeclaredMember` for a member that
names no argument, and an `omitDefault` argument restored on read and omitted on write. The argument constraints are
the runtime's own check, after the record reads, because Core's is private. Considered: an encoder of the runtime's
own. Rejected: two encoders of one canonical form diverge, and the corpus would then be testing the copy.

## D5 — An escape of an unpaired surrogate is read as U+FFFD before Core's reader sees it (2026-12-07, fuaran-core#771)

**Decided.** Section 2.6 of the specification reads an escape that names an unpaired surrogate as U+FFFD. Core's
strict reader refuses it as `InvalidJson`. Every text the runtime reads (a request, a reply, an envelope, a contract
document) first has each such escape inside a string replaced by `�`, an escape of the same length, so a refusal's
position does not move; an escaped pair stays a pair, and text outside a string is copied unchanged. The corpus has no
vector for the rule, and the runtime's own cases hold it, with carriage return as white space beside it.

## D6 — The contract descriptor holds Core's declaration, read once, with its canonical text and identity (2026-12-07, fuaran-core#771)

**Decided.** `ContractDocument.read` reads a contract document in any spelling section 2.6 reads, refuses one that
declares no contract, breaks its vocabulary's rules or is not well formed by section 3.6, and keeps the declaration,
its canonical text and its identity, `sha256:` and the digest of that text. A `MethodDescriptor` is the document, the
contract's name and Core's `IdlMethod`: the runtime does not copy the method's fields into a record of its own, so a
field Core adds reaches a host without a change here. A generator embeds the canonical text and reads it at start-up
with the same function.

**The API takes text, not bytes.** Refusing bytes that are not UTF-8 belongs to the boundary that turns bytes into
text, which is the transport's.

## D7 — The binding seam: codecs carry values, and the runtime judges every document (2026-12-07, fuaran-core#772)

**Decided.** The runtime gains the types generated code is written against and a client and a server are built over,
in `Binding.fs`: `MethodBinding<'Arguments, 'Result>` (a method's descriptor with the codecs of its arguments and of
its result), `Call<'Result>` (what a client proxy member answers: the method, the request's body, and how a reply is
read), `ReadCall<'Context>` and `DispatchEntry<'Context>` (what a server's table holds for a method: read a body, and
then run it under the host's context), and `MethodRegistration` (the method's capability, with the authority it
declares). They are values and pure functions. Nothing in them sends, serves, opens a connection or knows a status.

**A typed codec carries a value and judges nothing.** Every document that crosses is judged by `Request` and `Reply`
at the method's declared types, which the corpus holds: a refusal is the one the runtime gives, and the bytes written
are the ones it writes. The generated codec then only moves an admitted document into a host type and back.
Considered: letting the generated codec read and write alone. Rejected: it is a second reader of one wire, it does
not check an argument's constraint, and the corpus would no longer be testing what a host runs.

**Where a failure lands.** Arguments a caller cannot send (a server would refuse them, or they have no canonical
text) make a call whose `Body` is `Decode` with subject `Arguments`: the call did not run. A body a server cannot
read is the same case, from the other side. A result the handler answers that its declared type does not admit is the
server's fault and is `Rejected` with category `System`. A handler answers `Result<'Result, CallError>`, so a
method's own error is `Declined` and a reply stays one level deep (D2).

**A handler is `'Context -> 'Arguments -> Async<Result<'Result, CallError>>`.** `Async` because it is what the family's
transport seam answers and what Fable compiles. One arguments value, not one parameter an argument, so that adding an
optional argument to a contract does not change a function's arity. The context is the host's: the caller's identity,
a cancellation signal, whatever its gates decided.

**A registration carries the authority beside the capability.** `ContractProjection.capabilityOf` in
`Fuaran.Core.Idl` projects a method to a `Capability`, which carries the declared result and the effect class and not
the authority. `MethodRegistration` holds the capability and the authority together, so a host that registers a
method has what its gate needs in one value. The capability is placed on a server.

**This amends D1's count.** The package now references `Fuaran.Core.Function` directly, for `Capability`, `Placement`
and `CapabilityRegistry`: five dependencies where D1 says four, all inside D1's ceiling. `Fuaran.Core.Idl` already
depended on it, so no package joins the closure. The package test pins the five.

## D8 — The generator is a dotnet tool that reads the contract document and nothing else (2026-12-07, fuaran-core#772)

**Decided.** `Fuaran.RPC.Generator` is packed as a dotnet tool whose command is `fuaran-rpc`, at the repository's one
`<Version>`. `fuaran-rpc generate --contract <file> --namespace <Namespace> --out <directory>` writes the files;
with `--check` it writes nothing and exits non-zero unless the directory holds exactly what it would write. A build
of any kind can run a command: an MSBuild target, a script, a continuous-integration step, a build in another
language that only wants the TypeScript client.

Considered: an MSBuild task or a build-time project that consumers reference. Rejected for three reasons. A task
puts the generator's dependencies (the Core generator and everything it needs) into the restore graph of every
project that uses it, at versions that must then agree with the project's own; a tool package carries its closure
and declares no dependency, and a test holds it to that. A task is reachable only from MSBuild. And a task invites
generation on every build, where the output is meant to be committed and held to its document: `--check` is that
hold.

**It reads the document.** The generator's input is the text of one contract document. It never loads the assembly
the contract will be compiled into, and never reflects over a type. The only resource it reads from itself is the
TypeScript client runtime, a file embedded in the tool and copied unchanged into the client it writes.

**What is generated is a function of the contract identity.** The document is read, then read again from its own
canonical text, and everything is written from that second reading. Two spellings of one document (members in
another order, a set listed the other way round) therefore generate the same bytes; a test respells the sample and
compares. Every file ends its lines with a line feed and holds no byte-order mark, on every host.

**Refusals have names.** A run writes every file or none. `Refusal.name` is stable: `NoAuthority`, `Document`,
`Namespace`, `NameTaken`, `UnsupportedType`, `Emitter`, `EmitterShape`. The command prints the name and exits 1.

## D9 — The generator composes what Fuaran.Core.Idl.Codegen emits, and writes only what it does not (2026-12-07, fuaran-core#772)

**Reused, from `Fuaran.Core.Idl.Codegen` 0.47.1 and `Fuaran.Core.Idl`, unchanged:**

- `Gen.fsharpTypes`: the F# types (`Types.fs`).
- `Gen.fsharpCodecModule`: the encoder and strict decoder of each record, over those types (`Codec.fs`).
- `Gen.typescriptModule` and `Gen.typescriptDeclarations`: the TypeScript codec and its declarations (`codec.js`,
  `codec.d.ts`).
- `Gen.jsonSchema` and `Gen.contractArgumentSchemas`: the JSON Schema of the declarations and of each method's
  arguments.
- `FStarTarget.partition`, `.vocabularyModuleFrom` and `.proofsModuleFrom`: which kinds the F* target models, the
  model, and the round-trip theorems.
- `ContractProjection.capabilityOf` and `CapabilityCodec.encodeJson`: a method as a capability.
- `Artifact` and `Contract.faults`, through the runtime's `ContractDocument.read`: the document, its canonical text,
  and whether it is well formed.

**Added, because nothing in Core emits it:** the binding of each method to those codecs; the client proxy member, the
server record and its dispatch entries; the registration list; the TypeScript client runtime and the calls; the
manifest; and the refusals.

**How a method reaches emitters that are driven by declarations.** Core's emitters write code for records, unions,
enums and kinds, not for contracts. The generator adds, to the document's vocabulary, one declaration for each
method's arguments (its members are the arguments as declared) and one for each method's result (its one member is
`result`), named `<Contract><Method>Arguments` and `<Contract><Method>Result`. For F# they are records, so the
arguments document is that record's wire and a result of any type rides as a record's member, which the binding
unwraps (`ResultBinding.ofRecord`); a method with no argument takes `unit`, and one that answers nothing has no
record. For TypeScript and F* they are kinds, because those two backends are driven by kinds; it is
`FStarTarget.contractTypes`' vocabulary for every contract at once, each kind named for its contract so that two
contracts may share a method id. A name the document already uses is refused as `NameTaken`.

**Two places where the emitted F# is adjusted, each a line, each named in the source.** A vocabulary with no kind
makes `Gen.fsharpTypes` end with a union of no cases, which does not compile: the types are cut where the node types
begin, and an emission that does not have that shape is refused as `EmitterShape`. The emitted codec module parses
an int64 with a culture argument, which Fable reports as an error: that line gets a second arm under
`FABLE_COMPILER` that parses the already-validated text bare, and the .NET arm is the line as emitted. Both are
reported to Core; when Core's emitters change, the adjustments find nothing to do and the gate shows it.

**One small printer of its own.** Core has no public function from a type to its F# spelling, and `Contract.fs` must
name each method's result type. The generator prints the types of section 3.5 of the specification, the ones a
method of this version uses, and refuses a method whose result or whose argument is of another type (`json`, `node`,
a record or union that takes type parameters) as `UnsupportedType`, naming the method and the position.

**The F* evidence is partial, and says so.** The F* target does not model a kind with an argument whose default is a
number (it cannot spell the default in its opaque numeric model). Such a kind is left out of the model and named in
`manifest.json` with Core's reason: named, never dropped. The model and theorems are text here. Checking them needs
the proof kit of `Fuaran.Core`, which this repository's gate does not run; the gate holds their bytes.

## D10 — A method with no authority is refused by name, ahead of every other fault (2026-12-07, fuaran-core#772)

**Decided.** A document that holds a method whose `authority` is absent or empty is refused as
`Refusal.NoAuthority`, naming every such method as `<contract>.<method>`, and nothing is written. The check reads
the text as JSON and looks at that one member, before the document is read as a contract.

Considered: leaving it to the document's own reading. `Fuaran.Core.Idl` already refuses such a document, as one
schema fault among the others it knows, in a sentence. Rejected as the only guard: a build's log and a test need a
name to hold, and the name must not depend on the wording or the ordering of another library's faults. Generating a
method that any caller may call is the one thing the generator must never do by accident, so it is checked first and
on its own. A method open to every caller says so with a value its host defines.

**Authority is declared here and enforced by the host.** The generator carries the declared authority into
`MethodRegistration`, into the evidence, and into the documentation of each generated member. It generates no check
of it: what a value of the authority vocabulary means, and who holds it, is the host's.

## D11 — A stream or a job is bound and registered, and nothing that guesses its wire is generated (2026-12-07, fuaran-core#772)

**Decided.** For a method of shape `stream` or `job` the generator writes its types, its codecs, its `MethodBinding`,
its registration in the capability registry, its entry in the evidence, and its line in the manifest with `callable`
false. It writes no client proxy member, no slot in the server record and no dispatch entry, in F# or in TypeScript.
The specification's core profile does not say how a stream's values or a job's progress travel, and a member that
called one as if it were a call would be a guess with a type signature. The generated file says so beside the
binding.

When the profiles that define those wires exist, the generator adds the member and the entry for each shape; the
binding and the registration it writes today are what they will be built on, and stay as they are.

## D12 — The TypeScript client is generated from the same document, over Core's codec, and is not a conformance claim (2026-12-07, fuaran-core#772)

**Decided.** `client.ts` is a runtime of fixed text (the outcome of a call, the error envelope's reader, version
negotiation, and `send` over an HTTP function the caller supplies) followed by what the document determines: the
types of each method's arguments and result, and a member per method of shape `call`. It keeps no state and reaches
the network only through the function it is given. `send` sends a call once more only when the server answers
`versionUnsupported` with a version the client also speaks; whether to retry is the caller's decision.

**It reaches Core's codec through a kind.** Core's TypeScript backend emits one encoder and one decoder, for a node
whose kind is one of the vocabulary's. The client writes a method's arguments as such a node and takes the kind's
object out of the text, and reads a result by placing the reply's body inside one. The alternative was a second,
hand-written TypeScript codec for the specification's types: rejected for the reason D4 gives for F#.

**Where it is more lenient than the specification, stated in the generated file and pinned by the gate.** Core's
TypeScript decoder has no strict mode, so a member a result's type does not declare is ignored where section 3.5
refuses it. The envelope and the pre-check of a reply's body use `JSON.parse`, which reads a repeated member and an
integer past 2^53. The client does not check an argument's constraint before sending: the server does. For these
reasons the client claims no conformance profile; the caller role of the corpus is run by the F# runtime.

**It is type-checked and run in the gate.** `tsc`, strict, at a version pinned exactly with a committed lockfile,
over the golden client and a file that uses it; then the compiled client runs under Node against a fake HTTP
function. The install is the gate's one use of the network beyond package restore.

## D13 — The goldens are generated by one command, held byte for byte, and compiled into the suites (2026-12-07, fuaran-core#772)

**Decided.** `tests/goldens/inventory.contract.json` is a sample contract: calls, a stream and a job, a read policy
of each kind, an idempotent write, a method documented as declining, and types that reach an enum, a record, a
union, a set, a decimal, an int64 and an optional member. `tests/goldens/inventory/` is what the generator writes
for it, committed. One command regenerates it (README, "The goldens").

The gate holds the goldens three ways. The command's own `--check` compares every file byte for byte and refuses a
file the document does not generate. The generator's suite does the same comparison in process. And the golden F#
files are compiled, as written, into the suite on .NET (warnings as errors, nullness on) and into a second project
that Fable transpiles; both run the same cases, which use the generated code as a host would: calls built, served
in process through the dispatch entries, and read back. A generated file that stops compiling on either host, or
whose behaviour changes, fails the gate even when its bytes are what the generator writes.

Considered: generating into a temporary directory in the gate and compiling that. Rejected: a second copy can pass
while the committed one is stale, and a reviewer of a generator change would not see what it does to generated code.
The goldens are the review surface, and are excluded from formatting because their bytes are the generator's.

## D14 — The client and the server core are two packages beside the runtime, each with a dependency set a test pins (2026-12-07, fuaran-core#773)

**Decided.** `Fuaran.RPC.Client` is the send path of a call and `Fuaran.RPC.Server` the server core, each its own
package at the repository's one version, both in the namespace `Fuaran.RPC` so that code written against the generated
files reaches them with the `open` it already has. Their dependencies:

- `Fuaran.RPC.Server`: FSharp.Core and `Fuaran.RPC`, and nothing else. A host brings its own web framework; the
  server core reaches none.
- `Fuaran.RPC.Client`: FSharp.Core, `Fuaran.RPC` and `Fuaran.Transport`, pinned by one `FuaranTransportVersion` and
  restored from nuget.org. The transport is where an HTTP call, its retry loop and its classification of a failure
  already live; the client adds the binding's rules on top and owns no second loop.

A test reads each packed nuspec and fails when the set is not exactly these, and when the version of `Fuaran.RPC` it
depends on is not the repository's own.

**Both are Fable-clean, and the server core deliberately so.** Each ships its source under `fable/`, and the gate
transpiles the conformance suite, which reaches both by project reference, and runs it under Node, the corpus
included. For the client this is the transport's own posture. For the server core it is a choice: a host running on
JavaScript (a Node service, a worker) can serve a contract with the same core, checked by the same corpus. It costs
one thing: the core reads the body's bytes as UTF-8 with a decoder of its own (`Utf8.decode`, strict: an overlong
form, a surrogate, a code point past U+10FFFF, a stray continuation byte and a truncated sequence are refused, and a
byte order mark is kept as the character it is), because the platform's decoders differ between .NET and JavaScript
in what they replace and what they refuse.

Considered: one package holding both. Rejected: a caller would take a server it never runs, and the client's
dependency on the transport would reach every server.

## D15 — The server core is a function from a request to a reply, with a declared seam for what the host decides (2026-12-07, fuaran-core#773)

**Decided.** `Server.serve host table principal request` answers a `ServerReply`. The request is data: the HTTP
method, the route below the base the methods are mounted at, the header fields with the white space around each value
removed, and the body's bytes. The reply is data: a status, header fields and a body. The host's HTTP adapter makes
one from its framework's request and writes the other back; nothing in the core knows a framework.

**The seam is a record, `ServerHost<'Principal, 'Context>`**: the largest body the host reads (`MaxBodyBytes`), and
`Admit`, which is handed the principal and the call as the core has read it (the method's descriptor, the version it
is read under, the arguments at their declared types) and answers the context the method runs under, or the error
that ends the call. Authority, policy, approval and rate limits are judged there, by the host, from what the method
declares (section 3.3). Who the principal is, the host establishes from its credentials before it serves, so it is an
argument of `serve` and not something the core reads from the request.

**The checks of section 5.6 run in its order, and the first that fails is the answer**: the route, the HTTP method
(405 with `Allow: POST`), `Content-Type` (415: `application/json`, with `charset=utf-8` and no other parameter), the
`Accept` field when present (406 unless a range of weight above zero admits `application/json`), the schema version
(by `Negotiation.serve`), the body's size (413, `LimitExceeded` at the empty path), the body as UTF-8 and as the
method's arguments, then the admission and the method. Every reply carries `Cache-Control: no-store`; a reply with a
body says it is `application/json`; a rate-limited rejection carries `Retry-After` (section 6.8). The core does not
trim a header value: removing the white space HTTP allows around a field value is the adapter's, and a value the core
is handed with white space in it is read as written.

**Registration refuses what a table may not hold, by name, and registers nothing unless it registers everything**:
a method that declares no authority (`NoAuthority`, as D10 refuses it at generation), a method whose shape is not
`call` (`NotACall`), and a second entry for a route the table holds (`Duplicate`). A table built by hand is held to
the same rule as one built from generated entries. **A route the table does not hold is answered `refused`, reason
`unknownMethod`, naming the route**: there is no fallthrough to a default handler, and a route is compared exactly,
case and trailing solidus included (section 5.1).

## D16 — What the host's own code does wrong is answered as the host's failure, without its text (2026-12-07, fuaran-core#773)

**Decided.** Four things end a call `rejected`, category `system`, status 500: an exception raised by the host's
admission or method, answered "the host failed" and never with the exception's text, which may hold what the caller
must not see; a method whose answer does not match its declaration (a body for a method that answers nothing, none for
one that answers a value); a method that ends in `decode` with subject `reply`, which only a caller constructs, so a
server that answers it is passing on a failure of something it called; and an envelope that has no canonical text (a
message holding an unpaired surrogate), sent instead as a `system` rejection with no message.

Considered: sending a host's `decode`/`reply` as written, with a status of 502. Rejected: section 6.3 gives that case
to the caller, and a caller reading it from a server would take the server's dependency's failure for its own reply
failing to read. Flagged for review all the same: a host that wants to say "something I called answered badly" has
`transport` for it, and the generated server record could say so in its documentation.

## D17 — The client takes its transport as a value, resends once on versionUnsupported, and retries only an unknown outcome of an idempotent method (2026-12-07, fuaran-core#773)

**Decided.** A `Client` is a value the caller builds and passes to every `Client.send`: the base its methods are
mounted at, the `IHttpTransport` it sends through, the caller's own header fields, the retry loop's host (clock,
sleep, jitter and cancellation), the retry policy and a deadline. The client keeps nothing between calls.

**Versions (section 7.4).** The caller speaks, for a method, every version the declaration it was generated from
serves, and sends the highest. After `versionUnsupported` it sends the call once more under `Negotiation.choose` of
what it speaks and what the server served, when that is a version it has not sent; the answer to that second request
is the outcome, whatever it is. There is never a third request: a server that answers `versionUnsupported` twice is
not negotiating, and a client that kept going would loop between two servers behind one route.

**Retries (section 5.7).** An attempt is retried only when its outcome is unknown, that is `transport` or `cancelled`
by the server, and the transport's own classification finds the failure retry-worthy (no response, a 429 or a 5xx),
and only for a method declared `idempotent`: every other method is sent once. A known outcome is never retried,
whatever the method declares: a `rejected` with category `rateLimit` is answered to the caller, who reads
`retryAfterSeconds` from it and decides. The client runs the transport's `RetryLoop` with that rule as the attempt's
classification, so the policy, the backoff, the deadline and cancellation are the transport's, unchanged. When the
loop stops short, the caller's cancellation is `cancelled`, a reply that arrived is read as any reply is, and no reply
is `transport` with no status.

**Reading a reply (section 5.7, steps 2 to 4).** 200 and 204 are the call's reader's, which knows what each means for
its method. Any other status is read as an envelope; a body that is not one is `transport` with the reply's status,
never the read's refusal.

**Not in this version:** an idempotency key on a retried request (the transport can send one; which value a call uses,
and whether the server must honour it, is not in the core profile), batching, and the streaming and job shapes. Each
attaches to `Client.send` and to the seam of D7 without changing what is here.

## D18 — One corpus harness certifies the runtime, the client and the server core, through a subject per role (2026-12-07, fuaran-core#773)

**Decided.** The harness of D3 now runs a `Subject`: a record of the directions a role performs on the wire, each
optional (write a request, read a request, write a reply, read a reply, write an envelope, read an envelope, state a
version, choose a version). A vector runs when the subject performs a direction its family and kind need, and the
count of vectors run is held to the manifest's for the role, so a subject that lacks a direction fails the count; an
absent corpus fails as it always did. The runtime is one subject in both roles. The client is the caller's subject,
framing with `Client.request` and reading with `Client.read`; the server core is the server's, reading a request and
writing a reply and an envelope through `Server.serve` and `Server.errorReply`. A test shows each guard failing: a
subject with a direction removed fails the count, and a host with no corpus fails.

Then the two are run against each other: every generated call of the sample contract (D13) sent by `Client.send`
through a transport that hands the request to `Server.serve` over the generated entries, in process; and every
request vector the client writes, read back by the server core to the same arguments.

## D19 — A contract document's declaration is the one its canonical text reads to; D6 amended (2026-12-07, fuaran-core#773)

**Decided.** `ContractDocument.read` computes the canonical text and then reads the declaration from that text, not
from the text it was given. Two spellings of one document, which D6 already gave one identity, now also give equal
declarations and equal descriptors, with every set (a method's authority, its served versions) in canonical order. A
host comparing descriptors, or a table keyed by them, could otherwise tell two spellings of one contract apart. D6
otherwise stands.
## D20 — A contract's calls are effect values of a Fuaran.MVU application: the generator writes the types, and a fifth package holds the performer (2026-12-07, fuaran-core#774)

**Decided.** The generator gains a third projection, `mvu-effects`, which writes one file, `Effects.fs`. Per
contract with a method of shape `call` it holds `<Contract>Call` (a case per such method, carrying the method's
arguments record), `<Contract>Reply` (a case per such method, carrying `Result<'Result, CallError>`),
`<Contract>Query` (a case per method that declares a cache lifetime) and the module `<Contract>Effects`: `kinds`,
`replyKind`, `error` (any reply to its `CallError`, through `CallError.ofReply`), `perform` and `start`. An
application holds the call type in a case of its effect type, the reply type in a case of its message type and the
query type in a case of its resource type, and writes one line of its interpreter for each. Building a call sends
nothing; the test of an `update` compares the calls it returned.

Everything behind those lines is `Fuaran.RPC.MVU`, a new package: the generated file names its `Performer` and
`MethodKind`, and holds no logic of its own that a second contract would repeat. The performer takes its transport
as a parameter (a `BatchSender`, D21) and keeps no state outside itself; an application builds one and passes it to
the generated functions.

**Why a file of its own, in the same generation.** A build that has no `Fuaran.MVU` application leaves `Effects.fs`
out of its project and compiles the rest as before; a build that has one adds the file and the package. A separate
command or a flag was considered and not taken: the generator stays a function of the contract identity (D8), with
one set of bytes per document.

**Names.** A case is the method's id with its first letter in upper case, or `M` and the id when the id begins
with an underscore. Two documents are refused, as `NameTaken`, that were not before: a contract named as another's
name followed by `Call`, `Reply`, `Query` or `Effects`, and two methods of one contract whose cases would have one
name.

**Dependencies.** `Fuaran.RPC.MVU` depends on FSharp.Core, `Fuaran.RPC`, `Fuaran.RPC.Client`, `Fuaran.MVU` and
`Fuaran.Core.AiSurface`, and a test reads the packed nuspec and holds the set to exactly these. `Fuaran.MVU` is the
one package of its family the performer needs, and the kernel alone does not hold the interpreter types it writes
against. Its version is one property, `<FuaranMvuVersion>`. `Fuaran.Core.AiSurface` is used by no source here:
`Fuaran.MVU` asks for it at the `Fuaran.Core` version it was built on, which is not this repository's, and naming it
at `<FuaranCoreVersion>` keeps the closure of an application that takes this package on one `Fuaran.Core` version
instead of two. The suite runs a real `Fuaran.MVU` runtime over that closure, on .NET and under Fable.

## D21 — A drain is a batch: sent together through a sender the host supplies, answered in emission order as one drain (2026-12-07, fuaran-core#774)

**Decided.** The performer collects the calls a drain emits and, when the runtime tells the interpreter the drain
has ended, hands them to its `BatchSender` as one list of `BatchElement` (the method, the arguments document, the
key), in emission order. The sender answers one reply per element, in the elements' order, or one failure for the
whole batch. When the batch is answered the performer settles every call with its own element's reply and delivers
the replies in emission order as one drain: the first delivery opens a drain, and the rest join it from the
interpreter's `DrainEnded`, so the application renders once for the batch. No reply of a batch is delivered before
all of them are known.

**The sender is the seam.** `BatchSender.singly` sends each element as its own request through a `Client`, all at
once, and gathers the replies. That is what this version provides, because the specification defines no batch
request. A sender that writes one request for the whole list replaces it by a record copy of the performer's
options; generated code, the application and this package's tests of the performer do not change. A fixed limit on
a batch's size, splitting, and a reply stream are the sender's, for the same reason.

**What shares an element.** A read (a method whose effect does not write the host) is sent once for every equal
read, the same method with the same arguments document, emitted since the last write of the batch; each of them
receives the reply. A write is always an element of its own and is never merged with an equal write: two equal
writes are two acts. A read after a write is not merged with an equal read before it, because the write may have
changed its answer.

**A count that does not match.** A sender that answers fewer or more replies than it was handed elements has
answered nothing the performer can pair with a call. Every call of the batch ends in one `transport` error that
says so, the miscount is reported (`BatchMiscounted`), and nothing is paired by position. A failure of the whole
batch ends every call in that failure.

**Opting out.** A method named in the options' `Unbatched` is sent alone and delivered as soon as it is answered,
behind no other call: for a call whose answer the application should not wait on a slow neighbour for. It is an
option of the performer and not a member of the contract, because the contract language has no member for it;
should it gain one, the generator would write the set.

**Threads.** The performer is not synchronised. Every entry into it, from the runtime or from a sender's answer,
must run to its end before the next: the options' `Enter` is where a sender's answer re-enters the host. It runs at
once by default, which is right for a host with one thread; a host with several runs it under the lock that guards
its runtime. On .NET an F# async resumed from inside another resumes through the synchronization context or on the
thread pool, so a .NET host with no such context must set it.

**The ordering property is tested, not proved.** `tests/Fuaran.RPC.MVU.Tests/Shared/OrderingTests.fs` states the
property and its premise, and checks it over runs generated from listed seeds, with completion in arbitrary order
and with batches that overlap, on .NET and under Fable, reading no clock.

## D22 — An idempotency key is the session's nonce, its incarnation, the step and the position, and the wire states it only when the host says how (2026-12-07, fuaran-core#774)

**Decided.** Every call the performer sends has a key, `IdempotencyKey.make`: `<nonce>.<incarnation>.<step>.<position>`.
The nonce is random text the host makes once for a session, from a source it supplies: this package reads no
random source of its own, so a test's keys are the test's. The incarnation counts the times the session's
application has started, and `Session.reload` advances it. The step is the ordinal of the drain whose calls are
being sent, counted by the performer from one, and the position is the call's place among the calls that drain
emitted. A nonce holds only ASCII letters, digits, `-` and `_`, so no part holds a full stop and two keys are equal
only when all four parts are.

**Why the incarnation.** A reload starts the application again with the step count at one. If the host keeps the
nonce across the reload, which it must for a server to recognise a retried call of the session, the incarnation is
the only part that differs, and a test shows a reloaded session reproduces no key of the one before.

**Why the performer counts the step.** The runtime hands a performer neither the sequence number of the step that
emitted an effect nor the effect's position in it. The performer's own count is as good for uniqueness; it is not
the runtime's sequence number, and a host must not read it as one.

**One key per attempt.** A call sent again by the client's retry (D17) carries the same key on every attempt: the
key is a field of the request the client retries, not something made per send. Only a method declared `idempotent`
is sent again, as D17 decided.

**On the wire.** The specification reserves the header `Fuaran-Rpc-Idempotency-Key` for a later profile, and says a
host of this version does not send it. `BatchSender.singly` therefore states no key; `BatchSender.singlyWith` takes
the header fields to add per element, for a host whose server has agreed a field with it. The key is always handed
to the sender as data, so a later sender states it without a change here.

## D23 — A cached read is held per identity, for the lifetime its method declares, and dropped by the calls the contract names (2026-12-07, fuaran-core#774)

**Decided.** A method whose read policy is `cached` is generated twice: as a call, like any other, and as a query,
a `Fuaran.MVU` resource. `ReadCache` holds an answer under the identity the call was made under, the method and
the arguments document, until the declared lifetime has passed on the clock the host supplies. The identity is
the options' `Principal`, read when a drain's calls are sent and when a query starts. A lookup under another
identity finds nothing: what one principal was allowed to read is never delivered to another, and a named test
shows it failing when the identity is left out of the key.

A call is answered from the cache, with no request, while its answer may be reused. A query delivers the held
answer at once when there is one, then the fresh answer, and the fresh answer again whenever a call that the
contract says makes the method stale has run.

**What makes an answer stale.** A call of a method whose read policy is `invalidates` drops every held answer of
the methods it names, under every identity, when it succeeded or when its outcome is unknown (`transport`,
`cancelled`): it may have run. A call that was refused, rejected or declined did not run, and drops nothing. A read
sent in the same batch as such a write is not held, because sent singly the two reach the server in no promised
order; and a read emitted after a write in a batch is not answered from the cache.

**Only what read.** An answer is held only when it read at the method's result type. An error is never held.

**What this does not decide.** A reply to a call already sent when the identity changes is delivered to the
application that made the call, and held under the identity it was sent under. A host that changes identity ends
the application's session and starts another, with a new performer; the cache may outlive both, because nothing in
it is found under another identity.

## D24 — A method's kind is named for it, carries its declared authority and determinism, and lists the one reply it may produce; the performer refuses any other (2026-12-07, fuaran-core#774)

**Decided.** `MethodKind.call` and `.query` make the `Fuaran.MVU` effect kinds a contract registers:
`fuaran.rpc/<Contract>.<method>` for a call and the same followed by `/query` for a query. A kind's classes are the
authority the method declares, so a host's gate decides a remote call by the same names the server admits it by;
its determinism is what the method declares and the network, which every remote call reads; its destination, on
each invocation, is the origin of the client's base. Whose content a reply is (`Answers`) is the host's to say,
and `kinds` takes it as a parameter: the contract does not say whether its server is the application's own.

A kind lists the reply kinds it may produce: one, the name of the method. The generated `replyKind` names the kind
of any reply value, and the performer hands a reply to the application only when its kind is one the method's kind
lists; any other is dropped and reported (`ReplyRefused`). The generated lines cannot mislabel a reply, so the
check guards an interpreter written by hand and a generator defect. The check is the performer's because the
runtime records the list on the kind and does not enforce it; were it to, this check would be redundant and would
stay harmless.

## D25 — The binary profile has one strict reader and one writer of items, and a binary document is judged by the reader that judges the JSON one (2026-12-07, fuaran-core#776)

**Decided.** The runtime gains `CborItem`, the seven kinds of item section 10.2 of the specification admits
(unsigned and negative integers, a float, a text string, a byte string, a bool, an array and a map keyed by text),
with `Cbor.read` and `Cbor.write`. The writer writes the one spelling of an item: the shortest head, a definite
length, the shortest float of 16, 32 or 64 bits that holds the value, one NaN, no negative zero, a map's entries in
the bytewise order of their encoded keys. The reader refuses every other spelling, a tag, a null, an indefinite
length, a key that is not text or is repeated, bytes after the item and nesting past `Cbor.MaxDepth`, with the code
and at the path section 10.2 gives. There is no lenient reader: a second spelling of a value would be a second
content for one meaning.

A binary document is not decoded at the method's types. It is lowered, guided by the declared type, to the wire
value whose canonical text it stands for (`Request.ofBinary`, `Reply.ofBinary`), and that value is judged by
`Request.ofJson` or `Reply.ofJson`, over `Fuaran.Core.Idl`'s strict decoder: the reader that judges the text. The
lowering refuses only what it must know to go on (an item of another kind than the type takes, a member or a union
tag the declaration does not name, an integer the type's text cannot spell), with the code and path section 4 gives
that fault; a missing member, a constraint, a default and every other judgement are the decoder's. Writing is the
reverse: the admitted value's wire form is raised to an item (`Request.toBinary`, `Reply.toBinary`).

**Considered: a typed decoder over items, beside the one over text.** Two judges of one contract must agree on every
value and every fault for as long as both exist, and nothing but a differential would hold them to it. With one
judge the agreement is a property of the construction, and the corpus's pairs test the lowering alone.

**Cost.** A binary document passes through a wire value on its way to the host's types, as a JSON document does.
The profile saves bytes on the wire and the parse of text; it does not remove the wire value.

## D26 — The server core and the client cross to text at the seam they already have; the typed codec does not (2026-12-07, fuaran-core#776)

**Decided.** A dispatch entry reads canonical text (`DispatchEntry.Read`) and a call holds canonical text
(`Call.Body`, `Call.Read`). The server core and the client keep both: a binary request is turned into the canonical
text it is the image of (`Request.textOfBinary`) and handed to the entry, and a result's text is turned into its
binary document (`Reply.binaryOfText`) on the way out; the client does the same in the other direction
(`Request.binaryOfText`, `Reply.textOfBinary`). A generated file written before this change serves and sends the
profile without being regenerated.

`BinaryCodec`, which a generator writes beside each binding, goes between the host's value and the bytes through
the wire value alone: no text is written or read. It is what a host uses when it holds bytes and wants a value, and
what a later seam would be built from.

**Considered: a bytes field on `DispatchEntry` and on `Call`.** A new field of a seam record breaks every
construction of it and every file an earlier generator wrote (STABILITY), and would have made the profile a breaking
change to adopt for a host that does not ask for it. The cost of not doing it is that a binary request is read twice
on a server: once from bytes to text, once from that text. Should that cost matter, the seam gains the field in a
version that says so, with the generator that writes it.

## D27 — A request asks for the profile by its media type; `Server.serveBinary` and `Client.sendBinary` stand beside the functions that do not ask (2026-12-07, fuaran-core#776)

**Decided.** `Negotiation.encoding` is checks 3 and 4 of section 5.6 as section 10.5 extends them, as one function
of whether the server serves the profile and of the request's `Content-Type` and `Accept` fields: the encoding the
request is in, or status 415 or 406. It replaces the server core's private reading of the two fields, so the checks
have one implementation.

`Server.serveBinary` serves the profile and answers a `BinaryServerReply`, whose body is bytes. A request in JSON is
answered exactly as `Server.serve` answers it; a request in the binary encoding is read from its binary document
and, when the method ran and answers a value, answered in one. Every failure is the error envelope in JSON.
`Server.serve` is unchanged in signature and in what it answers: it does not serve the profile, so a binary request
is refused at check 3 with status 415 before anything runs. A host that changes nothing serves what it served.

`Client.sendBinary` sends a call in the binary encoding, negotiating versions and retrying as `Client.send` does.
It takes a `BinaryEgress`, a function from a request with a byte body to a response with one, because the transport
`Fuaran.Transport` 0.1.1 provides carries text bodies in both directions. When the answer is `rejected`, category
`user`, with status 415, the server does not serve the profile and ran nothing (the specification reserves that
status to check 3), so the call is sent once more in JSON by `Client.send`, whatever the method declares about
idempotency. A caller that calls `Client.send` sends what it sent.

**Considered: one `serve` that answers bytes.** `ServerReply.Body` is text, and changing it breaks every host's
adapter; a second function and a second reply record are additions.

**Considered: the client remembering that a server does not serve the profile.** A client keeps nothing between
calls (D17). A caller that learns it from one outcome calls `Client.send` from then on; one that does not pays one
refused request per call.

**Not done.** `Fuaran.RPC.MVU`'s sender still sends through `Client.send`. A sender over `Client.sendBinary` is a
few lines for a host that has a byte egress, and is not provided until the transport carries bytes.

## D28 — The generator writes a binary codec per call by binding the runtime's, and emits no second codec (2026-12-07, fuaran-core#776)

**Decided.** `Contract.fs` gains, per contract, the module `<Contract>.Binary`: for each method of shape `call`, a
`BinaryCodec` at the method's argument and result types, built from the method's binding
(`BinaryCodec.ofBinding Methods.<method>`). The generated line is the typing; the encoding is the runtime's, driven
by the declaration the document holds. No other generated file changes, and the manifest's projections are the same.

**Considered: emitting an encoder and a decoder per type, as `Types.fs` and `Codec.fs` are emitted.** Those two
files are what `Fuaran.Core.Idl.Codegen` emits, and it emits none for this encoding; writing them here would be the
second judge D25 declines, in generated form, and would need its own differential against the first.

**The TypeScript client is unchanged.** It sends and reads JSON. It is not a conformance claim (D12), and a binary
path in it would be a second reader in a second language with no corpus harness behind it.

## D29 — The strict UTF-8 reader moves from the server core to the runtime, and is public (2026-12-07, fuaran-core#776)

**Decided.** `Utf8.decode` was an internal module of `Fuaran.RPC.Server`, where it reads a request's body. The
binary reader needs the same judgement of a text string's bytes on both hosts, and lives in the runtime, which the
server depends on and which cannot depend on the server. The file moved; there is one copy. It is public because the
server and the client, in their own assemblies and compiled from source under Fable, call it.

## D30 — No decode theorem is instantiated for the binary reader; the reader lowers into the decoder that has them (2026-12-07, fuaran-core#776)

**Found.** The plan for this profile was to instantiate, over a binary carrier, the decode theorems `Fuaran.Core`
proves for its decode layer, and to prove nothing by hand. Two facts about what `Fuaran.Core` 0.47.1 publishes
prevent it:

- The decode layer's model exists in `Fuaran.Core`'s repository at that release (`proofs/DecodeLayer.fst`), written
  once over any carrier, which is the shape an instantiation needs. It is not among the models the proof kit
  distributes: the asset `proofs-kit-0.47.1.tar` (SHA-256
  `f0c13381a3934def05613220441262aaa9681fb76f69977a441c81bbe2748584`) holds the models its declaration lists, and
  that one is not listed. A repository adopts the kit as that one pinned asset and not by copying files out of
  `Fuaran.Core`'s tree, so there is no module here to instantiate.
- The carrier-generic form of the decode layer in `Fuaran.Core.Wire` 0.47.1 is internal to that assembly. A decoder
  over another carrier cannot be built from it by a consumer.

**Decided.** Nothing is proved here, and no proof stage is added: a stage with nothing to check would read as
evidence. `global.json` is unchanged; the stricter SDK pin a proof-oracle project needs is not taken, because there
is no such project.

The design follows from the finding (D25). The binary reader does not decode at types: it produces a wire value,
and the decoder those theorems are about judges it. What no theorem covers is `Cbor.read`, `Cbor.write` and the
lowering between an item and a wire value. They are held by the specification's corpus: every vector of the family
`binary`, each round trip a pair that the harness crosses both ways against the canonical text, on .NET and under
Fable; and by the reference reader and writer of the specification repository, which were written independently and
agree with this one on every vector.

**What would change it.** A release of `Fuaran.Core` whose proof kit carries the decode layer's model and whose
decode layer can be instantiated over a carrier a consumer supplies. The theorems would then be instantiated for
the item reader, and this entry amended.

## D31 — The binary encoding is for transport: no identity is computed over its bytes (2026-12-07, fuaran-core#776)

**Decided.** The contract identity is the SHA-256 of the contract document's canonical text, and a call's content
address is over the canonical text of its arguments, as before. The binary profile encodes two documents for the
wire and is never hashed: section 10.1 of the specification says so. A test sends one call in each encoding and
shows that the host's admission is handed the same contract identity, and arguments whose canonical text has the
same SHA-256.

A float is always a float item and an integer type always an integer item (section 10.3): the type decides the
item, so the lowering needs no guess. A deterministic encoding used as the pre-image of an identity would need a
ruling of its own on numbers and on what is hashed; the specification has not made one, and this implementation
does not anticipate it.

## D32 — The corpus harness gains a binary subject per role; the pin moves to the specification 0.2.0 and the version stays 0.1.0 (2026-12-07, fuaran-core#776)

**Decided.** The harness of D18 runs a second record beside `Subject`: `BinarySubject`, the directions a role
performs in the binary encoding (write a request, read one, write a reply, read one, and answer which encoding a
request asks for). The runtime, the client and the server core each supply one. A vector of the family `binary` is
run by the subject of its role: a round trip is crossed both ways against its paired JSON text, whose digest the
manifest records, and a refusal is held to its code and path. The vector `negotiation/encoding` is run through a
served request. A subject that lacks a direction its role needs fails the count, as before.

`<FuaranRpcSpecificationCommit>` moves to the commit that holds the specification 0.2.0, in this change. The
`<Version>` stays 0.1.0: the slot is an untagged draft, and everything this change adds is an addition (STABILITY).

## D33 — The three further profiles sit beside the core one: `serve` and `register` are unchanged (2026-12-07, fuaran-core#775)

**Decided.** The specification 0.3.0 adds batching, streaming and jobs (its sections 11 to 13), each JSON only. The
runtime gains their documents (`Batch`, `Stream`, `Job`), pure and host-neutral. The server core answers them in a
new function, `Server.serveProfiles`, over a table `Server.registerProfiles` builds from call and job entries and
stream entries; its answer is a `ServerAnswer`, a whole reply or a streaming one whose body the host writes as the
frames are handed over. `Server.serve` and `Server.register` answer and refuse what they did before, so a host that
serves the core profile alone is unchanged, and a server without the profiles answers `$batch` with `refused`,
`unknownMethod`, as section 11.1 requires. The pin moves to the commit that holds the specification 0.3.0, and the
`<Version>` stays 0.1.0: the slot is an untagged draft (STABILITY).

## D34 — A server keeps no idempotency keys; the host's admission is handed each call's key (2026-12-07, fuaran-core#775)

**Decided.** Section 11.4 lets a server keep keys and does not require it. The server core keeps none: `Admission`
gains `Key`, the call's key from the batch or from `Fuaran-Rpc-Idempotency-Key`, and a host that keeps keys does so
in its admission, where it already judges the call. Keeping them in the core would be a store with a lifetime and a
size the core has no ground to choose.

## D35 — A job runs under a store the host supplies; its work is a plain dispatch entry (2026-12-07, fuaran-core#775)

**Decided.** `JobStore` holds each job under a handle from a source the host gives it, with its owner, and begins
its work through a scheduler the host gives it; a watch by another principal is answered as one of a handle the
store does not hold. A job's work is an ordinary `DispatchEntry`, so the generator writes it as it writes a call's;
progress is reported through `JobStore.Progress`, and a host that ends a job by other means calls
`JobStore.Complete`. There is no cancel request (section 13.6), so the store has no cancel. `JobStore.Forget` drops a
finished job; when to drop it is the host's.

## D36 — The client reads a stream to the end of its body; a stream is never sent again (2026-12-07, fuaran-core#775)

**Decided.** A terminal frame decides the outcome only once the body has ended with nothing after it: the
vector `stream/reject-after-end` refuses bytes after `end`, so a reader that stopped at the frame would miss the
refusal. The streaming request is negotiated as a call is, so a `versionUnsupported` before the stream began is
sent once more; otherwise a stream is not sent again, since calling it again begins it again. A body that ends with
no terminal frame is `transport` with no status (section 12.5). The bytes arrive through a `StreamEgress` the
caller supplies, beside its transport: `Fuaran.Transport` carries whole bodies, and it is not changed here.

## D37 — `Client.sendBatch` chunks at 32, sends one call alone, and falls back to single sends (2026-12-07, fuaran-core#775)

**Decided.** A run of more than 32 calls goes as several batches, one after another; one call goes alone with its
key in the header field, as section 11.8 suggests. A server that answers the batch `refused`, `unknownMethod` ran
nothing, and each call is then sent alone. A call answered `versionUnsupported` inside a batch is sent once more,
under the version negotiation chooses, in a later batch. A batch answered 200 is not sent again for any one call in
it: each reply is that call's outcome. A batch whose outcome is unknown is sent again only when every call in it is
declared idempotent.

## D38 — The MVU performer sends a drain as one batch by default; streams and jobs are resources (2026-12-07, fuaran-core#775)

**Decided.** `BatchSender.batched` sends a drain's calls as one request, and `Performer.optionsOver` chooses it;
`BatchSender.singly` remains for a server that should not see the keys. A stream is a resource the model lists, and
disposing it stops it, which abandons its request. A job's start is a handled effect sent when the drain ends, with
a key of its own, and its watch is a resource keyed by the job's handle, so the model is where the handle lives: a
session restored from the model watches the job again, and stopping the watch never cancels the job.
`PerformerOptions` gains `Client` and `Egress`, the client the performer's own requests are made with and the egress
streams and watches are read through; `optionsOver` sets the client it is given and no egress. A stream or a watch
hands the application a `StreamEvent`, each item and then the outcome, and nothing after the model stopped listing
it.

## D39 — The generator writes streams and jobs (2026-12-07, fuaran-core#775)

**Decided.** In F#, every method gets a call in `<Contract>.Calls` and a slot in `<Contract>.Server`: a job's slot
is a call's, and a stream's hands each result to a function that answers `false` once the caller has gone.
`entries` stays the core profile's, one per call; a job's entry is in `jobs` and a stream's in `streams`, and a host
registers them with `Server.registerProfiles`. No binary codec is written for a stream or a job. `Effects.fs` gains a
stream type and its event type, and per job a job type, its started type, a watch type keyed by the handle and its
event type, with their kinds and lines; a contract with streams or jobs and no call now gets the file. The six new
type names join the names `NameTaken` refuses a contract to take. The TypeScript client gives a stream or a job its
types and no member: the TypeScript runtime has no streaming reader yet.

## D40 — `BatchItem`'s labels are written qualified (2026-12-07, fuaran-core#775)

**Decided.** `Fuaran.RPC.BatchItem` carries `[<RequireQualifiedAccess>]`, so its labels are written
`BatchItem.Method`, `BatchItem.Body` and `BatchItem.Key`. It shares those three labels with `Fuaran.RPC.MVU`'s
`BatchElement`, and a record expression of them in a file that opened `Fuaran.RPC` last was inferred as a `BatchItem`:
the performer needed an annotation for it, and so would an application. Now such a record is a `BatchElement`
wherever both namespaces are open, and `KeyTests` holds it; no 0.1.0 has been tagged, so the draft carries the change.

## D41 — The TypeScript client reads and writes the binary encoding in its runtime, driven by the contract document it embeds (2026-12-07, fuaran-core#787)

**Decided.** `client.ts` gains `sendBinary`, which sends a call in the binary encoding, and the reader and writer it
sends with ship in the runtime template, once, not per method. The generator embeds the contract document's
canonical text in the client (`contractDocument`), and the runtime reads a binary document to the JSON value whose
canonical text it is the image of (section 10.1), at the types the document declares, which the codec then reads as
it reads a reply in JSON; a call's arguments document, which the call already holds in canonical text, is written
the other way. The byte-level reader is strict as section 10.2 is, and its every fault is `InvalidJson` at the empty
path; the type-directed step refuses with the code and the path section 10.3 gives, `UndeclaredMember` included.

**Considered: generating an encoder and a decoder per method.** That would be a second writer of every type beside
the codec's, whose agreement with the first would itself need proving; D28 declined the same in F#. The cost of the
choice made is the document's text in the client, parsed once, at the first binary call.

**This supersedes the last paragraph of D28.** The TypeScript client now has a binary path, and the corpus harness
behind it is D45: correctness is decided by the corpus's paired JSON and binary files, never by the F# encoder.

## D42 — A TypeScript stream or watch is stopped by aborting its request; a watch's stop never reaches its job (2026-12-07, fuaran-core#787)

**Decided.** Each method of shape `stream` gets a member answering a `StreamCall`, and `stream` sends it through a
`StreamHttp`: a function the caller supplies that takes the request and an abort signal and answers the body as it
arrives. `stream` answers a `Running`: `stop()` aborts the signal, so the function's `fetch` closes the response and
the connection under it (section 12.6), nothing more is delivered, and `outcome` is `cancelled`. The body is read
to its end as D36 reads it; a body with no terminal frame is `transport`, and a refusal of section 12.4 abandons the
request and is `decode`. Each method of shape `job` gets a member answering a `JobCall`; `startJob` sends it and
answers the job document of the 202, and `watch` reads `$watch` for a handle. There is no status request: a job's
status is the state its document states, from the start and from each watch. Stopping a watch aborts the watch and
sends nothing else, so the job runs on, and watching again by the same handle takes it up where it is.

**The readers of each job's result are also listed on their own** (`<Contract>Jobs`), so that a handle kept across
a reload can be watched without the call that started the job. This supersedes the last two sentences of D39.

**A key not of the form of section 11.4 is refused unsent**, `decode` with subject `arguments`, by `startJob` and by
`sendBatch`, where the F# client's `startJob` drops it and sends the call without one. The F# client is not changed
here.

## D43 — The TypeScript client sends batches as the F# client does, and sends nothing else again (2026-12-07, fuaran-core#787)

**Decided.** `sendBatch` takes calls with their keys and answers each call's outcome at its own result type, in
order. It chunks at 32 calls, sends one call alone with its key in `Fuaran-Rpc-Idempotency-Key`, sends each call
alone when the server answers `refused`, reason `unknownMethod`, and sends a call answered `versionUnsupported` once
more, under the version section 7.4 chooses, in a later batch (D37). A repeated key in one batch is refused unsent
as a malformed one is (D42). Unlike the F# client, it never sends a batch again because its outcome is unknown, even
when every call is idempotent: `send` sends nothing again (D12), and the batch follows it.

## D44 — The binary profile is asked for by content negotiation, and a 415 is answered by one resend in JSON (2026-12-07, fuaran-core#787)

**Decided.** `sendBinary` sends `Content-Type: application/cbor` and `Accept: application/cbor` through a
`BinaryHttp`, whose bodies are bytes and whose response carries its header fields, so that a 200 of another media
type can be refused (`decode`, `InvalidJson` at the empty path, section 10.5). A failure is read from its envelope in
JSON. When the server answers 415 with `rejected`, category `user`, the call did not run, and it is sent once more
in JSON through the same function; that answer is the outcome, and the client does not try the binary encoding
again for that call.

## D45 — The corpus's caller vectors of four profiles run against the generated TypeScript at gate time (2026-12-07, fuaran-core#787)

**Decided.** The generator stage of `run.ps1` writes the client of the corpus's fixture contract to
`artifacts/catalogue/` from the specification checkout the corpus stage found, type-checks it with the golden client
under the compiler `package-lock.json` pins, and runs `tests/Fuaran.RPC.Generator.Tests/ts/corpus.ts`: every caller
vector of the binary, batching, streaming and jobs profiles, each through the client's reader or writer and again
through the function that sends it over a fake HTTP function, the expected values converted from the manifest's
notation by the declared types and never by the client under test. The number run per profile is held to the number
the manifest lists for the caller, read when it runs, and a profile with vectors and no run fails the stage. The
fixture client is generated, never committed: it is a function of the pinned corpus.

**This is not a conformance claim** in the sense of D12: the core profile's reading stays lenient, and its caller
vectors are not run against the TypeScript client.

## D46 — The runtime reads `alone` and `author` itself, and the language reads the rest (2026-12-07, fuaran-core#788)

**Decided.** The Fuaran.RPC specification 0.4.0 gives a method two members of its own, `alone` and `author`, which
`Fuaran.Core.Idl` does not declare and whose strict reader refuses. `ContractDocument.read` therefore reads the text
once as JSON, takes the two members out of every method object (refusing a malformed one as `Unreadable`, at its
path, with the codes of section 4), hands the rest to the language, and writes them back into the language's
canonical value of the declaration, where they differ from their defaults, before it writes the canonical text. A
document that declares neither is read exactly as before and keeps its identity, which the corpus's
`contract/catalogue-unstated-written` holds. `ContractDocument` gains `Alone` and `Authors`, keyed by method name, and
`MethodDescriptor` gains `Alone` and `Author`, with the new union `Author` (`Unstated`, `Host`, `Party of name`).

**Why.** The contract is where a fact about a method is declared once (D21 and fuaran-core#774 each said a contract
member would replace a host's parameter). Reading the members beside the language, rather than waiting for the
language to declare them, lets this repository follow the text it certifies against now; when `IdlMethod` gains the
two members, this reading becomes the language's and the descriptor's fields read from it. A record gaining fields
and a closed union gaining a case are breaking under STABILITY, and the version moves.

## D47 — A method declared `alone` is kept out of batches by every sender, and `Unbatched` stays the host's option (2026-12-07, fuaran-core#788)

**Decided.** The performer sends each call of a method whose descriptor says `Alone` alone, as it does a method named
in `PerformerOptions.Unbatched`; `Client.sendBatch` sends such a call alone after the batch of the others, with its
outcome in its place; and the generated TypeScript `sendBatch` reads `alone` from the contract document it embeds and
does the same. `Unbatched` remains, as a host's option for methods its contract does not declare alone.

**Why.** Section 11.8 of 0.4.0 says a caller does not put such a call in a batch, whichever sender it uses, so the
rule sits in each sender rather than only in the performer. The host's option keeps its use (D21): a host may have
reasons of its own to keep a method out of batches that its contract does not state, and removing the option would
break every host that sets it for no gain. The server is unchanged: it answers such a call in a batch as any other
(section 11.8), since a caller of 0.3.0 may still send one.

## D48 — A method's `author` decides whose content its kind answers, and the host's word fills an unstated one (2026-12-07, fuaran-core#788)

**Decided.** `MethodKind.answersOf` maps a descriptor's `Author` to `Fuaran.MVU.Trust`: `Host` is `FirstParty`, `Party
name` is `Untrusted name`, and `Unstated` is the `answers` the host passes, as before. Every `MethodKind` function
applies it, so the generated `kinds (answers: Trust)` keeps its signature and a contract that states no author gives
the kinds it gave.

**Why.** fuaran-core#774 made `answers` a parameter "because the contract does not say"; 0.4.0 lets the contract say,
and what it says outranks the host's default. `FromModel` is not reachable from a contract: which model answered is a
fact of the call, not of the method (the specification's D33), so a host that wants it keeps passing it for an
unstated author.

## D49 — A type with no wire form in the specification is refused with the document, as `NoWireForm` (2026-12-07, fuaran-core#788)

**Decided.** `ContractDocument.read` walks the types each method reaches (arguments, result, fields, cases, items,
keys and type arguments) and refuses the document, with the new `DocumentFault.NoWireForm`, when one is a record
declared inline, a union told apart by presence, one with a tag rule or a transparent case, a hosted case, a field or
an enumeration with aliases, or a field with a presence rule, or when the document declares a wire shape. The same
case carries 0.4.0's two other rules of its own: `alone` on a method that is not of shape `call`, and a party author
with an empty name. Each fault is at its method's path, with a sentence.

**Why.** Section 3.5 of 0.4.0 gives none of these a wire form, so a host that registered such a method would write
values no other host reads (the inline-record encode refusal in `Documents.fs` was the symptom). The language reads
these documents as well-formed (`contract/reject-inline-record` and `contract/reject-presence-keyed-union` are such
documents), so the rule is this repository's to check. One case for the three rules keeps the union to one addition.

## D50 — The specification pin moves to 0.4.0, and the version to 0.2.0 (2026-12-07, fuaran-core#788)

**Decided.** `<FuaranRpcSpecificationCommit>` names the specification commit that is 0.4.0, and the harness runs its
new vectors: a refused contract document passes when `ContractDocument.read` refuses it; the reply of a method that
declares nothing is written as no body and read as a 204 and as a 200; an empty reply where a type is declared is
refused as a 200 body and as a 204; and the field lines of `negotiation/field-lines` are read once the harness has
removed the spaces and tabs HTTP's layer removes. The draft slot 0.1.1, which held an additive change, advances to
0.2.0.

**Why.** A move of the pin is of the class of the change it adopts (STABILITY), and this one comes with new record
fields (`ContractDocument.Alone` and `Authors`, `MethodDescriptor.Alone` and `Author`), a new case of a closed union
(`DocumentFault.NoWireForm`) and a reader that refuses documents it read before: each breaking, which moves the minor
version on 0.x. The negative path index of
section 6.9 needed no change here: `Envelope.read` already refused it at the item, as the specification now says
(D2), and `negotiation/field-lines` needed none either: `Negotiation.version` already strips nothing (D15).

## D51 — The client sends every profile through `IHttpTransport`, and the two egress seams retire; D27, D36 and D38 amended (2026-12-08, fuaran-core#786)

**Decided.** `Fuaran.Transport` 0.2.0 gives `IHttpTransport` two byte members: `SendBytes`, a request and a response
whose bodies are bytes, and `StreamBytes`, a response answered once its status and header fields have arrived, whose
body is pulled piece by piece and which can be abandoned. The pin moves to it, and the client sends every profile
through the one transport a caller gives it:

- `Client.sendBinary` takes no egress. It sends through `SendBytes`, and is otherwise as D27 says: versions negotiated,
  an idempotent method retried, and one resend in JSON after a 415. It stays a function of its own rather than folding
  into `Client.send`: which encoding a call is sent in is the caller's choice, and `send` keeps the signature and the
  wire it has.
- `Client.stream` and `Client.watch` take no egress. Each opens its response through `StreamBytes`, under
  `HttpByteStream.guard`, so that nothing is handed over after the response is abandoned whatever the host does, and
  `Client.readStream` reads an `HttpByteStream`. A `StreamStop` abandons the transport's stream. The reading rules of
  D36 are unchanged: the body is read to its end, and a stream is never sent again.
- `PerformerOptions.Egress` is removed, and the performer reads a stream and a watch through `PerformerOptions.Client`.
  Its branch for a host with no egress, which ended a stream at once in a transport error, has nothing left to stand
  for: a client always has a transport.
- Removed with the seams: `BinaryHttpRequest`, `BinaryHttpResponse`, `BinaryEgress`, `StreamResponse` and
  `StreamEgress`. The transport's `HttpByteRequest`, `HttpByteResponse` and `HttpByteStream` are field for field what
  they were.

An error reply of the binary profile is still read strictly: bytes that are not UTF-8 are no envelope (section 2.1),
where the transport's `HttpByteResponse.toText` reads them as U+FFFD. The client names its reader in full
(`Fuaran.RPC.Utf8.decode`), because the transport's own `Utf8` module is internal on .NET but in scope under Fable,
which compiles the package from source.

A host builds a transport that carries bytes with `HttpTransport.ofSendBytes`, or implements the four members over its
HTTP client. One built with `HttpTransport.ofSend` carries text alone and raises `NotSupportedException` from its byte
members: with it the core profile and batches work, and the binary profile, a stream and a watch end in `transport`.

**D36 corrected.** D36 says that "`Fuaran.Transport` carries whole bodies". That was not so when it was written: the
transport's `Stream` member already delivered a success body to a callback in text chunks as it arrived. What the
transport lacked, and what a stream of this binding needs, was a body of bytes, a reader that answers the status and
the header fields before the body, so that `Content-Type` is checked first (section 12.5), and a way to abandon the
response (section 12.6). The rest of D36 stands.

**D27 and D38 amended.** D27's `BinaryEgress`, and its reason, a transport that carried text bodies alone, are gone.
D27's note that the performer's sender sends through `Client.send` still holds: a sender over `Client.sendBinary` is
no longer blocked by the transport, and is not added here, because nothing asks for it. D38's sentence that
`PerformerOptions` gains `Egress`, and that `optionsOver` sets no egress, is replaced by the above. D25, D26 and D28
to D32 were read for the seams: none describes one (D26's "a later seam" is a codec over bytes, not an egress), so
none is amended.

**Version.** Removing a public type, a parameter and a record field is breaking. It rides the draft slot 0.2.0, which
fuaran-core#788 opened with a breaking change, and the number does not move (STABILITY).

## D52 — The client tells the transport which replies are worth another attempt, by their envelope (2026-12-08, fuaran-core#786)

**Decided.** `Client.classify` reads a reply that is not a success into the `TransportError` the transport's retry loop
decides on, and the client hands it to the transport: `HttpCall.sendWith Client.classify` for every call sent as text
(a call, a call sent alone, a batch and a job's start). It follows the specification's error envelope:

> The envelope says what happened. The status is a courtesy to HTTP machinery between the two sides, and a caller
> MUST NOT decide anything on it that the envelope decides. (section 5.5)

> A caller MAY send a call again when it does not know whether the first ran (`transport`, or `cancelled` by the
> server) only if the method declares `idempotent`. (section 5.7)

and section 6.8, which lets a host send an envelope with another status than its default. So an envelope that leaves
the outcome unknown, `transport` or `cancelled`, is `Transient`, with the server's `Retry-After`, whatever its status;
any other envelope is `Permanent`, whatever its status, and is the outcome. A reply that is not an envelope is the
outcome `transport` with its status (section 5.7, step 4), and with no envelope to decide, the status decides as the
transport's own rule says: a 429 or a 5xx `Transient`, any other status `Permanent`. A call refused by an outbound
budget before it was sent stays `Refused`. A method not declared idempotent is sent once, as before.

What moved: an envelope `cancelled` or `transport` that arrives with a status other than 429 or a 5xx is now sent again
for an idempotent method, where the transport's rule, read on the status, sent it once. A known outcome on a 5xx, such
as `rejected` with category `system`, was already the outcome, and is still. `rejected` with category `rateLimit` is
handed to the caller with its `retryAfterSeconds`, as before; the client does not wait it out on its own.

**The binary profile drives the same loop itself.** `HttpCall.sendBytes` hands its classifier the response as the
transport decodes it, leniently, and keeps that text in the error the outcome would be read from. `Client.sendBinary`
therefore runs the transport's `RetryLoop.run` with the same classification over the body as the client reads it,
strictly (D51), so the decision and the outcome see the same text.

**A stream is never sent again (D36).** A stream and a watch are opened once, not under the retry loop, and the
classification is never asked about them.

## D53 — The runtime enforces a kind's replies and places every effect, and the performer's stand-ins for both retire; D20, D22, D24 and D38 amended (2026-12-08, fuaran-core#790)

**Decided.** The `Fuaran.MVU` pin moves to 0.3.0. That version refuses a message whose kind the `Replies` of its
effect kind does not declare (`NotAccepted.ReplyUndeclared`, reported to the host as `EnvelopeNotAccepted`), hands
every performer the placement of its effect (`Handled.Perform : Placement -> Performance`, `Placement = { Sequence;
Position }`), and is built on the `Fuaran.Core` version this repository pins. Each was something this package stood
in for, and each stand-in goes:

- **The replies check (D24, amended).** `Delivery.reader` no longer compares a reply's kind with the method's kind,
  and `PerformerReport.ReplyRefused` is removed. Every message the performer hands over is labelled with its kind,
  as `Deliver<'msg> = string -> 'msg -> unit` requires: an answer and a query's reply with the kind `kindOf` names,
  a stream's item, a job's start and a job's watch event with `MethodKind.reply`, the method's name, which
  `MethodKind.replies` declares. A mislabelled reply is refused by the runtime and reported to the host; the
  application receives nothing for the call, as it received nothing when the performer refused it. What changes is
  where the report goes: to the host's runtime report, no longer to `PerformerOptions.Report`. The runtime also
  checks what the performer never did, every stream item and job event, so those are labelled too, and a test runs
  each emitter through the runtime and finds nothing refused.
- **The drain counter (D22, amended).** The performer's step count is deleted. A call's key is
  `IdempotencyKey.make session placement.Sequence placement.Position`: the sequence of the step that emitted its
  effect, the runtime's own, and the effect's position among that step's effects. A job's start is keyed the same
  way (D38, amended: its key is no longer "of its own" count but its placement's). The runtime's restore sends an
  outstanding effect again under the placement it was first emitted under, so the call carries the key its first
  attempt carried, and a resumed runtime numbers its steps past the last the log recorded, so its own calls make no
  earlier key. A test restores a session with an outstanding read and shows both. No test held this before: the
  ordering suite asserts nothing about a restore.
- **The direct `Fuaran.Core.AiSurface` pin (D20, amended).** The pin in `Directory.Packages.props` and the reference
  in the project are deleted, and the package depends on FSharp.Core, `Fuaran.RPC`, `Fuaran.RPC.Client` and
  `Fuaran.MVU` only. A package test now reads the restore graph NuGet wrote for the project and holds every
  `Fuaran.Core` package in it to the one pinned version; on `Fuaran.MVU` 0.2.0 without the pin the same test reads
  two.

**The incarnation stays in the key.** The placement is unique within one runtime's numbering: a restore of the log
continues it, and a runtime booted afresh starts it again at zero. A host that keeps the nonce across a fresh boot,
which it must for a server to recognise a retried call, would make the earlier load's keys again for other calls
without the incarnation, and the reload test shows it does not. So the incarnation now counts the times the
runtime's numbering started afresh in the session: a host that restores the runtime from its log restores the
session at the same incarnation, and one that boots afresh calls `Session.reload`. Dropping the incarnation was
considered and not taken for that reason; keeping it costs a restore nothing, since a restore keeps the incarnation.

**A query's fetch carries no key.** The runtime hands a resource no placement, so a query's fetch, at its start and
again after a write, has nothing to key it by. `BatchElement.Key` becomes `string option`, `None` for such a fetch:
a read, which specification section 11.4 lets a caller send with no key and section 5.7 lets it send again. A
counter kept only for fetches was considered and not taken: it would be the drain counter again, and a key a
key-keeping server holds would answer a fetch after a write with the answer before it. Equal reads share the
element, and so the key, of the first.

**What did not change.** Which calls share an element, what is sent together, the order replies are delivered in,
the cache and its staleness, and the `alone` partition (D47) are as they were. The keys, ordering and profile
suites assert what they asserted, except that an expected key now reads the sequence of the step that emitted the
call where it read the drain's ordinal: the boot's calls are keyed under step zero.

## D54 — The F# client's `startJob` refuses a malformed idempotency key unsent; D42 amended (2026-12-08)

**Decided.** `Client.startJob` given a key not of the form of specification section 11.4 answers
`CallError.Decode(DecodeSubject.Arguments, _)`, code `OutOfRange`, and sends nothing, as `Client.watch` refuses a
malformed handle and the generated TypeScript `startJob` refuses such a key (D42). Before, it filtered the key out and
started the job with none.

Section 11.4 decides it. A caller that gives a call a key MUST send that key on every attempt, and a field value not
of the key's form is no key; section 13.1 says a key names a job's start across attempts. A caller that gave a
malformed key therefore has no way to send the call as that section requires: dropping the key starts a job no key
names, which a retry would start a second time, and sending it sends no key. Refusing it unsent is the one outcome
that does not leave the caller believing its start is keyed. No new error case is added: the refusal is the one the
client already answers for arguments it cannot send.

D42's last sentence, that the F# client is not changed, is superseded by this entry. `Fuaran.RPC.MVU` makes every key
it sends with `IdempotencyKey.make` and takes none from a caller, so it has no such filter.

## D55 — The F# client's `sendBatch` refuses each call with a malformed or repeated key, and only that call (2026-12-08)

**Decided.** Before `Client.sendBatch` sends anything, it refuses each call whose key is not of the form of
specification section 11.4, and each call whose key an earlier call of the same `sendBatch` carries, with
`CallError.Decode(DecodeSubject.Arguments, _)`, code `OutOfRange`, the refusal of D54. The other calls are sent as
before, and every outcome keeps its index. This covers a lone call and a call of a method declared `alone`, which were
sent with the malformed key in `Fuaran-Rpc-Idempotency-Key`, and a batch, which failed whole with `Transport` when one
call's key was malformed (the batch writer's refusal) and sent nothing.

Section 11.4 decides both. A value not of the key's form is no key, and a caller MUST send the key it gave on every
attempt (D54's reading). A caller MUST give a call a key no other call of its has been given, and a key shared by two
calls of one batch "would make one of them the other"; section 11.2 has a server refuse a malformed key as a fault of
the whole batch, so sending one would cost the well-formed calls too. The first call that carries a key is sent; a
later call that repeats it is refused, as the generated TypeScript client does (D42, D43).

**One difference from the TypeScript client remains, on the specification's side.** The TypeScript `sendBatch`
splits a run of more than 32 calls before it looks for repeated keys, so a key repeated across two of those batches
is sent twice. This client looks across the whole `sendBatch`, as section 11.4's "no other call of its" asks. The
generated client is not changed here. `Fuaran.RPC.MVU` makes every key unique (`IdempotencyKey.make`) and a query's
fetch carries none, so no drain meets either refusal, and its suites are unchanged.

## D56 — The generated TypeScript `sendBatch` checks keys over the whole list before it splits; D55 amended (2026-12-08)

**Decided.** The generated client's `sendBatch` refuses a malformed key, or one an earlier call of the same list
carries, before it splits a run of more than 32 calls, so a key repeated across two of those batches is refused,
`decode` with subject `arguments`, at its index, and the first call that carries it is sent (section 11.4). Within one
batch nothing changes. The split is then made over the calls that are sent, as the F# client makes it. The difference
D55 recorded is gone: the two clients now agree. The goldens' `client.ts` moves with the runtime it embeds.


## D57 — `Fuaran.RPC.MVU` depends on `Fuaran.MVU` 0.4.0, and the raise opens 0.3.0 (2026-12-13, fuaran-core#887)

**Decided.** `FuaranMvuVersion` is 0.4.0, the runtime's newest tag, and `<Version>` advances to 0.3.0 as a draft slot.
`Fuaran.MVU` 0.4.0 is built on `Fuaran.Core` 0.47.1, the version this repository pins, so a restore from nuget.org
still resolves one Core version. Its breaks (`Queue.push` forwards a growing queue's refusal, the kernel's
`DrainBuffer.Push` returns whether it took the item, and `Fuaran.MVU.Browser` gains the browser's address as a
resource) are in parts `Fuaran.RPC.MVU` does not call, so no source of this repository changes.

**Why the version moves although no name of this repository does.** The surface of `Fuaran.RPC.MVU` rendered from
the package packed after the raise is the surface of the published 0.2.1, line for line. But that surface names
`Fuaran.MVU` types (`MethodKind.call` takes a `Trust` and returns an `EffectKind`, among others), and the package's
floor on `Fuaran.MVU` moves across a breaking minor of that runtime. A consumer that takes the new `Fuaran.RPC.MVU`
takes the new runtime with it, and code of its own that uses one of the runtime's breaking parts may need to change. That is a
change to the published contract by the dependency's floor alone, and a released version names one contract, so it
cannot ride 0.2.1 as a patch; through 0.x a breaking class advances the minor. The migration is one line: a consumer
raises its own `Fuaran.MVU` pin to 0.4.0 or later. 0.3.0 is not released by this change.

## D58 — A contract's `author` lowers the trust of an answer and never raises it; D48 superseded (2026-12-20)

**Decided.** `MethodKind.answersOf` treats the `answers: Fuaran.MVU.Trust` the calling application passes as a ceiling:
`Author.Host` and `Author.Unstated` both answer `answers`, and `Author.Party name` answers `Trust.Untrusted name`
whatever `answers` is (`FirstParty`, `Untrusted`, or `FromModel`). The match is exhaustive over both `Author` and
`Fuaran.MVU.Trust` (with `FS0025` as an error), so a case added to either union breaks compilation here until its place
in the rule is decided. Every `MethodKind` builder (`call`, `query`, `stream`, `job`, `watch`) reads `answersOf`, and
the generated `<Contract>Effects.kinds (answers: Fuaran.MVU.Trust)` keeps its name and signature while its comment
states what `answers` means. This supersedes D48.

**Why D48 is superseded.** D48 mapped `Author.Host` unconditionally to `Trust.FirstParty`. A contract document belongs
to the service, not to its caller: an application that calls an outside service generates its effects from that
service's contract and passes `Untrusted` (or `FromModel`) to `kinds`, yet under D48 any method whose contract declared
`host` stamped its own replies `FirstParty` (`Principal.Host`) in the caller's runtime. In the specification (section
3.3, specification D33), `host` says only that the answer's content is the serving host's own rather than a third
party's; whether that serving host is the caller's first party is the caller's to say. An application calling its own
service passes `FirstParty` and receives the exact kinds D48 gave.

**Why `Author.Party name` gives `Untrusted name` even when `answers` is `FromModel`.** `Fuaran.MVU.Trust` is a closed
three-case union (`FirstParty`, `FromModel`, `Untrusted`) carrying one principal per kind, not a pair of principals.
When the application passed `FromModel(model, version, id)` and a method declares `Author.Party name`, keeping
`FromModel` would author the reply as `Principal.Agent(model, version, id)` — an agent acting inside the application's
boundary — for content the contract itself declares came from an outside party passed through the service, which could
admit capabilities the host grants its agent and denies to `Foreign` principals. Inventing a composite string inside
`Untrusted` was also rejected: `Untrusted` names the declared foreign party (`Foreign name`), and a synthetic source
name would miss restrictions written against that party's name. In `Fuaran.MVU`'s trust order (`FirstParty` above
`FromModel` above `Untrusted`), `Untrusted` (`Foreign`) is foreign content outside the trust boundary, at the bottom of
the order; a host whose `Gate` restrictions follow that order (keeping `Foreign` principals at least as restricted as
any `Agent` or other `Foreign` source) never reads `Untrusted name` as more trusted than either word alone.

## D59 — `Fuaran.RPC.Program` projects a contract set onto `Fuaran.Program` and `Fuaran.Policy`, and raises the Core and MVU floors (2026-12-20, fuaran-core#911)

**Decided.** A sixth Fable-clean package, `Fuaran.RPC.Program`, joins the solution on the open `0.3.0` draft slot,
depending on `FSharp.Core`, `Fuaran.RPC`, `Fuaran.Program.Bounded` `0.21.0`, `Fuaran.Program.Runtime` `0.21.0`, and
`Fuaran.Policy` `0.1.0`. `FuaranCoreVersion` advances from `0.47.1` to `0.48.0` and `FuaranMvuVersion` from `0.4.0` to
`0.5.0` so every package in the restore graph shares one `Fuaran.Core` version (`0.48.0`), while `Fuaran.RPC`'s own
dependency ceiling (`FSharp.Core` and `Fuaran.Core.*` only, D1) stays unchanged.

**Contract-to-effect-witness and `Idl` mapping.** `ProgramProjector.projectWith` reads a list of `ContractDocument`s in
canonical ordinal order (`<Contract>.<method>`), partitioning synchronous `MethodShape.Call` methods into the closed
callable vocabulary and recording `Stream` and `Job` methods in `ExcludedNonCallMethods`:

- Each callable method maps to an effect kind `fuaran.rpc/<Contract>.<method>`, a `Fuaran.Core.Function` `Capability`
  at `Placement.Server`, and a `Fuaran.Program.Bounded` `LeafDeclaration` under `RefusalReading.Halts`.
- `Method.Effect.Host` (`Pure`, `ReadsHost`, `WritesHost`) projects to structural policy classes `rpc:pure`,
  `rpc:reads-host`, and `rpc:mutates-host`; `Method.Destination` (or a remote `RequestDestination`) adds
  `rpc:external-egress`; `Author.Party` adds `rpc:party-author`; all are unioned with the method's declared
  `Authority`.
- Answer provenance follows D58 (`AnswerTrust.lower`): `Author.Host` and `Author.Unstated` preserve the host's service
  ceiling (`FirstParty`, `Agent`, or `Untrusted`), while `Author.Party name` lowers any ceiling to
  `AnswerTrust.Untrusted name` and projects to `RequestContext.ProgramAuthor` (`ForeignParty`), so `Fuaran.Policy`
  `PrincipalCeilings` bind foreign-party answers automatically.
- Structural worst-case leaf quantities (`rpc.calls`, `rpc.mutations`, `rpc.egress` in `Unit.dimensionless`) plus any
  host-declared `QuantityDeclaration` weights are priced before execution through `Fuaran.Program.Bounded.Budget` and
  `Demanded.checkProjection`.
- The companion `Fuaran.Core.Idl` vocabulary (`PlanIdl` and `CheckedPlanIdl`, verified by `Declare.check`) merges the
  contracts' types with `RpcHoleOrLiteral<'T>`, a closed `RpcCall` union with one identifier-safe case per callable
  method, `RpcInvocationNode`, `RpcPlanStep` (`Call`, `ParallelReads`, `Choose`), `RpcOutputBinding`, and `RpcPlan`.
  Typed dataflow holes (`ValueExpr.Hole(stepId, path)`) bind only to strictly preceding in-scope steps whose declared
  result `IdlType` along `path` matches the consumer argument's declared `IdlType`.

**Pre-execution whole-plan gate and atomic `ApprovalGrant` co-signing.** Before step 1 runs, `PlanGate.evaluatePolicy`
validates the plan, enforces `PlanBudget` ceilings over all branches, computes a domain-separated canonical plan digest
(`fuaran-core-v1\0` over sorted contract identities, canonical plan JSON, `PolicyHash`, `Principal`, and `Resource`),
and evaluates `Fuaran.Policy` over every reachable step. Any `Deny` leaf refuses the whole plan before step 1 runs. One
or more `NeedsApproval` leaves pause once with `PlanOutcome.NeedsApproval(planDigest, policyHash, gatedSteps, _)` when
no grant is supplied, and admit the whole multi-step plan in one turn when presented with a single
`Fuaran.Policy.ApprovalGrant` verified by `CapabilityEnvelopes.verifyGrant` (`fuaran-grant-v1\0`), refusing
`KeyRole.Worker` and `KeyRole.Issuer` keys (`ForbiddenKeyRole`), tampered plans (`RequestDigestMismatch`), replayed
nonces, and self-approvals. At dispatch time each step's concrete hole-resolved arguments are re-checked against
`Fuaran.Policy` before the request is sent.

**Bounded parallel read fan-out, sealed intermediates, and prefix-only reverse-order compensation.** Independent
`Pure` and `ReadsHost` steps (`PlanStep.ParallelReads` and adjacent dataflow-independent read waves) execute
concurrently up to `MaxReadConcurrency` and merge deterministically in declaration order; `WritesHost` inside
`ParallelReads` is statically refused. Intermediate step payloads remain sealed inside `PlanStore`, exposing only the
plan's declared `Outputs` on `SettledPlan.Output`. On `StateWitness.Undo`, `Pure` and `ReadsHost` ops classify as
`UndoClass.Inverse`, `WritesHost` methods with a validated declarative `CompensationSpec` classify as
`UndoClass.Compensate`, and uncompensated `WritesHost` methods classify as `UndoClass.OneWay`. Because
`Fuaran.Program.Server` is .NET-only without `fable/` sources, `ProgramExecutor` runs the prefix-only compensation
journal directly over `Fuaran.Program.Bounded`, invoking compensating RPC calls in strict reverse completion order over
the committed `WritesHost` prefix whenever a later step faults.

## D60 — A job's work receives a store-built progress reporter through `JobEntry`, and `JobStore` is synchronised across threads; D35 and D39 amended (2027-01-01, fuaran-core#818)

**Decided.** `JobStore.Start` now takes `work: (float -> unit) -> Async<Result<string option, CallError>>` and hands
each job's work a progress reporter `(float -> unit)` bound to that job's `HeldJob` alone. Calling the reporter while
the job is running with a float in `[0.0, 1.0]` advances its progress; out-of-range values and calls before the job is
running or after it has ended or been forgotten are ignored. `JobStore.Progress` and `JobStore.Complete` remain for a
host whose work runs out of process and reports back by handle.

**Considered: passing the minted handle string to the work.** Passing the bare handle would still leave the work unable
to report without also holding a reference to `JobStore<'Principal>`, coupling a contract's implementation to
`'Principal` and `Fuaran.RPC.Server` and giving one job's work the means to report progress on, complete, or forget
another job. A closure `(float -> unit)` built by the store for that one job gives the work what it needs to report its
own progress and nothing that reaches any other job, matching the `('Result -> Async<bool>)` emitter a stream's
implementation receives.

**`JobEntry` in `Fuaran.RPC`, generated `Server<'Context>`, and `Server.registerProfiles` (amending D35 and D39).**
Because generated `Contract.fs` compiles against `Fuaran.RPC` alone without referencing `Fuaran.RPC.Server`,
`Fuaran.RPC` (`Profiles.fs`) gains `ReadJob<'Context>`, `JobEntry<'Context>`, and `JobEntry.ofBinding` beside
`ReadStream<'Context>`, `StreamEntry<'Context>`, and `StreamEntry.ofBinding`. In `Contract.fs`, a method of shape `job`
now has the slot `'Context -> 'Arguments -> (float -> unit) -> Async<Result<'Result, CallError>>` on
`<Contract>.Server<'Context>`, and `<Contract>.jobs` builds a `JobEntry<'Context> list` through `JobEntry.ofBinding`.
In `Fuaran.RPC.Server`, `Server.registerProfiles` takes `(entries: DispatchEntry<'Context> list) (jobs: JobEntry<'Context> list) (streams: StreamEntry<'Context> list)`,
`Server.tryJob` looks up a registered job route, and `RegistrationFault` gains `NotAJob`. Because `ServerTable`'s
dispatch map now holds `call` methods alone, `Server.serve`, `Server.serveBinary`, and batch execution need no
per-request shape guard on `tryEntry`.

**Thread safety, waiter cancellation cleanup, `Forget` wakeup, and outside-lock resume.** `JobStore` guards its handle
dictionary with an internal lock (`Operators.lock`, which compiles to `Monitor` on .NET and to a zero-cost direct call
under single-threaded Fable): `mint` and handle insertion, lookup, and removal run under the store's lock, while
`schedule` and every call into a `HeldJob` run after the store's lock is released, so the two locks never nest. Each
`HeldJob` guards its state, a monotonic state version counter, its forgotten flag, and its parked waiters under its own
lock. Every non-terminal state change increments the version, snapshots and clears the waiter list under the lock, and
invokes the woken `resume` continuations strictly outside the lock so watcher continuations and re-entrant `JobStore`
calls from any thread cannot deadlock. `HeldJob.After` reads the active workflow's `Async.CancellationToken`, registers
a cancellation callback that removes the waiter from the parked list under the lock and invokes the cancellation
continuation outside the lock, and disposes the `CancellationTokenRegistration` on wakeup (including when a state move
races between waiter insertion and registration attachment), so a disconnected `$watch` client pins nothing while a job
stays parked. `JobStore.Forget` removes the handle under the store's lock and marks the `HeldJob` forgotten, draining
and waking any active waiters outside the lock; when a watched non-terminal job is forgotten with no newer state,
`$watch` ends with an `error` frame (`CallError.Rejected(Category.NotFound, "no job is held under this handle")`,
specification sections 13.5 and 13.6) rather than hanging.

## D61 — `Stream.feed` is linear and bounded by `MaxFrameBytes`, and the TypeScript client runtime uses `ByteWriter`, canonical `encJson`, `Object.defineProperty`, and an empty-`serves` guard; D36, D41 and D43 amended (2027-01-01, fuaran-core#860)

**Decided.** In `Fuaran.RPC`, `FrameReader` accumulates open RFC 7464 (`application/json-seq`) frames across chunks as
persistent owned byte slices with incremental UTF-8 JSON container and string depth tracking rather than copying a single
`byte[]` byte by byte (`Array.append`), and `Stream` enforces a per-frame byte ceiling on the buffered JSON text between
`1E` and `0A` (`Stream.DefaultMaxFrameBytes = 4_194_304`, 4 MB). `Stream.feedWithMaxBytes` and `Stream.readWithMaxBytes`
take an explicit ceiling beside `Stream.feed` and `Stream.read` (which use `DefaultMaxFrameBytes`), refusing immediately
with `DecodeCode.LimitExceeded` at `[PathSegment.Index position]` as soon as a frame's buffered bytes exceed
`maxFrameBytes` without buffering more. In `Fuaran.RPC.Client`, `Client` gains `MaxFrameBytes: int` (initialised to
`Stream.DefaultMaxFrameBytes` in `Client.create`), `Client.withMaxFrameBytes`, and `Client.readStreamWithMaxBytes`
(called by `Client.stream` and `Client.watch`), abandoning the response stream immediately when a frame crosses the
client's ceiling without draining remaining chunks.

**Worst-case linear framing across embedded newlines.** Because RFC 7464 permits white space including `0A` inside a
frame's JSON text while canonical `Fuaran.RPC` frames write none, `Stream.feedWithMaxBytes` tracks whether the open
frame has seen a non-whitespace token, whether it is inside a string or escape, and its brace/bracket nesting depth. An
embedded `0A` inside leading white space, a string, or an unclosed object or array is buffered in $O(1)$ without
materialising or parsing the prefix; once a root value at depth `0` fails to parse at `0A`, the frame is marked dead so
later `0A` bytes cannot trigger repeated $O(N)$ parses before `1E` or `Stream.finish` reports the section 12.4
`InvalidJson` refusal.

**TypeScript client runtime (`Templates/client-runtime.ts`, amending D41 and D43).** Four defects in the embedded
TypeScript runtime are corrected and `tests/goldens/inventory/client.ts` is regenerated:

1. **Resizable `Uint8Array` `ByteWriter`.** Binary CBOR encoding (`textItem`, `mapItem`, `writeValue` for `bytes`) and
   non-200 error stream draining in `readStream` write through `ByteWriter` (`TypedArray.prototype.set`) instead of
   `out.push(...bytes)` / `pieces.push(...next.value)`, which overflowed the JavaScript call stack (`RangeError`) on
   single strings, byte payloads, map keys, or stream chunks above ~65–125 KB.
2. **Canonical `encJson` before `codec.js` decoding.** `binaryResult`, `readBatchReply`, `itemReader`, and `jobAt` now
   re-serialise decoded values with `encJson` (matching specification section 2's `.NET ToString("R")` float layout and
   Ordinal member sorting, and replacing the duplicate `orderText` helper) rather than `JSON.stringify`, which wrote
   18-to-21-digit whole floats in `[10^17, 10^21)` as bare integer tokens that `codec.js` refused as out-of-range
   integers.
3. **`Object.defineProperty` in `fieldsOf`.** Record and union-case decoding in `fieldsOf` (and `union` tag attachment)
   defines own enumerable data properties via `Object.defineProperty` rather than property assignment `out[key] = …`,
   matching `map` decoding so a declared field named `"__proto__"` is stored as an own property without invoking
   `Object.prototype.__proto__`.
4. **Empty `serves` guard.** `negotiated` and `sendBatchOf` select versions via `firstVersion(serves)` rather than
   `Math.max(...serves)` (which produced `-Infinity` on `[]`), ending a call with an empty `serves` list unsent in
   `{ ok: false, error: { $type: "versionUnsupported", served: [] } }` to match F# `Client` (`Negotiation.first`).

## D62 — A generated query sends no request while its held answer is fresh, stays as it is when the lifetime passes, and opts in to asking again with `Refresh`; D23 amended (2027-01-01, fuaran-core#823)

**Decided.** A method whose read policy is `cached` now honours its declared cache lifetime for a query
(`<Contract>Query`, `Performer.Query`, `Performer.query`) in the same way as for a call: starting a query while an
answer held under the caller's identity is still within its declared lifetime (`now < until`) delivers that held
answer and sends no request. With no held answer, or one past its lifetime (or held only under another identity), it
fetches fresh, as before. While the query remains listed, a call whose contract declares `invalidates` on that method
still drops the held answers under every identity and fetches fresh for every listed query, as before. D23's earlier
default — "delivers the held answer at once when there is one, then the fresh answer" — is now the opt-in (`Refresh`).

**When the lifetime ends under a listed query.** While a query remains listed, the passing of its held answer's
lifetime does not fetch on its own: the query stays as it is until it is next started (for example on remount or
argument change), opted into `Refresh`, or made stale by an invalidating write. `Fuaran.RPC.MVU` takes no ambient
timer. Two choices were weighed for a page that stays open:

- **Stay as it is (chosen).** Zero background network traffic for an open or idle background tab, no sleep seam added
  to `PerformerOptions`, and no timer/invalidation cancellation races. The cost to an open page is that it can keep
  displaying an answer older than `n` seconds if another client changes the server state while this page neither
  restarts the query nor writes. A contract that wants live server-pushed updates uses a `stream` method
  (specification section 12), and an application that wants scheduled polling owns its own timer resource in
  `Fuaran.MVU`.
- **Fetch at expiry through a host-passed sleep (rejected).** Bounds staleness on an open page to `n` seconds plus
  network latency, at the cost of turning a cache-validity upper bound ("may be reused for `n` seconds") into a
  continuous polling interval on every open tab for every listed query, plus a breaking cancellable sleep seam on
  `PerformerOptions` (distinct from `Client.Retry.Sleep`, which backs short per-call retry backoff) and expiry /
  invalidation coordination.

**Asking again, by choice (`Refresh`).** A call in `Fuaran.RPC.MVU` has no public refresh option of its own, while
`Performer` internally already spells a cache-bypassing fetch `Refresh` (`Slot.Refresh`, `Watch.Refresh()`). The
opt-in carries that spelling at both layers:

- In `Fuaran.RPC.Generator` (`MvuEffects`), `<Contract>Query` gains `| Refresh of query: <Contract>Query` beside its
  existing per-method cases, and `<Contract>Effects.start` unwraps `Refresh` (idempotently) and dispatches through
  `Performer.refreshQuery`. No existing generated name (`<Contract>Query`, its method cases, or
  `<Contract>Effects.start`) moves or changes signature, so existing query constructions and interpreter wiring stay
  source-compatible while switching a resource between `<Contract>Query.Get args` and
  `<Contract>Query.Refresh (<Contract>Query.Get args)` restarts the resource under `Fuaran.MVU`'s structural diff.
  Because `Refresh` is a case on `<Contract>Query`, a contract declaring a cached method whose case name would also
  be `Refresh` is refused with `Refusal.NameTaken("Refresh", …)` (an uncached method named `refresh` is unaffected).
- In `Fuaran.RPC.MVU` (`Performer.fs`), `Performer.RefreshQuery` and `Performer.refreshQuery` sit beside
  `Performer.Query` and `Performer.query` with the same parameter order and return type (and no boolean flag on the
  public API), delivering any fresh held answer first and still sending a request.

## D63 — Total `BinaryImage.ofWire`, RFC 9110 `Negotiation.admits` specificity, and `global.`-rooted generator hygiene (2027-01-01, fuaran-core#862)

**Decided.** Three edge-case correctness gaps in the runtime codec, HTTP `Accept` negotiation, and F# code generation
are closed without changing any public signature or wire format:

1. **Total `BinaryImage.ofWire` (`src/Fuaran.RPC/Cbor.fs`).** Every string-encoded binary type (`int64`, `bytes`,
   `timeOfDay`, `duration`) is validated by total, pure-F# parsers with overflow and canonical-form checks before
   constructing a `CborItem`, returning `Result.Error` instead of throwing `FormatException` or `OverflowException` on
   malformed or out-of-range `JVal` inputs on both .NET and Fable. Base64 decoding is implemented in pure F# per
   RFC 4648 section 4 (standard alphabet, padding, zero unused bits, no line breaks) so Fable and .NET reject identical
   inputs with zero exceptions.
2. **RFC 9110 section 12.5.1 `Negotiation.admits` (`src/Fuaran.RPC/Negotiation.fs`).** Media ranges and parameters are
   split quote-aware (ignoring `,` and `;` inside double-quoted parameter values and respecting `\"` escapes), and
   `admits` selects the highest-specificity matching media range (`type/subtype` > `type/*` > `*/*`) before checking
   whether any match at that specificity carries a positive `q` weight. An explicit exclusion such as
   `application/cbor;q=0, */*;q=0.8` therefore refuses `application/cbor` while admitting `application/json`.
3. **Generator empty-method contracts and `global.` rooting (`src/Fuaran.RPC.Generator/FSharpBinding.fs`, `MvuEffects.fs`).**
   The specification permits a contract with `"methods": []`, so `FSharpBinding.contractModule` omits the empty
   `module Methods =` block and emits `let registrations: MethodRegistration list = []` when a contract declares no
   methods. Generated `Types.fs`, `Contract.fs`, and `Effects.fs` root runtime namespace opens and references with
   `global.Fuaran.*` (and `global.Microsoft.FSharp.Core.Result.mapError` in `MvuEffects`), so namespaces containing
   `Fuaran` and contracts or vocabulary types named `Calls`, `Jobs`, `Streams`, `Result`, `Fuaran`, or `RPC` compile
   without shadowing runtime modules. `tests/goldens/inventory/` is regenerated.

## D64 — Contiguous read-only batch calls overlap up to `ServerHost.BatchConcurrency` across `WritesHost` barriers, and `Envelope.tryToJson` / `Server.errorReply` render in a single pass; D2 and D15 amended (2027-01-01, fuaran-core#863)

**Decided.** Two runtime and server improvements are made across `Fuaran.RPC` and `Fuaran.RPC.Server`:

1. **`ServerHost.BatchConcurrency` and barriered parallel read execution in `Server.batch` (`src/Fuaran.RPC.Server/Server.fs`, amending D15).**
   `ServerHost<'Principal, 'Context>` gains `BatchConcurrency: int`, alongside a companion `ServerHost` module
   (`ServerHost.DefaultBatchConcurrency = 8`, `ServerHost.defaults`, `ServerHost.withMaxBodyBytes`,
   `ServerHost.withBatchConcurrency`). Values `<= 1` clamp to `1` (strictly serial execution). When serving a valid
   `$batch` request, `Server.batch` partitions the batch's calls into contiguous read-only spans (registered `call`
   entries whose declared host effect is `HostEffect.Pure` or `HostEffect.ReadsHost`) separated by serial barriers
   (`HostEffect.WritesHost` entries and any route not registered in `ServerTable.Entries`). Each read-only span executes
   concurrently up to `max 1 host.BatchConcurrency` through a host-neutral F# `Async` worker pool
   (`Async.FromContinuations`, `Async.StartWithContinuations`, and `Operators.lock`, running concurrently across .NET
   tasks and threads and cooperatively on single-threaded Fable/Node without `.NET`-only primitives or recursive stack
   growth) and writes each call's reply into its original input index slot. Every preceding read span settles before a
   `WritesHost` or unresolved-method barrier runs, the barrier executes alone, and subsequent calls start only after the
   barrier completes.

   **Compliance with specification sections 11.3 and 11.8 (and D47).** Specification section 11.3 requires replies in
   exact request order and guarantees that a read placed after a write in one batch observes the write, while permitting
   a server to overlap calls whose result cannot differ from running them one after another. Per-call exceptions raised
   in `Read`, `Admit`, or `Run` remain isolated to that call's reply slot as `Rejected(Category.System, "the host failed")`
   without leaking exception text (matching `Server.serve`), and per-call internal async cancellations (when the outer
   batch request's `CancellationToken` has not been cancelled) isolate to that call's slot as `CallError.Cancelled`,
   while outer request cancellation cancels the batch workflow promptly and starts no subsequent segment. Methods
   declared `alone` continue to be served when received in `$batch` per specification section 11.8 and D47.

   **Considered.** Keeping strictly sequential `for` execution in `Server.batch` (rejected: turns an $N$-query page load
   into sum-of-latencies I/O even when every call is declared `Pure` or `ReadsHost`); unbounded `Async.Parallel` over
   the whole batch (rejected: violates section 11.3 write-before-read ordering, allows a 32-call batch to fan out
   unbounded downstream queries per HTTP request, and forces .NET ThreadPool hops on synchronous handlers).

2. **Single-pass `Envelope.tryToJson`, `Envelope.write`, `Server.errorReply`, and profile error writers (`src/Fuaran.RPC/Envelope.fs`, `Profiles.fs`, `src/Fuaran.RPC.Server/Server.fs`, amending D2).**
   Previously `Envelope.write` serialised `Envelope.toJson` through `Canonical.tryWrite` and immediately reparsed the
   text through `Envelope.read` (`Reading.parse` + `Envelope.ofJson`) to enforce structural invariants and reject
   unpaired UTF-16 surrogates; `Server.errorReply` invoked `Envelope.write` twice (`sendable` followed by `Envelope.write`);
   and `Batch.writeReplies`, `Stream.writeFrame`, and `Job.toJson` invoked `Envelope.write` (discarding the string)
   before calling `Envelope.toJson` again. `Envelope.tryToJson : CallError -> Result<JVal, string>` now validates all
   seven `CallError` cases directly in memory (non-empty `Decode` errors, non-negative decode path indices, positive
   `RateLimit` seconds, `Transport` status in `100..599`, non-empty strictly ascending positive `VersionUnsupported`
   versions, and no unpaired UTF-16 surrogates in any string or decode path key) and builds the `JVal` once.
   `Envelope.write` renders `Envelope.tryToJson` via `Canonical.tryWrite` in one pass with zero reparsing;
   `Server.errorReply` validates and renders canonical JSON text in a single pass (degrading unsendable errors to
   `Rejected(Category.System, "")`); and `Batch.writeReplies`, `Stream.writeFrame`, and `Job.toJson` embed the
   validated `JVal` from `Envelope.tryToJson` directly.

## D65 — Admission can answer a recorded reply, and a completion hook receives each admitted call's outcome before the reply leaves; D15, D16, D34 and D64 amended (2027-01-01, fuaran-core#963)

**Decided.** `ServerHost<'Principal, 'Context>` in `Fuaran.RPC.Server` (`src/Fuaran.RPC.Server/Server.fs`) changes
`Admit`'s return type from `Result<'Context, CallError>` to a three-case `AdmissionResult<'Context>` and gains a
completion hook `Complete: 'Principal -> Admission -> CallOutcome -> Async<unit>`:

1. **Reversal of the earlier ruling that `Fuaran.RPC.Server` keeps its types unchanged (ruled 2026-12-31).**
   An earlier architectural ruling held that `Fuaran.RPC.Server` would keep its existing `ServerHost` types and order
   unchanged while a request host filled `Admit` to decide authority, policy, single-use approval grants, rate limits,
   and idempotency-key replay records in one place per call (batch members included). On 2026-12-31 that ruling was
   reversed: when `Admit` can only return a `'Context` to run under or a `CallError` refusal, an admission that finds a
   recorded reply has no way to answer it without running the method again, and with no completion seam on `ServerHost`
   nothing hands a produced reply back to the host to record before the answer leaves. `ServerHost` therefore breaks on
   the `0.4.0` draft minor.

2. **Three-way admission (`AdmissionResult<'Context>`) and `RecordedReply` (amending D15, D34 and D64).**
   `RecordedReply` is a closed union of three cases:
   - `RecordedReply.Result of body: string option` — the canonical JSON result of a method of shape `call` (`Some text`
     for a method declaring a result type, `None` for one declaring `nothing`, sections 5.4 and 11.5);
   - `RecordedReply.Job of job: Job<string option>` — the opening job document of a method of shape `job` (status 202,
     carrying the minted `Handle` and initial `State`, section 13.1);
   - `RecordedReply.Error of error: CallError` — an error envelope ending a call, batch member, job start, or stream
     opening before its first frame (sections 5.5, 6 and 12.1).

   `AdmissionResult<'Context>` has three cases: `Run of context: 'Context`, `Refuse of error: CallError`, and
   `Replay of reply: RecordedReply`. No change to the specification (`0.4.0`) or wire format is required: checks 1–7 of
   section 5.6 (and per-call checks 1–3 of section 11.3 in `$batch`) run strictly before check 8, so by the time `Admit`
   is called the route, media types, schema version, body limit, and decoded `Arguments` have been validated. At all
   four call sites (`Server.serve` and `Server.serveBinary`, `Server.batch` members, `job` starts in
   `Server.serveProfiles`, and `stream` openings in `Server.serveProfiles`), `AdmissionResult.Replay` writes the
   recorded reply through the same writer as a first answer without invoking the method or minting a second job handle,
   producing byte-identical wire output across JSON, CBOR (via the bijection between canonical JSON and binary documents
   in section 10.1), `$batch` items (including cross-route replay between single calls and `$batch` per section 11.7),
   `202` job documents, and error envelopes. Returning a `RecordedReply` case that does not match the method's shape
   (`Job` on a `call` or `stream` route, or `Result` on a `job` or `stream` route) is treated as a host fault and
   answered `Rejected(Category.System, …)` per D16. As under D34, the library holds no replay store of its own: keeping
   keys per principal, choosing key lifetimes, and refusing a key reused with another method or different arguments
   (`Rejected(Category.User, …)`, section 11.4) remain the host's.

3. **The completion hook (`ServerHost.Complete` and `CallOutcome`) and what a failed hook answers (amending D15 and D16).**
   `CallOutcome` has two cases: `CallOutcome.Replied of reply: RecordedReply` (for every settled `call`, `$batch`
   member, `job` start, or failed `stream` opening) and `CallOutcome.StreamOpened` (for an admitted `stream` whose
   `200 application/json-seq` response is opening; no stream frame is handed to `Complete`, and because frames are not
   recorded and section 12.5 defines a retried stream as a new stream from frame 0, `StreamOpened` is excluded from
   `RecordedReply` by type). `ServerHost.defaults` sets `Complete = ServerHost.noComplete`, and `ServerHost.withComplete`
   replaces it. `Complete` is called once per call and once per `$batch` member for which `Admit` answered
   `AdmissionResult.Run` (including runs whose handler raised or internally cancelled, settled to their `CallError`),
   and is awaited before the reply leaves; it is not called when `Admit` answered `Refuse` or `Replay` (or itself
   raised), where no work ran and `Admit` itself produced the decision (avoiding overwriting an existing key record on
   an argument-mismatch refusal, caching transient admission refusals, or re-writing durable records on replay).

   **What a failed hook answers, why, and what it means for a retry.** When `Complete` raises an exception, the method
   (or `JobStore.Start`) has already run (for a stream opening, `StreamingReply.Body` has not yet been pulled and is
   not returned). The server catches the exception, keeps its text on the server per D16, and answers
   `CallError.Rejected(Category.System, "the host failed")` (HTTP 500 in JSON; in `$batch`, isolated to that member's
   reply slot while sibling members settle normally). Answering 500 rather than swallowing the failure and returning the
   method's output preserves the durability contract for which `Complete` is awaited before the reply leaves: a host
   that persists a replay record, consumes a single-use approval grant, or writes a mandatory audit record in `Complete`
   never delivers a committed success whose record failed to land (a host performing best-effort telemetry catches its
   own errors inside `Complete`). For retries: on the wire, `Rejected(Category.System, …)` is a definite error envelope
   rather than `transport` or `cancelled`, so `Fuaran.RPC.Client` (`Client.classify`, section 5.7) classifies it as
   permanent and does not automatically resend it in the transport retry loop; if an application or restored session
   sends the call again under the same idempotency key, the first attempt's work has already executed without a
   completed replay record, so a stateful host's replay store governs the retry under its policy for an uncompleted
   attempt (refusing while in flight or under an unknown-outcome hold, or running again once overdue, which is safe when
   the method is idempotent or when the handler's effect and the replay record share one atomic transaction).

## D66 — The server host carries a fault sink, every host-supplied call runs inside the guard, and request cancellation stops execution without faulting; D15, D16, D64 and D65 amended (2027-01-01, fuaran-core#964)

**Decided.** `ServerHost<'Principal, 'Context>` in `Fuaran.RPC.Server` (`src/Fuaran.RPC.Server/Server.fs`) gains a
synchronous fault sink `OnFault: string -> 'Principal -> exn -> unit`, every host-supplied function runs inside the
server's guard, and cancellation of the request's own `Async.CancellationToken` ends execution as cancelled rather than
as a host failure:

1. **The fault sink (`ServerHost.OnFault`, `ServerHost.noFault`, `ServerHost.withOnFault`, amending D15, D16 and D65).**
   Previously every `with _ ->` guard in `Server.fs` discarded the caught exception while answering
   `CallError.Rejected(Category.System, "the host failed")`, leaving an operator with no exception to inspect.
   `ServerHost` now carries `OnFault: string -> 'Principal -> exn -> unit` (defaulting to `ServerHost.noFault` in
   `ServerHost.defaults` and configured via `ServerHost.withOnFault`). Whenever any host-supplied function — argument
   decoder (`entry.Read`), `host.Admit`, method handler, result encoder, `job.Run` / `JobStore` `mint` / `schedule` /
   background job work, `stream.Run` opening or stream producer / item encoder, or `host.Complete` — raises an
   exception while the request's own `Async.CancellationToken` is not cancelled, the server calls
   `host.OnFault (MethodDescriptor.name d) principal ex` exactly once. Any exception raised by `OnFault` itself is
   contained so the sink can never escape or change the reply. The caller's wire answer for a host fault is unchanged:
   `CallError.Rejected(Category.System, "the host failed")` (HTTP 500, or the member's slot in `$batch`, or
   `JobState.Failed` on a job, or `Frame.Failed` on a stream), with no exception text in the envelope. Non-throwing
   failures (`Refuse`, `Declined`, normal `Decode` refusals, and internal `ccont` cancellations) do not reach
   `OnFault`.

2. **Every host-supplied argument decoder runs inside the guard (amending D16 and D64).**
   Previously `entry.Read` ran outside any `try` guard in `Server.serve` / `Server.serveBinary`, `Server.serveProfiles`
   job start, and `Server.serveProfiles` stream opening (so a throwing decoder escaped the server core), and ran inside
   `batchCallEntry`'s catch-all in `$batch` (so a throwing decoder was answered `Rejected(Category.System, "the host failed")`
   rather than a decode error). All four call sites now run `entry.Read` through `guardDecode`: a throwing decoder
   reaches `host.OnFault` once and answers `CallError.Decode(DecodeSubject.Arguments, [ { Code = DecodeCode.InvalidJson; Path = []; ... } ])`
   (HTTP 400 in JSON, or that member's slot in `$batch`, without leaking exception text and without calling `Admit` or
   `Complete`). `DecodeCode.InvalidJson` at the empty path is chosen over `DecodeCode.SchemaFault` because Appendix A of
   the `0.4.0` specification defines `InvalidJson` at the empty path for a document that could not be read at all, while
   defining `SchemaFault` for a fault in the declaration itself and stating that no rule of version `0.4.0` produces it.

3. **Request cancellation is not a host fault and stops a batch immediately (amending D16 and D64).**
   In F# `async`, raising `OperationCanceledException` (such as `ct.ThrowIfCancellationRequested()` or awaiting a
   cancelled `.NET` `Task` via `Async.AwaitTask`, which throws `TaskCanceledException`) routes to the exception
   continuation (`econt`) rather than the cancellation continuation (`ccont`), so plain `try ... with _ ->` guards
   previously caught request cancellation and answered HTTP 500 `"the host failed"` (or wrote `Frame.Failed` on a
   stream, or continued a `$batch`). Every host guard (`guardDecode`, `guardHostAsync`, and the synchronous job/stream
   start guards) now inspects the request's own `Async.CancellationToken` (`ct.IsCancellationRequested`). When `ct` is
   cancelled — before, during, or when a host function raises or cancels — the call ends through `ccont` as cancelled,
   `host.OnFault` is not called, `host.Complete` is not called, a stream writes no `Frame.Failed`, and a `$batch` stops
   immediately without starting any further member across both concurrent `ReadSpan`s and serial `WritesHost` or
   unknown-method barriers. When the request's own `ct` is NOT cancelled, an internal `ccont` cancellation stays
   isolated per call as `CallError.Cancelled` without reaching `OnFault`, whereas an unhandled `TaskCanceledException`
   from a host's own local token remains a host fault that reaches `OnFault` once and answers `system` (preserving D64).

**Considered.**
- Passing a structured logger or correlation id through `ServerHost`: rejected — `Fuaran.RPC.Server` carries no
  logging or telemetry dependencies (D14); `OnFault` is a plain function and a host adapter wires it to its logger.
- Returning `DecodeCode.SchemaFault` for a throwing decoder: rejected — Appendix A reserves `SchemaFault` for a
  faulty declaration and assigns `InvalidJson` at the empty path when a document cannot be read at all.
- Treating any `OperationCanceledException` regardless of `ct.IsCancellationRequested` as request cancellation:
  rejected — a downstream timeout on a local token inside a handler is a host failure, not caller cancellation, and
  must still report to `OnFault` and answer `Rejected(Category.System, "the host failed")`.

## D67 — Every job watch passes host admission without recorded replies, and `ServerHost` requires an explicit `BodyLimit`; D15, D16, D64, D65 and D66 amended (2027-01-01, fuaran-core#965)

**Decided.** `Fuaran.RPC.Server` (`src/Fuaran.RPC.Server/Server.fs`) admits every `$watch` that accesses a held job
through `ServerHost.Admit` and replaces `ServerHost.MaxBodyBytes: int option` with an explicit closed union `BodyLimit`
that no constructor or default fills silently:

1. **Watching a job passes `host.Admit` (`CallAdmission`, `AdmissionKind`, `Admission`, amending D15, D65 and D66).**
   Previously `$watch` in `Server.serveProfiles` looked up `jobs.Held(principal, handle)` and returned
   `ServerAnswer.Streaming(watchOf held)` directly without calling `host.Admit`, so authority withdrawn after a job
   started could still read its output and a host's rate limiter never saw watches.
   `Admission` now carries `Method: MethodDescriptor` and `Kind: AdmissionKind`, where `AdmissionKind` is a closed
   union of `Call of call: CallAdmission` (`{ Version: int; Arguments: Arguments; Key: string option }`) and
   `Watch of handle: string`. Hosts that judge only `admission.Method` (such as authority and method-level rate-limit
   checks) apply uniformly to calls and watches through their single `Admit` function; hosts that inspect `Version`,
   `Arguments`, or `Key` (such as replay stores or argument-level policies) match `admission.Kind` and cannot
   accidentally treat a watch as a zero-argument call or look up an idempotency key for it.

   **Ordering against handle ownership (specification sections 13.2 and 13.5).** A `$watch` request carries only
   `{"handle": H}` on the wire and does not name a method; only `JobStore` knows the job's `MethodDescriptor`, and
   section 13.2 requires that a watch of another caller's handle be answered identically to an unknown handle
   (`Rejected(Category.NotFound, ...)`) so a leaked handle reveals nothing. `Server.serveProfiles` therefore resolves
   `jobs.Held(principal, handle)` first (inspecting only handle existence and owner equality, never reading job state
   or output): `None` answers `404 NotFound` without calling `Admit`, while `Some held` calls `guardAdmit` with
   `{ Method = held.Method; Kind = AdmissionKind.Watch handle }` before `watchOf` or `held.Current()` is ever reached.
   A refusal answers as it does for a call (`ServerAnswer.Reply(errorReply refused)`), a throwing `Admit` reports once
   to `host.OnFault` and answers `500` `"the host failed"`, request cancellation ends through `ccont` without calling
   `OnFault`, and a job forgotten while `Admit` is awaiting is re-checked and answered `404 NotFound`. `ServerHost.Complete`
   is not called for watches, because watching is a read (section 13.6) and produces no `CallOutcome`.

   **Exclusion of `RecordedReply` for watches.** `RecordedReply` carries only `Result`, `Job`, and `Error` (no watch
   case), and `AdmissionKind.Watch` carries no `Key`, `Version`, or `Arguments`. Because F#'s single `Admit` function
   field returns `AdmissionResult<'Context>` for both `Call` and `Watch`, `Server.serveProfiles` also rejects any
   `AdmissionResult.Replay _` returned for a watch as a host fault (`Rejected(Category.System, ...)`, status 500, per
   D16 and D65), never opening the watch and never replaying a recorded reply.

2. **Explicit `BodyLimit` on `ServerHost` (`BodyLimit.Bytes` | `BodyLimit.Unbounded`, amending D15 and D64).**
   `ServerHost.MaxBodyBytes` changes from `int option` (where `None` silently meant no limit and `ServerHost.defaults`
   filled `None`) to `BodyLimit`, a closed union of `BodyLimit.Bytes of bytes: int` and `BodyLimit.Unbounded`.
   `ServerHost.defaults` now takes `maxBodyBytes: BodyLimit` as its first parameter, and `ServerHost.withMaxBodyBytes`
   takes `BodyLimit`. No constructor, builder, or default fills a body limit silently, so a host or adapter that leaves
   its body limit unstated does not compile. Choosing a default byte ceiling for the library remains out of scope:
   an HTTP adapter passes its framework's limit (`BodyLimit.Bytes n`) or states `BodyLimit.Unbounded` explicitly when
   the surrounding adapter enforces the limit itself.

**Considered.**
- Adding a separate `ServerHost.AdmitWatch` field returning `Async<Result<unit, CallError>>`: rejected — splitting
  admission into two host functions allows a host to update authority or rate-limit rules in `Admit` while forgetting
  `AdmitWatch`, and violates the single-choke-point design where every path to a job's output passes `host.Admit`.
- Keeping `Admission` as a flat 4-field record and passing `Version = 0; Arguments = []; Key = None` for watches:
  rejected — `0` is not a valid schema version (section 7.1), `Arguments = []` is indistinguishable from a zero-argument
  call and crashes hosts that serialise `admission.Arguments` against a job method declaring required arguments, and
  it fails to exclude idempotency-key replay lookups from watches by type.

## D68 — `JobStore` bounds finished jobs by hold duration and maximum count on an injected clock; D39 and D60 amended (2027-01-01, fuaran-core#966)

**Decided.** `JobStore<'Principal>` (`src/Fuaran.RPC.Server/Server.fs`) now bounds the finished (`Job.isTerminal`)
jobs it holds by both a hold duration and a maximum finished-job count on an injected `clock: unit -> TimeSpan`, so a
server that starts jobs indefinitely without calling `Forget` stays bounded in memory:

1. **Additive constructor and defaults (`JobStore` module).** `JobStore<'Principal>` gains a 5-argument primary
   constructor `(mint: unit -> string, schedule: (unit -> unit) -> unit, clock: unit -> TimeSpan, holdDuration: TimeSpan, maxFinished: int)`
   (clamping negative `holdDuration` to `TimeSpan.Zero` and negative `maxFinished` to `0`) and a companion
   `JobStore` module with `DefaultFinishedHold = TimeSpan.FromMinutes 15.0` and `DefaultMaxFinished = 1024`. The
   existing 2-argument constructor `(mint, schedule)` remains source- and binary-compatible and delegates to the
   5-argument constructor using an elapsed `DateTime.UtcNow` clock from construction and those defaults, so even hosts
   constructing `JobStore(mint, schedule)` never grow without bound.

2. **Eviction policy and non-terminal preservation.** Only jobs that have reached a terminal state (`Succeeded` or
   `Failed`, whether via the scheduled workflow or via `JobStore.Complete`) enter the store's finished-order list,
   stamped with `clock ()` at the moment they finish. Queued and running jobs are never placed in that list and are
   never evicted by either bound. On `Start`, terminal completion, `Find`, and `$watch` lookup (`Held`), the store
   evicts from the oldest finished job while `now - finishedAt >= holdDuration` or `finishedCount > maxFinished`.
   Calling `JobStore.Forget` on a finished job unlinks it in O(1) so forgotten jobs neither leave tombstones nor count
   against `maxFinished`.

3. **Resource release and lock discipline.** Each evicted `HeldJob` is removed from the handle dictionary and the
   finished list under `JobStore`'s lock, and `held.Forget()` is invoked strictly outside the lock (preserving D60's
   non-nesting lock discipline). A `$watch` on an evicted handle sees `None` from `Held` and answers `404`
   `Rejected(Category.NotFound, ...)` without calling `ServerHost.Admit`, identical to an unknown handle. A `$watch`
   already parked on a running job when that job finishes still receives the terminal state and `Frame.End` even if
   `maxFinished = 0` or `holdDuration = TimeSpan.Zero` evicts the handle immediately after the terminal transition.
   `clock` runs under `JobStore`'s lock beside `mint` so finish timestamps remain monotonic with finish-list order
   across concurrent threads.

**Considered.**
- Replacing the 2-argument constructor outright (breaking): rejected — keeping the 2-argument constructor with bounded
  defaults (`15 minutes`, `1024` finished jobs) satisfies the bounded-memory requirement for every caller while
  remaining additive on the public API.
- Background timer thread for eviction: rejected — `Fuaran.RPC.Server` is Fable-clean (`FSharp.Core` and `Fuaran.RPC`
  only), must not own background threads or unmanaged timers, and deterministic lazy eviction on `Start`, finish,
  `Find`, and `Held` bounds both memory and lookup visibility with zero timer overhead and exact virtual-clock
  testability on .NET and Fable/Node.

## D69 — The server carries a validated W3C traceparent to admission, completion and fault sink, and the client validates it on attachment; D15, D16, D65, D66 and D67 amended (2027-01-01, fuaran-core#987)

**Decided.** A shared total W3C Trace Context `traceparent` reader is added to `Fuaran.RPC` (`src/Fuaran.RPC/Trace.fs`),
`Fuaran.RPC.Server` threads the request's validated `traceparent` onto `Admission` (and therefore into `ServerHost.Admit`
and `ServerHost.Complete`) and into `ServerHost.OnFault` across every call profile without changing any wire reply byte,
and `Fuaran.RPC.Client` adds `Client.withTraceparent`:

1. **One total version-`00` reader in `Fuaran.RPC` (`Trace`).**
   `Trace` (`src/Fuaran.RPC/Trace.fs`) exports `Trace.Header` (`"traceparent"`), `Trace.Length` (`55`),
   `Trace.isTraceparent: string -> bool`, `Trace.tryRead: string -> string option`, and
   `Trace.tryFromHeaders: (string * string) list -> string option`. A value is accepted only when it is exact W3C Trace
   Context version `00`: fifty-five characters `00-<32 lower-case hex>-<16 lower-case hex>-<2 lower-case hex>` with
   neither the trace id nor the parent id all zeros. Any other length, surrounding white space, version (`01`, `ff`,
   etc.), upper-case hex, wrong delimiter, non-hex character, all-zero trace or parent id, null/empty text, or repeated
   `traceparent` header in a request (matched ASCII case-insensitively) is read as absent (`None`), never throwing on
   .NET or under Fable.

2. **Server propagation (`Admission.Traceparent`, `ServerHost.OnFault`, `Server.statedTraceparent`, amending D15, D16, D65, D66 and D67).**
   - `Admission` gains `Traceparent: string option` (breaking on the `0.4.0` draft slot for record-literal builders).
     Because `ServerHost.Complete` (`'Principal -> Admission -> CallOutcome -> Async<unit>`) already receives
     `Admission`, completion hooks see `admission.Traceparent` with no signature change.
   - `ServerHost.OnFault` changes from `string -> 'Principal -> exn -> unit` to
     `string -> 'Principal -> string option -> exn -> unit` (with `ServerHost.noFault` and `ServerHost.withOnFault`
     updated to match), so faults that occur before `Admission` is constructed (throwing argument decoders in
     `guardDecode`) or after admission (background job work and stream producers) carry the originating request's
     `traceparent` beside the method name and principal.
   - `Server.statedTraceparent` exposes `Trace.tryFromHeaders` beside `Server.statedVersion` and `Server.statedKey`.
   - Propagation by call shape: single calls (`Server.serve` and `Server.serveBinary`) carry the request's header; every
     member of a `$batch` (across concurrent read spans and serial write barriers) shares the batch request's header; a
     `job` start and its subsequent background work carry the opening request's header; a `stream` opening and its
     subsequent frame producer carry the opening request's header; and a `$watch` carries its own request's header
     (never inheriting the job-start request's header).
   - The server never synthesizes a `traceparent`, never writes it to a reply, and never includes it in a replay key:
     every reply across JSON, CBOR, `$batch`, `job`, `stream`, and `$watch` is byte-identical whether the header is
     valid, absent, malformed, or repeated.

3. **Client helper (`Client.withTraceparent`) and its refusal shape.**
   `Client.withTraceparent (traceparent: string) (client: Client) : Result<Client, string>` validates `traceparent`
   through `Trace.tryRead`. Any text the reader would not read is refused cleanly with `Error` (never throwing). On
   `Ok`, it removes any existing `traceparent` field from `client.Headers` (matched ASCII case-insensitively) and
   appends `(Trace.Header, valid)` so chaining `withTraceparent` replaces the value instead of emitting duplicate
   headers that a server would read as absent, while preserving all other caller headers.

**Considered.**
- Synthesizing a fresh `traceparent` in `Fuaran.RPC.Server` when absent: rejected — the server core holds no identifier
  generator and is pure over its inputs; the host or gateway in front of it owns trace origination.
- Wrapping fault-sink arguments in a new `HostFault<'Principal>` record instead of extending `ServerHost.OnFault`:
  rejected — D66 established `OnFault` as a plain curried function parallel to `Admit` and `Complete`, and adding
  `string option` beside `methodName` and `principal` before `exn` is the smallest consistent change on the open
  `0.4.0` draft slot.
- Throwing `ArgumentException` from `Client.withTraceparent` on malformed text: rejected — `Fuaran.RPC.Client` refuses
  malformed caller inputs as `Result` values (`batchRequest`, `watchRequest`) so every helper remains total on .NET
  and Fable.
- Appending `(Trace.Header, valid)` without stripping prior `traceparent` entries: rejected — a second call to
  `Client.withTraceparent` would emit two `traceparent` fields, which the server reader must discard as absent.
- Echoing `traceparent` in replies or parsing `tracestate`: out of scope — replies remain byte-identical and
  `tracestate` is not part of this contract.

## D70 — `JobStore` becomes a four-act port and `JobMemory` its in-memory witness, while computation and caller ownership stay in the server; D15, D35, D60 and D68 amended (2027-01-01, fuaran-core#995)

**Decided.** What the server keeps about a job moves behind a four-act record port `JobStore<'Principal>` in
`src/Fuaran.RPC.Server/Jobs.fs` (packed under `fable/Jobs.fs` beside `Server.fs`), with `JobMemory<'Principal>` as its
in-memory witness, while job computation scheduling and caller ownership comparison live in `Fuaran.RPC.Server`
(`src/Fuaran.RPC.Server/Server.fs`):

1. **The four-act port (`JobSnapshot`, `JobRecord<'Principal>`, `JobMoveRefusal`, `JobStore<'Principal>`).**
   - `JobSnapshot` records a job's state at one point in its history: `Version: int`, `Token: string` (`""` in memory,
     or a stream head hash in a hash-chained store), and `State: JobState<string option>`.
   - `JobRecord<'Principal>` carries `Handle: string`, `Owner: 'Principal`, `Method: string` (`<contract>.<method>`,
     specification section 3.9), and `Snapshot: JobSnapshot` (`JobRecord.toJob` projects `{ Handle; State }`). Neither
     `JobRecord<'Principal>` nor `JobStore<'Principal>` constrains `'Principal` by equality.
   - `JobStore<'Principal>` is a record of four asynchronous acts and holds no computation:
     - `Start: 'Principal -> string -> Async<Result<JobRecord<'Principal>, string>>` creates a job record in
       `JobState.Queued` for `owner` and `methodName`, answering its initial `JobRecord`.
     - `Move: string -> JobSnapshot -> JobState<string option> -> Async<Result<JobSnapshot, JobMoveRefusal>>`
       atomically moves `handle` from `expected` to `next`, answering `Ok` with the new `JobSnapshot` only when the
       record still stands at `expected` and is non-terminal, and refusing with `JobMoveRefusal.Conflict` when another
       mover landed first or the job is already terminal (`NotFound` when unknown, forgotten, or evicted;
       `InvalidTransition` for moving to `Queued`, moving to the identical state, or out-of-range progress;
       `Unavailable` when storage cannot complete the act).
     - `Read: string -> Async<Result<JobRecord<'Principal> option, string>>` reads the current `JobRecord` under
       `handle` (`Ok None` when absent) without comparing the caller.
     - `Wait: string -> JobSnapshot -> Async<Result<JobSnapshot option, string>>` answers `Ok (Some next)` once the
       record has moved past `seen`, or `Ok None` when the job is no longer held with no newer state, observing
       `Async.CancellationToken` to release parked waiter state promptly while leaving the job untouched.

2. **The in-memory witness (`JobMemory<'Principal>` and `JobMemory` module, amending D60 and D68).**
   `JobMemory<'Principal>` (`new(mint, clock, holdDuration, maxFinished)` and `new(mint)` defaulting to an elapsed
   `DateTime.UtcNow` clock, `JobMemory.DefaultFinishedHold = 15 minutes`, and `JobMemory.DefaultMaxFinished = 1024`,
   with `JobMemory.store<'Principal>` and `JobMemory.storeWith<'Principal>`) exposes `.Store: JobStore<'Principal>` and
   `.Forget(handle: string): unit`. It preserves D60's non-nesting lock discipline, outside-lock waiter continuation
   resume, and `CancellationToken` waiter cleanup, and D68's oldest-first lazy eviction of finished (`Job.isTerminal`)
   jobs past `holdDuration` or `maxFinished` while never evicting queued or running jobs.

3. **Execution and caller ownership in the server core (`ServerHost.ScheduleJob`, `Server.serveProfiles`, amending D15 and D35).**
   - `ServerHost<'Principal, 'Context>` gains `ScheduleJob: (unit -> unit) -> unit` (`ServerHost.scheduleNow` in
     `ServerHost.defaults`, configurable via `ServerHost.withScheduleJob`), so the server core runs a started job's
     computation on the instance that started it, constructs no store of its own, and serialises per-job progress moves
     before issuing the job's terminal `Move` (leaving any terminal state another mover landed first untouched). If
     `ScheduleJob` throws after `Start` succeeded, the server best-effort marks the unreturned record failed, reports
     once to `OnFault`, and answers `500`.
   - `Server.serveProfiles<'Principal, 'Context when 'Principal: equality>` takes `jobs: JobStore<'Principal>` from the
     host and compares `record.Owner = principal` on `$watch` before and after `host.Admit`, answering `404`
     `Rejected(Category.NotFound, ...)` without calling `Admit` when the handle is unknown or owned by another
     principal (specification sections 13.2 and 13.5). Every `JobStore` act runs inside the server's cancellation and
     fault guard.

**Considered.**
- Keeping `schedule` and running `work` inside `JobStore`: rejected — a job's computation lives in one process while its
  record can live in storage shared across processes or restarts, so the port holds records and waiters alone.
- Comparing `'Principal` inside `JobStore.Read`: rejected — storing `Owner` in `JobRecord<'Principal>` and comparing it
  in `Server.serveProfiles` enforces section 13.2 once for every witness and removes the `'Principal: equality`
  constraint from `JobStore` and `JobMemory`.
- Guarding `Move` by `JobState` alone without `Version` and `Token`: rejected — progress values can repeat and a
  stream-backed witness guards appends by stream sequence and head hash, which `JobSnapshot` carries directly so a move
  needs no preliminary read.
- Constructing a default `JobMemory` inside `Server` or `ServerHost.defaults`: rejected — a core-only server needs no
  job store, and a profile server must receive the store its host chose rather than silently falling back to process
  memory.

## D71 — `Fuaran.RPC.AspNetCore` is a separate `.NET`-only HTTP adapter package over `Fuaran.RPC.Server`, leaving identity, authority, policy, audit, rate limits, replay records and job storage to the host (2027-01-01, fuaran-core#822)

**Decided.** A thin ASP.NET Core adapter ships as its own package, `Fuaran.RPC.AspNetCore` (`namespace Fuaran.RPC.AspNetCore`,
`src/Fuaran.RPC.AspNetCore/Adapter.fs`), at the repository's one version:

1. **Why it is a separate `.NET`-only package and not part of `Fuaran.RPC.Server`.**
   - `Fuaran.RPC.Server` stays pure data-in / data-out (`ServerRequest` to `ServerReply`, `BinaryServerReply`, and
     `ServerAnswer`) with zero web-framework references (`FSharp.Core` and `Fuaran.RPC` only, D14), so it compiles and
     certifies under Fable on Node as well as on .NET and can sit behind any HTTP host or test harness without pulling
     ASP.NET Core into non-ASP.NET hosts.
   - `Fuaran.RPC.AspNetCore` declares `<FrameworkReference Include="Microsoft.AspNetCore.App" />` and references
     `Fuaran.RPC` and `Fuaran.RPC.Server` only. Because it binds directly to ASP.NET Core's `.NET` types (`HttpContext`,
     `IEndpointRouteBuilder`, `IHttpResponseBodyFeature`), it sets `<FuaranDotNetOnly>true</FuaranDotNetOnly>`, and
     `Directory.Build.props` excludes `fable/` source items when `FuaranDotNetOnly` is `true`. Package tests pin both
     sides: `Fuaran.RPC.Server` carries no `FrameworkReference` and no web-framework dependency, while
     `Fuaran.RPC.AspNetCore` depends on `FSharp.Core`, `Fuaran.RPC`, and `Fuaran.RPC.Server` at the repository's
     version, declares `Microsoft.AspNetCore.App`, and ships zero `fable/` entries.

2. **The HTTP mapping (`RpcAdapter`).**
   - **Route extraction (`RpcAdapter.tryRoute`).** Strips `context.Request.PathBase` plus the mounted route prefix on a
     segment boundary from the raw request target (`IHttpRequestFeature.RawTarget`, falling back to `PathBase + Path`
     on synthetic contexts), drops any query component (section 5.1), and preserves exact case, percent-encoding, and
     any trailing solidus so `Fuaran.RPC.Server` refuses non-canonical paths as `unknownMethod`. Endpoints register for
     all HTTP verbs (`/{**route}` under the prefix) rather than `POST` alone so non-`POST` requests reach Check 1 and
     Check 2 (`405` with `Allow: POST` and the canonical error envelope).
   - **Headers and bounded body reading (`RpcAdapter.readHeaders`, `RpcAdapter.readRequest`).** Expands every request
     header field line as `(name, value)` with only leading and trailing HTTP optional white space (`' '` and `'\t'`,
     RFC 9110 section 5.5 and specification section 5.6) removed, leaving non-ASCII white space untouched so
     `Server.statedVersion`, `Server.statedKey`, and `Server.statedTraceparent` reject malformed field lines per the
     corpus. Clears Kestrel's raw `IHttpMaxRequestBodySizeFeature` throw when writable and reads at most `limit + 1`
     bytes when `host.MaxBodyBytes` is `BodyLimit.Bytes limit`, so oversized requests allocate at most `limit + 1`
     bytes while still running section 5.6's checks 1 to 6 in exact order and answering `413` with the canonical
     `LimitExceeded` JSON error envelope.
   - **Profile dispatch (`RpcAdapter.map`, `mapAsync`, `mapCore`, `mapBinary`, `mapProfiles`, `serve`).** `RpcAdapter.map`
     (and `mapAsync` for asynchronous or pre-route-refusing caller identification) serves every profile from one
     mounted prefix: routes matching `$batch`, `$watch`, `Server.tryJob`, or `Server.tryStream` run through
     `Server.serveProfiles` (preserving `405` on non-`POST` and `415` on `application/cbor` for JSON-only profiles),
     and all other routes (`call` entries and unknown routes) run through `Server.serveBinary` (serving both JSON and
     CBOR for `call` entries and `404` `unknownMethod` for unknown routes). `mapCore`, `mapBinary`, and `mapProfiles`
     expose the individual server entry points when a host serves a subset of profiles.
   - **Streamed answers (`RpcAdapter.writeStreamingReply`).** For `stream` and `$watch` replies (`StreamingReply`),
     disables response buffering via `IHttpResponseBodyFeature.DisableBuffering()`, starts and flushes the `200`
     `application/json-seq` head immediately, flushes `Response.Body` after every frame, and runs `reply.Body` under a
     token linked to `HttpContext.RequestAborted` so disconnecting the reader cancels the stream producer (without
     invoking `ServerHost.OnFault`) or removes a watch's `JobStore.Wait` waiter while leaving the job itself running
     (section 13.6).

3. **What the adapter deliberately leaves to the host.**
   Authentication (turning `HttpContext` into `'Principal`, or refusing before route lookup via `mapAsync`),
   authorisation against `MethodDescriptor.Method.Authority`, policy and approval checks, audit logging, rate limiting,
   idempotency replay storage (`ServerHost.Admit` and `ServerHost.Complete`), fault logging (`ServerHost.OnFault`), job
   scheduling (`ServerHost.ScheduleJob`), and `JobStore<'Principal>` persistence stay entirely the host's through
   `ServerHost` and `JobStore`; the adapter decides none of them.

**Considered.**
- Adding ASP.NET Core bindings directly to `Fuaran.RPC.Server`: rejected — breaks D14's zero-web-framework guarantee
  and Fable compatibility for the server core.
- Routing all `Content-Type: application/cbor` requests to `Server.serveBinary` regardless of route in `RpcAdapter.map`:
  rejected — `Server.serveBinary` inspects `call` entries only, so a CBOR request to `$batch`, `$watch`, a `job`, or a
  `stream` would wrongly answer `404` `unknownMethod` at Check 1 instead of `415` at Check 3 (or `405` at Check 2).
- Trimming header values with `String.Trim()`: rejected — `.NET`'s `String.Trim()` strips Unicode non-breaking spaces
  (`\u00A0`, `\u3000`) and vertical tabs (`\u000B`), which RFC 9110 section 5.5 and `corpus/negotiation/field-lines`
  require the HTTP layer not to strip.
- Shipping `fable/` source items in `Fuaran.RPC.AspNetCore`: rejected — the package compiles against
  `Microsoft.AspNetCore.App` and has no Fable target.

## D72 — The specification pin moves to 0.6.0, closed parameterised records and unions run end to end on `Fuaran.Core 0.48.0`, and `ContractDocument.read` enforces the closed wire subset; D9, D49, D50 and D63 amended (2027-01-02, fuaran-core#1029)

**Decided.** `<FuaranRpcSpecificationCommit>` advances from `0.4.0` (`f6e929447a2fee0de2c10546532395186845a23e`) across
`0.5.0` (`f622597`) to `0.6.0` (`efa39379720fb7d3813a6a80148be4a56f5a33da`), staying on the open `0.4.0` package draft
slot:

1. **Conformance with specification `0.5.0` and `0.6.0`.**
   - `Corpus.Subject` gains `StatedTraceparent: (string -> string option) option` and `Corpus.run` handles `"request",
     "table"`, certifying `Trace.tryRead` (runtime) and `Server.statedTraceparent` (server core) against all 28 cases
     of `corpus/request/traceparent.json` on `.NET` and Fable/Node.
   - `Negotiation.encoding` and `Negotiation.admits` (`Negotiation.fs`) enforce the full RFC 9110 grammar pinned in
     `0.6.0` section 10.5 (`corpus/negotiation/encoding.json`, 41 cases): quote-aware splitting that refuses unclosed
     quotes or trailing escapes, RFC 9110 token/quoted-string parameter parsing, at most one `charset=utf-8` on
     `Content-Type`, refusal of malformed ranges, duplicate `charset`, duplicate `q`, quoted `q`, and non-`0*3DIGIT`
     `qvalue`s anywhere in `Accept` (`406`), and specificity-first `q=0` exclusion (`type/subtype` > `type/*` > `*/*`).
   - `Cbor.read` (`Cbor.fs`) and the TypeScript client runtime's `readItem` (`Templates/client-runtime.ts`) check
     container nesting depth (`MaxDepth = 512`) immediately after reading an array or map head and before reading item
     bytes or checking remaining byte counts, certifying `corpus/binary/reject-nesting-truncated.cbor` as
     `LimitExceeded` ahead of truncated-item `InvalidJson`.

2. **Closed instantiations of parameterised `records` and `unions` over `Fuaran.Core 0.48.0` (amending D9).**
   - `Fuaran.Core.Idl 0.48.0` (`TypeParams.bind`, `TypeParams.bindRecord`, `TypeParams.substitute`,
     `Decode.valueStrictDetailed`, `Encode.encodeNode`) and `Fuaran.Core.Idl.Codegen 0.48.0` (`Gen.fsharpTypes`,
     `Gen.fsharpCodecModule`, `Gen.typescriptModule`, `Gen.typescriptDeclarations`, `Gen.jsonSchema`,
     `Gen.contractArgumentSchemas`, `FStarTarget`) already parse, encode, decode, and emit generic `records` (`params`)
     and `unions` (`params`) and their closed instantiations (`args`).
   - `BinaryImage.toWire` and `BinaryImage.ofWire` (`Cbor.fs`), `PlanSchema.resolveTypePath` and
     `PlanSchema.sampleJsonForType` (`Fuaran.RPC.Program/Projection.fs`), `FSharpBinding.hostType`
     (`Types.<Name><'T1, ...>`), and `Templates/client-runtime.ts` (`valueOf` and `writeValue`) now bind and substitute
     type arguments across every field and case, certifying `Option<T>`, `Page<T>`, and `Catalogue.page`
     (`request/generic-page`, `reply/generic-page`, `binary/arguments-generic-page`, `binary/result-generic-page`) on
     `.NET`, Fable/Node, TypeScript, and `Fuaran.RPC.Program`.

3. **Total wire-subset validation at `ContractDocument.read` (amending D9 and D49).**
   - `ContractDocument.reached` substitutes bound type arguments when traversing reachable record and union fields
     (bounded at `MaxTypeDepth = 64` so non-regular expanding generic recursion terminates with a `DocumentFault.NoWireForm`
     refusal rather than diverging), and `ContractDocument.wireMember` matches every case of `IdlType` exhaustively with
     no wildcard, refusing `THosted`, `TJson`, `TNode`, `TKind`, `TOp`, `TClosure`, `TFn`, `TOpaque`, unbound `TVar`,
     type-argument arity mismatches, and `Optionality.HostOnly` record or union-case fields at load time (alongside
     `Artifact.ofJsonDetailed` / `Declare.errors`, which refuses `contract/reject-open-type-parameter`, and
     `Contract.faults`).
   - Because `ContractDocument.read` refuses `TJson` and other non-wire types at document load, `Generate.run` now
     reports them as `Refusal.Document(DocumentFault.NoWireForm _)`; `Refusal.UnsupportedType` stays on `Refusal` for
     callers passing a synthetic `Plan` directly to `Generate.files`.

**Considered.**
- Waiting on a new `Fuaran.Core` release for parameterised records and unions: rejected — `Fuaran.Core 0.48.0` already
  ships `TypeParams` and full generic codegen across F#, TypeScript, JSON Schema, and F*, so supporting closed
  instantiations immediately unlocks non-field `Option<T>` and `Page<T>` with zero package pin changes.
- Leaving `THosted`, `TJson`, `TNode`, and `HostOnly` fields to fail later in CBOR encoding or `FSharpBinding.signature`:
  rejected — a host reading a contract document at run time without the generator (`ContractDocument.read`) would admit
  methods that specification sections 3.5 and 3.6 forbid and fail only when serving or encoding a call.

## D73 — `Fuaran.RPC.Server` awaits `Complete` before scheduling off-thread jobs, validates replies and job states totally, compares `$watch` owners through `ServerHost.SameOwner`, emits `cancelled` frames on server abandonment, and exposes `Server.serveAll`; D15, D16, D65, D66, D67, D68, D70 and D71 amended (2027-01-02, fuaran-core#1030)

**Decided.** `Fuaran.RPC.Server` (`src/Fuaran.RPC.Server/Server.fs`, `src/Fuaran.RPC.Server/Jobs.fs`) and
`Fuaran.RPC.AspNetCore` (`src/Fuaran.RPC.AspNetCore/Adapter.fs`) close ten server-core lifecycle, isolation,
renderability, principal-equality, streaming, and dispatch gaps on the open `0.4.0` draft slot:

1. **Durable job-start ordering, off-thread `ExecutionContext` isolation, `pumpProgress` conflict refresh, and `JobStore` fault reporting (amending D65, D66 and D70).**
   - On a method of shape `job`, `Server.serveProfiles` and `Server.serveAll` validate the initial `JobState.Queued`
     document from `JobStore.Start` and await `ServerHost.Complete` with `CallOutcome.Replied(RecordedReply.Job initialDoc)`
     strictly *before* invoking `ServerHost.ScheduleJob`. If `Complete` raises, cancels internally, or is cancelled via
     the request's `Async.CancellationToken`, `ScheduleJob` is never called, the job handler never starts, and the
     unscheduled `Queued` record in `JobStore` is transitioned to terminal `JobState.Failed` under
     `CancellationToken.None` so it never leaks an active slot or remains queued.
   - `ServerHost.scheduleBackground` becomes the default `ScheduleJob` of `ServerHost.defaults` and
     `ServerHost.defaultsWithSameOwner`: on `.NET` it queues work onto `ThreadPool.UnsafeQueueUserWorkItem` (running off
     the request thread with a clean default `ExecutionContext` free of request-scoped `AsyncLocal` state), and under
     `#if FABLE_COMPILER` it yields off the calling stack via `Async.StartImmediate(async { do! Async.Sleep 0; ... })`.
     Invoking `host.ScheduleJob` and starting job workflows on `.NET` also run inside `ExecutionContext.SuppressFlow()`
     so custom schedulers such as `Task.Run` do not capture request `AsyncLocal`s. `ServerHost.scheduleNow` remains for
     deterministic synchronous in-process tests.
   - When `JobStore.Move` returns `Error JobMoveRefusal.Conflict` during `pumpProgress`, the runner re-reads
     `JobStore.Read` to refresh `currentSnap` (retrying the conflicted progress over the newer non-terminal snapshot, or
     stopping cleanly if the job is already terminal or absent).
   - Non-cancelled `JobStore` `Result.Error` outcomes (`Start`, `Read`, `Wait`) and `JobMoveRefusal.Unavailable` or
     unexpected `JobMoveRefusal.InvalidTransition` refusals (`Move`) report once to `ServerHost.OnFault` while keeping
     storage error text off the wire (`Conflict` and `NotFound` remain normal non-faulting outcomes).

2. **Total canonical JSON renderability and section 6.3 `Decode(DecodeSubject.Reply, _)` sanitisation (amending D16, D64 and D65).**
   - `settled` and `settledRecordedCall` validate every `Ok(Some body)` through strict JSON parsing
     (`Decoder.parse ReadOptions.strict`, rejecting `\uD800` unpaired-surrogate escapes), `Json.firstRenderFault true`
     (rejecting raw UTF-16 unpaired surrogates), and `Reply.ofJson` / `Reply.write` at the method's declared result
     type. Corrupt or unrenderable single-call replies downgrade per call to `CallError.Rejected(Category.System, ...)`
     before `ServerHost.Complete` runs and before `Batch.writeReplies` assembles a `$batch` reply.
   - Job terminal outcomes, `AdmissionResult.Replay(RecordedReply.Job ...)`, `$watch` snapshots, `stream` items,
     `entry.Read` refusals, and `AdmissionResult.Refuse` errors all pass through the same `settled` / `settledError`
     sanitiser so no server execution path can emit `CallError.Decode(DecodeSubject.Reply, _)` (forbidden on server
     replies by specification section 6.3) or crash `$batch`, `Complete`, or `$watch` (`Server.errorReply` retains its
     corpus `WriteError` behaviour for direct callers).

3. **Explicit `ServerHost.SameOwner` seam without `'Principal: equality` (amending D15, D67, D70 and D71).**
   - `ServerHost<'Principal, 'Context>` gains `SameOwner: 'Principal -> 'Principal -> bool` (guarded against thrown
     exceptions via `ServerHost.OnFault`), and `Server.serveProfiles`, `Server.serveAll`, and `RpcAdapter` (`serve`,
     `mapProfiles`, `mapAsync`, `map`) drop the `'Principal: equality` constraint.
   - `ServerHost.defaultsWithSameOwner` accepts any `'Principal` (including `[<NoEquality>]` types) with an explicit
     predicate, `ServerHost.withSameOwner` replaces `SameOwner`, `ServerHost.structuralOwner` provides `(=)` for
     value-typed principals (used by `ServerHost.defaults`), and `ServerHost.ownerBy` projects principals to an
     equality-comparable key so per-request reference types such as `ClaimsPrincipal` match across requests by claim
     identity rather than `Object.Equals` reference equality.

4. **Server-abandonment `cancelled` stream termination, public `Server.serveAll`, and `JobMemory` hardening (amending D15, D66, D68, D70 and D71).**
   - `ServerHost` gains `ServerAbandon: CancellationToken` (`CancellationToken.None` by default, configured via
     `ServerHost.withServerAbandon`) and `StreamingReply` gains
     `BodyWithServerAbandon: CancellationToken -> (byte[] -> Async<bool>) -> Async<unit>` (with `StreamingReply.write`),
     linked using Fable-portable `CancellationToken.Register` alongside `StreamingReply.Body`. Caller disconnect
     (`Async.CancellationToken` or the writer returning `false`) continues to stop silently without writing an error
     frame, whereas server abandonment (host shutdown or a server deadline while the caller remains connected) cancels
     the in-flight stream producer or `JobStore.Wait` waiter without calling `OnFault`, writes a terminal
     `Frame.Failed CallError.Cancelled` (sections 12.6 and 13.5), closes the body cleanly, and leaves watched jobs
     running (section 13.6).
   - `BinaryServerAnswer` (`Reply of BinaryServerReply | Streaming of StreamingReply`) and `Server.serveAll` dispatch
     all five profiles (core JSON, binary CBOR on `call` routes, `$batch`, `stream`, `job` start, and `$watch`, keeping
     check-1 `404` on unknown routes and check-3 `415` on `application/cbor` to JSON-only profile routes), and
     `RpcAdapter` adds `writeBinaryAnswer` and routes `serve` / `map` / `mapAsync` directly through `Server.serveAll`.
   - `HeldJob` in `Jobs.fs` stores parked waiters in a `Dictionary<int, unit -> unit>` for $O(1)$ cancellation removal
     and isolates waiter and `releaseAll` callbacks with recursive `try ... finally` containment so a throwing callback
     neither skips subsequent waiters nor aborts `JobMemory` operations; `JobMemory<'Principal>` gains an optional
     `maxActive: int option` ceiling on concurrent non-terminal (`Queued` or `Running`) jobs (`5`-argument constructor,
     `JobMemory.storeWithMaxActive`, and `JobMemory.storeWithLimits`).

**Considered.**
- Adding a fifth `Forget` member to the `JobStore<'Principal>` record port for failed `Complete` cleanup: rejected —
  moving an unscheduled `Queued` record to terminal `JobState.Failed` through the existing conditional `Move` act keeps
  D70's four-act port unbroken for every witness, prevents any concurrent `Running` transition, and immediately releases
  `JobMemory`'s active-job slot into finished-job eviction.
- Using `CancellationTokenSource.CreateLinkedTokenSource` in `Server.fs`: rejected — `Fuaran.RPC.Server` compiles from
  source under Fable/Node (`fable/*.fs`), where `fable-library-js` provides `new CancellationTokenSource()` and
  `CancellationToken.Register` rather than `CreateLinkedTokenSource`.
- Keeping `'Principal: equality` on `Server.serveProfiles` while adding an optional `SameOwner`: rejected — reference
  types such as `ClaimsPrincipal` satisfy `'Principal: equality` via `Object.Equals`, which is the silent cross-request
  `$watch` `404` trap, and `[<NoEquality>]` principal wrappers could not use `serveProfiles` or `serveAll` at all.

## D74 — `Fuaran.RPC.AspNetCore` preserves Kestrel body limits under `Unbounded`, hardens raw-target and `X-Forwarded-Prefix` routing, defaults `ClaimsPrincipal` `$watch` ownership by authenticated claims, wires `ApplicationStopping` and `ILoggerFactory`, adds typed `401` challenges, and scopes root `"/"` routes by contract; D71 and D73 amended (2027-01-02, fuaran-core#1031)

**Decided.** `Fuaran.RPC.AspNetCore` (`src/Fuaran.RPC.AspNetCore/Adapter.fs`) and `Fuaran.RPC.Server`
(`src/Fuaran.RPC.Server/Server.fs`) close eight ASP.NET Core deployment, proxy-routing, authentication, shutdown,
diagnostics, and multi-table composition gaps on the open `0.4.0` draft slot:

1. **Kestrel body-limit preservation, `int64` bounded reads, pre-body fast-fail, and HTTP/1.1 `413` framing (amending D71).**
   - Under `BodyLimit.Unbounded`, `RpcAdapter` leaves `IHttpMaxRequestBodySizeFeature.MaxRequestBodySize` untouched so
     Kestrel's default 30 MB (or host-configured) body ceiling remains active against unbounded-memory DoS. If Kestrel
     enforces that limit with `BadHttpRequestException` (`413`), the adapter answers with the canonical `413`
     `LimitExceeded` JSON envelope and closes HTTP/1.x connections cleanly rather than answering `500`.
   - Under `BodyLimit.Bytes limit`, negative values clamp to `0` on both the adapter reader and the `ServerHost` handed
     to `Fuaran.RPC.Server`, cap arithmetic uses `int64` (`int64 (max 0 limit) + 1L`) so `Int32.MaxValue` never
     overflows or falls through to unbounded buffering, and Kestrel's raw transport throw is cleared only when
     `BodyLimit.Bytes` is active so section 5.6 checks 1 to 6 still run in order.
   - Before reading any request body byte, `RpcAdapter` verifies section 5.6 checks 1 to 5 (route registration, `POST`,
     `Content-Type`, `Accept`, and `Fuaran-Rpc-Schema` for the route's profile) and fast-fails `413` when
     `Request.ContentLength > Nullable(int64 effectiveLimit)` without allocating or reading from `Request.Body`.
   - Whenever `413` is returned with unread request body bytes (fast-failed `ContentLength`, capped chunked reads, or
     Kestrel `413`), `Response.Headers.Connection` is set to `"close"` on HTTP/1.x (omitted on HTTP/2 and HTTP/3) and
     the body is flushed so HTTP/1.1 keep-alive connections never desynchronise on subsequent requests.

2. **Query/fragment-stripped `rawRequestPath` and `X-Forwarded-Prefix` (`PathBase`) routing (amending D71).**
   - `rawRequestPath` strips `?` and `#` *before* scanning for `/` after `http://` or `https://` in absolute-form
     request targets, so query URLs such as `?next=https://a/b` or `#section/path` are never misread as path segments.
   - `RpcAdapter.tryRoute` strips segment-aligned suffixes of `Request.PathBase` from `IHttpRequestFeature.RawTarget`
     validated against `Request.Path`, supporting `UsePathBase` (where `RawTarget` includes `PathBase`), reverse-proxy
     `UseForwardedHeaders` (`X-Forwarded-Prefix`, where `PathBase` holds a proxy-stripped prefix absent from
     `RawTarget`), both combined, and root mounts where `X-Forwarded-Prefix` coincides with a contract name, while
     preserving exact raw case, percent-encoding, and trailing solidi.

3. **`ClaimsPrincipal` `$watch` ownership and typed `401` + `WWW-Authenticate` identification (amending D71 and D73).**
   - `RpcAdapter.claimsOwnerKey` and `RpcAdapter.sameClaimsOwner` compare authenticated `ClaimsPrincipal` identities by
     `(AuthenticationType, subject)` taking the first non-empty claim among `ClaimTypes.NameIdentifier`, `"sub"`,
     `ClaimTypes.Name`, and `ClaimsIdentity.Name`. Unauthenticated, anonymous, or claim-less principals never match —
     even when compared against themselves.
   - `RpcAdapter.map`, `mapAsync`, `mapProfiles`, `mapBinary`, `mapCore`, and `serve` automatically upgrade a
     `ServerHost<ClaimsPrincipal, _>` carrying reference-equality `SameOwner` (from `ServerHost.defaults` or
     `ServerHost.structuralOwner`) to `RpcAdapter.sameClaimsOwner` while leaving any custom `SameOwner` predicate
     untouched.
   - `IdentifyResult<'Principal>` (`Principal of 'Principal | Unauthenticated of message: string * challenge: string option | Refuse of error: CallError`)
     replaces `Result<'Principal, CallError>` as the return type of `RpcAdapter.mapAsync`'s `identify` function, letting
     hosts answer HTTP `401` with a canonical `Auth` rejection envelope and optional `WWW-Authenticate` challenge header
     (specification section 6.8), or refuse with any canonical `CallError` (sanitising forbidden
     `CallError.Decode(DecodeSubject.Reply, _)`).

4. **Graceful `ApplicationStopping` streaming, `Response.HasStarted` guards, `ILoggerFactory` diagnostics, and root `"/"` contract route scoping (amending D71 and D73).**
   - `RpcAdapter.writeStreamingReply` (and all streaming endpoints) resolves `IHostApplicationLifetime.ApplicationStopping`
     from `HttpContext.RequestServices` and invokes `StreamingReply.write` (`BodyWithServerAbandon`) so graceful host
     shutdown emits a terminal `Frame.Failed CallError.Cancelled` frame without invoking `ServerHost.OnFault`, closes
     the response cleanly without stalling Kestrel shutdown, and leaves watched jobs running.
   - Fallback error writes guard on `not context.Response.HasStarted`, calling `context.Abort()` instead of throwing
     `InvalidOperationException` on already-started responses; unhandled `identify`, response-write, and mid-stream
     frame-write exceptions log to ASP.NET Core's `ILoggerFactory` (category `"Fuaran.RPC.AspNetCore.RpcAdapter"`) when
     `RequestAborted` is not cancelled.
   - `Fuaran.RPC.Server` adds pure Fable-portable `Server.contracts` and `Server.routes` accessors over `ServerTable`.
     When `RpcAdapter.map*` is mounted at root `"/"`, it registers `/<Contract>/{**route}` per declared contract in the
     table (plus one root `/$batch` and `/$watch` registration per `IEndpointRouteBuilder` for profile-serving maps,
     returning a composite `IEndpointConventionBuilder`) instead of catch-all `/{**route}`, so multiple `RpcAdapter.map*`
     tables and sibling ASP.NET Core endpoints compose at `"/"` without `AmbiguousMatchException`.

**Considered.**
- Adding a second `RpcAdapter.mapIdentify` function beside `RpcAdapter.mapAsync`: rejected — `Fuaran.RPC.AspNetCore` is
  on the untagged `0.4.0` draft, and shipping two nearly identical async-identify entry points where one cannot return
  `401` + `WWW-Authenticate` would be avoidable day-one API debt; refining `mapAsync` to `IdentifyResult<'Principal>`
  parallels D65's `AdmissionResult<'Context>`.
- Registering duplicate `/$batch` and `/$watch` endpoints for every root-mounted `RpcAdapter.map` table: rejected —
  two tables mounted at `"/"` would throw `AmbiguousMatchException` on `/$batch` and `/$watch`; claiming root `/$batch`
  and `/$watch` once per `IEndpointRouteBuilder` keeps multi-table root mounts ambiguity-free (hosts needing shared
  cross-contract `$batch` or `$watch` register both contracts in one `ServerTable` via `Server.registerProfiles`, or
  mount each table under its own non-root prefix).
- Reading `ServerTable` fields via reflection from `Fuaran.RPC.AspNetCore`: rejected — `Server.contracts` and
  `Server.routes` are clean, pure, Fable-portable public accessors in `Fuaran.RPC.Server` with zero reflection fragility.

## D75 — `Fuaran.RPC.Program` propagates transitive data and `Choose` provenance taint, validates literals and directional optionality directly, accounts for `NeedsApproval`/`Choose` window counters and UTF-8 `PayloadBytes`, and reports consumed grant nonces and partial counters; D59 and D72 amended (2027-01-02, fuaran-core#1032)

**Decided.** `Fuaran.RPC.Program` (`Types.fs`, `Projection.fs`, `CoSigning.fs`, and `Execution.fs`) closes six
co-signing, type-checking, and policy-accounting gaps on the open `0.4.0` draft slot:

1. **Transitive dataflow-hole and `Choose`-condition provenance taint propagation (amending D59).**
   - Each step's effective `Fuaran.Policy` `ProgramAuthor` taint is computed as a closed `Set<EntityRef>` (rendered in
     canonical ordinal `(EntityType, Id)` order as `EntityRef list`) combining the method's own lowered `AnswerTrust`
     (`ForeignParty` for `Author.Party` or `AnswerTrust.Untrusted`, `Agent` for `AnswerTrust.Agent`, empty for
     `AnswerTrust.FirstParty`), the transitive taint sets of every `ValueExpr.Hole` consumed in its arguments, and the
     taint sets of every enclosing `PlanStep.Choose` condition hole.
   - `PlanAction.Invoke` and `RpcEffect` carry `ProgramAuthors: EntityRef list` (canonically encoded and decoded on
     `EffectWitness`), and `ProgramProjector.effectRegistry`, `PlanGate.evaluatePolicy`, and `ProgramExecutor` evaluate
     `Fuaran.Policy` across every tainting `EntityRef` via monotone `PolicyVerdict` conjunction (`Deny > NeedsApproval >
     Allow`) while advancing `WindowCounters` at most once per step.
   - Both preflight `verifyAtomicGrant` and runtime concrete grant presentation reject self-approval
     (`PlanRefusal.SelfApprovalRefused`) whenever the resolved approver matches `context.Principal` or any transitive
     `ForeignParty` or `Agent` taint author.

2. **Exact preflight `(IdlType, ArgumentConstraint)` literal validation and directional optionality subtyping (amending D59 and D72).**
   - Synthetic `sampleJsonForType` placeholder generation is removed. Every `ValueExpr.Literal` (during
     `PlanGate.validate` / `ProgramProjector.lowerPlanAction`) and every `CompensationValue.Literal` (during
     `ProgramProjector.projectWith`) is validated directly against `(arg.Type, arg.Constraint)` and canonical JSON
     renderability through `Fuaran.Core.Idl` `Decode.valueStrictDetailed` and `Encode.encodeNode`, supporting applied
     generic `TRecord` and `TUnion` types even when sibling arguments are holes or missing.
   - Hole and compensation path resolution preserves terminal optionality across both `Optionality.Optional` wire
     fields/parameters and applied `Option<T>` (`Some { value: T } | None`) tagged unions, enforcing directional
     subtyping (`T -> T`, `T -> Option<T>`, and `Option<T> -> Option<T>`, while statically refusing `Option<T> -> T`,
     optional boolean `Choose` condition holes, and bare omitted-member optional fields projected into required output
     slots) and performing matching runtime omission, `Some`/`None` wrapping, and `OmitDefault` restoration.

3. **`WindowCounters` simulation across `NeedsApproval` and `Choose`, plus Fable-portable UTF-8 `PayloadBytes` (amending D59).**
   - `PlanGate.evaluatePolicy` walks `plan.Steps` structurally rather than flattening `reachableInvocations`: simulated
     `WindowCounters` advance on both `Allow` and `NeedsApproval` leaves (simulating grant presentation against the
     step's `previewDigest` to run `Fuaran.Policy`'s exact window clauses), and mutually exclusive `PlanStep.Choose`
     arms evaluate from the same pre-branch counters and merge by pointwise maximum per `clauseId` (`Count`,
     `Quantity`, and `LastAt`).
   - All three `PayloadBytes` sites (`PlanGate.evaluatePolicy`, `ProgramExecutor`, and `ProgramProjector.effectRegistry`)
     count UTF-8 bytes via `Fuaran.Core.Hash.utf8ByteCount` (clamped to `Int32.MaxValue`) instead of UTF-16
     `String.Length`, giving identical zero-allocation byte counts on `.NET` and Fable / Node.

4. **Dynamic runtime grant verification and outcome reporting (amending D59).**
   - `PlanGate.evaluatePolicyWithSecondary` and `ProgramExecutor.executeWithSecondary` compose an optional tighten-only
     secondary `PolicyRequest -> PolicyVerdict` gate (skipped on hole-bearing steps during static preflight and
     evaluated on concrete hole-resolved arguments at runtime), with `evaluatePolicy` and `execute` delegating to them.
     When any runtime concrete step triggers `PolicyVerdict.NeedsApproval`, `ProgramExecutor` lazily verifies
     `context.Grant` through `verifyAtomicGrant` (or pauses cleanly as `PlanOutcome.NeedsApproval` when no grant was
     supplied and no `WritesHost` mutation has committed yet).
   - `PlanOutcome.NeedsApproval` now carries a `PausedPlan` record (`PlanDigest`, `PolicyHash`, `GatedSteps`,
     `Footprint`, `UpdatedCounters`, `ConsumedGrantNonce`), `SettledPlan` gains `ConsumedGrantNonce: string option`, and
     `FaultedPlan` gains `UpdatedCounters: Map<string, WindowCounter>` and `ConsumedGrantNonce: string option` so
     callers can retire single-use grant nonces against replay and persist partial counter updates even when a later
     step faults.

**Considered.**
- Collapsing step taint to a single `EntityRef option` (`AnswerTrust`): rejected — a step consuming holes from both an
  `Agent` and a `ForeignParty` (or two distinct `ForeignParty` principals) would overwrite one author with the other,
  allowing a looser `PrincipalCeiling` or a self-approving upstream party to slip past a stricter taint source; a
  `Set<EntityRef>` powerset lattice preserves every taint source without double-incrementing `WindowCounters`.
- Calling `System.Text.Encoding.UTF8.GetByteCount`: rejected — `System.Text.Encoding` is not available in Fable 5,
  whereas `Fuaran.Core.Hash.utf8ByteCount` is already in the restore graph, runs identically on `.NET` and Fable / Node,
  allocates no byte array, and matches `Encoding.UTF8.GetByteCount` byte for byte.
- Widening `PlanExecutionContext` with a required `SecondaryGate` field: rejected — keeping `PlanExecutionContext`
  unchanged and adding `PlanGate.evaluatePolicyWithSecondary` and `ProgramExecutor.executeWithSecondary` preserves
  source compatibility for callers constructing `PlanExecutionContext` with primary `PolicyDocument` evaluation alone.

## D76 — `Fuaran.RPC.Program` makes `runBoundedParallel` and `RpcInvoker` fault- and cancellation-total, records committed `WritesHost` steps prior to compensation preparation, exposes `ProgramProjector.encodePlan`/`decodePlan`, and makes `CaseTag` disambiguation and `HardenPolicy` merging order-independent; D59 and D75 amended (2027-01-02, fuaran-core#1033)

**Decided.** `Fuaran.RPC.Program` (`Types.fs`, `Projection.fs`, and `Execution.fs`) closes four execution and
projection reliability gaps on the open `0.4.0` draft slot without breaking callers of D75:

1. **Fault- and cancellation-total `runBoundedParallel` and guarded `RpcInvoker` (amending D59).**
   - `ProgramExecutor`'s bounded parallel fan-out (`runBoundedParallel`) replaces `Async.StartImmediate` with
     `Async.StartWithContinuations` (handling `ok`, `exn`, and `OperationCanceledException` paths uniformly under one
     locked `settled` completion latch without recursion stack growth) plus `CancellationToken.Register` wakeup
     disposed on every settlement path, so throwing or cancelled parallel branches never hang on `.NET` or Fable /
     Node.
   - `RpcInvoker.guardCall` wraps `RpcInvoker.ofHandlers` and all three `ProgramExecutor` invocation sites
     (`executeSingleCall`, `ParallelReads`, and `runCompensations`), converting synchronous and asynchronous `RpcInvoker`
     throws into typed `CallError.Rejected(Category.System, ...)` (`FaultedPlan` or failed `CompensationReceipt`,
     preserving remaining reverse-order compensations), converting internal branch cancellations into
     `CallError.Cancelled`, and propagating ambient `Async.CancellationToken` cancellations immediately via `ccont`.

2. **Pre-compensation `ExecutedSteps` audit recording for committed `WritesHost` calls (amending D59 and D75).**
   - In `executeSingleCall`, as soon as a `WritesHost` wire invocation settles `Ok replyOpt`, `inv.StepId` is appended
     to `ExecutedSteps` alongside `HasCommittedMutation = true` and updated `WindowCounters` strictly before
     `decodeValidatedReply` and `prepareCompensation` run, so any `ArgumentBindingFailed` or reply-decode fault after
     a committed host mutation accurately reports the committed step in `FaultedPlan.ExecutedSteps` while earlier
     committed `WritesHost` steps compensate in reverse order (and successful steps are recorded once without
     duplication).

3. **Public canonical `CheckedPlanIdl` plan encoder and total decoder (`ProgramProjector.encodePlan` / `decodePlan`, amending D59).**
   - `Types.fs` adds `PlanDecodeError` (`InvalidJson`, `InvalidStructure`, `UnknownCallTag`, `UnknownArgument`).
   - `ProgramProjector` exposes `encodePlanJson`, `encodePlan`, `decodePlanJson`, and `decodePlan` over
     `ContractVocabulary`, serialising and decoding `RpcPlan` in the exact `CheckedPlanIdl` schema (`RpcPlan`,
     `RpcPlanStep`, `RpcInvocationNode`, `RpcCall`, `RpcOutputBinding`, `RpcHoleOrLiteral`) validated by
     `Fuaran.Core.Idl.Decode.valueStrictDetailed`, while leaving internal `PlanSchema.encodePlan` unchanged so
     `PlanGate.planDigest` bytes stay invariant. Workflows paused with `PlanOutcome.NeedsApproval` can persist the
     canonical plan JSON and reconstruct the identical `RpcPlan` and `PlanDigest` in another process.

4. **Iterative `CaseTag` disambiguation and commutative, associative `HardenPolicy` merging (amending D59).**
   - `ProgramProjector.projectWith` assigns `RpcCall` `CaseTag`s iteratively to a fixed point over ordinally sorted
     descriptors (preserving `<Contract>_<MethodId>` for non-colliding methods, length-prefixed disambiguation on round
     1, and deterministic ordinal suffixes on subsequent collision rounds) so chained collisions never produce
     duplicate union tags.
   - `ProgramProjector.mergeHardenPolicy` merges `Fuaran.Core.Idl.HardenPolicy` declarations commutatively,
     associatively, and idempotently (empty `""` string fields as identity, distinct non-empty string fields or
     conflicting `(union, case)` `TransparentUnions` entries refused deterministically via
     `ProjectionFault.ConflictingTypeDeclaration`, and compatible `TransparentUnions` unioned in ordinal order).
     `projectWith` orders input documents by `ContractDocument.Identity`, folds `mergeHardenPolicy` across all
     documents instead of taking `documents.Head.Declaration.Harden`, and sorts merged `Defaults` ordinally so
     projection is invariant to input document order.

**Considered.**
- Reusing internal `PlanSchema.encodePlan` (`{"method", "arguments"}`) as `ProgramProjector.encodePlan` instead of the
  `CheckedPlanIdl` (`{"stepId", "call": {"$type": "<CaseTag>", ...}}`) schema: rejected — `CheckedPlanIdl` is the
  public constrained-decoding grammar `ContractVocabulary` already emits, so encoding and decoding against
  `CheckedPlanIdl` directly serves both constrained LLM decoding and cross-process `NeedsApproval` persistence while
  keeping `PlanGate.planDigest` byte-identical.
- Widening `ProjectionFault` with a new `ConflictingHardenPolicy` union case: rejected — `HardenPolicy` fields name
  IDL kind/union declarations, and reporting conflicts through existing `ProjectionFault.ConflictingTypeDeclaration`
  preserves strict additive compatibility for exhaustive matches on `ProjectionFault`.

## D77 — `Fuaran.RPC.Client` supports per-call dynamic headers with reserved-header protection, links ambient `Async.CancellationToken` into retry waits, guarantees stream `Abandon` cleanup on non-200 and abnormal exits, and bounds non-200 stream error draining by `MaxFrameBytes`; D14 and D69 amended (2027-01-02, fuaran-core#1034)

**Decided.** `Fuaran.RPC.Client` (`src/Fuaran.RPC.Client/Client.fs`) closes four operational and resource-safety gaps
on the open `0.4.0` draft slot without raising the `Fuaran.Transport` pin or adding any new dependency:

1. **Dynamic per-call headers and reserved-header protection (`Client.HeaderProvider`, `Client.withHeaderProvider`, `Client.withDynamicHeaders`, amending D14 and D69).**
   - `Client` gains `HeaderProvider: (unit -> Async<(string * string) list>) option` (`None` in `Client.create`),
     configured with `Client.withHeaderProvider : (unit -> Async<(string * string) list>) -> Client -> Client` and
     synchronous convenience `Client.withDynamicHeaders : (unit -> (string * string) list) -> Client -> Client`.
   - `HeaderProvider` is invoked once per logical request across `Client.send`, `Client.sendBinary` (including `415`
     fallback to JSON), `Client.sendBatch` (skipped when all items are refused unsent), `Client.startJob` (skipped on
     malformed key refusal), `Client.stream` (skipped when already stopped), and `Client.watch` (skipped on invalid
     handle or when already stopped). Provider exceptions settle as `CallError.Transport` (or `CallError.Cancelled`
     under cancellation) without crashing the caller.
   - Static `client.Headers` and dynamic provider headers are merged and normalized before framing: case-insensitive
     deduplication lets later (dynamic) entries override earlier (static) ones; any `traceparent` header is validated
     through `Trace.tryRead` (emitting canonical `"traceparent"` once when valid, and dropping malformed values while
     clearing any prior `traceparent` they attempted to replace so stale trace ids never leak); and protocol-owned
     headers (`Content-Type`, `Accept`, `Fuaran-Rpc-Schema`, and every `Fuaran-Rpc-*` reserved by specification
     section 9) are stripped so caller headers can never override or duplicate wire headers.
   - `Fuaran-Rpc-Idempotency-Key` is stripped from caller headers on `$batch`, `stream`, `$watch`, `startJob`, and
     `sendBatch`'s alone-item sends (where the protocol or explicit `key: string option` parameter owns the header),
     preventing stale-key leakage and duplication, while direct unary `Client.request` / `Client.binaryRequest`
     (used by `Client.send`, `Client.sendBinary`, and `Fuaran.RPC.MVU.BatchSender.singlyWith`, which take no `key`
     parameter) admit at most one case-insensitively deduplicated `Fuaran-Rpc-Idempotency-Key`.

2. **Ambient `Async.CancellationToken` linking in retry execution (amending D14).**
   - `Client.create`'s default `RetryHost.Sleep` observes `Async.CancellationToken` directly so cancelling the caller's
     workflow cancels the underlying `Async.Sleep` timer immediately on both `.NET` and Fable / Node (preventing
     dangling backoff timers from holding event loops alive).
   - `Client.attempt` and `Client.sendBinary` wrap `client.Retry` with ambient cancellation linking: `IsCancelled`
     checks `ambientCt.IsCancellationRequested || host.IsCancelled()`, and `Sleep` runs `host.Sleep wait` under
     `ambientCt` with an `IDisposable`-cleaned `ambientCt.Register` wakeup so cancelling the caller's
     `CancellationToken` aborts any in-flight retry backoff wait immediately across both `RetryHost.system` and custom
     `RetryHost` implementations while preserving `host.IsCancelled` -> `Error CallError.Cancelled` behaviour when the
     ambient token is not cancelled.

3. **Total stream `Abandon` lifecycle and `MaxFrameBytes`-bounded error draining (amending D14).**
   - `Client.readStreamWithMaxBytes` registers an idempotent `abandonOnce` callback with `stop.Attach` before
     branching on `response.StatusCode`, and invokes `abandonOnce ()` in `finally` whenever the stream did not complete
     a normal `200 application/json-seq` read to EOF. Non-200 responses, wrong media types, limit violations, caller
     stops, throwing `response.Next()` calls, and throwing `deliver` callbacks all guarantee `response.Abandon()` runs
     exactly once while normal `200 application/json-seq` completion leaves the stream un-abandoned.
   - `Client.drained` bounds non-200 stream error-body buffering by `maxFrameBytes` (`Stream.DefaultMaxFrameBytes` =
     4 MB by default, or `client.MaxFrameBytes`), checks `stop.IsStopped` before and after each chunk, catches
     `response.Next()` exceptions as `CallError.Transport(_, knownStatus)`, and refuses oversized error bodies without
     pulling further chunks as `CallError.Decode(DecodeSubject.Reply, [ DecodeCode.LimitExceeded ])` while `finally`
     abandons the response.

**Considered.**
- Stripping `Fuaran-Rpc-Idempotency-Key` unconditionally on `Client.request` and `Client.binaryRequest`: rejected —
  `Client.send` and `Client.sendBinary` take no `key: string option` parameter, and `Fuaran.RPC.MVU.BatchSender.singlyWith`
  plus existing unary replay callers supply single-call keys via `client.Headers`; stripping `Fuaran-Rpc-Idempotency-Key`
  on `$batch`, `stream`, `$watch`, `startJob`, and `sendBatch`'s alone sends while deduplicating it on direct unary
  calls preserves existing callers and guarantees zero duplicate or overridden protocol headers across all profiles.
- Linking only `RetryHost.system`'s internal `CancellationToken`: rejected — `Fuaran.Transport.RetryHost` is a record
  of functions (`Clock`, `Sleep`, `Jitter`, `IsCancelled`) with no exposed `CancellationToken` field; wrapping
  `RetryHost` with `Async.CancellationToken` works uniformly across `Client.create`, `RetryHost.system`, and custom
  virtual retry hosts on `.NET` and Fable / Node without changing `Fuaran.Transport`.
- Calling `response.Abandon()` unconditionally in `finally` including after normal `200` EOF: rejected — normal
  end-of-stream completion already closed the body cleanly and existing conformance tests assert `Abandon` is not
  called on clean EOF; gating `finally` on `not completedNormally` guarantees cleanup on every non-200, stopped,
  oversized, or throwing path while preserving clean EOF semantics.
