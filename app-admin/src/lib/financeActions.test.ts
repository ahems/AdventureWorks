import { describe, expect, it } from "vitest";
import { buildFinanceAction, type FinanceActionTarget } from "@/lib/financeActions";

const price: FinanceActionTarget = { kind: "list-price", productId: 1, name: "Bike", listPrice: 100, standardCost: 80 };
const promo: FinanceActionTarget = { kind: "promotion", specialOfferId: 4, description: "Sale", discountPct: 0.2, isActive: true };

describe("buildFinanceAction", () => {
  it("requires a reason", () => {
    expect(buildFinanceAction(price, { reason: "  ", newListPrice: "110" })).toEqual({ error: "A reason is required." });
  });

  it("enforces the list-price bounds", () => {
    expect(buildFinanceAction(price, { reason: "r", newListPrice: "49.99" })).toHaveProperty("error");
    expect(buildFinanceAction(price, { reason: "r", newListPrice: "201" })).toHaveProperty("error");
    expect(buildFinanceAction(price, { reason: "r", newListPrice: "110.123" })).toHaveProperty("error");
    expect(buildFinanceAction(price, { reason: "r", newListPrice: "100" })).toHaveProperty("error");
    expect(buildFinanceAction(price, { reason: " margin ", newListPrice: "125.50" })).toEqual({
      request: { kind: "list-price", body: { productId: 1, newListPrice: 125.5, reason: "margin" } },
    });
  });

  it("sends promotion discounts as fractions or ends the promotion", () => {
    const adjusted = buildFinanceAction(promo, { reason: "r", promotionMode: "adjust", newDiscountPercent: "15" });
    expect(adjusted).toMatchObject({ request: { kind: "promotion", body: { specialOfferId: 4, newDiscountPct: 0.15 } } });
    expect(buildFinanceAction(promo, { reason: "r", promotionMode: "adjust", newDiscountPercent: "60" })).toHaveProperty("error");
    expect(buildFinanceAction(promo, { reason: "r", promotionMode: "end" })).toMatchObject({
      request: { body: { endNow: true } },
    });
  });

  it("toggles a store credit hold", () => {
    const target: FinanceActionTarget = { kind: "store-credit-hold", storeId: 9, storeName: "S", creditHold: true };
    expect(buildFinanceAction(target, { reason: "paid" })).toMatchObject({ request: { body: { storeId: 9, creditHold: false } } });
  });
});
