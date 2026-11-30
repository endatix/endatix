import assert from "node:assert/strict";
import { inspect } from "node:util";
import { readdirSync, readFileSync } from "node:fs";
import { snapshot, test } from "node:test";
import { buildTools } from "@endatix/agent-tools";

const names = buildTools.map(tool => tool.name).sort();
const dist = new URL("../dist/", import.meta.url);
function emitted() {
  const load = path => readFileSync(new URL(path, dist), "utf8");
  const docs = readdirSync(new URL("docs/", dist)).sort().map(file => ({
    slug: file.replace(/\.md$/, ""), markdown: load(`docs/${file}`),
  }));
  return { mcp: JSON.parse(load("mcp.json")), cli: JSON.parse(load("cli.json")), docs };
}

function checkParity({ mcp, cli, docs }) {
  const cliNames = [...names, "native_review_status", "native_review_resume"].sort();
  assert.deepEqual(mcp.map(tool => tool.name).sort(), names, "MCP coverage");
  assert.deepEqual(cli.map(command => command.tool).sort(), cliNames, "CLI coverage");
  assert.deepEqual(docs.map(page => page.slug).sort(), cliNames, "documentation coverage");
  for (const command of cli) {
    if (!command.nativeOnly) {
      const entry = buildTools.find(item => item.name === command.tool);
      assert.deepEqual(command.flags.map(flag => flag.property).sort(), Object.keys(entry.inputSchema.properties).sort());
    }
    const page = docs.find(page => page.slug === command.tool);
    assert.ok(page.markdown.includes(`endatix ${command.command.join(" ")}`));
    for (const { flag } of command.flags) assert.ok(page.markdown.includes(`\`${flag}\``));
  }
}

test("native patch describes proposal creation, not the unavailable stdio apply contract", () => {
  const { cli, docs } = emitted();
  const patch = cli.find(c => c.tool === "patch_form_draft");
  assert.deepEqual(patch.flags.map(f => f.flag), ["--form-id","--base-version","--operations","--idempotency-key","--dry-run","--json"]);
  assert.match(patch.description, /never saves/);
  assert.doesNotMatch(docs.find(d => d.slug === patch.tool).markdown, /--response-format|conditional save|on apply/);
});

snapshot.setDefaultSnapshotSerializers([value => inspect(JSON.parse(JSON.stringify(value)), {
  compact: 4, depth: null, maxArrayLength: null, maxStringLength: null, breakLength: 110,
})]);
test("every declared tool has a command, MCP definition and reference page", () => checkParity(emitted()));
for (const surface of ["mcp", "cli", "docs"]) {
  test(`removing one ${surface} entry breaks parity`, () => {
    const surfaces = emitted();
    surfaces[surface].splice(2, 1);
    assert.throws(() => checkParity(surfaces), /coverage/);
  });
  test(`${surface} output`, t => t.assert.snapshot(emitted()[surface]));
}
