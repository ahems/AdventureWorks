// Tools whose results carry customer data and are deliberately not persisted.
const CUSTOMER_DATA_TOOLS = new Set(["get_order_details", "get_customer_orders", "search_customers"]);

/** Shows hosted MCP text results as readable text instead of nested, escaped `response` JSON. */
export function toolResultText(result: unknown, toolName?: string | null): string {
  let value = result;
  while (value && typeof value === "object" && !Array.isArray(value)
    && Object.keys(value).length === 1 && "response" in value) value = (value as { response: unknown }).response;
  if (value == null) {
    return toolName && CUSTOMER_DATA_TOOLS.has(toolName)
      ? "[Customer data not logged — this result contains customer information and is withheld for privacy]"
      : "Not available / omitted";
  }
  return typeof value === "string" ? value.trim() : JSON.stringify(value, null, 2);
}
