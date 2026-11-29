import assert from "node:assert/strict";
import { test } from "node:test";
import { generateSurfaces } from "@endatix/agent-tools";

test("the build toolset describes only form reads and draft edits", () => {
  const { mcp } = generateSurfaces();
  assert.deepEqual(mcp.map(tool => tool.name), ["get_form", "search_forms", "patch_form_draft", "lint_form",
    "preview_form_draft", "diff_form_draft", "submission_stats"]);
  assert.deepEqual(mcp.filter(tool => !tool.annotations.readOnlyHint).map(tool => tool.name), ["patch_form_draft"]);
});
