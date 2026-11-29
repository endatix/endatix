import { ConditionsParser, Const, FunctionOperand, Serializer, TextPreProcessor, Variable,
  isReturnColumnParam, type Operand } from "survey-core";
import { escapeKey, object, propertyOf, type Json, type Site } from "./definition.js";

export type Role = "read" | "write" | "navigation" | "visibility";
export type Issue = "custom" | "dynamic" | "malformed" | "ambiguous" | "unresolved";
export interface Source {
  pointer: string;
  scope: string;
  raw: string;
  role: Role;
  lookup?: "name" | "localName" | "carryForward";
  implicitField?: boolean;
  container?: string;
  issue?: Issue;
}
const aggregates = new Set(["suminarray", "countinarray", "mininarray", "maxinarray", "avginarray"]);
const questionFunctions = new Set(["displayvalue", "propertyvalue", "getcomment", "iscontainerready"]);
const triggerRoles: Record<string, Role> = { fromName: "read", name: "read", setToName: "write",
  gotoName: "navigation", questions: "visibility", pages: "visibility" };

function literal(node?: Operand) {
  if (node instanceof Const && !(node instanceof Variable) && typeof node.correctValue === "string") {
    return node.correctValue;
  }
}
function* aggregateFields(fn: FunctionOperand, site: Source): Generator<Source> {
  const [array, field, filter] = fn.paramValues;
  if (!(array instanceof Variable)) { yield { ...site, issue: "dynamic" }; return; }
  const container = array.variable;
  for (const arg of [field, filter]) {
    if (!arg) continue;
    const raw = literal(arg);
    if (!raw || (arg === filter && !isReturnColumnParam(raw, arg))) {
      yield { ...site, issue: "dynamic" };
    } else yield { ...site, raw, container };
  }
}
function* functionSources(fn: FunctionOperand, site: Source): Generator<Source> {
  const name = fn.functionName.toLowerCase();
  if (aggregates.has(name)) yield* aggregateFields(fn, site);
  else if (questionFunctions.has(name)) {
    const raw = literal(fn.paramValues[0]);
    const lookup = ["displayvalue", "propertyvalue"].includes(name) ? "localName" : "name";
    yield raw ? { ...site, raw, lookup } : { ...site, issue: "dynamic" };
  } else yield { ...site, issue: "dynamic" };
}
function* expression(source: Source): Generator<Source> {
  if (!source.raw.trim()) return;
  const ast = new ConditionsParser().parseExpression(source.raw);
  if (!ast) { yield { ...source, issue: "malformed" }; return; }
  const operands: Operand[] = [];
  ast.addOperandsToList(operands);
  for (const op of operands) {
    if (op instanceof Variable) yield { ...source, raw: op.variable };
    if (op instanceof FunctionOperand) yield* functionSources(op, source);
  }
}
function* piping(value: Json, source: Source): Generator<Source> {
  if (object(value)) {
    for (const [locale, text] of Object.entries(value)) {
      yield* piping(text, { ...source, pointer: `${source.pointer}/${escapeKey(locale)}` });
    }
  }
  if (typeof value !== "string" || !value.includes("{")) return;
  const names: string[] = [];
  const processor = new TextPreProcessor();
  processor.onProcess = item => { names.push(item.name); };
  processor.process(value);
  for (const raw of names.reverse()) yield { ...source, raw };
}
function* direct(value: Json, source: Source): Generator<Source> {
  if (Array.isArray(value)) {
    for (const [index, child] of value.entries()) yield* direct(child, { ...source, pointer: `${source.pointer}/${index}` });
  } else if (typeof value === "string" && value) yield { ...source, raw: value };
}
function propertyScope(site: Site, key: string) {
  const local = ["templateVisibleIf", "templateTitle", "templateDescription", "templateTabTitle", "tabTitlePlaceholder",
    "singleInputTitleTemplate"];
  return local.includes(key) ? site.pointer : site.scope;
}
function triggerTarget(site: Site, key: string): Partial<Source> | undefined {
  if (key === "setToName" && site.type === "setvaluetrigger" && site.json.isVariable === true) return;
  if (Object.hasOwn(triggerRoles, key)) return { role: triggerRoles[key], lookup: "name" };
}
function namedProperty(site: Site, key: string): Partial<Source> | undefined {
  if (site.type.endsWith("trigger")) return triggerTarget(site, key);
  if (key === "choicesFromQuestion") return { lookup: "carryForward", implicitField: !site.json.choiceValuesFromQuestion };
  if (["choiceValuesFromQuestion", "choiceTextsFromQuestion"].includes(key)) {
    const container = site.json.choicesFromQuestion;
    if (typeof container === "string" && container) return { container, lookup: "carryForward" };
  }
  if (key === "keyName") return { scope: site.pointer, container: "" };
}
function completionUrl(type: string, key: string) {
  return (type === "survey" && key === "navigateToUrl") || (type === "urlconditionitem" && key === "url");
}
function* propertySources(site: Site, key: string, value: Json): Generator<Source> {
  const source: Source = { pointer: `${site.pointer}/${escapeKey(key)}`, raw: "", role: "read", scope: propertyScope(site, key) };
  const property = propertyOf(site, key);
  const named = namedProperty(site, key);
  if (named) yield* direct(value, { ...source, ...named });
  else if (property?.isExpression) {
    if (typeof value === "string") yield* expression({ ...source, raw: value });
    else yield { ...source, issue: "malformed" };
  } else if (completionUrl(site.type, key) || (property?.isLocalizable && !["questionTitlePattern", "questionTitleTemplate"].includes(key))) {
    yield* piping(value, source);
  } else if (!property && !["type", "questions"].includes(key)) yield { ...source, issue: "custom" };
}
export function* sources(site: Site): Generator<Source> {
  if (!Serializer.findClass(site.type)) {
    yield { pointer: site.pointer, scope: site.scope, raw: site.type, role: "read", issue: "custom" };
  }
  for (const [key, value] of Object.entries(site.json)) yield* propertySources(site, key, value);
}
