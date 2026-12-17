---
title: Foundry agents
summary: The 15 Microsoft Foundry prompt agents and five hosted services in AdventureWorks, with their deployment paths, callers, memory stores and chat guardrails.
audience: [developer, operator]
components: [ai-foundry, api-functions, api-mcp, scripts, infra]
related:
  - docs/architecture/ai-architecture.md
  - docs/features/ai/ai-chat.md
  - docs/features/ai/ai-content-generation.md
  - docs/features/manufacturing/manufacturing-agent.md
---

# Foundry agents

## What it does

The deployment hooks create **15 prompt agents** in the Foundry project from the agent-definition scripts. Azure Functions calls them for chat, order generation, content, reviews, translation and manufacturing content. These prompt agents are separate from the .NET hosted services, whose instructions and runtime logic live in code.

The root `azure.yaml` defines five code-based hosted services:

| Hosted service | Protocol | Effective role |
|---|---|---|
| `manufacturing-agent` | Responses | [Manufacturing agent](../manufacturing/manufacturing-agent.md) evaluates orders and accesses approved manufacturing MCP tools. |
| `finance-agent` | Responses | [AI Finance Manager](../finance/ai-finance-manager.md) analyzes cash and accesses approved finance MCP tools. |
| `people-agent` | Responses | [AI HR Assistant](../people/ai-hr-assistant.md) analyzes staffing and timecards and accesses approved People MCP tools. |
| `executive-agent` | Responses | [Executive Advisor](../executive/business-reviews.md) plans and synthesizes governed reviews from supplied evidence. No business MCP tools. |
| `review-specialist` | Native A2A 1.0 (preview) | One read-only adapter for Finance, People and Manufacturing review skills; distinct from the three operational Responses agents. Confirm gateway support after deployment; see the [host protocol guide](../../../executive-agent/Executive.Host/README.md). |

## Try it

**Portal:** open the Foundry project (`AI_FOUNDRY_PROJECT_ENDPOINT`) → **Agents** to see the definitions, instructions and tools.

**App:** sign in to the storefront and open the chat widget, or use the Business Management Portal dashboard assistant; see [AI chat](ai-chat.md).

**Agent IDs:**

```bash
azd env get-value AI_AGENT_CHAT_ID --no-prompt
azd env get-value AI_AGENT_ORDER_ID --no-prompt
```

## How it works

```mermaid
flowchart LR
    PP["postprovision.sh"] --> C["create-foundry-agents.sh"]
    PD["postdeploy.sh<br/>(only when scripts change)"] --> C
    C --> S["scripts/utilities/agents/*.sh<br/>15 scripts"]
    S -->|"upsert prompt agents<br/>+ memory stores"| F[("Foundry project")]
    C --> ENV["azd env: AI_AGENT_*_ID"]
    AFP["api-functions postdeploy hook"] -->|"AI_AGENT_* app settings"| FN["Azure Functions"]
    FN -->|"Responses API<br/>+ MCP bearer token"| F
    F -->|"MCP tools"| MCP["api-mcp"]
```

### Creation

- `postprovision.sh` runs `scripts/utilities/create-foundry-agents.sh` after RBAC propagates. It runs all 15 agent scripts in `scripts/utilities/agents/` and stores a hash of the scripts as `FOUNDRY_AGENT_CONFIG_HASH`.
- `postdeploy.sh` re-runs creation only when the hash changes.
- The Functions postdeploy script re-upserts Help Me Choose and applies the `AI_AGENT_*` IDs and MCP, Functions and hosted-service endpoint settings. Hosted endpoint values are wired by the root postdeploy hook.

Each prompt agent uses the `chatGptDeploymentName` model, except the six tool-free content agents (product content, translation, email content, review batch, promotion and catalog suggestion). Those use the Foundry **model router** (`MODEL_ROUTER_DEPLOYMENT`) when it is deployed, so each request is routed to the cheapest suitable model; they fall back to the chat deployment otherwise. Agents with MCP tools or memory stay on the chat deployment. Tools are built by `scripts/utilities/agents/lib/build-agent-tools.py` with an explicit allow-list against the `adventureworks_mcp` server; an empty allow-list means no MCP tool. Agent definitions never store an MCP authorization header.

To change an agent, edit its script and run `azd deploy --no-prompt`; the hooks detect the change and upsert the agents.

### Runtime

`api-functions/Services/FoundryAgentClient.cs` reads the agent definition, then calls the Foundry Responses API with the definition's instructions and tools. It:

- fills Handlebars placeholders such as `{{userId}}`, `{{userName}}` and `{{cultureId}}` before sending;
- injects a per-request MCP bearer token and a W3C `traceparent` into the MCP tool headers;
- enforces the expected tool allow-list for guarded agents;
- continues conversations with `previous_response_id` and checks that a conversation belongs to the caller;
- sends `x-memory-user-id` for agents with memory.

### Agent catalog

| Foundry name | Kind | Env var | Purpose | MCP tools | Memory | Used by |
|---|---|---|---|---|---|---|
| `eshop-chat-agent` | prompt | `AI_AGENT_CHAT_ID` | Storefront customer support | 8 (orders, products, recommendations, reviews, availability) | yes | `POST /api/agent/chat` (delegated user token) |
| `admin-chat-agent` | prompt | `AI_AGENT_ADMIN_CHAT_ID` | Admin assistant | 15 read tools | yes | `POST /api/agent/chat` with `isAdmin` |
| `admin-order-agent` | prompt | `AI_AGENT_ORDER_ID` | AI order generation | 12 | yes | Shopping simulator, `GenerateOrderWithAI`, `GenerateOrdersBulk` |
| `admin-promotion-agent` | prompt | `AI_AGENT_PROMOTION_ID` | Promotion suggestions | none | yes | `GeneratePromotion`, auto-promotion queue |
| `admin-cart-recovery-agent` | prompt | `AI_AGENT_CART_RECOVERY_ID` | Abandoned-cart strategy | none | yes | `carts/analyze-recovery` |
| `admin-review-agent` | prompt | `AI_AGENT_REVIEW_ID` | Single verified review | none | yes | Verified review generation |
| `admin-customer-agent` | prompt | `AI_AGENT_CUSTOMER_ID` | Fictitious customer profiles | `generate_random_customer`, `generate_random_customer_for_locale` | yes | `customers/generate-with-ai` |
| `admin-product-content-agent` | prompt | `AI_AGENT_PRODUCT_CONTENT_ID` | Product descriptions | none | yes | `products/generate-content` |
| `manufacturing-content-agent` | prompt | `AI_AGENT_MANUFACTURING_CONTENT_ID` | Assembly instructions, diagrams, part sheets | none | no | `manufacturing/content/*` |
| `admin-translation-agent` | prompt | `AI_AGENT_TRANSLATION_ID` | Translations | none | yes | `Translate*` routes, AI job queue |
| `admin-review-batch-agent` | prompt | `AI_AGENT_REVIEW_BATCH_ID` | Batch reviews with replies | none | yes | Review generation routes |
| `admin-review-analysis-agent` | prompt | `AI_AGENT_REVIEW_ANALYSIS_ID` | Review sentiment and moderation | none | yes | `reviews/analyze-batch`, moderation queue |
| `admin-email-content-agent` | prompt | `AI_AGENT_EMAIL_CONTENT_ID` | Marketing email content | none | yes | `email/generate-ai-content` |
| `admin-catalog-suggestion-agent` | prompt | `AI_AGENT_CATALOG_SUGGESTION_ID` | New category suggestions | none | yes | `GenerateCategoryWithAI` |
| `eshop-help-me-choose-agent` | prompt | `AI_AGENT_HELP_ME_CHOOSE_ID` | Anonymous product wizard | 4 catalog tools | no | `/api/helpme/*` (catalog-only service token) |

### Memory stores

13 prompt agents have a Foundry memory store (`AI_AGENT_*_MEMORY_STORE`, created with the `embedding` deployment). Functions sends the caller's ID in `x-memory-user-id`. How much the stores influence responses has not been verified in this project.

### Guardrails

`infra/modules/eshop-chat-guardrails.bicep` defines the RAI policy `AdventureWorks-Eshop` (blocking): hate, sexual, violence and self-harm filters at medium, jailbreak detection, protected-material text blocking and a custom blocklist that rejects code output. Functions applies it to customer chat requests by policy ID. See [AI chat](ai-chat.md).

## Data & storage

Agent definitions and memory stores live in the Foundry project. Conversation state is kept by the Responses API (`store: true`). Agent IDs are azd environment values and Function app settings.

## Events

None directly. Features that call agents publish their own events.

Each `Foundry.Responses.Completed` telemetry event records `ServedModel`: the model that actually answered, or `unknown` if the value is missing or unsafe. To see how the model router spreads content traffic across models:

```kusto
customEvents
| where name == "Foundry.Responses.Completed"
| summarize requests = count() by servedModel = tostring(customDimensions.ServedModel), bin(timestamp, 1h)
```

## Security

- Hooks use an Azure CLI token for `https://ai.azure.com`. Functions uses its managed identity.
- MCP calls carry either the signed-in user's delegated token (chat) or a narrowly scoped service token (generation agents). See [OAuth server](../mcp-oauth/README.md).

## Configuration

| Setting | Purpose |
|---|---|
| `AI_FOUNDRY_PROJECT_ENDPOINT` | Foundry project |
| `chatGptDeploymentName` | Model for prompt agents |
| `MODEL_ROUTER_DEPLOYMENT` | Optional model router for the tool-free content agents |
| `AI_AGENT_*_ID`, `AI_AGENT_*_MEMORY_STORE` | Agent and memory IDs |
| `FOUNDRY_AGENT_CONFIG_HASH` | Detects script changes |
| `MCP_SERVICE_URL` | MCP server used by agent tools |

## Limits

- Agent creation needs model capacity in `FOUNDRY_LOCATION`; preup selects available models.

## Related code & docs

- `scripts/utilities/create-foundry-agents.sh`, `scripts/utilities/agents/`
- `scripts/hooks/postprovision.sh`, `scripts/hooks/postdeploy.sh`, `scripts/hooks/api-functions-postdeploy.sh` (called by `postdeploy.sh`)
- `api-functions/Services/FoundryAgentClient.cs`
- `infra/modules/eshop-chat-guardrails.bicep`
- [AI architecture](../../architecture/ai-architecture.md) · [AI content generation](ai-content-generation.md) · [Agent optimization loop](agent-optimization.md) · [AI quality testing](../../testing/ai-quality.md)
