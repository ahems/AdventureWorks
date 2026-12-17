import React from "react";
import { useSearchParams } from "react-router-dom";
import { ContactRound, Search } from "lucide-react";
import { KpiSkeleton, TableSkeleton } from "@/components/LoadingSkeletons";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { EmployeeProfileDrawer } from "@/components/people/EmployeeProfileDrawer";
import { Badge, Empty, ErrorCard, Kpi, PeoplePage, inputClass, smallButton } from "@/components/people/PeopleUi";
import { useDepartmentsAndShifts, useEmployees, usePeopleOverview } from "@/hooks/usePeople";
import { formatDate, formatDay, type EmployeeFilter } from "@/services/peopleService";
import { OrgChartTab } from "./OrgChartTab";

const useDebounced = <T,>(value: T, ms = 300) => {
  const [debounced, setDebounced] = React.useState(value);
  React.useEffect(() => {
    const t = setTimeout(() => setDebounced(value), ms);
    return () => clearTimeout(t);
  }, [value, ms]);
  return debounced;
};

const OverviewKpis = () => {
  const overview = usePeopleOverview();
  if (overview.isLoading) return <KpiSkeleton count={5} />;
  if (overview.error) return <div className="mb-6"><ErrorCard error={overview.error} /></div>;
  const o = overview.data;
  if (!o) return null;
  return (
    <div className="grid grid-cols-2 lg:grid-cols-5 gap-4 mb-6" data-testid="people-kpis">
      <Kpi label="Headcount" value={o.headcount.toLocaleString()} hint={`${o.hourly} hourly · ${o.salaried} salaried`} />
      <Kpi label="Departments" value={o.departments.length} />
      <Kpi label="Open timecard exceptions" value={o.openExceptions} tone={o.openExceptions ? "bad" : "good"} />
      <Kpi label="Pending time off" value={o.pendingTimeOff} />
      <Kpi
        label="Uncovered shifts (7 days)"
        value={o.uncoveredShiftsNext7}
        tone={o.uncoveredShiftsNext7 ? "bad" : "good"}
        hint={o.currentPayPeriod ? `Pay period ${formatDay(o.currentPayPeriod.startDate)} – ${formatDay(o.currentPayPeriod.endDate)}` : undefined}
      />
    </div>
  );
};

const Directory = ({ onOpen }: { onOpen: (id: number) => void }) => {
  const [search, setSearch] = React.useState("");
  const [departmentId, setDepartmentId] = React.useState<number | undefined>();
  const [shiftId, setShiftId] = React.useState<number | undefined>();
  const [type, setType] = React.useState<EmployeeFilter["type"]>();
  const [includeFormer, setIncludeFormer] = React.useState(false);
  const debouncedSearch = useDebounced(search.trim());
  const filter: EmployeeFilter = {
    search: debouncedSearch || undefined,
    departmentId,
    shiftId,
    type,
    current: includeFormer ? undefined : true,
  };
  const lookups = useDepartmentsAndShifts();
  const employees = useEmployees(filter);
  const rows = employees.data?.pages.flatMap((p) => p.items) ?? [];

  return (
    <div className="doodle-card p-4">
      <div className="flex flex-wrap gap-2 mb-3 items-center">
        <label className="relative flex-1 min-w-[200px]">
          <Search className="w-4 h-4 absolute left-2 top-2.5 text-doodle-text/50" />
          <input
            className={`${inputClass} w-full pl-8`}
            placeholder="Search name, title or email"
            aria-label="Search employees"
            value={search}
            onChange={(e) => setSearch(e.target.value)}
          />
        </label>
        <select
          className={inputClass}
          aria-label="Department"
          value={departmentId ?? ""}
          onChange={(e) => setDepartmentId(e.target.value ? Number(e.target.value) : undefined)}
        >
          <option value="">All departments</option>
          {lookups.data?.departments.map((d) => (
            <option key={d.departmentId} value={d.departmentId}>{d.name}</option>
          ))}
        </select>
        <select
          className={inputClass}
          aria-label="Shift"
          value={shiftId ?? ""}
          onChange={(e) => setShiftId(e.target.value ? Number(e.target.value) : undefined)}
        >
          <option value="">All shifts</option>
          {lookups.data?.shifts.map((s) => (
            <option key={s.shiftId} value={s.shiftId}>{s.name}</option>
          ))}
        </select>
        <select
          className={inputClass}
          aria-label="Pay type"
          value={type ?? ""}
          onChange={(e) => setType((e.target.value || undefined) as EmployeeFilter["type"])}
        >
          <option value="">Hourly & salaried</option>
          <option value="hourly">Hourly</option>
          <option value="salaried">Salaried</option>
        </select>
        <label className="font-doodle text-sm flex items-center gap-1">
          <input type="checkbox" checked={includeFormer} onChange={(e) => setIncludeFormer(e.target.checked)} />
          Include former
        </label>
      </div>
      {employees.isLoading ? (
        <TableSkeleton rows={10} cols={6} />
      ) : employees.error ? (
        <ErrorCard error={employees.error} />
      ) : rows.length ? (
        <>
          <div className="overflow-x-auto">
            <table className="w-full font-doodle text-sm" data-testid="employee-directory">
              <thead>
                <tr className="text-left text-doodle-text/60 border-b-2 border-doodle-text/20">
                  <th className="py-2">Name</th>
                  <th>Job title</th>
                  <th>Department</th>
                  <th>Shift</th>
                  <th>Type</th>
                  <th>Hired</th>
                </tr>
              </thead>
              <tbody>
                {rows.map((e) => (
                  <tr
                    key={e.businessEntityId}
                    className="border-b border-doodle-text/10 hover:bg-doodle-text/5 cursor-pointer"
                    onClick={() => onOpen(e.businessEntityId)}
                  >
                    <td className="py-1.5">
                      <button type="button" className="font-bold hover:underline text-left" onClick={() => onOpen(e.businessEntityId)}>
                        {e.fullName}
                      </button>
                      {!e.current && <Badge className="ml-1 border-doodle-accent text-doodle-accent">Former</Badge>}
                    </td>
                    <td>{e.jobTitle}</td>
                    <td>{e.department}</td>
                    <td>{e.shift}</td>
                    <td>{e.salaried ? "Salaried" : "Hourly"}</td>
                    <td>{formatDate(e.hireDate)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          <div className="flex justify-between items-center mt-3 font-doodle text-xs text-doodle-text/60">
            <span>{rows.length} shown</span>
            {employees.hasNextPage && (
              <button
                type="button"
                className={smallButton}
                disabled={employees.isFetchingNextPage}
                onClick={() => void employees.fetchNextPage()}
              >
                {employees.isFetchingNextPage ? "Loading…" : "Load more"}
              </button>
            )}
          </div>
        </>
      ) : (
        <Empty>No employees match these filters.</Empty>
      )}
    </div>
  );
};

const TABS = ["directory", "org-chart"];

const EmployeesPage = () => {
  const [params, setParams] = useSearchParams();
  const tab = TABS.includes(params.get("tab") ?? "") ? (params.get("tab") as string) : "directory";
  const employeeParam = Number(params.get("employee"));
  const openId = Number.isFinite(employeeParam) && employeeParam > 0 ? employeeParam : null;

  const update = (mutate: (p: URLSearchParams) => void) =>
    setParams(
      (current) => {
        const next = new URLSearchParams(current);
        mutate(next);
        return next;
      },
      { replace: true },
    );
  const setTab = (next: string) => update((p) => (next === "directory" ? p.delete("tab") : p.set("tab", next)));
  const open = (id: number) => update((p) => p.set("employee", String(id)));
  const close = () => update((p) => p.delete("employee"));

  return (
    <PeoplePage icon={ContactRound} title="Employees" subtitle="Who works here, where, on which shift, and who they report to.">
      <OverviewKpis />
      <Tabs value={tab} onValueChange={setTab}>
        <TabsList className="mb-4">
          <TabsTrigger value="directory">Directory</TabsTrigger>
          <TabsTrigger value="org-chart">Org chart</TabsTrigger>
        </TabsList>
        <TabsContent value="directory">
          <Directory onOpen={open} />
        </TabsContent>
        <TabsContent value="org-chart">
          <OrgChartTab onOpen={open} />
        </TabsContent>
      </Tabs>
      <EmployeeProfileDrawer employeeId={openId} onClose={close} />
    </PeoplePage>
  );
};

export default EmployeesPage;
