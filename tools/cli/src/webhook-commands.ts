import { profileStore } from "./auth.js";
import { CommandError } from "./command-error.js";
import { authorizedClient, OwnerDenied } from "./mcp-access.js";
import { options, required } from "./options.js";
import { readPrivate } from "./private-files.js";
import { resolveSession } from "./session.js";
import { ApiError, type SubscriptionReceipt } from "@endatix/api-client";

const commands = {
  add: ["event-name", "url"], remove: ["event-name", "destination-key"], enroll: ["destination-key", "signing-key-file"],
};

export const webhookUsage = Object.entries(commands).map(([name, fields]) =>
  `endatix webhooks ${name} [--form-id <id>] ${fields.map(f => `--${f} <value>`).join(" ")} [--json]`).join("\n  ");

export async function signingKey(path: string) {
  const text = (await readPrivate(path).catch(() => { throw new CommandError("Cannot read the private signing key file."); })).trim();
  const key = Buffer.from(text, "base64");
  if (key.length !== 32 || key.toString("base64") !== text) throw new CommandError("Expected a Base64-encoded 32-byte signing key.");
  return text;
}

function membershipReceipt({ scope, destinationKey, changed }: SubscriptionReceipt) {
  if (!["tenant", "form"].includes(scope) || typeof destinationKey !== "string" || !/^[a-f0-9]{64}$/.test(destinationKey) || typeof changed !== "boolean") {
    throw new ApiError(200, "invalid-response", "Invalid subscription receipt.");
  }
  return JSON.stringify({ scope, destinationKey, changed });
}

async function managementClient(env: NodeJS.ProcessEnv, action: string, formId?: string) {
  const session = await resolveSession(profileStore(env), env);
  const guard = { permission: formId === undefined ? "tenant.settings.manage" : "forms.edit",
    definition: { name: action, _meta: { "endatix.com/scopes": ["webhooks:manage"] } } };
  return authorizedClient(session, guard).catch(error => {
    if (error instanceof OwnerDenied) throw new CommandError(`${error.code}: webhook management is unavailable.`);
    throw error;
  });
}

export async function manageWebhook(action: string, argv: string[], env: NodeJS.ProcessEnv) {
  if (!Object.hasOwn(commands, action)) throw new CommandError(webhookUsage);
  const flags = commands[action as keyof typeof commands];
  const { fields } = options(argv, [...flags, "form-id"]);
  const formId = fields["form-id"];
  const client = await managementClient(env, action, formId);
  if (action === "enroll") {
    const key = required(fields["destination-key"], "destination-key");
    const secret = await signingKey(required(fields["signing-key-file"], "signing-key-file"));
    const { previousValidUntil } = await client.webhooks.enroll(formId, key, secret);
    if (previousValidUntil != null && (typeof previousValidUntil !== "string" || !Number.isFinite(Date.parse(previousValidUntil)))) {
      throw new ApiError(200, "invalid-response", "Invalid enrollment receipt.");
    }
    return JSON.stringify({ previousValidUntil });
  }
  const event = required(fields["event-name"], "event-name");
  return membershipReceipt(action === "add" ? await client.webhooks.add(formId, event, required(fields.url, "url"))
    : await client.webhooks.remove(formId, event, required(fields["destination-key"], "destination-key")));
}
