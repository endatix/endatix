#!/usr/bin/env node
import { createRequire } from "node:module";

const args = process.argv.slice(2);
const help = `Usage: endatix [option]

  --help     Show this help
  --version  Print the installed version`;

if (args.length === 1 && args[0] === "--version") {
  const manifest = createRequire(import.meta.url)("../package.json");
  process.stdout.write(`${manifest.version}\n`);
} else if (args.length === 0 || (args.length === 1 && args[0] === "--help")) {
  process.stdout.write(`${help}\n`);
} else {
  process.stderr.write(`${help}\n`);
  process.exitCode = 1;
}
