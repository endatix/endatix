import { buildTools, generateSurfaces, readFailure, type ToolInput } from "@endatix/agent-tools";
import { lint } from "@endatix/form-tools";
import { ApiError } from "@endatix/api-client";
import { type Static, type TObject } from "@sinclair/typebox";
import { Value } from "@sinclair/typebox/value";
import { draftDocument, readDraft } from "./get-form.js";
import type { Client } from "./resource-commands.js";
import { submissionGet, submissionsList } from "./submission-tools.js";
import { previewDraft } from "./preview.js";

async function searchForms(client: Client, { search, page, pageSize }: ToolInput<"search_forms">) {
  const found = await client.forms.list({ search, page, pageSize });
  return { page: found.page, pageSize: found.pageSize, totalPages: found.totalPages, totalRecords: found.totalRecords,
    items: found.items.map(item => ({ id: item?.id, name: item?.name })) };
}

async function lintForm(client: Client, { formId }: ToolInput<"lint_form">) {
  const { version, definition } = await draftDocument(client, formId);
  return { formId, version, ...lint(definition) };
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

interface Operation<I extends TObject, R> {
  inputSchema: I;
  outputSchema: TObject;
  run(client: Client, input: Static<I>): Promise<R>;
  concise?(value: R): unknown;
}

function bind<I extends TObject, R>(definition: ReturnType<typeof buildDefinition> | ReturnType<typeof submissionDefinition>,
  operation: Operation<I, R>, permission: string) {
  return { definition, permission, async call(client: Client, args: unknown) {
    if (!Value.Check(operation.inputSchema, args)) return failure("invalid_input", "Check the tool arguments against its input schema.");
    const output = { result: await operation.run(client, args) };
    if (!Value.Check(operation.outputSchema, output)) throw new ApiError(200, "invalid-response", "Invalid tool output.");
    if (output.result && typeof output.result === "object" && "kind" in output.result && output.result.kind === "error") {
      return { ...result(output), isError: true };
    }
    if (args.response_format === "detailed") return result(output, JSON.stringify(output, null, 2));
    const presentation = operation.concise ? { result: operation.concise(output.result) } : output;
    return result(output, JSON.stringify(presentation));
  } };
}

function result(output: Record<string, unknown>, text = JSON.stringify(output)) {
  return { structuredContent: output, content: [{ type: "text" as const, text }] };
}

const recoveryByCode = {
  invalid_input: "Correct the input and retry.", invalid_response: "Check the instance's API response and version before retrying.",
  upstream_failure: "Check the instance's availability and retry.", session_unavailable: "Check the stored login and selected instance.",
  sign_in_required: "Sign in again or replace the explicit token.", permission_denied: "Check the account's permissions.",
  insufficient_scope: "Use a credential with the required scope.", not_found: "Check the resource ID and selected instance.",
} satisfies Record<Static<typeof readFailure>["code"], string>;

export function failure(code: Static<typeof readFailure>["code"], message: string) {
  const error = { kind: "error", code, message, recovery: recoveryByCode[code] };
  if (!Value.Check(readFailure, error)) throw new Error("Invalid recovery result.");
  return { ...result({ result: error }), isError: true };
}

const [get, search, , lintSpec, preview, diff, stats] = buildTools;
function conciseDraft({ formId, version, projection }: Awaited<ReturnType<typeof readDraft>>) {
  if (projection.kind !== "detail") return { formId, version, projection };
  const value = projection.value.map(({ pointer, name, type, title }) => ({ pointer, name, type, title }));
  return { formId, version, projection: { kind: projection.kind, value } };
}

export const ownerTools = [
  bind(buildDefinition(diff.name), { ...diff, run: (client, { formId }) => client.drafts.diff(formId) }, "forms.view"),
  bind(buildDefinition(stats.name), { ...stats, run: (client, { formId }) => client.submissions.stats(formId) }, "submissions.view"),
  bind(buildDefinition(preview.name), { ...preview, run: previewDraft }, "forms.view"),
  bind(buildDefinition(get.name), { ...get, run: readDraft, concise: conciseDraft }, "forms.view"),
  bind(buildDefinition(search.name), { ...search, run: searchForms,
    concise: ({ page, totalPages, items }) => ({ page, totalPages, items }) }, "forms.view"),
  bind(buildDefinition(lintSpec.name), { ...lintSpec, run: lintForm,
    concise: ({ formId, version, findings }) => ({ formId, version, findings }) }, "forms.view"),
  bind(submissionDefinition(submissionsList), submissionsList, "submissions.view"),
  bind(submissionDefinition(submissionGet), submissionGet, "submissions.view"),
];
