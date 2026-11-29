import { createHmac, timingSafeEqual } from "node:crypto";
import { createServer, type IncomingMessage, type ServerResponse } from "node:http";
import { profileStore } from "./auth.js";
import { CommandError } from "./command-error.js";
import { options, required } from "./options.js";
import { resolveSession } from "./session.js";
import { signingKey } from "./webhook-commands.js";
import { apiBase } from "@endatix/api-client";

export const listenUsage = "endatix events listen --forward-to <loopback-url> --signing-key-file <path> [--listen-on <loopback-url>]";
const defaultIngress = "http://127.0.0.1:4242/endatix";
const maximumBody = 1024 * 1024;

function localUrl(text: string) {
  const url = URL.parse(text);
  if (!url || url.username || url.password || url.hash || !["http:", "https:"].includes(url.protocol)) {
    throw new CommandError("Expected an HTTP(S) loopback URL without credentials or a fragment.");
  }
  if (url.hostname === "localhost") url.hostname = "127.0.0.1";
  if (url.hostname !== "[::1]" && !/^127(?:\.\d{1,3}){3}$/.test(url.hostname)) {
    throw new CommandError("The listener and receiver must use loopback addresses.");
  }
  return url;
}

async function rawBody(request: IncomingMessage) {
  const parts: Buffer[] = [];
  let length = 0;
  for await (const part of request) {
    length += part.length;
    if (length > maximumBody) throw new CommandError("Webhook body exceeds the listener limit.");
    parts.push(part);
  }
  return Buffer.concat(parts, length);
}

function verified(body: Buffer, headers: IncomingMessage["headers"], key: Buffer) {
  const stamp = headers["x-endatix-timestamp"];
  const signatures = headers["x-endatix-signature"];
  if (typeof stamp !== "string" || !/^\d{10}$/.test(stamp) || Math.abs(Date.now() / 1000 - Number(stamp)) > 300) return false;
  if (typeof signatures !== "string") return false;
  const expected = createHmac("sha256", key).update(`${stamp}.`, "ascii").update(body).digest();
  return signatures.split(",").map(value => value.trim()).some(value =>
    /^v1=[a-f0-9]{64}$/.test(value) && timingSafeEqual(expected, Buffer.from(value.slice(3), "hex")));
}

function deliveryHeaders(request: IncomingMessage) {
  const headers = new Headers({ "Content-Type": "application/json" });
  for (const suffix of ["timestamp", "signature", "hook-id", "event", "entity", "action"]) {
    const name = `x-endatix-${suffix}`;
    const value = request.headers[name];
    if (typeof value === "string") headers.set(name, value);
  }
  return headers;
}

async function forward(request: IncomingMessage, response: ServerResponse, target: { receiver: URL; key: Buffer }) {
  const body = await rawBody(request);
  if (!verified(body, request.headers, target.key)) {
    response.writeHead(401).end();
    return;
  }
  const result = await fetch(target.receiver, { method: "POST", headers: deliveryHeaders(request), body: new Uint8Array(body),
    redirect: "error", credentials: "omit", signal: AbortSignal.timeout(10000) });
  await result.body?.cancel();
  response.writeHead(result.ok ? 204 : 502).end();
}

async function requireLocalIngress(env: NodeJS.ProcessEnv) {
  const api = env.ENDATIX_API_URL && !env.ENDATIX_PROFILE ? apiBase(env.ENDATIX_API_URL)
    : new URL((await resolveSession(profileStore(env), env)).api);
  if (api.hostname.replace(/\.$/, "") === "api.endatix.com") {
    throw new CommandError("Endatix Cloud requires a publicly reachable webhook URL or a tunnel you provide.");
  }
}

export async function listen(argv: string[], env: NodeJS.ProcessEnv) {
  const { fields } = options(argv, ["listen-on", "forward-to", "signing-key-file"]);
  await requireLocalIngress(env);
  const ingress = localUrl(fields["listen-on"] ?? defaultIngress);
  const receiver = localUrl(required(fields["forward-to"], "forward-to"));
  if (ingress.protocol !== "http:" || ingress.search || ingress.href === receiver.href) {
    throw new CommandError("Use a distinct local HTTP listener URL without a query.");
  }
  const key = Buffer.from(await signingKey(required(fields["signing-key-file"], "signing-key-file")), "base64");
  const server = createServer((request, response) => {
    if (request.method !== "POST" || request.url !== ingress.pathname + ingress.search) return void response.writeHead(404).end();
    void forward(request, response, { receiver, key }).catch(() => response.writeHead(502).end());
  });
  await new Promise<void>((resolve, reject) => server.once("error", reject)
    .listen(Number(ingress.port || 80), ingress.hostname.replace(/^\[|\]$/g, ""), resolve));
  const address = server.address();
  if (address && typeof address !== "string") ingress.port = String(address.port);
  return JSON.stringify({ listening: ingress.origin + ingress.pathname });
}
