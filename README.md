# Fuaran.RPC

Typed invocation for the Fuaran stack: a contract declared once as data and projected, by generation, to a client,
a server dispatch table and the evidence that ties them together. The protocol is defined by the Fuaran.RPC
specification and its conformance corpus, which live in a repository of their own:
[fuaran-rpc-specification](https://github.com/Fuaran-Core/fuaran-rpc-specification).

Apache-2.0. See `LICENSE` and `NOTICE`.

## The packages

**`Fuaran.RPC`** is the contract runtime the rest builds on. It is pure types and codecs, over `Fuaran.Core.Wire`,
`Fuaran.Core.Idl` and `Fuaran.Core.Function`, and runs on .NET and under Fable:

- `CallError`, the one error a call ends in: `Refused`, `Decode`, `Rejected`, `Transport`, `VersionUnsupported`,
  `Cancelled` and `Declined`. A reply is `Result<'T, CallError>`; `CallError.ofReply` takes the error out of a reply of
  any result type, and `CallError.defaultStatus` is the status a server sends it with.
- `Envelope`: the error envelope, read by the specification's rules and written in canonical text.
- `Request` and `Reply`: the arguments document of a call and its result, read and written at the method's declared
  types.
- `Negotiation`: the `Fuaran-Rpc-Schema` header, what a server answers a version it does not serve, and what a caller
  sends.
- `ContractDocument` and `MethodDescriptor`: a contract document read at run time, with its canonical text, its
  identity and a descriptor per method.
- The binding seam generated code is written against, and a client and a server are built over: `MethodBinding` (a
  method bound to host types), `Call` (one call as a caller holds it before it is sent), `DispatchEntry` and
  `ReadCall` (what a server's table holds for a method, and a call it has read and not yet run), and
  `MethodRegistration` (a method in `Fuaran.Core.Function`'s capability registry, with the authority it declares).
  They are values and pure functions: nothing here sends or serves.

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
| `Contract.fs` | The document's canonical text and identity; per method a `MethodBinding`; per method of shape `call` a client proxy member (`<Contract>.Calls.<method>`, answering a `Call`) and a slot in the record a host implements (`<Contract>.Server`), with `<Contract>.entries` building the dispatch entries from it; and `<Contract>.registrations`, every method's registration in the capability registry, carrying the declared result, the effect class and the declared authority. |
| `client.ts`, `codec.js`, `codec.d.ts` | A TypeScript client: the types of each method's arguments and result, a member per method of shape `call` that builds the call, and `send`, which sends one through an HTTP function the caller supplies. |
| `contract.json`, `capabilities.json`, `schema.json`, `arguments.schema.json` | The evidence as documents: the canonical text whose SHA-256 is the contract identity, the capability each method projects to, and the JSON Schema of the declarations and of each method's arguments. |
| `<Namespace>.Model.fst`, `<Namespace>.ModelProofs.fst` | The F* model of each method's arguments and result and the round-trip theorems over it, as `Fuaran.Core.Idl.Codegen` emits them. Checking them needs the proof kit of `Fuaran.Core`; this repository's gate holds their text and does not run a prover. |
| `manifest.json` | Which document, which files, which methods are callable, and which kinds the F* model covers and which it refuses, with the reason. |

The generated F# compiles on .NET and under Fable. A reply is `Result<'Result, CallError>`, one level deep: a
method whose own answer is "a value, or my own error" answers `CallError.Declined`.

- **A method that declares no authority is refused**, by the name `NoAuthority`, and no file is written. Every
  refusal has a name (`Refusal.name`): `NoAuthority`, `Document`, `Namespace`, `NameTaken`, `UnsupportedType`,
  `Emitter`, `EmitterShape`.
- **A method of shape `stream` or `job` is bound and registered, and nothing more.** It gets its types, its
  `MethodBinding` and its registration; it gets no client proxy member and no dispatch entry in either language,
  because how such a method travels is not part of the specification's core profile.
- **Two spellings of one document generate the same bytes**: what is written is a function of the contract identity.
- **The TypeScript client is not a conformance claim.** It writes arguments in canonical text and reads results at
  their declared types through the codec `Fuaran.Core.Idl.Codegen` emits, and it is more lenient than the
  specification in what it reads: a member a result's type does not declare is ignored where section 3.5 refuses it,
  and `JSON.parse` reads a repeated member and an integer past 2^53. The generated file says so where it happens.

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

**`Fuaran.RPC.Server`** is the server core, with no web framework in it. A table is built from dispatch entries,
and refuses a method that declares no authority, a method that is not a call and a duplicate route; `Server.serve`
takes a request as data and answers a reply as data, running the specification's checks in their order (the route,
the HTTP method, the media types, the schema version, the body's size, the arguments, then the host's admission and
the method). A route the table does not hold is refused by name. What the core does not decide, the host supplies
through `ServerHost`: the largest body it reads, and the admission of each call, where the authority the method
declares, policy and rate limits are judged:

```fsharp
let table = Server.register (Shop.Contracts.Catalogue.entries implementation) |> Result.defaultWith (failwithf "%A")
let host = { MaxBodyBytes = Some 65536; Admit = fun principal admission -> admit principal admission }
let! reply = Server.serve host table principal { Method = "POST"; Route = route; Headers = headers; Body = bytes }
```

The host's HTTP adapter turns its framework's request into a `ServerRequest` (the route below where the methods are
mounted, header values with the white space around them removed) and writes the `ServerReply` back. Both packages
run on .NET and under Fable.

### The goldens

`tests/goldens/inventory.contract.json` is a small contract with a call, a stream and a job, a read policy, an
idempotent write and a method that declines. `tests/goldens/inventory/` holds what the generator writes for it. The
gate holds those files to a fresh generation byte for byte, compiles the golden F# into the generator's suite on
.NET and under Fable, and type-checks and runs the golden TypeScript client. After a change to the generator or to
the sample contract, regenerate them with the one command:

```
dotnet run --project src/Fuaran.RPC.Generator -- generate --contract tests/goldens/inventory.contract.json --namespace Sample.Stock --out tests/goldens/inventory
```

## Building and testing

`pwsh ./run.ps1` runs every check, in nine stages: tool restore, the publication-boundary sweep, the corpus, a
Fantomas check, the build, the package and its suite on .NET, the suite under Fable on Node, the generator (the
goldens held to a fresh generation, the tool packed, its suite on .NET, the golden F# under Fable, and the golden
TypeScript client type-checked and run), and the conformance stage (the client and the server core packed, each run
against every corpus vector of its role, each on its own, and the two against each other in process, on .NET and
under Fable). It needs PowerShell 7, git, the .NET SDK `global.json` pins, Node 22 or
later with npm, and a checkout of the specification at the commit `Directory.Build.props` pins in
`<FuaranRpcSpecificationCommit>`:

```
git clone https://github.com/Fuaran-Core/fuaran-rpc-specification ../Fuaran-RPC-Specification
git -C ../Fuaran-RPC-Specification checkout <the pinned commit>
```

or anywhere else, named by the `FUARAN_RPC_SPEC` variable. The suites run every vector of the core profile for the
caller and the server roles, through the runtime and through the client and the server core, and fail when the corpus
is absent: they never skip. The generator stage installs one
npm package, the TypeScript compiler, at the version and integrity hash
`tests/Fuaran.RPC.Generator.Tests/ts/package-lock.json` records; that install is the stage's only use of the network.

`STABILITY.md` records each version and how a change moves it; `DECISIONS.md` records the design decisions.
