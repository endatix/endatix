import { escapeKey, object, type Json } from "./definition.js";

/** Compare the final documents. An insertion/removal that shifts array indices
 * identifies the containing array; tests and reverted changes have no path. */
export function changedPaths(before: Json, after: Json, path = ""): string[] {
  if (before === after) return [];
  if (Array.isArray(before) && Array.isArray(after) && before.length === after.length) {
    return before.flatMap((item, i) => changedPaths(item, after[i], `${path}/${i}`));
  }
  if (!object(before) || !object(after)) return [path];
  const keys = new Set([...Object.keys(before), ...Object.keys(after)]);
  return [...keys].flatMap(key => {
    const child = `${path}/${escapeKey(key)}`;
    if (!Object.hasOwn(before, key) || !Object.hasOwn(after, key)) return [child];
    return changedPaths(before[key], after[key], child);
  });
}
