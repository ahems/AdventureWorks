import React from "react";
import { Link } from "react-router-dom";
import { ArrowUpRight, Lock, Sparkles } from "lucide-react";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { cn } from "@/lib/utils";
import type { NavItem } from "@/navigation/navConfig";

export const AiBadge: React.FC<{ className?: string }> = ({ className }) => (
  <Sparkles className={cn("w-3 h-3 text-violet-600 shrink-0", className)} aria-label="AI feature" role="img" />
);

/** A destination the persona cannot open: focusable, explained, never a link. */
export const NavLockedItem: React.FC<{
  label: React.ReactNode;
  hint: string;
  icon?: React.ComponentType<{ className?: string }>;
  className?: string;
  testId?: string;
}> = ({ label, hint, icon: Icon, className, testId }) => (
  <Tooltip>
    <TooltipTrigger asChild>
      <span
        role="link"
        aria-disabled="true"
        tabIndex={0}
        data-testid={testId}
        className={cn(
          "font-doodle text-doodle-text/40 cursor-not-allowed select-none inline-flex items-center gap-1.5 whitespace-nowrap",
          className,
        )}
      >
        {Icon && <Icon className="w-4 h-4 shrink-0" />}
        {label}
        <Lock className="w-3 h-3 shrink-0" aria-hidden="true" />
        <span className="sr-only">({hint})</span>
      </span>
    </TooltipTrigger>
    <TooltipContent>{hint}</TooltipContent>
  </Tooltip>
);

/** Link for an allowed nav item; external items open in a new tab with an ↗ marker. */
export const NavItemLink: React.FC<{
  item: NavItem;
  active?: boolean;
  className?: string;
  activeClassName?: string;
  showIcon?: boolean;
  onNavigate?: () => void;
}> = ({ item, active = false, className, activeClassName, showIcon = true, onNavigate }) => {
  const content = (
    <>
      {showIcon && <item.icon className="w-4 h-4 shrink-0" />}
      {item.label}
      {item.ai && <AiBadge />}
      {item.href && <ArrowUpRight className="w-3 h-3 shrink-0" aria-label="opens in a new tab" role="img" />}
    </>
  );
  const classes = cn("inline-flex items-center gap-1.5 whitespace-nowrap", className, active && activeClassName);
  if (item.href) {
    return (
      <a href={item.href()} target="_blank" rel="noopener noreferrer" className={classes} onClick={onNavigate}>
        {content}
      </a>
    );
  }
  return (
    <Link to={item.to!} aria-current={active ? "page" : undefined} className={classes} onClick={onNavigate}>
      {content}
    </Link>
  );
};
