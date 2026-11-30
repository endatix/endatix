import { join } from "node:path";
import { ApiError, isReviewUuid, type DraftReview, type DraftReviewInput } from "@endatix/api-client";
import { CommandError } from "./command-error.js";
import { catalogueCommand, catalogueCommands } from "./catalogue-commands.js";
import { nativeReviewSession } from "./native-review-session.js";
import { options, required } from "./options.js";
import type { Fields } from "./resource-commands.js";
import { locked, readPrivate, writePrivate } from "./private-files.js";
import { candidate, strictJson } from "./review-json.js";
import { withHub } from "./session.js";

type Session = Awaited<ReturnType<typeof nativeReviewSession>>;
type Entry = { owner: Session["owner"]; formId: string; baseVersion: string; operationKey: string }
  & ({ input: DraftReviewInput; reviewId?: never } | { reviewId: string; input?: never });

export const reviewUsage = `endatix forms patch --form-id <id> --base-version <version> --operations <JSON> --idempotency-key <UUID> [--dry-run true|false] [--json]
  endatix forms review-status --form-id <id> --review-id <UUID> [--json]
  endatix forms review-resume --form-id <id> --idempotency-key <UUID> [--json]`;

function uuid(value: string | undefined, name: string) {
  if (!isReviewUuid(value)) throw new CommandError(`Supply a canonical nonempty UUID for --${name}.`);
  return value;
}

function number(value: string | undefined, name: string, positive: boolean) {
  if (!value || !/^(0|[1-9]\d{0,18})$/.test(value) || BigInt(value) > 9223372036854775807n || (positive && value === "0")) {
    throw new CommandError(`Invalid --${name}.`);
  }
  return value;
}

function display(review: DraftReview, hub: string) {
  const { status, ...fields } = review;
  if (status !== "pending") return JSON.stringify({ kind: status, ...fields });
  const url = new URL(hub);
  url.pathname = `${url.pathname.replace(/\/$/, "")}/forms/${review.formId}/draft-reviews/${review.reviewId}`;
  return JSON.stringify({ kind: "review_required", ...fields, reviewUrl: url.href });
}

async function entryAt(path: string): Promise<Entry | undefined> {
  try { return JSON.parse(await readPrivate(path)); }
  catch (error) {
    if ((error as NodeJS.ErrnoException).code === "ENOENT") return undefined;
    throw new CommandError("Cannot verify the private review journal.");
  }
}

async function submit(session: Session, entry: Entry, path: string) {
  if (entry.reviewId !== undefined) {
    const view = await session.client.drafts.reviews.get(entry.formId, uuid(entry.reviewId, "review-id"));
    if (view.baseVersion !== entry.baseVersion) throw new CommandError("The status does not match the recorded base Version.");
    return display(view, session.hub);
  }
  const { input, ...identity } = entry;
  if (input?.operationKey !== entry.operationKey || typeof input.operationsJson !== "string" || typeof input.jsonData !== "string") {
    throw new CommandError("Incomplete private review journal. No request sent.");
  }
  let review: DraftReview;
  try {
    review = await session.client.drafts.reviews.prepare(entry.formId, entry.baseVersion, input);
    await writePrivate(path, { ...identity, reviewId: review.reviewId });
  } catch (error) {
    if (error instanceof ApiError && error.status >= 400 && error.status < 500) throw error;
    throw new CommandError(`Prepare outcome unconfirmed. Use forms review-resume --form-id ${entry.formId} --idempotency-key ${entry.operationKey}.`);
  }
  return display(review, session.hub);
}

async function newEntry(session: Session, fields: Fields, key: string) {
  const formId = number(fields["form-id"], "form-id", true);
  const baseVersion = number(fields["base-version"], "base-version", false);
  const operationsJson = required(fields.operations, "operations");
  const head = await session.client.drafts.get(formId);
  if (head.version !== baseVersion) throw new CommandError("Stale base. No preparation submitted.");
  const input = { operationKey: key, operationsJson, jsonData: candidate(head.definition, operationsJson) };
  return { owner: session.owner, formId, baseVersion, operationKey: key, input };
}

async function journalCommand(session: Session, action: string, fields: Fields) {
  const formId = number(fields["form-id"], "form-id", true);
  const key = uuid(fields["idempotency-key"], "idempotency-key");
  const directory = join(session.directory, "draft-reviews");
  const path = join(directory, `${key}.json`);
  return locked(directory, async () => {
    const entry = await entryAt(path);
    if (action === "review-resume") {
      if (!entry || entry.formId !== formId || entry.operationKey !== key || JSON.stringify(entry.owner) !== JSON.stringify(session.owner)) {
        throw new CommandError("No matching review for this native login, form and key. No preparation submitted.");
      }
      return submit(session, entry, path);
    }
    if (entry !== undefined) throw new CommandError("Key already recorded. Use review-status or explicitly review-resume the original request.");
    const pending = await newEntry(session, fields, key);
    await writePrivate(path, pending);
    return submit(session, pending, path);
  });
}

function reviewOptions(action: string, argv: string[]) {
  const flags = action === "patch" ? ["base-version", "operations", "idempotency-key", "dry-run"]
    : action === "review-status" ? ["review-id"] : ["idempotency-key"];
  const names = argv.filter(arg => arg.startsWith("--")).map(arg => arg.split("=")[0]);
  if (names.length !== new Set(names).size) throw new CommandError("Duplicate draft review options.");
  const input = options(argv, ["form-id", ...flags]);
  const { fields } = input;
  if (fields["dry-run"] !== undefined && !["true", "false"].includes(fields["dry-run"])) {
    throw new CommandError("Use --dry-run true or false.");
  }
  return input;
}

export const reviewCommandNames = ["forms patch", "forms review-status", "forms review-resume"];

export async function reviewCommand(action: string, argv: string[], env: NodeJS.ProcessEnv) {
  const { fields, json } = reviewOptions(action, argv);
  if (fields["dry-run"] === "true") {
    const operations = required(fields.operations, "operations");
    strictJson(operations);
    const preview = catalogueCommands.find(spec => spec.name === "forms preview")!;
    return catalogueCommand(preview, ["--form-id", required(fields["form-id"], "form-id"), "--base-version",
      required(fields["base-version"], "base-version"), "--operations", operations, ...(json ? ["--json"] : [])], env);
  }
  const session = await nativeReviewSession(env);
  return withHub(session.hub, async () => {
    if (action !== "review-status") return journalCommand(session, action, fields);
    const formId = number(fields["form-id"], "form-id", true);
    const view = await session.client.drafts.reviews.get(formId, uuid(fields["review-id"], "review-id"));
    return display(view, session.hub);
  });
}
