import { describe, expect, it } from "vitest";
import { changedStock } from "./inventory";

describe("changedStock", () => {
  const records = [
    { LocationID: 1, Quantity: 284 },
    { LocationID: 6, Quantity: 265 },
    { LocationID: 50, Quantity: 212 },
  ];

  it("returns only edited locations, including non-primary ones", () => {
    expect(changedStock(records, { 1: "284", 6: "300", 50: "0" })).toEqual([
      { locationId: 6, quantity: 300 },
      { locationId: 50, quantity: 0 },
    ]);
  });

  it("ignores locations without an edit", () => {
    expect(changedStock(records, {})).toEqual([]);
  });
});
