type TokenSource = () => string | Promise<string>;
export type Credential =
  | { kind: "forwarded"; getToken: TokenSource }
  | { kind: "renewable"; getToken: TokenSource; refresh: TokenSource };

export function forwarded(bearer: string): Credential {
  return { kind: "forwarded", getToken: () => bearer };
}

export function renewable(getToken: TokenSource, refresh: TokenSource): Credential {
  let pending: Promise<string> | undefined;
  return {
    kind: "renewable", getToken,
    refresh() {
      pending ??= Promise.resolve().then(refresh).finally(() => { pending = undefined; });
      return pending;
    },
  };
}

function apiBase(value: string) {
  const base = new URL(value);
  if (!["https:", "http:"].includes(base.protocol) || base.username || base.password || base.search || base.hash) {
    throw new TypeError("Expected an HTTP API base URL without credentials, query or fragment.");
  }
  base.pathname = base.pathname === "/" ? "/api/" : base.pathname.replace(/\/?$/, "/");
  return base;
}

export function transport(baseUrl: string, credential: Credential, send: typeof fetch) {
  const base = apiBase(baseUrl);
  return async (path: string, options: RequestInit = {}) => {
    const url = new URL(path, base);
    if (url.origin !== base.origin) throw new TypeError("Invalid API origin.");
    const headers = new Headers(options.headers);
    const attempt = (token: string) => {
      headers.set("Authorization", `Bearer ${token}`);
      return send(url, { ...options, headers, redirect: "error", credentials: "omit" });
    };
    const response = await attempt(await credential.getToken());
    const isRead = (options.method ?? "GET") === "GET";
    if (response.status !== 401 || !isRead || credential.kind !== "renewable") return response;
    await response.body?.cancel();
    return attempt(await credential.refresh());
  };
}

export class ApiError extends Error {
  constructor(readonly status: number, readonly code: string, detail: string) {
    super(detail);
    this.name = "ApiError";
  }

  static async from(response: Response) {
    const problem = await response.json().catch(() => null);
    const code = response.status === 401 ? "sign-in-required" : "http-error";
    return new ApiError(response.status, problem?.errorCode ?? code,
      problem?.detail ?? `API request failed (HTTP ${response.status}).`);
  }
}

export async function readJson<T>(response: Response): Promise<T> {
  if (!response.ok) throw await ApiError.from(response);
  return decodeJson(response);
}

export async function decodeJson<T>(response: Response): Promise<T> {
  try {
    return await response.json();
  } catch {
    throw new ApiError(response.status, "invalid-response", "Expected a complete JSON response.");
  }
}
