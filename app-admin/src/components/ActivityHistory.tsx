import React from "react";
import { History, Loader2 } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { useLiveUpdates } from "@/hooks/useLiveUpdates";
import { getActivityDetails, getActivityHistory, type ActivityHistoryItem, type ActivityHistoryPage } from "@/services/utilityService";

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
  return <div className="bg-muted/30 rounded p-4 text-sm"><EvidenceValue value={data} /></div>;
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

export default function ActivityHistory({ feature, showRecent = false }: { feature: Feature; showRecent?: boolean }) {
  const [open, setOpen] = React.useState(false);
  const [recent, setRecent] = React.useState<ActivityHistoryItem[]>([]);
  const [page, setPage] = React.useState<ActivityHistoryPage>({ items: [], nextCursor: null });
  const [cursors, setCursors] = React.useState<string[]>([]);
  const [status, setStatus] = React.useState("");
  const [from, setFrom] = React.useState("");
  const [to, setTo] = React.useState("");
  const [search, setSearch] = React.useState("");
  const [loading, setLoading] = React.useState(true);
  const [error, setError] = React.useState<string>();
  const cursor = cursors.at(-1);
  const key = JSON.stringify([open, cursor, status, from, to]);
  const currentKey = React.useRef(key);
  currentKey.current = key;
  const load = React.useCallback(async () => {
    const requestKey = key;
    try {
      const result = await getActivityHistory(feature, open
        ? { cursor, status, from, to, limit: 20 } : { limit: 5 });
      if (currentKey.current !== requestKey) return;
      if (open) setPage(result); else setRecent(result.items);
      setError(undefined);
    } catch (failure) {
      if (currentKey.current === requestKey)
        setError(failure instanceof Error ? failure.message : "Could not load activity history");
    } finally {
      if (currentKey.current === requestKey) setLoading(false);
    }
  }, [feature, open, cursor, status, from, to, key]);
  useLiveUpdates([feature === "shopping" ? "shopping-simulator" : "promotions"], load, open || showRecent, undefined, key);
  const resetPage = () => { setCursors([]); setLoading(true); setPage({ items: [], nextCursor: null }); };
  const changePage = (next: string[]) => { setCursors(next); setLoading(true); setPage({ items: [], nextCursor: null }); };
  const filtered = page.items.filter(item =>
    `${item.title} ${item.summary ?? ""} ${item.category ?? ""}`.toLowerCase().includes(search.toLowerCase()));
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
          <div className="grid grid-cols-2 md:grid-cols-4 gap-3 text-sm">
            <label>Status<select aria-label="History status" className="block border rounded p-2 w-full bg-background"
              value={status} onChange={e => { setStatus(e.target.value); resetPage(); }}>
              <option value="">All</option><option value="completed">Completed</option><option value="failed">Failed attempts</option>
            </select></label>
            <label>From<input aria-label="History from date" type="date" value={from} className="block border rounded p-2 w-full bg-background"
              onChange={e => { setFrom(e.target.value); resetPage(); }} /></label>
            <label>Through<input aria-label="History through date" type="date" value={to} className="block border rounded p-2 w-full bg-background"
              onChange={e => { setTo(e.target.value); resetPage(); }} /></label>
            <label>Search this page<input value={search} className="block border rounded p-2 w-full bg-background"
              onChange={e => setSearch(e.target.value)} /></label>
          </div>
          <div className="overflow-y-auto space-y-3 min-h-0 pr-1">
            {error && <p role="alert" className="text-destructive">{error}</p>}
            {loading ? <p role="status">Loading history…</p> : filtered.length
              ? filtered.map(item => <HistoryEntry key={item.id} item={item} feature={feature} />)
              : <p>No activities match this page’s filters.</p>}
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
