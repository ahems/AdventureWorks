# Executive Advisor and governed business reviews

**Delivery plan and implementation guide.** The [hosted services](../../../executive-agent/Executive.Host/README.md)
and [Functions routes](../../reference/functions-routes.md#executive-and-departmental-reviews)
are implemented in source. Azure execution is not yet verified. The existing departmental
[collaboration paths](../people/governed-collaboration.md) remain independent.

## What runs where

1. In the Business Management Portal, Ken opens **Executive > AI Executive Advisor**,
   selects a template and dates, and submits a scope. Use a business question, not
   employee, customer or credential data. Choose dates with completed work orders,
   purchases and approved hourly timecards for a three-way cost review. Sparse
   periods demonstrate an incomplete report.
2. Functions validates the scope, checkpoints a Microsoft Agent Framework request
   port in private Blob Storage and records the case and daily charge atomically.
   No hosted call happens yet. The dashboard is safe to close. Ken authorizes the
   scope; the default policy also requires consent from each receiver. Wendy and
   Paula decide in **Executive > Agent Collaboration**. Peter uses **Business Reviews**
   in Manufacturing. A rejected branch is not contacted; rejecting every branch
   ends the case. The daily limit is five cases per originating area, including
   follow-ups. One follow-up per case, two levels and six total consultations per chain.
3. The queue worker plans with the Executive Advisor over Responses. It resumes
   the persisted graph in Functions, not in a Foundry designer. The graph dispatches
   at most two specialists concurrently **per case**. Functions checks receiver
   policy, queries SQL aggregates, checks the case and policy again and invokes
   the corresponding skill on **one separate A2A adapter** via card discovery and
   JSON-RPC `SendMessage`. These are not conversations with the three operational
   Responses agents. The adapter can analyze supplied numbers only. It gets no
   SQL access, department credentials, free-text objective or write tools.
4. Framework fan-in reconciles purchase freight, estimated overtime premium and
   standard scrap value by evidence ID. Those three components are not total
   costs, gross profit, cash flow or savings. Inventory is explicitly a current
   snapshot. Fewer than five hourly employees suppresses timecard measures.
   No observations, unpriced overtime, a refused branch or a bad response prevents
   a reconciled total. The Advisor synthesizes the findings; a scoped follow-up
   includes the previous report as context, never new evidence.
5. Ken can approve a deterministic 5% sensitivity calculation on a reconciled
   total. This is **local** tool authorization, not an MCP or native Foundry
   approval. Endorsement sends advisory recommendations for department decisions.
   Acceptance records agreement only. To actually change a roster, order or ledger,
   use the existing departmental workflows under the authorized departmental login.
   Results distinguish a user-entered estimate and measured outcome from subsequent
   observed SQL costs. Up to four equal-length closed periods can be compared when
   receivers allow the new reads without fresh consent. Differences do not prove
   that an intervention caused savings.
6. After acceptance, Ken can promote a catalog lesson with a source and approver.
   The 30-day `business_review_lessons` Foundry Memory Store contains only procedural
   items. Functions writes the catalog lesson as the `instruction` of a JSON
   record with a fixed `applicable_to` value. Recall is executive-only, requires
   an overlapping accepted department, and checks the source index and returned
   item. Forget retires the reference
   before remote deletion; the maintenance timer retries cleanup. There is no
   shared transcript. Jean sees sanitized technical activity, never objectives,
   personal records, findings, lessons or cost values.
7. Each department can also request an aggregate consultation from either peer.
   These use the same graph without executive planning/endorsement. Manufacturing
   attention items with a shortfall can automatically refer staffing to People
   or supply to Finance when the receiver opts in. A department can refer a
   completed consultation to Ken, who can ask the Advisor a follow-up under a
   fresh scope approval without expanding the original period or departments.
   People also checks its existing
   hand-off controls. Referral IDs derive from the source run and target.

The review row in `awBusinessReviews` owns the scope, decisions, recommendations
and measurements together so an ETag guards the complete transition. `awReviewTasks`
holds per-specialist claims and results. `awAgentCollaborationPolicies` records
receiver settings and capacity pauses. `awOrganizationalMemoryIndex` controls
recall. One `business-review-queue` carries IDs; the graph, not a second queue
orchestrator, schedules branches. After interruption, completed results are reused;
an uncertain in-flight call is marked interrupted rather than automatically replayed.
Generic `business-reviews-changed` events invalidate the caller's own view.

## Deployment and verification

Fresh provisioning is required. Check the [deployer allowlist](../../AZD_DEPLOYER_PERMISSIONS.md)
first: the project system identity needs Foundry User on its parent account.
After deployment verify both endpoint settings, discover the adapter card through
Foundry and exercise the decisions above. Check active and expired reviews, repeat
an old decision, exercise a partial result and confirm retiring a lesson removes
it from subsequent cases. Run the [opt-in evaluation](../../testing/ai-quality.md)
separately; an evaluation of Advisor text does not prove a governed run.

The following phase descriptions are **acceptance goals**, not claims of live proof.
In particular, the separate managed outbound A2A toolbox is opt-in and not the
dispatch path. Native outbound suspension, per-action MCP consent, autonomous
specialist escalation to the Advisor, direct operational execution and priced
inference accounting are not demonstrated by the current implementation.

## 0. Establish capability and data readiness

Start with a read-only workforce-cost review. Record the deployed project, region,
agent version, model, supported protocols, duration, measured usage and result for
each proof. Keep private findings and credentials out of evidence.

| Proof | Evidence and decision |
|---|---|
| Current endpoints | On 2026-12-16 `azd ai agent endpoint show` reported only Responses for Finance, People and Manufacturing in the Poland Central demo. This does not prove dual protocol support. |
| Live data | HR overview returned 320 employees across 16 departments. Manufacturing returned 219 rostered items and 24 coverage cells. Finance overview exposes cash activity dates, inflows and outflows. Cash is not gross margin. Verify revenue and cost coverage separately before quarter comparisons. |
| Hosted A2A | First try a separately versioned, read-only HR adapter. Prove discovery and JSON-RPC `SendMessage` through Foundry, not just a container route. Test both protocols on a canary before changing an existing host. Preserve Responses if dual hosting fails. |
| Outbound A2A | Create a managed project connection through deployment. Correlate a genuine Foundry `a2a` v1 tool call with one specialist invocation. Test direct SDK and Toolbox paths separately; distinguish their telemetry. |
| Framework | `dotnet test executive-agent/Executive.Workflow.Tests` exercises real graph edges and a human request port, closing and reopening a JSON checkpoint store with a rebuilt graph. This is an offline test using specialist delegates, not proof of Azure worker recovery or remote calls. |
| Approvals | Prove zero target invocations before approval, one on resume, zero on decline/expiry. Repeat after a restart. If service suspension cannot be demonstrated, gate dispatch with a Framework request port and Functions. Independently exercise approval on one read-only MCP simulation. |
| Memory | Write, recall, isolate, update and forget one approved synthetic lesson via the Memory Store API. Verify retrieval is denied immediately on retirement even if deletion is asynchronous. |
| Capacity | Measure token use under two branches. Admit one at a time under pressure, with bounded backoff and no repeated successful calls. |

Native hosting is preview: use JSON-RPC v1.0 explicitly, container protocol 2.0.0,
`/a2a`, `/a2a/.well-known/agent-card.json`, and public discovery at
`/agentCard/v1.0`. The endpoint must also enable A2A. No streaming or native
push is assumed. App-only calls lack the resolved end-user identity required by
the default Foundry task store. Use authorized delegation where supported or
an application-owned, caller-isolated task store. Never fabricate identity headers.
Toolbox approval metadata is not a service-side block. Keep the original workflow
designer out of the design; use hosted code-based workflows.

Sources: [native hosting](https://learn.microsoft.com/azure/foundry/agents/how-to/host-agent-to-agent-server),
[managed A2A](https://learn.microsoft.com/azure/foundry/agents/how-to/tools/agent-to-agent),
[Toolbox enforcement](https://learn.microsoft.com/azure/foundry/agents/how-to/tools/use-toolbox-hosted-agent#enforce-tool-approval),
[workflow migration](https://learn.microsoft.com/azure/foundry/agents/concepts/workflow#migration-guide),
[memory](https://learn.microsoft.com/azure/foundry/agents/how-to/memory-usage).

## 1. Functions governance and persistence

Provision private tables for reviews, tasks, findings, approvals, recommendations,
receiver policies, approved memory references and outcomes. Add review and
delegation queues with poison queues and a private checkpoint/report container
in the storage module; update dependency health checks in the same change.
Provision identities, project connections and agent definitions through normal
deployment hooks. No runtime resource creation. Verify a fresh deployment.

- A review owns a reporting window, objective, permitted departments, initiator,
  graph version, deadline, budget and state. Use conditional writes and a durable
  dispatch record to recover interrupted sends. Key operations by review, step
  and revision. Reconcile ambiguous deliveries before retrying.
- Functions derives permissions from the authenticated principal, not from model
  text. Add `executive.read`, `executive.write`, `executive.approve`,
  `collaboration.read`, `collaboration.diagnostics`, `organization.memory.read`
  and `organization.memory.manage` across the issuer, registry, contracts and UI.
  Ken leads and endorses; Jean sees sanitized diagnostics only. Wendy, Paula and
  Peter see only assigned departmental work. Sales, Marketing and Purchasing
  keep existing permissions unless a specific assignment grants a narrower view.
- Default to manual launch, five reviews/day, six specialist calls, two refinement
  rounds, two simultaneous calls, depth two, 15 active minutes and 24 hours for
  human decisions. Do not relax the stricter existing hand-off loop guard.
- Test create, suspend, resume, cancel and expire without inference, including
  duplicate delivery, concurrent decisions, revoked access and budget exhaustion.

## 2. Native delegation

Register deployment-owned cards for Finance (performance, working capital, cost),
People (aggregate workforce costs, staffing, feasibility) and Manufacturing
(capacity, inventory, feasibility). Match advertised skills to an approved
registry. Cards never grant access. Bind approval to review, revision, sender,
recipient, skill, period, question, audience, maximum mode and deadline. Check
on both sides. Send only a scoped case reference and the minimum permitted
context. Record task/context IDs, request origin and terminal evidence.
Test denied, cancelled, expired, duplicate and interrupted transfers. Reject
JSON-RPC errors even with HTTP 200. Start with Finance to HR.

## 3. Foundry-hosted Executive Advisor

Deploy a fourth .NET hosted agent with no business-write tools. Use Agent Framework
for planning, a conditional specialist fan-out, a join, deterministic reconciliation,
bounded follow-up and synthesis. Functions owns dispatch authorization and
business state, not a second copy of the graph. Use versioned, private checkpoints
at supersteps. Resume on another worker after human waits or capacity delays.

Normalize evidence by period, currency, measure and underlying cost component.
Do not count overtime again inside manufacturing cost. Conflicting values,
missing periods and unavailable departments must be visible; do not infer
causality or savings from correlation. Require evidence IDs for quantitative
claims. Verify a three-department profitability report and a partial report.

## 4. Portal and live evidence

Add Executive navigation for Business Reviews, AI Executive Advisor,
Recommendations, Organizational Memory and Agent Collaboration. Provide
profitability, working capital, workforce costs, capacity, fulfilment,
recruitment, quarterly and custom templates. Allow date selection, scope
restrictions and case-linked follow-ups. Show active, waiting and closed cases,
estimated opportunities separately from measured outcomes, and a live graph
derived from persisted events. Include accessible text equivalents.

Business view shows questions, deliverables and permitted decisions. Technical
view shows sanitized protocol, version, timing, checkpoint, task, tool, token,
cost and trace evidence; no transcripts or model reasoning. Send generic
authorized Web PubSub invalidations to both portals. Test role switches,
reconnection, loading skeletons, partial results and no polling.

## 5. Human decisions

Separate continuation, delegation, tool invocation and business execution in
each persona's inbox. Show the exact scope, origin, expiry, effect of declining
and evidenced approval mechanism. Persist a waiting request before releasing
compute. Only a matching, current decision can resume it. Recheck the receiver,
budget and actor on resume. Ken's endorsement creates departmental work; it
does not authorize an operational write. Use existing domain services with the
actual approver. Test decline, amendment, expiry, restart and double approval.

## 6. Organizational learning

Keep workflow checkpoints, case evidence and long-term Foundry memory distinct.
Promote only reviewed operational lessons with provenance, approver, audience,
TTL and supporting evidence. Exclude personal, pay, attendance and customer
records, credentials, raw transcripts and unverified speculation. Apply audience
filters before recall and again before model context assembly. Record each use,
show it in the review and support retire/forget. Test cross-case recall and
denial after retirement with two different roles.

## 7. Departmental workflows

Roll out one path at a time: Finance to HR overtime; HR to Finance hiring costs;
Manufacturing to HR staffing; HR to Manufacturing shift feasibility; Finance to
Manufacturing inventory; Manufacturing to Finance urgent purchases. Add scoped
executive consultations and specialist escalations. Receivers own Disabled,
Manual only or Automatic and manual per sender, allowed skills, budget and
decision requirements. Executive work is read-only; cross-department proposals
never auto-execute. Return aggregate outcomes, not private findings. Retain
existing portal hand-offs until each replacement passes end-to-end tests.

## 8. Evaluation and rollout

Seed repeatable business conditions, not fabricated agent responses. Correlate
portal, Functions, agent, A2A and MCP spans. Evaluate specialist selection,
grounding, consistency, cost, memory relevance and completion with Foundry
evaluations; use deterministic assertions for privacy, math and approval order.
Compare an approved baseline to actuals for a like-for-like period and report
missing data explicitly. Verify cold starts, retries, role transitions, portal
accessibility, diagnostics and deployment from an empty environment.

Presenter acceptance: Ken opens a review, follows three specialists and asks
a follow-up. Wendy, Paula and Peter each review their own proposed actions.
Ken inspects reconciled results, approves a lesson and recalls it in a second
review. Jean demonstrates the trace without accessing the report. Confirm
retirement removes the lesson and duplicate submissions cause no repeat action.
