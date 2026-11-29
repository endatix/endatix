import assert from "node:assert/strict";
import { test } from "node:test";
import { read, applyPatch } from "@endatix/form-tools";

const form = {
  pages: [{ name: "inputs", elements: [{ name: "seed", type: "text" }, { name: "out", type: "text" }] },
    { name: "review", visibleIf: "{seed} notempty", elements: [
      { name: "group", type: "panel", enableIf: "{seed} notempty", elements: [
        { type: "text", name: "answer", requiredIf: "{seed} notempty" },
        { type: "expression", name: "label", expression: "displayValue('seed')" }] }] }],
  calculatedValues: [{ name: "copied", expression: "{seed}" }],
  triggers: [{ type: "copyvalue", expression: "{seed} notempty", fromName: "seed", setToName: "out" },
    { type: "runexpression", expression: "{out} notempty", runExpression: "{seed}" }],
};
const paths = [
  "/pages/1/visibleIf", "/pages/1/elements/0/enableIf", "/pages/1/elements/0/elements/0/requiredIf",
  "/pages/1/elements/0/elements/1/expression", "/calculatedValues/0/expression",
  "/triggers/0/expression", "/triggers/0/fromName", "/triggers/1/runExpression",
];
test("inbound reads name every source; declaration-only edits introduce diagnostics and repair clears them", () => {
  const { edges, issues } = read(form, { kind: "references", name: "seed" });
  assert.deepEqual(issues, []);
  assert.deepEqual(edges.map(e => e.pointer).sort(), paths.toSorted());
  assert.ok(edges.every(e => e.target === "/pages/0/elements/0" && e.role === "read" && e.raw.includes("seed")));
  for (const operation of [{ op: "remove", path: "/pages/0/elements/0" },
    { op: "replace", path: "/pages/0/elements/0/name", value: "replacement" }]) {
    const partial = applyPatch(form, [operation]);
    assert.deepEqual([...new Set(partial.introduced.map(f => f.pointer))].sort(), paths.toSorted());
    assert.ok(partial.introduced.some(f => f.reason === "functionArgNotFound"));
    assert.ok(partial.introduced.some(f => f.ruleId === "trigger/unknown-target"));
    const undo = operation.op === "remove"
      ? { op: "add", path: operation.path, value: form.pages[0].elements[0] }
      : { ...operation, value: "seed" };
    assert.deepEqual(applyPatch(partial.candidate, [undo], { baseline: form }).introduced, []);
  }
});

test("renaming a declaration and repairing all eight source sites leaves the original intact", () => {
  const operations = paths.map(path => {
    const value = path.slice(1).split("/").reduce((o, k) => o[k], form);
    return { op: "replace", path, value: value.replace("seed", "grain") };
  });
  operations.push({ op: "replace", path: "/pages/0/elements/0/name", value: "grain" });
  const repaired = applyPatch(form, operations);
  assert.deepEqual(repaired.introduced, []);
  assert.deepEqual(read(repaired.candidate, { kind: "references", name: "grain" }).edges.map(e => e.pointer).sort(), paths.toSorted());
  assert.equal(form.pages[0].elements[0].name, "seed");
});

test("row and template fields resolve to their own declarations, including aggregate field arguments", () => {
  const input = { elements: [
    { type: "text", name: "hours" },
    { type: "matrixdynamic", name: "times", columns: [
      { name: "hours" }, { name: "paid", visibleIf: "{row.hours} > 0" }] },
    { type: "paneldynamic", name: "teams", templateElements: [
      { type: "text", name: "hours" }, { type: "text", name: "notes", title: "Hours: {panel.hours}" }] },
    { type: "expression", name: "total", expression: "sumInArray({times}, 'hours')" },
    { type: "text", name: "other", visibleIf: "{total} <> 'hours'" },
  ] };
  const result = read(input, { kind: "references", name: "hours" });
  assert.deepEqual(result.edges.map(e => [e.pointer, e.target]).sort(), [
    ["/elements/1/columns/1/visibleIf", "/elements/1/columns/0"],
    ["/elements/2/templateElements/1/title", "/elements/2/templateElements/0"],
    ["/elements/3/expression", "/elements/1/columns/0"],
  ]);
});

test("reports ambiguity, unknown extensions, malformed expressions and dynamic function targets", () => {
  const json = { elements: [
    { type: "text", name: "a" }, { type: "text", name: "a" },
    { type: "custom", name: "extra" }, { type: "text", name: "x", requiredIf: "???" },
    { type: "expression", name: "label", expression: "displayValue({a})" },
  ] };
  const result = read(json, { kind: "references", name: "a" });
  assert.deepEqual([...new Set(result.issues.map(x => x.reason))].sort(), ["ambiguous", "custom", "dynamic", "malformed"]);
});

test("a dotted data alias and its declaration name have different roles", () => {
  const json = { elements: [
    { type: "text", name: "primary", valueName: "shared.key" },
    { type: "expression", name: "amount", expression: "{shared.key} * 2" },
    { type: "expression", name: "label", expression: "displayValue('primary')" },
  ] };
  const { edges } = read(json, { kind: "references", name: "primary" });
  assert.deepEqual(edges.map(e => [e.pointer, e.raw]), [
    ["/elements/1/expression", "shared.key"], ["/elements/2/expression", "primary"],
  ]);
});

test("distinguishes assignment, visibility and navigation from reads, and ignores opaque JSON values", () => {
  const json = { elements: [{ type: "text", name: "a" }, { type: "dropdown", name: "b",
    choices: [{ value: "x", visibleIf: "{a} notempty" }], validators: [{ type: "expression", expression: "{a} notempty" }],
    defaultValue: { type: "text", name: "fake", visibleIf: "{a} notempty" } }], triggers: [
    { type: "setvalue", expression: "{b} notempty", setToName: "a", setValue: "x" },
    { type: "visible", name: "a", questions: ["a"] }, { type: "skip", gotoName: "a" },
  ] };
  const { edges } = read(json, { kind: "references", name: "a" });
  assert.deepEqual(edges.map(e => [e.pointer, e.role]).sort(), [
    ["/elements/1/choices/0/visibleIf", "read"], ["/elements/1/validators/0/expression", "read"],
    ["/triggers/0/setToName", "write"], ["/triggers/1/name", "read"],
    ["/triggers/1/questions/0", "visibility"], ["/triggers/2/gotoName", "navigation"],
  ]);
});
