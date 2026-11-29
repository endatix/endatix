import type { createClient, Form, Page, Submission } from "@endatix/api-client";
import { readFile } from "node:fs/promises";
import { profileStore } from "./auth.js";
import { CommandError } from "./command-error.js";
import { exportSubmissions } from "./export.js";
import { getForm } from "./get-form.js";
import { jsonObject, options, paging, required } from "./options.js";
import { resolveSession, withHub } from "./session.js";
import { catalogueCommands } from "./catalogue-commands.js";

export type Client = ReturnType<typeof createClient>;
export type Fields = Record<string, string | undefined>;

function metadata({ id, name, description, isEnabled, isPublic, activeDefinitionId }: Form) {
  return { id, name, description, isEnabled, isPublic, activeDefinitionId };
}

async function listForms(client: Client, fields: Fields) {
  const page = await client.forms.list({ ...paging(fields), search: fields.search });
  return { ...page, items: page.items.map(metadata) };
}

function enabled(value: string | undefined) {
  if (value === undefined) return undefined;
  if (value !== "true" && value !== "false") throw new CommandError("Use --enabled true or false.");
  return value === "true";
}

async function createForm(client: Client, fields: Fields) {
  const name = required(fields.name, "name");
  const path = required(fields.definition, "definition");
  const source = await readFile(path, "utf8").catch(() => { throw new CommandError("Cannot read the --definition file."); });
  const schema = jsonObject(source, "--definition");
  return metadata(await client.forms.create({ name, description: fields.description,
    isEnabled: enabled(fields.enabled) ?? true, formDefinitionSchema: schema }));
}

async function updateForm(client: Client, fields: Fields) {
  const id = required(fields["form-id"], "form-id");
  const changes = { name: fields.name, description: fields.description, isEnabled: enabled(fields.enabled) };
  if (Object.values(changes).every(v => v === undefined)) throw new CommandError("Supply --name, --description or --enabled.");
  return metadata(await client.forms.update(id, changes));
}

function record({ id, formId, formDefinitionId, jsonData, isComplete, status }: Submission) {
  return { id, formId, formDefinitionId, jsonData, isComplete, status };
}

async function listSubmissions(client: Client, fields: Fields) {
  const page = await client.submissions.list(required(fields["form-id"], "form-id"), paging(fields));
  return { ...page, items: page.items.map(record) };
}

async function getSubmission(client: Client, fields: Fields) {
  return record(await client.submissions.get(required(fields["form-id"], "form-id"), required(fields["submission-id"], "submission-id")));
}

function formLine(form: Form) {
  return `${form.id}  ${JSON.stringify(form.name)}  ${form.isEnabled ? "enabled" : "disabled"}`;
}

function submissionLine(submission: Submission) {
  return `${submission.id}  ${JSON.stringify(submission.status)}  ${JSON.stringify(submission.jsonData)}`;
}

function pageText<T>(page: Page<T>, line: (item: T) => string) {
  return [`Page ${page.page} of ${page.totalPages} (${page.totalRecords} records)`, ...page.items.map(line)].join("\n");
}

function command<T>(flags: string[], run: (client: Client, fields: Fields) => Promise<T>, human: (value: T) => string) {
  return {
    flags,
    async execute(client: Client, input: ReturnType<typeof options>) {
      const value = await run(client, input.fields);
      return input.json ? JSON.stringify(value) : human(value);
    },
  };
}

const commands = {
  "forms list": command(["search", "page", "page-size"], listForms, page => pageText(page, formLine)),
  [getForm.name]: getForm,
  "forms create": command(["name", "description", "enabled", "definition"], createForm, formLine),
  "forms update": command(["form-id", "name", "description", "enabled"], updateForm, formLine),
  "submissions list": command(["form-id", "page", "page-size"], listSubmissions, page => pageText(page, submissionLine)),
  "submissions get": command(["form-id", "submission-id"], getSubmission, submissionLine),
  "submissions export": command(["form-id", "format", "output"], exportSubmissions,
    receipt => `Saved ${receipt.bytes} bytes (${receipt.format}) to ${JSON.stringify(receipt.output)}.`),
};

const available = [...Object.entries(commands), ...catalogueCommands.map(spec => [spec.name, spec] as const)];
export const resourceUsage = available.map(([name, spec]) =>
  `endatix ${name} [--json]\n    Options: ${spec.flags.map(flag => `--${flag} <value>`).join(", ")}`).join("\n  ");

export async function resourceCommand([group, action, ...args]: string[], env: NodeJS.ProcessEnv) {
  const name = `${group} ${action}`;
  const owner = catalogueCommands.find(spec => spec.name === name);
  const command = owner ?? commands[name];
  if (!command) throw new CommandError(resourceUsage);
  const input = options(args, command.flags);
  const session = await resolveSession(profileStore(env), env);
  return withHub(session.hub, () => owner ? owner.execute(session, input) : commands[name].execute(session.client, input));
}
