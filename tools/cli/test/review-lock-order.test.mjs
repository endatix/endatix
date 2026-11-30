import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import { once } from "node:events";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { test } from "node:test";

const root = fileURLToPath(new URL("../../../", import.meta.url));
const bin = join(root, "tools/cli/dist/index.js");
const lockModule = createRequire(join(root, "tools/cli/package.json")).resolve("proper-lockfile");
const deferred = () => Promise.withResolvers();
const encode = obj => Buffer.from(JSON.stringify(obj)).toString("base64url");
const token = () => encode({typ:"JWT"})+"."+encode({iss:"fixture",sub:"7",tid:"9",sid:randomUUID(),session_context:randomUUID(),client_id:"endatix-login"})+".fixture";

async function fixture(t) {
  const dir = await mkdtemp(join(tmpdir(), "native-review-lock-"));
  const gates = new Map(), posts = [];
  const reviewId = randomUUID(), key = randomUUID();
  let lose = false;
  const server = createServer(async (req, res) => {
    const path = req.url, gate = gates.get(path);
    if (gate) {
      gates.delete(path);
      gate.enter.resolve();
      await gate.release.promise;
    }
    const json = obj => res.end(JSON.stringify(obj));
    if (path === "/api/auth/login") return json({accessToken:token(),refreshToken:"fixture"});
    if (path === "/api/auth/me") return json({userId:"7",localUserId:"7",tenantId:"9",permissions:["forms.view","forms.edit"]});
    if (path === "/api/forms/42/draft") {
      res.setHeader("ETag",'"0"');
      return json({version:"0",baselineToken:"b".repeat(64),contentHash:"a".repeat(64),jsonData:'{"pages":[]}'});
    }
    if (path === "/api/forms/42/draft/reviews" && req.method === "POST") {
      let body = ""; for await (const c of req) body += c;
      posts.push([req.headers["idempotency-key"],req.headers["if-match"],body]);
      if (lose) { lose = false; return req.socket.destroy(); }
      if (posts.length === 1) { res.statusCode=201; res.setHeader("Location",path+"/"+reviewId); }
      return json({reviewId,formId:"42",baseVersion:"0",status:"pending",expiresAt:new Date(Date.now()+600000).toISOString()});
    }
    res.writeHead(404).end();
  });
  server.listen(0,"127.0.0.1"); await once(server,"listening");
  const api = `http://127.0.0.1:${server.address().port}/api/`;
  const processes = new Set();
  t.after(async () => {
    for (const p of processes) p.kill();
    server.closeAllConnections();
    await new Promise(r=>server.close(r));
    await rm(dir,{force:true,recursive:true});
  });
  const probe = join(dir,"lock-probe.cjs");
  await writeFile(probe, `const m=require(${JSON.stringify(lockModule)}),lock=m.lock.bind(m);
    m.lock=async function(path,opts) {
      if (path === process.env.ENDATIX_CONFIG_DIR && !global.probed) {
        global.probed=true; let result;
        try { const release=await lock(path,{...opts,retries:0});await release();result="FREE"; }
        catch(e) { result=e.code; }
        process.send({probe:result});
      }
      return lock(path,opts);
    };`,{mode:0o600});
  function cli(args, probing=false) {
    const env={SystemRoot:process.env.SystemRoot,ENDATIX_CONFIG_DIR:dir,ENDATIX_CREDENTIAL_STORE:"file"};
    const p=spawn(process.execPath,[...(probing?["--require",probe]:[]),bin,...args],{env,stdio:["pipe","pipe","pipe","ipc"]});
    processes.add(p); const witnessed=deferred();
    p.on("message",msg=>{if(msg.probe) witnessed.resolve(msg.probe);});
    let stdout="",stderr="";p.stdout.on("data",c=>stdout+=c);p.stderr.on("data",c=>stderr+=c);
    p.stdin.end(args[1]==="login"?"synthetic\n":undefined);
    return {witness:witnessed.promise, done:once(p,"close").then(([code])=>{processes.delete(p);return {code,stdout,stderr};})};
  }
  const login = ["auth","login","--api",api,"--hub","https://hub.example.test","--email","owner@example.test","--password-stdin"];
  assert.equal((await cli(login).done).code,0);
  const patch=["forms","patch","--form-id","42","--base-version","0","--operations",'[{"op":"add","path":"/title","value":"Synthetic"}]',"--idempotency-key",key,"--json"];
  async function action(resume) {
    if (!resume) return patch;
    lose=true;
    assert.notEqual((await cli(patch).done).code,0);
    assert.equal(posts.length,1);
    return ["forms","review-resume","--form-id","42","--idempotency-key",key,"--json"];
  }
  function pause(path) {
    const g={enter:deferred(),release:deferred()}; gates.set(path,g);t.after(()=>g.release.resolve());return g;
  }
  return {cli,posts,action,pause,login,logout:["auth","logout","--local"]};
}

for (const resume of [false,true]) for (const mutation of ["login","logout"]) {
  const name=`${resume?"handle-less resume":"prepare"} vs ${mutation}`;
  test(`${name}: prior generation retired before dispatch sends no POST`,{timeout:60000},async t=>{
    const f=await fixture(t), args=await f.action(resume), baseline=f.posts.length;
    const gate=f.pause("/api/auth/me"), a=f.cli(args);
    await gate.enter.promise;
    try { assert.equal((await f.cli(f[mutation]).done).code,0); } finally { gate.release.resolve(); }
    const done=await a.done;
    assert.notEqual(done.code,0);assert.equal(f.posts.length,baseline);
  });
  test(`${name}: profile mutation contends on the original lock while POST is in flight`,{timeout:60000},async t=>{
    const f=await fixture(t),args=await f.action(resume),baseline=f.posts.length;
    const gate=f.pause("/api/forms/42/draft/reviews"),a=f.cli(args);
    await gate.enter.promise;
    const b=f.cli(f[mutation],true);
    try { assert.equal(await b.witness,"ELOCKED"); } finally { gate.release.resolve(); }
    assert.equal((await a.done).code,0);assert.equal((await b.done).code,0);
    assert.equal(f.posts.length,baseline+1);
    if(resume) assert.deepEqual(f.posts[0],f.posts[1]);
  });
}
