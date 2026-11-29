import assert from "node:assert/strict";
import { test } from "node:test";
import Ajv from "ajv/dist/2020.js";
import { readFileSync } from "node:fs";
import { recoverableError } from "@endatix/agent-tools";
import { applyPatch, lint, read } from "@endatix/form-tools";

const ajv = new Ajv();
const emitted = JSON.parse(readFileSync(new URL("../dist/mcp.json", import.meta.url), "utf8"));
const tools = Object.fromEntries(emitted.map(tool => [tool.name, {
  input: ajv.compile(tool.inputSchema), output: ajv.compile(tool.outputSchema),
}]));
const draft = { formId: "9007199254740993", version: "0" };
const patch = { formId: draft.formId, baseVersion: draft.version, idempotency_key: "edit-1", dry_run: true,
  operations: [{ op: "replace", path: "/elements/0/title", value: "Updated" }] };
const definition = { elements: [{ type: "text", name: "first", title: "Original" }] };

test("an unnamed expression retains its diagnostics and repair in lint and preview responses", () => {
  const original = { elements: [{ type: "expression", name: "", expression: "2+2" }] };
  const path = "/elements/0/readOnly";
  const preview = applyPatch(original, [{ op: "add", path, value: true }]);
  assert.equal(preview.kind, "preview");
  const { kind, changed, introduced, reviewWarnings, suggestedPatches } = preview;
  const report = lint(preview.candidate);
  for (const list of [introduced, report.findings]) {
    const finding = list.find(finding => finding.ruleId === "expression/read-only");
    assert.equal(finding.elementName, "");
    assert.deepEqual(finding.suggestedPatch, [{ op: "remove", path }]);
  }
  const wire = value => JSON.parse(JSON.stringify({ result: value }));
  assert.ok(tools.lint_form.output(wire({ ...draft, ...report })));
  assert.ok(tools.patch_form_draft.output(wire({ kind, formId: draft.formId, baseVersion: draft.version,
    changedPaths: [path], changed, introduced, reviewWarnings, suggestedPatches })));
  for (const kind of ["detail", "references"]) {
    assert.equal(tools.get_form.input({ formId: draft.formId, read: { kind, name: "" } }), false);
  }
});

test("unrecognized operation members do not change evaluation or replace required operands", () => {
  const operations = [{ op: "remove", path: "/elements/0", comment: { reason: "reviewed" }, value: null }];
  const validate = operations => tools.patch_form_draft.input({ ...patch, operations });
  assert.ok(validate(operations));
  assert.deepEqual(applyPatch(definition, operations).candidate, { elements: [] });
  for (const op of ["copy", "move", "replace", "test", "add"]) {
    assert.equal(validate([{ op, path: "/elements/0", comment: "ignored" }]), false);
  }
  assert.equal(validate([{ ...operations[0], path: "not-a-pointer" }]), false);
});

test("decimal strings in requests, results and conflicts stay inside signed Int64", () => {
  const get = tools.get_form;
  const write = tools.patch_form_draft;
  const saved = { kind: "saved", formId: draft.formId, baseVersion: "0", version: "1", changed: true,
    changedPaths: [], introduced: [], reviewWarnings: [], suggestedPatches: [] };
  const stale = { kind: "error", code: "stale_base", message: "Changed", recovery: "Read the draft" };
  for (const [value, valid] of [["0", true], ["9007199254740993", true], ["9223372036854775807", true],
    ["9223372036854775808", false], ["9999999999999999999", false], ["01", false], ["-1", false], [42, false]]) {
    const validId = valid && value !== "0";
    assert.equal(get.input({ formId: value, read: { kind: "outline" } }), validId);
    assert.equal(write.output({ result: { ...saved, formId: value } }), validId);
    assert.equal(write.input({ ...patch, baseVersion: value }), valid);
    assert.equal(write.output({ result: { ...saved, version: value } }), valid);
    assert.equal(write.output({ result: { ...stale, winningVersion: value } }), valid);
  }
});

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
