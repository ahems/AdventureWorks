import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { describe, expect, it, vi } from "vitest";
import type { ManufacturingRoster } from "@/services/planningApi";
import { requestManufacturingHrReview } from "@/services/planningApi";
import { RosterCoverageBanner, RosterHrReview, RosterStatusBadge } from "./RosterStatus";

vi.mock("@/services/planningApi", () => ({ requestManufacturingHrReview: vi.fn() }));

const roster = (overrides: Partial<ManufacturingRoster> = {}): ManufacturingRoster => ({
  date: "2026-12-15",
  items: [
    { businessEntityId: 1, fullName: "A", shiftId: 1, shift: "Day", locationId: 10, locationName: "Frame Forming", status: "rostered" },
    { businessEntityId: 2, fullName: "B", shiftId: 1, shift: "Day", locationId: null, locationName: null, status: "on-leave" },
  ],
  coverage: [
    { locationId: 10, locationName: "Frame Forming", shiftId: 1, required: 3, rostered: 3, status: "ok" },
    { locationId: 20, locationName: "Frame Welding", shiftId: 1, required: 4, rostered: 2, status: "gap" },
  ],
  ...overrides,
});

describe("RosterStatusBadge", () => {
  it("shows the rostered location", () => {
    render(<RosterStatusBadge entry={roster().items[0]} />);
    expect(screen.getByText("Rostered · Frame Forming")).toBeInTheDocument();
  });

  it("shows on leave", () => {
    render(<RosterStatusBadge entry={roster().items[1]} />);
    expect(screen.getByText("On leave")).toBeInTheDocument();
  });

  it("renders nothing for a worker with no roster entry", () => {
    const { container } = render(<RosterStatusBadge />);
    expect(container).toBeEmptyDOMElement();
  });
});

describe("RosterCoverageBanner", () => {
  it("lists only gap rows", () => {
    render(<RosterCoverageBanner roster={roster()} isLoading={false} />);
    const banner = screen.getByRole("status");
    expect(banner).toHaveTextContent("Shortfall: 2 operators, Frame Welding, Day shift");
    expect(banner).not.toHaveTextContent("notified");
    expect(banner).not.toHaveTextContent("Frame Forming");
  });

  describe("RosterHrReview", () => {
    const renderReview = (data: ManufacturingRoster) => render(
      <QueryClientProvider client={new QueryClient()}><RosterHrReview roster={data} /></QueryClientProvider>,
    );

    it("requests a review for the selected published date", async () => {
      renderReview(roster({ canRequestHrReview: true }));
      fireEvent.click(screen.getByRole("button", { name: "Request HR review" }));
      await waitFor(() => expect(requestManufacturingHrReview).toHaveBeenCalledWith("2026-12-15"));
    });

    it("shows existing outcomes even when there are no remaining gaps or write access", () => {
      renderReview(roster({ coverage: [], hrReview: { status: "completed", pending: 0, accepted: 1, rejected: 0, failed: 0 } }));
      expect(screen.getByText(/HR review completed/)).toHaveTextContent("1 accepted");
      expect(screen.queryByRole("button")).toBeNull();
    });
  });

  it("is hidden when every row is covered", () => {
    const covered = roster({ coverage: [roster().coverage[0]] });
    const { container } = render(<RosterCoverageBanner roster={covered} isLoading={false} />);
    expect(container).toBeEmptyDOMElement();
  });

  it("falls back to nothing when no roster is published", () => {
    const { container } = render(
      <RosterCoverageBanner roster={roster({ items: [] })} isLoading={false} />,
    );
    expect(container).toBeEmptyDOMElement();
  });

  it("applies the page filter", () => {
    const { container } = render(
      <RosterCoverageBanner roster={roster()} isLoading={false} include={(row) => row.locationId === null} />,
    );
    expect(container).toBeEmptyDOMElement();
  });

  it("shows a skeleton while loading", () => {
    render(<RosterCoverageBanner isLoading />);
    expect(screen.getByTestId("roster-banner-skeleton")).toBeInTheDocument();
  });
});
