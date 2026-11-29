import { generateSurfaces } from "@endatix/agent-tools";
import { CommandError } from "./command-error.js";
import { denial, ownerAccess, type Session } from "./mcp-access.js";
import { ownerTools } from "./mcp-tools.js";
import { options } from "./options.js";

function argument(value: string, type: unknown) {
  if (type !== "array" && type !== "integer") return value;
  try {
    return JSON.parse(value);
  } catch {
    throw new CommandError("Expected a JSON array or integer for this option.");
  }
}

export const catalogueCommands = generateSurfaces().cli.flatMap(spec => {
  const tool = ownerTools.find(entry => entry.definition.name === spec.tool);
  if (!tool || spec.tool === "get_form") return [];
  const flags = spec.flags.map(({ flag }) => flag.slice(2));
  return [{ name: spec.command.join(" "), flags, async execute(session: Session, input: ReturnType<typeof options>) {
    const args = Object.fromEntries(spec.flags.flatMap(({ flag, property, schema }) => {
      const value = input.fields[flag.slice(2)];
      return value === undefined ? [] : [[property, argument(value, schema.type)]];
    }));
    const access = await ownerAccess(session);
    const refused = denial(access, tool);
    if (refused) throw new CommandError(`This command is unavailable for the current credential (${refused}).`);
    const reply = await tool.call(access.client, args);
    if ("isError" in reply && reply.isError) throw new CommandError(reply.content[0].text);
    return input.json ? JSON.stringify(reply.structuredContent) : reply.content[0].text;
  } }];
});
