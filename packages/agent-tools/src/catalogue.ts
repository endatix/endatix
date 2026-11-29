import { Type as T, type Static, type TSchema } from "@sinclair/typebox";
import { changes, decimal, findings, formId, name, object, operation, pointer, projection, readRequest, response_format } from "./schemas.js";

const commonErrors = T.Union([T.Literal("invalid_input"), T.Literal("permission_denied"), T.Literal("insufficient_scope"),
  T.Literal("not_found"), T.Literal("sign_in_required"), T.Literal("invalid_response"),
  T.Literal("upstream_failure"), T.Literal("session_unavailable")]);
const failure = { kind: T.Literal("error"), message: name, recovery: name };
export const readFailure = object({ ...failure, code: commonErrors });
const invalidOperation = object({ ...failure, code: T.Literal("invalid_operation"), operation: T.Integer({ minimum: 0 }) });
const staleBase = object({ ...failure, code: T.Literal("stale_base"), winningVersion: decimal });
const patchFailure = T.Union([readFailure, invalidOperation, staleBase,
  object({ ...failure, code: T.Union([T.Literal("review_required"), T.Literal("lint_failed")]), findings }),
  object({ ...failure, code: T.Literal("idempotency_conflict") }),
]);
export const recoverableError = T.Union([patchFailure, object({ ...failure, code: T.Literal("add_on_required") })]);

function output<R extends TSchema, E extends TSchema>(result: R, errors: E) {
  return object({ result: T.Union([result, errors]) });
}
const readOnly = { scopes: ["forms:read"], mutating: false } as const;
const version = { formId, version: decimal };
const baseVersion = T.String({ ...decimal, description: "Draft Version used to resolve the patch pointers." });
const patchSummary = { formId, baseVersion, changedPaths: T.Array(pointer), ...changes };
const previewResult = object({ kind: T.Literal("preview"), ...patchSummary, changed: T.Boolean() });
const count = T.Integer({ minimum: 0 });
const displayChange = object({ kind: T.Union([T.Literal("added"), T.Literal("removed"), T.Literal("changed"), T.Literal("moved")]),
  path: T.String({ description: "Full display path; not a JSON Patch pointer." }) });

export const buildTools = [
  { name: "get_form", command: ["forms", "get"], ...readOnly,
    description: "Read a draft outline, named element, text matches or static references at one Version. Check reference issues before a rename or removal.",
    inputSchema: object({ formId, read: readRequest, response_format }),
    outputSchema: output(object({ ...version, projection }), readFailure) },
  { name: "search_forms", command: ["forms", "search"], ...readOnly,
    description: "Find readable forms by name. Use a returned ID and disambiguate multiple matches before reading a draft.",
    inputSchema: object({ search: T.String({ minLength: 1, maxLength: 256, description: "Form name search text." }),
      page: T.Optional(T.Integer({ minimum: 1 })), pageSize: T.Optional(T.Integer({ minimum: 1, maximum: 100 })), response_format }),
    outputSchema: output(object({ items: T.Array(object({ id: formId, name })),
      page: T.Integer(), pageSize: T.Integer(), totalPages: T.Integer(), totalRecords: T.Integer() }), readFailure) },
  { name: "patch_form_draft", command: ["forms", "patch"], scopes: ["forms:read", "forms:write"], mutating: true,
    description: "Preview an RFC 6902 patch against the reviewed Version, or conditionally save it. A preview never saves or publishes. Review newly empty pages and never-visible elements.",
    inputSchema: object({ formId, baseVersion, operations: T.Array(operation, { minItems: 1 }),
      dry_run: T.Boolean({ description: "Set true to preview without a write; false requests a conditional save." }),
      idempotency_key: T.String({ minLength: 1, description: "Reuse only for the identical form, base and patch on retry." }), response_format }),
    outputSchema: output(T.Union([previewResult,
      object({ kind: T.Literal("saved"), ...patchSummary, changed: T.Literal(true), version: decimal }),
      object({ kind: T.Literal("unchanged"), ...patchSummary, changed: T.Literal(false), version: decimal })]), patchFailure) },
  { name: "lint_form", command: ["forms", "lint"], ...readOnly,
    description: "Check the current draft for findings and suggested JSON Patch repairs. Suggestions never change the draft.",
    inputSchema: object({ formId, response_format }),
    outputSchema: output(object({ ...version, findings, ...changes }), readFailure) },
  { name: "preview_form_draft", command: ["forms", "preview"], ...readOnly,
    description: "Preview an RFC 6902 patch at a reviewed Version. Returns net changed paths and introduced findings without saving.",
    inputSchema: object({ formId, baseVersion, operations: T.Array(operation, { minItems: 1 }), response_format }),
    outputSchema: output(previewResult, T.Union([readFailure, invalidOperation, staleBase])) },
  { name: "diff_form_draft", command: ["forms", "diff"], ...readOnly,
    description: "Compare the draft to the published survey. Returns bounded display paths without survey values.",
    inputSchema: object({ formId, response_format }), outputSchema: output(object({ ...version,
      publishedNumber: T.Union([count, T.Null()]), total: count, omitted: count, changes: T.Array(displayChange) }), readFailure) },
  { name: "submission_stats", command: ["submissions", "stats"], scopes: ["submissions:read"], mutating: false,
    description: "Count visible production submissions across the form's definitions by completion, without reading answers.",
    inputSchema: object({ formId, response_format }), outputSchema: output(object({ formId, total: count, complete: count, incomplete: count }), readFailure) },
] as const;

export type BuildTool = typeof buildTools[number];
type NamedTool<N extends BuildTool["name"]> = Extract<BuildTool, { name: N }>;
export type ToolInput<N extends BuildTool["name"]> = Static<NamedTool<N>["inputSchema"]>;
export type ToolOutput<N extends BuildTool["name"]> = Static<NamedTool<N>["outputSchema"]>;
