import { parseArgs } from "node:util";
import type { Definition } from "@endatix/form-tools";
import { CommandError } from "./command-error.js";

export function options(args: string[], names: string[]) {
  const strings = Object.fromEntries(names.map(name => [name, { type: "string" as const }]));
  try {
    const { values } = parseArgs({ args, options: { ...strings, json: { type: "boolean" } } });
    const { json, ...fields } = values;
    return { json, fields: fields as Record<string, string | undefined> };
  } catch {
    throw new CommandError("Invalid command options. Run endatix --help.");
  }
}

export function required(value: string | undefined, key: string) {
  if (!value?.trim()) throw new CommandError(`Supply --${key}.`);
  return value;
}

export function jsonObject(text: string, source: string): Definition {
  try {
    const value = JSON.parse(text);
    if (value && typeof value === "object" && !Array.isArray(value)) return value;
  } catch {
    // Parser errors can echo sensitive input.
  }
  throw new CommandError(`Expected a JSON object for ${source}.`);
}

function positive(value: string | undefined, key: string) {
  if (value === undefined) return undefined;
  const number = Number(value);
  if (!/^[1-9]\d*$/.test(value) || !Number.isSafeInteger(number)) throw new CommandError(`Invalid --${key}.`);
  return number;
}

export function paging(fields: Record<string, string | undefined>) {
  return { page: positive(fields.page, "page"), pageSize: positive(fields["page-size"], "page-size") };
}
