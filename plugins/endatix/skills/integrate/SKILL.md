---
name: integrate
description: Choose an Endatix integration path, scaffold a Node or ASP.NET Core webhook receiver, and prove a signed delivery against a local API using the Endatix CLI.
---

Ask which system initiates the work:

- **Endatix pushes events to an app:** use a webhook. Follow the local recipe below.
- **An app queries or changes Endatix:** use `@endatix/api-client` for TypeScript. For other languages use the instance's published OpenAPI document to select the operation and authentication. There is no webhook receiver to register for this path.
- **A self-hoster runs code in the Endatix worker:** register an `IOutboxIntegrationEventHandler` with DI, declare the subscribed `EventTypes`, and implement `HandleAsync`. Make the effect idempotent: failures throw and the outbox retries. This requires control of the host.
- **A consumer wants a message-bus subscription:** this integration path is not available yet.

### Prove a local webhook

Use a signed-in CLI on a disposable local API that permits private webhook targets. Use only a fresh form with its own empty `webHookSettings: {"Events": {}}`; have its ID in `FORM_ID`. The API must be able to reach the listener's loopback address. Cloud cannot reach it.

1. Inspect `endatix events list`, `endatix events schema --event-name submission_completed` and `endatix events sample --event-name submission_completed`. The sample is synthetic; only a configured test produces a signed delivery receipt.
2. Create a private key file outside the app: `export WEBHOOK_KEY_FILE="$(mktemp)"` then `openssl rand -base64 32 > "$WEBHOOK_KEY_FILE"`. Keep it private. For Node, copy [receiver.mjs](assets/receiver.mjs) into the sample and run `node receiver.mjs`. For ASP.NET Core, create an empty .NET 10 web app (`dotnet new web --framework net10.0` in an empty directory), use [Program.cs](assets/Program.cs) as its entry point, and run `dotnet run --no-launch-profile`. In an existing app, adapt the endpoint without overwriting existing handlers.
3. Run `endatix events listen --listen-on http://127.0.0.1:0/endatix --forward-to http://127.0.0.1:8080/hook --signing-key-file "$WEBHOOK_KEY_FILE"`. Leave it running; use its printed `listening` URL for `INGRESS`. Both the listener and the receiver verify signatures. The receiver uses the raw bytes before parsing JSON and prints the authenticated body ID once per process. For durable business effects, store that ID with the effect in one transaction.
4. Run `endatix webhooks list --form-id "$FORM_ID" --json`. Proceed only for `result.scope: "form"` and empty `result.items`. Add exactly one membership:

   ```sh
   endatix webhooks add --form-id "$FORM_ID" --event-name submission_completed --url "$INGRESS" --json
   ```

   Require `changed: true` and use its `destinationKey` as `KEY`. Stop on an existing membership: enrollment rotates keys for other events sharing the URL on this owner.
5. Enroll and send once:

   ```sh
   endatix webhooks enroll --form-id "$FORM_ID" --destination-key "$KEY" --signing-key-file "$WEBHOOK_KEY_FILE"
   endatix webhooks test --form-id "$FORM_ID" --destination-key "$KEY" --event-name submission_completed
   endatix webhooks deliveries --form-id "$FORM_ID" --destination-key "$KEY" --json
   ```

   Match the receiver's `verified <id>` to `result.items[].hookId` on the same form and destination with `signingState: "signed"`, `outcome: "delivered"` and a 2xx `statusCode`. If the test result is unknown, read history before any resend: a second send creates another event.
6. Remove only the membership you created with `endatix webhooks remove --form-id "$FORM_ID" --event-name submission_completed --destination-key "$KEY"`. Verify a fresh list is empty. Stop both processes and remove the disposable key file.
