---
title: AI HR Assistant
summary: Hosted Foundry agent that plans staffing within working-time rules, clears clean timecards and proposes HR actions, with its autonomy modes, triggers, proposals, approval rules and hand-offs to and from the AI Finance Manager and the Manufacturing agent.
audience: [developer, demo-presenter]
components: [api-functions, people-agent, api-mcp, app-admin]
related:
  - docs/services/people-agent.md
  - docs/features/finance/ai-finance-manager.md
  - docs/features/people/staffing-plan.md
  - docs/features/people/privacy.md
---

# AI HR Assistant

## What it does

The AI HR Assistant is the People counterpart of the
[AI Finance Manager](../finance/ai-finance-manager.md) and the Manufacturing agent. It reads
staffing coverage, timecard exceptions, leave, the directory and compensation summaries
through People MCP tools, then reports, proposes or acts, depending on its **mode**:

| Mode | Behaviour |
|---|---|
| ReadOnly | Findings and human-attention items only |
| ProposePending (default) | Drafts roster assignments (harmless until published) and creates proposals for HR to approve |
| FullyAutonomous | Also publishes its own roster drafts and approves exception-free timecards. Pay, leave, transfers and hiring always stay pending |

The configuration (`GET`/`PUT /api/people/agent-config`, stored in `awPeopleAgentConfig`) also
holds:

- whether the agent is enabled;
- which triggers are on;
- whether to accept Finance requests automatically, manually only, or not at all;
- whether to accept Manufacturing roster review requests;
- the timecard exception threshold (default 10);
- the cost hand-off threshold (default 5,000 USD);
- the maximum runs per day (default 12);
- the coverage cool-down (default 24 hours).

## Triggers

| Trigger | Source |
|---|---|
| `manual` | A user starts a run, optionally with a prompt and a date range (for example "plan next week") |
| `timecard-exceptions` | The nightly timekeeping timer finds open exceptions at or above the threshold |
| `coverage-gap` | Coverage recalculation finds a new gap (per-location daily cool-down) |
| `finance-handoff` | A Finance user or the AI Finance Manager requests review of a proposal tagged for HR |
| `manufacturing-handoff` | A Manufacturing operator requests review of gaps in a day's published roster |
| `weekly-roster` | Optional weekly planning (off by default) |

Runs are queued on `people-agent-queue`. `PeopleAgentQueueTrigger` calls the hosted agent at
`PEOPLE_AGENT_ENDPOINT` and validates the JSON it returns, then saves the run
(`awPeopleAgentRuns`) and its proposals (`awPeopleProposals`). Progress is pushed to the
`people-agent` group. A model 429 pauses the queue through the shared model-capacity backoff.

## Proposals

| Kind | Approval executes |
|---|---|
| `roster_assignment` | Publishes the run's AI drafts |
| `approve_timecards` | Approves the listed exception-free cards |
| `time_off_decision` | Decides the request through `usp_DecideTimeOff` |
| `pay_adjustment` | Records the new rate in `EmployeePayHistory`; needs `people.pay.write` too, so only Paula can approve it |
| `transfer`, `hiring_request`, `advisory` | Acknowledged; HR acts on them manually |

The validator rejects these proposals:

- unknown kinds;
- IDs the run did not create or that do not exist;
- writes outside the mode;
- pay adjustments without a positive rate;
- any text that refers to protected attributes (see [Privacy](privacy.md)).

## Hand-offs

The agents work together through `awAgentHandoffs`. The store deduplicates Finance
reviews by proposal and Manufacturing reviews by roster date. A run created by a
hand-off cannot automatically hand off again.

- **Finance → HR:** a Finance proposal that the AI Finance Manager tags `handoff: "hr-agent"`
  (for example, overtime driving payroll cost) can be sent automatically in **Automatic and manual**.
  Finance users with `finance.write` can select **Request HR review** in either that mode or
  **Manual requests only**. **Disabled** blocks both. Finance sees progress and counts of HR
  decisions on the proposal, not HR findings or a link into People.
- **HR → Finance:** an HR proposal with a cost impact can be sent to the AI Finance Manager
  with `POST /api/people/proposals/{id}/handoff`. That queues a Finance run with trigger
  `hr-handoff`, shown with a "From HR" badge. Finance can decline these by switching Off.
  An inbound review never executes actions or applies Guided triage.
- **Manufacturing → HR:** an operator with `manufacturing.write` can select a date on
  **Execute → Workforce** and request review of a published roster with gaps, if HR accepts
  Manufacturing requests. The operator sees aggregate status and the published roster,
  not People proposals or HR findings. The Manufacturing agent can still raise staffing
  issues as human-attention items; it does not automatically submit these requests.

Incoming People reviews honor the master switch and daily run limit, and the receiving
policy is checked again before the worker starts analysis. The review runs at most in
**Propose Pending**, even when HR operates **Fully Autonomous** internally.
HR must approve publication or other proposed actions. See the [implementation plan](governed-collaboration.md).
