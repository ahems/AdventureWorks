import { cleanup, fireEvent, render, screen, within, waitFor } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { MemoryRouter } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { fetchAgentConfig, fetchAgentHistory, fetchAgentHistorySummary, fetchAgentProposals, fetchAgentQueueStatus, fetchAgentRuns } from "@/services/agentApi";
import ManufacturingAgentPage from "./ManufacturingAgentPage";
import { useOptionalAuth } from "@/context/AuthContext";

vi.mock("@/services/agentApi", () => ({
  fetchAgentConfig: vi.fn(),
  saveAgentMode: vi.fn(),
  fetchAgentRuns: vi.fn(),
  fetchAgentHistory: vi.fn().mockResolvedValue({ items: [], nextCursor: null }),
  fetchAgentHistorySummary: vi.fn().mockResolvedValue({ runCount: 0, pricedRunCount: 0, estimatedUsd: 0 }),
  historyFrom: (duration: string, now = Date.now()) =>
    duration === "all" ? undefined : new Date(now - (duration === "hour" ? 3_600_000 : 86_400_000)).toISOString(),
  fetchAgentQueueStatus: vi.fn(),
  fetchAgentProposals: vi.fn().mockResolvedValue([]),
  approveProposal: vi.fn(),
  rejectProposal: vi.fn(),
  rejectAllProposals: vi.fn(),
  approveAllProposals: vi.fn(),
  AGENT_MODE_LABELS: { 0: "Off", 1: "Read-Only", 2: "Propose", 3: "Autonomous", 4: "Guided" },
  AGENT_MODE_DESCRIPTIONS: { 0: "", 1: "", 2: "", 3: "", 4: "" },
}));
vi.mock("@/context/AuthContext", () => ({ useOptionalAuth: vi.fn() }));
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
  const summary = `Stock requires replenishment. ${"Full operational findings. ".repeat(120)}Final finding preserved.`;
  const run = {
    runId: "run-1", salesOrderId: 123, customerId: 1, modeLabel: "ReadOnly", status: "completed" as const,
    enqueuedAt: "2026-12-01T00:00:00Z", startedAt: "2026-12-01T00:00:01Z", completedAt: "2026-12-01T00:00:03Z",
    findingsSummary: summary, retryCount: 0,
    steps: [{ key: "inventory", label: "Check inventory", startedAt: "2026-12-01T00:00:01Z", completedAt: "2026-12-01T00:00:02Z" }],
    toolEvidence: [{ type: "mcp_call", name: "check_inventory_availability", inputs: { productId: 776 }, result: { quantity: 3 } }],
    metrics: { input_tokens: 10000, output_tokens: 1000, total_tokens: 11000, cached_tokens: 4000, reasoning_tokens: 0 },
    estimatedCost: { pricedModel: "gpt-6.1-terra", deployment: "chat", estimatedUsd: 0.0112, inputPerMillion: 1,
      cachedInputPerMillion: 0.05, outputPerMillion: 5, routerFeePerMillion: null, basis: "Azure list price, Global Standard" },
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
  const timing = expanded.getByRole("table", { name: "Run timing" });
  expect([...timing.querySelectorAll("th")].map(cell => cell.textContent))
    .toEqual(["Enqueued", "Started", "Finished", "Queue wait", "Duration"]);
  expect([...timing.querySelectorAll("td")].slice(3).map(cell => cell.textContent)).toEqual(["1.0s", "2.0s"]);
  expect(expanded.getByText(/Check inventory/)).toBeTruthy();
  const usageRows = expanded.getByRole("table", { name: "Reported model usage" }).querySelectorAll("tbody tr");
  expect(usageRows).toHaveLength(1);
  expect([...usageRows[0].querySelectorAll("td")].map(cell => cell.textContent))
    .toEqual(["chat (gpt-6.1-terra)", "10,000", "4,000", "1,000", "0", "11,000", "$0.0112"]);
  expect(screen.getAllByText("est. $0.0112")).toHaveLength(2);
  expect(expanded.queryByText(/Estimated from current Azure list prices/)).toBeNull();
  expect(expanded.getByLabelText("How the cost is estimated")).toBeTruthy();
  expect(expanded.queryByText(/Allowlisted operational fields/)).toBeNull();
  expect(expanded.getByText(/Tool evidence \(1 call\)/)).toBeTruthy();
  expect(expanded.getByText("check_inventory_availability")).toBeTruthy();
});

it("shows linked names instead of IDs and highlights what the agent and the approver did", async () => {
  vi.mocked(fetchAgentConfig).mockResolvedValue({ mode: 4, modeLabel: "Guided" } as never);
  vi.mocked(fetchAgentQueueStatus).mockResolvedValue({ pending: 0, poisonQueue: 0, isProcessing: false } as never);
  vi.mocked(fetchAgentProposals).mockResolvedValue([]);
  const base = { customerId: 1, modeLabel: "Guided", status: "completed" as const, retryCount: 0,
    enqueuedAt: "2026-12-01T00:00:00Z", startedAt: "2026-12-01T00:00:01Z", completedAt: "2026-12-01T00:00:03Z" };
  const names = { products: { "848": "Road-750 Black, 44", "846": "Road-750 Black, 52", "2": "Bearing Ball" }, vendors: { "1688": "Bike Satellite Inc." } };
  const runs = [
    { ...base, runId: "r-none", salesOrderId: 1, names,
      findingsSummary: "Order #75260 for Customer #30224: Product #848 and #846 remain above safety stock." },
    { ...base, runId: "r-acted", salesOrderId: 2, names, findingsSummary: "Buying components.", proposalIds: ["a", "b"],
      proposals: [
        { proposalId: "a", type: "supply", productId: 2, qty: 386, vendorId: "1688", status: "executed", outcome: "executed",
          createdAt: base.startedAt, executionResult: "4 supply orders placed with Vendor #1688 for Product #2: PO #9, PO #10, PO #11, PO #12." },
        { proposalId: "b", type: "manufacturing", productId: 848, qty: 11, status: "rejected", outcome: "expired", createdAt: base.startedAt },
      ] },
  ];
  vi.mocked(fetchAgentRuns).mockResolvedValue(runs as never);
  vi.mocked(fetchAgentHistory).mockResolvedValue({ items: [], nextCursor: null });
  renderPage();

  const noAction = await screen.findByText("No action taken");
  expect(noAction.closest("[data-outcome]")?.getAttribute("data-outcome")).toBe("none");
  // Products are shown by name (bare follow-on IDs too); order and customer numbers stay.
  expect(screen.getAllByRole("link", { name: "Road-750 Black, 44" })[0].getAttribute("href")).toBe("/define/products/848");
  expect(screen.getAllByRole("link", { name: "Road-750 Black, 52" }).length).toBeGreaterThan(0);
  expect(screen.getByText(/Order #75260 for Customer #30224/)).toBeTruthy();
  expect(screen.queryByText(/Product #848/)).toBeNull();

  const acted = screen.getByText(/Agent took action · 2 proposed · 1 executed · 1 expired — no Manufacturing Engineer response/);
  expect(acted.closest("[data-outcome]")?.getAttribute("data-outcome")).toBe("expired");
  expect(screen.getByText(/Executed — Manufacturing Engineer approved/)).toBeTruthy();
  expect(screen.getByText(/Expired — no Manufacturing Engineer response$/)).toBeTruthy();
  expect(screen.getAllByRole("link", { name: "Bike Satellite Inc." })[0].getAttribute("href")).toBe("/supply/vendors/1688");
  expect(screen.getAllByRole("link", { name: "Bearing Ball" }).length).toBeGreaterThan(1);
  expect(screen.getByRole("link", { name: "PO #12" }).getAttribute("href")).toBe("/supply/orders/12");
});

it("refreshes on status/duration changes, totals range cost and pages through server cursors", async () => {
  vi.mocked(fetchAgentConfig).mockResolvedValue({ mode: 1 } as never);
  vi.mocked(fetchAgentQueueStatus).mockResolvedValue({ pending: 0, poisonQueue: 0 } as never);
  vi.mocked(fetchAgentRuns).mockResolvedValue([]);
  vi.mocked(fetchAgentHistory).mockResolvedValue({ items: [], nextCursor: "older-cursor" });
  vi.mocked(fetchAgentHistorySummary).mockResolvedValue({ runCount: 12, pricedRunCount: 12, estimatedUsd: 0.1234 });
  const now = Date.now();
  renderPage();
  await screen.findByText("No matches in this segment. Continue to older activities.");
  expect(screen.queryByLabelText("Search activity history")).toBeNull();
  expect(screen.queryByText("Apply filters")).toBeNull();
  expect((screen.getByLabelText("History duration") as HTMLSelectElement).value).toBe("hour");
  const historyCall = vi.mocked(fetchAgentHistory).mock.calls.find(([filters]) => filters.status !== "attention")!;
  const firstFrom = Date.parse(historyCall[0].from!);
  expect(Math.abs(firstFrom - (now - 3_600_000))).toBeLessThan(5_000);
  expect((await screen.findByTestId("history-cost-total")).textContent).toBe("$0.1234 · 12 runs");
  fireEvent.change(screen.getByLabelText("History status"), { target: { value: "completed" } });
  await waitFor(() => expect(fetchAgentHistory).toHaveBeenLastCalledWith(expect.objectContaining({ status: "completed", cursor: undefined })));
  fireEvent.change(screen.getByLabelText("History duration"), { target: { value: "all" } });
  await waitFor(() => expect(fetchAgentHistory).toHaveBeenLastCalledWith({ status: "completed", from: undefined, cursor: undefined }));
  await waitFor(() => expect(fetchAgentHistorySummary).toHaveBeenLastCalledWith({ status: "completed", from: undefined }));
  fireEvent.click(screen.getByText("Next"));
  await waitFor(() => expect(fetchAgentHistory).toHaveBeenLastCalledWith(expect.objectContaining({ cursor: "older-cursor" })));
  fireEvent.click(screen.getByText("Previous"));
  expect(screen.getByText("Page 1")).toBeTruthy();
});

it("flags unresolved supply bottlenecks for the role-holder and labels withheld customer data", async () => {
  vi.mocked(fetchAgentConfig).mockResolvedValue({ mode: 4 } as never);
  vi.mocked(fetchAgentQueueStatus).mockResolvedValue({ pending: 0, poisonQueue: 0 } as never);
  const run = {
    runId: "run-2", salesOrderId: 75246, customerId: 1, modeLabel: "Guided", status: "completed" as const,
    enqueuedAt: new Date().toISOString(), findingsSummary: "Product #984 below safety stock.", retryCount: 0,
    toolEvidence: [{ type: "mcp_call", name: "get_order_details", inputs: { orderId: 75246 }, result: { response: { response: null } } }],
    attention: [{ productId: 984, componentId: 2, shortfall: 2880, reason: "Only Vendor #1688 stocks 18 units, max order 5.",
      suggestedAction: "Find another Bearing Ball vendor." }],
  };
  vi.mocked(fetchAgentRuns).mockResolvedValue([run]);
  vi.mocked(fetchAgentHistory).mockImplementation(async filters =>
    ({ items: filters.status === "attention" ? [run] : [], nextCursor: null }));
  renderPage();
  const banner = await screen.findByRole("region", { name: "Supply bottlenecks needing attention" });
  expect(within(banner).getByText(/1 order in the last 24 hours/)).toBeTruthy();
  expect(within(banner).getByRole("link", { name: "#2" }).getAttribute("href")).toBe("/supply/product/2");
  expect(screen.getAllByText("Needs Manufacturing Engineer attention").length).toBeGreaterThan(0);
  expect(screen.getAllByText(/Suggested: Find another Bearing Ball vendor/)).toHaveLength(2);
  fireEvent.click(screen.getByText("Full activity details"));
  expect(screen.getByText(/\[Customer data not logged/)).toBeTruthy();
  fireEvent.change(screen.getByLabelText("History status"), { target: { value: "attention" } });
  await waitFor(() => expect(fetchAgentHistory).toHaveBeenLastCalledWith(expect.objectContaining({ status: "attention", cursor: undefined })));
});

it("shows the signed-in user's job title as the approver role", async () => {
  vi.mocked(fetchAgentConfig).mockResolvedValue({ mode: 4 } as never);
  vi.mocked(fetchAgentQueueStatus).mockResolvedValue({ pending: 0, poisonQueue: 0 } as never);
  vi.mocked(fetchAgentRuns).mockResolvedValue([]);
  vi.mocked(useOptionalAuth).mockReturnValue({ user: { jobTitle: "Production Control Manager" } } as never);
  renderPage();
  expect(await screen.findByRole("option", { name: "Needs Production Control Manager attention" })).toBeTruthy();
});

it("surfaces rate limits as expected warnings and other errors prominently, without tool chips", async () => {
  vi.mocked(fetchAgentConfig).mockResolvedValue({ mode: 1 } as never);
  vi.mocked(fetchAgentQueueStatus).mockResolvedValue({ pending: 0, poisonQueue: 0 } as never);
  const base = { customerId: 1, modeLabel: "Read-Only", retryCount: 1, enqueuedAt: new Date().toISOString(),
    findingsSummary: "All good.", toolsUsed: ["get_order_details"] };
  vi.mocked(fetchAgentRuns).mockResolvedValue([
    { ...base, runId: "r-rate", salesOrderId: 1, status: "completed", waitingForModelCapacity: true,
      lastError: "Waiting for model capacity (rate limited; shared backoff)." },
    { ...base, runId: "r-recovered", salesOrderId: 2, status: "completed",
      lastError: "Hosted agent response rejected: Hosted agent reported an error (server_error): unhandled exception in the manufacturing agent; see its container logs." },
    { ...base, runId: "r-failed", salesOrderId: 3, status: "failed", lastError: "Hosted agent endpoint is not configured." },
  ] as never);
  renderPage();
  const rate = await screen.findByText("Model rate limited");
  expect(rate.closest("[data-issue]")?.getAttribute("data-issue")).toBe("rate-limit");
  const recovered = screen.getByText("Recovered after 1 retry from a hosted-agent error");
  expect(recovered.closest("[data-issue]")?.textContent).toContain("unhandled exception in the manufacturing agent");
  expect(recovered.closest("[data-issue]")?.textContent).toContain("r-recovered");
  expect(within(screen.getByRole("alert")).getByText("Hosted agent endpoint is not configured.")).toBeTruthy();
  expect(screen.queryByText("get_order_details")).toBeNull();
});
