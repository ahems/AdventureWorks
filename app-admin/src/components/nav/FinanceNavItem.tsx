import React from "react";
import { useLocation } from "react-router-dom";
import { Landmark } from "lucide-react";
import { useCan } from "@/hooks/useCan";
import { Scopes } from "@/lib/permissions";
import { NAV_ACCESS } from "@/navigation/navConfig";
import { NavItemLink, NavLockedItem } from "./NavPrimitives";
import { findItemById } from "@/navigation/navLocation";

const FINANCE_DISABLED_HINT = NAV_ACCESS.finance.hint;

/** Finance top-level entry: a link for finance.read holders, otherwise a locked, explained item. */
export const FinanceNavItem: React.FC<{ className?: string; activeClassName?: string; onNavigate?: () => void }> = ({
  className = "font-doodle text-doodle-text hover:text-doodle-accent transition-colors px-1 py-1",
  activeClassName = "squiggle text-doodle-accent",
  onNavigate,
}) => {
  const canViewFinance = useCan(Scopes.FinanceRead);
  const location = useLocation();
  if (canViewFinance) {
    return (
      <NavItemLink
        item={findItemById("finance")!}
        active={location.pathname.startsWith("/finance")}
        className={className}
        activeClassName={activeClassName}
        onNavigate={onNavigate}
      />
    );
  }
  return (
    <NavLockedItem
      label="Finance"
      hint={FINANCE_DISABLED_HINT}
      icon={Landmark}
      className="px-1 py-1"
      testId="finance-nav-disabled"
    />
  );
};
