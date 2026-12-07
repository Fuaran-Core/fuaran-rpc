// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

// The generated TypeScript client for the sample contract, run against a fake HTTP function. tsc type-checks this
// file and the client it imports; the gate then runs the compiled file under Node. Every check that fails is
// counted, and the process ends non-zero when any did.

import { InventoryCalls, contractIdentity, readEnvelope, send } from "../../goldens/inventory/client.js";
import type { Call, Http, HttpRequest, HttpResponse, Reply } from "../../goldens/inventory/client.js";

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

check("the contract has no member for the stream or the job", !("watch" in InventoryCalls) && !("export" in InventoryCalls));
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
};

sending().then(
  () => {
    console.log("typescript: " + ran + " check(s), " + failed + " failed");
    if (failed > 0) process.exitCode = 1;
  },
  (e: unknown) => {
    console.log("FAIL typescript: raised " + String(e));
    process.exitCode = 1;
  },
);
