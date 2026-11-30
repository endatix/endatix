import type { ToolInput, ToolOutput } from "@endatix/agent-tools";
import { applyPatch, type Definition, type Json } from "@endatix/form-tools";
import type { createClient, DraftHead } from "@endatix/api-client";

type Input = ToolInput<"patch_form_draft">;
type Operation = Input["operations"][number];
type Value = Extract<Operation, { value: unknown }>["value"];
type Assert<T extends true> = T;
type ValuesAreJson = Assert<Value extends Json ? true : false>;
type AcceptsAllJson = Assert<Json extends Value ? true : false>;
type RejectsFunctions = Assert<(() => void) extends Value ? false : true>;
type RejectsNestedFunctions = Assert<{ bad: () => void } extends Value ? false : true>;
type RejectsFunctionExtensions = Assert<{ op: "remove"; path: string; note: () => void } extends Operation ? false : true>;
type DecimalInputsAreStrings = Assert<Input["formId" | "baseVersion"] extends string ? true : false>;

export function preview(detail: ToolOutput<"get_form">, patch: Input) {
  if (!("projection" in detail.result) || detail.result.projection.kind !== "detail") return;
  const definition: Definition = detail.result.projection.value[0].json;
  return applyPatch(definition, patch.operations);
}

export const annotated: Operation = { op: "add", path: "/title", value: "Updated", comment: { reviewed: true } };

export function replace(client: ReturnType<typeof createClient>, input: Input, reviewed: DraftHead, definition: string) {
  if (reviewed.formId !== input.formId || reviewed.version !== input.baseVersion) throw new Error("Reviewed draft changed.");
  return client.drafts.replace(input.formId, reviewed, definition);
}
