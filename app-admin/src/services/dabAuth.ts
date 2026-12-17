// Self-contained browser OAuth client for a Data API Builder (DAB) resource token.
//
// Talks to the api-mcp authorization server with Authorization Code + PKCE (S256)
// and no client secret, requesting the RFC 8707 resource `{api-mcp}/dab`. DAB
// validates that audience and rejects tokens issued for any other resource.
//
// Security posture (demo):
//  - The authorization server re-authenticates the AdventureWorks user
//    server-side (api-mcp `/login`); this client never handles the password.
//  - PKCE verifier + state live in sessionStorage only for the redirect
//    round-trip and are removed as soon as the code is exchanged.
//  - Silent sign-in: when the employee signs in to the admin app, `startSilentSignIn`
//    also signs them in to api-mcp and runs this flow. api-mcp skips the consent page
//    for first-party AdventureWorks clients, so the user sees nothing but a brief
//    redirect. `offline_access` yields a refresh token so the short-lived (~10 min)
//    access token is renewed in the background for the rest of the session.
//  - Tokens are kept in localStorage; each tab is bound to a session generation
//    and cannot adopt another tab's later sign-in. Logout or user switch clears
//    the prior generation. Web Locks serialize single-use refresh tokens.
import { getApiMcpUrl } from "@/lib/utils";

const CLIENT_ID = "adventureworks-admin";
const PKCE_KEY = "dab_oauth_pkce";
const TOKEN_KEY = "dab_oauth_token";
const MCP_TOKEN_KEY = "mcp_oauth_token";
const FUNCTIONS_TOKEN_KEY = "fn_oauth_token";
const GENERATION_KEY = "dab_oauth_generation";
const TAB_GENERATION_KEY = "dab_oauth_tab_generation";

export function getAuthorizationGeneration(): string | null {
  return localStorage.getItem(GENERATION_KEY);
}

export function getTabAuthorizationGeneration(): string | null {
  const bound = sessionStorage.getItem(TAB_GENERATION_KEY);
  if (bound !== null) {
    const generation: unknown = JSON.parse(bound);
    if (typeof generation === "string") return generation;
    if (generation === null) return null;
    throw new Error("Invalid tab authorization generation.");
  }
  let generation = getAuthorizationGeneration();
  const pending = sessionStorage.getItem(PKCE_KEY);
  if (pending !== null) {
    try {
      const pkce: unknown = JSON.parse(pending);
      if (!pkce || typeof pkce !== "object") {
        generation = "";
      } else {
        const value = "generation" in pkce ? pkce.generation : null;
        generation = typeof value === "string" ? value : value === null ? null : "";
      }
    } catch (error) {
      if (!(error instanceof SyntaxError)) throw error;
      generation = "";
    }
  }
  sessionStorage.setItem(TAB_GENERATION_KEY, JSON.stringify(generation));
  return generation;
}

export function authorizationStorageKey(key: string, generation: string | null): string {
  return generation === null ? key : `${key}:${generation}`;
}

function revokedKey(generation: string | null): string {
  return `${GENERATION_KEY}:revoked:${generation ?? "legacy"}`;
}

export function isAuthorizationGenerationCurrent(generation: string | null): boolean {
  const marker = localStorage.getItem(revokedKey(generation));
  return getAuthorizationGeneration() === generation && (marker === null || marker === "0");
}

export function isTabAuthorizationGenerationCurrent(generation: string | null): boolean {
  return getTabAuthorizationGeneration() === generation && isAuthorizationGenerationCurrent(generation);
}

// Revocation markers outlive tokens so a late write from another tab remains invalid.
function writeToken(key: string, value: string, generation: string | null): boolean {
  if (!isTabAuthorizationGenerationCurrent(generation)) return false;
  const scoped = authorizationStorageKey(key, generation);
  localStorage.setItem(scoped, value);
  if (isTabAuthorizationGenerationCurrent(generation)) return true;
  localStorage.removeItem(scoped);
  return false;
}

function invalidateAuthorization(generation: string | null): void {
  const keys = [TOKEN_KEY, MCP_TOKEN_KEY, FUNCTIONS_TOKEN_KEY];
  try {
    localStorage.setItem(revokedKey(generation), "1");
  } catch (error) {
    for (const key of keys) localStorage.removeItem(authorizationStorageKey(key, generation));
    if (!(error instanceof DOMException) || error.name !== "QuotaExceededError") throw error;
    localStorage.setItem(revokedKey(generation), "1");
  }
  for (const key of keys) localStorage.removeItem(authorizationStorageKey(key, generation));
}

// Scopes the admin client may request for DAB access. The authorization server
// intersects these with the signed-in employee's seeded role-derived scopes, so
// requesting the full set simply yields whatever the role actually grants. DAB
// authorizes by ROLE (X-MS-API-ROLE vs the `roles` claim), not by scope, but at
// least one granted scope is required for the server to issue a token at all.
export const DAB_ADMIN_REQUESTED_SCOPES = [
  "offline_access",
  "mcp.access",
  "realtime.connect",
  "products.read",
  "sales.read",
  "customers.read",
  "customers.write",
  "inventory.read",
  "orders.read",
  "orders.write",
  "manufacturing.read",
  "manufacturing.write",
  "admin.read",
  "admin.write",
  "mcp.admin",
  "monitoring.read",
  "monitoring.write",
  "finance.read",
  "finance.write",
  "people.read",
  "people.write",
  "people.pay.read",
  "people.pay.write",
  "executive.read",
  "executive.write",
  "executive.approve",
  "organization.memory.read",
  "organization.memory.manage",
  "collaboration.read",
  "collaboration.diagnostics",
];

export interface DabTokenClaims {
  iss?: string;
  sub?: string;
  aud?: string | string[];
  iat?: number;
  exp?: number;
  scope?: string;
  scp?: string | string[];
  category?: string;
  app?: string;
  role?: string;
  roles?: string | string[];
  name?: string;
  /** Display-only employee job title from HumanResources.Employee. */
  job_title?: string;
  [key: string]: unknown;
}

interface StoredToken {
  accessToken: string;
  expiresAt: number; // epoch seconds
  scope: string;
  refreshToken?: string;
}

/** Fired on `window` when the DAB session can no longer be renewed (sign in again). */
export const DAB_SESSION_LOST_EVENT = "dab-session-lost";

/** Renew the access token this many seconds before it expires. */
const REFRESH_SKEW_SECONDS = 60;

/** OAuth authorization-server base URL (api-mcp origin, without the /mcp path). */
export function getOAuthBaseUrl(): string {
  const mcp = getApiMcpUrl();
  if (!mcp) return "";
  return mcp.replace(/\/mcp\/?$/i, "").replace(/\/$/, "");
}

/**
 * Canonical DAB resource indicator (RFC 8707). Derived from the api-mcp URL so
 * it always equals the authorization server's `{PublicBaseUrl}/dab` and DAB's
 * configured `DAB_JWT_AUDIENCE` — never a hard-coded hostname.
 */
export function getDabResourceIdentifier(): string {
  const mcp = getApiMcpUrl();
  if (!mcp) return "";
  try {
    return new URL("/dab", mcp).toString().replace(/\/$/, "");
  } catch {
    return "";
  }
}

function redirectUri(): string {
  return `${window.location.origin}/oauth/callback`;
}

function base64UrlEncode(bytes: Uint8Array): string {
  let binary = "";
  bytes.forEach((b) => (binary += String.fromCharCode(b)));
  return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

function randomUrlSafe(byteLength: number): string {
  const bytes = new Uint8Array(byteLength);
  crypto.getRandomValues(bytes);
  return base64UrlEncode(bytes);
}

async function s256Challenge(verifier: string): Promise<string> {
  const digest = await crypto.subtle.digest(
    "SHA-256",
    new TextEncoder().encode(verifier),
  );
  return base64UrlEncode(new Uint8Array(digest));
}

/** Decode a JWT payload for display / role selection only. Performs NO signature
 * validation (enforcement is entirely server-side at DAB). */
export function decodeTokenClaims(token: string): DabTokenClaims | null {
  try {
    const payload = token.split(".")[1];
    if (!payload) return null;
    const binary = atob(payload.replace(/-/g, "+").replace(/_/g, "/"));
    // JWT payloads are UTF-8; atob alone would mangle names such as "Sánchez".
    const json = decodeURIComponent(
      Array.from(binary, (c) => `%${c.charCodeAt(0).toString(16).padStart(2, "0")}`).join(""),
    );
    return JSON.parse(json) as DabTokenClaims;
  } catch {
    return null;
  }
}

/** True when a DAB PKCE flow is currently pending (redirect round-trip in progress). */
export function hasPendingAuthorization(): boolean {
  return sessionStorage.getItem(PKCE_KEY) !== null;
}

/** Builds the `/authorize` URL and stores the PKCE verifier/state for the callback. */
async function buildAuthorizeUrl(returnTo: string, generation: string, loginHint?: string): Promise<string> {
  const base = getOAuthBaseUrl();
  if (!base) {
    throw new Error("DAB authorization server URL is not configured.");
  }

  const verifier = randomUrlSafe(64);
  const state = randomUrlSafe(24);
  const challenge = await s256Challenge(verifier);

  if (!isAuthorizationGenerationCurrent(generation)) throw new Error("Sign-in was superseded.");
  sessionStorage.setItem(
    PKCE_KEY,
    JSON.stringify({ verifier, state, returnTo, generation }),
  );

  const params = new URLSearchParams({
    response_type: "code",
    client_id: CLIENT_ID,
    redirect_uri: redirectUri(),
    scope: DAB_ADMIN_REQUESTED_SCOPES.join(" "),
    state,
    code_challenge: challenge,
    code_challenge_method: "S256",
  });

  const resource = getDabResourceIdentifier();
  if (resource) params.set("resource", resource);
  if (loginHint) params.set("login_hint", loginHint);

  return `${base}/authorize?${params.toString()}`;
}

/**
 * Signs the employee in to the api-mcp authorization server with the credentials they
 * just entered in the admin app, then continues straight into the DAB Authorization
 * Code + PKCE flow. Because the admin app is a trusted first-party client, api-mcp
 * issues the code without a consent page and redirects back to `/oauth/callback`,
 * which exchanges it and returns the user to `returnTo`.
 *
 * Implemented as a top-level form POST (not fetch) so the api-mcp session cookie is
 * first-party for the following `/authorize` navigation. The password is sent only to
 * api-mcp's own `/login` endpoint over HTTPS and is never stored.
 */
export async function startSilentSignIn(
  username: string,
  password: string,
  returnTo = "/",
): Promise<void> {
  const base = getOAuthBaseUrl();
  if (!base) {
    throw new Error("DAB authorization server URL is not configured.");
  }

  const generation = randomUrlSafe(24);
  invalidateAuthorization(getAuthorizationGeneration());
  sessionStorage.setItem(TAB_GENERATION_KEY, JSON.stringify(generation));
  localStorage.setItem(revokedKey(generation), "0");
  localStorage.setItem(GENERATION_KEY, generation);
  const authorizeUrl = new URL(await buildAuthorizeUrl(returnTo, generation, username));
  if (!isAuthorizationGenerationCurrent(generation)) throw new Error("Sign-in was superseded.");

  const form = document.createElement("form");
  form.method = "POST";
  form.action = `${base}/login`;
  form.style.display = "none";
  const fields: Record<string, string> = {
    username,
    password,
    returnUrl: `/authorize${authorizeUrl.search}`,
  };
  for (const [name, value] of Object.entries(fields)) {
    const input = document.createElement("input");
    input.type = "hidden";
    input.name = name;
    input.value = value;
    form.appendChild(input);
  }
  document.body.appendChild(form);
  form.submit();
}

export interface CallbackResult {
  ok: boolean;
  error?: string;
  returnTo?: string;
}

export function getCallbackGeneration(): { generation: string | null } | null {
  const state = new URL(window.location.href).searchParams.get("state");
  const stored = sessionStorage.getItem(PKCE_KEY);
  if (!state || !stored) return null;
  try {
    const pkce: unknown = JSON.parse(stored);
    if (!pkce || typeof pkce !== "object" || !("state" in pkce) || pkce.state !== state) return null;
    const generation = "generation" in pkce ? pkce.generation : null;
    if (typeof generation === "string") return { generation };
    return generation === null ? { generation: null } : null;
  } catch (error) {
    if (error instanceof SyntaxError) return null;
    throw error;
  }
}

/** Handle the redirect back from the authorization server for the DAB flow. */
export async function handleCallback(): Promise<CallbackResult> {
  const generation = getTabAuthorizationGeneration();
  const url = new URL(window.location.href);
  const error = url.searchParams.get("error");
  const code = url.searchParams.get("code");
  const state = url.searchParams.get("state");

  const stored = sessionStorage.getItem(PKCE_KEY);
  sessionStorage.removeItem(PKCE_KEY);

  if (error) {
    return { ok: false, error: url.searchParams.get("error_description") || error };
  }
  if (!code || !state || !stored) {
    return { ok: false, error: "Missing authorization code or PKCE state." };
  }

  const pkce = JSON.parse(stored) as {
    verifier: string;
    state: string;
    returnTo?: string;
    generation?: string | null;
  };
  if ((pkce.generation ?? null) !== generation || !isAuthorizationGenerationCurrent(generation)) {
    return { ok: false, error: "Sign-in was superseded." };
  }
  if (pkce.state !== state) {
    return { ok: false, error: "State mismatch — possible CSRF; request rejected." };
  }

  const base = getOAuthBaseUrl();
  const body = new URLSearchParams({
    grant_type: "authorization_code",
    code,
    redirect_uri: redirectUri(),
    client_id: CLIENT_ID,
    code_verifier: pkce.verifier,
  });
  const resource = getDabResourceIdentifier();
  if (resource) body.set("resource", resource);

  const res = await fetch(`${base}/token`, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body: body.toString(),
  });

  if (!res.ok) {
    const text = await res.text().catch(() => "");
    return { ok: false, error: `Token exchange failed (${res.status}): ${text}` };
  }

  const token = (await res.json()) as TokenResponse;
  if (!storeTokenResponse(token, generation)) return { ok: false, error: "Sign-in was superseded." };
  return { ok: true, returnTo: pkce.returnTo };
}

interface TokenResponse {
  access_token: string;
  expires_in?: number;
  scope?: string;
  refresh_token?: string;
}

function storeTokenResponse(
  token: TokenResponse, generation: string | null, previousRefreshToken?: string,
): boolean {
  const stored: StoredToken = {
    accessToken: token.access_token,
    expiresAt: Math.floor(Date.now() / 1000) + (token.expires_in ?? 600),
    scope: token.scope ?? "",
    refreshToken: token.refresh_token ?? previousRefreshToken,
  };
  return writeToken(TOKEN_KEY, JSON.stringify(stored), generation);
}

function nowSeconds(): number {
  return Math.floor(Date.now() / 1000);
}

/** Raw stored session (may hold an expired access token alongside a refresh token). */
function readSession(generation = getTabAuthorizationGeneration()): StoredToken | null {
  if (!isTabAuthorizationGenerationCurrent(generation)) return null;
  const key = authorizationStorageKey(TOKEN_KEY, generation);
  const raw = localStorage.getItem(key);
  if (!raw) return null;
  try {
    const token = JSON.parse(raw) as StoredToken;
    return isTabAuthorizationGenerationCurrent(generation) ? token : null;
  } catch {
    localStorage.removeItem(key);
    return null;
  }
}

function readStoredToken(): StoredToken | null {
  const t = readSession();
  return t && t.expiresAt > nowSeconds() ? t : null;
}

/** Returns the current (unexpired) DAB access token, or null. */
export function getAccessToken(): string | null {
  return readStoredToken()?.accessToken ?? null;
}

/** True while there is a usable access token or a refresh token to renew it. */
export function hasSession(): boolean {
  const t = readSession();
  return !!t && (t.expiresAt > nowSeconds() || !!t.refreshToken);
}

function needsRefresh(t: StoredToken | null, force: boolean): boolean {
  if (!t) return false;
  return force || t.expiresAt - REFRESH_SKEW_SECONDS <= nowSeconds();
}

async function withRefreshLock<T>(fn: () => Promise<T>): Promise<T> {
  if (typeof navigator !== "undefined" && navigator.locks?.request) {
    return navigator.locks.request("dab-oauth-refresh", fn) as Promise<T>;
  }
  return fn();
}

let inFlightRefresh: { generation: string | null; promise: Promise<string | null> } | null = null;

/**
 * Exchanges the refresh token for a new access token. Serialized across tabs; a tab
 * that waited on the lock re-reads storage and reuses the token another tab obtained.
 * On a definitive rejection the session is cleared and DAB_SESSION_LOST_EVENT fires.
 */
export async function refreshAccessToken(force = false): Promise<string | null> {
  const generation = getTabAuthorizationGeneration();
  if (!isTabAuthorizationGenerationCurrent(generation)) return null;
  if (inFlightRefresh?.generation === generation) return inFlightRefresh.promise;
  const startedWith = readSession(generation)?.accessToken;

  const request = withRefreshLock(async () => {
    if (!isTabAuthorizationGenerationCurrent(generation)) return null;
    const current = readSession(generation);
    if (!current?.refreshToken) return getAccessToken();
    // Another tab refreshed while we waited for the lock.
    if (current.accessToken !== startedWith && !needsRefresh(current, false)) {
      return current.accessToken;
    }
    if (!needsRefresh(current, force)) return current.accessToken;

    const base = getOAuthBaseUrl();
    const body = new URLSearchParams({
      grant_type: "refresh_token",
      refresh_token: current.refreshToken,
      client_id: CLIENT_ID,
      resource: getDabResourceIdentifier(),
    });

    let res: Response;
    try {
      res = await fetch(`${base}/token`, {
        method: "POST",
        headers: { "Content-Type": "application/x-www-form-urlencoded" },
        body: body.toString(),
      });
    } catch {
      // Network / cold-start failure: keep the session and retry on the next request.
      return isTabAuthorizationGenerationCurrent(generation) ? getAccessToken() : null;
    }

    if (!isTabAuthorizationGenerationCurrent(generation)) return null;
    if (!res.ok) {
      if (res.status === 400 || res.status === 401) {
        invalidateAuthorization(generation);
        if (getAuthorizationGeneration() === generation) {
          window.dispatchEvent(new Event(DAB_SESSION_LOST_EVENT));
        }
        return null;
      }
      return getAccessToken();
    }

    const token = (await res.json()) as TokenResponse;
    if (!storeTokenResponse(token, generation, current.refreshToken)) return null;
    return getAccessToken();
  }).finally(() => {
    if (inFlightRefresh?.promise === request) inFlightRefresh = null;
  });

  inFlightRefresh = { generation, promise: request };
  return request;
}

/** Canonical MCP resource indicator (RFC 8707) — the api-mcp `/mcp` endpoint URL. */
export function getMcpResourceIdentifier(): string {
  return getApiMcpUrl().replace(/\/$/, "");
}

/**
 * Canonical Functions resource indicator (RFC 8707): `{api-mcp origin}/functions`, matching
 * the authorization server's Functions audience and api-functions' expected `aud`.
 */
export function getFunctionsResourceIdentifier(): string {
  const base = getOAuthBaseUrl();
  return base ? `${base}/functions` : "";
}

interface StoredResourceToken {
  accessToken: string;
  expiresAt: number;
  subject?: string;
}

function readResourceToken(key: string, generation: string | null): StoredResourceToken | null {
  if (!isTabAuthorizationGenerationCurrent(generation)) return null;
  const scoped = authorizationStorageKey(key, generation);
  const raw = localStorage.getItem(scoped);
  if (!raw) return null;
  try {
    const token = JSON.parse(raw) as StoredResourceToken;
    return isTabAuthorizationGenerationCurrent(generation) ? token : null;
  } catch {
    localStorage.removeItem(scoped);
    return null;
  }
}

const inFlightResource = new Map<string, Promise<string | null>>();

/**
 * Mints (and caches) an access token for another resource from the sign-in refresh
 * token (RFC 8707 resource switch). The DAB access token is kept; only the rotated
 * refresh token is persisted. Returns null when there is no session or the mint fails.
 */
async function getResourceAccessToken(
  resource: string,
  cacheKey: string,
  force = false,
): Promise<string | null> {
  const generation = getTabAuthorizationGeneration();
  if (!isTabAuthorizationGenerationCurrent(generation)) return null;
  const session = readSession(generation);
  if (!session || !resource) return null;
  const subject = decodeTokenClaims(session.accessToken)?.sub as string | undefined;
  const isFresh = (t: StoredResourceToken | null): t is StoredResourceToken =>
    !!t && t.subject === subject && t.expiresAt - REFRESH_SKEW_SECONDS > nowSeconds();

  if (!force) {
    const cached = readResourceToken(cacheKey, generation);
    if (isFresh(cached)) return cached.accessToken;
  }
  const flightKey = authorizationStorageKey(cacheKey, generation);
  const pending = inFlightResource.get(flightKey);
  if (pending) return pending;

  const request = withRefreshLock(async () => {
    if (!isTabAuthorizationGenerationCurrent(generation)) return null;
    if (!force) {
      const again = readResourceToken(cacheKey, generation);
      if (isFresh(again)) return again.accessToken;
    }
    const current = readSession(generation);
    if (!current?.refreshToken) return null;

    const body = new URLSearchParams({
      grant_type: "refresh_token",
      refresh_token: current.refreshToken,
      client_id: CLIENT_ID,
      resource,
    });
    try {
      const res = await fetch(`${getOAuthBaseUrl()}/token`, {
        method: "POST",
        headers: { "Content-Type": "application/x-www-form-urlencoded" },
        body: body.toString(),
      });
      if (!isTabAuthorizationGenerationCurrent(generation)) return null;
      if (!res.ok) {
        if (res.status === 400 || res.status === 401) {
          invalidateAuthorization(generation);
          if (getAuthorizationGeneration() === generation) {
            window.dispatchEvent(new Event(DAB_SESSION_LOST_EVENT));
          }
        }
        return null;
      }
      const token = (await res.json()) as TokenResponse;
      if (token.refresh_token) {
        if (!writeToken(TOKEN_KEY, JSON.stringify({ ...current, refreshToken: token.refresh_token }), generation)) {
          return null;
        }
      }
      const stored: StoredResourceToken = {
        accessToken: token.access_token,
        expiresAt: nowSeconds() + (token.expires_in ?? 600),
        subject,
      };
      if (!writeToken(cacheKey, JSON.stringify(stored), generation)) return null;
      return stored.accessToken;
    } catch {
      return null;
    }
  }).finally(() => {
    if (inFlightResource.get(flightKey) === request) inFlightResource.delete(flightKey);
  });

  inFlightResource.set(flightKey, request);
  return request;
}

/**
 * Returns a per-user access token for the MCP server so the AI agent calls MCP tools
 * as the signed-in admin (role-based tool authorization applies).
 */
export function getMcpAccessToken(): Promise<string | null> {
  return getResourceAccessToken(getMcpResourceIdentifier(), MCP_TOKEN_KEY);
}

/**
 * Returns a per-user access token for api-functions (scopes + category enforced by the
 * Functions authorization middleware). Pass `force` to re-mint after a 401.
 */
export function getFunctionsAccessToken(force = false): Promise<string | null> {
  return getResourceAccessToken(getFunctionsResourceIdentifier(), FUNCTIONS_TOKEN_KEY, force);
}

/** Returns a DAB access token, silently renewing it first when it is about to expire. */
export async function getValidAccessToken(): Promise<string | null> {
  const t = readSession();
  if (!t) return null;
  if (!needsRefresh(t, false)) return t.accessToken;
  if (!t.refreshToken) return getAccessToken();
  return refreshAccessToken();
}

/** Decoded claims of the current DAB token, for the inspection view. */
export function getCurrentClaims(): DabTokenClaims | null {
  const t = readStoredToken();
  return t ? decodeTokenClaims(t.accessToken) : null;
}

/**
 * Claims of the session's DAB token while it is unexpired or renewable. The DAB token
 * is only renewed by DAB calls, so pages that call only Functions would otherwise lose
 * their role-derived scopes once the ~10 minute access token expires.
 */
export function getSessionClaims(): DabTokenClaims | null {
  const t = readSession();
  return t && hasSession() ? decodeTokenClaims(t.accessToken) : null;
}

/**
 * The application role to send in the DAB `X-MS-API-ROLE` header. DAB validates
 * this against the caller's `roles` claim and applies that role's per-entity
 * permissions. Falls back to `role` (singular) then `category`. Returns null
 * when no token is present so callers omit the header (anonymous access).
 */
export function getDabRole(): string | null {
  const claims = getCurrentClaims();
  if (!claims) return null;
  const roles = claims.roles;
  if (Array.isArray(roles)) {
    const first = roles.find((r) => typeof r === "string" && r);
    if (first) return first;
  } else if (typeof roles === "string" && roles) {
    return roles;
  }
  if (typeof claims.role === "string" && claims.role) return claims.role;
  if (typeof claims.category === "string" && claims.category) return claims.category;
  return null;
}

export function isAuthorized(): boolean {
  return readStoredToken() !== null;
}

/** Clears all DAB authorization context. Call on logout / user switch. */
export function clearAuthorization(generation = getTabAuthorizationGeneration()): void {
  invalidateAuthorization(generation);
  if (getAuthorizationGeneration() === generation) {
    sessionStorage.removeItem(TOKEN_KEY); // legacy tab-scoped storage
    sessionStorage.removeItem(PKCE_KEY);
  }
}
