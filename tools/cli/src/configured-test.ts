import { object } from "@endatix/agent-tools";
import { ApiError } from "@endatix/api-client";
import { Type as T, type Static } from "@sinclair/typebox";
import { Value } from "@sinclair/typebox/value";
import type { Client } from "./resource-commands.js";

export const destinationKey = T.String({ pattern: "^[0-9a-f]{64}$" });
export const ownerScope = T.Union([T.Literal("form"), T.Literal("tenant")]);
const selector = T.Union([destinationKey, T.Null()]);
const delivered = object({ scope: ownerScope, destinationKey, outcome: T.Literal("delivered") });
const unsuccessful = T.Union([T.Literal("disabled"), T.Literal("empty"), T.Literal("refused"), T.Literal("failed")]);
const receipt = object({ scope: ownerScope, destinationKey: selector, outcome: unsuccessful });
const unrecognized = object({ scope: ownerScope, destinationKey: selector, outcome: T.Literal("unknown") });
const error = object({ kind: T.Literal("error"), code: T.Union([T.Literal("delivery_failed"),
  T.Literal("delivery_unavailable"), T.Literal("delivery_unknown")]), message: T.String(), recovery: T.String(),
  receipt: T.Optional(T.Union([receipt, unrecognized])) });
export const configuredTestResult = T.Union([delivered, error]);

const history = "Check delivery history on the destination owner before sending another test.";
function unknown(): Static<typeof error> {
  return { kind: "error", code: "delivery_unknown", message: "The delivery outcome could not be confirmed.", recovery: history };
}

interface Target { formId?: string; eventName: string; destinationKey: string }
function classify(wire: Awaited<ReturnType<Client["webhooks"]["test"]>>, target: Target): Static<typeof configuredTestResult> {
  if (!wire || (wire.destinationKey !== null && wire.destinationKey !== target.destinationKey)) return unknown();
  if (target.formId === undefined && wire.scope !== "tenant") return unknown();
  const safe = { scope: wire.scope, destinationKey: wire.destinationKey, outcome: wire.outcome };
  if (Value.Check(delivered, safe)) return safe;
  if (!Value.Check(receipt, safe)) {
    const normalized = { ...safe, outcome: "unknown" };
    return Value.Check(unrecognized, normalized) ? { ...unknown(), receipt: normalized } : unknown();
  }
  return { kind: "error", code: safe.outcome === "failed" ? "delivery_failed" : "delivery_unavailable",
    receipt: safe, message: `Webhook test outcome: ${safe.outcome}.`, recovery: history };
}

export async function configuredTest(client: Client, target: Target) {
  try {
    const wire = await client.webhooks.test(target.formId, target.eventName, target.destinationKey);
    return classify(wire, target);
  } catch (error) {
    if (error instanceof ApiError && [400, 401, 403, 404, 422].includes(error.status)) throw error;
    return unknown();
  }
}
