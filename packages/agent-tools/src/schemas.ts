import { Type as T, type TProperties } from "@sinclair/typebox";

export function object<P extends TProperties>(properties: P) {
  return T.Object(properties, { additionalProperties: false });
}

export const decimal = T.String({ pattern: "^(0|[1-9][0-9]{0,18})$" });
export const name = T.String({ minLength: 1 });
export const pointer = T.String({ pattern: "^(?:/(?:[^~/]|~[01])*)*$" });
export const response_format = T.Optional(T.Union([T.Literal("concise"), T.Literal("detailed")], {
  default: "concise", description: "Presentation only; both formats retain findings and recovery information.",
}));
export const operation = T.Union([
  object({ op: T.Union([T.Literal("add"), T.Literal("replace"), T.Literal("test")]), path: pointer, value: T.Unknown() }),
  object({ op: T.Union([T.Literal("move"), T.Literal("copy")]), path: pointer, from: pointer }),
  object({ op: T.Literal("remove"), path: pointer }),
]);

// Standard findings may include additional diagnostic data supplied by the linter.
const finding = T.Object({
  ruleId: name, severity: T.Union([T.Literal("error"), T.Literal("warning"), T.Literal("info")]),
  message: T.String(), pointer, elementName: T.Optional(name), suggestedPatch: T.Optional(T.Array(operation)),
});
export const findings = T.Array(finding);
export const changes = {
  introduced: findings, reviewWarnings: findings,
  suggestedPatches: T.Array(object({ ruleId: name, pointer, operations: T.Array(operation) })),
};

export const readRequest = T.Union([
  object({ kind: T.Literal("outline"), budget: T.Optional(T.Integer({ minimum: 0, default: 12000 })) }),
  object({ kind: T.Literal("detail"), name }),
  object({ kind: T.Literal("query"), text: name }),
  object({ kind: T.Literal("references"), name }),
], { description: "Use an outline (default 12,000 characters), detail by name, text query or inbound references." });
const entry = { name: T.String(), title: T.String(), type: T.String(), pointer };
const reference = object({
  coverage: T.Literal("static"), targets: T.Array(pointer),
  edges: T.Array(object({ pointer, target: pointer, raw: T.String(),
    role: T.Union([T.Literal("read"), T.Literal("write"), T.Literal("navigation"), T.Literal("visibility")]) })),
  issues: T.Array(object({ pointer, raw: T.String(),
    reason: T.Union([T.Literal("custom"), T.Literal("dynamic"), T.Literal("malformed"), T.Literal("ambiguous"), T.Literal("unresolved")]) })),
});
export const projection = T.Union([
  object({ kind: T.Literal("outline"), value: T.String() }),
  object({ kind: T.Literal("detail"), value: T.Array(object({ ...entry, json: T.Record(T.String(), T.Unknown()) })) }),
  object({ kind: T.Literal("query"), value: T.Array(object(entry)) }),
  object({ kind: T.Literal("references"), value: reference }),
]);
