import assert from "node:assert/strict";
import { test } from "node:test";
import Ajv from "ajv/dist/2020.js";
import { generateSurfaces, recoverableError } from "@endatix/agent-tools";
import { applyPatch, lint, read } from "@endatix/form-tools";

const ajv = new Ajv();
const tools = Object.fromEntries(JSON.parse(JSON.stringify(generateSurfaces().mcp)).map(tool => [tool.name, {
  input: ajv.compile(tool.inputSchema), output: ajv.compile(tool.outputSchema),
}]));
const draft = { formId: "9007199254740993", version: "0" };
const patch = { formId: draft.formId, baseVersion: draft.version, idempotency_key: "edit-1", dry_run: true,
  operations: [{ op: "replace", path: "/elements/0/title", value: "Updated" }] };
const definition = { elements: [{ type: "text", name: "first", title: "Original" }] };

test("patches require an explicit mode, identity and complete RFC 6902 operations", () => {
  const { input } = tools.patch_form_draft;
  assert.ok(input(patch));
  for (const key of ["dry_run", "idempotency_key", "baseVersion"]) {
    const invalid = { ...patch };
    delete invalid[key];
    assert.equal(input(invalid), false);
  }
  for (const operations of [[{ op: "copy", path: "/x" }], [{ op: "replace", path: "/x" }],
    [{ op: "remove", path: "/bad~escape" }]]) assert.equal(input({ ...patch, operations }), false);
  assert.equal(input({ ...patch, formId: 42 }), false);
  assert.equal(input({ ...patch, response_format: "raw" }), false);
});

test("a preview cannot carry the candidate or acknowledge a saved Version", () => {
  const { kind, changed, introduced, reviewWarnings, suggestedPatches } = applyPatch(definition, patch.operations);
  const result = { kind, formId: draft.formId, baseVersion: draft.version, changed, changedPaths: ["/elements/0/title"],
    introduced, reviewWarnings, suggestedPatches };
  const { output } = tools.patch_form_draft;
  assert.ok(output({ result }));
  assert.ok(output({ result: { ...result, kind: "saved", version: "2" } }));
  for (const extra of [{ candidate: definition }, { version: "2" }, { kind: "saved" }]) {
    assert.equal(output({ result: { ...result, ...extra } }), false);
  }
});

test("all scoped projections and the lint report fit the emitted wire schemas", () => {
  for (const request of [{ kind: "outline" }, { kind: "detail", name: "first" },
    { kind: "query", text: "Original" }, { kind: "references", name: "first" }]) {
    assert.ok(tools.get_form.input({ formId: draft.formId, read: request }));
    assert.ok(tools.get_form.output({ result: { ...draft, projection: { kind: request.kind, value: read(definition, request) } } }));
  }
  assert.equal(tools.get_form.input({ formId: draft.formId, read: { kind: "references" } }), false);
  assert.equal(tools.get_form.input({ formId: draft.formId, read: { kind: "outline", name: "first" } }), false);
  const broken = { elements: [{ type: "expression", name: "sum", expression: "2+2", readOnly: true }] };
  const report = lint(broken);
  assert.ok(report.suggestedPatches.length);
  assert.ok(tools.lint_form.output({ result: { ...draft, ...report } }));
});

test("recovery requires an actionable message and the context for the failure", () => {
  const error = { kind: "error", message: "The draft changed.", recovery: "Read the winning draft before retrying." };
  const { output } = tools.patch_form_draft;
  assert.ok(output({ result: { ...error, code: "stale_base", winningVersion: "18" } }));
  assert.equal(output({ result: { ...error, code: "stale_base" } }), false);
  assert.equal(output({ result: { ...error, code: "invalid_operation" } }), false);
  assert.equal(output({ result: { ...error, code: "review_required" } }), false);
  assert.equal(output({ result: { ...error, code: "insufficient_scope", recovery: "" } }), false);
  assert.ok(ajv.compile(recoverableError)({ ...error, code: "add_on_required" }));
});
