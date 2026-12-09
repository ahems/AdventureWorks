import { cleanup, render, screen } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { MemoryRouter } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { fetchAgentConfig, fetchAgentProposals, fetchAgentQueueStatus, fetchAgentRuns } from "@/services/agentApi";
import ManufacturingAgentPage from "./ManufacturingAgentPage";

vi.mock("@/services/agentApi", () => ({
  fetchAgentConfig: vi.fn(),
  saveAgentMode: vi.fn(),
  fetchAgentRuns: vi.fn(),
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
