import type { FinanceActionRequest } from "@/hooks/useFinance";

/** What an inline finance action targets, as shown in the Analysis tables. */
export type FinanceActionTarget =
  | { kind: "list-price"; productId: number; name: string; listPrice: number; standardCost: number }
  | { kind: "discontinue-product"; productId: number; name: string }
  | { kind: "promotion"; specialOfferId: number; description: string; discountPct: number; isActive: boolean }
  | { kind: "store-credit-hold"; storeId: number; storeName: string; creditHold: boolean };

export interface FinanceActionInput {
  reason: string;
  /** list-price: new price in USD. */
  newListPrice?: string;
  /** promotion: "adjust" with a percentage (e.g. "15") or "end". */
  promotionMode?: "adjust" | "end";
  newDiscountPercent?: string;
}

// Mirrors FinanceActionService bounds so obviously invalid input never leaves the browser.
export const MAX_REASON_LENGTH = 400;
export const MIN_PRICE_FACTOR = 0.5;
export const MAX_PRICE_FACTOR = 2;
export const MAX_DISCOUNT_PERCENT = 50;

export const ACTION_TITLES: Record<FinanceActionTarget["kind"], string> = {
  "list-price": "Change list price",
  "discontinue-product": "Discontinue product",
  promotion: "Adjust promotion",
  "store-credit-hold": "Store credit hold",
};

/** Validates the dialog input; returns the API request or an error message. */
export function buildFinanceAction(
  target: FinanceActionTarget,
  input: FinanceActionInput,
): { request: FinanceActionRequest } | { error: string } {
  const reason = input.reason.trim();
  if (!reason) return { error: "A reason is required." };
  if (reason.length > MAX_REASON_LENGTH) return { error: `Keep the reason under ${MAX_REASON_LENGTH} characters.` };

  switch (target.kind) {
    case "list-price": {
      const price = Number(input.newListPrice);
      if (!input.newListPrice || !Number.isFinite(price) || price <= 0) return { error: "Enter a new list price above zero." };
      if (!/^\d+(\.\d{1,2})?$/.test(input.newListPrice.trim())) return { error: "Use at most two decimal places." };
      if (target.listPrice > 0 && (price < target.listPrice * MIN_PRICE_FACTOR || price > target.listPrice * MAX_PRICE_FACTOR))
        return { error: `The new price must be between ${MIN_PRICE_FACTOR}x and ${MAX_PRICE_FACTOR}x the current list price.` };
      if (price === target.listPrice) return { error: "The new price matches the current list price." };
      return { request: { kind: "list-price", body: { productId: target.productId, newListPrice: price, reason } } };
    }
    case "discontinue-product":
      return { request: { kind: "discontinue-product", body: { productId: target.productId, reason } } };
    case "promotion": {
      if (input.promotionMode === "end")
        return { request: { kind: "promotion", body: { specialOfferId: target.specialOfferId, endNow: true, reason } } };
      const pct = Number(input.newDiscountPercent);
      if (!input.newDiscountPercent || !Number.isFinite(pct) || pct <= 0 || pct > MAX_DISCOUNT_PERCENT)
        return { error: `Enter a discount above 0% and at most ${MAX_DISCOUNT_PERCENT}%.` };
      return {
        request: {
          kind: "promotion",
          body: { specialOfferId: target.specialOfferId, newDiscountPct: Math.round(pct * 100) / 10_000, endNow: false, reason },
        },
      };
    }
    case "store-credit-hold":
      return {
        request: { kind: "store-credit-hold", body: { storeId: target.storeId, creditHold: !target.creditHold, reason } },
      };
  }
}

/** Flattens a before/after snapshot into label/value pairs for display. */
export function snapshotEntries(value: unknown): [string, string][] {
  if (value == null) return [];
  if (typeof value !== "object") return [["value", String(value)]];
  return Object.entries(value as Record<string, unknown>).map(([key, v]) => [
    key,
    v == null ? "—" : typeof v === "object" ? JSON.stringify(v) : String(v),
  ]);
}
