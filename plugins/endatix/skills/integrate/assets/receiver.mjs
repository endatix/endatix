import { createHmac, timingSafeEqual } from "node:crypto";
import { readFileSync } from "node:fs";
import { createServer } from "node:http";

const encoded = readFileSync(process.env.WEBHOOK_KEY_FILE, "utf8").trim();
const key = Buffer.from(encoded, "base64");
if (key.length !== 32 || key.toString("base64") !== encoded) throw Error("Invalid signing key file");
const seen = new Set();

function verified(headers, body) {
  const timestamp = headers["x-endatix-timestamp"];
  if (!/^\d{10}$/.test(timestamp) || Math.abs(Date.now() / 1000 - Number(timestamp)) > 300) return false;
  const expected = createHmac("sha256", key).update(`${timestamp}.`, "ascii").update(body).digest();
  return (headers["x-endatix-signature"] ?? "").split(",").some(candidate => {
    const match = /^v1=([0-9a-f]{64})$/.exec(candidate.trim());
    return match !== null && timingSafeEqual(expected, Buffer.from(match[1], "hex"));
  });
}

async function receive(request) {
  if (request.method !== "POST" || request.url !== "/hook") return 404;
  const chunks = [];
  let size = 0;
  for await (const chunk of request) {
    size += chunk.length;
    if (size > 1048576) return 413;
    chunks.push(chunk);
  }
  const body = Buffer.concat(chunks);
  if (!verified(request.headers, body)) return 401;
  const id = JSON.parse(body)?.id;
  if (typeof id !== "string" || !/^[0-9]+$/.test(id)) return 400;
  if (!seen.has(id)) {
    seen.add(id);
    console.log(`verified ${id}`);
  }
  return 204;
}

const server = createServer(async (request, response) => {
  try {
    response.writeHead(await receive(request)).end();
  } catch (error) {
    response.writeHead(error instanceof SyntaxError ? 400 : 500).end();
  }
});
server.listen(Number(process.env.PORT ?? 8080), "127.0.0.1", () => {
  console.log(`http://127.0.0.1:${server.address().port}/hook`);
});
