import { useQuery } from "@tanstack/react-query";
import { aiQualityService } from "@/services/aiQualityService";

// Runs are produced by opt-in scripts, not app mutations; React Query's focus refetch keeps this fresh without polling.
export const aiQualityKeys = {
  runs: ["admin", "ai-quality", "runs"] as const,
  run: (evalId: string, runId: string) => ["admin", "ai-quality", "run", evalId, runId] as const,
};

export const useAiQualityRuns = (enabled: boolean) => useQuery({
  queryKey: aiQualityKeys.runs,
  queryFn: ({ signal }) => aiQualityService.runs(signal),
  enabled,
  staleTime: 60_000,
});

export const useAiQualityRun = (selection: { evalId: string; runId: string } | null) => useQuery({
  queryKey: aiQualityKeys.run(selection?.evalId ?? "", selection?.runId ?? ""),
  queryFn: ({ signal }) => aiQualityService.run(selection!.evalId, selection!.runId, signal),
  enabled: selection !== null,
  staleTime: 5 * 60_000,
});
