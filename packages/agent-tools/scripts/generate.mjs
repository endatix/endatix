import { mkdir, readdir, unlink, writeFile } from "node:fs/promises";
import { generateSurfaces } from "@endatix/agent-tools";

const dist = new URL("../dist/", import.meta.url);
const directory = new URL("docs/", dist);
const { mcp, cli, docs } = generateSurfaces();
await mkdir(directory, { recursive: true });
await writeFile(new URL("mcp.json", dist), JSON.stringify(mcp, null, 2) + "\n");
await writeFile(new URL("cli.json", dist), JSON.stringify(cli, null, 2) + "\n");
const pages = new Map(docs.map(page => [`${page.slug}.md`, page.markdown]));
for (const file of await readdir(directory)) {
  if (file.endsWith(".md") && !pages.has(file)) await unlink(new URL(file, directory));
}
for (const [file, markdown] of pages) await writeFile(new URL(file, directory), markdown);
