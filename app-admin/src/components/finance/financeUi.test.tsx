import { beforeEach, describe, expect, it, vi } from "vitest";
import { fireEvent, render, screen, within } from "@testing-library/react";
import { TooltipProvider } from "@/components/ui/tooltip";

const can = vi.hoisted(() => ({ useCan: vi.fn() }));
vi.mock("@/hooks/useCan", () => can);
vi.mock("@/context/AuthContext", () => ({ useAuth: () => ({ user: null, logout: vi.fn() }) }));
vi.mock("@/hooks/useAdminProducts", () => ({ useAdminCategories: () => ({ data: [] }) }));

const margins = vi.hoisted(() => ({
  data: {
    period: { from: "2025-01-01T00:00:00Z", to: "2025-01-31T23:59:59Z" },
    sort: "gross-profit",
    totalRevenueUsd: 1000,
    totalCostUsd: 1100,
    totalGrossProfitUsd: -100,
    negativeMarginProducts: 1,
    belowCostListPrices: 1,
    rows: [
      {
        productId: 7, name: "Road Bike", categoryName: "Bikes", subcategoryName: "Road", listPrice: 90, standardCost: 100,
        listMarginPct: -0.11, units: 10, revenueUsd: 900, costUsd: 1000, grossProfitUsd: -100, grossMarginPct: -0.11,
        discountUsd: 0, discontinued: false,
      },
      {
        productId: 8, name: "Old Helmet", categoryName: "Accessories", subcategoryName: null, listPrice: 50, standardCost: 20,
        listMarginPct: 0.6, units: 2, revenueUsd: 100, costUsd: 40, grossProfitUsd: 60, grossMarginPct: 0.6,
        discountUsd: 0, discontinued: true,
      },
    ],
  },
}));
vi.mock("@/hooks/useFinance", () => ({
  useProductMargins: () => ({ isLoading: false, error: null, data: margins.data }),
  usePromotionPerformance: () => ({ isLoading: true }),
  useShipMethodCosts: () => ({ isLoading: true }),
  useStoreProfitability: () => ({ isLoading: true }),
  usePayrollSummary: () => ({ isLoading: true }),
  useFinanceAction: () => ({ mutate: vi.fn(), isPending: false, reset: vi.fn() }),
}));

import { FinanceAnalysis } from "@/components/finance/FinanceAnalysis";
import { ProposalCard, RunEntry } from "@/components/finance/FinanceAgentTab";
import type { FinanceAgentRun, FinanceProposal } from "@/services/financeService";

const renderAnalysis = (onLedger = vi.fn()) =>
  render(
    <TooltipProvider>
      <FinanceAnalysis range={{ from: "2025-01-01", to: "2025-01-31" }} onLedger={onLedger} />
    </TooltipProvider>,
  );

describe("Finance analysis actions", () => {
  beforeEach(() => vi.clearAllMocks());

  it("shows write actions disabled with an explanation without finance.write", () => {
    can.useCan.mockReturnValue(false);
    renderAnalysis();
    const row = screen.getByTestId("margin-row-7");
    const price = within(row).getByRole("button", { name: /price/i });
    expect(price).toBeDisabled();
    expect(price).toHaveAttribute("data-gated", "denied");
    expect(price.parentElement).toHaveAttribute("title", "Requires the finance.write permission.");
  });

  it("enables actions with finance.write, except discontinuing a discontinued product", () => {
    can.useCan.mockReturnValue(true);
    renderAnalysis();
    expect(within(screen.getByTestId("margin-row-7")).getByRole("button", { name: /discontinue/i })).toBeEnabled();
    const discontinued = within(screen.getByTestId("margin-row-8")).getByRole("button", { name: /discontinue/i });
    expect(discontinued).toBeDisabled();
    expect(discontinued.parentElement).toHaveAttribute("title", "Already discontinued.");

    fireEvent.click(within(screen.getByTestId("margin-row-7")).getByRole("button", { name: /price/i }));
    expect(screen.getByRole("dialog")).toHaveTextContent("Change list price");
  });

  it("flags below-cost list prices and drills into the ledger for the product", () => {
    can.useCan.mockReturnValue(true);
    const onLedger = vi.fn();
    renderAnalysis(onLedger);
    expect(screen.getByTestId("margin-row-7")).toHaveAttribute("data-flag", "below-cost");
    expect(screen.getByTestId("margin-row-8")).not.toHaveAttribute("data-flag");
    fireEvent.click(screen.getByRole("button", { name: "Road Bike" }));
    expect(onLedger).toHaveBeenCalledWith({ productId: "7", from: "2025-01-01T00:00:00Z", to: "2025-01-31T23:59:59Z" });
  });
});

const NOW = Date.parse("2025-01-01T00:00:00Z");
const proposal = (overrides: Partial<FinanceProposal>): FinanceProposal => ({
  proposalId: "p1",
  kind: "change_product_list_price",
  executable: true,
  title: "Raise Road Bike price",
  status: "pending",
  createdAt: "2024-12-31T12:00:00Z",
  expiresAt: new Date(NOW + 5 * 3_600_000).toISOString(),
  ...overrides,
});

const renderProposal = (p: FinanceProposal, onDecide = vi.fn()) =>
  render(
    <TooltipProvider>
      <ProposalCard proposal={p} now={NOW} onDecide={onDecide} />
    </TooltipProvider>,
  );

describe("Finance proposals", () => {
  beforeEach(() => can.useCan.mockReturnValue(true));

  it("renders executable proposals with Approve and an expiry countdown", () => {
    const onDecide = vi.fn();
    renderProposal(proposal({}), onDecide);
    expect(screen.getByTestId("proposal-executable")).toBeInTheDocument();
    expect(screen.queryByTestId("proposal-handoff")).toBeNull();
    expect(screen.getByTestId("proposal-expiry")).toHaveTextContent("5h 00m left");
    fireEvent.click(screen.getByRole("button", { name: /approve/i }));
    expect(onDecide).toHaveBeenCalledWith("approve");
  });

  it("renders advisory hand-offs with Acknowledge and the hand-off badge", () => {
    renderProposal(proposal({ kind: "advisory", executable: false, handoff: "hr-agent", title: "Review overtime" }));
    expect(screen.getByTestId("proposal-advisory")).toBeInTheDocument();
    expect(screen.getByTestId("proposal-handoff")).toHaveTextContent("AI HR Assistant");
    expect(screen.getByRole("button", { name: /acknowledge/i })).toBeEnabled();
    expect(screen.queryByRole("button", { name: /^approve$/i })).toBeNull();
  });

  it("keeps decision buttons visible but disabled without finance.write", () => {
    can.useCan.mockReturnValue(false);
    renderProposal(proposal({}));
    expect(screen.getByRole("button", { name: /approve/i })).toBeDisabled();
    expect(screen.getByRole("button", { name: /reject/i })).toBeDisabled();
  });
});

describe("Finance ↔ HR hand-off", () => {
  beforeEach(() => can.useCan.mockReturnValue(true));

  it("offers an HR review for an eligible proposal", () => {
    const onHandoff = vi.fn();
    render(
      <TooltipProvider>
        <ProposalCard proposal={proposal({ kind: "advisory", executable: false, handoff: "hr-agent" })} now={NOW} onHandoff={onHandoff} />
      </TooltipProvider>,
    );
    fireEvent.click(screen.getByRole("button", { name: /request hr review/i }));
    expect(onHandoff).toHaveBeenCalled();
  });

  it("shows outcomes in Finance without linking into People", () => {
    render(
      <TooltipProvider>
        <ProposalCard
          proposal={proposal({
            handoff: "hr-agent",
            hrReview: { status: "completed", automatic: false, pending: 1, accepted: 2, rejected: 0, failed: 0 },
          })}
          now={NOW}
          onHandoff={vi.fn()}
        />
      </TooltipProvider>,
    );
    expect(screen.getByTestId("proposal-handoff-sent")).toHaveTextContent("1 pending · 2 accepted");
    expect(screen.queryByRole("link")).toBeNull();
    expect(screen.queryByRole("button", { name: /request hr review/i })).toBeNull();
  });

  it("explains when HR is not accepting a request", () => {
    render(<TooltipProvider><ProposalCard now={NOW} onHandoff={vi.fn()}
      proposal={proposal({ handoff: "hr-agent", hrReviewUnavailable: "HR is not accepting this type of request." })}
    /></TooltipProvider>);
    expect(screen.getByRole("button", { name: /request hr review/i })).toBeDisabled();
    expect(screen.getByText("HR is not accepting this type of request.")).toBeInTheDocument();
  });

  it("badges runs triggered by an HR hand-off as From HR", () => {
    const run: FinanceAgentRun = { runId: "r1", trigger: "hr-handoff", status: "completed", startedAt: "2024-12-31T12:00:00Z" };
    render(<ul><RunEntry run={run} now={NOW} /></ul>);
    expect(screen.getByTestId("run-from-hr")).toHaveTextContent("From HR");
  });
});
