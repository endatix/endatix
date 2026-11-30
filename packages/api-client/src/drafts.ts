import { decimal, formPath } from "./resources.js";
import { ApiError, decodeJson, readJson } from "./transport.js";
import { compactDiff, type DiffSize } from "./draft-diff.js";

export interface DraftHead {
  formId: string;
  version: string;
  /** Full survey JSON text. */
  definition: string;
  contentHash: string;
  /** Opaque observation of a projected (version-zero) draft. */
  baselineToken?: string;
}

export type DraftSave =
  | { kind: "saved"; head: DraftHead }
  | { kind: "stale"; winningHead: DraftHead };

export interface DraftOperation {
  operationKey: string;
  /** Exact source text, when distinct from a direct replacement. */
  operationInput?: string;
}

export type DraftReceipt = { kind: "saved" | "unchanged"; head: DraftHead };
export type DraftRecovery = { operationKey: string } &
  ({ operationInput: string; jsonData?: never } | { jsonData: string; operationInput?: never });

interface DraftResponse {
  version: string;
  jsonData: string;
  contentHash: string;
  outcome?: DraftReceipt["kind"];
  baselineToken?: string | null;
}

type DraftBase = string | Pick<DraftHead, "version" | "baselineToken">;

function isBaseline(value: unknown): value is string {
  return typeof value === "string" && /^[a-f0-9]{64}$/.test(value);
}

function head(formId: string, response: Response, draft: DraftResponse): DraftHead {
  const version = /^"(\d+)"$/.exec(response.headers.get("ETag") ?? "")?.[1];
  if (!version || version !== draft?.version || typeof draft.jsonData !== "string" || typeof draft.contentHash !== "string") {
    throw new ApiError(response.status, "invalid-response", "Expected a draft with a matching strong ETag.");
  }
  const result = { formId, version, definition: draft.jsonData, contentHash: draft.contentHash };
  if (version !== "0" || draft.baselineToken == null) return result;
  if (!isBaseline(draft.baselineToken)) throw new ApiError(response.status, "invalid-response", "Invalid draft baseline.");
  return { ...result, baselineToken: draft.baselineToken };
}

function currentHead(formId: string, response: Response, draft: DraftResponse): DraftHead {
  const result = head(formId, response, draft);
  if (result.version === "0" && !result.baselineToken) {
    throw new ApiError(response.status, "invalid-response", "Expected the server's projected draft baseline.");
  }
  return result;
}

async function receipt(formId: string, response: Response, decodeHead: typeof head): Promise<DraftReceipt> {
  const draft = await readJson<DraftResponse>(response);
  if (draft?.outcome !== "saved" && draft?.outcome !== "unchanged") {
    throw new ApiError(response.status, "invalid-response", "Expected a keyed draft outcome.");
  }
  return { kind: draft.outcome, head: decodeHead(formId, response, draft) };
}

function headers(version: string, operation?: DraftOperation) {
  if (operation && !/^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/i.test(operation.operationKey)) {
    throw new TypeError("Expected a UUID operation key.");
  }
  return { "Content-Type": "application/json", "If-Match": `"${decimal(version)}"`,
    ...(operation && { "Idempotency-Key": operation.operationKey }) };
}

function writeHeaders(base: DraftBase, operation?: DraftOperation) {
  const observation = typeof base === "string" ? { version: base, baselineToken: undefined } : base;
  const result = headers(observation.version, operation);
  if (observation.version !== "0") return result;
  if (!isBaseline(observation.baselineToken)) throw new TypeError("Pass the reviewed draft baseline to replace version zero.");
  return { ...result, "If-Draft-Baseline": observation.baselineToken };
}

type Request = (path: string, options?: RequestInit) => Promise<Response>;
type KeyedReplacement = DraftOperation & { jsonData: string };

function replacement(request: Request) {
  function replace(formId: string, base: DraftBase, definition: string): Promise<DraftSave>;
  function replace(formId: string, base: DraftBase, operation: KeyedReplacement): Promise<DraftSave | DraftReceipt>;
  async function replace(formId: string, base: DraftBase, input: string | KeyedReplacement): Promise<DraftSave | DraftReceipt> {
    const operation = typeof input === "string" ? undefined : input;
    const jsonData = typeof input === "string" ? input : input.jsonData;
    const response = await request(`${formPath(formId)}/draft`, {
      method: "PUT",
      headers: writeHeaders(base, operation),
      body: JSON.stringify({ jsonData, operationInput: operation?.operationInput }),
    });
    if (response.status === 412) {
      const problem = await decodeJson<{ draft: DraftResponse }>(response);
      return { kind: "stale", winningHead: currentHead(formId, response, problem?.draft) };
    }
    if (operation) return receipt(formId, response, currentHead);
    return { kind: "saved", head: currentHead(formId, response, await readJson(response)) };
  }
  return replace;
}

export function drafts(request: Request) {
  async function get(formId: string): Promise<DraftHead> {
    const response = await request(`${formPath(formId)}/draft`);
    const draft = await readJson<DraftResponse>(response);
    // Before projected preconditions, GET omitted this property entirely. That head is still readable.
    return draft && !Object.hasOwn(draft, "baselineToken") ? head(formId, response, draft) : currentHead(formId, response, draft);
  }
  async function recover(formId: string, expectedVersion: string, operation: DraftRecovery): Promise<DraftReceipt> {
    const { operationKey, ...input } = operation;
    const response = await request(`${formPath(formId)}/draft/receipt`, {
      method: "POST", headers: headers(expectedVersion, { operationKey }), body: JSON.stringify(input),
    });
    return receipt(formId, response, head);
  }
  async function diff(formId: string, size?: DiffSize) {
    return compactDiff(formId, await request(`${formPath(formId)}/draft/diff?against=published`), size);
  }
  return { get, diff, replace: replacement(request), recover };
}
