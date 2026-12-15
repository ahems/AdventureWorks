import React from "react";
import { Link } from "react-router-dom";
import { Search, User } from "lucide-react";
import { useAuth } from "@/context/AuthContext";
import AppBreadcrumb from "@/components/AppBreadcrumb";
import AdminLogo from "@/components/AdminLogo";
import MobileNav from "@/components/nav/MobileNav";
import QuickFind from "@/components/nav/QuickFind";
import { SectionBar, SubNav } from "@/components/nav/SectionNav";
import UserMenu from "@/components/nav/UserMenu";

export { FinanceNavItem } from "@/components/nav/FinanceNavItem";

// The retired "Tools" strip stored its open/closed state here.
const LEGACY_SECONDARY_NAV_KEY = "showSecondaryNav";

const isMac = typeof navigator !== "undefined" && /Mac|iPhone|iPad/.test(navigator.platform);

const AdminHeader: React.FC = () => {
  const { user, isAuthenticated } = useAuth();
  const [quickFindOpen, setQuickFindOpen] = React.useState(false);

  React.useEffect(() => {
    localStorage.removeItem(LEGACY_SECONDARY_NAV_KEY);
  }, []);

  React.useEffect(() => {
    if (!isAuthenticated) return;
    const onKeyDown = (event: KeyboardEvent) => {
      if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === "k") {
        event.preventDefault();
        setQuickFindOpen((open) => !open);
      }
    };
    document.addEventListener("keydown", onKeyDown);
    return () => document.removeEventListener("keydown", onKeyDown);
  }, [isAuthenticated]);

  return (
    <>
      <header className="sticky top-0 z-50 bg-doodle-bg border-b-4 border-doodle-text">
        <div className="container mx-auto px-4">
          <div className="flex items-center justify-between h-16">
            <div className="flex items-center gap-2 min-w-0">
              {isAuthenticated && <MobileNav />}
              <Link to="/" className="flex items-center gap-2 group min-w-0" aria-label="AdventureWorks Business Management Portal — dashboard">
                <div className="group-hover:rotate-6 transition-transform shrink-0">
                  <AdminLogo className="w-8 h-8 md:w-9 md:h-9" />
                </div>
                {/* Hidden only where the full section bar needs the room (xl up to 1400px). */}
                <div className="flex flex-col min-w-0 xl:hidden min-[1400px]:flex">
                  <span className="font-doodle text-lg md:text-xl font-bold text-doodle-text leading-tight">
                    Adventure<span className="text-doodle-accent">Works</span>
                  </span>
                  <span className="font-doodle text-[11px] text-doodle-text/60 -mt-0.5 truncate">
                    Business Management Portal
                  </span>
                </div>
              </Link>
            </div>

            {isAuthenticated && <SectionBar />}

            <div className="flex items-center gap-2 md:gap-3 shrink-0">
              {isAuthenticated && (
                <button
                  type="button"
                  onClick={() => setQuickFindOpen(true)}
                  className="doodle-button flex items-center gap-2 py-2 px-2.5"
                  aria-label="Quick Find"
                  aria-keyshortcuts={isMac ? "Meta+K" : "Control+K"}
                  data-testid="quick-find-trigger"
                >
                  <Search className="w-5 h-5" />
                  <span className="hidden 2xl:inline font-doodle text-sm">Find</span>
                  <kbd className="hidden md:inline font-mono text-[10px] text-doodle-text/60 border border-doodle-text/30 rounded px-1">
                    {isMac ? "⌘K" : "Ctrl K"}
                  </kbd>
                </button>
              )}
              {isAuthenticated && user ? (
                <UserMenu />
              ) : (
                <Link to="/login" className="doodle-button doodle-button-primary flex items-center gap-2 py-2 px-4">
                  <User className="w-5 h-5" />
                  <span className="font-doodle">Employee Login</span>
                </Link>
              )}
            </div>
          </div>
        </div>
        {isAuthenticated && <SubNav />}
      </header>
      {isAuthenticated && <AppBreadcrumb />}
      {isAuthenticated && <QuickFind open={quickFindOpen} onOpenChange={setQuickFindOpen} />}
    </>
  );
};

export default AdminHeader;
