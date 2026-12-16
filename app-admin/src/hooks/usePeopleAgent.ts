import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { peopleApi, type PeopleAgentConfig, type StartPeopleRun } from "@/services/peopleService";

/**
 * AI HR Assistant data. Every key lives under ["people-agent"]; freshness comes from Web PubSub
 * "people-agent" events dispatched by useRealTimeUpdates — never polling.
 */
export const peopleAgentKeys = {
  all: ["people-agent"] as const,
  config: ["people-agent", "config"] as const,
  runs: ["people-agent", "runs"] as const,
  run: (runId: string) => ["people-agent", "run", runId] as const,
  queue: ["people-agent", "queue"] as const,
  proposals: ["people-agent", "proposals"] as const,
  handoffs: ["people-agent", "handoffs"] as const,
};

export const usePeopleAgentConfig = () => useQuery({ queryKey: peopleAgentKeys.config, queryFn: peopleApi.agentConfig });

export const usePeopleAgentRuns = () => useQuery({ queryKey: peopleAgentKeys.runs, queryFn: peopleApi.agentRuns });

export const usePeopleAgentRun = (runId: string | null) =>
  useQuery({
    queryKey: peopleAgentKeys.run(runId ?? ""),
    queryFn: () => peopleApi.agentRun(runId as string),
    enabled: !!runId,
  });

export const usePeopleAgentQueue = () => useQuery({ queryKey: peopleAgentKeys.queue, queryFn: peopleApi.queueStatus });

export const usePeopleProposals = (status: "pending" | "all" = "pending") =>
  useQuery({ queryKey: [...peopleAgentKeys.proposals, status], queryFn: () => peopleApi.proposals(status) });

export const usePeopleHandoffs = () => useQuery({ queryKey: peopleAgentKeys.handoffs, queryFn: peopleApi.handoffs });

export const useSavePeopleAgentConfig = () => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (config: PeopleAgentConfig) => peopleApi.saveAgentConfig(config),
    onSuccess: (saved) => {
      if (saved) qc.setQueryData(peopleAgentKeys.config, saved);
      else void qc.invalidateQueries({ queryKey: peopleAgentKeys.config });
    },
  });
};

export const useStartPeopleRun = () => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (body: StartPeopleRun) => peopleApi.startAgentRun(body),
    onSuccess: () => qc.invalidateQueries({ queryKey: peopleAgentKeys.all }),
  });
};

export const usePeopleProposalDecision = () => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, decision }: { id: string; decision: "approve" | "reject" }) =>
      decision === "approve" ? peopleApi.approveProposal(id) : peopleApi.rejectProposal(id),
    onSuccess: async () => {
      await qc.invalidateQueries({ queryKey: peopleAgentKeys.all });
      await qc.invalidateQueries({ queryKey: ["people"] });
    },
  });
};

export const usePeopleProposalHandoff = () => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => peopleApi.handoffProposal(id),
    onSuccess: () => qc.invalidateQueries({ queryKey: peopleAgentKeys.all }),
  });
};

export const useClearPeopleQueue = () => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (which: "queue" | "poison") => (which === "queue" ? peopleApi.clearQueue() : peopleApi.clearPoisonQueue()),
    onSuccess: () => qc.invalidateQueries({ queryKey: peopleAgentKeys.queue }),
  });
};
