import { expect, it } from "vitest";
import { toolResultText } from "./toolResultText";

it("unwraps hosted MCP response wrappers into readable tool result text", () => {
  expect(toolResultText({ response: { response: "Available quantity: 5 units\nSafety stock level: 4 units\n" } }))
    .toBe("Available quantity: 5 units\nSafety stock level: 4 units");
  expect(toolResultText({ response: { response: null } })).toBe("Not available / omitted");
  expect(toolResultText({ quantity: 3 })).toBe(JSON.stringify({ quantity: 3 }, null, 2));
});

it("labels withheld customer-data results instead of showing null JSON", () => {
  expect(toolResultText({ response: { response: null } }, "get_order_details"))
    .toMatch(/^\[Customer data not logged/);
  expect(toolResultText(null, "get_supply_catalog")).toBe("Not available / omitted");
});
