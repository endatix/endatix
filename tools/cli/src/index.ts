#!/usr/bin/env node
import { createRequire } from "node:module";
import { ApiError } from "@endatix/api-client";
import { auth, usage } from "./auth.js";
import { CommandError } from "./command-error.js";
import { reviewFailure } from "./review-output.js";

const args = process.argv.slice(2);

async function runCommand() {
  if (args[0] === "mcp") {
    if (args.length !== 1) throw new CommandError("Usage: endatix mcp");
    return (await import("./mcp.js")).serve(process.env);
  }
  if (args[0] === "auth") return auth(args.slice(1), process.env);
  const { resourceCommand } = await import("./resource-commands.js");
  return resourceCommand(args, process.env);
}

async function help() {
  const { resourceUsage } = await import("./resource-commands.js");
  return `Usage: endatix [option]

  --help     Show this help
  --version  Print the installed version

  ${usage}
  ${resourceUsage}
  endatix mcp  Serve local owner tools over stdio`;
}

if (args.length === 1 && args[0] === "--version") {
  const manifest = createRequire(import.meta.url)("../package.json");
  process.stdout.write(`${manifest.version}\n`);
} else if (args.length === 0 || (args.length === 1 && args[0] === "--help")) {
  process.stdout.write(`${await help()}\n`);
} else if (["auth", "forms", "submissions", "mcp", "events", "webhooks"].includes(args[0])) {
  try {
    const output = await runCommand();
    if (output !== undefined) process.stdout.write(`${output}\n`);
  } catch (error) {
    const label = args[0] === "auth" ? "Sign-in request" : "API request";
    const message = error instanceof ApiError && error.code === "invalid-response" && error.status < 400 ? "The API returned an invalid response."
      : error instanceof ApiError ? `${label} failed (HTTP ${error.status}).`
      : error instanceof CommandError ? error.message : "Could not access the instance or stored profile.";
    const review = args[0] === "forms" && ["patch", "review-status", "review-resume"].includes(args[1]);
    process.stderr.write(`${review ? reviewFailure(error, args.includes("--json")) : message}\n`);
    process.exitCode = 1;
  }
} else {
  process.stderr.write(`${await help()}\n`);
  process.exitCode = 1;
}
