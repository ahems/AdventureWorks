import { Ban, ShieldAlert } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import type { AdminReview } from "@/hooks/useAdminReviews";

const REASON_LABELS: Record<string, string> = {
  "decision:hold": "AI flagged as borderline",
  "decision:low-confidence": "AI was not confident",
  "decision:refused": "AI declined to classify",
  "decision:unavailable": "AI gate unavailable",
  "decision:reject": "AI rejected as spam, abuse or personal data",
  "staff:reject": "Rejected by staff",
};

const describeModerationOutcome = (
  review: Pick<AdminReview, "moderationReason" | "moderationConfidence">,
): string => {
  const reason = review.moderationReason
    ? (REASON_LABELS[review.moderationReason] ?? review.moderationReason)
    : "No reason recorded";
  return review.moderationConfidence === null
    ? reason
    : `${reason} (${Math.round(review.moderationConfidence * 100)}% confidence)`;
};

/** Badge for a review the Azure OpenAI Decisions gate (or staff) held or rejected. */
const ModerationOutcomeBadge = ({
  review,
}: {
  review: Pick<
    AdminReview,
    "moderationStatus" | "moderationReason" | "moderationConfidence"
  >;
}) => {
  const held = review.moderationStatus === "held";
  return (
    <Badge
      variant="outline"
      title={describeModerationOutcome(review)}
      className={`font-doodle text-xs ${
        held
          ? "text-orange-600 border-orange-500/50"
          : "text-doodle-accent border-doodle-accent/50"
      }`}
    >
      {held ? (
        <ShieldAlert className="w-3 h-3 mr-1" />
      ) : (
        <Ban className="w-3 h-3 mr-1" />
      )}
      {held ? "Held" : "Rejected"}: {describeModerationOutcome(review)}
    </Badge>
  );
};

export default ModerationOutcomeBadge;
