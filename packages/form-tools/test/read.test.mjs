import assert from "node:assert/strict";
import { test } from "node:test";
import { read } from "@endatix/form-tools";

const definition = { elements: [{ type: "paneldynamic", name: "crew", templateElements: [
  { type: "dropdown", name: "shift", title: { fr: "Horaire" }, choices: [{ value: "a", text: "Morning" }] },
] }] };

test("a localized title or choice leads to the exact nested element", () => {
  for (const text of ["MORNING", "horaire", "shift"]) {
    const hits = read(definition, { kind: "query", text });
    assert.deepEqual(hits.map(hit => hit.pointer), ["/elements/0/templateElements/0"]);
  }
  const [detail] = read(definition, { kind: "detail", name: "shift" });
  assert.deepEqual(detail.json, definition.elements[0].templateElements[0]);
  assert.notEqual(detail.json, definition.elements[0].templateElements[0]);
});

test("small outlines include every element; large outlines stay within the requested budget", () => {
  assert.match(read(definition, { kind: "outline" }), /crew[\s\S]*shift/);
  const large = { elements: Array.from({ length: 500 }, (_, i) => ({ name: `question_${i}`, type: "text" })) };
  for (const budget of [0, 12, 100, 12000]) {
    const result = read(large, { kind: "outline", budget });
    assert.ok(result.length <= budget);
    if (budget >= 100) assert.match(result, /query.*references/);
  }
});
