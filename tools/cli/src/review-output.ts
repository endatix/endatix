import { ApiError, type DraftReview } from "@endatix/api-client";
import { CommandError } from "./command-error.js";
import { RequiredAccountAction } from "./session.js";

const resumeEffect = "Resume resends the original request. If Forms never received it, this can create a pending proposal; it cannot save the draft.";

export class UnconfirmedPrepare extends CommandError {
  readonly code = "prepare_outcome_unknown";
  readonly recovery;
  constructor(formId: string, operationKey: string) {
    const command = `endatix forms review-resume --form-id ${formId} --idempotency-key ${operationKey}`;
    super(`Prepare outcome unconfirmed. ${resumeEffect} Use ${command}.`);
    this.recovery = { formId, operationKey, command, mayCreatePendingProposal: true };
  }
}

export function notifyResume(json: boolean) {
  const notice = { event: "notice", code: "resume_may_create", message: resumeEffect, mayCreatePendingProposal: true };
  process.stderr.write((json ? JSON.stringify(notice) : resumeEffect) + "\n");
}

function problem(error: unknown) {
  if (error instanceof UnconfirmedPrepare) return { code: error.code, message: error.message, recovery: error.recovery };
  if (error instanceof RequiredAccountAction) return { code: "required_action", message: error.message, recovery: { hub: error.hub } };
  if (error instanceof ApiError) {
    const statusCodes: Record<number,string> = {400:"invalid_input",401:"sign_in_required",403:"permission_denied",404:"not_found",
      409:"conflict",410:"expired",412:"stale_base",503:"unavailable"};
    const code = error.code === "invalid-response" ? "invalid_response" : statusCodes[error.status] ?? "api_request_failed";
    return { code, httpStatus: error.status, message: `Review request failed (HTTP ${error.status}).` };
  }
  return { code: "review_unavailable", message: error instanceof CommandError ? error.message : "Could not access the review or stored profile." };
}

export function reviewFailure(error: unknown, json: boolean) {
  const safe = problem(error);
  return json ? JSON.stringify({ event: "error", ...safe }) : safe.message;
}

export function reviewOutput(review: DraftReview, options: { json: boolean; hub: string }, disposition?: "created" | "replayed") {
  const { status, ...fields } = review;
  const prefix = disposition === "created" ? "Created proposal. " : disposition === "replayed" ? "Recovered original proposal. " : "";
  if (review.status === "pending") {
    const url = new URL(options.hub);
    url.pathname = `${url.pathname.replace(/\/$/, "")}/forms/${review.formId}/draft-reviews/${review.reviewId}`;
    return options.json ? JSON.stringify({ kind: "review_required", disposition, ...fields, reviewUrl: url.href })
      : `${prefix}Review ${review.reviewId} awaits independent approval until ${review.expiresAt}:\n${url.href}`;
  }
  if (options.json) return JSON.stringify({ kind: status, disposition, ...fields });
  return "version" in review ? `${prefix}Review ${review.reviewId}: ${status} at Version ${review.version} (${review.contentHash}).`
    : `${prefix}Review ${review.reviewId}: ${status}.`;
}
