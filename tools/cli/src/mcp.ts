import { ApiError } from "@endatix/api-client";
import { ProtocolError, ProtocolErrorCode, Server } from "@modelcontextprotocol/server";
import { serveStdio } from "@modelcontextprotocol/server/stdio";
import { createRequire } from "node:module";
import { profileStore } from "./auth.js";
import { CommandError } from "./command-error.js";
import { ownerAccess, RenewalRejected, type Session } from "./mcp-access.js";
import { failure, ownerTools } from "./mcp-tools.js";
import { resolveSession } from "./session.js";

type Access = Awaited<ReturnType<typeof ownerAccess>>;
type Tool = typeof ownerTools[number];

function denial(access: Access, tool: Tool) {
  const needed = tool.definition._meta["endatix.com/scopes"];
  if (access.scopes && !needed.every(scope => access.scopes!.has(scope))) return "insufficient_scope";
  if (!access.isAdmin && !access.permissions.has(tool.permission)) return "permission_denied";
}

function apiFailure(error: ApiError) {
  if (error.status === 401) return failure("sign_in_required", "The API requires sign-in.");
  if (error.status === 403 && error.code === "insufficient_scope") return failure("insufficient_scope", "The API requires a broader scope.");
  if (error.status === 403) return failure("permission_denied",
      error.code === "required_action" ? "Complete the required account action in your Hub." : "The API refused this request.");
  if (error.status === 404) return failure("not_found", "The API could not find this resource.");
  if ([400, 422].includes(error.status)) return failure("invalid_input", `The API rejected the request (HTTP ${error.status}).`);
  if (error.status < 400 && error.code === "invalid-response") return failure("invalid_response", "The API returned an invalid result.");
  return failure("upstream_failure", `API request failed (HTTP ${error.status}).`);
}

function errorResult(error: unknown) {
  if (error instanceof ApiError) return apiFailure(error);
  if (error instanceof RenewalRejected) return failure("sign_in_required", error.message);
  if (error instanceof CommandError) return failure("session_unavailable", "Could not confirm the current CLI session.");
  return failure("upstream_failure", "Could not complete the request to the instance.");
}

async function invoke(session: Session, tool: Tool, args: unknown) {
  try {
    const access = await ownerAccess(session);
    const refused = denial(access, tool);
    if (refused) return failure(refused, "This tool is unavailable for the current credential.");
    return await tool.call(access.client, args);
  } catch (error) {
    return errorResult(error);
  }
}

function server(session: Session) {
  const { version } = createRequire(import.meta.url)("../package.json");
  const server = new Server({ name: "endatix", version }, {
    capabilities: { tools: {} }, supportedProtocolVersions: ["2026-07-28", "2025-11-25"],
  });
  server.setRequestHandler("tools/list", async () => {
    try {
      const access = await ownerAccess(session);
      return { tools: ownerTools.filter(tool => !denial(access, tool)).map(tool => tool.definition) };
    } catch (error) {
      throw new ProtocolError(ProtocolErrorCode.InternalError, errorResult(error).content[0].text);
    }
  });
  server.setRequestHandler("tools/call", ({ params }) => {
    const tool = ownerTools.find(tool => tool.definition.name === params.name);
    if (!tool) throw new ProtocolError(ProtocolErrorCode.InvalidParams, "Unknown owner tool.");
    return invoke(session, tool, params.arguments ?? {});
  });
  return server;
}

export async function serve(env: NodeJS.ProcessEnv) {
  if (env.ENDATIX_TOKEN !== undefined && !env.ENDATIX_TOKEN.trim()) throw new CommandError("ENDATIX_TOKEN is empty.");
  const session = await resolveSession(profileStore(env), env);
  serveStdio(() => server(session));
}
