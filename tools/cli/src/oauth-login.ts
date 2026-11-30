import { createClient, forwarded } from "@endatix/api-client";
import { CommandError } from "./command-error.js";
import { deviceLogin } from "./oauth-device.js";
import { browserLogin, hasDesktop } from "./oauth-browser.js";
import { discovery, httpsUri, supported, type Grant } from "./oauth-issuer.js";
import type { ProfileStore } from "./profiles.js";
import { oauthAccount } from "./oauth-session.js";

interface LoginOptions {
  api: string; hub?: string; issuer?: string; resource?: string; device: boolean; scopes: string[];
}

async function authorize(grant: Grant, options: LoginOptions) {
  const issuer = await discovery(grant, grant.signal);
  for (const scope of grant.scopes) supported(issuer.metadata.scopes_supported, scope);
  if (grant.scopes.includes("offline_access")) {
    supported(issuer.metadata.grant_types_supported, "refresh_token");
    issuer.endpoint("revocation_endpoint");
  }
  if (options.device || !hasDesktop()) return deviceLogin(grant, issuer);
  return browserLogin(grant, issuer);
}

export async function oauthLogin(store: ProfileStore, options: LoginOptions) {
  const { api, issuer, resource, hub, scopes } = options;
  if (!issuer || !resource) throw new CommandError("Configure the exact OAuth --issuer and --resource for this installation.");
  httpsUri(api);
  const signal = AbortSignal.timeout(600000);
  const tokens = await authorize({ issuer, resource, hub, scopes, signal }, options).catch(error => {
    if (error?.name === "TimeoutError" || error?.name === "AbortError") throw new CommandError("Sign-in expired or was cancelled.");
    throw error;
  });
  const client = createClient(api, forwarded(tokens.accessToken), (url, init) =>
    fetch(url, { ...init, signal: AbortSignal.any([signal, AbortSignal.timeout(15000)]) }));
  const user = oauthAccount(await client.me());
  signal.throwIfAborted();
  const profile = await store.save({ api, issuer, resource, hub, ...user, kind: "oauth" }, tokens);
  return { ...profile, grantedScopes: tokens.scopes };
}
