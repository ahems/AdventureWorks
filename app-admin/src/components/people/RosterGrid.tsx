import React from "react";
import { COVERAGE_LABELS, COVERAGE_STYLES, cellKey, rosterRows } from "@/lib/people";
import { formatTime, parseDate, type CoverageCellData, type Shift } from "@/services/peopleService";

/** One department/location × shift × day cell: rostered vs required, drafts and availability. */
export const CoverageCell = ({ cell, onSelect }: { cell: CoverageCellData; onSelect?: (cell: CoverageCellData) => void }) => {
  const title = [
    `${COVERAGE_LABELS[cell.status] ?? cell.status}: ${cell.rostered} of ${cell.required} required`,
    cell.draft ? `${cell.draft} draft (not yet published)` : null,
    `${cell.available} available`,
    cell.onLeave ? `${cell.onLeave} on leave` : null,
  ]
    .filter(Boolean)
    .join(" · ");
  return (
    <button
      type="button"
      className={`w-full h-11 border text-[11px] font-doodle leading-tight flex flex-col items-center justify-center ${
        COVERAGE_STYLES[cell.status] ?? "border-doodle-text/30"
      } ${onSelect ? "hover:ring-2 hover:ring-doodle-blue" : "cursor-default"}`}
      title={title}
      aria-label={title}
      data-testid="coverage-cell"
      data-status={cell.status}
      onClick={() => onSelect?.(cell)}
    >
      <span className="font-bold text-xs">
        {cell.rostered}/{cell.required}
      </span>
      {cell.draft > 0 ? <span className="text-purple-700">+{cell.draft} draft</span> : <span className="opacity-60">{cell.available} avail</span>}
    </button>
  );
};

/** Two-week roster grid: rows are department/location × shift, columns are days. */
export const RosterGrid = ({
  cells,
  shifts = [],
  onSelect,
}: {
  cells: CoverageCellData[];
  shifts?: Shift[];
  onSelect?: (cell: CoverageCellData) => void;
}) => {
  const { rows, days } = React.useMemo(() => rosterRows(cells), [cells]);
  const byKey = React.useMemo(() => new Map(cells.map((c) => [cellKey(c), c])), [cells]);
  const shiftTimes = new Map(shifts.map((s) => [s.shiftId, `${formatTime(s.startTime)}–${formatTime(s.endTime)}`]));
  let previousDepartment = "";

  return (
    <div className="overflow-x-auto" data-testid="roster-grid">
      <table className="w-full border-collapse font-doodle text-xs">
        <thead>
          <tr>
            <th className="text-left py-1 pr-2 min-w-[180px] sticky left-0 bg-white">Team / shift</th>
            {days.map((d) => {
              const date = parseDate(d);
              const weekend = date.getDay() === 0 || date.getDay() === 6;
              return (
                <th key={d} className={`px-0.5 text-center min-w-[52px] ${weekend ? "text-doodle-text/40" : ""}`}>
                  {date.toLocaleDateString("en-US", { weekday: "short" })}
                  <br />
                  {date.toLocaleDateString("en-US", { month: "numeric", day: "numeric" })}
                </th>
              );
            })}
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => {
            const showDepartment = row.department !== previousDepartment;
            previousDepartment = row.department;
            return (
              <React.Fragment key={row.key}>
                {showDepartment && (
                  <tr>
                    <td colSpan={days.length + 1} className="pt-3 pb-0.5 font-bold text-sm sticky left-0 bg-white">
                      {row.department}
                    </td>
                  </tr>
                )}
                <tr>
                  <td className="pr-2 py-0.5 sticky left-0 bg-white">
                    {row.locationName && <span className="block">{row.locationName}</span>}
                    <span className="text-doodle-text/60">
                      {row.shift}
                      {shiftTimes.get(row.shiftId) && ` · ${shiftTimes.get(row.shiftId)}`}
                    </span>
                  </td>
                  {days.map((d) => {
                    const cell = byKey.get(`${row.key}:${d}`);
                    return (
                      <td key={d} className="px-0.5 py-0.5">
                        {cell ? <CoverageCell cell={cell} onSelect={onSelect} /> : <div className="h-11 border border-dashed border-doodle-text/10" />}
                      </td>
                    );
                  })}
                </tr>
              </React.Fragment>
            );
          })}
        </tbody>
      </table>
    </div>
  );
};
