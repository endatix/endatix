import assert from "node:assert/strict";
import { test } from "node:test";
import { createClient, forwarded } from "../dist/index.js";

const id = "abcdf001-1234-4234-8234-123456789abc";
const key = "bcdef002-1234-4234-8234-123456789abc";
const base = "https://api.example/team/api/";
const path = `forms/42/draft/reviews/${id}`;
const pending = { reviewId: id, formId: "42", baseVersion: "0", status: "pending", expiresAt: "2030-01-01T00:00:00Z" };
const input = { operationKey: key, operationsJson: "[  ]", jsonData: "{}" };

function client(body, status, headers, check = () => {}) {
  return createClient(base, forwarded("fixture"), async (url, options) => {
    check(url, options);
    return Response.json(body, { status, headers });
  }).drafts.reviews;
}

test("prepare posts the exact envelope and pins the returned location to the configured API", async () => {
  const api = client(pending, 201, { location: "/team/api/" + path }, (url, options) => {
    assert.equal(url.href, base + "forms/42/draft/reviews");
    assert.equal(options.method, "POST");
    assert.equal(options.headers.get("if-match"), '"0"');
    assert.equal(options.headers.get("idempotency-key"), key);
    assert.deepEqual(JSON.parse(options.body), { operationsJson: "[  ]", jsonData: "{}" });
  });
  assert.deepEqual(await api.prepare("42", "0", input), { disposition: "created", review: pending });
  assert.deepEqual(await client(pending, 200, {}).prepare("42", "0", input), { disposition: "replayed", review: pending });
});

test("rejects mismatched or foreign preparation results", async () => {
  for (const [body, location] of [[pending, null], [pending, "https://other.example/" + path],
    [pending, "/api/" + path], [{ ...pending, baseVersion: "2" }, "/team/api/" + path],
    [{ ...pending, formId: "43" }, "/team/api/" + path]]) {
    await assert.rejects(client(body, 201, location ? { location } : {}).prepare("42", "0", input), { code: "invalid-response" });
  }
});

test("status checks the exact handle and accepted receipt, with no pending contents in the projection", async () => {
  const saved = { reviewId: id, formId: "42", baseVersion: "0", status: "saved", version: "2", contentHash: "a".repeat(64) };
  assert.deepEqual(await client(saved, 200, { etag: '"2"' }, (url, options) => {
    assert.equal(url.href, base + path);
    assert.equal(options.method ?? "GET", "GET");
  }).get("42", id), saved);
  for (const [body, tag] of [[saved, '"3"'], [{ ...saved, reviewId: key }, '"2"'], [{ ...saved, status: "unchanged" }, '"2"']]) {
    await assert.rejects(client(body, 200, { etag: tag }).get("42", id), { code: "invalid-response" });
  }
});
