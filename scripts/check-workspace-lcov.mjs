// Compare a known forms-list-only execution with the full suite. Validate the
// actual generated LCOV; never rewrite the report that the scan consumes.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

function source(records, path) {
  const record = records.find(text => text.split("\n").includes(`SF:${path}`));
  assert.ok(record, `No mapped coverage for ${path}`);
  const lines = readFileSync(path, "utf8").split("\n");
  function lineOf(fragment) {
    const indexes = lines.flatMap((text, index) => text.includes(fragment) ? [index + 1] : []);
    assert.equal(indexes.length, 1, `Expected one source anchor for ${fragment} in ${path}`);
    return indexes[0];
  }
  return {
    record, lineOf,
    checkLine(fragment, executed) {
      const line = lineOf(fragment);
      const hit = record.match(new RegExp(String.raw`^DA:${line},(\d+)`, "m"));
      assert.ok(hit, `Missing statement count for ${path}:${line}`);
      assert.equal(Number(hit[1]) > 0, executed, `Unexpected statement coverage for ${path}:${line}`);
    },
  };
}

function checkReport(text, suite) {
  const fullSuite = suite === "full";
  const records = text.split("end_of_record");
  const cli = source(records, "tools/cli/src/resource-commands.ts");
  cli.checkLine("await client.forms.list(", true);
  cli.checkLine("await client.forms.update(", fullSuite);
  for (const name of ["metadata", "listForms"]) {
    const declaration = cli.lineOf(`function ${name}(`);
    assert.ok(cli.record.includes(`\nFN:${declaration},${name}\n`), `Misplaced function ${name}`);
  }

  const api = source(records, "packages/api-client/src/resources.ts");
  api.checkLine("await request(path + query(options))", true);
  api.checkLine('jsonBody("PATCH", changes)', fullSuite);
  api.checkLine("readJson<Submission>(await request(", fullSuite);
  api.checkLine("attachment(await request(", fullSuite);
  const ternary = api.lineOf("return params.size ?");
  const arms = [...api.record.matchAll(new RegExp(String.raw`^BRDA:${ternary},\d+,\d+,(\d+|-)$`, "gm"))];
  assert.deepEqual(arms.map(match => Number(match[1]) > 0), [true, fullSuite], "Incorrect query branch coverage");
}

checkReport(readFileSync(".coverage/workspace-control/lcov.info", "utf8"), "forms list");
checkReport(readFileSync(".coverage/workspace/lcov.info", "utf8"), "full");
console.log("Verified list-only and full-suite request hits, function declarations and query branches.");
