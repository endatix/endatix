import { CommandError } from "./command-error.js";
import type { Tokens } from "./secrets.js";

export const clientId = "endatix-cli";
export const deviceGrant = "urn:ietf:params:oauth:grant-type:device_code";
export interface Binding { issuer: string; resource: string }
export interface Grant extends Binding { hub?: string; offline: boolean; signal: AbortSignal }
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
  if (grant.offline) fields.scope = "offline_access";
  return fields;
}

export function submit(url: string, fields: Record<string, string>, signal: AbortSignal) {
  return fetch(url, { method: "POST", body: new URLSearchParams({ ...fields, client_id: clientId }),
    signal, redirect: "error", credentials: "omit" });
}

function approvedRefresh(reply: Fields, offline: boolean) {
  const refresh = reply.refresh_token;
  if (refresh !== undefined && (!offline || typeof refresh !== "string" || !refresh)) return invalid();
  if (reply.scope !== undefined && reply.scope !== (refresh ? "offline_access" : "")) return invalid();
  return refresh;
}

export async function exchange(response: Response, offline: boolean): Promise<Tokens> {
  if (response.status !== 200) throw new CommandError("OAuth token exchange failed. Sign in again.");
  const reply: Fields = await response.json();
  if (typeof reply?.token_type !== "string" || reply.token_type.toLowerCase() !== "bearer") return invalid();
  if (typeof reply.access_token !== "string" || !reply.access_token.trim()) return invalid();
  const expiresAt = Date.now() + positiveSeconds(reply.expires_in) * 1000;
  if (!Number.isSafeInteger(expiresAt)) return invalid();
  return { accessToken: reply.access_token, refreshToken: approvedRefresh(reply, offline), expiresAt };
}

export async function renewOAuth(binding: Binding, previous: Tokens) {
  if (!previous.refreshToken) throw new CommandError("This session cannot renew. Sign in again.");
  const signal = AbortSignal.timeout(15000);
  const issuer = await discovery(binding, signal);
  const response = await submit(issuer.endpoint("token_endpoint"), {
    grant_type: "refresh_token", refresh_token: previous.refreshToken,
  }, signal);
  const next = await exchange(response, true);
  if (!next.refreshToken) return invalid();
  return next;
}

export async function revokeOAuth(binding: Binding, current: Tokens) {
  if (!current.refreshToken) return invalid();
  const signal = AbortSignal.timeout(15000);
  const issuer = await discovery(binding, signal);
  const response = await submit(issuer.endpoint("revocation_endpoint"), {
    token: current.refreshToken, token_type_hint: "refresh_token",
  }, signal);
  if (response.status !== 200) throw new Error("Revocation unconfirmed.");
  await response.body?.cancel();
}
