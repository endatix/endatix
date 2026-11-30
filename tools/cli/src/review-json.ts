import { applyPatch, type Definition, type Operation } from "@endatix/form-tools";
import { parseTree, type Node, type ParseError } from "jsonc-parser";
import { CommandError } from "./command-error.js";

function invalid(): never { throw new CommandError("Review input must be bounded, unambiguous, lossless JSON."); }

function stableNumber(node: Node, text: string) {
  return Number.isFinite(node.value) && Math.abs(node.value) < 2 ** 53
    && JSON.stringify(node.value) === text.slice(node.offset, node.offset + node.length);
}

function check(node: Node, text: string, depth: number) {
  if (depth > 64) invalid();
  if (node.type === "number" && !stableNumber(node, text)) invalid();
  if (node.type === "string" && /[\uD800-\uDFFF]/u.test(node.value)) invalid();
  const children = node.children ?? [];
  if (node.type === "object") uniqueKeys(children);
  for (const child of children) check(child, text, depth + (child.type === "property" ? 0 : 1));
}

function uniqueKeys(properties: Node[]) {
  const keys = properties.map(property => property.children![0].value);
  if (new Set(keys).size !== keys.length) invalid();
}
export function strictJson(text: string) {
  if (Buffer.byteLength(text) > 1024 * 1024) invalid();
  try {
    const errors: ParseError[] = [];
    const root = parseTree(text, errors, { disallowComments: true, allowTrailingComma: false });
    if (!root || errors.length) return invalid();
    check(root, text, 0);
    return JSON.parse(text);
  } catch { return invalid(); }
}

export function candidate(base: string, operationsJson: string) {
  const definition = strictJson(base);
  const operations = strictJson(operationsJson);
  if (!definition || typeof definition !== "object" || Array.isArray(definition) || !Array.isArray(operations)
    || operations.length < 1 || operations.length > 512) invalid();
  const result = applyPatch(definition as Definition, operations as Operation[]);
  if (result.kind === "invalid" || result.introduced.some(f => f.severity === "error")) {
    throw new CommandError("The patch is invalid or introduces errors. Use forms preview to inspect it.");
  }
  const text = JSON.stringify(result.candidate);
  if (Buffer.byteLength(text) > 1024 * 1024) invalid();
  return text;
}
