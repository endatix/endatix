import { createRequire } from "node:module";
import type { DraftDiff } from "@endatix/api-client";
import { SERVER_INFO_META_KEY } from "@modelcontextprotocol/server";

export const serverInfo = { name: "endatix", version: createRequire(import.meta.url)("../package.json").version as string };

export function result(output: Record<string, unknown>, text = JSON.stringify(output)) {
  return { structuredContent: output, content: [{ type: "text" as const, text }] };
}

export function detailedResult(output: Record<string, unknown>) {
  return result(output, JSON.stringify(output, null, 2));
}

export function diffToolBytes(diff: DraftDiff) {
  // Size the larger presentation, including the metadata the modern SDK stamps.
  // Both revisions and formats then select exactly the same full display paths.
  const wire = { ...detailedResult({ result: diff }), _meta: { [SERVER_INFO_META_KEY]: serverInfo } };
  return Buffer.byteLength(JSON.stringify(wire));
}
