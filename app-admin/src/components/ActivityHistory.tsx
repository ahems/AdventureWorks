import React from "react";
import { History, Info, Loader2 } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Tooltip, TooltipContent, TooltipProvider, TooltipTrigger } from "@/components/ui/tooltip";
import { useLiveUpdates } from "@/hooks/useLiveUpdates";
import {
  getActivityDetails, getActivityHistory, getActivityHistorySummary, historyFrom, type ActivityHistoryItem,
  type ActivityHistoryPage, type ActivityHistorySummary, type HistoryDuration, type ModelCostEstimate,
} from "@/services/utilityService";

type Feature = "shopping" | "promotions";

function label(key: string) {
  return key.replace(/([a-z])([A-Z])/g, "$1 $2").replace(/^./, c => c.toUpperCase());
}

function EvidenceValue({ value }: { value: unknown }): React.ReactNode {
  if (value == null) return <span className="text-muted-foreground">Not reported</span>;
  if (typeof value !== "object") return <span className="whitespace-pre-wrap break-words">{String(value)}</span>;
  if (Array.isArray(value)) return value.length ? (
    <ol className="space-y-3 list-decimal pl-5">
      {value.map((entry, index) => <li key={index}><EvidenceValue value={entry} /></li>)}
    </ol>
  ) : <span className="text-muted-foreground">None recorded</span>;
  if (!Object.keys(value).length) return <span className="text-muted-foreground">No allowlisted fields recorded</span>;
  return (
    <dl className="space-y-3">
      {Object.entries(value).map(([key, entry]) => (
        <div key={key}>
          <dt className="font-semibold text-foreground">{label(key)}</dt>
          <dd className="pl-3 border-l mt-1"><EvidenceValue value={entry} /></dd>
        </div>
      ))}
    </dl>
  );
}

function formatUsd(value: number) {
  if (value > 0 && value < 0.0001) return "<$0.0001";
  return `$${value.toLocaleString(undefined, { minimumFractionDigits: 4, maximumFractionDigits: value < 1 ? 4 : 2 })}`;
}

const rate = (value: number) => `$${value.toLocaleString(undefined, { maximumFractionDigits: 4 })}`;
const count = (value: unknown) => typeof value === "number" ? value.toLocaleString() : "—";
const USAGE_KEYS = ["model", "inputTokens", "outputTokens", "cachedTokens", "reasoningTokens", "durationMs", "estimatedCost"];

function InfoTip({ label: name, children }: { label: string; children: React.ReactNode }) {
  return (
    <TooltipProvider delayDuration={150}>
      <Tooltip>
        <TooltipTrigger asChild>
          <button type="button" aria-label={name} className="inline-flex align-middle ml-1 text-muted-foreground hover:text-foreground">
            <Info className="h-3 w-3" />
          </button>
        </TooltipTrigger>
        <TooltipContent className="max-w-xs text-xs">{children}</TooltipContent>
      </Tooltip>
    </TooltipProvider>
  );
}

function priceBasis(cost: ModelCostEstimate) {
  return `Estimated from current Azure list prices per 1M tokens (${cost.basis}): input ${rate(cost.inputPerMillion)}`
    + (cost.cachedInputPerMillion != null ? ` · cached input ${rate(cost.cachedInputPerMillion)}` : "")
    + ` · output ${rate(cost.outputPerMillion)}`
    + (cost.routerFeePerMillion != null ? ` · Model Router ${rate(cost.routerFeePerMillion)}` : "")
    + ". Not an invoice amount.";
}

/** Compact one-row usage table: model, token counts, duration and list-price estimate. */
function UsageTable({ usage }: { usage: Record<string, unknown> }) {
  const cost = usage.estimatedCost as ModelCostEstimate | undefined;
  const input = typeof usage.inputTokens === "number" ? usage.inputTokens : undefined;
  const output = typeof usage.outputTokens === "number" ? usage.outputTokens : undefined;
  const total = input != null || output != null ? (input ?? 0) + (output ?? 0) : undefined;
  const cells: [string, React.ReactNode][] = [
    ["Model", cost && cost.pricedModel !== usage.model ? `${String(usage.model ?? "—")} (${cost.pricedModel})` : String(usage.model ?? "—")],
    ["Input", count(input)],
    ["Cached", count(usage.cachedTokens)],
    ["Output", count(output)],
    ["Reasoning", count(usage.reasoningTokens)],
    ["Total", count(total)],
    ["Duration", typeof usage.durationMs === "number" ? `${(usage.durationMs / 1000).toFixed(1)}s` : "—"],
    ["Est. cost", cost ? formatUsd(cost.estimatedUsd) : "Price unavailable"],
  ];
  return (
    <div className="overflow-x-auto">
      <table aria-label="Reported model usage" className="text-xs border rounded w-full">
        <thead className="bg-muted/50">
          <tr>{cells.map(([name]) => (
            <th key={name} scope="col" className="px-2 py-1 text-left font-semibold whitespace-nowrap">
              {name}
              {name === "Est. cost" && cost && <InfoTip label="How the cost is estimated">{priceBasis(cost)}</InfoTip>}
            </th>
          ))}</tr>
        </thead>
        <tbody>
          <tr>{cells.map(([name, value]) => <td key={name} className="px-2 py-1 whitespace-nowrap tabular-nums">{value}</td>)}</tr>
        </tbody>
      </table>
    </div>
  );
}

function ActivityDetails({ feature, id }: { feature: Feature; id: string }) {
  const [data, setData] = React.useState<unknown>();
  const [error, setError] = React.useState<string>();
  React.useEffect(() => {
    let current = true;
    getActivityDetails(feature, id).then(
      result => { if (current) setData(result); },
      failure => { if (current) setError(failure instanceof Error ? failure.message : "Could not load activity details"); },
    );
    return () => { current = false; };
  }, [feature, id]);
  if (error) return <p role="alert" className="text-destructive">{error}</p>;
  if (data === undefined) return <p role="status"><Loader2 className="inline h-4 w-4 animate-spin" /> Loading evidence…</p>;
  const evidence = data && typeof data === "object" && !Array.isArray(data)
    ? (data as Record<string, unknown>).evidence : undefined;
  if (!evidence || typeof evidence !== "object" || Array.isArray(evidence))
    return <div className="bg-muted/30 rounded p-4 text-sm"><EvidenceValue value={data} /></div>;
  const usage = evidence as Record<string, unknown>;
  const rest = Object.fromEntries(Object.entries(usage).filter(([key]) => !USAGE_KEYS.includes(key)));
  return (
    <div className="bg-muted/30 rounded p-4 text-sm space-y-3">
      <UsageTable usage={usage} />
      <EvidenceValue value={{ ...(data as Record<string, unknown>), evidence: rest }} />
    </div>
  );
}

function HistoryEntry({ item, feature }: { item: ActivityHistoryItem; feature: Feature }) {
  const [expanded, setExpanded] = React.useState(false);
  return (
    <article className="border rounded-lg p-3 space-y-2">
      <div className="flex flex-wrap gap-2 justify-between">
        <strong>{item.title}</strong>
        <span className={item.status === "failed" ? "text-destructive" : "text-green-700"}>{item.status}</span>
      </div>
      <p className="text-xs text-muted-foreground">
        {new Date(item.at).toLocaleString()} · {item.category ?? "AI activity"}
        {item.durationMs != null && ` · ${(item.durationMs / 1000).toFixed(1)}s`}
        {item.usage && ` · ${count((item.usage.inputTokens ?? 0) + (item.usage.outputTokens ?? 0))} tokens`}
        {item.estimatedCost && ` · est. ${formatUsd(item.estimatedCost.estimatedUsd)}`}
      </p>
      {item.summary && <p className="text-sm whitespace-pre-wrap break-words">{item.summary}</p>}
      {item.hasDetails ? (
        <>
          <Button variant="outline" size="sm" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>
            {expanded ? "Hide details" : "View full activity"}
          </Button>
          {expanded && <ActivityDetails feature={feature} id={item.id} />}
        </>
      ) : <p className="text-xs text-muted-foreground">Legacy activity: detailed evidence was not recorded.</p>}
    </article>
  );
}

const DURATIONS: { value: HistoryDuration; label: string }[] = [
  { value: "hour", label: "Previous hour" },
  { value: "day", label: "Previous day" },
  { value: "all", label: "All" },
];

export default function ActivityHistory({ feature, showRecent = false }: { feature: Feature; showRecent?: boolean }) {
  const [open, setOpen] = React.useState(false);
  const [recent, setRecent] = React.useState<ActivityHistoryItem[]>([]);
  const [page, setPage] = React.useState<ActivityHistoryPage>({ items: [], nextCursor: null });
  const [summary, setSummary] = React.useState<ActivityHistorySummary | null>();
  const [cursors, setCursors] = React.useState<string[]>([]);
  const [status, setStatus] = React.useState("");
  const [duration, setDuration] = React.useState<HistoryDuration>("hour");
  const [loading, setLoading] = React.useState(true);
  const [error, setError] = React.useState<string>();
  const cursor = cursors.at(-1);
  const key = JSON.stringify([open, cursor, status, duration]);
  const currentKey = React.useRef(key);
  currentKey.current = key;
  const load = React.useCallback(async () => {
    const requestKey = key;
    // The window start is computed per request so pushed refreshes stay relative to now.
    const from = historyFrom(duration);
    if (open) getActivityHistorySummary(feature, { status, from }).then(
      result => { if (currentKey.current === requestKey) setSummary(result); },
      () => { if (currentKey.current === requestKey) setSummary(null); });
    try {
      const result = await getActivityHistory(feature, open
        ? { cursor, status, from, limit: 20 } : { limit: 5 });
      if (currentKey.current !== requestKey) return;
      if (open) setPage(result); else setRecent(result.items);
      setError(undefined);
    } catch (failure) {
      if (currentKey.current === requestKey)
        setError(failure instanceof Error ? failure.message : "Could not load activity history");
    } finally {
      if (currentKey.current === requestKey) setLoading(false);
    }
  }, [feature, open, cursor, status, duration, key]);
  useLiveUpdates([feature === "shopping" ? "shopping-simulator" : "promotions"], load, open || showRecent, undefined, key);
  const resetPage = () => { setCursors([]); setLoading(true); setPage({ items: [], nextCursor: null }); setSummary(undefined); };
  const changePage = (next: string[]) => { setCursors(next); setLoading(true); setPage({ items: [], nextCursor: null }); };
  return (
    <>
      {showRecent && (
        <Card className="doodle-card mb-6">
          <CardHeader><CardTitle className="text-lg">Recent Activity</CardTitle></CardHeader>
          <CardContent className="space-y-3">
            {loading && !open && <p role="status">Loading activity…</p>}
            {!recent.length && !loading && <p>No activity recorded yet.</p>}
            {recent.map(item => <HistoryEntry key={item.id} item={item} feature={feature} />)}
            {error && !open && <p role="alert" className="text-destructive">{error}</p>}
          </CardContent>
        </Card>
      )}
      <Button variant="outline" className="mb-6 gap-2" onClick={() => { resetPage(); setOpen(true); }}>
        <History className="w-4 h-4" /> Activity History
      </Button>
      <Dialog open={open} onOpenChange={setOpen}>
        <DialogContent className="max-w-4xl max-h-[90vh] flex flex-col">
          <DialogHeader>
            <DialogTitle>Activity History</DialogTitle>
            <DialogDescription>
              Saved for this demo environment’s lifetime, including across resets. Full recorded decision summaries,
              business evidence and reported metrics—not hidden reasoning. Sensitive customer fields are excluded.
            </DialogDescription>
          </DialogHeader>
          <div className="flex flex-wrap gap-3 items-end text-sm">
            <label>Status<select aria-label="History status" className="block border rounded p-2 bg-background"
              value={status} onChange={e => { setStatus(e.target.value); resetPage(); }}>
              <option value="">All</option><option value="completed">Completed</option><option value="failed">Failed attempts</option>
            </select></label>
            <label>Duration<select aria-label="History duration" className="block border rounded p-2 bg-background"
              value={duration} onChange={e => { setDuration(e.target.value as HistoryDuration); resetPage(); }}>
              {DURATIONS.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}
            </select></label>
            <div className="ml-auto text-right" aria-live="polite">
              <span className="block text-xs text-muted-foreground">Estimated cost for range</span>
              {summary === undefined ? <Loader2 className="inline h-4 w-4 animate-spin" aria-label="Loading cost total" />
                : summary === null ? <span>Unavailable</span>
                : <span data-testid="history-cost-total" className="font-semibold tabular-nums"
                    title="Sum of per-activity estimates from current Azure list prices; not an invoice amount">
                    {formatUsd(summary.estimatedUsd)}
                    <span className="font-normal text-muted-foreground"> · {summary.runCount.toLocaleString()} {summary.runCount === 1 ? "activity" : "activities"}</span>
                  </span>}
            </div>
          </div>
          <div className="overflow-y-auto space-y-3 min-h-0 pr-1">
            {error && <p role="alert" className="text-destructive">{error}</p>}
            {loading ? <p role="status">Loading history…</p> : page.items.length
              ? page.items.map(item => <HistoryEntry key={item.id} item={item} feature={feature} />)
              : <p>No activities match these filters.</p>}
          </div>
          <div className="flex gap-2 justify-between">
            <Button variant="outline" disabled={loading || !cursors.length} onClick={() => changePage(cursors.slice(0, -1))}>Newer</Button>
            <Button variant="outline" disabled={loading || !page.nextCursor} onClick={() => changePage([...cursors, page.nextCursor!])}>Older</Button>
          </div>
        </DialogContent>
      </Dialog>
    </>
  );
}
