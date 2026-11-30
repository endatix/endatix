import { buildTools, type BuildTool } from "./catalogue.js";
import { nativeReviewSpecs } from "./native-reviews.js";
export { nativeReviewSpecs, nativeUsage } from "./native-reviews.js";
export { buildTools, readFailure, recoverableError, type BuildTool, type ToolInput, type ToolOutput } from "./catalogue.js";
export { formId, object } from "./schemas.js";

function mcpDefinition(tool: BuildTool) {
  const { name, description, inputSchema, outputSchema, scopes, mutating } = tool;
  return { name, description, inputSchema, outputSchema, annotations: {
    readOnlyHint: !mutating, destructiveHint: mutating, idempotentHint: true, openWorldHint: false,
  }, _meta: { "endatix.com/scopes": scopes } };
}

function commandSpec(tool: BuildTool) {
  const { name, command, description, inputSchema, outputSchema, scopes, mutating } = tool;
  const flags = Object.entries(inputSchema.properties).map(([key, schema]) => ({
    flag: `--${key.replaceAll("_", "-").replace(/[A-Z]/g, c => `-${c.toLowerCase()}`)}`,
    property: key, required: inputSchema.required?.some(property => property === key) ?? false, schema,
  }));
  return { tool: name, command, description, flags, outputSchema, scopes, mutating };
}

function docPage(spec: ReturnType<typeof commandSpec> | typeof nativeReviewSpecs[number]) {
  const options = spec.flags.map(({ flag, required, schema }) =>
    `- \`${flag}\`${required ? " (required)" : ""}${schema.description ? `: ${schema.description}` : ""}`);
  const command = `\`endatix ${spec.command.join(" ")}\``;
  const native = "nativeOnly" in spec;
  const access = native ? "Stored native CLI login only. No stdio review handoff or automatic confirmation."
    : `Scopes: ${spec.scopes.join(", ")}\nWrites: none`;
  const reference = native ? "Prepare responses distinguish created (201) from replayed (200). Status reads have no preparation disposition."
    : `See \`${spec.tool}\` in the [tool definitions](../mcp.json) for the full input, result and error schemas.`;
  const markdown = [`# ${spec.tool}`, "", spec.description, "", `Command: ${command}`, access,
    "", "## Options", "", ...options, "", reference, ""].join("\n");
  return { slug: spec.tool, markdown };
}

export function generateSurfaces() {
  const cli = [...buildTools.filter(tool => tool.name !== "patch_form_draft").map(commandSpec), ...nativeReviewSpecs];
  return { mcp: buildTools.map(mcpDefinition), cli, docs: cli.map(docPage) };
}
