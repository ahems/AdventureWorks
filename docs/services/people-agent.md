---
title: Hosted AI HR Assistant (Foundry hosted agent)
summary: How the .NET AI HR Assistant runs as a Foundry hosted agent, how Functions invokes it, how it authenticates to api-mcp with a managed-identity grant, which People MCP tools each autonomy mode allows, its response contract and how it is deployed.
audience: [developer, operator, architect, ai-agent]
components: [people-agent, api-functions, api-mcp, infra]
related:
  - docs/features/people/ai-hr-assistant.md
  - docs/services/finance-agent.md
  - docs/services/manufacturing-agent.md
  - docs/services/api-mcp.md
---

# Hosted AI HR Assistant

The AI HR Assistant is a .NET 10 app in
[`people-agent/src/people-agent/`](../../people-agent/src/people-agent/) that runs as a
**Foundry hosted agent** on the Responses protocol. It mirrors the
[hosted AI Finance Manager](finance-agent.md) in structure, authentication and deployment. For
what it does and how its proposals are approved, see
[AI HR Assistant](../features/people/ai-hr-assistant.md).

## Invocation

`PeopleAgentQueueTrigger` dequeues a run from `people-agent-queue` and posts a Responses request
to `PEOPLE_AGENT_ENDPOINT`. Postdeploy publishes that endpoint from
`AGENT_PEOPLE_AGENT_RESPONSES_ENDPOINT`, and the Functions call uses an Entra token for
`https://ai.azure.com`. The message contains exactly one `Mode=… (n)` line plus the trigger
context (trigger, date range, prompt, hand-off summary) and no employee personal data.

## Authentication and tools

Per invocation, the agent exchanges its managed identity for an api-mcp token. The client is
`adventureworks-agents` and the scopes depend on the mode:

| Mode | Scopes | Write tools |
|---|---|---|
| ReadOnly | `mcp.access`, `people.read`, `people.pay.read`, `finance.read`, `manufacturing.read` | none |
| ProposePending | as ReadOnly, plus `people.write` | `draft_roster_assignments` |
| FullyAutonomous | as ProposePending | `draft_roster_assignments`, `publish_roster_drafts`, `approve_clean_timecards` |

The read tools in every mode are:

- `get_people_overview`, `search_employees`, `get_employee_profile`, `get_org_chart`;
- `get_timecard_exceptions`, `get_time_off_calendar`;
- `get_staffing_coverage`, `get_qualified_available_staff`;
- `get_recruiting_pipeline`, `get_compensation_summary`;
- the payroll, finance-overview and manufacturing workforce read tools.

The agent is never granted `people.pay.write`.

### Model token budget

Every tool result is resent on each model turn, and the `chat` deployment's tokens-per-minute
quota is shared, so the read tools return compact results for the agent:

- coverage returns gap cells only, largest shortfall first, capped at 15, and with
  `candidates=true` embeds the 4 best eligible people for each of the 4 largest gaps;
- candidates return the 10 best eligible people, plus a count per ineligibility reason;
- timecard exceptions return compact rows, 25 per page by default;
- profiles keep the last 5 timecards.

The prompt reads overview, coverage and timecard exceptions first, calls the leave, workforce,
profile and cost tools only when a proposal needs them, and allows at most 2 profile lookups. Gaps it cannot draft
become one `coverage` humanAttention item. If runs still defer with "Waiting for model capacity"
on every attempt, look at how large the tool results are before raising the quota.

## Response contract

```json
{ "summary": "...", "findings": ["..."],
  "humanAttention": [{ "reason": "...", "detail": "...", "suggestedAction": "..." }],
  "proposals": [{ "kind": "roster_assignment", "title": "...", "rationale": "...",
                  "rosterIds": [1], "estimatedCostImpactUsd": 0, "handoff": null }],
  "handoffs": [{ "targetAgent": "finance-agent", "summary": "..." }] }
```

`PeopleProposalValidator` checks the output before anything is saved; see
[AI HR Assistant](../features/people/ai-hr-assistant.md#proposals).

## Deployment

The root `azure.yaml` deploys `people-agent` with `host: azure.ai.agent`. The postdeploy and
postup hooks then create the agent, publish its endpoint, set up the api-mcp managed-identity
trust and apply the Functions setting. Component details, local runs and offline tests are in
[`people-agent/README.md`](../../people-agent/README.md).
