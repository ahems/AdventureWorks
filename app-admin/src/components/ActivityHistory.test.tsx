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

  it("shows usage as one horizontal table row with a list-price estimate", async () => {
    const estimatedCost = { pricedModel: "gpt-6.1-terra", deployment: "chat", estimatedUsd: 0.0112, inputPerMillion: 1,
      cachedInputPerMillion: 0.05, outputPerMillion: 5, routerFeePerMillion: null, basis: "Azure list price, Global Standard" };
    api.history.mockResolvedValue({ items: [{ ...item, usage: { model: "chat", inputTokens: 10000, outputTokens: 1000,
      cachedTokens: 4000, reasoningTokens: null }, estimatedCost }], nextCursor: null });
    api.details.mockResolvedValue({ evidence: { model: "chat", inputTokens: 10000, outputTokens: 1000, cachedTokens: 4000,
      durationMs: 2500, estimatedCost, decisionSummary: "Chose slow movers" } });
    render(<ActivityHistory feature="shopping" />);
    fireEvent.click(screen.getByRole("button", { name: "Activity History" }));
    expect(await screen.findByText(/11,000 tokens · est\. \$0\.0112/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "View full activity" }));
    const table = await screen.findByRole("table", { name: "Reported model usage" });
    const rows = table.querySelectorAll("tbody tr");
    expect(rows).toHaveLength(1);
    expect([...rows[0].querySelectorAll("td")].map(cell => cell.textContent))
      .toEqual(["chat (gpt-6.1-terra)", "10,000", "4,000", "1,000", "—", "11,000", "2.5s", "$0.0112"]);
    expect(screen.queryByText("Input Tokens")).not.toBeInTheDocument();
    expect(screen.getByText("Chose slow movers")).toBeInTheDocument();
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
