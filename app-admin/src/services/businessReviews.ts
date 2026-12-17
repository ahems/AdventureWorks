import { getFunctionsApiUrl } from "@/lib/utils";

export const departments = ["Finance", "People", "Manufacturing"] as const;
export type Department = typeof departments[number];
export type Actor = Department | "Executive" | "Diagnostics";

export interface ReviewTask {
  department: Department;
  status: string;
  summary?: string;
  recommendation?: string;
  costs?: { component: string; amountUsd: number; evidenceId: string }[];
  protocol?: string;
  durationMs?: number;
  tokens?: number;
  traceId?: string;
}

export interface Review {
  id: string;
  revision: number;
  objective: string;
  from: string;
  to: string;
  departments: Department[];
  status: string;
  origin: string;
  escalated?: boolean;
  checkpointId?: string;
  history?: { at: string; actor: string; action: string }[];
  createdAt: string;
  expiresAt: string;
  parentId?: string;
  plan?: string | string[];
  tasks: ReviewTask[];
  report?: string;
  identifiedCostUsd?: number;
  limitations: string[];
  memoryUsed: string[];
  estimatedUsd?: number;
  actualUsd?: number;
  comparisons?: { from: string; to: string; baselineUsd: number; observedUsd: number }[];
  simulatedUsd?: number;
}

interface Lesson {
  id: string;
  text: string;
  reviewId: string;
  expiresAt: string;
  status: string;
}

export interface Policy {
  source: string;
  target: string;
  mode: "Disabled" | "ManualOnly" | "AutomaticAndManual";
  requireApproval: boolean;
}

export interface ReviewInbox {
  actor: Actor;
  items: Review[];
  lessons: Lesson[];
  lessonOptions: string[];
  policies: Policy[];
}

export type Decision =
  | { action: "authorize" | "decline" | "cancel" | "simulate" | "compare" | "escalate" }
  | { action: "accept" | "reject"; department: Department }
  | { action: "endorse"; amountUsd?: number }
  | { action: "measure"; amountUsd: number };

export type ReviewCommand =
  | { path: ""; body: Pick<Review, "objective" | "from" | "to" | "departments" | "parentId"> }
  | { path: "/policy"; body: Policy }
  | { path: `/${string}/decision`; body: Decision & { revision: number } }
  | { path: `/${string}/memory`; body: { action: "approve"; text: string } | { action: "forget"; lessonId: string } };

export type Submit = (command: ReviewCommand, onSuccess?: () => void) => void;

function endpoint() {
  return `${getFunctionsApiUrl().replace(/\/$/, "")}/api/business-reviews`;
}

export async function getReviews(signal: AbortSignal): Promise<ReviewInbox> {
  const response = await fetch(endpoint(), { signal, cache: "no-store" });
  if (!response.ok) throw new Error("Unable to load business reviews.");
  return response.json();
}

export async function postReview({ path, body }: ReviewCommand): Promise<void> {
  const response = await fetch(endpoint() + path, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    const problem = await response.json().catch(() => null);
    throw new Error(problem?.error || "Could not save the review change.");
  }
}
