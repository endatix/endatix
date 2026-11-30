import { apiBase, readJson, transport, type Credential } from "./transport.js";
import { draftReviews } from "./draft-reviews.js";
export { isReviewUuid, type DraftReview, type DraftReviewInput } from "./draft-reviews.js";
import { resources } from "./resources.js";
import { drafts } from "./drafts.js";
import { webhookResources } from "./webhooks.js";
export type { Delivery, EventDescription, Subscription, Subscriptions, SubscriptionReceipt, TestReceipt } from "./webhooks.js";
export type { DraftHead, DraftOperation, DraftReceipt, DraftRecovery, DraftSave } from "./drafts.js";
export type { DraftDiff } from "./draft-diff.js";
export type { CreateForm, ExportFormat, Form, FormChanges, FormDefinition, FormsQuery, Page, Paging, Submission } from "./resources.js";
export { apiBase, ApiError, forwarded, renewable, type Credential } from "./transport.js";

export interface CurrentUser {
  userId: string;
  tenantId: string;
  localUserId?: string | null;
  isAdmin: boolean;
  roles: string[];
  permissions: string[];
}

export function createClient(baseUrl: string, credential: Credential, send = fetch) {
  const request = transport(baseUrl, credential, send);
  return {
    ...resources(request),
    ...webhookResources(request),
    drafts: { ...drafts(request), reviews: draftReviews(request, apiBase(baseUrl)) },
    async me(): Promise<CurrentUser> {
      return readJson(await request("auth/me"));
    },
  };
}
