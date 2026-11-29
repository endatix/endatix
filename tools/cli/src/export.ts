import { randomUUID } from "node:crypto";
import { open, rename, rm, stat } from "node:fs/promises";
import { dirname, join } from "node:path";
import { pipeline } from "node:stream/promises";
import { CommandError } from "./command-error.js";
import { required } from "./options.js";
import type { Client, Fields } from "./resource-commands.js";

export async function exportSubmissions(client: Client, fields: Fields) {
  const formId = required(fields["form-id"], "form-id");
  const output = required(fields.output, "output");
  const format = fields.format ?? "csv";
  if (format !== "csv" && format !== "json" && format !== "xlsx") throw new CommandError("Use --format csv, json or xlsx.");
  const temporary = join(dirname(output), `.endatix-export-${randomUUID()}`);
  const handle = await open(temporary, "wx", 0o600);
  try {
    const body = await client.submissions.export(formId, format);
    await pipeline(body, handle.createWriteStream());
    const { size: bytes } = await stat(temporary);
    await rename(temporary, output);
    return { output, format, bytes };
  } catch (error) {
    await handle.close();
    await rm(temporary, { force: true });
    throw error;
  }
}
