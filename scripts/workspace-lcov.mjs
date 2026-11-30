// Convert V8 ranges from the test runner and all its CLI subprocesses using the
// compiled ESM syntax tree and its tsc map (including unexecuted arrow bodies).
import { globSync, readFileSync } from "node:fs";
import { fileURLToPath, pathToFileURL } from "node:url";
import { mergeProcessCovs } from "@bcoe/v8-coverage";
import { parse } from "acorn";
import { convert } from "ast-v8-to-istanbul";
import istanbul from "istanbul-lib-coverage";
import report from "istanbul-lib-report";
import reports from "istanbul-reports";

const [rawDir, outputDir] = process.argv.slice(2);
const scripts = new Set(globSync(["packages/*/dist/**/*.js", "tools/*/dist/**/*.js"])
  .map(file => pathToFileURL(file).href));
const assets = "plugins/endatix/skills/integrate/assets";
const receiver = pathToFileURL(`${assets}/receiver.mjs`).href;
const generator = pathToFileURL(`${assets}/create-key.mjs`).href;
const copiedReceiver = readFileSync(`${rawDir}/receiver-url`, "utf8");
scripts.add(receiver);
scripts.add(generator);
const processes = globSync("coverage-*.json", { cwd: rawDir }).map(file => {
  const { result } = JSON.parse(readFileSync(`${rawDir}/${file}`, "utf8"));
  // The clean app ran the byte-identical copy named by the harness, outside the checkout.
  const mapped = result.map(entry => entry.url === copiedReceiver ? { ...entry, url: receiver } : entry);
  return { result: mapped.filter(entry => scripts.has(entry.url)) };
});
const merged = mergeProcessCovs(processes);
if (!merged.result.length) throw new Error("No workspace scripts were measured.");
const executed = new Map(merged.result.map(entry => [entry.url, entry]));
const coverageMap = istanbul.createCoverageMap({});
for (const url of scripts) {
  const file = fileURLToPath(url);
  const code = readFileSync(file, "utf8");
  const sourceMap = file.endsWith(".mjs") ? undefined : JSON.parse(readFileSync(`${file}.map`, "utf8"));
  coverageMap.merge(await convert({
    code, sourceMap, ast: parse(code, { ecmaVersion: "latest", sourceType: "module", locations: true }),
    coverage: executed.get(url) ?? { url, functions: [] },
  }));
}
reports.create("lcovonly").execute(report.createContext({ dir: outputDir, coverageMap }));
