import { buildTools, type BuildTool } from "./catalogue.js";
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

function docPage(spec: ReturnType<typeof commandSpec>) {
  const options = spec.flags.map(({ flag, required, schema }) =>
    `- \`${flag}\`${required ? " (required)" : ""}${schema.description ? `: ${schema.description}` : ""}`);
  const command = `\`endatix ${spec.command.join(" ")}\``;
  const availability = spec.mutating ? `Native CLI: ${command} prepares a proposal for independent Hub review. The stdio patch tool is unavailable. Use \`endatix forms preview\` for a read-only preview.` : `Command: ${command}`;
  const markdown = [`# ${spec.tool}`, "", spec.description, "", availability,
    `Scopes: ${spec.scopes.join(", ")}`, `Writes: ${spec.mutating ? "draft only, on apply" : "none"}`,
    "", "## Options", "", ...options, "",
    `See \`${spec.tool}\` in the [tool definitions](../mcp.json) for the full input, result and error schemas.`, ""].join("\n");
  return { slug: spec.tool, markdown };
}

export function generateSurfaces() {
  const cli = buildTools.map(commandSpec);
  return { mcp: buildTools.map(mcpDefinition), cli, docs: cli.map(docPage) };
}
