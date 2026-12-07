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
