# Executive Advisor and governed business reviews

The [Business Management Portal](../../apps/admin-portal.md#navigation) coordinates
scoped business reviews and departmental consultations. The [Functions routes](../../reference/functions-routes.md#executive-and-departmental-reviews)
enforce business decisions before dispatching to the [hosted services](../../../executive-agent/Executive.Host/README.md).
[Operational hand-offs](../people/governed-collaboration.md) are separate.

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
   Paula decide in **Executive > Agent Collaboration**. Peter uses **Intelligence >
   Business Reviews** in Manufacturing. A rejected branch is not contacted; rejecting every branch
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

Fresh provisioning is required for the review storage and permissions. Check the
[deployer allowlist](../../AZD_DEPLOYER_PERMISSIONS.md) first: the project system
identity needs Foundry User on its parent account. Recreating an environment
permanently deletes its current data.

| Capability | Platform support and AdventureWorks status |
|---|---|
| Executive Advisor | The root azd project defines a hosted Responses service. Functions uses `EXECUTIVE_AGENT_ENDPOINT` for planning and synthesis. |
| Specialist adapter | Microsoft documents [native A2A 1.0 passthrough](https://learn.microsoft.com/azure/foundry/agents/how-to/host-agent-to-agent-server) as preview in supported Foundry regions, without preview-specific enrollment. AdventureWorks enables it on the separate `review-specialist` endpoint. A configured endpoint or a passing local container test is not gateway verification. |
| Operational agents | Manufacturing, Finance and People are deployed as Responses services. Review dispatch does not use them or require dual-protocol hosting. |
| Optional managed toolbox | [Managed outbound A2A](https://learn.microsoft.com/azure/foundry/agents/how-to/tools/agent-to-agent) is opt-in and is not the review dispatch path. Functions directly discovers and invokes the native adapter after approval. |
| Workflow, decisions and memory | Functions owns the persisted Agent Framework graph and permission checks. The adapter returns a message, not a Foundry-managed task; no native task suspension or per-action MCP consent is involved. Accepted lessons use the [Foundry Memory Store](https://learn.microsoft.com/azure/foundry/agents/how-to/memory-usage); the application index controls eligibility. |

After deployment, verify `EXECUTIVE_AGENT_ENDPOINT` and
`REVIEW_SPECIALIST_A2A_ENDPOINT`, discover the card through Foundry and make an
authorized JSON-RPC `SendMessage` request. Then exercise the portal: confirm
no dispatch before consent, no call for a declined or expired branch, no repeat
on a duplicate decision, and an explicit partial result for missing evidence.
Check that Jean sees only sanitized diagnostics, and that retiring a lesson
blocks subsequent recall even if remote deletion is still pending.

Offline, `dotnet test executive-agent/Executive.Workflow.Tests` exercises graph
edges and checkpoint reopen/resume with specialist delegates. It does not prove
Azure worker recovery or remote invocation. Run the [opt-in AI evaluation](../../testing/ai-quality.md)
separately; an evaluation of Advisor text does not prove a governed run.
