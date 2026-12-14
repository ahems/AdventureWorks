import { beforeEach, describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { TooltipProvider } from "@/components/ui/tooltip";

const can = vi.hoisted(() => ({ useCan: vi.fn() }));
vi.mock("@/hooks/useCan", () => can);
vi.mock("@/context/AuthContext", () => ({ useAuth: () => ({ user: null, logout: vi.fn() }) }));

import { FinanceNavItem } from "@/components/AdminHeader";
import RequireScope from "@/components/RequireScope";
import { Scopes } from "@/lib/permissions";

const renderNav = () =>
  render(
    <MemoryRouter>
      <TooltipProvider>
        <FinanceNavItem />
      </TooltipProvider>
    </MemoryRouter>,
  );

describe("Finance access", () => {
  beforeEach(() => vi.clearAllMocks());

  it("greys out the Finance nav item without finance.read", () => {
    can.useCan.mockReturnValue(false);
    const { container } = renderNav();
    expect(can.useCan).toHaveBeenCalledWith(Scopes.FinanceRead);
    expect(screen.getByTestId("finance-nav-disabled")).toHaveAttribute("aria-disabled", "true");
    expect(container.querySelector("a[href='/finance']")).toBeNull();
  });

  it("links to /finance with finance.read", () => {
    can.useCan.mockReturnValue(true);
    renderNav();
    expect(screen.getByRole("link", { name: /finance/i })).toHaveAttribute("href", "/finance");
  });

  it("RequireScope blocks the page without the scope", () => {
    can.useCan.mockReturnValue(false);
    render(
      <MemoryRouter>
        <TooltipProvider>
          <RequireScope scope={Scopes.FinanceRead} roleName="Finance">
            <p>secret ledger</p>
          </RequireScope>
        </TooltipProvider>
      </MemoryRouter>,
    );
    expect(screen.queryByText("secret ledger")).toBeNull();
    expect(screen.getByText("Finance access required")).toBeInTheDocument();
  });
});
