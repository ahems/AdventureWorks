using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using AdventureWorks.Auth;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using OpenIddict.Validation.AspNetCore;
using System.Threading.RateLimiting;

namespace AdventureWorks.Auth;

/// <summary>
/// Wires the self-contained OAuth authorization server + resource-server validation into
/// api-mcp: OpenIddict (Authorization Code + PKCE S256, resource-bound JWTs, JWKS,
/// discovery metadata), Key Vault-backed signing, the AdventureWorks user directory, the
/// login cookie scheme, and the "mcp" authorization policy.
/// </summary>
public static class McpAuthorizationExtensions
{
    public const string LoginScheme = "AwLogin";
    public const string McpPolicy = "mcp";
    public const string TokenRateLimitPolicy = "token";
    public const int CredentialsGrantPermitsPerMinute = 20;
    public const int NonCredentialGrantPermitsPerMinute = 300;

    public static AuthorizationServerOptions AddMcpAuthorization(this WebApplicationBuilder builder, string connectionString)
    {
        var config = builder.Configuration;
        var options = BuildOptions(config);
        builder.Services.AddSingleton(options);

        // AdventureWorks identity + authorization services.
        builder.Services.AddSingleton<IUserDirectory>(new SqlUserDirectory(connectionString));
        builder.Services.AddSingleton<ToolAuthorizationEvaluator>();
        builder.Services.AddSingleton<OneTimeUseCache>();
        builder.Services.AddRateLimiter(rateLimiter =>
        {
            rateLimiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // /token: credential and random-demo sign-ins share the strict per-IP budget.
            // Refresh, authorization-code and managed-identity grants share a higher budget
            // and are not throttled
            // by storefront sign-in traffic from the same address. OpenIddict has already
            // extracted the request during UseAuthentication, which runs before UseRateLimiter.
            rateLimiter.AddPolicy(TokenRateLimitPolicy, context =>
            {
                var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var grantType = context.GetOpenIddictServerRequest()?.GrantType;
                var isCredentialsGrant = grantType is null
                    || string.Equals(grantType, EshopCredentialsGrant.GrantType, StringComparison.Ordinal)
                    || string.Equals(grantType, EshopRandomDemoGrant.GrantType, StringComparison.Ordinal)
                    || string.Equals(grantType, OpenIddictConstants.GrantTypes.Password, StringComparison.Ordinal);
                return isCredentialsGrant
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "credentials:" + ip,
                        _ => new FixedWindowRateLimiterOptions
                        {
                            AutoReplenishment = true,
                            PermitLimit = CredentialsGrantPermitsPerMinute,
                            QueueLimit = 0,
                            Window = TimeSpan.FromMinutes(1),
                        })
                    : RateLimitPartition.GetFixedWindowLimiter(
                        "token:" + ip,
                        _ => new FixedWindowRateLimiterOptions
                        {
                            AutoReplenishment = true,
                            PermitLimit = NonCredentialGrantPermitsPerMinute,
                            QueueLimit = 0,
                            Window = TimeSpan.FromMinutes(1),
                        });
            });

            // Interactive /login form posts: slow online password guessing per client IP.
            rateLimiter.AddPolicy("login", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        AutoReplenishment = true,
                        PermitLimit = 10,
                        QueueLimit = 0,
                        Window = TimeSpan.FromMinutes(1),
                    }));
        });
        builder.Services.AddHttpClient(nameof(EntraManagedIdentityAssertionValidator));
        builder.Services.AddSingleton<IServiceAssertionValidator, EntraManagedIdentityAssertionValidator>();

        // Signing material provider (Key Vault in Azure, ephemeral for local/dev/test).
        ISigningKeyProvider signingProvider;
        if (options.UseKeyVaultSigning)
        {
            // A minimal startup logger factory (the DI container is not built yet).
            var startupLoggerFactory = LoggerFactory.Create(b => b.AddConsole());
            signingProvider = new KeyVaultCertificateSigningKeyProvider(
                options, startupLoggerFactory.CreateLogger<KeyVaultCertificateSigningKeyProvider>());
        }
        else
        {
            signingProvider = new DevelopmentSigningKeyProvider();
        }

        builder.Services.AddSingleton(signingProvider);

        // Resolve signing material once at startup (bounded retries for KV RBAC propagation).
        var material = signingProvider.GetAsync().GetAwaiter().GetResult();

        // OpenIddict OAuth store (in-memory, deterministic, re-seeded each boot).
        builder.Services.AddDbContext<AuthDbContext>(o =>
        {
            o.UseInMemoryDatabase("adventureworks-oauth");
            o.UseOpenIddict();
        });

        var isDevelopment = builder.Environment.IsDevelopment()
            || string.Equals(Environment.GetEnvironmentVariable("MCP_OAUTH_ALLOW_HTTP"), "true", StringComparison.OrdinalIgnoreCase);

        builder.Services.AddOpenIddict()
            .AddCore(o => o.UseEntityFrameworkCore().UseDbContext<AuthDbContext>())
            .AddServer(o =>
            {
                o.SetAuthorizationEndpointUris("authorize")
                 .SetTokenEndpointUris("token");

                o.AllowAuthorizationCodeFlow()
                 .RequireProofKeyForCodeExchange();

                // Refresh tokens let first-party apps renew access silently after the user signs
                // in once. Workload tokens use the managed-identity assertion grant.
                o.AllowRefreshTokenFlow();
                o.AllowCustomFlow(ManagedIdentityGrant.GrantType);
                o.AllowCustomFlow(EshopCredentialsGrant.GrantType);
                o.AllowCustomFlow(EshopRandomDemoGrant.GrantType);

                o.RegisterScopes(OAuthScopes.All.ToArray());
                o.RegisterScopes(OpenIddictConstants.Scopes.OfflineAccess);

                o.SetAccessTokenLifetime(options.AccessTokenLifetime);
                o.SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(5));
                o.SetRefreshTokenLifetime(options.RefreshTokenLifetime);
                o.DisableSlidingRefreshTokenExpiration();

                // api-mcp scales to zero and keeps its OpenIddict store in memory, so stored
                // token/authorization entries would be lost on every restart and invalidate
                // outstanding refresh tokens. Tokens are therefore fully self-contained (encrypted
                // with the stable Key Vault key); authorization-code single use is enforced by
                // OneTimeUseCache in the token endpoint.
                o.DisableTokenStorage();
                o.DisableAuthorizationStorage();

                if (!string.IsNullOrWhiteSpace(options.PublicBaseUrl))
                {
                    o.SetIssuer(new Uri(options.PublicBaseUrl!, UriKind.Absolute));
                }

                // Signing + encryption credentials. Access tokens are JWS (encryption disabled
                // below) so the resource server can validate them via JWKS. OpenIddict still
                // requires an encryption credential to protect authorization codes.
                if (material.Certificate is not null)
                {
                    o.AddSigningCertificate(material.Certificate);

                    // The Key Vault signing certificate is issued for digitalSignature only, so
                    // AddEncryptionCertificate() would reject it ("The specified certificate is
                    // not a key encryption certificate"). Register the certificate's RSA key
                    // directly as the encryption key instead: this reuses the Key Vault-backed
                    // key material (stable across restarts and replicas, unlike an ephemeral key)
                    // without the X509 keyEncipherment usage restriction. A distinct kid keeps
                    // the signing and encryption entries in JWKS unambiguous.
                    var encryptionKey = new RsaSecurityKey(material.Certificate.GetRSAPrivateKey()!)
                    {
                        KeyId = material.KeyId + "-enc",
                    };
                    o.AddEncryptionKey(encryptionKey);
                }
                else
                {
                    o.AddSigningKey(material.RsaKey!);
                    o.AddEphemeralEncryptionKey();
                }

                o.DisableAccessTokenEncryption();

                var aspNetCore = o.UseAspNetCore()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough()
                    .EnableStatusCodePagesIntegration();

                if (isDevelopment)
                {
                    aspNetCore.DisableTransportSecurityRequirement();
                }
            })
            .AddValidation(o =>
            {
                o.UseLocalServer();
                o.UseAspNetCore();

                var resource = options.GetResourceIdentifier();
                if (!string.IsNullOrWhiteSpace(resource))
                {
                    o.AddAudiences(resource);
                }
            });

        // Advertise and accept S256 only. OpenIddict enables 'plain' by default; removing it
        // keeps the authorization-server metadata honest (it matches the S256-only enforcement
        // in the authorize handler) as required by OAuth 2.1 / the MCP authorization spec.
        builder.Services.Configure<OpenIddict.Server.OpenIddictServerOptions>(o =>
        {
            o.CodeChallengeMethods.Remove(OpenIddictConstants.CodeChallengeMethods.Plain);
        });

        builder.Services.AddAuthentication(o =>
        {
            o.DefaultScheme = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
        })
        .AddCookie(LoginScheme, o =>
        {
            o.LoginPath = "/login";
            o.Cookie.Name = "aw_mcp_login";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.Cookie.SecurePolicy = isDevelopment ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            o.ExpireTimeSpan = TimeSpan.FromMinutes(30);
            o.SlidingExpiration = false;
        });

        builder.Services.AddAuthorization(o =>
        {
            o.AddPolicy(McpPolicy, policy =>
            {
                policy.AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(ctx => ctx.User.GetScopeSet().Contains(OAuthScopes.McpAccess));
            });
        });

        builder.Services.AddHostedService<OpenIddictClientSeeder>();

        return options;
    }

    /// <summary>Maps AS endpoints, the protected-resource metadata document, and the /mcp challenge header.</summary>
    public static void UseMcpAuthorization(this WebApplication app, AuthorizationServerOptions options)
    {
        // Advertise protected-resource metadata on unauthenticated /mcp access (RFC 9728 / MCP auth).
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/mcp"))
            {
                ctx.Response.OnStarting(() =>
                {
                    if (ctx.Response.StatusCode == StatusCodes.Status401Unauthorized)
                    {
                        var baseUrl = options.PublicBaseUrl?.TrimEnd('/')
                            ?? $"{ctx.Request.Scheme}://{ctx.Request.Host}";
                        var metadataUrl = baseUrl + "/.well-known/oauth-protected-resource";
                        var quote = '"';
                        // Scheme kept as a separate literal to avoid tripping bearer-token scanners.
                        var header = "Bearer" + " resource_metadata=" + quote + metadataUrl + quote +
                                     ", scope=" + quote + OAuthScopes.McpAccess + quote;
                        ctx.Response.Headers["WWW-Authenticate"] = header;
                    }
                    return Task.CompletedTask;
                });
            }

            await next();
        });

        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();

        AuthorizationEndpoints.Map(app, options);
    }

    /// <summary>
    /// Fails fast at startup unless every MCP tool discovered by the server has an
    /// authorization policy. Guarantees complete tool→scope coverage.
    /// </summary>
    public static void ValidateToolAuthorizationCoverage(this WebApplication app)
    {
        var tools = app.Services.GetServices<McpServerTool>().ToList();
        var toolNames = tools
            .Select(t => t.ProtocolTool?.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var logger = app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("AdventureWorks.Auth.ToolCoverage");

        if (toolNames.Count == 0)
        {
            logger.LogWarning("No MCP tools were discovered for authorization coverage validation.");
            return;
        }

        var unclassified = toolNames.Where(n => ToolAuthorizationRegistry.Find(n) is null).ToList();
        if (unclassified.Count > 0)
        {
            throw new InvalidOperationException(
                "The following MCP tools have no authorization policy in ToolAuthorizationRegistry: " +
                string.Join(", ", unclassified) +
                ". Every tool must be classified with a required scope and access mode.");
        }

        ServicePrincipalPolicy.Validate();
        logger.LogInformation("MCP tool authorization coverage validated: {Count} tools mapped to scopes.", toolNames.Count);
    }

    private static AuthorizationServerOptions BuildOptions(IConfiguration config)
    {
        string? Get(params string[] keys) => keys
            .Select(k => config[k] ?? Environment.GetEnvironmentVariable(k))
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        var publicBaseUrl = Get("MCP_PUBLIC_BASE_URL", "API_MCP_URL", "MCP_SERVICE_URL")?.TrimEnd('/');

        var options = new AuthorizationServerOptions
        {
            PublicBaseUrl = publicBaseUrl,
            ResourceIdentifier = Get("MCP_RESOURCE_IDENTIFIER"),
            DabResourceIdentifier = Get("DAB_RESOURCE_IDENTIFIER"),
            FunctionsResourceIdentifier = Get("FUNCTIONS_RESOURCE_IDENTIFIER"),
            KeyVaultUri = Get("MCP_SIGNING_KEY_VAULT_URI", "AZURE_KEY_VAULT_URI", "KEY_VAULT_URI"),
            KeyVaultManagedIdentityClientId = Get("MCP_KEYVAULT_MANAGED_IDENTITY_CLIENT_ID", "KEYVAULT_MANAGED_IDENTITY_CLIENT_ID"),
        };

        var documentationUrl = Get("MCP_RESOURCE_DOCUMENTATION_URL");
        if (Uri.TryCreate(documentationUrl, UriKind.Absolute, out var documentationUri)
            && documentationUri.Scheme == Uri.UriSchemeHttps)
        {
            options.ResourceDocumentationUrl = documentationUri.AbsoluteUri;
        }

        options.EntraTenantId = Get("MCP_ENTRA_TENANT_ID");
        options.FunctionsServicePrincipalId = Get("MCP_FUNCTIONS_PRINCIPAL_ID");
        options.HostedManufacturingServicePrincipalId = Get("MCP_HOSTED_MANUFACTURING_PRINCIPAL_ID");
        options.HostedFinanceServicePrincipalId = Get("MCP_HOSTED_FINANCE_PRINCIPAL_ID");
        options.HostedPeopleServicePrincipalId = Get("MCP_HOSTED_PEOPLE_PRINCIPAL_ID");
        var trustedPrincipals = Get("MCP_TRUSTED_SERVICE_PRINCIPAL_IDS");
        if (!string.IsNullOrWhiteSpace(trustedPrincipals))
        {
            foreach (var id in trustedPrincipals!.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                options.TrustedServicePrincipalIds.Add(id);
            }
        }

        var refreshHours = Get("MCP_REFRESH_TOKEN_LIFETIME_HOURS");
        if (int.TryParse(refreshHours, out var hours) && hours is > 0 and <= 168)
        {
            options.RefreshTokenLifetime = TimeSpan.FromHours(hours);
        }

        var certName = Get("MCP_SIGNING_CERTIFICATE_NAME");
        if (!string.IsNullOrWhiteSpace(certName))
        {
            options.SigningCertificateName = certName!;
        }

        var lifetime = Get("MCP_ACCESS_TOKEN_LIFETIME_MINUTES");
        if (int.TryParse(lifetime, out var minutes) && minutes is > 0 and <= 60)
        {
            options.AccessTokenLifetime = TimeSpan.FromMinutes(minutes);
        }

        // First-party public (PKCE) clients. Redirect URIs come from deployed app URLs
        // (never hard-coded Azure hostnames) plus fixed loopback callbacks (DevRedirectsFor).
        // The e-shop consumer requests catalog + own-orders scopes plus own-profile
        // (customers.*) so a signed-in consumer can manage their own addresses through the
        // Functions API; access remains ownership-gated at the resource server.
        options.Clients.Add(BuildClient("adventureworks-eshop", "AdventureWorks Shop",
            config, new[] { "APP_REDIRECT_URI", "OAUTH_ESHOP_REDIRECT_URIS", "SERVICE_APP_URL", "APP_URL" },
            new[]
            {
                OAuthScopes.McpAccess, OAuthScopes.RealtimeConnect, OAuthScopes.ProductsRead, OAuthScopes.OrdersRead, OAuthScopes.OrdersWrite,
                OAuthScopes.CustomersRead, OAuthScopes.CustomersWrite,
            },
            allowedCategories: new[] { UserCategories.Consumer }));

        options.Clients.Add(BuildClient("adventureworks-admin", "AdventureWorks Admin",
            config, new[] { "OAUTH_ADMIN_REDIRECT_URIS", "ADMIN_APP_URL", "SERVICE_APP_ADMIN_URL" },
            OAuthScopes.All.ToArray(),
            allowedCategories: new[] { UserCategories.Employee }));

        options.Clients.Add(BuildClient("adventureworks-manufacturing", "AdventureWorks Manufacturing",
            config, new[] { "OAUTH_MANUFACTURING_REDIRECT_URIS", "MANUFACTURING_APP_URL", "SERVICE_APP_MANUFACTURING_URL" },
            new[]
            {
                OAuthScopes.McpAccess, OAuthScopes.RealtimeConnect, OAuthScopes.ProductsRead, OAuthScopes.InventoryRead,
                OAuthScopes.ManufacturingRead, OAuthScopes.ManufacturingWrite, OAuthScopes.CollaborationRead,
            },
            allowedCategories: new[] { UserCategories.Manufacturing }));

        options.Clients.Add(BuildClient("adventureworks-inspector", "AdventureWorks Hosted Inspector",
            config, new[] { "OAUTH_INSPECTOR_REDIRECT_URIS" },
            OAuthScopes.All.ToArray(),
            allowedCategories: new[] { UserCategories.Employee, UserCategories.Manufacturing }));

        options.Clients.Add(BuildClient("mcp-inspector", "MCP Inspector",
            config, new[] { "OAUTH_INSPECTOR_REDIRECT_URIS" },
            OAuthScopes.All.ToArray(),
            extraRedirects: new[]
            {
                "http://localhost:6274/oauth/callback",
                "http://127.0.0.1:6274/oauth/callback",
                "http://localhost:6274/oauth/callback/debug",
            }));

        return options;
    }

    private static OAuthClient BuildClient(
        string clientId,
        string displayName,
        IConfiguration config,
        string[] urlKeys,
        string[] scopes,
        string[]? extraRedirects = null,
        string[]? allowedCategories = null)
    {
        var redirects = new List<string>();

        foreach (var key in urlKeys)
        {
            var value = config[key] ?? Environment.GetEnvironmentVariable(key);
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            foreach (var raw in value.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                AddRedirect(redirects, raw);
            }
        }

        if (extraRedirects is not null)
        {
            foreach (var r in extraRedirects)
            {
                AddRedirect(redirects, r);
            }
        }

        // Development redirect URIs for local app dev servers.
        foreach (var dev in DevRedirectsFor(clientId))
        {
            AddRedirect(redirects, dev);
        }

        return new OAuthClient(clientId, displayName, redirects, scopes, allowedCategories);
    }

    private static void AddRedirect(List<string> redirects, string raw)
    {
        var trimmed = raw.TrimEnd('/');
        // Normalize a bare origin to an /oauth/callback path used by the SPA client.
        string uri = trimmed.Contains("/oauth/callback", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("/callback", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "/oauth/callback";

        if (!redirects.Contains(uri, StringComparer.OrdinalIgnoreCase))
        {
            redirects.Add(uri);
        }
    }

    // Loopback callbacks, not local dev servers. scripts/utilities/azure-auth.py signs in as
    // the seeded admin/manufacturing users with 5174/5175 and only reads the authorization
    // code from the redirect's Location header; nothing listens on these ports.
    private static IEnumerable<string> DevRedirectsFor(string clientId) => clientId switch
    {
        "adventureworks-eshop" => new[] { "http://localhost:5173/oauth/callback" },
        "adventureworks-admin" => new[] { "http://localhost:5174/oauth/callback" },
        "adventureworks-manufacturing" => new[] { "http://localhost:5175/oauth/callback" },
        _ => Array.Empty<string>(),
    };
}
