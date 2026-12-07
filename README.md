# Fuaran.RPC

Typed invocation for the Fuaran stack: a contract declared once as data and projected, by generation, to a client,
a server dispatch table and the evidence that ties them together. The protocol is defined by the Fuaran.RPC
specification and its conformance corpus, which live in a repository of their own:
[fuaran-rpc-specification](https://github.com/Fuaran-Core/fuaran-rpc-specification).

Apache-2.0. See `LICENSE` and `NOTICE`.

## The packages

**`Fuaran.RPC`** is the contract runtime the rest builds on. It is pure types and codecs, over `Fuaran.Core.Wire` and
`Fuaran.Core.Idl`, and runs on .NET and under Fable:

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

## Building and testing

`pwsh ./run.ps1` runs every check: tool restore, the publication-boundary sweep, the corpus, a Fantomas check, the
build, the package and its suite on .NET, and the suite under Fable on Node. It needs PowerShell 7, git, the .NET SDK
`global.json` pins, Node 22 or later, and a checkout of the specification at the commit `Directory.Build.props` pins
in `<FuaranRpcSpecificationCommit>`:

```
git clone https://github.com/Fuaran-Core/fuaran-rpc-specification ../Fuaran-RPC-Specification
git -C ../Fuaran-RPC-Specification checkout <the pinned commit>
```

or anywhere else, named by the `FUARAN_RPC_SPEC` variable. The suite runs every vector of the core profile for the
caller and the server roles, and fails when the corpus is absent: it never skips.

`STABILITY.md` records each version and how a change moves it; `DECISIONS.md` records the design decisions.
