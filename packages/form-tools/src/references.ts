import { findNameByPath, parseValuePath, Serializer, settings } from "survey-core";
import { sites, type Definition, type Site } from "./definition.js";
import { sources, type Issue, type Role, type Source } from "./reference-sites.js";

interface Edge { pointer: string; target: string; raw: string; role: Role }
interface Gap { pointer: string; raw: string; reason: Issue }
type ScopeMap = Map<string, Map<string, Site[]>>;
function register(index: ScopeMap, site: Site, key: unknown) {
  if (typeof key !== "string") return;
  const scope = index.get(site.scope) ?? new Map<string, Site[]>();
  const name = key.toLowerCase();
  scope.set(name, [...(scope.get(name) ?? []), site]);
  index.set(site.scope, scope);
}
function declarations(all: Site[]) {
  const names: ScopeMap = new Map();
  const values: ScopeMap = new Map();
  for (const site of all.filter(site => site.declaration)) {
    register(names, site, site.json.name);
    register(values, site, site.json.valueName || site.json.name);
  }
  const containers = new Map(all.filter(site => site.declaration).map(site => [site.pointer, site]));
  return { names, values, containers };
}
interface Result { targets: Site[]; issue?: Issue }
function unique(matches: Site[] = []): Result {
  if (matches.length === 1) return { targets: matches };
  return { targets: [], issue: matches.length ? "ambiguous" : "unresolved" };
}
function valuePath(raw: string, scope: string, index: ScopeMap): Result {
  const path = parseValuePath(raw);
  const targets: Site[] = [];
  let start = 0;
  while (start < path.length) {
    const entries = index.get(scope);
    const end = findNameByPath(path, start, true, name => entries?.has(name.toLowerCase()) ?? false);
    if (end < start) return { targets, issue: "unresolved" };
    const name = path.slice(start, end + 1).map(p => p.name).join(".").toLowerCase();
    const result = unique(entries?.get(name));
    if (result.issue) return { targets, issue: result.issue };
    targets.push(...result.targets);
    scope = result.targets[0].pointer;
    start = end + 1;
  }
  return { targets };
}
type Declarations = ReturnType<typeof declarations>;
function recordPrefix(frame?: Site) {
  if (frame?.type === "paneldynamic") return `${settings.expressionVariables.panel}.`;
  if (frame && Serializer.isDescendantOf(frame.type, "matrixdropdownbase")) return `${settings.expressionVariables.row}.`;
}
function choiceOwner(source: Source, index: Declarations): Result {
  const owner = source.container ?? source.raw;
  const prefix = recordPrefix(index.containers.get(source.scope));
  const local = prefix && owner.startsWith(prefix);
  const scope = local ? source.scope : "";
  const key = local ? owner.slice(prefix.length) : owner;
  const matches = index.names.get(scope)?.get(key.toLowerCase());
  return unique(matches?.filter(site => site.json.name === key &&
    (site.type === "matrixdropdowncolumn" || Serializer.isDescendantOf(site.type, "question"))));
}
function choiceSourceType(site: Site, index: Declarations) {
  if (site.type !== "matrixdropdowncolumn") return site.type;
  const cell = site.json.cellType;
  if (typeof cell === "string" && cell !== "default") return cell;
  const inherited = index.containers.get(site.scope)?.json.cellType;
  return typeof inherited === "string" ? inherited : "dropdown";
}
function carryForward(source: Source, index: Declarations): Result {
  const owner = choiceOwner(source, index);
  if (owner.issue) return owner;
  const site = owner.targets[0];
  const type = choiceSourceType(site, index);
  if (Serializer.isDescendantOf(type, "selectbase")) return source.container ? { targets: [] } : owner;
  if (!["matrixdynamic", "paneldynamic"].includes(type)) {
    return { targets: source.container ? [] : owner.targets, issue: "unresolved" };
  }
  if (!source.container) return source.implicitField ? { targets: owner.targets, issue: "dynamic" } : owner;
  const fields = index.values.get(site.pointer)?.get(source.raw.toLowerCase());
  return unique(fields?.filter(field => (field.json.valueName || field.json.name) === source.raw));
}
function byName(source: Source, key: string, index: Declarations): Result {
  const name = key.toLowerCase();
  const local = source.lookup === "localName" && index.names.get(source.scope)?.get(name);
  return unique(local || index.names.get("")?.get(name));
}
function field(source: Source, index: Declarations): Result {
  if (!source.container) return valuePath(source.raw, source.scope, index.values);
  const owner = valuePath(source.container, "", index.values);
  const scope = owner.targets.at(-1)?.pointer;
  if (owner.issue || !scope) return { targets: [], issue: owner.issue ?? "unresolved" };
  return valuePath(source.raw, scope, index.values);
}
function variable(source: Source, index: Declarations): Result {
  const scoped = /^(panel|row)\.(.+)$/i.exec(source.raw);
  if (!scoped) return valuePath(source.raw, "", index.values);
  const kind = scoped[1].toLowerCase() === "panel" ? "paneldynamic" : "matrix";
  let owner = index.containers.get(source.scope);
  while (owner && !owner.type.startsWith(kind)) owner = index.containers.get(owner.scope);
  return owner ? valuePath(scoped[2], owner.pointer, index.values) : { targets: [], issue: "unresolved" };
}
function resolve(source: Source, index: Declarations): Result {
  if (source.issue) return { targets: [], issue: source.issue };
  if (source.lookup === "carryForward") return carryForward(source, index);
  if (source.container !== undefined) return field(source, index);
  if (!source.lookup) return variable(source, index);
  return byName(source, source.raw, index);
}
export function references(definition: Definition, name: string) {
  const all = Array.from(sites(definition));
  const index = declarations(all);
  const edges: Edge[] = [];
  const issues: Gap[] = [];
  for (const source of all.flatMap(site => Array.from(sources(site)))) {
    const { targets, issue } = resolve(source, index);
    if (issue) issues.push({ pointer: source.pointer, raw: source.raw, reason: issue });
    for (const site of targets.filter(site => site.json.name === name)) {
      edges.push({ pointer: source.pointer, target: site.pointer, role: source.role, raw: source.raw });
    }
  }
  const targets = all.filter(site => site.declaration && site.json.name === name).map(site => site.pointer);
  return { coverage: "static" as const, targets, edges, issues };
}
