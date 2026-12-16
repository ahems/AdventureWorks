---
title: People privacy and access
summary: How the People section protects employee personal data and pay, covering the four people scopes, DAB entity restrictions, masking, small-group suppression, protected-attribute guards for the AI HR Assistant and sanitized real-time events.
audience: [developer, architect, security]
components: [api-functions, api-mcp, api, app-admin, people-agent]
related:
  - docs/features/people/README.md
  - docs/features/mcp-oauth/README.md
  - docs/features/functions-oauth/README.md
---

# People privacy and access

| Control | Where |
|---|---|
| Four internal-only scopes: `people.read`, `people.write`, `people.pay.read`, `people.pay.write`. Only `hr-admin` (all four) and `executive-admin` (read and pay read) receive them | api-mcp `ApplicationRoles`, Functions route registry |
| The DAB `Employee` entity reads `HumanResources.vEmployeeDirectory` (no national ID, birth date, marital status or gender). `EmployeeSensitive` is `hr-admin` only. `EmployeePayHistory` is `hr-admin` and `executive-admin` only. Department, shift and department-history writes are `hr-admin` only | `api/dab-config.json` |
| Employee profiles include `pay` only with `people.pay.read`, and `sensitive` (national ID masked to the last four digits) only with `people.write` | `GET /api/people/employees/{id}` |
| The MCP `get_employee_profile` tool always strips `sensitive`, so agents never see it | api-mcp `PeopleService` |
| Pay bands and pay-equity groups with fewer than 5 people are suppressed. Equity is analysed by department, shift and tenure only, never by gender, age or marital status | `GET /api/people/compensation/summary` |
| Recruiting shows parsed skills, history and education only, never address, phone or email | `GET /api/people/recruiting/candidates` |
| The agent's instructions forbid protected attributes, the validator rejects proposals that mention them, the agent never receives `people.pay.write`, and pay recommendations are always advisory | `people-agent`, `PeopleProposalValidator` |
| `people` and `people-agent` Web PubSub events are generic cache-invalidation signals with no IDs or values | `WebPubSubService` |
| The agent message holds the mode line and trigger context only, with no employee personal data | `PeopleAgentQueueTrigger` |
