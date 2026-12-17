import { MANUFACTURING_BASE as BASE } from "@/config/api";

// ── Types ─────────────────────────────────────────────────────────────────────

export type ManufacturingAgentMode = 0 | 1 | 2 | 3 | 4; // Off | ReadOnly | ProposePending | FullyAutonomous | Guided

export const AGENT_MODE_LABELS: Record<ManufacturingAgentMode, string> = {
  0: "Off",
  1: "Read-Only",
  2: "Propose + Approve",
  3: "Fully Autonomous",
  4: "Guided (AI triage)",
};

export const AGENT_MODE_DESCRIPTIONS: Record<ManufacturingAgentMode, string> = {
  0: "Agent is disabled. No orders are analysed and no AI tokens are consumed.",
  1: "Agent analyses inventory and logs findings. No actions taken.",
  2: "Agent proposes supply orders and manufacturing runs. You approve each one before it executes.",
  3: "Agent places supply orders and starts manufacturing runs automatically.",
  4: "Agent proposes actions and a Decision model triages each one: confident skips are rejected, the rest wait for your approval with a recommendation and confidence.",
};

export interface AgentConfig {
  mode: ManufacturingAgentMode;
  modeLabel: string;
  isAgentActive: boolean;
  autoShutoffAt?: string | null; // ISO 8601 UTC — null = no shutoff
}

export interface AgentStep {
  key: string;
  label: string;
  startedAt: string;
  completedAt?: string | null;
}

export type AgentRunStatus =
  | "pending"
  | "running"
  | "retrying"
  | "completed"
  | "failed";

export interface AgentRun {
  runId: string;
  salesOrderId: number;
  customerId: number;
  modeLabel: string;
  status: AgentRunStatus;
  enqueuedAt: string;
  startedAt?: string | null;
  completedAt?: string | null;
  findingsSummary?: string | null;
  toolsUsed?: string[] | null;
  proposalIds?: string[] | null;
  actionsExecuted?: string[] | null;
  steps?: AgentStep[] | null;
  retryCount: number;
  retryAfterUtc?: string | null;
  lastError?: string | null;
  waitingForModelCapacity?: boolean;
  toolEvidence?: {
    type: string;
    name?: string | null;
    callId?: string | null;
    status?: string | null;
    inputs?: unknown;
    result?: unknown;
  }[] | null;
  metrics?: Record<string, number | string> | null;
  estimatedCost?: ModelCostEstimate | null;
  /** Supply bottlenecks the agent could not resolve and escalated for a human planner. */
  attention?: AgentAttentionItem[] | null;
  /** Proposals this run created, with what happened to each one since. */
  proposals?: AgentRunProposal[] | null;
  /** Current product and vendor names for the IDs this run's text references. */
  names?: CatalogNames | null;
}

export interface CatalogNames {
  products: Record<string, string>;
  vendors: Record<string, string>;
}

export type ProposalOutcome = "awaiting-approval" | "executed" | "approved" | "rejected" | "skipped" | "expired";

export interface AgentRunProposal {
  proposalId: string;
  type: "manufacturing" | "supply";
  productId: number;
  qty: number;
  vendorId?: string | null;
  rationale?: string | null;
  status: string;
  outcome: ProposalOutcome;
  decisionRecommendation?: string | null;
  createdAt: string;
  actionedAt?: string | null;
  executionResult?: string | null;
}

export interface AgentAttentionItem {
  productId?: number | null;
  componentId?: number | null;
  shortfall?: number | null;
  reason: string;
  suggestedAction?: string | null;
}

/** Read-time estimate from Azure retail list prices; not an invoice amount. */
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

export interface AgentHistoryFilters {
  status?: string;
  from?: string;
  cursor?: string;
}

export type HistoryDuration = "hour" | "day" | "all";

export interface AgentHistorySummary {
  runCount: number;
  pricedRunCount: number;
  estimatedUsd: number;
}

export interface AgentHistoryPage {
  items: AgentRun[];
  nextCursor: string | null;
}

export interface AgentQueueStatus {
  pending: number;
  poisonQueue: number;
  isProcessing: boolean;
  lastCompletedAt?: string | null;
  estimatedDrainMinutes?: number | null;
}

export type ProposalStatus = "pending" | "approved" | "rejected" | "executed";

export type ProposalRecommendation = "execute" | "review" | "skip";

export interface AgentProposal {
  proposalId: string;
  type: "manufacturing" | "supply";
  productId: number;
  qty: number;
  vendorId?: string | null;
  rationale?: string | null;
  status: ProposalStatus;
  salesOrderId: number;
  runId?: string | null;
  createdAt: string;
  actionedAt?: string | null;
  /** Guided mode only: Decision model triage. */
  decisionRecommendation?: ProposalRecommendation | null;
  decisionConfidence?: number | null;
  decisionReason?: string | null;
}

// ── API ───────────────────────────────────────────────────────────────────────

export async function fetchAgentConfig(): Promise<AgentConfig> {
  const res = await fetch(`${BASE}/manufacturing/agent-config`);
  if (!res.ok) throw new Error(`Failed to fetch agent config: ${res.status}`);
  return res.json();
}

export async function saveAgentMode(
  mode: ManufacturingAgentMode,
  autoShutoffHours?: number | null,
): Promise<AgentConfig> {
  const res = await fetch(`${BASE}/manufacturing/agent-config`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(
      autoShutoffHours != null ? { mode, autoShutoffHours } : { mode },
    ),
  });
  if (!res.ok) throw new Error(`Failed to save agent config: ${res.status}`);
  return res.json();
}

export async function fetchAgentRuns(limit = 5): Promise<AgentRun[]> {
  const res = await fetch(`${BASE}/manufacturing/agent-runs?limit=${limit}`);
  if (!res.ok) throw new Error(`Failed to fetch agent runs: ${res.status}`);
  return res.json();
}

export async function fetchAgentHistory(filters: AgentHistoryFilters): Promise<AgentHistoryPage> {
  const params = new URLSearchParams({ history: "true", limit: "20" });
  for (const [key, value] of Object.entries(filters)) if (value) params.set(key, value);
  const res = await fetch(`${BASE}/manufacturing/agent-runs?${params}`);
  if (!res.ok) throw new Error(`Failed to fetch agent history: ${res.status}`);
  return res.json();
}

/** Start of a relative history window, computed when the request is made. */
export function historyFrom(duration: HistoryDuration, now = Date.now()): string | undefined {
  if (duration === "all") return undefined;
  return new Date(now - (duration === "hour" ? 3_600_000 : 86_400_000)).toISOString();
}

export async function fetchAgentHistorySummary(filters: Omit<AgentHistoryFilters, "cursor">): Promise<AgentHistorySummary> {
  const params = new URLSearchParams({ history: "true", summary: "true" });
  for (const [key, value] of Object.entries(filters)) if (value) params.set(key, value);
  const res = await fetch(`${BASE}/manufacturing/agent-runs?${params}`);
  if (!res.ok) throw new Error(`Failed to fetch agent history summary: ${res.status}`);
  return res.json();
}

export async function fetchAgentQueueStatus(): Promise<AgentQueueStatus> {
  const res = await fetch(`${BASE}/manufacturing/agent-queue-status`);
  if (!res.ok) throw new Error(`Failed to fetch queue status: ${res.status}`);
  return res.json();
}

export async function clearAgentQueue(): Promise<void> {
  const res = await fetch(`${BASE}/manufacturing/agent-queue`, {
    method: "DELETE",
  });
  if (!res.ok) throw new Error(`Failed to clear agent queue: ${res.status}`);
}

export async function clearAgentPoisonQueue(): Promise<void> {
  const res = await fetch(`${BASE}/manufacturing/agent-queue/poison`, {
    method: "DELETE",
  });
  if (!res.ok) throw new Error(`Failed to clear poison queue: ${res.status}`);
}

export async function fetchAgentProposals(): Promise<AgentProposal[]> {
  const res = await fetch(`${BASE}/manufacturing/proposals?status=pending`);
  if (!res.ok) throw new Error(`Failed to fetch proposals: ${res.status}`);
  return res.json();
}

export async function approveProposal(
  proposalId: string,
): Promise<{ status: string; note?: string }> {
  const res = await fetch(
    `${BASE}/manufacturing/proposals/${proposalId}/approve`,
    {
      method: "POST",
    },
  );
  if (!res.ok) {
    const body = await res.text();
    // Parse the JSON body so we show "Vendor X not found" not the raw JSON blob
    try {
      const json = JSON.parse(body);
      throw new Error(json.error ?? json.message ?? body);
    } catch (parseErr) {
      if (parseErr instanceof SyntaxError)
        throw new Error(body || `Failed to approve proposal: ${res.status}`);
      throw parseErr;
    }
  }
  return res.json();
}

export async function rejectProposal(proposalId: string): Promise<void> {
  const res = await fetch(
    `${BASE}/manufacturing/proposals/${proposalId}/reject`,
    { method: "POST" },
  );
  if (!res.ok) throw new Error(`Failed to reject proposal: ${res.status}`);
}

export async function rejectAllProposals(): Promise<{ rejected: number }> {
  const res = await fetch(`${BASE}/manufacturing/proposals/reject-all`, {
    method: "POST",
  });
  if (!res.ok) throw new Error(`Failed to reject all proposals: ${res.status}`);
  return res.json();
}

export interface ApproveAllResult {
  succeeded: number;
  failed: number;
  errors: string[];
}

export async function approveAllProposals(): Promise<ApproveAllResult> {
  const res = await fetch(`${BASE}/manufacturing/proposals/approve-all`, {
    method: "POST",
  });
  if (!res.ok)
    throw new Error(`Failed to approve all proposals: ${res.status}`);
  return res.json();
}
