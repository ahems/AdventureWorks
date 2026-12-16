---
title: People (HR)
summary: The People section of the Business Management Portal, covering the employee directory, departments and shifts, time and attendance, the staffing plan, compensation, recruiting and the AI HR Assistant, with the HR persona, scopes and the data the original AdventureWorks HumanResources schema provides.
audience: [developer, demo-presenter, architect]
components: [app-admin, api-functions, api-mcp, people-agent, seed-job, api]
related:
  - docs/features/people/time-and-attendance.md
  - docs/features/people/staffing-plan.md
  - docs/features/people/ai-hr-assistant.md
  - docs/features/people/privacy.md
  - docs/services/people-agent.md
  - docs/apps/admin-portal.md
---

# People (HR)

The **People** section of the [Business Management Portal](../../apps/admin-portal.md) runs
AdventureWorks' workforce. It uses the original `HumanResources` schema (employees,
departments, shifts, department history, pay history and job candidates) plus a small
`People` schema the seed job adds for timecards, time off, rosters, staffing rules,
qualifications, pay periods and payroll runs
([`AdventureWorks-People.sql`](../../../seed-job/sql/AdventureWorks-People.sql)).

## Pages

| Page | Route | Needs | What it shows |
|---|---|---|---|
| Employees | `/people` | `people.read` | Searchable directory, profile drawer (history, qualifications, recent timecards, upcoming roster), org chart tab. Pay appears only with `people.pay.read`; masked sensitive details only with `people.write` |
| Departments & Shifts | `/people/departments` | `people.read` | Headcount by department and shift; HR can transfer an employee (`people.write`) |
| Time & Attendance | `/people/time` | `people.read` | Pay-period timecards with exception codes, bulk approval of clean cards and the time-off queue. See [Time and attendance](time-and-attendance.md) |
| Staffing Plan | `/people/staffing` | `people.read` | 14-day coverage grid (required against rostered by location and shift), draft and published roster. See [Staffing plan](staffing-plan.md) |
| Compensation | `/people/compensation` | `people.pay.read` | Pay bands, department cost, recent changes, pay-equity view (k ≥ 5 suppression), payroll runs and the ledger reconciliation |
| Recruiting | `/people/recruiting` | `people.read` | Job candidates parsed from the original résumé XML (read-only; no contact details) |
| AI HR Assistant | `/people/assistant` | `people.read` | Agent runs, proposals and hand-offs with the Finance and Manufacturing agents. See [AI HR Assistant](ai-hr-assistant.md) |

Every page shows a loading skeleton and refreshes through the `people` and `people-agent`
Web PubSub groups; there is no polling.

## Who can do what

| Persona | Role | People access |
|---|---|---|
| Paula Barreto de Mattos (`paula0@adventure-works.com`, `--identity hr`) | `hr-admin` (department 9) | `people.read`, `people.write`, `people.pay.read`, `people.pay.write` |
| Ken Sánchez (`--identity admin`) | `executive-admin` | `people.read`, `people.pay.read` (no writes) |
| Everyone else | — | The People section is hidden; routes return 403 |

The AI HR Assistant's managed-identity grant never includes `people.pay.write`, so pay changes
and payroll approval always need Paula. See [Privacy and access](privacy.md).

## Try it

1. Sign in to the portal as **Paula · HR**. The home page offers Time & Attendance, the
   Staffing Plan and the AI HR Assistant.
2. **Time & Attendance**: approve the clean timecards of the current pay period in one click,
   then decide the remaining exceptions and the pending time-off requests.
3. **Staffing Plan**: next week is published with four small Evening-shift gaps (Frame Welding
   and Specialized Paint, Tuesday and Thursday). Ask the AI HR Assistant to plan it (the command
   palette action "Ask the AI HR Assistant to plan next week's roster"), review the AI drafts
   and publish them. The Manufacturing portal's Workforce pages then show the roster.
4. Approving a time-off request that overlaps a published roster day opens a coverage gap,
   which starts a `coverage-gap` assistant run.
5. **Compensation**: create a payroll run for a locked pay period, review its lines and
   approve it to post the payroll to the [cash ledger](../finance/cash-ledger.md).
6. Sign in as **Ken** to see the same pages read-only, including pay.

## Cross-portal effects

- Published rosters and approved leave feed the Manufacturing workforce pool: rostered
  operators work at their rostered location, operators on leave are not assignable and the
  existing pool is used when no roster exists. The Manufacturing portal shows a roster
  badge and gap banner (`GET /api/manufacturing/workforce/roster`, no pay fields).
- Payroll runs post `Payroll` entries to `Finance.CashLedger` with `SourceType = 'PayrollRun'`.
- The AI HR Assistant and the AI Finance Manager can hand work to each other; see
  [AI HR Assistant](ai-hr-assistant.md#hand-offs).

## Related

- Routes: [Functions routes](../../reference/functions-routes.md) (`/api/people/*`)
- MCP tools: [Tool scope matrix](../mcp-oauth/TOOL_SCOPE_MATRIX.md)
- Hosted agent: [people-agent service](../../services/people-agent.md)
