import assert from "node:assert/strict";
import { test } from "node:test";
import { Model } from "survey-core";
import { lint, applyPatch } from "@endatix/form-tools";

test("a suggested repair restores the serialized expression's calculation", () => {
  const base = { elements: [{ type: "text", name: "count" },
    { type: "expression", name: "total", expression: "{count} * 2", title: "Result" }] };
  const broken = structuredClone(base);
  Object.assign(broken.elements[1], { readOnly: true, runIfReadOnly: true });
  const report = lint(broken, base);
  assert.ok(report.findings.some(f => f.ruleId === "property/unknown"));
  const diagnostic = report.introduced.find(f => f.ruleId === "expression/read-only");
  const fixed = applyPatch(broken, diagnostic.suggestedPatch);
  assert.deepEqual(fixed.candidate, base);
  assert.deepEqual(fixed.findings, []);
  for (const [json, expected] of [[broken, undefined], [fixed.candidate, 8]]) {
    const model = new Model(json);
    model.setValue("count", 4);
    assert.equal(model.getQuestionByName("total").value, expected);
    model.dispose();
  }
});

test("moving a defect preserves its identity while a repeated defect increases its count", () => {
  const broken = { type: "text", name: "entry", visibleIf: "{missing} = 1" };
  const base = { elements: [broken, { type: "text", name: "clean" }] };
  const moved = { elements: base.elements.toReversed() };
  assert.deepEqual(lint(moved, base).introduced, []);
  const duplicate = { elements: [...moved.elements, { ...broken }] };
  const unknown = lint(duplicate, moved).introduced.filter(f => f.ruleId === "reference/unknown");
  assert.equal(unknown.length, 1);
  assert.equal(unknown[0].pointer, "/elements/2/visibleIf");
});

test("empty pages and never-visible elements surface for review", () => {
  const base = { pages: [{ name: "start", elements: [{ type: "text", name: "a" }] }] };
  const candidate = structuredClone(base);
  candidate.pages.push({ name: "extra", elements: [] });
  candidate.pages[0].elements[0].visibleIf = "1 = 2";
  candidate.pages[0].elements.push({ type: "text", name: "dependent", visibleIf: "{a} notempty" },
    { type: "text", name: "always" });
  const rules = lint(candidate, base).reviewWarnings.map(f => f.ruleId);
  assert.deepEqual(rules.sort(), ["element/never-visible", "page/empty"]);
});

test("standard fixes are suggestions and repair only the affected property", () => {
  const json = { elements: [{ type: "text", name: "a", titlee: "Label", description: "Keep" }] };
  const { suggestedPatches } = lint(json);
  const fix = suggestedPatches.find(f => f.ruleId === "property/unknown");
  assert.deepEqual(fix.operations, [{ op: "move", from: "/elements/0/titlee", path: "/elements/0/title" }]);
  const { candidate, findings } = applyPatch(json, fix.operations);
  assert.deepEqual(candidate.elements[0], { type: "text", name: "a", title: "Label", description: "Keep" });
  assert.deepEqual(findings, []);
  assert.equal(json.elements[0].titlee, "Label");
});

test("reordering choices preserves findings by value, including their multiplicity", () => {
  const defect = { value: "a", visibleIf: "{gone} notempty" };
  const form = choices => ({ elements: [{ type: "dropdown", name: "pick", choices }] });
  const baseline = form([defect, { value: "b" }]);
  const changed = choices => lint(form(choices), baseline).introduced.filter(f => f.ruleId === "reference/unknown");
  assert.deepEqual(changed([{ value: "b" }, defect]), []);
  assert.deepEqual(changed([{ value: "b" }, defect, { ...defect }]).map(f => f.pointer), ["/elements/0/choices/2/visibleIf"]);
  assert.deepEqual(changed([{ ...defect, value: "b" }, { value: "a" }]).map(f => f.pointer), ["/elements/0/choices/0/visibleIf"]);
});

for (const [first, second] of [["a", "a"], ["A", { value: "a" }], [7, { value: "7" }],
  [{ value: { x: 1, y: 2 } }, { value: { y: 2, x: 1 } }]]) {
  test(`duplicate choice ${JSON.stringify(first)} survives reorder but an extra occurrence is new`, () => {
    const form = choices => ({ elements: [{ type: "dropdown", name: "pick", choices }] });
    const base = form([first, second, "unrelated"]);
    const moved = ["unrelated", second, first];
    const model = new Model(base);
    assert.equal(model.getQuestionByName("pick").visibleChoices.length, 3);
    model.dispose();
    const changes = choices => lint(form(choices), base).introduced.filter(f => f.ruleId === "choices/duplicate");
    assert.deepEqual(changes(moved), []);
    assert.deepEqual(changes([...moved, first]).map(f => f.pointer), ["/elements/0/choices/3"]);
    assert.equal(changes(["unrelated", "other", "other"]).length, 1);
  });
}
