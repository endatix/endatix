import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { text } from "node:stream/consumers";
import { readFile } from "node:fs/promises";
import Ajv from "ajv/dist/2020.js";
import { createClient, forwarded } from "@endatix/api-client";
import { applyPatch, lint, read } from "@endatix/form-tools";

const api = new URL(process.argv[2]);
assert.ok(["localhost", "127.0.0.1", "[::1]"].includes(api.hostname), "Expected a disposable local API");
const token = (await text(process.stdin)).trim();
assert.ok(token.length > 0, "Expected a disposable bearer on stdin");
const client = createClient(api.origin, forwarded(token));
const tools = JSON.parse(await readFile(new URL("../dist/mcp.json", import.meta.url), "utf8"));
const ajv = new Ajv();

async function check(name, input, call) {
  const tool = tools.find(tool => tool.name === name);
  assert.ok(ajv.validate(tool.inputSchema, input), `${name}: invalid input`);
  const result = await call(input);
  assert.ok(ajv.validate(tool.outputSchema, { result }), `${name}: invalid result`);
  console.log(`${name}: input and result match the emitted schemas`);
  return result;
}

const search = `Catalogue smoke ${randomUUID()}`;
const definition = { elements: [{ type: "text", name: "message", title: "Message" },
  { type: "expression", name: "", expression: "2+2", readOnly: true }] };
const response = await fetch(new URL("/api/forms", api), {
  method: "POST", redirect: "error", headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
  body: JSON.stringify({ name: search, isEnabled: true, formDefinitionSchema: definition }),
});
assert.ok(response.ok, `Synthetic fixture creation returned ${response.status}`);
const { id: formId } = await response.json();
const found = await check("search_forms", { search }, async input => {
  const page = await client.forms.list(input);
  return { ...page, items: page.items.map(({ id, name }) => ({ id, name })) };
});
assert.deepEqual(found.items, [{ id: formId, name: search }]);
const head = await client.drafts.get(formId);
const document = JSON.parse(head.definition);
const version = head.version;
const detail = await check("get_form", { formId, read: { kind: "detail", name: "message" } }, input => ({
  formId, version, projection: { kind: input.read.kind, value: read(document, input.read) },
}));
assert.equal(detail.projection.value.length, 1);
const report = await check("lint_form", { formId }, () => ({ formId, version, ...lint(document) }));
assert.ok(report.findings.some(f => f.ruleId === "expression/read-only" && f.elementName === ""));
const path = `${detail.projection.value[0].pointer}/title`;
await check("patch_form_draft", { formId, baseVersion: version, dry_run: true, idempotency_key: randomUUID(),
  operations: [{ op: "replace", path, value: "Updated message", note: "Reviewed title" }] }, input => {
  const { kind, changed, candidate, introduced, reviewWarnings, suggestedPatches } = applyPatch(document, input.operations, input);
  assert.equal(kind, "preview");
  assert.ok(changed);
  assert.equal(read(candidate, { kind: "detail", name: "message" })[0].title, "Updated message");
  return { kind, formId, baseVersion: version, changed, changedPaths: [path], introduced, reviewWarnings, suggestedPatches };
});
assert.deepEqual(await client.drafts.get(formId), head);
console.log("Preview changed the candidate; the API draft and Version stayed unchanged.");
