// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

// The generated TypeScript client for the sample contract, run against a fake HTTP function. tsc type-checks this
// file and the client it imports; the gate then runs the compiled file under Node. Every check that fails is
// counted, and the process ends non-zero when any did.

import { InventoryCalls, InventoryJobs, contractIdentity, readEnvelope, send, sendBatch, sendBinary, startJob, stream, watch } from "../../goldens/inventory/client.js";
import type {
  BinaryHttp,
  BinaryHttpRequest,
  BinaryHttpResponse,
  Call,
  Http,
  HttpRequest,
  HttpResponse,
  Job,
  Reply,
  StopSignal,
  StreamHttp,
} from "../../goldens/inventory/client.js";

declare const console: { log(...values: unknown[]): void };
declare const process: { exitCode: number | undefined };

let failed = 0;
let ran = 0;

const check = (what: string, holds: boolean): void => {
  ran++;
  if (!holds) {
    failed++;
    console.log("FAIL typescript: " + what);
  }
};

const same = (what: string, expected: unknown, actual: unknown): void => {
  const e = JSON.stringify(expected);
  const a = JSON.stringify(actual);
  check(what + ": expected " + e + ", got " + a, e === a);
};

/** A fake HTTP function that answers from a list and records what it was sent. */
const fake = (answers: readonly HttpResponse[]): { http: Http; sent: HttpRequest[] } => {
  const sent: HttpRequest[] = [];
  const queue = [...answers];
  const http: Http = async (request) => {
    sent.push(request);
    const next = queue.shift();
    if (next === undefined) throw new Error("no answer left");
    return next;
  };
  return { http, sent };
};

const line = { sku: "A-1", onHand: 3, unitPrice: "12.5", status: "Available", bins: ["B2", "A1"] } as const;

// ---- what a call holds before it is sent ----

const get = InventoryCalls.get({ sku: "A-1" });
same("get: the route", "Inventory/get", get.route);
same("get: the versions it serves", [1, 2], get.serves);
same("get: idempotent, as declared", true, get.idempotent);
same("get: the arguments travel by name in one object", '{"sku":"A-1"}', get.body);

same("count: a method with no argument sends the empty object", "{}", InventoryCalls.count().body);

same(
  "find: an argument at its declared default is left out, and an absent optional one is too",
  '{"filter":{"$type":"All"}}',
  InventoryCalls.find({ filter: { $type: "All" }, limit: 25 }).body,
);

same(
  "find: members are written in canonical order",
  '{"after":"A-1","filter":{"$type":"ByStatus","status":"Held"},"limit":50}',
  InventoryCalls.find({ limit: 50, filter: { $type: "ByStatus", status: "Held" }, after: "A-1" }).body,
);

const watching = InventoryCalls.watch({ filter: { $type: "All" } });
same("watch: a stream's call holds its route and its arguments", ["Inventory/watch", '{"filter":{"$type":"All"}}', [2]], [watching.route, watching.body, watching.serves]);
const exporting = InventoryCalls.export();
same("export: a job's call holds its route and the empty arguments document", ["Inventory/export", "{}"], [exporting.route, exporting.body]);
check("export: the readers of a job's result are listed on their own as well", InventoryJobs.export.readResult === exporting.readResult);
check("the client names the document it was generated from", contractIdentity.startsWith("sha256:"));

// ---- reading a reply ----

const read = get.read('{"bins":["A1","B2"],"onHand":3,"sku":"A-1","status":"Available","unitPrice":"12.5"}');
check("get: a result of the declared type reads", read.ok && read.value.sku === "A-1" && read.value.onHand === 3);

// Where this client is more lenient than the specification, pinned so that it cannot change unnoticed: the codec
// beneath has no strict reader, so a member the result's type does not declare is ignored, not refused.
const undeclared = get.read('{"bins":[],"onHand":3,"sku":"A-1","status":"Available","unitPrice":"1","colour":"red"}');
check("get: a member the result's type does not declare is ignored by this client", undeclared.ok && !("colour" in undeclared.value));

const notCanonical = get.read('{"bins":[],"onHand":3,"sku":"A-1","status":"Available","unitPrice":"12.50"}');
check(
  "get: a decimal that is not in its canonical spelling is a decode error of the reply",
  !notCanonical.ok && notCanonical.error.$type === "decode" && notCanonical.error.subject === "reply" && notCanonical.error.errors[0]?.code === "OutOfRange",
);

const wrongKind = get.read('{"bins":[],"onHand":"three","sku":"A-1","status":"Available","unitPrice":"1"}');
check(
  "get: a refusal's path starts at the result, not at the codec's wrapping",
  !wrongKind.ok &&
    wrongKind.error.$type === "decode" &&
    JSON.stringify(wrongKind.error.errors[0]?.path) === '["onHand"]',
);

const absent = get.read(null);
check(
  "get: no body where a value is declared is InvalidJson at the empty path",
  !absent.ok && absent.error.$type === "decode" && absent.error.errors[0]?.code === "InvalidJson" && absent.error.errors[0]?.path.length === 0,
);

const notJson = get.read("{");
check("get: a body that is not JSON is InvalidJson", !notJson.ok && notJson.error.$type === "decode" && notJson.error.errors[0]?.code === "InvalidJson");

same("count: a bare scalar reads as the result", { ok: true, value: 7 }, InventoryCalls.count().read("7"));
same("put: a method that answers nothing succeeds with no body", { ok: true, value: undefined }, InventoryCalls.put({ line: { ...line, bins: [...line.bins] } }).read(null));

// ---- the error envelope ----

same("an envelope: declined", { $type: "declined", message: "only 3 on hand" }, readEnvelope('{"$type":"declined","message":"only 3 on hand"}'));
same("an envelope: a member this version does not define is ignored", { $type: "cancelled" }, readEnvelope('{"$type":"cancelled","later":true}'));
same("an envelope: rateLimit without retryAfterSeconds is not one", undefined, readEnvelope('{"$type":"rejected","category":"rateLimit","message":"slow down"}'));
same("an envelope: an unknown case is not one", undefined, readEnvelope('{"$type":"mystery"}'));
same("an envelope: a text that is not JSON is not one", undefined, readEnvelope("<html>"));

// ---- sending ----

// ---- what the profiles send and read ----

const ascii = (text: string): Uint8Array => Uint8Array.from([...text].map((ch) => ch.charCodeAt(0)));
const unascii = (bytes: Uint8Array): string => String.fromCharCode(...bytes);
const frame = (text: string): string => "\u001e" + text + "\n";
const stockText = '{"bins":[],"onHand":3,"sku":"A-1","status":"Held","unitPrice":"1"}';
const settle = (): Promise<void> => new Promise((resolve) => setTimeout(resolve, 5));
declare const setTimeout: (f: () => void, ms: number) => unknown;

/**
 * A fake HTTP function for streams: each request is answered with these pieces of body, then either the end of the
 * body or, with `hang`, a body that waits for more until the request's signal is aborted.
 */
const streamFake = (status: number, media: string, pieces: readonly string[], hang: boolean) => {
  const sent: { request: HttpRequest; signal: StopSignal }[] = [];
  const http: StreamHttp = async (request, signal) => {
    sent.push({ request, signal });
    async function* body(): AsyncGenerator<Uint8Array> {
      for (const piece of pieces) yield ascii(piece);
      if (hang) await new Promise<void>((_, reject) => signal.addEventListener("abort", () => reject(new Error("aborted"))));
    }
    return { status, headers: { "content-type": media }, body: body() };
  };
  return { http, sent };
};

const streams = async (): Promise<void> => {
  const items: string[] = [];
  const whole = streamFake(200, "application/json-seq", [frame('{"$type":"item","id":0,"value":' + stockText + "}"), frame('{"$type":"end","id":1}')], false);
  const ended = await stream(whole.http, "https://host.example/rpc", watching, (item) => items.push(item.sku)).outcome;
  same("stream: the items, then success at end", [{ ok: true }, ["A-1"]], [{ ok: ended.ok }, items]);
  same(
    "stream: POST to base/contract/method, asking for json-seq, under the method's version",
    ["https://host.example/rpc/Inventory/watch", "application/json-seq", "2"],
    [whole.sent[0]?.request.url, whole.sent[0]?.request.headers["Accept"], whole.sent[0]?.request.headers["Fuaran-Rpc-Schema"]],
  );

  // A frame split across pieces is read once it is whole, and a line feed inside its text does not end it.
  const split = streamFake(200, "application/json-seq; charset=utf-8", ['\u001e{"$type":"item",\n"id":0,', '"value":' + stockText + "}\n", frame('{"$type":"end","id":1}')], false);
  const splitItems: string[] = [];
  const splitEnded = await stream(split.http, "", watching, (item) => splitItems.push(item.sku)).outcome;
  same("stream: a frame split across pieces, with a line feed inside its text, is one item", [true, ["A-1"]], [splitEnded.ok, splitItems]);

  const failing = streamFake(200, "application/json-seq", [frame('{"$type":"error","error":{"$type":"declined","message":"closed"},"id":0}')], false);
  same("stream: an error frame is the outcome", { ok: false, error: { $type: "declined", message: "closed" } }, await stream(failing.http, "", watching, () => undefined).outcome);

  const cut = streamFake(200, "application/json-seq", [frame('{"$type":"item","id":0,"value":' + stockText + "}")], false);
  const cutOutcome = await stream(cut.http, "", watching, () => undefined).outcome;
  check("stream: a body that ends with no terminal frame is transport", !cutOutcome.ok && cutOutcome.error.$type === "transport");

  const wrongId = streamFake(200, "application/json-seq", [frame('{"$type":"end","id":3}')], false);
  const wrongIdOutcome = await stream(wrongId.http, "", watching, () => undefined).outcome;
  same(
    "stream: a frame whose id is not its position is a decode error of the reply at that position",
    ["decode", "OutOfRange", [0, "id"]],
    !wrongIdOutcome.ok && wrongIdOutcome.error.$type === "decode" ? ["decode", wrongIdOutcome.error.errors[0]?.code, wrongIdOutcome.error.errors[0]?.path] : wrongIdOutcome,
  );

  const plain = streamFake(200, "application/json", ["[]"], false);
  const plainOutcome = await stream(plain.http, "", watching, () => undefined).outcome;
  check("stream: a 200 of another media type is InvalidJson", !plainOutcome.ok && plainOutcome.error.$type === "decode" && plainOutcome.error.errors[0]?.code === "InvalidJson");

  const refusedStream = streamFake(403, "application/json", ['{"$type":"refused","message":"no","reason":"policy"}'], false);
  same("stream: another status is read as a call's failure", { ok: false, error: { $type: "refused", reason: "policy", message: "no" } }, await stream(refusedStream.http, "", watching, () => undefined).outcome);

  const largeFailureText = '{"$type":"declined","message":"' + "x".repeat(200_000) + '"}';
  const largeRefusedStream = streamFake(422, "application/json", [largeFailureText], false);
  let largeStreamOutcome: Reply<void> | string;
  try {
    largeStreamOutcome = await stream(largeRefusedStream.http, "", watching, () => undefined).outcome;
  } catch (e) {
    largeStreamOutcome = String(e);
  }
  check(
    "stream: a non-200 error chunk past 65 KB is read without overflowing the call stack",
    typeof largeStreamOutcome !== "string" && !largeStreamOutcome.ok && largeStreamOutcome.error.$type === "declined" && largeStreamOutcome.error.message.length === 200_000,
  );

  const unservedStream = streamFake(200, "application/json-seq", [frame('{"$type":"end","id":0}')], false);
  same(
    "stream: an empty serves list ends unsent as versionUnsupported",
    [{ ok: false, error: { $type: "versionUnsupported", served: [] } }, 0],
    [await stream(unservedStream.http, "", { ...watching, serves: [] }, () => undefined).outcome, unservedStream.sent.length],
  );

  // Stopping: the request is abandoned (its signal aborted), the outcome is cancelled, and nothing more is delivered.
  const open = streamFake(200, "application/json-seq", [frame('{"$type":"item","id":0,"value":' + stockText + "}") + frame('{"$type":"item","id":1,"value":' + stockText + "}")], true);
  let delivered = 0;
  const run = stream(open.http, "", watching, () => {
    delivered++;
    run.stop();
  });
  const stopped = await run.outcome;
  same("stream: a stopped stream ends cancelled", { ok: false, error: { $type: "cancelled" } }, stopped);
  check("stream: a stopped stream abandons its request", open.sent[0]?.signal.aborted === true);
  same("stream: nothing is delivered after stop, though the piece held a second item", 1, delivered);

  const waiting = streamFake(200, "application/json-seq", [], true);
  const idle = stream(waiting.http, "", watching, () => undefined);
  await settle();
  idle.stop();
  same("stream: a stream stopped while it waits for bytes ends cancelled", { ok: false, error: { $type: "cancelled" } }, await idle.outcome);
  check("stream: and its request is abandoned", waiting.sent[0]?.signal.aborted === true);
};

const jobs = async (): Promise<void> => {
  const started = fake([{ status: 202, body: '{"$type":"queued","handle":"job-1"}' }]);
  const job = await startJob(started.http, "https://host.example/rpc", exporting, "export-1");
  same("startJob: a 202 is the job, with its handle", { ok: true, value: { handle: "job-1", state: { $type: "queued" } } }, job);
  same(
    "startJob: POST to base/contract/method, the key in its header",
    ["https://host.example/rpc/Inventory/export", "export-1", "2"],
    [started.sent[0]?.url, started.sent[0]?.headers["Fuaran-Rpc-Idempotency-Key"], started.sent[0]?.headers["Fuaran-Rpc-Schema"]],
  );
  const badKey = fake([]);
  const badKeyOutcome = await startJob(badKey.http, "", exporting, "no spaces");
  check("startJob: a key not of the form of section 11.4 is refused unsent", !badKeyOutcome.ok && badKeyOutcome.error.$type === "decode" && badKey.sent.length === 0);
  const ran200 = await startJob(fake([{ status: 200, body: "{}" }]).http, "", exporting);
  check("startJob: a 200 is not a start", !ran200.ok && ran200.error.$type === "decode");

  // The server's job: it runs on whatever the watches do, and a watch reads where it stands.
  let state = '{"$type":"running","handle":"job-1","progress":0.5}';
  const others: HttpRequest[] = [];
  const watches: { request: HttpRequest; signal: StopSignal }[] = [];
  const server: StreamHttp = async (request, signal) => {
    if (!request.url.endsWith("/$watch")) others.push(request);
    watches.push({ request, signal });
    const first = frame('{"$type":"item","id":0,"value":' + state + "}");
    const finished = state.includes("succeeded");
    async function* body(): AsyncGenerator<Uint8Array> {
      yield ascii(first);
      if (finished) yield ascii(frame('{"$type":"end","id":1}'));
      else await new Promise<void>((_, reject) => signal.addEventListener("abort", () => reject(new Error("aborted"))));
    }
    return { status: 200, headers: { "Content-Type": "application/json-seq" }, body: body() };
  };

  const seen: Job<Uint8Array>[] = [];
  const first = watch(server, "https://host.example/rpc", InventoryJobs.export, "job-1", (j) => {
    seen.push(j);
    first.stop();
  });
  same("watch: a stopped watch ends cancelled", { ok: false, error: { $type: "cancelled" } }, await first.outcome);
  same("watch: the job as it stood", [{ handle: "job-1", state: { $type: "running", progress: 0.5 } }], seen);
  same(
    "watch: POST to base/$watch with the handle document and no schema header",
    ["https://host.example/rpc/$watch", '{"handle":"job-1"}', undefined],
    [watches[0]?.request.url, watches[0]?.request.body, watches[0]?.request.headers["Fuaran-Rpc-Schema"]],
  );
  check("watch: a stopped watch abandons its request", watches[0]?.signal.aborted === true);
  same("watch: stopping a watch sends nothing else, so the job is not cancelled", 0, others.length);

  state = '{"$type":"succeeded","handle":"job-1","result":"AQI="}';
  const later: Job<Uint8Array>[] = [];
  const again = await watch(server, "", InventoryJobs.export, "job-1", (j) => later.push(j)).outcome;
  check(
    "watch: the job ran on, and a second watch by the kept handle reads its result",
    again.ok && later.length === 1 && later[0]?.state.$type === "succeeded" && later[0].state.result.join(",") === "1,2",
  );
  const badHandle = await watch(server, "", InventoryJobs.export, "not a handle", () => undefined).outcome;
  check("watch: a handle not of the form of section 13.2 is refused unsent", !badHandle.ok && badHandle.error.$type === "decode" && watches.length === 2);
};

const batches = async (): Promise<void> => {
  const counts = Array.from({ length: 33 }, (_, i) => ({ call: InventoryCalls.count(), key: "k" + i }));
  const replies32 = '{"replies":[' + Array.from({ length: 32 }, (_, i) => '{"$type":"result","value":' + i + "}").join(",") + "]}";
  const many = fake([
    { status: 200, body: replies32 },
    { status: 200, body: "32" },
  ]);
  const outcomes = await sendBatch(many.http, "https://host.example/rpc", counts);
  same("batch: 33 calls are answered in order", Array.from({ length: 33 }, (_, i) => i), outcomes.map((o) => (o.ok ? o.value : -1)));
  same("batch: chunked at 32, the 33rd sent alone", ["https://host.example/rpc/$batch", "https://host.example/rpc/Inventory/count"], many.sent.map((r) => r.url));
  const firstBatch = JSON.parse(many.sent[0]?.body ?? "{}") as { calls: { key: string; method: string; schema: number }[] };
  same("batch: each call carries its own key", ["k0", "k31"], [firstBatch.calls[0]?.key, firstBatch.calls[31]?.key]);
  same("batch: a call names its contract and method and its version", ["Inventory.count", 2], [firstBatch.calls[0]?.method, firstBatch.calls[0]?.schema]);
  same("batch: the batch itself carries no schema header", undefined, many.sent[0]?.headers["Fuaran-Rpc-Schema"]);
  same("batch: a call sent alone carries its key in the header", "k32", many.sent[1]?.headers["Fuaran-Rpc-Idempotency-Key"]);

  // A key repeated across the split of a run of more than 32 calls is another call's key all the same (section 11.4).
  const across = Array.from({ length: 33 }, (_, i) => ({ call: InventoryCalls.count(), key: i === 32 ? "k0" : "k" + i }));
  const acrossFake = fake([{ status: 200, body: replies32 }]);
  const acrossOutcomes = await sendBatch(acrossFake.http, "", across);
  same("batch: a key repeated across the split is refused unsent; the first batch is sent", ["/$batch"], acrossFake.sent.map((r) => r.url));
  same(
    "batch: the call that repeats a key across the split is refused at its index, decode",
    [0, 31, "decode"],
    [acrossOutcomes[0]?.ok ? acrossOutcomes[0].value : -1, acrossOutcomes[31]?.ok ? acrossOutcomes[31].value : -1, acrossOutcomes[32]?.ok ? "" : acrossOutcomes[32]?.error.$type],
  );

  const mixed = fake([{ status: 200, body: '{"replies":[{"$type":"result","value":' + stockText + '},{"$type":"error","error":{"$type":"declined","message":"no"}},{"$type":"done"}]}' }]);
  const typed = await sendBatch(mixed.http, "", [
    { call: InventoryCalls.get({ sku: "A-1" }) },
    { call: InventoryCalls.reserve({ sku: "A-1", quantity: 9 }) },
    { call: InventoryCalls.put({ line: { ...line, bins: [...line.bins] } }) },
  ] as const);
  const [gotten, reservedReply, putReply] = typed;
  check("batch: each reply is read at its own call's type", gotten.ok && gotten.value.sku === "A-1");
  same("batch: an error reply is that call's error", { ok: false, error: { $type: "declined", message: "no" } }, reservedReply);
  same("batch: done answers a method that answers nothing", { ok: true, value: undefined }, putReply);

  const inner = fake([{ status: 200, body: '{"replies":[{"$type":"result","value":"seven"},{"$type":"result","value":8}]}' }]);
  const innerOutcomes = await sendBatch(inner.http, "", [{ call: InventoryCalls.count() }, { call: InventoryCalls.count() }]);
  same(
    "batch: a fault inside one value is that call's decode error, at its path from the value",
    [["decode", "WrongKind", []], { ok: true, value: 8 }],
    [innerOutcomes[0].ok ? innerOutcomes[0] : innerOutcomes[0].error.$type === "decode" ? ["decode", innerOutcomes[0].error.errors[0]?.code, innerOutcomes[0].error.errors[0]?.path] : innerOutcomes[0], innerOutcomes[1]],
  );

  const unbatched = fake([
    { status: 404, body: '{"$type":"refused","message":"no batches","reason":"unknownMethod"}' },
    { status: 200, body: "1" },
    { status: 200, body: "2" },
  ]);
  const alone = await sendBatch(unbatched.http, "", [{ call: InventoryCalls.count() }, { call: InventoryCalls.count() }]);
  same("batch: a server that serves no batches gets each call alone", [[1, 2], ["/$batch", "/Inventory/count", "/Inventory/count"]], [alone.map((o) => (o.ok ? o.value : -1)), unbatched.sent.map((r) => r.url)]);

  const keys = fake([{ status: 200, body: "5" }]);
  const keyed = await sendBatch(keys.http, "", [
    { call: InventoryCalls.count(), key: "same" },
    { call: InventoryCalls.count(), key: "same" },
    { call: InventoryCalls.count(), key: "not valid" },
  ]);
  same(
    "batch: a repeated key and a key of the wrong form are refused unsent; the rest is sent",
    [true, "decode", "decode", 1],
    [keyed[0].ok, keyed[1].ok ? "" : keyed[1].error.$type, keyed[2].ok ? "" : keyed[2].error.$type, keys.sent.length],
  );

  const whole = fake([{ status: 200, body: '{"replies":[]}' }]);
  const wholeOutcomes = await sendBatch(whole.http, "", [{ call: InventoryCalls.count() }, { call: InventoryCalls.count() }]);
  check("batch: a fault outside every value refuses each call", wholeOutcomes.every((o) => !o.ok && o.error.$type === "decode"));

  const versions = fake([
    { status: 200, body: '{"replies":[{"$type":"error","error":{"$type":"versionUnsupported","served":[1]}},{"$type":"result","value":2}]}' },
    { status: 200, body: "1" },
  ]);
  const resent = await sendBatch(versions.http, "", [{ call: InventoryCalls.count() }, { call: InventoryCalls.count() }]);
  same("batch: a call answered versionUnsupported is sent once more under the common version", [[1, 2], "1"], [resent.map((o) => (o.ok ? o.value : -1)), versions.sent[1]?.headers["Fuaran-Rpc-Schema"]]);

  const unservedBatch = fake([{ status: 200, body: "5" }]);
  const unservedBatchOutcomes = await sendBatch(unservedBatch.http, "", [{ call: { ...InventoryCalls.count(), serves: [] } }, { call: InventoryCalls.count() }]);
  same(
    "batch: a call with an empty serves list is refused unsent while the remaining call is sent",
    [[{ ok: false, error: { $type: "versionUnsupported", served: [] } }, { ok: true, value: 5 }], ["/Inventory/count"]],
    [unservedBatchOutcomes, unservedBatch.sent.map((r) => r.url)],
  );
};

const binary = async (): Promise<void> => {
  const binaryFake = (answers: readonly BinaryHttpResponse[]) => {
    const sent: BinaryHttpRequest[] = [];
    const queue = [...answers];
    const http: BinaryHttp = async (request) => {
      sent.push(request);
      const next = queue.shift();
      if (next === undefined) throw new Error("no answer left");
      return next;
    };
    return { http, sent };
  };
  const cborReply = (bytes: number[]): BinaryHttpResponse => ({ status: 200, headers: { "Content-Type": "application/cbor" }, body: Uint8Array.from(bytes) });

  const counted = binaryFake([cborReply([0x07])]);
  same("binary: a result in the binary encoding is read", { ok: true, value: 7 }, await sendBinary(counted.http, "https://host.example/rpc", InventoryCalls.count()));
  same(
    "binary: the request says application/cbor and asks for it",
    ["https://host.example/rpc/Inventory/count", "application/cbor", "application/cbor", "a0"],
    [counted.sent[0]?.url, counted.sent[0]?.headers["Content-Type"], counted.sent[0]?.headers["Accept"], [...(counted.sent[0]?.body ?? [])].map((b) => b.toString(16).padStart(2, "0")).join("")],
  );

  const got = binaryFake([cborReply([0xa1, 0x63, 0x73, 0x6b, 0x75, 0x63, 0x41, 0x2d, 0x31])]);
  await sendBinary(got.http, "", InventoryCalls.get({ sku: "A-1" }));
  same("binary: the arguments document is written as its binary document", "a163736b7563412d31", [...(got.sent[0]?.body ?? [])].map((b) => b.toString(16).padStart(2, "0")).join(""));

  const fallback = binaryFake([
    { status: 415, headers: { "Content-Type": "application/json" }, body: ascii('{"$type":"rejected","category":"user","message":"no binary"}') },
    { status: 200, headers: { "Content-Type": "application/json" }, body: ascii("9") },
  ]);
  same("binary: 415 falls back to JSON once, and that is the outcome", { ok: true, value: 9 }, await sendBinary(fallback.http, "", InventoryCalls.count()));
  same(
    "binary: the second request is JSON",
    [2, "application/json", "{}"],
    [fallback.sent.length, fallback.sent[1]?.headers["Content-Type"], unascii(fallback.sent[1]?.body ?? new Uint8Array())],
  );

  const twice = binaryFake([
    { status: 415, headers: {}, body: ascii('{"$type":"rejected","category":"user","message":"no binary"}') },
    { status: 415, headers: {}, body: ascii('{"$type":"rejected","category":"user","message":"no binary"}') },
  ]);
  const twiceOutcome = await sendBinary(twice.http, "", InventoryCalls.count());
  check("binary: the JSON resend is not sent again", !twiceOutcome.ok && twiceOutcome.error.$type === "rejected" && twice.sent.length === 2);

  const json200 = await sendBinary(binaryFake([{ status: 200, headers: { "Content-Type": "application/json" }, body: ascii("7") }]).http, "", InventoryCalls.count());
  check("binary: a 200 of another media type is InvalidJson", !json200.ok && json200.error.$type === "decode" && json200.error.errors[0]?.code === "InvalidJson");

  const largeNote = "n".repeat(200_000);
  const largePut = binaryFake([{ status: 200, headers: { "Content-Type": "application/cbor" }, body: new Uint8Array(0) }]);
  let largePutOutcome: Reply<void> | string;
  try {
    largePutOutcome = await sendBinary(largePut.http, "", InventoryCalls.put({ line: { ...line, bins: [...line.bins] }, note: largeNote }));
  } catch (e) {
    largePutOutcome = String(e);
  }
  check(
    "binary: a 200 KB text argument is encoded and sent without overflowing the call stack",
    typeof largePutOutcome !== "string" && largePutOutcome.ok && (largePut.sent[0]?.body.length ?? 0) > 200_000,
  );

  const unservedBinary = binaryFake([cborReply([0x07])]);
  same(
    "binary: an empty serves list ends unsent as versionUnsupported",
    [{ ok: false, error: { $type: "versionUnsupported", served: [] } }, 0],
    [await sendBinary(unservedBinary.http, "", { ...InventoryCalls.count(), serves: [] }), unservedBinary.sent.length],
  );

  const truncatedDepth513 = new Uint8Array(513).fill(0x81);
  truncatedDepth513[511] = 0x82;
  const depth513Reply = await sendBinary(
    binaryFake([{ status: 200, headers: { "Content-Type": "application/cbor" }, body: truncatedDepth513 }]).http,
    "",
    InventoryCalls.count(),
  );
  check(
    "binary: truncated depth-513 container head refuses LimitExceeded ahead of truncated item count",
    !depth513Reply.ok &&
      depth513Reply.error.$type === "decode" &&
      depth513Reply.error.errors[0]?.code === "LimitExceeded" &&
      depth513Reply.error.errors[0]?.path.length === 512,
  );
};

const sending = async (): Promise<void> => {
  const ok = fake([{ status: 200, body: '{"bins":[],"onHand":3,"sku":"A-1","status":"Held","unitPrice":"1"}' }]);
  const answered = await send(ok.http, "https://host.example/rpc", get);
  check("send: a 200 is read at the declared result type", answered.ok && answered.value.status === "Held");
  same("send: one request", 1, ok.sent.length);
  same("send: POST to base/contract/method", "POST https://host.example/rpc/Inventory/get", ok.sent[0]?.method + " " + ok.sent[0]?.url);
  same("send: under the highest version the method serves", "2", ok.sent[0]?.headers["Fuaran-Rpc-Schema"]);
  same("send: the body is the arguments document", '{"sku":"A-1"}', ok.sent[0]?.body);

  const none = fake([{ status: 204, body: "" }]);
  const put: Call<void> = InventoryCalls.put({ line: { ...line, bins: [...line.bins] }, note: "recount" });
  same("send: a 204 is the answer of a method that answers nothing", { ok: true, value: undefined }, await send(none.http, "", put));

  // One level deep: the method's own error is the call's error, never a second result inside the first.
  const declined = fake([{ status: 422, body: '{"$type":"declined","message":"only 3 on hand"}' }]);
  const reserved: Reply<{ reference: string }> = await send(declined.http, "", InventoryCalls.reserve({ sku: "A-1", quantity: 5 }));
  same("send: a declined call ends in the method's own error", { ok: false, error: { $type: "declined", message: "only 3 on hand" } }, reserved);
  same("send: a declined call is not sent again", 1, declined.sent.length);

  const older = fake([
    { status: 400, body: '{"$type":"versionUnsupported","requested":2,"served":[1]}' },
    { status: 200, body: "4" },
  ]);
  same("send: versionUnsupported with a common version is sent once more under it", { ok: true, value: 4 }, await send(older.http, "", InventoryCalls.count()));
  same("send: the second request names the common version", ["2", "1"], older.sent.map((r) => r.headers["Fuaran-Rpc-Schema"]));

  const none2 = fake([{ status: 400, body: '{"$type":"versionUnsupported","served":[7]}' }]);
  const refused = await send(none2.http, "", InventoryCalls.count());
  check("send: versionUnsupported with no common version is the outcome", !refused.ok && refused.error.$type === "versionUnsupported" && none2.sent.length === 1);

  const proxy = fake([{ status: 502, body: "<html>Bad Gateway</html>" }]);
  same(
    "send: a reply that is not an envelope is transport with the status",
    { ok: false, error: { $type: "transport", message: "the reply is not an error envelope of this binding", status: 502 } },
    await send(proxy.http, "", InventoryCalls.count()),
  );

  const down = await send(fake([]).http, "", InventoryCalls.count());
  check("send: no response at all is transport without a status", !down.ok && down.error.$type === "transport" && down.error.status === undefined);

  const unserved = fake([{ status: 200, body: "7" }]);
  same(
    "send: an empty serves list ends unsent as versionUnsupported",
    [{ ok: false, error: { $type: "versionUnsupported", served: [] } }, 0],
    [await send(unserved.http, "", { ...InventoryCalls.count(), serves: [] }), unserved.sent.length],
  );

  const unservedJob = fake([{ status: 202, body: '{"$type":"queued","handle":"job-1"}' }]);
  same(
    "startJob: an empty serves list ends unsent as versionUnsupported",
    [{ ok: false, error: { $type: "versionUnsupported", served: [] } }, 0],
    [await startJob(unservedJob.http, "", { ...InventoryCalls.export(), serves: [] }), unservedJob.sent.length],
  );
};

sending()
  .then(streams)
  .then(jobs)
  .then(batches)
  .then(binary)
  .then(
  () => {
    console.log("typescript: " + ran + " check(s), " + failed + " failed");
    if (failed > 0) process.exitCode = 1;
  },
  (e: unknown) => {
    console.log("FAIL typescript: raised " + String(e));
    process.exitCode = 1;
  },
);
