import React from "react";
import { Link, useSearchParams } from "react-router-dom";
import {
  AlertTriangle,
  Bot,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  Circle,
  Handshake,
  Loader2,
  Play,
  Send,
  ThumbsDown,
  ThumbsUp,
  Trash2,
} from "lucide-react";
import { KpiSkeleton, TableSkeleton } from "@/components/LoadingSkeletons";
import { Badge, Empty, ErrorCard, PeoplePage, PeopleWriteButton, inputClass, smallButton } from "@/components/people/PeopleUi";
import { useCan } from "@/hooks/useCan";
import { useToast } from "@/hooks/use-toast";
import {
  useClearPeopleQueue,
  usePeopleAgentConfig,
  usePeopleAgentQueue,
  usePeopleAgentRun,
  usePeopleAgentRuns,
  usePeopleHandoffs,
  usePeopleProposalDecision,
  usePeopleProposalHandoff,
  usePeopleProposals,
  useSavePeopleAgentConfig,
  useStartPeopleRun,
} from "@/hooks/usePeopleAgent";
import { formatRelative } from "@/lib/financeAgent";
import { Scopes } from "@/lib/permissions";
import {
  addDays,
  errorText,
  formatUsd,
  mondayOf,
  type AgentHandoff,
  type PeopleAgentConfig,
  type PeopleAgentMode,
  type PeopleAgentRun,
  type PeopleProposal,
} from "@/services/peopleService";

/** Display-only clock for "x ago" labels; it never fetches. Freshness comes from "people-agent" events. */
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

const MODES: { value: PeopleAgentMode; label: string; description: string }[] = [
  { value: "ReadOnly", label: "Read only", description: "Analyses and advises; never proposes changes." },
  { value: "ProposePending", label: "Propose for approval", description: "Drafts rosters and decisions for an HR manager to approve." },
  {
    value: "FullyAutonomous",
    label: "Fully autonomous",
    description: "Executes low-risk proposals itself. Pay changes and publishing always need a human.",
  },
];

const PEOPLE_TRIGGER_LABELS: Record<string, string> = {
  manual: "Manual",
  "timecard-exceptions": "Timecard exceptions",
  "coverage-gap": "Coverage gap",
  "finance-handoff": "From Finance",
  "manufacturing-handoff": "From Manufacturing",
  "weekly-roster": "Weekly roster",
};

const AGENT_LABELS: Record<string, string> = {
  "finance-agent": "AI Finance Manager",
  "hr-agent": "AI HR Assistant",
  "manufacturing-agent": "Manufacturing Agent",
};
const agentLabel = (agent: string | null | undefined) => (agent ? AGENT_LABELS[agent] ?? agent : "—");

const KIND_LABELS: Record<string, string> = {
  roster_assignment: "Roster assignment",
  approve_timecards: "Approve timecards",
  time_off_decision: "Time-off decision",
  pay_adjustment: "Pay adjustment",
  transfer: "Transfer",
  hiring_request: "Hiring request",
  advisory: "Advisory",
};

const RUN_STATUS_STYLES: Record<string, string> = {
  queued: "border-doodle-text/40 text-doodle-text/70",
  running: "border-doodle-blue text-doodle-blue",
  completed: "border-doodle-green text-doodle-green",
  failed: "border-doodle-accent text-doodle-accent",
  deferred: "border-amber-500 text-amber-700",
};

const PROPOSAL_STATUS_STYLES: Record<string, string> = {
  pending: "border-amber-500 text-amber-700",
  approved: "border-doodle-green text-doodle-green",
  executed: "border-doodle-green text-doodle-green",
  acknowledged: "border-doodle-text/40 text-doodle-text/60",
  rejected: "border-doodle-accent text-doodle-accent",
};

const isActive = (run: PeopleAgentRun) => run.status === "queued" || run.status === "running";

// ── Configuration ────────────────────────────────────────────────────────────

const TRIGGERS: { key: keyof PeopleAgentConfig["triggers"]; label: string }[] = [
  { key: "manual", label: "Manual runs" },
  { key: "timecardExceptions", label: "Timecard exceptions" },
  { key: "coverageGap", label: "Coverage gaps" },
  { key: "weeklyRoster", label: "Weekly roster" },
];

const NumberField = ({
  label,
  value,
  onChange,
  min = 0,
  step = 1,
  disabled,
}: {
  label: string;
  value: number;
  onChange: (v: number) => void;
  min?: number;
  step?: number;
  disabled?: boolean;
}) => (
  <label className="font-doodle text-xs flex flex-col gap-1">
    {label}
    <input
      type="number"
      className={inputClass}
      min={min}
      step={step}
      value={value}
      disabled={disabled}
      onChange={(e) => onChange(Number(e.target.value))}
    />
  </label>
);

const ConfigCard = ({ canWrite }: { canWrite: boolean }) => {
  const config = usePeopleAgentConfig();
  const save = useSavePeopleAgentConfig();
  const { toast } = useToast();
  const [draft, setDraft] = React.useState<PeopleAgentConfig | null>(null);
  React.useEffect(() => {
    if (config.data) setDraft(config.data);
  }, [config.data]);

  if (config.isLoading || (!draft && !config.error)) return <KpiSkeleton count={4} />;
  if (config.error || !draft) return <ErrorCard error={config.error} />;

  const update = (patch: Partial<PeopleAgentConfig>) => setDraft({ ...draft, ...patch });
  const dirty = JSON.stringify(draft) !== JSON.stringify(config.data);
  const disabled = !canWrite || save.isPending;
  const onSave = () =>
    save.mutate({
      mode: draft.mode,
      enabled: draft.enabled,
      triggers: {
        manual: true,
        timecardExceptions: draft.triggers.timecardExceptions,
        coverageGap: draft.triggers.coverageGap,
        weeklyRoster: draft.triggers.weeklyRoster,
      },
      financeCollaboration: draft.financeCollaboration,
      acceptManufacturingRequests: draft.acceptManufacturingRequests,
      exceptionThreshold: draft.exceptionThreshold,
      costHandoffThresholdUsd: draft.costHandoffThresholdUsd,
      maxRunsPerDay: draft.maxRunsPerDay,
      coverageCooldownHours: draft.coverageCooldownHours,
    }, {
      onSuccess: () => toast({ title: "AI HR Assistant settings saved" }),
      onError: (e) => toast({ title: "Could not save settings", description: errorText(e), variant: "destructive" }),
    });

  return (
    <div className="doodle-card p-4" data-testid="people-agent-config">
      <div className="flex flex-wrap items-center justify-between gap-2 mb-3">
        <h2 className="font-doodle text-xl font-bold">Configuration</h2>
        <label className="font-doodle text-sm flex items-center gap-2">
          <input type="checkbox" checked={draft.enabled} disabled={disabled} onChange={(e) => update({ enabled: e.target.checked })} />
          Enabled
        </label>
      </div>
      <div className="grid md:grid-cols-3 gap-2 mb-3">
        {MODES.map((m) => (
          <label
            key={m.value}
            className={`border-2 p-2 cursor-pointer font-doodle ${draft.mode === m.value ? "border-doodle-accent bg-doodle-accent/5" : "border-doodle-text/20"}`}
          >
            <span className="flex items-center gap-2 text-sm font-bold">
              <input type="radio" name="people-agent-mode" checked={draft.mode === m.value} disabled={disabled} onChange={() => update({ mode: m.value })} />
              {m.label}
            </span>
            <span className="text-xs text-doodle-text/60">{m.description}</span>
          </label>
        ))}
      </div>
      <div className="flex flex-wrap gap-3 mb-3">
        {TRIGGERS.map((t) => (
          <label key={t.key} className="font-doodle text-xs flex items-center gap-1">
            <input
              type="checkbox"
              checked={draft.triggers[t.key]}
              disabled={disabled}
              onChange={(e) => update({ triggers: { ...draft.triggers, [t.key]: e.target.checked } })}
            />
            {t.label}
          </label>
        ))}
      </div>
      <fieldset className="border border-doodle-text/20 p-3 mb-3 space-y-2" disabled={disabled}>
        <legend className="px-1 font-doodle font-bold">Agent collaboration</legend>
        <label className="font-doodle text-sm flex flex-wrap items-center gap-2">
          Finance requests
          <select
            className={inputClass}
            value={draft.financeCollaboration}
            onChange={(e) => {
              const value = e.target.value;
              if (value === "Disabled" || value === "ManualOnly" || value === "AutomaticAndManual")
                update({ financeCollaboration: value });
            }}
          >
            <option value="Disabled">Disabled</option>
            <option value="ManualOnly">Manual requests only</option>
            <option value="AutomaticAndManual">Automatic and manual</option>
          </select>
        </label>
        <label className="font-doodle text-sm flex items-center gap-2">
          <input
            type="checkbox"
            checked={draft.acceptManufacturingRequests}
            onChange={(e) => update({ acceptManufacturingRequests: e.target.checked })}
          />
          Accept Manufacturing roster review requests
        </label>
        <p className="text-xs text-doodle-text/70">Incoming reviews never execute changes automatically. HR approves any proposed actions.</p>
      </fieldset>
      <div className="grid grid-cols-2 md:grid-cols-4 gap-3 mb-3">
        <NumberField label="Exception threshold" value={draft.exceptionThreshold} disabled={disabled} min={1} onChange={(v) => update({ exceptionThreshold: v })} />
        <NumberField
          label="Finance hand-off threshold (USD)"
          value={draft.costHandoffThresholdUsd}
          disabled={disabled}
          step={100}
          onChange={(v) => update({ costHandoffThresholdUsd: v })}
        />
        <NumberField label="Max runs per day" value={draft.maxRunsPerDay} disabled={disabled} min={1} onChange={(v) => update({ maxRunsPerDay: v })} />
        <NumberField
          label="Coverage cooldown (hours)"
          value={draft.coverageCooldownHours}
          disabled={disabled}
          onChange={(v) => update({ coverageCooldownHours: v })}
        />
      </div>
      <div className="flex items-center justify-between gap-2">
        <p className="font-doodle text-[11px] text-doodle-text/50">
          {draft.updatedBy ? `Last changed by ${draft.updatedBy}` : ""}
        </p>
        <PeopleWriteButton
          className={smallButton}
          disabled={!dirty || save.isPending}
          disabledReason={!dirty ? "No changes to save." : undefined}
          onClick={onSave}
        >
          Save settings
        </PeopleWriteButton>
      </div>
    </div>
  );
};

// ── Run now ──────────────────────────────────────────────────────────────────

const nextWeek = () => {
  const monday = addDays(mondayOf(new Date()), 7);
  return { from: monday, to: addDays(monday, 6) };
};

const RunNowCard = ({ onStarted }: { onStarted: (runId: string) => void }) => {
  const [params] = useSearchParams();
  const planNextWeek = params.get("plan") === "next-week";
  const [roster, setRoster] = React.useState(planNextWeek);
  const [range, setRange] = React.useState(nextWeek);
  const [prompt, setPrompt] = React.useState(
    planNextWeek ? "Plan next week's roster: fill coverage gaps with eligible employees and flag anything a manager must decide." : "",
  );
  const start = useStartPeopleRun();
  const { toast } = useToast();

  const onRun = () =>
    start.mutate(
      roster ? { trigger: "weekly-roster", from: range.from, to: range.to, prompt: prompt || undefined } : { trigger: "manual", prompt },
      {
        onSuccess: (run) => {
          toast({ title: "AI HR Assistant run queued" });
          if (run?.runId) onStarted(run.runId);
        },
        onError: (e) => toast({ title: "Could not start a run", description: errorText(e), variant: "destructive" }),
      },
    );

  return (
    <div className="doodle-card p-4" data-testid="people-run-now">
      <h2 className="font-doodle text-xl font-bold mb-2 flex items-center gap-2">
        <Play className="w-5 h-5" /> Run now
      </h2>
      <textarea
        className={`${inputClass} w-full min-h-[70px]`}
        aria-label="Instructions for the AI HR Assistant"
        placeholder="e.g. Which timecards this period need attention, and why?"
        value={prompt}
        onChange={(e) => setPrompt(e.target.value)}
      />
      <div className="flex flex-wrap items-end gap-3 mt-2">
        <label className="font-doodle text-xs flex items-center gap-1">
          <input type="checkbox" checked={roster} onChange={(e) => setRoster(e.target.checked)} />
          Draft a roster
        </label>
        {roster && (
          <>
            <label className="font-doodle text-xs flex flex-col">
              From
              <input type="date" className={inputClass} value={range.from} onChange={(e) => setRange({ ...range, from: e.target.value })} />
            </label>
            <label className="font-doodle text-xs flex flex-col">
              To
              <input type="date" className={inputClass} value={range.to} onChange={(e) => setRange({ ...range, to: e.target.value })} />
            </label>
          </>
        )}
        <PeopleWriteButton
          className={`${smallButton} doodle-button-primary ml-auto`}
          disabled={start.isPending || (!roster && !prompt.trim())}
          disabledReason={!roster && !prompt.trim() ? "Enter instructions first." : undefined}
          onClick={onRun}
        >
          {start.isPending ? <Loader2 className="w-3 h-3 animate-spin" /> : <Bot className="w-3 h-3" />} Run
        </PeopleWriteButton>
      </div>
    </div>
  );
};

// ── Queue ────────────────────────────────────────────────────────────────────

const QueueStrip = () => {
  const queue = usePeopleAgentQueue();
  const clear = useClearPeopleQueue();
  if (queue.isLoading) return <KpiSkeleton count={2} />;
  if (!queue.data) return null;
  const q = queue.data;
  return (
    <div className="flex flex-wrap items-center gap-3 font-doodle text-xs text-doodle-text/70" data-testid="people-agent-queue">
      <span>{q.isProcessing ? "Processing" : "Idle"}</span>
      <span>{q.pending} queued</span>
      {q.poisonQueue > 0 && <span className="text-doodle-accent">{q.poisonQueue} failed</span>}
      {q.pending > 0 && (
        <PeopleWriteButton className={smallButton} disabled={clear.isPending} onClick={() => clear.mutate("queue")}>
          <Trash2 className="w-3 h-3" /> Clear queue
        </PeopleWriteButton>
      )}
      {q.poisonQueue > 0 && (
        <PeopleWriteButton className={smallButton} disabled={clear.isPending} onClick={() => clear.mutate("poison")}>
          <Trash2 className="w-3 h-3" /> Clear failed
        </PeopleWriteButton>
      )}
    </div>
  );
};

// ── Proposals ────────────────────────────────────────────────────────────────

export const PeopleProposalCard = ({
  proposal,
  busy,
  onDecide,
  onHandoff,
}: {
  proposal: PeopleProposal;
  busy?: boolean;
  onDecide?: (decision: "approve" | "reject") => void;
  onHandoff?: () => void;
}) => {
  const pending = proposal.status === "pending";
  const isPay = proposal.kind === "pay_adjustment";
  const advisory = proposal.kind === "advisory" || !proposal.executable;
  const canSendToFinance = onHandoff && (proposal.handoff === "finance-agent" || proposal.handoff == null);
  return (
    <div className="border-2 border-doodle-text/20 p-3 font-doodle" data-testid={`people-proposal-${proposal.proposalId}`}>
      <div className="flex flex-wrap items-center gap-2 mb-1">
        <Badge className="border-doodle-blue text-doodle-blue">{KIND_LABELS[proposal.kind] ?? proposal.kind}</Badge>
        <Badge className={PROPOSAL_STATUS_STYLES[proposal.status] ?? "border-doodle-text/40"}>{proposal.status}</Badge>
        {proposal.autoExecuted && <Badge className="border-doodle-green text-doodle-green">Auto-executed</Badge>}
        {proposal.estimatedCostImpactUsd != null && (
          <Badge className="border-doodle-text/40">Cost impact {formatUsd(proposal.estimatedCostImpactUsd)}</Badge>
        )}
        {proposal.handoff && proposal.handoff !== "hr-agent" && (
          <Badge className="border-doodle-text/40">
            <Handshake className="w-3 h-3" /> {agentLabel(proposal.handoff)}
          </Badge>
        )}
      </div>
      <p className="font-bold text-sm">{proposal.title}</p>
      {proposal.rationale && <p className="text-xs text-doodle-text/70 mt-0.5">{proposal.rationale}</p>}
      {(pending || canSendToFinance) && (
        <div className="flex flex-wrap gap-2 mt-2">
          {pending && onDecide && (
            <>
              <PeopleWriteButton
                className={`${smallButton} doodle-button-primary`}
                scope={isPay ? Scopes.PeoplePayWrite : Scopes.PeopleWrite}
                disabled={busy}
                onClick={() => onDecide("approve")}
                aria-label={`${advisory ? "Acknowledge" : "Approve"} ${proposal.title}`}
              >
                <ThumbsUp className="w-3 h-3" /> {advisory ? "Acknowledge" : "Approve"}
              </PeopleWriteButton>
              <PeopleWriteButton
                className={smallButton}
                disabled={busy}
                onClick={() => onDecide("reject")}
                aria-label={`Reject ${proposal.title}`}
              >
                <ThumbsDown className="w-3 h-3" /> Reject
              </PeopleWriteButton>
            </>
          )}
          {canSendToFinance && (
            <PeopleWriteButton className={smallButton} disabled={busy} onClick={onHandoff} data-testid="people-proposal-handoff">
              <Send className="w-3 h-3" /> Send to AI Finance Manager
            </PeopleWriteButton>
          )}
        </div>
      )}
    </div>
  );
};

const ProposalsPanel = () => {
  const [status, setStatus] = React.useState<"pending" | "all">("pending");
  const proposals = usePeopleProposals(status);
  const decide = usePeopleProposalDecision();
  const handoff = usePeopleProposalHandoff();
  const { toast } = useToast();
  const items = proposals.data?.items ?? [];

  return (
    <div className="doodle-card p-4" data-testid="people-proposals">
      <div className="flex items-center justify-between mb-3">
        <h2 className="font-doodle text-xl font-bold">Proposals</h2>
        <select className={inputClass} aria-label="Proposal status" value={status} onChange={(e) => setStatus(e.target.value as "pending" | "all")}>
          <option value="pending">Pending</option>
          <option value="all">All</option>
        </select>
      </div>
      {proposals.isLoading ? (
        <TableSkeleton rows={4} cols={3} />
      ) : proposals.error ? (
        <ErrorCard error={proposals.error} />
      ) : items.length ? (
        <div className="space-y-2">
          {items.map((p) => (
            <PeopleProposalCard
              key={p.proposalId}
              proposal={p}
              busy={decide.isPending || handoff.isPending}
              onDecide={(decision) =>
                decide.mutate(
                  { id: p.proposalId, decision },
                  {
                    onSuccess: () => toast({ title: decision === "approve" ? "Proposal approved" : "Proposal rejected" }),
                    onError: (e) => toast({ title: "Decision failed", description: errorText(e), variant: "destructive" }),
                  },
                )
              }
              onHandoff={() =>
                handoff.mutate(p.proposalId, {
                  onSuccess: (r) =>
                    toast({
                      title: "Sent to the AI Finance Manager",
                      description: r?.targetRunId ? `Finance run ${r.targetRunId.slice(0, 8)} queued.` : undefined,
                    }),
                  onError: (e) => toast({ title: "Hand-off failed", description: errorText(e), variant: "destructive" }),
                })
              }
            />
          ))}
        </div>
      ) : (
        <Empty>{status === "pending" ? "Nothing waiting for a decision." : "No proposals yet."}</Empty>
      )}
    </div>
  );
};

// ── Hand-offs ────────────────────────────────────────────────────────────────

const handoffTargetLink = (h: AgentHandoff, incoming: boolean) => {
  const runId = h.targetRunId;
  if (!runId) return <span className="text-doodle-text/50">awaiting run</span>;
  const to = incoming ? `/people/assistant?run=${encodeURIComponent(runId)}` : `/finance?tab=agent&run=${encodeURIComponent(runId)}`;
  return (
    <Link to={to} className="underline">
      run {runId.slice(0, 8)}
    </Link>
  );
};

export const HandoffPanel = ({ handoffs }: { handoffs: AgentHandoff[] }) => {
  const now = useNow();
  const incoming = handoffs.filter((h) => h.targetAgent === "hr-agent");
  const outgoing = handoffs.filter((h) => h.sourceAgent === "hr-agent");
  const List = ({ items, isIncoming }: { items: AgentHandoff[]; isIncoming: boolean }) =>
    items.length ? (
      <ul className="space-y-1">
        {items.map((h) => (
          <li key={h.handoffId} className="font-doodle text-xs border-b border-doodle-text/10 pb-1">
            <span className="font-bold">{agentLabel(isIncoming ? h.sourceAgent : h.targetAgent)}</span>{" "}
            {h.automatic != null && <span>{h.automatic ? "· Automatic" : "· Human requested"} </span>}
            <Badge className="border-doodle-text/40">{h.status}</Badge> · {formatRelative(h.createdAt, now)} · {handoffTargetLink(h, isIncoming)}
            {h.summary && <p className="text-doodle-text/70">{h.summary}</p>}
          </li>
        ))}
      </ul>
    ) : (
      <Empty>None yet.</Empty>
    );
  return (
    <div className="doodle-card p-4" data-testid="people-handoffs">
      <h2 className="font-doodle text-xl font-bold mb-3 flex items-center gap-2">
        <Handshake className="w-5 h-5" /> Hand-offs
      </h2>
      <div className="grid md:grid-cols-2 gap-4">
        <div>
          <h3 className="font-doodle font-bold text-sm mb-1">Incoming (Finance, Manufacturing)</h3>
          <List items={incoming} isIncoming />
        </div>
        <div>
          <h3 className="font-doodle font-bold text-sm mb-1">Outgoing (to Finance)</h3>
          <List items={outgoing} isIncoming={false} />
        </div>
      </div>
    </div>
  );
};

const HandoffsSection = () => {
  const handoffs = usePeopleHandoffs();
  if (handoffs.isLoading) return <TableSkeleton rows={3} cols={3} />;
  if (handoffs.error) return <ErrorCard error={handoffs.error} />;
  return <HandoffPanel handoffs={handoffs.data?.items ?? []} />;
};

// ── Runs ─────────────────────────────────────────────────────────────────────

const StepIcon = ({ kind }: { kind: string }) =>
  kind === "error" ? (
    <AlertTriangle className="w-3 h-3 text-doodle-accent" />
  ) : kind === "done" || kind === "result" ? (
    <CheckCircle2 className="w-3 h-3 text-doodle-green" />
  ) : (
    <Circle className="w-3 h-3 text-doodle-text/40" />
  );

const RunDetail = ({ runId }: { runId: string }) => {
  const run = usePeopleAgentRun(runId);
  if (run.isLoading) return <TableSkeleton rows={4} cols={2} />;
  if (run.error || !run.data) return <ErrorCard error={run.error} />;
  const r = run.data;
  return (
    <div className="mt-2 pl-4 border-l-2 border-doodle-text/20 space-y-2 font-doodle text-xs" data-testid="people-run-detail">
      {r.summary && <p className="text-sm">{r.summary}</p>}
      {r.error && <p className="text-doodle-accent">{r.error}</p>}
      {r.findings.length > 0 && (
        <ul className="list-disc ml-4">
          {r.findings.map((f, i) => (
            <li key={i}>{f}</li>
          ))}
        </ul>
      )}
      {r.humanAttention.map((h, i) => (
        <div key={i} className="border border-amber-500 p-2">
          <p className="font-bold text-amber-700">{h.reason}</p>
          <p>{h.detail}</p>
          <p className="text-doodle-text/60">Suggested: {h.suggestedAction}</p>
        </div>
      ))}
      {r.steps.length > 0 && (
        <ol className="space-y-0.5">
          {r.steps.map((s, i) => (
            <li key={i} className="flex items-start gap-1">
              <StepIcon kind={s.kind} />
              <span>
                {s.tool && <span className="text-doodle-blue">{s.tool}: </span>}
                {s.text}
              </span>
            </li>
          ))}
        </ol>
      )}
      {r.handoffs && r.handoffs.length > 0 && (
        <p>
          Hand-offs:{" "}
          {r.handoffs.map((h) => (
            <span key={h.handoffId} className="mr-2">
              {agentLabel(h.sourceAgent)} → {agentLabel(h.targetAgent)} ({h.status})
            </span>
          ))}
        </p>
      )}
    </div>
  );
};

export const PeopleRunEntry = ({
  run,
  open,
  onToggle,
  now,
}: {
  run: PeopleAgentRun;
  open: boolean;
  onToggle: () => void;
  now: number;
}) => (
  <li className="border-b border-doodle-text/10 py-2" data-testid={`people-run-${run.runId}`}>
    <button type="button" className="w-full flex flex-wrap items-center gap-2 text-left font-doodle text-sm" onClick={onToggle} aria-expanded={open}>
      {open ? <ChevronDown className="w-4 h-4" /> : <ChevronRight className="w-4 h-4" />}
      {isActive(run) && <Loader2 className="w-3 h-3 animate-spin text-doodle-blue" />}
      <Badge className={RUN_STATUS_STYLES[run.status] ?? "border-doodle-text/40"}>{run.status}</Badge>
      <Badge className={run.trigger === "finance-handoff" ? "border-doodle-blue text-doodle-blue" : "border-doodle-text/40"} data-testid="people-run-trigger">
        {PEOPLE_TRIGGER_LABELS[run.trigger] ?? run.trigger}
      </Badge>
      <span className="flex-1 truncate">{run.summary ?? (isActive(run) ? "Working…" : "No summary")}</span>
      <span className="text-xs text-doodle-text/50">{formatRelative(run.createdAt, now)}</span>
    </button>
    {open && <RunDetail runId={run.runId} />}
  </li>
);

const RunsPanel = ({ selected, onSelect }: { selected: string | null; onSelect: (runId: string | null) => void }) => {
  const runs = usePeopleAgentRuns();
  const now = useNow();
  const items = runs.data?.items ?? [];
  return (
    <div className="doodle-card p-4" data-testid="people-runs">
      <div className="flex items-center justify-between mb-2">
        <h2 className="font-doodle text-xl font-bold">Runs</h2>
        <QueueStrip />
      </div>
      {runs.isLoading ? (
        <TableSkeleton rows={5} cols={3} />
      ) : runs.error ? (
        <ErrorCard error={runs.error} />
      ) : items.length ? (
        <ul>
          {selected && !items.some((r) => r.runId === selected) && (
            <li className="border-b border-doodle-text/10 py-2 font-doodle text-sm">
              Run {selected.slice(0, 8)}
              <RunDetail runId={selected} />
            </li>
          )}
          {items.map((run) => (
            <PeopleRunEntry
              key={run.runId}
              run={run}
              now={now}
              open={selected === run.runId}
              onToggle={() => onSelect(selected === run.runId ? null : run.runId)}
            />
          ))}
        </ul>
      ) : (
        <Empty>No runs yet. Start one above.</Empty>
      )}
    </div>
  );
};

// ── Page ─────────────────────────────────────────────────────────────────────

const HrAssistantPage = () => {
  const [params, setParams] = useSearchParams();
  const selected = params.get("run");
  const config = usePeopleAgentConfig();
  const canWrite = useCan(Scopes.PeopleWrite);
  const select = (runId: string | null) =>
    setParams(
      (prev) => {
        const next = new URLSearchParams(prev);
        if (runId) next.set("run", runId);
        else next.delete("run");
        next.delete("plan");
        return next;
      },
      { replace: true },
    );

  return (
    <PeoplePage
      icon={Bot}
      title="AI HR Assistant"
      subtitle="Plans rosters, triages timecard exceptions and works with the AI Finance Manager on labour cost."
      actions={
        config.data && (
          <Badge className="border-doodle-text/40">{MODES.find((m) => m.value === config.data?.mode)?.label ?? config.data.mode}</Badge>
        )
      }
    >
      <div className="grid lg:grid-cols-2 gap-6 mb-6">
        <ConfigCard canWrite={canWrite} />
        <RunNowCard onStarted={select} />
      </div>
      <div className="grid lg:grid-cols-2 gap-6 mb-6">
        <RunsPanel selected={selected} onSelect={select} />
        <ProposalsPanel />
      </div>
      <HandoffsSection />
    </PeoplePage>
  );
};

export default HrAssistantPage;
