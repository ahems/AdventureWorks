import { useQuery } from "@tanstack/react-query";
import { graphqlClient } from "@/lib/graphql-client";
import { getFunctionsApiUrl } from "@/lib/utils";
import { gql } from "graphql-request";

// Separate query for the five most-recent orders shown in the dashboard panel.
const GET_RECENT_ORDERS = gql`
  query GetRecentOrders {
    salesOrderHeaders(first: 5, orderBy: { OrderDate: DESC }) {
      items {
        SalesOrderID
        Status
        TotalDue
        OrderDate
      }
    }
  }
`;

export interface DashboardOrder {
  SalesOrderID: number;
  OrderDate: string;
  Status: number;
  TotalDue: number;
}

export interface DashboardStats {
  totalProducts: number;
  totalCustomers: number;
  totalOrders: number;
  pendingOrders: number;
  reviewsToModerate: number;
  recentOrders: DashboardOrder[];
}

// Map numeric SalesOrderHeader.Status to display string
// 1=In Process, 2=Approved, 3=Backordered, 4=Rejected, 5=Shipped, 6=Cancelled, 7=Delivered
export const ORDER_STATUS_LABELS: Record<number, string> = {
  1: "In Process",
  2: "Approved",
  3: "Backordered",
  4: "Rejected",
  5: "Shipped",
  6: "Cancelled",
  7: "Delivered",
};

export const getOrderStatusLabel = (status: number): string =>
  ORDER_STATUS_LABELS[status] ?? "Unknown";

interface DashboardCountsResponse {
  totalProducts: number;
  totalCustomers: number;
  totalOrders: number;
  pendingOrders: number;
  reviewsToModerate: number;
}

export interface DashboardStatsOptions {
  /** Persona holds sales.read (dashboard-counts route). */
  counts: boolean;
  /** Persona holds orders.read (recent orders via DAB). */
  recentOrders: boolean;
}

const skipped = <T>(): PromiseSettledResult<T> => ({ status: "rejected", reason: "skipped" });

export const useDashboardStats = ({ counts: loadCounts, recentOrders: loadRecent }: DashboardStatsOptions) => {
  return useQuery<DashboardStats>({
    // Real-time handlers invalidate the ["dashboardStats"] prefix.
    queryKey: ["dashboardStats", loadCounts, loadRecent],
    enabled: loadCounts || loadRecent,
    queryFn: async () => {
      // Load KPI counts and recent orders independently so one failing source
      // doesn't blank the whole dashboard. Sources the persona cannot read are skipped.
      const [countsResult, recentResult] = await Promise.all([
        loadCounts
          ? Promise.allSettled([
              fetch(`${getFunctionsApiUrl()}/api/reporting/dashboard-counts`).then((r) => {
                if (!r.ok) throw new Error(`dashboard-counts HTTP ${r.status}`);
                return r.json() as Promise<DashboardCountsResponse>;
              }),
            ]).then(([result]) => result)
          : skipped<DashboardCountsResponse>(),
        loadRecent
          ? Promise.allSettled([
              graphqlClient.request<{
                salesOrderHeaders?: { items: DashboardOrder[] };
              }>(GET_RECENT_ORDERS),
            ]).then(([result]) => result)
          : skipped<{ salesOrderHeaders?: { items: DashboardOrder[] } }>(),
      ]);

      if (countsResult.status === "rejected" && recentResult.status === "rejected") {
        throw loadCounts ? countsResult.reason : recentResult.reason;
      }
      if (loadCounts && countsResult.status === "rejected") {
        console.error("Dashboard counts failed:", countsResult.reason);
      }
      if (loadRecent && recentResult.status === "rejected") {
        console.error("Recent orders failed:", recentResult.reason);
      }

      const counts =
        countsResult.status === "fulfilled" ? countsResult.value : undefined;
      return {
        totalProducts: counts?.totalProducts ?? 0,
        totalCustomers: counts?.totalCustomers ?? 0,
        totalOrders: counts?.totalOrders ?? 0,
        pendingOrders: counts?.pendingOrders ?? 0,
        reviewsToModerate: counts?.reviewsToModerate ?? 0,
        recentOrders:
          recentResult.status === "fulfilled"
            ? (recentResult.value.salesOrderHeaders?.items ?? [])
            : [],
      };
    },
    staleTime: 2 * 60 * 1000,
  });
};
