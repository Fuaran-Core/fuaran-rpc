// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

// The corpus's caller vectors of the binary, batching, streaming and jobs profiles (specification sections 8.4 to
// 8.6), run against the TypeScript client generated from the corpus's own fixture contract. A caller encodes requests
// and decodes replies, so each vector is run in the direction a caller performs it: through the client's readers and
// writers, and again through the function that sends it, over a fake HTTP function. The expected values come from
// the manifest's notation, converted here by the declared types and never by the client under test. The number run
// for each profile is held to the number the manifest lists for the caller, read from the manifest when it runs.

import { readFileSync } from "node:fs";
import { createHash } from "node:crypto";
import { decodeNode, encodeNode } from "../../../artifacts/catalogue/codec.js";
import type { DecodeRefusal, NodeKind } from "../../../artifacts/catalogue/codec.js";
import {
  CatalogueCalls,
  CatalogueJobs,
  batchText,
  binaryArguments,
  binaryResult,
  contractIdentity,
  frameReader,
  handleText,
  readBatchReply,
  readJob,
  sendBatch,
  sendBinary,
  startJob,
  stream,
  watch,
} from "../../../artifacts/catalogue/client.js";
import type { BatchItem, BinaryHttp, BinaryHttpRequest, Call, Http, JobCall, JobReader, Read, Reply, StreamCall, StreamHttp } from "../../../artifacts/catalogue/client.js";

declare const console: { log(...values: unknown[]): void };
declare const process: { env: Record<string, string | undefined>; exitCode: number | undefined };
declare const TextDecoder: new (label: "utf-8", options: { fatal: boolean }) => { decode(bytes: Uint8Array): string };

type Json = null | boolean | number | string | Json[] | { [key: string]: Json };
type Obj = { [key: string]: Json };
type IdlType = { $type: string; name?: string; args?: IdlType[]; of?: IdlType | IdlType[]; values?: IdlType; keys?: IdlType };
type IdlField = { name: string; type: IdlType; optionality: { $type: string } };
type IdlMethod = { id: string; arguments: IdlField[]; result: IdlType; serves: number[]; shape?: string };
type Idl = {
  contracts: { name: string; methods: IdlMethod[] }[];
  records: { name: string; params?: string[]; fields: IdlField[] }[];
  enums: { name: string; cases: string[] }[];
  unions: { name: string; params?: string[]; cases: { tag: string; fields: IdlField[] }[] }[];
};
type Vector = {
  id: string;
  family: string;
  kind: string;
  profile: string;
  roles: string[];
  file: string;
  sha256: string;
  document?: string;
  method?: string;
  methods?: string[];
  schema?: number;
  http?: { route: string; headers: Record<string, string> };
  json?: { file: string; sha256: string };
  value?: Json;
  expected?: { code: string; path: (string | number)[] };
};
type Built = {
  contract: string;
  method: string;
  route: string;
  serves: readonly number[];
  idempotent: boolean;
  body: string;
  read?: (body: string | null) => Reply<unknown>;
  readItem?: (text: string) => Reply<unknown>;
  readResult?: (text: string | null) => Reply<unknown>;
};

const Profiles = ["binary", "batching", "streaming", "jobs"] as const;
const Role = "caller";

// ---- the corpus ----

const specification = process.env["FUARAN_RPC_SPEC"];
if (specification === undefined || specification === "") throw new Error("the corpus is absent: set FUARAN_RPC_SPEC to a checkout of the Fuaran.RPC specification");
const corpus = specification.replace(/[\\/]+$/, "") + "/corpus/";

const utf8 = new TextDecoder("utf-8", { fatal: true });
const bytesOf = (file: string): Uint8Array => Uint8Array.from(readFileSync(corpus + file));
const textOf = (file: string): string => utf8.decode(bytesOf(file));
const digest = (bytes: Uint8Array): string => createHash("sha256").update(bytes).digest("hex");
const ascii = (text: string): Uint8Array => Uint8Array.from([...text].map((ch) => ch.charCodeAt(0)));
const hex = (bytes: Uint8Array): string => [...bytes].map((b) => b.toString(16).padStart(2, "0")).join("");

const manifest = JSON.parse(textOf("manifest.json")) as { contract: { file: string; identity: string }; vectors: Vector[] };
const idl = JSON.parse(textOf(manifest.contract.file)) as Idl;
const contract = idl.contracts[0]!;

const named = <D extends { name: string }>(list: D[], name: string | undefined): D => {
  const found = list.find((d) => d.name === name);
  if (found === undefined) throw new Error("the fixture contract declares no type " + String(name));
  return found;
};

const substituteType = (t: IdlType, bindings: ReadonlyMap<string, IdlType> | undefined): IdlType => {
  if (bindings === undefined || bindings.size === 0) return t;
  switch (t.$type) {
    case "var":
      return bindings.get(t.name ?? "") ?? t;
    case "list":
    case "set":
      return { ...t, of: substituteType(t.of as IdlType, bindings) };
    case "tuple":
      return { ...t, of: (t.of as IdlType[]).map((x) => substituteType(x, bindings)) };
    case "map":
      return { ...t, values: substituteType(t.values!, bindings) };
    case "keyedMap":
      return { ...t, keys: substituteType(t.keys!, bindings), values: substituteType(t.values!, bindings) };
    case "record":
    case "union":
      return t.args === undefined ? t : { ...t, args: t.args.map((x) => substituteType(x, bindings)) };
    default:
      return t;
  }
};

const bindParams = (decl: { name: string; params?: string[] }, args?: IdlType[]): ReadonlyMap<string, IdlType> | undefined => {
  const params = decl.params ?? [];
  const given = args ?? [];
  if (params.length !== given.length) throw new Error("'" + decl.name + "' declares " + params.length + " type parameter(s), got " + given.length);
  return params.length === 0 ? undefined : new Map(params.map((p, i) => [p, given[i]!]));
};

const instantiateFields = (fields: IdlField[], bindings: ReadonlyMap<string, IdlType> | undefined): IdlField[] =>
  bindings === undefined ? fields : fields.map((f) => ({ ...f, type: substituteType(f.type, bindings) }));

const methodOf = (name: string | undefined): IdlMethod => {
  const id = (name ?? "").split(".")[1];
  const found = contract.methods.find((m) => m.id === id);
  if (found === undefined) throw new Error("the fixture contract declares no method " + String(name));
  return found;
};

// ---- the notation (section 8.5), converted to the client's typed values by the declared types ----

const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
const fromHex = (text: string): Uint8Array => Uint8Array.from((text.match(/../g) ?? []).map((pair) => parseInt(pair, 16)));
const base64 = (bytes: Uint8Array): string => {
  let out = "";
  for (let i = 0; i < bytes.length; i += 3) {
    const n = (bytes[i]! << 16) | ((bytes[i + 1] ?? 0) << 8) | (bytes[i + 2] ?? 0);
    const left = bytes.length - i;
    out += alphabet[(n >> 18) & 63]! + alphabet[(n >> 12) & 63]! + (left > 1 ? alphabet[(n >> 6) & 63]! : "=") + (left > 2 ? alphabet[n & 63]! : "=");
  }
  return out;
};

/** The canonical text of a value of an orderable type, from the notation, for the order of section 4.10. */
const orderText = (t: IdlType, v: Json): string => {
  switch (t.$type) {
    case "int":
    case "bool":
      return String(v);
    case "bytes":
      return JSON.stringify(base64(fromHex(v as string)));
    case "tuple":
      return "[" + (v as Json[]).map((c, i) => orderText((t.of as IdlType[])[i]!, c)).join(",") + "]";
    default:
      return JSON.stringify(v).replace(/\\u00([0-9a-f]{2})/gi, (_, h: string) => "\\u00" + h.toLowerCase());
  }
};

const byCodePoints = (a: string, b: string): number => {
  const x = [...a].map((ch) => ch.codePointAt(0)!);
  const y = [...b].map((ch) => ch.codePointAt(0)!);
  for (let i = 0; i < Math.min(x.length, y.length); i++) if (x[i] !== y[i]) return x[i]! - y[i]!;
  return x.length - y.length;
};

const fieldsTyped = (fields: IdlField[], v: Obj): Record<string, unknown> => {
  const out: Record<string, unknown> = {};
  for (const f of fields) if (Object.prototype.hasOwnProperty.call(v, f.name)) out[f.name] = typed(f.type, v[f.name]!);
  return out;
};

/** A value in the notation, as the client holds it at its declared type. */
const typed = (t: IdlType, v: Json): unknown => {
  switch (t.$type) {
    case "float":
      return v === "NaN" ? NaN : v === "Infinity" ? Infinity : v === "-Infinity" ? -Infinity : v;
    case "int64":
      return BigInt(v as string);
    case "bytes":
      return fromHex(v as string);
    case "record": {
      const record = named(idl.records, t.name);
      return fieldsTyped(instantiateFields(record.fields, bindParams(record, t.args)), v as Obj);
    }
    case "union": {
      const u = v as { case: string; fields: Obj };
      const union = named(idl.unions, t.name);
      const chosen = union.cases.find((c) => c.tag === u.case);
      if (chosen === undefined) throw new Error("the notation names no case " + u.case + " of " + t.name);
      return { $type: u.case, ...fieldsTyped(instantiateFields(chosen.fields, bindParams(union, t.args)), u.fields) };
    }
    case "list":
      return (v as Json[]).map((e) => typed(t.of as IdlType, e));
    case "tuple":
      return (v as Json[]).map((e, i) => typed((t.of as IdlType[])[i]!, e));
    case "map":
      return Object.fromEntries(Object.entries(v as Obj).map(([k, e]) => [k, typed(t.values!, e)]));
    case "set":
      return [...(v as Json[])].sort((a, b) => byCodePoints(orderText(t.of as IdlType, a), orderText(t.of as IdlType, b))).map((e) => typed(t.of as IdlType, e));
    case "keyedMap":
      return [...(v as [Json, Json][])].sort((a, b) => byCodePoints(orderText(t.keys!, a[0]), orderText(t.keys!, b[0]))).map(([k, e]) => [typed(t.keys!, k), typed(t.values!, e)]);
    case "nothing":
      return undefined;
    default:
      return v;
  }
};

/** An error envelope in the notation (a union), as the client reads it. */
const envelope = (v: Json): unknown => {
  if (Array.isArray(v)) return v.map(envelope);
  if (v !== null && typeof v === "object") {
    if (typeof v["case"] === "string" && typeof v["fields"] === "object") return { $type: v["case"], ...(envelope(v["fields"]!) as object) };
    return Object.fromEntries(Object.entries(v).map(([k, e]) => [k, envelope(e)]));
  }
  return v;
};

/** A job document in the notation, as the client reads it: its handle, and its state. */
const job = (m: IdlMethod, v: Json): unknown => {
  const u = v as { case: string; fields: Obj };
  const { handle, result, error, ...rest } = u.fields;
  const state: Record<string, unknown> = { $type: u.case, ...rest };
  if (result !== undefined) state["result"] = typed(m.result, result);
  if (error !== undefined) state["error"] = envelope(error);
  return { handle, state };
};

const argumentsOf = (m: IdlMethod, v: Json): Record<string, unknown> => fieldsTyped(m.arguments, v as Obj);

/** The least value of a type: what a call is built with when only its reader is wanted. */
const least = (t: IdlType): unknown => {
  switch (t.$type) {
    case "str":
    case "decimal":
      return t.$type === "str" ? "" : "0";
    case "int":
    case "float":
      return 0;
    case "bool":
      return false;
    case "enum":
      return named(idl.enums, t.name).cases[0];
    case "int64":
      return 0n;
    case "bytes":
      return new Uint8Array();
    case "timeOfDay":
      return "00:00:00";
    case "duration":
      return "0s";
    case "record": {
      const record = named(idl.records, t.name);
      return leastFields(instantiateFields(record.fields, bindParams(record, t.args)));
    }
    case "union": {
      const union = named(idl.unions, t.name);
      const first = union.cases[0]!;
      return { $type: first.tag, ...leastFields(instantiateFields(first.fields, bindParams(union, t.args))) };
    }
    case "map":
      return {};
    case "tuple":
      return (t.of as IdlType[]).map(least);
    default:
      return [];
  }
};

/** Every field a typed value holds: the required ones and those with a default; an optional one is left out. */
const leastFields = (fields: IdlField[]): Record<string, unknown> =>
  Object.fromEntries(fields.filter((f) => f.optionality.$type !== "optional").map((f) => [f.name, least(f.type)]));

const builder = (m: IdlMethod): ((args: unknown) => Built) => {
  const build = (CatalogueCalls as unknown as Record<string, (args: unknown) => Built>)[m.id];
  if (build === undefined) throw new Error("the generated client has no member for " + m.id);
  return build;
};

const callOf = (m: IdlMethod, args?: Record<string, unknown>): Built => builder(m)(args ?? leastFields(m.arguments));

const jobReaderOf = (m: IdlMethod): JobReader<unknown> => {
  const reader = (CatalogueJobs as unknown as Record<string, JobReader<unknown>>)[m.id];
  if (reader === undefined) throw new Error("the generated client lists no job reader for " + m.id);
  return reader;
};

// ---- comparing ----

const same = (a: unknown, b: unknown): boolean => {
  if (typeof a === "number" && typeof b === "number") return a === b || (Number.isNaN(a) && Number.isNaN(b));
  if (a instanceof Uint8Array && b instanceof Uint8Array) return a.length === b.length && a.every((x, i) => x === b[i]);
  if (Array.isArray(a) && Array.isArray(b)) return a.length === b.length && a.every((x, i) => same(x, b[i]));
  if (a !== null && b !== null && typeof a === "object" && typeof b === "object" && !Array.isArray(a) && !Array.isArray(b)) {
    const present = (o: object) => Object.entries(o).filter(([, v]) => v !== undefined);
    const x = present(a);
    const y = Object.fromEntries(present(b));
    return x.length === Object.keys(y).length && x.every(([k, v]) => Object.prototype.hasOwnProperty.call(y, k) && same(v, y[k]));
  }
  return a === b;
};

const show = (v: unknown): string =>
  JSON.stringify(v, (_, x: unknown) => (typeof x === "bigint" ? x.toString() + "n" : x instanceof Uint8Array ? "0x" + hex(x) : typeof x === "number" && !Number.isFinite(x) ? String(x) : x)) ?? "undefined";

// ---- one vector ----

type Ran = { ran: boolean; failures: string[] };

const run = async (v: Vector): Promise<Ran> => {
  const failures: string[] = [];
  const expect = (what: string, holds: boolean) => {
    if (!holds) failures.push(what);
  };
  const equal = (what: string, expected: unknown, actual: unknown) => expect(what + ": expected " + show(expected) + ", got " + show(actual), same(expected, actual));
  const refusal = <T>(what: string, read: Read<T>) => {
    if (read.ok) failures.push(what + ": read " + show(read.value) + " where " + show(v.expected) + " is refused");
    else equal(what, v.expected, { code: read.refusal.code, path: read.refusal.path });
  };
  const decoded = (what: string, reply: Reply<unknown>, expected: unknown) => {
    if (!reply.ok) failures.push(what + ": refused, " + show(reply.error));
    else equal(what, expected, reply.value);
  };
  const decodeRefused = (what: string, reply: Reply<unknown>) => {
    if (reply.ok || reply.error.$type !== "decode") failures.push(what + ": expected a decode error, got " + show(reply));
    else equal(what, v.expected, { code: reply.error.errors[0]?.code, path: reply.error.errors[0]?.path });
  };

  const bytes = bytesOf(v.file);
  equal("the file's digest", v.sha256, digest(bytes));
  const paired = (): string => {
    const pair = v.json!;
    const b = bytesOf(pair.file);
    equal("the paired text's digest", pair.sha256, digest(b));
    return utf8.decode(b);
  };

  try {
    switch (v.family + "/" + (v.document ?? "")) {
      case "binary/arguments": {
        if (v.kind !== "round-trip") return { ran: false, failures };
        const m = methodOf(v.method);
        const call = callOf(m, argumentsOf(m, v.value!));
        equal("the route", v.http!.route, call.route);
        equal("the value written as text: the paired text", paired(), call.body);
        const written = binaryArguments(call);
        if (!written.ok) failures.push("the value written in the binary encoding: refused, " + show(written.refusal));
        else equal("the value written in the binary encoding", hex(bytes), hex(written.value));

        // Sent: a server that serves only the vector's version, so that the version the vector states is the one sent.
        const sent: BinaryHttpRequest[] = [];
        const http: BinaryHttp = async (request) => {
          sent.push(request);
          if (request.headers["Fuaran-Rpc-Schema"] !== String(v.schema))
            return { status: 400, headers: { "Content-Type": "application/json" }, body: ascii('{"$type":"versionUnsupported","served":[' + v.schema + "]}") };
          throw new Error("the harness reads only the request");
        };
        await sendBinary(http, "", call as Call<unknown>);
        const last = sent[sent.length - 1];
        equal("sent: the route", "/" + v.http!.route, last?.url);
        equal("sent: the header fields", v.http!.headers, { "Content-Type": last?.headers["Content-Type"], "Fuaran-Rpc-Schema": last?.headers["Fuaran-Rpc-Schema"] });
        equal("sent: the body", hex(bytes), hex(last?.body ?? new Uint8Array()));
        return { ran: true, failures };
      }
      case "binary/result": {
        const m = methodOf(v.method);
        const call = callOf(m) as Call<unknown>;
        const answered = (status: number, media: string, body: Uint8Array): BinaryHttp => async () => ({ status, headers: { "Content-Type": media }, body });
        const read = binaryResult(call, bytes);
        if (v.kind === "reject") {
          refusal("decode the file", read);
          decodeRefused("sent, and answered with the file", await sendBinary(answered(200, "application/cbor", bytes), "", call));
          return { ran: true, failures };
        }
        const expected = typed(m.result, v.value!);
        const text = paired();
        if (!read.ok) failures.push("decode the file: refused, " + show(read.refusal));
        else {
          const back = call.read(read.value);
          decoded("decode the file", back, expected);
          if (back.ok) {
            const tag = contract.name + m.id[0]!.toUpperCase() + m.id.slice(1) + "Result";
            const node = encodeNode({ id: "", kind: { $type: tag, result: back.value } as unknown as NodeKind });
            const head = '{"id":"","kind":{"$type":' + JSON.stringify(tag) + ',"result":';
            equal("the text of what was read: the paired text", text, node.startsWith(head) && node.endsWith("}}") ? node.slice(head.length, -2) : node);
          }
        }
        decoded("decode the paired text", call.read(text), expected);
        decoded("sent, and answered with the file", await sendBinary(answered(200, "application/cbor", bytes), "", call), expected);
        return { ran: true, failures };
      }
      case "batch/batch": {
        if (v.kind !== "round-trip") return { ran: false, failures };
        const calls = (v.value as { calls: { method: string; schema: number; arguments: Json; key?: string }[] }).calls.map((c) => {
          const m = methodOf(c.method);
          const call = callOf(m, argumentsOf(m, c.arguments)) as Call<unknown>;
          return { m, call, schema: c.schema, key: c.key };
        });
        const text = utf8.decode(bytes);
        equal(
          "the batch written",
          text,
          batchText(calls.map(({ call, schema, key }) => (key === undefined ? { call, schema } : { call, schema, key }))),
        );
        // Sent as a batch when sendBatch would send these calls together, under these versions.
        if (calls.length > 1 && calls.every(({ m, schema }) => schema === Math.max(...m.serves))) {
          const bodies: string[] = [];
          const http: Http = async (request) => {
            bodies.push(request.body);
            return { status: 503, body: "" };
          };
          await sendBatch(
            http,
            "",
            calls.map(({ call, key }): BatchItem<unknown> => (key === undefined ? { call } : { call, key })),
          );
          equal("sent: the batch", [text], bodies);
        }
        return { ran: true, failures };
      }
      case "batch/replies": {
        const methods = (v.methods ?? []).map(methodOf);
        const calls = methods.map((m) => callOf(m) as Call<unknown>);
        const text = utf8.decode(bytes);
        const read = readBatchReply(
          calls.map((c) => c.read),
          text,
        );
        const answered: Http = async () => ({ status: 200, body: text });
        const outcomes = await sendBatch(
          answered,
          "",
          calls.map((call) => ({ call })),
        );
        if (v.kind === "reject") {
          const inner = read.ok ? read.value.find((a) => !a.ok) : undefined;
          refusal("decode the file", inner ?? read);
          // Sent: a fault outside every reply's value and error refuses each call at the path from the root; a fault
          // inside one is that call's alone, at its path from the value or error.
          outcomes.forEach((o, i) => {
            const own = read.ok ? read.value[i] : undefined;
            if (own !== undefined && own.ok) return;
            const expected = { code: v.expected!.code, path: own === undefined ? v.expected!.path : v.expected!.path.slice(3) };
            if (o.ok || o.error.$type !== "decode") failures.push("sent: call " + i + ": expected a decode error, got " + show(o));
            else equal("sent: call " + i, expected, { code: o.error.errors[0]?.code, path: o.error.errors[0]?.path });
          });
          return { ran: true, failures };
        }
        const expected = (v.value as { replies: { case: string; fields: Obj }[] }).replies.map((r, i) =>
          r.case === "result"
            ? { ok: true, value: typed(methods[i]!.result, r.fields["value"]!) }
            : r.case === "done"
              ? { ok: true, value: undefined }
              : { ok: false, error: envelope(r.fields["error"]!) },
        );
        if (!read.ok) failures.push("decode the file: refused, " + show(read.refusal));
        else
          read.value.forEach((a, i) => {
            if (!a.ok) failures.push("decode the file: reply " + i + " refused, " + show(a.refusal));
            else equal("decode the file: reply " + i, expected[i], a.value);
          });
        equal("sent, and answered with the file", expected, outcomes);
        return { ran: true, failures };
      }
      case "stream/stream":
      case "stream/watch": {
        const m = methodOf(v.method);
        const isWatch = v.document === "watch";
        const item = isWatch
          ? (value: unknown): Read<unknown> => readJob(jobReaderOf(m), JSON.stringify(value))
          : (value: unknown): Read<unknown> => {
              const r = callOf(m).readItem!(JSON.stringify(value));
              return r.ok ? r : { ok: false, refusal: r.error.$type === "decode" ? r.error.errors[0]! : { code: "SchemaFault", path: [], expected: "", message: show(r.error) } };
            };
        // The reader, fed the whole body.
        const reader = frameReader(item);
        const fed = reader.feed(bytes);
        const read: Read<unknown[]> = fed.ok ? (() => {
          const end = reader.finish();
          return end.ok ? fed : end;
        })() : fed;
        // The function that sends it, the body arriving a byte at a time.
        const delivered: unknown[] = [];
        let request: { url: string; body: string; headers: Readonly<Record<string, string>> } | undefined;
        const http: StreamHttp = async (r) => {
          request = r;
          async function* body(): AsyncGenerator<Uint8Array> {
            for (const b of bytes) yield Uint8Array.of(b);
          }
          return { status: 200, headers: { "Content-Type": "application/json-seq" }, body: body() };
        };
        const outcome = await (isWatch
          ? watch(http, "", jobReaderOf(m), "h", (j) => delivered.push(j))
          : stream(http, "", callOf(m) as never, (x) => delivered.push(x))
        ).outcome;
        equal("sent: where", isWatch ? "/$watch" : "/" + contract.name + "/" + m.id, request?.url);
        if (!isWatch) equal("sent: the version", String(v.schema), request?.headers["Fuaran-Rpc-Schema"]);
        if (v.kind === "reject") {
          refusal("decode the file", read);
          const unterminated = fed.ok && !read.ok && read.refusal.code === "MissingField";
          if (unterminated) expect("sent: a body with no terminal frame is transport, got " + show(outcome), !outcome.ok && outcome.error.$type === "transport");
          else decodeRefused("sent", outcome);
          return { ran: true, failures };
        }
        const frames = (v.value as { case: string; fields: Obj }[]).map((f) =>
          f.case === "item"
            ? { $type: "item", value: isWatch ? job(m, f.fields["value"]!) : typed(m.result, f.fields["value"]!) }
            : f.case === "end"
              ? { $type: "end" }
              : { $type: "error", error: envelope(f.fields["error"]!) },
        );
        if (!read.ok) failures.push("decode the file: refused, " + show(read.refusal));
        else equal("decode the file", frames, read.value);
        equal(
          "sent: what was delivered",
          frames.filter((f) => f.$type === "item").map((f) => (f as { value: unknown }).value),
          delivered,
        );
        const last = frames[frames.length - 1] as { $type: string; error?: unknown };
        equal("sent: the outcome", last.$type === "end" ? { ok: true, value: undefined } : { ok: false, error: last.error }, outcome);
        return { ran: true, failures };
      }
      case "job/job": {
        const m = methodOf(v.method);
        const text = utf8.decode(bytes);
        const read = readJob(jobReaderOf(m), text);
        const started = await startJob(async () => ({ status: 202, body: text }), "", callOf(m) as never);
        if (v.kind === "reject") {
          refusal("decode the file", read);
          decodeRefused("started, and answered with the file", started);
          return { ran: true, failures };
        }
        const expected = job(m, v.value!);
        if (!read.ok) failures.push("decode the file: refused, " + show(read.refusal));
        else equal("decode the file", expected, read.value);
        decoded("started, and answered with the file", started, expected);
        return { ran: true, failures };
      }
      case "job/handle": {
        if (v.kind !== "round-trip") return { ran: false, failures };
        const handle = (v.value as { handle: string }).handle;
        const text = utf8.decode(bytes);
        equal("the handle document written", text, handleText(handle));
        let body: string | undefined;
        const http: StreamHttp = async (r) => {
          body = r.body;
          throw new Error("the harness reads only the request");
        };
        await watch(http, "", jobReaderOf(contract.methods.find((x) => x.shape === "job")!), handle, () => undefined).outcome;
        equal("sent: the watch's body", text, body);
        return { ran: true, failures };
      }
      default:
        return { ran: false, failures };
    }
  } catch (e) {
    failures.push("raised: " + (e instanceof Error ? e.message : String(e)));
    return { ran: true, failures };
  }
};

// ---- regressions beyond the corpus vectors: large binary payloads, large whole floats and __proto__ fields ----

const cborFloat = (n: number): Uint8Array => {
  if (Math.fround(n) === n) {
    const out = new Uint8Array(5);
    out[0] = 0xfa;
    new DataView(out.buffer).setFloat32(1, n);
    return out;
  }
  const out = new Uint8Array(9);
  out[0] = 0xfb;
  new DataView(out.buffer).setFloat64(1, n);
  return out;
};

const cborBytesHead = (major: number, length: number): Uint8Array => {
  const out = new Uint8Array(5);
  out[0] = (major << 5) | 26;
  new DataView(out.buffer).setUint32(1, length);
  return out;
};

const concatBytes = (parts: readonly Uint8Array[]): Uint8Array => {
  const total = parts.reduce((acc, p) => acc + p.length, 0);
  const out = new Uint8Array(total);
  let offset = 0;
  for (const p of parts) {
    out.set(p, offset);
    offset += p.length;
  }
  return out;
};

/** Read a float reply through the generated codec's strict JSON reader (`CatalogueProbeArguments.ratio`). */
const readFloatReply = (body: string | null): Reply<number> => {
  const invalid: DecodeRefusal = { code: "InvalidJson", path: [], expected: "one JSON value", message: "the reply's body is not one JSON value" };
  if (body === null) return { ok: false, error: { $type: "decode", subject: "reply", errors: [invalid] } };
  const probeDoc =
    '{"id":"","kind":{"$type":"CatalogueProbeArguments","amount":"0","at":"00:00:00","big":"0","blob":"","byDay":[],"count":0,"flag":false,"names":{},"pair":["",0],"ratio":' +
    body +
    ',"status":"Open","tags":[],"wait":"0s"}}';
  const read = decodeNode(probeDoc);
  if (read.ok) return { ok: true, value: (read.value.kind as unknown as { ratio: number }).ratio };
  return { ok: false, error: { $type: "decode", subject: "reply", errors: [read.error] } };
};

type CustomRuntime = {
  readonly binaryResult: typeof binaryResult;
  readonly sendBinary: typeof sendBinary;
};

const loadCustomRuntime = (customIdl: Idl): CustomRuntime => {
  const source = utf8.decode(readFileSync("tests/Fuaran.RPC.Generator.Tests/ts/output/artifacts/catalogue/client.js"));
  const body =
    source
      .replace(/^import\s+.*from\s+"\.\/codec\.js";\r?$/gm, "")
      .replace(/^const contractDocument = .*;\r?$/m, "const contractDocument = customContractDocument;")
      .replace(/^export const (\w+)\s*=/gm, "const $1 =") + "\nreturn { binaryResult, sendBinary };";
  const factory = new Function("decodeNode", "encodeNode", "customContractDocument", body) as (
    dec: typeof decodeNode,
    enc: typeof encodeNode,
    doc: string,
  ) => CustomRuntime;
  return factory(decodeNode, encodeNode, JSON.stringify(customIdl));
};

const regressions = async (fail: (what: string) => void): Promise<void> => {
  const check = (what: string, holds: boolean): void => {
    if (!holds) fail("regression: " + what);
  };

  // (d) 200 KB CBOR bytes/text call and reply without call-stack overflow.
  const size = 200_000;
  const largeBlob = new Uint8Array(size);
  for (let i = 0; i < size; i++) largeBlob[i] = (i * 31) & 255;
  const largeKey = "k".repeat(size);
  const largeText = "a".repeat(size);
  const cborLargeText = concatBytes([cborBytesHead(3, size), new Uint8Array(size).fill(0x61)]);
  const cborLargeBytes = concatBytes([cborBytesHead(2, size), largeBlob]);

  try {
    const probeCall = CatalogueCalls.probe({
      count: 1,
      ratio: 1.5,
      flag: true,
      status: "Open",
      big: 0n,
      amount: "1",
      blob: largeBlob,
      at: "00:00:00",
      wait: "0s",
      pair: ["p", 1],
      byDay: [],
      names: { [largeKey]: "v" },
      tags: [],
    });
    let sentLength = 0;
    const probeOutcome = await sendBinary(
      async (req) => {
        sentLength = req.body.length;
        return { status: 200, headers: { "Content-Type": "application/cbor" }, body: cborLargeText };
      },
      "",
      probeCall,
    );
    check("200 KB CBOR bytes+map-key request and 200 KB CBOR text reply round-trip", probeOutcome.ok && probeOutcome.value === largeText && sentLength > size * 2);
  } catch (e) {
    fail("regression: 200 KB CBOR probe call raised " + (e instanceof Error ? e.message : String(e)));
  }

  try {
    const decodedBytes = binaryResult({ contract: "Catalogue", method: "export" }, cborLargeBytes);
    check("200 KB CBOR bytes reply decodes to canonical base64 JSON text", decodedBytes.ok && decodedBytes.value === JSON.stringify(base64(largeBlob)));
  } catch (e) {
    fail("regression: 200 KB CBOR bytes reply raised " + (e instanceof Error ? e.message : String(e)));
  }

  // (e) float64 >= 2^53 (2^53 = 9007199254740992.0 and 2^57 = 144115188075855872.0) across CBOR, $batch, stream and job.
  const augmentedIdl: Idl = {
    ...idl,
    contracts: [
      {
        ...contract,
        methods: [
          ...contract.methods,
          { id: "measure", arguments: [], result: { $type: "float" }, serves: [1] },
          { id: "protoRequired", arguments: [], result: { $type: "record", name: "ProtoRequired" }, serves: [1] },
          { id: "protoOptional", arguments: [], result: { $type: "record", name: "ProtoOptional" }, serves: [1] },
        ],
      },
    ],
    records: [
      ...idl.records,
      { name: "ProtoInner", fields: [{ name: "x", type: { $type: "str" }, optionality: { $type: "required" } }] },
      {
        name: "ProtoRequired",
        fields: [
          { name: "__proto__", type: { $type: "record", name: "ProtoInner" }, optionality: { $type: "required" } },
          { name: "ok", type: { $type: "int" }, optionality: { $type: "required" } },
        ],
      },
      {
        name: "ProtoOptional",
        fields: [
          { name: "__proto__", type: { $type: "str" }, optionality: { $type: "optional" } },
          { name: "ok", type: { $type: "int" }, optionality: { $type: "required" } },
        ],
      },
    ],
  };
  const custom = loadCustomRuntime(augmentedIdl);

  for (const [label, target, wireText] of [
    ["2^53", 9007199254740992.0, "9007199254740992"],
    ["2^53+2", 9007199254740994.0, "9007199254740994"],
    ["2^57+32", 144115188075855904.0, "1.441151880758559E+17"],
  ] as const) {
    const floatCall: Call<number> = {
      contract: "Catalogue",
      method: "measure",
      route: "Catalogue/measure",
      serves: [1],
      idempotent: true,
      body: "{}",
      read: readFloatReply,
    };

    const binOutcome = await custom.sendBinary(
      async () => ({ status: 200, headers: { "Content-Type": "application/cbor" }, body: cborFloat(target) }),
      "",
      floatCall,
    );
    check("CBOR float64 result " + label + " round-trips", binOutcome.ok && binOutcome.value === target);

    const batchBody = '{"replies":[{"$type":"result","value":' + wireText + '},{"$type":"result","value":' + wireText + "}]}";
    const batchOutcome = await sendBatch(async () => ({ status: 200, body: batchBody }), "", [{ call: floatCall }, { call: floatCall }]);
    check(
      "$batch float64 result " + label + " round-trips",
      batchOutcome[0].ok && batchOutcome[0].value === target && batchOutcome[1].ok && batchOutcome[1].value === target,
    );

    const floatStreamCall: StreamCall<number> = {
      contract: "Catalogue",
      method: "measure",
      route: "Catalogue/measure",
      serves: [1],
      idempotent: true,
      body: "{}",
      readItem: (t) => readFloatReply(t),
    };
    const streamed: number[] = [];
    const streamBytes = ascii('\u001e{"$type":"item","id":0,"value":' + wireText + '}\n\u001e{"$type":"end","id":1}\n');
    const streamOutcome = await stream(
      async () => ({
        status: 200,
        headers: { "Content-Type": "application/json-seq" },
        body: (async function* () {
          yield streamBytes;
        })(),
      }),
      "",
      floatStreamCall,
      (v) => streamed.push(v),
    ).outcome;
    check("stream float64 item " + label + " round-trips", streamOutcome.ok && streamed.length === 1 && streamed[0] === target);

    const floatJobCall: JobCall<number> = {
      contract: "Catalogue",
      method: "measure",
      route: "Catalogue/measure",
      serves: [1],
      idempotent: false,
      body: "{}",
      readResult: readFloatReply,
    };
    const jobText = '{"$type":"succeeded","handle":"job-1","result":' + wireText + "}";
    const jobOutcome = await startJob(async () => ({ status: 202, body: jobText }), "", floatJobCall);
    check(
      "job float64 result " + label + " round-trips",
      jobOutcome.ok && jobOutcome.value.state.$type === "succeeded" && jobOutcome.value.state.result === target,
    );
  }

  // (f) record field named "__proto__" in fieldsOf: CBOR map {"ok": 1, "__proto__": {"x": "safe"}}
  // (keys ordered by encoded CBOR bytes: 0x62 "ok" before 0x69 "__proto__").
  const cborProtoRequired = Uint8Array.from([
    0xa2,
    0x62, 0x6f, 0x6b, 0x01,
    0x69, 0x5f, 0x5f, 0x70, 0x72, 0x6f, 0x74, 0x6f, 0x5f, 0x5f,
    0xa1, 0x61, 0x78, 0x64, 0x73, 0x61, 0x66, 0x65,
  ]);
  const protoReqRead = custom.binaryResult({ contract: "Catalogue", method: "protoRequired" }, cborProtoRequired);
  check(
    'fieldsOf defines a required "__proto__" record field as an own property without prototype mutation',
    protoReqRead.ok && protoReqRead.value === '{"__proto__":{"x":"safe"},"ok":1}' && ({} as Record<string, unknown>)["x"] === undefined,
  );

  const cborProtoOptional = Uint8Array.from([
    0xa2,
    0x62, 0x6f, 0x6b, 0x01,
    0x69, 0x5f, 0x5f, 0x70, 0x72, 0x6f, 0x74, 0x6f, 0x5f, 0x5f,
    0x64, 0x73, 0x61, 0x66, 0x65,
  ]);
  const protoOptRead = custom.binaryResult({ contract: "Catalogue", method: "protoOptional" }, cborProtoOptional);
  check(
    'fieldsOf defines an optional "__proto__" record field as an own property',
    protoOptRead.ok && protoOptRead.value === '{"__proto__":"safe","ok":1}',
  );

  // (f) Closed generic Option<T> and Page<T> direct client calls across JSON and CBOR, plus CBOR depth-513 check order.
  const pageCall = CatalogueCalls.page({
    filter: { $type: "All" },
    cursor: { $type: "None" },
    limit: 20,
  });
  check(
    "CatalogueCalls.page omits default limit and writes Option<str> None in canonical JSON",
    pageCall.body === '{"cursor":{"$type":"None"},"filter":{"$type":"All"}}',
  );
  const samplePageJson =
    '{"featured":{"$type":"Some","value":{"id":"i-1","price":"12.5","status":"Open","tags":["new","sale"]}},"items":[{"id":"i-1","price":"12.5","status":"Open","tags":["new","sale"]}],"next":{"$type":"Some","value":"i-2"}}';
  const pageJsonOutcome = pageCall.read(samplePageJson);
  check(
    "CatalogueCalls.page decodes Page<Item> with nested Option<Item> and Option<str>",
    pageJsonOutcome.ok &&
      pageJsonOutcome.value.items.length === 1 &&
      pageJsonOutcome.value.next.$type === "Some" &&
      pageJsonOutcome.value.next.value === "i-2" &&
      pageJsonOutcome.value.featured.$type === "Some" &&
      pageJsonOutcome.value.featured.value.id === "i-1",
  );

  // Outer 2-element array at depth 512 whose first element is a truncated depth-513 array head: must refuse LimitExceeded.
  const truncatedDepth513 = new Uint8Array(513).fill(0x81);
  truncatedDepth513[511] = 0x82;
  const depth513Outcome = binaryResult({ contract: "Catalogue", method: "find" }, truncatedDepth513);
  check(
    "binaryResult checks depth-513 container limit ahead of truncated item count",
    !depth513Outcome.ok && depth513Outcome.refusal.code === "LimitExceeded" && depth513Outcome.refusal.path.length === 512,
  );
};

// ---- every caller vector of the four profiles, counted against the manifest ----

const main = async (): Promise<number> => {
  let failed = 0;
  const fail = (what: string) => {
    failed++;
    console.log("FAIL corpus " + what);
  };
  if (contractIdentity !== manifest.contract.identity) fail("the client was generated from " + contractIdentity + ", not the fixture contract " + manifest.contract.identity);
  for (const profile of Profiles) {
    const listed = manifest.vectors.filter((v) => v.profile === profile && v.roles.includes(Role));
    let ran = 0;
    for (const v of listed) {
      const r = await run(v);
      if (r.ran) ran++;
      else fail(v.id + ": no direction of the caller runs a " + v.family + " " + v.kind + " vector");
      for (const f of r.failures) fail(v.id + ": " + f);
    }
    if (listed.length === 0) fail(profile + ": the manifest lists no caller vector");
    if (ran !== listed.length) fail(profile + ": the caller ran " + ran + " vectors; the manifest lists " + listed.length);
    console.log("corpus " + Role + " " + profile + ": ran " + ran + " of the " + listed.length + " vectors the manifest lists");
  }
  await regressions(fail);
  return failed;
};

main().then(
  (failed) => {
    console.log("corpus: " + failed + " failure(s)");
    if (failed > 0) process.exitCode = 1;
  },
  (e: unknown) => {
    console.log("FAIL corpus: raised " + String(e));
    process.exitCode = 1;
  },
);
