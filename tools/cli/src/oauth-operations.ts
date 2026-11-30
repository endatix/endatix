// Only routes supported by both the resource server and an existing client operation.
const operations = [
  { scope: "forms:read", method: "GET", path: /^forms\/[1-9]\d*\/draft$/, names: ["get_form", "lint_form", "preview_form_draft"] },
  { scope: "forms:read", method: "GET", path: /^forms\/[1-9]\d*\/draft\/diff\?against=published$/, names: ["diff_form_draft"] },
  { scope: "submissions:read", method: "GET", path: /^forms\/[1-9]\d*\/submissions(?:\?page=\d+(?:&pageSize=\d+)?|\?pageSize=\d+)?$/, names: ["list_submissions"] },
  { scope: "submissions:read", method: "GET", path: /^forms\/[1-9]\d*\/submissions\/stats$/, names: ["submission_stats"] },
  { scope: "webhooks:read", method: "GET", path: /^webhooks\/events\?page=\d+&pageSize=\d+$/, names: ["list_webhook_events", "get_webhook_event_schema", "get_webhook_event_sample"] },
  { scope: "webhooks:read", method: "GET", path: /^(?:forms\/[1-9]\d*|tenant-settings)\/webhooks\/subscriptions$/, names: ["list_form_webhooks", "list_tenant_webhooks"] },
  { scope: "webhooks:read", method: "GET", path: /^(?:forms\/[1-9]\d*|tenant-settings)\/webhooks\/[a-f0-9]{64}\/deliveries$/, names: ["list_form_webhook_deliveries", "list_tenant_webhook_deliveries"] },
  { scope: "webhooks:test", method: "POST", path: /^(?:forms\/[1-9]\d*|tenant-settings)\/webhooks\/test$/, names: ["test_form_webhook", "test_tenant_webhook"] },
  { scope: "webhooks:manage", method: "POST", path: /^(?:forms\/[1-9]\d*|tenant-settings)\/webhooks\/subscriptions$/, names: ["add"] },
  { scope: "webhooks:manage", method: "DELETE", path: /^(?:forms\/[1-9]\d*|tenant-settings)\/webhooks\/subscriptions\/[a-z][a-z0-9_]*\/[a-f0-9]{64}$/, names: ["remove"] },
];

export function operationScope(method: string, path: string) {
  return operations.find(operation => operation.method === method && operation.path.test(path))?.scope;
}

export function permitsOperation(scopes: ReadonlySet<string>, name: string) {
  return operations.some(operation => scopes.has(operation.scope) && operation.names.includes(name));
}
