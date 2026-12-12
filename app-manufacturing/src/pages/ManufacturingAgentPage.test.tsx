import { cleanup, fireEvent, render, screen, within, waitFor } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { MemoryRouter } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { fetchAgentConfig, fetchAgentHistory, fetchAgentProposals, fetchAgentQueueStatus, fetchAgentRuns } from "@/services/agentApi";
import ManufacturingAgentPage from "./ManufacturingAgentPage";

vi.mock("@/services/agentApi", () => ({
  fetchAgentConfig: vi.fn(),
  saveAgentMode: vi.fn(),
  fetchAgentRuns: vi.fn(),
  fetchAgentHistory: vi.fn().mockResolvedValue({ items: [], nextCursor: null }),
  fetchAgentQueueStatus: vi.fn(),
  fetchAgentProposals: vi.fn().mockResolvedValue([]),
  approveProposal: vi.fn(),
  rejectProposal: vi.fn(),
  rejectAllProposals: vi.fn(),
  approveAllProposals: vi.fn(),
  AGENT_MODE_LABELS: { 0: "Off", 1: "Read-Only", 2: "Propose", 3: "Autonomous", 4: "Guided" },
  AGENT_MODE_DESCRIPTIONS: { 0: "", 1: "", 2: "", 3: "", 4: "" },
}));
vi.mock("sonner", () => ({ toast: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() } }));

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

function renderPage() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={client}>
      <MemoryRouter>
        <ManufacturingAgentPage />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

it("shows loading skeletons while the agent config, queue and runs load", () => {
  vi.mocked(fetchAgentConfig).mockReturnValue(new Promise(() => {}));
  vi.mocked(fetchAgentQueueStatus).mockReturnValue(new Promise(() => {}));
  vi.mocked(fetchAgentRuns).mockReturnValue(new Promise(() => {}));

  renderPage();

  expect(screen.getByTestId("agent-mode-skeleton")).toBeTruthy();
  expect(screen.getByTestId("agent-queue-skeleton")).toBeTruthy();
  expect(screen.getByTestId("agent-activity-skeleton")).toBeTruthy();
  expect(screen.queryByText("Agent is Off")).toBeNull();
});

it("replaces the skeletons with content once data has loaded", async () => {
  vi.mocked(fetchAgentConfig).mockResolvedValue({ mode: 1, modeLabel: "Read-Only", autoShutoffAt: null } as never);
  vi.mocked(fetchAgentQueueStatus).mockResolvedValue({ pending: 2, poisonQueue: 0, isProcessing: false } as never);
  vi.mocked(fetchAgentRuns).mockResolvedValue([]);

  renderPage();

  expect(await screen.findByText(/No agent activity yet/)).toBeTruthy();
  expect(await screen.findByText("orders waiting")).toBeTruthy();
  expect(screen.queryByTestId("agent-mode-skeleton")).toBeNull();
  expect(screen.queryByTestId("agent-queue-skeleton")).toBeNull();
  expect(screen.queryByTestId("agent-activity-skeleton")).toBeNull();
});

it("shows pending proposals with the Decision triage in Guided mode", async () => {
  vi.mocked(fetchAgentConfig).mockResolvedValue({ mode: 4, modeLabel: "Guided", autoShutoffAt: null } as never);
  vi.mocked(fetchAgentQueueStatus).mockResolvedValue({ pending: 0, poisonQueue: 0, isProcessing: false } as never);
  vi.mocked(fetchAgentRuns).mockResolvedValue([]);
  vi.mocked(fetchAgentProposals).mockResolvedValue([
    {
      proposalId: "p1", type: "supply", productId: 707, qty: 40, vendorId: "1492", status: "pending",
      salesOrderId: 75001, createdAt: new Date().toISOString(),
      decisionRecommendation: "execute", decisionConfidence: 0.912, decisionReason: "decision:execute",
    },
    {
      proposalId: "p2", type: "manufacturing", productId: 771, qty: 5, status: "pending",
      salesOrderId: 75002, createdAt: new Date().toISOString(),
      decisionRecommendation: "review", decisionConfidence: null, decisionReason: "decision:unavailable",
    },
  ]);

  renderPage();

  expect(await screen.findByText(/Decision model triaged them/)).toBeTruthy();
  const badges = await screen.findAllByTestId("proposal-recommendation");
  expect(badges.map((b) => b.textContent)).toEqual(["AI recommends approve · 91%", "AI suggests review"]);
});

it("keeps five recent activities and expandable history available while Off", async () => {
  vi.mocked(fetchAgentConfig).mockResolvedValue({ mode: 0, modeLabel: "Off" } as never);
  vi.mocked(fetchAgentQueueStatus).mockResolvedValue({ pending: 0, poisonQueue: 0, isProcessing: false } as never);
  const summary = `Product #776 requires replenishment. ${"Full operational findings. ".repeat(120)}Final finding preserved.`;
  const run = {
    runId: "run-1", salesOrderId: 123, customerId: 1, modeLabel: "ReadOnly", status: "completed" as const,
    enqueuedAt: "2026-12-01T00:00:00Z", startedAt: "2026-12-01T00:00:01Z", completedAt: "2026-12-01T00:00:03Z",
    findingsSummary: summary, retryCount: 0,
    steps: [{ key: "inventory", label: "Check inventory", startedAt: "2026-12-01T00:00:01Z", completedAt: "2026-12-01T00:00:02Z" }],
    toolEvidence: [{ type: "mcp_call", name: "check_inventory_availability", inputs: { productId: 776 }, result: { quantity: 3 } }],
    metrics: { model: "reported-model", input_tokens: 14 },
  };
  vi.mocked(fetchAgentRuns).mockResolvedValue([run]);
  vi.mocked(fetchAgentHistory).mockResolvedValue({ items: [run], nextCursor: null });
  renderPage();
  expect(await screen.findByText("Recent Activity (5)")).toBeTruthy();
  await waitFor(() => expect(fetchAgentRuns).toHaveBeenCalledWith(5));
  expect(await screen.findByText("Activity History")).toBeTruthy();
  expect(fetchAgentHistory).toHaveBeenCalled();
  const details = await screen.findAllByText("Full activity details");
  // The full summary is visible in both the recent feed and history without expanding.
  const summaries = screen.getAllByText(summary);
  expect(summaries).toHaveLength(2);
  summaries.forEach(element => expect(element.className).not.toContain("line-clamp"));
  fireEvent.click(details[1]);
  const expanded = within(details[1].parentElement!);
  expect(expanded.getByText("Duration: 2.0s")).toBeTruthy();
  expect(expanded.getByText(/Check inventory/)).toBeTruthy();
  expect(expanded.getByText("reported-model")).toBeTruthy();
  expect(expanded.getByText("check_inventory_availability")).toBeTruthy();
});

it("applies search/status/date filters and pages through server cursors", async () => {
  vi.mocked(fetchAgentConfig).mockResolvedValue({ mode: 1 } as never);
  vi.mocked(fetchAgentQueueStatus).mockResolvedValue({ pending: 0, poisonQueue: 0 } as never);
  vi.mocked(fetchAgentRuns).mockResolvedValue([]);
  vi.mocked(fetchAgentHistory).mockResolvedValue({ items: [], nextCursor: "older-cursor" });
  renderPage();
  await screen.findByText("No matches in this segment. Continue to older activities.");
  fireEvent.change(screen.getByLabelText("Search activity history"), { target: { value: "Product 776" } });
  fireEvent.change(screen.getByLabelText("History status"), { target: { value: "completed" } });
  fireEvent.change(screen.getByLabelText("History from date"), { target: { value: "2026-12-01" } });
  fireEvent.change(screen.getByLabelText("History through date"), { target: { value: "2026-12-02" } });
  fireEvent.click(screen.getByText("Apply filters"));
  await waitFor(() => expect(fetchAgentHistory).toHaveBeenLastCalledWith({
    search: "Product 776", status: "completed", from: "2026-12-01T00:00:00Z", to: "2026-12-03T00:00:00.000Z", cursor: undefined,
  }));
  fireEvent.click(screen.getByText("Next"));
  await waitFor(() => expect(fetchAgentHistory).toHaveBeenLastCalledWith(expect.objectContaining({ cursor: "older-cursor" })));
  fireEvent.click(screen.getByText("Previous"));
  expect(screen.getByText("Page 1")).toBeTruthy();
});
