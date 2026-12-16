---
title: Staffing plan
summary: How the People section builds a 14-day staffing coverage grid from staffing rules, production demand, rosters and leave, how roster drafts are validated and published, and how published rosters feed the Manufacturing workforce pool.
audience: [developer, demo-presenter]
components: [api-functions, app-admin, app-manufacturing, seed-job]
related:
  - docs/features/people/README.md
  - docs/features/people/ai-hr-assistant.md
  - docs/apps/manufacturing-portal.md
---

# Staffing plan

## Coverage

`GET /api/people/staffing/coverage` returns one cell for each work day, department, location
and shift over the next 14 days. Each cell has the **required** headcount, the **rostered**
(published) and **draft** counts, the number **available** and the number **on leave**, plus a
status of `gap`, `ok` or `over`. Two things set the required headcount:

- `People.StaffingRule`, with a minimum headcount per department, location and shift (seeded
  from the current headcount distribution);
- `People.vStaffingDemand`, the planned hours of open `Production.WorkOrderRouting` rows,
  divided by the hours per operator.

The plant works Monday to Friday, like the seeded rosters and timecards. Saturday and Sunday need
nobody: they appear only for teams with someone rostered that day, with a required headcount of 0.

Coverage is recalculated in-process when routings change (through the `DatabaseChanges` Change
Event Streaming trigger), after a roster is published and after leave is approved. A new gap
starts a `coverage-gap` [AI HR Assistant](ai-hr-assistant.md) run, with a cool-down per
location per day.

## Rosters

`People.RosterAssignment` rows are `Draft`, `Published` or `Cancelled`, created either by a
human or by the AI (`Source`, `AgentRunID`, `ProposalID`). The seed publishes **this week and
next week** for hourly production, production control and shipping staff. Next week leaves three
Evening operators off at Frame Welding and Specialized Paint on Tuesday and Thursday, so the plan
shows four small gaps for the AI HR Assistant to close.

Every create or move is checked against these rules, and a rejection explains which one failed:

- no double booking (one row per employee per day);
- not on approved leave;
- qualified at the location (`People.EmployeeQualification`, level 1–3);
- at least 10 hours' rest between shifts;
- at most 6 consecutive days.

`GET /api/people/staffing/candidates` lists eligible staff for a cell, with their reasons.
`POST /api/people/roster/publish` publishes the drafts in a date range (optionally only one AI
run's drafts) and sends `roster-published` to the `manufacturing-ops` group.

## Manufacturing

The Manufacturing portal's Workforce and Warehouse Workforce pages call
`GET /api/manufacturing/workforce/roster?date=`. They show whether operators are rostered or
on leave and banner any gap, with no pay fields. The production simulation's workforce pool
uses the published roster to place operators, skips anyone on approved leave and falls back
to its own assignment when no roster exists for the day. Warehouse staff all work at location 7, so the warehouse pool only applies approved leave.
