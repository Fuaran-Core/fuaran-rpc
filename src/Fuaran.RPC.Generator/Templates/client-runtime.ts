// ---------------------------------------------------------------------------------------------------------------
// The client runtime. This part is the same in every generated client: the outcome of a call, how a call is sent
// over HTTP (specification section 5), how an error envelope is read (section 6.9), how a schema version is chosen
// (section 7.4), and the four further profiles: the binary encoding (section 10), batches (section 11), streams
// (section 12) and jobs (section 13). It keeps no state and reaches the network only through the HTTP function it
// is given.
// ---------------------------------------------------------------------------------------------------------------

/** Why a call was not admitted (section 6.2). */
export type RefusalReason = "unknownMethod" | "policy" | "approval";

/** The closed set of categories a rejected call names (section 6.4). */
export type Category = "user" | "validation" | "auth" | "notFound" | "rateLimit" | "system";

/** The one error a call can end in: the seven cases of the error envelope (section 6.1). */
export type CallError =
  | { readonly $type: "refused"; readonly reason: RefusalReason; readonly message: string }
  | { readonly $type: "decode"; readonly subject: "arguments" | "reply"; readonly errors: readonly DecodeRefusal[] }
  | { readonly $type: "rejected"; readonly category: Category; readonly message: string; readonly retryAfterSeconds?: number }
  | { readonly $type: "transport"; readonly message: string; readonly status?: number }
  | { readonly $type: "versionUnsupported"; readonly served: readonly number[]; readonly requested?: number }
  | { readonly $type: "cancelled" }
  | { readonly $type: "declined"; readonly message: string };

/** The outcome of a call: its result, or one error, one level deep. */
export type Reply<T> = { readonly ok: true; readonly value: T } | { readonly ok: false; readonly error: CallError };

/** What a reader of a document answers: the value it read, or the refusal of section 4.13. */
export type Read<T> = { readonly ok: true; readonly value: T } | { readonly ok: false; readonly refusal: DecodeRefusal };

/** One call as a caller holds it before it is sent. Building it sends nothing. */
export type Call<T> = {
  /** The contract's name and the method's id. */
  readonly contract: string;
  readonly method: string;
  /** The path after the base a call is posted to: `<contract>/<method>` (section 5.1). */
  readonly route: string;
  /** The schema versions the method serves, which are the ones this client speaks for it. */
  readonly serves: readonly number[];
  /** Whether the method declares that calling it twice with the same arguments has the effect of calling it once. */
  readonly idempotent: boolean;
  /** The request's body: the arguments document in canonical text (section 5.3). */
  readonly body: string;
  /** Read a reply to a call that ran: the body of a 200, or `null` for a 204 (section 5.7). */
  readonly read: (body: string | null) => Reply<T>;
};

/**
 * One call of a method of shape `stream`, before it is sent (section 12): what a call holds, with a reader of one
 * result where a call has a reader of its reply. `stream` sends it; `send` does not take it.
 */
export type StreamCall<T> = Omit<Call<T>, "read"> & {
  /** Read one item's value, in canonical text, at the method's result type. */
  readonly readItem: (text: string) => Reply<T>;
};

/** How the result of a job of one method is read: what `watch` needs of the method (section 13). */
export type JobReader<T> = {
  /** Read the result of a job that succeeded: its text, or `null` when the document holds none. */
  readonly readResult: (text: string | null) => Reply<T>;
};

/** One start of a job of a method of shape `job`, before it is sent (section 13.1). `startJob` sends it. */
export type JobCall<T> = Omit<Call<T>, "read"> & JobReader<T>;

/** The state of a job (section 13.3). `succeeded` and `failed` are terminal. */
export type JobState<T> =
  | { readonly $type: "queued" }
  | { readonly $type: "running"; readonly progress?: number }
  | { readonly $type: "succeeded"; readonly result: T }
  | { readonly $type: "failed"; readonly error: CallError };

/** A job as its document states it: its handle and its state (section 13.3). */
export type Job<T> = { readonly handle: string; readonly state: JobState<T> };

/** One frame of a stream (section 12.3): an item, the end, or the failure that ended it. */
export type Frame<T> = { readonly $type: "item"; readonly value: T } | { readonly $type: "end" } | { readonly $type: "error"; readonly error: CallError };

/** A request of this binding, and the part of a response a caller reads. */
export type HttpRequest = { readonly method: "POST"; readonly url: string; readonly headers: Readonly<Record<string, string>>; readonly body: string };
export type HttpResponse = { readonly status: number; readonly body: string };

/** How a request is sent. It answers every response, whatever its status, and rejects when none arrived. */
export type Http = (request: HttpRequest) => Promise<HttpResponse>;

/** A request of the binary profile (section 10.5), and its response, whose body is bytes and whose header fields are read. */
export type BinaryHttpRequest = { readonly method: "POST"; readonly url: string; readonly headers: Readonly<Record<string, string>>; readonly body: Uint8Array };
export type BinaryHttpResponse = { readonly status: number; readonly headers: Readonly<Record<string, string>>; readonly body: Uint8Array };

/** How a request whose body is bytes is sent: as `Http`, with bytes for text. */
export type BinaryHttp = (request: BinaryHttpRequest) => Promise<BinaryHttpResponse>;

/** What abandons a request in flight: the signal of an `AbortController`, which `fetch` takes as it is. */
export type StopSignal = { readonly aborted: boolean; addEventListener(type: "abort", listener: () => void): void };

/** The response to a request whose body is read as it arrives: a stream or a watch. */
export type StreamHttpResponse = { readonly status: number; readonly headers: Readonly<Record<string, string>>; readonly body: AsyncIterable<Uint8Array> };

/**
 * How a request whose reply is read as it arrives is sent. `signal` is aborted when the caller stops the stream;
 * the function hands it to whatever sends the request (`fetch(url, { signal })`), so that stopping closes the
 * response and the connection under it (section 12.6).
 */
export type StreamHttp = (request: HttpRequest, signal: StopSignal) => Promise<StreamHttpResponse>;

/** A stream or a watch under way: `stop` abandons it, and `outcome` is how it ended (`cancelled` once stopped). */
export type Running = { readonly stop: () => void; readonly outcome: Promise<Reply<void>> };

/** One call to send in a batch (section 11), with its idempotency key when it has one (section 11.4). */
export type BatchItem<T> = { readonly call: Call<T>; readonly key?: string };

/** The outcome of each call of a batch, in the order of the calls, each at its own result type. */
export type BatchReplies<I extends readonly BatchItem<unknown>[]> = { -readonly [K in keyof I]: I[K] extends BatchItem<infer T> ? Reply<T> : never };

declare const AbortController: new () => { readonly signal: StopSignal; abort(): void };

type Path = readonly (string | number)[];

const fail = <T>(error: CallError): Reply<T> => ({ ok: false, error });
const refuse = <T>(code: DecodeRefusal["code"], path: Path, expected: string, message: string): Read<T> => ({ ok: false, refusal: { code, path: [...path], expected, message } });
const under = (prefix: Path, refusal: DecodeRefusal): DecodeRefusal => ({ ...refusal, path: [...prefix, ...refusal.path] });
const decodeError = (subject: "arguments" | "reply", refusal: DecodeRefusal): CallError => ({ $type: "decode", subject, errors: [refusal] });

const isObject = (v: unknown): v is Record<string, unknown> => typeof v === "object" && v !== null && !Array.isArray(v);
const isInteger = (v: unknown): v is number => typeof v === "number" && Number.isInteger(v);
const has = (o: Record<string, unknown>, name: string): boolean => Object.prototype.hasOwnProperty.call(o, name);

const decodeCodes = ["InvalidJson", "MissingField", "WrongKind", "UnknownTag", "OutOfRange", "UndeclaredMember", "LimitExceeded", "NotAdmitted", "SchemaFault"] as const;

/** A text read as one JSON value, or `undefined`. `JSON.parse` is more lenient than section 2.6 in two places: it reads a repeated member and an integer past 2^53. */
const parsed = (text: string): { readonly value: unknown } | undefined => {
  try {
    return { value: JSON.parse(text) as unknown };
  } catch {
    return undefined;
  }
};

const invalidText = <T>(path: Path, what: string): Read<T> => refuse("InvalidJson", path, what, "a text that is not one JSON value");

/** A member of an object that must be there: its value, or `MissingField` at its path. */
const required = (o: Record<string, unknown>, at: Path, name: string): Read<unknown> =>
  has(o, name) ? { ok: true, value: o[name] } : refuse("MissingField", [...at, name], "the member " + name, "no such member");

const stringAt = (o: Record<string, unknown>, at: Path, name: string): Read<string> => {
  const v = required(o, at, name);
  if (!v.ok) return v;
  return typeof v.value === "string" ? { ok: true, value: v.value } : refuse("WrongKind", [...at, name], "a string", "another JSON value");
};

/** A string of a closed set: `WrongKind` when it is not a string, `UnknownTag` when it is not one of the set. */
const tagAt = <S extends string>(o: Record<string, unknown>, at: Path, name: string, set: readonly S[]): Read<S> => {
  const s = stringAt(o, at, name);
  if (!s.ok) return s;
  return (set as readonly string[]).includes(s.value) ? { ok: true, value: s.value as S } : refuse("UnknownTag", [...at, name], "one of " + set.join(", "), s.value);
};

const objectAt = (v: unknown, at: Path, what: string): Read<Record<string, unknown>> =>
  isObject(v) ? { ok: true, value: v } : refuse("WrongKind", at, what + ", an object", "another JSON value");

/** One refusal inside a `decode` envelope (section 6.3), at its path from the envelope's root. */
const refusalAt = (v: unknown, at: Path): Read<DecodeRefusal> => {
  const o = objectAt(v, at, "a refusal");
  if (!o.ok) return o;
  const code = tagAt(o.value, at, "code", decodeCodes);
  if (!code.ok) return code;
  const expected = stringAt(o.value, at, "expected");
  if (!expected.ok) return expected;
  const message = stringAt(o.value, at, "message");
  if (!message.ok) return message;
  const path = required(o.value, at, "path");
  if (!path.ok) return path;
  if (!Array.isArray(path.value)) return refuse("WrongKind", [...at, "path"], "an array", "another JSON value");
  const steps: Array<string | number> = [];
  for (const [i, step] of path.value.entries()) {
    if (typeof step === "string") steps.push(step);
    else if (!isInteger(step)) return refuse("WrongKind", [...at, "path", i], "a member name or an index", "another JSON value");
    else if (step < 0) return refuse("OutOfRange", [...at, "path", i], "an index from zero", String(step));
    else steps.push(step);
  }
  return { ok: true, value: { code: code.value, expected: expected.value, message: message.value, path: steps } };
};

/**
 * Read an error envelope from its JSON value (section 6.9), at paths from `at`. A member this version does not
 * define is ignored; everything else is strict, and refused with the codes section 6.9 gives.
 */
const envelopeAt = (j: unknown, at: Path): Read<CallError> => {
  const o = objectAt(j, at, "an error envelope");
  if (!o.ok) return o;
  const e = o.value;
  const t = tagAt(e, at, "$type", ["refused", "decode", "rejected", "transport", "versionUnsupported", "cancelled", "declined"] as const);
  if (!t.ok) return t;
  switch (t.value) {
    case "refused": {
      const message = stringAt(e, at, "message");
      if (!message.ok) return message;
      const reason = tagAt(e, at, "reason", ["unknownMethod", "policy", "approval"] as const);
      return reason.ok ? { ok: true, value: { $type: "refused", reason: reason.value, message: message.value } } : reason;
    }
    case "decode": {
      const errors = required(e, at, "errors");
      if (!errors.ok) return errors;
      if (!Array.isArray(errors.value)) return refuse("WrongKind", [...at, "errors"], "an array", "another JSON value");
      if (errors.value.length === 0) return refuse("OutOfRange", [...at, "errors"], "one refusal or more", "none");
      const read: DecodeRefusal[] = [];
      for (const [i, item] of errors.value.entries()) {
        const refusal = refusalAt(item, [...at, "errors", i]);
        if (!refusal.ok) return refusal;
        read.push(refusal.value);
      }
      const subject = tagAt(e, at, "subject", ["arguments", "reply"] as const);
      return subject.ok ? { ok: true, value: { $type: "decode", subject: subject.value, errors: read } } : subject;
    }
    case "rejected": {
      const category = tagAt(e, at, "category", ["user", "validation", "auth", "notFound", "rateLimit", "system"] as const);
      if (!category.ok) return category;
      const message = stringAt(e, at, "message");
      if (!message.ok) return message;
      if (category.value !== "rateLimit") return { ok: true, value: { $type: "rejected", category: category.value, message: message.value } };
      const retry = required(e, at, "retryAfterSeconds");
      if (!retry.ok) return retry;
      if (!isInteger(retry.value)) return refuse("WrongKind", [...at, "retryAfterSeconds"], "an integer", "another JSON value");
      if (retry.value <= 0) return refuse("OutOfRange", [...at, "retryAfterSeconds"], "a positive integer", String(retry.value));
      return { ok: true, value: { $type: "rejected", category: "rateLimit", message: message.value, retryAfterSeconds: retry.value } };
    }
    case "transport": {
      const message = stringAt(e, at, "message");
      if (!message.ok) return message;
      if (!has(e, "status")) return { ok: true, value: { $type: "transport", message: message.value } };
      const status = e["status"];
      if (!isInteger(status)) return refuse("WrongKind", [...at, "status"], "an integer", "another JSON value");
      if (status < 100 || status > 599) return refuse("OutOfRange", [...at, "status"], "a status from 100 to 599", String(status));
      return { ok: true, value: { $type: "transport", message: message.value, status } };
    }
    case "versionUnsupported": {
      let requested: number | undefined;
      if (has(e, "requested")) {
        const r = e["requested"];
        if (!isInteger(r)) return refuse("WrongKind", [...at, "requested"], "an integer", "another JSON value");
        if (r <= 0) return refuse("OutOfRange", [...at, "requested"], "a positive integer", String(r));
        requested = r;
      }
      const served = required(e, at, "served");
      if (!served.ok) return served;
      if (!Array.isArray(served.value)) return refuse("WrongKind", [...at, "served"], "an array", "another JSON value");
      const versions: number[] = [];
      for (const [i, v] of served.value.entries()) {
        if (!isInteger(v)) return refuse("WrongKind", [...at, "served", i], "an integer", "another JSON value");
        versions.push(v);
      }
      if (versions.length === 0 || versions.some((v, i) => v <= 0 || (i > 0 && v <= versions[i - 1]!)))
        return refuse("OutOfRange", [...at, "served"], "positive versions, ascending, at least one", JSON.stringify(versions));
      return {
        ok: true,
        value: requested === undefined ? { $type: "versionUnsupported", served: versions } : { $type: "versionUnsupported", served: versions, requested },
      };
    }
    case "cancelled":
      return { ok: true, value: { $type: "cancelled" } };
    case "declined": {
      const message = stringAt(e, at, "message");
      return message.ok ? { ok: true, value: { $type: "declined", message: message.value } } : message;
    }
  }
};

/**
 * Read an error envelope (section 6.9), or `undefined` for a text that is not one. A member this version does not
 * define is ignored; everything else is strict. The text is read with `JSON.parse`, which is more lenient than
 * section 2.6 in two places: it reads a repeated member and an integer past 2^53.
 */
export const readEnvelope = (text: string): CallError | undefined => {
  const j = parsed(text);
  const read = j === undefined ? undefined : envelopeAt(j.value, []);
  return read !== undefined && read.ok ? read.value : undefined;
};

const nodeHead = (tag: string): string => '{"id":"","kind":{' + JSON.stringify(discriminator) + ":" + JSON.stringify(tag);

/**
 * The arguments document of a method (section 5.3) in canonical text. The codec writes a method's arguments as a
 * node whose kind holds them behind its discriminator, which sorts ahead of every argument name; the document is
 * that kind's object without the discriminator.
 */
const argumentsText = (tag: string, args: object): string => {
  const node = encodeNode({ id: "", kind: { [discriminator]: tag, ...args } as unknown as NodeKind });
  const head = nodeHead(tag);
  const rest = node.startsWith(head) && node.endsWith("}}") ? node.slice(head.length, node.length - 2) : undefined;
  if (rest === "") return "{}";
  if (rest === undefined || !rest.startsWith(",")) throw new Error("the codec wrote the arguments of " + tag + " in a layout this client does not know");
  return "{" + rest.slice(1) + "}";
};

/**
 * Read the body of a reply at a method's declared result type (section 5.7): the codec reads a result as the one
 * member `result` of a kind, so the body is read inside one. A body that is absent, empty or not one JSON value is
 * `InvalidJson` at the empty path.
 *
 * This reader is more lenient than the specification in one place: a member the result's type does not declare
 * is ignored, where section 3.5 refuses it as `UndeclaredMember`. The codec beneath has no strict reader. A
 * caller that must refuse such a reply reads it with a host that does.
 */
const resultOf = <T>(tag: string, body: string | null): Reply<T> => {
  const refused = (errors: readonly DecodeRefusal[]): Reply<T> => fail({ $type: "decode", subject: "reply", errors });
  const invalid: DecodeRefusal = { code: "InvalidJson", path: [], expected: "one JSON value", message: "the reply's body is not one JSON value" };
  if (body === null || parsed(body) === undefined) return refused([invalid]);
  const read = decodeNode(nodeHead(tag) + ',"result":' + body + "}}");
  if (read.ok) return { ok: true, value: (read.value.kind as unknown as { result: T }).result };
  const path = read.error.path;
  const below = path.length >= 2 && path[0] === "kind" && path[1] === "result" ? path.slice(2) : path;
  return refused([{ ...read.error, path: below }]);
};

/** The reply of a method that answers nothing: the call succeeded, and no body is read (section 5.7). */
const nothing = (): Reply<void> => ({ ok: true, value: undefined });

/** The value a reader of a reply refused, as a refusal: the first error of a `decode`, or the error itself in words. */
const refusalOfReply = (error: CallError): DecodeRefusal =>
  error.$type === "decode" && error.errors[0] !== undefined
    ? error.errors[0]
    : { code: "SchemaFault", path: [], expected: "a value the caller's reader reads", message: JSON.stringify(error) };

/** A header field's value, its name compared without case. */
const field = (headers: Readonly<Record<string, string>>, name: string): string | undefined => {
  const wanted = name.toLowerCase();
  for (const [key, value] of Object.entries(headers)) if (key.toLowerCase() === wanted) return value;
  return undefined;
};

/** The media type of a `Content-Type` field: before any parameter, without case. */
const mediaType = (headers: Readonly<Record<string, string>>): string | undefined => field(headers, "Content-Type")?.split(";")[0]?.trim().toLowerCase();

const transportOf = (message: string, status: number): CallError =>
  isInteger(status) && status >= 100 && status <= 599 ? { $type: "transport", message, status } : { $type: "transport", message };

/** The outcome of a reply that is not read as a success: its envelope, or `transport` with its status when it is none. */
const failure = <T>(status: number, body: string): Reply<T> => {
  const envelope = readEnvelope(body);
  return fail(envelope ?? transportOf("the reply is not an error envelope of this binding", status));
};

const message = (e: unknown): string => (e instanceof Error ? e.message : String(e));

/** The highest schema version a method serves, or `undefined` when it declares none. */
const firstVersion = (serves: readonly number[]): number | undefined => {
  let max: number | undefined;
  for (const v of serves) if (isInteger(v) && v > 0 && (max === undefined || v > max)) max = v;
  return max;
};

/**
 * One attempt sequence under the highest schema version the method serves, and after `versionUnsupported` one more
 * under the highest version the envelope says is served and the method serves too, the first request not having
 * run; the answer to that second request is the outcome, whatever it is (section 7.4). When `serves` holds no
 * positive schema version, the call ends unsent in `versionUnsupported`.
 */
const negotiated = async <T>(serves: readonly number[], at: (version: number) => Promise<Reply<T>>): Promise<Reply<T>> => {
  const version = firstVersion(serves);
  if (version === undefined) return fail({ $type: "versionUnsupported", served: [] });
  const outcome = await at(version);
  if (outcome.ok || outcome.error.$type !== "versionUnsupported") return outcome;
  const served = outcome.error.served;
  const next = firstVersion(serves.filter((v) => served.includes(v)));
  return next !== undefined && next !== version ? at(next) : outcome;
};

const jsonHeaders = (version: number | undefined, accept: string, extra: Readonly<Record<string, string>>): Record<string, string> => ({
  ...extra,
  "Content-Type": "application/json",
  ...(version === undefined ? {} : { "Fuaran-Rpc-Schema": String(version) }),
  Accept: accept,
});

/** Post a call's body once and read the response: `success` reads the statuses it knows, and any other is a failure. */
const exchange = async <T>(
  http: Http,
  url: string,
  headers: Record<string, string>,
  body: string,
  success: (status: number, body: string) => Reply<T> | undefined,
): Promise<Reply<T>> => {
  let response: HttpResponse;
  try {
    response = await http({ method: "POST", url, headers, body });
  } catch (e) {
    return fail({ $type: "transport", message: message(e) });
  }
  return success(response.status, response.body) ?? failure(response.status, response.body);
};

const replyOf =
  <T>(call: Call<T>) =>
  (status: number, body: string): Reply<T> | undefined =>
    status === 200 ? call.read(body) : status === 204 ? call.read(null) : undefined;

/** An idempotency key (section 11.4): one to 256 characters, each an ASCII letter, a digit, `-`, `.`, `_` or `~`. */
const isKey = (key: string): boolean => /^[A-Za-z0-9._~-]{1,256}$/.test(key);

const keyRefused = (key: string): CallError =>
  decodeError("arguments", { code: "OutOfRange", path: [], expected: "an idempotency key of section 11.4, no other call's", message: key });

/** A call sent alone (section 5), under its negotiated version, with its key in `Fuaran-Rpc-Idempotency-Key` when it has one. */
const alone = <T>(http: Http, base: string, call: Call<T>, key: string | undefined, version?: number): Promise<Reply<T>> => {
  const extra: Record<string, string> = key === undefined ? {} : { "Fuaran-Rpc-Idempotency-Key": key };
  const at = (v: number) => exchange(http, base + "/" + call.route, jsonHeaders(v, "application/json", extra), call.body, replyOf(call));
  return version === undefined ? negotiated(call.serves, at) : at(version);
};

/**
 * Send a call (section 5) and answer its outcome. `base` is where the host mounts its methods, with no trailing
 * solidus. The call goes out under the highest schema version the method serves; when the server answers
 * `versionUnsupported` with a version this client also speaks, the call is sent once more under the highest such
 * version (section 7.4). Nothing else is sent again: whether to retry a call is the caller's decision.
 */
export const send = <T>(http: Http, base: string, call: Call<T>): Promise<Reply<T>> => alone(http, base, call, undefined);

// ---- text, bytes and base64 ----

/** The UTF-8 bytes of a text. An unpaired surrogate, which has none, is written as U+FFFD. */
const utf8 = (text: string): Uint8Array => {
  const out: number[] = [];
  for (const ch of text) {
    let c = ch.codePointAt(0)!;
    if (c >= 0xd800 && c <= 0xdfff) c = 0xfffd;
    if (c < 0x80) out.push(c);
    else if (c < 0x800) out.push(0xc0 | (c >> 6), 0x80 | (c & 63));
    else if (c < 0x10000) out.push(0xe0 | (c >> 12), 0x80 | ((c >> 6) & 63), 0x80 | (c & 63));
    else out.push(0xf0 | (c >> 18), 0x80 | ((c >> 12) & 63), 0x80 | ((c >> 6) & 63), 0x80 | (c & 63));
  }
  return Uint8Array.from(out);
};

/** The text of well-formed UTF-8 bytes, or `undefined`: no overlong form, no surrogate, nothing above U+10FFFF. */
const textOf = (bytes: Uint8Array): string | undefined => {
  let out = "";
  let i = 0;
  while (i < bytes.length) {
    const b = bytes[i]!;
    const width = b < 0x80 ? 1 : b >= 0xc2 && b <= 0xdf ? 2 : b >= 0xe0 && b <= 0xef ? 3 : b >= 0xf0 && b <= 0xf4 ? 4 : 0;
    if (width === 0 || i + width > bytes.length) return undefined;
    let c = width === 1 ? b : b & (0xff >> (width + 1));
    for (let k = 1; k < width; k++) {
      const next = bytes[i + k]!;
      if ((next & 0xc0) !== 0x80) return undefined;
      c = (c << 6) | (next & 63);
    }
    if ((width === 3 && (c < 0x800 || (c >= 0xd800 && c <= 0xdfff))) || (width === 4 && (c < 0x10000 || c > 0x10ffff))) return undefined;
    out += String.fromCodePoint(c);
    i += width;
  }
  return out;
};

const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

/** Bytes in base64 by RFC 4648 section 4, with padding (section 4.6). */
const base64 = (bytes: Uint8Array): string => {
  let out = "";
  for (let i = 0; i < bytes.length; i += 3) {
    const n = (bytes[i]! << 16) | ((bytes[i + 1] ?? 0) << 8) | (bytes[i + 2] ?? 0);
    const left = bytes.length - i;
    out += alphabet[(n >> 18) & 63]! + alphabet[(n >> 12) & 63]! + (left > 1 ? alphabet[(n >> 6) & 63]! : "=") + (left > 2 ? alphabet[n & 63]! : "=");
  }
  return out;
};

/** The bytes of a base64 text in the one spelling of section 4.6, or `undefined`. */
const unbase64 = (text: string): Uint8Array | undefined => {
  if (text.length % 4 !== 0 || !/^[A-Za-z0-9+/]*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$/.test(text)) return undefined;
  const out: number[] = [];
  for (let i = 0; i < text.length; i += 4) {
    const digits = [...text.slice(i, i + 4)].map((ch) => (ch === "=" ? 0 : alphabet.indexOf(ch)));
    const n = (digits[0]! << 18) | (digits[1]! << 12) | (digits[2]! << 6) | digits[3]!;
    const pad = text.slice(i, i + 4).split("=").length - 1;
    out.push((n >> 16) & 255);
    if (pad < 2) out.push((n >> 8) & 255);
    if (pad < 1) out.push(n & 255);
    if ((pad === 1 && (n & 255) !== 0) || (pad === 2 && (n & 0xffff) !== 0)) return undefined;
  }
  return Uint8Array.from(out);
};

// ---- the binary encoding (section 10) ----
//
// The reader and the writer are shipped here, once, and are driven by the declared types of the contract document
// the generator embeds beside this runtime: a binary document is read to the JSON value whose canonical text it is
// the image of (section 10.1), which the codec then reads as it reads a reply in JSON; and a call's arguments
// document, in canonical text, is written as its binary document.

type IdlType = { readonly $type: string; readonly name?: string; readonly args?: readonly IdlType[]; readonly of?: IdlType | readonly IdlType[]; readonly values?: IdlType; readonly keys?: IdlType };
type IdlField = { readonly name: string; readonly type: IdlType; readonly optionality: { readonly $type: string } };
type IdlMethod = { readonly id: string; readonly arguments: readonly IdlField[]; readonly result: IdlType; readonly alone?: boolean };
type IdlDocument = {
  readonly contracts: readonly { readonly name: string; readonly methods: readonly IdlMethod[] }[];
  readonly records: readonly { readonly name: string; readonly params?: readonly string[]; readonly fields: readonly IdlField[] }[];
  readonly enums: readonly { readonly name: string; readonly cases: readonly string[] }[];
  readonly unions: readonly { readonly name: string; readonly params?: readonly string[]; readonly cases: readonly { readonly tag: string; readonly fields: readonly IdlField[] }[] }[];
};

let declaration: IdlDocument | undefined;
const idl = (): IdlDocument => (declaration ??= JSON.parse(contractDocument) as IdlDocument);

const methodOf = (contract: string, method: string): IdlMethod => {
  const found = idl()
    .contracts.find((c) => c.name === contract)
    ?.methods.find((m) => m.id === method);
  if (found === undefined) throw new Error("the contract document declares no method " + contract + "." + method);
  return found;
};

const named = <D extends { readonly name: string }>(list: readonly D[], name: string | undefined): D => {
  const found = list.find((d) => d.name === name);
  if (found === undefined) throw new Error("the contract document declares no type " + String(name));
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
      return { ...t, of: (t.of as readonly IdlType[]).map((x) => substituteType(x, bindings)) };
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

const bindParams = (decl: { readonly name: string; readonly params?: readonly string[] }, args?: readonly IdlType[]): ReadonlyMap<string, IdlType> | undefined => {
  const params = decl.params ?? [];
  const given = args ?? [];
  if (params.length !== given.length) throw new Error("'" + decl.name + "' declares " + params.length + " type parameter(s), got " + given.length);
  return params.length === 0 ? undefined : new Map(params.map((p, i) => [p, given[i]!]));
};

const instantiateFields = (fields: readonly IdlField[], bindings: ReadonlyMap<string, IdlType> | undefined): readonly IdlField[] =>
  bindings === undefined ? fields : fields.map((f) => ({ ...f, type: substituteType(f.type, bindings) }));

/** An item of the binary encoding (section 10.2), read from its one spelling. */
type Item =
  | { readonly k: "int"; readonly v: bigint }
  | { readonly k: "float"; readonly v: number }
  | { readonly k: "text"; readonly v: string }
  | { readonly k: "bytes"; readonly v: Uint8Array }
  | { readonly k: "bool"; readonly v: boolean }
  | { readonly k: "array"; readonly v: readonly Item[] }
  | { readonly k: "map"; readonly v: readonly (readonly [string, Item])[] };

/** A refusal raised inside the binary reader or writer, and answered at its edge. */
class Refused {
  constructor(readonly refusal: DecodeRefusal) {}
}

const raise = (code: DecodeRefusal["code"], path: Path, expected: string, message: string): never => {
  throw new Refused({ code, path: [...path], expected, message });
};

const MaxDepth = 512;

/** A half-precision float's value. */
const fromHalf = (h: number): number => {
  const sign = h & 0x8000 ? -1 : 1;
  const e = (h >> 10) & 31;
  const f = h & 1023;
  if (e === 0) return sign * f * 2 ** -24;
  if (e === 31) return f === 0 ? sign * Infinity : NaN;
  return sign * (1 + f / 1024) * 2 ** (e - 15);
};

/** The half-precision bits of a value that a half holds exactly, or `undefined`. Zero is the positive zero. */
const halfOf = (x: number): number | undefined => {
  if (x === 0) return 0;
  if (Number.isNaN(x)) return 0x7e00;
  if (!Number.isFinite(x)) return x > 0 ? 0x7c00 : 0xfc00;
  const sign = x < 0 ? 0x8000 : 0;
  const a = Math.abs(x);
  const subnormal = a * 2 ** 24;
  if (subnormal < 1024) return Number.isInteger(subnormal) ? sign | subnormal : undefined;
  let e = Math.floor(Math.log2(a));
  if (2 ** e > a) e--;
  if (2 ** (e + 1) <= a) e++;
  if (e > 15) return undefined;
  const f = (a / 2 ** e - 1) * 1024;
  return Number.isInteger(f) ? sign | ((e + 15) << 10) | f : undefined;
};

const lessBytes = (a: Uint8Array, b: Uint8Array): boolean => {
  for (let i = 0; i < Math.min(a.length, b.length); i++) if (a[i] !== b[i]) return a[i]! < b[i]!;
  return a.length < b.length;
};

/** Read bytes as one item in its one spelling (section 10.2): `InvalidJson` at the empty path for anything else. */
const readItem = (bytes: Uint8Array): Item => {
  let at = 0;
  const invalid = (why: string): never => raise("InvalidJson", [], "one item of the binary encoding, in its one spelling", why);
  const take = (n: number): Uint8Array => {
    if (at + n > bytes.length) invalid("the bytes end inside an item");
    const slice = bytes.subarray(at, at + n);
    at += n;
    return slice;
  };
  const view = (n: number): DataView => {
    const slice = take(n);
    return new DataView(slice.buffer, slice.byteOffset, n);
  };
  const argument = (info: number): bigint => {
    if (info < 24) return BigInt(info);
    if (info === 24) {
      const v = take(1)[0]!;
      if (v < 24) invalid("a head that is not in its fewest bytes");
      return BigInt(v);
    }
    if (info === 25) {
      const v = view(2).getUint16(0);
      if (v < 0x100) invalid("a head that is not in its fewest bytes");
      return BigInt(v);
    }
    if (info === 26) {
      const v = view(4).getUint32(0);
      if (v < 0x10000) invalid("a head that is not in its fewest bytes");
      return BigInt(v);
    }
    if (info === 27) {
      const v = view(8).getBigUint64(0);
      if (v < 0x100000000n) invalid("a head that is not in its fewest bytes");
      return v;
    }
    return info === 31 ? invalid("an indefinite length") : invalid("a reserved head");
  };
  const length = (info: number): number => {
    const n = argument(info);
    if (n > BigInt(bytes.length - at)) invalid("a length past the end of the bytes");
    return Number(n);
  };
  const item = (path: Path, depth: number): Item => {
    if (at >= bytes.length) invalid("no item where one is due");
    const head = bytes[at++]!;
    const major = head >> 5;
    const info = head & 31;
    switch (major) {
      case 0:
        return { k: "int", v: argument(info) };
      case 1:
        return { k: "int", v: -1n - argument(info) };
      case 2:
        return { k: "bytes", v: Uint8Array.from(take(length(info))) };
      case 3: {
        const text = textOf(take(length(info)));
        return text === undefined ? invalid("a text string that is not well-formed UTF-8") : { k: "text", v: text };
      }
      case 4: {
        const n = argument(info);
        if (depth >= MaxDepth) raise("LimitExceeded", path, "arrays and maps nested at most 512 deep", "a deeper one");
        const items: Item[] = [];
        for (let i = 0n; i < n; i++) items.push(item([...path, Number(i)], depth + 1));
        return { k: "array", v: items };
      }
      case 5: {
        const n = argument(info);
        if (depth >= MaxDepth) raise("LimitExceeded", path, "arrays and maps nested at most 512 deep", "a deeper one");
        const entries: (readonly [string, Item])[] = [];
        let previous: Uint8Array | undefined;
        for (let i = 0n; i < n; i++) {
          const start = at;
          if (at >= bytes.length) invalid("no key where one is due");
          if (bytes[at]! >> 5 !== 3) invalid("a map key that is not a text string");
          const key = item(path, depth + 1);
          const spelling = bytes.subarray(start, at);
          if (previous !== undefined && !lessBytes(previous, spelling)) invalid("map keys that are repeated or not in the order of their bytes");
          previous = spelling;
          entries.push([(key as { readonly v: string }).v, item([...path, (key as { readonly v: string }).v], depth + 1)]);
        }
        return { k: "map", v: entries };
      }
      case 6:
        return invalid("a tag");
      default: {
        if (info === 20) return { k: "bool", v: false };
        if (info === 21) return { k: "bool", v: true };
        if (info === 25) {
          const bits = view(2).getUint16(0);
          const v = fromHalf(bits);
          if (Number.isNaN(v) && bits !== 0x7e00) invalid("a not-a-number other than f9 7e 00");
          if (Object.is(v, -0)) invalid("a negative zero");
          return { k: "float", v };
        }
        if (info === 26) {
          const v = view(4).getFloat32(0);
          if (Number.isNaN(v)) invalid("a not-a-number other than f9 7e 00");
          if (Object.is(v, -0)) invalid("a negative zero");
          if (halfOf(v) !== undefined) invalid("a float that is not in the shortest width that holds it");
          return { k: "float", v };
        }
        if (info === 27) {
          const v = view(8).getFloat64(0);
          if (Number.isNaN(v)) invalid("a not-a-number other than f9 7e 00");
          if (Object.is(v, -0)) invalid("a negative zero");
          if (Math.fround(v) === v) invalid("a float that is not in the shortest width that holds it");
          return { k: "float", v };
        }
        return invalid("a simple value other than true and false");
      }
    }
  };
  if (bytes.length === 0) invalid("no bytes");
  const read = item([], 0);
  if (at !== bytes.length) invalid("bytes after the item");
  return read;
};

const kindOf = (item: Item): string => ({ int: "an integer", float: "a float", text: "a text string", bytes: "a byte string", bool: "true or false", array: "an array", map: "a map" })[item.k];

const wrongKind = (path: Path, expected: string, item: Item): never => raise("WrongKind", path, expected, kindOf(item));

const int64Min = -(2n ** 63n);
const int64Max = 2n ** 63n - 1n;
const ticksPerSecond = 10_000_000n;
const lastTimeOfDay = 863_999_999_999n;

const fraction = (ticks: bigint): string => {
  const digits = ticks.toString().padStart(7, "0").replace(/0+$/, "");
  return digits === "" ? "" : "." + digits;
};

const timeOfDayText = (ticks: bigint): string => {
  const seconds = ticks / ticksPerSecond;
  const two = (n: bigint) => n.toString().padStart(2, "0");
  return two(seconds / 3600n) + ":" + two((seconds / 60n) % 60n) + ":" + two(seconds % 60n) + fraction(ticks % ticksPerSecond);
};

const durationText = (ticks: bigint): string => {
  const magnitude = ticks < 0n ? -ticks : ticks;
  return (ticks < 0n ? "-" : "") + (magnitude / ticksPerSecond).toString() + fraction(magnitude % ticksPerSecond) + "s";
};

const ticksOfFraction = (digits: string | undefined): bigint => BigInt((digits ?? "").padEnd(7, "0"));

const timeOfDayTicks = (text: string): bigint | undefined => {
  const m = /^([01]\d|2[0-3]):([0-5]\d):([0-5]\d)(?:\.(\d{0,6}[1-9]))?$/.exec(text);
  return m === null ? undefined : ((BigInt(m[1]!) * 60n + BigInt(m[2]!)) * 60n + BigInt(m[3]!)) * ticksPerSecond + ticksOfFraction(m[4]);
};

const durationTicks = (text: string): bigint | undefined => {
  const m = /^(-?)(0|[1-9]\d*)(?:\.(\d{0,6}[1-9]))?s$/.exec(text);
  if (m === null || text === "-0s") return undefined;
  const magnitude = BigInt(m[2]!) * ticksPerSecond + ticksOfFraction(m[3]);
  const ticks = m[1] === "-" ? -magnitude : magnitude;
  return ticks < int64Min || ticks > int64Max ? undefined : ticks;
};

const isInt64Text = (text: string): boolean => /^(0|-?[1-9]\d*)$/.test(text) && BigInt(text) >= int64Min && BigInt(text) <= int64Max;
const isDecimalText = (text: string): boolean => /^-?(0|[1-9]\d*)(\.\d*[1-9])?$/.test(text) && text !== "-0";

/** A resizable `Uint8Array` sink so large text, byte and stream chunks never spread onto the JS call stack. */
class ByteWriter {
  private buf = new Uint8Array(64);
  private len = 0;

  private ensure(extra: number): void {
    const needed = this.len + extra;
    if (needed <= this.buf.length) return;
    let cap = this.buf.length;
    while (cap < needed) cap *= 2;
    const next = new Uint8Array(cap);
    next.set(this.buf.subarray(0, this.len));
    this.buf = next;
  }

  byte(b: number): void {
    this.ensure(1);
    this.buf[this.len++] = b;
  }

  push(...bs: readonly number[]): void {
    this.ensure(bs.length);
    for (let i = 0; i < bs.length; i++) this.buf[this.len++] = bs[i]!;
  }

  append(bytes: Uint8Array): void {
    this.ensure(bytes.length);
    this.buf.set(bytes, this.len);
    this.len += bytes.length;
  }

  toBytes(): Uint8Array {
    return this.buf.slice(0, this.len);
  }
}

const encStr = (s: string): string => {
  if (!/["\\\u0000-\u001f]/.test(s)) return '"' + s + '"';
  let out = '"';
  for (const ch of s) {
    const code = ch.codePointAt(0)!;
    if (ch === '"') out += '\\"';
    else if (ch === "\\") out += "\\\\";
    else if (code < 0x20) out += "\\u" + code.toString(16).padStart(4, "0");
    else out += ch;
  }
  return out + '"';
};

const encFloat = (n: number): string => {
  if (Number.isNaN(n)) return '"NaN"';
  if (n === Infinity) return '"Infinity"';
  if (n === -Infinity) return '"-Infinity"';
  if (n === 0) return "0";
  const [mant, e] = Math.abs(n).toExponential().split("e");
  const digits = mant!.replace(".", "");
  const exp = Number(e);
  const out =
    exp >= -4 && exp <= 16
      ? exp >= 0
        ? digits.length <= exp + 1
          ? digits + "0".repeat(exp + 1 - digits.length)
          : digits.slice(0, exp + 1) + "." + digits.slice(exp + 1)
        : "0." + "0".repeat(-exp - 1) + digits
      : (digits.length === 1 ? digits : digits[0]! + "." + digits.slice(1)) + "E" + (exp >= 0 ? "+" : "-") + String(Math.abs(exp)).padStart(2, "0");
  return n < 0 ? "-" + out : out;
};

/** Render a JSON value in canonical text (section 2), preserving canonical float layout past 2^53 and Ordinal member order. */
const encJson = (v: unknown): string => {
  if (v === null || v === undefined) return "null";
  if (typeof v === "string") return encStr(v);
  if (typeof v === "boolean") return v ? "true" : "false";
  if (typeof v === "number") return Number.isSafeInteger(v) ? (v === 0 ? "0" : String(v)) : encFloat(v);
  if (Array.isArray(v)) return "[" + v.map(encJson).join(",") + "]";
  const o = v as Record<string, unknown>;
  return (
    "{" +
    Object.keys(o)
      .sort()
      .map((k) => encStr(k) + ":" + encJson(o[k]))
      .join(",") +
    "}"
  );
};

const defineField = (target: Record<string, unknown>, key: string, value: unknown): void => {
  Object.defineProperty(target, key, { value, enumerable: true, writable: true, configurable: true });
};

/** Values in the canonical order of section 4.10, by their texts' UTF-8 bytes: the index of the first not above the one before it, or -1. */
const outOfOrder = (values: readonly unknown[]): number => {
  const texts = values.map((v) => utf8(encJson(v)));
  return texts.findIndex((t, i) => i > 0 && !lessBytes(texts[i - 1]!, t));
};

/** The JSON value an item stands for at a declared type (section 10.3), or a refusal at its path. */
const valueOf = (t: IdlType, item: Item, path: Path): unknown => {
  switch (t.$type) {
    case "str":
      return item.k === "text" ? item.v : wrongKind(path, "a text string", item);
    case "int":
      return item.k === "int" && item.v >= -2147483648n && item.v <= 2147483647n ? Number(item.v) : wrongKind(path, "an integer from -2147483648 to 2147483647", item);
    case "float":
      if (item.k !== "float") return wrongKind(path, "a float", item);
      return Number.isNaN(item.v) ? "NaN" : item.v === Infinity ? "Infinity" : item.v === -Infinity ? "-Infinity" : item.v;
    case "bool":
      return item.k === "bool" ? item.v : wrongKind(path, "true or false", item);
    case "enum": {
      if (item.k !== "text") return wrongKind(path, "a text string", item);
      const cases = named(idl().enums, t.name).cases;
      return cases.includes(item.v) ? item.v : raise("UnknownTag", path, "one of " + cases.join(", "), item.v);
    }
    case "int64":
      if (item.k !== "int") return wrongKind(path, "an integer", item);
      return item.v >= int64Min && item.v <= int64Max ? item.v.toString() : raise("OutOfRange", path, "a 64-bit integer", item.v.toString());
    case "decimal":
      if (item.k !== "text") return wrongKind(path, "a text string", item);
      return isDecimalText(item.v) ? item.v : raise("OutOfRange", path, "the one spelling of a decimal", item.v);
    case "bytes":
      return item.k === "bytes" ? base64(item.v) : wrongKind(path, "a byte string", item);
    case "timeOfDay":
      if (item.k !== "int") return wrongKind(path, "an integer", item);
      return item.v >= 0n && item.v <= lastTimeOfDay ? timeOfDayText(item.v) : raise("OutOfRange", path, "a time of day in units of 100 nanoseconds", item.v.toString());
    case "duration":
      if (item.k !== "int") return wrongKind(path, "an integer", item);
      return item.v >= int64Min && item.v <= int64Max ? durationText(item.v) : raise("OutOfRange", path, "a duration in units of 100 nanoseconds", item.v.toString());
    case "record": {
      if (item.k !== "map") return wrongKind(path, "a map", item);
      const record = named(idl().records, t.name);
      return fieldsOf(instantiateFields(record.fields, bindParams(record, t.args)), item.v, path, []);
    }
    case "union": {
      if (item.k !== "map") return wrongKind(path, "a map", item);
      const tag = item.v.find(([key]) => key === "$type")?.[1];
      if (tag === undefined) return raise("MissingField", [...path, "$type"], "the member $type", "no such member");
      if (tag.k !== "text") return wrongKind([...path, "$type"], "a text string", tag);
      const union = named(idl().unions, t.name);
      const chosen = union.cases.find((c) => c.tag === tag.v);
      if (chosen === undefined) return raise("UnknownTag", [...path, "$type"], "one of " + union.cases.map((c) => c.tag).join(", "), tag.v);
      const out = fieldsOf(instantiateFields(chosen.fields, bindParams(union, t.args)), item.v, path, ["$type"]);
      defineField(out, "$type", tag.v);
      return out;
    }
    case "list":
      return item.k === "array" ? item.v.map((element, i) => valueOf(t.of as IdlType, element, [...path, i])) : wrongKind(path, "an array", item);
    case "tuple": {
      const components = t.of as readonly IdlType[];
      if (item.k !== "array") return wrongKind(path, "an array", item);
      if (item.v.length !== components.length) return raise("OutOfRange", path, components.length + " components", item.v.length + " items");
      return item.v.map((element, i) => valueOf(components[i]!, element, [...path, i]));
    }
    case "map": {
      if (item.k !== "map") return wrongKind(path, "a map", item);
      // Defined, not assigned, so that a key such as `__proto__` is a member like any other.
      const out: Record<string, unknown> = {};
      for (const [key, value] of item.v) defineField(out, key, valueOf(t.values!, value, [...path, key]));
      return out;
    }
    case "set": {
      if (item.k !== "array") return wrongKind(path, "an array", item);
      const elements = item.v.map((element, i) => valueOf(t.of as IdlType, element, [...path, i]));
      const late = outOfOrder(elements);
      return late < 0 ? elements : raise("OutOfRange", [...path, late], "elements in canonical order, each once", "an element out of order or repeated");
    }
    case "keyedMap": {
      if (item.k !== "array") return wrongKind(path, "an array", item);
      const entries = item.v.map((entry, i) => {
        if (entry.k !== "array") return wrongKind([...path, i], "an array of two items", entry);
        if (entry.v.length !== 2) return raise("OutOfRange", [...path, i], "an array of two items", entry.v.length + " items");
        return [valueOf(t.keys!, entry.v[0]!, [...path, i, 0]), valueOf(t.values!, entry.v[1]!, [...path, i, 1])] as const;
      });
      const late = outOfOrder(entries.map((e) => e[0]));
      return late < 0 ? entries : raise("OutOfRange", [...path, late, 0], "keys in canonical order, each once", "a key out of order or repeated");
    }
    default:
      throw new Error("the binary encoding has no item for the type " + t.$type);
  }
};

/** The members of a record, a union case or an arguments document, from the entries of a map (sections 10.3, 10.4). */
const fieldsOf = (fields: readonly IdlField[], entries: readonly (readonly [string, Item])[], path: Path, skip: readonly string[]): Record<string, unknown> => {
  const out: Record<string, unknown> = {};
  for (const [key, value] of entries) {
    if (skip.includes(key)) continue;
    const declared = fields.find((f) => f.name === key);
    if (declared === undefined) return raise("UndeclaredMember", [...path, key], "a declared member", key);
    defineField(out, key, valueOf(declared.type, value, [...path, key]));
  }
  const missing = fields.find((f) => f.optionality.$type === "required" && !has(out, f.name));
  return missing === undefined ? out : raise("MissingField", [...path, missing.name], "the member " + missing.name, "no such member");
};

/** The bytes of one item's head (section 10.2): its major type and its argument, in the fewest bytes. */
const head = (major: number, n: bigint, out: ByteWriter): void => {
  const m = major << 5;
  if (n < 24n) out.byte(m | Number(n));
  else if (n < 0x100n) out.push(m | 24, Number(n));
  else if (n < 0x10000n) out.push(m | 25, Number(n >> 8n), Number(n & 255n));
  else if (n < 0x100000000n) out.push(m | 26, ...[24n, 16n, 8n, 0n].map((s) => Number((n >> s) & 255n)));
  else out.push(m | 27, ...[56n, 48n, 40n, 32n, 24n, 16n, 8n, 0n].map((s) => Number((n >> s) & 255n)));
};

const integer = (n: bigint, out: ByteWriter): void => (n >= 0n ? head(0, n, out) : head(1, -1n - n, out));

const textItem = (s: string, out: ByteWriter): void => {
  const bytes = utf8(s);
  head(3, BigInt(bytes.length), out);
  out.append(bytes);
};

const floatItem = (x: number, out: ByteWriter): void => {
  const half = halfOf(x);
  if (half !== undefined) {
    out.push(0xf9, half >> 8, half & 255);
  } else if (Math.fround(x) === x) {
    const v = new DataView(new ArrayBuffer(4));
    v.setFloat32(0, x);
    out.byte(0xfa);
    out.append(new Uint8Array(v.buffer));
  } else {
    const v = new DataView(new ArrayBuffer(8));
    v.setFloat64(0, x);
    out.byte(0xfb);
    out.append(new Uint8Array(v.buffer));
  }
};

const unwritable = (path: Path, what: string): never => raise("WrongKind", path, what, "a value of another kind");

/** A map's entries written in the order of their keys' encoded bytes, head included, so shorter keys first (section 10.2). */
const mapItem = (entries: readonly (readonly [string, (out: ByteWriter) => void])[], out: ByteWriter): void => {
  const keyed = entries
    .map(([key, write]) => {
      const spelling = new ByteWriter();
      textItem(key, spelling);
      return [spelling.toBytes(), write] as const;
    })
    .sort((a, b) => (lessBytes(a[0], b[0]) ? -1 : lessBytes(b[0], a[0]) ? 1 : 0));
  head(5, BigInt(keyed.length), out);
  for (const [spelling, write] of keyed) {
    out.append(spelling);
    write(out);
  }
};

/** Write the item of a JSON value at a declared type (section 10.3); a value of another kind is refused at its path. */
const writeValue = (t: IdlType, v: unknown, path: Path, out: ByteWriter): void => {
  switch (t.$type) {
    case "str":
    case "enum":
    case "decimal":
      return typeof v === "string" ? textItem(v, out) : unwritable(path, "a string");
    case "int":
      return isInteger(v) ? integer(BigInt(v), out) : unwritable(path, "an integer");
    case "float":
      if (v === "NaN" || v === "Infinity" || v === "-Infinity") return floatItem(Number(v), out);
      return typeof v === "number" ? floatItem(v, out) : unwritable(path, "a number");
    case "bool":
      return typeof v === "boolean" ? out.byte(v ? 0xf5 : 0xf4) : unwritable(path, "true or false");
    case "int64":
      return typeof v === "string" && isInt64Text(v) ? integer(BigInt(v), out) : unwritable(path, "a 64-bit integer's text");
    case "bytes": {
      const bytes = typeof v === "string" ? unbase64(v) : undefined;
      if (bytes === undefined) return unwritable(path, "base64");
      head(2, BigInt(bytes.length), out);
      return out.append(bytes);
    }
    case "timeOfDay": {
      const ticks = typeof v === "string" ? timeOfDayTicks(v) : undefined;
      return ticks === undefined ? unwritable(path, "a time of day's text") : integer(ticks, out);
    }
    case "duration": {
      const ticks = typeof v === "string" ? durationTicks(v) : undefined;
      return ticks === undefined ? unwritable(path, "a duration's text") : integer(ticks, out);
    }
    case "record": {
      if (!isObject(v)) return unwritable(path, "an object");
      const record = named(idl().records, t.name);
      return writeFields(instantiateFields(record.fields, bindParams(record, t.args)), v, path, [], out);
    }
    case "union": {
      if (!isObject(v) || typeof v["$type"] !== "string") return unwritable(path, "an object with $type");
      const tag = v["$type"];
      const union = named(idl().unions, t.name);
      const chosen = union.cases.find((c) => c.tag === tag);
      return chosen === undefined
        ? unwritable([...path, "$type"], "a case of the union")
        : writeFields(instantiateFields(chosen.fields, bindParams(union, t.args)), v, path, [["$type", (o) => textItem(tag, o)]], out);
    }
    case "list":
    case "set":
      if (!Array.isArray(v)) return unwritable(path, "an array");
      head(4, BigInt(v.length), out);
      return v.forEach((element, i) => writeValue(t.of as IdlType, element, [...path, i], out));
    case "tuple": {
      const components = t.of as readonly IdlType[];
      if (!Array.isArray(v) || v.length !== components.length) return unwritable(path, components.length + " components");
      head(4, BigInt(v.length), out);
      return v.forEach((element, i) => writeValue(components[i]!, element, [...path, i], out));
    }
    case "map":
      return isObject(v) ? mapItem(Object.entries(v).map(([key, value]) => [key, (o: ByteWriter) => writeValue(t.values!, value, [...path, key], o)] as const), out) : unwritable(path, "an object");
    case "keyedMap":
      if (!Array.isArray(v)) return unwritable(path, "an array");
      head(4, BigInt(v.length), out);
      return v.forEach((entry, i) => {
        if (!Array.isArray(entry) || entry.length !== 2) unwritable([...path, i], "an entry of two items");
        head(4, 2n, out);
        writeValue(t.keys!, entry[0], [...path, i, 0], out);
        writeValue(t.values!, entry[1], [...path, i, 1], out);
      });
    default:
      throw new Error("the binary encoding has no item for the type " + t.$type);
  }
};

const writeFields = (fields: readonly IdlField[], v: Record<string, unknown>, path: Path, extra: readonly (readonly [string, (out: ByteWriter) => void])[], out: ByteWriter): void => {
  const present = fields.filter((f) => has(v, f.name)).map((f) => [f.name, (o: ByteWriter) => writeValue(f.type, v[f.name], [...path, f.name], o)] as const);
  mapItem([...extra, ...present], out);
};

const guarded = <T>(run: () => T): Read<T> => {
  try {
    return { ok: true, value: run() };
  } catch (e) {
    if (e instanceof Refused) return { ok: false, refusal: e.refusal };
    throw e;
  }
};

/** The binary document of a call's arguments (section 10.4), from the arguments document the call holds in canonical text. */
export const binaryArguments = (call: { readonly contract: string; readonly method: string; readonly body: string }): Read<Uint8Array> => {
  const j = parsed(call.body);
  if (j === undefined) return invalidText([], "the arguments document");
  const fields = methodOf(call.contract, call.method).arguments;
  return guarded(() => {
    const out = new ByteWriter();
    if (!isObject(j.value)) unwritable([], "an object");
    writeFields(fields, j.value as Record<string, unknown>, [], [], out);
    return out.toBytes();
  });
};

/** The canonical JSON value a binary result stands for, at the method's declared result type (section 10.4), as text for the codec. */
export const binaryResult = (call: { readonly contract: string; readonly method: string }, bytes: Uint8Array): Read<string> =>
  guarded(() => encJson(valueOf(methodOf(call.contract, call.method).result, readItem(bytes), [])));

const cbor = "application/cbor";

/**
 * Send a call in the binary encoding (section 10.5) and answer its outcome: the arguments document it holds is sent
 * as its binary document, and a result is read from its binary document; versions are negotiated as `send`
 * negotiates them, and a failure is read from its envelope in JSON, as always.
 *
 * When the server answers `rejected`, category `user`, with status 415, it does not serve the profile and did not
 * run the call: the call is then sent once more, in JSON, through the same function, whatever the method declares,
 * and that is the outcome. It is never sent in the binary encoding again.
 */
export const sendBinary = async <T>(http: BinaryHttp, base: string, call: Call<T>): Promise<Reply<T>> => {
  const body = binaryArguments(call);
  if (!body.ok) return fail(decodeError("arguments", body.refusal));
  const hasResult = methodOf(call.contract, call.method).result.$type !== "nothing";
  let status = 0;
  const at = async (version: number): Promise<Reply<T>> => {
    let response: BinaryHttpResponse;
    try {
      response = await http({ method: "POST", url: base + "/" + call.route, headers: { "Content-Type": cbor, "Fuaran-Rpc-Schema": String(version), Accept: cbor }, body: body.value });
    } catch (e) {
      return fail({ $type: "transport", message: message(e) });
    }
    status = response.status;
    if (response.status === 200 && !hasResult) return call.read(null);
    if (response.status === 200 && mediaType(response.headers) === cbor) {
      const text = binaryResult(call, response.body);
      return text.ok ? call.read(text.value) : fail(decodeError("reply", text.refusal));
    }
    if (response.status === 200)
      return fail(decodeError("reply", { code: "InvalidJson", path: [], expected: "a reply in the binary encoding", message: "a reply of another media type" }));
    const text = textOf(response.body) ?? "";
    return replyOf(call)(response.status, text) ?? failure(response.status, text);
  };
  const outcome = await negotiated(call.serves, at);
  if (!outcome.ok && outcome.error.$type === "rejected" && outcome.error.category === "user" && status === 415) {
    const asText: Http = async (request) => {
      const response = await http({ ...request, body: utf8(request.body) });
      return { status: response.status, body: textOf(response.body) ?? "" };
    };
    return send(asText, base, call);
  }
  return outcome;
};

// ---- batches (section 11) ----

/** The batch of section 11.2 in canonical text: each call's arguments document at its method, its version and its key. */
export const batchText = (calls: readonly { readonly call: { readonly contract: string; readonly method: string; readonly body: string }; readonly schema: number; readonly key?: string }[]): string =>
  '{"calls":[' +
  calls
    .map(
      ({ call, schema, key }) =>
        '{"arguments":' + call.body + (key === undefined ? "" : ',"key":' + JSON.stringify(key)) + ',"method":' + JSON.stringify(call.contract + "." + call.method) + ',"schema":' + schema + "}",
    )
    .join(",") +
  "]}";

/**
 * Read a batch reply to calls with these readers of their replies (section 11.5). A fault outside every reply's
 * `value` and `error` refuses the reply as a whole; each call's answer is otherwise its reply, or the refusal of
 * what is inside its `value` or `error`. Every path is from the root of the batch reply.
 */
export const readBatchReply = (readers: readonly ((body: string | null) => Reply<unknown>)[], text: string): Read<readonly Read<Reply<unknown>>[]> => {
  const j = parsed(text);
  if (j === undefined) return invalidText([], "a batch reply");
  const o = objectAt(j.value, [], "a batch reply");
  if (!o.ok) return o;
  const replies = required(o.value, [], "replies");
  if (!replies.ok) return replies;
  if (!Array.isArray(replies.value)) return refuse("WrongKind", ["replies"], "an array", "another JSON value");
  if (replies.value.length !== readers.length) return refuse("OutOfRange", ["replies"], readers.length + " replies, one per call", String(replies.value.length));
  const answers: Read<Reply<unknown>>[] = [];
  for (const [i, reply] of replies.value.entries()) {
    const at = ["replies", i];
    const r = objectAt(reply, at, "a reply");
    if (!r.ok) return r;
    const t = tagAt(r.value, at, "$type", ["result", "done", "error"] as const);
    if (!t.ok) return t;
    const read = readers[i]!;
    if (t.value === "done") {
      const done = read(null);
      answers.push(done.ok ? { ok: true, value: done } : { ok: false, refusal: under([...at, "value"], refusalOfReply(done.error)) });
    } else {
      const inner = required(r.value, at, t.value === "result" ? "value" : "error");
      if (!inner.ok) return inner;
      if (t.value === "result") {
        const value = read(encJson(inner.value));
        answers.push(value.ok ? { ok: true, value } : { ok: false, refusal: under([...at, "value"], refusalOfReply(value.error)) });
      } else {
        const envelope = envelopeAt(inner.value, [...at, "error"]);
        answers.push(envelope.ok ? { ok: true, value: fail(envelope.value) } : envelope);
      }
    }
  }
  return { ok: true, value: answers };
};

/** The outcome of a call from its answer in a batch reply: a refusal inside its reply is `decode`, at the path from the reply's `value` or `error`. */
const outcomeOf = (answer: Read<Reply<unknown>>): Reply<unknown> => (answer.ok ? answer.value : fail(decodeError("reply", { ...answer.refusal, path: answer.refusal.path.slice(3) })));

const MaxCalls = 32;

/** One batch of two calls or more, each under its version, sent once (sections 11.1, 11.6): each call's outcome, in order. */
const batchOnce = async (http: Http, base: string, items: readonly { readonly item: BatchItem<unknown>; readonly version: number }[]): Promise<{ readonly unbatched: boolean; readonly replies: Reply<unknown>[] }> => {
  const every = (outcome: Reply<unknown>) => items.map(() => outcome);
  let response: HttpResponse;
  try {
    const body = batchText(items.map(({ item, version }) => (item.key === undefined ? { call: item.call, schema: version } : { call: item.call, schema: version, key: item.key })));
    response = await http({ method: "POST", url: base + "/$batch", headers: { "Content-Type": "application/json", Accept: "application/json" }, body });
  } catch (e) {
    return { unbatched: false, replies: every(fail({ $type: "transport", message: message(e) })) };
  }
  if (response.status !== 200) {
    const outcome = failure<unknown>(response.status, response.body);
    const unbatched = !outcome.ok && outcome.error.$type === "refused" && outcome.error.reason === "unknownMethod";
    return { unbatched, replies: every(outcome) };
  }
  const read = readBatchReply(
    items.map(({ item }) => item.call.read),
    response.body,
  );
  return { unbatched: false, replies: read.ok ? read.value.map(outcomeOf) : every(fail(decodeError("reply", read.refusal))) };
};

/** Whether a call's method declares `alone` (sections 3.3, 11.8): each call of it is sent alone, never in a batch. */
const declaredAlone = (call: Call<unknown>): boolean =>
  idl()
    .contracts.find((c) => c.name === call.contract)
    ?.methods.find((m) => m.id === call.method)?.alone === true;

const sendBatchOf = async (http: Http, base: string, items: readonly BatchItem<unknown>[]): Promise<Reply<unknown>[]> => {
  if (items.length > MaxCalls) {
    const replies: Reply<unknown>[] = [];
    for (let i = 0; i < items.length; i += MaxCalls) {
      for (const reply of await sendBatchOf(http, base, items.slice(i, i + MaxCalls))) replies.push(reply);
    }
    return replies;
  }
  const outcomes: (Reply<unknown> | undefined)[] = items.map(() => undefined);
  const sendable: { readonly at: number; readonly item: BatchItem<unknown>; readonly version: number }[] = [];
  items.forEach((item, at) => {
    const version = firstVersion(item.call.serves);
    if (version === undefined) outcomes[at] = fail({ $type: "versionUnsupported", served: [] });
    else sendable.push({ at, item, version });
  });
  const sendAlone = async (list: typeof sendable, version?: (s: (typeof sendable)[number]) => number) => {
    for (const s of list) outcomes[s.at] = await alone(http, base, s.item.call, s.item.key, version?.(s));
  };
  // A call of a method that declares `alone` goes in no batch: it is sent alone, after the batch of the others.
  const batchable = sendable.filter((s) => !declaredAlone(s.item.call));
  if (batchable.length === 1) {
    await sendAlone(batchable);
  } else if (batchable.length > 1) {
    const sent = await batchOnce(http, base, batchable);
    if (sent.unbatched) {
      await sendAlone(batchable);
    } else {
      batchable.forEach((s, i) => (outcomes[s.at] = sent.replies[i]));
      // The calls answered `versionUnsupported` that another version may serve, sent once more, together (section 11.7).
      const again = batchable.flatMap((s) => {
        const outcome = outcomes[s.at];
        if (outcome === undefined || outcome.ok || outcome.error.$type !== "versionUnsupported") return [];
        const served = outcome.error.served;
        const next = firstVersion(s.item.call.serves.filter((v) => served.includes(v))) ?? s.version;
        return next === s.version ? [] : [{ ...s, version: next }];
      });
      if (again.length === 1) await sendAlone(again, (s) => s.version);
      else if (again.length > 1) {
        const resent = await batchOnce(http, base, again);
        again.forEach((s, i) => (outcomes[s.at] = resent.replies[i]));
      }
    }
  }
  await sendAlone(sendable.filter((s) => declaredAlone(s.item.call)));
  return outcomes.map((o) => o ?? fail({ $type: "transport", message: "the call was not answered" }));
};

/**
 * Send calls as batches and answer each call's outcome, at its own result type, in their order (section 11). More
 * than 32 calls are sent as several batches, one after another; one call is sent alone, as section 11.8 says a lone
 * call should be. Each call goes under the highest version its method serves and carries its key, which must be
 * of the form of section 11.4 and no other call's in the whole list, across its batches: a call whose key is not is
 * refused unsent, `decode` with subject `arguments`, and the first call that carries a key is sent. A call answered `versionUnsupported` is sent once more, under the version section 7.4 chooses, in a
 * later batch. A server that answers `refused`, reason `unknownMethod`, serves no batches and ran nothing: each
 * call is then sent alone. A call of a method that declares `alone` is never put in a batch: it is sent alone, and
 * its outcome keeps its place. Nothing else is sent again, as `send` sends nothing again.
 */
export const sendBatch = async <const I extends readonly BatchItem<unknown>[]>(http: Http, base: string, items: I): Promise<BatchReplies<I>> => {
  // Keys are checked over every call before a long run is split, so a key is no other call's in any of its batches.
  const outcomes: Reply<unknown>[] = [];
  const keys = new Set<string>();
  const sendable: { readonly at: number; readonly item: BatchItem<unknown> }[] = [];
  items.forEach((item, at) => {
    if (item.key !== undefined && (!isKey(item.key) || keys.has(item.key))) outcomes[at] = fail(keyRefused(item.key));
    else {
      if (item.key !== undefined) keys.add(item.key);
      sendable.push({ at, item });
    }
  });
  const replies = await sendBatchOf(http, base, sendable.map((s) => s.item));
  sendable.forEach((s, i) => (outcomes[s.at] = replies[i] ?? fail({ $type: "transport", message: "the call was not answered" })));
  return outcomes as unknown as BatchReplies<I>;
};

// ---- streams (section 12) ----

const jsonSeq = "application/json-seq";

/** A reader of a stream's body, fed the bytes as they arrive (section 12.4). */
export type FrameReader<T> = {
  /** Read the next bytes: the frames they complete, in order, or the first refusal. */
  readonly feed: (bytes: Uint8Array) => Read<Frame<T>[]>;
  /** The end of the body: `MissingField` when no terminal frame came, `InvalidJson` when a frame was left unfinished. */
  readonly finish: () => Read<void>;
};

/**
 * A reader of the frames of a stream (section 12.4), each item's value read by `itemOf` at paths from the value.
 * A frame is complete at the line feed that ends a text `JSON.parse` reads, so an item is handed over as soon as
 * its frame has arrived. Every refusal's path begins with the frame's position.
 */
export const frameReader = <T>(itemOf: (value: unknown) => Read<T>): FrameReader<T> => {
  let pending: number[] | undefined;
  let position = 0;
  let ended = false;
  const invalid = <V>(k: number, why: string): Read<V> => refuse("InvalidJson", [k], "a frame: 1E, a JSON text, 0A", why);
  const judge = (k: number, j: unknown): Read<Frame<T>> => {
    const at = [k];
    const o = objectAt(j, at, "a frame");
    if (!o.ok) return o;
    const t = tagAt(o.value, at, "$type", ["item", "end", "error"] as const);
    if (!t.ok) return t;
    const id = required(o.value, at, "id");
    if (!id.ok) return id;
    if (!isInteger(id.value)) return refuse("WrongKind", [k, "id"], "an integer", "another JSON value");
    if (id.value !== k) return refuse("OutOfRange", [k, "id"], "the frame's position, " + k, String(id.value));
    if (t.value === "end") return { ok: true, value: { $type: "end" } };
    if (t.value === "item") {
      const value = required(o.value, at, "value");
      if (!value.ok) return value;
      const item = itemOf(value.value);
      return item.ok ? { ok: true, value: { $type: "item", value: item.value } } : { ok: false, refusal: under([k, "value"], item.refusal) };
    }
    const error = required(o.value, at, "error");
    if (!error.ok) return error;
    const envelope = envelopeAt(error.value, [k, "error"]);
    return envelope.ok ? { ok: true, value: { $type: "error", error: envelope.value } } : envelope;
  };
  return {
    feed: (bytes) => {
      const frames: Frame<T>[] = [];
      for (const b of bytes) {
        if (pending === undefined) {
          if (b !== 0x1e) return invalid(Math.max(0, position - 1), "bytes outside a frame");
          if (ended) return refuse("OutOfRange", [position], "nothing after a terminal frame", "a frame after the stream ended");
          pending = [];
        } else if (b === 0x1e) {
          return invalid(position, "a frame that is not a JSON text ending 0A");
        } else if (b === 0x0a) {
          const text = textOf(Uint8Array.from(pending));
          const j = text === undefined ? undefined : parsed(text);
          if (j === undefined) {
            pending.push(b);
          } else {
            const frame = judge(position, j.value);
            if (!frame.ok) return frame;
            frames.push(frame.value);
            pending = undefined;
            position++;
            ended = frame.value.$type !== "item";
          }
        } else {
          pending.push(b);
        }
      }
      return { ok: true, value: frames };
    },
    finish: () => {
      if (pending !== undefined) return invalid(position, "a frame that is not a JSON text ending 0A");
      if (!ended) return refuse("MissingField", [position], "a terminal frame", "the body ended with no terminal frame");
      return { ok: true, value: undefined };
    },
  };
};

/** The value a reader of a reply reads, as a reader of a JSON value: the value's text read at the method's result type. */
const itemReader =
  <T>(read: (text: string) => Reply<T>) =>
  (value: unknown): Read<T> => {
    const r = read(encJson(value));
    return r.ok ? r : { ok: false, refusal: refusalOfReply(r.error) };
  };

/**
 * Read a response as a stream (section 12.5), handing each item to `deliver` as its frame is read. Status 200 with
 * `Content-Type: application/json-seq` is read frame by frame to the end of the body; a refusal of section 12.4
 * abandons the response and is `decode`, subject `reply`, but a body that ended with no terminal frame is
 * `transport`. 200 of another media type is `decode`, `InvalidJson` at the empty path; any other status is read as
 * a call's failure is. Once stopped, nothing more is delivered and the outcome is `cancelled`.
 */
const readStream = async <T>(response: StreamHttpResponse, itemOf: (value: unknown) => Read<T>, deliver: (item: T) => void, stopping: Promise<void>, stopped: () => boolean, abandon: () => void): Promise<Reply<void>> => {
  const cancelled = fail<void>({ $type: "cancelled" });
  const media = mediaType(response.headers);
  const iterator = response.body[Symbol.asyncIterator]();
  const close = () => void iterator.return?.().catch(() => undefined);
  if (response.status !== 200 || media !== jsonSeq) {
    if (response.status === 200) {
      abandon();
      close();
      return fail(decodeError("reply", { code: "InvalidJson", path: [], expected: "a stream, application/json-seq", message: "a reply of another media type" }));
    }
    const pieces = new ByteWriter();
    try {
      for (;;) {
        const next = await Promise.race([iterator.next(), stopping.then(() => undefined)]);
        if (next === undefined) {
          close();
          return cancelled;
        }
        if (next.done) break;
        pieces.append(next.value);
      }
    } catch (e) {
      return stopped() ? cancelled : fail({ $type: "transport", message: message(e) });
    }
    return failure(response.status, textOf(pieces.toBytes()) ?? "");
  }
  const reader = frameReader(itemOf);
  let terminal: Reply<void> | undefined;
  for (;;) {
    let next: IteratorResult<Uint8Array> | undefined;
    try {
      next = await Promise.race([iterator.next(), stopping.then(() => undefined)]);
    } catch (e) {
      return stopped() ? cancelled : fail({ $type: "transport", message: message(e) });
    }
    if (next === undefined || stopped()) {
      close();
      return cancelled;
    }
    if (next.done) break;
    const frames = reader.feed(next.value);
    if (!frames.ok) {
      abandon();
      close();
      return fail(decodeError("reply", frames.refusal));
    }
    for (const frame of frames.value) {
      if (stopped()) break;
      if (frame.$type === "item") deliver(frame.value);
      else terminal = frame.$type === "end" ? { ok: true, value: undefined } : fail(frame.error);
    }
  }
  if (stopped()) return cancelled;
  const end = reader.finish();
  if (end.ok) return terminal ?? { ok: true, value: undefined };
  return end.refusal.code === "MissingField" ? fail({ $type: "transport", message: "the stream ended with no terminal frame" }) : fail(decodeError("reply", end.refusal));
};

/** Run a request whose reply is read as a stream, under a stop that aborts it. */
const running = (body: (signal: StopSignal, stopping: Promise<void>, stopped: () => boolean, abandon: () => void) => Promise<Reply<void>>): Running => {
  const controller = new AbortController();
  let stopped = false;
  let release: () => void = () => undefined;
  const stopping = new Promise<void>((resolve) => (release = resolve));
  const stop = () => {
    if (!stopped) {
      stopped = true;
      controller.abort();
      release();
    }
  };
  const abandon = () => controller.abort();
  const outcome = body(controller.signal, stopping, () => stopped, abandon).then((r) => (stopped ? fail<void>({ $type: "cancelled" }) : r));
  return { stop, outcome };
};

/**
 * Send a call of a method of shape `stream` (section 12) and hand each result to `deliver` as its frame arrives.
 * The outcome is success at the stream's `end`, the envelope at an `error` frame, and `cancelled` once `stop` has
 * been called, which aborts the request: its signal, which `http` hands to what sends it, closes the response and
 * the connection under it (section 12.6), and nothing is delivered after it. A request answered
 * `versionUnsupported` before the stream began is sent once more, as `send` sends a call; a stream is otherwise not
 * sent again, since calling it again begins it again.
 */
export const stream = <T>(http: StreamHttp, base: string, call: StreamCall<T>, deliver: (item: T) => void): Running =>
  running((signal, stopping, stopped, abandon) =>
    negotiated(call.serves, async (version) => {
      if (stopped()) return fail({ $type: "cancelled" });
      let response: StreamHttpResponse;
      try {
        response = await http({ method: "POST", url: base + "/" + call.route, headers: jsonHeaders(version, jsonSeq, {}), body: call.body }, signal);
      } catch (e) {
        return stopped() ? fail({ $type: "cancelled" }) : fail({ $type: "transport", message: message(e) });
      }
      return readStream(response, itemReader(call.readItem), deliver, stopping, stopped, abandon);
    }),
  );

// ---- jobs (section 13) ----

/** A handle (section 13.2): one to 128 characters, each an ASCII letter, a digit, `-` or `_`. */
const isHandle = (handle: string): boolean => /^[A-Za-z0-9_-]{1,128}$/.test(handle);

/** The handle document of a watch (section 13.4), in canonical text; `undefined` for a text that is not a handle. */
export const handleText = (handle: string): string | undefined => (isHandle(handle) ? '{"handle":' + JSON.stringify(handle) + "}" : undefined);

/** Read a job document from its JSON value (section 13.3), its result by `reader`, at paths from `at`. */
const jobAt = <T>(reader: JobReader<T>, j: unknown, at: Path): Read<Job<T>> => {
  const o = objectAt(j, at, "a job document");
  if (!o.ok) return o;
  const t = tagAt(o.value, at, "$type", ["queued", "running", "succeeded", "failed"] as const);
  if (!t.ok) return t;
  const handle = stringAt(o.value, at, "handle");
  if (!handle.ok) return handle;
  if (!isHandle(handle.value)) return refuse("OutOfRange", [...at, "handle"], "a handle of section 13.2", handle.value);
  const job = (state: JobState<T>): Read<Job<T>> => ({ ok: true, value: { handle: handle.value, state } });
  switch (t.value) {
    case "queued":
      return job({ $type: "queued" });
    case "running": {
      if (!has(o.value, "progress")) return job({ $type: "running" });
      const progress = o.value["progress"];
      if (typeof progress !== "number") return refuse("WrongKind", [...at, "progress"], "a number", "another JSON value");
      if (!(progress >= 0 && progress <= 1)) return refuse("OutOfRange", [...at, "progress"], "a number from 0 to 1", String(progress));
      return job({ $type: "running", progress });
    }
    case "succeeded": {
      const result = has(o.value, "result") ? reader.readResult(encJson(o.value["result"])) : reader.readResult(null);
      if (result.ok) return job({ $type: "succeeded", result: result.value });
      if (!has(o.value, "result")) return refuse("MissingField", [...at, "result"], "the member result", "no such member");
      return { ok: false, refusal: under([...at, "result"], refusalOfReply(result.error)) };
    }
    case "failed": {
      const error = required(o.value, at, "error");
      if (!error.ok) return error;
      const envelope = envelopeAt(error.value, [...at, "error"]);
      return envelope.ok ? job({ $type: "failed", error: envelope.value }) : envelope;
    }
  }
};

/** Read a job document (section 13.3), its result by `reader`: the job, or the refusal at its path from the document's root. */
export const readJob = <T>(reader: JobReader<T>, text: string): Read<Job<T>> => {
  const j = parsed(text);
  return j === undefined ? invalidText([], "a job document") : jobAt(reader, j.value, []);
};

/**
 * Start a job (section 13.1): send the call of a method of shape `job` and answer the job as the server started
 * it, with its handle. The call is sent as `send` sends one, its version negotiated. `key`, when given, is sent in
 * `Fuaran-Rpc-Idempotency-Key`, so that a server that keeps keys starts one job however many times it is sent; a key
 * not of the form of section 11.4 is refused unsent, `decode` with subject `arguments`.
 */
export const startJob = <T>(http: Http, base: string, call: JobCall<T>, key?: string): Promise<Reply<Job<T>>> => {
  if (key !== undefined && !isKey(key)) return Promise.resolve(fail(keyRefused(key)));
  const extra: Record<string, string> = key === undefined ? {} : { "Fuaran-Rpc-Idempotency-Key": key };
  const started = (status: number, body: string): Reply<Job<T>> | undefined => {
    if (status === 202) {
      const job = readJob(call, body);
      return job.ok ? job : fail(decodeError("reply", job.refusal));
    }
    return status === 200 || status === 204
      ? fail(decodeError("reply", { code: "InvalidJson", path: [], expected: "a job document, status 202", message: "status " + status }))
      : undefined;
  };
  return negotiated(call.serves, (version) => exchange(http, base + "/" + call.route, jsonHeaders(version, "application/json", extra), call.body, started));
};

/**
 * Watch a job by its handle (section 13.5), handing each state to `deliver` as it arrives: the job as it stands,
 * each change, then its terminal state. `reader` reads the job's result: the call that started it, or the reader the
 * contract lists for the method, for a handle kept across a reload. The outcome is success at the watch's `end`.
 * Stopping it aborts the watch and never the job (section 13.6), which runs on under its handle, so watching again
 * takes it up where it is.
 */
export const watch = <T>(http: StreamHttp, base: string, reader: JobReader<T>, handle: string, deliver: (job: Job<T>) => void): Running =>
  running(async (signal, stopping, stopped, abandon) => {
    const body = handleText(handle);
    if (body === undefined) return fail(decodeError("arguments", { code: "OutOfRange", path: ["handle"], expected: "a handle of section 13.2", message: handle }));
    if (stopped()) return fail({ $type: "cancelled" });
    let response: StreamHttpResponse;
    try {
      response = await http({ method: "POST", url: base + "/$watch", headers: jsonHeaders(undefined, jsonSeq, {}), body }, signal);
    } catch (e) {
      return stopped() ? fail({ $type: "cancelled" }) : fail({ $type: "transport", message: message(e) });
    }
    return readStream(response, (j) => jobAt(reader, j, []), deliver, stopping, stopped, abandon);
  });
