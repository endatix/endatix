import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { Model } from "survey-core";
import { applyPatch } from "@endatix/form-tools";

const load = name => JSON.parse(readFileSync(new URL(`./fixtures/${name}.json`, import.meta.url)));
const digest = form => createHash("sha256").update(JSON.stringify(form)).digest("hex");

for (const { name, fixture, operations, expectedHash } of load("edits")) {
  test(`preview preserves the exact expected document for ${name}`, () => {
    const definition = load(fixture);
    const before = digest(definition);
    const result = applyPatch(definition, operations, { dry_run: true });
    assert.equal(result.kind, "preview");
    assert.equal(digest(result.candidate), expectedHash);
    assert.equal(digest(definition), before);
    assert.notEqual(before, expectedHash);
    assert.deepEqual(result.introduced.filter(f => f.severity === "error"), []);
    result.candidate.title = "Unrelated title change";
    assert.notEqual(digest(result.candidate), expectedHash);
  });
}

test("the computed value depends on both answers and a read-only mutation stops the calculation", () => {
  const { operations } = load("edits").find(e => e.name === "calculated-bmi");
  const { candidate } = applyPatch(load("intake"), operations);
  for (const [readOnly, expected] of [[false, 25], [true, undefined]]) {
    candidate.pages[0].elements.find(q => q.name === "bmi").readOnly = readOnly;
    const survey = new Model(candidate);
    survey.data = { height_cm: 180, weight_kg: 81 };
    assert.equal(survey.getValue("bmi"), expected);
    survey.dispose();
  }
});
