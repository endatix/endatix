import { buildTools, type ToolInput, type ToolOutput } from "@endatix/agent-tools";
import { read, type Definition } from "@endatix/form-tools";
import { ApiError } from "@endatix/api-client";
import { Value } from "@sinclair/typebox/value";
import { jsonObject } from "./options.js";
import type { Client } from "./resource-commands.js";

const tool = buildTools.find(tool => tool.name === "get_form")!;
export const draftReadInput = tool.inputSchema;
type DraftRead = Extract<ToolOutput<"get_form">["result"], { projection: unknown }>;

function terminalField(field: string) {
  return field.replace(/[\p{Cc}\p{Bidi_Control}\u2028\u2029]/gu, character => {
    const escaped = JSON.stringify(character).slice(1, -1);
    return escaped !== character ? escaped : `\\u${character.charCodeAt(0).toString(16).padStart(4, "0")}`;
  });
}

function concise(projection: DraftRead["projection"]) {
  if (projection.kind === "outline") return projection.value;
  if (projection.kind === "references") {
    const { targets, edges, issues } = projection.value;
    return [`${targets.length} targets, ${edges.length} static references, ${issues.length} issues`,
      ...issues.map(issue => terminalField(`${issue.pointer}: ${issue.reason} (${JSON.stringify(issue.raw)})`))].join("\n");
  }
  return projection.value.map(entry => terminalField(`${entry.pointer}: ${JSON.stringify(entry.name)} (${entry.type})`)).join("\n") || "No matches.";
}

function renderForm(result: DraftRead, format: ToolInput<"get_form">["response_format"]) {
  const projection = format === "detailed"
    ? JSON.stringify(result.projection, null, 2).split("\n").map(terminalField).join("\n")
    : concise(result.projection);
  return `Form ${result.formId}, draft version ${result.version}\n${projection}`;
}

export async function draftDocument(client: Client, formId: string) {
  const head = await client.drafts.get(formId);
  try {
    const definition: Definition = jsonObject(head.definition, "draft");
    return { definition, version: head.version };
  } catch {
    throw new ApiError(200, "invalid-response", "Expected a draft definition object.");
  }
}

export async function readDraft(client: Client, { formId, read: request }: ToolInput<"get_form">, formatField?: (s: string) => string) {
  const { definition, version } = await draftDocument(client, formId);
  const value = request.kind === "outline" ? read(definition, request, formatField) : read(definition, request);
  const projection = { kind: request.kind, value };
  const output: unknown = { result: { formId, version, projection } };
  if (!Value.Check(tool.outputSchema, output) || !("projection" in output.result)) {
    throw new ApiError(200, "invalid-response", "The draft did not produce a valid form projection.");
  }
  return output.result;
}

export async function humanDraft(client: Client, input: ToolInput<"get_form">) {
  const format = input.response_format !== "detailed" ? terminalField : undefined;
  return renderForm(await readDraft(client, input, format), input.response_format);
}
