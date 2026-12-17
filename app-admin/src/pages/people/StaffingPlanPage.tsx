import React from "react";
import { useNavigate } from "react-router-dom";
import { Bot, CalendarRange, ChevronLeft, ChevronRight, Send, UserPlus, X } from "lucide-react";
import { KpiSkeleton, ScheduleSkeleton, TableSkeleton } from "@/components/LoadingSkeletons";
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from "@/components/ui/alert-dialog";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Badge, Empty, ErrorCard, Kpi, PeoplePage, PeopleWriteButton, StatusBadge, button, smallButton } from "@/components/people/PeopleUi";
import { RosterGrid } from "@/components/people/RosterGrid";
import { useToast } from "@/hooks/use-toast";
import {
  useCoverage,
  useDepartmentsAndShifts,
  usePublishRoster,
  useRoster,
  useRosterChange,
  useStaffingCandidates,
} from "@/hooks/usePeople";
import { useStartPeopleRun } from "@/hooks/usePeopleAgent";
import { COVERAGE_LABELS } from "@/lib/people";
import {
  PeopleApiError,
  addDays,
  errorText,
  formatDate,
  formatDay,
  mondayOf,
  type CoverageCellData,
  type RosterAssignment,
} from "@/services/peopleService";

const sameCell = (r: RosterAssignment, c: CoverageCellData) =>
  r.workDate.slice(0, 10) === c.workDate.slice(0, 10) &&
  r.shiftId === c.shiftId &&
  r.departmentId === c.departmentId &&
  (r.locationId ?? null) === (c.locationId ?? null) &&
  r.status !== "Cancelled";

const AssignDialog = ({
  cell,
  roster,
  onClose,
}: {
  cell: CoverageCellData | null;
  roster: RosterAssignment[];
  onClose: () => void;
}) => {
  const candidates = useStaffingCandidates(
    cell ? { workDate: cell.workDate.slice(0, 10), shiftId: cell.shiftId, departmentId: cell.departmentId, locationId: cell.locationId } : null,
  );
  const change = useRosterChange();
  const { toast } = useToast();
  if (!cell) return null;
  const assigned = roster.filter((r) => sameCell(r, cell));
  const eligible = (candidates.data?.items ?? []).filter((c) => c.eligible);
  const ineligible = (candidates.data?.items ?? []).filter((c) => !c.eligible);

  const onError = (e: unknown) =>
    toast({
      title: "Roster change refused",
      description: e instanceof PeopleApiError && e.reasons.length ? `${e.message} — ${e.reasons.join("; ")}` : errorText(e),
      variant: "destructive",
    });

  const assign = (businessEntityId: number, name: string) =>
    change.mutate(
      {
        action: "create",
        businessEntityId,
        workDate: cell.workDate.slice(0, 10),
        shiftId: cell.shiftId,
        departmentId: cell.departmentId,
        locationId: cell.locationId,
        source: "Human",
      },
      { onSuccess: () => toast({ title: "Draft shift added", description: `${name}, ${formatDay(cell.workDate)} ${cell.shift}` }), onError },
    );

  const cancel = (r: RosterAssignment) =>
    change.mutate({ action: "cancel", rosterId: r.rosterId }, { onSuccess: () => toast({ title: "Shift cancelled", description: r.fullName }), onError });

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="max-w-2xl max-h-[85vh] overflow-y-auto">
        <DialogHeader>
          <DialogTitle className="font-doodle">
            {cell.locationName ?? cell.department} · {cell.shift} · {formatDate(cell.workDate)}
          </DialogTitle>
          <DialogDescription className="font-doodle">
            {COVERAGE_LABELS[cell.status]}: {cell.rostered} rostered of {cell.required} required
            {cell.draft ? `, ${cell.draft} draft` : ""}, {cell.onLeave} on leave.
          </DialogDescription>
        </DialogHeader>

        <h3 className="font-doodle font-bold">Rostered</h3>
        {assigned.length ? (
          <ul className="space-y-1 mb-3">
            {assigned.map((r) => (
              <li key={r.rosterId} className="flex items-center gap-2 font-doodle text-sm">
                <span className="flex-1">{r.fullName}</span>
                <StatusBadge status={r.status} />
                {r.source === "AI" && <Badge className="border-purple-500 text-purple-700">AI</Badge>}
                <PeopleWriteButton className={smallButton} disabled={change.isPending} onClick={() => cancel(r)} aria-label={`Cancel ${r.fullName}`}>
                  <X className="w-3 h-3" />
                </PeopleWriteButton>
              </li>
            ))}
          </ul>
        ) : (
          <Empty>Nobody rostered yet.</Empty>
        )}

        <h3 className="font-doodle font-bold">Eligible staff</h3>
        {candidates.isLoading ? (
          <TableSkeleton rows={4} cols={3} />
        ) : candidates.error ? (
          <ErrorCard error={candidates.error} />
        ) : (
          <>
            {eligible.length ? (
              <ul className="space-y-1 mb-3" data-testid="eligible-candidates">
                {eligible.map((c) => (
                  <li key={c.businessEntityId} className="flex items-center gap-2 font-doodle text-sm">
                    <span className="flex-1">
                      {c.fullName}
                      <span className="text-xs text-doodle-text/60">
                        {" "}· {c.weekHours} h this week · {c.consecutiveDays} days in a row
                        {c.qualificationLevel ? ` · level ${c.qualificationLevel}` : ""}
                      </span>
                    </span>
                    <PeopleWriteButton
                      className={smallButton}
                      disabled={change.isPending}
                      onClick={() => assign(c.businessEntityId, c.fullName)}
                    >
                      <UserPlus className="w-3 h-3" /> Assign
                    </PeopleWriteButton>
                  </li>
                ))}
              </ul>
            ) : (
              <Empty>No eligible staff for this shift.</Empty>
            )}
            {ineligible.length > 0 && (
              <details className="font-doodle text-sm">
                <summary className="cursor-pointer text-doodle-text/70">Not eligible ({ineligible.length})</summary>
                <ul className="space-y-1 mt-1" data-testid="ineligible-candidates">
                  {ineligible.map((c) => (
                    <li key={c.businessEntityId} className="text-doodle-text/50">
                      {c.fullName} — {c.reasons.join("; ") || "not eligible"}
                    </li>
                  ))}
                </ul>
              </details>
            )}
          </>
        )}
      </DialogContent>
    </Dialog>
  );
};

const StaffingPlanPage = () => {
  const [from, setFrom] = React.useState(() => mondayOf(new Date()));
  const to = addDays(from, 13);
  const coverage = useCoverage(from, to);
  const roster = useRoster({ from, to });
  const lookups = useDepartmentsAndShifts();
  const publish = usePublishRoster();
  const startRun = useStartPeopleRun();
  const { toast } = useToast();
  const navigate = useNavigate();
  const [selected, setSelected] = React.useState<CoverageCellData | null>(null);
  const [confirmPublish, setConfirmPublish] = React.useState(false);

  const cells = coverage.data?.cells ?? [];
  const drafts = (roster.data?.items ?? []).filter((r) => r.status === "Draft");
  const aiDrafts = drafts.filter((r) => r.source === "AI").length;
  const counts = cells.reduce(
    (acc, c) => ({ ...acc, [c.status]: (acc[c.status] ?? 0) + 1 }),
    {} as Record<string, number>,
  );

  const onPublish = () =>
    publish.mutate(
      { from, to },
      {
        onSuccess: (r) => toast({ title: "Roster published", description: `${r?.published ?? 0} shifts published.` }),
        onError: (e) => toast({ title: "Publish failed", description: errorText(e), variant: "destructive" }),
      },
    );

  const onAskAi = () =>
    startRun.mutate(
      { trigger: "weekly-roster", from, to },
      {
        onSuccess: (run) =>
          toast({
            title: "AI HR Assistant is filling gaps",
            description: (
              <button
                type="button"
                className="underline"
                onClick={() => navigate(`/people/assistant?run=${encodeURIComponent(run.runId)}`)}
              >
                Follow run {run.runId.slice(0, 8)}
              </button>
            ),
          }),
        onError: (e) => toast({ title: "Could not start the AI HR Assistant", description: errorText(e), variant: "destructive" }),
      },
    );

  return (
    <PeoplePage
      icon={CalendarRange}
      title="Staffing Plan"
      subtitle="Two weeks of shift coverage. Draft shifts become visible to Manufacturing once published."
      actions={
        <>
          <PeopleWriteButton className={button} disabled={startRun.isPending} onClick={onAskAi}>
            <Bot className="w-4 h-4" /> Ask AI HR Assistant to fill gaps
          </PeopleWriteButton>
          <PeopleWriteButton
            className={`${button} doodle-button-primary`}
            disabled={publish.isPending}
            disabledReason={roster.isSuccess && drafts.length === 0 ? "No draft shifts to publish." : null}
            onClick={() => setConfirmPublish(true)}
          >
            <Send className="w-4 h-4" /> Publish
          </PeopleWriteButton>
        </>
      }
    >
      <div className="flex items-center gap-2 mb-4 font-doodle text-sm">
        <button type="button" className={smallButton} onClick={() => setFrom(addDays(from, -7))} aria-label="Previous week">
          <ChevronLeft className="w-3 h-3" />
        </button>
        <span>
          {formatDate(from)} – {formatDate(to)}
        </span>
        <button type="button" className={smallButton} onClick={() => setFrom(addDays(from, 7))} aria-label="Next week">
          <ChevronRight className="w-3 h-3" />
        </button>
        <button type="button" className={smallButton} onClick={() => setFrom(mondayOf(new Date()))}>
          This week
        </button>
      </div>

      {coverage.isLoading ? (
        <>
          <KpiSkeleton count={4} />
          <ScheduleSkeleton rows={8} />
        </>
      ) : coverage.error ? (
        <ErrorCard error={coverage.error} />
      ) : (
        <>
          <div className="grid grid-cols-2 lg:grid-cols-4 gap-4 mb-4">
            <Kpi label="Gaps" value={coverage.data?.gaps ?? counts.gap ?? 0} tone={(coverage.data?.gaps ?? 0) > 0 ? "bad" : "good"} />
            <Kpi label="Covered shifts" value={counts.ok ?? 0} tone="good" />
            <Kpi label="Over-staffed" value={counts.over ?? 0} />
            <Kpi label="Draft shifts" value={drafts.length} hint={aiDrafts ? `${aiDrafts} proposed by AI` : undefined} />
          </div>
          <div className="doodle-card p-4">
            {cells.length ? (
              <RosterGrid cells={cells} shifts={lookups.data?.shifts} onSelect={setSelected} />
            ) : (
              <Empty>No staffing rules cover these dates.</Empty>
            )}
            <div className="flex flex-wrap gap-3 mt-3 font-doodle text-[11px] text-doodle-text/60">
              <span className="flex items-center gap-1"><span className="w-3 h-3 bg-red-100 border border-doodle-accent" /> Gap</span>
              <span className="flex items-center gap-1"><span className="w-3 h-3 bg-green-50 border border-doodle-green" /> Covered</span>
              <span className="flex items-center gap-1"><span className="w-3 h-3 bg-amber-50 border border-amber-500" /> Over</span>
              <span>Cells show rostered/required; drafts are not counted until published.</span>
            </div>
          </div>
        </>
      )}

      <AssignDialog cell={selected} roster={roster.data?.items ?? []} onClose={() => setSelected(null)} />

      <AlertDialog open={confirmPublish} onOpenChange={setConfirmPublish}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle className="font-doodle">Publish the roster?</AlertDialogTitle>
            <AlertDialogDescription className="font-doodle">
              Publishes {drafts.length} draft shift{drafts.length === 1 ? "" : "s"} ({aiDrafts} from the AI HR Assistant,{" "}
              {drafts.length - aiDrafts} added by people) for {formatDate(from)} – {formatDate(to)}. Published shifts
              appear on the Manufacturing workforce roster.
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel>Cancel</AlertDialogCancel>
            <AlertDialogAction onClick={onPublish}>Publish</AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </PeoplePage>
  );
};

export default StaffingPlanPage;
