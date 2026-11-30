import type { createClient, Form, Page, Submission } from "@endatix/api-client";
import { readFile } from "node:fs/promises";
import { profileStore } from "./auth.js";
import { CommandError } from "./command-error.js";
import { exportSubmissions } from "./export.js";
import { jsonObject, options, paging, required } from "./options.js";
import { resolveSession, withHub } from "./session.js";
import { catalogueCommand, catalogueCommands } from "./catalogue-commands.js";
import { listen, listenUsage } from "./event-listener.js";
import { manageWebhook, webhookUsage } from "./webhook-commands.js";
import { reviewCommand, reviewCommandNames, reviewUsage } from "./review-commands.js";
import { authorizedClient, OwnerDenied, type Session } from "./mcp-access.js";
import { ownerTools } from "./mcp-tools.js";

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
  "forms create": command(["name", "description", "enabled", "definition"], createForm, formLine),
  "forms update": command(["form-id", "name", "description", "enabled"], updateForm, formLine),
  "submissions list": command(["form-id", "page", "page-size"], listSubmissions, page => pageText(page, submissionLine)),
  "submissions get": command(["form-id", "submission-id"], getSubmission, submissionLine),
  "submissions export": command(["form-id", "format", "output"], exportSubmissions,
    receipt => `Saved ${receipt.bytes} bytes (${receipt.format}) to ${JSON.stringify(receipt.output)}.`),
};

const available = [...Object.entries(commands), ...catalogueCommands.map(spec => [spec.name, spec] as const)];
export const resourceUsage = available.map(([name, spec]) =>
  `endatix ${name} [--json]\n    Options: ${spec.flags.map(flag => `--${flag} <value>`).join(", ")}`).concat(reviewUsage, webhookUsage, listenUsage).join("\n  ");

async function resourceClient(name: string, session: Session) {
  if (!session.oauth) return session.client;
  if (name !== "submissions list") throw new CommandError("insufficient_scope: this operation is unavailable to OAuth profiles.");
  const list = ownerTools.find(tool => tool.definition.name === "list_submissions")!;
  return authorizedClient(session, list).catch(error => {
    if (error instanceof OwnerDenied) throw new CommandError(`${error.code}: submission list unavailable.`);
    throw error;
  });
}

export async function resourceCommand([group, action, ...args]: string[], env: NodeJS.ProcessEnv) {
  const name = `${group} ${action}`;
  if (reviewCommandNames.includes(name)) return reviewCommand(action, args, env);
  if (name === "events listen") return listen(args, env);
  if (group === "webhooks" && ["add", "remove", "enroll"].includes(action)) return manageWebhook(action, args, env);
  const owner = catalogueCommands.find(spec => spec.name === name && (group !== "webhooks"
    || spec.flags.includes("form-id") === args.some(arg => arg === "--form-id" || arg.startsWith("--form-id="))));
  if (owner) return catalogueCommand(owner, args, env);
  if (!Object.hasOwn(commands, name)) throw new CommandError(resourceUsage);
  const command = commands[name as keyof typeof commands];
  const input = options(args, command.flags);
  const session = await resolveSession(profileStore(env), env);
  return withHub(session.hub, async () => command.execute(await resourceClient(name, session), input));
}
