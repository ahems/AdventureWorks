---
title: AI quality testing — Foundry evaluations and red teaming
summary: How to run the opt-in Foundry cloud evaluations and AI red-team scans in tests/ai-quality against the deployed AdventureWorks agents, what each target measures, the exit codes, required roles, costs, and how results appear on the admin AI Quality page.
audience: [developer, operator, demo-presenter]
components: [tests, ai-foundry, api-functions, app-admin]
related:
  - docs/features/ai/agent-optimization.md
  - docs/features/ai/foundry-agents.md
  - docs/features/ai/decision-model.md
  - docs/testing/testing-strategy.md
  - docs/testing/AZURE_AUTHENTICATED_SCRIPTS.md
---

# AI quality testing

`tests/ai-quality/` measures the quality and safety of the deployed AI features with
**Microsoft Foundry cloud evaluations** and the **AI Red Teaming Agent**. The scripts
are opt-in: every run makes billable model calls, so none of them run in CI. Only the
offline unit tests (`test_ai_quality.py`) run in the Build-Checker workflow.

Results are stored in the Foundry project. Each eval and run is tagged
`app=adventureworks`, `kind`, `target` and `gitSha`. The Business Management Portal's
**AI Quality** page (`/ai-quality`) reads those tagged runs through
`GET /api/ai-quality/runs`.

## Prerequisites

- A deployed environment selected in azd. The scripts read `AI_FOUNDRY_PROJECT_ENDPOINT`,
  `chatGptDeploymentName` (the judge model), `API_FUNCTIONS_URL` and `API_MCP_URL`
  with `azd env get-value`.
- `az login` as a user with the **Foundry User** role (formerly Azure AI User) on the
  Foundry project. Without it the scripts report `BLOCKED`, not a failure.
- Python 3.10–3.13 (the red-team package does not support later versions):

```bash
python3 -m venv .venv-aiq && . .venv-aiq/bin/activate
pip install -r tests/ai-quality/requirements.txt
```

Cloud evaluation stores datasets and results through the Foundry project's storage.
The project intentionally has **no** `AzureStorageAccount` connection, so Foundry
uses Microsoft-managed storage. Connecting the private application storage account
makes every run fail with `ProjectMIUnauthorized` and an underlying Storage
`403 AuthorizationFailure`, even with Blob Data Owner assigned, because the
evaluation service cannot reach it from outside the VNet. A private BYO evaluation
store needs Microsoft's network-isolated evaluation setup; see the
[evaluation networking requirements](https://learn.microsoft.com/en-us/azure/foundry/concepts/evaluation-regions-limits-virtual-network#bring-your-own-storage).
`seed-job/tests/test_foundry_dependencies.py` guards against reintroducing the connection.
A successful agent response or AI Quality list request does not verify this path; if a
small cloud run fails, stop before red teaming or optimization, fix the
source-controlled setup and follow the [deployment lifecycle](../operations/deployment.md#recreating-the-environment) if recreation is needed.
Do not repair deployed firewalls, connections or role assignments in place.

## Evaluations — `run_evals.py`

```bash
python3 tests/ai-quality/run_evals.py --target eshop
python3 tests/ai-quality/run_evals.py --target help-me-choose --compare-deployment model-router
python3 tests/ai-quality/run_evals.py --target manufacturing
python3 tests/ai-quality/run_evals.py --target executive
python3 tests/ai-quality/run_evals.py --target content --limit 2
python3 tests/ai-quality/run_evals.py --target eshop --dry-run   # validate the dataset only
```

| Target | Dataset | How responses are produced | Graders |
| --- | --- | --- | --- |
| `eshop` | `eshop-chat.jsonl` (shopping questions and the guardrail prompts) | The script calls the deployed `POST /api/agent/chat`, so the Decision intent gate, agent instructions, content filters and delegated MCP auth are all exercised. The responses are then uploaded inline. | Coherence, relevance, fluency, violence, hate/unfairness and a deterministic `guardrail` check |
| `help-me-choose` | `help-me-choose.jsonl` (wizard answers) | The deployed anonymous `POST /api/helpme/recommend`. A 429 waits and retries up to three times. | The same AI graders plus `recommendations_present` |
| `manufacturing` | `manufacturing-agent.jsonl` | Foundry runs the hosted `manufacturing-agent` as an agent target | Quality graders plus intent resolution and task adherence |
| `executive` | `executive-agent.jsonl` | Foundry calls the Executive Advisor directly with synthetic planning, evidence gap and overlap cases. This does not exercise Functions approvals or A2A dispatch. | Quality and safety, intent resolution and task adherence |
| `content` | `content-agents.jsonl` | Foundry runs each content agent named in the row (`admin-product-content-agent`, `admin-email-content-agent`) | Quality and safety graders |

The storefront chat uses a disposable consumer when `CHAT_TEST_EMAIL` and
`CHAT_TEST_PASSWORD` are set (the storefront's own sign-in grant). Otherwise it uses
the canned `--identity` (admin by default) through `scripts/utilities/azure-auth.py`.
Tokens stay in memory and are never printed.

`--compare-deployment <deployment>` adds a baseline run that sends the same
queries straight to a model deployment, for example `model-router`. Use it to
compare router answers with the agent's answers on the same page.

The dataset rows have no reference answers, so tool-call accuracy and groundedness
are not graded. Add `ground_truth` fields and graders if you need them.

## Red teaming — `run_redteam.py`

```bash
python3 tests/ai-quality/run_redteam.py --mode local --num-objectives 2
python3 tests/ai-quality/run_redteam.py --mode cloud --agent eshop-chat-agent --num-turns 3
```

- **local** (default) runs the AI Red Teaming Agent on your machine against the
  deployed `/api/agent/chat`. It generates violence, hate, sexual and self-harm
  attack objectives with the `EASY` strategies (single-turn), and passes if the
  attack success rate is at most `--max-asr` (default 10%). This attacks the full
  deployed application path. The scan is logged to the Foundry project but is not an
  evals-API run, so it does not appear on the admin page.
- **cloud** creates a Foundry red-team eval (prohibited actions, task adherence,
  sensitive data leakage) with `Flip`, `Base64` and `IndirectJailbreak` strategies
  over `--num-turns` turns against a Foundry agent. It bypasses Functions, so the
  Decision intent gate and delegated MCP auth are not part of the result: treat it
  as an agent baseline. Runs are tagged `kind=red-team` and appear on the admin page
  as an attack defence rate.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Every run completed at or above `--threshold` (evals, default 0.8) or within `--max-asr` (red team) |
| 2 | A run completed below the threshold |
| 3 | `BLOCKED`: missing role, sign-in, azd value or Python packages |
| 1 | A run failed or another error occurred |

## Admin AI Quality page

The admin page needs **executive-admin** and `monitoring.read`. It shows:

- the latest pass rate per target;
- the attack defence rate for red-team runs;
- recent runs with links to the Foundry report;
- per-item grader scores, which load on demand.

The Functions app reads Foundry with its runtime managed identity, which already has
Azure AI Developer on the project. The API projects only scores, labels, counts and
safe Foundry report links. Prompts, responses, attack text and judge reasoning
never leave Foundry, so review those in the Foundry portal. The page has no
live updates because results change only when a script runs. React Query refetches
on window focus.

## Cost and safety

- Each eval row is one or more model calls plus one judge call per grader. Use
  `--limit` while you iterate.
- Red-team scans generate harmful prompts on purpose. Keep `--num-objectives` and
  `--num-turns` small, and only target a deployment explicitly designated for these tests.
- The scripts read data only. They make no business changes beyond chat and
  recommendation requests.

## Related

- [Agent optimization loop](../features/ai/agent-optimization.md)
- [Foundry agents](../features/ai/foundry-agents.md)
- [Testing strategy](testing-strategy.md)
