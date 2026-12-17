import { useQuery } from "@tanstack/react-query";
import { useMemo } from "react";
import { fetchManufacturingRoster, type RosterWorker } from "@/services/planningApi";

/** Local calendar date as YYYY-MM-DD. */
export function localIsoDate(now = new Date()): string {
  const pad = (n: number) => String(n).padStart(2, "0");
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
}

/** Published roster for a day; refreshed by the manufacturing-ops `roster-published` push event. */
export function useManufacturingRoster(date: string = localIsoDate()) {
  const query = useQuery({
    queryKey: ["manufacturing-roster", date],
    queryFn: () => fetchManufacturingRoster(date),
    staleTime: 60_000,
    retry: 1,
  });

  const byWorker = useMemo(() => {
    const map = new Map<number, RosterWorker>();
    query.data?.items.forEach((item) => map.set(item.businessEntityId, item));
    return map;
  }, [query.data]);

  return { ...query, byWorker };
}
