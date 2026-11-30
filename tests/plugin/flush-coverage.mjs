import { takeCoverage } from "node:v8";

// The harness stops the listening process with SIGTERM. Flush the real request
// counters before restoring that signal's normal termination behavior.
process.once("SIGTERM", () => {
  takeCoverage();
  process.kill(process.pid, "SIGTERM");
});
