import type { LucideIcon } from "lucide-react";
import {
  Activity,
  BarChart3,
  Bot,
  Boxes,
  BriefcaseBusiness,
  CalendarClock,
  CalendarRange,
  Clock,
  ContactRound,
  Database,
  DollarSign,
  ExternalLink,
  FolderOpen,
  Gauge,
  Globe,
  HandCoins,
  History,
  Landmark,
  LineChart,
  Package,
  PackageCheck,
  Settings2,
  ShoppingBag,
  ShoppingCart,
  Snail,
  Sparkles,
  Star,
  Store,
  Tag,
  TrendingDown,
  TrendingUp,
  Users,
  Wand2,
  Workflow,
} from "lucide-react";
import { Scopes } from "@/lib/permissions";
import { buildInspectorUrl, getApiMcpUrl, getDabMcpUrl } from "@/lib/utils";

export interface NavAccess {
  scope: string;
  /** Short reason shown on locked items, e.g. "Requires the Finance role". */
  hint: string;
  /** Used in the denial page title: "{area} access required". */
  area: string;
}

export interface NavItem {
  id: string;
  /** Tab text; the page <h1> and breadcrumb use the same label. */
  label: string;
  /** Internal route. */
  to?: string;
  /** External target resolved at runtime; an empty result omits the item. */
  href?: () => string;
  icon: LucideIcon;
  description: string;
  ai?: boolean;
  access?: NavAccess;
  /** Route prefixes that also belong to this item, e.g. detail pages. */
  alsoMatches?: string[];
  keywords?: string[];
}

export type SectionId = "catalog" | "sales" | "operations" | "insights" | "finance" | "people" | "executive" | "system";

export interface NavSection {
  id: SectionId;
  label: string;
  icon: LucideIcon;
  description: string;
  /** Preferred landing; falls back to the first accessible item. */
  landing: string;
  items: NavItem[];
}

export interface NavAction {
  id: string;
  label: string;
  to: string;
  icon: LucideIcon;
  description: string;
  access?: NavAccess;
}

export const NAV_ACCESS = {
  orders: { scope: Scopes.OrdersRead, hint: "Requires order access", area: "Orders" },
  customers: { scope: Scopes.CustomersRead, hint: "Requires customer access", area: "Customer" },
  sales: { scope: Scopes.SalesRead, hint: "Requires sales reporting access", area: "Sales reporting" },
  inventory: { scope: Scopes.InventoryRead, hint: "Requires inventory access", area: "Inventory" },
  warehouse: { scope: Scopes.ManufacturingRead, hint: "Requires warehouse access", area: "Warehouse" },
  adminWrite: { scope: Scopes.AdminWrite, hint: "Requires data-generation access", area: "Data generation" },
  finance: { scope: Scopes.FinanceRead, hint: "Requires the Finance role", area: "Finance" },
  monitoring: { scope: Scopes.MonitoringRead, hint: "Requires the Executive role", area: "Executive" },
  people: { scope: Scopes.PeopleRead, hint: "Requires the HR role", area: "People" },
  peopleWrite: { scope: Scopes.PeopleWrite, hint: "Requires the HR role", area: "People" },
  peoplePay: { scope: Scopes.PeoplePayRead, hint: "Requires pay access (HR or Executive)", area: "Compensation" },
  executive: { scope: Scopes.ExecutiveRead, hint: "Requires the Executive role", area: "Executive" },
  advisor: { scope: Scopes.ExecutiveWrite, hint: "Requires review creation access", area: "Executive" },
  memory: { scope: Scopes.MemoryRead, hint: "Requires organizational memory access", area: "Organizational memory" },
  collaboration: { scope: Scopes.CollaborationRead, hint: "Requires collaboration access", area: "Collaboration" },
} satisfies Record<string, NavAccess>;

const access = NAV_ACCESS;

export const NAV_SECTIONS: NavSection[] = [
  {
    id: "catalog",
    label: "Catalog",
    icon: Package,
    description: "What we sell and how it is presented",
    landing: "/products",
    items: [
      {
        id: "products", label: "Products", to: "/products", icon: Package,
        description: "Browse and edit the catalog, images and translations",
        alsoMatches: ["/product/", "/category/"], keywords: ["catalog", "bikes", "sku", "items"],
      },
      {
        id: "categories", label: "Categories", to: "/categories", icon: FolderOpen,
        description: "Manage the category and subcategory hierarchy",
        keywords: ["subcategories", "hierarchy", "taxonomy"],
      },
      {
        id: "reviews", label: "Reviews", to: "/reviews", icon: Star,
        description: "Moderate customer reviews with AI assistance",
        keywords: ["moderation", "ratings", "feedback"],
      },
    ],
  },
  {
    id: "sales",
    label: "Sales",
    icon: ShoppingBag,
    description: "Selling, buyers and offers",
    landing: "/orders",
    items: [
      {
        id: "orders", label: "Orders", to: "/orders", icon: ShoppingBag,
        description: "Search, inspect and manage sales orders",
        access: access.orders, alsoMatches: ["/orders/"], keywords: ["sales orders", "receipts", "invoices"],
      },
      {
        id: "customers", label: "Customers", to: "/customers", icon: Users,
        description: "Customer profiles, addresses and order history",
        access: access.customers, alsoMatches: ["/customers/"], keywords: ["people", "buyers", "accounts"],
      },
      {
        id: "stores", label: "B2B Stores", to: "/stores", icon: Store,
        description: "Reseller store accounts and their orders",
        keywords: ["resellers", "wholesale", "b2b"],
      },
      {
        id: "promotions", label: "Promotions", to: "/promotions", icon: Tag,
        description: "Special offers and discount campaigns",
        access: access.sales, keywords: ["discounts", "offers", "special offers", "campaigns", "sale"],
      },
      {
        id: "auto-promotions", label: "Auto-Promotions", to: "/auto-promotions", icon: Sparkles, ai: true,
        description: "Let AI propose promotions for slow-moving stock",
        keywords: ["automatic", "agent", "discounts"],
      },
      {
        id: "cart-recovery", label: "Cart Recovery", to: "/stale-carts", icon: ShoppingCart, ai: true,
        description: "Win back abandoned carts with AI-written campaigns",
        access: access.customers, keywords: ["stale carts", "abandoned", "email"],
      },
      {
        id: "generate-order", label: "Generate Order", to: "/generate-order", icon: Wand2, ai: true,
        description: "Create a realistic AI-generated order from a persona",
        access: access.adminWrite, keywords: ["ai order", "test order", "create order"],
      },
      {
        id: "shopping-simulator", label: "Order Simulator", to: "/shopping-simulator", icon: Bot, ai: true,
        description: "Generate AI orders continuously at a set rate for a set time",
        keywords: ["shopping simulator", "order generator", "auto orders", "generate orders", "simulation", "load", "demand", "traffic"],
      },
    ],
  },
  {
    id: "operations",
    label: "Operations",
    icon: Settings2,
    description: "Run the shop: order rules and dispatch",
    landing: "/order-pipeline",
    items: [
      {
        id: "order-pipeline", label: "Order Pipeline", to: "/order-pipeline", icon: Clock,
        description: "Order lifecycle timing, approvals and bulk promotion",
        access: access.orders, keywords: ["processing", "status", "delivery", "shipping"],
      },
      {
        id: "warehouse", label: "Fulfilment Status", to: "/warehouse", icon: PackageCheck,
        description: "Outbound picking and warehouse queue pressure",
        access: access.warehouse, keywords: ["warehouse", "dispatch", "fulfillment", "picking"],
      },
    ],
  },
  {
    id: "insights",
    label: "Insights",
    icon: BarChart3,
    description: "Business analysis and stock movement history",
    landing: "/reports",
    items: [
      {
        id: "reports", label: "Reports", to: "/reports", icon: BarChart3,
        description: "Sales, territory and category reports",
        access: access.sales, keywords: ["analytics", "bi", "dashboards", "charts"],
      },
      {
        id: "product-profitability", label: "Product Profitability", to: "/product-profitability", icon: TrendingUp,
        description: "Realised margin by product",
        access: access.sales, keywords: ["margin", "profit"],
      },
      {
        id: "loss-makers", label: "Loss Makers", to: "/loss-makers", icon: TrendingDown,
        description: "Products selling below cost",
        access: access.sales, keywords: ["negative margin", "losses"],
      },
      {
        id: "slow-movers", label: "Slow Movers", to: "/slow-movers", icon: Snail,
        description: "Stock that is not selling",
        access: access.sales, keywords: ["aged stock", "clearance"],
      },
      {
        id: "customer-stats", label: "Customer Statistics", to: "/customer-stats", icon: LineChart,
        description: "Customer mix by country and segment",
        access: access.sales, keywords: ["demographics", "map", "segments"],
      },
      {
        id: "inventory-transactions", label: "Inventory Transactions", to: "/inventory-transactions", icon: History,
        description: "Every stock movement across sales, purchases and work orders",
        access: access.inventory, keywords: ["stock movements", "inventory history", "transactions"],
      },
    ],
  },
  {
    id: "finance",
    label: "Finance",
    icon: Landmark,
    description: "Cash ledger, drill-downs and the AI Finance Manager",
    landing: "/finance",
    items: [
      {
        id: "finance", label: "Finance", to: "/finance", icon: Landmark,
        description: "Company cash ledger and the AI Finance Manager",
        access: access.finance, keywords: ["ledger", "cash", "accounts", "money", "ai finance manager"],
      },
    ],
  },
  {
    id: "people",
    label: "People",
    icon: ContactRound,
    description: "Employees, time and attendance, rosters, pay and the AI HR Assistant",
    landing: "/people",
    items: [
      {
        id: "people-employees", label: "Employees", to: "/people", icon: ContactRound,
        description: "Employee directory, profiles and the org chart",
        access: access.people, keywords: ["hr", "staff", "employees", "org chart", "directory", "headcount"],
      },
      {
        id: "people-departments", label: "Departments & Shifts", to: "/people/departments", icon: Workflow,
        description: "Headcount by department and shift, and staff transfers",
        access: access.people, keywords: ["hr", "staff", "shifts", "transfer", "teams"],
      },
      {
        id: "people-time", label: "Time & Attendance", to: "/people/time", icon: CalendarClock,
        description: "Timecards, exceptions and time-off requests",
        access: access.people, keywords: ["hr", "timesheet", "timecards", "leave", "pto", "vacation", "sick", "overtime"],
      },
      {
        id: "people-staffing", label: "Staffing Plan", to: "/people/staffing", icon: CalendarRange,
        description: "Two-week shift roster and coverage gaps",
        access: access.people, keywords: ["hr", "rota", "roster", "schedule", "coverage", "shifts"],
      },
      {
        id: "people-compensation", label: "Compensation", to: "/people/compensation", icon: HandCoins,
        description: "Pay bands, pay equity and payroll runs",
        access: access.peoplePay, keywords: ["hr", "payroll", "salary", "pay", "wages", "rates"],
      },
      {
        id: "people-recruiting", label: "Recruiting", to: "/people/recruiting", icon: BriefcaseBusiness,
        description: "Job candidates and their résumés",
        access: access.people, keywords: ["hr", "candidates", "resumes", "hiring", "jobs"],
      },
      {
        id: "people-assistant", label: "AI HR Assistant", to: "/people/assistant", icon: Bot, ai: true,
        description: "AI rostering, timecard review and hand-offs with Finance",
        access: access.people, keywords: ["hr", "agent", "ai", "roster", "staff"],
      },
    ],
  },
  {
    id: "executive",
    label: "Executive",
    icon: BriefcaseBusiness,
    description: "Business reviews, department decisions and lessons",
    landing: "/executive/reviews",
    items: [
      {
        id: "business-reviews", label: "Business Reviews", to: "/executive/reviews", icon: BarChart3,
        description: "Follow specialist progress, reports and outcomes", access: access.executive,
      },
      {
        id: "executive-advisor", label: "AI Executive Advisor", to: "/executive/advisor", icon: Bot, ai: true,
        description: "Start a scoped review or ask a follow-up question", access: access.advisor,
      },
      {
        id: "recommendations", label: "Recommendations", to: "/executive/recommendations", icon: TrendingUp,
        description: "Endorse proposals and compare estimates with measured results", access: access.executive,
      },
      {
        id: "organizational-memory", label: "Organizational Memory", to: "/executive/memory", icon: Database,
        description: "Review, approve or forget operational lessons", access: access.memory,
      },
      {
        id: "agent-collaboration", label: "Agent Collaboration", to: "/executive/collaboration", icon: Workflow,
        description: "Decision inbox, consultation requests, receiver policies and diagnostics", access: access.collaboration,
      },
    ],
  },
  {
    id: "system",
    label: "System",
    icon: Database,
    description: "Operator tooling and reference data",
    landing: "/monitoring",
    items: [
      {
        id: "monitoring", label: "Monitoring", to: "/monitoring", icon: Activity,
        description: "Application performance, agent traces and resource pressure",
        access: access.monitoring, keywords: ["health", "telemetry", "app insights", "performance"],
      },
      {
        id: "ai-quality", label: "AI Quality", to: "/ai-quality", icon: Gauge, ai: true,
        description: "Foundry evaluation and red-team results for the AI agents",
        access: access.monitoring, keywords: ["evaluations", "red team", "foundry"],
      },
      {
        id: "cultures", label: "Cultures", to: "/cultures", icon: Globe,
        description: "Languages used for product translations",
        keywords: ["languages", "localisation", "localization", "translations"],
      },
      {
        id: "currencies", label: "Currencies", to: "/currencies", icon: DollarSign,
        description: "Currencies and exchange rates",
        keywords: ["exchange rates", "fx"],
      },
      {
        id: "mcp-inspector", label: "MCP Inspector", href: () => buildInspectorUrl(getApiMcpUrl()), icon: ExternalLink,
        description: "Explore the AdventureWorks MCP server tools",
        keywords: ["mcp", "tools", "oauth"],
      },
      {
        id: "dab-inspector", label: "Data API Inspector", href: () => buildInspectorUrl(getDabMcpUrl()), icon: Boxes,
        description: "Explore the Data API Builder MCP endpoint",
        keywords: ["dab", "data api builder", "mcp"],
      },
    ],
  },
];

/**
 * AI generators reachable from Quick Find and the dashboard; `?wizard=generate` opens the dialog
 * and `?plan=next-week` prefills the AI HR Assistant's roster request.
 */
export const NAV_ACTIONS: NavAction[] = [
  {
    id: "generate-products", label: "Generate products with AI", to: "/products?wizard=generate", icon: Wand2,
    description: "Product copy, images and translations wizard", access: access.adminWrite,
  },
  {
    id: "generate-customer", label: "Generate a customer with AI", to: "/customers?wizard=generate", icon: Wand2,
    description: "Synthetic customer with a realistic profile", access: access.adminWrite,
  },
  {
    id: "generate-promotion", label: "Generate a promotion with AI", to: "/promotions?wizard=generate", icon: Wand2,
    description: "AI-powered promotional campaign wizard", access: access.adminWrite,
  },
  {
    id: "generate-categories", label: "Add categories with AI", to: "/categories?wizard=generate", icon: Wand2,
    description: "Opens Add category, where AI can suggest names", access: access.adminWrite,
  },
  {
    id: "generate-reviews", label: "Generate verified reviews with AI", to: "/reviews?wizard=generate", icon: Wand2,
    description: "Bulk verified-purchase reviews", access: access.adminWrite,
  },
  {
    id: "people-plan-roster", label: "Ask the AI HR Assistant to plan next week's roster",
    to: "/people/assistant?plan=next-week", icon: CalendarRange,
    description: "Opens the AI HR Assistant with next week's roster request", access: access.peopleWrite,
  },
];

export const ALL_NAV_ITEMS: NavItem[] = NAV_SECTIONS.flatMap((s) => s.items);
