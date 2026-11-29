import { buildTools, generateSurfaces, readFailure, type ToolInput } from "@endatix/agent-tools";
import { lint } from "@endatix/form-tools";
import { type Static, type TObject } from "@sinclair/typebox";
import { Value } from "@sinclair/typebox/value";
import { readDraft } from "./get-form.js";
import type { Client } from "./resource-commands.js";
import { submissionGet, submissionsList } from "./submission-tools.js";

async function searchForms(client: Client, { search, page, pageSize }: ToolInput<"search_forms">) {
  const found = await client.forms.list({ search, page, pageSize });
  return { page: found.page, pageSize: found.pageSize, totalPages: found.totalPages, totalRecords: found.totalRecords,
    items: found.items.map(({ id, name }) => ({ id, name })) };
}

async function lintForm(client: Client, { formId }: ToolInput<"lint_form">) {
  const head = await client.drafts.get(formId);
  return { formId, version: head.version, ...lint(JSON.parse(head.definition)) };
}

const generated = generateSurfaces().mcp;
function buildDefinition(name: string) {
  return generated.find(def => def.name === name)!;
}

function submissionDefinition(tool: typeof submissionsList | typeof submissionGet) {
  const { run, ...definition } = tool;
  return { ...definition, annotations: { readOnlyHint: true, destructiveHint: false, idempotentHint: true, openWorldHint: false },
    _meta: { "endatix.com/scopes": ["submissions:read"] } };
}

interface Operation<I extends TObject> {
  inputSchema: I;
  outputSchema: TObject;
  run(client: Client, input: Static<I>): Promise<unknown>;
}

function bind<I extends TObject>(definition: ReturnType<typeof buildDefinition> | ReturnType<typeof submissionDefinition>,
  operation: Operation<I>, permission: string) {
  return { definition, permission, async call(client: Client, args: unknown) {
    if (!Value.Check(operation.inputSchema, args)) return failure("invalid_input", "Check the tool arguments against its input schema.");
    const output = { result: await operation.run(client, args) };
    if (!Value.Check(operation.outputSchema, output)) throw new Error("Invalid tool output.");
    return result(output);
  } };
}

function result(output: Record<string, unknown>) {
  return { structuredContent: output, content: [{ type: "text" as const, text: JSON.stringify(output) }] };
}

export function failure(code: Static<typeof readFailure>["code"], message: string) {
  const recovery = code === "invalid_input" ? "Correct the input and retry." : "Check the account, access and selected resource.";
  const error = { kind: "error", code, message, recovery };
  if (!Value.Check(readFailure, error)) throw new Error("Invalid recovery result.");
  return { ...result({ result: error }), isError: true };
}

const [get, search, , lintSpec] = buildTools;
export const ownerTools = [
  bind(buildDefinition(get.name), { ...get, run: readDraft }, "forms.view"),
  bind(buildDefinition(search.name), { ...search, run: searchForms }, "forms.view"),
  bind(buildDefinition(lintSpec.name), { ...lintSpec, run: lintForm }, "forms.view"),
  bind(submissionDefinition(submissionsList), submissionsList, "submissions.view"),
  bind(submissionDefinition(submissionGet), submissionGet, "submissions.view"),
];
