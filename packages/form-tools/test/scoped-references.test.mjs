import assert from "node:assert/strict";
import { test } from "node:test";
import { Model } from "survey-core";
import { applyPatch, lint, read } from "@endatix/form-tools";

const text = name => ({ type: "text", name });
const references = (definition, name) => read(definition, { kind: "references", name });

test("carry-forward selectors read fields from the selected container even when its data key differs", () => {
  const rows = { type: "paneldynamic", name: "rows", valueName: "rowsData", templateElements: [text("code"), text("label")] };
  const definition = { elements: [rows, { type: "dropdown", name: "pick", choicesFromQuestion: "rows",
    choiceValuesFromQuestion: "code", choiceTextsFromQuestion: "label" }, text("code")] };
  const survey = new Model(definition);
  survey.setValue("rowsData", [{ code: "qq", label: "Choose me" }]);
  assert.deepEqual(survey.getQuestionByName("pick").visibleChoices.map(c => [c.value, c.text]), [["qq", "Choose me"]]);
  survey.dispose();
  for (const [index, name, key] of [[0, "code", "choiceValuesFromQuestion"], [1, "label", "choiceTextsFromQuestion"]]) {
    const pointer = `/elements/1/${key}`;
    const target = `/elements/0/templateElements/${index}`;
    assert.deepEqual(references(definition, name).edges, [{ pointer, target, raw: name, role: "read" }]);
    const changed = applyPatch(definition, [{ op: "replace", path: `${target}/name`, value: "replacement" }]);
    assert.ok(changed.introduced.some(f => f.ruleId === "choices/dead-source" && f.pointer === pointer));
  }
});

test("completion URL templates report data reads for the default and conditional URLs", () => {
  const definition = { elements: [text("seed"), text("route")], navigateToUrl: "/done/{seed}",
    navigateToUrlOnCondition: [{ expression: "{route} = 'short'", url: "/short/{seed}" }] };
  const survey = new Model(definition);
  survey.setValue("seed", "blue");
  assert.equal(survey.getNavigateToUrl(), "/done/blue");
  survey.setValue("route", "short");
  assert.equal(survey.getNavigateToUrl(), "/short/blue");
  survey.dispose();
  assert.deepEqual(references(definition, "seed").edges.map(e => [e.pointer, e.role]),
    [["/navigateToUrl", "read"], ["/navigateToUrlOnCondition/0/url", "read"]]);
});

test("a dynamic panel's questions alias keeps local scope and authored pointers", () => {
  const definition = { elements: [{ type: "paneldynamic", name: "group", questions: [
    text("child"), { ...text("sibling"), visibleIf: "{panel.child} notempty" }] },
  { ...text("outside"), visibleIf: "{child} notempty" }] };
  const survey = new Model(definition);
  assert.deepEqual(survey.getQuestionByName("group").templateElements.map(q => q.name), ["child", "sibling"]);
  survey.dispose();
  const { edges, issues } = references(definition, "child");
  assert.deepEqual(edges.map(e => [e.pointer, e.target]), [["/elements/0/questions/1/visibleIf", "/elements/0/questions/0"]]);
  assert.ok(issues.some(i => i.reason === "unresolved" && i.pointer === "/elements/1/visibleIf"));
  assert.ok(lint(definition).findings.some(f => f.ruleId === "reference/unknown" && f.pointer === "/elements/1/visibleIf"));
});

test("a trigger can write a variable without writing the same-named answer", () => {
  for (const isVariable of [true, false]) {
    const definition = { elements: [text("go"), text("seed")], triggers: [{ type: "setvalue",
      expression: "{go} notempty", setToName: "seed", isVariable, setValue: "changed" }] };
    const survey = new Model(definition);
    survey.setValue("go", "yes");
    assert.equal(survey.getValue("seed"), isVariable ? undefined : "changed");
    if (isVariable) assert.equal(survey.getVariable("seed"), "changed");
    survey.dispose();
    assert.deepEqual(references(definition, "seed").edges.map(e => e.role), isVariable ? [] : ["write"]);
  }
});
