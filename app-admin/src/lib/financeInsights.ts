import {
  CATEGORY_LABELS,
  formatUsdCompact,
  type Dimension,
  type FinanceOverview,
  type WorkingCapital,
} from "@/services/financeService";

export interface WaterfallStep {
  label: string;
  category: string | null;
  delta: number;
  /** [low, high] of the floating bar, in USD. */
  range: [number, number];
  kind: "total" | "inflow" | "outflow";
}

/**
 * Opening balance → each category's net movement (inflows first, then largest outflows)
 * → current cash. Ledger rows are valued at posting-time FX; any gap to today's balance
 * is shown as an explicit FX revaluation step so the bars always reconcile.
 */
export function buildWaterfall(overview: FinanceOverview): WaterfallStep[] {
  const steps: WaterfallStep[] = [];
  const opening = overview.openingCashUsd;
  steps.push({ label: "Opening", category: null, delta: opening, range: [Math.min(0, opening), Math.max(0, opening)], kind: "total" });

  const movements = [...overview.categories]
    .filter((c) => c.amountUsd !== 0)
    .sort((a, b) => (a.amountUsd > 0 === b.amountUsd > 0 ? Math.abs(b.amountUsd) - Math.abs(a.amountUsd) : b.amountUsd - a.amountUsd));
  const fx = overview.totalCashUsd - opening - movements.reduce((sum, c) => sum + c.amountUsd, 0);
  if (Math.abs(fx) >= 1) movements.push({ category: "FX", amountUsd: fx, entryCount: 0 });

  let running = opening;
  for (const m of movements) {
    const next = running + m.amountUsd;
    steps.push({
      label: m.category === "FX" ? "FX revaluation" : CATEGORY_LABELS[m.category] ?? m.category,
      category: m.category === "FX" ? null : m.category,
      delta: m.amountUsd,
      range: [Math.min(running, next), Math.max(running, next)],
      kind: m.amountUsd >= 0 ? "inflow" : "outflow",
    });
    running = next;
  }

  const close = overview.totalCashUsd;
  steps.push({ label: "Cash now", category: null, delta: close, range: [Math.min(0, close), Math.max(0, close)], kind: "total" });
  return steps;
}

export interface FinanceInsight {
  tone: "warning" | "info" | "good";
  text: string;
}

/** Plain-language findings that point the Finance Manager at where to dig next. */
export function buildInsights(overview: FinanceOverview, wc?: WorkingCapital): FinanceInsight[] {
  const insights: FinanceInsight[] = [];
  const outflows = overview.categories.filter((c) => c.amountUsd < 0);
  const totalOut = outflows.reduce((sum, c) => sum - c.amountUsd, 0);

  if (overview.netChangeUsd < 0) {
    insights.push({
      tone: overview.totalCashUsd < 0 ? "warning" : "info",
      text: `Cash has moved ${formatUsdCompact(overview.netChangeUsd)} since the opening balance of ${formatUsdCompact(overview.openingCashUsd)}${
        overview.totalCashUsd < 0 ? " and is now overdrawn" : ""
      }.`,
    });
  } else if (overview.entryCount > 0) {
    insights.push({ tone: "good", text: `Cash is up ${formatUsdCompact(overview.netChangeUsd)} since the opening balance.` });
  }

  const biggest = [...outflows].sort((a, b) => a.amountUsd - b.amountUsd)[0];
  if (biggest && totalOut > 0) {
    insights.push({
      tone: "info",
      text: `${CATEGORY_LABELS[biggest.category] ?? biggest.category} is the largest outflow at ${formatUsdCompact(-biggest.amountUsd)} (${Math.round(
        (-biggest.amountUsd / totalOut) * 100,
      )}% of cash out). Explore it by vendor and product.`,
    });
  }

  if (overview.outflowUsd > 0 && overview.inflowUsd > 0) {
    const ratio = overview.inflowUsd / overview.outflowUsd;
    if (ratio < 1) {
      insights.push({
        tone: "warning",
        text: `Only ${formatUsdCompact(overview.inflowUsd)} has come in for every ${formatUsdCompact(overview.outflowUsd)} paid out (${Math.round(ratio * 100)}¢ per dollar).`,
      });
    }
  }

  if (wc) {
    if (wc.paidPurchasesInTransitUsd > 0) {
      insights.push({
        tone: "info",
        text: `${formatUsdCompact(wc.paidPurchasesInTransitUsd)} is tied up in ${wc.paidPurchaseOrdersInTransit} purchase orders paid at approval but not yet received.`,
      });
    }
    if (wc.unshippedOrderValueUsd > 0) {
      insights.push({
        tone: "info",
        text: `${wc.unshippedOrderCount} unshipped sales orders worth ${formatUsdCompact(wc.unshippedOrderValueUsd)} have not been collected — revenue is only booked when orders ship.`,
      });
    }
  }
  return insights;
}

/** The natural next dimension to drill into after selecting a row of `dimension`. */
export function nextDimension(dimension: Dimension, key: string | null): Dimension | null {
  switch (dimension) {
    case "category":
      switch (key) {
        case "Revenue":
          return "channel";
        case "Procurement":
        case "ProcurementRefund":
          return "vendor";
        case "Payroll":
          return "department";
        case "ManufacturingOverhead":
        case "Scrap":
          return "location";
        case "WarehouseDamage":
          return "product";
        default:
          return "sourceType";
      }
    case "channel":
      return key === "B2B" ? "store" : "territoryGroup";
    case "territoryGroup":
      return "territory";
    case "territory":
      return "productCategory";
    case "vendor":
      return "product";
    case "productCategory":
      return "productSubcategory";
    case "productSubcategory":
    case "location":
    case "store":
      return "product";
    case "department":
      return "employee";
    default:
      return null;
  }
}
