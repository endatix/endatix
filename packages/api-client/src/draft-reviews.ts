import { decimal, formPath } from "./resources.js";
import { ApiError, readJson } from "./transport.js";

export interface DraftReviewInput { operationKey: string; operationsJson: string; jsonData: string }
interface Identity { reviewId: string; formId: string; baseVersion: string }
export type DraftReview = Identity & (
  | { status: "pending"; expiresAt: string }
  | { status: "expired" | "stale" }
  | { status: "saved" | "unchanged"; version: string; contentHash: string });

const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/;
export function isReviewUuid(value: unknown): value is string {
  return typeof value === "string" && uuid.test(value) && value !== "00000000-0000-0000-0000-000000000000";
}

function reviewPath(formId: string) {
  if (formId === "0") throw new TypeError("Expected a positive form ID.");
  return `${formPath(formId)}/draft/reviews`;
}

function version(value: unknown): value is string {
  try { return typeof value === "string" && decimal(value) === value; } catch { return false; }
}

interface Target { formId: string; baseVersion?: string; reviewId?: string; base: URL }
function invalid(response: Response): never {
  throw new ApiError(response.status, "invalid-response", "Invalid review response.");
}

type Body = Record<string, unknown>;
function identityOf(body: Body, target: Target, response: Response): Identity {
  if (!body || body.formId !== target.formId || !isReviewUuid(body.reviewId) || !version(body.baseVersion)
    || (target.reviewId !== undefined && body.reviewId !== target.reviewId)
    || (target.baseVersion !== undefined && body.baseVersion !== target.baseVersion)) return invalid(response);
  return { formId: target.formId, reviewId: body.reviewId, baseVersion: body.baseVersion };
}

function checkLocation(response: Response, expected: URL, requested: URL) {
  const location = response.headers.get("location");
  if ((response.url && response.url !== requested.href) || response.redirected) invalid(response);
  if (location !== null && location !== expected.pathname && location !== expected.href) invalid(response);
  if (response.status === 201 && !location) invalid(response);
}

function checkExchange(response: Response, target: Target, view: Identity & { status?: unknown }) {
  const expected = new URL(`${reviewPath(target.formId)}/${view.reviewId}`, target.base);
  const requested = target.reviewId ? expected : new URL(reviewPath(target.formId), target.base);
  checkLocation(response, expected, requested);
  if (response.status !== 200 && !(response.status === 201 && !target.reviewId && view.status === "pending")) invalid(response);
}

function inspected(body: Body) {
  return typeof body.formName === "string" && typeof body.operationsJson === "string" && typeof body.binding === "string"
    && /^[A-Za-z0-9_-]{43}$/.test(body.binding) && Array.isArray(body.findings);
}

function pending(body: Body, identity: Identity, response: Response): DraftReview {
  if (typeof body.expiresAt !== "string" || !/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?Z$/.test(body.expiresAt)
    || !Number.isFinite(Date.parse(body.expiresAt))) return invalid(response);
  if (Date.parse(body.expiresAt) <= Date.now()) return { ...identity, status: "expired" };
  return { ...identity, status: "pending", expiresAt: body.expiresAt };
}

async function result(response: Response, target: Target): Promise<DraftReview> {
  const body = await readJson<Body>(response);
  const identity = identityOf(body, target, response);
  checkExchange(response, target, { ...identity, status: body.status });
  if (body.status === "stale" || body.status === "expired") return { ...identity, status: body.status };
  if (body.status === "pending") {
    if (target.reviewId && !inspected(body)) return invalid(response);
    return pending(body, identity, response);
  }
  return receipt(body, identity, response);
}

function receipt(body: Body, identity: Identity, response: Response): DraftReview {
  if (!version(body.version) || response.headers.get("etag") !== `"${body.version}"`
    || typeof body.contentHash !== "string" || !/^[0-9a-f]{64}$/.test(body.contentHash)) return invalid(response);
  const same = body.version === identity.baseVersion;
  if (!(body.status === "unchanged" && same) && !(body.status === "saved" && BigInt(body.version) > BigInt(identity.baseVersion))) return invalid(response);
  return { ...identity, status: body.status, version: body.version, contentHash: body.contentHash };
}

export function draftReviews(request: (path: string, options?: RequestInit) => Promise<Response>, base: URL) {
  return {
    async prepare(formId: string, baseVersion: string, input: DraftReviewInput) {
      if (!isReviewUuid(input.operationKey)) throw new TypeError("Expected a canonical nonempty UUID operation key.");
      const response = await request(reviewPath(formId), {
        method: "POST", headers: { "Content-Type": "application/json", "If-Match": `"${decimal(baseVersion)}"`, "Idempotency-Key": input.operationKey },
        body: JSON.stringify({ operationsJson: input.operationsJson, jsonData: input.jsonData }),
      });
      const review = await result(response, { base, formId, baseVersion });
      const disposition = response.status === 201 ? "created" as const : "replayed" as const;
      return { review, disposition };
    },
    async get(formId: string, reviewId: string) {
      if (!isReviewUuid(reviewId)) throw new TypeError("Expected a canonical nonempty review UUID.");
      return result(await request(`${reviewPath(formId)}/${reviewId}`), { base, formId, reviewId });
    },
  };
}
