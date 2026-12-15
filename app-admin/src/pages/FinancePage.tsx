import React from "react";
import {
  Bar,
  BarChart,
  CartesianGrid,
  Cell,
  ComposedChart,
  Legend,
  Line,
  ReferenceLine,
  ResponsiveContainer,
  Tooltip,
  XAxis,
  YAxis,
} from "recharts";
import {
  AlertTriangle,
  ArrowDownRight,
  ArrowUpRight,
  ChevronRight,
  Info,
  Landmark,
  Lightbulb,
  ListFilter,
  Loader2,
  Plus,
  Search,
  X,
} from "lucide-react";
import AdminHeader from "@/components/AdminHeader";
import Footer from "@/components/Footer";
import { ChartSkeleton, KpiSkeleton, TableSkeleton } from "@/components/LoadingSkeletons";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Can } from "@/components/Can";
import { useToast } from "@/hooks/use-toast";
import { Scopes } from "@/lib/permissions";
import { buildInsights, buildWaterfall, nextDimension } from "@/lib/financeInsights";
import { FinanceAnalysis } from "@/components/finance/FinanceAnalysis";
import { FinanceAgentTab } from "@/components/finance/FinanceAgentTab";
import {
  useCashBreakdown,
  useCashFlow,
  useCashLedger,
  useFinanceOverview,
  useLedgerEntry,
  usePostAdjustment,
  useWorkingCapital,
} from "@/hooks/useFinance";
import {
  CASH_CATEGORIES,
  CATEGORY_LABELS,
  DIMENSIONS,
  drillFilter,
  formatUsd,
  formatUsdCompact,
  type DateRange,
  type Dimension,
  type Direction,
  type LedgerEntry,
  type LedgerFilter,
} from "@/services/financeService";
import { useSearchParams } from "react-router-dom";

const FINANCE_TABS = ["overview", "cashflow", "explore", "working-capital", "ledger", "analysis", "agent"];

const GREEN = "hsl(var(--doodle-green))";
const RED = "hsl(var(--doodle-accent))";
const BLUE = "hsl(var(--doodle-blue))";

const ErrorCard = ({ error }: { error: unknown }) => (
  <div className="doodle-card p-6 flex items-center gap-2 text-doodle-accent font-doodle" role="alert">
    <AlertTriangle className="w-5 h-5" />
    {error instanceof Error ? error.message : "Could not load finance data."}
  </div>
);

const Kpi = ({ label, value, tone, hint }: { label: string; value: number; tone?: "good" | "bad"; hint?: string }) => (
  <div className="doodle-card p-4">
    <p className="font-doodle text-xs uppercase tracking-wide text-doodle-text/60">{label}</p>
    <p
      className={`font-doodle text-2xl font-bold ${
        tone === "bad" ? "text-doodle-accent" : tone === "good" ? "text-doodle-green" : "text-doodle-text"
      }`}
    >
      {formatUsd(value)}
    </p>
    {hint && <p className="font-doodle text-xs text-doodle-text/50 mt-1">{hint}</p>}
  </div>
);

const formatWhen = (iso: string | null) => (iso ? new Date(iso + (iso.endsWith("Z") ? "" : "Z")).toLocaleString() : "—");

// ── Overview: waterfall + insights ───────────────────────────────────────────

const OverviewTab = ({ onExplore }: { onExplore: (filter: LedgerFilter, dimension: Dimension) => void }) => {
  const overview = useFinanceOverview();
  const wc = useWorkingCapital();
  if (overview.isLoading) return <ChartSkeleton />;
  if (overview.error || !overview.data) return <ErrorCard error={overview.error} />;

  const steps = buildWaterfall(overview.data);
  const insights = buildInsights(overview.data, wc.data);

  return (
    <div className="grid grid-cols-1 xl:grid-cols-3 gap-6">
      <div className="doodle-card p-6 xl:col-span-2">
        <h2 className="font-doodle text-xl font-bold text-doodle-text">Where did the cash go?</h2>
        <p className="font-doodle text-sm text-doodle-text/60 mb-4">
          From the opening balance to today, by cash category. Click a bar to explore it.
        </p>
        <ResponsiveContainer width="100%" height={360}>
          <BarChart data={steps} margin={{ top: 8, right: 16, left: 16, bottom: 48 }}>
            <CartesianGrid strokeDasharray="3 3" vertical={false} />
            <XAxis dataKey="label" angle={-25} textAnchor="end" interval={0} tick={{ fontSize: 11 }} />
            <YAxis tickFormatter={(v) => formatUsdCompact(v)} width={80} />
            <ReferenceLine y={0} stroke="hsl(var(--doodle-text))" />
            <Tooltip
              formatter={(_: unknown, __: unknown, item: { payload?: { delta: number } }) => [
                formatUsd(item.payload?.delta ?? 0),
                "Amount",
              ]}
            />
            <Bar
              dataKey="range"
              cursor="pointer"
              onClick={(step: { category?: string | null }) => {
                if (step.category)
                  onExplore({ category: step.category }, nextDimension("category", step.category) ?? "sourceType");
              }}
            >
              {steps.map((s) => (
                <Cell key={s.label} fill={s.kind === "total" ? BLUE : s.kind === "inflow" ? GREEN : RED} />
              ))}
            </Bar>
          </BarChart>
        </ResponsiveContainer>
      </div>

      <div className="space-y-6">
        <div className="doodle-card p-6">
          <h2 className="font-doodle text-xl font-bold text-doodle-text flex items-center gap-2 mb-3">
            <Lightbulb className="w-5 h-5 text-doodle-yellow" /> What the numbers say
          </h2>
          {insights.length === 0 ? (
            <p className="font-doodle text-sm text-doodle-text/60">No cash activity has been recorded yet.</p>
          ) : (
            <ul className="space-y-2">
              {insights.map((i) => (
                <li key={i.text} className="font-doodle text-sm flex gap-2">
                  {i.tone === "warning" ? (
                    <AlertTriangle className="w-4 h-4 shrink-0 text-doodle-accent mt-0.5" />
                  ) : (
                    <Info className={`w-4 h-4 shrink-0 mt-0.5 ${i.tone === "good" ? "text-doodle-green" : "text-doodle-blue"}`} />
                  )}
                  <span>{i.text}</span>
                </li>
              ))}
            </ul>
          )}
        </div>
        <div className="doodle-card p-6">
          <h2 className="font-doodle text-lg font-bold text-doodle-text mb-2">Accounts</h2>
          <table className="w-full font-doodle text-sm">
            <tbody>
              {overview.data.accounts.map((a) => (
                <tr key={a.currencyCode} className="border-b border-dashed border-doodle-text/20">
                  <td className="py-1.5">{a.currencyCode}</td>
                  <td className="py-1.5 text-right">{a.balance.toLocaleString(undefined, { maximumFractionDigits: 0 })}</td>
                  <td className={`py-1.5 text-right ${a.balanceUsd < 0 ? "text-doodle-accent" : ""}`}>{formatUsd(a.balanceUsd)}</td>
                </tr>
              ))}
            </tbody>
          </table>
          <p className="font-doodle text-xs text-doodle-text/50 mt-2">
            {overview.data.entryCount.toLocaleString()} ledger entries · last activity {formatWhen(overview.data.lastActivityAt)}
          </p>
        </div>
      </div>
    </div>
  );
};

// ── Cash flow over time ──────────────────────────────────────────────────────

const CashFlowTab = ({ range }: { range: DateRange }) => {
  const [bucket, setBucket] = React.useState("auto");
  const flow = useCashFlow(bucket, range);
  if (flow.isLoading) return <ChartSkeleton />;
  if (flow.error || !flow.data) return <ErrorCard error={flow.error} />;

  const fmt = (iso: string) => {
    const d = new Date(iso + (iso.endsWith("Z") ? "" : "Z"));
    return flow.data!.bucket === "hour" ? d.toLocaleString(undefined, { day: "numeric", hour: "numeric" }) : d.toLocaleDateString();
  };
  const data = flow.data.buckets.map((b) => ({ ...b, label: fmt(b.bucketStart), outflowNeg: -b.outflowUsd }));

  return (
    <div className="doodle-card p-6">
      <div className="flex flex-wrap items-center justify-between gap-3 mb-4">
        <div>
          <h2 className="font-doodle text-xl font-bold text-doodle-text">Cash in vs. cash out</h2>
          <p className="font-doodle text-sm text-doodle-text/60">
            Bars show money received and paid per {flow.data.bucket}; the line is the closing cash balance.
          </p>
        </div>
        <label className="font-doodle text-sm flex items-center gap-2">
          Group by
          <select value={bucket} onChange={(e) => setBucket(e.target.value)} className="border-2 border-doodle-text bg-white px-2 py-1">
            <option value="auto">Auto</option>
            <option value="hour">Hour</option>
            <option value="day">Day</option>
            <option value="week">Week</option>
          </select>
        </label>
      </div>
      {data.length === 0 ? (
        <p className="font-doodle text-doodle-text/60">No cash movements in this period.</p>
      ) : (
        <ResponsiveContainer width="100%" height={380}>
          <ComposedChart data={data} margin={{ top: 8, right: 16, left: 16, bottom: 8 }} stackOffset="sign">
            <CartesianGrid strokeDasharray="3 3" vertical={false} />
            <XAxis dataKey="label" tick={{ fontSize: 11 }} minTickGap={16} />
            <YAxis tickFormatter={(v) => formatUsdCompact(v)} width={80} />
            <ReferenceLine y={0} stroke="hsl(var(--doodle-text))" />
            <Tooltip formatter={(v: number) => formatUsd(Math.abs(v))} />
            <Legend />
            <Bar dataKey="inflowUsd" name="Cash in" fill={GREEN} stackId="flow" />
            <Bar dataKey="outflowNeg" name="Cash out" fill={RED} stackId="flow" />
            <Line dataKey="closingBalanceUsd" name="Cash balance" stroke={BLUE} strokeWidth={2} dot={false} type="monotone" />
          </ComposedChart>
        </ResponsiveContainer>
      )}
    </div>
  );
};

// ── Explore: slice-and-dice breakdown with drill-down ────────────────────────

interface DrillStep {
  dimension: Dimension;
  label: string;
}

const describeFilter = (filter: LedgerFilter, path: DrillStep[]) =>
  path.length > 0 ? path.map((p) => p.label).join(" › ") : filter.category ? CATEGORY_LABELS[filter.category] : "All cash";

const ExploreTab = ({
  initial,
  onShowEntries,
}: {
  initial: { filter: LedgerFilter; dimension: Dimension; path: DrillStep[] };
  onShowEntries: (filter: LedgerFilter) => void;
}) => {
  const [direction, setDirection] = React.useState<Direction>(initial.filter.direction ?? "out");
  const [dimension, setDimension] = React.useState<Dimension>(initial.dimension);
  const [filter, setFilter] = React.useState<LedgerFilter>(initial.filter);
  const [path, setPath] = React.useState<DrillStep[]>(initial.path);

  React.useEffect(() => {
    setFilter(initial.filter);
    setDimension(initial.dimension);
    setPath(initial.path);
    if (initial.filter.direction) setDirection(initial.filter.direction);
  }, [initial]);

  const breakdown = useCashBreakdown(dimension, direction, filter);

  const reset = () => {
    setFilter({});
    setPath([]);
    setDimension("category");
  };

  const drill = (row: { key: string | null; label: string }) => {
    const next = drillFilter(filter, dimension, direction, row);
    if (!next) return;
    const following = nextDimension(dimension, row.key);
    setPath([...path, { dimension, label: row.label }]);
    setFilter(next);
    if (following) setDimension(following);
    else onShowEntries(next);
  };

  const rows = breakdown.data ? [...breakdown.data.rows, ...(breakdown.data.other ? [breakdown.data.other] : [])] : [];

  return (
    <div className="doodle-card p-6">
      <div className="flex flex-wrap items-end gap-4 mb-4">
        <div className="flex border-2 border-doodle-text" role="group" aria-label="Direction">
          {(["out", "in"] as const).map((d) => (
            <button
              key={d}
              onClick={() => {
                setDirection(d);
                reset();
              }}
              className={`font-doodle px-3 py-1.5 flex items-center gap-1 ${
                direction === d ? (d === "out" ? "bg-doodle-accent text-white" : "bg-doodle-green text-white") : "bg-white"
              }`}
              aria-pressed={direction === d}
            >
              {d === "out" ? <ArrowDownRight className="w-4 h-4" /> : <ArrowUpRight className="w-4 h-4" />}
              {d === "out" ? "Money out" : "Money in"}
            </button>
          ))}
        </div>
        <label className="font-doodle text-sm flex flex-col gap-1">
          Break down by
          <select
            value={dimension}
            onChange={(e) => setDimension(e.target.value as Dimension)}
            className="border-2 border-doodle-text bg-white px-2 py-1"
          >
            {DIMENSIONS.map((d) => (
              <option key={d.key} value={d.key}>
                {d.label}
              </option>
            ))}
          </select>
        </label>
        <button
          className="doodle-button font-doodle text-sm flex items-center gap-1"
          onClick={() => onShowEntries({ ...filter, direction })}
        >
          <ListFilter className="w-4 h-4" /> View entries
        </button>
      </div>

      <nav aria-label="Drill path" className="font-doodle text-sm flex flex-wrap items-center gap-1 mb-4">
        <button className="underline text-doodle-blue" onClick={reset}>
          All {direction === "out" ? "outflows" : "inflows"}
        </button>
        {path.map((step, i) => (
          <React.Fragment key={`${step.dimension}-${i}`}>
            <ChevronRight className="w-3 h-3 text-doodle-text/40" />
            <span className={i === path.length - 1 ? "font-bold" : ""}>{step.label}</span>
          </React.Fragment>
        ))}
        {path.length > 0 && (
          <button className="ml-2 text-doodle-text/50 hover:text-doodle-accent" onClick={reset} aria-label="Clear drill path">
            <X className="w-4 h-4" />
          </button>
        )}
      </nav>

      {breakdown.isLoading ? (
        <ChartSkeleton />
      ) : breakdown.error || !breakdown.data ? (
        <ErrorCard error={breakdown.error} />
      ) : rows.length === 0 ? (
        <p className="font-doodle text-doodle-text/60">No matching cash movements.</p>
      ) : (
        <div className="grid grid-cols-1 lg:grid-cols-2 gap-6">
          <ResponsiveContainer width="100%" height={Math.max(220, rows.length * 34)}>
            <BarChart data={rows} layout="vertical" margin={{ left: 8, right: 24 }}>
              <CartesianGrid strokeDasharray="3 3" horizontal={false} />
              <XAxis type="number" tickFormatter={(v) => formatUsdCompact(v)} />
              <YAxis type="category" dataKey="label" width={170} tick={{ fontSize: 11 }} />
              <Tooltip formatter={(v: number) => formatUsd(v)} />
              <Bar
                dataKey="amountUsd"
                name={direction === "out" ? "Paid out" : "Received"}
                fill={direction === "out" ? RED : GREEN}
                cursor="pointer"
                onClick={(row: { key: string | null; label: string }) => drill(row)}
              />
            </BarChart>
          </ResponsiveContainer>
          <div>
            <p className="font-doodle text-sm text-doodle-text/70 mb-2">
              {describeFilter(filter, path)}: {formatUsd(breakdown.data.totalUsd)} across{" "}
              {breakdown.data.totalEntries.toLocaleString()} entries
            </p>
            <table className="w-full font-doodle text-sm">
              <thead>
                <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/30">
                  <th className="py-1">{DIMENSIONS.find((d) => d.key === dimension)?.label}</th>
                  <th className="py-1 text-right">Amount</th>
                  <th className="py-1 text-right">Share</th>
                  <th className="py-1 text-right">Entries</th>
                </tr>
              </thead>
              <tbody>
                {rows.map((row) => (
                  <tr key={`${row.key}-${row.label}`} className="border-b border-dashed border-doodle-text/20">
                    <td className="py-1.5">
                      {row.key != null ? (
                        <button className="text-left underline decoration-dotted hover:text-doodle-accent" onClick={() => drill(row)}>
                          {row.label}
                        </button>
                      ) : (
                        <span className="text-doodle-text/60">{row.label}</span>
                      )}
                    </td>
                    <td className="py-1.5 text-right">{formatUsd(row.amountUsd)}</td>
                    <td className="py-1.5 text-right">{Math.round(row.share * 100)}%</td>
                    <td className="py-1.5 text-right">{row.entryCount.toLocaleString()}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}
    </div>
  );
};

// ── Working capital ──────────────────────────────────────────────────────────

const WorkingCapitalTab = () => {
  const wc = useWorkingCapital();
  if (wc.isLoading) return <KpiSkeleton count={6} />;
  if (wc.error || !wc.data) return <ErrorCard error={wc.error} />;
  const d = wc.data;
  const hours = (h: number | null) => (h == null ? "—" : h < 48 ? `${h.toFixed(1)} h` : `${(h / 24).toFixed(1)} days`);

  return (
    <div className="space-y-6">
      <div className="grid grid-cols-2 lg:grid-cols-3 gap-4">
        <Kpi label="Cash" value={d.cashUsd} tone={d.cashUsd < 0 ? "bad" : "good"} />
        <Kpi label="Finished goods inventory" value={d.finishedGoodsInventoryUsd} hint="At standard cost" />
        <Kpi label="Component inventory" value={d.componentInventoryUsd} hint="At standard cost" />
        <Kpi
          label="Paid, not yet received"
          value={d.paidPurchasesInTransitUsd}
          hint={`${d.paidPurchaseOrdersInTransit} approved purchase orders`}
        />
        <Kpi label="Unshipped sales orders" value={d.unshippedOrderValueUsd} hint={`${d.unshippedOrderCount} orders awaiting shipment`} />
        <Kpi
          label="Simulated revenue vs. procurement"
          value={d.simulatedRevenueUsd - d.simulatedProcurementUsd}
          tone={d.simulatedRevenueUsd < d.simulatedProcurementUsd ? "bad" : "good"}
          hint={`${formatUsdCompact(d.simulatedRevenueUsd)} in · ${formatUsdCompact(d.simulatedProcurementUsd)} out`}
        />
      </div>
      <div className="grid grid-cols-1 lg:grid-cols-2 gap-6">
        <div className="doodle-card p-6">
          <h2 className="font-doodle text-lg font-bold text-doodle-text mb-1">Timing gap</h2>
          <p className="font-doodle text-sm text-doodle-text/60 mb-4">
            Suppliers are paid when a purchase order is approved; customers pay when their order ships.
          </p>
          <dl className="font-doodle grid grid-cols-2 gap-3">
            <dt className="text-doodle-text/70">Order placed → cash received</dt>
            <dd className="font-bold text-right">{hours(d.avgHoursOrderToCash)}</dd>
            <dt className="text-doodle-text/70">Supplier paid → goods received</dt>
            <dd className="font-bold text-right">{hours(d.avgHoursPaidBeforeReceipt)}</dd>
          </dl>
          <p className="font-doodle text-xs text-doodle-text/50 mt-3">Averages over the last 30 days.</p>
        </div>
        <div className="doodle-card p-6">
          <h2 className="font-doodle text-lg font-bold text-doodle-text mb-3">Unshipped orders by age</h2>
          {d.unshippedAging.length === 0 ? (
            <p className="font-doodle text-sm text-doodle-text/60">No unshipped orders.</p>
          ) : (
            <ResponsiveContainer width="100%" height={220}>
              <BarChart data={d.unshippedAging}>
                <CartesianGrid strokeDasharray="3 3" vertical={false} />
                <XAxis dataKey="label" />
                <YAxis tickFormatter={(v) => formatUsdCompact(v)} width={70} />
                <Tooltip formatter={(v: number) => formatUsd(v)} />
                <Bar dataKey="amountUsd" name="Order value" fill={BLUE} />
              </BarChart>
            </ResponsiveContainer>
          )}
        </div>
      </div>
    </div>
  );
};

// ── Ledger explorer ──────────────────────────────────────────────────────────

const FILTER_LABELS: Partial<Record<keyof LedgerFilter, string>> = {
  vendorId: "Vendor",
  productId: "Product",
  productCategoryId: "Product category",
  productSubcategoryId: "Subcategory",
  employeeId: "Employee",
  locationId: "Work centre",
  territoryId: "Territory",
  storeId: "Store",
  salesOrderId: "Sales order",
  purchaseOrderId: "Purchase order",
  workOrderId: "Work order",
  sourceType: "Source",
  department: "Department",
  territoryGroup: "Territory group",
  channel: "Channel",
  currency: "Currency",
};

const LedgerTab = ({ filter, onFilterChange }: { filter: LedgerFilter; onFilterChange: (f: LedgerFilter) => void }) => {
  const [search, setSearch] = React.useState(filter.search ?? "");
  const [selected, setSelected] = React.useState<number | null>(null);
  const [adjusting, setAdjusting] = React.useState(false);
  const ledger = useCashLedger(filter);
  const first = ledger.data?.pages[0];
  const entries = ledger.data?.pages.flatMap((p) => p.items) ?? [];

  React.useEffect(() => setSearch(filter.search ?? ""), [filter.search]);

  const chips = (Object.keys(FILTER_LABELS) as (keyof LedgerFilter)[]).filter((k) => filter[k]);

  return (
    <div className="doodle-card p-6">
      <div className="flex flex-wrap items-end gap-3 mb-3">
        <label className="font-doodle text-sm flex flex-col gap-1">
          Category
          <select
            value={filter.category ?? ""}
            onChange={(e) => onFilterChange({ ...filter, category: e.target.value || undefined })}
            className="border-2 border-doodle-text bg-white px-2 py-1"
          >
            <option value="">All</option>
            {CASH_CATEGORIES.map((c) => (
              <option key={c} value={c}>
                {CATEGORY_LABELS[c]}
              </option>
            ))}
          </select>
        </label>
        <label className="font-doodle text-sm flex flex-col gap-1">
          Direction
          <select
            value={filter.direction ?? ""}
            onChange={(e) => onFilterChange({ ...filter, direction: (e.target.value || undefined) as Direction | undefined })}
            className="border-2 border-doodle-text bg-white px-2 py-1"
          >
            <option value="">In and out</option>
            <option value="in">Money in</option>
            <option value="out">Money out</option>
          </select>
        </label>
        <form
          className="flex items-end gap-2"
          onSubmit={(e) => {
            e.preventDefault();
            onFilterChange({ ...filter, search: search.trim() || undefined });
          }}
        >
          <label className="font-doodle text-sm flex flex-col gap-1">
            Search description / reference
            <input
              value={search}
              maxLength={100}
              onChange={(e) => setSearch(e.target.value)}
              className="border-2 border-doodle-text bg-white px-2 py-1"
              placeholder="e.g. PO-1234 or vendor name"
            />
          </label>
          <button type="submit" className="doodle-button p-2" aria-label="Search ledger">
            <Search className="w-4 h-4" />
          </button>
        </form>
        <Can scope={Scopes.FinanceWrite}>
          <button className="doodle-button font-doodle text-sm flex items-center gap-1 ml-auto" onClick={() => setAdjusting(true)}>
            <Plus className="w-4 h-4" /> Record adjustment
          </button>
        </Can>
      </div>

      {chips.length > 0 && (
        <div className="flex flex-wrap gap-2 mb-3">
          {chips.map((k) => (
            <span key={k} className="font-doodle text-xs border-2 border-doodle-text/40 px-2 py-0.5 flex items-center gap-1">
              {FILTER_LABELS[k]}: {String(filter[k])}
              <button aria-label={`Remove ${FILTER_LABELS[k]} filter`} onClick={() => onFilterChange({ ...filter, [k]: undefined })}>
                <X className="w-3 h-3" />
              </button>
            </span>
          ))}
        </div>
      )}

      {ledger.isLoading ? (
        <TableSkeleton rows={10} cols={5} />
      ) : ledger.error ? (
        <ErrorCard error={ledger.error} />
      ) : (
        <>
          <p className="font-doodle text-sm text-doodle-text/70 mb-2">
            {first?.matchCount.toLocaleString() ?? 0} matching entries · net {formatUsd(first?.matchTotalUsd ?? 0)}
          </p>
          <div className="overflow-x-auto">
            <table className="w-full font-doodle text-sm">
              <thead>
                <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/30">
                  <th className="py-1 pr-2">When</th>
                  <th className="py-1 pr-2">Category</th>
                  <th className="py-1 pr-2">Description</th>
                  <th className="py-1 pr-2">Counterparty</th>
                  <th className="py-1 text-right">Amount (USD)</th>
                </tr>
              </thead>
              <tbody>
                {entries.map((e) => (
                  <tr
                    key={e.ledgerEntryId}
                    className="border-b border-dashed border-doodle-text/20 hover:bg-doodle-text/5 cursor-pointer"
                    onClick={() => setSelected(e.ledgerEntryId)}
                  >
                    <td className="py-1.5 pr-2 whitespace-nowrap">{formatWhen(e.occurredAt)}</td>
                    <td className="py-1.5 pr-2">{CATEGORY_LABELS[e.category] ?? e.category}</td>
                    <td className="py-1.5 pr-2">{e.description}</td>
                    <td className="py-1.5 pr-2 text-doodle-text/70">
                      {e.vendorName ?? e.storeName ?? e.employeeName ?? e.locationName ?? e.channel ?? "—"}
                    </td>
                    <td className={`py-1.5 text-right ${e.amountUsd < 0 ? "text-doodle-accent" : "text-doodle-green"}`}>
                      {formatUsd(e.amountUsd)}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {ledger.hasNextPage && (
            <button
              className="doodle-button font-doodle text-sm mt-4 flex items-center gap-2"
              onClick={() => ledger.fetchNextPage()}
              disabled={ledger.isFetchingNextPage}
            >
              {ledger.isFetchingNextPage && <Loader2 className="w-4 h-4 animate-spin" />}
              Load more
            </button>
          )}
        </>
      )}

      <EntryDialog id={selected} onClose={() => setSelected(null)} onFilter={(f) => { setSelected(null); onFilterChange(f); }} />
      <AdjustmentDialog open={adjusting} onClose={() => setAdjusting(false)} />
    </div>
  );
};

const EntryDialog = ({ id, onClose, onFilter }: { id: number | null; onClose: () => void; onFilter: (f: LedgerFilter) => void }) => {
  const detail = useLedgerEntry(id);
  const e = detail.data?.entry;
  const facts: [string, React.ReactNode, LedgerFilter | null][] = e
    ? [
        ["Reference", e.referenceId, null],
        ["Category", CATEGORY_LABELS[e.category] ?? e.category, { category: e.category }],
        ["Source", e.sourceType, { sourceType: e.sourceType }],
        ["Amount", `${e.amountLocal.toLocaleString()} ${e.currencyCode} (${formatUsd(e.amountUsd)})`, null],
        ["Balance after", `${e.balanceAfter.toLocaleString()} ${e.currencyCode}`, null],
        ["Vendor", e.vendorName, e.vendorId ? { vendorId: String(e.vendorId) } : null],
        ["Product", e.productName, e.productId ? { productId: String(e.productId) } : null],
        ["Product category", e.categoryName && `${e.categoryName} › ${e.subcategoryName}`, e.productSubcategoryId ? { productSubcategoryId: String(e.productSubcategoryId) } : null],
        ["Sales order", e.salesOrderId, e.salesOrderId ? { salesOrderId: String(e.salesOrderId) } : null],
        ["Purchase order", e.purchaseOrderId, e.purchaseOrderId ? { purchaseOrderId: String(e.purchaseOrderId) } : null],
        ["Work order", e.workOrderId, e.workOrderId ? { workOrderId: String(e.workOrderId) } : null],
        ["Store", e.storeName, e.storeId ? { storeId: String(e.storeId) } : null],
        ["Territory", e.territoryName && `${e.territoryName} (${e.territoryGroup})`, e.territoryId ? { territoryId: String(e.territoryId) } : null],
        ["Work centre", e.locationName, e.locationId ? { locationId: String(e.locationId) } : null],
        ["Employee", e.employeeName && `${e.employeeName}${e.departmentName ? ` · ${e.departmentName}` : ""}`, e.employeeId ? { employeeId: String(e.employeeId) } : null],
      ]
    : [];

  return (
    <Dialog open={id != null} onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="max-w-2xl">
        <DialogHeader>
          <DialogTitle className="font-doodle">Ledger entry {id}</DialogTitle>
          <DialogDescription className="font-doodle">{e?.description ?? "Loading…"}</DialogDescription>
        </DialogHeader>
        {detail.isLoading ? (
          <TableSkeleton rows={6} cols={2} />
        ) : detail.error || !e ? (
          <ErrorCard error={detail.error} />
        ) : (
          <div className="space-y-4 max-h-[60vh] overflow-y-auto">
            <dl className="grid grid-cols-3 gap-x-4 gap-y-1 font-doodle text-sm">
              {facts
                .filter(([, value]) => value != null && value !== "")
                .map(([label, value, f]) => (
                  <React.Fragment key={label}>
                    <dt className="text-doodle-text/60">{label}</dt>
                    <dd className="col-span-2">
                      {f ? (
                        <button className="underline decoration-dotted hover:text-doodle-accent text-left" onClick={() => onFilter(f)}>
                          {value}
                        </button>
                      ) : (
                        value
                      )}
                    </dd>
                  </React.Fragment>
                ))}
            </dl>
            {detail.data!.related.length > 0 && (
              <div>
                <h3 className="font-doodle font-bold mb-1">Related cash movements</h3>
                <RelatedTable entries={detail.data!.related} />
              </div>
            )}
          </div>
        )}
      </DialogContent>
    </Dialog>
  );
};

const RelatedTable = ({ entries }: { entries: LedgerEntry[] }) => (
  <table className="w-full font-doodle text-sm">
    <tbody>
      {entries.map((r) => (
        <tr key={r.ledgerEntryId} className="border-b border-dashed border-doodle-text/20">
          <td className="py-1 pr-2 whitespace-nowrap">{formatWhen(r.occurredAt)}</td>
          <td className="py-1 pr-2">{r.description}</td>
          <td className={`py-1 text-right ${r.amountUsd < 0 ? "text-doodle-accent" : "text-doodle-green"}`}>{formatUsd(r.amountUsd)}</td>
        </tr>
      ))}
    </tbody>
  </table>
);

const AdjustmentDialog = ({ open, onClose }: { open: boolean; onClose: () => void }) => {
  const [amount, setAmount] = React.useState("");
  const [description, setDescription] = React.useState("");
  const post = usePostAdjustment();
  const { toast } = useToast();
  const value = Number(amount);
  const valid = Number.isFinite(value) && value !== 0 && Math.abs(value) <= 10_000_000 && description.trim().length > 0;

  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!valid) return;
    try {
      await post.mutateAsync({ amount: value, description: description.trim() });
      toast({ title: "Adjustment recorded", description: `${formatUsd(value)} posted to the USD account.` });
      setAmount("");
      setDescription("");
      onClose();
    } catch (err) {
      toast({ title: "Adjustment failed", description: err instanceof Error ? err.message : String(err), variant: "destructive" });
    }
  };

  return (
    <Dialog open={open} onOpenChange={(o) => !o && onClose()}>
      <DialogContent>
        <form onSubmit={submit}>
          <DialogHeader>
            <DialogTitle className="font-doodle">Record a cash adjustment</DialogTitle>
            <DialogDescription className="font-doodle">
              Posts a manual USD entry to the ledger (for example, a capital injection). Use a negative amount for a withdrawal.
            </DialogDescription>
          </DialogHeader>
          <div className="space-y-3 my-4 font-doodle">
            <label className="flex flex-col gap-1 text-sm">
              Amount (USD)
              <input
                type="number"
                step="0.01"
                value={amount}
                onChange={(e) => setAmount(e.target.value)}
                className="border-2 border-doodle-text px-2 py-1"
                required
              />
            </label>
            <label className="flex flex-col gap-1 text-sm">
              Reason
              <input
                value={description}
                maxLength={300}
                onChange={(e) => setDescription(e.target.value)}
                className="border-2 border-doodle-text px-2 py-1"
                required
              />
            </label>
          </div>
          <DialogFooter>
            <button type="button" className="doodle-button" onClick={onClose}>
              Cancel
            </button>
            <button type="submit" className="doodle-button doodle-button-primary flex items-center gap-2" disabled={!valid || post.isPending}>
              {post.isPending && <Loader2 className="w-4 h-4 animate-spin" />}
              Post adjustment
            </button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
};

// ── Page ─────────────────────────────────────────────────────────────────────

/** Shared period for Cash flow and Analysis; empty bounds let the API pick its default window. */
const DateRangeBar = ({ range, onChange }: { range: DateRange; onChange: (range: DateRange) => void }) => {
  const invalid = !!range.from && !!range.to && range.from > range.to;
  return (
    <div className="doodle-card p-3 mb-4 flex flex-wrap items-end gap-3 font-doodle text-sm" data-testid="finance-date-range">
      <label className="flex flex-col gap-1">
        From
        <input
          type="date"
          value={range.from ?? ""}
          max={range.to || undefined}
          onChange={(e) => onChange({ ...range, from: e.target.value || undefined })}
          className="border-2 border-doodle-text bg-white px-2 py-1"
        />
      </label>
      <label className="flex flex-col gap-1">
        To
        <input
          type="date"
          value={range.to ?? ""}
          min={range.from || undefined}
          onChange={(e) => onChange({ ...range, to: e.target.value || undefined })}
          className="border-2 border-doodle-text bg-white px-2 py-1"
        />
      </label>
      {(range.from || range.to) && (
        <button className="doodle-button px-2 py-1 text-xs" onClick={() => onChange({})}>
          Clear dates
        </button>
      )}
      <p className={`text-xs ${invalid ? "text-doodle-accent" : "text-doodle-text/60"}`}>
        {invalid
          ? "The start date is after the end date."
          : "Applies to Cash flow and Analysis. Leave blank for the default period."}
      </p>
    </div>
  );
};

const FinancePage = () => {
  const [searchParams, setSearchParams] = useSearchParams();
  const requestedTab = searchParams.get("tab");
  const tab = requestedTab && FINANCE_TABS.includes(requestedTab) ? requestedTab : "overview";
  const setTab = (next: string) =>
    setSearchParams(
      (current) => {
        const params = new URLSearchParams(current);
        if (next === "overview") params.delete("tab");
        else params.set("tab", next);
        return params;
      },
      { replace: true },
    );
  const [explore, setExplore] = React.useState<{ filter: LedgerFilter; dimension: Dimension; path: DrillStep[] }>({
    filter: {},
    dimension: "category",
    path: [],
  });
  const [ledgerFilter, setLedgerFilter] = React.useState<LedgerFilter>({});
  const [range, setRange] = React.useState<DateRange>({});
  // An inverted range is flagged in the bar and not sent to the API.
  const queryRange = range.from && range.to && range.from > range.to ? {} : range;
  const overview = useFinanceOverview();

  const openExplore = (filter: LedgerFilter, dimension: Dimension) => {
    const label = filter.category ? CATEGORY_LABELS[filter.category] ?? filter.category : "All";
    const category = overview.data?.categories.find((c) => c.category === filter.category);
    const direction: Direction = category && category.amountUsd > 0 ? "in" : "out";
    setExplore({ filter: { ...filter, direction }, dimension, path: filter.category ? [{ dimension: "category", label }] : [] });
    setTab("explore");
  };

  const showEntries = (filter: LedgerFilter) => {
    setLedgerFilter(filter);
    setTab("ledger");
  };

  return (
    <div className="min-h-screen flex flex-col">
      <AdminHeader />
      <main className="flex-1 pt-4">
        <section className="container mx-auto px-4 pb-8">
          <div className="doodle-card p-6 mb-6">
            <h1 className="font-doodle text-3xl font-bold text-doodle-text flex items-center gap-2">
              <Landmark className="w-7 h-7 text-doodle-accent" />
              Finance
            </h1>
            <p className="font-doodle text-sm text-doodle-text/60 mt-1">
              Cash position and every movement behind it, from the simulated business.
            </p>
          </div>

          {overview.isLoading ? (
            <KpiSkeleton count={5} />
          ) : overview.data ? (
            <div className="grid grid-cols-2 lg:grid-cols-5 gap-4 mb-6">
              <Kpi label="Cash position" value={overview.data.totalCashUsd} tone={overview.data.totalCashUsd < 0 ? "bad" : "good"} />
              <Kpi label="Opening balance" value={overview.data.openingCashUsd} />
              <Kpi label="Net change" value={overview.data.netChangeUsd} tone={overview.data.netChangeUsd < 0 ? "bad" : "good"} />
              <Kpi label="Cash in" value={overview.data.inflowUsd} tone="good" />
              <Kpi label="Cash out" value={overview.data.outflowUsd ? -overview.data.outflowUsd : 0} tone="bad" />
            </div>
          ) : null}

          <DateRangeBar range={range} onChange={setRange} />

          <Tabs value={tab} onValueChange={setTab}>
            <TabsList className="mb-4 flex-wrap h-auto">
              <TabsTrigger value="overview">Overview</TabsTrigger>
              <TabsTrigger value="cashflow">Cash flow</TabsTrigger>
              <TabsTrigger value="explore">Explore</TabsTrigger>
              <TabsTrigger value="working-capital">Working capital</TabsTrigger>
              <TabsTrigger value="ledger">Ledger</TabsTrigger>
              <TabsTrigger value="analysis">Analysis</TabsTrigger>
              <TabsTrigger value="agent">AI Finance Manager</TabsTrigger>
            </TabsList>
            <TabsContent value="overview">
              <OverviewTab onExplore={openExplore} />
            </TabsContent>
            <TabsContent value="cashflow">
              <CashFlowTab range={queryRange} />
            </TabsContent>
            <TabsContent value="explore">
              <ExploreTab initial={explore} onShowEntries={showEntries} />
            </TabsContent>
            <TabsContent value="working-capital">
              <WorkingCapitalTab />
            </TabsContent>
            <TabsContent value="ledger">
              <LedgerTab filter={ledgerFilter} onFilterChange={setLedgerFilter} />
            </TabsContent>
            <TabsContent value="analysis">
              <FinanceAnalysis range={queryRange} onLedger={showEntries} />
            </TabsContent>
            <TabsContent value="agent">
              <FinanceAgentTab />
            </TabsContent>
          </Tabs>
        </section>
      </main>
      <Footer />
    </div>
  );
};

export default FinancePage;
