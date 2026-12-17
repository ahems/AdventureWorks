import React from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { AlertTriangle } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent } from "@/components/ui/card";
import { Skeleton } from "@/components/ui/skeleton";
import { Button } from "@/components/ui/button";
import { requestManufacturingHrReview, type ManufacturingRoster, type RosterCoverage, type RosterWorker } from "@/services/planningApi";

export function RosterHrReview({ roster }: { roster: ManufacturingRoster }) {
  const client = useQueryClient();
  const request = useMutation({
    mutationFn: requestManufacturingHrReview,
    onSettled: (_, __, date) => client.invalidateQueries({ queryKey: ["manufacturing-roster", date] }),
  });
  const { hrReview, hrReviewUnavailable, canRequestHrReview } = roster;
  const hasGaps = roster.items.some((i) => i.status === "rostered") && roster.coverage.some((c) => c.status === "gap");
  if (!hrReview && (!hasGaps || !canRequestHrReview)) return null;

  return (
    <div className="space-y-1 text-sm" aria-live="polite">
      {hrReview?.status === "sent" && <p>HR review requested.</p>}
      {hrReview?.status === "completed" &&
        <p>HR review completed. {hrReview.pending ?? 0} pending · {hrReview.accepted ?? 0} accepted · {hrReview.rejected ?? 0} rejected · {hrReview.failed ?? 0} failed.</p>}
      {hrReview?.status === "failed" && <p>HR review did not complete.</p>}
      {hasGaps && canRequestHrReview && (!hrReview || hrReview.status === "failed") && (
        <>
          <Button size="sm" variant="outline" type="button" disabled={request.isPending || !!hrReviewUnavailable}
            onClick={() => request.mutate(roster.date)}>
            {hrReview?.status === "failed" ? "Retry HR review" : "Request HR review"}
          </Button>
          {hrReviewUnavailable && <p>{hrReviewUnavailable}</p>}
        </>
      )}
      {request.error && <p role="alert">{request.error.message}</p>}
    </div>
  );
}

export const RosterStatusBadge: React.FC<{ entry?: RosterWorker }> = ({ entry }) => {
  if (!entry) return null;
  if (entry.status === "on-leave") {
    return <Badge className="bg-amber-100 text-amber-800 text-xs">On leave</Badge>;
  }
  return (
    <Badge variant="outline" className="text-xs border-emerald-300 text-emerald-800">
      Rostered{entry.locationName ? ` · ${entry.locationName}` : ""}
    </Badge>
  );
};

function describeGap(gap: RosterCoverage, shiftNames: Map<number, string>): string {
  const short = Math.max(gap.required - gap.rostered, 1);
  const shift = shiftNames.get(gap.shiftId);
  return [
    `${short} ${short === 1 ? "operator" : "operators"}`,
    gap.locationName ?? "Unassigned location",
    shift ? `${shift} shift` : `Shift ${gap.shiftId}`,
  ].join(", ");
}

interface BannerProps {
  roster?: ManufacturingRoster;
  isLoading: boolean;
  /** Restricts the banner to the coverage rows relevant to the page. */
  include?: (row: RosterCoverage) => boolean;
}

/** Shortfall banner; renders nothing when no roster is published or every row is covered. */
export const RosterCoverageBanner: React.FC<BannerProps> = ({ roster, isLoading, include }) => {
  if (isLoading) return <Skeleton className="h-14 w-full rounded-lg" data-testid="roster-banner-skeleton" />;
  if (!roster?.items.length) return null;
  const gaps = roster.coverage.filter((row) => row.status === "gap" && (!include || include(row)));
  if (!gaps.length) return null;

  const shiftNames = new Map<number, string>();
  roster.items.forEach((item) => shiftNames.set(item.shiftId, item.shift));

  return (
    <Card className="border-amber-300 bg-amber-50" role="status" aria-label="Roster coverage shortfall">
      <CardContent className="p-4 flex items-start gap-3">
        <AlertTriangle className="h-5 w-5 text-amber-600 mt-0.5 shrink-0" />
        <ul className="space-y-1 text-sm text-amber-900">
          {gaps.map((gap) => (
            <li key={`${gap.locationId ?? "none"}-${gap.shiftId}`}>
              <span className="font-bold">Shortfall:</span> {describeGap(gap, shiftNames)}
            </li>
          ))}
        </ul>
      </CardContent>
    </Card>
  );
};
