import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";

vi.mock("@/services/dabAuth", () => ({
  hasSession: () => true,
  getValidAccessToken: async () => "dab-token",
  getDabRole: () => "marketing-admin",
  refreshAccessToken: vi.fn(),
  getTabAuthorizationGeneration: () => 1,
  isTabAuthorizationGenerationCurrent: () => true,
}));

import {
  approveReview,
  moderationFilterInput,
  rejectReview,
} from "@/hooks/useAdminReviews";
import ModerationOutcomeBadge from "@/components/ModerationOutcomeBadge";

const fetchMock = vi.fn(async (_url: RequestInfo | URL, _init?: RequestInit) => Response.json({ value: [] }));

describe("review moderation outcomes", () => {
  beforeEach(() => {
    fetchMock.mockClear();
    vi.stubGlobal("fetch", fetchMock);
    (window as unknown as { APP_CONFIG: object }).APP_CONFIG = {
      API_URL: "http://dab.test/graphql",
    };
  });

  afterEach(() => {
    delete (window as unknown as { APP_CONFIG?: object }).APP_CONFIG;
  });

  it("keeps held and rejected reviews out of the pending tab and gives them their own tabs", () => {
    expect(moderationFilterInput("unmoderated")).toEqual({
      and: [
        { IsModerated: { eq: false } },
        { ModerationStatus: { eq: "pending" } },
      ],
    });
    expect(moderationFilterInput("held")).toEqual({
      ModerationStatus: { eq: "held" },
    });
    expect(moderationFilterInput("rejected")).toEqual({
      ModerationStatus: { eq: "rejected" },
    });
    expect(moderationFilterInput("all")).toBeUndefined();
  });

  it("staff approval clears an automated hold and rejection hides the review", async () => {
    await approveReview("7");
    await rejectReview("8");

    const bodies = fetchMock.mock.calls.map(([url, init]) => [
      String(url),
      JSON.parse(String((init as RequestInit).body)),
    ]);
    expect(bodies).toEqual([
      [
        "http://dab.test/api/ProductReview/ProductReviewID/7",
        {
          IsModerated: true,
          ModerationStatus: "approved",
          ModerationConfidence: null,
          ModerationReason: "staff:approve",
        },
      ],
      [
        "http://dab.test/api/ProductReview/ProductReviewID/8",
        {
          IsModerated: false,
          ModerationStatus: "rejected",
          ModerationConfidence: null,
          ModerationReason: "staff:reject",
        },
      ],
    ]);
  });

  it("explains why the Decisions gate held a review", () => {
    render(
      <ModerationOutcomeBadge
        review={{
          moderationStatus: "held",
          moderationReason: "decision:low-confidence",
          moderationConfidence: 0.6234,
        }}
      />,
    );
    expect(
      screen.getByText("Held: AI was not confident (62% confidence)"),
    ).toBeInTheDocument();
  });
});
