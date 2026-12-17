import React from "react";
import { Bar, BarChart, CartesianGrid, Legend, ResponsiveContainer, Tooltip, XAxis, YAxis } from "recharts";
import { AlertTriangle, ArrowDown, Ban, ListFilter, Lock, PencilLine, Tag, Unlock } from "lucide-react";
import { ChartSkeleton, KpiSkeleton, TableSkeleton } from "@/components/LoadingSkeletons";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { FinanceWriteButton } from "@/components/finance/FinanceWriteButton";
import { FinanceActionDialog } from "@/components/finance/FinanceActionDialog";
import { useAdminCategories } from "@/hooks/useAdminProducts";
import {
  usePayrollSummary,
  useProductMargins,
  usePromotionPerformance,
  useShipMethodCosts,
  useStoreProfitability,
} from "@/hooks/useFinance";
import type { FinanceActionTarget } from "@/lib/financeActions";
import {
  formatPct,
  formatUsd,
  formatUsdCompact,
  rangeParams,
  type AnalyticsPeriod,
  type DateRange,
  type LedgerFilter,
  type MarginSort,
  type ProductMarginRow,
  type StoreSort,
} from "@/services/financeService";

const GREEN = "hsl(var(--doodle-green))";
const RED = "hsl(var(--doodle-accent))";

const actionButton = "doodle-button font-doodle text-xs px-2 py-1 flex items-center gap-1 disabled:opacity-50 disabled:cursor-not-allowed";
const th = "py-1 pr-2";
const td = "py-1.5 pr-2";

const ErrorNote = ({ error }: { error: unknown }) => (
  <div className="doodle-card p-6 flex items-center gap-2 text-doodle-accent font-doodle" role="alert">
    <AlertTriangle className="w-5 h-5" />
    {error instanceof Error ? error.message : "Could not load analysis."}
  </div>
);

const Stat = ({ label, value, tone }: { label: string; value: string; tone?: "good" | "bad" }) => (
  <div className="doodle-card p-3">
    <p className="font-doodle text-xs uppercase tracking-wide text-doodle-text/60">{label}</p>
    <p
      className={`font-doodle text-xl font-bold ${
        tone === "bad" ? "text-doodle-accent" : tone === "good" ? "text-doodle-green" : "text-doodle-text"
      }`}
    >
      {value}
    </p>
  </div>
);

const PeriodNote = ({ period }: { period?: AnalyticsPeriod }) =>
  period ? (
    <p className="font-doodle text-xs text-doodle-text/50 mb-3">
      {new Date(period.from).toLocaleString()} → {new Date(period.to).toLocaleString()}
    </p>
  ) : null;

const LinkButton = ({ onClick, children, title }: { onClick: () => void; children: React.ReactNode; title?: string }) => (
  <button className="text-left underline decoration-dotted hover:text-doodle-accent" onClick={onClick} title={title}>
    {children}
  </button>
);

const ledgerRange = (range: DateRange): Pick<LedgerFilter, "from" | "to"> => rangeParams(range);

type AnalysisProps = {
  range: DateRange;
  onLedger: (filter: LedgerFilter) => void;
  onAction: (target: FinanceActionTarget) => void;
};

// ── Product margins ──────────────────────────────────────────────────────────

const MARGIN_COLUMNS: { sort: MarginSort; label: string }[] = [
  { sort: "revenue", label: "Revenue" },
  { sort: "gross-profit", label: "Gross profit" },
  { sort: "margin", label: "Margin" },
  { sort: "list-margin", label: "List margin" },
];

const isBelowCost = (row: Pick<ProductMarginRow, "listPrice" | "standardCost">) => row.listPrice < row.standardCost;
const isNegativeMargin = (row: Pick<ProductMarginRow, "grossProfitUsd">) => row.grossProfitUsd < 0;

const ProductMarginsPanel = ({ range, onLedger, onAction }: AnalysisProps) => {
  const [sort, setSort] = React.useState<MarginSort>("gross-profit");
  const [categoryId, setCategoryId] = React.useState<number | undefined>();
  const categories = useAdminCategories();
  const margins = useProductMargins(range, sort, categoryId);

  return (
    <div className="doodle-card p-6">
      <div className="flex flex-wrap items-end justify-between gap-3 mb-2">
        <div>
          <h2 className="font-doodle text-xl font-bold text-doodle-text">Product margins</h2>
          <p className="font-doodle text-sm text-doodle-text/60">
            Which products make or lose money. Click a column heading to sort; click a product to see its cash entries.
          </p>
        </div>
        <label className="font-doodle text-sm flex flex-col gap-1">
          Category
          <select
            value={categoryId ?? ""}
            onChange={(e) => setCategoryId(e.target.value ? Number(e.target.value) : undefined)}
            className="border-2 border-doodle-text bg-white px-2 py-1"
            aria-label="Product category filter"
          >
            <option value="">All categories</option>
            {(categories.data ?? []).map((c) => (
              <option key={c.ProductCategoryID} value={c.ProductCategoryID}>
                {c.Name}
              </option>
            ))}
          </select>
        </label>
      </div>
      {margins.isLoading ? (
        <>
          <KpiSkeleton count={4} />
          <TableSkeleton rows={8} cols={7} />
        </>
      ) : margins.error || !margins.data ? (
        <ErrorNote error={margins.error} />
      ) : (
        <>
          <PeriodNote period={margins.data.period} />
          <div className="grid grid-cols-2 lg:grid-cols-4 gap-3 mb-4">
            <Stat label="Revenue" value={formatUsd(margins.data.totalRevenueUsd)} />
            <Stat
              label="Gross profit"
              value={formatUsd(margins.data.totalGrossProfitUsd)}
              tone={margins.data.totalGrossProfitUsd < 0 ? "bad" : "good"}
            />
            <Stat
              label="Negative-margin products"
              value={String(margins.data.negativeMarginProducts)}
              tone={margins.data.negativeMarginProducts > 0 ? "bad" : undefined}
            />
            <Stat
              label="List price below cost"
              value={String(margins.data.belowCostListPrices)}
              tone={margins.data.belowCostListPrices > 0 ? "bad" : undefined}
            />
          </div>
          {margins.data.rows.length === 0 ? (
            <p className="font-doodle text-doodle-text/60">No product sales in this period.</p>
          ) : (
            <div className="overflow-x-auto">
              <table className="w-full font-doodle text-sm">
                <thead>
                  <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/30">
                    <th className={th}>Product</th>
                    <th className={`${th} text-right`}>List / cost</th>
                    <th className={`${th} text-right`}>Units</th>
                    {MARGIN_COLUMNS.map((c) => (
                      <th key={c.sort} className={`${th} text-right`} aria-sort={sort === c.sort ? "descending" : "none"}>
                        <button
                          className={`inline-flex items-center gap-1 ${sort === c.sort ? "font-bold text-doodle-text" : "underline decoration-dotted"}`}
                          onClick={() => setSort(c.sort)}
                        >
                          {c.label}
                          {sort === c.sort && <ArrowDown className="w-3 h-3" />}
                        </button>
                      </th>
                    ))}
                    <th className={th}>Actions</th>
                  </tr>
                </thead>
                <tbody>
                  {margins.data.rows.map((row) => {
                    const belowCost = isBelowCost(row);
                    const negative = isNegativeMargin(row);
                    return (
                      <tr
                        key={row.productId}
                        data-testid={`margin-row-${row.productId}`}
                        data-flag={belowCost ? "below-cost" : negative ? "negative" : undefined}
                        className={`border-b border-dashed border-doodle-text/20 ${belowCost || negative ? "bg-doodle-accent/10" : ""}`}
                      >
                        <td className={td}>
                          <LinkButton
                            onClick={() => onLedger({ productId: String(row.productId), ...ledgerRange(range) })}
                            title="Show ledger entries for this product"
                          >
                            {row.name}
                          </LinkButton>
                          <span className="block text-xs text-doodle-text/50">
                            {[row.categoryName, row.subcategoryName].filter(Boolean).join(" › ")}
                          </span>
                          <span className="flex flex-wrap gap-1 mt-0.5">
                            {belowCost && (
                              <span className="text-[10px] border border-doodle-accent text-doodle-accent px-1">List below cost</span>
                            )}
                            {negative && (
                              <span className="text-[10px] border border-doodle-accent text-doodle-accent px-1">Negative margin</span>
                            )}
                            {row.discontinued && (
                              <span className="text-[10px] border border-doodle-text/40 text-doodle-text/60 px-1">Discontinued</span>
                            )}
                          </span>
                        </td>
                        <td className={`${td} text-right whitespace-nowrap`}>
                          {formatUsd(row.listPrice)}
                          <span className="block text-xs text-doodle-text/50">{formatUsd(row.standardCost)}</span>
                        </td>
                        <td className={`${td} text-right`}>{row.units.toLocaleString()}</td>
                        <td className={`${td} text-right`}>{formatUsd(row.revenueUsd)}</td>
                        <td className={`${td} text-right ${negative ? "text-doodle-accent" : ""}`}>{formatUsd(row.grossProfitUsd)}</td>
                        <td className={`${td} text-right ${(row.grossMarginPct ?? 0) < 0 ? "text-doodle-accent" : ""}`}>
                          {formatPct(row.grossMarginPct)}
                        </td>
                        <td className={`${td} text-right ${belowCost ? "text-doodle-accent" : ""}`}>{formatPct(row.listMarginPct)}</td>
                        <td className={td}>
                          <div className="flex flex-wrap gap-1">
                            <FinanceWriteButton
                              className={actionButton}
                              onClick={() =>
                                onAction({
                                  kind: "list-price",
                                  productId: row.productId,
                                  name: row.name,
                                  listPrice: row.listPrice,
                                  standardCost: row.standardCost,
                                })
                              }
                            >
                              <Tag className="w-3 h-3" /> Price
                            </FinanceWriteButton>
                            <FinanceWriteButton
                              className={actionButton}
                              disabledReason={row.discontinued ? "Already discontinued." : null}
                              onClick={() => onAction({ kind: "discontinue-product", productId: row.productId, name: row.name })}
                            >
                              <Ban className="w-3 h-3" /> Discontinue
                            </FinanceWriteButton>
                          </div>
                        </td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
          )}
        </>
      )}
    </div>
  );
};

// ── Promotions ───────────────────────────────────────────────────────────────

const PromotionsPanel = ({ range, onAction }: AnalysisProps) => {
  const promos = usePromotionPerformance(range);
  return (
    <div className="doodle-card p-6">
      <h2 className="font-doodle text-xl font-bold text-doodle-text">Promotions</h2>
      <p className="font-doodle text-sm text-doodle-text/60 mb-2">What each promotion cost in discounts against the revenue it brought in.</p>
      {promos.isLoading ? (
        <>
          <ChartSkeleton />
          <TableSkeleton rows={6} cols={6} />
        </>
      ) : promos.error || !promos.data ? (
        <ErrorNote error={promos.error} />
      ) : (
        <>
          <PeriodNote period={promos.data.period} />
          <div className="grid grid-cols-3 gap-3 mb-4">
            <Stat label="Discounts given" value={formatUsd(promos.data.totalDiscountUsd)} tone="bad" />
            <Stat label="Net revenue" value={formatUsd(promos.data.totalNetRevenueUsd)} tone="good" />
            <Stat label="Active promotions" value={String(promos.data.activePromotions)} />
          </div>
          {promos.data.rows.length === 0 ? (
            <p className="font-doodle text-doodle-text/60">No promotional sales in this period.</p>
          ) : (
            <>
              <ResponsiveContainer width="100%" height={Math.max(200, Math.min(promos.data.rows.length, 12) * 32)}>
                <BarChart data={promos.data.rows.slice(0, 12)} layout="vertical" margin={{ left: 8, right: 24 }}>
                  <CartesianGrid strokeDasharray="3 3" horizontal={false} />
                  <XAxis type="number" tickFormatter={(v) => formatUsdCompact(v)} />
                  <YAxis type="category" dataKey="description" width={180} tick={{ fontSize: 11 }} />
                  <Tooltip formatter={(v: number) => formatUsd(v)} />
                  <Legend />
                  <Bar dataKey="discountUsd" name="Discount cost" fill={RED} />
                  <Bar dataKey="netRevenueUsd" name="Net revenue" fill={GREEN} />
                </BarChart>
              </ResponsiveContainer>
              <div className="overflow-x-auto mt-4">
                <table className="w-full font-doodle text-sm">
                  <thead>
                    <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/30">
                      <th className={th}>Promotion</th>
                      <th className={`${th} text-right`}>Discount</th>
                      <th className={`${th} text-right`}>Units</th>
                      <th className={`${th} text-right`}>Discount cost</th>
                      <th className={`${th} text-right`}>Net revenue</th>
                      <th className={`${th} text-right`}>Gross profit</th>
                      <th className={th}>Actions</th>
                    </tr>
                  </thead>
                  <tbody>
                    {promos.data.rows.map((p) => (
                      <tr key={p.specialOfferId} className="border-b border-dashed border-doodle-text/20">
                        <td className={td}>
                          {p.description}
                          <span className="block text-xs text-doodle-text/50">
                            {[p.type, p.category].filter(Boolean).join(" · ")} · {p.isActive ? "active" : "ended"} until{" "}
                            {new Date(p.endDate).toLocaleDateString()}
                          </span>
                        </td>
                        <td className={`${td} text-right`}>{formatPct(p.discountPct, 0)}</td>
                        <td className={`${td} text-right`}>{p.units.toLocaleString()}</td>
                        <td className={`${td} text-right text-doodle-accent`}>{formatUsd(p.discountUsd)}</td>
                        <td className={`${td} text-right`}>{formatUsd(p.netRevenueUsd)}</td>
                        <td className={`${td} text-right ${p.grossProfitUsd < 0 ? "text-doodle-accent" : ""}`}>
                          {formatUsd(p.grossProfitUsd)}
                        </td>
                        <td className={td}>
                          <FinanceWriteButton
                            className={actionButton}
                            disabledReason={p.isActive ? null : "This promotion has already ended."}
                            onClick={() =>
                              onAction({
                                kind: "promotion",
                                specialOfferId: p.specialOfferId,
                                description: p.description,
                                discountPct: p.discountPct,
                                isActive: p.isActive,
                              })
                            }
                          >
                            <PencilLine className="w-3 h-3" /> Adjust / end
                          </FinanceWriteButton>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </>
          )}
        </>
      )}
    </div>
  );
};

// ── Ship methods ─────────────────────────────────────────────────────────────

const ShipMethodsPanel = ({ range }: AnalysisProps) => {
  const ship = useShipMethodCosts(range);
  return (
    <div className="doodle-card p-6">
      <h2 className="font-doodle text-xl font-bold text-doodle-text">Ship methods</h2>
      <p className="font-doodle text-sm text-doodle-text/60 mb-2">
        Freight charged to customers on sales orders against freight paid to suppliers on purchase orders.
      </p>
      {ship.isLoading ? (
        <ChartSkeleton />
      ) : ship.error || !ship.data ? (
        <ErrorNote error={ship.error} />
      ) : (
        <>
          <PeriodNote period={ship.data.period} />
          <div className="grid grid-cols-3 gap-3 mb-4">
            <Stat label="Freight in sales" value={formatUsd(ship.data.salesFreightUsd)} tone="good" />
            <Stat label="PO freight paid" value={formatUsd(ship.data.purchaseFreightUsd)} tone="bad" />
            <Stat
              label="Net freight"
              value={formatUsd(ship.data.salesFreightUsd - ship.data.purchaseFreightUsd)}
              tone={ship.data.salesFreightUsd < ship.data.purchaseFreightUsd ? "bad" : "good"}
            />
          </div>
          <ResponsiveContainer width="100%" height={260}>
            <BarChart data={ship.data.rows}>
              <CartesianGrid strokeDasharray="3 3" vertical={false} />
              <XAxis dataKey="name" tick={{ fontSize: 11 }} />
              <YAxis tickFormatter={(v) => formatUsdCompact(v)} width={70} />
              <Tooltip formatter={(v: number) => formatUsd(v)} />
              <Legend />
              <Bar dataKey="salesFreightUsd" name="Freight in sales" fill={GREEN} />
              <Bar dataKey="purchaseFreightUsd" name="PO freight" fill={RED} />
            </BarChart>
          </ResponsiveContainer>
          <table className="w-full font-doodle text-sm mt-4">
            <thead>
              <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/30">
                <th className={th}>Ship method</th>
                <th className={`${th} text-right`}>Base / rate</th>
                <th className={`${th} text-right`}>Sales orders</th>
                <th className={`${th} text-right`}>Sales freight</th>
                <th className={`${th} text-right`}>Purchase orders</th>
                <th className={`${th} text-right`}>PO freight</th>
              </tr>
            </thead>
            <tbody>
              {ship.data.rows.map((r) => (
                <tr key={r.shipMethodId} className="border-b border-dashed border-doodle-text/20">
                  <td className={td}>{r.name}</td>
                  <td className={`${td} text-right`}>
                    {formatUsd(r.shipBase)} / {formatUsd(r.shipRate)}
                  </td>
                  <td className={`${td} text-right`}>{r.salesOrders.toLocaleString()}</td>
                  <td className={`${td} text-right`}>{formatUsd(r.salesFreightUsd)}</td>
                  <td className={`${td} text-right`}>{r.purchaseOrders.toLocaleString()}</td>
                  <td className={`${td} text-right`}>{formatUsd(r.purchaseFreightUsd)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </>
      )}
    </div>
  );
};

// ── Stores ───────────────────────────────────────────────────────────────────

const STORE_SORTS: { value: StoreSort; label: string }[] = [
  { value: "gross-profit", label: "Gross profit" },
  { value: "revenue", label: "Revenue" },
  { value: "unshipped", label: "Unshipped value" },
];

const StoresPanel = ({ range, onLedger, onAction }: AnalysisProps) => {
  const [sort, setSort] = React.useState<StoreSort>("gross-profit");
  const stores = useStoreProfitability(range, sort);
  return (
    <div className="doodle-card p-6">
      <div className="flex flex-wrap items-end justify-between gap-3 mb-2">
        <div>
          <h2 className="font-doodle text-xl font-bold text-doodle-text">B2B stores</h2>
          <p className="font-doodle text-sm text-doodle-text/60">
            Profitability and cash tied up in unshipped orders per reseller. Click a store to see its cash entries.
          </p>
        </div>
        <label className="font-doodle text-sm flex flex-col gap-1">
          Sort by
          <select
            value={sort}
            onChange={(e) => setSort(e.target.value as StoreSort)}
            className="border-2 border-doodle-text bg-white px-2 py-1"
            aria-label="Store sort"
          >
            {STORE_SORTS.map((s) => (
              <option key={s.value} value={s.value}>
                {s.label}
              </option>
            ))}
          </select>
        </label>
      </div>
      {stores.isLoading ? (
        <TableSkeleton rows={8} cols={6} />
      ) : stores.error || !stores.data ? (
        <ErrorNote error={stores.error} />
      ) : (
        <>
          <PeriodNote period={stores.data.period} />
          <div className="grid grid-cols-2 lg:grid-cols-4 gap-3 mb-4">
            <Stat label="Stores with orders" value={String(stores.data.storesWithOrders)} />
            <Stat label="On credit hold" value={String(stores.data.storesOnHold)} tone={stores.data.storesOnHold ? "bad" : undefined} />
            <Stat label="Revenue" value={formatUsd(stores.data.totalRevenueUsd)} tone="good" />
            <Stat label="Unshipped value" value={formatUsd(stores.data.totalUnshippedValueUsd)} />
          </div>
          {stores.data.rows.length === 0 ? (
            <p className="font-doodle text-doodle-text/60">No store orders in this period.</p>
          ) : (
            <div className="overflow-x-auto">
              <table className="w-full font-doodle text-sm">
                <thead>
                  <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/30">
                    <th className={th}>Store</th>
                    <th className={`${th} text-right`}>Orders</th>
                    <th className={`${th} text-right`}>Revenue</th>
                    <th className={`${th} text-right`}>Gross profit</th>
                    <th className={`${th} text-right`}>Unshipped</th>
                    <th className={th}>Actions</th>
                  </tr>
                </thead>
                <tbody>
                  {stores.data.rows.map((s) => (
                    <tr key={s.storeId} className={`border-b border-dashed border-doodle-text/20 ${s.creditHold ? "bg-doodle-yellow/10" : ""}`}>
                      <td className={td}>
                        <LinkButton
                          onClick={() => onLedger({ storeId: String(s.storeId), ...ledgerRange(range) })}
                          title="Show ledger entries for this store"
                        >
                          {s.storeName}
                        </LinkButton>
                        {s.creditHold && (
                          <span
                            className="ml-2 text-[10px] border border-doodle-accent text-doodle-accent px-1 inline-flex items-center gap-0.5"
                            title={s.holdReason ?? undefined}
                            data-testid={`credit-hold-${s.storeId}`}
                          >
                            <Lock className="w-2.5 h-2.5" /> Credit hold
                          </span>
                        )}
                        <span className="block text-xs text-doodle-text/50">{s.territoryName ?? "—"}</span>
                      </td>
                      <td className={`${td} text-right`}>{s.orders.toLocaleString()}</td>
                      <td className={`${td} text-right`}>{formatUsd(s.revenueUsd)}</td>
                      <td className={`${td} text-right ${s.grossProfitUsd < 0 ? "text-doodle-accent" : ""}`}>{formatUsd(s.grossProfitUsd)}</td>
                      <td className={`${td} text-right`}>
                        {formatUsd(s.unshippedValueUsd)}
                        <span className="block text-xs text-doodle-text/50">
                          {s.unshippedOrders} orders{s.oldestUnshippedDays != null ? ` · oldest ${s.oldestUnshippedDays}d` : ""}
                        </span>
                      </td>
                      <td className={td}>
                        <FinanceWriteButton
                          className={actionButton}
                          onClick={() =>
                            onAction({ kind: "store-credit-hold", storeId: s.storeId, storeName: s.storeName, creditHold: s.creditHold })
                          }
                        >
                          {s.creditHold ? <Unlock className="w-3 h-3" /> : <Lock className="w-3 h-3" />}
                          {s.creditHold ? "Release hold" : "Credit hold"}
                        </FinanceWriteButton>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </>
      )}
    </div>
  );
};

// ── Payroll ──────────────────────────────────────────────────────────────────

const PayrollPanel = ({ range, onLedger }: AnalysisProps) => {
  const payroll = usePayrollSummary(range);
  return (
    <div className="doodle-card p-6">
      <h2 className="font-doodle text-xl font-bold text-doodle-text">Payroll by department</h2>
      <p className="font-doodle text-sm text-doodle-text/60 mb-2">
        Headcount and pay aggregated by department (no individual salaries). Pay decisions belong to HR.
      </p>
      {payroll.isLoading ? (
        <>
          <KpiSkeleton count={4} />
          <TableSkeleton rows={8} cols={6} />
        </>
      ) : payroll.error || !payroll.data ? (
        <ErrorNote error={payroll.error} />
      ) : (
        <>
          <PeriodNote period={payroll.data.period} />
          <div className="grid grid-cols-2 lg:grid-cols-4 gap-3 mb-4">
            <Stat label="Headcount" value={payroll.data.headcount.toLocaleString()} />
            <Stat label="Annualised pay" value={formatUsd(payroll.data.annualisedPayUsd)} />
            <Stat label="Payroll paid (ledger)" value={formatUsd(Math.abs(payroll.data.ledgerPayrollUsd))} tone="bad" />
            <Stat label="Pay changes" value={payroll.data.payChangesInPeriod.toLocaleString()} />
          </div>
          <table className="w-full font-doodle text-sm">
            <thead>
              <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/30">
                <th className={th}>Department</th>
                <th className={`${th} text-right`}>Headcount</th>
                <th className={`${th} text-right`}>Annualised pay</th>
                <th className={`${th} text-right`}>Avg hourly</th>
                <th className={`${th} text-right`}>Pay changes</th>
                <th className={`${th} text-right`}>Ledger payroll</th>
              </tr>
            </thead>
            <tbody>
              {payroll.data.departments.map((d) => (
                <tr key={d.department} className="border-b border-dashed border-doodle-text/20">
                  <td className={td}>
                    <LinkButton
                      onClick={() => onLedger({ category: "Payroll", department: d.department, ...ledgerRange(range) })}
                      title="Show payroll ledger entries for this department"
                    >
                      {d.department}
                    </LinkButton>
                    <span className="block text-xs text-doodle-text/50">{d.groupName ?? ""}</span>
                  </td>
                  <td className={`${td} text-right`}>{d.headcount.toLocaleString()}</td>
                  <td className={`${td} text-right`}>{formatUsd(d.annualisedPayUsd)}</td>
                  <td className={`${td} text-right`}>{formatUsd(d.avgHourlyRate)}</td>
                  <td className={`${td} text-right`}>{d.payChangesInPeriod}</td>
                  <td className={`${td} text-right`}>{formatUsd(Math.abs(d.ledgerPayrollUsd))}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </>
      )}
    </div>
  );
};

// ── Analysis tab ─────────────────────────────────────────────────────────────

export const FinanceAnalysis = ({ range, onLedger }: { range: DateRange; onLedger: (filter: LedgerFilter) => void }) => {
  const [section, setSection] = React.useState("products");
  const [target, setTarget] = React.useState<FinanceActionTarget | null>(null);
  const props: AnalysisProps = { range, onLedger, onAction: setTarget };
  return (
    <div>
      <Tabs value={section} onValueChange={setSection}>
        <TabsList className="mb-4 flex-wrap h-auto" aria-label="Analysis sections">
          <TabsTrigger value="products">Product margins</TabsTrigger>
          <TabsTrigger value="promotions">Promotions</TabsTrigger>
          <TabsTrigger value="ship-methods">Ship methods</TabsTrigger>
          <TabsTrigger value="stores">Stores</TabsTrigger>
          <TabsTrigger value="payroll">Payroll</TabsTrigger>
        </TabsList>
        <TabsContent value="products">
          <ProductMarginsPanel {...props} />
        </TabsContent>
        <TabsContent value="promotions">
          <PromotionsPanel {...props} />
        </TabsContent>
        <TabsContent value="ship-methods">
          <ShipMethodsPanel {...props} />
        </TabsContent>
        <TabsContent value="stores">
          <StoresPanel {...props} />
        </TabsContent>
        <TabsContent value="payroll">
          <PayrollPanel {...props} />
        </TabsContent>
      </Tabs>
      <p className="font-doodle text-xs text-doodle-text/50 mt-2 flex items-center gap-1">
        <ListFilter className="w-3 h-3" /> Links open the ledger filtered to the same date range.
      </p>
      <FinanceActionDialog target={target} onClose={() => setTarget(null)} />
    </div>
  );
};

