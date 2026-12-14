#!/usr/bin/env node
// Checks the Experimental IDs (AGENTS.md, C# conventions) in this checkout: the AGENTS.md table,
// EndatixExperimentalIds in Directory.Build.props and the [Experimental] attributes agree, and with
// --main <ref> every ID in the table is reserved on that ref under the same feature name.
//
// Usage: node scripts/check-experimental-ids.mjs [--main <ref>]
//        CI passes --main origin/main on a pull request into any branch but main.
//        Locally, on a feature branch: git fetch origin main && node scripts/check-experimental-ids.mjs --main origin/main
// Exit:  0 the IDs agree, 1 a problem (each one printed), 2 bad usage or an unreadable ref.
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { checkIds, parseNextFree, parseProps, parseTable, parseUsed } from './lib/experimental-ids.mjs';

const args = process.argv.slice(2);
const mainIndex = args.indexOf('--main');
const mainRef = mainIndex >= 0 ? args[mainIndex + 1] : null;
if ((mainIndex >= 0 && !mainRef) || args.length !== (mainIndex >= 0 ? 2 : 0)) {
  console.error('Usage: node scripts/check-experimental-ids.mjs [--main <ref>]');
  process.exit(2);
}

const git = (...gitArgs) => execFileSync('git', gitArgs, { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
const agentsMd = readFileSync('AGENTS.md', 'utf8');
let used = '';
try {
  used = git('grep', '-ho', 'Experimental("ENDATIX[0-9]*"', '--', '*.cs');
} catch (error) {
  if (error.status !== 1) throw error; // 1: no match
}
let mainTable = null;
if (mainRef) {
  try {
    mainTable = parseTable(git('show', `${mainRef}:AGENTS.md`));
  } catch {
    console.error(`Cannot read AGENTS.md at ${mainRef}: fetch it first (git fetch origin main).`);
    process.exit(2);
  }
}

const errors = checkIds({
  table: parseTable(agentsMd),
  nextFree: parseNextFree(agentsMd),
  props: parseProps(readFileSync('Directory.Build.props', 'utf8')),
  used: parseUsed(used),
  mainTable,
});
for (const error of errors) console.error(`::error file=AGENTS.md::${error}`);
if (errors.length) process.exit(1);
console.log(`Experimental IDs agree${mainRef ? ` and are reserved on ${mainRef}` : ''}.`);
