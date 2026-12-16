import { describe, expect, it } from "vitest";
import {
  approveLabel,
  formatCountdown,
  handoffLabel,
  isAdvisory,
  proposalParameters,
  remainingShutoffHours,
  reviewBlockedReason,
} from "@/lib/financeAgent";

const NOW = Date.parse("2025-01-01T00:00:00Z");

describe("finance agent proposals", () => {
  it("treats non-executable or advisory proposals as acknowledge-only", () => {
    expect(isAdvisory({ executable: false, kind: "change_product_list_price" })).toBe(true);
    expect(isAdvisory({ executable: true, kind: "advisory" })).toBe(true);
    expect(approveLabel({ executable: false, kind: "advisory" })).toBe("Acknowledge");
    expect(approveLabel({ executable: true, kind: "discontinue_product" })).toBe("Approve");
  });

  it("labels hand-off targets", () => {
    expect(handoffLabel("hr-agent")).toBe("AI HR Assistant");
    expect(handoffLabel("legal_team")).toBe("Legal team");
    expect(handoffLabel(null)).toBeNull();
  });

  it("reads parameters from the object or the JSON string", () => {
    expect(proposalParameters({ parameters: { productId: 7 } })).toEqual({ productId: 7 });
    expect(proposalParameters({ parametersJson: '{"storeId":3}' })).toEqual({ storeId: 3 });
    expect(proposalParameters({ parametersJson: "not json" })).toEqual({});
  });

  it("formats a display-only expiry countdown", () => {
    expect(formatCountdown(new Date(NOW + (23 * 60 + 5) * 60_000).toISOString(), NOW)).toBe("23h 05m");
    expect(formatCountdown(new Date(NOW + 9 * 60_000).toISOString(), NOW)).toBe("9m");
    expect(formatCountdown(new Date(NOW - 1000).toISOString(), NOW)).toBe("expired");
    expect(formatCountdown(null, NOW)).toBeNull();
  });
});

describe("finance agent review gating", () => {
  it("explains why a review cannot start", () => {
    expect(reviewBlockedReason({ mode: 2 }, [], false)).toMatch(/finance\.write/);
    expect(reviewBlockedReason(undefined, [], true)).toMatch(/Loading/);
    expect(reviewBlockedReason({ mode: 0 }, [], true)).toMatch(/Off/);
    expect(reviewBlockedReason({ mode: 1 }, [{ status: "running" }], true)).toMatch(/already/);
    expect(reviewBlockedReason({ mode: 1 }, [{ status: "completed" }], true)).toBeNull();
  });

  it("keeps the remaining auto-shutoff within 1–72 hours", () => {
    expect(remainingShutoffHours(new Date(NOW + 90 * 60_000).toISOString(), NOW)).toBe(2);
    expect(remainingShutoffHours(new Date(NOW + 100 * 3_600_000).toISOString(), NOW)).toBe(72);
    expect(remainingShutoffHours(new Date(NOW - 1000).toISOString(), NOW)).toBeUndefined();
    expect(remainingShutoffHours(null, NOW)).toBeUndefined();
  });
});
