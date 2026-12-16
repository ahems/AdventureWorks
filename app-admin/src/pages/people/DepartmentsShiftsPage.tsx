import React from "react";
import { ArrowRightLeft, Workflow } from "lucide-react";
import { TableSkeleton } from "@/components/LoadingSkeletons";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Empty, ErrorCard, PeoplePage, PeopleWriteButton, button, inputClass } from "@/components/people/PeopleUi";
import { useToast } from "@/hooks/use-toast";
import { useChangeAssignment, useDepartmentsAndShifts, useEmployees } from "@/hooks/usePeople";
import { errorText, formatTime, isoDate, type DepartmentsAndShifts, type EmployeeSummary } from "@/services/peopleService";

const TransferDialog = ({
  open,
  onOpenChange,
  lookups,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  lookups: DepartmentsAndShifts;
}) => {
  const [search, setSearch] = React.useState("");
  const [employee, setEmployee] = React.useState<EmployeeSummary | null>(null);
  const [departmentId, setDepartmentId] = React.useState<number | "">("");
  const [shiftId, setShiftId] = React.useState<number | "">("");
  const [startDate, setStartDate] = React.useState(isoDate(new Date()));
  const [reason, setReason] = React.useState("");
  const matches = useEmployees({ search: search.trim() || undefined, current: true });
  const change = useChangeAssignment();
  const { toast } = useToast();
  const candidates = search.trim().length >= 2 ? (matches.data?.pages[0]?.items ?? []).slice(0, 8) : [];

  React.useEffect(() => {
    if (!open) {
      setSearch("");
      setEmployee(null);
      setDepartmentId("");
      setShiftId("");
      setReason("");
    }
  }, [open]);

  const unchanged = employee && departmentId === employee.departmentId && shiftId === employee.shiftId;
  const invalid = !employee || departmentId === "" || shiftId === "" || !startDate || !reason.trim() || !!unchanged;

  const submit = () => {
    if (invalid || !employee) return;
    change.mutate(
      { id: employee.businessEntityId, change: { departmentId: Number(departmentId), shiftId: Number(shiftId), startDate, reason: reason.trim() } },
      {
        onSuccess: () => {
          toast({ title: "Transfer recorded", description: `${employee.fullName} moves on ${startDate}.` });
          onOpenChange(false);
        },
        onError: (e) => toast({ title: "Transfer failed", description: errorText(e), variant: "destructive" }),
      },
    );
  };

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle className="font-doodle">Transfer an employee</DialogTitle>
          <DialogDescription className="font-doodle">
            Ends the current department/shift assignment and starts the new one on the chosen date.
          </DialogDescription>
        </DialogHeader>
        <div className="space-y-3 font-doodle text-sm">
          {employee ? (
            <div className="flex items-center justify-between doodle-card p-2">
              <span>
                <strong>{employee.fullName}</strong> · {employee.department} · {employee.shift}
              </span>
              <button type="button" className="underline text-xs" onClick={() => setEmployee(null)}>
                Change
              </button>
            </div>
          ) : (
            <div>
              <input
                className={`${inputClass} w-full`}
                placeholder="Search for an employee (2+ letters)"
                aria-label="Employee"
                value={search}
                onChange={(e) => setSearch(e.target.value)}
              />
              {candidates.length > 0 && (
                <ul className="border-2 border-t-0 border-doodle-text max-h-48 overflow-y-auto">
                  {candidates.map((c) => (
                    <li key={c.businessEntityId}>
                      <button
                        type="button"
                        className="w-full text-left px-2 py-1 hover:bg-doodle-text/5"
                        onClick={() => {
                          setEmployee(c);
                          setDepartmentId(c.departmentId);
                          setShiftId(c.shiftId);
                        }}
                      >
                        {c.fullName} <span className="text-doodle-text/60">· {c.department} · {c.shift}</span>
                      </button>
                    </li>
                  ))}
                </ul>
              )}
            </div>
          )}
          <div className="grid grid-cols-2 gap-2">
            <label className="flex flex-col gap-1">
              Department
              <select className={inputClass} value={departmentId} onChange={(e) => setDepartmentId(e.target.value ? Number(e.target.value) : "")}>
                <option value="">Choose…</option>
                {lookups.departments.map((d) => (
                  <option key={d.departmentId} value={d.departmentId}>{d.name}</option>
                ))}
              </select>
            </label>
            <label className="flex flex-col gap-1">
              Shift
              <select className={inputClass} value={shiftId} onChange={(e) => setShiftId(e.target.value ? Number(e.target.value) : "")}>
                <option value="">Choose…</option>
                {lookups.shifts.map((s) => (
                  <option key={s.shiftId} value={s.shiftId}>{s.name}</option>
                ))}
              </select>
            </label>
          </div>
          <label className="flex flex-col gap-1">
            Start date
            <input type="date" className={inputClass} value={startDate} onChange={(e) => setStartDate(e.target.value)} />
          </label>
          <label className="flex flex-col gap-1">
            Reason
            <input className={inputClass} value={reason} onChange={(e) => setReason(e.target.value)} placeholder="e.g. Cover Frame Welding on nights" />
          </label>
          {unchanged && <p className="text-xs text-doodle-accent">Choose a different department or shift.</p>}
        </div>
        <DialogFooter>
          <button type="button" className={button} onClick={() => onOpenChange(false)}>
            Cancel
          </button>
          <PeopleWriteButton className={`${button} doodle-button-primary`} disabled={invalid || change.isPending} onClick={submit}>
            {change.isPending ? "Saving…" : "Transfer"}
          </PeopleWriteButton>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
};

const DepartmentsShiftsPage = () => {
  const lookups = useDepartmentsAndShifts();
  const [transferOpen, setTransferOpen] = React.useState(false);
  const data = lookups.data;
  const shifts = data?.shifts ?? [];
  const groups = React.useMemo(() => {
    const map = new Map<string, NonNullable<typeof data>["departments"]>();
    for (const d of data?.departments ?? []) {
      map.set(d.groupName, [...(map.get(d.groupName) ?? []), d]);
    }
    return [...map.entries()];
  }, [data]);
  const shiftTotal = (shiftId: number) =>
    (data?.departments ?? []).reduce((sum, d) => sum + (d.shifts.find((s) => s.shiftId === shiftId)?.headcount ?? 0), 0);

  return (
    <PeoplePage
      icon={Workflow}
      title="Departments & Shifts"
      subtitle="Current headcount by department and shift. Transfers end one assignment and start the next."
      actions={
        <PeopleWriteButton className={button} disabled={!data} onClick={() => setTransferOpen(true)}>
          <ArrowRightLeft className="w-4 h-4" /> Transfer
        </PeopleWriteButton>
      }
    >
      {lookups.isLoading ? (
        <>
          <TableSkeleton rows={3} cols={3} />
          <div className="mt-6"><TableSkeleton rows={12} cols={5} /></div>
        </>
      ) : lookups.error ? (
        <ErrorCard error={lookups.error} />
      ) : data ? (
        <>
          <div className="grid sm:grid-cols-3 gap-4 mb-6" data-testid="shift-times">
            {shifts.map((s) => (
              <div key={s.shiftId} className="doodle-card p-4">
                <p className="font-doodle font-bold">{s.name}</p>
                <p className="font-doodle text-sm text-doodle-text/60">
                  {formatTime(s.startTime)} – {formatTime(s.endTime)}
                </p>
                <p className="font-doodle text-2xl font-bold mt-1">{shiftTotal(s.shiftId)}</p>
                <p className="font-doodle text-xs text-doodle-text/60">employees</p>
              </div>
            ))}
          </div>
          <div className="doodle-card p-4 overflow-x-auto">
            {groups.length ? (
              <table className="w-full font-doodle text-sm" data-testid="headcount-matrix">
                <thead>
                  <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/20">
                    <th className="py-2">Department</th>
                    {shifts.map((s) => (
                      <th key={s.shiftId} className="text-right">{s.name}</th>
                    ))}
                    <th className="text-right">Total</th>
                  </tr>
                </thead>
                <tbody>
                  {groups.map(([group, departments]) => (
                    <React.Fragment key={group}>
                      <tr>
                        <td colSpan={shifts.length + 2} className="pt-3 pb-1 text-xs uppercase tracking-wide text-doodle-text/50">
                          {group}
                        </td>
                      </tr>
                      {departments.map((d) => {
                        const total = d.shifts.reduce((sum, s) => sum + s.headcount, 0);
                        return (
                          <tr key={d.departmentId} className="border-b border-doodle-text/10">
                            <td className="py-1.5">{d.name}</td>
                            {shifts.map((s) => {
                              const n = d.shifts.find((x) => x.shiftId === s.shiftId)?.headcount ?? 0;
                              return (
                                <td key={s.shiftId} className={`text-right ${n ? "" : "text-doodle-text/30"}`}>
                                  {n || "—"}
                                </td>
                              );
                            })}
                            <td className="text-right font-bold">{total}</td>
                          </tr>
                        );
                      })}
                    </React.Fragment>
                  ))}
                </tbody>
              </table>
            ) : (
              <Empty>No departments.</Empty>
            )}
          </div>
          <TransferDialog open={transferOpen} onOpenChange={setTransferOpen} lookups={data} />
        </>
      ) : null}
    </PeoplePage>
  );
};

export default DepartmentsShiftsPage;
