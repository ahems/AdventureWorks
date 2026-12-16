import { MANUFACTURING_BASE } from "@/config/api";

const base = `${MANUFACTURING_BASE.replace(/\/$/, "")}/business-reviews`;

export type Target = "Finance" | "People";
export interface Policy {
  source: Target | "Executive";
  target: "Manufacturing";
  mode: "Disabled" | "ManualOnly" | "AutomaticAndManual";
  requireApproval: boolean;
}

export interface Review {
  id: string;
  objective: string;
  revision: number;
  from: string;
  to: string;
  origin: string;
  escalated?: boolean;
  departments: string[];
  status: string;
  expiresAt: string;
  tasks: { department: string; status: string; summary?: string; recommendation?: string }[];
  limitations: string[];
  report?: string;
}

interface Inbox {
  actor: string;
  items: Review[];
  policies: Policy[];
}

type Command =
  | { path: ""; body: { objective: string; departments: [Target]; from: string; to: string } }
  | { path: "/policy"; body: Policy }
  | { path: `/${string}/decision`; body: { revision: number; action: "authorize" | "decline" | "cancel" | "accept" | "reject" | "escalate"; department?: "Manufacturing" } };

export type Submit = (command: Command, onSuccess?: () => void) => void;

export async function getInbox(signal: AbortSignal): Promise<Inbox> {
  const response = await fetch(base, { signal, cache: "no-store" });
  if (!response.ok) throw new Error("Unable to load business reviews.");
  return response.json();
}

export async function postReview({ path, body }: Command) {
  const response = await fetch(base + path, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    const problem = await response.json().catch(() => null);
    throw new Error(problem?.error || "Could not save the review change.");
  }
}
