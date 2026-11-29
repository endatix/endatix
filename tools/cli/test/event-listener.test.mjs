import assert from "node:assert/strict";
import { execFile, spawn } from "node:child_process";
import { createHmac, randomBytes } from "node:crypto";
import { once } from "node:events";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";

const bin = fileURLToPath(new URL("../dist/index.js", import.meta.url));
const command = [bin, "events", "listen", "--forward-to"];

test("Cloud reports the public destination requirement before opening a listener or looking up credentials", async () => {
  await assert.rejects(promisify(execFile)(process.execPath, [...command, "http://127.0.0.1:1234"], {
    env: { ENDATIX_API_URL: "https://api.endatix.com" },
  }), error => error.code === 1 && /publicly reachable webhook URL or a tunnel/.test(error.stderr));
});

test("loopback receiver verifies the original signed bytes and sees no upstream credentials", { timeout: 20000 }, async t => {
  const directory = await mkdtemp(join(tmpdir(), "endatix-test-listen-"));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const key = randomBytes(32);
  const file = join(directory, "key");
  await writeFile(file, key.toString("base64"), { mode: 0o600 });
  const verified = [];
  const receiver = createServer(async (req, res) => {
    const chunks = [];
    for await (const chunk of req) chunks.push(chunk);
    const bytes = Buffer.concat(chunks);
    const digest = createHmac("sha256", key).update(req.headers["x-endatix-timestamp"] + ".").update(bytes).digest("hex");
    assert.equal(req.headers["x-endatix-signature"], "v1=" + digest);
    assert.equal(req.headers.authorization, undefined);
    assert.deepEqual(Object.keys(req.headers).filter(name => name.startsWith("x-endatix-")).sort(),
      ["x-endatix-signature", "x-endatix-timestamp"]);
    verified.push({ bytes, id: JSON.parse(bytes).id });
    res.writeHead(202).end();
  });
  receiver.listen(0, "127.0.0.1");
  await once(receiver, "listening");
  t.after(() => receiver.close());
  const child = spawn(process.execPath, [...command, `http://127.0.0.1:${receiver.address().port}/receiver`,
    "--listen-on", "http://127.0.0.1:0/input", "--signing-key-file", file],
  { env: { ENDATIX_API_URL: "http://127.0.0.1:5000" }, stdio: ["ignore", "pipe", "pipe"] });
  t.after(() => child.kill());
  const ready = await Promise.race([once(child.stdout, "data"), once(child, "exit").then(() => { throw Error("Listener exited."); })]);
  const { listening } = JSON.parse(ready[0]);
  const stamp = String(Math.floor(Date.now() / 1000));
  for (const id of ["9007199254740993", "9007199254740994"]) {
    const body = Buffer.from(`{ "id":"${id}", "title":"café" }\r\n`);
    const signature = createHmac("sha256", key).update(stamp + ".").update(body).digest("hex");
    const headers = { "X-Endatix-Timestamp": stamp, "X-Endatix-Signature": `unverified-fixture, v1=${signature}`,
      "X-Endatix-Event": "fixture-event", "X-Endatix-Hook-Id": "fixture-id", Authorization: "fixture" };
    assert.equal((await fetch(listening, { method: "POST", headers, body: Buffer.concat([body, Buffer.from(" ")]) })).status, 401);
    assert.equal((await fetch(listening, { method: "POST", headers, body })).status, 204);
    assert.deepEqual(verified.at(-1), { bytes: body, id });
  }
  assert.equal(verified.length, 2);
});
