import { spawn } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { once } from "node:events";
import { createServer, type IncomingMessage, type Server } from "node:http";
import { CommandError } from "./command-error.js";
import { exchange, requestFields, submit, supported, type Discovery, type Grant } from "./oauth-issuer.js";

export function hasDesktop() {
  if (!process.stdin.isTTY) return false;
  if (process.platform === "linux") return Boolean(process.env.DISPLAY || process.env.WAYLAND_DISPLAY);
  return !process.env.SSH_CONNECTION && ["darwin", "win32"].includes(process.platform);
}

function openBrowser(url: URL, failed: () => void) {
  const command = process.platform === "darwin" ? "open" : process.platform === "win32" ? "rundll32.exe" : "xdg-open";
  const args = process.platform === "win32" ? ["url.dll,FileProtocolHandler", url.href] : [url.href];
  const child = spawn(command, args, { stdio: "ignore", windowsHide: true });
  child.once("error", failed);
  child.once("exit", code => { if (code !== 0) failed(); });
  child.unref();
}

function single(params: URLSearchParams, key: string) {
  const values = params.getAll(key);
  if (values.length > 1) throw new CommandError("Ambiguous OAuth callback.");
  return values[0];
}

function authorizationCode(params: URLSearchParams, request: URL, issuer: string) {
  if (single(params, "iss") !== issuer || single(params, "state") !== request.searchParams.get("state")) {
    throw new CommandError("Callback issuer or state did not match this sign-in.");
  }
  const error = single(params, "error");
  const code = single(params, "code");
  if (error === "access_denied" && code === undefined) throw new CommandError("Sign-in was denied.");
  if (!code || error !== undefined) throw new CommandError("The issuer did not return an authorization code.");
  return code;
}

function callbackQuery(req: IncomingMessage, redirect: URL) {
  if (req.method !== "GET" || req.headers.host !== redirect.host || !req.url?.startsWith("/callback?")) return;
  return new URLSearchParams(req.url.slice("/callback?".length));
}

function waitForCode(server: Server, request: URL, grant: Grant) {
  return new Promise<string>((resolve, reject) => {
    grant.signal.throwIfAborted();
    grant.signal.addEventListener("abort", () => reject(grant.signal.reason), { once: true });
    server.on("request", (req, res) => {
      res.setHeader("Cache-Control", "no-store");
      res.setHeader("Referrer-Policy", "no-referrer");
      const params = callbackQuery(req, new URL(request.searchParams.get("redirect_uri")!));
      if (!params) return res.writeHead(404).end();
      try {
        resolve(authorizationCode(params, request, grant.issuer));
        res.end("Return to the CLI to finish sign-in.");
      } catch (error) {
        reject(error);
        res.writeHead(400).end("Sign-in did not complete.");
      }
    });
    openBrowser(request, () => reject(new CommandError("Could not open the browser. Start a new login with --device.")));
  });
}

async function listenForGrant(request: URL, grant: Grant) {
  const server = createServer();
  try {
    server.listen(0, "127.0.0.1");
    await once(server, "listening", { signal: grant.signal });
    const address = server.address();
    if (!address || typeof address === "string") throw new CommandError("Loopback listener is unavailable.");
    const redirect = `http://127.0.0.1:${address.port}/callback`;
    request.searchParams.set("redirect_uri", redirect);
    const code = await waitForCode(server, request, grant);
    return { code, redirect_uri: redirect };
  } finally {
    server.close();
    server.closeAllConnections();
  }
}

export async function browserLogin(grant: Grant, issuer: Discovery) {
  supported(issuer.metadata.grant_types_supported, "authorization_code");
  supported(issuer.metadata.response_types_supported, "code");
  supported(issuer.metadata.code_challenge_methods_supported, "S256");
  const token = issuer.endpoint("token_endpoint");
  const request = new URL(issuer.endpoint("authorization_endpoint"));
  const verifier = randomBytes(32).toString("base64url");
  request.search = new URLSearchParams({ ...requestFields(grant), response_type: "code",
    state: randomBytes(32).toString("base64url"), code_challenge_method: "S256",
    code_challenge: createHash("sha256").update(verifier).digest("base64url") }).toString();
  const reply = await listenForGrant(request, grant);
  const response = await submit(token, { grant_type: "authorization_code", ...reply, code_verifier: verifier }, grant.signal);
  return exchange(response, grant.offline);
}
