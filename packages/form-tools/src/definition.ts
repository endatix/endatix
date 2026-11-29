import { Serializer } from "survey-core";

export type Json = null | boolean | number | string | Json[] | Definition;
export interface Definition { [key: string]: Json }
export function object(value: Json | undefined): value is Definition {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}
export function escapeKey(key: string) {
  return key.replaceAll("~", "~0").replaceAll("/", "~1");
}
export interface Site {
  json: Definition;
  type: string;
  pointer: string;
  scope: string;
  declaration: boolean;
}
const fields = new Set(["templateElements", "columns", "detailElements", "items"]);
const declarations = new Set(["pages", "elements", "questions", ...fields, "calculatedValues"]);

export function propertyOf(site: Site, key: string) {
  const property = Serializer.findProperty(site.type, key);
  if (property || site.type !== "matrixdropdowncolumn") return property;
  const cell = site.json.cellType;
  return Serializer.findProperty(typeof cell === "string" ? cell : "dropdown", key);
}
function childType(parent: Site, key: string, json: Definition) {
  const property = propertyOf(parent, key);
  const questions = key === "questions" && ["survey", "page", "panel"].includes(parent.type);
  if (!property?.className && !property?.baseClassName && !questions) return "";
  const type = typeof json.type === "string" ? json.type : "";
  if (key === "validators") return `${type}validator`;
  if (key === "triggers") return `${type}trigger`;
  return type || property?.className || "question";
}

function* propertyChildren(parent: Site, key: string, value: Json): Generator<Site> {
  const items = Array.isArray(value) ? value : [value];
  const canonical = propertyOf(parent, key)?.name ?? key;
  for (const [index, json] of items.entries()) {
    if (!object(json)) continue;
    const type = childType(parent, key, json);
    if (!type) continue;
    const path = `${parent.pointer}/${escapeKey(key)}`;
    const pointer = Array.isArray(value) ? `${path}/${index}` : path;
    const scope = fields.has(canonical) ? parent.pointer : parent.scope;
    yield { json, type, pointer, scope, declaration: declarations.has(canonical) };
  }
}
function* children(parent: Site): Generator<Site> {
  for (const [key, value] of Object.entries(parent.json)) yield* propertyChildren(parent, key, value);
}

export function* sites(definition: Definition): Generator<Site> {
  const pending: Site[] = [{ json: definition, type: "survey", pointer: "", scope: "", declaration: false }];
  while (pending.length) {
    const site = pending.pop()!;
    yield site;
    for (const child of Array.from(children(site)).reverse()) pending.push(child);
  }
}
