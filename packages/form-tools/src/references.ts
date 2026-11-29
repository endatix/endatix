import { findNameByPath, parseValuePath } from "survey-core";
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
function byName(source: Source, key: string, index: Declarations): Result {
  const name = key.toLowerCase();
  const local = source.lookup === "localName" && index.names.get(source.scope)?.get(name);
  return unique(local || index.names.get("")?.get(name));
}
function field(source: Source, index: Declarations): Result {
  if (!source.container) return valuePath(source.raw, source.scope, index.values);
  const owner = source.lookup ? byName(source, source.container, index) : valuePath(source.container, "", index.values);
  const scope = owner.targets.at(-1)?.pointer;
  if (owner.issue || !scope) return { targets: [], issue: owner.issue ?? "unresolved" };
  if (source.lookup) return unique(index.values.get(scope)?.get(source.raw.toLowerCase()));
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
