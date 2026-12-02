import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { text } from "node:stream/consumers";
import { fileURLToPath } from "node:url";

const captured = JSON.parse(await text(process.stdin));
const directory = await mkdtemp(join(tmpdir(), "endatix-verifier-"));
const received = [];
const receiver = createServer(async (request, response) => {
  received.push(await text(request));
  response.writeHead(204).end();
});
receiver.listen(0, "127.0.0.1");
await once(receiver, "listening");
let cli;
try {
  const file = join(directory, "key");
  await writeFile(file, captured.key, { mode: 0o600 });
  const bin = fileURLToPath(new URL("../../../tools/cli/dist/index.js", import.meta.url));
  cli = spawn(process.execPath, [bin, "events", "listen", "--forward-to", `http://127.0.0.1:${receiver.address().port}`,
    "--listen-on", "http://127.0.0.1:0/input", "--signing-key-file", file],
    { env: { ENDATIX_API_URL: "http://127.0.0.1:5000" }, stdio: ["ignore", "pipe", "inherit"] });
  const ready = await Promise.race([
    once(cli.stdout, "data", { signal: AbortSignal.timeout(15000) }),
    once(cli, "exit").then(() => { throw Error("The verifier stopped before accepting the request."); })
  ]);
  const { listening } = JSON.parse(ready[0]);
  const response = await fetch(listening, { method: "POST", body: captured.body, signal: AbortSignal.timeout(15000),
    headers: { "X-Endatix-Timestamp": captured.timestamp, "X-Endatix-Signature": captured.signature } });
  assert.equal(response.status, 204);
  assert.deepEqual(received, [captured.body]);
} finally {
  cli?.kill();
  receiver.close();
  await rm(directory, { recursive: true, force: true });
}
