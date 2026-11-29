import { ApiError, readJson } from "./transport.js";

type DisplayChange = { kind: "added" | "removed" | "changed" | "moved"; path: string };
type Comparison = { publishedNumber: number | null; changes: DisplayChange[] };
const kinds = new Set(["added", "removed", "changed", "moved"]);
const maxChanges = 50;
const maxBytes = 12_000;
const encoder = new TextEncoder();

function invalid(): never {
  throw new ApiError(200, "invalid-response", "Expected a draft comparison with a strong Version ETag.");
}

function display(change: DisplayChange) {
  if (!kinds.has(change?.kind) || typeof change.path !== "string") return invalid();
  return { kind: change.kind, path: change.path };
}

function boundedPaths(formId: string, version: string, { changes, publishedNumber }: Comparison) {
  const result = { formId, version, publishedNumber, total: changes.length, omitted: changes.length, changes: [] as DisplayChange[] };
  for (const raw of changes) {
    const entry = display(raw);
    if (result.changes.length >= maxChanges || entry.path.length > maxBytes) continue;
    result.changes.push(entry);
    // Bound even the detailed UTF-8 rendering, including escaping and the result envelope.
    if (encoder.encode(JSON.stringify({ result }, null, 2)).length > maxBytes) result.changes.pop();
    else result.omitted--;
  }
  return result;
}

export async function compactDiff(formId: string, response: Response) {
  const comparison = await readJson<Comparison>(response);
  const version = /^"(0|[1-9]\d{0,18})"$/.exec(response.headers.get("etag") ?? "")?.[1];
  if (!version || BigInt(version) > 9223372036854775807n || !Array.isArray(comparison?.changes)) return invalid();
  const number = comparison.publishedNumber;
  if (number !== null && (!Number.isSafeInteger(number) || number < 1)) return invalid();
  return boundedPaths(formId, version, comparison);
}
