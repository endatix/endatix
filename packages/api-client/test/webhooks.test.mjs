import assert from "node:assert/strict";
import { test } from "node:test";
import { createClient, forwarded } from "../dist/index.js";

test("schema and sample lookup follows catalogue pages by exact event name", async () => {
  const pages = [];
  const descriptions = [{ eventName: "form_updated", schema: {}, sample: {} },
    { eventName: "form_created", schema: { type: "object" }, sample: { id: "3" } }];
  const client = createClient("https://api.example/", forwarded("fixture"), url => {
    assert.equal(url.pathname, "/api/webhooks/events");
    const page = Number(url.searchParams.get("page"));
    pages.push(page);
    return Response.json({ page, pageSize: 1, totalPages: 2, totalRecords: 2, items: [descriptions[page - 1]] });
  });
  assert.deepEqual(await client.events.event("form_created"), descriptions[1]);
  assert.deepEqual(pages, [1, 2]);
  await assert.rejects(client.events.event("FormCreated"), { status: 404 });
});

test("testing a configured destination posts once with only its event and opaque selector", async () => {
  const calls = [];
  const client = createClient("https://api.example/", forwarded("fixture"), (url, options) => {
    calls.push([url.pathname, options.method, JSON.parse(options.body)]);
    return new Response(null, { status: 401 });
  });
  const key = "a".repeat(64);
  await assert.rejects(client.webhooks.test("42", "form_created", key), { status: 401 });
  assert.deepEqual(calls, [["/api/forms/42/webhooks/test", "POST", { eventName: "form_created", destinationKey: key }]]);
});
