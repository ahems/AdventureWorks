import { fireEvent, render, screen, within } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { beforeEach, describe, expect, it, vi } from "vitest";
import AiQualityPage from "./AiQualityPage";

const mocks = vi.hoisted(() => ({ role: "executive-admin", read: true, runs: vi.fn(), run: vi.fn() }));
vi.mock("@/context/AuthContext", () => ({ useAuth: () => ({ user: { appRole: mocks.role } }) }));
vi.mock("@/hooks/useCan", () => ({ useCan: () => mocks.read }));
vi.mock("@/components/AdminHeader", () => ({ default: () => null }));
vi.mock("@/components/Footer", () => ({ default: () => null }));
vi.mock("@/services/aiQualityService", async importOriginal => ({
  ...(await importOriginal<typeof import("@/services/aiQualityService")>()),
  aiQualityService: { runs: mocks.runs, run: mocks.run },
}));

const run = (overrides: Record<string, unknown>) => ({
  evalId: "eval_1", runId: "run_1", evalName: "eshop", runName: "nightly", kind: "evaluation", target: "eshop",
  gitSha: "abcdef1234", status: "completed", createdAt: "2026-11-23T03:00:00Z", passed: 9, failed: 1, errored: 0, total: 10,
  criteria: [{ name: "coherence", passed: 5, failed: 0 }], reportUrl: "https://ai.azure.com/run_1", ...overrides,
});

const mount = () => render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
  <AiQualityPage />
</QueryClientProvider>);

describe("AI Quality page", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mocks.role = "executive-admin"; mocks.read = true;
    mocks.runs.mockResolvedValue({
      status: "available", asOf: "2026-11-23T03:00:00Z", reason: null,
      runs: [
        run({}),
        run({ runId: "run_0", createdAt: "2026-11-22T03:00:00Z", passed: 5, failed: 5 }),
        run({ evalId: "eval_2", runId: "run_rt", kind: "red-team", target: "eshop-chat-agent", passed: 18, failed: 2, total: 20 }),
      ],
    });
    mocks.run.mockResolvedValue({
      run: run({}), truncated: false,
      items: [{ id: "item_1", status: "completed", results: [{ name: "violence", score: 1, passed: true, label: "pass" }] }],
    });
  });

  it("requires executive-admin with monitoring.read and never fetches otherwise", () => {
    mocks.role = "sales-manager";
    mount();
    expect(screen.getByRole("alert")).toHaveTextContent("requires executive-admin");
    expect(mocks.runs).not.toHaveBeenCalled();
  });

  it("shows the latest pass rate per target and loads score-only run details on demand", async () => {
    mount();
    const cards = await screen.findByRole("region", { name: "Latest results by target" });
    expect(within(cards).getByText("eshop").parentElement?.parentElement).toHaveTextContent("90%");
    expect(within(cards).getByText("Attack defence rate", { exact: false })).toBeInTheDocument();
    expect(within(cards).queryByText("50%")).not.toBeInTheDocument();
    expect(screen.getAllByRole("link", { name: /Foundry/ })[0]).toHaveAttribute("href", "https://ai.azure.com/run_1");
    expect(mocks.run).not.toHaveBeenCalled();

    fireEvent.click(screen.getAllByRole("button", { name: "Details" })[0]);
    const items = await screen.findByTestId("ai-quality-items");
    expect(items).toHaveTextContent("violence 1");
    expect(mocks.run).toHaveBeenCalledWith("eval_1", "run_1", expect.anything());
  });

  it("explains how to create runs when none exist", async () => {
    mocks.runs.mockResolvedValue({ status: "no-data", asOf: "2026-11-23T03:00:00Z", runs: [], reason: "No AdventureWorks evaluation runs yet." });
    mount();
    expect(await screen.findByRole("status")).toHaveTextContent("No AdventureWorks evaluation runs yet.");
  });
});
