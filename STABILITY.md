# Stability

The version record of `Fuaran.RPC`. The package ships at the one `<Version>` in `Directory.Build.props`. Newest first.

## How a change moves the version

The public surface is every public type and module of the package: `RefusalReason`, `DecodeSubject`, `Category`,
`CallError` (the type and the module), `Envelope`, `Negotiation`, `DocumentFault`, `ContractDocument` (the type and
the module), `MethodDescriptor` (the type and the module), `Arguments`, `Request`, `Reply`.

- **A new case of a closed union** (`CallError`, `RefusalReason`, `DecodeSubject`, `Category`, `DocumentFault`) breaks
  every exhaustive match over it, and **a new field of a record** (`ContractDocument`, `MethodDescriptor`) breaks every
  construction of it. Both are breaking, though both are additions, and move the minor version while this repository
  is on 0.x.
- **A change to what a reader accepts or refuses, or to the text a writer writes,** changes the wire: breaking, and
  recorded in `DECISIONS.md` beside the specification version it follows.
- **A move of the specification pin** (`<FuaranRpcSpecificationCommit>`) is the version's class of the specification
  change it adopts.
- **A new function beside the existing ones** is additive.

A draft slot (untagged, unpublished) carries an additive change without moving its number; a change of a higher class
than the slot already holds advances it.

## 0.1.0 — draft

The first version, cut by fuaran-core#771, against the Fuaran.RPC specification 0.1.0 at the pinned commit. Untagged
and unpublished: no release is requested by this change. It holds:

- `CallError`, the one error a call ends in, with its seven cases, `CallError.ofReply` and `CallError.defaultStatus`
  (DECISIONS D2).
- `Envelope.toJson`, `.ofJson`, `.read` and `.write`: the error envelope of the core profile (D2, D5).
- `Request.ofJson`, `.read`, `.write` and `Reply.ofJson`, `.read`, `.write`: the arguments document and the reply,
  read and written at a method's declared types (D4, D5).
- `Negotiation.Header`, `.version`, `.serve`, `.first` and `.choose`: version negotiation.
- `ContractDocument.read`, `.contractIdentity`, `.methods`, `.tryMethod` and `MethodDescriptor.name`, `.route`: the
  contract document a host reads at run time, with its canonical text and identity (D6).

Dependencies: FSharp.Core, `Fuaran.Core.Wire`, `Fuaran.Core.Idl` and `Fuaran.Core.Text` (D1).
