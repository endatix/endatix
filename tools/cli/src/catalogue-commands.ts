import { generateSurfaces } from "@endatix/agent-tools";
import { Value } from "@sinclair/typebox/value";
import { profileStore } from "./auth.js";
import { CommandError } from "./command-error.js";
import { draftReadInput, humanDraft } from "./get-form.js";
import { authorizedClient } from "./mcp-access.js";
import { failure, ownerTools } from "./mcp-tools.js";
import { options } from "./options.js";
import { errorResult } from "./owner-recovery.js";
import { resolveSession } from "./session.js";
import { webhookOperations } from "./webhook-tools.js";

const integrationSpecs = webhookOperations.map(({ command, definition }) => ({
  tool: definition.name, command: command.split(" "), flags: Object.entries(definition.inputSchema.properties)
    .map(([property, schema]) => ({ property, schema, flag: `--${property.replace(/[A-Z]/g, c => `-${c.toLowerCase()}`)}` })),
}));
export const catalogueCommands = [...generateSurfaces().cli, ...integrationSpecs].flatMap(spec => {
  const tool = ownerTools.find(entry => entry.definition.name === spec.tool);
  return tool ? [{ name: spec.command.join(" "), flags: spec.flags.map(({ flag }) => flag.slice(2)), spec, tool }] : [];
});

type Command = typeof catalogueCommands[number];

function parse(command: Command, argv: string[]) {
  const { fields, json } = options(argv, command.flags);
  const input = Object.fromEntries(command.spec.flags.flatMap(({ flag, property, schema }) => {
    const value = fields[flag.slice(2)];
    if (value === undefined) return [];
    const encoded = property === "read" || schema.type === "array" || schema.type === "integer";
    return [[property, encoded ? JSON.parse(value) : value]];
  }));
  if (!Value.Check(command.tool.definition.inputSchema, input)) throw new CommandError("Invalid command arguments.");
  return { input, json: json === true };
}

function commandFailure(reply: { structuredContent: Record<string, unknown> }, json: boolean) {
  const error = reply.structuredContent.result as { message: string; recovery: string };
  return new CommandError(json ? JSON.stringify(reply.structuredContent) : `${error.message} ${error.recovery}`);
}

function checkedInput(command: Command, argv: string[]) {
  try {
    return parse(command, argv);
  } catch {
    throw commandFailure(failure("invalid_input", "Check the command arguments against its input schema."), argv.includes("--json"));
  }
}

export async function catalogueCommand(command: Command, argv: string[], env: NodeJS.ProcessEnv) {
  const { input, json } = checkedInput(command, argv);
  let hub: string | undefined;
  let reply;
  try {
    const session = await resolveSession(profileStore(env), env);
    hub = session.hub;
    const client = await authorizedClient(session, command.tool);
    const definition = command.tool.definition;
    if (!json && definition.name === "get_form" && Value.Check(draftReadInput, input)) return await humanDraft(client, input);
    reply = await command.tool.call(client, input);
  } catch (error) {
    reply = errorResult(error, hub);
  }
  if ("isError" in reply && reply.isError) throw commandFailure(reply, json);
  return json ? JSON.stringify(reply.structuredContent) : reply.content[0].text;
}
