import { readFileSync } from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";
import { Scopes } from "@/lib/permissions";
import { DEMO_PERSONAS, personaForRole, personaLoginUrl, personaWithScope } from "@/lib/personas";
import { ALL_NAV_ITEMS, NAV_ACTIONS, NAV_SECTIONS } from "./navConfig";
import { findItemById, findNavLocation, getLanding, isAllowed, quickFindScore } from "./navLocation";

// Routes that are deliberately not navigation destinations.
const UNLISTED_ROUTES = new Set(["/login", "/oauth/callback", "/", "/search", "*", "/utilities"]);

function canFor(role: string) {
  const scopes = personaForRole(role)!.scopes;
  return (scope: string) => scopes.includes(scope);
}

function lockedItemIds(role: string): string[] {
  const can = canFor(role);
  return ALL_NAV_ITEMS.filter((i) => !isAllowed(i.access, can)).map((i) => i.id).sort();
}

describe("navigation model", () => {
  it("gives every routed page a home in the navigation", () => {
    const appSource = readFileSync(path.resolve(__dirname, "../App.tsx"), "utf8");
    const routes = [...appSource.matchAll(/path="([^"]+)"/g)].map((m) => m[1]);
    const orphans = routes.filter((r) => !UNLISTED_ROUTES.has(r) && !findNavLocation(r.replace(/:\w+/g, "1")));
    expect(routes.length).toBeGreaterThan(20);
    expect(orphans).toEqual([]);
  });

  it("uses unique item ids and points actions and start-here chips at real items", () => {
    const ids = ALL_NAV_ITEMS.map((i) => i.id);
    expect(new Set(ids).size).toBe(ids.length);
    for (const persona of DEMO_PERSONAS) {
      for (const id of persona.startHere) expect(findItemById(id), `${persona.role}: ${id}`).toBeDefined();
    }
    for (const action of NAV_ACTIONS) {
      expect(findNavLocation(action.to.split("?")[0]), action.id).not.toBeNull();
    }
  });

  it.each([
    ["/products", "catalog", "products", false],
    ["/product/42", "catalog", "products", true],
    ["/orders/43659", "sales", "orders", true],
    ["/customers/29825", "sales", "customers", true],
    ["/stale-carts", "sales", "cart-recovery", false],
    ["/warehouse", "operations", "warehouse", false],
    ["/shopping-simulator", "sales", "shopping-simulator", false],
    ["/inventory-transactions", "insights", "inventory-transactions", false],
    ["/finance", "finance", "finance", false],
    ["/currencies", "system", "currencies", false],
  ])("locates %s in %s › %s", (pathname, section, item, isDetail) => {
    const location = findNavLocation(pathname);
    expect(location?.section.id).toBe(section);
    expect(location?.item.id).toBe(item);
    expect(location?.isDetail).toBe(isDetail);
  });

  it("does not treat a sibling prefix as a match", () => {
    expect(findNavLocation("/productsx")).toBeNull();
    expect(findNavLocation("/")).toBeNull();
  });
});

describe("persona lock states", () => {
  it("shows Ken everything", () => {
    expect(lockedItemIds("executive-admin")).toEqual([]);
  });

  it("locks only Finance, People and executive pages for Jean", () => {
    expect(lockedItemIds("it-admin").sort()).toEqual(
      ["ai-quality", "finance", "monitoring", "people-assistant", "people-compensation", "people-departments", "people-employees", "people-recruiting", "people-staffing", "people-time",
        "business-reviews", "executive-advisor", "recommendations", "organizational-memory"].sort(),
    );
  });

  it("lands collaboration roles on their inbox and leaves other roles locked", () => {
    const executive = NAV_SECTIONS.find(section => section.id === "executive")!;
    for (const role of ["it-admin", "finance-admin", "hr-admin"]) {
      expect(getLanding(executive, canFor(role))).toEqual({ to: "/executive/collaboration", locked: false });
    }
    for (const role of ["sales-admin", "marketing-admin", "inventory-admin"]) {
      expect(getLanding(executive, canFor(role)).locked).toBe(true);
    }
    expect(DEMO_PERSONAS.filter(person => person.scopes.includes(Scopes.CollaborationDiagnostics))
      .map(person => person.firstName)).toEqual(["Jean"]);
  });

  it("opens Finance only to Ken and Wendy", () => {
    const finance = findItemById("finance")!;
    const allowed = DEMO_PERSONAS.filter((p) => isAllowed(finance.access, canFor(p.role))).map((p) => p.firstName);
    expect(allowed.sort()).toEqual(["Ken", "Wendy"]);
  });

  it("opens Monitoring only to Ken", () => {
    const monitoring = findItemById("monitoring")!;
    const allowed = DEMO_PERSONAS.filter((p) => isAllowed(monitoring.access, canFor(p.role))).map((p) => p.firstName);
    expect(allowed).toEqual(["Ken"]);
  });

  it("keeps the specialist personas inside their own areas", () => {
    expect(lockedItemIds("sales-admin")).toEqual(
      expect.arrayContaining(["finance", "generate-order", "inventory-transactions", "warehouse"]),
    );
    expect(lockedItemIds("sales-admin")).not.toContain("orders");
    expect(lockedItemIds("marketing-admin")).toEqual(expect.arrayContaining(["orders", "finance"]));
    expect(lockedItemIds("marketing-admin")).not.toContain("auto-promotions");
    expect(lockedItemIds("inventory-admin")).toEqual(expect.arrayContaining(["orders", "customers", "reports"]));
    expect(lockedItemIds("inventory-admin")).not.toContain("inventory-transactions");
  });

  it("opens People to Paula and Ken, Compensation included, and locks Paula out of sales and Finance", () => {
    const people = NAV_SECTIONS.find((s) => s.id === "people")!;
    for (const role of ["hr-admin", "executive-admin"]) {
      const locked = lockedItemIds(role);
      for (const item of people.items) expect(locked, `${role}: ${item.id}`).not.toContain(item.id);
    }
    expect(lockedItemIds("hr-admin")).toEqual(expect.arrayContaining(["orders", "customers", "finance", "reports"]));
    expect(canFor("executive-admin")(Scopes.PeopleWrite)).toBe(false);
    const allowed = DEMO_PERSONAS.filter((p) => !lockedItemIds(p.role).includes("people-employees")).map((p) => p.firstName);
    expect(allowed.sort()).toEqual(["Ken", "Paula"]);
  });

  it("lands each persona on a page it can open, or marks the section locked", () => {
    const finance = NAV_SECTIONS.find((s) => s.id === "finance")!;
    const insights = NAV_SECTIONS.find((s) => s.id === "insights")!;
    expect(getLanding(finance, canFor("it-admin")).locked).toBe(true);
    expect(getLanding(finance, canFor("finance-admin"))).toEqual({ to: "/finance", locked: false });
    expect(getLanding(insights, canFor("inventory-admin"))).toEqual({ to: "/inventory-transactions", locked: false });
  });
});

describe("persona suggestions", () => {
  it.each([
    [Scopes.FinanceRead, undefined, "Wendy"],
    [Scopes.PeopleRead, undefined, "Paula"],
    [Scopes.PeoplePayRead, undefined, "Paula"],
    [Scopes.MonitoringRead, undefined, "Ken"],
    [Scopes.OrdersRead, undefined, "Brian"],
    [Scopes.OrdersRead, "sales-admin", "Jean"],
    [Scopes.ManufacturingRead, undefined, "Sheela"],
    [Scopes.InventoryRead, "inventory-admin", "Jean"],
    [Scopes.AdminWrite, undefined, "Jean"],
  ])("suggests the right persona for %s", (scope, exclude, firstName) => {
    expect(personaWithScope(scope, exclude)?.firstName).toBe(firstName);
  });

  it("builds a login URL that preselects the persona and returns to the page", () => {
    const url = personaLoginUrl(personaForRole("finance-admin")!, "/finance?tab=ledger");
    const params = new URL(url, "https://portal.test").searchParams;
    expect(params.get("persona")).toBe("finance-admin");
    expect(params.get("returnTo")).toBe("/finance?tab=ledger");
  });
});

describe("Quick Find ranking", () => {
  const score = (id: string, search: string) => {
    const item = findItemById(id)!;
    const section = NAV_SECTIONS.find((s) => s.items.includes(item))!;
    return quickFindScore(item.label, search, [section.label, item.description ?? "", ...(item.keywords ?? [])]);
  };

  it("uses labels as unique cmdk values", () => {
    const labels = [...ALL_NAV_ITEMS, ...NAV_ACTIONS].map((i) => i.label);
    expect(new Set(labels).size).toBe(labels.length);
  });

  it("matches whole substrings, not scattered letters", () => {
    expect(score("loss-makers", "loss")).toBe(1);
    expect(score("categories", "loss")).toBe(0);
    expect(score("reviews", "loss")).toBe(0);
  });

  it("ranks label hits above keyword hits and requires every word", () => {
    expect(score("orders", "receipts")).toBeGreaterThan(0);
    expect(score("orders", "orders")).toBeGreaterThan(score("orders", "receipts"));
    expect(score("orders", "receipts zebra")).toBe(0);
  });
});
