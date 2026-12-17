import React from "react";
import { Link, useLocation } from "react-router-dom";
import { useScopeChecker } from "@/hooks/useCan";
import { cn } from "@/lib/utils";
import { NAV_SECTIONS, type NavSection } from "@/navigation/navConfig";
import { findNavLocation, getLanding, isAllowed, visibleItems } from "@/navigation/navLocation";
import { FinanceNavItem } from "./FinanceNavItem";
import { AiBadge, NavItemLink, NavLockedItem } from "./NavPrimitives";

const tabClass =
  "font-doodle text-doodle-text hover:text-doodle-accent transition-colors inline-flex items-center gap-1.5 px-1 py-1 whitespace-nowrap";
const activeTabClass = "squiggle text-doodle-accent";

const isFinanceOnly = (section: NavSection) => section.id === "finance";

/** Desktop section tabs; each goes to the section's landing (or first page this persona can open). */
export const SectionBar: React.FC = () => {
  const location = useLocation();
  const can = useScopeChecker();
  const activeId = findNavLocation(location.pathname)?.section.id;

  return (
    <nav aria-label="Main" className="hidden xl:flex items-center gap-2 2xl:gap-4 mx-2 2xl:mx-4 text-sm 2xl:text-base">
      {NAV_SECTIONS.map((section) => {
        if (isFinanceOnly(section)) return <FinanceNavItem key={section.id} className={tabClass} activeClassName={activeTabClass} />;
        const landing = getLanding(section, can);
        if (landing.locked) {
          const hint = section.items.find((i) => i.access)?.access?.hint ?? "Not available for this role";
          return <NavLockedItem key={section.id} label={section.label} hint={hint} icon={section.icon} className="px-1 py-1" />;
        }
        const active = activeId === section.id;
        return (
          <Link
            key={section.id}
            to={landing.to}
            data-testid={`nav-section-${section.id}`}
            aria-current={active ? "true" : undefined}
            className={cn(tabClass, active && activeTabClass)}
          >
            <section.icon className="w-4 h-4" />
            {section.label}
          </Link>
        );
      })}
    </nav>
  );
};

/** Second row listing every page in the active section, including locked ones with their reason. */
export const SubNav: React.FC = () => {
  const location = useLocation();
  const can = useScopeChecker();
  const current = findNavLocation(location.pathname);
  if (!current || isFinanceOnly(current.section)) return null;
  const items = visibleItems(current.section);

  return (
    <nav
      aria-label={`${current.section.label} pages`}
      data-testid="section-subnav"
      className="hidden xl:block border-t-2 border-dashed border-doodle-text/20"
    >
      <div className="container mx-auto px-4 flex items-center gap-1 h-11 overflow-x-auto">
        {/* The active top-level tab already names the section; show the label only where it fits. */}
        <span className="hidden 2xl:inline font-doodle text-xs uppercase tracking-wide text-doodle-text/50 mr-3 shrink-0">
          {current.section.label}
        </span>
        {items.map((item) =>
          isAllowed(item.access, can) ? (
            <NavItemLink
              key={item.id}
              item={item}
              active={current.item.id === item.id}
              className="font-doodle text-sm text-doodle-text hover:text-doodle-accent px-2 2xl:px-2.5 py-1 rounded-md transition-colors"
              activeClassName="bg-doodle-text/10 text-doodle-accent font-bold"
            />
          ) : (
            <NavLockedItem
              key={item.id}
              label={
                <>
                  {item.label}
                  {item.ai && <AiBadge />}
                </>
              }
              hint={item.access!.hint}
              icon={item.icon}
              className="text-sm px-2 2xl:px-2.5 py-1"
            />
          ),
        )}
      </div>
    </nav>
  );
};
