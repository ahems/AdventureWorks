namespace AdventureWorks.Auth;

/// <summary>
/// Canonical business-domain OAuth scopes exposed by the AdventureWorks MCP
/// authorization server. These are advertised in authorization-server metadata,
/// registered with OpenIddict, granted to roles, and required by MCP tools.
///
/// Scopes are intentionally coarse business domains (not per-tool). Ownership /
/// record-level checks are layered on top of scopes for consumer self-access
/// (see <see cref="ToolAccessMode"/> and the ownership filter).
/// </summary>
public static class OAuthScopes
{
    /// <summary>Baseline scope required for any authenticated MCP connectivity.</summary>
    public const string McpAccess = "mcp.access";

    /// <summary>Connect to authorized real-time notification groups.</summary>
    public const string RealtimeConnect = "realtime.connect";

    /// <summary>Public product catalog: search, details, recommendations, reviews, promotions.</summary>
    public const string ProductsRead = "products.read";

    /// <summary>Internal sales summaries, analytics and financial reporting.</summary>
    public const string SalesRead = "sales.read";

    /// <summary>
    /// Read customer records. Internal roles read any customer (enumeration / lookup);
    /// consumers hold this scope to read their <em>own</em> profile records (e.g. their
    /// addresses via the Functions API) and are restricted to owned rows by record-level
    /// ownership — exactly like <see cref="OrdersRead"/>. Internal-only endpoints add a
    /// category gate so a consumer holding the scope still cannot enumerate other customers.
    /// </summary>
    public const string CustomersRead = "customers.read";

    /// <summary>
    /// Write customer records. Internal roles may edit any customer; consumers hold this
    /// scope to manage their <em>own</em> profile records (e.g. add / update / delete their
    /// own addresses via the Functions API) and are restricted to owned rows by ownership.
    /// </summary>
    public const string CustomersWrite = "customers.write";

    /// <summary>Internal inventory levels and availability detail.</summary>
    public const string InventoryRead = "inventory.read";

    /// <summary>Order history / status. Consumers are restricted to their own orders via ownership.</summary>
    public const string OrdersRead = "orders.read";

    /// <summary>Permitted order changes under current business rules.</summary>
    public const string OrdersWrite = "orders.write";

    /// <summary>Manufacturing plans, work orders, feasibility, simulations and production data (read).</summary>
    public const string ManufacturingRead = "manufacturing.read";

    /// <summary>Manufacturing / supply-chain mutations: runs, supply orders, configuration.</summary>
    public const string ManufacturingWrite = "manufacturing.write";

    /// <summary>Internal administration (read): promotion candidates and admin dashboards.</summary>
    public const string AdminRead = "admin.read";

    /// <summary>Internal administration (write): data generation, catalog, promotions and reviews.</summary>
    public const string AdminWrite = "admin.write";

    /// <summary>Security-sensitive / broad MCP administration (e.g. simulator reset).</summary>
    public const string McpAdmin = "mcp.admin";
    public const string MonitoringRead = "monitoring.read";
    public const string MonitoringWrite = "monitoring.write";

    /// <summary>Company cash ledger, finance drill-downs and AI Finance Manager runs/proposals (read).</summary>
    public const string FinanceRead = "finance.read";

    /// <summary>Finance adjustments, AI Finance Manager configuration and proposal decisions.</summary>
    public const string FinanceWrite = "finance.write";

    /// <summary>Employee directory, time and attendance, rosters and AI HR Assistant runs (read).</summary>
    public const string PeopleRead = "people.read";

    /// <summary>Timecard and time-off decisions, roster changes, transfers and AI HR Assistant decisions.</summary>
    public const string PeopleWrite = "people.write";

    /// <summary>Individual pay history, compensation bands and pay-equity analysis.</summary>
    public const string PeoplePayRead = "people.pay.read";

    /// <summary>Approved pay changes and payroll runs.</summary>
    public const string PeoplePayWrite = "people.pay.write";
    public const string ExecutiveRead = "executive.read";
    public const string ExecutiveWrite = "executive.write";
    public const string ExecutiveApprove = "executive.approve";
    public const string CollaborationRead = "collaboration.read";
    public const string CollaborationDiagnostics = "collaboration.diagnostics";
    public const string MemoryRead = "organization.memory.read";
    public const string MemoryManage = "organization.memory.manage";

    /// <summary>Human-readable descriptions surfaced in metadata and the inspection UI.</summary>
    public static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>
    {
        [McpAccess] = "Connect to the AdventureWorks MCP server",
        [RealtimeConnect] = "Connect to authorized real-time notification groups",
        [ProductsRead] = "Browse the public product catalog, recommendations and reviews",
        [SalesRead] = "Read internal sales analytics and financial summaries",
        [CustomersRead] = "Read customer records (own profile for consumers; any for internal roles)",
        [CustomersWrite] = "Manage customer records (own profile for consumers; any for internal roles)",
        [InventoryRead] = "Read internal inventory levels and availability",
        [OrdersRead] = "Read order history and status",
        [OrdersWrite] = "Make permitted changes to orders",
        [ManufacturingRead] = "Read manufacturing and supply-chain data",
        [ManufacturingWrite] = "Run manufacturing operations and place supply orders",
        [AdminRead] = "Read internal administration data",
        [AdminWrite] = "Perform internal administration actions",
        [McpAdmin] = "Administer the MCP server (sensitive operations)",
        [MonitoringRead] = "Read sanitized application monitoring snapshots",
        [MonitoringWrite] = "Start and stop bounded session/job diagnostic capture",
        [FinanceRead] = "Read the company cash ledger and finance drill-downs",
        [FinanceWrite] = "Post finance adjustments and decide AI Finance Manager proposals",
        [PeopleRead] = "Read the employee directory, time and attendance, rosters and AI HR Assistant runs",
        [PeopleWrite] = "Decide timecards and time off, edit and publish rosters, transfer staff and decide AI HR Assistant proposals",
        [PeoplePayRead] = "Read individual pay history, compensation bands and pay-equity analysis",
        [PeoplePayWrite] = "Record approved pay changes and approve payroll runs",
        [ExecutiveRead] = "Read executive business reviews",
        [ExecutiveWrite] = "Start and coordinate business reviews",
        [ExecutiveApprove] = "Endorse executive recommendations",
        [CollaborationRead] = "View assigned review activity",
        [CollaborationDiagnostics] = "Inspect sanitized review diagnostics",
        [MemoryRead] = "Read approved organizational lessons",
        [MemoryManage] = "Approve and retire organizational lessons",
    };

    /// <summary>All scopes in advertisement order.</summary>
    public static readonly IReadOnlyList<string> All = new[]
    {
        McpAccess,
        RealtimeConnect,
        ProductsRead,
        SalesRead,
        CustomersRead,
        CustomersWrite,
        InventoryRead,
        OrdersRead,
        OrdersWrite,
        ManufacturingRead,
        ManufacturingWrite,
        AdminRead,
        AdminWrite,
        McpAdmin,
        MonitoringRead,
        MonitoringWrite,
        FinanceRead,
        FinanceWrite,
        PeopleRead,
        PeopleWrite,
        PeoplePayRead,
        PeoplePayWrite,
        ExecutiveRead, ExecutiveWrite, ExecutiveApprove, CollaborationRead, CollaborationDiagnostics, MemoryRead, MemoryManage,
    };

    public static bool IsKnown(string scope) => Descriptions.ContainsKey(scope);
}
