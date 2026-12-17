import { useWebPubSub } from "./useWebPubSub";
import { useEffect } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { subscribeLiveUpdates, type LiveUpdate } from "@/lib/liveUpdates";

const GROUPS = [
  "orders",
  "warehouse",
  "shopping-simulator",
  "reviews",
  "promotions",
  "utilities",
  "manufacturing-agent",
  "manufacturing-ops",
  "supply-chain",
  "finance",
  "finance-agent",
  "people",
  "people-agent",
  "business-reviews",
];

const QUERY_KEYS: Record<string, string[][]> = {
  orders: [
    ["admin", "orders"], ["admin", "order"], ["admin", "store-orders"],
    ["admin", "stores"], ["admin", "shoppingCarts"], ["customer", "orders"],
    ["receipt-status"], ["order-lines"], ["reporting"], ["customer-stats"], ["dashboardStats"],
  ],
  warehouse: [
    ["admin", "inventory"], ["transactionHistory"], ["productTransactionHistory"],
    ["reporting", "inventory-by-category"], ["dashboardStats"],
  ],
  "shopping-simulator": [
    ["admin", "orders"], ["admin", "customers"], ["dashboardStats"], ["customer-stats"],
  ],
  reviews: [["admin", "reviews"], ["reviews"]],
  promotions: [["admin", "specialOffers"], ["admin", "specialOfferProducts"], ["reporting"]],
  utilities: [
    ["admin", "localizationCounts"], ["admin", "localizations"],
    ["admin", "productDescriptions"], ["admin", "productNames"],
  ],
  // People payloads are generic change signals (no record IDs), so each refreshes its whole domain.
  people: [["people"]],
  "people-agent": [["people-agent"]],
  "business-reviews": [["business-reviews"]],
};

/**
 * Event-specific invalidation for the Finance groups. A rule without `events` applies to
 * every event in the group; `otherEvents` catches events not named by any other rule so
 * new server events still refresh the whole domain.
 */
interface EventRule {
  group: string;
  events?: string[];
  otherEvents?: boolean;
  keys: string[][];
}

const FINANCE_AGENT_RUN_KEYS = [["finance-agent", "runs"], ["finance-agent", "history"], ["finance-agent", "queue"]];

export const EVENT_RULES: EventRule[] = [
  // Every cash/ledger change, including "finance-action", refreshes all ["finance", ...] reads.
  { group: "finance", keys: [["finance"]] },
  // Finance actions change list prices, product status, promotions and store credit.
  {
    group: "finance",
    events: ["finance-action"],
    keys: [
      ["admin", "products"], ["admin", "product"], ["admin", "specialOffers"],
      ["admin", "specialOfferProducts"], ["admin", "stores"], ["reporting"],
    ],
  },
  { group: "finance-agent", events: ["config-changed"], keys: [["finance-agent", "config"]] },
  { group: "finance-agent", events: ["hr-review-changed"], keys: [["finance-agent", "proposals"]] },
  { group: "finance-agent", events: ["run-started", "run-step"], keys: FINANCE_AGENT_RUN_KEYS },
  { group: "finance-agent", events: ["run-completed"], keys: [...FINANCE_AGENT_RUN_KEYS, ["finance-agent", "proposals"], ["finance", "overview"]] },
  {
    group: "finance-agent",
    events: ["proposal-created", "proposal-decided"],
    keys: [["finance-agent", "proposals"], ["finance-agent", "runs"], ["finance-agent", "history"]],
  },
  { group: "finance-agent", otherEvents: true, keys: [["finance-agent"]] },
];

const ruleMatches = (rule: EventRule, update: LiveUpdate) => {
  if (rule.group !== update.group) return false;
  if (rule.events) return !!update.event && rule.events.includes(update.event);
  if (rule.otherEvents) {
    return !EVENT_RULES.some(other => other.group === rule.group && other.events?.includes(update.event ?? ""));
  }
  return true;
};

/** Query keys invalidated for one pushed event (used by the dispatcher and its tests). */
export function queryKeysForUpdate(update: LiveUpdate): string[][] {
  const keys = [
    ...(QUERY_KEYS[update.group] ?? []),
    ...EVENT_RULES.filter(rule => ruleMatches(rule, update)).flatMap(rule => rule.keys),
  ];
  const seen = new Set<string>();
  return keys.filter(key => {
    const id = JSON.stringify(key);
    if (seen.has(id)) return false;
    seen.add(id);
    return true;
  });
}

/**
 * Subscribes to Web PubSub groups and dispatches custom events that
 * admin app pages can listen for to refresh their data.
 *
 * Status pages use useLiveUpdates to coalesce events into authorized reads.
 * Query-backed pages invalidate their domain caches from the same events.
 * Mount once at the app root.
 */
export function useRealTimeUpdates() {
  const queryClient = useQueryClient();
  useEffect(() => {
    const subscriptions = Object.entries(QUERY_KEYS).map(([group, keys]) =>
      subscribeLiveUpdates([group], async () => {
        await Promise.all(keys.map(async queryKey => {
          // An initial snapshot may predate the review signal, even on reconnect.
          const inFlight = group === "business-reviews" && queryClient.isFetching({ queryKey, type: "active" }) > 0;
          await queryClient.invalidateQueries({ queryKey }, { cancelRefetch: false });
          if (inFlight) await queryClient.invalidateQueries({ queryKey }, { cancelRefetch: false });
        }));
      }, () => true, false),
    );
    const eventSubscriptions = EVENT_RULES.map(rule =>
      subscribeLiveUpdates([rule.group], async () => {
        await Promise.all(rule.keys.map(queryKey =>
          queryClient.invalidateQueries({ queryKey }, { cancelRefetch: false }),
        ));
      }, update => ruleMatches(rule, update), false),
    );
    return () => [...subscriptions, ...eventSubscriptions].forEach(unsubscribe => unsubscribe());
  }, [queryClient]);
  useWebPubSub(GROUPS, (group, data) => {
    // Dispatch a custom DOM event so any component can listen
    window.dispatchEvent(
      new CustomEvent("webpubsub", {
        detail: { ...data, group },
      }),
    );
  });
}
