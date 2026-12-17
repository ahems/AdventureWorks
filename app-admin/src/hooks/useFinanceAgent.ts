import { keepPreviousData, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  financeApi,
  type FinanceAgentConfigUpdate,
} from "@/services/financeService";

/**
 * AI Finance Manager data. Every key lives under ["finance-agent"]; freshness comes from
 * Web PubSub "finance-agent" events dispatched by useRealTimeUpdates — never polling.
 */
export const financeAgentKeys = {
  all: ["finance-agent"] as const,
  config: ["finance-agent", "config"] as const,
  runs: ["finance-agent", "runs"] as const,
  history: ["finance-agent", "history"] as const,
  queue: ["finance-agent", "queue"] as const,
  proposals: ["finance-agent", "proposals"] as const,
};

export const useFinanceAgentConfig = () =>
  useQuery({ queryKey: financeAgentKeys.config, queryFn: financeApi.agentConfig });

export const useFinanceAgentRuns = (limit = 5) =>
  useQuery({ queryKey: [...financeAgentKeys.runs, limit], queryFn: () => financeApi.agentRuns(limit) });

export type HistoryDuration = "day" | "week" | "all";

/** Start of a relative history window, computed when the request is made. */
export function historyFrom(duration: HistoryDuration, now = Date.now()): string | undefined {
  if (duration === "all") return undefined;
  return new Date(now - (duration === "day" ? 86_400_000 : 7 * 86_400_000)).toISOString();
}

export const useFinanceAgentHistory = (status: string, duration: HistoryDuration, search: string, cursor?: string) =>
  useQuery({
    queryKey: [...financeAgentKeys.history, "page", status, duration, search, cursor ?? null],
    queryFn: () => financeApi.agentHistory({ status, from: historyFrom(duration), search, cursor }),
    placeholderData: keepPreviousData,
  });

export const useFinanceAgentHistorySummary = (status: string, duration: HistoryDuration) =>
  useQuery({
    queryKey: [...financeAgentKeys.history, "summary", status, duration],
    queryFn: () => financeApi.agentHistorySummary({ status, from: historyFrom(duration) }),
  });

export const useFinanceAgentQueue = () =>
  useQuery({ queryKey: financeAgentKeys.queue, queryFn: financeApi.queueStatus });

export const useFinanceProposals = (status: "pending" | "all" = "pending") =>
  useQuery({ queryKey: [...financeAgentKeys.proposals, status], queryFn: () => financeApi.proposals(status) });

export const useSaveFinanceAgentConfig = () => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (update: FinanceAgentConfigUpdate) => financeApi.saveAgentConfig(update),
    onSuccess: (saved) => {
      if (saved) qc.setQueryData(financeAgentKeys.config, saved);
      else void qc.invalidateQueries({ queryKey: financeAgentKeys.config });
    },
  });
};

const invalidateRunsAndProposals = (qc: ReturnType<typeof useQueryClient>) =>
  Promise.all([
    qc.invalidateQueries({ queryKey: financeAgentKeys.runs }),
    qc.invalidateQueries({ queryKey: financeAgentKeys.history }),
    qc.invalidateQueries({ queryKey: financeAgentKeys.queue }),
    qc.invalidateQueries({ queryKey: financeAgentKeys.proposals }),
  ]);

export const useStartFinanceReview = () => {
  const qc = useQueryClient();
  return useMutation({ mutationFn: financeApi.startReview, onSuccess: () => invalidateRunsAndProposals(qc) });
};

export const useProposalDecision = () => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, decision }: { id: string; decision: "approve" | "reject" }) =>
      decision === "approve" ? financeApi.approveProposal(id) : financeApi.rejectProposal(id),
    onSuccess: async () => {
      await invalidateRunsAndProposals(qc);
      await qc.invalidateQueries({ queryKey: ["finance"] });
    },
  });
};

export const useBulkProposalDecision = () => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (decision: "approve" | "reject") =>
      decision === "approve" ? financeApi.approveAllProposals() : financeApi.rejectAllProposals(),
    onSuccess: async () => {
      await invalidateRunsAndProposals(qc);
      await qc.invalidateQueries({ queryKey: ["finance"] });
    },
  });
};

export const useClearFinanceQueue = () => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (which: "queue" | "poison") =>
      which === "queue" ? financeApi.clearQueue() : financeApi.clearPoisonQueue(),
    onSuccess: () => qc.invalidateQueries({ queryKey: financeAgentKeys.queue }),
  });
};

/** Sends a Finance proposal to the AI HR Assistant (finance.write). */
export const useFinanceProposalHandoff = () => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => financeApi.handoffProposal(id),
    onSuccess: () => invalidateRunsAndProposals(qc),
  });
};
