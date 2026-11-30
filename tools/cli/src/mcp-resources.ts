import { formId } from "@endatix/agent-tools";
import { Value } from "@sinclair/typebox/value";
import { ProtocolError, ProtocolErrorCode, ResourceNotFoundError, type Server } from "@modelcontextprotocol/server";
import { ApiError } from "@endatix/api-client";
import { readDraft } from "./get-form.js";
import { denial, ownerAccess, type Session } from "./mcp-access.js";
import { ownerTools } from "./mcp-tools.js";

const template = "endatix://forms/{formId}";
const readTool = ownerTools.find(tool => tool.definition.name === "get_form")!;
const invalid = () => new ProtocolError(ProtocolErrorCode.InvalidParams, "Form resource unavailable.");

async function readable(session: Session) {
  const access = await ownerAccess(session);
  return denial(access, readTool) ? undefined : access.client;
}

// Resource protocol errors must not expose raw upstream response details.
async function resourceResult<R>(run: () => Promise<R>, uri?: string) {
  try {
    return await run();
  } catch (error) {
    if (error instanceof ProtocolError) throw error;
    if (uri && error instanceof ApiError && [403, 404].includes(error.status)) throw new ResourceNotFoundError(uri);
    throw new ProtocolError(ProtocolErrorCode.InternalError, "Could not read resources from the instance. Check the session and retry.");
  }
}

export function registerFormResources(server: Server, session: Session) {
  server.setRequestHandler("resources/list", () => ({ resources: [] }));
  server.setRequestHandler("resources/templates/list", () => resourceResult(async () => ({
    resourceTemplates: await readable(session) ? [{ name: "Form draft outline", uriTemplate: template, mimeType: "application/json" }] : [],
  })));
  server.setRequestHandler("completion/complete", ({ params }) => resourceResult(async () => {
    if (params.ref.type !== "ref/resource" || params.ref.uri !== template || params.argument.name !== "formId") throw invalid();
    return complete(session, params.argument.value.trim());
  }));
  server.setRequestHandler("resources/read", ({ params }) => resourceResult(async () => {
    const id = /^endatix:\/\/forms\/([0-9]+)$/.exec(params.uri)?.[1];
    if (!Value.Check(formId, id)) throw invalid();
    const client = await readable(session);
    if (!client) throw new ResourceNotFoundError(params.uri);
    const outline = await readDraft(client, { formId: id, read: { kind: "outline" } });
    return { contents: [{ uri: params.uri, mimeType: "application/json", text: JSON.stringify(outline) }] };
  }, params.uri));
}

async function complete(session: Session, search: string) {
  if (session.oauth) return { completion: { values: [] } }; // Completion uses the unmarked general forms list.
  const client = await readable(session);
  if (!client) return { completion: { values: [] } };
  if (search.length > 256) throw invalid();
  const page = await client.forms.list({ search: search || undefined, pageSize: 100 });
  const values = page.items.map(form => form.id);
  if (!values.every(id => Value.Check(formId, id))) throw invalid();
  return { completion: { values, hasMore: page.totalPages > 1 } };
}
