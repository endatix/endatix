import { applyPatch } from "@endatix/form-tools";
import type { ToolInput, ToolOutput } from "@endatix/agent-tools";
import { draftDocument } from "./get-form.js";
import type { Client } from "./resource-commands.js";

export async function previewDraft(client: Client, { formId, baseVersion, operations }: ToolInput<"preview_form_draft">):
  Promise<ToolOutput<"preview_form_draft">["result"]> {
  const head = await draftDocument(client, formId);
  if (head.version !== baseVersion) {
    return { kind: "error", code: "stale_base", winningVersion: head.version,
      message: "The reviewed draft has changed.", recovery: "Read the current draft before previewing." };
  }
  const preview = applyPatch(head.definition, operations);
  if (preview.kind === "invalid") {
    return { kind: "error", code: "invalid_operation", operation: preview.operation,
      message: preview.reason, recovery: "Correct the operation and preview again." };
  }
  const { kind, changedPaths, changed, introduced, suggestedPatches, reviewWarnings } = preview;
  return { formId, baseVersion, kind, changedPaths, changed, introduced, suggestedPatches, reviewWarnings };
}
