using System.Reflection;
using ApiFunctions.Auth;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Xunit;

namespace ApiFunctions.Tests;

/// <summary>
/// Reflection-driven coverage for <see cref="FunctionAuthorizationRegistry"/>. These tests are the
/// guard rail that keeps the generated policy registry in lock-step with the actual HTTP surface of
/// api-functions: if someone adds a new <c>[Function]</c> + <c>[HttpTrigger]</c> without classifying
/// it (tier / scope / mode / ownership) in <c>ROUTE_SCOPE_MATRIX.md</c> + the registry, the coverage
/// test fails closed.
/// </summary>
public class FunctionAuthorizationRegistryTests
{
    [Fact]
    public void Normal_worker_build_excludes_isolated_host_probes()
    {
        var assembly = typeof(FunctionAuthorizationRegistry).Assembly;
        Assert.Null(assembly.GetType("AuthAssurance.HostEntryProbe"));
        Assert.Null(assembly.GetType("AuthAssurance.HandlerEntryProbe"));
        Assert.Null(assembly.GetType("AuthAssurance.UnclassifiedProbe"));
        var binary = File.ReadAllBytes(assembly.Location);
        Assert.Equal(-1, binary.AsSpan().IndexOf(
            System.Text.Encoding.Unicode.GetBytes("offline.table.example.invalid")));
        Assert.Equal(-1, binary.AsSpan().IndexOf(
            System.Text.Encoding.Unicode.GetBytes("offline.queue.example.invalid")));
    }

    /// <summary>
    /// Every method in the api-functions assembly that carries a <c>[Function]</c> attribute and an
    /// <c>[HttpTrigger]</c> parameter — i.e. the real, reflected HTTP route surface. Non-HTTP triggers
    /// (timer, queue, durable orchestration/activity) are intentionally excluded; they are never
    /// internet-reachable and so are out of scope for the resource server.
    /// </summary>
    private static IReadOnlyList<string> ReflectedHttpFunctionNames()
    {
        var assembly = typeof(FunctionAuthorizationRegistry).Assembly;
        var names = new List<string>();

        foreach (var type in assembly.GetTypes())
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

            foreach (var method in type.GetMethods(flags))
            {
                var function = method.GetCustomAttribute<FunctionAttribute>();
                if (function is null)
                {
                    continue;
                }

                var isHttp = method.GetParameters()
                    .Any(p => p.GetCustomAttribute<HttpTriggerAttribute>() is not null);
                if (isHttp)
                {
                    names.Add(function.Name);
                }
            }
        }

        return names;
    }

    [Fact]
    public void Reflection_discovers_a_meaningful_number_of_http_functions()
    {
        // Sanity check that the reflection scan actually found the HTTP surface (guards against a
        // silent change that makes the scan return nothing and the coverage test vacuously pass).
        Assert.True(ReflectedHttpFunctionNames().Count >= 100,
            $"Expected the reflected HTTP surface to be large; found {ReflectedHttpFunctionNames().Count}.");
    }

    [Fact]
    public void Every_http_function_is_classified()
    {
        var unclassified = FunctionAuthorizationRegistry.UnclassifiedHttpFunctions(ReflectedHttpFunctionNames());

        Assert.True(unclassified.Count == 0,
            "Every HTTP-triggered [Function] must be classified in FunctionAuthorizationRegistry " +
            "(and docs/features/functions-oauth/ROUTE_SCOPE_MATRIX.md). Unclassified: " +
            string.Join(", ", unclassified));
    }

    [Fact]
    public void Registry_has_no_stale_entries()
    {
        var reflected = ReflectedHttpFunctionNames().ToHashSet(StringComparer.Ordinal);
        var stale = FunctionAuthorizationRegistry.All
            .Select(p => p.FunctionName)
            .Where(name => !reflected.Contains(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(stale.Count == 0,
            "Registry entries must correspond to a real [Function]+[HttpTrigger]. Stale entries " +
            "(rename or remove): " + string.Join(", ", stale));
    }

    [Fact]
    public void Function_names_are_unique_in_the_registry()
    {
        var duplicates = FunctionAuthorizationRegistry.All
            .GroupBy(p => p.FunctionName, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        Assert.True(duplicates.Count == 0, "Duplicate registry keys: " + string.Join(", ", duplicates));
    }

    [Fact]
    public void Anonymous_tiers_require_no_scope_and_protected_tiers_require_one()
    {
        foreach (var policy in FunctionAuthorizationRegistry.All)
        {
            if (policy.Tier is AccessTier.Public)
            {
                Assert.True(policy.IsAnonymous, $"{policy.FunctionName} should be anonymous.");
                Assert.Null(policy.RequiredScope);
                Assert.Equal(AccessMode.Anonymous, policy.Mode);
            }
            else
            {
                Assert.False(policy.IsAnonymous, $"{policy.FunctionName} should not be anonymous.");
                Assert.False(string.IsNullOrWhiteSpace(policy.RequiredScope),
                    $"{policy.FunctionName} (tier {policy.Tier}) must require a scope.");
                Assert.NotEqual(AccessMode.Anonymous, policy.Mode);
            }
        }
    }

    [Fact]
    public void Consumer_ownership_routes_declare_an_ownership_key()
    {
        foreach (var policy in FunctionAuthorizationRegistry.All.Where(p => p.Mode == AccessMode.SelfOrInternal))
        {
            Assert.Equal(AccessTier.Consumer, policy.Tier);
            Assert.False(string.IsNullOrWhiteSpace(policy.OwnershipKey),
                $"{policy.FunctionName} is SelfOrInternal and must declare an OwnershipKey.");
        }
    }

    [Theory]
    // Tier P — anonymous (pre-auth password-reset endpoints and consumer signup never require a token).
    [InlineData("HealthCheck", AccessTier.Public, null, AccessMode.Anonymous)]
    [InlineData("RequestPasswordReset", AccessTier.Public, null, AccessMode.Anonymous)]
    [InlineData("ResetPassword", AccessTier.Public, null, AccessMode.Anonymous)]
    [InlineData("Signup", AccessTier.Public, null, AccessMode.Anonymous)]
    [InlineData("HelpMeChooseCatalogMeta", AccessTier.Public, null, AccessMode.Anonymous)]
    [InlineData("HelpMeChooseQuestions", AccessTier.Public, null, AccessMode.Anonymous)]
    [InlineData("HelpMeChooseRecommend", AccessTier.Public, null, AccessMode.Anonymous)]
    // Tier C — consumer self-service with record-level ownership.
    [InlineData("SetPassword", AccessTier.Consumer, FunctionScopes.CustomersWrite, AccessMode.SelfOrInternal)]
    [InlineData("VerifyPassword", AccessTier.Consumer, FunctionScopes.CustomersRead, AccessMode.SelfOrInternal)]
    [InlineData("GetAddressById", AccessTier.Consumer, FunctionScopes.CustomersRead, AccessMode.SelfOrInternal)]
    [InlineData("GetPaymentMethods", AccessTier.Consumer, FunctionScopes.CustomersRead, AccessMode.SelfOrInternal)]
    [InlineData("GetOwnedOrderDetails", AccessTier.Consumer, FunctionScopes.OrdersRead, AccessMode.SelfOrInternal)]
    [InlineData("PlaceCheckoutOrder", AccessTier.Consumer, FunctionScopes.OrdersWrite, AccessMode.SelfOrInternal)]
    [InlineData("QuoteCheckout", AccessTier.Consumer, FunctionScopes.OrdersRead, AccessMode.SelfOrInternal)]
    [InlineData("CreateAddress", AccessTier.Consumer, FunctionScopes.CustomersWrite, AccessMode.SelfOrInternal)]
    [InlineData("VoteReviewHelpful", AccessTier.Consumer, FunctionScopes.CustomersWrite, AccessMode.SelfOrInternal)]
    [InlineData("RemoveReviewHelpfulVote", AccessTier.Consumer, FunctionScopes.CustomersWrite, AccessMode.SelfOrInternal)]
    // Authenticated, group-scoped capability; group grants are resolved from signed scopes.
    [InlineData("NegotiateWebPubSub", AccessTier.Authenticated, FunctionScopes.RealtimeConnect, AccessMode.GroupScoped)]
    // Tier I — internal-only.
    [InlineData("AIJobQueue_Status", AccessTier.Internal, FunctionScopes.AdminRead, AccessMode.InternalOnly)]
    [InlineData("AdminRequestPasswordReset", AccessTier.Internal, FunctionScopes.CustomersWrite, AccessMode.InternalOnly)]
    [InlineData("CancelOrder", AccessTier.Internal, FunctionScopes.OrdersWrite, AccessMode.InternalOnly)]
    // MCP-proxied routes — internal-only; scopes mirror the MCP tool policy.
    [InlineData("FinanceOverview", AccessTier.Internal, FunctionScopes.FinanceRead, AccessMode.InternalOnly)]
    [InlineData("FinanceAdjustment", AccessTier.Internal, FunctionScopes.FinanceWrite, AccessMode.InternalOnly)]
    [InlineData("FinanceProductMargins", AccessTier.Internal, FunctionScopes.FinanceRead, AccessMode.InternalOnly)]
    [InlineData("FinanceChangeListPrice", AccessTier.Internal, FunctionScopes.FinanceWrite, AccessMode.InternalOnly)]
    [InlineData("FinanceSetStoreCreditHold", AccessTier.Internal, FunctionScopes.FinanceWrite, AccessMode.InternalOnly)]
    [InlineData("GetFinanceAgentConfig", AccessTier.Internal, FunctionScopes.FinanceRead, AccessMode.InternalOnly)]
    [InlineData("PutFinanceAgentConfig", AccessTier.Internal, FunctionScopes.FinanceWrite, AccessMode.InternalOnly)]
    [InlineData("StartFinanceAgentRun", AccessTier.Internal, FunctionScopes.FinanceWrite, AccessMode.InternalOnly)]
    [InlineData("GetFinanceProposals", AccessTier.Internal, FunctionScopes.FinanceRead, AccessMode.InternalOnly)]
    [InlineData("RequestManufacturingHrReview", AccessTier.Internal, FunctionScopes.ManufacturingWrite, AccessMode.InternalOnly)]
    [InlineData("ApproveFinanceProposal", AccessTier.Internal, FunctionScopes.FinanceWrite, AccessMode.InternalOnly)]
    [InlineData("ClearFinanceAgentPoisonQueue", AccessTier.Internal, FunctionScopes.FinanceWrite, AccessMode.InternalOnly)]
    [InlineData("ManufacturingStatus", AccessTier.Internal, FunctionScopes.ManufacturingRead, AccessMode.InternalOnly)]
    [InlineData("ManufacturingBegin", AccessTier.Internal, FunctionScopes.ManufacturingWrite, AccessMode.InternalOnly)]
    [InlineData("SimulatorsReset", AccessTier.Internal, FunctionScopes.AdminWrite, AccessMode.InternalOnly)]
    public void Known_routes_are_classified_as_expected(
        string functionName, AccessTier tier, string? scope, AccessMode mode)
    {
        var policy = FunctionAuthorizationRegistry.Find(functionName);

        Assert.NotNull(policy);
        Assert.Equal(tier, policy!.Tier);
        Assert.Equal(scope, policy.RequiredScope);
        Assert.Equal(mode, policy.Mode);
    }

    [Fact]
    public void Unknown_function_name_is_not_classified()
    {
        Assert.Null(FunctionAuthorizationRegistry.Find("ThisFunctionDoesNotExist"));
    }

    [Theory]
    [InlineData("ManufacturingActive")]
    [InlineData("SupplyChainGetOrders")]
    [InlineData("SupplyChainGetOrderHistory")]
    [InlineData("SupplyChainGetOrder")]
    public void Sql_only_reads_are_no_longer_exposed_as_http_functions(string functionName)
    {
        Assert.DoesNotContain(functionName, ReflectedHttpFunctionNames());
        Assert.Null(FunctionAuthorizationRegistry.Find(functionName));
    }
}
