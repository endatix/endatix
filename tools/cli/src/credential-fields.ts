import { parseTree } from "jsonc-parser";

export function credentialFields(text: string): Record<string, unknown> | undefined {
  const fields = JSON.parse(text);
  if (!fields || typeof fields !== "object" || Array.isArray(fields)) return;
  // JSON.parse silently drops earlier duplicate members. Security-sensitive
  // fields such as scope must have a single interpretation.
  if (parseTree(text)?.children?.length === Object.keys(fields).length) return fields;
}
