import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  financeApi,
  type DateRange,
  type DiscontinueAction,
  type Dimension,
  type Direction,
  type FinanceActionResult,
  type LedgerFilter,
  type ListPriceAction,
  type MarginSort,
  type PromotionAction,
  type StoreCreditHoldAction,
  type StoreSort,
  rangeParams,
} from "@/services/financeService";

// Freshness comes from Web PubSub "finance" events invalidating ["finance"]; no polling.
const STALE_MS = 5 * 60 * 1000;

export const useFinanceOverview = () =>
  useQuery({ queryKey: ["finance", "overview"], queryFn: financeApi.overview, staleTime: STALE_MS });

export const useCashFlow = (bucket: string, range: DateRange = {}) =>
  useQuery({
    queryKey: ["finance", "cashflow", bucket, range],
    queryFn: () => {
      const { from, to } = rangeParams(range);
      return financeApi.cashFlow(bucket === "auto" ? undefined : bucket, from, to);
    },
    staleTime: STALE_MS,
    placeholderData: keepPreviousData,
  });

export const useCashBreakdown = (dimension: Dimension, direction: Direction, filter: LedgerFilter) =>
  useQuery({
    queryKey: ["finance", "breakdown", dimension, direction, filter],
    queryFn: () => financeApi.breakdown(dimension, direction, filter, 12),
    staleTime: STALE_MS,
    placeholderData: keepPreviousData,
  });

export const useWorkingCapital = () =>
  useQuery({ queryKey: ["finance", "working-capital"], queryFn: financeApi.workingCapital, staleTime: STALE_MS });

export const useCashLedger = (filter: LedgerFilter) =>
  useInfiniteQuery({
    queryKey: ["finance", "ledger", filter],
    queryFn: ({ pageParam }) => financeApi.ledger(filter, pageParam, 50),
    initialPageParam: null as number | null,
    getNextPageParam: (last) => last.nextCursor,
    staleTime: STALE_MS,
  });

export const useLedgerEntry = (id: number | null) =>
  useQuery({
    queryKey: ["finance", "ledger-entry", id],
    queryFn: () => financeApi.ledgerEntry(id!),
    enabled: id != null,
    staleTime: STALE_MS,
  });

export const usePostAdjustment = () => {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ amount, description }: { amount: number; description: string }) =>
      financeApi.postAdjustment(amount, description),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ["finance"] }),
  });
};

// ── Analytics drill-downs (keys under ["finance", "analytics"], refreshed by "finance" events) ──

export const useProductMargins = (range: DateRange, sort: MarginSort, productCategoryId?: number) =>
  useQuery({
    queryKey: ["finance", "analytics", "product-margins", range, sort, productCategoryId ?? null],
    queryFn: () => financeApi.productMargins(range, sort, productCategoryId),
    staleTime: STALE_MS,
    placeholderData: keepPreviousData,
  });

export const usePromotionPerformance = (range: DateRange) =>
  useQuery({
    queryKey: ["finance", "analytics", "promotions", range],
    queryFn: () => financeApi.promotions(range),
    staleTime: STALE_MS,
    placeholderData: keepPreviousData,
  });

export const useShipMethodCosts = (range: DateRange) =>
  useQuery({
    queryKey: ["finance", "analytics", "ship-methods", range],
    queryFn: () => financeApi.shipMethods(range),
    staleTime: STALE_MS,
    placeholderData: keepPreviousData,
  });

export const useStoreProfitability = (range: DateRange, sort: StoreSort) =>
  useQuery({
    queryKey: ["finance", "analytics", "stores", range, sort],
    queryFn: () => financeApi.stores(range, sort),
    staleTime: STALE_MS,
    placeholderData: keepPreviousData,
  });

export const usePayrollSummary = (range: DateRange) =>
  useQuery({
    queryKey: ["finance", "analytics", "payroll", range],
    queryFn: () => financeApi.payroll(range),
    staleTime: STALE_MS,
    placeholderData: keepPreviousData,
  });

export type FinanceActionRequest =
  | { kind: "list-price"; body: ListPriceAction }
  | { kind: "discontinue-product"; body: DiscontinueAction }
  | { kind: "promotion"; body: PromotionAction }
  | { kind: "store-credit-hold"; body: StoreCreditHoldAction };

export function runFinanceAction(request: FinanceActionRequest): Promise<FinanceActionResult> {
  switch (request.kind) {
    case "list-price":
      return financeApi.changeListPrice(request.body);
    case "discontinue-product":
      return financeApi.discontinueProduct(request.body);
    case "promotion":
      return financeApi.adjustPromotion(request.body);
    case "store-credit-hold":
      return financeApi.setStoreCreditHold(request.body);
  }
}

/** Executes a finance action; the server also pushes a "finance-action" event to every client. */
export const useFinanceAction = () => {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: runFinanceAction,
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ["finance"] }),
  });
};
