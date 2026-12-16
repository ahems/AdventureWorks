import React from "react";
import {
  AlertTriangle,
  Bot,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  Circle,
  Clock,
  Handshake,
  Loader2,
  Play,
  Search,
  Send,
  ThumbsDown,
  ThumbsUp,
  Trash2,
} from "lucide-react";
import { KpiSkeleton, TableSkeleton } from "@/components/LoadingSkeletons";
import { Skeleton } from "@/components/ui/skeleton";
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from "@/components/ui/alert-dialog";
import { FinanceWriteButton } from "@/components/finance/FinanceWriteButton";
import { useCan } from "@/hooks/useCan";
import { useToast } from "@/hooks/use-toast";
import {
  useBulkProposalDecision,
  useClearFinanceQueue,
  useFinanceAgentConfig,
  useFinanceAgentHistory,
  useFinanceAgentHistorySummary,
  useFinanceAgentQueue,
  useFinanceAgentRuns,
  useFinanceProposalHandoff,
  useFinanceProposals,
  useProposalDecision,
  useSaveFinanceAgentConfig,
  useStartFinanceReview,
  type HistoryDuration,
} from "@/hooks/useFinanceAgent";
import {
  approveLabel,
  executedActionText,
  FINANCE_AGENT_MODE_DESCRIPTIONS,
  FINANCE_AGENT_MODE_LABELS,
  FINANCE_AGENT_MODES,
  formatCountdown,
  formatRelative,
  handoffLabel,
  isAdvisory,
  isCapacityPaused,
  isFromHr,
  isRunActive,
  modeLabelFor,
  parseFinding,
  PROPOSAL_KIND_LABELS,
  PROPOSAL_STATUS_STYLES,
  proposalParameters,
  proposesActions,
  RECOMMENDATION_STYLES,
  remainingShutoffHours,
  reviewBlockedReason,
  TRIGGER_LABELS,
} from "@/lib/financeAgent";
import { Scopes } from "@/lib/permissions";
import {
  formatUsd,
  type FinanceAgentConfig,
  type FinanceAgentMode,
  type FinanceAgentRun,
  type FinanceProposal,
} from "@/services/financeService";

const errorText = (error: unknown) => (error instanceof Error ? error.message : "Request failed.");

/**
 * Display-only clock for countdowns and "x ago" labels. It only re-renders; it never
 * reads data — freshness comes from Web PubSub "finance-agent" events.
 */
function useNow(periodMs = 30_000) {
  const [now, setNow] = React.useState(() => Date.now());
  React.useEffect(() => {
    let handle: ReturnType<typeof setTimeout>;
    const tick = () => {
      setNow(Date.now());
      handle = setTimeout(tick, periodMs);
    };
    handle = setTimeout(tick, periodMs);
    return () => clearTimeout(handle);
  }, [periodMs]);
  return now;
}

const Badge = ({ className = "", children, ...rest }: React.HTMLAttributes<HTMLSpanElement>) => (
  <span className={`inline-flex items-center gap-1 border px-1.5 py-0.5 text-[11px] font-doodle ${className}`} {...rest}>
    {children}
  </span>
);

const button = "doodle-button font-doodle text-sm px-3 py-1.5 flex items-center gap-1.5 disabled:opacity-50 disabled:cursor-not-allowed";
const smallButton = "doodle-button font-doodle text-xs px-2 py-1 flex items-center gap-1 disabled:opacity-50 disabled:cursor-not-allowed";

// ── Configuration ────────────────────────────────────────────────────────────

const SHUTOFF_PRESETS = [1, 2, 4, 8, 24, 72];

const ConfigCard = ({ config, now }: { config: FinanceAgentConfig; now: number }) => {
  const save = useSaveFinanceAgentConfig();
  const { toast } = useToast();
  const [shutoff, setShutoff] = React.useState<string>("");
  const [cashFloor, setCashFloor] = React.useState(String(config.cashFloorUsd));
  const [runway, setRunway] = React.useState(String(config.minRunwayDays));
  const [cooldown, setCooldown] = React.useState(String(config.cooldownHours));
  const [confirmMode, setConfirmMode] = React.useState<FinanceAgentMode | null>(null);

  React.useEffect(() => {
    setCashFloor(String(config.cashFloorUsd));
    setRunway(String(config.minRunwayDays));
    setCooldown(String(config.cooldownHours));
  }, [config.cashFloorUsd, config.minRunwayDays, config.cooldownHours]);

  const persist = (mode: FinanceAgentMode, autoShutoffHours: number | undefined, extra = {}) =>
    save.mutate(
      { mode, autoShutoffHours, ...extra },
      {
        onSuccess: () => toast({ title: "AI Finance Manager updated" }),
        onError: (e) => toast({ title: "Could not save settings", description: errorText(e), variant: "destructive" }),
      },
    );

  const chooseMode = (mode: FinanceAgentMode) => {
    if (mode === config.mode) return;
    if (mode === 3) {
      setConfirmMode(mode);
      return;
    }
    persist(mode, mode === 0 ? undefined : shutoff ? Number(shutoff) : remainingShutoffHours(config.autoShutoffAt, now));
  };

  const thresholds = () => {
    const cash = Number(cashFloor);
    const days = Number(runway);
    const hours = Number(cooldown);
    if (!Number.isFinite(cash) || cash < 0) return "Cash floor must be zero or more.";
    if (!Number.isInteger(days) || days < 1 || days > 90) return "Minimum runway must be 1–90 days.";
    if (!Number.isInteger(hours) || hours < 1 || hours > 48) return "Cooldown must be 1–48 hours.";
    return null;
  };
  const thresholdError = thresholds();
  const shutoffLeft = formatCountdown(config.autoShutoffAt, now);

  return (
    <div className="doodle-card p-6" data-testid="finance-agent-config">
      <div className="flex flex-wrap items-start justify-between gap-2 mb-3">
        <div>
          <h2 className="font-doodle text-xl font-bold text-doodle-text flex items-center gap-2">
            <Bot className="w-5 h-5" /> Agent mode
          </h2>
          <p className="font-doodle text-sm text-doodle-text/60">{FINANCE_AGENT_MODE_DESCRIPTIONS[config.mode]}</p>
        </div>
        {config.autoShutoffAt && config.mode !== 0 && (
          <Badge className="border-doodle-text/40" data-testid="shutoff-countdown">
            <Clock className="w-3 h-3" /> Turns off in {shutoffLeft}
          </Badge>
        )}
      </div>
      <div className="flex flex-wrap gap-2 mb-4" role="radiogroup" aria-label="Agent mode">
        {FINANCE_AGENT_MODES.map((mode) => (
          <FinanceWriteButton
            key={mode}
            role="radio"
            aria-checked={config.mode === mode}
            className={`${button} ${config.mode === mode ? "doodle-button-primary" : ""}`}
            disabled={save.isPending}
            onClick={() => chooseMode(mode)}
          >
            {FINANCE_AGENT_MODE_LABELS[mode]}
          </FinanceWriteButton>
        ))}
      </div>
      <div className="grid grid-cols-1 md:grid-cols-4 gap-3 items-end">
        <label className="font-doodle text-sm flex flex-col gap-1">
          Auto-shutoff
          <select
            value={shutoff}
            onChange={(e) => setShutoff(e.target.value)}
            className="border-2 border-doodle-text bg-white px-2 py-1"
            aria-label="Auto-shutoff"
          >
            <option value="">Keep current</option>
            {SHUTOFF_PRESETS.map((h) => (
              <option key={h} value={h}>
                After {h}h
              </option>
            ))}
          </select>
        </label>
        <label className="font-doodle text-sm flex flex-col gap-1">
          Cash floor (USD)
          <input
            type="number"
            min={0}
            step={1000}
            value={cashFloor}
            onChange={(e) => setCashFloor(e.target.value)}
            className="border-2 border-doodle-text bg-white px-2 py-1"
          />
        </label>
        <label className="font-doodle text-sm flex flex-col gap-1">
          Min runway (days)
          <input
            type="number"
            min={1}
            max={90}
            value={runway}
            onChange={(e) => setRunway(e.target.value)}
            className="border-2 border-doodle-text bg-white px-2 py-1"
          />
        </label>
        <label className="font-doodle text-sm flex flex-col gap-1">
          Cooldown (hours)
          <input
            type="number"
            min={1}
            max={48}
            value={cooldown}
            onChange={(e) => setCooldown(e.target.value)}
            className="border-2 border-doodle-text bg-white px-2 py-1"
          />
        </label>
      </div>
      <div className="flex flex-wrap items-center gap-3 mt-3">
        <FinanceWriteButton
          className={`${button} doodle-button-primary`}
          disabled={save.isPending}
          disabledReason={thresholdError}
          onClick={() =>
            persist(config.mode, shutoff ? Number(shutoff) : remainingShutoffHours(config.autoShutoffAt, now), {
              cashFloorUsd: Number(cashFloor),
              minRunwayDays: Number(runway),
              cooldownHours: Number(cooldown),
            })
          }
        >
          {save.isPending && <Loader2 className="w-4 h-4 animate-spin" />} Save settings
        </FinanceWriteButton>
        <p className="font-doodle text-xs text-doodle-text/60">
          A review starts automatically when cash falls below the floor or runway drops below the minimum (at most once per
          cooldown). Last triggered: {formatRelative(config.lastTriggeredAt, now)}.
        </p>
      </div>
      {thresholdError && <p className="font-doodle text-xs text-doodle-accent mt-1">{thresholdError}</p>}
      <AlertDialog open={confirmMode !== null} onOpenChange={(open) => !open && setConfirmMode(null)}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>Enable Fully Autonomous mode?</AlertDialogTitle>
            <AlertDialogDescription>
              The agent will change list prices, discontinue products, adjust promotions and set store credit holds without
              asking. Advisory items (such as payroll) are still only handed off.
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel>Cancel</AlertDialogCancel>
            <AlertDialogAction
              onClick={() => {
                persist(3, shutoff ? Number(shutoff) : remainingShutoffHours(config.autoShutoffAt, now));
                setConfirmMode(null);
              }}
            >
              Enable
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </div>
  );
};

// ── Queue ────────────────────────────────────────────────────────────────────

const QueueCard = () => {
  const queue = useFinanceAgentQueue();
  const clear = useClearFinanceQueue();
  const { toast } = useToast();
  const run = (which: "queue" | "poison") =>
    clear.mutate(which, {
      onSuccess: () => toast({ title: which === "queue" ? "Review queue cleared" : "Failed reviews cleared" }),
      onError: (e) => toast({ title: "Could not clear the queue", description: errorText(e), variant: "destructive" }),
    });
  return (
    <div className="doodle-card p-4" data-testid="finance-agent-queue">
      <h3 className="font-doodle font-bold text-doodle-text mb-2">Review queue</h3>
      {queue.isLoading ? (
        <Skeleton className="h-16 w-full" />
      ) : queue.error || !queue.data ? (
        <p className="font-doodle text-sm text-doodle-accent">{errorText(queue.error)}</p>
      ) : (
        <>
          <div className="grid grid-cols-3 gap-2 font-doodle text-sm">
            <div>
              <p className="text-doodle-text/60 text-xs">Waiting</p>
              <p className="font-bold text-lg">{queue.data.pending}</p>
            </div>
            <div>
              <p className="text-doodle-text/60 text-xs">Failed</p>
              <p className={`font-bold text-lg ${queue.data.poisonQueue ? "text-doodle-accent" : ""}`}>{queue.data.poisonQueue}</p>
            </div>
            <div>
              <p className="text-doodle-text/60 text-xs">Status</p>
              <p className="font-bold">{queue.data.isProcessing ? "Processing" : "Idle"}</p>
            </div>
          </div>
          <div className="flex flex-wrap gap-2 mt-3">
            <FinanceWriteButton
              className={smallButton}
              disabledReason={queue.data.pending ? null : "The queue is empty."}
              disabled={clear.isPending}
              onClick={() => run("queue")}
            >
              <Trash2 className="w-3 h-3" /> Clear queue
            </FinanceWriteButton>
            <FinanceWriteButton
              className={smallButton}
              disabledReason={queue.data.poisonQueue ? null : "No failed reviews."}
              disabled={clear.isPending}
              onClick={() => run("poison")}
            >
              <Trash2 className="w-3 h-3" /> Clear failed
            </FinanceWriteButton>
          </div>
        </>
      )}
    </div>
  );
};

// ── Proposals ────────────────────────────────────────────────────────────────

const formatParam = (value: unknown) => {
  if (typeof value === "number") return value.toLocaleString();
  if (typeof value === "boolean") return value ? "yes" : "no";
  if (value == null) return "—";
  return typeof value === "string" ? value : JSON.stringify(value);
};

/** Show only the outcome that Finance is allowed to see, not a link into People. */
const HrHandoff = ({
  proposal,
  busy,
  onHandoff,
}: {
  proposal: FinanceProposal;
  busy?: boolean;
  onHandoff?: () => void;
}) => {
  const review = proposal.hrReview;
  if (review?.status === "completed") {
    return (
      <div className="font-doodle text-xs mt-2" data-testid="proposal-handoff-sent">
        <strong>HR review completed</strong>
        <p>{review.pending ?? 0} pending · {review.accepted ?? 0} accepted · {review.rejected ?? 0} rejected · {review.failed ?? 0} failed</p>
      </div>
    );
  }
  if (review?.status === "sent" || (!review && proposal.handoffId && proposal.handoffStatus !== "failed")) {
    return (
      <p className="inline-flex items-center gap-1 font-doodle text-xs text-doodle-blue mt-2" data-testid="proposal-handoff-sent">
        <Send className="w-3 h-3" /> HR review requested{review?.automatic === true ? " automatically" : ""}
      </p>
    );
  }
  if (!onHandoff) return null;
  return (
    <div>
      {review?.status === "failed" && <p className="text-xs mt-2">HR review did not complete.</p>}
      <FinanceWriteButton className={`${smallButton} mt-2`} disabled={busy || !!proposal.hrReviewUnavailable} onClick={onHandoff} data-testid="proposal-handoff-send">
        <Send className="w-3 h-3" /> {review?.status === "failed" ? "Retry HR review" : "Request HR review"}
      </FinanceWriteButton>
      {proposal.hrReviewUnavailable && <p className="text-xs mt-1">{proposal.hrReviewUnavailable}</p>}
    </div>
  );
};

export const ProposalCard = ({
  proposal,
  now,
  busy,
  onDecide,
  onHandoff,
}: {
  proposal: FinanceProposal;
  now: number;
  busy?: boolean;
  onDecide?: (decision: "approve" | "reject") => void;
  onHandoff?: () => void;
}) => {
  const advisory = isAdvisory(proposal);
  const handoff = handoffLabel(proposal.handoff);
  const status = PROPOSAL_STATUS_STYLES[proposal.status];
  const rec = proposal.decisionRecommendation ? RECOMMENDATION_STYLES[proposal.decisionRecommendation] : undefined;
  const params = Object.entries(proposalParameters(proposal));
  const pending = proposal.status === "pending";
  const countdown = pending ? formatCountdown(proposal.expiresAt, now) : null;

  return (
    <div className="border-2 border-doodle-text/30 p-3 bg-white" data-testid={`proposal-${proposal.proposalId}`}>
      <div className="flex flex-wrap items-center gap-1.5 mb-1">
        <Badge className="border-doodle-text/40">{PROPOSAL_KIND_LABELS[proposal.kind] ?? proposal.kind}</Badge>
        {advisory ? (
          <Badge className="border-amber-500 text-amber-700 bg-amber-50" data-testid="proposal-advisory">
            Advisory
          </Badge>
        ) : (
          <Badge className="border-doodle-green text-doodle-green" data-testid="proposal-executable">
            Executable
          </Badge>
        )}
        {handoff && (
          <Badge className="border-doodle-blue text-doodle-blue" data-testid="proposal-handoff">
            <Handshake className="w-3 h-3" /> {handoff}
          </Badge>
        )}
        {status && !pending && <Badge className={status.className}>{status.label}</Badge>}
        {rec && (
          <Badge className={rec.className} title={proposal.decisionRationale ?? undefined}>
            {rec.label}
            {proposal.decisionConfidence != null && ` (${Math.round(proposal.decisionConfidence * 100)}%)`}
          </Badge>
        )}
        {countdown && (
          <Badge className="border-doodle-text/30 text-doodle-text/70" data-testid="proposal-expiry">
            <Clock className="w-3 h-3" /> {countdown === "expired" ? "expiring" : `${countdown} left`}
          </Badge>
        )}
      </div>
      <p className="font-doodle font-bold text-doodle-text">{proposal.title}</p>
      {proposal.rationale && <p className="font-doodle text-sm text-doodle-text/70">{proposal.rationale}</p>}
      {proposal.decisionRationale && (
        <p className="font-doodle text-xs text-doodle-text/60 mt-1">Decision model: {proposal.decisionRationale}</p>
      )}
      <div className="flex flex-wrap gap-x-4 gap-y-0.5 font-doodle text-xs text-doodle-text/60 mt-1">
        {proposal.estimatedImpactUsd != null && <span>Estimated impact: {formatUsd(proposal.estimatedImpactUsd)}</span>}
        {params.map(([k, v]) => (
          <span key={k}>
            {k}: {formatParam(v)}
          </span>
        ))}
        {proposal.outcome && <span>Outcome: {proposal.outcome}</span>}
      </div>
      {pending && onDecide && (
        <div className="flex gap-2 mt-2">
          <FinanceWriteButton className={`${smallButton} doodle-button-primary`} disabled={busy} onClick={() => onDecide("approve")}>
            <ThumbsUp className="w-3 h-3" /> {approveLabel(proposal)}
          </FinanceWriteButton>
          <FinanceWriteButton className={smallButton} disabled={busy} onClick={() => onDecide("reject")}>
            <ThumbsDown className="w-3 h-3" /> Reject
          </FinanceWriteButton>
        </div>
      )}
      {advisory && pending && (
        <p className="font-doodle text-[11px] text-doodle-text/50 mt-1">
          Advisory items are acknowledged, not executed{handoff ? ` — the ${handoff} owns this decision` : ""}.
        </p>
      )}
      {proposal.handoff === "hr-agent" && <HrHandoff proposal={proposal} busy={busy} onHandoff={onHandoff} />}
    </div>
  );
};

const ProposalsPanel = ({ now }: { now: number }) => {
  const [reviewHistory, setReviewHistory] = React.useState(false);
  const proposals = useFinanceProposals(reviewHistory ? "all" : "pending");
  const decide = useProposalDecision();
  const bulk = useBulkProposalDecision();
  const handoff = useFinanceProposalHandoff();
  const { toast } = useToast();
  const items = (proposals.data ?? []).filter((p) => !reviewHistory || (p.handoff === "hr-agent" && (p.hrReview || p.handoffId)));

  const onHandoff = (id: string) =>
    handoff.mutate(id, {
      onSuccess: () => toast({ title: "HR review requested" }),
      onError: (e) => toast({ title: "Hand-off failed", description: errorText(e), variant: "destructive" }),
    });

  const onDecide = (id: string, decision: "approve" | "reject") =>
    decide.mutate(
      { id, decision },
      { onError: (e) => toast({ title: "Decision failed", description: errorText(e), variant: "destructive" }) },
    );
  const onBulk = (decision: "approve" | "reject") =>
    bulk.mutate(decision, {
      onSuccess: (r) =>
        toast({
          title: decision === "approve" ? "Approved pending proposals" : "Rejected pending proposals",
          description: r ? [r.executed != null && `${r.executed} executed`, r.acknowledged ? `${r.acknowledged} acknowledged` : null, r.rejected != null && `${r.rejected} rejected`, r.failed ? `${r.failed} failed` : null].filter(Boolean).join(", ") || undefined : undefined,
        }),
      onError: (e) => toast({ title: "Bulk decision failed", description: errorText(e), variant: "destructive" }),
    });

  return (
    <div className="doodle-card p-6" data-testid="finance-proposals">
      <div className="flex flex-wrap items-center justify-between gap-2 mb-3">
        <h2 className="font-doodle text-xl font-bold text-doodle-text">{reviewHistory ? "Recent HR reviews" : "Pending proposals"}</h2>
        <div className="flex gap-2">
          <button type="button" className={smallButton} onClick={() => setReviewHistory(!reviewHistory)}>
            {reviewHistory ? "Show pending proposals" : "Show HR review history"}
          </button>
          {!reviewHistory && <>
          <FinanceWriteButton
            className={smallButton}
            disabledReason={items.length ? null : "Nothing to approve."}
            disabled={bulk.isPending}
            onClick={() => onBulk("approve")}
          >
            <ThumbsUp className="w-3 h-3" /> Approve all
          </FinanceWriteButton>
          <FinanceWriteButton
            className={smallButton}
            disabledReason={items.length ? null : "Nothing to reject."}
            disabled={bulk.isPending}
            onClick={() => onBulk("reject")}
          >
            <ThumbsDown className="w-3 h-3" /> Reject all
          </FinanceWriteButton>
          </>}
        </div>
      </div>
      {proposals.isLoading ? (
        <TableSkeleton rows={3} cols={3} />
      ) : proposals.error ? (
        <p className="font-doodle text-sm text-doodle-accent">{errorText(proposals.error)}</p>
      ) : items.length === 0 ? (
        <p className="font-doodle text-sm text-doodle-text/60">{reviewHistory ? "No HR reviews yet." : "No proposals are waiting for a decision."}</p>
      ) : (
        <div className="space-y-2">
          {items.map((p) => (
            <ProposalCard
              key={p.proposalId}
              proposal={p}
              now={now}
              busy={decide.isPending || bulk.isPending || handoff.isPending}
              onDecide={reviewHistory ? undefined : (d) => onDecide(p.proposalId, d)}
              onHandoff={() => onHandoff(p.proposalId)}
            />
          ))}
        </div>
      )}
    </div>
  );
};

// ── Runs ─────────────────────────────────────────────────────────────────────

const RUN_STATUS_STYLES: Record<string, string> = {
  pending: "border-doodle-text/40 text-doodle-text/70",
  running: "border-doodle-blue text-doodle-blue",
  retrying: "border-amber-500 text-amber-700",
  completed: "border-doodle-green text-doodle-green",
  failed: "border-doodle-accent text-doodle-accent",
};

const formatDuration = (run: FinanceAgentRun) => {
  if (!run.startedAt || !run.completedAt) return null;
  const secs = Math.round((new Date(run.completedAt).getTime() - new Date(run.startedAt).getTime()) / 1000);
  if (!Number.isFinite(secs) || secs < 0) return null;
  return secs < 60 ? `${secs}s` : `${Math.floor(secs / 60)}m ${secs % 60}s`;
};

const formatMetric = (value: number | string) => (typeof value === "number" ? value.toLocaleString() : value);

const RunDetail = ({ run, now }: { run: FinanceAgentRun; now: number }) => {
  const finding = parseFinding(run.findingsSummary);
  const metrics = Object.entries(run.metrics ?? {});
  return (
    <div className="mt-3 space-y-3 font-doodle text-sm" data-testid={`run-detail-${run.runId}`}>
      {isCapacityPaused(run) && (
        <div className="border-2 border-amber-500 bg-amber-50 p-2 text-amber-800 flex items-center gap-2">
          <AlertTriangle className="w-4 h-4" /> Paused waiting for model capacity — the review resumes automatically.
        </div>
      )}
      {(run.error || run.lastError) && !isCapacityPaused(run) && (
        <div className="border-2 border-doodle-accent p-2 text-doodle-accent" role="alert">
          {run.error ?? run.lastError}
        </div>
      )}
      {finding && <p className="text-doodle-text whitespace-pre-line">{finding}</p>}
      {!!run.rootCauses?.length && (
        <div>
          <h4 className="font-bold mb-1">Root causes</h4>
          <ul className="space-y-1.5">
            {run.rootCauses.map((c, i) => (
              <li key={i} className="border-l-4 border-doodle-accent/60 pl-2">
                <p className="font-bold">
                  {c.title}
                  {c.impactUsd != null && <span className="ml-2 text-doodle-accent font-normal">{formatUsd(c.impactUsd)}</span>}
                </p>
                {c.detail && <p className="text-doodle-text/70">{c.detail}</p>}
                {c.evidence && <p className="text-xs text-doodle-text/50">Evidence: {c.evidence}</p>}
              </li>
            ))}
          </ul>
        </div>
      )}
      {!!run.actionsExecuted?.length && (
        <div>
          <h4 className="font-bold mb-1">Actions executed</h4>
          <ul className="list-disc ml-5">
            {run.actionsExecuted.map((a, i) => (
              <li key={i}>{executedActionText(a)}</li>
            ))}
          </ul>
        </div>
      )}
      {!!run.proposals?.length && (
        <div>
          <h4 className="font-bold mb-1">Proposals</h4>
          <div className="space-y-2">
            {run.proposals.map((p) => (
              <ProposalCard key={p.proposalId} proposal={p} now={now} />
            ))}
          </div>
        </div>
      )}
      {!!run.steps?.length && (
        <div>
          <h4 className="font-bold mb-1">Steps</h4>
          <ol className="space-y-0.5">
            {run.steps.map((s) => (
              <li key={s.key} className="flex items-start gap-1.5">
                {s.completedAt ? (
                  <CheckCircle2 className="w-4 h-4 text-doodle-green mt-0.5 shrink-0" />
                ) : isRunActive(run) ? (
                  <Loader2 className="w-4 h-4 animate-spin text-doodle-blue mt-0.5 shrink-0" />
                ) : (
                  <Circle className="w-4 h-4 text-doodle-text/40 mt-0.5 shrink-0" />
                )}
                <span>
                  {s.label}
                  {s.detail && <span className="block text-xs text-doodle-text/60 whitespace-pre-line">{s.detail}</span>}
                </span>
              </li>
            ))}
          </ol>
        </div>
      )}
      {!!run.toolEvidence?.length && (
        <details>
          <summary className="cursor-pointer font-bold">Tool evidence ({run.toolEvidence.length})</summary>
          <ul className="mt-1 space-y-1">
            {run.toolEvidence.map((t, i) => (
              <li key={t.callId ?? i} className="border border-doodle-text/20 p-2">
                <p className="text-xs">
                  <span className="font-bold">{t.name ?? t.type}</span>
                  {t.status && <span className="ml-2 text-doodle-text/60">{t.status}</span>}
                </p>
                {t.inputs != null && (
                  <pre className="text-[11px] whitespace-pre-wrap break-all text-doodle-text/70">{JSON.stringify(t.inputs, null, 1)}</pre>
                )}
                {t.result != null && (
                  <pre className="text-[11px] whitespace-pre-wrap break-all text-doodle-text/50 max-h-40 overflow-auto">
                    {typeof t.result === "string" ? t.result : JSON.stringify(t.result, null, 1)}
                  </pre>
                )}
              </li>
            ))}
          </ul>
        </details>
      )}
      {(metrics.length > 0 || run.estimatedCost) && (
        <div>
          <h4 className="font-bold mb-1">Usage</h4>
          {metrics.length > 0 && (
            <table className="text-xs" data-testid="run-usage">
              <tbody>
                {metrics.map(([k, v]) => (
                  <tr key={k}>
                    <td className="pr-4 text-doodle-text/60">{k}</td>
                    <td className="text-right">{formatMetric(v)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          {run.estimatedCost && (
            <p className="text-xs mt-1" title={run.estimatedCost.basis}>
              Estimated cost: <span className="font-bold">${run.estimatedCost.estimatedUsd.toFixed(4)}</span> (
              {run.estimatedCost.pricedModel}
              {run.estimatedCost.deployment ? ` via ${run.estimatedCost.deployment}` : ""})
            </p>
          )}
        </div>
      )}
    </div>
  );
};

export const RunEntry = ({ run, now, defaultOpen = false }: { run: FinanceAgentRun; now: number; defaultOpen?: boolean }) => {
  const [open, setOpen] = React.useState(defaultOpen);
  const duration = formatDuration(run);
  return (
    <li className="border-2 border-doodle-text/20 p-3 bg-white">
      <button className="w-full text-left flex flex-wrap items-center gap-2" onClick={() => setOpen((o) => !o)} aria-expanded={open}>
        {open ? <ChevronDown className="w-4 h-4" /> : <ChevronRight className="w-4 h-4" />}
        <Badge className={RUN_STATUS_STYLES[run.status] ?? "border-doodle-text/40"}>
          {isRunActive(run) && <Loader2 className="w-3 h-3 animate-spin" />}
          {isCapacityPaused(run) ? "paused" : run.status}
        </Badge>
        {isFromHr(run) ? (
          <Badge className="border-teal-600 text-teal-700 bg-teal-50" data-testid="run-from-hr">
            <Handshake className="w-3 h-3" /> {TRIGGER_LABELS[run.trigger]}
          </Badge>
        ) : (
          <span className="font-doodle font-bold">{TRIGGER_LABELS[run.trigger] ?? run.trigger}</span>
        )}
        <span className="font-doodle text-xs text-doodle-text/60">{modeLabelFor(run.modeLabel ?? run.mode)}</span>
        <span className="font-doodle text-xs text-doodle-text/60 ml-auto">
          {formatRelative(run.startedAt ?? run.enqueuedAt, now)}
          {duration && ` · ${duration}`}
          {run.estimatedCost && ` · $${run.estimatedCost.estimatedUsd.toFixed(4)}`}
        </span>
      </button>
      {open && <RunDetail run={run} now={now} />}
    </li>
  );
};

const RecentRuns = ({ now }: { now: number }) => {
  const runs = useFinanceAgentRuns(5);
  return (
    <div className="doodle-card p-6">
      <h2 className="font-doodle text-xl font-bold text-doodle-text mb-3">Recent reviews</h2>
      {runs.isLoading ? (
        <TableSkeleton rows={4} cols={3} />
      ) : runs.error ? (
        <p className="font-doodle text-sm text-doodle-accent">{errorText(runs.error)}</p>
      ) : !runs.data?.length ? (
        <p className="font-doodle text-sm text-doodle-text/60">No financial reviews yet.</p>
      ) : (
        <ul className="space-y-2">
          {runs.data.map((r, i) => (
            <RunEntry key={r.runId} run={r} now={now} defaultOpen={i === 0} />
          ))}
        </ul>
      )}
    </div>
  );
};

const HISTORY_STATUSES = ["", "completed", "failed", "running", "pending", "retrying"];
const DURATIONS: { value: HistoryDuration; label: string }[] = [
  { value: "day", label: "Last 24 hours" },
  { value: "week", label: "Last 7 days" },
  { value: "all", label: "All time" },
];

const RunHistory = ({ now }: { now: number }) => {
  const [status, setStatus] = React.useState("");
  const [duration, setDuration] = React.useState<HistoryDuration>("week");
  const [searchInput, setSearchInput] = React.useState("");
  const [search, setSearch] = React.useState("");
  const [cursors, setCursors] = React.useState<(string | undefined)[]>([undefined]);
  const cursor = cursors[cursors.length - 1];
  const history = useFinanceAgentHistory(status, duration, search, cursor);
  const summary = useFinanceAgentHistorySummary(status, duration);
  const reset = () => setCursors([undefined]);

  return (
    <div className="doodle-card p-6">
      <h2 className="font-doodle text-xl font-bold text-doodle-text mb-3">Review history</h2>
      <div className="flex flex-wrap gap-2 items-end mb-3">
        <select
          aria-label="History status"
          value={status}
          onChange={(e) => {
            setStatus(e.target.value);
            reset();
          }}
          className="border-2 border-doodle-text bg-white px-2 py-1 font-doodle text-sm"
        >
          {HISTORY_STATUSES.map((s) => (
            <option key={s} value={s}>
              {s ? s : "Any status"}
            </option>
          ))}
        </select>
        <select
          aria-label="History period"
          value={duration}
          onChange={(e) => {
            setDuration(e.target.value as HistoryDuration);
            reset();
          }}
          className="border-2 border-doodle-text bg-white px-2 py-1 font-doodle text-sm"
        >
          {DURATIONS.map((d) => (
            <option key={d.value} value={d.value}>
              {d.label}
            </option>
          ))}
        </select>
        <form
          className="flex gap-1"
          onSubmit={(e) => {
            e.preventDefault();
            setSearch(searchInput.trim());
            reset();
          }}
        >
          <input
            aria-label="Search findings"
            placeholder="Search findings…"
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
            className="border-2 border-doodle-text bg-white px-2 py-1 font-doodle text-sm"
          />
          <button type="submit" className={smallButton} aria-label="Search">
            <Search className="w-3 h-3" />
          </button>
        </form>
        <div className="ml-auto font-doodle text-xs text-doodle-text/60" data-testid="history-summary">
          {summary.isLoading ? (
            <Skeleton className="h-4 w-48" />
          ) : summary.data ? (
            <>
              {summary.data.runCount} reviews · est. ${summary.data.estimatedUsd.toFixed(4)}
              {summary.data.pricedRunCount < summary.data.runCount && ` (${summary.data.pricedRunCount} priced)`}
            </>
          ) : null}
        </div>
      </div>
      {history.isLoading ? (
        <TableSkeleton rows={5} cols={3} />
      ) : history.error ? (
        <p className="font-doodle text-sm text-doodle-accent">{errorText(history.error)}</p>
      ) : !history.data?.items.length ? (
        <p className="font-doodle text-sm text-doodle-text/60">No reviews match these filters.</p>
      ) : (
        <ul className="space-y-2">
          {history.data.items.map((r) => (
            <RunEntry key={r.runId} run={r} now={now} />
          ))}
        </ul>
      )}
      <div className="flex gap-2 mt-3">
        <button className={smallButton} disabled={cursors.length <= 1} onClick={() => setCursors((c) => c.slice(0, -1))}>
          Previous
        </button>
        <button
          className={smallButton}
          disabled={!history.data?.nextCursor}
          onClick={() => history.data?.nextCursor && setCursors((c) => [...c, history.data!.nextCursor!])}
        >
          Next
        </button>
      </div>
    </div>
  );
};

// ── Tab ──────────────────────────────────────────────────────────────────────

export const FinanceAgentTab = () => {
  const now = useNow();
  const config = useFinanceAgentConfig();
  const runs = useFinanceAgentRuns(5);
  const start = useStartFinanceReview();
  const canWrite = useCan(Scopes.FinanceWrite);
  const { toast } = useToast();
  const blocked = reviewBlockedReason(config.data, runs.data, canWrite);

  return (
    <div className="space-y-6">
      {config.isLoading ? (
        <div className="doodle-card p-6">
          <KpiSkeleton count={4} />
        </div>
      ) : config.error || !config.data ? (
        <div className="doodle-card p-6 font-doodle text-doodle-accent flex items-center gap-2" role="alert">
          <AlertTriangle className="w-5 h-5" /> {errorText(config.error)}
        </div>
      ) : (
        <ConfigCard config={config.data} now={now} />
      )}

      <div className="grid grid-cols-1 lg:grid-cols-3 gap-4">
        <div className="doodle-card p-4 lg:col-span-2 flex flex-col justify-between gap-3">
          <div>
            <h3 className="font-doodle font-bold text-doodle-text">Financial review</h3>
            <p className="font-doodle text-sm text-doodle-text/60">
              The agent reads the ledger and analytics, explains what is driving cash, and
              {config.data && proposesActions(config.data.mode)
                ? " proposes actions for you to approve."
                : config.data?.mode === 3
                  ? " acts on what it finds."
                  : " reports its findings."}
            </p>
          </div>
          <FinanceWriteButton
            className={`${button} doodle-button-primary self-start`}
            disabledReason={canWrite ? blocked : null}
            disabled={start.isPending}
            onClick={() =>
              start.mutate(undefined, {
                onSuccess: () => toast({ title: "Financial review queued" }),
                onError: (e) => toast({ title: "Could not start a review", description: errorText(e), variant: "destructive" }),
              })
            }
          >
            {start.isPending ? <Loader2 className="w-4 h-4 animate-spin" /> : <Play className="w-4 h-4" />} Run financial review
          </FinanceWriteButton>
        </div>
        <QueueCard />
      </div>

      {config.data?.mode === 0 && (
        <p className="font-doodle text-sm text-doodle-text/60" data-testid="finance-agent-off">
          The AI Finance Manager is Off. Pick a mode above to enable reviews; past results remain available below.
        </p>
      )}

      <ProposalsPanel now={now} />
      <RecentRuns now={now} />
      <RunHistory now={now} />
    </div>
  );
};
