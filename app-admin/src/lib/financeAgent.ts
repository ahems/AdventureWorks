import type {
  FinanceAgentConfig,
  FinanceAgentMode,
  FinanceAgentRun,
  FinanceExecutedAction,
  FinanceProposal,
} from "@/services/financeService";

/** Presentation rules for the AI Finance Manager. Pure so they can be unit tested. */

export const FINANCE_AGENT_MODES: FinanceAgentMode[] = [0, 1, 2, 4, 3];

export const FINANCE_AGENT_MODE_LABELS: Record<FinanceAgentMode, string> = {
  0: "Off",
  1: "Read-Only",
  2: "Propose + Approve",
  3: "Fully Autonomous",
  4: "Guided (AI triage)",
};

export const FINANCE_AGENT_MODE_DESCRIPTIONS: Record<FinanceAgentMode, string> = {
  0: "Agent is disabled. No financial reviews run and no AI tokens are consumed.",
  1: "Agent investigates cash movements and explains root causes. No proposals or actions.",
  2: "Agent proposes price, product, promotion and credit actions. You approve each one before it executes.",
  3: "Agent changes list prices, discontinues products, adjusts promotions and sets credit holds automatically.",
  4: "Agent proposes actions and a Decision model triages each one: confident skips are rejected, the rest wait for you with a recommendation.",
};

/** Server modeLabel (enum name) → friendly label. */
export const modeLabelFor = (mode: number | string | null | undefined): string => {
  if (typeof mode === "number") return FINANCE_AGENT_MODE_LABELS[mode as FinanceAgentMode] ?? String(mode);
  switch (mode) {
    case "Off": return FINANCE_AGENT_MODE_LABELS[0];
    case "ReadOnly": return FINANCE_AGENT_MODE_LABELS[1];
    case "ProposePending": return FINANCE_AGENT_MODE_LABELS[2];
    case "FullyAutonomous": return FINANCE_AGENT_MODE_LABELS[3];
    case "Guided": return FINANCE_AGENT_MODE_LABELS[4];
    default: return mode ?? "—";
  }
};

export const ACTIVE_RUN_STATUSES = ["pending", "running", "retrying"];

export const isRunActive = (run: Pick<FinanceAgentRun, "status">) => ACTIVE_RUN_STATUSES.includes(run.status);

/** Why "Run financial review" is unavailable, or null when it can be started. */
export function reviewBlockedReason(
  config: Pick<FinanceAgentConfig, "mode"> | undefined,
  runs: Pick<FinanceAgentRun, "status">[] | undefined,
  canWrite: boolean,
): string | null {
  if (!canWrite) return "Requires the finance.write permission.";
  if (!config) return "Loading agent configuration…";
  if (config.mode === 0) return "The AI Finance Manager is Off. Choose a mode first.";
  if (runs?.some(isRunActive)) return "A financial review is already queued or running.";
  return null;
}

export const proposesActions = (mode: FinanceAgentMode | undefined) => mode === 2 || mode === 4;

// ── Proposals ────────────────────────────────────────────────────────────────

export const PROPOSAL_KIND_LABELS: Record<string, string> = {
  change_product_list_price: "Change list price",
  discontinue_product: "Discontinue product",
  adjust_promotion: "Adjust promotion",
  set_store_credit_hold: "Store credit hold",
  advisory: "Advisory",
};

const HANDOFF_LABELS: Record<string, string> = {
  "hr-agent": "AI HR Assistant",
  "manufacturing-agent": "Manufacturing agent",
  "supply-chain-agent": "Supply chain agent",
};

/** Human label for a hand-off target, e.g. "hr-agent" → "AI HR Assistant". */
export function handoffLabel(handoff: string | null | undefined): string | null {
  if (!handoff) return null;
  if (HANDOFF_LABELS[handoff]) return HANDOFF_LABELS[handoff];
  const words = handoff.replace(/[-_]+/g, " ").trim();
  return words.charAt(0).toUpperCase() + words.slice(1);
}

/** Advisory proposals are acknowledged, never executed. */
export const isAdvisory = (p: Pick<FinanceProposal, "executable" | "kind">) => !p.executable || p.kind === "advisory";

export const approveLabel = (p: Pick<FinanceProposal, "executable" | "kind">) => (isAdvisory(p) ? "Acknowledge" : "Approve");

export function proposalParameters(p: Pick<FinanceProposal, "parameters" | "parametersJson">): Record<string, unknown> {
  if (p.parameters && typeof p.parameters === "object") return p.parameters;
  if (!p.parametersJson) return {};
  try {
    const parsed = JSON.parse(p.parametersJson);
    return parsed && typeof parsed === "object" && !Array.isArray(parsed) ? parsed : {};
  } catch {
    return {};
  }
}

export const PROPOSAL_STATUS_STYLES: Record<string, { label: string; className: string }> = {
  pending: { label: "Awaiting decision", className: "border-blue-400 text-blue-700 bg-blue-50" },
  executed: { label: "Executed", className: "border-emerald-500 text-emerald-700 bg-emerald-50" },
  acknowledged: { label: "Acknowledged", className: "border-emerald-500 text-emerald-700 bg-emerald-50" },
  failed: { label: "Execution failed", className: "border-amber-500 text-amber-700 bg-amber-50" },
  rejected: { label: "Rejected", className: "border-slate-400 text-slate-600 bg-slate-50" },
  expired: { label: "Expired — no response", className: "border-rose-500 text-rose-700 bg-rose-50" },
};

export const RECOMMENDATION_STYLES: Record<string, { label: string; className: string }> = {
  execute: { label: "AI recommends approve", className: "border-doodle-green/40 text-doodle-green" },
  review: { label: "AI suggests review", className: "border-amber-500/40 text-amber-600" },
  skip: { label: "AI recommends skip", className: "border-destructive/40 text-destructive" },
};

/** Display-only remaining time, e.g. "23h 05m left"; computed from `now`, never triggers reads. */
export function formatCountdown(iso: string | null | undefined, now = Date.now()): string | null {
  if (!iso) return null;
  const remaining = new Date(iso).getTime() - now;
  if (!Number.isFinite(remaining)) return null;
  if (remaining <= 0) return "expired";
  const totalMins = Math.floor(remaining / 60_000);
  const h = Math.floor(totalMins / 60);
  const m = totalMins % 60;
  return h > 0 ? `${h}h ${String(m).padStart(2, "0")}m` : `${m}m`;
}

export function formatRelative(iso: string | null | undefined, now = Date.now()): string {
  if (!iso) return "—";
  const secs = Math.floor((now - new Date(iso).getTime()) / 1000);
  if (!Number.isFinite(secs)) return "—";
  if (secs < 60) return `${Math.max(0, secs)}s ago`;
  const mins = Math.floor(secs / 60);
  if (mins < 60) return `${mins}m ago`;
  const hours = Math.floor(mins / 60);
  if (hours < 48) return `${hours}h ${mins % 60}m ago`;
  return `${Math.floor(hours / 24)}d ago`;
}

export const executedActionText = (a: FinanceExecutedAction | string) =>
  typeof a === "string" ? a : [a.tool, a.target, a.summary].filter(Boolean).join(" · ");

/**
 * When the hosted agent's JSON could not be parsed the raw response is stored as
 * the findings summary — unwrap it so people read prose, not JSON.
 */
export function parseFinding(raw: string | null | undefined): string | null {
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

const RATE_LIMIT_PATTERN = /rate[ -]?limit|model capacity|429/i;

/** A model-capacity pause is expected in this demo (shared token quota) and is shown as a warning. */
export const isCapacityPaused = (run: Pick<FinanceAgentRun, "status" | "waitingForModelCapacity" | "lastError" | "error">) =>
  !!run.waitingForModelCapacity ||
  (run.status === "retrying" && RATE_LIMIT_PATTERN.test(run.lastError ?? run.error ?? ""));

export const TRIGGER_LABELS: Record<string, string> = {
  manual: "Manual review",
  "cash-floor": "Cash below floor",
  runway: "Runway below minimum",
  "hr-handoff": "From HR",
};

/** Runs started by an AI HR Assistant hand-off carry a "From HR" badge. */
export const isFromHr = (run: { trigger?: string | null }) => run.trigger === "hr-handoff";

/** Hours (1–72) to keep the current auto-shutoff when other settings are saved; undefined = none. */
export function remainingShutoffHours(autoShutoffAt: string | null | undefined, now = Date.now()): number | undefined {
  if (!autoShutoffAt) return undefined;
  const hours = Math.ceil((new Date(autoShutoffAt).getTime() - now) / 3_600_000);
  if (!Number.isFinite(hours) || hours <= 0) return undefined;
  return Math.min(72, Math.max(1, hours));
}
