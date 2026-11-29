import { ApiError } from "@endatix/api-client";
import { CommandError } from "./command-error.js";
import { OwnerDenied, RenewalRejected } from "./mcp-access.js";
import { failure } from "./mcp-tools.js";
import { InvalidApiDestination } from "./session.js";

function forbidden(code: string, hub?: string) {
  if (code === "insufficient_scope") return failure("insufficient_scope", "The API requires a broader scope.");
  if (code === "required_action") {
    return failure("permission_denied", `Complete the required account action in your Hub${hub ? `: ${hub}` : "."}`);
  }
  return failure("permission_denied", "The API refused this request.");
}

function apiFailure(error: ApiError, hub?: string) {
  if (error.status === 401) return failure("sign_in_required", "The API requires sign-in.");
  if (error.status === 403) return forbidden(error.code, hub);
  if (error.status === 404) return failure("not_found", "The API could not find this resource.");
  if ([400, 422].includes(error.status)) return failure("invalid_input", `The API rejected the request (HTTP ${error.status}).`);
  if (error.status < 400 && error.code === "invalid-response") return failure("invalid_response", "The API returned an invalid response.");
  return failure("upstream_failure", `API request failed (HTTP ${error.status}).`);
}

export function errorResult(error: unknown, hub?: string) {
  if (error instanceof ApiError) return apiFailure(error, hub);
  if (error instanceof OwnerDenied) return failure(error.code, error.message);
  if (error instanceof RenewalRejected) return failure("sign_in_required", error.message);
  if (error instanceof InvalidApiDestination) return failure("session_unavailable", error.message,
    "Correct ENDATIX_API_URL or select a profile with a valid API URL.");
  if (error instanceof CommandError) return failure("session_unavailable", "Could not confirm the current CLI session.");
  return failure("upstream_failure", "Could not complete the request to the instance.");
}
