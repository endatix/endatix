import assert from "node:assert/strict";
import { test } from "node:test";
import { Model } from "survey-core";
import { read } from "@endatix/form-tools";

const refs = (json, name) => read(json, { kind: "references", name });
const values = question => question.visibleChoices.map(c => c.value);
const rows = { type: "paneldynamic", name: "rows", valueName: "records", questions: [
  { type: "text", name: "code", valueName: "SKU" }, { type: "text", name: "label" },
] };
const picker = (owner, field) => ({ type: "dropdown", name: "pick", choicesFromQuestion: owner,
  ...(field === undefined ? {} : { choiceValuesFromQuestion: field }) });

for (const [owner, field, expectOwner, expectField] of [
  ["panel.rows", "SKU", true, true], ["panel.rows", "sku", true, false],
  ["panel.rows", "code", true, false], ["panel.Rows", "SKU", false, false],
  ["panel.records", "SKU", false, false], ["rows", "SKU", false, false],
]) {
  test(`a nested panel picker resolves owner ${owner} and field ${field}`, () => {
    const json = { elements: [{ type: "paneldynamic", name: "group", questions: [rows, picker(owner, field)] }] };
    const model = new Model(json);
    model.setValue("group", [{ records: [{ SKU: "local" }] }]);
    const choices = values(model.getQuestionByName("group").panels[0].getQuestionByName("pick"));
    assert.deepEqual(choices, expectField ? ["local"] : []);
    model.dispose();
    const path = "/elements/0/questions/1";
    const ownerRefs = refs(json, "rows");
    assert.deepEqual(ownerRefs.edges.map(e => e.pointer), expectOwner ? [`${path}/choicesFromQuestion`] : []);
    const fields = refs(json, "code");
    assert.deepEqual(fields.edges.map(e => [e.pointer, e.target]), expectField
      ? [[`${path}/choiceValuesFromQuestion`, "/elements/0/questions/0/questions/0"]] : []);
    if (!expectField) assert.ok(fields.issues.some(i => i.pointer === `${path}/choiceValuesFromQuestion`));
  });
}

for (const [owner, expected] of [["row.source", ["Red"]], ["source", ["Global"]], ["Row.source", []], ["row.Source", []]]) {
  test(`matrix carry-forward source ${owner} distinguishes row names from survey names`, () => {
    const json = { elements: [{ type: "dropdown", name: "source", choices: ["Global"] },
      { type: "matrixdynamic", name: "grid", rowCount: 1, columns: [
        { name: "source", cellType: "dropdown", choices: ["Red"] },
        { name: "pick", cellType: "dropdown", choicesFromQuestion: owner },
      ] }] };
    const model = new Model(json);
    assert.deepEqual(values(model.getQuestionByName("grid").visibleRows[0].cells[1].question), expected);
    model.dispose();
    const result = refs(json, "source");
    const target = expected[0] === "Red" ? "/elements/1/columns/0" : "/elements/0";
    assert.deepEqual(result.edges.map(e => e.target), expected.length ? [target] : []);
    if (expected.length) assert.deepEqual(result.issues, []);
  });
}

test("an implicit row field depends on key order; the owner is still a known read", () => {
  const json = { elements: [rows, picker("rows")] };
  const model = new Model(json);
  for (const [record, expected] of [[{ SKU: "A", label: "B" }, "A"], [{ label: "B", SKU: "A" }, "B"]]) {
    model.setValue("records", [record]);
    assert.deepEqual(values(model.getQuestionByName("pick")), [expected]);
    model.clear();
  }
  model.dispose();
  const pointer = "/elements/1/choicesFromQuestion";
  assert.deepEqual(refs(json, "rows").edges.map(e => e.pointer), [pointer]);
  const result = refs(json, "code");
  assert.deepEqual(result.edges, []);
  assert.ok(result.issues.some(i => i.pointer === pointer && i.reason === "dynamic"));
});

test("shared answer keys do not identify a single field declaration", () => {
  const json = { elements: [{ ...rows, questions: [...rows.questions, { type: "text", name: "alt", valueName: "SKU" }] },
    picker("rows", "SKU")] };
  const model = new Model(json);
  model.setValue("records", [{ SKU: "shared" }]);
  assert.deepEqual(values(model.getQuestionByName("pick")), ["shared"]);
  model.dispose();
  for (const name of ["code", "alt"]) {
    const result = refs(json, name);
    assert.deepEqual(result.edges, []);
    assert.ok(result.issues.some(i => i.pointer.endsWith("/choiceValuesFromQuestion") && i.reason === "ambiguous"));
  }
});

for (const [field, label, resolves] of [["caption", "Blue", true], ["Caption", "A", false]]) {
  test(`carry-forward label selector ${field} uses the stored answer key`, () => {
    const json = { elements: [{ type: "matrixdynamic", name: "colors", columns: [{ name: "key" }, { name: "caption" }] },
      { ...picker("colors", "key"), choiceTextsFromQuestion: field }] };
    const model = new Model(json);
    model.setValue("colors", [{ key: "A", caption: "Blue" }]);
    assert.deepEqual(model.getQuestionByName("pick").visibleChoices.map(c => [c.value, c.text]), [["A", label]]);
    model.dispose();
    const result = refs(json, "caption");
    assert.deepEqual(result.edges.map(e => e.pointer), resolves ? ["/elements/1/choiceTextsFromQuestion"] : []);
    if (!resolves) assert.ok(result.issues.some(i => i.pointer === "/elements/1/choiceTextsFromQuestion"));
  });
}
