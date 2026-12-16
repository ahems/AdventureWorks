import React from "react";
import { Check, Pencil, X } from "lucide-react";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { formatDay, formatTime, type Timecard, type TimecardDecision } from "@/services/peopleService";
import { Badge, Empty, PeopleWriteButton, StatusBadge, button, inputClass, smallButton } from "./PeopleUi";
import { exceptionLabel } from "@/lib/people";

const DECIDABLE = ["Open", "Submitted", "Corrected"];

/** "HH:mm" from an ISO timestamp, for <input type="time">. */
const timeValue = (iso: string | null) => (iso ? formatTime(iso) : "");

/** Joins the timecard's work date with an HH:mm value. */
const withTime = (workDate: string, hhmm: string) => (hhmm ? `${workDate.slice(0, 10)}T${hhmm}:00` : undefined);

const DecisionDialog = ({
  timecard,
  mode,
  busy,
  onClose,
  onSubmit,
}: {
  timecard: Timecard | null;
  mode: "reject" | "correct";
  busy?: boolean;
  onClose: () => void;
  onSubmit: (decision: TimecardDecision) => void;
}) => {
  const [reason, setReason] = React.useState("");
  const [clockIn, setClockIn] = React.useState("");
  const [clockOut, setClockOut] = React.useState("");
  const [breakMinutes, setBreakMinutes] = React.useState(30);

  React.useEffect(() => {
    if (timecard) {
      setReason("");
      setClockIn(timeValue(timecard.clockIn));
      setClockOut(timeValue(timecard.clockOut));
      setBreakMinutes(timecard.breakMinutes);
    }
  }, [timecard]);

  if (!timecard) return null;
  const submit = () =>
    onSubmit(
      mode === "reject"
        ? { decision: "reject", reason: reason.trim() }
        : {
            decision: "correct",
            reason: reason.trim(),
            clockIn: withTime(timecard.workDate, clockIn),
            clockOut: withTime(timecard.workDate, clockOut),
            breakMinutes,
          },
    );

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle className="font-doodle">
            {mode === "reject" ? "Reject timecard" : "Correct timecard"} — {timecard.fullName}, {formatDay(timecard.workDate)}
          </DialogTitle>
          <DialogDescription className="font-doodle">A reason is required and is kept on the timecard.</DialogDescription>
        </DialogHeader>
        <div className="space-y-3 font-doodle text-sm">
          {mode === "correct" && (
            <div className="grid grid-cols-3 gap-2">
              <label className="flex flex-col gap-1">
                Clock in
                <input type="time" className={inputClass} value={clockIn} onChange={(e) => setClockIn(e.target.value)} />
              </label>
              <label className="flex flex-col gap-1">
                Clock out
                <input type="time" className={inputClass} value={clockOut} onChange={(e) => setClockOut(e.target.value)} />
              </label>
              <label className="flex flex-col gap-1">
                Break (min)
                <input
                  type="number"
                  min={0}
                  max={240}
                  className={inputClass}
                  value={breakMinutes}
                  onChange={(e) => setBreakMinutes(Number(e.target.value))}
                />
              </label>
            </div>
          )}
          <label className="flex flex-col gap-1">
            Reason
            <input
              className={inputClass}
              aria-label="Reason"
              value={reason}
              onChange={(e) => setReason(e.target.value)}
              placeholder={mode === "reject" ? "e.g. Not rostered and not approved" : "e.g. Forgot to clock out; supervisor confirmed 15:00"}
            />
          </label>
        </div>
        <DialogFooter>
          <button type="button" className={button} onClick={onClose}>
            Cancel
          </button>
          <PeopleWriteButton
            className={`${button} doodle-button-primary`}
            disabled={!reason.trim() || busy}
            onClick={submit}
          >
            {mode === "reject" ? "Reject" : "Save correction"}
          </PeopleWriteButton>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
};

/**
 * Timecards with per-row approve / reject / correct. Without people.write every action stays
 * visible but disabled (Ken's read-only view).
 */
export const TimecardTable = ({
  timecards,
  busy,
  onDecide,
}: {
  timecards: Timecard[];
  busy?: boolean;
  onDecide: (timecard: Timecard, decision: TimecardDecision) => void;
}) => {
  const [dialog, setDialog] = React.useState<{ timecard: Timecard; mode: "reject" | "correct" } | null>(null);
  if (!timecards.length) return <Empty>No timecards match these filters.</Empty>;
  return (
    <>
      <div className="overflow-x-auto">
        <table className="w-full font-doodle text-sm" data-testid="timecard-table">
          <thead>
            <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/20">
              <th className="py-2">Employee</th>
              <th>Date</th>
              <th>Shift</th>
              <th>In</th>
              <th>Out</th>
              <th className="text-right">Regular</th>
              <th className="text-right">OT</th>
              <th className="text-right">Ops</th>
              <th>Exceptions</th>
              <th>Status</th>
              <th className="text-right">Actions</th>
            </tr>
          </thead>
          <tbody>
            {timecards.map((t) => {
              const decidable = DECIDABLE.includes(t.status);
              return (
                <tr key={t.timecardId} className="border-b border-doodle-text/10" data-testid={`timecard-${t.timecardId}`}>
                  <td className="py-1.5">
                    <span className="font-bold">{t.fullName}</span>
                    <span className="block text-xs text-doodle-text/60">{t.department}</span>
                  </td>
                  <td>{formatDay(t.workDate)}</td>
                  <td>{t.shift}</td>
                  <td>{formatTime(t.clockIn)}</td>
                  <td>{formatTime(t.clockOut)}</td>
                  <td className="text-right">{t.regularHours}</td>
                  <td className={`text-right ${t.overtimeHours ? "text-amber-700 font-bold" : ""}`}>{t.overtimeHours}</td>
                  <td className="text-right">{t.operationHours}</td>
                  <td>
                    <div className="flex flex-wrap gap-1">
                      {t.exceptions.map((code) => (
                        <Badge key={code} className="border-doodle-accent text-doodle-accent">
                          {exceptionLabel(code)}
                        </Badge>
                      ))}
                    </div>
                  </td>
                  <td>
                    <span title={t.decisionNote ?? undefined}>
                      <StatusBadge status={t.status} />
                    </span>
                  </td>
                  <td>
                    {decidable && (
                      <div className="flex justify-end gap-1">
                        <PeopleWriteButton
                          className={smallButton}
                          aria-label={`Approve ${t.fullName}`}
                          disabled={busy}
                          onClick={() => onDecide(t, { decision: "approve" })}
                        >
                          <Check className="w-3 h-3" />
                        </PeopleWriteButton>
                        <PeopleWriteButton
                          className={smallButton}
                          aria-label={`Correct ${t.fullName}`}
                          disabled={busy}
                          onClick={() => setDialog({ timecard: t, mode: "correct" })}
                        >
                          <Pencil className="w-3 h-3" />
                        </PeopleWriteButton>
                        <PeopleWriteButton
                          className={smallButton}
                          aria-label={`Reject ${t.fullName}`}
                          disabled={busy}
                          onClick={() => setDialog({ timecard: t, mode: "reject" })}
                        >
                          <X className="w-3 h-3" />
                        </PeopleWriteButton>
                      </div>
                    )}
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
      <DecisionDialog
        timecard={dialog?.timecard ?? null}
        mode={dialog?.mode ?? "reject"}
        busy={busy}
        onClose={() => setDialog(null)}
        onSubmit={(decision) => {
          if (dialog) onDecide(dialog.timecard, decision);
          setDialog(null);
        }}
      />
    </>
  );
};
