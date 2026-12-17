---
title: Time and attendance
summary: How AdventureWorks timecards, exception codes, pay periods and time-off requests are generated, decided and turned into payroll in the People section of the Business Management Portal.
audience: [developer, demo-presenter]
components: [api-functions, app-admin, seed-job]
related:
  - docs/features/people/README.md
  - docs/features/people/staffing-plan.md
  - docs/features/finance/cash-ledger.md
---

# Time and attendance

## Pay periods

`People.PayPeriod` holds Monday-aligned, two-week periods. The seed creates the last six,
the current one and the next two. A period moves from `Open` to `Locked` (no more changes)
to `Reconciled` (payroll posted). The previous period stays open for three days into the
next one, so late corrections are still possible.

## Timecards

`People.Timecard` holds one card per employee per work day. The seed creates 28 days of
history for every current employee: salaried staff work a standard 8-hour day, Monday to
Friday, and hourly staff work their shift with a few exceptions and some overtime. After
that, the `PeopleTimekeeping_Timer` function (`0 0 2 * * *`) runs each night. It:

- creates yesterday's cards from the published roster (hourly staff) and standard days
  (salaried staff), taking operation hours from the manufacturing workforce pool;
- flags exceptions;
- rolls the pay periods (keeps 28 days of future periods and locks a finished period on
  the third day of the next one);
- starts a `timecard-exceptions` [AI HR Assistant](ai-hr-assistant.md) run when the open
  exceptions reach the configured threshold.

| Exception | Meaning |
|---|---|
| `MissedPunch` | A clock-in or clock-out is missing |
| `LateArrival` / `EarlyLeave` | Hourly staff clocked in or out more than 5 minutes outside the shift |
| `NoShow` | Rostered but no punches |
| `UnapprovedOvertime` | More than 8¼ hours worked in the day |
| `OperationMismatch` | Operation hours from the shop floor exceed the clocked hours |
| `RestBreach` | Less than 10 hours' rest since the previous shift |

HR decides each card (`approve`, `reject` or `correct`, with a reason for reject and correct),
or bulk-approves the clean ones with `POST /api/people/timecards/approve-clean`. In
FullyAutonomous mode the AI HR Assistant may approve clean cards too, but it never approves
a card with an exception. Timecards older than 120 days are pruned by
`SimulationMaintenance_Timer`.

## Time off

`People.TimeOffRequest` holds vacation, sick and unpaid requests. Approving a request goes
through `People.usp_DecideTimeOff`, which in one transaction:

- deducts `HumanResources.Employee.VacationHours` or `SickLeaveHours` (unpaid leave deducts
  nothing);
- refuses the approval with 409 when the balance would breach the original table checks
  (vacation ≥ −40 hours, sick leave ≥ 0);
- cancels any conflicting **draft** roster rows.

Published roster days that the leave overlaps then show as gaps on the
[Staffing plan](staffing-plan.md). Time-off decisions are never auto-executed by the agent.

## Payroll

Each payroll run (`People.PayrollRun` / `People.PayrollLine`) covers one pay period and is
computed from:

- approved timecards;
- the current pay rates in `EmployeePayHistory`;
- approved paid leave;
- the `Payroll` entries the production simulation has already posted to the ledger for
  operation time.

The line amount posted is what has not already been posted. Approving the run (`people.pay.write`)
posts each line with `Finance.usp_PostCashEntry`, using `SourceType = 'PayrollRun'` and
`ReferenceId = PAYRUN-{runId}-{businessEntityId}`. Approval is idempotent. The Compensation page's
reconciliation compares timecard pay, salaried pay and what has been posted, per period.
