type TokenSource = () => string | Promise<string>;
export type Credential =
  | { kind: "forwarded"; getToken: TokenSource }
  | { kind: "renewable"; getToken: TokenSource; refresh: TokenSource };

type Renewable = Extract<Credential, { kind: "renewable" }>;
const recoveries = new WeakMap<Renewable, { rejected: string; token: Promise<string> }>();

function retryToken(credential: Renewable, rejected: string): Promise<string> {
  const pending = recoveries.get(credential);
  if (pending?.rejected === rejected) return pending.token;
  if (pending) return pending.token.then(() => retryToken(credential, rejected));
  const replacement = Promise.resolve().then(async () => {
    const current = await credential.getToken();
    return current === rejected ? credential.refresh() : current;
  }).finally(() => recoveries.delete(credential));
  recoveries.set(credential, { rejected, token: replacement });
  return replacement;
}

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

function isLoopback(hostname: string) {
  return hostname === "localhost" || hostname === "localhost." || hostname === "[::1]"
    || /^127(?:\.\d{1,3}){3}$/.test(hostname);
}

export function apiBase(value: string) {
  const base = new URL(value);
  if (base.protocol !== "https:" && !(base.protocol === "http:" && isLoopback(base.hostname))) {
    throw new TypeError("Expected HTTPS or a loopback HTTP API base URL.");
  }
  if (base.username || base.password || base.search || base.hash) {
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
    const sentToken = await credential.getToken();
    const response = await attempt(sentToken);
    const isRead = (options.method ?? "GET") === "GET";
    if (response.status !== 401 || !isRead || credential.kind !== "renewable") return response;
    await response.body?.cancel();
    return attempt(await retryToken(credential, sentToken));
  };
}

export class ApiError extends Error {
  get recovery(): "sign-in-required" | undefined {
    return this.status === 401 ? "sign-in-required" : undefined;
  }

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
