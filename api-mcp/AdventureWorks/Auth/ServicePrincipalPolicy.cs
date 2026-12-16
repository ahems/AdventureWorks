namespace AdventureWorks.Auth;

/// <summary>Server-owned scope and tool boundaries for the deployed workload identities.</summary>
internal static class ServicePrincipalPolicy
{
    private sealed record Policy(IReadOnlySet<string> Scopes, IReadOnlySet<string> Tools);

    private static readonly Policy Functions = new(
        new HashSet<string>(StringComparer.Ordinal)
        {
            OAuthScopes.McpAccess, OAuthScopes.ProductsRead, OAuthScopes.InventoryRead,
            OAuthScopes.CustomersRead, OAuthScopes.OrdersRead, OAuthScopes.AdminWrite,
        },
        new HashSet<string>(StringComparer.Ordinal)
        {
            "search_products", "get_product_details", "get_categories_with_products",
            "get_active_promotions", "find_complementary_products", "check_inventory_availability",
            "search_customers", "get_customer_orders", "get_order_details",
            "get_personalized_recommendations", "generate_random_customer",
            "generate_random_customer_for_locale",
        });

    private static readonly Policy HostedManufacturing = new(
        new HashSet<string>(StringComparer.Ordinal)
        {
            OAuthScopes.McpAccess, OAuthScopes.ProductsRead, OAuthScopes.OrdersRead,
            OAuthScopes.InventoryRead, OAuthScopes.ManufacturingRead, OAuthScopes.ManufacturingWrite,
            OAuthScopes.PeopleRead,
        },
        new HashSet<string>(StringComparer.Ordinal)
        {
            "get_manufacturing_status", "get_active_manufacturing_operations",
            "get_production_feasibility", "get_all_products_feasibility",
            "get_manufacturing_catalog_snapshot", "get_overstock_items",
            "get_thin_margin_products", "get_component_shortage_forecast",
            "get_reorder_recommendations", "get_supply_chain_vendors", "get_vendor_details",
            "get_supply_catalog", "get_supply_quote", "get_active_supply_orders",
            "get_supply_order_history", "get_order_details", "check_inventory_availability",
            "get_product_details", "begin_manufacturing_run", "place_supply_order",
            "get_staffing_coverage",
        });

    // record_cash_adjustment is deliberately excluded: manual ledger corrections are human-only.
    private static readonly Policy HostedFinance = new(
        new HashSet<string>(StringComparer.Ordinal)
        {
            OAuthScopes.McpAccess, OAuthScopes.FinanceRead, OAuthScopes.FinanceWrite,
        },
        new HashSet<string>(StringComparer.Ordinal)
        {
            "get_finance_overview", "get_cash_flow", "get_cash_breakdown", "get_working_capital",
            "search_cash_ledger", "get_product_margins", "get_promotion_performance",
            "get_ship_method_costs", "get_store_profitability", "get_payroll_summary",
            "change_product_list_price", "discontinue_product", "adjust_promotion", "set_store_credit_hold",
        });

    // people.pay.write is deliberately excluded: pay changes and payroll approval are human-only.
    private static readonly Policy HostedPeople = new(
        new HashSet<string>(StringComparer.Ordinal)
        {
            OAuthScopes.McpAccess, OAuthScopes.PeopleRead, OAuthScopes.PeoplePayRead, OAuthScopes.PeopleWrite,
            OAuthScopes.FinanceRead, OAuthScopes.ManufacturingRead,
        },
        new HashSet<string>(StringComparer.Ordinal)
        {
            "get_people_overview", "search_employees", "get_employee_profile", "get_org_chart",
            "get_timecard_exceptions", "get_time_off_calendar", "get_staffing_coverage",
            "get_qualified_available_staff", "get_recruiting_pipeline", "get_compensation_summary",
            "get_payroll_summary", "get_finance_overview", "get_manufacturing_workforce",
            "draft_roster_assignments", "publish_roster_drafts", "approve_clean_timecards",
        });

    internal static bool CanGrant(AuthorizationServerOptions options, string principal, IEnumerable<string> scopes) =>
        Find(options, principal) is { } policy && scopes.All(policy.Scopes.Contains);

    internal static bool CanCall(AuthorizationServerOptions options, string subject, string tool) =>
        subject.StartsWith("service:", StringComparison.Ordinal) &&
        Find(options, subject["service:".Length..]) is { } policy && policy.Tools.Contains(tool);

    private static Policy? Find(AuthorizationServerOptions options, string principal)
    {
        if (!Guid.TryParse(principal, out var id) || id == Guid.Empty ||
            !options.TrustedServicePrincipalIds.Contains(principal))
            return null;

        var profiles = new List<(Guid Id, Policy Policy)>();
        foreach (var (configured, policy) in new[]
                 {
                     (options.FunctionsServicePrincipalId, Functions),
                     (options.HostedManufacturingServicePrincipalId, HostedManufacturing),
                     (options.HostedFinanceServicePrincipalId, HostedFinance),
                     (options.HostedPeopleServicePrincipalId, HostedPeople),
                 })
        {
            if (Guid.TryParse(configured, out var profileId) && profileId != Guid.Empty)
                profiles.Add((profileId, policy));
        }

        // Overlapping principal IDs would make the profile ambiguous; fail closed for every caller.
        if (profiles.Select(profile => profile.Id).Distinct().Count() != profiles.Count)
            return null;
        return profiles.FirstOrDefault(profile => profile.Id == id).Policy;
    }

    internal static void Validate()
    {
        foreach (var profile in new[] { Functions, HostedManufacturing, HostedFinance, HostedPeople })
        {
            foreach (var tool in profile.Tools)
            {
                var policy = ToolAuthorizationRegistry.Find(tool);
                if (policy is null || !profile.Scopes.Contains(policy.RequiredScope))
                    throw new InvalidOperationException($"Service tool '{tool}' lacks a matching scope policy.");
            }
        }
    }
}
