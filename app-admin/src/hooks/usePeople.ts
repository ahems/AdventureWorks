import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  peopleApi,
  type AssignmentChange,
  type CandidateQuery,
  type EmployeeFilter,
  type NewTimeOffRequest,
  type PayChange,
  type PublishRequest,
  type RosterChange,
  type TimecardDecision,
  type TimecardFilter,
} from "@/services/peopleService";

/**
 * People (HR) data. Every key lives under ["people"]; freshness comes from Web PubSub
 * "people" events dispatched by useRealTimeUpdates — never polling.
 */
export const peopleKeys = {
  all: ["people"] as const,
  overview: ["people", "overview"] as const,
  employees: ["people", "employees"] as const,
  employee: (id: number) => ["people", "employee", id] as const,
  orgChart: ["people", "org-chart"] as const,
  departments: ["people", "departments"] as const,
  timecards: ["people", "timecards"] as const,
  timeOff: ["people", "time-off"] as const,
  roster: ["people", "roster"] as const,
  coverage: ["people", "coverage"] as const,
  candidates: ["people", "candidates"] as const,
  compensation: ["people", "compensation"] as const,
  payHistory: (id: number) => ["people", "pay-history", id] as const,
  payrollRuns: ["people", "payroll-runs"] as const,
  payrollRun: (id: number) => ["people", "payroll-run", id] as const,
  recruiting: ["people", "recruiting"] as const,
};

export const usePeopleOverview = () => useQuery({ queryKey: peopleKeys.overview, queryFn: peopleApi.overview });

export const useEmployees = (filter: EmployeeFilter) =>
  useInfiniteQuery({
    queryKey: [...peopleKeys.employees, filter],
    queryFn: ({ pageParam }) => peopleApi.employees(filter, pageParam),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor ?? undefined,
    placeholderData: keepPreviousData,
  });

export const useEmployee = (id: number | null, enabled = true) =>
  useQuery({
    queryKey: peopleKeys.employee(id ?? 0),
    queryFn: () => peopleApi.employee(id as number),
    enabled: enabled && id != null,
  });

export const useOrgChart = () => useQuery({ queryKey: peopleKeys.orgChart, queryFn: () => peopleApi.orgChart() });

export const useDepartmentsAndShifts = () =>
  useQuery({ queryKey: peopleKeys.departments, queryFn: peopleApi.departments });

export const useTimecards = (filter: TimecardFilter, enabled = true) =>
  useQuery({
    queryKey: [...peopleKeys.timecards, filter],
    queryFn: () => peopleApi.timecards(filter),
    enabled,
    placeholderData: keepPreviousData,
  });

export const useTimeOff = (filter: { status?: string; from?: string; to?: string }) =>
  useQuery({ queryKey: [...peopleKeys.timeOff, filter], queryFn: () => peopleApi.timeOff(filter) });

export const useRoster = (filter: { from?: string; to?: string; departmentId?: number; locationId?: number }) =>
  useQuery({ queryKey: [...peopleKeys.roster, filter], queryFn: () => peopleApi.roster(filter) });

export const useCoverage = (from: string, to: string) =>
  useQuery({
    queryKey: [...peopleKeys.coverage, from, to],
    queryFn: () => peopleApi.coverage(from, to),
    placeholderData: keepPreviousData,
  });

export const useStaffingCandidates = (q: CandidateQuery | null) =>
  useQuery({
    queryKey: [...peopleKeys.candidates, q],
    queryFn: () => peopleApi.candidates(q as CandidateQuery),
    enabled: q != null,
  });

export const useCompensation = (enabled = true) =>
  useQuery({ queryKey: peopleKeys.compensation, queryFn: peopleApi.compensation, enabled });

export const usePayHistory = (id: number | null, enabled = true) =>
  useQuery({
    queryKey: peopleKeys.payHistory(id ?? 0),
    queryFn: () => peopleApi.payHistory(id as number),
    enabled: enabled && id != null,
  });

export const usePayrollRuns = (enabled = true) =>
  useQuery({ queryKey: peopleKeys.payrollRuns, queryFn: peopleApi.payrollRuns, enabled });

export const usePayrollRun = (id: number | null) =>
  useQuery({
    queryKey: peopleKeys.payrollRun(id ?? 0),
    queryFn: () => peopleApi.payrollRun(id as number),
    enabled: id != null,
  });

export const useRecruitingCandidates = () =>
  useQuery({ queryKey: peopleKeys.recruiting, queryFn: peopleApi.recruitingCandidates });

export const useRecruitingCandidate = (id: number | null) =>
  useQuery({
    queryKey: [...peopleKeys.recruiting, id],
    queryFn: () => peopleApi.recruitingCandidate(id as number),
    enabled: id != null,
  });

/** Writes refresh every People query; the server's `people` event does the same for other tabs. */
const usePeopleMutation = <TVars, TResult>(fn: (vars: TVars) => Promise<TResult>) => {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: fn,
    onSuccess: () => qc.invalidateQueries({ queryKey: peopleKeys.all }),
  });
};

export const useChangeAssignment = () =>
  usePeopleMutation(({ id, change }: { id: number; change: AssignmentChange }) => peopleApi.changeAssignment(id, change));

export const useTimecardDecision = () =>
  usePeopleMutation(({ id, decision }: { id: number; decision: TimecardDecision }) => peopleApi.decideTimecard(id, decision));

export const useApproveCleanTimecards = () =>
  usePeopleMutation(({ payPeriodId, timecardIds }: { payPeriodId: number; timecardIds?: number[] }) =>
    peopleApi.approveCleanTimecards(payPeriodId, timecardIds));

export const useCreateTimeOff = () => usePeopleMutation((body: NewTimeOffRequest) => peopleApi.createTimeOff(body));

export const useTimeOffDecision = () =>
  usePeopleMutation(({ id, decision, note }: { id: number; decision: "approve" | "reject"; note?: string }) =>
    peopleApi.decideTimeOff(id, decision, note));

export const useRosterChange = () => usePeopleMutation((body: RosterChange) => peopleApi.changeRoster(body));

export const usePublishRoster = () => usePeopleMutation((body: PublishRequest) => peopleApi.publishRoster(body));

export const useRecordPayChange = () => usePeopleMutation((body: PayChange) => peopleApi.recordPayChange(body));

export const useCreatePayrollRun = () => usePeopleMutation((payPeriodId: number) => peopleApi.createPayrollRun(payPeriodId));

export const useApprovePayrollRun = () => usePeopleMutation((id: number) => peopleApi.approvePayrollRun(id));
