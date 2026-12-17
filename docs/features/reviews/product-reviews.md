---
title: Product reviews, AI review generation and moderation
summary: How customers read, write and vote on product reviews, and how admins generate AI reviews (random or verified-purchase), moderate them with an AI agent, add store replies and create review embeddings for semantic search.
audience: [developer, demo-presenter, operator]
components: [app, app-admin, api, api-functions]
related:
  - ../search/semantic-search.md
  - ../ai/foundry-agents.md
  - ../ai/ai-content-generation.md
  - ../commerce/catalog-and-browsing.md
  - ../../reference/webpubsub-events.md
---

# Product reviews, AI review generation and moderation

Product pages show customer reviews with ratings, helpful votes and store replies. Shoppers can write reviews. Admins can fill the catalog with AI-generated reviews, moderate pending reviews with an AI agent and generate review embeddings so [semantic search](../search/semantic-search.md) can match review text.

## What it does

- **Storefront:** read reviews, write a review (signed in) and vote reviews helpful.
- **Random AI reviews:** generate playful reviews for many products in the background.
- **Verified-purchase reviews:** generate reviews only from customers whose orders for the product were delivered, with store replies to a share of them.
- **Per-product reviews with replies:** generate reviews and replies for one product.
- **AI moderation:** pre-screen every pending review with an Azure OpenAI Decisions gate, then write a store reply and approve it, hold it for staff or reject it.
- **Batch analysis:** analyse a set of reviews (sentiment and themes) on demand.
- **Review embeddings:** create `CommentsEmbedding` vectors for search.

## Try it

- **UI (customer):** open a product page and choose **Write a review**.
- **UI (admin):** open **Reviews** (`/reviews`) for moderation, or the verified-review wizard from the Reviews toolbar (`/reviews?wizard=generate`) and product pages.
- **API (admin, read-only):**

  ```bash
  python3 scripts/utilities/azure-auth.py request \
    --identity admin --resource functions --path /api/generate-verified-reviews/summary

  python3 scripts/utilities/azure-auth.py request \
    --identity admin --resource functions --path /api/reviews/moderation/status
  ```

- **Script:** [`scripts/generators/generate-reviews-with-embeddings.sh`](../../../scripts/generators/generate-reviews-with-embeddings.sh) queues review generation with an `admin.write` token from `azure-auth.py`; embeddings are queued automatically when generation finishes.

## How it works

```mermaid
flowchart TD
  Admin["Business Management Portal"] -->|"POST GenerateProductReviewsUsingAI_HttpStart"| Start["Enqueue batches of 5 products"]
  Start --> ChatQ["Queue ai-job-chat-queue"]
  ChatQ --> Batch["Review batch agent"]
  Batch --> SQL[("Production.ProductReview")]
  Batch -->|"last batch"| EmbQ["Queue ai-job-embeddings-queue"]
  EmbQ --> Emb["Write CommentsEmbedding"]
  Admin -->|"generate-verified-reviews/start"| VerQ["Queue verified-reviews-queue"]
  VerQ --> Ver["Verified-review queue trigger"]
  Ver --> SQL
  Ver --> Replies[("Production.ProductReviewReply")]
  Ver --> Job[("Table verifiedReviewsJob")]
  Admin -->|"reviews/moderation/start-analyze-approve-all"| ModQ["Queue review-moderation-queue"]
  ModQ --> Mod["Review analysis agent"]
  Mod --> Replies
  Mod --> SQL
  Mod --> ModJob[("Table reviewModerationJob")]
  SQL --> CES["Change Event Streaming<br/>Event Hub sql-changes"] --> Push["Web PubSub reviews"]
```

### Storefront

- Reviews are read with DAB GraphQL `productReviews`. Storefront queries exclude reviews whose `ModerationStatus` is `held` or `rejected`.
- A signed-in customer creates a review with DAB REST `POST /api/ProductReview`. The storefront sends the customer's `UserID`, and DAB's database policy rejects the request unless it matches the `business_entity_id` claim in the signed token.
- A signed-in customer votes a review helpful with Functions `POST /api/reviews/{id}/vote` and removes the vote with `DELETE` on the same route. The server stores one `Production.ProductReviewVote` row per customer and review, changes `HelpfulVotes` in the same transaction and returns the new count. A repeated vote returns the current count without counting twice, and customers cannot vote for their own review (HTTP 403). The browser remembers your votes in `localStorage` to choose between voting and removing a vote.

### Random AI reviews

`POST /api/GenerateProductReviewsUsingAI_HttpStart` (optional body `{ "productIds": [...] }`) enqueues one `review` job per 5 products on `ai-job-chat-queue` and returns immediately. The review batch agent writes 0–10 reviews per product with a random sentiment mix (mostly positive, mixed or mostly negative). When the last batch finishes, a `review-embeddings` job is queued automatically. Track the queues with `GET /api/ai-job-queue/status`.

### Verified-purchase reviews

| Route | Purpose |
|---|---|
| `GET /api/generate-verified-reviews/summary` | Products that qualify and the maximum eligible customers per product |
| `POST /api/generate-verified-reviews/start` | `{ productCount, reviewsPerProduct }` (`productCount: 0` = all) |
| `GET /api/generate-verified-reviews/status` | Read-only progress (`jobId`, `processedCount`, `totalCount`, computed `isStale`) |
| `GET /api/products/{id}/eligible-reviewer-count` | Product-page gate |
| `GET /api/products/{id}/customers-with-delivered-orders` | Diagnostic list |
| `POST /api/products/{id}/generate-reviews-with-replies` | Reviews and replies for one product |

`start` saves the job (with a new `jobId`) in the `verifiedReviewsJob` table and enqueues one message per product on `verified-reviews-queue`, so the work survives scale-in and host recycles. `VerifiedReviews_QueueTrigger` re-reads eligible customers, generates the missing reviews and replies, and updates progress with optimistic concurrency. A per-job product marker makes redelivered messages count once; messages for an older or finished job are ignored. Failures are retried by the runtime and then moved to `verified-reviews-queue-poison`. The status route never changes state: `isStale` is `true` when a running job has had no activity for 10 minutes. `ReviewJobWatchdog` runs every minute and ends such jobs, and `start` may replace a stale job immediately.

### Moderation

`POST /api/reviews/moderation/start-analyze-approve-all` snapshots reviews that are still `pending` and have no reply, and enqueues one message per review on `review-moderation-queue`.

Each message first asks the Azure OpenAI Decisions API (`gpt-6-luna`, deployment `DECISION_DEPLOYMENT`) to choose `approve`, `hold` or `reject` for the review (`ReviewModerationGate`, use case `review_moderation`, threshold 0.8):

| Gate result | Outcome |
|---|---|
| Confident `approve` | The review analysis agent drafts a reply; the job inserts a `ProductReviewReply`, sets `IsModerated = 1` and `ModerationStatus = 'approved'` and records the confidence. |
| Confident `reject` (spam, abuse, unrelated content or personal data) | `ModerationStatus = 'rejected'`; no reply; hidden from the storefront. |
| `hold`, low confidence, refusal or gate unavailable | `ModerationStatus = 'held'` (fails closed); no reply; hidden from the storefront until staff decide. |
| No `DECISION_DEPLOYMENT` configured | Previous behaviour: every review goes to the agent and is approved. |

Held and rejected reviews count as skipped in the job state, which also reports `heldCount` and `rejectedCount`. The gate emits a `Decision.Evaluated` event and the function emits `ReviewModeration.Gated` (review id, status and reason only, never review text).

In the admin **Reviews** page, the **Held for review** and **Rejected** filters list those reviews with the gate's reason and confidence. Approve and reject patch `IsModerated`, `ModerationStatus`, `ModerationConfidence` and `ModerationReason` through DAB; SQL Change Event Streaming then refreshes every open admin page. `GET /api/reviews/moderation/status` reports progress. `POST /api/reviews/analyze-batch` analyses a supplied list of reviews without changing them.

## Data & storage

| Data | Store |
|---|---|
| Reviews | `Production.ProductReview` (including `HelpfulVotes`, `IsModerated`, `ModerationStatus` (`pending`, `approved`, `held`, `rejected`), `ModerationConfidence`, `ModerationReason` and `CommentsEmbedding VECTOR(1536)`) |
| Helpful votes | `Production.ProductReviewVote` (one row per customer and review; created by the seed job) |
| Store replies | `Production.ProductReviewReply` |
| Job state | Tables `verifiedReviewsJob`, `reviewModerationJob` |
| Queues | `ai-job-chat-queue`, `ai-job-embeddings-queue`, `review-moderation-queue`, `verified-reviews-queue` |

## Events (Web PubSub)

Group `reviews`:

| Event | Meaning |
|---|---|
| `generation-progress`, `generation-state-changed` | Verified-review job progress and state (`jobId` and counts only; the admin wizard re-reads status) |
| `moderation-progress`, `moderation-state-changed` | Moderation progress and state |
| Terminal events (`changeType: "terminal"`) | A job finished, failed or expired |
| `review-votes-changed` | A customer added or removed a helpful vote (`productReviewId`, `productId` only) |
| `database-changed` | `ProductReview` or `ProductReviewReply` changed |

See [Web PubSub events](../../reference/webpubsub-events.md).

## Security

- Anonymous users can read reviews; DAB hides the reviewer `EmailAddress` from anonymous reads.
- Customers can create reviews through DAB; the create policy binds `UserID` to the signed `business_entity_id`. Customers cannot update or delete reviews through DAB.
- Helpful votes require a consumer Functions token with `customers.write`; the voter is always the signed `business_entity_id`, never a request value.
- Admin generation, moderation and embedding routes require `admin.write`; status and summary routes require `admin.read`. The `reviews` Web PubSub group is internal only.

See [DAB entities](../../reference/dab-entities.md) and [Functions route scopes](../functions-oauth/ROUTE_SCOPE_MATRIX.md).

## Configuration

| Setting | Agent |
|---|---|
| `AI_AGENT_REVIEW_BATCH_ID` | Random and per-product reviews, and store replies |
| `AI_AGENT_REVIEW_ID` | Verified-purchase reviews |
| `AI_AGENT_REVIEW_ANALYSIS_ID` | Moderation and batch analysis |
| `DECISION_DEPLOYMENT` | Azure OpenAI Decisions moderation gate (not an agent; optional) |

See [Foundry agents](../ai/foundry-agents.md).

## Limits

- Generated reviews are fictional demo content written in a deliberately playful tone.
- Verified reviews need delivered orders; run the [order pipeline](../commerce/order-lifecycle.md) or [shopping simulator](../simulators/shopping-simulator.md) first.
- New reviews are not searchable until review embeddings are generated.
- Held and rejected reviews are hidden by the storefront query filter, and review summaries and semantic search exclude them in SQL. DAB itself does not enforce this, because the auth assurance suite allows only owner-equality read policies for public roles, so a direct anonymous DAB read can still return them. Treat this as demo content moderation, not access control.
- The Decisions API is not available in East US 2; the deployment is created in the Foundry region.

## Related code & docs

- `app/src/hooks/useReviews.ts`
- `api-functions/Functions/GenerateProductReviewsUsingAI.cs`, `GenerateVerifiedReviewsFunction.cs`, `GenerateReviewsWithRepliesFunction.cs`, `ReviewModerationQueueFunction.cs`, `ReviewAnalysisFunction.cs`, `ReviewJobWatchdog.cs`, `AIJobProcessorFunction.cs`
- `api-functions/Services/ReviewService.cs`
- [Semantic search](../search/semantic-search.md) · [AI content generation](../ai/ai-content-generation.md)
