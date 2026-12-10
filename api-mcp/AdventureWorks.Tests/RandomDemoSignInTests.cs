using System.Net;
using System.Text;
using System.Text.Json;
using AdventureWorks.Auth;
using AdventureWorks.Services;
using Xunit;

namespace AdventureWorks.Tests;

[Collection(OAuthServerCollection.Name)]
public class RandomDemoSignInTests : IClassFixture<OAuthTestFactory>
{
    private readonly OAuthTestFactory _factory;
    private readonly ResolvedUser _consumer = new()
    {
        Subject = "55555555-5555-5555-5555-555555555555",
        Category = UserCategories.Consumer,
        Roles = [ApplicationRoles.Consumer],
        Scopes = [OAuthScopes.CustomersRead, OAuthScopes.OrdersRead, OAuthScopes.McpAccess],
        DisplayName = "Random Consumer",
        BusinessEntityId = 5001,
        CustomerId = 5002,
    };

    public RandomDemoSignInTests(OAuthTestFactory factory)
    {
        _factory = factory;
        _factory.Directory.Add("random@example.invalid", "unchanged-password", _consumer);
        _factory.Directory.RandomDemoSelector = _ => _consumer;
    }

    private static Dictionary<string, string> Request(string locale = "en") => new()
    {
        ["grant_type"] = EshopRandomDemoGrant.GrantType,
        ["client_id"] = EshopCredentialsGrant.ClientId,
        ["locale"] = locale,
        ["resource"] = OAuthTestFactory.DabResourceIdentifier,
        ["scope"] = "customers.read orders.read mcp.access offline_access",
    };

    [Fact]
    public async Task Random_login_issues_real_owner_tokens_and_refresh_preserves_identity()
    {
        using var client = _factory.CreateClient();
        _factory.Directory.RandomDemoSelector = country =>
        {
            Assert.Equal("GB", country);
            return _consumer;
        };
        var response = await client.PostAsync("/token", new FormUrlEncodedContent(Request(" EN-GB ")));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var first = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertOwner(first, OAuthTestFactory.DabResourceIdentifier);
        var refresh = first.RootElement.GetProperty("refresh_token").GetString()!;
        foreach (var resource in new[] { OAuthTestFactory.FunctionsResourceIdentifier, OAuthTestFactory.ResourceIdentifier })
        {
            var renewed = await client.PostAsync("/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = EshopCredentialsGrant.ClientId,
                ["refresh_token"] = refresh,
                ["resource"] = resource,
            }));
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
            using var token = JsonDocument.Parse(await renewed.Content.ReadAsStringAsync());
            AssertOwner(token, resource, resource != OAuthTestFactory.ResourceIdentifier);
            refresh = token.RootElement.GetProperty("refresh_token").GetString()!;
        }
        Assert.NotNull(await _factory.Directory.AuthenticateAsync("random@example.invalid", "unchanged-password"));
    }

    [Theory]
    [InlineData("client_id", "adventureworks-admin")]
    [InlineData("client_id", "adventureworks-manufacturing")]
    [InlineData("client_id", "mcp-inspector")]
    [InlineData("resource", OAuthTestFactory.ResourceIdentifier)]
    [InlineData("resource", "https://untrusted.invalid")]
    [InlineData("locale", "")]
    [InlineData("locale", "unsupported")]
    [InlineData("username", "random@example.invalid")]
    [InlineData("password", "unchanged-password")]
    [InlineData("business_entity_id", "5001")]
    public async Task Invalid_requests_are_denied_before_selection(string parameter, string value)
    {
        _factory.Directory.RandomDemoSelector = _ => throw new Xunit.Sdk.XunitException("Selection must not run");
        var request = Request();
        request[parameter] = value;
        using var client = _factory.CreateClient();
        var response = await client.PostAsync("/token", new FormUrlEncodedContent(request));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("access_token", body);
    }

    [Fact]
    public async Task Empty_population_is_an_explicit_failure()
    {
        _factory.Directory.RandomDemoSelector = _ => null;
        using var client = _factory.CreateClient();
        var response = await client.PostAsync("/token", new FormUrlEncodedContent(Request()));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(EshopRandomDemoGrant.NoEligibleUsers, body.RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("employee", 5002)]
    [InlineData("consumer", 0)]
    public async Task Directory_cannot_grant_an_internal_or_customerless_identity(string category, int customerId)
    {
        _factory.Directory.RandomDemoSelector = _ => new ResolvedUser
        {
            Subject = _consumer.Subject,
            Category = category,
            Roles = _consumer.Roles,
            Scopes = _consumer.Scopes,
            DisplayName = _consumer.DisplayName,
            BusinessEntityId = _consumer.BusinessEntityId,
            CustomerId = customerId,
        };
        using var client = _factory.CreateClient();
        var response = await client.PostAsync("/token", new FormUrlEncodedContent(Request()));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("access_token", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("en", "US")]
    [InlineData("en-ca", "CA")]
    [InlineData("en-au", "AU")]
    [InlineData("en-nz", "NZ")]
    [InlineData("en-ie", "IE")]
    [InlineData(" fr ", "FR")]
    [InlineData("ZH-CHT", "TW")]
    [InlineData("unknown", null)]
    [InlineData(null, null)]
    public void Locale_uses_existing_country_mapping_without_unknown_fallback(string? locale, string? expected) =>
        Assert.Equal(expected, CustomerGeneratorService.CountryCodeForLocale(locale));

    private void AssertOwner(JsonDocument token, string audience, bool ownerClaims = true)
    {
        var payload = token.RootElement.GetProperty("access_token").GetString()!.Split('.')[1];
        payload = payload.Replace('-', '+').Replace('_', '/');
        using var claims = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(
            payload.PadRight((payload.Length + 3) / 4 * 4, '='))));
        var root = claims.RootElement;
        Assert.Equal(audience, root.GetProperty("aud").GetString());
        Assert.Equal(_consumer.Subject, root.GetProperty("sub").GetString());
        Assert.Equal("consumer", root.GetProperty("roles").GetString());
        Assert.Equal(EshopCredentialsGrant.ClientId, root.GetProperty("app").GetString());
        if (ownerClaims)
        {
            Assert.Equal("5001", root.GetProperty("business_entity_id").GetString());
            Assert.Equal("5002", root.GetProperty("customer_id").GetString());
        }
        Assert.DoesNotContain("sales.write", root.GetProperty("scope").GetString()!);
    }
}
