import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import manifest from "../package.json" with { type: "json" };

const bin = fileURLToPath(new URL(`../${manifest.bin.endatix}`, import.meta.url));

function run(option) {
  return execFileSync(process.execPath, [bin, option], { encoding: "utf8", env: {} });
}

test("--version prints the package version", () => {
  assert.equal(run("--version").trim(), manifest.version);
});

test("--help lists the available options", () => {
  const help = run("--help");
  assert.match(help, /Usage: endatix/);
  assert.match(help, /--help/);
  assert.match(help, /--version/);
});
