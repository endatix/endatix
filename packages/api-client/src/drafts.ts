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

function head(formId: string, response: Response, draft: DraftResponse, historical = false): DraftHead {
  const version = /^"(\d+)"$/.exec(response.headers.get("ETag") ?? "")?.[1];
  if (!version || version !== draft?.version || typeof draft.jsonData !== "string" || typeof draft.contentHash !== "string") {
    throw new ApiError(response.status, "invalid-response", "Expected a draft with a matching strong ETag.");
  }
  const token = draft.baselineToken;
  if (version === "0" && !(historical && token == null) && (typeof token !== "string" || !/^[a-f0-9]{64}$/.test(token))) {
    throw new ApiError(response.status, "invalid-response", "Expected the server's projected draft baseline.");
  }
  return { formId, version, definition: draft.jsonData, contentHash: draft.contentHash,
    ...(version === "0" && token != null ? { baselineToken: token } : {}) };
}

async function receipt(formId: string, response: Response): Promise<DraftReceipt> {
  const draft = await readJson<DraftResponse>(response);
  if (draft?.outcome !== "saved" && draft?.outcome !== "unchanged") {
    throw new ApiError(response.status, "invalid-response", "Expected a keyed draft outcome.");
  }
  return { kind: draft.outcome, head: head(formId, response, draft, true) };
}

function headers(version: string, operation?: DraftOperation) {
  if (operation && !/^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/i.test(operation.operationKey)) {
    throw new TypeError("Expected a UUID operation key.");
  }
  return { "Content-Type": "application/json", "If-Match": `"${decimal(version)}"`,
    ...(operation && { "Idempotency-Key": operation.operationKey }) };
}

type Request = (path: string, options?: RequestInit) => Promise<Response>;
type KeyedReplacement = DraftOperation & { jsonData: string };

function replacement(request: Request) {
  function replace(formId: string, base: DraftBase, definition: string): Promise<DraftSave>;
  function replace(formId: string, base: DraftBase, operation: KeyedReplacement): Promise<DraftSave | DraftReceipt>;
  async function replace(formId: string, base: DraftBase, input: string | KeyedReplacement): Promise<DraftSave | DraftReceipt> {
    const version = typeof base === "string" ? base : base.version;
    const token = typeof base === "string" ? undefined : base.baselineToken;
    if (version === "0" && (typeof token !== "string" || !/^[a-f0-9]{64}$/.test(token))) {
      throw new TypeError("Pass the reviewed draft baseline to replace version zero.");
    }
    const operation = typeof input === "string" ? undefined : input;
    const jsonData = typeof input === "string" ? input : input.jsonData;
    const response = await request(`${formPath(formId)}/draft`, {
      method: "PUT",
      headers: { ...headers(version, operation), ...(version === "0" ? { "If-Draft-Baseline": token! } : {}) },
      body: JSON.stringify({ jsonData, operationInput: operation?.operationInput }),
    });
    if (response.status === 412) {
      const problem = await decodeJson<{ draft: DraftResponse }>(response);
      return { kind: "stale", winningHead: head(formId, response, problem?.draft) };
    }
    if (operation) return receipt(formId, response);
    return { kind: "saved", head: head(formId, response, await readJson(response)) };
  }
  return replace;
}

export function drafts(request: Request) {
  async function get(formId: string): Promise<DraftHead> {
    const response = await request(`${formPath(formId)}/draft`);
    return head(formId, response, await readJson(response));
  }
  async function recover(formId: string, expectedVersion: string, operation: DraftRecovery): Promise<DraftReceipt> {
    const { operationKey, ...input } = operation;
    const response = await request(`${formPath(formId)}/draft/receipt`, {
      method: "POST", headers: headers(expectedVersion, { operationKey }), body: JSON.stringify(input),
    });
    return receipt(formId, response);
  }
  async function diff(formId: string, size?: DiffSize) {
    return compactDiff(formId, await request(`${formPath(formId)}/draft/diff?against=published`), size);
  }
  return { get, diff, replace: replacement(request), recover };
}
