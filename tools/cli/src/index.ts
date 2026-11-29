#!/usr/bin/env node
import { createRequire } from "node:module";
import { ApiError } from "@endatix/api-client";
import { auth, usage } from "./auth.js";
import { CommandError } from "./command-error.js";

const args = process.argv.slice(2);
const help = `Usage: endatix [option]

  --help     Show this help
  --version  Print the installed version

  ${usage}`;

if (args.length === 1 && args[0] === "--version") {
  const manifest = createRequire(import.meta.url)("../package.json");
  process.stdout.write(`${manifest.version}\n`);
} else if (args.length === 0 || (args.length === 1 && args[0] === "--help")) {
  process.stdout.write(`${help}\n`);
} else if (args[0] === "auth") {
  try {
    process.stdout.write(`${await auth(args.slice(1), process.env)}\n`);
  } catch (error) {
    const message = error instanceof ApiError ? `Sign-in request failed (HTTP ${error.status}).`
      : error instanceof CommandError ? error.message : "Could not access the instance or stored profile.";
    process.stderr.write(`${message}\n`);
    process.exitCode = 1;
  }
} else {
  process.stderr.write(`${help}\n`);
  process.exitCode = 1;
}
