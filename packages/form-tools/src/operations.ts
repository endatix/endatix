import { object, type Json, type Definition } from "./definition.js";

export type Operation =
  | { op: "add" | "replace" | "test"; path: string; value: Json }
  | { op: "move" | "copy"; path: string; from: string }
  | { op: "remove"; path: string };

class InvalidOperation extends Error {}
function invalid(reason: string): never { throw new InvalidOperation(reason); }

function segments(pointer: string) {
  if (pointer === "") return [];
  if (typeof pointer !== "string" || !pointer.startsWith("/") || /~(?![01])/.test(pointer)) {
    return invalid("Expected a JSON Pointer.");
  }
  return pointer.slice(1).split("/").map(key => key.replaceAll("~1", "/").replaceAll("~0", "~"));
}
function index(array: Json[], key: string, insert: boolean) {
  if (insert && key === "-") return array.length;
  const number = Number(key);
  if (!/^(0|[1-9][0-9]*)$/.test(key) || number >= array.length + Number(insert)) {
    return invalid("Invalid array index.");
  }
  return number;
}
function member(parent: Json, key: string): Json {
  if (Array.isArray(parent)) return parent[index(parent, key, false)];
  if (object(parent) && Object.hasOwn(parent, key)) return parent[key];
  return invalid("The path does not exist.");
}
function location(root: Definition, pointer: string) {
  const keys = ["document", ...segments(pointer)];
  const key = keys.pop()!;
  const parent = keys.reduce<Json>(member, root);
  if (!object(parent) && !Array.isArray(parent)) return invalid("Expected a container.");
  return { key, parent };
}
export function equal(left: Json, right: Json): boolean {
  if (left === right) return true;
  if (Array.isArray(left) && Array.isArray(right)) {
    return left.length === right.length && left.every((value, i) => equal(value, right[i]));
  }
  if (!object(left) || !object(right)) return false;
  return Object.keys(left).length === Object.keys(right).length &&
    Object.keys(left).every(key => Object.hasOwn(right, key) && equal(left[key], right[key]));
}
function remove({ parent, key }: ReturnType<typeof location>) {
  const value = member(parent, key);
  if (Array.isArray(parent)) parent.splice(Number(key), 1);
  else delete parent[key];
  return value;
}
function put({ parent, key }: ReturnType<typeof location>, value: Json, op: "add" | "replace") {
  if (op === "replace") member(parent, key);
  if (Array.isArray(parent)) parent.splice(index(parent, key, op === "add"), Number(op === "replace"), value);
  else Object.defineProperty(parent, key, { value, writable: true, enumerable: true, configurable: true });
}
function transfer(root: Definition, operation: Extract<Operation, { from: string }>) {
  const from = location(root, operation.from);
  if (operation.op === "move" && operation.path.startsWith(`${operation.from}/`)) return invalid("Cannot move into a child.");
  const value = operation.op === "move" ? remove(from) : structuredClone(member(from.parent, from.key));
  put(location(root, operation.path), value, "add");
}
function hasValue(operation: Operation): operation is Extract<Operation, { value: Json }> {
  return Object.hasOwn(operation, "value") && "value" in operation && operation.value !== undefined;
}
function perform(root: Definition, operation: Operation) {
  if (!operation || typeof operation.path !== "string") return invalid("Expected an operation with a JSON Pointer.");
  const { op, path } = operation;
  if (op === "move" || op === "copy") return transfer(root, operation);
  const target = location(root, path);
  if (op === "remove") return remove(target);
  if (!hasValue(operation)) return invalid("Expected a value.");
  if (op === "test") {
    if (!equal(member(target.parent, target.key), operation.value)) invalid("The test did not match.");
    return;
  }
  if (!["add", "replace"].includes(op)) return invalid("Unknown operation.");
  put(target, structuredClone(operation.value), op);
}
export function evaluate(definition: Definition, operations: readonly Operation[]) {
  if (!Array.isArray(operations)) return { kind: "invalid" as const, operation: 0, reason: "Expected a patch array." };
  const root: Definition = { document: structuredClone(definition) };
  let operation = 0;
  try {
    for (; operation < operations.length; operation++) perform(root, operations[operation]);
    if (!object(root.document)) return invalid("The resulting definition must be an object.");
    return { kind: "candidate" as const, candidate: root.document };
  } catch (error) {
    if (!(error instanceof InvalidOperation)) throw error;
    return { kind: "invalid" as const, operation: Math.min(operation, operations.length - 1), reason: error.message };
  }
}
