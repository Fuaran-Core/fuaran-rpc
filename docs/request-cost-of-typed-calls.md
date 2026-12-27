# What one typed call costs a server

A measurement of one unary call served by `Fuaran.RPC.Server` behind Kestrel, four ways: the core alone, the core
behind a table of 100 literal and captured patterns, and the core with its handler written as a typed F# function
and as a `Fuaran.Program.Server` program. It reports time and allocation per call, in process and over a loopback
socket, and where the program handler's extra cost goes. Measured on 2026-12-27 at this repository's tag `v0.3.0`.

The measured host, its route table and its handlers were written for the measurement and are not part of any
package here. This page describes them closely enough to build them again.

## The result

Ratios come first, because the machine was busy and the absolute figures moved by more than a microsecond between
processes. The ratios are read per round: the legs run interleaved, so each round's ratio compares legs that saw the
same machine.

| Comparison, in process | Time per call | Allocation per call | Verdict |
|---|---|---|---|
| (b) / (a): the 100-pattern table in front of the core | **1.22×** (runs 1.22, 1.27, 1.20), +1.2 µs | **1.036×**, +416 B | measured |
| (d) / (c): a program handler instead of a typed function | **1.36×** (runs 1.36, 1.24, 1.42), +1.8 µs | **1.288×**, +3,336 B | measured |
| (c) / (a): the same delegate, run twice (the noise floor) | 0.99× (runs 0.99, 1.04, 0.96) | 1.000× | not measured, as it should be |

Over a loopback socket, no difference between legs is measured. A round trip takes 54 to 122 µs, and the spread
between rounds (an interquartile range of 36 to 136 µs) is far wider than any leg's difference. The allocation
differences are exact there too: +416 B for the table and +3,336 B for the program handler, as in process.

**Recommendation, part one: the table.** A table of 100 literal and captured patterns in front of the core costs
about 1.2 µs and 416 B per call in process, scanned first-match with the call's own route matched last of the 100.
That is a fifth of a 6 µs call, and it cannot be told apart from noise once a socket is in the path. Putting a table
of this size in front of the core is cheap. A table that indexes its patterns by their first literal segment would
remove most of the scan, but at 100 patterns it is not needed.

**Recommendation, part two: the program handler.** A handler written as a `Fuaran.Program.Server` program costs 1.3
to 1.8 µs and 3.3 KB per call more than the same work as a typed function (1.36× in time, 1.29× in allocation). Over
a socket the difference is not measurable. Before it can be the default handler, three things would have to change,
in this order of value:

1. **The effect check should cost nothing when no policy reads it.** More than half of the extra time (54%) and
   nearly half of the extra allocation (47%) is the gate's invocation projection: the normalised arguments, the
   reach pairs and the canonical payload size of the host call. It is computed for every effect of every call even
   when the registry installs no argument policy and no state check, which is when nothing reads it. When there is
   no such policy, the decision depends on the capability's name alone, and that is fixed by the handler. It could
   be made once at start, or the projection could be computed only when a policy asks for it. That change alone
   takes the extra to about 0.6 µs.
2. **A host call should be able to take the call's arguments by reference.** A host call's arguments are a literal
   in its stage, so a handler that passes the request's arguments to a host call has to be built again for every
   call. If a stage could name the call's arguments, for example as a binding read, the handler would be built once
   at start.
3. **The run's own bookkeeping is a fixed cost per call:** 176 ns and 504 B for a handler with no stage at all, and
   430 ns and 1,024 B for the one-stage handler measured here, check and host function excluded.

A typed F# function should stay the standard handler until the first two changes are made. After them, the program
handler costs about a tenth of a call in process, and nothing measurable over a socket.

## The four legs

Every leg serves the same request with the same handler work. (a) and (c) are the same leg. The entry form a
generator writes, `DispatchEntry.ofBinding`, already calls a typed function
(`'Context -> 'Arguments -> Async<Result<'Result, CallError>>`), so the core bound to Kestrel *is* the core with a
typed handler. Leg (c) is run anyway, as a second instance of the same delegate. Its comparison with (a) shows the
noise floor of the method, and that comparison must come out not measured.

| Leg | The delegate Kestrel runs |
|---|---|
| (a) | The binding strips the base `/rpc/` from the path and passes the rest to `Server.serve` as the route. Its table holds one entry, `DispatchEntry.ofBinding` over a typed handler. |
| (b) | The binding first matches the path against a table of 100 patterns, then calls the same core with the route built from the captures `{contract}` and `{method}`. |
| (c) | (a), a second instance. |
| (d) | (a), with the entry's handler a program run by `Fuaran.Program.Server`'s `Handler.run`. |

### The contract and the handler's work

One contract, `Pricing`, with one method, `quote(sku: str, quantity: int) -> int`. The contract document:

```json
{"version":1,"kinds":[],"unions":[],"enums":[],"records":[],"defaults":[],"nodeFields":[],"contracts":[{"name":"Pricing","methods":[{"id":"quote","arguments":[{"name":"sku","type":{"$type":"str"},"optionality":{"$type":"required"},"constraint":{"$type":"lengthBetween","min":1,"max":40}},{"name":"quantity","type":{"$type":"int"},"optionality":{"$type":"required"},"constraint":{"$type":"intBetween","min":1,"max":1000}}],"result":{"$type":"int"},"effect":{"determinism":"deterministic","host":"pure"},"authority":["price.read"],"serves":[1]}]}]}
```

The `MethodBinding<QuoteArgs, int>` is written by hand, in the shape the generator writes. `EncodeArguments` writes
`{"quantity":q,"sku":s}`. `DecodeArguments` reads the two members into a record `{ Sku: string; Quantity: int }`.
The result is `ResultBinding.Value(JInt, JInt n -> n)`.

The handler's work is the same in every leg. It looks the stock code up in a `Dictionary<string, int>` of 64
prices, from `SKU-0000` to `SKU-0063`, the price of `SKU-i` being `100 + 7i` cents, and multiplies the price by the
quantity. An unknown code is `Rejected(NotFound, …)`. Every call sends the body `{"quantity":3,"sku":"SKU-0007"}`
with `Content-Type: application/json`, `Accept: application/json` and `Fuaran-Rpc-Schema: 1`, and must be answered
200 with the body `447`. The host's seam sets a 64 KiB body limit and admits every call with a unit context.

### The binding

The minimal binding to Kestrel is a `RequestDelegate`. It reads the body into a `byte[]` of `Content-Length` bytes,
lists every request header field as a `(name, value)` pair, builds a `ServerRequest`, and runs `Server.serve` through
`Async.StartImmediateAsTask`. It then writes the reply's status and header fields, and the body as UTF-8 with its
`Content-Length`. Kestrel is hosted by `WebApplication.CreateEmptyBuilder` with `UseKestrelCore`, listening on
127.0.0.1 port 0, with the delegate as the only middleware.

### The table of 100 patterns (leg b)

A pattern is a path whose segments are captures, written `{name}`, or literals, compared ordinally. In match order,
for each of 33 resources `r00` to `r32` there are three patterns: `/api/rNN`, `/api/rNN/{id}` and
`/api/rNN/{id}/lines/{line}`. The hundredth and last pattern is `/rpc/{contract}/{method}`. For each request the
path is trimmed of `/` and split into segments. Each pattern is tried in order: one with a different
segment count is skipped, and one with the same count has its segments compared in turn, recording captures, until
the first match. The measured call is the worst case for this scan: it misses 99 patterns before it hits. Each
pattern is compiled to an array of segments once, at start.

### The program handler (leg d)

The entry is `DispatchEntry.ofBinding` over a handler that, for each call:

1. turns the typed arguments into the host call's argument value, `JObj ["quantity", JInt q; "sku", JStr s]`
   (*encoding in*);
2. builds the stage list (*building the plan*):

   ```fsharp
   { Name = "Pricing.quote"
     Stages = [ Effect(ServerEffect.HostCall("quote", args, Some "total")) ] }
   ```

3. runs it with `Handler.run witness registry Fuaran.Compute.DataFrame.noResolve "root" handler store`, over an entry
   store with an empty binding map;
4. reads the binding `total` out of the outcome's store as an `int`, refusing an uncommitted outcome (*encoding out*).

The registry is `ServerEffectRegistry.denyAll`, with the host function `quote` registered (the same lookup and
multiplication, over JSON values) and a gate that admits exactly the capability `host:quote`. No argument policy and
no state check are installed. The witness is the smallest one in which a host call's result has a binding slot to
land in:

- the walk axis is `Unfilled`;
- the state axis comes from `StateWitness.simple`, over an op type with one case that is never produced and a node
  that is a record holding an id;
- the dispatch axis is filled, with a `Map<string, JVal>` binding store, one assignment action viewed as
  `ActionView.Assign`, expressions that are a constant or a binding read, and an effect type with one case that is
  never emitted.

With no dispatch axis, the run refuses the landing slot as `no-binding-channel`.

## The method

**Machine.** A laptop with a 12-core Arm64 processor (Snapdragon X Elite X1E80100, 3.4 GHz), 16 GB of memory,
Windows 11. .NET runtime 10.0.16 and SDK 10.0.405, workstation garbage collector, not concurrent, tiered PGO on,
Release build. The machine was busy with other work throughout. Processor load was sampled before and after each
process: it read 82% once and 100% at every other sample. Between 8 and 20 .NET processes were running, the measuring
process included. Every timing process was started as `dotnet RequestCost.dll …`, never through the apphost.

**Versions.** `Fuaran.RPC` and `Fuaran.RPC.Server` at this repository's tag `v0.3.0`, by project reference.
`Fuaran.Program.Server` and `Fuaran.Program.Bounded` 0.21.0 from nuget.org, which resolve `Fuaran.Core.*` 0.48.0,
the version this repository pins. FSharp.Core 10.1.300. The ASP.NET Core shared framework 10.0.16, by
`FrameworkReference`. No benchmarking library was used. The harness is a console program, so that the legs can be
interleaved within one process.

**In process.** There is no socket in the timed path. Each leg's delegate is invoked on a `DefaultHttpContext` built
once per leg: method `POST`, path `/rpc/Pricing/quote`, the three header fields above, `Content-Length` and `Host`,
and a request body and a response body over memory streams. Before each call the streams are rewound and emptied,
the status is reset to 200 and the response header fields are cleared. The run proceeds in five steps:

1. Every leg and every component step (below) runs 200,000 times, so that tiered compilation reaches its optimised
   code.
2. Three rounds run and are discarded.
3. Thirty rounds are measured. In each round every leg and step runs 20,000 calls, in a fixed interleaved order (a,
   b, c, d, then the steps), and the next round starts. A round's figure is its Stopwatch time divided by 20,000,
   and its allocation is the change in `GC.GetAllocatedBytesForCurrentThread()` divided by 20,000. Every call
   completes synchronously on the measuring thread, so the thread counter sees all of it.
4. Each leg is called once before the rounds and once after every round, and must answer 200 with `447`, so that a
   run that measured a call doing nothing would stop rather than report.
5. The whole process is run three times.

**Loopback.** The same four delegates are each served by their own Kestrel instance on 127.0.0.1 port 0. Each has
its own `HttpClient` over one keep-alive connection, and calls are sequential. The run is 5,000 warm-up calls per
leg, two discarded rounds, and thirty measured rounds of 2,000 calls per leg, interleaved. Every reply is checked for
200 and `447`. Allocation there is `GC.GetTotalAllocatedBytes(true)` per call, so it counts the client and the server
together. The process is run three times.

**The rule for "not measured".** A comparison of two legs is read from its per-round differences. It is measured
when the 25th and 75th percentiles of those differences lie on the same side of zero, and not measured when they
straddle it. The falsifier is the A/A pair: (c) against (a) is the same delegate, and it must come out not measured.
It does, in every run.

To run it again: build the harness with `dotnet build -c Release -o out`. Then, from `out`, run
`dotnet RequestCost.dll inprocess 30 20000` and `dotnet RequestCost.dll loopback 30 2000`, three times each,
alternating. The harness prints, for every leg and step, the median, quartiles, minimum and maximum over the rounds,
and then the paired comparisons.

## The figures

### Time and allocation per call, in process

Each time is the median of the three processes' medians over 30 rounds. The figures in brackets are the three
processes' medians. Allocation was identical in every round of every process.

| Leg | Time per call | Allocation per call |
|---|---|---|
| (a) core, mounted | 5.58 µs (5.38, 5.58, 6.72) | 11,584 B |
| (b) core behind 100 patterns | 7.64 µs (6.46, 7.64, 7.90) | 12,000 B |
| (c) core, typed function (a's delegate again) | 6.49 µs (5.40, 6.70, 6.49) | 11,584 B |
| (d) core, program handler | 8.11 µs (7.65, 8.11, 9.46) | 14,920 B |

The interquartile range of a single leg over the rounds was 0.8 to 2.0 µs, wider than either difference measured
above. Read alone, the absolute figures would therefore not measure the table or the program handler. The per-round
pairing does: within a round, the per-round differences (b − a) were +1.16, +1.59 and +1.24 µs, and (d − c) were
+1.83, +1.55 and +2.61 µs, the medians of the three processes. In every process the quartiles of each difference were
above zero.

An earlier set of three processes, run the same way before the paired output was added to the harness, gave leg
medians of 5.60–5.72 (a), 6.47–7.03 (b), 5.18–5.49 (c) and 7.18–7.85 µs (d), and the same allocations. Its ratios
of the medians of medians, 1.19 for (b)/(a) and 1.39 for (d)/(c), agree with the paired figures.

### Over a loopback socket

| Leg | Round trip (median of three) | Process allocation per call (client and server) |
|---|---|---|
| (a) | 69 µs (112, 69, 61) | 14,113 B |
| (b) | 88 µs (88, 122, 76) | 14,529 B |
| (c) | 78 µs (86, 54, 77) | 14,113 B |
| (d) | 105 µs (105, 106, 80) | 17,449 B |

Every comparison is not measured, the A/A pair included: the quartiles of the per-round differences straddle zero
in every process. Over a socket, on this machine, neither the table nor the program handler can be seen in the
time of a call.

### Where the program handler's extra cost goes

Each part of leg (d)'s handler was timed on its own, interleaved with the legs in the same rounds, over values built
once at start, so that each step timed itself alone. The figures are medians of the three processes' medians.

| Step | Time | Allocation |
|---|---|---|
| s1 the work as a typed function: `price sku quantity` | 16 ns | 32 B |
| s2 encoding in: typed arguments to the host call's `JVal` | 48 ns | 216 B |
| s3 building the stage list around those arguments | 38 ns | 160 B |
| s4 the check: `ServerEffectRegistry.decideEffect` on the host call | 699 ns | 1,560 B |
| s5 the host function alone, over `JVal` | 45 ns | 112 B |
| s6 `Handler.run` of a handler with no stage | 176 ns | 504 B |
| s7 `Handler.run` of the host call, with no landing slot | 1,174 ns | 2,696 B |
| s8 `Handler.run` of the host call, landing in `total` | 1,214 ns | 2,960 B |
| s9 encoding out: the binding read back as an `int` | 14 ns | 32 B |
| s10 the whole program handler, s2 + s3 + s8 + s9 | 1,345 ns | 3,368 B |
| s11 `MethodBinding.writeResult`, which both legs pay | 805 ns | 3,016 B |

The extra over the typed function, s10 − s1, is 1,329 ns and 3,336 B. The allocation is exactly the measured
difference between legs (d) and (c). The time is inside the spread of the measured end-to-end difference (median
+1.8 µs, with quartiles from 1.0 to 3.4 µs across the three processes). Grouped into the four named steps:

| Step | What it holds | Time | Share | Allocation | Share | Paid |
|---|---|---|---|---|---|---|
| Building the plan | s3, and the run's own work: s7 − s4 − s5 (the plan fold, staging, the outcome record) | 468 ns | 36% | 1,184 B | 35% | per call. The stage list (s3) could be built once at start if a host call could name the call's arguments. The run's work is per call: 176 ns of it is fixed (s6). |
| Checking against its declared effects | s4: the capability gate and the invocation projection | 699 ns | 54% | 1,560 B | 47% | per call today. Once at start when no argument policy or state check is installed, since the decision then depends on the capability alone. Per call by nature when a policy reads the arguments. |
| Performing it | s5 − s1 (the host function's JSON over the typed work), and s8 − s7 (landing the result) | 69 ns | 5% | 344 B | 10% | per call |
| Encoding | s2 and s9 | 62 ns | 5% | 248 B | 7% | per call |
| Sum | | 1,298 ns | | 3,336 B | | |

The sum of the parts, 1,298 ns, is within 3% of the whole handler measured in one piece, s10 − s1 = 1,329 ns.

The check's cost does not depend on the gate's answer. `decideEffect` builds the invocation (the arguments
normalised, the reach pairs and the payload's canonical byte count) before it asks the installed policy gates, and
here there are none to ask. That is why the first change recommended above is to skip that projection, or to decide
it once at start, when nothing reads it.
