import type { ReactNode } from "react";
import { useLocation } from "react-router-dom";
import RequireScope from "@/components/RequireScope";
import { findNavLocation } from "@/navigation/navLocation";

/**
 * Applies each nav item's access rule to its route, so a locked menu entry and
 * its page can never disagree. UI convenience only; the APIs enforce scopes too.
 */
export default function NavGuard({ children }: { children: ReactNode }) {
  const { pathname } = useLocation();
  const access = findNavLocation(pathname)?.item.access;
  if (!access) return <>{children}</>;
  return (
    <RequireScope scope={access.scope} roleName={access.area}>
      {children}
    </RequireScope>
  );
}
