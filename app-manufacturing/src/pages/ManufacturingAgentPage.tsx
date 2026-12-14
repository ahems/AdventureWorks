import React, { useState, useEffect } from "react";
import { toolResultText } from "@/lib/toolResultText";
import { Link } from "react-router-dom";
import { useQuery, useMutation, useQueryClient } from "@tanstack/react-query";
import {
  Bot,
  Check,
  Clock,
  RefreshCw,
  AlertTriangle,
  X,
  CheckCircle2,
  Loader2,
  ChevronRight,
  Inbox,
  Info,
  CheckCheck,
  XCircle,
  Eye,
  Zap,
  GitPullRequest,
  PowerOff,
  ListChecks,
  Timer,
  Scale,
  Ban,
  UserX,
  Hourglass,
  Factory,
  Truck,
} from "lucide-react";
import {
  Card,
  CardContent,
  CardHeader,
  CardTitle,
  CardDescription,
} from "@/components/ui/card";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Progress } from "@/components/ui/progress";
import { Skeleton } from "@/components/ui/skeleton";
import { TableSkeleton } from "@/components/LoadingSkeletons";
import { Tooltip, TooltipContent, TooltipProvider, TooltipTrigger } from "@/components/ui/tooltip";
import {
  fetchAgentConfig,
  saveAgentMode,
  fetchAgentRuns,
  fetchAgentHistory,
  fetchAgentHistorySummary,
  historyFrom,
  type HistoryDuration,
  fetchAgentQueueStatus,
  fetchAgentProposals,
  approveProposal,
  rejectProposal,
  rejectAllProposals,
  approveAllProposals,
  type ApproveAllResult,
  AGENT_MODE_LABELS,
  AGENT_MODE_DESCRIPTIONS,
  type ManufacturingAgentMode,
  type AgentRun,
  type AgentAttentionItem,
  type AgentRunProposal,
  type CatalogNames,
  type ProposalOutcome,
  type AgentStep,
  type ModelCostEstimate,
  type AgentProposal,
} from "@/services/agentApi";
import { toast } from "sonner";
import { useOptionalAuth } from "@/context/AuthContext";

// ── Helpers ───────────────────────────────────────────────────────────────────

function formatRelative(iso: string | null | undefined): string {
  if (!iso) return "—";
  const diff = Date.now() - new Date(iso).getTime();
  const secs = Math.floor(diff / 1000);
  const mins = Math.floor(secs / 60);
  const hours = Math.floor(mins / 60);
  if (secs < 60) return `${secs}s ago`;
  if (mins < 60) return `${mins}m ago`;
  return `${hours}h ${mins % 60}m ago`;
}

function formatTime(iso: string | null | undefined): string {
  if (!iso) return "—";
  return new Date(iso).toLocaleTimeString([], {
    hour: "2-digit",
    minute: "2-digit",
    second: "2-digit",
  });
}

/** Countdown from now until a future ISO timestamp, e.g. "23h 45m". */
function formatCountdown(iso: string | null | undefined): string | null {
  if (!iso) return null;
  const remaining = new Date(iso).getTime() - Date.now();
  if (remaining <= 0) return "shutting off…";
  const totalMins = Math.floor(remaining / 60_000);
  const h = Math.floor(totalMins / 60);
  const m = totalMins % 60;
  return h > 0 ? `${h}h ${m}m` : `${m}m`;
}

const linkClass = "font-medium underline-offset-2 hover:underline";
// Always underlined so names stand out from the surrounding agent prose.
const refLinkClass = "font-medium underline decoration-1 underline-offset-2 hover:decoration-2";

/** Role shown wherever a person must act on the agent's work: the signed-in user's job title. */
const DEFAULT_APPROVER_ROLE = "Manufacturing Engineer";
function useApproverRole(): string {
  return useOptionalAuth()?.user?.jobTitle ?? DEFAULT_APPROVER_ROLE;
}

/** A product shown by its current name when known, linked to its product definition. */
const ProductRef: React.FC<{ id: number; names?: CatalogNames | null; fallback?: string }> = ({ id, names, fallback }) => (
  <Link to={`/define/products/${id}`} className={`${refLinkClass} decoration-foreground/40 text-foreground`} title={`Product #${id} — open product definition`}>
    {names?.products[String(id)] ?? fallback ?? `Product #${id}`}
  </Link>
);

const VendorRef: React.FC<{ id: string | number; names?: CatalogNames | null }> = ({ id, names }) => (
  <Link to={`/supply/vendors/${id}`} className={`${refLinkClass} decoration-muted-foreground/40 text-muted-foreground`} title={`Vendor #${id}`}>
    {names?.vendors[String(id)] ?? `Vendor #${id}`}
  </Link>
);

/**
 * Renders agent prose with WO #N / PO #N as links and product and vendor references
 * ("Product #N", "Vendor #N" and bare "#N" product IDs) replaced by their current names.
 * Orders, customers and runs keep their numbers.
 */
function renderWithLinks(text: string, names?: CatalogNames | null): React.ReactNode[] {
  const pattern = /(?:\b(WO|PO|Products?|Components?|Parts?|Vendors?|Orders?|Customers?|Runs?)\s*)?#\s*(\d+)/gi;
  const result: React.ReactNode[] = [];
  let last = 0;
  let match: RegExpExecArray | null;
  while ((match = pattern.exec(text)) !== null) {
    const [full, rawLabel, id] = match;
    const label = rawLabel?.toLowerCase() ?? "";
    const plural = label.endsWith("s") && !["wo", "po"].includes(label);
    const prefix = plural ? `${rawLabel} ` : "";
    let node: React.ReactNode = null;
    if (label === "wo")
      node = <Link to={`/plan/work-orders/${id}`} className={`${linkClass} text-doodle-blue`}>{full}</Link>;
    else if (label === "po")
      node = <Link to={`/supply/orders/${id}`} className={`${linkClass} text-doodle-green`}>{full}</Link>;
    else if (label.startsWith("vendor"))
      node = <>{prefix}<VendorRef id={id} names={names} /></>;
    else if (label.startsWith("product") || label.startsWith("component") || label.startsWith("part"))
      node = <>{prefix}<ProductRef id={Number(id)} names={names} fallback={plural ? `#${id}` : full} /></>;
    else if (!label && names?.products[id])
      node = <ProductRef id={Number(id)} names={names} />;
    if (node === null) continue;
    if (match.index > last) result.push(text.slice(last, match.index));
    result.push(<React.Fragment key={match.index}>{node}</React.Fragment>);
    last = match.index + full.length;
  }
  if (last < text.length) result.push(text.slice(last));
  return result;
}

/**
 * When the queue trigger's JSON parser catches an exception it stores the
 * agent's full JSON response as the findingsSummary — this helper unwraps it.
 */
function parseFinding(raw: string | null | undefined): string | null {
  if (!raw) return null;
  const trimmed = raw.trimStart();
  if (trimmed.startsWith("{")) {
    try {
      const parsed = JSON.parse(trimmed) as Record<string, unknown>;
      const s = parsed.findingsSummary ?? parsed.summary ?? parsed.message;
      if (typeof s === "string" && s.length > 0) return s;
    } catch {
      // fall through
    }
  }
  return raw;
}

// ── Queue status card ─────────────────────────────────────────────────────────

const QueueStatusCard: React.FC = () => {
  const { data, isLoading } = useQuery({
    queryKey: ["agent-queue-status"],
    queryFn: fetchAgentQueueStatus,
  });

  const pending = data?.pending ?? 0;
  const poison = data?.poisonQueue ?? 0;
  const fillPct = Math.min(100, (pending / 50) * 100);
  const colourClass =
    pending > 20
      ? "bg-destructive"
      : pending > 5
        ? "bg-amber-500"
        : "bg-doodle-green";

  return (
    <Card className="doodle-card">
      <CardHeader className="pb-2">
        <CardTitle className="text-sm flex items-center gap-2">
          <Inbox className="h-4 w-4 text-doodle-blue" /> Agent Queue
        </CardTitle>
      </CardHeader>
      {isLoading ? (
        <CardContent className="space-y-3" data-testid="agent-queue-skeleton">
          <Skeleton className="h-9 w-32" />
          <Skeleton className="h-2 w-full" />
          <Skeleton className="h-3 w-40" />
        </CardContent>
      ) : (
      <CardContent className="space-y-3">
        <div className="flex items-end gap-3">
          <span className="text-3xl font-bold font-doodle">{pending}</span>
          <span className="text-sm text-muted-foreground mb-1">
            orders waiting
          </span>
          {data?.isProcessing && (
            <Badge
              variant="outline"
              className="border-doodle-green text-doodle-green mb-1"
            >
              <Loader2 className="h-3 w-3 mr-1 animate-spin" /> Processing
            </Badge>
          )}
        </div>
        <Progress value={fillPct} className={`h-2 ${colourClass}`} />
        <div className="flex flex-wrap gap-3 text-xs text-muted-foreground">
          {poison > 0 && (
            <span className="text-destructive flex items-center gap-1">
              <AlertTriangle className="h-3 w-3" /> {poison} failed (poison)
            </span>
          )}
          {data?.estimatedDrainMinutes != null && pending > 0 && (
            <span>~{data.estimatedDrainMinutes}m to drain at current rate</span>
          )}
          {data?.lastCompletedAt && (
            <span>Last completed {formatRelative(data.lastCompletedAt)}</span>
          )}
        </div>
        {pending > 20 && (
          <p className="text-xs text-amber-600 flex items-start gap-1">
            <AlertTriangle className="h-3 w-3 shrink-0 mt-0.5" />
            The agent is a bottleneck — like an understaffed shop floor station.
            Orders are queuing up and will be processed in order.
          </p>
        )}
      </CardContent>
      )}
    </Card>
  );
};

// ── Mode selector ─────────────────────────────────────────────────────────────

const SHUTOFF_PRESETS = [1, 2, 4, 8, 24, 72] as const;
type ShutoffPreset = (typeof SHUTOFF_PRESETS)[number];

const ModeSelector: React.FC = () => {
  const qc = useQueryClient();
  const approverRole = useApproverRole();
  const { data: config, isLoading } = useQuery({
    queryKey: ["manufacturing-agent-config"],
    queryFn: fetchAgentConfig,
  });
  const currentMode = config?.mode ?? 0;

  // Local shutoff hours — synced from server config on load so the correct chip is highlighted
  const [shutoffHours, setShutoffHours] = useState<ShutoffPreset | null>(24);

  useEffect(() => {
    if (!config?.autoShutoffAt) {
      // No shutoff active on server — keep local default (24h intent)
      if (config !== undefined) setShutoffHours(24);
      return;
    }
    // Match the saved shutoff to the nearest preset chip
    const remainingH =
      (new Date(config.autoShutoffAt).getTime() - Date.now()) / 3_600_000;
    if (remainingH <= 0) {
      setShutoffHours(24); // expired, reset to default
      return;
    }
    const closest = SHUTOFF_PRESETS.reduce((prev, curr) =>
      Math.abs(curr - remainingH) < Math.abs(prev - remainingH) ? curr : prev,
    );
    setShutoffHours(closest);
  }, [config?.autoShutoffAt]);

  const saveMutation = useMutation({
    mutationFn: ({
      mode,
      hours,
    }: {
      mode: ManufacturingAgentMode;
      hours?: number | null;
    }) => saveAgentMode(mode, hours),
    onSuccess: (updated) => {
      qc.setQueryData(["manufacturing-agent-config"], updated);
      const countdown = formatCountdown(updated.autoShutoffAt);
      const suffix = countdown ? ` · auto-off in ${countdown}` : "";
      toast.success(`Agent mode set to ${updated.modeLabel}${suffix}`);
    },
    onError: (e: Error) => toast.error(`Failed to update mode: ${e.message}`),
  });

  function handleModeChange(newMode: ManufacturingAgentMode) {
    if (newMode === currentMode) return;
    if (newMode === 3) {
      if (
        !confirm(
          "Switch to Fully Autonomous mode?\n\n" +
            `The agent will place supply orders and start manufacturing runs without any ${approverRole} approval. ` +
            "This will disable manual create actions on Plan, Supply, and Receive pages.\n\n" +
            "You can switch back to Off at any time.",
        )
      )
        return;
    }
    saveMutation.mutate({
      mode: newMode,
      hours: newMode === 0 ? null : shutoffHours,
    });
  }

  const modes: ManufacturingAgentMode[] = [0, 1, 2, 4, 3];
  const countdown = formatCountdown(config?.autoShutoffAt);

  if (isLoading)
    return (
      <Card className="doodle-card" data-testid="agent-mode-skeleton">
        <CardHeader className="pb-3 space-y-2">
          <Skeleton className="h-4 w-28" />
          <Skeleton className="h-3 w-3/4" />
        </CardHeader>
        <CardContent className="space-y-4">
          <div className="grid grid-cols-2 gap-2 sm:grid-cols-5">
            {modes.map((mode) => (
              <Skeleton key={mode} className="h-16 w-full" />
            ))}
          </div>
          <Skeleton className="h-3 w-1/2" />
        </CardContent>
      </Card>
    );

  return (
    <Card className="doodle-card">
      <CardHeader className="pb-3">
        <div className="flex items-start justify-between gap-2">
          <div>
            <CardTitle className="text-sm flex items-center gap-2">
              <Bot className="h-4 w-4 text-doodle-blue" /> Agent Mode
            </CardTitle>
            <CardDescription className="mt-0.5">
              Controls how much autonomy the AI agent has over production and
              supply chain decisions.
            </CardDescription>
          </div>
          {/* Countdown badge */}
          {countdown && currentMode !== 0 && (
            <span
              className="shrink-0 flex items-center gap-1 text-xs text-doodle-accent font-medium"
              title={`Auto-off at ${new Date(config!.autoShutoffAt!).toLocaleTimeString()}`}
            >
              <Timer className="h-3.5 w-3.5" />
              {countdown}
            </span>
          )}
        </div>
      </CardHeader>
      <CardContent className="space-y-4">
        {/* Mode buttons */}
        <div className="grid grid-cols-2 gap-2 sm:grid-cols-5">
          {modes.map((mode) => {
            const active = mode === currentMode;
            const mLabel = AGENT_MODE_LABELS[mode];
            const mCfg = modeConfig[mLabel];
            const MIcon = mCfg?.icon ?? Bot;
            return (
              <button
                key={mode}
                onClick={() => handleModeChange(mode)}
                disabled={saveMutation.isPending}
                title={mCfg?.title}
                className={`
                  rounded-lg border p-3 text-left transition-all
                  ${
                    active
                      ? "border-doodle-blue bg-doodle-blue/10 ring-1 ring-doodle-blue"
                      : "border-border hover:border-doodle-blue/50 hover:bg-secondary/50"
                  }
                `}
              >
                <div className="flex items-center justify-between mb-1">
                  <div className="flex items-center gap-1.5">
                    <MIcon
                      className={`h-4 w-4 shrink-0 ${active ? "text-doodle-blue" : (mCfg?.colour ?? "text-muted-foreground")}`}
                      title={mCfg?.title}
                    />
                    <span className="text-sm font-semibold">{mLabel}</span>
                  </div>
                  {active && (
                    <Check className="h-4 w-4 text-doodle-blue shrink-0" />
                  )}
                </div>
                <p className="text-xs text-muted-foreground leading-relaxed">
                  {AGENT_MODE_DESCRIPTIONS[mode]}
                </p>
              </button>
            );
          })}
        </div>

        {/* Auto-shutoff duration — only shown when not Off */}
        {currentMode !== 0 && (
          <div className="space-y-1.5">
            <p className="text-xs text-muted-foreground flex items-center gap-1.5">
              <Timer className="h-3.5 w-3.5" />
              Auto-shutoff after
            </p>
            <div className="flex flex-wrap gap-1.5">
              {SHUTOFF_PRESETS.map((h) => {
                const isActive = shutoffHours === h;
                return (
                  <button
                    key={h}
                    onClick={() => {
                      setShutoffHours(h);
                      saveMutation.mutate({ mode: currentMode, hours: h });
                    }}
                    disabled={saveMutation.isPending}
                    title={
                      isActive
                        ? `Currently selected: ${h >= 24 ? `${h / 24}d` : `${h}h`}`
                        : undefined
                    }
                    className={`flex items-center gap-1 rounded px-2.5 py-1 text-xs font-medium border transition-colors
                      ${
                        isActive
                          ? "border-doodle-accent bg-doodle-accent/15 text-doodle-accent ring-1 ring-doodle-accent font-semibold"
                          : "border-border text-muted-foreground hover:border-doodle-accent/50 hover:text-foreground"
                      }`}
                  >
                    {isActive && <Check className="h-3 w-3 shrink-0" />}
                    {h >= 24 ? `${h / 24}d` : `${h}h`}
                  </button>
                );
              })}
              {(() => {
                const isActive = shutoffHours === null;
                return (
                  <button
                    onClick={() => {
                      setShutoffHours(null);
                      saveMutation.mutate({ mode: currentMode, hours: null });
                    }}
                    disabled={saveMutation.isPending}
                    title={
                      isActive ? "Currently selected: No limit" : undefined
                    }
                    className={`flex items-center gap-1 rounded px-2.5 py-1 text-xs font-medium border transition-colors
                      ${
                        isActive
                          ? "border-doodle-accent bg-doodle-accent/15 text-doodle-accent ring-1 ring-doodle-accent font-semibold"
                          : "border-border text-muted-foreground hover:border-doodle-accent/50 hover:text-foreground"
                      }`}
                  >
                    {isActive && <Check className="h-3 w-3 shrink-0" />}
                    No limit
                  </button>
                );
              })()}
            </div>
            {countdown && (
              <p className="text-xs text-doodle-accent/80">
                Agent will switch to Off in {countdown}.
              </p>
            )}
          </div>
        )}
      </CardContent>
    </Card>
  );
};

// ── Run entry ─────────────────────────────────────────────────────────────────

/** Maps the modeLabel string (from ManufacturingAgentMode.ToString()) to a visual. */
const modeConfig: Record<
  string,
  { icon: React.ElementType; colour: string; title: string }
> = {
  Off: {
    icon: PowerOff,
    colour: "text-muted-foreground/50",
    title: "Off — no analysis",
  },
  ReadOnly: {
    icon: Eye,
    colour: "text-doodle-blue",
    title: "Read-Only — observing",
  },
  ProposePending: {
    icon: GitPullRequest,
    colour: "text-amber-500",
    title: "Propose + Approve — awaiting approval",
  },
  FullyAutonomous: {
    icon: Zap,
    colour: "text-doodle-green",
    title: "Fully Autonomous — acting directly",
  },
  Guided: {
    icon: Scale,
    colour: "text-violet-500",
    title: "Guided — AI-triaged proposals awaiting approval",
  },
};

const recommendationConfig: Record<
  NonNullable<AgentProposal["decisionRecommendation"]>,
  { label: string; className: string }
> = {
  execute: {
    label: "AI recommends approve",
    className: "border-doodle-green/40 text-doodle-green",
  },
  review: {
    label: "AI suggests review",
    className: "border-amber-500/40 text-amber-600",
  },
  skip: {
    label: "AI recommends skip",
    className: "border-destructive/40 text-destructive",
  },
};

/** Guided-mode Decision triage badge, e.g. "AI recommends approve · 91%". */
const ProposalRecommendationBadge: React.FC<{
  proposal: AgentProposal;
}> = ({ proposal }) => {
  const rec = proposal.decisionRecommendation;
  if (!rec) return null;
  const cfg = recommendationConfig[rec];
  const confidence =
    proposal.decisionConfidence != null
      ? ` · ${Math.round(proposal.decisionConfidence * 100)}%`
      : "";
  return (
    <Badge
      variant="outline"
      className={`text-xs gap-1 ${cfg.className}`}
      title={proposal.decisionReason ?? undefined}
      data-testid="proposal-recommendation"
    >
      <Scale className="h-3 w-3" />
      {cfg.label}
      {confidence}
    </Badge>
  );
};

const statusConfig = {
  pending: { icon: Clock, colour: "text-muted-foreground", label: "Queued" },
  running: { icon: Loader2, colour: "text-doodle-blue", label: "Processing" },
  retrying: {
    icon: RefreshCw,
    colour: "text-amber-500",
    label: "Retrying",
  },
  completed: {
    icon: CheckCircle2,
    colour: "text-doodle-green",
    label: "Completed",
  },
  failed: { icon: X, colour: "text-destructive", label: "Failed" },
} as const;

function formatUsd(value: number) {
  if (value > 0 && value < 0.0001) return "<$0.0001";
  return `$${value.toLocaleString(undefined, { minimumFractionDigits: 4, maximumFractionDigits: value < 1 ? 4 : 2 })}`;
}

const formatRate = (value: number) => `$${value.toLocaleString(undefined, { maximumFractionDigits: 4 })}`;

/** Small info icon whose explanatory text appears on hover/focus instead of taking up space. */
const InfoTip: React.FC<{ label: string; children: React.ReactNode }> = ({ label, children }) => (
  <TooltipProvider delayDuration={150}>
    <Tooltip>
      <TooltipTrigger asChild>
        <button type="button" aria-label={label} className="inline-flex align-middle ml-1 text-muted-foreground hover:text-foreground">
          <Info className="h-3 w-3" />
        </button>
      </TooltipTrigger>
      <TooltipContent className="max-w-xs text-xs">{children}</TooltipContent>
    </Tooltip>
  </TooltipProvider>
);

const priceBasis = (cost: ModelCostEstimate) =>
  `Estimated from current Azure list prices per 1M tokens (${cost.basis}): input ${formatRate(cost.inputPerMillion)}` +
  (cost.cachedInputPerMillion != null ? ` · cached input ${formatRate(cost.cachedInputPerMillion)}` : "") +
  ` · output ${formatRate(cost.outputPerMillion)}` +
  (cost.routerFeePerMillion != null ? ` · Model Router ${formatRate(cost.routerFeePerMillion)}` : "") +
  ". Not an invoice amount.";

/** Compact one-row table: column headings above a single row of values. */
const HorizontalTable: React.FC<{ label: string; cells: [React.ReactNode, React.ReactNode][] }> = ({ label, cells }) => (
  <div className="overflow-x-auto">
    <table aria-label={label} className="border rounded w-full">
      <thead className="bg-muted/50">
        <tr>{cells.map(([name], index) => <th key={index} scope="col" className="px-2 py-1 text-left font-semibold whitespace-nowrap">{name}</th>)}</tr>
      </thead>
      <tbody>
        <tr>{cells.map(([, value], index) => <td key={index} className="px-2 py-1 whitespace-nowrap tabular-nums">{value}</td>)}</tr>
      </tbody>
    </table>
  </div>
);

/** One-row usage table (model, token counts and list-price estimate) to save vertical space. */
const UsageTable: React.FC<{ metrics: Record<string, number | string>; cost?: ModelCostEstimate | null }> = ({ metrics, cost }) => {
  const count = (key: string) => typeof metrics[key] === "number" ? (metrics[key] as number).toLocaleString() : "—";
  const model = typeof metrics.model === "string" ? metrics.model : cost?.deployment;
  return <HorizontalTable label="Reported model usage" cells={[
    ["Model", cost && cost.pricedModel !== model ? `${model ?? "—"} (${cost.pricedModel})` : model ?? cost?.pricedModel ?? "—"],
    ["Input", count("input_tokens")],
    ["Cached", count("cached_tokens")],
    ["Output", count("output_tokens")],
    ["Reasoning", count("reasoning_tokens")],
    ["Total", count("total_tokens")],
    [<>Est. cost{cost && <InfoTip label="How the cost is estimated">{priceBasis(cost)}</InfoTip>}</>,
      cost ? formatUsd(cost.estimatedUsd) : "Price unavailable"],
  ]} />;
};

const seconds = (from: string, to: string) =>
  `${Math.max(0, (new Date(to).getTime() - new Date(from).getTime()) / 1000).toFixed(1)}s`;

const TimingTable: React.FC<{ run: AgentRun }> = ({ run }) => (
  <HorizontalTable label="Run timing" cells={[
    ["Enqueued", new Date(run.enqueuedAt).toLocaleString()],
    ["Started", run.startedAt ? new Date(run.startedAt).toLocaleString() : "—"],
    ["Finished", run.completedAt ? new Date(run.completedAt).toLocaleString() : "—"],
    ["Queue wait", run.startedAt ? seconds(run.enqueuedAt, run.startedAt) : "—"],
    ["Duration", run.startedAt && run.completedAt ? seconds(run.startedAt, run.completedAt) : "—"],
  ]} />
);

const AttentionList: React.FC<{ items: AgentAttentionItem[]; names?: CatalogNames | null }> = ({ items, names }) => {
  const approverRole = useApproverRole();
  return (
  <div role="note" aria-label={`Supply bottlenecks needing ${approverRole} attention`}
    className="mt-2 rounded border border-amber-300 bg-amber-50 p-2 text-xs text-amber-900">
    <p className="font-semibold flex items-center gap-1 mb-1">
      <AlertTriangle className="h-3.5 w-3.5 shrink-0" /> Supply bottleneck — the agent could not resolve this
    </p>
    <ul className="space-y-1.5">
      {items.map((item, i) => (
        <li key={i} className="break-words">
          <span className="font-medium">
            {item.productId != null && <ProductRef id={item.productId} names={names} />}
            {item.componentId != null && <> · component{" "}
              <Link className={`${refLinkClass} decoration-amber-700/50`} to={`/supply/product/${item.componentId}`} title={`Product #${item.componentId} — open supply options`}>
                {names?.products[String(item.componentId)] ?? `#${item.componentId}`}
              </Link></>}
            {item.shortfall != null && <> · {item.shortfall.toLocaleString()} short</>}
          </span>
          {(item.productId != null || item.componentId != null || item.shortfall != null) && " — "}
          {renderWithLinks(item.reason, names)}
          {item.suggestedAction && <span className="block text-amber-800/90">Suggested: {renderWithLinks(item.suggestedAction, names)}</span>}
        </li>
      ))}
    </ul>
  </div>
  );
};

const proposalOutcomeConfig = (role: string): Record<ProposalOutcome, { label: string; className: string; icon: React.ElementType }> => ({
  executed: { label: `Executed — ${role} approved`, className: "border-emerald-500 text-emerald-700 bg-emerald-50", icon: CheckCircle2 },
  "awaiting-approval": { label: `Awaiting ${role} approval`, className: "border-blue-400 text-blue-700 bg-blue-50", icon: Hourglass },
  expired: { label: `Expired — no ${role} response`, className: "border-rose-500 text-rose-700 bg-rose-50", icon: UserX },
  rejected: { label: "Rejected by planner", className: "border-slate-400 text-slate-600 bg-slate-50", icon: XCircle },
  skipped: { label: "Skipped by AI triage", className: "border-slate-400 text-slate-600 bg-slate-50", icon: Scale },
  approved: { label: "Approved — execution failed", className: "border-amber-500 text-amber-700 bg-amber-50", icon: AlertTriangle },
});

type RunOutcomeKind = "acted" | "proposed" | "expired" | "none";

/** What the agent did on a completed run, and what the approver did with its proposals. */
function runOutcome(run: AgentRun, role: string): { kind: RunOutcomeKind; label: string; className: string; icon: React.ElementType; border: string } | null {
  if (run.status !== "completed") return null;
  const executed = run.actionsExecuted?.length ?? 0;
  const proposals = run.proposals ?? [];
  const proposed = proposals.length || (run.proposalIds?.length ?? 0);
  if (executed > 0)
    return { kind: "acted", label: `Agent took action · ${executed} executed autonomously`, icon: Zap,
      className: "border-emerald-500 text-emerald-700 bg-emerald-50", border: "border-l-emerald-500" };
  if (proposed > 0) {
    const expired = proposals.filter(p => p.outcome === "expired").length;
    const done = proposals.filter(p => p.outcome === "executed").length;
    const label = `Agent took action · ${proposed} proposed${done ? ` · ${done} executed` : ""}`;
    return expired > 0
      ? { kind: "expired", label: `${label} · ${expired} expired — no ${role} response`, icon: UserX,
          className: "border-rose-500 text-rose-700 bg-rose-50", border: "border-l-rose-500" }
      : { kind: "proposed", label, icon: GitPullRequest,
          className: "border-emerald-500 text-emerald-700 bg-emerald-50", border: "border-l-emerald-500" };
  }
  return { kind: "none", label: run.modeLabel === "ReadOnly" ? "No action taken · read-only mode" : "No action taken",
    icon: Ban, className: "border-slate-300 text-slate-600 bg-slate-50", border: "border-l-transparent" };
}

const RATE_LIMIT_PATTERN = /rate[ -]?limit|model capacity/i;

/**
 * Explains a run's last hosted-agent problem up front instead of leaving it at the end of the
 * tool evidence. Model rate limiting is expected in this demo (the chat deployment's token quota
 * is shared by every AI feature), so it is a warning; anything else is an error to diagnose.
 */
function runIssue(run: Pick<AgentRun, "status" | "lastError" | "waitingForModelCapacity" | "retryCount">):
  { kind: "rate-limit" | "recovered" | "failed"; title: string; detail: string } | null {
  if (!run.lastError || run.status === "retrying" || run.status === "pending" || run.status === "running") return null;
  const rateLimited = run.waitingForModelCapacity || RATE_LIMIT_PATTERN.test(run.lastError);
  if (run.status === "failed")
    return { kind: "failed", title: rateLimited ? "Failed — model capacity unavailable" : "Agent run failed", detail: run.lastError };
  if (rateLimited)
    return { kind: "rate-limit", title: "Model rate limited",
      detail: "The shared model deployment ran out of token quota, so the agent waited and retried automatically. " +
        "The result below is from the successful retry." };
  const attempts = run.retryCount > 0 ? ` after ${run.retryCount} ${run.retryCount === 1 ? "retry" : "retries"}` : "";
  return { kind: "recovered", title: `Recovered${attempts} from a hosted-agent error`, detail: run.lastError };
}

const RunIssueNotice: React.FC<{ run: AgentRun }> = ({ run }) => {
  const issue = runIssue(run);
  if (!issue) return null;
  const style = issue.kind === "failed"
    ? "border-red-400 bg-red-50 text-red-900"
    : issue.kind === "recovered" ? "border-orange-400 bg-orange-50 text-orange-900" : "border-amber-300 bg-amber-50 text-amber-900";
  const IssueIcon = issue.kind === "rate-limit" ? Timer : AlertTriangle;
  return (
    <div role={issue.kind === "failed" ? "alert" : "note"} data-issue={issue.kind}
      className={`mt-1.5 rounded border p-2 text-xs ${style}`}>
      <p className="font-semibold flex items-center gap-1"><IssueIcon className="h-3.5 w-3.5 shrink-0" /> {issue.title}</p>
      <p className="mt-0.5 whitespace-pre-wrap break-words">{issue.detail}</p>
      {issue.kind !== "rate-limit" && (
        <p className="mt-0.5 opacity-80 break-all">
          Diagnose with run {run.runId}: search Application Insights for this run ID (api-functions and manufacturing-agent roles).
        </p>
      )}
    </div>
  );
};

const ProposalOutcomes: React.FC<{ proposals: AgentRunProposal[]; names?: CatalogNames | null }> = ({ proposals, names }) => {
  const outcomes = proposalOutcomeConfig(useApproverRole());
  return (
  <ul className="mt-1.5 space-y-1.5" aria-label="Actions the agent proposed">
    {proposals.map((p) => {
      const cfg = outcomes[p.outcome] ?? outcomes["awaiting-approval"];
      const OutcomeIcon = cfg.icon;
      const TypeIcon = p.type === "supply" ? Truck : Factory;
      return (
        <li key={p.proposalId} className="text-xs leading-relaxed">
          <div className="flex flex-wrap items-center gap-1.5">
            <TypeIcon className="h-3 w-3 shrink-0 text-muted-foreground" />
            <span>
              {p.type === "supply" ? "Buy" : "Manufacture"} {p.qty.toLocaleString()} × <ProductRef id={p.productId} names={names} />
              {p.type === "supply" && p.vendorId && <> from <VendorRef id={p.vendorId} names={names} /></>}
            </span>
            <Badge variant="outline" className={`text-[10px] gap-1 ${cfg.className}`}>
              <OutcomeIcon className="h-3 w-3" /> {cfg.label}
            </Badge>
          </div>
          {p.executionResult && <p className="pl-4 text-muted-foreground break-words">{renderWithLinks(p.executionResult, names)}</p>}
        </li>
      );
    })}
  </ul>
  );
};

const RunEntry: React.FC<{ run: AgentRun }> = ({ run }) => {
  const cfg = statusConfig[run.status] ?? statusConfig.pending;
  const Icon = cfg.icon;
  const steps: AgentStep[] = Array.isArray(run.steps)
    ? run.steps
    : [];
  const summary = parseFinding(run.findingsSummary);
  const approverRole = useApproverRole();
  const outcome = runOutcome(run, approverRole);
  const OutcomeIcon = outcome?.icon;

  return (
    <div className={`border-b border-border/60 py-3 last:border-0 border-l-4 pl-2 ${outcome?.border ?? "border-l-transparent"}`}>
      <div className="flex items-start gap-3">
        <Icon
          className={`h-4 w-4 shrink-0 mt-0.5 ${cfg.colour} ${run.status === "running" || run.status === "retrying" ? "animate-spin" : ""}`}
        />
        <div className="flex-1 min-w-0">
          {/* Header row */}
          <div className="flex flex-wrap items-center gap-2 mb-1">
            <span className="text-sm font-semibold">
              Order #{run.salesOrderId}
            </span>
            <Badge
              variant="outline"
              className={`text-xs border-current ${cfg.colour}`}
            >
              {cfg.label}
            </Badge>
            {outcome && OutcomeIcon && (
              <Badge variant="outline" className={`text-xs gap-1 ${outcome.className}`} data-outcome={outcome.kind}>
                <OutcomeIcon className="h-3 w-3" /> {outcome.label}
              </Badge>
            )}
            {(run.attention?.length ?? 0) > 0 && (
              <Badge variant="outline" className="text-xs border-amber-500 text-amber-700 bg-amber-50 gap-1">
                <AlertTriangle className="h-3 w-3" /> Needs {approverRole} attention
              </Badge>
            )}
            {/* Mode icon — hover for full mode name */}
            {(() => {
              const m = modeConfig[run.modeLabel] ?? modeConfig.ReadOnly;
              const ModeIcon = m.icon;
              return (
                <ModeIcon
                  className={`h-3.5 w-3.5 shrink-0 ${m.colour}`}
                  title={m.title}
                />
              );
            })()}
            <span className="text-xs text-muted-foreground ml-auto shrink-0">
              {run.estimatedCost && (
                <span className="mr-2 tabular-nums" title="Estimated from current Azure list prices; not an invoice amount">
                  est. {formatUsd(run.estimatedCost.estimatedUsd)}
                </span>
              )}
              {formatRelative(run.enqueuedAt)}
            </span>
          </div>

          <RunIssueNotice run={run} />

          {/* Step progress (running) */}
          {run.status === "running" && steps.length > 0 && (
            <ol className="mt-1 space-y-0.5">
              {steps.map((step) => (
                <li
                  key={step.key}
                  className="flex items-center gap-1.5 text-xs text-muted-foreground"
                >
                  {step.completedAt ? (
                    <Check className="h-3 w-3 text-doodle-green shrink-0" />
                  ) : (
                    <Loader2 className="h-3 w-3 animate-spin text-doodle-blue shrink-0" />
                  )}
                  <span
                    className={
                      step.completedAt ? "line-through opacity-60" : ""
                    }
                  >
                    {step.label}
                    {step.completedAt && (
                      <span className="ml-1 not-italic opacity-70">
                        {formatTime(step.completedAt)}
                      </span>
                    )}
                  </span>
                </li>
              ))}
            </ol>
          )}

          {/* Findings (completed) — full prose, never clamped */}
          {run.status === "completed" && summary && (
            <p className="text-xs text-foreground/80 mt-1 whitespace-pre-wrap break-words leading-relaxed">
              {renderWithLinks(summary, run.names)}
            </p>
          )}

          {(run.proposals?.length ?? 0) > 0 && <ProposalOutcomes proposals={run.proposals!} names={run.names} />}

          {(run.attention?.length ?? 0) > 0 && <AttentionList items={run.attention!} names={run.names} />}

          <details className="mt-2 text-xs">
            <summary className="cursor-pointer font-medium">Full activity details</summary>
            <div className="mt-2 space-y-3">
              <p className="text-muted-foreground break-all">Run {run.runId}</p>
              <TimingTable run={run} />
              {run.status !== "completed" && summary && <p className="whitespace-pre-wrap break-words leading-relaxed">{summary}</p>}
              {steps.length > 0 && <ol className="space-y-1">{steps.map(step => (
                <li key={step.key} className="break-words">
                  {step.label} — {new Date(step.startedAt).toLocaleString()}
                  {step.completedAt ? ` → ${new Date(step.completedAt).toLocaleString()} (${seconds(step.startedAt, step.completedAt)})` : " — in progress"}
                </li>
              ))}</ol>}
              {run.metrics && Object.keys(run.metrics).length > 0 && <div>
                <h4 className="font-medium">Reported model / usage</h4>
                <UsageTable metrics={run.metrics} cost={run.estimatedCost} />
              </div>}
              <div>
                <h4 className="font-medium">
                  Tool evidence{run.toolEvidence?.length ? ` (${run.toolEvidence.length} ${run.toolEvidence.length === 1 ? "call" : "calls"})` : ""}
                  <InfoTip label="What tool evidence is kept">
                    Each MCP tool call the agent made, with its inputs and result. Allowlisted operational fields and
                    redacted operational prose are retained; customer data, unsafe results and hidden reasoning are omitted.
                  </InfoTip>
                </h4>
                {run.toolEvidence?.length ? run.toolEvidence.map((tool, index) => <details key={index} className="mt-2">
                  <summary className="cursor-pointer">{tool.name ?? tool.type} {tool.status ?? ""}</summary>
                  {tool.callId && <p className="break-all">Call: {tool.callId}</p>}
                  <p>Inputs</p><pre className="whitespace-pre-wrap break-words">{tool.inputs == null || (typeof tool.inputs === "object" && Object.keys(tool.inputs).length === 0) ? "Not available / omitted" : JSON.stringify(tool.inputs, null, 2)}</pre>
                  <p>Result</p><pre className="whitespace-pre-wrap break-words">{toolResultText(tool.result, tool.name)}</pre>
                </details>) : <p className="text-muted-foreground">Not recorded for this run.</p>}
              </div>
            </div>
          </details>

          {/* Proposals created, when their outcomes could not be loaded */}
          {(run.proposalIds?.length ?? 0) > 0 && !(run.proposals?.length) && (
            <p className="text-xs text-doodle-blue mt-1 flex items-center gap-1">
              <ListChecks className="h-3 w-3 shrink-0" />
              {run.proposalIds!.length} proposal{run.proposalIds!.length > 1 ? "s" : ""} created
            </p>
          )}

          {/* Actions executed (FullyAutonomous) — each line is linkified */}
          {run.status === "completed" &&
            run.actionsExecuted &&
            run.actionsExecuted.length > 0 && (
              <ul className="mt-1.5 space-y-1">
                {run.actionsExecuted.map((action, i) => (
                  <li
                    key={i}
                    className="text-xs leading-relaxed text-foreground/80 flex items-start gap-1.5"
                  >
                    <span className="mt-0.5 shrink-0 text-doodle-green">→</span>
                    <span>{renderWithLinks(action, run.names)}</span>
                  </li>
                ))}
              </ul>
            )}

          {/* Retrying */}
          {run.status === "retrying" && (
            <p className="text-xs text-amber-600 mt-1 flex items-center gap-1">
              <Timer className="h-3 w-3 shrink-0" />
              {run.waitingForModelCapacity ? "Waiting for model capacity — resuming in" : "Retrying in"}{" "}
              {run.retryAfterUtc
                ? `${Math.max(0, Math.round((new Date(run.retryAfterUtc).getTime() - Date.now()) / 1000))}s`
                : "…"}
              {!run.waitingForModelCapacity && ` (attempt ${run.retryCount}/8)`}
              {!run.waitingForModelCapacity && run.lastError && ` — ${run.lastError.substring(0, 80)}`}
            </p>
          )}

        </div>
      </div>
    </div>
  );
};

// ── Proposals panel ───────────────────────────────────────────────────────────

const ProposalsPanel: React.FC = () => {
  const qc = useQueryClient();
  const { data: proposals = [], isLoading } = useQuery({
    queryKey: ["agent-proposals"],
    queryFn: fetchAgentProposals,
  });

  const approveMutation = useMutation({
    mutationFn: approveProposal,
    onSuccess: (data) => {
      if (data?.note) {
        toast.info(data.note);
      } else {
        toast.success("Proposal approved and executed.");
      }
      qc.invalidateQueries({ queryKey: ["agent-proposals"] });
    },
    onError: (e: Error) => toast.error(`Approval failed: ${e.message}`),
  });

  const rejectMutation = useMutation({
    mutationFn: rejectProposal,
    onSuccess: () => {
      toast.success("Proposal rejected.");
      qc.invalidateQueries({ queryKey: ["agent-proposals"] });
    },
    onError: (e: Error) => toast.error(`Rejection failed: ${e.message}`),
  });

  const rejectAllMutation = useMutation({
    mutationFn: rejectAllProposals,
    onSuccess: (data) => {
      toast.success(
        `Rejected ${data.rejected} proposal${data.rejected !== 1 ? "s" : ""}.`,
      );
      qc.invalidateQueries({ queryKey: ["agent-proposals"] });
    },
    onError: (e: Error) => toast.error(`Reject all failed: ${e.message}`),
  });

  const approveAllMutation = useMutation({
    mutationFn: approveAllProposals,
    onSuccess: (data: ApproveAllResult) => {
      if (data.failed === 0) {
        toast.success(
          `Approved and executed ${data.succeeded} proposal${data.succeeded !== 1 ? "s" : ""}.`,
        );
      } else {
        toast.warning(
          `${data.succeeded} approved, ${data.failed} failed. Check proposals for details.`,
        );
      }
      qc.invalidateQueries({ queryKey: ["agent-proposals"] });
    },
    onError: (e: Error) => toast.error(`Approve all failed: ${e.message}`),
  });

  const anyBusy =
    approveMutation.isPending ||
    rejectMutation.isPending ||
    rejectAllMutation.isPending ||
    approveAllMutation.isPending;

  if (isLoading) return <TableSkeleton rows={3} cols={3} />;

  return (
    <div>
      {/* Bulk action toolbar */}
      <div className="flex items-center justify-between px-4 py-2 border-b border-border/60 bg-secondary/30">
        <span className="text-xs text-muted-foreground">
          {proposals.length === 0
            ? "No pending proposals."
            : `${proposals.length} pending · auto-expire after 5 min`}
        </span>
        {proposals.length > 0 && (
          <div className="flex gap-2">
            <Button
              variant="outline"
              size="sm"
              className="gap-1.5 h-7 text-xs"
              disabled={anyBusy}
              onClick={() => rejectAllMutation.mutate()}
            >
              {rejectAllMutation.isPending ? (
                <Loader2 className="h-3.5 w-3.5 animate-spin" />
              ) : (
                <XCircle className="h-3.5 w-3.5" />
              )}
              Reject All
            </Button>
            <Button
              size="sm"
              className="gap-1.5 h-7 text-xs"
              disabled={anyBusy}
              onClick={() => approveAllMutation.mutate()}
            >
              {approveAllMutation.isPending ? (
                <Loader2 className="h-3.5 w-3.5 animate-spin" />
              ) : (
                <CheckCheck className="h-3.5 w-3.5" />
              )}
              Approve All
            </Button>
          </div>
        )}
      </div>

      {/* Per-proposal rows */}
      {proposals.length === 0 ? (
        <p className="text-sm text-muted-foreground px-4 py-6 text-center">
          No pending proposals.
        </p>
      ) : (
        <div className="divide-y divide-border/60">
          {proposals.map((p: AgentProposal) => (
            <div key={p.proposalId} className="px-4 py-3 flex flex-col gap-2">
              <div className="flex flex-wrap items-start gap-2">
                <Badge variant="outline" className="text-xs">
                  {p.type === "manufacturing"
                    ? "🏭 Manufacture"
                    : "📦 Supply order"}
                </Badge>
                <span className="text-sm font-medium">
                  Product #{p.productId} × {p.qty}
                </span>
                {p.vendorId && (
                  <span className="text-xs text-muted-foreground">
                    Vendor {p.vendorId}
                  </span>
                )}
                <ProposalRecommendationBadge proposal={p} />
                <span className="text-xs text-muted-foreground ml-auto">
                  from order #{p.salesOrderId}
                </span>
              </div>
              {p.rationale && (
                <p className="text-xs text-muted-foreground leading-relaxed">
                  {p.rationale}
                </p>
              )}
              <div className="flex gap-2">
                <Button
                  size="sm"
                  className="gap-1.5 h-7 text-xs"
                  disabled={anyBusy}
                  onClick={() => approveMutation.mutate(p.proposalId)}
                >
                  <Check className="h-3.5 w-3.5" /> Approve
                </Button>
                <Button
                  variant="outline"
                  size="sm"
                  className="gap-1.5 h-7 text-xs"
                  disabled={anyBusy}
                  onClick={() => rejectMutation.mutate(p.proposalId)}
                >
                  <X className="h-3.5 w-3.5" /> Reject
                </Button>
              </div>
            </div>
          ))}
        </div>
      )}
    </div>
  );
};

// ── Page ──────────────────────────────────────────────────────────────────────

const durationOptions: { value: HistoryDuration; label: string }[] = [
  { value: "hour", label: "Previous hour" },
  { value: "day", label: "Previous day" },
  { value: "all", label: "All" },
];

/** Surfaces recent unresolved supply bottlenecks so a planner can act on what the agent could not. */
const AttentionBanner: React.FC = () => {
  const approverRole = useApproverRole();
  const { data } = useQuery({
    queryKey: ["agent-run-history", "attention-banner"],
    queryFn: () => fetchAgentHistory({ status: "attention", from: historyFrom("day") }),
  });
  const runs = (data?.items ?? []).filter(run => (run.attention?.length ?? 0) > 0);
  if (runs.length === 0) return null;
  return (
    <Card className="doodle-card border-amber-400" role="region" aria-label="Supply bottlenecks needing attention">
      <CardHeader className="pb-2">
        <CardTitle className="text-sm flex items-center gap-2 text-amber-800">
          <AlertTriangle className="h-4 w-4" />
          {runs.length}{data?.nextCursor ? "+" : ""} {runs.length === 1 ? "order" : "orders"} in the last 24 hours hit supply bottlenecks the agent could not resolve
        </CardTitle>
        <CardDescription>
          Review the component's supply options, find another vendor or adjust production. Filter Activity History by
          "Needs {approverRole} attention" to see every case.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-2">
        {runs.slice(0, 3).map(run => (
          <div key={run.runId}>
            <p className="text-xs font-semibold">Order #{run.salesOrderId} · {formatRelative(run.enqueuedAt)}</p>
            <AttentionList items={run.attention ?? []} names={run.names} />
          </div>
        ))}
      </CardContent>
    </Card>
  );
};

const ActivityHistory: React.FC = () => {
  const approverRole = useApproverRole();
  const [status, setStatus] = useState("");
  const [duration, setDuration] = useState<HistoryDuration>("hour");
  const [cursors, setCursors] = useState<(string | undefined)[]>([undefined]);
  const cursor = cursors[cursors.length - 1];
  // The window start is computed per request so pushed refetches stay relative to now.
  const { data, isLoading, isError } = useQuery({
    queryKey: ["agent-run-history", status, duration, cursor],
    queryFn: () => fetchAgentHistory({ status, from: historyFrom(duration), cursor }),
  });
  const summary = useQuery({
    queryKey: ["agent-run-history", "summary", status, duration],
    queryFn: () => fetchAgentHistorySummary({ status, from: historyFrom(duration) }),
  });
  const reset = () => setCursors([undefined]);
  return <Card className="doodle-card">
    <CardHeader>
      <CardTitle className="text-sm">Activity History</CardTitle>
      <CardDescription>Saved for this environment's lifetime, including while the agent is Off.</CardDescription>
    </CardHeader>
    <CardContent className="space-y-3">
      <div className="flex flex-wrap gap-2 items-end">
        <label className="text-xs">Status<select aria-label="History status" className="block border rounded p-2 bg-background" value={status} onChange={e => { setStatus(e.target.value); reset(); }}>
          <option value="">All statuses</option>{Object.keys(statusConfig).map(value => <option key={value} value={value}>{statusConfig[value as keyof typeof statusConfig].label}</option>)}
          <option value="attention">Needs {approverRole} attention</option>
        </select></label>
        <label className="text-xs">Duration<select aria-label="History duration" className="block border rounded p-2 bg-background" value={duration} onChange={e => { setDuration(e.target.value as HistoryDuration); reset(); }}>
          {durationOptions.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}
        </select></label>
        <div className="text-xs ml-auto text-right" aria-live="polite">
          <span className="block text-muted-foreground">Estimated cost for range</span>
          {summary.isLoading ? <Skeleton className="h-5 w-24 ml-auto" /> : summary.isError ? <span>Unavailable</span> : summary.data && <span className="text-sm font-semibold tabular-nums" data-testid="history-cost-total" title="Sum of per-run estimates from current Azure list prices; not an invoice amount">
            {formatUsd(summary.data.estimatedUsd)}
            <span className="font-normal text-muted-foreground"> · {summary.data.runCount.toLocaleString()} {summary.data.runCount === 1 ? "run" : "runs"}</span>
          </span>}
        </div>
      </div>
      {isLoading ? <TableSkeleton rows={5} cols={3} /> : isError ? <p role="alert">Activity history could not be loaded.</p> : <>
        {data?.items.map(run => <RunEntry key={run.runId} run={run} />)}
        {!data?.items.length && <p className="text-sm text-muted-foreground">{data?.nextCursor ? "No matches in this segment. Continue to older activities." : "No matching activities."}</p>}
        <div className="flex items-center gap-3">
          <Button variant="outline" size="sm" disabled={cursors.length === 1} onClick={() => setCursors(cursors.slice(0, -1))}>Previous</Button>
          <span className="text-xs">Page {cursors.length}</span>
          <Button variant="outline" size="sm" disabled={!data?.nextCursor} onClick={() => setCursors([...cursors, data!.nextCursor!])}>Next</Button>
        </div>
      </>}
    </CardContent>
  </Card>;
};

const ManufacturingAgentPage: React.FC = () => {
  const { data: config, isLoading: configLoading } = useQuery({
    queryKey: ["manufacturing-agent-config"],
    queryFn: fetchAgentConfig,
  });
  const isOff = (config?.mode ?? 0) === 0;
  const isProposePending = config?.mode === 2 || config?.mode === 4;

  // Saved activity remains available when Off; freshness comes from Web PubSub.
  const { data: runs = [], isLoading: runsLoading, isError: runsError } = useQuery({
    queryKey: ["agent-runs"],
    queryFn: () => fetchAgentRuns(5),
  });

  const hasActiveRun = runs.some(
    (r) => r.status === "running" || r.status === "retrying",
  );

  return (
    <div className="container mx-auto p-4 md:p-6 space-y-6">
      <div>
        <h1 className="text-2xl md:text-3xl font-bold font-doodle flex items-center gap-2">
          <Bot className="h-7 w-7 text-doodle-blue" /> AI Manufacturing Agent
        </h1>
        <p className="text-muted-foreground text-sm mt-1 max-w-3xl">
          Control the agent's autonomy level, monitor its activity, and approve
          or reject proposed actions. The agent analyses every new order for
          inventory and manufacturing impact.
        </p>
      </div>

      {/* Top row: mode + queue */}
      <div className="grid grid-cols-1 lg:grid-cols-3 gap-4">
        <div className="lg:col-span-2">
          <ModeSelector />
        </div>
        <QueueStatusCard />
      </div>

      {/* Proposals (ProposePending and Guided) */}
      {isProposePending && (
        <Card className="doodle-card">
          <CardHeader className="pb-2">
            <CardTitle className="text-sm flex items-center gap-2">
              <ChevronRight className="h-4 w-4 text-doodle-blue" /> Pending
              Approvals
            </CardTitle>
            <CardDescription>
              {config?.mode === 4
                ? "The agent proposed these actions and a Decision model triaged them. Confident skips were rejected automatically; you approve or reject the rest."
                : "The agent has proposed the following actions. Review and approve or reject each one."}
            </CardDescription>
          </CardHeader>
          <CardContent className="p-0">
            <ProposalsPanel />
          </CardContent>
        </Card>
      )}

      <AttentionBanner />

      {/* Activity feed */}
      <Card className="doodle-card">
        <CardHeader className="pb-2">
          <div className="flex items-center justify-between">
            <CardTitle className="text-sm flex items-center gap-2">
              {hasActiveRun ? (
                <Loader2 className="h-4 w-4 text-doodle-blue animate-spin" />
              ) : (
                <Bot className="h-4 w-4 text-doodle-blue" />
              )}
              Recent Activity (5)
            </CardTitle>
            <span className="text-xs text-muted-foreground">
              {hasActiveRun ? "Live updates" : "Real-time"}
            </span>
          </div>
        </CardHeader>
        <CardContent className="p-0 px-4">
          {configLoading || runsLoading ? (
            <div className="py-4" data-testid="agent-activity-skeleton">
              <TableSkeleton rows={5} cols={3} />
            </div>
          ) : runsError ? <p role="alert" className="py-4 text-sm">Recent activity could not be loaded.</p> : isOff && runs.length === 0 ? (
            <div className="py-10 flex flex-col items-center gap-3 text-center">
              <Bot className="h-8 w-8 text-muted-foreground/40" />
              <p className="text-sm font-medium text-muted-foreground">
                Agent is Off
              </p>
              <p className="text-xs text-muted-foreground max-w-xs leading-relaxed">
                No orders are being analysed and no AI tokens are consumed.
                Select <span className="font-semibold">Read-Only</span> or
                higher above to start receiving activity.
              </p>
            </div>
          ) : runs.length === 0 ? (
            <div className="py-8 space-y-4 text-center">
              <p className="text-sm text-muted-foreground">
                No agent activity yet. The agent will start analysing orders as
                they come in.
              </p>
              <div className="mx-4 flex items-start gap-2 rounded-lg border border-doodle-blue/30 bg-doodle-blue/5 px-4 py-3 text-left">
                <Info className="h-4 w-4 shrink-0 mt-0.5 text-doodle-blue" />
                <p className="text-xs text-muted-foreground leading-relaxed">
                  Orders placed <span className="font-medium">before</span> the
                  agent was enabled are not retroactively queued — only new
                  orders will appear here. If the shopping simulator is running,
                  activity should appear within a few seconds of the next order.
                </p>
              </div>
            </div>
          ) : (
            runs.map((run) => <RunEntry key={run.runId} run={run} />)
          )}
        </CardContent>
      </Card>
      <ActivityHistory />
    </div>
  );
};

export default ManufacturingAgentPage;
