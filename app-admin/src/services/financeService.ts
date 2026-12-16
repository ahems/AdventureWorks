/**
 * Finance Manager API client for the admin app. Calls the Functions
 * `/api/finance/*` routes (finance.read; adjustments need finance.write).
 * The Functions auth interceptor attaches the signed-in employee's token.
 */
import { getFunctionsApiUrl } from "@/lib/utils";

// ── Types (camelCase — mirrors FinanceReportingService records) ──────────────

export const CASH_CATEGORIES = [
  "Revenue",
  "Procurement",
  "ProcurementRefund",
  "ManufacturingOverhead",
  "Payroll",
  "Scrap",
  "WarehouseDamage",
  "Adjustment",
] as const;
export type CashCategory = (typeof CASH_CATEGORIES)[number] | "Opening";

export const CATEGORY_LABELS: Record<string, string> = {
  Opening: "Opening balance",
  Revenue: "Sales revenue",
  Procurement: "Purchase orders",
  ProcurementRefund: "PO refunds",
  ManufacturingOverhead: "Manufacturing overhead",
  Payroll: "Payroll",
  Scrap: "Scrap",
  WarehouseDamage: "Warehouse damage",
  Adjustment: "Manual adjustments",
};

export interface AccountBalance {
  currencyCode: string;
  currencyName: string;
  balance: number;
  balanceUsd: number;
  openingBalance: number;
}

export interface CategoryTotal {
  category: string;
  amountUsd: number;
  entryCount: number;
}

export interface FinanceOverview {
  accounts: AccountBalance[];
  totalCashUsd: number;
  openingCashUsd: number;
  netChangeUsd: number;
  inflowUsd: number;
  outflowUsd: number;
  entryCount: number;
  firstActivityAt: string | null;
  lastActivityAt: string | null;
  categories: CategoryTotal[];
  reportedAtUtc: string;
}

export interface CashFlowBucket {
  bucketStart: string;
  inflowUsd: number;
  outflowUsd: number;
  netUsd: number;
  closingBalanceUsd: number;
  byCategory: Record<string, number>;
}

export interface CashFlowSeries {
  bucket: "hour" | "day" | "week";
  from: string;
  to: string;
  buckets: CashFlowBucket[];
}

export interface BreakdownRow {
  key: string | null;
  label: string;
  amountUsd: number;
  entryCount: number;
  share: number;
}

export interface Breakdown {
  dimension: string;
  direction: Direction;
  totalUsd: number;
  totalEntries: number;
  rows: BreakdownRow[];
  other: BreakdownRow | null;
}

export interface AgingBucket {
  label: string;
  orderCount: number;
  amountUsd: number;
}

export interface WorkingCapital {
  cashUsd: number;
  finishedGoodsInventoryUsd: number;
  componentInventoryUsd: number;
  paidPurchaseOrdersInTransit: number;
  paidPurchasesInTransitUsd: number;
  unshippedOrderCount: number;
  unshippedOrderValueUsd: number;
  unshippedAging: AgingBucket[];
  avgHoursOrderToCash: number | null;
  avgHoursPaidBeforeReceipt: number | null;
  simulatedRevenueUsd: number;
  simulatedProcurementUsd: number;
}

export interface LedgerEntry {
  ledgerEntryId: number;
  referenceId: string;
  occurredAt: string;
  currencyCode: string;
  amountLocal: number;
  fxRateToUsd: number;
  amountUsd: number;
  balanceAfter: number;
  category: string;
  transactionType: string;
  sourceType: string;
  description: string;
  channel: string | null;
  vendorId: number | null;
  vendorName: string | null;
  productId: number | null;
  productName: string | null;
  productSubcategoryId: number | null;
  subcategoryName: string | null;
  productCategoryId: number | null;
  categoryName: string | null;
  salesOrderId: number | null;
  purchaseOrderId: number | null;
  workOrderId: number | null;
  storeId: number | null;
  storeName: string | null;
  territoryId: number | null;
  territoryName: string | null;
  territoryGroup: string | null;
  locationId: number | null;
  locationName: string | null;
  employeeId: number | null;
  employeeName: string | null;
  departmentName: string | null;
}

export interface LedgerPage {
  items: LedgerEntry[];
  nextCursor: number | null;
  matchCount: number;
  matchTotalUsd: number;
}

export interface LedgerEntryDetail {
  entry: LedgerEntry;
  related: LedgerEntry[];
}

export type Direction = "in" | "out";

/** Ledger filters accepted by `/finance/ledger` and `/finance/breakdown/{dimension}`. */
export interface LedgerFilter {
  category?: string;
  direction?: Direction;
  currency?: string;
  channel?: string;
  sourceType?: string;
  department?: string;
  territoryGroup?: string;
  vendorId?: string;
  productId?: string;
  productCategoryId?: string;
  productSubcategoryId?: string;
  employeeId?: string;
  locationId?: string;
  territoryId?: string;
  storeId?: string;
  salesOrderId?: string;
  purchaseOrderId?: string;
  workOrderId?: string;
  from?: string;
  to?: string;
  search?: string;
}

export const DIMENSIONS = [
  { key: "category", label: "Category" },
  { key: "vendor", label: "Vendor" },
  { key: "productCategory", label: "Product category" },
  { key: "productSubcategory", label: "Product subcategory" },
  { key: "product", label: "Product" },
  { key: "location", label: "Work centre" },
  { key: "department", label: "Department" },
  { key: "employee", label: "Employee" },
  { key: "channel", label: "Sales channel" },
  { key: "territoryGroup", label: "Territory group" },
  { key: "territory", label: "Territory" },
  { key: "store", label: "Store (B2B)" },
  { key: "sourceType", label: "Source" },
  { key: "currency", label: "Currency" },
] as const;
export type Dimension = (typeof DIMENSIONS)[number]["key"];

/** Which ledger filter a breakdown row's key drills into. */
export const DIMENSION_FILTER: Record<Dimension, keyof LedgerFilter> = {
  category: "category",
  sourceType: "sourceType",
  vendor: "vendorId",
  product: "productId",
  productCategory: "productCategoryId",
  productSubcategory: "productSubcategoryId",
  employee: "employeeId",
  department: "department",
  location: "locationId",
  territory: "territoryId",
  territoryGroup: "territoryGroup",
  store: "storeId",
  channel: "channel",
  currency: "currency",
};

/** Adds a breakdown row to a filter; returns null for rows that cannot be drilled (unattributed / Other). */
export function drillFilter(
  base: LedgerFilter,
  dimension: Dimension,
  direction: Direction,
  row: Pick<BreakdownRow, "key">,
): LedgerFilter | null {
  if (row.key == null) return null;
  return { ...base, direction, [DIMENSION_FILTER[dimension]]: row.key };
}

export function filterQuery(filter: LedgerFilter, extra: Record<string, string | number | undefined> = {}): string {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries({ ...filter, ...extra })) {
    if (value !== undefined && value !== null && String(value).trim() !== "") params.set(key, String(value));
  }
  const text = params.toString();
  return text ? `?${text}` : "";
}

// ── Analytics (mirrors FinanceAnalyticsService records) ──────────────────────

export interface AnalyticsPeriod {
  from: string;
  to: string;
}

/** Shared page-level date range (yyyy-mm-dd, inclusive). Empty = server default window. */
export interface DateRange {
  from?: string;
  to?: string;
}

export type MarginSort = "gross-profit" | "revenue" | "margin" | "list-margin";
export type StoreSort = "gross-profit" | "revenue" | "unshipped";

export interface ProductMarginRow {
  productId: number;
  name: string;
  categoryName: string | null;
  subcategoryName: string | null;
  listPrice: number;
  standardCost: number;
  listMarginPct: number | null;
  units: number;
  revenueUsd: number;
  costUsd: number;
  grossProfitUsd: number;
  grossMarginPct: number | null;
  discountUsd: number;
  discontinued: boolean;
}

export interface ProductMargins {
  period: AnalyticsPeriod;
  sort: MarginSort;
  totalRevenueUsd: number;
  totalCostUsd: number;
  totalGrossProfitUsd: number;
  negativeMarginProducts: number;
  belowCostListPrices: number;
  rows: ProductMarginRow[];
}

export interface PromotionRow {
  specialOfferId: number;
  description: string;
  category: string | null;
  type: string | null;
  discountPct: number;
  startDate: string;
  endDate: string;
  isActive: boolean;
  productCount: number;
  orderLines: number;
  units: number;
  grossUsd: number;
  discountUsd: number;
  netRevenueUsd: number;
  costUsd: number;
  grossProfitUsd: number;
}

export interface PromotionPerformance {
  period: AnalyticsPeriod;
  totalDiscountUsd: number;
  totalNetRevenueUsd: number;
  activePromotions: number;
  rows: PromotionRow[];
}

export interface ShipMethodRow {
  shipMethodId: number;
  name: string;
  shipBase: number;
  shipRate: number;
  salesOrders: number;
  salesFreightUsd: number;
  purchaseOrders: number;
  purchaseFreightUsd: number;
}

export interface ShipMethodCosts {
  period: AnalyticsPeriod;
  salesFreightUsd: number;
  purchaseFreightUsd: number;
  rows: ShipMethodRow[];
}

export interface StoreProfitRow {
  storeId: number;
  storeName: string;
  territoryName: string | null;
  orders: number;
  revenueUsd: number;
  costUsd: number;
  grossProfitUsd: number;
  unshippedOrders: number;
  unshippedValueUsd: number;
  oldestUnshippedDays: number | null;
  creditHold: boolean;
  holdReason: string | null;
}

export interface StoreProfitability {
  period: AnalyticsPeriod;
  sort: StoreSort;
  storesWithOrders: number;
  storesOnHold: number;
  totalRevenueUsd: number;
  totalUnshippedValueUsd: number;
  rows: StoreProfitRow[];
}

export interface PayrollDepartmentRow {
  department: string;
  groupName: string | null;
  headcount: number;
  annualisedPayUsd: number;
  avgHourlyRate: number;
  payChangesInPeriod: number;
  ledgerPayrollUsd: number;
}

export interface PayrollSummary {
  period: AnalyticsPeriod;
  headcount: number;
  annualisedPayUsd: number;
  ledgerPayrollUsd: number;
  payChangesInPeriod: number;
  departments: PayrollDepartmentRow[];
}

/** Converts the inclusive date range to API query values (the `to` day is included in full). */
export function rangeParams(range: DateRange): { from?: string; to?: string } {
  return {
    from: range.from ? `${range.from}T00:00:00Z` : undefined,
    to: range.to ? `${range.to}T23:59:59Z` : undefined,
  };
}

// ── Finance actions (FinanceActionService) ───────────────────────────────────

export interface FinanceActionResult {
  action: string;
  target: string;
  changed: boolean;
  summary: string;
  before: unknown;
  after: unknown;
}

export interface ListPriceAction {
  productId: number;
  newListPrice: number;
  reason: string;
}
export interface DiscontinueAction {
  productId: number;
  reason: string;
}
export interface PromotionAction {
  specialOfferId: number;
  /** Fraction, e.g. 0.15 for 15%. Omit when ending the promotion. */
  newDiscountPct?: number;
  endNow: boolean;
  reason: string;
}
export interface StoreCreditHoldAction {
  storeId: number;
  creditHold: boolean;
  reason: string;
}

// ── AI Finance Manager (finance-agent contract) ──────────────────────────────

export type FinanceAgentMode = 0 | 1 | 2 | 3 | 4; // Off | ReadOnly | ProposePending | FullyAutonomous | Guided

export interface FinanceAgentConfig {
  mode: FinanceAgentMode;
  modeLabel: string;
  isAgentActive: boolean;
  autoShutoffAt: string | null;
  cashFloorUsd: number;
  minRunwayDays: number;
  cooldownHours: number;
  lastTriggeredAt: string | null;
}

export interface FinanceAgentConfigUpdate {
  mode: FinanceAgentMode;
  autoShutoffHours?: number;
  cashFloorUsd?: number;
  minRunwayDays?: number;
  cooldownHours?: number;
}

export interface FinanceAgentStep {
  key: string;
  label: string;
  startedAt: string;
  completedAt?: string | null;
  detail?: string | null;
}

export interface FinanceRootCause {
  title: string;
  detail?: string | null;
  evidence?: string | null;
  impactUsd?: number | null;
}

export interface FinanceExecutedAction {
  tool: string;
  target?: string | null;
  summary?: string | null;
}

export interface FinanceToolEvidence {
  type: string;
  name?: string | null;
  callId?: string | null;
  status?: string | null;
  inputs?: unknown;
  result?: unknown;
}

export interface ModelCostEstimate {
  pricedModel: string;
  deployment: string | null;
  estimatedUsd: number;
  inputPerMillion: number;
  cachedInputPerMillion: number | null;
  outputPerMillion: number;
  routerFeePerMillion: number | null;
  basis: string;
}

export type FinanceProposalStatus = "pending" | "executed" | "failed" | "rejected" | "expired" | "acknowledged";
export type ProposalRecommendation = "execute" | "review" | "skip";

export interface FinanceProposal {
  proposalId: string;
  runId?: string | null;
  kind: string;
  executable: boolean;
  title: string;
  rationale?: string | null;
  parametersJson?: string | null;
  parameters?: Record<string, unknown> | null;
  estimatedImpactUsd?: number | null;
  handoff?: string | null;
  status: FinanceProposalStatus | string;
  createdAt: string;
  expiresAt?: string | null;
  decidedAt?: string | null;
  decidedBy?: string | null;
  outcome?: string | null;
  decisionRecommendation?: ProposalRecommendation | null;
  decisionConfidence?: number | null;
  decisionRationale?: string | null;
  /** Set once the proposal was handed to another agent (e.g. the AI HR Assistant). */
  handoffId?: string | null;
  handoffTargetRunId?: string | null;
  handoffStatus?: string | null;
  hrReview?: {
    status: string;
    automatic: boolean | null;
    pending: number | null;
    accepted: number | null;
    rejected: number | null;
    failed: number | null;
  } | null;
  hrReviewUnavailable?: string | null;
}

export interface FinanceHandoffResult {
  handoffId: string;
  targetAgent: string;
  targetRunId: string | null;
}

export type FinanceRunStatus = "pending" | "running" | "retrying" | "completed" | "failed";

export interface FinanceAgentRun {
  runId: string;
  trigger: string;
  status: FinanceRunStatus | string;
  mode?: number | string | null;
  modeLabel?: string | null;
  enqueuedAt?: string | null;
  startedAt?: string | null;
  completedAt?: string | null;
  findingsSummary?: string | null;
  rootCauses?: FinanceRootCause[] | null;
  toolsUsed?: string[] | null;
  actionsExecuted?: (FinanceExecutedAction | string)[] | null;
  proposals?: FinanceProposal[] | null;
  steps?: FinanceAgentStep[] | null;
  toolEvidence?: FinanceToolEvidence[] | null;
  metrics?: Record<string, number | string> | null;
  estimatedCost?: ModelCostEstimate | null;
  attention?: unknown[] | null;
  error?: string | null;
  lastError?: string | null;
  retryCount?: number | null;
  waitingForModelCapacity?: boolean | null;
}

export interface FinanceRunHistoryFilters {
  status?: string;
  from?: string;
  to?: string;
  search?: string;
  cursor?: string;
}

export interface FinanceRunHistoryPage {
  items: FinanceAgentRun[];
  nextCursor: string | null;
}

export interface FinanceRunHistorySummary {
  runCount: number;
  pricedRunCount: number;
  estimatedUsd: number;
}

export interface FinanceAgentQueueStatus {
  pending: number;
  poisonQueue: number;
  isProcessing: boolean;
  lastCompletedAt?: string | null;
  estimatedDrainMinutes?: number | null;
}

export interface BulkDecisionResult {
  executed?: number;
  failed?: number;
  acknowledged?: number;
  rejected?: number;
  errors?: string[];
}

const historyQuery = (filters: FinanceRunHistoryFilters, extra: Record<string, string>) => {
  const params = new URLSearchParams(extra);
  for (const [key, value] of Object.entries(filters)) if (value) params.set(key, value);
  return params.toString();
};

// ── HTTP ─────────────────────────────────────────────────────────────────────

export class FinanceApiError extends Error {
  constructor(message: string, readonly status: number) {
    super(message);
    this.name = "FinanceApiError";
  }
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const res = await fetch(`${getFunctionsApiUrl()}/api/finance/${path}`, init);
  if (!res.ok) {
    let message = `Finance API error: HTTP ${res.status}`;
    try {
      const body = await res.json();
      if (body?.error) message = body.error;
      else if (body?.message) message = body.message;
    } catch {
      // keep the status message
    }
    throw new FinanceApiError(message, res.status);
  }
  if (res.status === 204) return undefined as T;
  const text = await res.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

const postJson = <T>(path: string, body?: unknown, method = "POST") =>
  request<T>(path, {
    method,
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });

export const financeApi = {
  overview: () => request<FinanceOverview>("overview"),
  cashFlow: (bucket?: string, from?: string, to?: string) =>
    request<CashFlowSeries>(`cashflow${filterQuery({}, { bucket, from, to })}`),
  breakdown: (dimension: Dimension, direction: Direction, filter: LedgerFilter, top = 10) =>
    request<Breakdown>(`breakdown/${dimension}${filterQuery({ ...filter, direction: undefined }, { direction, top })}`),
  workingCapital: () => request<WorkingCapital>("working-capital"),
  ledger: (filter: LedgerFilter, after?: number | null, first = 50) =>
    request<LedgerPage>(`ledger${filterQuery(filter, { after: after ?? undefined, first })}`),
  ledgerEntry: (id: number) => request<LedgerEntryDetail>(`ledger/${id}`),
  postAdjustment: (amount: number, description: string, currencyCode = "USD") =>
    request<LedgerEntry>("adjustments", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ amount, description, currencyCode }),
    }),

  productMargins: (range: DateRange, sort: MarginSort, productCategoryId?: number, top = 50) =>
    request<ProductMargins>(
      `analytics/product-margins${filterQuery({}, { ...rangeParams(range), sort, top, productCategoryId })}`,
    ),
  promotions: (range: DateRange, top = 50) =>
    request<PromotionPerformance>(`analytics/promotions${filterQuery({}, { ...rangeParams(range), top })}`),
  shipMethods: (range: DateRange) =>
    request<ShipMethodCosts>(`analytics/ship-methods${filterQuery({}, rangeParams(range))}`),
  stores: (range: DateRange, sort: StoreSort, top = 50) =>
    request<StoreProfitability>(`analytics/stores${filterQuery({}, { ...rangeParams(range), sort, top })}`),
  payroll: (range: DateRange) =>
    request<PayrollSummary>(`analytics/payroll${filterQuery({}, rangeParams(range))}`),

  changeListPrice: (body: ListPriceAction) => postJson<FinanceActionResult>("actions/list-price", body),
  discontinueProduct: (body: DiscontinueAction) => postJson<FinanceActionResult>("actions/discontinue-product", body),
  adjustPromotion: (body: PromotionAction) => postJson<FinanceActionResult>("actions/promotion", body),
  setStoreCreditHold: (body: StoreCreditHoldAction) => postJson<FinanceActionResult>("actions/store-credit-hold", body),

  agentConfig: () => request<FinanceAgentConfig>("agent-config"),
  saveAgentConfig: (body: FinanceAgentConfigUpdate) => postJson<FinanceAgentConfig>("agent-config", body, "PUT"),
  agentRuns: (limit = 5) => request<FinanceAgentRun[]>(`agent-runs?limit=${limit}`),
  agentHistory: (filters: FinanceRunHistoryFilters) =>
    request<FinanceRunHistoryPage>(`agent-runs?${historyQuery(filters, { history: "true", limit: "20" })}`),
  agentHistorySummary: (filters: Omit<FinanceRunHistoryFilters, "cursor" | "to" | "search">) =>
    request<FinanceRunHistorySummary>(`agent-runs?${historyQuery(filters, { history: "true", summary: "true" })}`),
  startReview: () => postJson<{ runId: string }>("agent-runs"),
  queueStatus: () => request<FinanceAgentQueueStatus>("agent-queue-status"),
  clearQueue: () => postJson<void>("agent-queue", undefined, "DELETE"),
  clearPoisonQueue: () => postJson<void>("agent-queue/poison", undefined, "DELETE"),
  proposals: (status: "pending" | "all" = "pending") =>
    request<FinanceProposal[]>(`proposals?status=${status}`),
  approveProposal: (id: string) =>
    postJson<FinanceProposal | FinanceActionResult | Record<string, unknown>>(`proposals/${encodeURIComponent(id)}/approve`),
  rejectProposal: (id: string) => postJson<unknown>(`proposals/${encodeURIComponent(id)}/reject`),
  handoffProposal: (id: string) => postJson<FinanceHandoffResult>(`proposals/${encodeURIComponent(id)}/handoff`),
  approveAllProposals: () => postJson<BulkDecisionResult>("proposals/approve-all"),
  rejectAllProposals: () => postJson<BulkDecisionResult>("proposals/reject-all"),
};

const usd = new Intl.NumberFormat("en-US", { style: "currency", currency: "USD", maximumFractionDigits: 0 });
const usdCompact = new Intl.NumberFormat("en-US", {
  style: "currency",
  currency: "USD",
  notation: "compact",
  maximumFractionDigits: 1,
});

export const formatUsd = (value: number) => usd.format(value);
export const formatUsdCompact = (value: number) => usdCompact.format(value);

/** Formats a fraction (0.153) as a percentage ("15.3%"); null renders as an em dash. */
export const formatPct = (value: number | null | undefined, digits = 1) =>
  value == null || !Number.isFinite(value) ? "—" : `${(value * 100).toFixed(digits)}%`;
