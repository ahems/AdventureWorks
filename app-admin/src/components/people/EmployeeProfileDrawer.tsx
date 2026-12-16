import React from "react";
import { CalendarDays, GraduationCap, History, Lock, Wallet } from "lucide-react";
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from "@/components/ui/sheet";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { DetailPageSkeleton, TableSkeleton } from "@/components/LoadingSkeletons";
import { useCan } from "@/hooks/useCan";
import { useEmployee, usePayHistory } from "@/hooks/usePeople";
import { Scopes } from "@/lib/permissions";
import {
  formatDate,
  formatDay,
  formatRate,
  formatTime,
  payFrequencyLabel,
  type EmployeeProfile,
} from "@/services/peopleService";
import { Badge, Empty, ErrorCard, StatusBadge } from "./PeopleUi";
import { exceptionLabel } from "@/lib/people";

const Section = ({ icon: Icon, title, children }: { icon: typeof History; title: string; children: React.ReactNode }) => (
  <div className="mb-4">
    <h3 className="font-doodle font-bold text-doodle-text flex items-center gap-1.5 mb-1.5">
      <Icon className="w-4 h-4" /> {title}
    </h3>
    {children}
  </div>
);

const QUALIFICATION_LEVELS: Record<number, string> = { 1: "Trainee", 2: "Qualified", 3: "Expert" };

const OverviewTab = ({ profile }: { profile: EmployeeProfile }) => (
  <>
    <div className="grid grid-cols-2 gap-3 mb-4">
      <div className="doodle-card p-3">
        <p className="font-doodle text-xs text-doodle-text/60">Vacation balance</p>
        <p className="font-doodle text-xl font-bold" data-testid="vacation-balance">{profile.vacationHours} h</p>
      </div>
      <div className="doodle-card p-3">
        <p className="font-doodle text-xs text-doodle-text/60">Sick leave balance</p>
        <p className="font-doodle text-xl font-bold">{profile.sickLeaveHours} h</p>
      </div>
    </div>

    <Section icon={History} title="Department & shift history">
      {profile.history.length ? (
        <ol className="border-l-2 border-doodle-text/30 ml-2 space-y-2">
          {profile.history.map((h, i) => (
            <li key={`${h.departmentId}-${h.startDate}-${i}`} className="pl-3 relative">
              <span className="absolute -left-[7px] top-1.5 w-3 h-3 rounded-full bg-doodle-blue" />
              <p className="font-doodle text-sm font-bold">{h.department} · {h.shift}</p>
              <p className="font-doodle text-xs text-doodle-text/60">
                {formatDate(h.startDate)} – {h.endDate ? formatDate(h.endDate) : "present"}
              </p>
            </li>
          ))}
        </ol>
      ) : (
        <Empty>No history.</Empty>
      )}
    </Section>

    <Section icon={GraduationCap} title="Qualifications">
      {profile.qualifications.length ? (
        <div className="flex flex-wrap gap-1.5">
          {profile.qualifications.map((q) => (
            <Badge key={q.locationId} className="border-doodle-blue text-doodle-blue">
              {q.locationName} · {QUALIFICATION_LEVELS[q.level] ?? `Level ${q.level}`}
            </Badge>
          ))}
        </div>
      ) : (
        <Empty>No work-centre qualifications.</Empty>
      )}
    </Section>

    <Section icon={CalendarDays} title="Upcoming roster (14 days)">
      {profile.upcomingRoster.length ? (
        <ul className="space-y-1">
          {profile.upcomingRoster.map((r) => (
            <li key={r.rosterId} className="flex items-center gap-2 font-doodle text-sm">
              <span className="w-16">{formatDay(r.workDate)}</span>
              <span className="flex-1">{r.shift} · {r.locationName ?? r.department}</span>
              <StatusBadge status={r.status} />
              {r.source === "AI" && <Badge className="border-purple-500 text-purple-700">AI</Badge>}
            </li>
          ))}
        </ul>
      ) : (
        <Empty>Not rostered in the next 14 days.</Empty>
      )}
    </Section>

    <Section icon={CalendarDays} title="Recent timecards">
      {profile.recentTimecards.length ? (
        <table className="w-full font-doodle text-xs">
          <thead>
            <tr className="text-left text-doodle-text/60">
              <th className="py-1">Date</th>
              <th>In</th>
              <th>Out</th>
              <th>Hours</th>
              <th>Status</th>
            </tr>
          </thead>
          <tbody>
            {profile.recentTimecards.map((t) => (
              <tr key={t.timecardId} className="border-t border-doodle-text/10">
                <td className="py-1">{formatDay(t.workDate)}</td>
                <td>{formatTime(t.clockIn)}</td>
                <td>{formatTime(t.clockOut)}</td>
                <td>
                  {t.regularHours + t.overtimeHours}
                  {t.exceptions.length > 0 && (
                    <span className="text-doodle-accent ml-1" title={t.exceptions.map(exceptionLabel).join(", ")}>
                      ⚠
                    </span>
                  )}
                </td>
                <td><StatusBadge status={t.status} /></td>
              </tr>
            ))}
          </tbody>
        </table>
      ) : (
        <Empty>No recent timecards.</Empty>
      )}
    </Section>

    {profile.sensitive && (
      <div className="doodle-card p-3 border-amber-500 bg-amber-50" data-testid="sensitive-card">
        <h3 className="font-doodle font-bold flex items-center gap-1.5 mb-1">
          <Lock className="w-4 h-4" /> Sensitive (HR only)
        </h3>
        <dl className="grid grid-cols-2 gap-x-3 gap-y-0.5 font-doodle text-sm">
          <dt className="text-doodle-text/60">National ID</dt>
          <dd>{profile.sensitive.nationalIdMasked}</dd>
          <dt className="text-doodle-text/60">Birth date</dt>
          <dd>{formatDate(profile.sensitive.birthDate)}</dd>
          <dt className="text-doodle-text/60">Marital status</dt>
          <dd>{profile.sensitive.maritalStatus}</dd>
          <dt className="text-doodle-text/60">Gender</dt>
          <dd>{profile.sensitive.gender}</dd>
        </dl>
        <p className="font-doodle text-[11px] text-doodle-text/50 mt-1">
          Never used in pay equity, rostering or AI decisions.
        </p>
      </div>
    )}
  </>
);

const PayTab = ({ profile }: { profile: EmployeeProfile }) => {
  const history = usePayHistory(profile.businessEntityId);
  return (
    <>
      {profile.pay && (
        <div className="doodle-card p-3 mb-3">
          <p className="font-doodle text-xs text-doodle-text/60">Current rate</p>
          <p className="font-doodle text-xl font-bold">{formatRate(profile.pay.currentRate)} / h</p>
          <p className="font-doodle text-xs text-doodle-text/60">
            Paid {payFrequencyLabel(profile.pay.payFrequency).toLowerCase()} · since {formatDate(profile.pay.rateChangeDate)}
          </p>
        </div>
      )}
      {history.isLoading ? (
        <TableSkeleton rows={4} cols={3} />
      ) : history.error ? (
        <ErrorCard error={history.error} />
      ) : history.data?.items.length ? (
        <table className="w-full font-doodle text-sm">
          <thead>
            <tr className="text-left text-doodle-text/60">
              <th className="py-1">Effective</th>
              <th>Rate</th>
              <th>Frequency</th>
            </tr>
          </thead>
          <tbody>
            {history.data.items.map((h) => (
              <tr key={h.rateChangeDate} className="border-t border-doodle-text/10">
                <td className="py-1">{formatDate(h.rateChangeDate)}</td>
                <td>{formatRate(h.rate)}</td>
                <td>{payFrequencyLabel(h.payFrequency)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      ) : (
        <Empty>No pay history.</Empty>
      )}
    </>
  );
};

/** Side drawer with an employee's profile; the Pay tab needs people.pay.read. */
export const EmployeeProfileDrawer = ({ employeeId, onClose }: { employeeId: number | null; onClose: () => void }) => {
  const canPay = useCan(Scopes.PeoplePayRead);
  const profile = useEmployee(employeeId);
  const p = profile.data;

  return (
    <Sheet open={employeeId != null} onOpenChange={(open) => !open && onClose()}>
      <SheetContent className="w-full sm:max-w-xl overflow-y-auto" data-testid="employee-drawer">
        {profile.isLoading ? (
          <DetailPageSkeleton />
        ) : profile.error ? (
          <ErrorCard error={profile.error} />
        ) : p ? (
          <>
            <SheetHeader className="mb-3">
              <SheetTitle className="font-doodle text-2xl">{p.fullName}</SheetTitle>
              <SheetDescription className="font-doodle">
                {p.jobTitle} · {p.department} · {p.shift} shift
              </SheetDescription>
              <div className="flex flex-wrap gap-1.5 font-doodle text-xs">
                <Badge className="border-doodle-text/40">{p.salaried ? "Salaried" : "Hourly"}</Badge>
                <Badge className="border-doodle-text/40">Hired {formatDate(p.hireDate)}</Badge>
                {p.managerName && <Badge className="border-doodle-text/40">Reports to {p.managerName}</Badge>}
                {p.directReports > 0 && <Badge className="border-doodle-blue text-doodle-blue">{p.directReports} direct reports</Badge>}
                {!p.current && <Badge className="border-doodle-accent text-doodle-accent">Former employee</Badge>}
              </div>
            </SheetHeader>
            <Tabs defaultValue="profile">
              <TabsList className="mb-3">
                <TabsTrigger value="profile">Profile</TabsTrigger>
                {canPay && (
                  <TabsTrigger value="pay" data-testid="employee-pay-tab">
                    <Wallet className="w-3.5 h-3.5 mr-1" /> Pay
                  </TabsTrigger>
                )}
              </TabsList>
              <TabsContent value="profile">
                <OverviewTab profile={p} />
              </TabsContent>
              {canPay && (
                <TabsContent value="pay">
                  <PayTab profile={p} />
                </TabsContent>
              )}
            </Tabs>
          </>
        ) : null}
      </SheetContent>
    </Sheet>
  );
};
