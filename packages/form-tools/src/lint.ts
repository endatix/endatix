import { lintSurvey, type ILintFinding } from "survey-core/linter";
import { Serializer } from "survey-core";
import { sites, type Definition } from "./definition.js";
import { findingPointer, suggestion } from "./fixes.js";
import type { Operation } from "./operations.js";

export interface Finding {
  ruleId: string;
  severity: ILintFinding["severity"];
  pointer: string;
  elementName?: string;
  reason?: string;
  message: string;
  suggestedPatch?: Operation[];
}
function standard(definition: Definition, finding: ILintFinding): Finding {
  const pointer = findingPointer(definition, finding.path);
  const patch = finding.fix && suggestion(definition, finding.fix);
  return { ...structuredClone(finding), pointer,
    ...(patch?.length ? { suggestedPatch: patch } : {}) };
}
function findings(definition: Definition) {
  const result = lintSurvey(definition).findings.map(f => standard(definition, f));
  for (const { type, pointer, json } of sites(definition)) {
    if (type !== "expression" || json.readOnly !== true) continue;
    const keys = ["readOnly", ...(Object.hasOwn(json, "runIfReadOnly") ? ["runIfReadOnly"] : [])];
    result.push({ ruleId: "expression/read-only", severity: "error", pointer: `${pointer}/readOnly`,
      elementName: typeof json.name === "string" ? json.name : undefined,
      message: "Explicit readOnly stops this expression from calculating. SurveyJS does not load runIfReadOnly from JSON.",
      suggestedPatch: keys.map(key => ({ op: "remove", path: `${pointer}/${key}` })) });
  }
  return result;
}

function anchor(pointer: string, named: Map<string, string>) {
  let path = pointer;
  while (path && !named.has(path)) path = path.slice(0, path.lastIndexOf("/"));
  return [named.get(path), pointer.slice(path.length)];
}
function identities(definition: Definition, list: Finding[]) {
  const named = new Map<string, string>();
  for (const site of sites(definition)) {
    if (site.declaration && typeof site.json.name === "string") {
      named.set(site.pointer, JSON.stringify([named.get(site.scope), site.json.name]));
    } else if (Serializer.isDescendantOf(site.type, "itemvalue") && site.json.value !== undefined) {
      const collection = site.pointer.replace(/\/\d+$/, "");
      named.set(site.pointer, JSON.stringify(["itemvalue", ...anchor(collection, named), site.json.value]));
    }
  }
  return list.map(f => {
    return JSON.stringify([f.ruleId, f.severity, ...anchor(f.pointer, named), f.reason, f.message]);
  });
}
function difference(definition: Definition, after: Finding[], baseline: Definition) {
  const counts = new Map<string, number>();
  for (const key of identities(baseline, findings(baseline))) counts.set(key, (counts.get(key) ?? 0) + 1);
  const keys = identities(definition, after);
  return after.filter((finding, index) => {
    const count = counts.get(keys[index]) ?? 0;
    counts.set(keys[index], count - 1);
    return count <= 0 && finding.severity !== "info";
  });
}
export function lint(definition: Definition, baseline?: Definition) {
  const all = findings(definition);
  const introduced = baseline ? difference(definition, all, baseline) : all.filter(f => f.severity !== "info");
  const reviewWarnings = introduced.filter(f => ["page/empty", "element/never-visible"].includes(f.ruleId));
  const suggestedPatches = all.flatMap(f => f.suggestedPatch ? [{ pointer: f.pointer, ruleId: f.ruleId, operations: f.suggestedPatch }] : []);
  return { findings: all, introduced, reviewWarnings, suggestedPatches };
}
