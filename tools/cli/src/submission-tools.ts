import { formId, object, readFailure } from "@endatix/agent-tools";
import { ApiError, type Submission } from "@endatix/api-client";
import { Type as T, type Static } from "@sinclair/typebox";
import type { Client } from "./resource-commands.js";

const id = T.String({ pattern: formId.pattern });
const paging = { page: T.Optional(T.Integer({ minimum: 1 })), pageSize: T.Optional(T.Integer({ minimum: 1, maximum: 100 })) };
const summary = { id, formId, formDefinitionId: id, isComplete: T.Boolean(), status: T.String() };
const list = object({ formId, ...paging });
const get = object({ formId, submissionId: id });
const page = object({ items: T.Array(object(summary)), page: T.Integer(), pageSize: T.Integer(),
  totalPages: T.Integer(), totalRecords: T.Integer() });

function metadata({ id, formId, formDefinitionId, isComplete, status }: Submission) {
  return { id, formId, formDefinitionId, isComplete, status };
}

export const submissionsList = {
  name: "list_submissions", description: "Browse submission IDs and completion status for a form without returning answers.",
  inputSchema: list, outputSchema: object({ result: T.Union([page, readFailure]) }),
  async run(client: Client, { formId, ...paging }: Static<typeof list>) {
    const { items, page, pageSize, totalPages, totalRecords } = await client.submissions.list(formId, paging);
    if (!items.every(record => record?.formId === formId)) throw new ApiError(200, "invalid-response", "Unexpected submission form.");
    return { items: items.map(metadata), page, pageSize, totalPages, totalRecords };
  },
};

export const submissionGet = {
  name: "get_submission", description: "Read one submission's answers and status by form and submission ID.",
  inputSchema: get, outputSchema: object({ result: T.Union([object({ ...summary, jsonData: T.String() }), readFailure]) }),
  async run(client: Client, { formId, submissionId }: Static<typeof get>) {
    const record = await client.submissions.get(formId, submissionId);
    if (record?.formId !== formId || record.id !== submissionId) throw new ApiError(200, "invalid-response", "Unexpected submission.");
    return { ...metadata(record), jsonData: record.jsonData };
  },
};
