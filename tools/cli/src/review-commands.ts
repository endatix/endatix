import { join } from "node:path";
import { nativeReviewSpecs, nativeUsage } from "@endatix/agent-tools";
import { ApiError, isReviewUuid, type DraftReviewInput } from "@endatix/api-client";
import { CommandError } from "./command-error.js";
import { catalogueCommand, catalogueCommands } from "./catalogue-commands.js";
import { nativeReviewSession, type ReviewAccess } from "./native-review-session.js";
import { notifyResume, reviewOutput, UnconfirmedPrepare } from "./review-output.js";
import { options, required } from "./options.js";
import type { Fields } from "./resource-commands.js";
import { locked, readPrivate, writePrivate } from "./private-files.js";
import { candidate, strictJson } from "./review-json.js";
import { withHub } from "./session.js";

type Session = ReviewAccess & { json: boolean };
type Entry = { owner: Session["owner"]; formId: string; baseVersion: string; operationKey: string }
  & ({ input: DraftReviewInput; reviewId?: never } | { reviewId: string; input?: never });

export const reviewUsage = nativeReviewSpecs.map(nativeUsage).join("\n  ");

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
    return reviewOutput(view, session);
  }
  const { input, ...identity } = entry;
  if (input?.operationKey !== entry.operationKey || typeof input.operationsJson !== "string" || typeof input.jsonData !== "string") {
    throw new CommandError("Incomplete private review journal. No request sent.");
  }
  try {
    const { review, disposition } = await session.client.drafts.reviews.prepare(entry.formId, entry.baseVersion, input);
    await writePrivate(path, { ...identity, reviewId: review.reviewId });
    return reviewOutput(review, session, disposition);
  } catch (error) {
    if (error instanceof ApiError && error.status >= 400 && error.status < 500) throw error;
    throw new UnconfirmedPrepare(entry.formId, entry.operationKey);
  }
}

function journalFor(directory: string, fields: Fields) {
  const formId = number(fields["form-id"], "form-id", true);
  const key = uuid(fields["idempotency-key"], "idempotency-key");
  const dir = join(directory, "draft-reviews");
  return { formId, key, dir, path: join(dir, `${key}.json`) };
}
type Journal = ReturnType<typeof journalFor>;

function reusedKey(): never {
  throw new CommandError("Key already recorded. Use review-status or explicitly review-resume the original request.");
}

async function newEntry(session: ReviewAccess, fields: Fields, journal: Journal) {
  if (await locked(journal.dir, () => entryAt(journal.path)) !== undefined) reusedKey();
  const { formId, key } = journal;
  const baseVersion = number(fields["base-version"], "base-version", false);
  const operationsJson = required(fields.operations, "operations");
  const head = await session.client.drafts.get(formId);
  if (head.version !== baseVersion) throw new CommandError("Stale base. No preparation submitted.");
  const input = { operationKey: key, operationsJson, jsonData: candidate(head.definition, operationsJson) };
  return { owner: session.owner, formId, baseVersion, operationKey: key, input };
}

async function journalCommand(session: Session, journal: Journal, pending?: Entry) {
  const { formId, key, dir, path } = journal;
  return locked(dir, async () => {
    const entry = await entryAt(path);
    if (!pending) {
      if (!entry || entry.formId !== formId || entry.operationKey !== key || JSON.stringify(entry.owner) !== JSON.stringify(session.owner)) {
        throw new CommandError("No matching review for this native login, form and key. No preparation submitted.");
      }
      if (entry.reviewId === undefined) notifyResume(session.json);
      return submit(session, entry, path);
    }
    if (entry !== undefined) reusedKey();
    await writePrivate(path, pending);
    return submit(session, pending, path);
  });
}

function reviewOptions(action: string, argv: string[]) {
  const flags = nativeReviewSpecs.find(spec => spec.command[1] === action)!.flags.map(f => f.property).filter(name => name !== "json");
  const names = argv.filter(arg => arg.startsWith("--")).map(arg => arg.split("=")[0]);
  if (names.length !== new Set(names).size) throw new CommandError("Duplicate draft review options.");
  const input = options(argv, flags);
  const { fields } = input;
  if (fields["dry-run"] !== undefined && !["true", "false"].includes(fields["dry-run"])) {
    throw new CommandError("Use --dry-run true or false.");
  }
  return input;
}

export const reviewCommandNames = nativeReviewSpecs.map(spec => spec.command.join(" "));

function previewPatch(input: ReturnType<typeof reviewOptions>, env: NodeJS.ProcessEnv) {
  const { fields, json } = input;
  const operations = required(fields.operations, "operations");
  strictJson(operations);
  const preview = catalogueCommands.find(spec => spec.name === "forms preview")!;
  return catalogueCommand(preview, ["--form-id", required(fields["form-id"], "form-id"), "--base-version",
    required(fields["base-version"], "base-version"), "--operations", operations, ...(json ? ["--json"] : [])], env);
}

export async function reviewCommand(action: string, argv: string[], env: NodeJS.ProcessEnv) {
  const input = reviewOptions(action, argv);
  const { fields, json } = input;
  if (fields["dry-run"] === "true") return previewPatch(input, env);
  const session = await nativeReviewSession(env);
  return withHub(session.hub, async () => {
    if (action !== "review-status") {
      const journal = journalFor(session.directory, fields);
      const pending = action === "patch" ? await newEntry(session, fields, journal) : undefined;
      // The preflight journal read has released its lock. Now take profile → journal through POST and acknowledgement.
      return session.withOriginalLogin(current => journalCommand({ ...current, json: json === true }, journal, pending));
    }
    const formId = number(fields["form-id"], "form-id", true);
    const view = await session.client.drafts.reviews.get(formId, uuid(fields["review-id"], "review-id"));
    return reviewOutput(view, { hub: session.hub, json: json === true });
  });
}
