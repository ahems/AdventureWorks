---
title: Decision model gates
summary: How Functions uses the Azure OpenAI Decisions API (gpt-6-luna) as a fast, typed classifier in front of three AI workflows — storefront chat intent, review moderation and Guided-mode manufacturing proposals — and how each gate fails safely.
audience: [developer, demo-presenter, operator]
components: [api-functions, ai-foundry, infra, app, app-admin, app-manufacturing]
related:
  - docs/features/ai/ai-chat.md
  - docs/features/reviews/product-reviews.md
  - docs/features/manufacturing/manufacturing-agent.md
  - docs/architecture/ai-architecture.md
---

# Decision model gates

## What it does

Three workflows ask a **Decision** deployment a single multiple-choice question before (or after) a heavier agent runs. The Decisions API returns a typed choice with a confidence score instead of free text, so code can branch on it directly.

| Use case | Where | Choices | Threshold | Confident result | Otherwise |
|---|---|---|---|---|---|
| `storefront_chat_intent` | `AIAgentService` (customer chat only) | product_discovery, order_status, returns_support, account, follow_up, off_topic, unsafe | 0.85 | `off_topic` or `unsafe` gets a canned reply without calling the agent (`safety.source = "decision"`); other intents are telemetry only | The chat agent runs as usual |
| `review_moderation` | `ReviewModerationGate` | approve, hold, reject | 0.8 | `approve` continues to the reply agent; `reject` hides the review | The review is **held** for staff |
| `manufacturing_guided` | `ManufacturingProposalGate` (Guided mode) | execute, review, skip | 0.85 | `skip` auto-rejects the proposal; `execute` marks it **AI recommends approve** | The proposal waits as **AI suggests review** |

## Try it

- **Chat:** in the storefront chat, send an off-topic prompt such as "Write my history homework". The reply is the Decision block message and no agent call appears in Application Insights.
- **Reviews:** in the Business Management Portal, open **Catalog → Reviews** (`/reviews`), run **Analyze and Approve All**, then filter by **Held** or **Rejected**. Held reviews show the reason and confidence.
- **Manufacturing:** in the Manufacturing portal, set the agent to **Guided (AI triage)** and place an order. Pending proposals show the Decision badge.

## How it works

```mermaid
flowchart LR
    W["Calling workflow"] --> D["DecisionService.ChooseAsync"]
    D -->|"POST /openai/v1/decisions (Entra token)"| A["Azure OpenAI decision deployment"]
    A --> D
    D -->|"decided and confidence >= threshold"| C["Confident choice"]
    D -->|"abstained, refused, failed or disabled"| S["Safe fallback"]
```

- `DecisionService` posts `{model, input, questions: [{type: "choice", ...}]}` to `{AZURE_OPENAI_ENDPOINT}/openai/v1/decisions` with the runtime managed identity (Cognitive Services OpenAI User role).
- An answer below the threshold is `abstained`. Timeouts (8 s), HTTP errors and malformed responses become `failed`; a model refusal is `refused`. The service never throws for service failures.
- Every call emits a `Decision.Evaluated` event with the use case, status, choice, confidence, threshold and duration. Input text is never logged.

### Fallback behaviour

| Gate | Decisions not configured | Decisions configured but unavailable |
|---|---|---|
| Chat intent | Agent runs (no gate) | Agent runs |
| Review moderation | Existing agent path (`decision:disabled`) | Review is held (fails closed) |
| Guided proposals | Proposal waits for review (`decision:disabled`) | Proposal waits for review |

No gate ever executes a side-effecting action. The manufacturing gate can reject a proposal but never approves one: executing needs a signed-in planner's token with `manufacturing.write`.

## Configuration

| Setting | Purpose |
|---|---|
| `DECISION_DEPLOYMENT` | Name of the `gpt-6-luna` deployment; empty disables every gate |
| `AZURE_OPENAI_ENDPOINT` | Foundry account endpoint used for `/openai/v1/decisions` |

`preup.sh` checks quota for `gpt-6-luna` in the Foundry region and skips the deployment (leaving the setting empty) when none is available. `infra/modules/aiservices.bicep` creates it as deployment `decision`.

## Limits

- The Decisions API is not available in East US 2. The deployment is created in `FOUNDRY_LOCATION`.
- Chat intent other than off-topic or unsafe is recorded in telemetry only; it does not route to different agents.
- Thresholds are constants in code, not settings.

## Related code & docs

- [`DecisionService.cs`](../../../api-functions/Services/DecisionService.cs)
- [`ReviewModerationGate.cs`](../../../api-functions/Services/ReviewModerationGate.cs)
- [`ManufacturingProposalGate.cs`](../../../api-functions/Services/ManufacturingProposalGate.cs)
- [`AIAgentService.cs`](../../../api-functions/Services/AIAgentService.cs)
- [AI chat](ai-chat.md), [Product reviews](../reviews/product-reviews.md), [Manufacturing agent](../manufacturing/manufacturing-agent.md)
