import { ApiError, readJson } from "./transport.js";

export interface Page<T> {
  items: T[];
  page: number;
  pageSize: number;
  totalPages: number;
  totalRecords: number;
}

export interface Paging {
  page?: number;
  pageSize?: number;
}

export interface Form {
  id: string;
  name: string;
  description?: string | null;
  isEnabled: boolean;
  isPublic: boolean;
  activeDefinitionId?: string | null;
}

export interface FormDefinition {
  id: string;
  formId: string;
  isDraft: boolean;
  jsonData: string;
}

export interface Submission {
  id: string;
  formId: string;
  formDefinitionId: string;
  jsonData: string;
  isComplete: boolean;
  status: string;
}

export function decimal(value: string): string {
  if (typeof value !== "string" || !/^(0|[1-9]\d{0,18})$/.test(value) || BigInt(value) > 9223372036854775807n) {
    throw new TypeError("Expected a decimal 64-bit integer string.");
  }
  return value;
}

export function formPath(id: string) {
  return `forms/${decimal(id)}`;
}

export interface FormsQuery extends Paging {
  search?: string;
}

function query(options: FormsQuery) {
  const params = new URLSearchParams();
  if (options.page !== undefined) params.set("page", String(options.page));
  if (options.pageSize !== undefined) params.set("pageSize", String(options.pageSize));
  if (options.search !== undefined) params.set("search", options.search);
  return params.size ? `?${params}` : "";
}

export interface FormChanges {
  name?: string;
  description?: string;
  isEnabled?: boolean;
}

export interface CreateForm extends FormChanges {
  name: string;
  isEnabled: boolean;
  formDefinitionSchema: Record<string, unknown>;
}

export type ExportFormat = "csv" | "json" | "xlsx";
const mediaTypes: Record<ExportFormat, string> = {
  csv: "text/csv", json: "application/json",
  xlsx: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
};

function jsonBody(method: string, value: unknown): RequestInit {
  return { method, headers: { "Content-Type": "application/json" }, body: JSON.stringify(value) };
}

async function attachment(response: Response, format: ExportFormat) {
  if (!response.ok) throw await ApiError.from(response);
  const type = response.headers.get("Content-Type")?.split(";")[0].trim().toLowerCase();
  const disposition = response.headers.get("Content-Disposition")?.split(";")[0].trim().toLowerCase();
  if (response.status !== 200 || !response.body || type !== mediaTypes[format] || disposition !== "attachment") {
    await response.body?.cancel();
    throw new ApiError(response.status, "invalid-response", "Expected a submission export attachment.");
  }
  return response.body;
}

type Request = (path: string, options?: RequestInit) => Promise<Response>;

function formWrites(request: Request) {
  return {
    create: async (input: CreateForm) => readJson<Form>(await request("forms", jsonBody("POST", input))),
    update: async (id: string, changes: FormChanges) => readJson<Form>(await request(formPath(id), jsonBody("PATCH", changes))),
  };
}

function submissionReads(request: Request) {
  return {
    stats: async (formId: string) => {
      const stats = await readJson<{ total: number; complete: number; incomplete: number }>(
        await request(`${formPath(formId)}/submissions/stats`));
      const counts = [stats?.total, stats?.complete, stats?.incomplete];
      if (!counts.every(n => Number.isSafeInteger(n) && n >= 0) || stats.complete + stats.incomplete !== stats.total) {
        throw new ApiError(200, "invalid-response", "Expected consistent submission counts.");
      }
      return { formId, total: stats.total, complete: stats.complete, incomplete: stats.incomplete };
    },
    get: async (formId: string, id: string) =>
      readJson<Submission>(await request(`${formPath(formId)}/submissions/${decimal(id)}`)),
    export: async (formId: string, format: ExportFormat) =>
      attachment(await request(`${formPath(formId)}/submissions/export`, jsonBody("POST", { exportFormat: format })), format),
  };
}

export function resources(request: Request) {
  async function list<T>(path: string, options: FormsQuery) {
    const response = await request(path + query(options));
    const page = await readJson<Page<T>>(response);
    if (!Array.isArray(page?.items) || ![page.page, page.pageSize, page.totalPages, page.totalRecords].every(Number.isInteger)) {
      throw new ApiError(response.status, "invalid-response", "Expected a paged list.");
    }
    return page;
  }
  return {
    forms: { ...formWrites(request), list: (options: FormsQuery = {}) => list<Form>("forms", options) },
    definitions: { list: (formId: string, options: Paging = {}) => list<FormDefinition>(`${formPath(formId)}/definitions`, options) },
    submissions: { ...submissionReads(request),
      list: (formId: string, options: Paging = {}) => list<Submission>(`${formPath(formId)}/submissions`, options) },
  };
}
