import { setTimeout as sleep } from "node:timers/promises";
import { CommandError } from "./command-error.js";
import { deviceGrant, exchange, httpsUri, invalid, positiveSeconds, requestFields, submit, supported, usableSecret, type Discovery, type Grant } from "./oauth-issuer.js";

function instructions(reply: Record<string, unknown>, hub: URL) {
  const uri = httpsUri(reply.verification_uri);
  if (uri.origin !== hub.origin || uri.pathname !== "/device") return invalid();
  const code = reply.user_code;
  if (typeof code !== "string" || !/^[A-Z0-9]{4}-?[A-Z0-9]{4}$/.test(code)) return invalid();
  if (!usableSecret(reply.device_code)) return invalid();
  const privateCode = reply.device_code.replaceAll("-", "").toUpperCase();
  const publicCode = code.replace("-", "");
  if (publicCode.includes(privateCode) || privateCode.includes(publicCode)) return invalid();
  return `Visit ${uri.href} and enter ${code} to review this sign-in.\n`;
}

async function poll(url: string, credential: string, wait: { interval: number; signal: AbortSignal; scopes: string[] }) {
  let interval = wait.interval;
  for (;;) {
    await sleep(Math.min(interval, 600) * 1000, undefined, { signal: wait.signal });
    const response = await submit(url, { grant_type: deviceGrant, device_code: credential }, wait.signal);
    if (response.status === 200) return exchange(response, wait.scopes);
    if (response.status !== 400) throw new CommandError("Device sign-in failed.");
    const { error } = await response.json();
    if (error === "authorization_pending") continue;
    if (error === "expired_token") throw new CommandError("Device sign-in expired. Start a new login.");
    if (error === "access_denied") throw new CommandError("Device sign-in was denied.");
    if (error !== "slow_down") throw new CommandError("Device sign-in was refused.");
    interval += 5;
  }
}

export async function deviceLogin(grant: Grant, issuer: Discovery) {
  const hub = httpsUri(grant.hub);
  if (hub.pathname !== "/") throw new CommandError("Device sign-in requires the paired HTTPS Hub origin.");
  supported(issuer.metadata.grant_types_supported, deviceGrant);
  const token = issuer.endpoint("token_endpoint");
  const response = await submit(issuer.endpoint("device_authorization_endpoint"), requestFields(grant), grant.signal);
  if (response.status !== 200) throw new CommandError("Could not start device sign-in.");
  const reply = await response.json();
  const lifetime = Math.min(600, positiveSeconds(reply.expires_in));
  const interval = positiveSeconds(reply.interval ?? 5);
  const signal = AbortSignal.any([grant.signal, AbortSignal.timeout(lifetime * 1000)]);
  process.stderr.write(instructions(reply, hub));
  return poll(token, reply.device_code, { interval, signal, scopes: grant.scopes });
}
