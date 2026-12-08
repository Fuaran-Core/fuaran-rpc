// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

// The generated TypeScript client's sendBatch for a method declared `alone` (sections 3.3, 11.8): such a call goes in
// no batch, it is sent alone, and its outcome keeps its place. The client is the one the generator writes for
// alone.contract.json beside this file (to artifacts/alone/), a contract of this test's own with two ordinary call
// methods and one declared alone. tsc type-checks this file; the gate runs the compiled file under Node. Every check
// that fails is counted, and the process ends non-zero when any did.

import { LedgerCalls, sendBatch } from "../../../artifacts/alone/client.js";
import type { Http, HttpRequest, HttpResponse } from "../../../artifacts/alone/client.js";

declare const console: { log(...values: unknown[]): void };
declare const process: { exitCode: number | undefined };

let failed = 0;
let ran = 0;

const same = (what: string, expected: unknown, actual: unknown): void => {
  ran++;
  const e = JSON.stringify(expected);
  const a = JSON.stringify(actual);
  if (e !== a) {
    failed++;
    console.log("FAIL typescript (alone): " + what + ": expected " + e + ", got " + a);
  }
};

/** A fake HTTP function that answers by the route it is sent to, and records what it was sent. */
const fake = (answers: Readonly<Record<string, readonly HttpResponse[]>>): { http: Http; sent: HttpRequest[] } => {
  const sent: HttpRequest[] = [];
  const queues = new Map(Object.entries(answers).map(([url, list]) => [url, [...list]]));
  const http: Http = async (request) => {
    sent.push(request);
    const next = queues.get(request.url)?.shift();
    if (next === undefined) throw new Error("no answer left for " + request.url);
    return next;
  };
  return { http, sent };
};

const methodsOf = (request: HttpRequest | undefined): string[] =>
  (JSON.parse(request?.body ?? '{"calls":[]}') as { calls: { method: string }[] }).calls.map((c) => c.method);

const valuesOf = (outcomes: readonly { ok: boolean; value?: unknown }[]): unknown[] => outcomes.map((o) => (o.ok ? o.value : "error"));

const run = async (): Promise<void> => {
  // The alone call between two ordinary ones: the two go in one batch, the alone call in its own request.
  const between = fake({
    "/$batch": [{ status: 200, body: '{"replies":[{"$type":"result","value":1},{"$type":"result","value":3}]}' }],
    "/Ledger/close": [{ status: 200, body: "2" }],
  });
  const outcomes = await sendBatch(between.http, "", [{ call: LedgerCalls.count() }, { call: LedgerCalls.close() }, { call: LedgerCalls.total() }]);
  same("the alone call is sent in its own request, the rest in one batch", ["/$batch", "/Ledger/close"], between.sent.map((r) => r.url));
  same("the batch holds only the ordinary calls, in their order", ["Ledger.count", "Ledger.total"], methodsOf(between.sent[0]));
  same("every outcome is at its call's original index", [1, 2, 3], valuesOf(outcomes));

  // The alone call first, with one ordinary call: neither is batched, and each outcome keeps its place.
  const first = fake({
    "/Ledger/count": [{ status: 200, body: "7" }],
    "/Ledger/close": [{ status: 200, body: "9" }],
  });
  const firstOutcomes = await sendBatch(first.http, "", [{ call: LedgerCalls.close() }, { call: LedgerCalls.count() }]);
  same("with one ordinary call left, no batch is sent", ["/Ledger/count", "/Ledger/close"], first.sent.map((r) => r.url));
  same("the alone call's outcome stays at index 0", [9, 7], valuesOf(firstOutcomes));

  // Two alone calls and two ordinary ones: one batch, and each alone call in a request of its own.
  const two = fake({
    "/$batch": [{ status: 200, body: '{"replies":[{"$type":"result","value":20},{"$type":"result","value":40}]}' }],
    "/Ledger/close": [
      { status: 200, body: "10" },
      { status: 200, body: "30" },
    ],
  });
  const twoOutcomes = await sendBatch(two.http, "", [
    { call: LedgerCalls.close() },
    { call: LedgerCalls.count() },
    { call: LedgerCalls.close() },
    { call: LedgerCalls.total() },
  ]);
  same("each alone call is a request of its own", ["/$batch", "/Ledger/close", "/Ledger/close"], two.sent.map((r) => r.url));
  same("the batch holds no alone call", ["Ledger.count", "Ledger.total"], methodsOf(two.sent[0]));
  same("every outcome is at its call's original index, the alone ones included", [10, 20, 30, 40], valuesOf(twoOutcomes));
};

try {
  await run();
} catch (e) {
  failed++;
  console.log("FAIL typescript (alone): threw " + String(e));
}
console.log("typescript (alone): " + (ran - failed) + "/" + ran + " checks passed");
if (failed > 0 || ran === 0) process.exitCode = 1;
