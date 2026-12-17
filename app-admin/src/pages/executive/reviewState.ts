import type { Actor, Review } from "@/services/businessReviews";

const closed = ["Completed", "Cancelled", "Expired", "Declined", "Rejected", "Failed"];
export const waitingTasks = ["AwaitingConsent", "AwaitingDecision"];
export const ready = (review: Review) => ["Ready", "Partial"].includes(review.status);
export const canFollowUp = (review: Review) => review.origin === "Executive"
  ? ready(review) || review.status === "Completed"
  : review.escalated && review.status === "Completed";
export const expired = (review: Review) => !(Date.parse(review.expiresAt) > Date.now());

export function stage(review: Review) {
  if (closed.includes(review.status) || expired(review)) return "Closed";
  if (review.status.startsWith("Awaiting") || ready(review) ||
    review.tasks.some(task => waitingTasks.includes(task.status))) return "Waiting";
  return "Active";
}

export function needsDecision(review: Review, actor: Actor) {
  if (stage(review) === "Closed") return false;
  return (review.status === "AwaitingApproval" && review.origin === actor)
    || (actor === "Executive" && review.origin === actor && ready(review))
    || review.tasks.some(task => task.department === actor && waitingTasks.includes(task.status));
}
