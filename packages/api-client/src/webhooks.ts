import { formPath, type Page, type Paging } from "./resources.js";
import { ApiError, readJson, type transport } from "./transport.js";

export interface EventDescription {
  eventName: string;
  schema: Record<string, unknown>;
  sample: Record<string, unknown>;
}
export interface Subscription {
  eventName: string;
  destinationKey: string;
  isEnabled: boolean;
}
export interface Subscriptions { scope: "tenant" | "form"; items: Subscription[] }
export interface SubscriptionReceipt { scope: "tenant" | "form"; destinationKey: string; changed: boolean }
export interface TestReceipt { scope: "tenant" | "form"; destinationKey: string | null; outcome: string }
export interface Delivery {
  hookId: string;
  eventName: string;
  started: string;
  outcome: string;
  attempt: number;
  latencyMs: string;
  statusCode: number | null;
  signingState: string;
}

function destinationKey(value: string) {
  if (!/^[0-9a-f]{64}$/.test(value)) throw new TypeError("Expected a configured destination key.");
  return value;
}

function eventSegment(value: string) {
  if (!/^[a-z][a-z0-9_]+$/.test(value)) throw new TypeError("Expected a catalogue event name.");
  return value;
}

function owner(formId?: string) {
  return `${formId === undefined ? "tenant-settings" : formPath(formId)}/webhooks`;
}

function json(method: string, value: unknown) {
  return { method, headers: { "Content-Type": "application/json" }, body: JSON.stringify(value) };
}

type Call = <T>(path: string, options?: RequestInit) => Promise<T>;

function catalogue(call: Call) {
  async function list({ page = 1, pageSize = 100 }: Paging = {}) {
    const result = await call<Page<EventDescription>>(`webhooks/events?page=${page}&pageSize=${pageSize}`);
    if (!Array.isArray(result?.items) || !Number.isSafeInteger(result.totalPages) || result.totalPages < 0) {
      throw new ApiError(200, "invalid-response", "Invalid event catalogue.");
    }
    return result;
  }
  async function event(eventName: string) {
    for (let page = 1; ; page++) {
      const result = await list({ page });
      const match = result.items.find(item => item.eventName === eventName);
      if (match) return match;
      if (page >= result.totalPages) throw new ApiError(404, "not-found", "Unknown webhook event.");
    }
  }
  return { list, event };
}

export function webhookResources(request: ReturnType<typeof transport>) {
  const call: Call = async <T>(path: string, options?: RequestInit) => readJson<T>(await request(path, options));
  return { events: catalogue(call), webhooks: {
    list: (formId?: string) => call<Subscriptions>(`${owner(formId)}/subscriptions`),
    add: (formId: string | undefined, eventName: string, url: string) =>
      call<SubscriptionReceipt>(`${owner(formId)}/subscriptions`, json("POST", { eventName, url })),
    remove: (formId: string | undefined, eventName: string, key: string) =>
      call<SubscriptionReceipt>(`${owner(formId)}/subscriptions/${eventSegment(eventName)}/${destinationKey(key)}`, { method: "DELETE" }),
    test: (formId: string | undefined, eventName: string, key: string) =>
      call<TestReceipt>(`${owner(formId)}/test`, json("POST", { eventName, destinationKey: destinationKey(key) })),
    deliveries: (formId: string | undefined, key: string) =>
      call<{ items: Delivery[] }>(`${owner(formId)}/${destinationKey(key)}/deliveries`),
    enroll: (formId: string | undefined, key: string, signingKey: string) =>
      call<{ previousValidUntil: string | null }>(`${owner(formId)}/${destinationKey(key)}/signing`, json("PUT", { signingKey })),
  } };
}
