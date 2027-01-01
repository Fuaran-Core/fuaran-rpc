# What a page pays for typed calls

A measurement of what typed RPC calls add to a Fable browser bundle — in bytes (raw, gzip and brotli) and in
module-load startup CPU time — and where every large entry comes from. Measured on 2027-01-01 at this repository's
HEAD (`0.4.0` draft slot, after `v0.3.0`; `fuaran-core#820`).

The measured browser pages, counterfactual probes and synthetic 60-contract / 350-method startup benchmark were
written for this measurement and are not part of any package here. This page describes them closely enough to build
and run them again.

## The result

### Bundle size

| Leg | What the page calls | esbuild raw | esbuild gzip | esbuild brotli | Vite raw | Vite gzip | Vite brotli |
|---|---|---:|---:|---:|---:|---:|---:|
| (1) Raw `fetch` | Hand-written `fetch` + `JSON.stringify`/`JSON.parse` | 9,002 B (8.8 kB) | 3,255 B (3.2 kB) | 2,967 B (2.9 kB) | 11,493 B (11.2 kB) | 3,533 B (3.5 kB) | 3,171 B (3.1 kB) |
| (2) Typed client | Generated `Inventory` contract + `Fuaran.RPC.Client` (`Client.send`) + `Fuaran.Transport` | 328,205 B (320.5 kB) | 98,503 B (96.2 kB) | 82,979 B (81.0 kB) | 422,269 B (412.4 kB) | 103,764 B (101.3 kB) | 84,010 B (82.0 kB) |
| (3) With performer | Leg (2) + `Fuaran.RPC.MVU` + generated `Effects.fs` + `Fuaran.MVU` | 381,983 B (373.0 kB) | 115,188 B (112.5 kB) | 96,619 B (94.4 kB) | 490,799 B (479.3 kB) | 121,111 B (118.3 kB) | 97,765 B (95.5 kB) |
| (4) + Binary profile | Leg (2) switched to `Client.sendBinary` (`HttpTransport.ofSendBytes`) | 331,772 B (324.0 kB) | 99,349 B (97.0 kB) | 83,615 B (81.7 kB) | 426,974 B (417.0 kB) | 104,597 B (102.1 kB) | 84,619 B (82.6 kB) |
| (5) + Stream profile | Leg (2) + `Client.stream` on `Inventory.Calls.watch` | 335,705 B (327.8 kB) | 100,461 B (98.1 kB) | 84,493 B (82.5 kB) | 431,941 B (421.8 kB) | 105,738 B (103.3 kB) | 85,538 B (83.5 kB) |
| (6) `Fuaran.MVU` only | Minimal `Fuaran.MVU` runtime + raw `fetch` (no `Fuaran.RPC`) | 128,458 B (125.4 kB) | 38,496 B (37.6 kB) | 33,747 B (33.0 kB) | 168,356 B (164.4 kB) | 40,973 B (40.0 kB) | 35,331 B (34.5 kB) |

Key deltas (esbuild 0.28.2 minified ESM; Vite 8.4.6 shows the same ratios compressed, with ~28% larger raw output
because Vite keeps more uninlined module scaffolding that compresses away):

- **Raw `fetch` -> Typed client ((2) − (1)):** **+319.2 kB raw** (+95.2 kB gzip, +80.0 kB brotli).
- **Existing `Fuaran.MVU` page -> Typed calls + performer ((3) − (6)):** **+253.5 kB raw** (+76.7 kB gzip, +62.9 kB
  brotli). A page already running `Fuaran.MVU` has already paid for `fable-library-js` (57.4 kB), `Fuaran.Core.Wire`
  (19.8 kB), `Fuaran.Core.Function` (14.5 kB), `Fuaran.Core.Text` (6.6 kB) and `Fuaran.MVU` (20.5 kB).
- **Typed client -> + Performer ((3) − (2)):** **+53.8 kB raw** (+16.7 kB gzip, +13.6 kB brotli), of which 24.7 kB is
  `Fuaran.MVU` + `Fuaran.MVU.Kernel` + `Fuaran.Core.AiSurface` + `Fuaran.Core.Ops`, and **29.1 kB** is
  `Fuaran.RPC.MVU` (7.6 kB), generated `Effects.fs` (3.0 kB), batch/profile client code (7.8 kB) and supporting
  library helpers.
- **Typed client -> + Binary profile ((4) − (2)):** **+3.6 kB raw** (+0.8 kB gzip, +0.6 kB brotli). This delta is
  artificially small today because generated `Contract.fs` eagerly binds `Inventory.Binary.*` at module load, which
  already pulls the 14.4 kB `Cbor.fs` module into leg (2) even though leg (2) never calls `Client.sendBinary`. Once
  `Binary` is lazy or split out, the true marginal cost of opting into binary calls is **~18.0 kB raw**.
- **Typed client -> + Stream profile ((5) − (2)):** **+7.5 kB raw** (+2.0 kB gzip, +1.5 kB brotli). Streaming is
  already pay-for-play: `Profiles.fs`'s `Stream` reader (+3.0 kB) and `Client.stream` (+2.8 kB) stay out of leg (2)
  until called.

**The central finding on bytes:** roughly **76% (~244 kB raw / ~72 kB gzip / ~60 kB brotli)** of the 319.2 kB
typed-call growth is **carried overhead** that a calling browser page does not need at run time. A counterfactual
probe built over `Fuaran.Transport` + `Fuaran.Core.Wire` + generated `Types.fs`/`Codec.fs` (without `Fuaran.Core.Idl`,
`ContractDocument.read`, `Cbor.fs` or `Fuaran.Core.Function`) bundles to **79.0 kB raw** (24.5 kB gzip, 21.5 kB
brotli) — roughly **84 kB raw (~26 kB gzip)** once `Envelope`, `Negotiation`, `CallError` and `Client.send` are added.

### Module-load startup CPU cost (`[RPC-P2.4]`)

Measured under Node 25.9.0 (V8) on bundled ESM of generated `Contract.js` for the 1-contract / 7-method golden
`Inventory` contract (4,538 B canonical JSON) and a synthetic 60-contract / 350-method document (114,187 B canonical
JSON):

| Measurement | 1 contract / 7 methods (`Inventory`) | 60 contracts / 350 methods (synthetic) |
|---|---:|---:|
| **Cold `import(Contract.js)`** (fresh Node process, median of 9) | **91.6 ms** (IQR 88.9..93.0) | **2,470.4 ms** (IQR 2,408.4..2,489.0) |
| `ContractDocument.read` (warm median / cold 1st call) | 6.53 ms / 51.51 ms | 103.83 ms / 260.18 ms |
| — of which pure-F# `Hash.sha256Hex` (warm / cold) | 0.96 ms / 3.60 ms | 23.56 ms / 23.98 ms |
| `M` × `Declaration.find` via current `tryMethod` ($O(M^2 \log M)$, warm / cold) | 0.03 ms / 0.19 ms | 23.85 ms / 29.25 ms |
| Pre-indexed `Map` build + `M` × `Map.tryFind` ($O(M \log M)$, warm / cold) | 0.02 ms / 0.49 ms | 0.40 ms / 2.68 ms |
| Eager `registrations` (`M` × `MethodRegistration.ofMethod` -> `Declare.check`) | — | **~1,835 ms (74.3% of cold CPU samples)** |

**The central finding on startup:** in addition to `ContractDocument.read` (104 ms warm / 260 ms cold, of which
pure-F# SHA-256 is 24 ms) and `Declaration.find`'s per-call re-sorting (23.9 ms warm / 29.3 ms cold, cut **60×** to
0.40 ms warm by a pre-indexed `Map`), cold import of a 60-contract / 350-method `Contract.js` takes **2.47 seconds**
on a desktop CPU because generated `<Contract>.registrations` is an eager top-level `let` binding calling
`MethodRegistration.ofMethod` 350 times, and `MethodRegistration.ofMethod` (`src/Fuaran.RPC/Binding.fs`) calls
`Declare.check d.Document.Declaration` over the **entire** document on every method. A calling browser page never
uses `registrations`, yet pays ~1.8 s of cold module-load CPU for it on a 350-method document.

---

## Attribution (Leg 2: typed client)

From esbuild 0.28.2's `--metafile` (`outputs[bundle].inputs[module].bytesInOutput`). The sum of all input modules
is **328,186 B** against the **328,205 B** final minified file (**19 B** of bundler glue — 99.99% attributed).

### By package

| Package | Leg (1) Raw `fetch` | Leg (2) Typed client | Delta (2 − 1) | Share of Leg (2) | Classification |
|---|---:|---:|---:|---:|---|
| `Fuaran.Core.Idl` 0.48.0 | 0 B | 128,996 B (126.0 kB) | +128,996 B | 39.3% | **Carried** (document validator/parser + runtime dynamic codec) |
| `fable-library-js` 5.0.0 | 8,183 B | 85,389 B (83.4 kB) | +77,206 B | 26.0% | **Mixed** (~40 kB needed by Wire/Transport/Codec; ~37 kB carried by Idl/Hash/Unicode) |
| `Fuaran.RPC` (0.4.0 draft) | 0 B | 33,815 B (33.0 kB) | +33,815 B | 10.3% | **Mixed** (~11.2 kB needed; 14.4 kB `Cbor.js` + 8.2 kB `ContractDocument.js` carried) |
| `Fuaran.Core.Wire` 0.48.0 | 0 B | 32,208 B (31.5 kB) | +32,208 B | 9.8% | **Mixed** (~25.3 kB needed for `Json`/canonical writer/`Decoder`; 6.9 kB `Codec.fs` carried by `Artifact.fs`) |
| Generated (`Types`, `Codec`, `Contract`) | 0 B | 16,839 B (16.4 kB) | +16,839 B | 5.1% | **Mixed** (~3.3 kB needed for `Inventory.get`; ~13.5 kB carried by eager bindings of unused methods & server codecs) |
| `Fuaran.Core.Function` 0.48.0 | 0 B | 12,495 B (12.2 kB) | +12,495 B | 3.8% | **Carried** (capability registry types retained by eager `Inventory.registrations`) |
| `Fuaran.Core.Text` 0.48.0 | 0 B | 9,441 B (9.2 kB) | +9,441 B | 2.9% | **Mixed** (2.9 kB `JsonSyntax` needed; 4.6 kB `Hash.fs` SHA-256 carried by `ContractDocument.read`) |
| `Fuaran.Transport` 0.2.1 | 0 B | 5,493 B (5.4 kB) | +5,493 B | 1.7% | **Needed** (`Http`, `RetryDecision`, `RetryLoop`) |
| `Fuaran.RPC.Client` (0.4.0 draft) | 0 B | 2,228 B (2.2 kB) | +2,228 B | 0.7% | **Needed** (`Client.send`, `Client.create`, classification, negotiation) |
| `Fuaran.Core.OpStream` 0.48.0 | 0 B | 711 B (0.7 kB) | +711 B | 0.2% | **Carried** (pulled transitively by `Fuaran.Core.Idl` / `Function`) |
| Page (`App.fs`) + glue | 819 B | 590 B (0.6 kB) | −229 B | 0.2% | **Needed** |
| **Total** | **9,002 B** | **328,205 B** | **+319,203 B** | **100.0%** | |

### Largest modules in Leg (2) and what retains each one

Every module contributing ≥ 2.0 kB to Leg (2), ordered largest first, with the shortest import path from `App.js` in
esbuild's metafile:

| Bytes | Package | Module | Status | What keeps it in the page |
|---:|---|---|---|---|
| 38,637 B | `Fuaran.Core.Idl` | `Declare.fs.js` | **Carried** | `Contract.js` -> `ContractDocument.read` -> `Declare.errors` (and `Binding.fs` -> `MethodRegistration.ofMethod` -> `Declare.check`) |
| 19,042 B | `Fuaran.Core.Idl` | `Artifact.fs.js` | **Carried** | `Contract.js` -> `ContractDocument.read` -> `Artifact.ofJsonDetailed` / `Artifact.json` |
| 15,857 B | `Fuaran.Core.Idl` | `Instantiations.fs.js` | **Carried** | `Declare.fs.js` -> generic union instantiation checker (only needed when validating an IDL document) |
| 15,436 B | `Fuaran.Core.Wire` | `Json.fs.js` | **Needed** | `Client.js` / `Reading.js` / `Codec.js`: strict JSON parser and canonical JSON writer |
| 14,399 B | `Fuaran.RPC` | `Cbor.js` | **Carried** | `Contract.js` eager `Inventory.Binary.* = BinaryCodec.ofBinding ...` -> `Documents.js` -> `Cbor.js` (even though `Client.sendBinary` is never called) |
| 13,946 B | `Fuaran.Core.Idl` | `Decode.fs.js` | **Carried** | `Call.ofBinding` -> `MethodBinding.writeArguments`/`readResult` -> `Documents.js` (`Request.ofJson`/`Reply.read`) re-validates wire values against the dynamic `Idl` AST beside generated `Codec.js` |
| 11,113 B | `Fuaran.Core.Idl` | `Encode.fs.js` | **Carried** | `Call.ofBinding` -> `MethodBinding.writeArguments` -> `Documents.js` (`Request.write`) encodes through the dynamic `Idl` AST |
| 10,621 B | `Fuaran.Core.Idl` | `Contract.fs.js` | **Carried** | `Contract.js` -> `ContractDocument.read` -> `Contract.faults` well-formedness validator |
| 10,373 B | `fable-library-js` | `Set.js` | **Needed** | `StockLine.Bins` (`Set<string>`) and `Fuaran.Core.Wire` |
| 9,678 B | Generated | `Codec.js` | **Mixed** | `Contract.js` eagerly constructs all 7 `Methods.*` bindings, retaining encoders and strict decoders for all 7 methods (both client and server directions); leg (2) only calls `Inventory.get` (~3.3 kB in counterfactual) |
| 8,195 B | `Fuaran.RPC` | `ContractDocument.js` | **Carried** | `Contract.js` eager `Declaration.document = ContractDocument.read Text` |
| 8,194 B | `fable-library-js` | `Unicode.13.0.0.js` | **Carried** | `Declare.fs.js` -> `Char.IsLetter`/`IsDigit` identifier validation drags in the full Unicode 13 character category table |
| 8,097 B | `fable-library-js` | `Map.js` | **Mixed** | `ContractDocument.js`, `Declare.fs.js`, `Fuaran.Core.Wire` |
| 7,040 B | `fable-library-js` | `String.js` | **Needed** | Formatting, error messages, `List.js` |
| 6,855 B | `Fuaran.Core.Wire` | `Codec.fs.js` | **Carried** | `Artifact.fs.js` -> `Fuaran.Core.Wire.Codec` (only used to read/write the IDL artifact document) |
| 6,551 B | `Fuaran.Core.Idl` | `WireForm.fs.js` | **Carried** | `Declare.fs.js` -> wire-form validation |
| 5,929 B | Generated | `Contract.js` | **Mixed** | Embeds the 4,538 B canonical JSON `Declaration.Text` literal plus eager `Methods.*`, `Binary.*`, `entries`/`jobs`/`streams`, and `registrations` |
| 5,866 B | `fable-library-js` | `Date.js` | **Needed** | `String.js` / `RetryHost` (`TimeSpan`) |
| 5,841 B | `fable-library-js` | `List.js` | **Needed** | Ubiquitous F# list operations |
| 5,645 B | `Fuaran.Core.Idl` | `Idl.fs.js` | **Carried** | IDL AST type definitions retained by `ContractDocument` and `MethodDescriptor` |
| 5,074 B | `fable-library-js` | `Util.js` | **Needed** | Fable structural equality, comparison, boxing |
| 4,725 B | `fable-library-js` | `Seq.js` | **Needed** | F# sequence operations |
| 4,567 B | `Fuaran.Core.Text` | `Hash.fs.js` | **Carried** | `ContractDocument.read` -> `Hash.sha256Hex canonical` (pure-F# SHA-256) |
| 4,407 B | `Fuaran.Core.Wire` | `Decoder.fs.js` | **Needed** | Generated strict decoders (`Codec.js`) and `Envelope.read` |
| 4,310 B | `Fuaran.Core.Function` | `Capability.fs.js` | **Carried** | `Contract.js` eager `Inventory.registrations` -> `MethodRegistration.ofMethod` |
| 3,686 B | `Fuaran.Core.Function` | `Space.fs.js` | **Carried** | Transitive from `Capability.fs.js` |
| 3,465 B | `Fuaran.RPC` | `Documents.js` | **Mixed** | `Request` / `Reply` JSON and binary document codecs |
| 3,427 B | `fable-library-js` | `MutableMap.js` | **Carried** | `Declare.fs.js` internal lookup tables |
| 3,168 B | `Fuaran.RPC` | `Binding.js` | **Mixed** | `Call.ofBinding` + `ResultBinding.ofRecord` (needed); `BinaryCodec.ofBinding`, `MethodRegistration.ofMethod` (carried) |
| 2,871 B | `Fuaran.Core.Text` | `JsonSyntax.fs.js` | **Needed** | `Fuaran.Core.Wire/Json.fs.js` |
| 2,645 B | `fable-library-js` | `Encoding.js` | **Needed** | `Fuaran.Transport/Http.fs.js` + `Fuaran.RPC/Utf8.js` |
| 2,637 B | `Fuaran.Core.Wire` | `DecodeError.fs.js` | **Needed** | Strict decode error values and rendering |
| 2,426 B | `Fuaran.Core.Function` | `Function.fs.js` | **Carried** | `Binding.fs` -> `MethodRegistration.ofMethod` |
| 2,229 B | `fable-library-js` | `Types.js` | **Needed** | Fable Record/Union base classes |
| 2,228 B | `Fuaran.RPC.Client` | `Client.js` | **Needed** | `Client.create`, `Client.send`, `Client.classify`, version negotiation |
| 2,198 B | `Fuaran.Core.Idl` | `ScalarText.fs.js` | **Carried** | `Fuaran.Core.Idl/Encode.fs.js` |
| 2,135 B | `Fuaran.RPC` | `Envelope.js` | **Needed** | `Envelope.read` for typed `CallError` responses |

The remaining modules below 2.0 kB total ~41 kB across small `fable-library-js` helpers (`AsyncBuilder`, `Array`,
`Char`, `MutableSet`, `System.Collections.Generic`, `Int32`, `Long`, `Option`, `Result`, etc.), `Fuaran.Transport`
(`RetryDecision` 1.9 kB, `RetryLoop` 1.7 kB, `Http` 1.0 kB), `Fuaran.Core.Function/Effect.fs.js` (1.7 kB),
`Fuaran.Core.Idl/ContractProjection.fs.js` (1.7 kB), `Generated/Types.js` (1.2 kB), and small `Fuaran.RPC` modules
(`Reading` 1.0 kB, `Utf8` 0.6 kB, `CallError` 0.6 kB, `Negotiation` 0.2 kB, `Profiles` 0.1 kB).

---

## What adding the performer, binary profile and stream adds

### Adding `Fuaran.RPC.MVU` (Leg 3 − Leg 2, and Leg 3 − Leg 6)

| Package | Leg (3) − Leg (2) (adding MVU + performer) | Leg (3) − Leg (6) (page already on `Fuaran.MVU`) |
|---|---:|---:|
| `Fuaran.MVU` 0.5.0 + `Fuaran.MVU.Kernel` 0.5.0 | +20,924 B (+20.4 kB) | +13 B |
| `Fuaran.Core.AiSurface` 0.48.0 + `Fuaran.Core.Ops` 0.48.0 | +3,819 B (+3.7 kB) | +2 B |
| `Fuaran.RPC.MVU` (`Performer`, `Batch`, `Cache`, `Session`) | +7,743 B (+7.6 kB) | +7,743 B (+7.6 kB) |
| `fable-library-js` | +4,962 B (+4.8 kB) | +31,619 B (+30.9 kB) |
| `Fuaran.RPC` (`Profiles.js` `Batch` + `Stream` + `Job`) | +4,323 B (+4.2 kB) | +38,138 B (+37.2 kB) |
| `Fuaran.RPC.Client` (`sendBatch`, `stream`, `startJob`, `watch`) | +3,650 B (+3.6 kB) | +5,878 B (+5.7 kB) |
| `Fuaran.Core.Function` 0.48.0 | +3,202 B (+3.1 kB) | +866 B (+0.8 kB) |
| Generated (`Effects.fs` + extra bindings) | +3,051 B (+3.0 kB) | +19,890 B (+19.4 kB) |
| `Fuaran.Core.Idl` 0.48.0 | +192 B | +129,188 B (+126.2 kB) |
| `Fuaran.Core.Wire` 0.48.0 | +293 B | +12,186 B (+11.9 kB) |
| `Fuaran.Transport` 0.2.1 | −3 B | +5,490 B (+5.4 kB) |
| `Fuaran.Core.Text` 0.48.0 | −5 B | +2,654 B (+2.6 kB) |
| Page (`App.fs`) + glue | +1,627 B | −144 B |
| **Total delta** | **+53,778 B (+52.5 kB)** | **+253,525 B (+247.6 kB)** |

`Fuaran.RPC.MVU` itself is lean (**7.6 kB** raw). Notice one small extra pull: `Performer.optionsOver` uses
`BatchSender.batched` by default (bringing in `Client.sendBatch` and `Profiles.fs`'s `Batch` codec, ~6 kB), and
`Effects.fs` exports `InventoryEffects.stream` / `startJob` / `watch` as functions (which tree-shake unless called,
though `Performer`'s class methods keep `Stream` and `Job` hooks on the `Performer` prototype: +4.3 kB in
`Fuaran.RPC` and +3.7 kB in `Fuaran.RPC.Client`).

### Adding the binary profile (Leg 4 − Leg 2)

| Module | Delta (Leg 4 − Leg 2) |
|---|---:|
| `Fuaran.RPC.Client/Client.js` (`sendBinary`, `readBinary`, `binaryRequest`) | +1,480 B |
| `Fuaran.Transport/Http.fs.js` (`HttpTransport.ofSendBytes`, `HttpByteRequest`/`Response`) | +1,471 B |
| `Fuaran.RPC/Documents.js` (`Reply.readBinary` / `Request.binaryOfText` glue) | +349 B |
| `Fuaran.RPC/Negotiation.js` (`Encoding.Binary` media type) | +178 B |
| `fable-library-js/Async.js` + `App.js` | +89 B |
| `Fuaran.RPC/Cbor.js` | **0 B** (already 14,399 B in Leg 2!) |
| **Total delta** | **+3,567 B (+3.5 kB raw, +846 B gzip, +636 B brotli)** |

Because `Contract.fs` eagerly binds `Inventory.Binary.* = BinaryCodec.ofBinding Methods.*`, `Cbor.js` (14,399 B) is
already paid by every JSON-only caller. Once `Binary` is no longer eagerly evaluated at module load, a JSON-only
caller drops `Cbor.js`, and opting into `Client.sendBinary` costs **~18.0 kB raw** (~5 kB gzip).

### Adding a stream (Leg 5 − Leg 2)

| Module | Delta (Leg 5 − Leg 2) |
|---|---:|
| `Fuaran.RPC/Profiles.js` (`Stream.feed`, `Stream.items`, `application/json-seq` frame reader) | +2,966 B |
| `Fuaran.RPC.Client/Client.js` (`Client.stream`, `StreamStop`, `readStream`) | +2,780 B |
| `Page (App.fs)` (stream reader over `ReadableStream` + call site) | +799 B |
| `Fuaran.Transport/Http.fs.js` (`HttpByteStream.guard`, `HttpByteRequest.ofText`) | +728 B |
| `Fuaran.Core.Idl/Declare.fs.js` + `fable-library-js/Async.js` + minor | +227 B |
| **Total delta** | **+7,500 B (+7.3 kB raw, +1,958 B gzip, +1,514 B brotli)** |

Streaming is already pay-for-play: a page that does not call `Client.stream` carries only 125 B of `Profiles.js`.

---

## Startup load cost (`[RPC-P2.4]`) — baseline for Phase 819

Generated `Contract.fs` currently runs four eager top-level initialisations when the module is imported:

1. `Declaration.document = ContractDocument.read Text` — parses `Text` (`Reading.parse`), decodes the IDL artifact
   (`Artifact.ofJsonDetailed`), runs full vocabulary validation (`Declare.errors`), contract well-formedness
   (`Contract.faults`) and wire-form checks (`ownFaults`), writes canonical JSON (`Canonical.tryWrite`), **parses the
   canonical JSON a second time**, and hashes it with pure-F# SHA-256 (`Hash.sha256Hex`).
2. `M` eager `Methods.<id>` bindings, each calling `Declaration.find contract id` -> `ContractDocument.tryMethod`,
   which calls `ContractDocument.methods` and re-sorts all contracts and all methods on every lookup ($O(M^2 \log M)$).
3. `M_call` eager `Binary.<id>` bindings (`BinaryCodec.ofBinding`).
4. `C` eager `<Contract>.registrations` lists, each calling `MethodRegistration.ofMethod` per method — and
   `MethodRegistration.ofMethod` (`src/Fuaran.RPC/Binding.fs`) calls `Declare.check d.Document.Declaration` over the
   **entire** document on every method.

Measured under Node 25.9.0 on a 12-core Arm64 Windows 11 machine (warm medians over 25 rounds for `Inventory` and
15 rounds for the 60-contract / 350-method synthetic document, after warm-up; cold medians over 5–9 fresh Node
processes):

| Operation | 1 contract / 7 methods (4,538 B JSON) | 60 contracts / 350 methods (114,187 B JSON) |
|---|---:|---:|
| Cold `import(Contract.js)` (9 fresh processes) | **91.55 ms** (IQR 88.89..92.98) | **2,470.44 ms** (IQR 2,408.40..2,488.96) |
| Cold `import(Measure.js)` (baseline without `Contract.js` init, 5 processes) | 23.72 ms | 23.83 ms |
| Cold 1st `ContractDocument.read` (5 processes) | 51.51 ms | 260.18 ms |
| Warm `ContractDocument.read` (median) | 6.53 ms (IQR 6.04..7.05) | 103.83 ms (IQR 100.37..110.28) |
| — Cold 1st `Hash.sha256Hex` (pure-F#) | 3.60 ms | 23.98 ms |
| — Warm `Hash.sha256Hex` (pure-F#) | 0.96 ms (IQR 0.92..1.03) | 23.56 ms (IQR 23.40..24.04) |
| Cold 1st `M` × `ContractDocument.tryMethod` ($O(M^2 \log M)$) | 0.19 ms | 29.25 ms |
| Warm `M` × `ContractDocument.tryMethod` ($O(M^2 \log M)$) | 0.03 ms (IQR 0.03..0.04) | 23.85 ms (IQR 21.09..26.46) |
| Cold 1st `Map` build + `M` × `Map.tryFind` ($O(M \log M)$) | 0.49 ms | 2.68 ms |
| Warm `Map` build + `M` × `Map.tryFind` ($O(M \log M)$) | 0.02 ms (IQR 0.02..0.05) | 0.40 ms (IQR 0.36..0.66) |

A V8 CPU profile (`node --cpu-prof`) of the cold `import(Contract.js)` on the 60-contract / 350-method bundle
(1,637 samples total) attributed:

- **74.3% of samples** (1,217 / 1,637) to `MethodRegistration.ofMethod` -> `Declare.check` -> `Declare.errors` /
  `Contract.faults` running 350 times at module load;
- **9.5% of samples** (156 / 1,637) to `ContractDocument.read` (parsing, validating, canonicalising, re-parsing and
  SHA-256-hashing the 114 kB document);
- **~1.2%** to 350 × `Declaration.find` (`ContractDocument.tryMethod`);
- the remainder to V8 module parse/compile and GC.

**Implication for Phase 819 (`fuaran-core#819`):** making `Declaration.document` lazy and pre-indexing
`ContractDocument.tryMethod` with a `Map` eliminates the 104 ms warm / 260 ms cold `ContractDocument.read` cost and
cuts the 350-method lookup from 23.85 ms to 0.40 ms (60×) — **provided** `<Contract>.registrations`, `Binary.*` and
`Methods.*` are also made lazy or functions so importing `Contract.js` does not immediately force `Declaration.document`
and run `MethodRegistration.ofMethod` 350 times! In addition, `MethodRegistration.ofMethod` itself should not re-run
`Declare.check` per method when `ContractDocument` was already validated on construction.

---

## Recommendations

Ordered by impact on a calling browser page. No source changes are made in this phase; each cut is its own follow-up.

| # | Cut | Estimated saving (raw / gzip) | Startup saving (60c / 350m cold) | Consumer / API impact |
|---|---|---:|---:|---|
| 1 | **Make `Contract.fs` non-eager (`Declaration.document`, `Methods.*`, `Binary.*`, `registrations` lazy or functions; or split server/binary/registrations out of the client contract file)** | **−32.2 kB raw** (−9.0 kB gzip, −7.0 kB brotli) — *measured in counterfactual `cut1`* | **−2,440 ms -> ~0 ms** at import (eliminates eager `registrations` `Declare.check` × 350, `ContractDocument.read`, and `Declaration.find` × 350) | Breaking if `Methods.<id>`, `Binary.<id>` or `registrations` change from values to `unit -> ...` or `Lazy<_>`, or additive if split into a separate generated `ClientContract.fs` / `ServerContract.fs`. `Calls.<id>` (already a function) is unchanged for callers. |
| 2 | **Pre-index `ContractDocument.tryMethod` in a `Map` once on construction, and cache `Declare.check` (or pass checked vocabulary) in `MethodRegistration.ofMethod`** | 0 B | **−23.5 ms warm** on 350 lookups (60× faster) and **~−1,800 ms cold** when a server does read `registrations` | **Zero breaking change** (internal representation of `ContractDocument` + `Binding.fs`). Part of `fuaran-core#819`. |
| 3 | **Emit a lightweight client-side `Call` path that does not depend on `ContractDocument.read` or `Fuaran.Core.Idl`** (compile-time method metadata record `{ Contract; Method; Serves; Idempotent; Alone; Author; ReadPolicy }` + generated `Codec.fs` + generated constraint checks directly on `Call`, without parsing the JSON document or running `Fuaran.Core.Idl` `Declare`/`Artifact`/`Decode`/`Encode` at run time) | **~−210 kB raw** (~−63 kB gzip, ~−53 kB brotli) on top of Cut 1 — *measured floor in counterfactual `cut2`: 79.0 kB raw + ~5 kB RPC client = ~84 kB raw total* | **0 ms** document parse/SHA-256 even on first call | **Additive or major** depending on whether `Call<'Result>` / `MethodDescriptor` keeps a lightweight `MethodMeta` record beside `ContractDocument` or splits `Fuaran.RPC.Client` off `Fuaran.Core.Idl`. The server (`Fuaran.RPC.Server`) and `ContractDocument.read` stay unchanged for runtime document inspection; generated client calls no longer carry `Fuaran.Core.Idl` (129 kB), `ContractDocument.js` (8.2 kB), `Hash.fs` (4.6 kB), `Unicode.13.0.0.js` (8.2 kB), `MutableMap.js` (3.4 kB), or `Fuaran.Core.Wire/Codec.fs` (6.9 kB). |
| 4 | **Per-contract generated files (`fuaran-core#819`)** | Scales with contract count: saves ~10–15 kB raw per unused contract in multi-contract documents (and ~110 kB of embedded `Declaration.Text` in a 60-contract document) | Scales linearly with document size | Additive generator option (`fuaran-core#819`); pages calling one contract of a multi-contract document compile only that contract's types and codecs. |
| 5 | **Separate `Batch` / `Stream` / `Job` methods off the `Performer` class instance (module functions instead of prototype members) if MVU bundle size matters** | ~−4 to −8 kB raw for MVU pages that use calls only (no streams or jobs) | Negligible | Small; low priority compared to Cuts 1–3. |

**Bottom line:** Cuts 1 and 2 are cheap and immediately eliminate the 2.47 s cold-startup cliff on large documents
and 32 kB of dead `Cbor` + `Fuaran.Core.Function` bytes on every JSON-only browser page. Cut 3 is the architectural
cut that takes a typed-call browser page from **328 kB raw (98.5 kB gzip)** down to **~84 kB raw (~26 kB gzip)** — a
**~74% reduction** — by removing `Fuaran.Core.Idl` and runtime contract-document parsing from the calling path.

---

## Method (how to re-run)

**Tools and package versions:**

- .NET SDK `10.0.405` (runtime `10.0.16`), `FSharp.Core` `10.1.300`
- Fable `5.0.0` (from `.config/dotnet-tools.json`), `Fable.Core` `5.0.0`
- Node.js `v25.9.0`, npm `11.12.1`
- `esbuild` `0.28.2` (`--bundle --minify --tree-shaking --format=esm --platform=browser --target=es2022 --metafile`)
- `vite` `8.4.6` (production `build` with `minify: true`, ES library output, `inlineDynamicImports: true`)
- `Fuaran.RPC`, `Fuaran.RPC.Client`, `Fuaran.RPC.MVU` at `0.4.0` draft (project references from this repository)
- `Fuaran.Core.Wire`, `Fuaran.Core.Idl`, `Fuaran.Core.Function`, `Fuaran.Core.Text`, `Fuaran.Core.OpStream`,
  `Fuaran.Core.Ops`, `Fuaran.Core.AiSurface` `0.48.0`
- `Fuaran.Transport` `0.2.1`; `Fuaran.MVU` and `Fuaran.MVU.Kernel` `0.5.0`
- Compression: Node `zlib.gzipSync(..., { level: 9 })` and `zlib.brotliCompressSync(..., { BROTLI_PARAM_QUALITY: 11 })`

**Browser pages (all calling `Inventory/get` for `{ sku = "SKU-1" }` and writing the result to `#out`):**

1. **Leg 1 (`01-raw-fetch`):** references `Fable.Core` only; calls `fetch("/rpc/Inventory/get", ...)` inside F#
   `async` with `JSON.stringify` / `JSON.parse`.
2. **Leg 2 (`02-typed-client`):** compiles `tests/goldens/inventory/{Types,Codec,Contract}.fs` and references
   `Fuaran.RPC.Client`; calls `Client.send` over `HttpTransport.ofSend` wrapping `fetch`.
3. **Leg 3 (`03-mvu-performer`):** compiles `tests/goldens/inventory/{Types,Codec,Contract,Effects}.fs` and references
   `Fuaran.RPC.MVU`; wires `Session.start`, `Performer.optionsOver`, `InventoryEffects.{kinds,perform,start}`,
   `Gate.create`/`mount` and `Runtime` over `Component.plain`.
4. **Leg 4 (`04-typed-client-binary`):** Leg 2 calling `Client.sendBinary` over `HttpTransport.ofSendBytes` wrapping
   `fetch` with `Uint8Array` / `arrayBuffer()`.
5. **Leg 5 (`05-typed-client-stream`):** Leg 2 plus `Client.stream` on `Inventory.Calls.watch` over an
   `IHttpTransport` whose `StreamBytes` wraps `resp.body.getReader()`.
6. **Leg 6 (`06-mvu-only`):** minimal `Fuaran.MVU` `Component.plain` + `Gate` + `Runtime` using raw `fetch` with no
   `Fuaran.RPC` reference.

**Counterfactual probes:**

- **`cut1-lazy-contract`:** Leg 2 with `Declaration.document` wrapped in `lazy (...)` and `Inventory.Methods.get`,
  `Inventory.Binary.get`, `Inventory.registrations` turned into `unit -> ...` functions (296,041 B raw / 89,460 B
  gzip / 75,982 B brotli).
- **`cut2-no-idl-floor`:** `Fuaran.Transport` + `Fuaran.Core.Wire` (`Json.parse`, `Canonical.tryWrite`) + generated
  `Types.fs`/`Codec.fs` calling `Inventory/get` with `RetryLoop.run` and strict decoding, with no reference to
  `Fuaran.Core.Idl` or `Fuaran.RPC` (78,980 B raw / 24,494 B gzip / 21,534 B brotli).

**Sanity checks (falsifiers):**

- Every bundled page is checked to retain the `/rpc` call string so no leg was dead-code-eliminated into an empty
  bundle.
- Every cold-import run asserts `Declaration_document.Identity.startsWith("sha256:")` so the timing actually executes
  `Contract.js` module initialisation (an earlier run that imported only the `[<Literal>]` `Declaration.Text` allowed
  esbuild to tree-shake `Contract.js` out and measured 26 ms instead of 2,470 ms).

**Synthetic 60-contract / 350-method startup benchmark:**

- 50 contracts × 6 methods (`get`, `list`, `count`, `upsert`, `remove`, `search`) + 10 contracts × 5 methods = 350
  methods sharing one `Item` record, one `State` enum and one `Query` union, generated by `src/Fuaran.RPC.Generator`
  (114,187 B canonical JSON), transpiled with Fable 5.0.0 and bundled into a single ESM file with esbuild 0.28.2.
- Cold import is timed in 9 fresh Node processes (`await import(...)` bracketed by `performance.now()`); warm
  component medians are taken over 15–25 rounds after 3–5 warm-up rounds.
