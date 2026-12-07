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
