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
  assert.deepEqual(mcp.map(tool => tool.name).sort(), names, "MCP coverage");
  assert.deepEqual(cli.map(command => command.tool).sort(), names, "CLI coverage");
  assert.deepEqual(docs.map(page => page.slug).sort(), names, "documentation coverage");
  for (const entry of buildTools) {
    const command = cli.find(item => item.tool === entry.name);
    assert.deepEqual(command.flags.map(flag => flag.property).sort(), Object.keys(entry.inputSchema.properties).sort());
    const page = docs.find(page => page.slug === entry.name);
    assert.ok(page.markdown.includes(`endatix ${command.command.join(" ")}`));
    for (const { flag } of command.flags) assert.ok(page.markdown.includes(`\`${flag}\``));
  }
}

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
