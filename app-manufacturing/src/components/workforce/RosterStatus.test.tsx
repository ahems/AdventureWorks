import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import type { ManufacturingRoster } from "@/services/planningApi";
import { RosterCoverageBanner, RosterStatusBadge } from "./RosterStatus";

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
    expect(banner).toHaveTextContent("Shortfall: 2 operators, Frame Welding, Day shift — AI HR Assistant notified");
    expect(banner).not.toHaveTextContent("Frame Forming");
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
