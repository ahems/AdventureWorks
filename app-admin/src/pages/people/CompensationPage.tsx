import React from "react";
import { Bar, BarChart, CartesianGrid, Legend, ResponsiveContainer, Tooltip as ChartTooltip, XAxis, YAxis } from "recharts";
import { CheckCircle2, Eye, HandCoins, Info, Plus } from "lucide-react";
import { ChartSkeleton, TableSkeleton } from "@/components/LoadingSkeletons";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { Empty, ErrorCard, PeoplePage, StatusBadge, button, inputClass, smallButton } from "@/components/people/PeopleUi";
import { useCan } from "@/hooks/useCan";
import { useToast } from "@/hooks/use-toast";
import {
  useApprovePayrollRun,
  useCompensation,
  useCreatePayrollRun,
  usePayrollRun,
  usePayrollRuns,
  usePeopleOverview,
} from "@/hooks/usePeople";
import { payPeriodOptions } from "@/lib/people";
import { Scopes } from "@/lib/permissions";
import {
  errorText,
  formatDate,
  formatDay,
  formatRate,
  formatUsd,
  payFrequencyLabel,
  type CompensationSummary,
  type PayrollRun,
} from "@/services/peopleService";

const BLUE = "hsl(var(--doodle-blue))";
const GREEN = "hsl(var(--doodle-green))";

/** "—" with a tooltip explaining small-group suppression. */
const Suppressed = () => (
  <Tooltip>
    <TooltipTrigger asChild>
      <span tabIndex={0} className="cursor-help text-doodle-text/50" data-testid="suppressed">
        —
      </span>
    </TooltipTrigger>
    <TooltipContent className="text-xs">Fewer than 5 employees</TooltipContent>
  </Tooltip>
);

const Card = ({ title, children, testId }: { title: string; children: React.ReactNode; testId?: string }) => (
  <div className="doodle-card p-4" data-testid={testId}>
    <h2 className="font-doodle text-xl font-bold mb-3">{title}</h2>
    {children}
  </div>
);

const th = "text-left text-doodle-text/60 border-b-2 border-doodle-text/20";

const PayBands = ({ data }: { data: CompensationSummary }) => {
  const chart = data.bands.filter((b) => !b.suppressed && b.median != null).slice(0, 15);
  return (
    <Card title="Pay bands by job title" testId="pay-bands">
      {chart.length > 0 && (
        <div className="h-64 mb-3">
          <ResponsiveContainer width="100%" height="100%">
            <BarChart data={chart} layout="vertical" margin={{ left: 40 }}>
              <CartesianGrid strokeDasharray="3 3" />
              <XAxis type="number" tickFormatter={(v) => `$${v}`} />
              <YAxis type="category" dataKey="jobTitle" width={160} tick={{ fontSize: 11 }} />
              <ChartTooltip formatter={(v: number) => formatRate(v)} />
              <Bar dataKey="median" name="Median hourly rate" fill={BLUE} />
            </BarChart>
          </ResponsiveContainer>
        </div>
      )}
      <div className="overflow-x-auto max-h-96">
        <table className="w-full font-doodle text-sm">
          <thead>
            <tr className={th}>
              <th className="py-2">Job title</th>
              <th className="text-right">Employees</th>
              <th className="text-right">Min</th>
              <th className="text-right">Median</th>
              <th className="text-right">Max</th>
              <th>Paid</th>
            </tr>
          </thead>
          <tbody>
            {data.bands.map((b) => {
              const hidden = b.suppressed || b.median == null;
              return (
                <tr key={b.jobTitle} className="border-b border-doodle-text/10">
                  <td className="py-1">{b.jobTitle}</td>
                  <td className="text-right">{b.count}</td>
                  <td className="text-right">{hidden ? <Suppressed /> : formatRate(b.min)}</td>
                  <td className="text-right">{hidden ? <Suppressed /> : formatRate(b.median)}</td>
                  <td className="text-right">{hidden ? <Suppressed /> : formatRate(b.max)}</td>
                  <td>{payFrequencyLabel(b.payFrequency)}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
    </Card>
  );
};

const DepartmentMix = ({ data }: { data: CompensationSummary }) => (
  <Card title="Department pay mix">
    {data.departments.length ? (
      <>
        <div className="h-56 mb-3">
          <ResponsiveContainer width="100%" height="100%">
            <BarChart data={data.departments}>
              <CartesianGrid strokeDasharray="3 3" />
              <XAxis dataKey="department" tick={{ fontSize: 10 }} interval={0} angle={-30} textAnchor="end" height={70} />
              <YAxis allowDecimals={false} />
              <ChartTooltip />
              <Legend />
              <Bar dataKey="hourly" name="Hourly" stackId="a" fill={BLUE} />
              <Bar dataKey="salaried" name="Salaried" stackId="a" fill={GREEN} />
            </BarChart>
          </ResponsiveContainer>
        </div>
        <table className="w-full font-doodle text-sm">
          <thead>
            <tr className={th}>
              <th className="py-2">Department</th>
              <th className="text-right">Headcount</th>
              <th className="text-right">Annualised pay</th>
            </tr>
          </thead>
          <tbody>
            {data.departments.map((d) => (
              <tr key={d.department} className="border-b border-doodle-text/10">
                <td className="py-1">{d.department}</td>
                <td className="text-right">{d.headcount}</td>
                <td className="text-right">{formatUsd(d.annualisedPay)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </>
    ) : (
      <Empty>No departments.</Empty>
    )}
  </Card>
);

const RecentChanges = ({ data }: { data: CompensationSummary }) => (
  <Card title="Recent pay changes">
    {data.recentChanges.length ? (
      <table className="w-full font-doodle text-sm">
        <thead>
          <tr className={th}>
            <th className="py-2">Employee</th>
            <th>Effective</th>
            <th className="text-right">From</th>
            <th className="text-right">To</th>
          </tr>
        </thead>
        <tbody>
          {data.recentChanges.map((c) => (
            <tr key={`${c.businessEntityId}-${c.rateChangeDate}`} className="border-b border-doodle-text/10">
              <td className="py-1">{c.fullName}</td>
              <td>{formatDate(c.rateChangeDate)}</td>
              <td className="text-right">{formatRate(c.previousRate)}</td>
              <td className="text-right font-bold">{formatRate(c.rate)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    ) : (
      <Empty>No recent changes.</Empty>
    )}
  </Card>
);

const DIMENSION_LABELS: Record<string, string> = { department: "Department", shift: "Shift", tenure: "Tenure" };

const Equity = ({ data }: { data: CompensationSummary }) => {
  const dimensions = ["department", "shift", "tenure"] as const;
  return (
    <Card title="Pay equity" testId="pay-equity">
      <p className="font-doodle text-xs text-doodle-text/60 mb-2 flex items-center gap-1">
        <Info className="w-3 h-3" /> Median hourly rate by department, shift and tenure only. Groups under 5 are suppressed.
      </p>
      <div className="grid md:grid-cols-3 gap-4">
        {dimensions.map((dim) => {
          const rows = data.equity.filter((e) => e.dimension === dim);
          return (
            <div key={dim}>
              <h3 className="font-doodle font-bold text-sm mb-1">{DIMENSION_LABELS[dim]}</h3>
              {rows.length ? (
                <table className="w-full font-doodle text-xs">
                  <tbody>
                    {rows.map((r) => (
                      <tr key={r.group} className="border-b border-doodle-text/10">
                        <td className="py-0.5">{r.group}</td>
                        <td className="text-right text-doodle-text/60">{r.count}</td>
                        <td className="text-right">{r.suppressed || r.medianRate == null ? <Suppressed /> : formatRate(r.medianRate)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              ) : (
                <Empty>—</Empty>
              )}
            </div>
          );
        })}
      </div>
    </Card>
  );
};

const Reconciliation = ({ data }: { data: CompensationSummary }) => (
  <Card title="Payroll reconciliation" testId="payroll-reconciliation">
    <p className="font-doodle text-xs text-doodle-text/60 mb-2">
      Pay earned per period (approved timecards and salaries) against what has been posted to the Finance ledger.
    </p>
    {data.reconciliation.length ? (
      <div className="overflow-x-auto">
        <table className="w-full font-doodle text-sm">
          <thead>
            <tr className={th}>
              <th className="py-2">Pay period</th>
              <th className="text-right">Timecard pay</th>
              <th className="text-right">Salaried pay</th>
              <th className="text-right">Posted by operations</th>
              <th className="text-right">Posted by payroll runs</th>
              <th className="text-right">Gap</th>
            </tr>
          </thead>
          <tbody>
            {data.reconciliation.map((r) => (
              <tr key={r.payPeriodId} className="border-b border-doodle-text/10">
                <td className="py-1">{formatDay(r.startDate)} – {formatDay(r.endDate)}</td>
                <td className="text-right">{formatUsd(r.timecardPay)}</td>
                <td className="text-right">{formatUsd(r.salariedPay)}</td>
                <td className="text-right">{formatUsd(r.operationPosted)}</td>
                <td className="text-right">{formatUsd(r.payrollRunPosted)}</td>
                <td className={`text-right font-bold ${Math.abs(r.gap) >= 1 ? "text-doodle-accent" : "text-doodle-green"}`}>
                  {formatUsd(r.gap)}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    ) : (
      <Empty>No pay periods to reconcile yet.</Empty>
    )}
  </Card>
);

const PayrollRunDialog = ({ runId, onClose }: { runId: number | null; onClose: () => void }) => {
  const run = usePayrollRun(runId);
  return (
    <Dialog open={runId != null} onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="max-w-4xl max-h-[85vh] overflow-y-auto">
        <DialogHeader>
          <DialogTitle className="font-doodle">Payroll run {runId}</DialogTitle>
          <DialogDescription className="font-doodle">
            {run.data
              ? `${formatDay(run.data.startDate)} – ${formatDay(run.data.endDate)} · ${run.data.status} · ${formatUsd(run.data.totalAmount)} to post`
              : "Loading…"}
          </DialogDescription>
        </DialogHeader>
        {run.isLoading ? (
          <TableSkeleton rows={8} cols={6} />
        ) : run.error ? (
          <ErrorCard error={run.error} />
        ) : run.data?.lines.length ? (
          <table className="w-full font-doodle text-xs">
            <thead>
              <tr className={th}>
                <th className="py-1">Employee</th>
                <th>Department</th>
                <th className="text-right">Salaried</th>
                <th className="text-right">Hours</th>
                <th className="text-right">Ops posted</th>
                <th className="text-right">Indirect</th>
                <th className="text-right">OT premium</th>
                <th className="text-right">Paid leave</th>
                <th className="text-right">To post</th>
              </tr>
            </thead>
            <tbody>
              {run.data.lines.map((l) => (
                <tr key={l.businessEntityId} className="border-b border-doodle-text/10">
                  <td className="py-0.5">{l.fullName}</td>
                  <td>{l.department}</td>
                  <td className="text-right">{formatUsd(l.salariedAmount)}</td>
                  <td className="text-right">{l.timecardHours}</td>
                  <td className="text-right">{formatUsd(l.operationPostedAmount)}</td>
                  <td className="text-right">{formatUsd(l.indirectAmount)}</td>
                  <td className="text-right">{formatUsd(l.overtimePremium)}</td>
                  <td className="text-right">{formatUsd(l.paidLeaveAmount)}</td>
                  <td className="text-right font-bold">{formatUsd(l.amountToPost)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        ) : (
          <Empty>No lines.</Empty>
        )}
      </DialogContent>
    </Dialog>
  );
};

/**
 * Payroll runs. Creating and approving runs needs people.pay.write; without it (Ken) the
 * controls are not rendered at all, so the panel is read-only.
 */
export const PayrollRunsPanel = ({
  runs,
  periods,
  onView,
}: {
  runs: PayrollRun[];
  periods: { payPeriodId: number; startDate: string; endDate: string }[];
  onView: (id: number) => void;
}) => {
  const canPost = useCan(Scopes.PeoplePayWrite);
  const create = useCreatePayrollRun();
  const approve = useApprovePayrollRun();
  const { toast } = useToast();
  const [period, setPeriod] = React.useState<number | "">("");
  const selected = period === "" ? periods[0]?.payPeriodId : period;

  const onCreate = () =>
    selected != null &&
    create.mutate(selected, {
      onSuccess: (r) => {
        toast({ title: "Draft payroll run created", description: r ? `${formatUsd(r.totalAmount)} to post.` : undefined });
        if (r) onView(r.payrollRunId);
      },
      onError: (e) => toast({ title: "Could not create the run", description: errorText(e), variant: "destructive" }),
    });

  const onApprove = (run: PayrollRun) =>
    approve.mutate(run.payrollRunId, {
      onSuccess: () => toast({ title: "Payroll posted", description: `${formatUsd(run.totalAmount)} posted to the Finance ledger.` }),
      onError: (e) => toast({ title: "Approval failed", description: errorText(e), variant: "destructive" }),
    });

  return (
    <Card title="Payroll runs" testId="payroll-runs">
      {canPost && periods.length > 0 && (
        <div className="flex flex-wrap items-center gap-2 mb-3">
          <select className={inputClass} aria-label="Pay period for new run" value={selected} onChange={(e) => setPeriod(Number(e.target.value))}>
            {periods.map((p) => (
              <option key={p.payPeriodId} value={p.payPeriodId}>
                {formatDay(p.startDate)} – {formatDay(p.endDate)}
              </option>
            ))}
          </select>
          <button type="button" className={button} disabled={create.isPending} onClick={onCreate}>
            <Plus className="w-4 h-4" /> Create run
          </button>
        </div>
      )}
      {runs.length ? (
        <table className="w-full font-doodle text-sm">
          <thead>
            <tr className={th}>
              <th className="py-2">Run</th>
              <th>Pay period</th>
              <th>Status</th>
              <th className="text-right">Lines</th>
              <th className="text-right">Total</th>
              <th>Approved by</th>
              <th className="text-right">Actions</th>
            </tr>
          </thead>
          <tbody>
            {runs.map((r) => (
              <tr key={r.payrollRunId} className="border-b border-doodle-text/10" data-testid={`payroll-run-${r.payrollRunId}`}>
                <td className="py-1">#{r.payrollRunId}</td>
                <td>{formatDay(r.startDate)} – {formatDay(r.endDate)}</td>
                <td><StatusBadge status={r.status} /></td>
                <td className="text-right">{r.lines}</td>
                <td className="text-right">{formatUsd(r.totalAmount)}</td>
                <td>{r.approvedBy ?? "—"}</td>
                <td>
                  <div className="flex justify-end gap-1">
                    <button type="button" className={smallButton} onClick={() => onView(r.payrollRunId)}>
                      <Eye className="w-3 h-3" /> Lines
                    </button>
                    {canPost && r.status === "Draft" && (
                      <button
                        type="button"
                        className={`${smallButton} doodle-button-primary`}
                        disabled={approve.isPending}
                        onClick={() => onApprove(r)}
                      >
                        <CheckCircle2 className="w-3 h-3" /> Approve &amp; post
                      </button>
                    )}
                  </div>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      ) : (
        <Empty>No payroll runs yet.</Empty>
      )}
      {!canPost && (
        <p className="font-doodle text-[11px] text-doodle-text/50 mt-2">Read-only: approving payroll requires HR pay approval.</p>
      )}
    </Card>
  );
};

const CompensationPage = () => {
  const summary = useCompensation();
  const runs = usePayrollRuns();
  const overview = usePeopleOverview();
  const [viewRun, setViewRun] = React.useState<number | null>(null);
  const periods = payPeriodOptions(overview.data);

  return (
    <PeoplePage icon={HandCoins} title="Compensation" subtitle="Pay bands, pay equity and payroll. Individual pay stays in the employee profile.">
      {summary.isLoading ? (
        <div className="grid lg:grid-cols-2 gap-6">
          <ChartSkeleton />
          <ChartSkeleton />
          <TableSkeleton rows={6} cols={5} />
          <TableSkeleton rows={6} cols={4} />
        </div>
      ) : summary.error ? (
        <ErrorCard error={summary.error} />
      ) : summary.data ? (
        <div className="space-y-6">
          <div className="grid lg:grid-cols-2 gap-6">
            <PayBands data={summary.data} />
            <DepartmentMix data={summary.data} />
          </div>
          <Equity data={summary.data} />
          <div className="grid lg:grid-cols-2 gap-6">
            <Reconciliation data={summary.data} />
            <RecentChanges data={summary.data} />
          </div>
        </div>
      ) : null}

      <div className="mt-6">
        {runs.isLoading ? (
          <TableSkeleton rows={4} cols={6} />
        ) : runs.error ? (
          <ErrorCard error={runs.error} />
        ) : (
          <PayrollRunsPanel runs={runs.data?.items ?? []} periods={periods} onView={setViewRun} />
        )}
      </div>
      <PayrollRunDialog runId={viewRun} onClose={() => setViewRun(null)} />
    </PeoplePage>
  );
};

export default CompensationPage;
