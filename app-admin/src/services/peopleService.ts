/**
 * People (HR) API client for the admin app. Calls the Functions `/api/people/*` routes
 * (people.read; decisions need people.write; pay needs people.pay.read / people.pay.write).
 * The Functions auth interceptor attaches the signed-in employee's token.
 */
import { getFunctionsApiUrl } from "@/lib/utils";

// ── Types (camelCase — mirrors the Functions People contracts) ───────────────

export interface PayPeriod {
  payPeriodId: number;
  startDate: string;
  endDate: string;
  status: "Open" | "Locked" | "Reconciled" | string;
}

export interface PeopleOverview {
  headcount: number;
  hourly: number;
  salaried: number;
  departments: { departmentId: number; name: string; groupName: string; headcount: number }[];
  openExceptions: number;
  pendingTimeOff: number;
  uncoveredShiftsNext7: number;
  currentPayPeriod: PayPeriod | null;
  /** Optional: recent and upcoming pay periods for the timecard selector (not in the v1 contract). */
  payPeriods?: PayPeriod[];
}

export interface EmployeeSummary {
  businessEntityId: number;
  fullName: string;
  jobTitle: string;
  departmentId: number;
  department: string;
  shiftId: number;
  shift: string;
  hireDate: string;
  salaried: boolean;
  current: boolean;
  managerId: number | null;
  organizationLevel: number | null;
  email: string | null;
}

export interface Page<T> {
  items: T[];
  nextCursor: string | null;
}

export interface EmployeeFilter {
  search?: string;
  departmentId?: number;
  shiftId?: number;
  type?: "hourly" | "salaried";
  current?: boolean;
}

export type TimecardStatus = "Open" | "Submitted" | "Approved" | "Rejected" | "Corrected";

export interface Timecard {
  timecardId: number;
  businessEntityId: number;
  fullName: string;
  workDate: string;
  shiftId: number;
  shift: string;
  departmentId: number;
  department: string;
  locationId: number | null;
  locationName: string | null;
  clockIn: string | null;
  clockOut: string | null;
  breakMinutes: number;
  regularHours: number;
  overtimeHours: number;
  operationHours: number;
  exceptions: string[];
  status: TimecardStatus | string;
  decidedBy: string | null;
  decidedAt: string | null;
  decisionNote: string | null;
}

export interface RosterAssignment {
  rosterId: number;
  workDate: string;
  shiftId: number;
  shift: string;
  departmentId: number;
  department: string;
  locationId: number | null;
  locationName: string | null;
  businessEntityId: number;
  fullName: string;
  status: "Draft" | "Published" | "Cancelled" | string;
  source: "Human" | "AI" | string;
  agentRunId: string | null;
  proposalId: string | null;
}

export interface EmployeeProfile extends EmployeeSummary {
  managerName: string | null;
  directReports: number;
  vacationHours: number;
  sickLeaveHours: number;
  history: { departmentId: number; department: string; shiftId: number; shift: string; startDate: string; endDate: string | null }[];
  qualifications: { locationId: number; locationName: string; level: number }[];
  recentTimecards: Timecard[];
  upcomingRoster: RosterAssignment[];
  pay?: { currentRate: number; payFrequency: number; rateChangeDate: string };
  sensitive?: { nationalIdMasked: string; birthDate: string; maritalStatus: string; gender: string };
}

export interface OrgChartNode {
  businessEntityId: number;
  fullName: string;
  jobTitle: string;
  department: string;
  managerId: number | null;
  organizationLevel: number | null;
  directReports: number;
}

export interface Shift {
  shiftId: number;
  name: string;
  startTime: string;
  endTime: string;
}

export interface DepartmentsAndShifts {
  departments: { departmentId: number; name: string; groupName: string; shifts: { shiftId: number; name: string; headcount: number }[] }[];
  shifts: Shift[];
}

export interface AssignmentChange {
  departmentId: number;
  shiftId: number;
  startDate: string;
  reason: string;
}

export interface TimecardFilter {
  payPeriodId?: number;
  status?: string;
  exception?: string;
  departmentId?: number;
}

export interface TimecardSummary {
  total: number;
  clean: number;
  exceptions: number;
  byCode: Record<string, number>;
  approved: number;
  pending: number;
}

export interface TimecardPage extends Page<Timecard> {
  summary: TimecardSummary;
}

export interface TimecardDecision {
  decision: "approve" | "reject" | "correct";
  reason?: string;
  clockIn?: string;
  clockOut?: string;
  breakMinutes?: number;
}

export interface TimeOffRequest {
  requestId: number;
  businessEntityId: number;
  fullName: string;
  department: string;
  type: "Vacation" | "Sick" | "Unpaid" | string;
  startDate: string;
  endDate: string;
  hours: number;
  status: "Pending" | "Approved" | "Rejected" | "Cancelled" | string;
  requestedAt: string;
  decidedBy: string | null;
  decidedAt: string | null;
  note: string | null;
  balanceAfter: number | null;
  rosterConflicts: number;
}

export interface NewTimeOffRequest {
  businessEntityId: number;
  type: "Vacation" | "Sick" | "Unpaid";
  startDate: string;
  endDate: string;
  hours: number;
  note?: string;
}

export interface CoverageCellData {
  workDate: string;
  departmentId: number;
  department: string;
  locationId: number | null;
  locationName: string | null;
  shiftId: number;
  shift: string;
  required: number;
  rostered: number;
  draft: number;
  available: number;
  onLeave: number;
  status: "gap" | "ok" | "over";
}

export interface StaffingCoverage {
  from: string;
  to: string;
  cells: CoverageCellData[];
  gaps: number;
}

export interface StaffingCandidate {
  businessEntityId: number;
  fullName: string;
  qualificationLevel: number | null;
  currentShiftId: number | null;
  weekHours: number;
  consecutiveDays: number;
  restOk: boolean;
  onLeave: boolean;
  alreadyRostered: boolean;
  eligible: boolean;
  reasons: string[];
}

export interface CandidateQuery {
  workDate: string;
  shiftId: number;
  departmentId: number;
  locationId?: number | null;
}

export interface RosterChange {
  action: "create" | "move" | "cancel";
  rosterId?: number;
  businessEntityId?: number;
  workDate?: string;
  shiftId?: number;
  departmentId?: number;
  locationId?: number | null;
  source?: "Human" | "AI";
  agentRunId?: string;
  proposalId?: string;
}

export interface PublishRequest {
  from: string;
  to: string;
  onlySource?: "AI";
  agentRunId?: string;
}

export interface PayBand {
  jobTitle: string;
  count: number;
  min: number | null;
  median: number | null;
  max: number | null;
  payFrequency: number;
  suppressed?: boolean;
}

export interface CompensationSummary {
  bands: PayBand[];
  departments: { department: string; headcount: number; hourly: number; salaried: number; annualisedPay: number }[];
  recentChanges: { businessEntityId: number; fullName: string; rateChangeDate: string; rate: number; previousRate: number | null }[];
  equity: { dimension: "department" | "shift" | "tenure"; group: string; count: number; medianRate: number | null; suppressed: boolean }[];
  reconciliation: {
    payPeriodId: number;
    startDate: string;
    endDate: string;
    timecardPay: number;
    salariedPay: number;
    operationPosted: number;
    payrollRunPosted: number;
    gap: number;
  }[];
}

export interface PayHistoryEntry {
  rateChangeDate: string;
  rate: number;
  payFrequency: number;
}

export interface PayChange {
  businessEntityId: number;
  rate: number;
  payFrequency: number;
  effectiveDate: string;
  reason: string;
  proposalId?: string;
}

export interface PayrollRun {
  payrollRunId: number;
  payPeriodId: number;
  startDate: string;
  endDate: string;
  status: "Draft" | "Approved" | "Posted" | string;
  totalAmount: number;
  createdBy: string | null;
  approvedBy: string | null;
  postedAt: string | null;
  lines: number;
}

export interface PayrollLine {
  businessEntityId: number;
  fullName: string;
  department: string;
  salariedAmount: number;
  timecardHours: number;
  operationPostedAmount: number;
  indirectAmount: number;
  overtimePremium: number;
  paidLeaveAmount: number;
  amountToPost: number;
}

export interface PayrollRunDetail extends Omit<PayrollRun, "lines"> {
  lines: PayrollLine[];
}

export interface JobCandidate {
  jobCandidateId: number;
  name: string;
  currentTitle: string | null;
  yearsExperience: number | null;
  skills: string[];
  education: string | null;
  summary: string | null;
  modifiedDate: string;
}

export interface JobCandidateDetail extends JobCandidate {
  employment: { employer: string; title: string; startDate: string | null; endDate: string | null; summary: string | null }[];
}

// ── AI HR Assistant ──────────────────────────────────────────────────────────

export type PeopleAgentMode = "ReadOnly" | "ProposePending" | "FullyAutonomous";

export interface PeopleAgentConfig {
  mode: PeopleAgentMode;
  enabled: boolean;
  triggers: {
    manual: boolean;
    timecardExceptions: boolean;
    coverageGap: boolean;
    weeklyRoster: boolean;
  };
  financeCollaboration: "Disabled" | "ManualOnly" | "AutomaticAndManual";
  acceptManufacturingRequests: boolean;
  exceptionThreshold: number;
  costHandoffThresholdUsd: number;
  maxRunsPerDay: number;
  coverageCooldownHours: number;
  updatedBy?: string | null;
  updatedAt?: string | null;
}

export type PeopleAgentTrigger = "manual" | "timecard-exceptions" | "coverage-gap" | "finance-handoff" | "manufacturing-handoff" | "weekly-roster";

export interface PeopleAgentStep {
  at: string;
  kind: string;
  text: string;
  tool?: string | null;
}

export interface PeopleAgentRun {
  runId: string;
  trigger: PeopleAgentTrigger | string;
  mode: PeopleAgentMode | string;
  status: "queued" | "running" | "completed" | "failed" | "deferred" | string;
  requestedBy: string | null;
  createdAt: string;
  startedAt: string | null;
  completedAt: string | null;
  summary: string | null;
  findings: string[];
  humanAttention: { reason: string; detail: string; suggestedAction: string }[];
  proposalIds: string[];
  handoffId?: string | null;
  sourceHandoffId?: string | null;
  error?: string | null;
  steps: PeopleAgentStep[];
}

export interface PeopleAgentRunDetail extends PeopleAgentRun {
  handoffs?: AgentHandoff[];
}

export type PeopleProposalKind =
  | "roster_assignment"
  | "approve_timecards"
  | "time_off_decision"
  | "pay_adjustment"
  | "transfer"
  | "hiring_request"
  | "advisory";

export interface PeopleProposal {
  proposalId: string;
  runId: string;
  kind: PeopleProposalKind | string;
  title: string;
  rationale: string | null;
  status: "pending" | "approved" | "rejected" | "executed" | "acknowledged" | string;
  executable: boolean;
  rosterIds?: number[];
  timecardIds?: number[];
  requestId?: number;
  businessEntityId?: number;
  proposedRate?: number;
  departmentId?: number;
  shiftId?: number;
  candidateIds?: number[];
  estimatedCostImpactUsd: number | null;
  handoff: "finance-agent" | "manufacturing-agent" | null | string;
  createdAt: string;
  decidedBy: string | null;
  decidedAt: string | null;
  autoExecuted: boolean;
}

export type AgentName = "finance-agent" | "hr-agent" | "manufacturing-agent";

export interface AgentHandoff {
  handoffId: string;
  automatic?: boolean | null;
  sourceAgent: AgentName | string;
  sourceRunId: string;
  sourceProposalId: string | null;
  targetAgent: AgentName | string;
  targetRunId: string | null;
  status: "sent" | "completed" | "failed" | "duplicate" | string;
  depth: number;
  summary: string | null;
  createdBy: string | null;
  createdAt: string;
}

export interface HandoffResult {
  handoffId: string;
  targetAgent: AgentName | string;
  targetRunId: string | null;
}

export interface StartPeopleRun {
  trigger?: "manual" | "weekly-roster";
  prompt?: string;
  from?: string;
  to?: string;
}

export interface PeopleAgentQueueStatus {
  pending: number;
  poisonQueue: number;
  isProcessing: boolean;
  lastCompletedAt?: string | null;
  estimatedDrainMinutes?: number | null;
}

// ── HTTP ─────────────────────────────────────────────────────────────────────

export class PeopleApiError extends Error {
  constructor(
    message: string,
    readonly status: number,
    readonly reasons: string[] = [],
  ) {
    super(message);
    this.name = "PeopleApiError";
  }
}

export function query(values: Record<string, string | number | boolean | null | undefined>): string {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(values)) {
    if (value !== undefined && value !== null && String(value).trim() !== "") params.set(key, String(value));
  }
  const text = params.toString();
  return text ? `?${text}` : "";
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const res = await fetch(`${getFunctionsApiUrl()}/api/${path}`, init);
  if (!res.ok) {
    let message = `People API error: HTTP ${res.status}`;
    let reasons: string[] = [];
    try {
      const body = await res.json();
      if (body?.error) message = body.error;
      else if (body?.message) message = body.message;
      if (Array.isArray(body?.reasons)) reasons = body.reasons.filter((r: unknown): r is string => typeof r === "string");
    } catch {
      // keep the status message
    }
    throw new PeopleApiError(message, res.status, reasons);
  }
  if (res.status === 204) return undefined as T;
  const text = await res.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

const send = <T>(path: string, body?: unknown, method = "POST") =>
  request<T>(path, {
    method,
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });

const id = (value: string | number) => encodeURIComponent(String(value));

export const peopleApi = {
  overview: () => request<PeopleOverview>("people/overview"),
  employees: (filter: EmployeeFilter, after?: string | null, first = 50) =>
    request<Page<EmployeeSummary>>(`people/employees${query({ ...filter, first, after })}`),
  employee: (businessEntityId: number) => request<EmployeeProfile>(`people/employees/${id(businessEntityId)}`),
  orgChart: (rootId?: number) => request<{ nodes: OrgChartNode[] }>(`people/org-chart${query({ rootId })}`),
  departments: () => request<DepartmentsAndShifts>("people/departments"),
  changeAssignment: (businessEntityId: number, body: AssignmentChange) =>
    send<EmployeeProfile>(`people/employees/${id(businessEntityId)}/assignment`, body, "PUT"),

  timecards: (filter: TimecardFilter, after?: string | null, first = 100) =>
    request<TimecardPage>(`people/timecards${query({ ...filter, first, after })}`),
  decideTimecard: (timecardId: number, body: TimecardDecision) =>
    send<Timecard>(`people/timecards/${id(timecardId)}/decision`, body),
  approveCleanTimecards: (payPeriodId: number, timecardIds?: number[]) =>
    send<{ approved: number }>("people/timecards/approve-clean", { payPeriodId, timecardIds }),

  timeOff: (filter: { status?: string; from?: string; to?: string }) =>
    request<{ items: TimeOffRequest[] }>(`people/time-off${query(filter)}`),
  createTimeOff: (body: NewTimeOffRequest) => send<TimeOffRequest>("people/time-off", body),
  decideTimeOff: (requestId: number, decision: "approve" | "reject", note?: string) =>
    send<TimeOffRequest>(`people/time-off/${id(requestId)}/decision`, { decision, note }),

  roster: (filter: { from?: string; to?: string; departmentId?: number; locationId?: number }) =>
    request<{ items: RosterAssignment[] }>(`people/roster${query(filter)}`),
  coverage: (from?: string, to?: string) => request<StaffingCoverage>(`people/staffing/coverage${query({ from, to })}`),
  candidates: (q: CandidateQuery) => request<{ items: StaffingCandidate[] }>(`people/staffing/candidates${query({ ...q })}`),
  changeRoster: (body: RosterChange) => send<RosterAssignment>("people/roster/assignments", body),
  publishRoster: (body: PublishRequest) => send<{ published: number }>("people/roster/publish", body),

  compensation: () => request<CompensationSummary>("people/compensation/summary"),
  payHistory: (businessEntityId: number) =>
    request<{ items: PayHistoryEntry[] }>(`people/employees/${id(businessEntityId)}/pay-history`),
  recordPayChange: (body: PayChange) => send<{ ok: boolean }>("people/pay-changes", body),
  payrollRuns: () => request<{ items: PayrollRun[] }>("people/payroll/runs"),
  payrollRun: (payrollRunId: number) => request<PayrollRunDetail>(`people/payroll/runs/${id(payrollRunId)}`),
  createPayrollRun: (payPeriodId: number) => send<PayrollRunDetail>("people/payroll/runs", { payPeriodId }),
  approvePayrollRun: (payrollRunId: number) => send<PayrollRunDetail>(`people/payroll/runs/${id(payrollRunId)}/approve`),

  recruitingCandidates: () => request<{ items: JobCandidate[] }>("people/recruiting/candidates"),
  recruitingCandidate: (jobCandidateId: number) =>
    request<JobCandidateDetail>(`people/recruiting/candidates/${id(jobCandidateId)}`),

  agentConfig: () => request<PeopleAgentConfig>("people/agent-config"),
  saveAgentConfig: (body: PeopleAgentConfig) => send<PeopleAgentConfig>("people/agent-config", body, "PUT"),
  agentRuns: () => request<{ items: PeopleAgentRun[] }>("people/agent-runs"),
  agentRun: (runId: string) => request<PeopleAgentRunDetail>(`people/agent-runs/${id(runId)}`),
  startAgentRun: (body: StartPeopleRun) => send<PeopleAgentRun>("people/agent-runs", body),
  queueStatus: () => request<PeopleAgentQueueStatus>("people/agent-queue-status"),
  clearQueue: () => send<void>("people/agent-queue", undefined, "DELETE"),
  clearPoisonQueue: () => send<void>("people/agent-queue/poison", undefined, "DELETE"),
  proposals: (status?: string) => request<{ items: PeopleProposal[] }>(`people/proposals${query({ status })}`),
  approveProposal: (proposalId: string) => send<PeopleProposal>(`people/proposals/${id(proposalId)}/approve`),
  rejectProposal: (proposalId: string) => send<PeopleProposal>(`people/proposals/${id(proposalId)}/reject`),
  handoffProposal: (proposalId: string) => send<HandoffResult>(`people/proposals/${id(proposalId)}/handoff`),
  handoffs: () => request<{ items: AgentHandoff[] }>("people/handoffs"),
};

// ── Formatting helpers ───────────────────────────────────────────────────────

const usd = new Intl.NumberFormat("en-US", { style: "currency", currency: "USD", maximumFractionDigits: 0 });
const rate = new Intl.NumberFormat("en-US", { style: "currency", currency: "USD", minimumFractionDigits: 2, maximumFractionDigits: 2 });

export const formatUsd = (value: number | null | undefined) => (value == null ? "—" : usd.format(value));
export const formatRate = (value: number | null | undefined) => (value == null ? "—" : rate.format(value));

/** AdventureWorks PayFrequency: 1 = monthly salary, 2 = biweekly. Rates are hourly. */
export const payFrequencyLabel = (frequency: number | null | undefined) =>
  frequency === 1 ? "Monthly" : frequency === 2 ? "Biweekly" : "—";

/** yyyy-mm-dd for a local date. */
export function isoDate(date: Date): string {
  const y = date.getFullYear();
  const m = String(date.getMonth() + 1).padStart(2, "0");
  const d = String(date.getDate()).padStart(2, "0");
  return `${y}-${m}-${d}`;
}

/** Parses yyyy-mm-dd (or an ISO timestamp) as a local calendar date. */
export function parseDate(value: string): Date {
  const [y, m, d] = value.slice(0, 10).split("-").map(Number);
  return new Date(y, (m ?? 1) - 1, d ?? 1);
}

export const addDays = (value: string, days: number) => {
  const date = parseDate(value);
  date.setDate(date.getDate() + days);
  return isoDate(date);
};

/** Monday of the week containing `date`. */
export function mondayOf(date: Date): string {
  const copy = new Date(date.getFullYear(), date.getMonth(), date.getDate());
  const offset = (copy.getDay() + 6) % 7;
  copy.setDate(copy.getDate() - offset);
  return isoDate(copy);
}

export const formatDay = (value: string | null | undefined) =>
  value ? parseDate(value).toLocaleDateString("en-US", { month: "short", day: "numeric" }) : "—";

export const formatDate = (value: string | null | undefined) =>
  value ? parseDate(value).toLocaleDateString("en-US", { year: "numeric", month: "short", day: "numeric" }) : "—";

export const formatTime = (value: string | null | undefined) => {
  if (!value) return "—";
  const match = /T(\d{2}):(\d{2})/.exec(value) ?? /^(\d{2}):(\d{2})/.exec(value);
  return match ? `${match[1]}:${match[2]}` : value;
};

export const errorText = (error: unknown) => (error instanceof Error ? error.message : "Request failed.");
