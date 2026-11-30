# Endatix.Modules.Integrations

Manage individual webhook destinations for a tenant or a form. The module owns the
`integrations` schema and its PostgreSQL and SQL Server migrations.

`EndatixBuilder.UseDefaults()` registers persistence. Set
`Endatix:FeatureFlags:IntegrationsModule` to `true` to enable the management API.
During the upgrade, existing senders continue to use tenant and form settings.

See the [webhook guide](https://docs.endatix.com/docs/guides/webhooks) for routes,
permissions and migration behavior.
