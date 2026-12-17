import { addDays, type OrgChartNode, type CoverageCellData, type PayPeriod, type PeopleOverview } from "@/services/peopleService";

/**
 * Pay periods for the timecard selector. Uses `overview.payPeriods` when the API supplies it;
 * otherwise derives the current period and the previous `history` biweekly periods.
 */
export function payPeriodOptions(overview: Pick<PeopleOverview, "currentPayPeriod" | "payPeriods"> | undefined, history = 5): PayPeriod[] {
  if (!overview) return [];
  const current = overview.currentPayPeriod;
  if (overview.payPeriods?.length) {
    // Future periods have no timecards or payroll yet, so the current period is listed (and selected) first.
    return overview.payPeriods
      .filter((p) => !current || p.startDate <= current.startDate)
      .sort((a, b) => b.startDate.localeCompare(a.startDate));
  }
  if (!current) return [];
  const periods: PayPeriod[] = [current];
  for (let i = 1; i <= history && current.payPeriodId - i > 0; i++) {
    periods.push({
      payPeriodId: current.payPeriodId - i,
      startDate: addDays(current.startDate, -14 * i),
      endDate: addDays(current.endDate, -14 * i),
      status: "Locked",
    });
  }
  return periods;
}

export type CoverageStatus = CoverageCellData["status"];

export const COVERAGE_STYLES: Record<string, string> = {
  gap: "bg-red-100 border-doodle-accent text-doodle-accent",
  ok: "bg-green-50 border-doodle-green text-doodle-green",
  over: "bg-amber-50 border-amber-500 text-amber-700",
};

export const COVERAGE_LABELS: Record<string, string> = {
  gap: "Short-staffed",
  ok: "Covered",
  over: "Over-staffed",
};

export interface RosterRow {
  key: string;
  departmentId: number;
  department: string;
  locationId: number | null;
  locationName: string | null;
  shiftId: number;
  shift: string;
}

/** Rows (department/location × shift) and the sorted list of days in a coverage response. */
export function rosterRows(cells: CoverageCellData[]): { rows: RosterRow[]; days: string[] } {
  const rows = new Map<string, RosterRow>();
  const days = new Set<string>();
  for (const c of cells) {
    const key = rowKey(c);
    days.add(c.workDate.slice(0, 10));
    if (!rows.has(key)) {
      rows.set(key, {
        key,
        departmentId: c.departmentId,
        department: c.department,
        locationId: c.locationId,
        locationName: c.locationName,
        shiftId: c.shiftId,
        shift: c.shift,
      });
    }
  }
  const sorted = [...rows.values()].sort(
    (a, b) =>
      a.department.localeCompare(b.department) ||
      (a.locationName ?? "").localeCompare(b.locationName ?? "") ||
      a.shiftId - b.shiftId,
  );
  return { rows: sorted, days: [...days].sort() };
}

export const rowKey = (c: { departmentId: number; locationId: number | null; shiftId: number }) =>
  `${c.departmentId}:${c.locationId ?? "-"}:${c.shiftId}`;

export const cellKey = (c: { departmentId: number; locationId: number | null; shiftId: number; workDate: string }) =>
  `${rowKey(c)}:${c.workDate.slice(0, 10)}`;

export interface TreeNode extends OrgChartNode {
  children: TreeNode[];
}

/** Builds a forest from flat nodes; nodes whose manager is outside the set become roots. */
export function buildOrgTree(nodes: OrgChartNode[]): TreeNode[] {
  const byId = new Map<number, TreeNode>(nodes.map((n) => [n.businessEntityId, { ...n, children: [] }]));
  const roots: TreeNode[] = [];
  for (const node of byId.values()) {
    const parent = node.managerId != null ? byId.get(node.managerId) : undefined;
    if (parent && parent !== node) parent.children.push(node);
    else roots.push(node);
  }
  const sort = (list: TreeNode[]) => {
    list.sort((a, b) => b.directReports - a.directReports || a.fullName.localeCompare(b.fullName));
    list.forEach((n) => sort(n.children));
  };
  sort(roots);
  return roots;
}

export const EXCEPTION_LABELS: Record<string, string> = {
  MissedPunch: "Missed punch",
  LateArrival: "Late arrival",
  EarlyLeave: "Early leave",
  NoShow: "No-show",
  UnapprovedOvertime: "Unapproved overtime",
  OperationMismatch: "Operation mismatch",
  RestBreach: "Rest breach",
};

export const exceptionLabel = (code: string) => EXCEPTION_LABELS[code] ?? code;
