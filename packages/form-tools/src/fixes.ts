import { applyFix, type ILintFix, type ILintFixEdit } from "survey-core/linter";
import { escapeKey, object, type Definition, type Json } from "./definition.js";
import type { Operation } from "./operations.js";

function child(value: Json | undefined, key: string): Json | undefined {
  if (Array.isArray(value)) return value[Number(key)];
  if (object(value) && Object.hasOwn(value, key)) return value[key];
}
/** The linter accepts a singleton object in an array slot and reports its implicit [0]. */
function locate(definition: Definition, path: string) {
  let value: Json | undefined = definition;
  let pointer = "";
  for (const token of path.match(/[^.[\]]+|\[\d+\]/g) ?? []) {
    if (token === "[0]" && object(value)) continue;
    const key = token.startsWith("[") ? token.slice(1, -1) : token;
    pointer += `/${escapeKey(key)}`;
    value = child(value, key);
  }
  return { pointer, value };
}
export function findingPointer(definition: Definition, path: string) {
  return locate(definition, path).pointer;
}
function operation(definition: Definition, edit: ILintFixEdit): Operation {
  const { pointer: path, value } = locate(definition, edit.path);
  switch (edit.op) {
    case "remove": return { op: "remove", path };
    case "rename": return { op: "move", from: path, path: `${path.slice(0, path.lastIndexOf("/"))}/${escapeKey(edit.key!)}` };
    case "wrap": return { op: "replace", path, value: [structuredClone(value!)] };
    case "set": return { op: value === undefined ? "add" : "replace", path, value: structuredClone(edit.value) };
  }
}
export function suggestion(definition: Definition, fix: ILintFix) {
  const patch: Operation[] = [];
  let current = definition;
  for (const edit of fix.edits) {
    const next = applyFix(current, { ...fix, edits: [edit] });
    if (next === current) return [];
    patch.push(operation(current, edit));
    current = next;
  }
  return patch;
}
