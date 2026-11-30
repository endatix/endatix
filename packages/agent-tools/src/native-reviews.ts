const flags = {
  "form-id": "Positive decimal form ID.",
  "base-version": "The reviewed draft Version.",
  operations: "Exact ordered JSON Patch array text.",
  "idempotency-key": "Original nonempty UUID. Required to prepare or resume; not needed for a dry run.",
  "dry-run": "true previews only; false or omission prepares a proposal without saving the draft.",
  "review-id": "The server-issued review handle.",
  json: "Print a structured result or safe structured failure.",
};
type Flag = keyof typeof flags;
function native(action: string, tool: string, spec: {description: string; required: Flag[]; optional?: Flag[]}) {
  const { description, required, optional = [] } = spec;
  return { tool, command: ["forms", action], nativeOnly: true as const, description,
    flags: [...required, ...optional, "json" as const].map(property => ({
      flag: `--${property}`, property, required: required.includes(property),
      schema: { type: property === "json" ? "boolean" : "string", description: flags[property] },
    })) };
}

export const nativeReviewSpecs = [
  native("patch", "patch_form_draft", {
    description: "Preview with --dry-run true, or supply --idempotency-key to prepare a proposal with the stored native login. Preparing never saves the draft. Open the configured Hub link for independent approval.",
    required: ["form-id", "base-version", "operations"], optional: ["idempotency-key", "dry-run"],
  }),
  native("review-status", "native_review_status", {
    description: "Read a review by handle, using GET only. Return its current pending state or original receipt.",
    required: ["form-id", "review-id"],
  }),
  native("review-resume", "native_review_resume", {
    description: "With a recorded handle, read status using GET only. Otherwise resend the original exact request: this can create a pending proposal if Forms never received it. It cannot save the draft.",
    required: ["form-id", "idempotency-key"],
  }),
];

export function nativeUsage(spec: typeof nativeReviewSpecs[number]) {
  const options = spec.flags.map(f => {
    const argument = f.schema.type === "boolean" ? f.flag : `${f.flag} <value>`;
    return f.required ? argument : `[${argument}]`;
  });
  return `endatix ${spec.command.join(" ")} ${options.join(" ")}\n    ${spec.description}`;
}
