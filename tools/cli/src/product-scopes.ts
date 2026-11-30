import { CommandError } from "./command-error.js";

const products = ["forms:read", "submissions:read", "submissions:write", "webhooks:read", "webhooks:test", "webhooks:manage"];
const vocabulary = [...products, "offline_access"];

export function validScopes(value: unknown): value is string[] {
  return Array.isArray(value) && value.length <= vocabulary.length && value.every(s => vocabulary.includes(s))
    && new Set(value).size === value.length;
}

export function requestedScopes(options: { name?: string; value?: unknown }[]) {
  const scopes: string[] = [];
  for (const option of options) {
    if (option.name === "offline-access") scopes.push("offline_access");
    if (option.name !== "scope") continue;
    if (typeof option.value !== "string" || !products.includes(option.value)) {
      throw new CommandError(`--scope requires one of: ${products.join(", ")}.`);
    }
    scopes.push(option.value);
  }
  if (!validScopes(scopes)) throw new CommandError("Request each scope only once.");
  return scopes;
}

export function productAware(scopes: readonly string[]) {
  return scopes.some(scope => scope !== "offline_access");
}

function matchesStandard(scopes: string[], standard: unknown) {
  if (!scopes.length) return standard === undefined;
  if (typeof standard !== "string" || standard.length > 104) return false;
  const members = standard.split(" ");
  return validScopes(members) && members.length === scopes.length && members.every(s => scopes.includes(s));
}

export function grantedScopes(reply: Record<string, unknown>, ceiling: readonly string[]) {
  const scopes = reply.endatix_granted_scopes;
  if (validScopes(scopes) && matchesStandard(scopes, reply.scope)) {
    const subset = ceiling.filter(scope => scopes.includes(scope));
    if (subset.length === scopes.length && subset.every((scope, i) => scope === scopes[i])) return scopes;
  }
  throw new CommandError("Invalid approved OAuth scope response.");
}
