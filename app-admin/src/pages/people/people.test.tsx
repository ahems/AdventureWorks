import { beforeEach, describe, expect, it, vi } from "vitest";
import { render, screen, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import NavGuard from "@/components/NavGuard";
import { TooltipProvider } from "@/components/ui/tooltip";
import { Scopes } from "@/lib/permissions";

// recharts' ResponsiveContainer needs ResizeObserver, which jsdom lacks.
globalThis.ResizeObserver ??= class {
  observe() {}
  unobserve() {}
  disconnect() {}
} as unknown as typeof ResizeObserver;

const can = vi.hoisted(() => ({ useCan: vi.fn() }));
vi.mock("@/hooks/useCan", () => ({ ...can, useScopeChecker: () => (scope: string) => can.useCan(scope) }));
vi.mock("@/context/AuthContext", () => ({ useAuth: () => ({ user: null, logout: vi.fn() }) }));
vi.mock("@/components/AdminHeader", () => ({ default: () => null }));
vi.mock("@/components/Footer", () => ({ default: () => null }));

const idle = { mutate: vi.fn(), isPending: false };
vi.mock("@/hooks/usePeople", () => ({
  usePeopleOverview: () => ({ isLoading: false, data: { currentPayPeriod: { payPeriodId: 10, startDate: "2025-06-02", endDate: "2025-06-15" } } }),
  useCompensation: () => ({
    isLoading: false,
    data: {
      bands: [
        { jobTitle: "Production Technician - WC40", count: 26, min: 10, median: 12.45, max: 15, payFrequency: 2 },
        { jobTitle: "Chief Executive Officer", count: 1, min: null, median: null, max: null, payFrequency: 1, suppressed: true },
      ],
      departments: [],
      recentChanges: [],
      equity: [],
      reconciliation: [],
    },
  }),
  usePayrollRuns: () => ({
    isLoading: false,
    data: {
      items: [
        {
          payrollRunId: 3, payPeriodId: 10, startDate: "2025-06-02", endDate: "2025-06-15", status: "Draft",
          totalAmount: 1234, createdBy: "paula0", approvedBy: null, postedAt: null, lines: 12,
        },
      ],
    },
  }),
  usePayrollRun: () => ({ isLoading: false, data: undefined }),
  useCreatePayrollRun: () => idle,
  useApprovePayrollRun: () => idle,
}));

import CompensationPage from "@/pages/people/CompensationPage";
import { TimecardTable } from "@/components/people/TimecardTable";
import { RosterGrid } from "@/components/people/RosterGrid";
import { payPeriodOptions } from "@/lib/people";
import type { CoverageCellData, Timecard } from "@/services/peopleService";

const wrap = (ui: React.ReactElement) =>
  render(
    <MemoryRouter>
      <TooltipProvider>{ui}</TooltipProvider>
    </MemoryRouter>,
  );

const timecard: Timecard = {
  timecardId: 1, businessEntityId: 7, fullName: "Ruth Ellerbrock", workDate: "2025-06-03", shiftId: 1, shift: "Day",
  departmentId: 7, department: "Production", locationId: 10, locationName: "Frame Forming", clockIn: "2025-06-03T07:05:00",
  clockOut: "2025-06-03T15:00:00", breakMinutes: 30, regularHours: 7.4, overtimeHours: 0, operationHours: 7,
  exceptions: ["LateArrival"], status: "Submitted", decidedBy: null, decidedAt: null, decisionNote: null,
};

describe("TimecardTable", () => {
  beforeEach(() => vi.clearAllMocks());

  it("disables approve/correct/reject without people.write (Ken)", () => {
    can.useCan.mockReturnValue(false);
    wrap(<TimecardTable timecards={[timecard]} onDecide={vi.fn()} />);
    for (const name of [/approve ruth/i, /reject ruth/i, /correct ruth/i]) {
      const action = screen.getByRole("button", { name });
      expect(action).toBeDisabled();
      expect(action).toHaveAttribute("data-gated", "denied");
    }
  });

  it("enables the actions with people.write (Paula)", () => {
    can.useCan.mockReturnValue(true);
    wrap(<TimecardTable timecards={[timecard]} onDecide={vi.fn()} />);
    expect(screen.getByRole("button", { name: /approve ruth/i })).toBeEnabled();
  });
});

describe("CompensationPage", () => {
  beforeEach(() => vi.clearAllMocks());

  it("is read-only for Ken: no create or approve controls without people.pay.write", () => {
    can.useCan.mockImplementation((scope: string) => scope !== Scopes.PeoplePayWrite);
    wrap(<CompensationPage />);
    const runs = screen.getByTestId("payroll-runs");
    expect(within(runs).getByTestId("payroll-run-3")).toBeInTheDocument();
    expect(within(runs).queryByRole("button", { name: /approve/i })).toBeNull();
    expect(within(runs).queryByRole("button", { name: /create run/i })).toBeNull();
  });

  it("shows approve & post to an HR pay approver", () => {
    can.useCan.mockReturnValue(true);
    wrap(<CompensationPage />);
    expect(within(screen.getByTestId("payroll-runs")).getByRole("button", { name: /approve & post/i })).toBeInTheDocument();
  });

  it("suppresses pay bands with fewer than five employees", () => {
    can.useCan.mockReturnValue(true);
    wrap(<CompensationPage />);
    const row = screen.getByText("Chief Executive Officer").closest("tr")!;
    expect(within(row).getAllByTestId("suppressed")).toHaveLength(3);
    expect(screen.getByText("Production Technician - WC40").closest("tr")).toHaveTextContent("$12.45");
  });
});

describe("RosterGrid", () => {
  const cell = (shiftId: number, status: CoverageCellData["status"], rostered: number): CoverageCellData => ({
    workDate: "2025-06-02", departmentId: 7, department: "Production", locationId: 10, locationName: "Frame Forming",
    shiftId, shift: `Shift ${shiftId}`, required: 3, rostered, draft: 0, available: 2, onLeave: 0, status,
  });

  it("colours gap, ok and over coverage cells", () => {
    wrap(<RosterGrid cells={[cell(1, "gap", 1), cell(2, "ok", 3), cell(3, "over", 5)]} />);
    const statuses = screen.getAllByTestId("coverage-cell").map((c) => c.getAttribute("data-status"));
    expect(statuses.sort()).toEqual(["gap", "ok", "over"]);
    expect(screen.getByText("1/3")).toBeInTheDocument();
    expect(screen.getByText("5/3")).toBeInTheDocument();
  });
});

describe("payPeriodOptions", () => {
  it("derives the current and previous biweekly periods when the API sends no list", () => {
    const periods = payPeriodOptions({ currentPayPeriod: { payPeriodId: 10, startDate: "2025-06-02", endDate: "2025-06-15" } } as never, 2);
    expect(periods.map((p) => [p.payPeriodId, p.startDate, p.endDate])).toEqual([
      [10, "2025-06-02", "2025-06-15"],
      [9, "2025-05-19", "2025-06-01"],
      [8, "2025-05-05", "2025-05-18"],
    ]);
  });

  it("leads with the current period and omits future ones from the API list", () => {
    const period = (payPeriodId: number, startDate: string) => ({ payPeriodId, startDate, endDate: startDate, status: "Open" });
    const periods = payPeriodOptions({
      currentPayPeriod: period(7, "2026-12-14"),
      payPeriods: [period(9, "2027-01-11"), period(6, "2026-11-30"), period(8, "2026-12-28"), period(7, "2026-12-14")],
    });
    expect(periods.map((p) => p.payPeriodId)).toEqual([7, 6]);
  });
});

describe("People route guard", () => {
  it("locks People pages without people.read and suggests signing in as Paula", () => {
    can.useCan.mockReturnValue(false);
    render(
      <MemoryRouter initialEntries={["/people/time"]}>
        <TooltipProvider>
          <NavGuard>
            <p>timecards</p>
          </NavGuard>
        </TooltipProvider>
      </MemoryRouter>,
    );
    expect(screen.queryByText("timecards")).toBeNull();
    expect(screen.getByRole("button", { name: "Sign in as Paula" })).toBeInTheDocument();
  });
});
