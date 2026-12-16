import React from "react";
import { useSearchParams } from "react-router-dom";
import { CalendarClock, Check, CheckCheck, X } from "lucide-react";
import { KpiSkeleton, ScheduleSkeleton, TableSkeleton } from "@/components/LoadingSkeletons";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import {
  Badge,
  Empty,
  ErrorCard,
  Kpi,
  PeoplePage,
  PeopleWriteButton,
  StatusBadge,
  button,
  inputClass,
  smallButton,
} from "@/components/people/PeopleUi";
import { TimecardTable } from "@/components/people/TimecardTable";
import { useToast } from "@/hooks/use-toast";
import {
  useApproveCleanTimecards,
  usePeopleOverview,
  useTimecardDecision,
  useTimecards,
  useTimeOff,
  useTimeOffDecision,
} from "@/hooks/usePeople";
import { exceptionLabel, payPeriodOptions } from "@/lib/people";
import {
  PeopleApiError,
  addDays,
  errorText,
  formatDate,
  formatDay,
  isoDate,
  mondayOf,
  parseDate,
  type Timecard,
  type TimecardDecision,
  type TimeOffRequest,
} from "@/services/peopleService";

// ── Timecards ────────────────────────────────────────────────────────────────

const TimecardsTab = () => {
  const overview = usePeopleOverview();
  const periods = payPeriodOptions(overview.data);
  const [payPeriodId, setPayPeriodId] = React.useState<number | undefined>();
  const [status, setStatus] = React.useState("");
  const [exception, setException] = React.useState("");
  const selected = payPeriodId ?? periods[0]?.payPeriodId;
  const timecards = useTimecards({ payPeriodId: selected, status: status || undefined, exception: exception || undefined }, selected != null);
  const decide = useTimecardDecision();
  const approveClean = useApproveCleanTimecards();
  const { toast } = useToast();
  const summary = timecards.data?.summary;

  const onDecide = (t: Timecard, decision: TimecardDecision) =>
    decide.mutate(
      { id: t.timecardId, decision },
      {
        onSuccess: () => toast({ title: `Timecard ${decision.decision === "approve" ? "approved" : decision.decision === "reject" ? "rejected" : "corrected"}`, description: `${t.fullName}, ${formatDay(t.workDate)}` }),
        onError: (e) => toast({ title: "Decision failed", description: errorText(e), variant: "destructive" }),
      },
    );

  const onApproveClean = () => {
    if (selected == null) return;
    approveClean.mutate(
      { payPeriodId: selected },
      {
        onSuccess: (r) => toast({ title: "Clean timecards approved", description: `${r?.approved ?? 0} approved.` }),
        onError: (e) => toast({ title: "Bulk approval failed", description: errorText(e), variant: "destructive" }),
      },
    );
  };

  if (overview.isLoading) return <><KpiSkeleton count={4} /><TableSkeleton rows={10} cols={8} /></>;
  if (overview.error) return <ErrorCard error={overview.error} />;
  if (!periods.length) return <Empty>No pay periods yet.</Empty>;

  return (
    <>
      <div className="flex flex-wrap items-center gap-2 mb-4">
        <select
          className={inputClass}
          aria-label="Pay period"
          value={selected}
          onChange={(e) => setPayPeriodId(Number(e.target.value))}
        >
          {periods.map((p) => (
            <option key={p.payPeriodId} value={p.payPeriodId}>
              {formatDay(p.startDate)} – {formatDay(p.endDate)} ({p.status})
            </option>
          ))}
        </select>
        <select className={inputClass} aria-label="Status" value={status} onChange={(e) => setStatus(e.target.value)}>
          <option value="">All statuses</option>
          {["Open", "Submitted", "Approved", "Rejected", "Corrected"].map((s) => (
            <option key={s} value={s}>{s}</option>
          ))}
        </select>
        <PeopleWriteButton
          className={`${button} ml-auto`}
          disabled={approveClean.isPending}
          disabledReason={summary && summary.pending === 0 ? "Nothing pending in this period." : null}
          onClick={onApproveClean}
          data-testid="approve-clean"
        >
          <CheckCheck className="w-4 h-4" /> Approve clean
        </PeopleWriteButton>
      </div>

      {summary && (
        <>
          <div className="grid grid-cols-2 lg:grid-cols-4 gap-4 mb-4" data-testid="timecard-summary">
            <Kpi label="Timecards" value={summary.total} />
            <Kpi label="Clean" value={summary.clean} tone="good" />
            <Kpi label="With exceptions" value={summary.exceptions} tone={summary.exceptions ? "bad" : "good"} />
            <Kpi label="Approved / pending" value={`${summary.approved} / ${summary.pending}`} />
          </div>
          <div className="flex flex-wrap gap-1.5 mb-3" role="group" aria-label="Exception filter">
            <button
              type="button"
              className={`${smallButton} ${exception === "" ? "doodle-button-primary" : ""}`}
              aria-pressed={exception === ""}
              onClick={() => setException("")}
            >
              All
            </button>
            {Object.entries(summary.byCode).map(([code, count]) => (
              <button
                key={code}
                type="button"
                className={`${smallButton} ${exception === code ? "doodle-button-primary" : ""}`}
                aria-pressed={exception === code}
                onClick={() => setException(exception === code ? "" : code)}
              >
                {exceptionLabel(code)} <Badge className="border-doodle-accent text-doodle-accent">{count}</Badge>
              </button>
            ))}
          </div>
        </>
      )}

      <div className="doodle-card p-4">
        {timecards.isLoading ? (
          <TableSkeleton rows={10} cols={8} />
        ) : timecards.error ? (
          <ErrorCard error={timecards.error} />
        ) : (
          <TimecardTable timecards={timecards.data?.items ?? []} busy={decide.isPending} onDecide={onDecide} />
        )}
        {timecards.data?.nextCursor && (
          <p className="font-doodle text-xs text-doodle-text/60 mt-2">
            Showing the first {timecards.data.items.length}; filter by status or exception to narrow the list.
          </p>
        )}
      </div>
    </>
  );
};

// ── Time off ─────────────────────────────────────────────────────────────────

const TYPE_STYLES: Record<string, string> = {
  Vacation: "bg-sky-200",
  Sick: "bg-rose-200",
  Unpaid: "bg-stone-200",
};

const overlaps = (r: TimeOffRequest, day: string) => r.startDate.slice(0, 10) <= day && r.endDate.slice(0, 10) >= day;

const TimeOffCalendar = ({ requests, from }: { requests: TimeOffRequest[]; from: string }) => {
  const days = Array.from({ length: 14 }, (_, i) => addDays(from, i));
  const active = requests.filter((r) => r.status !== "Rejected" && r.status !== "Cancelled" && days.some((d) => overlaps(r, d)));
  return (
    <div className="doodle-card p-4 overflow-x-auto mb-4" data-testid="time-off-calendar">
      <table className="w-full font-doodle text-xs border-collapse">
        <thead>
          <tr>
            <th className="text-left py-1 pr-2 min-w-[140px]">Employee</th>
            {days.map((d) => {
              const date = parseDate(d);
              const weekend = date.getDay() === 0 || date.getDay() === 6;
              return (
                <th key={d} className={`px-0.5 text-center ${weekend ? "text-doodle-text/40" : ""}`}>
                  {date.toLocaleDateString("en-US", { weekday: "narrow" })}
                  <br />
                  {date.getDate()}
                </th>
              );
            })}
          </tr>
        </thead>
        <tbody>
          {active.length ? (
            active.map((r) => (
              <tr key={r.requestId} className="border-t border-doodle-text/10">
                <td className="py-1 pr-2">{r.fullName}</td>
                {days.map((d) => (
                  <td key={d} className="px-0.5">
                    {overlaps(r, d) && (
                      <div
                        className={`h-4 ${TYPE_STYLES[r.type] ?? "bg-stone-200"} ${r.status === "Pending" ? "opacity-50 border border-dashed border-doodle-text/50" : ""}`}
                        title={`${r.type} (${r.status})`}
                      />
                    )}
                  </td>
                ))}
              </tr>
            ))
          ) : (
            <tr>
              <td colSpan={days.length + 1}>
                <Empty>Nobody is off in these two weeks.</Empty>
              </td>
            </tr>
          )}
        </tbody>
      </table>
      <div className="flex gap-3 mt-2 font-doodle text-[11px] text-doodle-text/60">
        {Object.entries(TYPE_STYLES).map(([type, cls]) => (
          <span key={type} className="flex items-center gap-1">
            <span className={`w-3 h-3 ${cls}`} /> {type}
          </span>
        ))}
        <span className="flex items-center gap-1">
          <span className="w-3 h-3 border border-dashed border-doodle-text/50" /> Pending
        </span>
      </div>
    </div>
  );
};

const TimeOffTab = () => {
  const [status, setStatus] = React.useState("Pending");
  const [from, setFrom] = React.useState(() => mondayOf(new Date()));
  const to = addDays(from, 13);
  const list = useTimeOff({ status: status || undefined });
  const calendar = useTimeOff({ from, to });
  const decide = useTimeOffDecision();
  const { toast } = useToast();

  const onDecide = (r: TimeOffRequest, decision: "approve" | "reject") =>
    decide.mutate(
      { id: r.requestId, decision },
      {
        onSuccess: () => toast({ title: decision === "approve" ? "Time off approved" : "Time off rejected", description: r.fullName }),
        onError: (e) =>
          toast({
            title: e instanceof PeopleApiError && e.status === 409 ? "Not enough balance" : "Decision failed",
            description: errorText(e),
            variant: "destructive",
          }),
      },
    );

  return (
    <>
      <div className="flex items-center gap-2 mb-2 font-doodle text-sm">
        <button type="button" className={smallButton} onClick={() => setFrom(addDays(from, -14))} aria-label="Previous two weeks">
          ‹
        </button>
        <span>
          {formatDate(from)} – {formatDate(to)}
        </span>
        <button type="button" className={smallButton} onClick={() => setFrom(addDays(from, 14))} aria-label="Next two weeks">
          ›
        </button>
        <button type="button" className={smallButton} onClick={() => setFrom(mondayOf(new Date()))}>
          This week
        </button>
      </div>
      {calendar.isLoading ? (
        <div className="mb-4"><ScheduleSkeleton rows={4} /></div>
      ) : calendar.error ? (
        <ErrorCard error={calendar.error} />
      ) : (
        <TimeOffCalendar requests={calendar.data?.items ?? []} from={from} />
      )}

      <div className="doodle-card p-4">
        <div className="flex items-center justify-between mb-3">
          <h2 className="font-doodle text-xl font-bold">Requests</h2>
          <select className={inputClass} aria-label="Request status" value={status} onChange={(e) => setStatus(e.target.value)}>
            <option value="">All</option>
            {["Pending", "Approved", "Rejected", "Cancelled"].map((s) => (
              <option key={s} value={s}>{s}</option>
            ))}
          </select>
        </div>
        {list.isLoading ? (
          <TableSkeleton rows={6} cols={6} />
        ) : list.error ? (
          <ErrorCard error={list.error} />
        ) : list.data?.items.length ? (
          <div className="overflow-x-auto">
            <table className="w-full font-doodle text-sm" data-testid="time-off-table">
              <thead>
                <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/20">
                  <th className="py-2">Employee</th>
                  <th>Type</th>
                  <th>Dates</th>
                  <th className="text-right">Hours</th>
                  <th className="text-right">Balance after</th>
                  <th>Status</th>
                  <th className="text-right">Actions</th>
                </tr>
              </thead>
              <tbody>
                {list.data.items.map((r) => (
                  <tr key={r.requestId} className="border-b border-doodle-text/10">
                    <td className="py-1.5">
                      <span className="font-bold">{r.fullName}</span>
                      <span className="block text-xs text-doodle-text/60">{r.department}</span>
                    </td>
                    <td>{r.type}</td>
                    <td>
                      {formatDay(r.startDate)} – {formatDay(r.endDate)}
                      {r.rosterConflicts > 0 && (
                        <Badge className="ml-1 border-amber-500 text-amber-700" title="Rostered shifts that would be cancelled">
                          {r.rosterConflicts} rostered
                        </Badge>
                      )}
                    </td>
                    <td className="text-right">{r.hours}</td>
                    <td className={`text-right ${r.balanceAfter != null && r.balanceAfter < 0 ? "text-doodle-accent font-bold" : ""}`}>
                      {r.balanceAfter == null ? "—" : `${r.balanceAfter} h`}
                    </td>
                    <td>
                      <StatusBadge status={r.status} />
                    </td>
                    <td>
                      {r.status === "Pending" && (
                        <div className="flex justify-end gap-1">
                          <PeopleWriteButton
                            className={smallButton}
                            disabled={decide.isPending}
                            onClick={() => onDecide(r, "approve")}
                            aria-label={`Approve time off for ${r.fullName}`}
                          >
                            <Check className="w-3 h-3" /> Approve
                          </PeopleWriteButton>
                          <PeopleWriteButton
                            className={smallButton}
                            disabled={decide.isPending}
                            onClick={() => onDecide(r, "reject")}
                            aria-label={`Reject time off for ${r.fullName}`}
                          >
                            <X className="w-3 h-3" /> Reject
                          </PeopleWriteButton>
                        </div>
                      )}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ) : (
          <Empty>No {status ? status.toLowerCase() : ""} requests.</Empty>
        )}
      </div>
    </>
  );
};

const TABS = ["timecards", "time-off"];

const TimeAttendancePage = () => {
  const [params, setParams] = useSearchParams();
  const tab = TABS.includes(params.get("tab") ?? "") ? (params.get("tab") as string) : "timecards";
  const setTab = (next: string) =>
    setParams(
      (current) => {
        const p = new URLSearchParams(current);
        if (next === "timecards") p.delete("tab");
        else p.set("tab", next);
        return p;
      },
      { replace: true },
    );
  return (
    <PeoplePage
      icon={CalendarClock}
      title="Time & Attendance"
      subtitle={`Timecards and time off. Today is ${formatDate(isoDate(new Date()))}.`}
    >
      <Tabs value={tab} onValueChange={setTab}>
        <TabsList className="mb-4">
          <TabsTrigger value="timecards">Timecards</TabsTrigger>
          <TabsTrigger value="time-off">Time off</TabsTrigger>
        </TabsList>
        <TabsContent value="timecards">
          <TimecardsTab />
        </TabsContent>
        <TabsContent value="time-off">
          <TimeOffTab />
        </TabsContent>
      </Tabs>
    </PeoplePage>
  );
};

export default TimeAttendancePage;
