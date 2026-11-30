// Invoked twice by the provider integration suite, across a same-content pointer change.
import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { createClient, forwarded } from "@endatix/api-client";

const [formId, operationKey, originalToken] = process.argv.slice(2);
const definition = '{"title":"Live","pages":[]}';
const api = createClient(process.env.ENDATIX_API_URL, forwarded(process.env.ENDATIX_TOKEN));
const operation = { operationKey, jsonData: definition };

if (!originalToken) {
  const cli = fileURLToPath(new URL("../../../tools/cli/dist/index.js", import.meta.url));
  const page = JSON.parse(execFileSync(process.execPath, [cli, "forms", "list", "--search", "draft-", "--json"], { encoding: "utf8" }));
  assert.ok(page.items.some(f => f.id === formId));
  const head = await api.drafts.get(formId);
  assert.equal(head.version, "0");
  const receipt = await api.drafts.replace(formId, head, operation);
  assert.equal(receipt.kind, "unchanged");
  assert.equal(receipt.head.baselineToken, head.baselineToken);
  console.log(head.baselineToken);
} else {
  const a = { version: "0", baselineToken: originalToken };
  const stale = await api.drafts.replace(formId, a, definition);
  assert.equal(stale.kind, "stale");
  const b = stale.winningHead;
  assert.equal(b.version, "0");
  assert.notEqual(b.baselineToken, originalToken);
  const replay = await api.drafts.replace(formId, a, operation);
  assert.equal(replay.kind, "unchanged");
  assert.equal(replay.head.baselineToken, originalToken);
  await assert.rejects(api.drafts.replace(formId, b, operation), { status: 409, code: "draft_operation_mismatch" });
  assert.deepEqual(await api.drafts.replace(formId, a, { ...operation, operationKey: randomUUID() }), stale);
  assert.deepEqual(await api.drafts.recover(formId, "0", operation), replay);
  assert.equal((await api.drafts.replace(formId, b, '{"title":"New"}')).kind, "saved");
}
