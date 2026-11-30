import assert from "node:assert/strict";
import { createServer } from "node:http";
import { mkdtemp, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { buildTools } from "@endatix/agent-tools";
import { Value } from "@sinclair/typebox/value";
import { cliProcess } from "../test-support/cli-process.mjs";

const bin = fileURLToPath(new URL("../dist/index.js", import.meta.url));
const id = "9007199254740993";
const form = { id, name: "Example", isEnabled: true, isPublic: false };
const page = items => ({ items, page: 1, pageSize: 10, totalPages: 1, totalRecords: items.length });

async function fixture(t, handle, token = "synthetic") {
  const dir = await mkdtemp(join(tmpdir(), "endatix-commands-"));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const server = createServer(handle);
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  t.after(() => server.close());
  const env = { SystemRoot: process.env.SystemRoot, ENDATIX_CONFIG_DIR: dir, ENDATIX_TOKEN: token,
    ENDATIX_API_URL: `http://127.0.0.1:${server.address().port}/team/api/`, ENDATIX_HUB_URL: "https://hub.example.test/" };
  const run = (...args) => cliProcess(t, args, { executable: process.execPath, prefix: [bin], env, phase: "resource" });
  return { run, dir };
}

function draftFixture(t, handle) {
  const token = `e30.${Buffer.from('{"scope":"forms:read"}').toString("base64url")}.test`;
  return fixture(t, (req, res) => {
    if (req.url.endsWith("/auth/me")) return res.end(JSON.stringify({ userId: "9", tenantId: "1", permissions: ["forms.view"] }));
    return handle(req, res);
  }, token);
}

test("forms list preserves paging and decimal IDs in JSON and names forms in human output", async t => {
  const { run } = await fixture(t, (req, res) => {
    assert.equal(req.headers.authorization, "Bearer synthetic");
    assert.equal(req.url, "/team/api/forms?page=1&pageSize=10&search=Example");
    res.end(JSON.stringify(page([{ ...form, webHookSettingsJson: "private" }])));
  });
  const args = ["forms", "list", "--search", "Example", "--page", "1", "--page-size", "10"];
  assert.deepEqual(JSON.parse((await run(...args, "--json")).stdout), page([form]));
  assert.equal((await run(...args)).stdout, `Page 1 of 1 (1 records)\n${id}  "Example"  enabled\n`);
});

test("create sends a definition; rename sends only changed metadata", async t => {
  const { run, dir } = await fixture(t, async (req, res) => {
    const body = JSON.parse(Buffer.concat(await Array.fromAsync(req)));
    if (req.method === "POST") {
      assert.equal(req.url, "/team/api/forms");
      assert.deepEqual(body, { name: "Example", isEnabled: true, formDefinitionSchema: { elements: [] } });
    } else {
      assert.equal(req.method, "PATCH");
      assert.equal(req.url, `/team/api/forms/${id}`);
      assert.deepEqual(body, { name: "Renamed" });
    }
    res.end(JSON.stringify({ ...form, name: body.name, webHookSettings: "private" }));
  });
  const path = join(dir, "definition.json");
  await writeFile(path, '{"elements":[]}');
  for (const args of [["create", "--name", "Example", "--definition", path], ["update", "--form-id", id, "--name", "Renamed"]]) {
    const name = args[args.indexOf("--name") + 1];
    assert.deepEqual(JSON.parse((await run("forms", ...args, "--json")).stdout), { ...form, name });
    assert.match((await run("forms", ...args)).stdout, new RegExp(name));
  }
});

test("invalid options fail before accessing the API and leave stdout empty", async t => {
  let requests = 0;
  const { run } = await fixture(t, (_req, res) => {
    requests++;
    res.writeHead(500).end();
  });
  const cases = [
    [["forms", "list", "--page", "0"], /Invalid --page/],
    [["forms", "list", "--unknown"], /Invalid command options/],
    [["forms", "update", "--form-id", id], /Supply --name, --description or --enabled/],
    [["forms", "update", "--form-id", id, "--enabled", "yes"], /Use --enabled true or false/],
    [["submissions", "export", "--form-id", id], /Supply --output/],
  ];
  for (const [args, message] of cases) {
    await assert.rejects(run(...args, "--json"), error =>
      error.code === 1 && error.stdout === "" && message.test(error.stderr));
  }
  assert.equal(requests, 0);
});

test("get reads a versioned projection with the catalogue flags and rejects invalid read shapes", async t => {
  let reads = 0;
  const { run } = await draftFixture(t, (req, res) => {
    reads++;
    assert.equal(req.url, `/team/api/forms/${id}/draft`);
    res.setHeader("etag", '"7"');
    res.end(JSON.stringify({ version: "7", contentHash: "abc", jsonData: '{"elements":[{"type":"text","name":"message"}]}' }));
  });
  const args = ["forms", "get", "--form-id", id, "--read", '{"kind":"query","text":"message"}', "--response-format", "detailed"];
  const response = JSON.parse((await run(...args, "--json")).stdout);
  assert.ok(Value.Check(buildTools.find(tool => tool.name === "get_form").outputSchema, response));
  const { result } = response;
  assert.deepEqual([result.formId, result.version, result.projection.kind, result.projection.value[0].name], [id, "7", "query", "message"]);
  const detailed = (await run(...args)).stdout;
  const conciseArgs = [...args.slice(0, -1), "concise"];
  const concise = (await run(...conciseArgs)).stdout;
  assert.match(concise, /message/);
  assert.match(detailed, /message/);
  assert.notEqual(concise, detailed);
  assert.deepEqual(JSON.parse((await run(...conciseArgs, "--json")).stdout), response);
  await assert.rejects(run("forms", "get", "--form-id", id, "--read", '{"kind":"detail"}'));
  assert.equal(reads, 4);
});

test("submission commands project the selected form's records without resume tokens", async t => {
  const entry = { id: "12", formId: id, formDefinitionId: "13", jsonData: '{"message":"hello"}', isComplete: true, status: "new" };
  const { run } = await fixture(t, (req, res) => {
    const record = { ...entry, token: "resume-secret" };
    if (req.url === `/team/api/forms/${id}/submissions?pageSize=10`) return res.end(JSON.stringify(page([record])));
    assert.equal(req.url, `/team/api/forms/${id}/submissions/12`);
    res.end(JSON.stringify(record));
  });
  for (const [args, expected] of [[["list", "--page-size", "10"], page([entry])], [["get", "--submission-id", "12"], entry]]) {
    const command = ["submissions", ...args, "--form-id", id];
    assert.deepEqual(JSON.parse((await run(...command, "--json")).stdout), expected);
    assert.match((await run(...command)).stdout, /hello/);
  }
});

test("forms get distinguishes an invalid draft root from an empty draft", async t => {
  let draft = "[]";
  const { run } = await draftFixture(t, (_req, res) => res.writeHead(200, { etag: '"4"' }).end(JSON.stringify({
    version: "4", contentHash: "abc", jsonData: draft,
  })));
  const args = ["forms", "get", "--form-id", id, "--read", '{"kind":"outline"}', "--json"];
  await assert.rejects(run(...args), error => error.code === 1 && error.stdout === "" && /invalid response/i.test(error.stderr));
  draft = "{}";
  assert.deepEqual(JSON.parse((await run(...args)).stdout).result.projection, { kind: "outline", value: "" });
});

test("human draft reads keep one line per outline entry even when fields contain controls", async t => {
  const definition = { elements: [
    { type: "text", name: "first", title: 'Keep "this"\rtitle\non one line' },
    { type: "custom\rtype", name: "next", title: "Note\u007fend" },
  ] };
  const { run } = await draftFixture(t, (_req, res) => res.writeHead(200, { etag: '"9"' }).end(JSON.stringify({
    version: "9", contentHash: "abc", jsonData: JSON.stringify(definition),
  })));
  const args = ["forms", "get", "--form-id", id, "--read"];
  const outline = '{"kind":"outline"}';
  const { stdout } = await run(...args, outline);
  assert.deepEqual(stdout.split("\n"), [`Form ${id}, draft version 9`,
    '/elements/0 text first Keep "this"\\rtitle\\non one line', "/elements/1 custom\\rtype next Note\\u007fend", ""]);
  const detail = await run(...args, '{"kind":"detail","name":"next"}');
  assert.ok(detail.stdout.includes("(custom\\rtype)") && !detail.stdout.includes("\r"));
  const { result } = JSON.parse((await run(...args, outline, "--json")).stdout);
  assert.equal(result.version, "9");
  assert.equal(result.projection.value, '/elements/0 text first Keep "this"\rtitle\non one line\n/elements/1 custom\rtype next Note\u007fend');
});

test("concise reference reads retain issues, while detailed reads include individual edges", async t => {
  const definition = { elements: [{ type: "text", name: "a" }, { type: "text", name: "b", visibleIf: "{a} notempty" },
    { type: "custom", name: "unknown" }] };
  const { run } = await draftFixture(t, (_req, res) => res.writeHead(200, { etag: '"3"' }).end(JSON.stringify({
    version: "3", contentHash: "abc", jsonData: JSON.stringify(definition),
  })));
  const args = ["forms", "get", "--form-id", id, "--read", '{"kind":"references","name":"a"}'];
  const concise = (await run(...args)).stdout;
  assert.match(concise, /1 static references/);
  assert.match(concise, /custom/);
  const detailed = (await run(...args, "--response-format", "detailed")).stdout;
  assert.match(detailed, /\/elements\/1\/visibleIf/);
  assert.match(detailed, /custom/);
});

test("export replaces the named output only after the full attachment is received", async t => {
  const bytes = Buffer.from([0x50, 0x4b, 0, 255, 0x80]);
  let mode = "ok";
  const { run, dir } = await fixture(t, async (req, res) => {
    assert.equal(req.url, `/team/api/forms/${id}/submissions/export`);
    assert.equal(req.method, "POST");
    assert.deepEqual(JSON.parse(Buffer.concat(await Array.fromAsync(req))), { exportFormat: "xlsx" });
    if (mode === "denied") return res.writeHead(403).end("{}");
    res.writeHead(200, { "content-type": "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
      "content-disposition": "attachment; filename=ignored.xlsx", "content-length": bytes.length });
    if (mode === "broken") return res.write(bytes.subarray(0, 1), () => res.destroy());
    res.end(bytes);
  });
  const output = join(dir, "records.xlsx");
  const args = ["submissions", "export", "--form-id", id, "--format", "xlsx", "--output", output];
  assert.deepEqual(JSON.parse((await run(...args, "--json")).stdout), { output, format: "xlsx", bytes: bytes.length });
  assert.deepEqual(await readFile(output), bytes);
  assert.match((await run(...args)).stdout, /records\.xlsx/);
  await writeFile(output, "previous file");
  for (mode of ["denied", "broken"]) {
    await assert.rejects(run(...args, "--json"), error => error.code === 1 && error.stdout === "");
    assert.equal(await readFile(output, "utf8"), "previous file");
    assert.deepEqual(await readdir(dir), ["records.xlsx"]);
  }
});

test("rejected writes are never replayed and only trusted recovery detail reaches stderr", async t => {
  let status = 401;
  let requests = 0;
  const { run } = await fixture(t, (req, res) => {
    requests++;
    res.writeHead(status).end(JSON.stringify({ errorCode: "required_action", detail: "untrusted" }));
  });
  for (status of [401, 403, 404]) {
    await assert.rejects(run("forms", "update", "--form-id", id, "--name", "Example"), error => {
      assert.match(error.stderr, status === 403 ? /https:\/\/hub\.example\.test/ : new RegExp(`HTTP ${status}`));
      assert.doesNotMatch(error.stderr, /untrusted/);
      return error.stdout === "";
    });
  }
  await assert.rejects(run("forms", "update", "--form-id", "../forms", "--name", "Example"));
  assert.equal(requests, 3);
});

test("CSV is the default export and JSON formatting of the receipt leaves JSON file bytes untouched", async t => {
  const csv = Buffer.from('id,message\r\n1,"hello"\r\n');
  const json = Buffer.from('[\n  {"message":"hello"}\n]\n');
  const { run, dir } = await fixture(t, async (req, res) => {
    const { exportFormat } = JSON.parse(Buffer.concat(await Array.fromAsync(req)));
    res.setHeader("Content-Disposition", "Attachment; filename=ignored");
    if (exportFormat === "csv") return res.writeHead(200, { "content-type": "text/csv; charset=utf-8" }).end(csv);
    assert.equal(exportFormat, "json");
    res.writeHead(200, { "content-type": "application/json" }).end(json);
  });
  const output = join(dir, "responses");
  const args = ["submissions", "export", "--form-id", id, "--output", output, "--json"];
  assert.equal(JSON.parse((await run(...args)).stdout).format, "csv");
  assert.deepEqual(await readFile(output), csv);
  assert.equal(JSON.parse((await run(...args, "--format", "json")).stdout).format, "json");
  assert.deepEqual(await readFile(output), json);
});

test("a successful JSON response without attachment disposition cannot replace an export", async t => {
  const { run, dir } = await fixture(t, (_req, res) => res.writeHead(200, { "content-type": "application/json" }).end("{}"));
  const output = join(dir, "responses.json");
  await writeFile(output, "previous");
  await assert.rejects(run("submissions", "export", "--form-id", id, "--output", output, "--format", "json", "--json"),
    error => error.code === 1 && error.stdout === "");
  assert.equal(await readFile(output, "utf8"), "previous");
});
