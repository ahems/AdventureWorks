import { describe, expect, it } from "vitest";
import { buildInsights, buildWaterfall, nextDimension } from "@/lib/financeInsights";
import { drillFilter, filterQuery, type FinanceOverview } from "@/services/financeService";

const overview = (over: Partial<FinanceOverview> = {}): FinanceOverview => ({
  totalCashUsd: -1_000,
  openingCashUsd: 5_000,
  inflowUsd: 3_000,
  outflowUsd: 9_000,
  netChangeUsd: -6_000,
  entryCount: 10,
  accounts: [],
  categories: [
    { category: "Revenue", amountUsd: 3_000, entryCount: 4 },
    { category: "Payroll", amountUsd: -2_000, entryCount: 3 },
    { category: "Procurement", amountUsd: -7_000, entryCount: 3 },
  ],
  ...over,
} as FinanceOverview);

describe("buildWaterfall", () => {
  it("orders inflows then largest outflows and reconciles to cash now", () => {
    const steps = buildWaterfall(overview());
    expect(steps.map((s) => s.category ?? s.label)).toEqual(["Opening", "Revenue", "Procurement", "Payroll", "Cash now"]);
    expect(steps[2].range).toEqual([1_000, 8_000]);
    expect(steps[3].range).toEqual([-1_000, 1_000]);
    expect(steps.at(-1)?.range).toEqual([-1_000, 0]);
  });

  it("adds an FX revaluation step when ledger movements do not reconcile", () => {
    const steps = buildWaterfall(overview({ totalCashUsd: -1_250 }));
    const fx = steps.find((s) => s.label === "FX revaluation");
    expect(fx?.delta).toBe(-250);
    expect(fx?.range).toEqual([-1_250, -1_000]);
  });
});

describe("buildInsights", () => {
  it("flags overdrawn cash, the largest outflow and the collection ratio", () => {
    const text = buildInsights(overview(), {
      paidPurchasesInTransitUsd: 4_000,
      paidPurchaseOrdersInTransit: 2,
      unshippedOrderValueUsd: 0,
      unshippedOrderCount: 0,
    } as never).map((i) => i.text).join("\n");
    expect(text).toContain("overdrawn");
    expect(text).toMatch(/Purchase orders is the largest outflow .*78% of cash out/);
    expect(text).toContain("33¢ per dollar");
    expect(text).toContain("2 purchase orders paid at approval");
    expect(text).not.toContain("unshipped");
  });
});

describe("drill navigation", () => {
  it("follows the natural drill path per category", () => {
    expect(nextDimension("category", "Procurement")).toBe("vendor");
    expect(nextDimension("category", "Payroll")).toBe("department");
    expect(nextDimension("channel", "B2B")).toBe("store");
    expect(nextDimension("channel", "Online")).toBe("territoryGroup");
    expect(nextDimension("product", "1")).toBeNull();
  });

  it("drills rows into ledger filters and skips unattributed rows", () => {
    expect(drillFilter({ category: "Procurement" }, "vendor", "out", { key: "1492" })).toEqual({
      category: "Procurement",
      direction: "out",
      vendorId: "1492",
    });
    expect(drillFilter({}, "vendor", "out", { key: null })).toBeNull();
  });

  it("builds query strings without empty values", () => {
    expect(filterQuery({ category: "Payroll", search: "  ", vendorId: undefined }, { limit: 50 })).toBe("?category=Payroll&limit=50");
    expect(filterQuery({})).toBe("");
  });
});
