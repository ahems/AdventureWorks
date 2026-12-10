namespace AdventureWorks.Auth;

/// <summary>Intentional passwordless access to random consumers in this disposable demo.</summary>
public static class EshopRandomDemoGrant
{
    public const string GrantType = "urn:adventureworks:params:oauth:grant-type:eshop-random-demo";
    public const string NoEligibleUsers = "demo_users_unavailable";
}
