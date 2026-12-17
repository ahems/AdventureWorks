using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdventureWorks.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Azure.Core.Pipeline;
using Azure.Monitor.OpenTelemetry.Exporter;

namespace AdventureWorks.Tests;

/// <summary>
/// Boots the api-mcp OAuth authorization server in-process with deterministic, SQL-free
/// configuration. A <see cref="FakeUserDirectory"/> replaces <see cref="IUserDirectory"/>
/// so authorization flows never touch Azure SQL. Signing uses the ephemeral dev RSA key
/// (no Key Vault), which is sufficient to validate metadata, JWKS and the PKCE code flow.
/// </summary>
public sealed class OAuthTestFactory : WebApplicationFactory<Program>
{
    public const string ResourceIdentifier = "https://mcp.adventureworks.test/mcp";
    public const string DabResourceIdentifier = "https://mcp.adventureworks.test/dab";
    public const string FunctionsResourceIdentifier = "https://mcp.adventureworks.test/functions";

    static OAuthTestFactory()
    {
        // Program.cs reads these via builder.Configuration BEFORE WebApplicationFactory's
        // ConfigureAppConfiguration callbacks run, so they must exist as environment
        // variables (which CreateBuilder's env-var source picks up immediately). None of
        // these endpoints are ever contacted — the SQL directory is replaced with a fake.
        Environment.SetEnvironmentVariable("AZURE_OPENAI_ENDPOINT", "https://openai.invalid/");
        Environment.SetEnvironmentVariable("API_FUNCTIONS_URL", "http://localhost:9099");
        Environment.SetEnvironmentVariable("MCP_OAUTH_ALLOW_HTTP", "true");
        Environment.SetEnvironmentVariable("MCP_RESOURCE_IDENTIFIER", ResourceIdentifier);
        Environment.SetEnvironmentVariable("DAB_RESOURCE_IDENTIFIER", DabResourceIdentifier);
        Environment.SetEnvironmentVariable("FUNCTIONS_RESOURCE_IDENTIFIER", FunctionsResourceIdentifier);
        Environment.SetEnvironmentVariable("MCP_ENTRA_TENANT_ID", "00000000-0000-0000-0000-00000000aaaa");
        Environment.SetEnvironmentVariable("MCP_TRUSTED_SERVICE_PRINCIPAL_IDS",
            $"{TrustedServicePrincipalId},{HostedServicePrincipalId},{UnprofiledServicePrincipalId},{HostedFinanceServicePrincipalId},{HostedPeopleServicePrincipalId}");
        Environment.SetEnvironmentVariable("MCP_FUNCTIONS_PRINCIPAL_ID", TrustedServicePrincipalId);
        Environment.SetEnvironmentVariable("MCP_HOSTED_MANUFACTURING_PRINCIPAL_ID", HostedServicePrincipalId);
        Environment.SetEnvironmentVariable("MCP_HOSTED_FINANCE_PRINCIPAL_ID", HostedFinanceServicePrincipalId);
        Environment.SetEnvironmentVariable("MCP_HOSTED_PEOPLE_PRINCIPAL_ID", HostedPeopleServicePrincipalId);
        Environment.SetEnvironmentVariable("OAUTH_INSPECTOR_REDIRECT_URIS", "https://inspector.example.test/oauth/callback");
    }

    public const string TrustedServicePrincipalId = "3a3f63e6-0000-0000-0000-000000000001";
    public const string HostedServicePrincipalId = "3a3f63e6-0000-0000-0000-000000000002";
    public const string UnprofiledServicePrincipalId = "3a3f63e6-0000-0000-0000-000000000003";
    public const string HostedFinanceServicePrincipalId = "3a3f63e6-0000-0000-0000-000000000004";
    public const string HostedPeopleServicePrincipalId = "3a3f63e6-0000-0000-0000-000000000005";

    /// <summary>Assertion value the fake validator accepts as the trusted managed identity.</summary>
    public const string ValidServiceAssertion = "valid-test-assertion";
    public const string ValidHostedAssertion = "valid-hosted-assertion";
    public const string ValidUnprofiledAssertion = "valid-unprofiled-assertion";
    public const string ValidHostedFinanceAssertion = "valid-hosted-finance-assertion";
    public const string ValidHostedPeopleAssertion = "valid-hosted-people-assertion";

    public FakeUserDirectory Directory { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:AdventureWorks"] = "Server=(local);Database=none;Trusted_Connection=True;",
            });
        });

        builder.ConfigureTestServices(services =>
        {
            // SDK3 requires a connection string. Keep every exporter entirely offline in auth tests.
            services.Configure<Microsoft.ApplicationInsights.AspNetCore.Extensions.ApplicationInsightsServiceOptions>(options =>
            {
                options.ConnectionString = "InstrumentationKey=00000000-0000-0000-0000-000000000000";
            });
            services.Configure<AzureMonitorExporterOptions>(options =>
            {
                options.ConnectionString = "InstrumentationKey=00000000-0000-0000-0000-000000000000";
                options.Transport = new HttpClientTransport(new HttpClient(new ApiFunctions.Tests.TelemetryTestCapture.OfflineHandler()));
                options.EnableLiveMetrics = false;
                options.DisableOfflineStorage = true;
            });
            // Replace the SQL-backed directory with an in-memory fake.
            var existing = services.Where(d => d.ServiceType == typeof(IUserDirectory)).ToList();
            foreach (var d in existing)
            {
                services.Remove(d);
            }

            services.AddSingleton<IUserDirectory>(Directory);

            // Entra JWKS is never contacted in tests; accept one well-known assertion.
            var validators = services.Where(d => d.ServiceType == typeof(IServiceAssertionValidator)).ToList();
            foreach (var d in validators)
            {
                services.Remove(d);
            }

            services.AddSingleton<IServiceAssertionValidator, FakeServiceAssertionValidator>();
        });
    }
}

/// <summary>In-memory <see cref="IUserDirectory"/> for authorization-flow tests.</summary>
public sealed class FakeUserDirectory : IUserDirectory
{
    public Func<string, ResolvedUser?>? RandomDemoSelector { get; set; }

    public Task<ResolvedUser?> SelectRandomDemoConsumerAsync(string countryCode, CancellationToken ct = default) =>
        Task.FromResult(RandomDemoSelector?.Invoke(countryCode));

    private readonly Dictionary<string, ResolvedUser> _byUsername = new(System.StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, ResolvedUser> _byBeid = new();
    private readonly Dictionary<string, ResolvedUser> _bySubject = new(System.StringComparer.Ordinal);
    private readonly Dictionary<string, string> _passwords = new(System.StringComparer.OrdinalIgnoreCase);

    public void Add(string username, string password, ResolvedUser user)
    {
        _byUsername[username] = user;
        _byBeid[user.BusinessEntityId] = user;
        _bySubject[user.Subject] = user;
        _passwords[username] = password;
    }

    public Task<ResolvedUser?> AuthenticateAsync(string username, string password, CancellationToken ct = default)
    {
        if (_passwords.TryGetValue(username, out var expected) && expected == password &&
            _byUsername.TryGetValue(username, out var user))
        {
            return Task.FromResult<ResolvedUser?>(user);
        }

        return Task.FromResult<ResolvedUser?>(null);
    }

    public Task<ResolvedUser?> ResolveBySubjectAsync(string subject, CancellationToken ct = default) =>
        Task.FromResult(_bySubject.TryGetValue(subject, out var u) ? u : null);

    public Task<ResolvedUser?> ResolveByBusinessEntityIdAsync(int businessEntityId, CancellationToken ct = default) =>
        Task.FromResult(_byBeid.TryGetValue(businessEntityId, out var u) ? u : null);
}

/// <summary>Accepts only the test workload assertions.</summary>
public sealed class FakeServiceAssertionValidator : IServiceAssertionValidator
{
    public Task<ServiceAssertion?> ValidateAsync(string assertion, CancellationToken cancellationToken) =>
        Task.FromResult<ServiceAssertion?>(assertion switch
        {
            OAuthTestFactory.ValidServiceAssertion => new(OAuthTestFactory.TrustedServicePrincipalId),
            OAuthTestFactory.ValidHostedAssertion => new(OAuthTestFactory.HostedServicePrincipalId),
            OAuthTestFactory.ValidUnprofiledAssertion => new(OAuthTestFactory.UnprofiledServicePrincipalId),
            OAuthTestFactory.ValidHostedFinanceAssertion => new(OAuthTestFactory.HostedFinanceServicePrincipalId),
            OAuthTestFactory.ValidHostedPeopleAssertion => new(OAuthTestFactory.HostedPeopleServicePrincipalId),
            _ => null,
        });
}
