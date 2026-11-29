import { buildTools, generateSurfaces, type ToolInput } from "@endatix/agent-tools";
import { read } from "@endatix/form-tools";
import { Value } from "@sinclair/typebox/value";
import { CommandError } from "./command-error.js";
import { jsonObject } from "./options.js";
import type { Client, Fields } from "./resource-commands.js";

const tool = buildTools.find(tool => tool.name === "get_form")!;
const spec = generateSurfaces().cli.find(spec => spec.tool === tool.name)!;

function readInput(fields: Fields): ToolInput<"get_form"> {
  const input: Record<string, unknown> = {};
  for (const { flag, property } of spec.flags) {
    const value = fields[flag.slice(2)];
    if (value !== undefined) input[property] = property === "read" ? jsonObject(value, "--read") : value;
  }
  if (!Value.Check(tool.inputSchema, input)) throw new CommandError("Invalid forms get options. Check --form-id and --read.");
  return input;
}

export const getForm = {
  name: spec.command.join(" "),
  flags: spec.flags.map(({ flag }) => flag.slice(2)),
  async run(client: Client, fields: Fields) {
    const { formId, read: request } = readInput(fields);
    const head = await client.drafts.get(formId);
    const projection = { kind: request.kind, value: read(JSON.parse(head.definition), request) };
    const output = { result: { formId, version: head.version, projection } };
    if (!Value.Check(tool.outputSchema, output)) throw new CommandError("The draft did not produce a valid form projection.");
    return output;
  },
};
