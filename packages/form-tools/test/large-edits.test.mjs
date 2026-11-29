import assert from "node:assert/strict";
import { test } from "node:test";
import { applyPatch, read } from "@endatix/form-tools";

function questionnaire() {
  return { pages: Array.from({ length: 10 }, (_, page) => ({
    name: `section_${page}`,
    elements: Array.from({ length: 20 }, (_, item) => ({
      name: `item_${page}_${item}`, type: "dropdown", title: `Review checkpoint ${page}.${item}`,
      choices: ["Accepted", "Deferred"], description: "Record the inspection outcome.",
    })),
  })) };
}
const cases = [
  ["rename the last title", { op: "replace", path: "/pages/9/elements/19/title", value: "Decision" },
    form => form.pages[9].elements[19].title === "Decision"],
  ["extend the first choice list", { op: "add", path: "/pages/0/elements/0/choices/-", value: "Other" },
    form => form.pages[0].elements[0].choices.join() === "Accepted,Deferred,Other"],
  ["move a question across pages", { op: "move", from: "/pages/4/elements/19", path: "/pages/5/elements/0" },
    form => form.pages[5].elements[0].name === "item_4_19" && form.pages[4].elements.length === 19],
  ["localize one title", { op: "replace", path: "/pages/8/elements/0/title", value: { default: "Check", fr: "Vérifier" } },
    form => form.pages[8].elements[0].title.fr === "Vérifier"],
  ["require one answer", { op: "add", path: "/pages/6/elements/7/isRequired", value: true },
    form => form.pages[6].elements[7].isRequired === true],
  ["reference another page", { op: "add", path: "/pages/9/visibleIf", value: "{item_1_2} = 'Accepted'" },
    form => read(form, { kind: "references", name: "item_1_2" }).edges[0]?.pointer === "/pages/9/visibleIf"],
  ["remove a description", { op: "remove", path: "/pages/3/elements/1/description" },
    form => !Object.hasOwn(form.pages[3].elements[1], "description")],
];
for (const [title, operation, accepts] of cases) {
  test(`a scoped edit can ${title}`, () => {
    const input = questionnaire();
    const backstop = structuredClone(input);
    assert.equal(accepts(input), false);
    const result = applyPatch(input, [operation]);
    assert.equal(result.kind, "preview");
    assert.equal(accepts(result.candidate), true);
    assert.deepEqual(result.introduced, []);
    assert.deepEqual(input, backstop);
  });
}
