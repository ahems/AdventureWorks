import { Scopes } from "@/lib/permissions";

/**
 * Seeded AdventureWorks employees used to demonstrate the Business Management Portal.
 * Credentials are seeded by seed-job/seed-database.ps1 ($demoLogins); each role's
 * scopes mirror api-mcp/AdventureWorks/Auth/ApplicationRoles.cs (the source of truth).
 */
export interface DemoPersona {
  role: string;
  roleLabel: string;
  /** Shorter role text for the login tile when `roleLabel` is long, e.g. "HR". */
  tileLabel?: string;
  name: string;
  firstName: string;
  jobTitle: string;
  email: string;
  password: string;
  /** One line describing what this persona can do in the portal. */
  summary: string;
  /** Nav item ids to feature first on the dashboard. */
  startHere: string[];
  scopes: readonly string[];
}

const COMMON = [Scopes.ProductsRead, Scopes.AdminRead, "mcp.access", "realtime.connect"] as const;

export const DEMO_PERSONAS: readonly DemoPersona[] = [
  {
    role: "executive-admin",
    roleLabel: "Executive",
    name: "Ken Sánchez",
    firstName: "Ken",
    jobTitle: "Chief Executive Officer",
    email: "ken0@adventure-works.com",
    password: "Admin1234!",
    summary: "Leads business reviews, endorses recommendations and manages organizational memory.",
    startHere: ["business-reviews", "executive-advisor", "recommendations"],
    scopes: [
      ...COMMON, Scopes.SalesRead, Scopes.CustomersRead, Scopes.CustomersWrite, Scopes.InventoryRead,
      Scopes.ManufacturingRead, Scopes.OrdersRead, Scopes.OrdersWrite, Scopes.AdminWrite, Scopes.McpAdmin,
      Scopes.MonitoringRead, Scopes.MonitoringWrite, Scopes.FinanceRead, Scopes.FinanceWrite,
      Scopes.PeopleRead, Scopes.PeoplePayRead,
      Scopes.ExecutiveRead, Scopes.ExecutiveWrite, Scopes.ExecutiveApprove,
      Scopes.MemoryRead, Scopes.MemoryManage, Scopes.CollaborationRead,
    ],
  },
  {
    role: "it-admin",
    roleLabel: "IT Admin",
    name: "Jean Trenary",
    firstName: "Jean",
    jobTitle: "Information Services Manager",
    email: "jean0@adventure-works.com",
    password: "ItAdmin1234!",
    summary: "Runs the online shop and inspects sanitized collaboration diagnostics.",
    startHere: ["orders", "order-pipeline", "agent-collaboration"],
    scopes: [
      ...COMMON, Scopes.SalesRead, Scopes.CustomersRead, Scopes.CustomersWrite, Scopes.InventoryRead,
      Scopes.ManufacturingRead, Scopes.OrdersRead, Scopes.OrdersWrite, Scopes.AdminWrite,
      Scopes.CollaborationRead, Scopes.CollaborationDiagnostics,
    ],
  },
  {
    role: "finance-admin",
    roleLabel: "Finance",
    name: "Wendy Kahn",
    firstName: "Wendy",
    jobTitle: "Finance Manager",
    email: "wendy0@adventure-works.com",
    password: "Finance1234!",
    summary: "Cash ledger, AI Finance Manager and Finance review decisions.",
    startHere: ["finance", "agent-collaboration", "product-profitability"],
    scopes: [
      ...COMMON, Scopes.SalesRead, Scopes.CustomersRead, Scopes.OrdersRead, Scopes.InventoryRead,
      Scopes.ManufacturingRead, Scopes.FinanceRead, Scopes.FinanceWrite, Scopes.CollaborationRead,
    ],
  },
  {
    role: "sales-admin",
    roleLabel: "Sales",
    name: "Brian Welcker",
    firstName: "Brian",
    jobTitle: "Vice President of Sales",
    email: "brian3@adventure-works.com",
    password: "Sales1234!",
    summary: "Orders, customers, B2B stores and sales reports; no data generation.",
    startHere: ["orders", "customers", "reports"],
    scopes: [...COMMON, Scopes.SalesRead, Scopes.CustomersRead, Scopes.CustomersWrite, Scopes.OrdersRead],
  },
  {
    role: "marketing-admin",
    roleLabel: "Marketing",
    name: "David Bradley",
    firstName: "David",
    jobTitle: "Marketing Manager",
    email: "david0@adventure-works.com",
    password: "Marketing1234!",
    summary: "Promotions, catalog content and AI generators; no order data.",
    startHere: ["promotions", "auto-promotions", "products"],
    scopes: [...COMMON, Scopes.SalesRead, Scopes.CustomersRead, Scopes.CustomersWrite, Scopes.AdminWrite],
  },
  {
    role: "inventory-admin",
    roleLabel: "Purchasing",
    name: "Sheela Word",
    firstName: "Sheela",
    jobTitle: "Purchasing Manager",
    email: "sheela0@adventure-works.com",
    password: "Purchasing1234!",
    summary: "Stock movements and fulfilment status; no sales or customer data.",
    startHere: ["inventory-transactions", "warehouse", "products"],
    scopes: [...COMMON, Scopes.InventoryRead, Scopes.ManufacturingRead],
  },
  {
    role: "hr-admin",
    roleLabel: "Human Resources",
    tileLabel: "HR",
    name: "Paula Barreto de Mattos",
    firstName: "Paula",
    jobTitle: "Human Resources Manager",
    email: "paula0@adventure-works.com",
    password: "People1234!",
    summary: "Staff, timecards, rosters, pay and the AI HR Assistant; no sales or Finance.",
    startHere: ["people-time", "people-assistant", "agent-collaboration"],
    scopes: [
      ...COMMON, Scopes.PeopleRead, Scopes.PeopleWrite, Scopes.PeoplePayRead, Scopes.PeoplePayWrite,
      Scopes.CollaborationRead,
    ],
  },
];

const ROLE_LABELS: Record<string, string> = {
  "operations-admin": "Operations",
  ...Object.fromEntries(DEMO_PERSONAS.map((p) => [p.role, p.roleLabel])),
};

export function personaForRole(role: string | undefined | null): DemoPersona | undefined {
  return DEMO_PERSONAS.find((p) => p.role === role);
}

const AVATAR_COLOURS = [
  "bg-doodle-green",
  "bg-doodle-blue",
  "bg-violet-600",
  "bg-orange-500",
  "bg-doodle-accent",
  "bg-amber-600",
  "bg-teal-600",
];

/** Stable avatar colour per persona, shared by the login picker and the user menu. */
export function personaAvatarClass(role: string | undefined | null): string {
  const index = DEMO_PERSONAS.findIndex((p) => p.role === role);
  return index < 0 ? "bg-doodle-green" : AVATAR_COLOURS[index % AVATAR_COLOURS.length];
}

/** Friendly label for an application role, e.g. "finance-admin" → "Finance". */
export function roleLabel(role: string | undefined | null): string {
  return (role && ROLE_LABELS[role]) || role || "Employee";
}

// A denied page suggests the specialist who owns that area (Brian for orders, Sheela for
// stock, Wendy for Finance, Paula for People); otherwise the broad shop persona first and the CEO last.
const SCOPE_SPECIALISTS: Record<string, string> = {
  [Scopes.OrdersRead]: "sales-admin",
  [Scopes.SalesRead]: "sales-admin",
  [Scopes.CustomersRead]: "sales-admin",
  [Scopes.InventoryRead]: "inventory-admin",
  [Scopes.ManufacturingRead]: "inventory-admin",
  [Scopes.FinanceRead]: "finance-admin",
  [Scopes.PeopleRead]: "hr-admin",
  [Scopes.PeopleWrite]: "hr-admin",
  [Scopes.PeoplePayRead]: "hr-admin",
  [Scopes.PeoplePayWrite]: "hr-admin",
};
const SUGGESTION_ORDER = ["it-admin", "finance-admin", "sales-admin", "marketing-admin", "inventory-admin", "hr-admin", "executive-admin"];

/** The demo persona to suggest when the current user lacks `scope`. */
export function personaWithScope(scope: string, excludeRole?: string): DemoPersona | undefined {
  const specialist = SCOPE_SPECIALISTS[scope];
  return [specialist, ...SUGGESTION_ORDER]
    .filter((role): role is string => Boolean(role))
    .map((role) => personaForRole(role)!)
    .find((p) => p.role !== excludeRole && p.scopes.includes(scope));
}

/** Login URL that pre-selects a persona and returns to `returnTo` after sign-in. */
export function personaLoginUrl(persona: DemoPersona, returnTo?: string): string {
  const params = new URLSearchParams({ persona: persona.role });
  if (returnTo) params.set("returnTo", returnTo);
  return `/login?${params.toString()}`;
}
