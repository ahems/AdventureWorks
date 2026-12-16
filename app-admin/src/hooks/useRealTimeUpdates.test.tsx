import { afterEach, describe, expect, it, vi } from "vitest";
import { renderHook } from "@testing-library/react";
import React from "react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";

vi.mock("./useWebPubSub", () => ({ useWebPubSub: vi.fn() }));

import { queryKeysForUpdate, useRealTimeUpdates } from "@/hooks/useRealTimeUpdates";

const ids = (keys: string[][]) => keys.map((k) => JSON.stringify(k));

describe("finance real-time invalidation", () => {
  afterEach(() => vi.useRealTimers());

  it("maps finance events to finance reads and finance actions to the touched admin domains", () => {
    expect(ids(queryKeysForUpdate({ group: "finance", event: "finance-changed" }))).toEqual([JSON.stringify(["finance"])]);
    const action = ids(queryKeysForUpdate({ group: "finance", event: "finance-action" }));
    expect(action).toEqual(
      expect.arrayContaining(ids([["finance"], ["admin", "products"], ["admin", "specialOffers"], ["admin", "stores"]])),
    );
  });

  it("maps each finance-agent event to its own keys", () => {
    expect(ids(queryKeysForUpdate({ group: "finance-agent", event: "config-changed" }))).toEqual(ids([["finance-agent", "config"]]));
    const step = ids(queryKeysForUpdate({ group: "finance-agent", event: "run-step" }));
    expect(step).toEqual(ids([["finance-agent", "runs"], ["finance-agent", "history"], ["finance-agent", "queue"]]));
    const completed = ids(queryKeysForUpdate({ group: "finance-agent", event: "run-completed" }));
    expect(completed).toEqual(expect.arrayContaining(ids([["finance-agent", "proposals"], ["finance", "overview"]])));
    const decided = ids(queryKeysForUpdate({ group: "finance-agent", event: "proposal-decided" }));
    expect(decided).toEqual(ids([["finance-agent", "proposals"], ["finance-agent", "runs"], ["finance-agent", "history"]]));
    expect(ids(queryKeysForUpdate({ group: "finance-agent", event: "something-new" }))).toEqual(ids([["finance-agent"]]));
  });

  it("invalidates only the matching keys when a webpubsub event arrives", async () => {
    vi.useFakeTimers();
    const client = new QueryClient();
    const invalidate = vi.spyOn(client, "invalidateQueries").mockResolvedValue();
    const wrapper = ({ children }: { children: React.ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    );
    const { unmount } = renderHook(() => useRealTimeUpdates(), { wrapper });
    expect(invalidate).not.toHaveBeenCalled();

    window.dispatchEvent(new CustomEvent("webpubsub", { detail: { group: "finance-agent", event: "proposal-created" } }));
    await vi.advanceTimersByTimeAsync(300);

    const keys = ids(invalidate.mock.calls.map(([filters]) => filters?.queryKey as string[]));
    expect(keys.sort()).toEqual(ids([["finance-agent", "proposals"], ["finance-agent", "runs"], ["finance-agent", "history"]]).sort());
    unmount();
  });
});

describe("people real-time invalidation", () => {
  it("maps the people and people-agent groups to their whole domains", () => {
    expect(ids(queryKeysForUpdate({ group: "people", event: "people-changed" }))).toEqual(ids([["people"]]));
    expect(ids(queryKeysForUpdate({ group: "people-agent", event: "people-agent-changed" }))).toEqual(ids([["people-agent"]]));
  });

  it("refreshes role-scoped business reviews on generic signals and reconnect", async () => {
    vi.useFakeTimers();
    const client = new QueryClient();
    const invalidate = vi.spyOn(client, "invalidateQueries").mockResolvedValue();
    const wrapper = ({ children }: { children: React.ReactNode }) =>
      <QueryClientProvider client={client}>{children}</QueryClientProvider>;
    const { unmount } = renderHook(() => useRealTimeUpdates(), { wrapper });
    try {
      window.dispatchEvent(new CustomEvent("webpubsub", { detail: { group: "business-reviews" } }));
      await vi.advanceTimersByTimeAsync(300);
      expect(invalidate).toHaveBeenCalledWith({ queryKey: ["business-reviews"] }, { cancelRefetch: false });
      invalidate.mockClear();
      window.dispatchEvent(new Event("webpubsub-reconnected"));
      await vi.advanceTimersByTimeAsync(300);
      expect(invalidate).toHaveBeenCalledWith({ queryKey: ["business-reviews"] }, { cancelRefetch: false });
    } finally {
      unmount();
      vi.useRealTimers();
    }
  });
});
