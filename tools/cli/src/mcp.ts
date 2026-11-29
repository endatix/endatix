import { ProtocolError, ProtocolErrorCode, Server } from "@modelcontextprotocol/server";
import { serveStdio } from "@modelcontextprotocol/server/stdio";
import { serverInfo } from "./tool-result.js";
import { profileStore } from "./auth.js";
import { CommandError } from "./command-error.js";
import { authorizedClient, denial, ownerAccess, type Session } from "./mcp-access.js";
import { registerFormResources } from "./mcp-resources.js";
import { ownerTools } from "./mcp-tools.js";
import { errorResult } from "./owner-recovery.js";
import { resolveSession } from "./session.js";

type Tool = typeof ownerTools[number];

async function invoke(session: Session, tool: Tool, args: unknown) {
  try {
    return await tool.call(await authorizedClient(session, tool), args);
  } catch (error) {
    return errorResult(error);
  }
}

function registerTools(server: Server, session: Session) {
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
}

function server(session: Session) {
  const server = new Server(serverInfo, {
    capabilities: { tools: {}, resources: {}, completions: {} }, supportedProtocolVersions: ["2026-07-28", "2025-11-25"],
  });
  registerTools(server, session);
  registerFormResources(server, session);
  return server;
}

export async function serve(env: NodeJS.ProcessEnv) {
  if (env.ENDATIX_TOKEN !== undefined && !env.ENDATIX_TOKEN.trim()) throw new CommandError("ENDATIX_TOKEN is empty.");
  const session = await resolveSession(profileStore(env), env);
  serveStdio(() => server(session));
}
