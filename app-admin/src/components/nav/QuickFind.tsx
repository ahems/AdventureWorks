import React from "react";
import { useNavigate } from "react-router-dom";
import { Command as CommandPrimitive } from "cmdk";
import { Lock, Search } from "lucide-react";
import { Dialog, DialogContent, DialogDescription, DialogTitle } from "@/components/ui/dialog";
import {
  Command,
  CommandEmpty,
  CommandGroup,
  CommandInput,
  CommandItem,
  CommandList,
} from "@/components/ui/command";
import { useScopeChecker } from "@/hooks/useCan";
import { NAV_ACTIONS, NAV_SECTIONS, type NavItem } from "@/navigation/navConfig";
import { isAllowed, isVisible, quickFindScore } from "@/navigation/navLocation";
import { AiBadge } from "./NavPrimitives";

/** ⌘K / Ctrl+K palette over every page, AI action and product search. */
const QuickFind: React.FC<{ open: boolean; onOpenChange: (open: boolean) => void }> = ({ open, onOpenChange }) => {
  const navigate = useNavigate();
  const can = useScopeChecker();
  const [query, setQuery] = React.useState("");

  React.useEffect(() => {
    if (!open) setQuery("");
  }, [open]);

  const go = (item: { to?: string; href?: () => string }) => {
    onOpenChange(false);
    if (item.href) window.open(item.href(), "_blank", "noopener,noreferrer");
    else if (item.to) navigate(item.to);
  };

  const itemKeywords = (item: NavItem, sectionLabel: string) =>
    [sectionLabel, item.description, ...(item.keywords ?? [])];

  const actions = NAV_ACTIONS.filter((a) => isAllowed(a.access, can));
  const trimmed = query.trim();

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="overflow-hidden p-0 bg-doodle-bg border-2 border-doodle-text max-w-xl">
        <DialogTitle className="sr-only">Quick Find</DialogTitle>
        <DialogDescription className="sr-only">Search pages, AI actions and products</DialogDescription>
        <Command
          filter={(value, search, keywords) =>
            value.startsWith("__search__") ? 0.01 : quickFindScore(value, search, keywords)
          }
          className="bg-doodle-bg [&_[cmdk-group-heading]]:font-doodle [&_[cmdk-group-heading]]:text-doodle-text/60 [&_[cmdk-input]]:h-12 [&_[cmdk-item]]:py-2.5">
          <CommandInput
            placeholder="Find a page, action or product…"
            value={query}
            onValueChange={setQuery}
            className="font-doodle"
          />
          <CommandList className="max-h-[420px]">
            <CommandEmpty className="py-6 text-center font-doodle text-sm">No matching pages.</CommandEmpty>
            {NAV_SECTIONS.map((section) => {
              const items = section.items.filter(isVisible);
              if (!items.length) return null;
              return (
                <CommandGroup key={section.id} heading={section.label}>
                  {items.map((item) => {
                    const allowed = isAllowed(item.access, can);
                    return (
                      <CommandItem
                        key={item.id}
                        value={item.label}
                        keywords={itemKeywords(item, section.label)}
                        disabled={!allowed}
                        onSelect={() => go(item)}
                        className="font-doodle gap-2"
                      >
                        <item.icon className="w-4 h-4 shrink-0" />
                        <span>{item.label}</span>
                        {item.ai && <AiBadge />}
                        {allowed ? (
                          <span className="ml-auto text-xs text-doodle-text/50 truncate hidden sm:inline">
                            {item.description}
                          </span>
                        ) : (
                          <span className="ml-auto text-xs text-doodle-text/50 inline-flex items-center gap-1">
                            <Lock className="w-3 h-3" aria-hidden="true" />
                            {item.access?.hint}
                          </span>
                        )}
                      </CommandItem>
                    );
                  })}
                </CommandGroup>
              );
            })}
            {actions.length > 0 && (
              <CommandGroup heading="AI actions">
                {actions.map((action) => (
                  <CommandItem
                    key={action.id}
                    value={action.label}
                    keywords={[action.description, "ai", "generate"]}
                    onSelect={() => go(action)}
                    className="font-doodle gap-2"
                  >
                    <action.icon className="w-4 h-4 shrink-0" />
                    <span>{action.label}</span>
                    <AiBadge />
                  </CommandItem>
                ))}
              </CommandGroup>
            )}
            {trimmed && (
              <CommandGroup heading="Products" forceMount>
                <CommandPrimitive.Item
                  forceMount
                  value={`__search__ ${trimmed}`}
                  onSelect={() => {
                    onOpenChange(false);
                    navigate(`/search?q=${encodeURIComponent(trimmed)}`);
                  }}
                  className="relative flex cursor-default select-none items-center gap-2 rounded-sm px-2 py-2.5 text-sm outline-none font-doodle data-[selected=true]:bg-accent data-[selected=true]:text-accent-foreground"
                >
                  <Search className="w-4 h-4 shrink-0" />
                  Search products for “{trimmed}”
                </CommandPrimitive.Item>
              </CommandGroup>
            )}
          </CommandList>
        </Command>
      </DialogContent>
    </Dialog>
  );
};

export default QuickFind;
