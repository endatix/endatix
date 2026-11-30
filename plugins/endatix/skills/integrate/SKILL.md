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

Use a fresh CLI profile outside the app. Before any CLI request, unset `ENDATIX_TOKEN`, `ENDATIX_PROFILE` and `ENDATIX_HUB_URL`. Set `ENDATIX_CONFIG_DIR` to a new absolute path under your user-owned home directory and sign in to a disposable local API that permits private webhook targets. Let the CLI create this directory so new files inherit its owner-only permissions on Windows. Use only a fresh form with its own empty `webHookSettings: {"Events": {}}`; have its ID in `FORM_ID`. The API must be able to reach the listener's loopback address. Cloud cannot reach it.

1. Inspect `endatix events list`, `endatix events schema --event-name submission_completed` and `endatix events sample --event-name submission_completed`. The sample is synthetic; only a configured test produces a signed delivery receipt.
2. Run `node <skill-directory>/assets/create-key.mjs` ([generator](assets/create-key.mjs)); it prints only the path of a new private key file. Set the receiver's `WEBHOOK_KEY_FILE` environment variable to that path. In the commands below, substitute paths, IDs and URLs as single arguments using your shell's quoting.

   For Node, copy [receiver.mjs](assets/receiver.mjs) into the sample and run `node receiver.mjs`. For ASP.NET Core, create an empty .NET 10 web app (`dotnet new web --framework net10.0` in an empty directory), use [Program.cs](assets/Program.cs) as its entry point, and run `dotnet run --no-launch-profile`. In an existing app, adapt the endpoint without overwriting existing handlers.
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
7. Keep `ENDATIX_CONFIG_DIR` set to the exact directory you created for this exercise. Run `endatix auth switch` without an argument to list profiles. Run `endatix auth logout` only if the active profile (`*`) is the one you created for this exercise; never sign out a pre-existing profile. Wait for `Server acknowledged logout; local profile removed` before discarding the exercise directory. If logout is unconfirmed, keep the directory and report that result.
