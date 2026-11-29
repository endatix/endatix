import { object, sites, type Definition, type Json, type Site } from "./definition.js";
import { evaluate, type Operation } from "./operations.js";
import { changedPaths } from "./changed-paths.js";
import { lint } from "./lint.js";
import { references } from "./references.js";

export { lint };
export type { Operation };
export type { Finding } from "./lint.js";

export function applyPatch(definition: Definition, operations: readonly Operation[],
  options: { baseline?: Definition; dry_run?: boolean } = {}) {
  const evaluation = evaluate(definition, operations);
  if (evaluation.kind === "invalid") return evaluation;
  const { candidate } = evaluation;
  const paths = changedPaths(definition, candidate);
  return { kind: "preview" as const, candidate, changed: paths.length !== 0, changedPaths: paths,
    ...lint(candidate, options.baseline ?? definition) };
}

export type { Definition, Json };
type Outline = { kind: "outline"; budget?: number };
type Detail = { kind: "detail"; name: string };
type Query = { kind: "query"; text: string };
type References = { kind: "references"; name: string };

function text(value: Json | undefined): string {
  if (object(value)) return Object.values(value).map(text).join(" ");
  return typeof value === "string" || typeof value === "number" ? String(value) : "";
}
function summary({ json, pointer, type }: Site) {
  return { name: text(json.name), title: text(json.title), pointer, type };
}
function searchable({ json }: Site) {
  const choices = Array.isArray(json.choices) ? json.choices : [];
  return [json.name, json.title, ...choices.map(c => object(c) ? c.text ?? c.value : c)]
    .map(text).join("\n").toLowerCase();
}
function outline(entries: Site[], budget = 12000, formatField = (field: string) => field) {
  const lines = entries.map(site => {
    const { pointer, name, type, title } = summary(site);
    return [pointer, type, name, title, site.json.isRequired ? "(required)" : ""].filter(Boolean).map(formatField).join(" ");
  });
  const full = lines.join("\n");
  if (full.length <= budget) return full;
  return `${entries.length} entries. Use detail, query or references.\n${full}`.slice(0, Math.max(0, budget));
}

export function read(definition: Definition, request: Outline, formatField?: (field: string) => string): string;
export function read(definition: Definition, request: Query): ReturnType<typeof summary>[];
export function read(definition: Definition, request: Detail): (ReturnType<typeof summary> & { json: Definition })[];
export function read(definition: Definition, request: References): ReturnType<typeof references>;
export function read(definition: Definition, request: Outline | Query | Detail | References):
  string | ReturnType<typeof summary>[] | ReturnType<typeof references>;
export function read(definition: Definition, request: Outline | Query | Detail | References, formatField?: (field: string) => string) {
  if (request.kind === "references") return references(definition, request.name);
  const entries = Array.from(sites(definition)).filter(site => site.declaration);
  if (request.kind === "outline") return outline(entries, request.budget, formatField);
  if (request.kind === "query") {
    return entries.filter(site => searchable(site).includes(request.text.toLowerCase())).map(summary);
  }
  return entries.filter(site => site.json.name === request.name)
    .map(site => ({ ...summary(site), json: structuredClone(site.json) }));
}
