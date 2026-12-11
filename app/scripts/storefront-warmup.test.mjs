import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
import React from "react";
import ts from "typescript";

function load(path, globals = {}, imports = {}) {
  const module = { exports: {} };
  runInNewContext(ts.transpileModule(readFileSync(new URL(path, import.meta.url), "utf8"), {
    compilerOptions: {
      module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022, jsx: ts.JsxEmit.ReactJSX,
    },
  }).outputText, {
    module, exports: module.exports, AbortController, DOMException, performance, Date,
    setTimeout, clearTimeout, require: name => {
      if (!(name in imports)) throw new Error(`Unexpected import: ${name}`);
      return imports[name];
    }, ...globals,
  });
  return module.exports;
}

const settle = async () => { for (let i = 0; i < 30; i++) await Promise.resolve(); };
const config = { graphqlUrl: "https://dab.test/graphql/", functionsUrl: "https://functions.test" };

function setup(respond) {
  let now = 0;
  let id = 0;
  const timers = new Map();
  const calls = [];
  const globals = {
    setTimeout: (callback, delay) => {
      timers.set(++id, { at: now + delay, callback });
      return id;
    },
    clearTimeout: id => timers.delete(id),
    fetch: async (url, options) => {
      calls.push({ url, options });
      return respond(url, options, calls);
    },
  };
  const health = load("../src/lib/healthChecks.ts", globals);
  const api = load("../src/lib/storefrontWarmup.ts", globals, { "./healthChecks": health });
  const controller = new AbortController();
  const updates = [];
  let outcome = "pending";
  const done = api.warmUpStorefront(config, controller.signal, checks => updates.push([...checks]));
  done.then(() => { outcome = "ready"; }, () => { outcome = "failed"; });
  return {
    done, controller, calls, timers, updates, get outcome() { return outcome; },
    async advance(ms) {
      await settle();
      const target = now + ms;
      while (true) {
        const next = [...timers.entries()].sort((a, b) => a[1].at - b[1].at)[0];
        if (!next || next[1].at > target) break;
        now = next[1].at;
        timers.delete(next[0]);
        next[1].callback();
        await settle();
      }
      now = target;
      await settle();
    },
  };
}

const initial = load("../src/lib/healthChecks.ts").initialHealthChecks();
function response(data, status = 200) {
  return { ok: status >= 200 && status < 300, status, json: async () => data };
}
function healthy(url, unhealthyId) {
  if (url.endsWith("/readiness")) return response({
    status: unhealthyId ? "unhealthy" : "healthy", checkedAt: new Date().toISOString(),
    checks: initial.filter(check => !["graphql", "functions"].includes(check.id)).map(check => ({
      ...check, status: check.id === unhealthyId ? "timeout" : check.required ? "healthy" : "not-configured",
      message: "Probe result", responseTimeMs: 1,
    })),
  }, unhealthyId ? 503 : 200);
  if (url.endsWith("/api/health")) return response({ status: "healthy" });
  return response({ data: { productCategories: { items: [{ ProductCategoryID: 1 }] } } });
}

test("warm startup requires every core check, ignores optional capabilities and stops all timers", async () => {
  let finishReadiness;
  const env = setup(url => url.endsWith("/readiness")
    ? new Promise(resolve => { finishReadiness = () => resolve(healthy(url)); }) : healthy(url));
  await settle();
  assert.equal(env.outcome, "pending");
  assert.equal(env.calls.length, 3);
  assert(env.calls.find(call => call.url.includes("graphql")).options.body.includes("first: 1"));
  finishReadiness();
  await env.done;
  assert.equal(env.outcome, "ready");
  assert(env.updates.at(-1).every(check => check.required && check.status === "healthy"));
  assert.equal(env.timers.size, 0);
  await env.advance(600_000);
  assert.equal(env.calls.length, 3);
});

test("cold SQL or sign-in keeps startup blocked; a later successful round opens automatically", async () => {
  for (const id of ["sql", "mcp-ready", "oauth"]) {
    let cold = true;
    const env = setup(url => healthy(url, cold ? id : undefined));
    await settle();
    assert.equal(env.outcome, "pending");
    assert.equal(env.calls.length, 3);
    await env.advance(4_999);
    assert.equal(env.calls.length, 3);
    cold = false;
    await env.advance(1);
    await env.done;
    assert.equal(env.outcome, "ready");
    assert.equal(env.calls.length, 6);
    assert.equal(env.timers.size, 0);
  }
});

test("HTTP 200 GraphQL errors never open the shop and retries stop at the three-minute deadline", async () => {
  const env = setup(url => url.includes("graphql")
    ? response({ errors: [{ message: "SQL is unavailable" }] }) : healthy(url));
  await env.advance(179_999);
  assert.equal(env.outcome, "pending");
  await env.advance(1);
  await assert.rejects(env.done, /within 3 minutes/);
  assert.equal(env.outcome, "failed");
  assert.equal(env.timers.size, 0);
  const count = env.calls.length;
  await env.advance(600_000);
  assert.equal(env.calls.length, count);
});

test("the total deadline also aborts in-flight response bodies, without overlapping rounds", async () => {
  let bodiesAborted = 0;
  const env = setup((_url, options) => ({
    ok: true, status: 200,
    json: () => new Promise((_resolve, reject) => {
      options.signal.addEventListener("abort", () => {
        bodiesAborted++;
        reject(new Error("Body aborted"));
      }, { once: true });
    }),
  }));
  await env.advance(59_999);
  assert.equal(env.calls.length, 3);
  await env.advance(120_001);
  await assert.rejects(env.done, /within 3 minutes/);
  assert.equal(bodiesAborted, env.calls.length);
  assert.equal(env.timers.size, 0);
});

test("unmount cancels in-flight probes or the retry pause and leaves no startup traffic", async () => {
  for (const inFlight of [false, true]) {
    const env = setup((url, options) => inFlight
      ? new Promise((_resolve, reject) => {
        options.signal.addEventListener("abort", () => reject(new Error("Aborted")), { once: true });
      })
      : healthy(url, "sql"));
    await settle();
    env.controller.abort();
    await assert.rejects(env.done, { name: "AbortError" });
    assert.equal(env.timers.size, 0);
    await env.advance(600_000);
    assert.equal(env.calls.length, 3);
  }
});

test("importing catalog services does not fetch shop data before the startup gate opens", async () => {
  let requests = 0;
  load("../src/data/apiService.ts", {}, {
    "@/lib/graphql-client": { graphqlClient: { request: async () => { requests++; return {}; } } },
    "@/lib/graphql-pagination": { fetchAllPages: read => read({}) },
    "@/lib/appInsights": { trackError: () => {} },
    "@/lib/graphql-queries": {},
    "@/services/ownedCart": {},
  });
  await settle();
  assert.equal(requests, 0);
});

function elements(tree, predicate) {
  if (!React.isValidElement(tree)) return [];
  return [
    ...(predicate(tree) ? [tree] : []),
    ...React.Children.toArray(tree.props.children).flatMap(child => elements(child, predicate)),
  ];
}

function component(sites = {}) {
  const states = [];
  const effects = [];
  let cursor;
  let effectCursor;
  let pathname = "/";
  const runs = [];
  const failures = [];
  const health = load("../src/lib/healthChecks.ts");
  const api = load("../src/components/StorefrontWarmup.tsx", {}, {
    "react/jsx-runtime": {
      jsx: (type, props, key) => React.createElement(type, { ...props, key }),
      jsxs: (type, props, key) => React.createElement(type, { ...props, key }),
    },
    react: {
      useState: initial => {
        const index = cursor++;
        if (!(index in states)) states[index] = typeof initial === "function" ? initial() : initial;
        return [states[index], value => {
          states[index] = typeof value === "function" ? value(states[index]) : value;
        }];
      },
      useRef: () => ({ current: null }),
      useEffect: (run, deps) => {
        const index = effectCursor++;
        if (effects[index]?.deps.every((dep, i) => Object.is(dep, deps[i]))) return;
        effects[index]?.cleanup?.();
        effects[index] = { run, deps };
      },
    },
    "react-router-dom": { useLocation: () => ({ pathname }) },
    "react-i18next": { useTranslation: () => ({ t: key => key }) },
    "lucide-react": new Proxy({}, { get: () => "svg" }),
    "@/components/ui/button": { Button: "button" },
    "@/lib/healthChecks": health,
    "@/lib/utils": {
      getFunctionsApiUrl: () => config.functionsUrl, getGraphQLApiUrl: () => config.graphqlUrl,
      getAdminAppUrl: () => sites.admin ?? "", getManufacturingAppUrl: () => sites.manufacturing ?? "",
    },
    "@/lib/appInsights": { reportHandledFailure: error => failures.push(error) },
    "@/lib/storefrontWarmup": {
      demoSiteUrl: load("../src/lib/storefrontWarmup.ts", { URL }, { "./healthChecks": health }).demoSiteUrl,
      shuffle: items => [...items].reverse(),
      warmUpStorefront: (config, signal, onChecks) => new Promise((resolve, reject) => {
        runs.push({ config, signal, onChecks, resolve, reject });
      }),
    },
  });
  return {
    runs, failures,
    render(path = pathname) {
      pathname = path;
      cursor = effectCursor = 0;
      return api.default({ children: React.createElement("storefront") });
    },
    commit() {
      for (const effect of effects) {
        if (effect.run) {
          effect.cleanup = effect.run();
          effect.run = null;
        }
      }
    },
    unmount() { effects.forEach(effect => effect.cleanup?.()); },
  };
}

test("the exclusive warmup screen has no shop controls and releases only after readiness", async () => {
  const env = component();
  const tree = env.render("/auth");
  assert.equal(elements(tree, item => item.type === "storefront").length, 0);
  assert.equal(elements(tree, item => ["button", "a", "input"].includes(item.type)
    && !item.props["aria-label"]?.startsWith("warmup.tips.")).length, 0);
  assert.equal(elements(tree, item => item.props.role === "status").length, 1);
  assert(elements(tree, item => item.props.className?.includes("motion-safe:animate")).length > 0);
  env.commit();
  assert.equal(env.runs.length, 1);
  env.runs[0].resolve();
  await settle();
  assert.equal(env.render().type, "storefront");
  env.commit();
  assert.equal(env.render("/cart").type, "storefront");
  env.commit();
  assert.equal(env.runs.length, 1);
  env.unmount();
});

test("failed startup stays blocked, reports failure and offers a fresh bounded retry and diagnostics", async () => {
  const env = component();
  env.render();
  env.commit();
  env.runs[0].reject(new Error("Readiness timed out"));
  await settle();
  const failed = env.render();
  env.commit();
  assert.equal(elements(failed, item => item.type === "storefront").length, 0);
  assert.equal(env.failures.length, 1);
  assert.equal(env.runs.length, 1);
  assert.equal(elements(failed, item => item.type === "a")[0].props.href, "/health");
  elements(failed, item => item.type === "button")[0].props.onClick();
  env.render();
  env.commit();
  assert.equal(env.runs.length, 2);
  assert.equal(env.runs[0].signal.aborted, true);
  env.unmount();
  assert.equal(env.runs[1].signal.aborted, true);
});

test("diagnostics bypasses startup but navigating from diagnostics to the shop still gates entry", () => {
  const env = component();
  assert.equal(env.render("/health/").type, "storefront");
  env.commit();
  assert.equal(env.runs.length, 0);
  assert.notEqual(env.render("/").type, "storefront");
  env.commit();
  assert.equal(env.runs.length, 1);
  env.unmount();
});

test("gate links only to configured https demo sites in a new tab", () => {
  const env = component({ admin: "https://admin.example.test", manufacturing: "javascript:alert(1)" });
  const nav = elements(env.render(), item => item.type === "nav")[0];
  const links = elements(nav, item => item.type === "a");
  assert.deepEqual(links.map(link => [link.props.href, link.props.target, link.props.rel]),
    [["https://admin.example.test/", "_blank", "noopener noreferrer"]]);
  env.unmount();

  const unconfigured = component();
  assert.equal(elements(unconfigured.render(), item => item.type === "nav").length, 0);
  unconfigured.unmount();
});

test("shuffle returns a new permutation without changing the source order", () => {
  const { shuffle } = load("../src/lib/storefrontWarmup.ts", {}, { "./healthChecks": {} });
  const source = Object.freeze([1, 2, 3, 4, 5]);
  const values = [0.1, 0.9, 0.5, 0.3];
  const result = shuffle(source, () => values.shift());
  assert.deepEqual([...result].sort(), [1, 2, 3, 4, 5]);
  assert.notDeepEqual(result, source);
  assert.deepEqual(source, [1, 2, 3, 4, 5]);
});

test("feature tips include admin and manufacturing ideas only for linked apps", () => {
  const title = tree => elements(tree, item => item.type === "h3")[0].props.children;
  // The mocked shuffle reverses the list, so manufacturing tips lead unless their app is unlinked.
  const shopOnly = component();
  assert.equal(title(shopOnly.render()), "warmup.tips.items.health.title");
  shopOnly.unmount();

  const linked = component({ manufacturing: "https://mfg.example.test" });
  const tree = linked.render();
  assert.equal(title(tree), "warmup.tips.items.approvals.title");
  const tipLinks = elements(elements(tree, item => item.type === "aside")[0], item => item.type === "a");
  assert.deepEqual(tipLinks.map(link => [link.props.href, link.props.target, link.props.rel]),
    [["https://mfg.example.test/", "_blank", "noopener noreferrer"]]);
  linked.unmount();
});

test("every feature tip has English title, body and location copy", () => {
  const source = readFileSync(new URL("../src/components/StorefrontWarmup.tsx", import.meta.url), "utf8");
  const keys = [...source.matchAll(/\{ key: "(\w+)", app: "(?:shop|admin|manufacturing)"/g)].map(match => match[1]);
  const items = JSON.parse(readFileSync(new URL("../src/locales/en/common.json", import.meta.url), "utf8")).warmup.tips.items;
  assert.ok(keys.length >= 30);
  assert.deepEqual([...keys].sort(), Object.keys(items).sort());
  for (const key of keys) for (const field of ["title", "body", "where"]) assert.ok(items[key][field], `${key}.${field}`);
});
