#!/usr/bin/env node
// Checks the Experimental IDs (AGENTS.md, C# conventions) in this checkout: the AGENTS.md table,
// EndatixExperimentalIds in Directory.Build.props and the [Experimental] attributes in src/ agree, and with
// --main-agents <file> (main's AGENTS.md) every ID in the table is on main under the same feature name.
//
// Usage: node scripts/check-experimental-ids.mjs [--main-agents <file>]
//        CI passes main's AGENTS.md on a pull request into any branch but main. Locally, on a feature branch:
//        git fetch origin main && git show origin/main:AGENTS.md > /tmp/main-agents.md &&
//        node scripts/check-experimental-ids.mjs --main-agents /tmp/main-agents.md
// Exit:  0 the IDs agree, 1 a problem (each one printed), 2 bad usage or an unreadable file.
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { checkIds, parseNextFree, parseProps, parseTable, parseUsed } from './lib/experimental-ids.mjs';

const args = process.argv.slice(2);
const mainFile = args[0] === '--main-agents' ? args[1] : null;
if (args.length !== (mainFile ? 2 : 0)) {
  console.error('Usage: node scripts/check-experimental-ids.mjs [--main-agents <file>]');
  process.exit(2);
}

const read = (file) => {
  try {
    return readFileSync(file, 'utf8');
  } catch {
    console.error(`Cannot read ${file}.`);
    process.exit(2);
  }
};

const csharp = readdirSync('src', { recursive: true })
  .filter((file) => file.endsWith('.cs'))
  .map((file) => readFileSync(join('src', file), 'utf8'))
  .join('\n');

const agentsMd = read('AGENTS.md');
const errors = checkIds({
  table: parseTable(agentsMd),
  nextFree: parseNextFree(agentsMd),
  props: parseProps(read('Directory.Build.props')),
  used: parseUsed(csharp),
  mainTable: mainFile ? parseTable(read(mainFile)) : null,
});
for (const error of errors) console.error(`::error file=AGENTS.md::${error}`);
if (errors.length) process.exit(1);
console.log(mainFile ? 'Experimental IDs agree and are reserved on main.' : 'Experimental IDs agree.');
