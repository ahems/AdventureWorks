using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AdventureWorks.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdventureWorks.Tests;

/// <summary>
/// Covers the "sign in once, then silent" behaviour for first-party apps (no consent page,
/// offline_access refresh tokens) and the managed-identity service grant used by the
/// backend AI agents.
/// </summary>
[Collection(OAuthServerCollection.Name)]
public class SilentAuthAndServiceGrantTests : IClassFixture<OAuthTestFactory>
{
    private const string Client = "adventureworks-eshop";
    private const string Redirect = "http://localhost:5173/oauth/callback";
    private const string Subject = "33333333-3333-3333-3333-333333333333";

    private readonly OAuthTestFactory _factory;

    public SilentAuthAndServiceGrantTests(OAuthTestFactory factory)
    {
        _factory = factory;
        _factory.Directory.Add("silent@demo.test", "pw-silent", new ResolvedUser
        {
            Subject = Subject,
            Category = UserCategories.Consumer,
            Roles = new[] { ApplicationRoles.Consumer },
            Scopes = new[] { OAuthScopes.McpAccess, OAuthScopes.ProductsRead, OAuthScopes.OrdersRead },
            DisplayName = "Silent Consumer",
            BusinessEntityId = 3001,
        });
        _factory.Directory.Add("eshop@demo.test", "pw-eshop", new ResolvedUser
        {
            Subject = "44444444-4444-4444-4444-444444444444",
            Category = UserCategories.Consumer,
            Roles = new[] { ApplicationRoles.Consumer },
            Scopes = new[]
            {
                OAuthScopes.McpAccess, OAuthScopes.ProductsRead, OAuthScopes.OrdersRead,
                OAuthScopes.OrdersWrite, OAuthScopes.CustomersRead, OAuthScopes.CustomersWrite,
            },
            DisplayName = "E-shop Consumer",
            CustomerId = 4002,
            BusinessEntityId = 4001,
        });
    }

    private HttpClient CreateClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = true,
    });

    [Fact]
    public async Task Trusted_first_party_client_gets_code_without_consent_page()
    {
        var client = CreateClient();
        await LoginAsync(client);

        var response = await client.GetAsync(AuthorizeQuery(Challenge(CreateVerifier()), "mcp.access products.read", OAuthTestFactory.DabResourceIdentifier, "auto"));

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var q = Parse(response.Headers.Location!.Query);
        Assert.False(string.IsNullOrEmpty(q.GetValueOrDefault("code")));
        Assert.Equal("auto", q.GetValueOrDefault("state"));
    }

    [Fact]
    public async Task Refresh_token_issues_new_access_token_for_same_resource()
    {
        var client = CreateClient();
        await LoginAsync(client);
        var verifier = CreateVerifier();

        var authorize = await client.GetAsync(AuthorizeQuery(Challenge(verifier), "mcp.access products.read offline_access", OAuthTestFactory.DabResourceIdentifier, "r1"));
        Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
        var code = Parse(authorize.Headers.Location!.Query)["code"];

        var first = await PostAsync(client, new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = Client,
            ["redirect_uri"] = Redirect,
            ["code_verifier"] = verifier,
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var refreshToken = first.RootElement.GetProperty("refresh_token").GetString();
        Assert.False(string.IsNullOrEmpty(refreshToken));

        var refreshed = await PostAsync(client, new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken!,
            ["client_id"] = Client,
        });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);

        var payload = DecodeJwtPayload(refreshed.RootElement.GetProperty("access_token").GetString()!);
        Assert.Equal(OAuthTestFactory.DabResourceIdentifier, Audience(payload));
        Assert.Equal(Subject, payload.GetProperty("sub").GetString());
        Assert.Equal(Client, payload.GetProperty("app").GetString());
        Assert.True(refreshed.RootElement.TryGetProperty("refresh_token", out _));
    }

    [Fact]
    public async Task Refresh_token_can_switch_between_allowed_resources()
    {
        var client = CreateClient();
        var refreshToken = await GetDabRefreshTokenAsync(client);

        var mcp = await PostAsync(client, new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = Client,
            ["resource"] = OAuthTestFactory.ResourceIdentifier,
        });
        Assert.Equal(HttpStatusCode.OK, mcp.StatusCode);
        var mcpPayload = DecodeJwtPayload(mcp.RootElement.GetProperty("access_token").GetString()!);
        Assert.Equal(OAuthTestFactory.ResourceIdentifier, Audience(mcpPayload));
        Assert.Equal(Subject, mcpPayload.GetProperty("sub").GetString());
        Assert.Contains("mcp.access", mcp.RootElement.GetProperty("scope").GetString()!.Split(' '));

        var dab = await PostAsync(client, new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = mcp.RootElement.GetProperty("refresh_token").GetString()!,
            ["client_id"] = Client,
            ["resource"] = OAuthTestFactory.DabResourceIdentifier,
        });
        Assert.Equal(HttpStatusCode.OK, dab.StatusCode);
        Assert.Equal(OAuthTestFactory.DabResourceIdentifier,
            Audience(DecodeJwtPayload(dab.RootElement.GetProperty("access_token").GetString()!)));
    }

    [Fact]
    public async Task Eshop_credentials_grant_issues_scoped_resource_token_and_refreshes_to_functions()
    {
        var client = CreateClient();
        var dab = await PostAsync(client, new()
        {
            ["grant_type"] = EshopCredentialsGrant.GrantType,
            ["client_id"] = Client,
            ["username"] = "eshop@demo.test",
            ["password"] = "pw-eshop",
            ["resource"] = OAuthTestFactory.DabResourceIdentifier,
            ["scope"] = "customers.read customers.write orders.read orders.write offline_access",
        });

        Assert.Equal(HttpStatusCode.OK, dab.StatusCode);
        var dabPayload = DecodeJwtPayload(dab.RootElement.GetProperty("access_token").GetString()!);
        Assert.Equal(OAuthTestFactory.DabResourceIdentifier, Audience(dabPayload));
        Assert.Equal("consumer", dabPayload.GetProperty("roles").GetString());
        Assert.Equal("4001", dabPayload.GetProperty("business_entity_id").GetString());
        Assert.Equal("4002", dabPayload.GetProperty("customer_id").GetString());
        Assert.True(dabPayload.TryGetProperty("scope", out var scopesClaim));
        Assert.Contains("customers.write", scopesClaim.GetString()!.Split(' '));

        var functions = await PostAsync(client, new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = Client,
            ["refresh_token"] = dab.RootElement.GetProperty("refresh_token").GetString()!,
            ["resource"] = OAuthTestFactory.FunctionsResourceIdentifier,
        });

        Assert.Equal(HttpStatusCode.OK, functions.StatusCode);
        var functionsPayload = DecodeJwtPayload(
            functions.RootElement.GetProperty("access_token").GetString()!);
        Assert.Equal(OAuthTestFactory.FunctionsResourceIdentifier, Audience(functionsPayload));
        Assert.Equal("4001", functionsPayload.GetProperty("business_entity_id").GetString());
        Assert.Equal("4002", functionsPayload.GetProperty("customer_id").GetString());
    }

    [Fact]
    public async Task Eshop_credentials_grant_rejects_invalid_password_and_non_consumer_accounts()
    {
        var client = CreateClient();
        var invalidPassword = await PostAsync(client, new()
        {
            ["grant_type"] = EshopCredentialsGrant.GrantType,
            ["client_id"] = Client,
            ["username"] = "eshop@demo.test",
            ["password"] = "wrong",
            ["resource"] = OAuthTestFactory.DabResourceIdentifier,
            ["scope"] = "customers.read",
        });
        Assert.NotEqual(HttpStatusCode.OK, invalidPassword.StatusCode);

        var internalAccount = await PostAsync(client, new()
        {
            ["grant_type"] = EshopCredentialsGrant.GrantType,
            ["client_id"] = Client,
            ["username"] = "silent@demo.test",
            ["password"] = "pw-silent",
            ["resource"] = OAuthTestFactory.DabResourceIdentifier,
            ["scope"] = "customers.read",
        });
        Assert.NotEqual(HttpStatusCode.OK, internalAccount.StatusCode);

        var wrongClient = await PostAsync(client, new()
        {
            ["grant_type"] = EshopCredentialsGrant.GrantType,
            ["client_id"] = "adventureworks-admin",
            ["username"] = "eshop@demo.test",
            ["password"] = "pw-eshop",
            ["resource"] = OAuthTestFactory.DabResourceIdentifier,
            ["scope"] = "customers.read",
        });
        Assert.NotEqual(HttpStatusCode.OK, wrongClient.StatusCode);
    }

    [Fact]
    public async Task Refresh_token_for_unknown_resource_is_rejected()
    {
        var client = CreateClient();
        var refreshToken = await GetDabRefreshTokenAsync(client);

        var response = await PostAsync(client, new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = Client,
            ["resource"] = "https://evil.example.com/api",
        });
        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<string> GetDabRefreshTokenAsync(HttpClient client)
    {
        await LoginAsync(client);
        var verifier = CreateVerifier();
        var authorize = await client.GetAsync(AuthorizeQuery(Challenge(verifier), "mcp.access products.read offline_access", OAuthTestFactory.DabResourceIdentifier, "rs"));
        Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
        var token = await PostAsync(client, new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = Parse(authorize.Headers.Location!.Query)["code"],
            ["client_id"] = Client,
            ["redirect_uri"] = Redirect,
            ["code_verifier"] = verifier,
        });
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        return token.RootElement.GetProperty("refresh_token").GetString()!;
    }

    [Fact]
    public async Task Service_grant_with_valid_assertion_issues_mcp_service_token()
    {
        var client = CreateClient();
        var response = await PostAsync(client, new()
        {
            ["grant_type"] = ManagedIdentityGrant.GrantType,
            ["client_id"] = AuthorizationServerOptions.ServiceClientId,
            ["assertion"] = OAuthTestFactory.ValidServiceAssertion,
            ["resource"] = OAuthTestFactory.ResourceIdentifier,
            ["scope"] = "products.read",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = DecodeJwtPayload(response.RootElement.GetProperty("access_token").GetString()!);
        Assert.Equal(OAuthTestFactory.ResourceIdentifier, Audience(payload));
        Assert.Equal("service:" + OAuthTestFactory.TrustedServicePrincipalId, payload.GetProperty("sub").GetString());
        Assert.Equal(UserCategories.Service, payload.GetProperty("category").GetString());
        Assert.Equal(
            new[] { OAuthScopes.McpAccess, OAuthScopes.ProductsRead }.OrderBy(scope => scope),
            response.RootElement.GetProperty("scope").GetString()!.Split(' ').OrderBy(scope => scope));
        Assert.False(response.RootElement.TryGetProperty("refresh_token", out _));
    }

    [Fact]
    public async Task Service_grant_requires_explicit_known_scopes_and_never_grants_all_by_default()
    {
        var client = CreateClient();
        foreach (var scope in new[] { null, "products.read unknown.scope" })
        {
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = ManagedIdentityGrant.GrantType,
                ["client_id"] = AuthorizationServerOptions.ServiceClientId,
                ["assertion"] = OAuthTestFactory.ValidServiceAssertion,
                ["resource"] = OAuthTestFactory.ResourceIdentifier,
            };
            if (scope is not null)
            {
                form["scope"] = scope;
            }

            var response = await PostAsync(client, form);
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Theory]
    [InlineData("functions", "products.read", true)]
    [InlineData("functions", "mcp.access admin.write", true)]
    [InlineData("functions", "mcp.access manufacturing.write", false)]
    [InlineData("functions", "mcp.access mcp.admin", false)]
    [InlineData("functions", "products.read mcp.admin", false)]
    [InlineData("hosted", "mcp.access manufacturing.read manufacturing.write", true)]
    [InlineData("hosted", "mcp.access admin.write", false)]
    [InlineData("hosted", "mcp.access mcp.admin", false)]
    [InlineData("finance", "mcp.access finance.read finance.write", true)]
    [InlineData("finance", "finance.read", true)]
    [InlineData("finance", "mcp.access manufacturing.write", false)]
    [InlineData("finance", "mcp.access admin.write", false)]
    [InlineData("hosted", "mcp.access finance.read", false)]
    [InlineData("functions", "mcp.access finance.write", false)]
    [InlineData("unprofiled", "mcp.access products.read", false)]
    [InlineData("hosted", "mcp.access manufacturing.read people.read", true)]
    [InlineData("hosted", "mcp.access people.pay.read", false)]
    [InlineData("people", "mcp.access people.read people.pay.read finance.read manufacturing.read", true)]
    [InlineData("people", "mcp.access people.read people.write people.pay.read", true)]
    [InlineData("people", "mcp.access people.pay.write", false)]
    [InlineData("people", "mcp.access finance.write", false)]
    [InlineData("people", "mcp.access manufacturing.write", false)]
    [InlineData("finance", "mcp.access people.read", false)]
    [InlineData("functions", "mcp.access people.read", false)]
    public async Task Service_grant_enforces_the_validated_principals_scope_profile(
        string profile, string scopes, bool allowed)
    {
        var assertion = profile switch
        {
            "functions" => OAuthTestFactory.ValidServiceAssertion,
            "hosted" => OAuthTestFactory.ValidHostedAssertion,
            "finance" => OAuthTestFactory.ValidHostedFinanceAssertion,
            "people" => OAuthTestFactory.ValidHostedPeopleAssertion,
            _ => OAuthTestFactory.ValidUnprofiledAssertion,
        };
        using var factory = new OAuthTestFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });
        var response = await PostAsync(client, new()
        {
            ["grant_type"] = ManagedIdentityGrant.GrantType,
            ["client_id"] = AuthorizationServerOptions.ServiceClientId,
            ["assertion"] = assertion,
            ["resource"] = OAuthTestFactory.ResourceIdentifier,
            ["scope"] = scopes,
        });

        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
        if (allowed)
        {
            var actual = DecodeJwtPayload(response.RootElement.GetProperty("access_token").GetString()!)
                .GetProperty("scope").GetString()!.Split(' ').OrderBy(scope => scope);
            Assert.Equal(scopes.Split(' ').Append(OAuthScopes.McpAccess).Distinct().OrderBy(scope => scope), actual);
        }
        else
        {
            Assert.Equal("invalid_scope", response.RootElement.GetProperty("error").GetString());
            Assert.False(response.RootElement.TryGetProperty("access_token", out _));
        }
    }

    [Theory]
    [InlineData("functions", "manufacturing", OAuthTestFactory.ValidServiceAssertion, "products.read")]
    [InlineData("functions", "finance", OAuthTestFactory.ValidServiceAssertion, "products.read")]
    [InlineData("manufacturing", "finance", OAuthTestFactory.ValidHostedAssertion, "manufacturing.read")]
    [InlineData("finance", "manufacturing", OAuthTestFactory.ValidHostedFinanceAssertion, "finance.read")]
    public async Task Service_grant_fails_closed_when_principal_profiles_overlap(
        string source, string target, string assertion, string scope)
    {
        using var factory = new OAuthTestFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });
        var options = factory.Services.GetRequiredService<AuthorizationServerOptions>();
        var originals = (options.FunctionsServicePrincipalId, options.HostedManufacturingServicePrincipalId,
            options.HostedFinanceServicePrincipalId);
        var sourceId = source switch
        {
            "functions" => options.FunctionsServicePrincipalId,
            "manufacturing" => options.HostedManufacturingServicePrincipalId,
            _ => options.HostedFinanceServicePrincipalId,
        };
        if (target == "manufacturing")
            options.HostedManufacturingServicePrincipalId = sourceId;
        else
            options.HostedFinanceServicePrincipalId = sourceId;
        try
        {
            var response = await PostAsync(client, new()
            {
                ["grant_type"] = ManagedIdentityGrant.GrantType,
                ["client_id"] = AuthorizationServerOptions.ServiceClientId,
                ["assertion"] = assertion,
                ["resource"] = OAuthTestFactory.ResourceIdentifier,
                ["scope"] = scope,
            });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_scope", response.RootElement.GetProperty("error").GetString());
            Assert.False(response.RootElement.TryGetProperty("access_token", out _));
        }
        finally
        {
            (options.FunctionsServicePrincipalId, options.HostedManufacturingServicePrincipalId,
                options.HostedFinanceServicePrincipalId) = originals;
        }
    }

    [Fact]
    public async Task Service_grant_with_invalid_assertion_is_rejected()
    {
        var client = CreateClient();
        var response = await PostAsync(client, new()
        {
            ["grant_type"] = ManagedIdentityGrant.GrantType,
            ["client_id"] = AuthorizationServerOptions.ServiceClientId,
            ["assertion"] = "forged",
            ["resource"] = OAuthTestFactory.ResourceIdentifier,
        });

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Service_grant_for_non_mcp_resource_is_rejected()
    {
        var client = CreateClient();
        var response = await PostAsync(client, new()
        {
            ["grant_type"] = ManagedIdentityGrant.GrantType,
            ["client_id"] = AuthorizationServerOptions.ServiceClientId,
            ["assertion"] = OAuthTestFactory.ValidServiceAssertion,
            ["resource"] = OAuthTestFactory.DabResourceIdentifier,
        });

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Service_grant_is_refused_for_user_facing_clients()
    {
        var client = CreateClient();
        var response = await PostAsync(client, new()
        {
            ["grant_type"] = ManagedIdentityGrant.GrantType,
            ["client_id"] = Client,
            ["assertion"] = OAuthTestFactory.ValidServiceAssertion,
            ["resource"] = OAuthTestFactory.ResourceIdentifier,
        });

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
    }

    // ---------------------------------------------------------------- helpers

    private static async Task LoginAsync(HttpClient client)
    {
        var response = await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "silent@demo.test",
            ["password"] = "pw-silent",
            ["returnUrl"] = "/",
        }));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
    }

    private static string AuthorizeQuery(string challenge, string scope, string resource, string state) =>
        $"/authorize?client_id={Client}&redirect_uri={Uri.EscapeDataString(Redirect)}" +
        $"&response_type=code&scope={Uri.EscapeDataString(scope)}&state={state}" +
        $"&code_challenge={challenge}&code_challenge_method=S256&resource={Uri.EscapeDataString(resource)}";

    private sealed class TokenResponse
    {
        public HttpStatusCode StatusCode { get; init; }
        public JsonElement RootElement { get; init; }
    }

    private static async Task<TokenResponse> PostAsync(HttpClient client, Dictionary<string, string> form)
    {
        var response = await client.PostAsync("/token", new FormUrlEncodedContent(form));
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return new TokenResponse { StatusCode = response.StatusCode, RootElement = doc.RootElement.Clone() };
    }

    private static string CreateVerifier() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static JsonElement DecodeJwtPayload(string jwt)
    {
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
        return doc.RootElement.Clone();
    }

    private static string Audience(JsonElement payload)
    {
        var aud = payload.GetProperty("aud");
        return aud.ValueKind == JsonValueKind.Array ? aud[0].GetString()! : aud.GetString()!;
    }

    private static Dictionary<string, string> Parse(string query) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(kv => Uri.UnescapeDataString(kv[0]), kv => kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty);
}
