import { decimal, formPath } from "./resources.js";
import { ApiError, decodeJson, readJson } from "./transport.js";

export interface DraftHead {
  formId: string;
  version: string;
  /** Full survey JSON text. */
  definition: string;
  contentHash: string;
}

export type DraftSave =
  | { kind: "saved"; head: DraftHead }
  | { kind: "stale"; winningHead: DraftHead };

interface DraftResponse {
  version: string;
  jsonData: string;
  contentHash: string;
}

function head(formId: string, response: Response, draft: DraftResponse) {
  const version = /^"(\d+)"$/.exec(response.headers.get("ETag") ?? "")?.[1];
  if (!version || version !== draft?.version || typeof draft.jsonData !== "string" || typeof draft.contentHash !== "string") {
    throw new ApiError(response.status, "invalid-response", "Expected a draft with a matching strong ETag.");
  }
  return { formId, version, definition: draft.jsonData, contentHash: draft.contentHash };
}

export function drafts(request: (path: string, options?: RequestInit) => Promise<Response>) {
  async function get(formId: string): Promise<DraftHead> {
    const response = await request(`${formPath(formId)}/draft`);
    return head(formId, response, await readJson(response));
  }
  async function replace(formId: string, expectedVersion: string, definition: string): Promise<DraftSave> {
    const response = await request(`${formPath(formId)}/draft`, {
      method: "PUT",
      headers: { "Content-Type": "application/json", "If-Match": `"${decimal(expectedVersion)}"` },
      body: JSON.stringify({ jsonData: definition }),
    });
    if (response.status === 412) {
      const problem = await decodeJson<{ draft: DraftResponse }>(response);
      return { kind: "stale", winningHead: head(formId, response, problem?.draft) };
    }
    return { kind: "saved", head: head(formId, response, await readJson(response)) };
  }
  return { get, replace };
}
