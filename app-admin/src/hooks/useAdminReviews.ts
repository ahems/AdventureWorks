import { useQuery } from "@tanstack/react-query";
import { graphqlClient } from "@/lib/graphql-client";
import { getRestApiUrl } from "@/lib/utils";
import { gql } from "graphql-request";
import { dabFetch } from "@/services/dabFetch";

// ProductReview from AdventureWorks DB:
// ProductReviewID, ProductID, ReviewerName, ReviewDate, EmailAddress, Rating, Comments, HelpfulVotes, UserID, IsModerated
export type ModerationStatus = "pending" | "approved" | "held" | "rejected";

export type ModerationFilter =
  | "all"
  | "moderated"
  | "unmoderated"
  | "held"
  | "rejected";

export interface AdminReview {
  id: string;
  productId: number;
  userId: number | null;
  userName: string;
  rating: number;
  title: string;
  comment: string;
  createdAt: string;
  helpful: number;
  markedUsefulBy: string[];
  isModerated: boolean;
  /** pending | approved | held | rejected (Azure OpenAI Decisions gate outcome). */
  moderationStatus: ModerationStatus;
  moderationConfidence: number | null;
  moderationReason: string | null;
  existingReply?: {
    replyId: number;
    text: string;
    by: string;
    date: string;
  };
}

const GET_PRODUCT_REVIEWS_ADMIN = gql`
  query GetProductReviewsAdmin(
    $after: String
    $filter: ProductReviewFilterInput
  ) {
    productReviews(
      first: 100
      after: $after
      filter: $filter
      orderBy: { ReviewDate: DESC }
    ) {
      items {
        ProductReviewID
        ProductID
        ReviewerName
        ReviewDate
        Rating
        Comments
        HelpfulVotes
        UserID
        IsModerated
        ModerationStatus
        ModerationConfidence
        ModerationReason
        productReviewReplies {
          items {
            ProductReviewReplyID
            Reply
            RepliedBy
            ReplyDate
          }
        }
      }
      hasNextPage
      endCursor
    }
  }
`;

interface RawReviewReply {
  ProductReviewReplyID: number;
  Reply: string;
  RepliedBy: string;
  ReplyDate: string;
}

interface RawProductReview {
  ProductReviewID: number;
  ProductID: number;
  ReviewerName?: string;
  ReviewDate?: string;
  Rating: number;
  Comments?: string;
  HelpfulVotes?: number;
  UserID?: number | null;
  IsModerated?: boolean;
  ModerationStatus?: ModerationStatus | null;
  ModerationConfidence?: number | null;
  ModerationReason?: string | null;
  productReviewReplies?: { items: RawReviewReply[] };
}

const mapReview = (r: RawProductReview): AdminReview => {
  const firstReply = r.productReviewReplies?.items?.[0];
  return {
    id: String(r.ProductReviewID),
    productId: r.ProductID,
    userId: r.UserID ?? null,
    userName: r.ReviewerName ?? "Anonymous",
    rating: r.Rating,
    title: "",
    comment: r.Comments ?? "",
    createdAt: r.ReviewDate ?? "",
    helpful: r.HelpfulVotes ?? 0,
    markedUsefulBy: [],
    isModerated: r.IsModerated ?? false,
    moderationStatus:
      r.ModerationStatus ?? (r.IsModerated ? "approved" : "pending"),
    moderationConfidence: r.ModerationConfidence ?? null,
    moderationReason: r.ModerationReason ?? null,
    existingReply: firstReply
      ? {
          replyId: firstReply.ProductReviewReplyID,
          text: firstReply.Reply,
          by: firstReply.RepliedBy,
          date: firstReply.ReplyDate,
        }
      : undefined,
  };
};

export interface PagedReviews {
  items: AdminReview[];
  hasNextPage: boolean;
  endCursor: string;
}

export const useReviewTotalCount = () =>
  useQuery<number | null>({
    queryKey: ["admin", "reviews", "totalCount"],
    queryFn: async () => {
      // DAB does not support OData $count. Accumulate all pages via GraphQL cursor pagination.
      let total = 0;
      let cursor: string | null = null;
      do {
        const data = await graphqlClient.request<{
          productReviews?: {
            items: { ProductReviewID: number }[];
            hasNextPage?: boolean;
            endCursor?: string;
          };
        }>(
          gql`
            query CountReviews($after: String) {
              productReviews(first: 100, after: $after) {
                items {
                  ProductReviewID
                }
                hasNextPage
                endCursor
              }
            }
          `,
          { after: cursor },
        );
        const page = data.productReviews;
        total += page?.items?.length ?? 0;
        cursor = page?.hasNextPage ? (page.endCursor ?? null) : null;
      } while (cursor);
      return total;
    },
    staleTime: 5 * 60 * 1000,
  });

const PENDING_FILTER = {
  and: [
    { IsModerated: { eq: false } },
    { ModerationStatus: { eq: "pending" } },
  ],
};

/** Server-side DAB filter for a moderation tab. Unmoderated means still pending a decision. */
export const moderationFilterInput = (moderationFilter?: ModerationFilter) => {
  switch (moderationFilter) {
    case "unmoderated":
      return PENDING_FILTER;
    case "moderated":
      return { IsModerated: { eq: true } };
    case "held":
    case "rejected":
      return { ModerationStatus: { eq: moderationFilter } };
    default:
      return undefined;
  }
};

export const useAdminReviews = (
  after?: string | null,
  moderationFilter?: ModerationFilter,
) =>
  useQuery<PagedReviews>({
    queryKey: ["admin", "reviews", after ?? null, moderationFilter ?? "all"],
    queryFn: async () => {
      const filter = moderationFilterInput(moderationFilter);
      const data = await graphqlClient.request<{
        productReviews?: {
          items: RawProductReview[];
          hasNextPage?: boolean;
          endCursor?: string;
        };
      }>(GET_PRODUCT_REVIEWS_ADMIN, {
        after: after ?? null,
        filter: filter ?? null,
      });
      return {
        items: (data.productReviews?.items ?? []).map(mapReview),
        hasNextPage: data.productReviews?.hasNextPage ?? false,
        endCursor: data.productReviews?.endCursor ?? "",
      };
    },
    staleTime: 2 * 60 * 1000,
  });

const GET_PRODUCT_REVIEWS_BY_PRODUCT = gql`
  query GetProductReviewsByProduct($productId: Int!) {
    productReviews(
      first: 100
      filter: { ProductID: { eq: $productId } }
      orderBy: { ReviewDate: DESC }
    ) {
      items {
        ProductReviewID
        ProductID
        ReviewerName
        ReviewDate
        Rating
        Comments
        HelpfulVotes
        UserID
        IsModerated
        ModerationStatus
        ModerationConfidence
        ModerationReason
        productReviewReplies {
          items {
            ProductReviewReplyID
            Reply
            RepliedBy
            ReplyDate
          }
        }
      }
      hasNextPage
      endCursor
    }
  }
`;

/** Fetches ALL reviews for a specific product using a server-side filter. */
export const useAdminReviewsByProduct = (productId: number | null) =>
  useQuery<PagedReviews>({
    queryKey: ["admin", "reviews", "byProduct", productId],
    enabled: productId !== null,
    queryFn: async () => {
      const data = await graphqlClient.request<{
        productReviews?: {
          items: RawProductReview[];
          hasNextPage?: boolean;
          endCursor?: string;
        };
      }>(GET_PRODUCT_REVIEWS_BY_PRODUCT, { productId });
      return {
        items: (data.productReviews?.items ?? []).map(mapReview),
        hasNextPage: data.productReviews?.hasNextPage ?? false,
        endCursor: data.productReviews?.endCursor ?? "",
      };
    },
    staleTime: 2 * 60 * 1000,
  });

const patchModeration = async (
  id: string,
  approve: boolean,
  operation: string,
): Promise<void> => {
  const res = await dabFetch(
    `${getRestApiUrl()}/ProductReview/ProductReviewID/${id}`,
    {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        IsModerated: approve,
        ModerationStatus: approve ? "approved" : "rejected",
        ModerationConfidence: null,
        ModerationReason: approve ? "staff:approve" : "staff:reject",
      }),
    },
  );
  if (!res.ok) {
    throw new Error(`${operation} failed: ${res.status}`);
  }
};

/** Publish the review: approve it and clear any automated hold. */
export const approveReview = (id: string): Promise<void> =>
  patchModeration(id, true, "approveReview");

/** Hide the review from customers (staff rejection of spam, abuse or personal data). */
export const rejectReview = (id: string): Promise<void> =>
  patchModeration(id, false, "rejectReview");

/** POST a staff reply for the given review. Returns the new reply record. */
export const submitReply = async (
  reviewId: string,
  replyText: string,
  repliedBy = "AdventureWorks Team",
): Promise<RawReviewReply> => {
  const res = await dabFetch(`${getRestApiUrl()}/ProductReviewReply`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      ProductReviewID: parseInt(reviewId, 10),
      Reply: replyText,
      RepliedBy: repliedBy,
    }),
  });
  if (!res.ok) {
    throw new Error(`submitReply failed: ${res.status}`);
  }
  const json = await res.json();
  // DAB REST POST returns { value: [record] }
  return (json.value?.[0] ?? json) as RawReviewReply;
};

/** PATCH an existing staff reply. Returns the updated reply record. */
export const updateReply = async (
  replyId: number,
  replyText: string,
): Promise<RawReviewReply> => {
  const res = await dabFetch(
    `${getRestApiUrl()}/ProductReviewReply/ProductReviewReplyID/${replyId}`,
    {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ Reply: replyText }),
    },
  );
  if (!res.ok) {
    throw new Error(`updateReply failed: ${res.status}`);
  }
  const json = await res.json();
  return (json.value?.[0] ?? json) as RawReviewReply;
};

/**
 * Delete a review and all its replies from the database.
 * Replies must be deleted first to satisfy the FK constraint.
 */
export const deleteReview = async (id: string): Promise<void> => {
  const restBase = getRestApiUrl();

  // 1. Fetch existing replies by ProductReviewID
  const repliesRes = await dabFetch(
    `${restBase}/ProductReviewReply?$filter=ProductReviewID eq ${id}`,
  );
  if (repliesRes.ok) {
    const repliesJson = await repliesRes.json();
    const replies: Array<{ ProductReviewReplyID: number }> =
      repliesJson.value ?? [];
    // 2. Delete each reply by PK
    await Promise.all(
      replies.map((r) =>
        dabFetch(
          `${restBase}/ProductReviewReply/ProductReviewReplyID/${r.ProductReviewReplyID}`,
          { method: "DELETE" },
        ),
      ),
    );
  }

  // 3. Delete the review itself
  const reviewRes = await dabFetch(
    `${restBase}/ProductReview/ProductReviewID/${id}`,
    { method: "DELETE" },
  );
  if (!reviewRes.ok) {
    throw new Error(`deleteReview failed: ${reviewRes.status}`);
  }
};

/** Lightweight count of reviews awaiting a decision (pending, or held by the Decisions gate). */
const useReviewModerationCount = (
  key: string,
  filter: Record<string, unknown>,
) =>
  useQuery<number | null>({
    queryKey: ["admin", "reviews", key],
    queryFn: async () => {
      let total = 0;
      let cursor: string | null = null;
      do {
        const data = await graphqlClient.request<{
          productReviews?: {
            items: { ProductReviewID: number }[];
            hasNextPage?: boolean;
            endCursor?: string;
          };
        }>(
          gql`
            query CountPendingReviews(
              $after: String
              $filter: ProductReviewFilterInput
            ) {
              productReviews(first: 100, after: $after, filter: $filter) {
                items {
                  ProductReviewID
                }
                hasNextPage
                endCursor
              }
            }
          `,
          { after: cursor, filter },
        );
        const page = data.productReviews;
        total += page?.items?.length ?? 0;
        cursor = page?.hasNextPage ? (page.endCursor ?? null) : null;
      } while (cursor);
      return total;
    },
    staleTime: 5 * 60 * 1000,
  });

export const useReviewPendingCount = () =>
  useReviewModerationCount("pendingCount", PENDING_FILTER);

/** Count of reviews the Azure OpenAI Decisions gate held for staff review. */
export const useReviewHeldCount = () =>
  useReviewModerationCount("heldCount", {
    ModerationStatus: { eq: "held" },
  });

/** Fetch all pending (unmoderated) reviews that do not yet have a staff reply. */
export const fetchAllPendingReviewsWithoutReply = async (): Promise<
  AdminReview[]
> => {
  const allPending: AdminReview[] = [];
  let cursor: string | null = null;

  do {
    const data = await graphqlClient.request<{
      productReviews?: {
        items: RawProductReview[];
        hasNextPage?: boolean;
        endCursor?: string;
      };
    }>(GET_PRODUCT_REVIEWS_ADMIN, {
      after: cursor,
      filter: PENDING_FILTER,
    });

    const page = data.productReviews;
    const mapped = (page?.items ?? []).map(mapReview);
    allPending.push(...mapped);
    cursor = page?.hasNextPage ? (page.endCursor ?? null) : null;
  } while (cursor);

  return allPending.filter((r) => !r.existingReply);
};

/** Count pending (unmoderated) reviews that do not yet have a staff reply. */
export const useReviewPendingWithoutReplyCount = () =>
  useQuery<number | null>({
    queryKey: ["admin", "reviews", "pendingWithoutReplyCount"],
    queryFn: async () => {
      const items = await fetchAllPendingReviewsWithoutReply();
      return items.length;
    },
    staleTime: 5 * 60 * 1000,
  });
