import { formId, object, readFailure } from "@endatix/agent-tools";
import { Type as T, type Static, type TObject, type TSchema } from "@sinclair/typebox";
import type { Client } from "./resource-commands.js";
import { bind } from "./owner-tool.js";

const eventName = T.String({ pattern: "^[a-z][a-z0-9_]+$" });
const destinationKey = T.String({ pattern: "^[a-f0-9]{64}$" });
const scope = T.Union([T.Literal("tenant"), T.Literal("form")]);
const document = T.Record(T.String(), T.Unknown());
const number = T.Integer({ minimum: 0 });
const paging = object({ page: T.Optional(T.Integer({ minimum: 1 })), pageSize: T.Optional(T.Integer({ minimum: 1, maximum: 100 })) });
const eventPage = object({ items: T.Array(eventName), page: number, pageSize: number, totalPages: number, totalRecords: number });
const subscriptions = object({ scope, items: T.Array(object({ eventName, destinationKey, isEnabled: T.Boolean() })) });
const delivery = object({ hookId: T.String(), eventName, started: T.String(), outcome: T.String(), attempt: number,
  latencyMs: T.String(), statusCode: T.Union([number, T.Null()]), signingState: T.String() });
const receipt = object({ scope, destinationKey: T.Union([destinationKey, T.Null()]), outcome: T.String() });

interface WebhookTool<I extends TObject> {
  name: string;
  command: string;
  description: string;
  inputSchema: I;
  result: TSchema;
  permission: string;
  sends?: boolean;
}

function operation<I extends TObject>(spec: WebhookTool<I>, run: (client: Client, args: Static<I>) => Promise<unknown>) {
  const { name, command, description, inputSchema, result, permission, sends = false } = spec;
  const definition = { name, description, inputSchema, outputSchema: object({ result: T.Union([result, readFailure]) }),
    annotations: { readOnlyHint: !sends, destructiveHint: sends, idempotentHint: !sends, openWorldHint: sends },
    _meta: { "endatix.com/scopes": [sends ? "webhooks:test" : "webhooks:read"] } };
  return { command, ...bind(definition, { ...definition, run }, permission) };
}

function selectedForm(input: object) {
  return "formId" in input && typeof input.formId === "string" ? input.formId : undefined;
}

function destinationTools(owner: "form" | "tenant") {
  const form = owner === "form";
  const fields: Record<string, typeof formId> = form ? { formId } : {};
  const read = form ? "forms.view" : "tenant.settings.manage";
  const manage = form ? "forms.edit" : "tenant.settings.manage";
  return [
    operation({ name: `list_${owner}_webhooks`, command: "webhooks list", description: `List ${owner} event subscriptions by opaque destination key.`,
      inputSchema: object(fields), result: subscriptions, permission: read }, (client, args) => client.webhooks.list(selectedForm(args))),
    operation({ name: `test_${owner}_webhook`, command: "webhooks test", description: `Send one synthetic event to a configured ${owner} destination. A repeat sends a distinct event. Check delivery history after a timeout.`,
      inputSchema: object({ ...fields, eventName, destinationKey }), result: receipt, permission: manage, sends: true },
      (client, args) => client.webhooks.test(selectedForm(args), args.eventName, args.destinationKey)),
    operation({ name: `list_${owner}_webhook_deliveries`, command: "webhooks deliveries", description: `Read recent delivery receipts on the ${owner} that owns the destination.`,
      inputSchema: object({ ...fields, destinationKey }), result: object({ items: T.Array(delivery) }), permission: manage },
      (client, args) => client.webhooks.deliveries(selectedForm(args), args.destinationKey)),
  ];
}

export const webhookOperations = [
  operation({ name: "list_webhook_events", command: "events list", description: "List deliverable webhook event names.",
    inputSchema: paging, result: eventPage, permission: "access.apps.hub" },
    async (client, args) => {
      const page = await client.events.list(args);
      return { ...page, items: page.items.map(entry => entry.eventName) };
    }),
  ...(["schema", "sample"] as const).map(field =>
    operation({ name: `get_webhook_event_${field}`, command: `events ${field}`, description: `Read the published ${field} for one webhook event.`,
      inputSchema: object({ eventName }), result: document, permission: "access.apps.hub" },
      async (client, args) => (await client.events.event(args.eventName))[field])),
  ...destinationTools("form"), ...destinationTools("tenant"),
];
