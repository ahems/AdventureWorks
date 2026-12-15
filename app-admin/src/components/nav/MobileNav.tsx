import React from "react";
import { useLocation } from "react-router-dom";
import { Menu } from "lucide-react";
import { Accordion, AccordionContent, AccordionItem, AccordionTrigger } from "@/components/ui/accordion";
import { Sheet, SheetContent, SheetDescription, SheetTitle, SheetTrigger } from "@/components/ui/sheet";
import { useScopeChecker } from "@/hooks/useCan";
import { NAV_SECTIONS } from "@/navigation/navConfig";
import { findNavLocation, isAllowed, visibleItems } from "@/navigation/navLocation";
import { AiBadge, NavItemLink, NavLockedItem } from "./NavPrimitives";

/** Below xl: hamburger opening a sheet with one accordion panel per section. */
const MobileNav: React.FC = () => {
  const location = useLocation();
  const can = useScopeChecker();
  const [open, setOpen] = React.useState(false);
  const current = findNavLocation(location.pathname);

  return (
    <Sheet open={open} onOpenChange={setOpen}>
      <SheetTrigger className="xl:hidden doodle-button p-2" aria-label="Open navigation menu" data-testid="mobile-nav-trigger">
        <Menu className="w-5 h-5" />
      </SheetTrigger>
      <SheetContent side="left" className="bg-doodle-bg border-r-4 border-doodle-text w-[320px] overflow-y-auto">
        <SheetTitle className="font-doodle text-xl">Business Management Portal</SheetTitle>
        <SheetDescription className="font-doodle text-xs">Every page, grouped by area</SheetDescription>
        <Accordion type="single" collapsible defaultValue={current?.section.id} className="mt-4">
          {NAV_SECTIONS.map((section) => (
            <AccordionItem key={section.id} value={section.id} className="border-doodle-text/20">
              <AccordionTrigger className="font-doodle text-lg py-3">
                <span className="inline-flex items-center gap-2">
                  <section.icon className="w-4 h-4" />
                  {section.label}
                </span>
              </AccordionTrigger>
              <AccordionContent>
                <ul className="flex flex-col gap-1 pl-2">
                  {visibleItems(section).map((item) => (
                    <li key={item.id}>
                      {isAllowed(item.access, can) ? (
                        <NavItemLink
                          item={item}
                          active={current?.item.id === item.id}
                          onNavigate={() => setOpen(false)}
                          className="font-doodle text-base text-doodle-text hover:text-doodle-accent py-1.5"
                          activeClassName="text-doodle-accent font-bold"
                        />
                      ) : (
                        <NavLockedItem
                          label={
                            <>
                              {item.label}
                              {item.ai && <AiBadge />}
                            </>
                          }
                          hint={item.access!.hint}
                          icon={item.icon}
                          className="text-base py-1.5"
                        />
                      )}
                    </li>
                  ))}
                </ul>
              </AccordionContent>
            </AccordionItem>
          ))}
        </Accordion>
      </SheetContent>
    </Sheet>
  );
};

export default MobileNav;
