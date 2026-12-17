import React from "react";
import { CheckCircle2, Loader2 } from "lucide-react";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { useToast } from "@/hooks/use-toast";
import { useFinanceAction } from "@/hooks/useFinance";
import {
  ACTION_TITLES,
  MAX_DISCOUNT_PERCENT,
  MAX_REASON_LENGTH,
  buildFinanceAction,
  snapshotEntries,
  type FinanceActionTarget,
} from "@/lib/financeActions";
import { formatPct, formatUsd, type FinanceActionResult } from "@/services/financeService";

const describe = (t: FinanceActionTarget) => {
  switch (t.kind) {
    case "list-price":
      return `${t.name} (#${t.productId}) — list ${formatUsd(t.listPrice)}, standard cost ${formatUsd(t.standardCost)}.`;
    case "discontinue-product":
      return `${t.name} (#${t.productId}) will stop being sold (SellEndDate set to now).`;
    case "promotion":
      return `${t.description} (#${t.specialOfferId}) — currently ${formatPct(t.discountPct, 0)} off${t.isActive ? "" : " (inactive)"}.`;
    case "store-credit-hold":
      return t.creditHold
        ? `Release the credit hold on ${t.storeName} (#${t.storeId}).`
        : `Place ${t.storeName} (#${t.storeId}) on credit hold.`;
  }
};

const Snapshot = ({ label, value }: { label: string; value: unknown }) => {
  const entries = snapshotEntries(value);
  return (
    <div className="flex-1 min-w-0">
      <p className="font-bold text-xs uppercase tracking-wide text-doodle-text/60 mb-1">{label}</p>
      {entries.length === 0 ? (
        <p className="text-doodle-text/50">—</p>
      ) : (
        <dl className="grid grid-cols-2 gap-x-2 text-xs">
          {entries.map(([k, v]) => (
            <React.Fragment key={k}>
              <dt className="text-doodle-text/60 break-words">{k}</dt>
              <dd className="break-words">{v}</dd>
            </React.Fragment>
          ))}
        </dl>
      )}
    </div>
  );
};

/** Confirmation dialog for an inline finance action; requires a reason and shows the before/after result. */
export const FinanceActionDialog = ({ target, onClose }: { target: FinanceActionTarget | null; onClose: () => void }) => {
  const [reason, setReason] = React.useState("");
  const [price, setPrice] = React.useState("");
  const [promotionMode, setPromotionMode] = React.useState<"adjust" | "end">("adjust");
  const [percent, setPercent] = React.useState("");
  const [result, setResult] = React.useState<FinanceActionResult | null>(null);
  const [error, setError] = React.useState<string | null>(null);
  const action = useFinanceAction();
  const { toast } = useToast();

  React.useEffect(() => {
    setReason("");
    setResult(null);
    setError(null);
    setPromotionMode("adjust");
    setPrice(target?.kind === "list-price" ? target.listPrice.toFixed(2) : "");
    setPercent(target?.kind === "promotion" ? String(Math.round(target.discountPct * 1000) / 10) : "");
  }, [target]);

  if (!target) return null;
  const built = buildFinanceAction(target, { reason, newListPrice: price, promotionMode, newDiscountPercent: percent });
  const validation = "error" in built ? built.error : null;

  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    if ("error" in built) return;
    setError(null);
    try {
      const res = await action.mutateAsync(built.request);
      setResult(res);
      toast({ title: res.changed ? "Action applied" : "No change needed", description: res.summary });
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    }
  };

  const title = target.kind === "store-credit-hold"
    ? target.creditHold ? "Release credit hold" : "Place credit hold"
    : ACTION_TITLES[target.kind];

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="max-w-lg">
        {result ? (
          <div className="font-doodle space-y-4" data-testid="finance-action-result">
            <DialogHeader>
              <DialogTitle className="font-doodle flex items-center gap-2">
                <CheckCircle2 className="w-5 h-5 text-doodle-green" /> {result.changed ? "Done" : "Already in that state"}
              </DialogTitle>
              <DialogDescription className="font-doodle">{result.summary}</DialogDescription>
            </DialogHeader>
            <div className="flex gap-4 border-2 border-dashed border-doodle-text/30 p-3">
              <Snapshot label="Before" value={result.before} />
              <Snapshot label="After" value={result.after} />
            </div>
            <DialogFooter>
              <button type="button" className="doodle-button doodle-button-primary" onClick={onClose}>
                Close
              </button>
            </DialogFooter>
          </div>
        ) : (
          <form onSubmit={submit} className="font-doodle">
            <DialogHeader>
              <DialogTitle className="font-doodle">{title}</DialogTitle>
              <DialogDescription className="font-doodle">{describe(target)}</DialogDescription>
            </DialogHeader>
            <div className="space-y-3 my-4 text-sm">
              {target.kind === "list-price" && (
                <label className="flex flex-col gap-1">
                  New list price (USD)
                  <input
                    type="number"
                    step="0.01"
                    min="0.01"
                    value={price}
                    onChange={(e) => setPrice(e.target.value)}
                    className="border-2 border-doodle-text px-2 py-1"
                  />
                  <span className="text-xs text-doodle-text/50">
                    Allowed range {formatUsd(target.listPrice * 0.5)}–{formatUsd(target.listPrice * 2)}.
                    {Number(price) > 0 && Number(price) < target.standardCost && (
                      <span className="text-doodle-accent"> Below standard cost — every sale loses money.</span>
                    )}
                  </span>
                </label>
              )}
              {target.kind === "promotion" && (
                <fieldset className="space-y-2">
                  <legend className="sr-only">Promotion change</legend>
                  <label className="flex items-center gap-2">
                    <input type="radio" checked={promotionMode === "adjust"} onChange={() => setPromotionMode("adjust")} />
                    Change discount to
                    <input
                      type="number"
                      step="0.1"
                      min="0.1"
                      max={MAX_DISCOUNT_PERCENT}
                      value={percent}
                      disabled={promotionMode !== "adjust"}
                      onChange={(e) => setPercent(e.target.value)}
                      className="border-2 border-doodle-text px-2 py-1 w-24"
                      aria-label="New discount percent"
                    />
                    %
                  </label>
                  <label className="flex items-center gap-2">
                    <input type="radio" checked={promotionMode === "end"} onChange={() => setPromotionMode("end")} />
                    End the promotion now
                  </label>
                </fieldset>
              )}
              <label className="flex flex-col gap-1">
                Reason (required)
                <textarea
                  value={reason}
                  maxLength={MAX_REASON_LENGTH}
                  onChange={(e) => setReason(e.target.value)}
                  className="border-2 border-doodle-text px-2 py-1 min-h-[70px]"
                  placeholder="Why is this change needed? Recorded with the action."
                />
              </label>
              {(error || (reason.trim() && validation)) && (
                <p role="alert" className="text-doodle-accent text-sm">
                  {error ?? validation}
                </p>
              )}
            </div>
            <DialogFooter>
              <button type="button" className="doodle-button" onClick={onClose}>
                Cancel
              </button>
              <button
                type="submit"
                className="doodle-button doodle-button-primary flex items-center gap-2"
                disabled={!!validation || action.isPending}
              >
                {action.isPending && <Loader2 className="w-4 h-4 animate-spin" />}
                Confirm
              </button>
            </DialogFooter>
          </form>
        )}
      </DialogContent>
    </Dialog>
  );
};
