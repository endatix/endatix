import assert from "node:assert/strict";
import { execFile } from "node:child_process";

// Keep output available to assertions without printing arguments, URLs or
// credential-bearing stderr in TAP when a child exits unexpectedly.
export function cliProcess(t, args, { executable, prefix, env, input, timeout, requestCount, phase = args.slice(0, 2).join(" ") }) {
  const start = performance.now();
  const before = requestCount?.();
  let child;
  const result = new Promise((resolve, reject) => {
    child = execFile(executable, [...prefix, ...args], { env, timeout, signal: t.signal }, (error, stdout, stderr) => {
      if (!error) return resolve({ stdout, stderr });
      const summary = JSON.stringify({ phase, ms: Math.round(performance.now() - start), code: error.code ?? null,
        signal: error.signal ?? null, killed: !!child.killed, expired: /This session has expired/.test(stderr),
        fixtureRequests: requestCount ? requestCount() - before : undefined });
      t.diagnostic(summary);
      const failure = new Error(summary);
      Object.defineProperties(failure, { code: { value: error.code }, stdout: { value: stdout }, stderr: { value: stderr } });
      reject(failure);
    });
    child.stdin.on("error", () => {});
    child.stdin.end(input);
  });
  return Object.assign(result, { child });
}

export function rejectsCli(result, pattern) {
  return assert.rejects(result, error => pattern.test(error.stderr));
}
