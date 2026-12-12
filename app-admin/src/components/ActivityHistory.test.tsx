import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import ActivityHistory from "./ActivityHistory";

const api = vi.hoisted(() => ({ history: vi.fn(), details: vi.fn(), refresh: undefined as undefined | (() => Promise<unknown> | void) }));
vi.mock("@/services/utilityService", () => ({ getActivityHistory: api.history, getActivityDetails: api.details }));
vi.mock("@/hooks/useLiveUpdates", async () => {
  const React = await import("react");
  return { useLiveUpdates: (_groups: string[], refresh: () => Promise<unknown> | void, enabled: boolean, _accepts: unknown, key: string) => {
    api.refresh = refresh;
    React.useEffect(() => { if (enabled) void refresh(); }, [enabled, key]);
  } };
});
const item = { id: "row-1", at: "2026-12-11T12:00:00Z", status: "completed", title: "Promotion #1",
  summary: "Selected stock with slow sales", durationMs: 2500, hasDetails: true, category: "consumer" };

describe("Activity History", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    api.history.mockResolvedValue({ items: [item], nextCursor: "row-1" });
    api.details.mockResolvedValue({ evidence: { decisionSummary: "A very long decision ".repeat(400), inputTokens: 42,
      toolCalls: [{ name: "get_product_details", result: { ProductID: 42, Quantity: 10 } }] } });
  });

  it("opens saved history independently of live automation and expands full evidence", async () => {
    render(<ActivityHistory feature="shopping" />);
    expect(api.history).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Activity History" }));
    await screen.findByText("Promotion #1");
    expect(api.history).toHaveBeenCalledWith("shopping", expect.objectContaining({ limit: 20 }));
    fireEvent.click(screen.getByRole("button", { name: "View full activity" }));
    await screen.findByText("get_product_details");
    expect(screen.getByText("A very long decision ".repeat(400).trim())).toBeInTheDocument();
    expect(api.details).toHaveBeenCalledWith("shopping", "row-1");
  });

  it("pages older/newer records and restarts pagination when the status filter changes", async () => {
    render(<ActivityHistory feature="promotions" />);
    fireEvent.click(screen.getByRole("button", { name: "Activity History" }));
    await screen.findByText("Promotion #1");
    fireEvent.click(screen.getByRole("button", { name: "Older" }));
    await waitFor(() => expect(api.history).toHaveBeenLastCalledWith("promotions", expect.objectContaining({ cursor: "row-1" })));
    fireEvent.change(screen.getByLabelText("History status"), { target: { value: "failed" } });
    await waitFor(() => expect(api.history).toHaveBeenLastCalledWith("promotions", expect.objectContaining({ cursor: undefined, status: "failed" })));
  });

  it("shows failures explicitly and requests only five recent entries", async () => {
    api.history.mockRejectedValue(new Error("History unavailable"));
    render(<ActivityHistory feature="promotions" showRecent />);
    await screen.findByRole("alert");
    expect(screen.getByText("History unavailable")).toBeInTheDocument();
    expect(api.history).toHaveBeenCalledWith("promotions", { limit: 5 });
  });
});
