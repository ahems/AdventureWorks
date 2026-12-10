import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import ts from "typescript";

const source = readFileSync(new URL("../src/lib/mcpService.ts", import.meta.url), "utf8")
  .replace(/^import .*$/gm, "")
  .replace(/import\.meta\.env\.VITE_API_FUNCTIONS_URL/g, "undefined");
const stubs = `
const trackError = () => {};
const getEshopAccessToken = async (resource) => globalThis.__chatTest.tokens[resource] ?? null;
const decodeTokenClaims = () => globalThis.__chatTest.claims;
`;
const { outputText } = ts.transpileModule(stubs + source, {
  compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022 },
});
const { chatWithAgent } = await import(
  `data:text/javascript;base64,${Buffer.from(outputText).toString("base64")}`
);

async function chatAs(claims, businessEntityId) {
  const requests = [];
  globalThis.__chatTest = { claims, tokens: { functions: "functions-token", mcp: "mcp-token" } };
  globalThis.window = { APP_CONFIG: { API_FUNCTIONS_URL: "https://functions.test" } };
  globalThis.fetch = async (url, init) => {
    requests.push({ url, init, body: JSON.parse(init.body) });
    return new Response(JSON.stringify({ response: "ok" }), { status: 200 });
  };
  const response = await chatWithAgent("Find a bike", [], businessEntityId, "Ana");
  return { response, requests };
}

test("a first-time consumer without a CustomerID can chat", async () => {
  const { response, requests } = await chatAs({ customer_id: "0", business_entity_id: "42" }, 42);

  assert.equal(response.response, "ok");
  assert.equal(requests.length, 1);
  assert.equal(requests[0].url, "https://functions.test/api/agent/chat");
  assert.equal(requests[0].init.headers.Authorization, "Bearer mcp-token");
  assert.equal(requests[0].body.customerId, undefined);
});

test("a returning consumer sends their CustomerID", async () => {
  const { requests } = await chatAs({ customer_id: "7", business_entity_id: "42" }, 42);

  assert.equal(requests[0].body.customerId, 7);
});

for (const [name, claims] of [
  ["missing owner claims", {}],
  ["a mismatched business entity", { customer_id: "7", business_entity_id: "43" }],
  ["a negative customer", { customer_id: "-1", business_entity_id: "42" }],
]) {
  test(`chat is refused before any request for ${name}`, async () => {
    await assert.rejects(chatAs(claims, 42), /customer session is unavailable/);
  });
}
