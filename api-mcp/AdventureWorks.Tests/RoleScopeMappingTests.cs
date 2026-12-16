using AdventureWorks.Auth;
using Xunit;

namespace AdventureWorks.Tests;

/// <summary>
/// Verifies the deterministic role→scope design: each configured role grants exactly the
/// intended business scopes, categories are correct, and cross-category escalation is
/// impossible (manufacturing excludes customer/admin; consumers exclude internal scopes).
/// </summary>
public class RoleScopeMappingTests
{
    [Fact]
    public void Every_role_grants_mcp_access()
    {
        foreach (var (role, scopes) in ApplicationRoles.DefaultRoleScopes)
        {
            Assert.Contains(OAuthScopes.McpAccess, scopes);
            Assert.Contains(OAuthScopes.RealtimeConnect, scopes);
        }
    }

    [Fact]
    public void Every_granted_scope_is_known()
    {
        foreach (var (role, scopes) in ApplicationRoles.DefaultRoleScopes)
        {
            foreach (var scope in scopes)
            {
                Assert.True(OAuthScopes.IsKnown(scope), $"Role '{role}' grants unknown scope '{scope}'.");
            }
        }
    }

    [Fact]
    public void Consumer_has_catalog_own_orders_and_own_profile()
    {
        var scopes = ApplicationRoles.DefaultRoleScopes[ApplicationRoles.Consumer];
        Assert.Equal(
            new[]
            {
                OAuthScopes.McpAccess, OAuthScopes.ProductsRead, OAuthScopes.OrdersRead, OAuthScopes.OrdersWrite,
                OAuthScopes.RealtimeConnect, OAuthScopes.CustomersRead, OAuthScopes.CustomersWrite,
            }.OrderBy(s => s),
            scopes.OrderBy(s => s));
    }

    [Fact]
    public void Consumer_never_has_internal_only_scopes()
    {
        // customers.read/write are SHARED scopes (own-profile for consumers, any for internal),
        // ownership-gated at the resource server — exactly like orders.read. The truly
        // internal-only scopes below must never be granted to a consumer.
        var scopes = ApplicationRoles.DefaultRoleScopes[ApplicationRoles.Consumer];
        Assert.DoesNotContain(OAuthScopes.SalesRead, scopes);
        Assert.DoesNotContain(OAuthScopes.InventoryRead, scopes);
        Assert.DoesNotContain(OAuthScopes.ManufacturingRead, scopes);
        Assert.DoesNotContain(OAuthScopes.ManufacturingWrite, scopes);
        Assert.DoesNotContain(OAuthScopes.AdminRead, scopes);
        Assert.DoesNotContain(OAuthScopes.AdminWrite, scopes);
        Assert.DoesNotContain(OAuthScopes.McpAdmin, scopes);
    }

    [Fact]
    public void Manufacturing_engineer_excludes_customer_sales_orders_and_admin()
    {
        var scopes = ApplicationRoles.DefaultRoleScopes[ApplicationRoles.ManufacturingEngineer];

        Assert.Contains(OAuthScopes.ManufacturingRead, scopes);
        Assert.Contains(OAuthScopes.ManufacturingWrite, scopes);
        Assert.Contains(OAuthScopes.InventoryRead, scopes);
        Assert.Contains(OAuthScopes.ProductsRead, scopes);

        Assert.DoesNotContain(OAuthScopes.CustomersRead, scopes);
        Assert.DoesNotContain(OAuthScopes.SalesRead, scopes);
        Assert.DoesNotContain(OAuthScopes.OrdersRead, scopes);
        Assert.DoesNotContain(OAuthScopes.OrdersWrite, scopes);
        Assert.DoesNotContain(OAuthScopes.AdminRead, scopes);
        Assert.DoesNotContain(OAuthScopes.AdminWrite, scopes);
        Assert.DoesNotContain(OAuthScopes.McpAdmin, scopes);
    }

    [Fact]
    public void Only_executive_has_mcp_admin()
    {
        foreach (var (role, scopes) in ApplicationRoles.DefaultRoleScopes)
        {
            if (role == ApplicationRoles.ExecutiveAdmin)
            {
                Assert.Contains(OAuthScopes.McpAdmin, scopes);
            }

            else
            {
                Assert.DoesNotContain(OAuthScopes.McpAdmin, scopes);
            }
        }
    }

    [Fact]
    public void Monitoring_grants_are_executive_only()
    {
        foreach (var (role, scopes) in ApplicationRoles.DefaultRoleScopes)
        {
            Assert.Equal(role == ApplicationRoles.ExecutiveAdmin, scopes.Contains(OAuthScopes.MonitoringRead));
            Assert.Equal(role == ApplicationRoles.ExecutiveAdmin, scopes.Contains(OAuthScopes.MonitoringWrite));
        }
    }

    [Fact]
    public void Finance_grants_are_limited_to_finance_and_executive_roles()
    {
        foreach (var (role, scopes) in ApplicationRoles.DefaultRoleScopes)
        {
            var expected = role is ApplicationRoles.FinanceAdmin or ApplicationRoles.ExecutiveAdmin;
            Assert.Equal(expected, scopes.Contains(OAuthScopes.FinanceRead));
            Assert.Equal(expected, scopes.Contains(OAuthScopes.FinanceWrite));
        }

        // The Finance persona is least-privilege outside finance: no business-data writes.
        Assert.DoesNotContain(ApplicationRoles.DefaultRoleScopes[ApplicationRoles.FinanceAdmin],
            scope => scope.EndsWith(".write", StringComparison.Ordinal) && scope != OAuthScopes.FinanceWrite);
    }

    [Fact]
    public void People_grants_are_hr_end_to_end_and_executive_read_only()
    {
        var people = new[] { OAuthScopes.PeopleRead, OAuthScopes.PeopleWrite, OAuthScopes.PeoplePayRead, OAuthScopes.PeoplePayWrite };
        foreach (var (role, scopes) in ApplicationRoles.DefaultRoleScopes)
        {
            var expected = role switch
            {
                ApplicationRoles.HrAdmin => people,
                ApplicationRoles.ExecutiveAdmin => new[] { OAuthScopes.PeopleRead, OAuthScopes.PeoplePayRead },
                _ => Array.Empty<string>(),
            };
            Assert.Equal(expected.OrderBy(s => s), scopes.Where(people.Contains).OrderBy(s => s));
        }
    }

    [Fact]
    public void Hr_admin_is_least_privilege_outside_people()
    {
        Assert.Equal(
            new[]
            {
                OAuthScopes.McpAccess, OAuthScopes.RealtimeConnect, OAuthScopes.ProductsRead, OAuthScopes.AdminRead,
                OAuthScopes.PeopleRead, OAuthScopes.PeopleWrite, OAuthScopes.PeoplePayRead, OAuthScopes.PeoplePayWrite,
                OAuthScopes.CollaborationRead,
            }.OrderBy(s => s),
            ApplicationRoles.DefaultRoleScopes[ApplicationRoles.HrAdmin].OrderBy(s => s));
    }

    [Theory]
    [InlineData(ApplicationRoles.Consumer, UserCategories.Consumer)]
    [InlineData(ApplicationRoles.ManufacturingEngineer, UserCategories.Manufacturing)]
    [InlineData(ApplicationRoles.SalesAdmin, UserCategories.Employee)]
    [InlineData(ApplicationRoles.MarketingAdmin, UserCategories.Employee)]
    [InlineData(ApplicationRoles.InventoryAdmin, UserCategories.Employee)]
    [InlineData(ApplicationRoles.OperationsAdmin, UserCategories.Employee)]
    [InlineData(ApplicationRoles.ExecutiveAdmin, UserCategories.Employee)]
    [InlineData(ApplicationRoles.FinanceAdmin, UserCategories.Employee)]
    [InlineData(ApplicationRoles.ItAdmin, UserCategories.Employee)]
    [InlineData(ApplicationRoles.HrAdmin, UserCategories.Employee)]
    public void Role_maps_to_expected_category(string role, string expectedCategory)
    {
        Assert.Equal(expectedCategory, ApplicationRoles.CategoryFor(role));
    }

    [Fact]
    public void No_role_except_consumer_maps_to_consumer_category()
    {
        foreach (var role in ApplicationRoles.DefaultRoleScopes.Keys.Where(r => r != ApplicationRoles.Consumer))
        {
            Assert.NotEqual(UserCategories.Consumer, ApplicationRoles.CategoryFor(role));
        }
    }

    [Theory]
    [InlineData(3, ApplicationRoles.SalesAdmin)]
    [InlineData(4, ApplicationRoles.MarketingAdmin)]
    [InlineData(5, ApplicationRoles.InventoryAdmin)]
    [InlineData(15, ApplicationRoles.InventoryAdmin)]
    [InlineData(7, ApplicationRoles.ManufacturingEngineer)]
    [InlineData(8, ApplicationRoles.ManufacturingEngineer)]
    [InlineData(9, ApplicationRoles.HrAdmin)]
    [InlineData(10, ApplicationRoles.FinanceAdmin)]
    [InlineData(11, ApplicationRoles.ItAdmin)]
    [InlineData(16, ApplicationRoles.ExecutiveAdmin)]
    public void Department_maps_to_source_controlled_role(int departmentId, string expectedRole)
    {
        Assert.Equal(expectedRole, ApplicationRoles.RoleForDepartment(departmentId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(999)]
    public void Unmapped_department_uses_operations_role(int? departmentId)
    {
        Assert.Equal(ApplicationRoles.OperationsAdmin, ApplicationRoles.RoleForDepartment(departmentId));
    }

    [Theory]
    [InlineData("IN", UserCategories.Consumer)]
    [InlineData("in ", UserCategories.Consumer)]
    [InlineData("EM", UserCategories.Employee)]
    [InlineData("SC", null)]
    [InlineData("SP", null)]
    [InlineData("VC", null)]
    [InlineData("GC", null)]
    [InlineData(null, null)]
    public void Only_individual_customers_are_consumers(string? personType, string? expected)
    {
        Assert.Equal(expected, SqlUserDirectory.ClassifyPersonType(personType));
    }

    [Fact]
    public void Sign_in_refuses_an_email_shared_by_several_people()
    {
        var first = new SqlUserDirectory.SignInCredential(10, "hash", "salt");
        var second = new SqlUserDirectory.SignInCredential(20, "hash2", "salt2");

        Assert.Null(SqlUserDirectory.SelectSignInCredential(new[] { first, second }));
        Assert.Null(SqlUserDirectory.SelectSignInCredential(Array.Empty<SqlUserDirectory.SignInCredential>()));
        Assert.Same(first, SqlUserDirectory.SelectSignInCredential(new[] { first }));
    }

    [Fact]
    public void Sign_in_refuses_a_single_match_without_a_password()
    {
        Assert.Null(SqlUserDirectory.SelectSignInCredential(new[] { new SqlUserDirectory.SignInCredential(10, null, null) }));
        Assert.Null(SqlUserDirectory.SelectSignInCredential(new[] { new SqlUserDirectory.SignInCredential(10, "hash", "") }));
    }
}
