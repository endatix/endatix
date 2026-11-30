import { ApiError, createClient, forwarded, type CurrentUser } from "@endatix/api-client";
import { credentialFields } from "./credential-fields.js";
import { CommandError } from "./command-error.js";
import { resolveSession, verifyIdentity } from "./session.js";
import { isNativeProfile } from "./profiles.js";
import { permitsOperation } from "./oauth-operations.js";

export type Session = Awaited<ReturnType<typeof resolveSession>>;
export class RenewalRejected extends CommandError {}

// Claims can only narrow a grant. The bound API authenticates the actual bearer.
function tokenClaims(token: string): Record<string, unknown> | undefined {
  try {
    const parts = token.split(".");
    if (parts.length !== 3 || !parts.every(part => /^[A-Za-z0-9_-]+$/.test(part))) return;
    const payload = Buffer.from(parts[1], "base64url");
    if (payload.toString("base64url") !== parts[1]) return;
    return credentialFields(new TextDecoder("utf-8", { fatal: true }).decode(payload));
  } catch {
    return;
  }
}

function scopeCeiling(token: string, session: Session): Set<string> | undefined {
  const claims = tokenClaims(token);
  if (!claims) return new Set();
  // Forwarded credentials never inherit the selected login's provenance.
  const login = session.backend === "environment" ? undefined : session.profile;
  if (login && claims.iss !== login.issuer) return new Set();
  const fields = ["scope", "scp"].filter(key => Object.hasOwn(claims, key));
  if (isNativeProfile(login) && !fields.length) return undefined;
  const value = fields.length === 1 && claims[fields[0]];
  if (typeof value !== "string" || !/^[\x21\x23-\x5B\x5D-\x7E]+(?: [\x21\x23-\x5B\x5D-\x7E]+)*$/.test(value)) return new Set();
  return new Set(value.split(" "));
}

function confirmed(me: CurrentUser) {
  const identifier = (value: unknown) => typeof value === "string" && !!value.trim() && value.trim() === value;
  return identifier(me?.userId) && me.userId !== "anonymous" && identifier(me.tenantId) && /^[1-9]\d*$/.test(me.tenantId)
    && Array.isArray(me.permissions) && me.permissions.every(identifier);
}

async function checked(session: Session, token: string) {
  const client = session.oauth ? session.oauth.client(forwarded(token)) : createClient(session.api, forwarded(token));
  const me = await client.me();
  if (!confirmed(me)) throw new ApiError(200, "invalid-response", "Invalid account or permissions.");
  if (session.backend !== "environment" && session.profile) verifyIdentity(session.profile, me);
  const scopes = session.oauth ? new Set(await session.oauth.scopes(token)) : scopeCeiling(token, session);
  return { client, isAdmin: me.isAdmin === true, permissions: new Set(me.permissions), scopes, delegated: !!session.oauth };
}

async function renew(credential: { refresh(): string | Promise<string> }) {
  try {
    return await credential.refresh();
  } catch (error) {
    if (error instanceof ApiError && error.status === 400) throw new RenewalRejected("The API rejected the stored refresh credential.");
    throw error;
  }
}

export async function ownerAccess(session: Session) {
  // A refresh during auth/me starts the entire check again. The resource read
  // uses the resulting fixed bearer and cannot independently refresh or switch.
  const credential = session.credential();
  const token = await credential.getToken();
  try {
    return await checked(session, token);
  } catch (error) {
    if (!(error instanceof ApiError && error.status === 401 && credential.kind === "renewable")) throw error;
    return checked(session, await renew(credential));
  }
}

export function denial(access: Awaited<ReturnType<typeof ownerAccess>>, tool: {
  definition: { name: string; _meta: { "endatix.com/scopes": readonly string[] } }; permission: string;
}) {
  const needed = tool.definition._meta["endatix.com/scopes"];
  if (access.delegated && !permitsOperation(access.scopes!, tool.definition.name)) return "insufficient_scope";
  if (access.scopes && !needed.every(scope => access.scopes!.has(scope))) return "insufficient_scope";
  if (!access.isAdmin && !access.permissions.has(tool.permission)) return "permission_denied";
  if (access.delegated && !access.isAdmin && !access.permissions.has("access.apps.api")) return "permission_denied";
}

export class OwnerDenied extends Error {
  constructor(readonly code: "insufficient_scope" | "permission_denied") {
    super("This tool is unavailable for the current credential.");
  }
}

export async function authorizedClient(session: Session, tool: Parameters<typeof denial>[1]) {
  const access = await ownerAccess(session);
  const refused = denial(access, tool);
  if (refused) throw new OwnerDenied(refused);
  return access.client;
}
