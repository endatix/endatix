import { buildTools, generateSurfaces, type ToolInput } from "@endatix/agent-tools";
import { lint } from "@endatix/form-tools";
import { bind } from "./owner-tool.js";
export { failure } from "./owner-tool.js";
import { draftDocument, readDraft } from "./get-form.js";
import type { Client } from "./resource-commands.js";
import { submissionGet, submissionsList } from "./submission-tools.js";
import { webhookOperations } from "./webhook-tools.js";
import { previewDraft } from "./preview.js";
import { diffToolBytes } from "./tool-result.js";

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

const [get, search, , lintSpec, preview, diff, stats] = buildTools;
function conciseDraft({ formId, version, projection }: Awaited<ReturnType<typeof readDraft>>) {
  if (projection.kind !== "detail") return { formId, version, projection };
  const value = projection.value.map(({ pointer, name, type, title }) => ({ pointer, name, type, title }));
  return { formId, version, projection: { kind: projection.kind, value } };
}

export const ownerTools = [
  ...webhookOperations,
  bind(buildDefinition(diff.name), { ...diff, run: (client, { formId }) => client.drafts.diff(formId, diffToolBytes) }, "forms.view"),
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
