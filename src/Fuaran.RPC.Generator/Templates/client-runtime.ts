// ---------------------------------------------------------------------------------------------------------------
// The client runtime. This part is the same in every generated client: the outcome of a call, how a call is sent
// over HTTP (specification section 5), how an error envelope is read (section 6.9) and how a schema version is
// chosen (section 7.4). It keeps no state and reaches the network only through the `Http` function it is given.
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

/** A request of this binding, and the part of a response a caller reads. */
export type HttpRequest = { readonly method: "POST"; readonly url: string; readonly headers: Readonly<Record<string, string>>; readonly body: string };
export type HttpResponse = { readonly status: number; readonly body: string };

/** How a request is sent. It answers every response, whatever its status, and rejects when none arrived. */
export type Http = (request: HttpRequest) => Promise<HttpResponse>;

const fail = <T>(error: CallError): Reply<T> => ({ ok: false, error });

const isObject = (v: unknown): v is Record<string, unknown> => typeof v === "object" && v !== null && !Array.isArray(v);
const isInteger = (v: unknown): v is number => typeof v === "number" && Number.isInteger(v);
const isPositive = (v: unknown): v is number => isInteger(v) && v > 0;

const decodeCodes = ["InvalidJson", "MissingField", "WrongKind", "UnknownTag", "OutOfRange", "UndeclaredMember", "LimitExceeded", "NotAdmitted", "SchemaFault"] as const;
const isDecodeCode = (v: unknown): v is DecodeRefusal["code"] => (decodeCodes as readonly unknown[]).includes(v);
const isReason = (v: unknown): v is RefusalReason => v === "unknownMethod" || v === "policy" || v === "approval";
const isCategory = (v: unknown): v is Category => v === "user" || v === "validation" || v === "auth" || v === "notFound" || v === "rateLimit" || v === "system";

const readRefusal = (v: unknown): DecodeRefusal | undefined => {
  if (!isObject(v)) return undefined;
  const { code, expected, message, path } = v;
  if (!isDecodeCode(code) || typeof expected !== "string" || typeof message !== "string" || !Array.isArray(path)) return undefined;
  const steps: Array<string | number> = [];
  for (const step of path) {
    if (typeof step === "string" || (isInteger(step) && step >= 0)) steps.push(step);
    else return undefined;
  }
  return { code, expected, message, path: steps };
};

/**
 * Read an error envelope (section 6.9), or `undefined` for a text that is not one. A member this version does not
 * define is ignored; everything else is strict. The text is read with `JSON.parse`, which is more lenient than
 * section 2.6 in two places: it reads a repeated member and an integer past 2^53.
 */
export const readEnvelope = (text: string): CallError | undefined => {
  let j: unknown;
  try {
    j = JSON.parse(text);
  } catch {
    return undefined;
  }
  if (!isObject(j)) return undefined;
  const message = j["message"];
  switch (j["$type"]) {
    case "refused": {
      const reason = j["reason"];
      return typeof message === "string" && isReason(reason) ? { $type: "refused", reason, message } : undefined;
    }
    case "decode": {
      const subject = j["subject"];
      const errors = j["errors"];
      if ((subject !== "arguments" && subject !== "reply") || !Array.isArray(errors) || errors.length === 0) return undefined;
      const read: DecodeRefusal[] = [];
      for (const e of errors) {
        const refusal = readRefusal(e);
        if (refusal === undefined) return undefined;
        read.push(refusal);
      }
      return { $type: "decode", subject, errors: read };
    }
    case "rejected": {
      const category = j["category"];
      if (typeof message !== "string" || !isCategory(category)) return undefined;
      if (category !== "rateLimit") return { $type: "rejected", category, message };
      const retryAfterSeconds = j["retryAfterSeconds"];
      return isPositive(retryAfterSeconds) ? { $type: "rejected", category, message, retryAfterSeconds } : undefined;
    }
    case "transport": {
      if (typeof message !== "string") return undefined;
      const status = j["status"];
      if (status === undefined) return { $type: "transport", message };
      return isInteger(status) && status >= 100 && status <= 599 ? { $type: "transport", message, status } : undefined;
    }
    case "versionUnsupported": {
      const served = j["served"];
      const requested = j["requested"];
      if (!Array.isArray(served) || served.length === 0) return undefined;
      const versions: number[] = [];
      for (const v of served) {
        if (!isPositive(v) || (versions.length > 0 && v <= versions[versions.length - 1]!)) return undefined;
        versions.push(v);
      }
      if (requested === undefined) return { $type: "versionUnsupported", served: versions };
      return isPositive(requested) ? { $type: "versionUnsupported", served: versions, requested } : undefined;
    }
    case "cancelled":
      return { $type: "cancelled" };
    case "declined":
      return typeof message === "string" ? { $type: "declined", message } : undefined;
    default:
      return undefined;
  }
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
  if (body === null) return refused([invalid]);
  try {
    JSON.parse(body);
  } catch {
    return refused([invalid]);
  }
  const read = decodeNode(nodeHead(tag) + ',"result":' + body + "}}");
  if (read.ok) return { ok: true, value: (read.value.kind as unknown as { result: T }).result };
  const path = read.error.path;
  const below = path.length >= 2 && path[0] === "kind" && path[1] === "result" ? path.slice(2) : path;
  return refused([{ ...read.error, path: below }]);
};

/** The reply of a method that answers nothing: the call succeeded, and no body is read (section 5.7). */
const nothing = (): Reply<void> => ({ ok: true, value: undefined });

/**
 * Send a call (section 5) and answer its outcome. `base` is where the host mounts its methods, with no trailing
 * solidus. The call goes out under the highest schema version the method serves; when the server answers
 * `versionUnsupported` with a version this client also speaks, the call is sent once more under the highest such
 * version (section 7.4). Nothing else is sent again: whether to retry a call is the caller's decision.
 */
export const send = async <T>(http: Http, base: string, call: Call<T>): Promise<Reply<T>> => {
  const spoken = [...call.serves];
  let version = Math.max(...spoken);
  for (let attempt = 0; ; attempt++) {
    let response: HttpResponse;
    try {
      response = await http({
        method: "POST",
        url: base + "/" + call.route,
        headers: { "Content-Type": "application/json", Accept: "application/json", "Fuaran-Rpc-Schema": String(version) },
        body: call.body,
      });
    } catch (e) {
      return fail({ $type: "transport", message: e instanceof Error ? e.message : String(e) });
    }
    if (response.status === 200) return call.read(response.body);
    if (response.status === 204) return call.read(null);
    const envelope = readEnvelope(response.body);
    if (envelope === undefined) {
      const message = "the reply is not an error envelope of this binding";
      const status = response.status;
      return fail(isInteger(status) && status >= 100 && status <= 599 ? { $type: "transport", message, status } : { $type: "transport", message });
    }
    if (envelope.$type === "versionUnsupported" && attempt === 0) {
      const common = spoken.filter((v) => envelope.served.includes(v));
      const next = common.length > 0 ? Math.max(...common) : undefined;
      if (next !== undefined && next !== version) {
        version = next;
        continue;
      }
    }
    return fail(envelope);
  }
};
