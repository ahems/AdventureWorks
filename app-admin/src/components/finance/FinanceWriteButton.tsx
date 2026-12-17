import React from "react";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { useCan } from "@/hooks/useCan";
import { Scopes } from "@/lib/permissions";

type ButtonProps = React.ButtonHTMLAttributes<HTMLButtonElement>;

/**
 * A finance write control. Without finance.write it stays visible but disabled and
 * explains why in a tooltip. UI gating only — the Functions routes enforce the scope.
 */
export const FinanceWriteButton = React.forwardRef<
  HTMLButtonElement,
  ButtonProps & { scope?: string; deniedReason?: string; disabledReason?: string | null }
>(({ scope = Scopes.FinanceWrite, deniedReason, disabledReason, disabled, children, ...props }, ref) => {
  const allowed = useCan(scope);
  const reason = !allowed ? deniedReason ?? `Requires the ${scope} permission.` : disabledReason ?? null;
  const button = (
    <button
      ref={ref}
      type="button"
      {...props}
      disabled={!allowed || disabled || !!disabledReason}
      data-gated={!allowed ? "denied" : undefined}
    >
      {children}
    </button>
  );
  if (!reason) return button;
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        {/* Disabled buttons emit no pointer events; the wrapper keeps the tooltip reachable. */}
        <span tabIndex={0} className="inline-flex" title={reason}>
          {button}
        </span>
      </TooltipTrigger>
      <TooltipContent className="max-w-xs text-xs">{reason}</TooltipContent>
    </Tooltip>
  );
});
FinanceWriteButton.displayName = "FinanceWriteButton";
