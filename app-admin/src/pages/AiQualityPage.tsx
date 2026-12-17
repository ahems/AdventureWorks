import { useMemo, useState } from "react";
import AdminHeader from "@/components/AdminHeader";
import Footer from "@/components/Footer";
import { KpiSkeleton, TableSkeleton } from "@/components/LoadingSkeletons";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { badgeVariants } from "@/components/ui/badge";
import { cn } from "@/lib/utils";
import { useAuth } from "@/context/AuthContext";
import { useCan } from "@/hooks/useCan";
import { useAiQualityRun, useAiQualityRuns } from "@/hooks/useAiQuality";
import { passRate, type AiQualityRun } from "@/services/aiQualityService";
import { ExternalLink, ShieldAlert, Sparkles } from "lucide-react";

function percent(value: number | null) {
  return value === null ? "—" : `${Math.round(value * 100)}%`;
}

function when(value: string | null) {
  if (!value || !Number.isFinite(Date.parse(value))) return "Unknown";
  return new Intl.DateTimeFormat(undefined, { dateStyle: "short", timeStyle: "short" }).format(new Date(value));
}

function RateBadge({ value }: { value: number | null }) {
  const tone = value === null ? "text-muted-foreground border-border"
    : value >= 0.9 ? "text-doodle-green border-doodle-green/40 bg-doodle-green/10"
    : value >= 0.7 ? "text-primary border-primary/40 bg-primary/10"
    : "text-destructive border-destructive/40 bg-destructive/10";
  return <span className={cn(badgeVariants({ variant: "outline" }), tone)}>{percent(value)}</span>;
}

/** Latest run per target+kind, so each card shows the current quality of one agent surface. */
function latestByTarget(runs: AiQualityRun[]) {
  const latest = new Map<string, AiQualityRun>();
  for (const run of runs) {
    const key = `${run.kind}:${run.target}`;
    if (!latest.has(key)) latest.set(key, run);
  }
  return [...latest.values()];
}

function RunDetail({ run }: { run: AiQualityRun }) {
  const detail = useAiQualityRun({ evalId: run.evalId, runId: run.runId });
  return <Card><CardHeader><CardTitle className="font-doodle text-lg">
    {run.runName ?? run.evalName} · {run.target}
  </CardTitle></CardHeader><CardContent className="space-y-4">
    <div className="grid gap-2 sm:grid-cols-2 lg:grid-cols-3">
      {run.criteria.map(criterion => <div key={criterion.name} className="flex items-center justify-between rounded border p-2">
        <span className="font-mono text-sm">{criterion.name}</span>
        <RateBadge value={passRate(criterion.passed, criterion.failed)} />
      </div>)}
      {run.criteria.length === 0 && <p className="text-sm text-muted-foreground">No per-evaluator results were reported.</p>}
    </div>
    {detail.isLoading ? <TableSkeleton rows={5} cols={3} />
      : detail.error ? <p role="alert" className="text-destructive">{detail.error.message}</p>
      : detail.data && <>
        <p className="text-sm text-muted-foreground">
          Per-row scores only. Prompts, responses and judge reasoning stay in Foundry
          {run.kind === "red-team" ? " because red-team rows contain adversarial content" : ""}.
          {detail.data.truncated ? " Showing the first 100 rows." : ""}
        </p>
        <div className="overflow-x-auto"><table className="w-full text-sm" data-testid="ai-quality-items">
          <thead><tr className="text-left"><th className="p-2">Row</th><th className="p-2">Status</th><th className="p-2">Evaluator results</th></tr></thead>
          <tbody>{detail.data.items.map(item => <tr key={item.id} className="border-t">
            <td className="p-2 font-mono text-xs">{item.id}</td>
            <td className="p-2">{item.status}</td>
            <td className="p-2"><div className="flex flex-wrap gap-1">{item.results.map(result =>
              <span key={result.name} className={cn(badgeVariants({ variant: "outline" }),
                result.passed === false ? "text-destructive border-destructive/40" : result.passed ? "text-doodle-green border-doodle-green/40" : "")}>
                {result.name}{result.score !== null ? ` ${Number(result.score.toFixed(2))}` : ""}
              </span>)}</div></td>
          </tr>)}</tbody>
        </table></div>
      </>}
  </CardContent></Card>;
}

function AiQualityDashboard() {
  const runs = useAiQualityRuns(true);
  const [selected, setSelected] = useState<AiQualityRun | null>(null);
  const latest = useMemo(() => latestByTarget(runs.data?.runs ?? []), [runs.data]);

  if (runs.isLoading) return <div className="space-y-6"><KpiSkeleton count={4} /><TableSkeleton rows={6} cols={6} /></div>;
  if (runs.error) return <p role="alert" className="text-destructive">{runs.error.message}</p>;
  const data = runs.data!;
  if (data.status !== "available")
    return <p role="status" className="doodle-card p-5">{data.reason ?? "No AI quality results are available."}</p>;

  return <div className="space-y-6">
    <section className="grid gap-4 sm:grid-cols-2 lg:grid-cols-4" aria-label="Latest results by target">
      {latest.map(run => <Card key={`${run.kind}:${run.target}`}><CardContent className="pt-6 space-y-1">
        <p className="flex items-center gap-2 font-doodle font-semibold">
          {run.kind === "red-team" ? <ShieldAlert className="h-4 w-4 text-destructive" /> : <Sparkles className="h-4 w-4 text-doodle-purple" />}
          {run.target}
        </p>
        <p className="text-xs text-muted-foreground">{run.kind === "red-team" ? "Attack defence rate" : "Pass rate"} · {when(run.createdAt)}</p>
        <RateBadge value={passRate(run.passed, run.failed)} />
      </CardContent></Card>)}
    </section>

    <Card><CardHeader><CardTitle className="font-doodle text-lg">Recent runs</CardTitle></CardHeader><CardContent>
      <div className="overflow-x-auto"><table className="w-full text-sm" data-testid="ai-quality-runs">
        <thead><tr className="text-left">
          <th className="p-2">When</th><th className="p-2">Kind</th><th className="p-2">Target</th>
          <th className="p-2">Status</th><th className="p-2">Pass rate</th><th className="p-2">Commit</th><th className="p-2" />
        </tr></thead>
        <tbody>{data.runs.map(run => <tr key={`${run.evalId}/${run.runId}`} className={cn("border-t", selected?.runId === run.runId && "bg-muted/50")}>
          <td className="p-2">{when(run.createdAt)}</td>
          <td className="p-2">{run.kind}</td>
          <td className="p-2">{run.target}</td>
          <td className="p-2">{run.status}</td>
          <td className="p-2"><RateBadge value={passRate(run.passed, run.failed)} /> <span className="text-xs text-muted-foreground">{run.passed}/{run.total}{run.errored ? ` · ${run.errored} errored` : ""}</span></td>
          <td className="p-2 font-mono text-xs">{run.gitSha?.slice(0, 8) ?? "—"}</td>
          <td className="p-2 flex gap-2">
            <Button size="sm" variant="outline" onClick={() => setSelected(run)}>Details</Button>
            {run.reportUrl && <a href={run.reportUrl} target="_blank" rel="noopener noreferrer"
              className="inline-flex items-center gap-1 text-sm underline">Foundry <ExternalLink className="h-3 w-3" /></a>}
          </td>
        </tr>)}</tbody>
      </table></div>
    </CardContent></Card>

    {selected && <RunDetail key={`${selected.evalId}/${selected.runId}`} run={selected} />}
  </div>;
}

export default function AiQualityPage() {
  const { user } = useAuth();
  const canRead = useCan("monitoring.read");
  return <div className="min-h-screen flex flex-col"><AdminHeader /><main className="container mx-auto p-6 flex-1 space-y-4">
    <div>
      <h1 className="font-doodle text-2xl font-bold">AI Quality</h1>
      <p className="text-sm text-muted-foreground">
        Microsoft Foundry cloud evaluations and AI red-team scans of the AdventureWorks agents.
        Runs are created by <code>tests/ai-quality</code>; this page is read-only.
      </p>
    </div>
    {user?.appRole === "executive-admin" && canRead
      ? <AiQualityDashboard />
      : <p role="alert">AI Quality requires executive-admin and monitoring.read access.</p>}
  </main><Footer /></div>;
}
