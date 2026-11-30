import { CommandError } from "./command-error.js";
import type { Tokens } from "./secrets.js";
import { credentialFields } from "./credential-fields.js";
import { grantedScopes, productAware, validScopes } from "./product-scopes.js";

export const clientId = "endatix-cli";
export const deviceGrant = "urn:ietf:params:oauth:grant-type:device_code";
export interface Binding { issuer: string; resource: string }
export interface Grant extends Binding { hub?: string; scopes: string[]; signal: AbortSignal }
export type Fields = Record<string, unknown>;

export function invalid(): never { throw new CommandError("Invalid OAuth issuer configuration or response."); }

export function httpsUri(value: unknown) {
  if (typeof value !== "string" || !value.startsWith("https://") || !URL.canParse(value)) return invalid();
  const url = new URL(value);
  if (url.protocol !== "https:" || url.username || url.password || /[?#\\\s]/.test(value)) return invalid();
  return url;
}

export function positiveSeconds(value: unknown) {
  if (typeof value !== "number" || !Number.isSafeInteger(value) || value <= 0) return invalid();
  return value;
}

export function supported(list: unknown, value: string) {
  if (!Array.isArray(list) || !list.includes(value)) throw new CommandError("The configured issuer does not support this sign-in request.");
}

export async function discovery(binding: Binding, signal: AbortSignal) {
  const origin = httpsUri(binding.issuer).origin;
  httpsUri(binding.resource);
  const metadataUrl = binding.issuer.replace(/\/?$/, "/.well-known/openid-configuration");
  const response = await fetch(metadataUrl, { redirect: "error", credentials: "omit", signal });
  if (response.status !== 200) throw new CommandError("OAuth issuer discovery failed.");
  const metadata: Fields = await response.json();
  if (metadata?.issuer !== binding.issuer) return invalid();
  function endpoint(name: string) {
    const url = httpsUri(metadata[name]);
    if (url.origin !== origin) return invalid();
    return url.href;
  }
  return { metadata, endpoint };
}

export type Discovery = Awaited<ReturnType<typeof discovery>>;

export function requestFields(grant: Grant) {
  const fields: Record<string, string> = { client_id: clientId, resource: grant.resource };
  if (grant.scopes.length) fields.scope = grant.scopes.join(" ");
  return fields;
}

export function submit(url: string, fields: Record<string, string>, signal: AbortSignal) {
  return fetch(url, { method: "POST", body: new URLSearchParams({ ...fields, client_id: clientId }),
    signal, redirect: "error", credentials: "omit" });
}

export function usableSecret(value: unknown): value is string {
  return typeof value === "string" && value.length > 0 && !/[^\x21-\x7e]/.test(value);
}

function boundedScope(value: unknown, upperBound: readonly string[]) {
  const scope = value === undefined ? upperBound.join(" ") : value;
  if (scope !== "" && (scope !== "offline_access" || !upperBound.includes(scope))) return invalid();
  return scope;
}

function approvedGrant(reply: Fields, upperBound: readonly string[]) {
  const refreshToken = reply.refresh_token;
  const scope = boundedScope(reply.scope, upperBound);
  if (refreshToken !== undefined && (!usableSecret(refreshToken) || scope !== "offline_access")) return invalid();
  if (reply.scope === "offline_access" && refreshToken === undefined) return invalid();
  // The issuer can omit scope on an unchecked Allow. Without a refresh
  // credential the only usable capability is identity, even if we requested renewal.
  return { scopes: refreshToken ? [scope] : [], refreshToken };
}

function checkedProductGrant(reply: Fields, ceiling: readonly string[]) {
  const scopes = grantedScopes(reply, ceiling);
  const refreshToken = reply.refresh_token;
  if (refreshToken !== undefined && !usableSecret(refreshToken)) return invalid();
  if (scopes.includes("offline_access") !== (refreshToken !== undefined)) return invalid();
  return { scopes, refreshToken, productGrant: true as const };
}

function accessCredential(reply: Fields) {
  if (typeof reply?.token_type !== "string" || reply.token_type.toLowerCase() !== "bearer") return invalid();
  if (!usableSecret(reply.access_token) || !/^[A-Za-z0-9._~+/-]+=*$/.test(reply.access_token)) return invalid();
  const expiresAt = Date.now() + positiveSeconds(reply.expires_in) * 1000;
  if (!Number.isSafeInteger(expiresAt)) return invalid();
  return { accessToken: reply.access_token, expiresAt };
}

export async function exchange(response: Response, upperBound: readonly string[], requireProductGrant = productAware(upperBound)): Promise<Tokens> {
  if (response.status !== 200) throw new CommandError("OAuth token exchange failed. Sign in again.");
  const reply = credentialFields(await response.text()) ?? invalid();
  if (!requireProductGrant && reply.endatix_granted_scopes !== undefined) return invalid();
  const grant = requireProductGrant ? checkedProductGrant(reply, upperBound) : approvedGrant(reply, upperBound);
  return { ...accessCredential(reply), ...grant };
}

export function storedScopes(tokens: Tokens) {
  if (tokens.productGrant !== undefined) {
    if (tokens.productGrant !== true || !validScopes(tokens.scopes)) return invalid();
    if (tokens.scopes.includes("offline_access") !== (tokens.refreshToken !== undefined)) return invalid();
    return tokens.scopes;
  }
  const expected = tokens.refreshToken === undefined ? [] : ["offline_access"];
  if (!Array.isArray(tokens.scopes) || tokens.scopes.length !== expected.length ||
      expected.some((scope, i) => tokens.scopes![i] !== scope)) {
    throw new CommandError("OAuth grant is unavailable. Sign in again.");
  }
  return tokens.scopes;
}

export async function renewOAuth(binding: Binding, previous: Tokens) {
  const scopes = storedScopes(previous);
  if (!scopes.includes("offline_access") || !usableSecret(previous.refreshToken)) {
    throw new CommandError("This session cannot renew. Sign in again.");
  }
  const signal = AbortSignal.timeout(15000);
  const issuer = await discovery(binding, signal);
  const response = await submit(issuer.endpoint("token_endpoint"), {
    grant_type: "refresh_token", refresh_token: previous.refreshToken,
  }, signal);
  return exchange(response, scopes, previous.productGrant === true);
}

export async function revokeOAuth(binding: Binding, current: Tokens) {
  if (!storedScopes(current).includes("offline_access") || !usableSecret(current.refreshToken)) return invalid();
  const signal = AbortSignal.timeout(15000);
  const issuer = await discovery(binding, signal);
  const response = await submit(issuer.endpoint("revocation_endpoint"), {
    token: current.refreshToken, token_type_hint: "refresh_token",
  }, signal);
  if (response.status !== 200) throw new Error("Revocation unconfirmed.");
  await response.body?.cancel();
}
