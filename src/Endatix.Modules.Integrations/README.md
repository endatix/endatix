# Endatix.Modules.Integrations

Manage individual webhook destinations for a tenant or a form. The module owns the
`integrations` schema and its PostgreSQL and SQL Server migrations.

`EndatixBuilder.UseDefaults()` registers persistence and webhook processing. A new
database created by a Jobs-enabled host starts with signed delivery. Existing
installations keep the legacy sender until the [offline handoff](https://docs.endatix.com/docs/guides/upgrading#switch-an-existing-installation-to-signed-webhook-delivery).
The endpoint API is enabled by default after handoff; explicitly enabling
`Endatix:FeatureFlags:IntegrationsModule` exposes its preview on an unmarked store.

See the [webhook guide](https://docs.endatix.com/docs/guides/webhooks) for routes,
permissions and migration behavior.
