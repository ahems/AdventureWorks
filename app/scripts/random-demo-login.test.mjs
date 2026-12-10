import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
import ts from "typescript";

function load(relativePath, imports, globals) {
  const { outputText } = ts.transpileModule(
    readFileSync(new URL(relativePath, import.meta.url), "utf8"),
    { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022, jsx: ts.JsxEmit.React, esModuleInterop: true } },
  );
  const module = { exports: {} };
  runInNewContext(outputText, {
    module, exports: module.exports, URL, URLSearchParams, Error, Number, atob,
    ...globals,
    require: name => {
      assert.ok(Object.hasOwn(imports, name), `Unexpected import ${name}`);
      return imports[name];
    },
  });
  return module.exports;
}

function harness({ failure, claims = { business_entity_id: "42", category: "consumer" }, profile = true } = {}) {
  const storage = new Map();
  const sessionStorage = {
    getItem: key => storage.get(key) ?? null,
    setItem: (key, value) => storage.set(key, value),
    removeItem: key => storage.delete(key),
  };
  const calls = [];
  const notifications = [];
  const errors = [];
  const globals = {
    sessionStorage, localStorage: sessionStorage,
    fetch: async (url, init) => {
      const body = new URLSearchParams(init.body);
      calls.push({ url, body });
      if (failure && (body.get("grant_type") !== "refresh_token" || failure === "refresh")) {
        if (failure === "rateLimited") return new Response("", { status: 429 });
        if (failure === "unavailable") return Response.json({ error: "demo_users_unavailable" }, { status: 400 });
        if (failure === "invalidLocale") return Response.json({ error: "invalid_request" }, { status: 400 });
        if (failure === "malformed") return new Response("{", { status: 400 });
        if (failure === "missingRefresh") return Response.json({ access_token: "dab" });
        if (failure !== "refresh" || body.get("grant_type") === "refresh_token") {
          return Response.json({ error: "server_error" }, { status: 503 });
        }
      }
      return Response.json({ access_token: body.get("resource").endsWith("/dab") ? "dab" : "functions", refresh_token: "refresh", expires_in: 600 });
    },
  };
  const oauth = load("../src/services/eshopOAuth.ts", {
    "@/lib/utils": { getApiMcpUrl: () => "https://oauth.example.invalid/mcp" },
  }, globals);
  const graphqlCalls = [];
  const auth = load("../src/lib/authService.ts", {
    "./graphql-client": { graphqlClient: {
      request: async (query, variables) => {
        graphqlCalls.push({ query, variables });
        if (query.includes("CheckUserLogin")) return { emailAddresses: { items: [{ BusinessEntityID: 42, EmailAddressID: 2, EmailAddress: "entered@example.invalid" }] } };
        if (profile === "error") throw new Error("Profile read failed");
        return { people: { items: profile ? [{
          BusinessEntityID: 42, FirstName: "Demo", LastName: "User",
          emailAddresses: { items: [
            { EmailAddressID: 3, EmailAddress: "other@example.invalid" },
            { EmailAddressID: 1, EmailAddress: " " },
            { EmailAddressID: 2, EmailAddress: "entered@example.invalid" },
          ] },
        }] : [] } };
      },
    } },
    "graphql-request": { gql: (parts, ...values) => String.raw({ raw: parts }, ...values) },
    "./utils": {},
    "@/services/eshopOAuth": oauth,
    "@/services/dabAuth": { decodeTokenClaims: () => claims },
    "@/lib/appInsights": { trackError: (...args) => errors.push(args) },
    "@/services/functionsAuth": {},
  }, globals);
  const context = load("../src/context/AuthContext.tsx", {
    react: {
      createContext: () => ({ Provider: "provider" }),
      createElement: (_, props) => props.value,
      useState: initial => [initial, () => {}],
      useRef: initial => ({ current: initial }),
      useEffect: () => {},
      useCallback: callback => callback,
    },
    "react-i18next": { useTranslation: () => ({ t: key => key }) },
    "@/hooks/use-toast": { toast: value => notifications.push(value) },
    "@/lib/authService": auth,
    "@/lib/appInsights": { setUserContext: () => {}, clearUserContext: () => {}, trackEvent: () => {}, trackError: (...args) => errors.push(args) },
    "@/services/eshopOAuth": oauth,
  }, globals).AuthProvider({ children: null });
  return { storage, calls, graphqlCalls, oauth, auth, context, notifications, errors };
}

test("random login uses the selected locale and normal profile, refresh, restore and logout", async () => {
  const h = harness();
  let changes = 0;
  h.oauth.subscribeEshopSession(() => changes++);
  assert.equal(await h.context.loginRandom("fr"), true);
  assert.equal(h.calls[0].body.get("locale"), "fr");
  assert.equal(h.calls[0].body.get("username"), null);
  assert.equal(h.calls[0].body.get("password"), null);
  assert.equal(h.calls[0].body.get("grant_type"), "urn:adventureworks:params:oauth:grant-type:eshop-random-demo");
  assert.equal(h.calls[1].body.get("grant_type"), "refresh_token");
  assert.equal(h.calls[1].body.get("resource"), "https://oauth.example.invalid/functions");
  assert.equal(h.graphqlCalls[0].variables.businessEntityId, 42);
  const user = JSON.parse(h.storage.get("adventureworks_current_user"));
  assert.equal(user.businessEntityId, 42);
  assert.equal(user.email, "entered@example.invalid");
  assert.equal(user.emailAddressId, 2);
  assert.equal(changes, 1);
  assert.equal(await h.oauth.restoreEshopOAuthSession(), true);
  assert.equal(h.calls.length, 2);
  h.context.logout();
  assert.equal(h.storage.size, 0);
  assert.equal(changes, 2);
});

for (const failure of ["rateLimited", "unavailable", "invalidLocale", "service", "refresh", "missingRefresh", "malformed"]) {
  test(`${failure} leaves no partial session and reports a localized error`, async () => {
    const h = harness({ failure });
    assert.equal(await h.context.loginRandom("en"), false);
    assert.equal(h.storage.size, 0);
    assert.equal(h.graphqlCalls.length, 0);
    const code = ["rateLimited", "unavailable", "invalidLocale"].includes(failure) ? failure : "failed";
    assert.equal(h.notifications.at(-1).description, `auth.randomSignInErrors.${code}`);
    assert.ok(h.errors.length > 0);
  });
}

for (const profile of [false, "error"]) {
  test(`failed profile hydration (${profile}) clears issued tokens`, async () => {
    const h = harness({ profile });
    assert.equal(await h.context.loginRandom("en"), false);
    assert.equal(h.storage.size, 0);
    assert.equal(h.notifications.at(-1).description, "auth.randomSignInErrors.failed");
  });
}

test("invalid consumer claims stop profile lookup and overlapping login cannot switch users", async () => {
  const h = harness({ claims: { business_entity_id: "42", category: "employee" } });
  const pending = h.context.loginRandom("en");
  assert.equal(await h.context.login("entered@example.invalid", "password"), false);
  assert.equal(await pending, false);
  assert.equal(h.graphqlCalls.length, 0);
  assert.equal(h.storage.size, 0);
});

test("manual login still submits credentials and uses the matching email", async () => {
  const h = harness();
  assert.equal(await h.context.login("entered@example.invalid", "password"), true);
  assert.equal(h.calls[0].body.get("username"), "entered@example.invalid");
  assert.equal(h.calls[0].body.get("password"), "password");
  assert.equal(h.calls[0].body.get("locale"), null);
  assert.equal(h.graphqlCalls.length, 2);
});

test("every supported locale has nonempty demo-login messages", () => {
  const locales = new URL("../src/locales/", import.meta.url);
  for (const locale of readdirSync(locales, { withFileTypes: true }).filter(entry => entry.isDirectory())) {
    const { auth } = JSON.parse(readFileSync(new URL(`${locale.name}/account.json`, locales), "utf8"));
    for (const text of [auth.randomSignIn, auth.randomSignInFailed, ...Object.values(auth.randomSignInErrors ?? {})]) {
      assert.equal(typeof text, "string", locale.name);
      assert.ok(text.trim(), locale.name);
    }
    assert.equal(Object.keys(auth.randomSignInErrors).length, 4, locale.name);
  }
});
