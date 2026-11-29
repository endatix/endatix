import { readFailure } from "@endatix/agent-tools";
import { ApiError } from "@endatix/api-client";
import { type Static, type TObject } from "@sinclair/typebox";
import { Value } from "@sinclair/typebox/value";
import type { Client } from "./resource-commands.js";
import { detailedResult, result } from "./tool-result.js";

interface Operation<I extends TObject, R> {
  inputSchema: I;
  outputSchema: TObject;
  run(client: Client, input: Static<I>): Promise<R>;
  concise?(value: R): unknown;
}

export function bind<D, I extends TObject, R>(definition: D, operation: Operation<I, R>, permission: string) {
  return { definition, permission, async call(client: Client, args: unknown) {
    if (!Value.Check(operation.inputSchema, args)) return failure("invalid_input", "Check the tool arguments against its input schema.");
    const output = { result: await operation.run(client, args) };
    if (!Value.Check(operation.outputSchema, output)) throw new ApiError(200, "invalid-response", "Invalid tool output.");
    if (output.result && typeof output.result === "object" && "kind" in output.result && output.result.kind === "error") {
      return { ...result(output), isError: true };
    }
    if (args.response_format === "detailed") return detailedResult(output);
    const presentation = operation.concise ? { result: operation.concise(output.result) } : output;
    return result(output, JSON.stringify(presentation));
  } };
}

const recoveryByCode = {
  invalid_input: "Correct the input and retry.", invalid_response: "Check the instance's API response and version before retrying.",
  upstream_failure: "Check the instance's availability and retry.", session_unavailable: "Check the stored login and selected instance.",
  sign_in_required: "Sign in again or replace the explicit token.", permission_denied: "Check the account's permissions.",
  insufficient_scope: "Use a credential with the required scope.", not_found: "Check the resource ID and selected instance.",
} satisfies Record<Static<typeof readFailure>["code"], string>;

export function failure(code: Static<typeof readFailure>["code"], message: string, recovery = recoveryByCode[code]) {
  const error = { kind: "error", code, message, recovery };
  if (!Value.Check(readFailure, error)) throw new Error("Invalid recovery result.");
  return { ...result({ result: error }), isError: true };
}
