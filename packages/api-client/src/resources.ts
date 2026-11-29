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

export function resources(request: (path: string) => Promise<Response>) {
  async function list<T>(path: string, options: FormsQuery) {
    const response = await request(path + query(options));
    const page = await readJson<Page<T>>(response);
    if (!Array.isArray(page?.items) || ![page.page, page.pageSize, page.totalPages, page.totalRecords].every(Number.isInteger)) {
      throw new ApiError(response.status, "invalid-response", "Expected a paged list.");
    }
    return page;
  }
  return {
    forms: { list: (options: FormsQuery = {}) => list<Form>("forms", options) },
    definitions: { list: (formId: string, options: Paging = {}) => list<FormDefinition>(`${formPath(formId)}/definitions`, options) },
    submissions: { list: (formId: string, options: Paging = {}) => list<Submission>(`${formPath(formId)}/submissions`, options) },
  };
}
