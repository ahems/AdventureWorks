using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Core;
using Microsoft.Extensions.Configuration;

namespace api_functions.Services;

/// <summary>
/// Direct Foundry procedural items only. The review index owns approval, audience
/// checks, expiry and immediate retirement; the store never receives case data.
/// </summary>
public sealed class BusinessReviewMemory(IConfiguration config, IHttpClientFactory clients, TokenCredential credential)
{
    public const int RetentionDays = 30;
    public static IReadOnlyList<string> LessonOptions { get; } = Array.AsReadOnly<string>(
    [
        "Compare like-for-like reporting periods before attributing a change to an intervention.",
        "Check staffing coverage and approved overtime before recommending a capacity change.",
        "Separate overtime premiums from base manufacturing labor when reconciling costs.",
        "Review scrap and inbound freight separately before recommending urgent purchases."
    ]);

    private const string Store = "business_review_lessons";
    private const string Kind = "procedural";
    private const string ApplicableTo = "An approved AdventureWorks business review lesson for the Executive Advisor.";
    private static readonly TokenRequestContext TokenScope = new(["https://ai.azure.com/.default"]);

    /// <summary>Stores an approved catalog instruction and returns its verified Foundry item ID.</summary>
    public async Task<string> RememberAsync(string lessonId, string text, CancellationToken ct)
    {
        if (!LessonOptions.Contains(text, StringComparer.Ordinal))
            throw new ArgumentException("Only a catalog lesson can be stored.", nameof(text));

        var scope = Scope(lessonId);
        var content = JsonSerializer.Serialize(new ProceduralContent(ApplicableTo, text));
        var item = await SendAsync<Item>(HttpMethod.Post, null, new { scope, content, kind = Kind }, ct);
        if (item is null || item.Scope != scope || !ValidId(item.MemoryId) || ReadLesson(item) != text)
            throw new InvalidDataException("Foundry did not confirm the requested lesson.");
        return item.MemoryId;
    }

    /// <summary>Returns the verified instruction if it still exists, is in the catalog and has not expired.</summary>
    public async Task<string?> RecallAsync(string lessonId, string remoteId, CancellationToken ct)
    {
        var item = await GetAsync(lessonId, remoteId, ct);
        if (item is null || item.UpdatedAt <= DateTimeOffset.UtcNow.AddDays(-RetentionDays).ToUnixTimeSeconds())
            return null;

        return ReadLesson(item);
    }

    /// <summary>Accepts only procedural content for the Advisor with an exact catalog instruction.</summary>
    private static string? ReadLesson(Item item)
    {
        if (item.Kind != Kind) return null;
        var content = JsonSerializer.Deserialize<ProceduralContent>(item.Content);
        return content?.ApplicableTo == ApplicableTo && LessonOptions.Contains(content.Instruction, StringComparer.Ordinal)
            ? content.Instruction : null;
    }

    /// <summary>Deletes an item only after confirming that it belongs to the supplied lesson.</summary>
    public async Task ForgetAsync(string lessonId, string remoteId, CancellationToken ct)
    {
        // DELETE takes only an item ID, so verify its scope even for expired or edited content.
        if (await GetAsync(lessonId, remoteId, ct) is null) return;
        var result = await SendAsync<Deletion>(HttpMethod.Delete, remoteId, null, ct);
        if (result is not null && (!result.Deleted || result.MemoryId != remoteId))
            throw new InvalidDataException("Foundry did not confirm lesson deletion.");
    }

    /// <summary>Returns null for a missing item and rejects responses with a different item ID or lesson scope.</summary>
    private async Task<Item?> GetAsync(string lessonId, string remoteId, CancellationToken ct)
    {
        var scope = Scope(lessonId);
        if (!ValidId(remoteId)) throw new ArgumentException("Invalid memory item ID.", nameof(remoteId));
        var item = await SendAsync<Item>(HttpMethod.Get, remoteId, null, ct);
        if (item is not null && (item.MemoryId != remoteId || item.Scope != scope))
            throw new InvalidDataException("Memory item does not belong to the requested lesson.");
        return item;
    }

    /// <summary>Derives a stable Foundry scope from the first 128 bits of the lesson ID's SHA-256 digest.</summary>
    private static string Scope(string lessonId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lessonId);
        return "review_lesson_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lessonId)), 0, 16);
    }

    /// <summary>Rejects empty IDs, dot segments, control characters and path separators before URI escaping.</summary>
    private static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..")
        && !id.Any(c => char.IsControl(c) || c is '/' or '\\');

    /// <summary>Calls the Foundry memory store; an absent item or a no-content deletion returns null.</summary>
    private async Task<T?> SendAsync<T>(HttpMethod method, string? remoteId, object? body, CancellationToken ct)
        where T : class
    {
        if (!Uri.TryCreate(config["AI_FOUNDRY_PROJECT_ENDPOINT"], UriKind.Absolute, out var project) ||
            project.Scheme != Uri.UriSchemeHttps || project.UserInfo != "" || project.Query != "" || project.Fragment != "")
            throw new InvalidOperationException("A valid HTTPS Foundry project endpoint is required.");

        var suffix = remoteId is null ? "" : "/" + Uri.EscapeDataString(remoteId);
        var url = $"{project.AbsoluteUri.TrimEnd('/')}/memory_stores/{Store}/items{suffix}?api-version=v1";
        using var request = new HttpRequestMessage(method, url);
        var token = await credential.GetTokenAsync(TokenScope, ct);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        request.Headers.Add("Foundry-Features", "MemoryStores=V1Preview");
        if (body is not null) request.Content = JsonContent.Create(body);

        using var client = clients.CreateClient(nameof(FoundryAgentClient));
        using var response = await client.SendAsync(request, ct);
        if (remoteId is not null && response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        if (method == HttpMethod.Delete && response.StatusCode == HttpStatusCode.NoContent) return null;
        return await response.Content.ReadFromJsonAsync<T>(ct)
            ?? throw new InvalidDataException("Missing memory item response.");
    }

    private sealed record Item([property: JsonPropertyName("memory_id")] string MemoryId,
        string Scope, string Kind, string Content, [property: JsonPropertyName("updated_at")] long UpdatedAt);
    private sealed record ProceduralContent([property: JsonPropertyName("applicable_to")] string ApplicableTo,
        [property: JsonPropertyName("instruction")] string Instruction);
    private sealed record Deletion([property: JsonPropertyName("memory_id")] string MemoryId, bool Deleted);
}
