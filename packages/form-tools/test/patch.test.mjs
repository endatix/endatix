import assert from "node:assert/strict";
import { test } from "node:test";
import { applyPatch } from "@endatix/form-tools";

test("all six operations compose sequentially on a detached candidate, also in dry run", () => {
  const form = { elements: [{ name: "a", type: "text" }], title: "Old" };
  const operations = [
    { op: "test", path: "/title", value: "Old" },
    { op: "copy", from: "/elements/0", path: "/elements/-" },
    { op: "replace", path: "/elements/1/name", value: "b" },
    { op: "move", from: "/elements/1", path: "/elements/0" },
    { op: "remove", path: "/title" }, { op: "add", path: "/title", value: "New" },
  ];
  const preview = applyPatch(form, operations, { dry_run: true });
  assert.deepEqual(preview, applyPatch(form, operations));
  assert.equal(preview.kind, "preview");
  assert.deepEqual(preview.candidate.elements.map(x => x.name), ["b", "a"]);
  assert.equal(preview.candidate.title, "New");
  assert.deepEqual(form, { elements: [{ name: "a", type: "text" }], title: "Old" });
});

test("a late invalid operation rejects the entire patch and reports its index", () => {
  const form = { elements: [] };
  for (const path of ["/absent", "/elements/00", "/elements/5", "/~2"]) {
    const result = applyPatch(form, [
      { op: "add", path: "/title", value: "Edited" }, { op: "replace", path, value: 3 },
    ]);
    assert.equal(result.kind, "invalid");
    assert.equal(result.operation, 1);
    assert.ok(result.reason);
    assert.deepEqual(form, { elements: [] });
  }
});

test("escaped pointers, object order and replacement of the document root follow JSON Patch semantics", () => {
  const result = applyPatch({ title: "Old" }, [
    { op: "replace", path: "", value: { elements: [], "a/b~c": { x: 1, y: 2 } } },
    { op: "test", path: "/a~1b~0c", value: { y: 2, x: 1 } },
    { op: "remove", path: "/a~1b~0c" },
  ]);
  assert.deepEqual(result.candidate, { elements: [] });
  const moved = applyPatch({ elements: [{}] }, [{ op: "move", from: "/elements", path: "/elements/0/items" }]);
  assert.equal(moved.kind, "invalid");
  assert.equal(moved.operation, 0);
});
