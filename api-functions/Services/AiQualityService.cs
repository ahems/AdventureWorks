using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed record AiQualityCriterion(string Name, int Passed, int Failed);

public sealed record AiQualityRun(
    string EvalId, string RunId, string EvalName, string? RunName, string Kind, string Target, string? GitSha,
    string Status, DateTimeOffset? CreatedAt, int Passed, int Failed, int Errored, int Total,
    IReadOnlyList<AiQualityCriterion> Criteria, string? ReportUrl);

public sealed record AiQualityRunList(string Status, DateTimeOffset AsOf, IReadOnlyList<AiQualityRun> Runs, string? Reason);

public sealed record AiQualityItemResult(string Name, double? Score, bool? Passed, string? Label);

public sealed record AiQualityItem(string Id, string Status, IReadOnlyList<AiQualityItemResult> Results);

public sealed record AiQualityRunDetail(AiQualityRun Run, IReadOnlyList<AiQualityItem> Items, bool Truncated);

/// <summary>
/// Read-only view of Foundry cloud evaluation and red-team runs created by <c>tests/ai-quality</c>.
/// Only evaluations tagged <c>app=adventureworks</c> are returned, and only aggregate scores/labels:
/// prompts, responses and judge reasons are never projected because red-team items are adversarial.
/// </summary>
public class AiQualityService
{
    public const string HttpClientName = "AiQuality";
    public const string AppTag = "adventureworks";
    private const string TokenScope = "https://ai.azure.com/.default";
    private const int MaxEvals = 20;
    private const int RunsPerEval = 10;
    private const int MaxRuns = 50;
    private const int MaxItems = 100;
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.Compiled);
    private static readonly Regex SafeText = new("[^A-Za-z0-9 ._:/()-]", RegexOptions.Compiled);

    private readonly TokenCredential? _credential;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly ILogger<AiQualityService>? _logger;
    private readonly string? _evalsBase;

    public AiQualityService(TokenCredential credential, IHttpClientFactory httpClientFactory,
        ILogger<AiQualityService> logger, string? projectEndpoint)
    {
        _credential = credential;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        if (Uri.TryCreate(projectEndpoint?.TrimEnd('/'), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            _evalsBase = uri.AbsoluteUri.TrimEnd('/') + "/openai/v1/evals";
    }

    public virtual bool IsConfigured => _evalsBase is not null;

    public static bool IsValidId(string? id) => id is not null && IdPattern.IsMatch(id);

    public async Task<AiQualityRunList> ListRunsAsync(CancellationToken cancellationToken)
    {
        var asOf = DateTimeOffset.UtcNow;
        if (!IsConfigured)
            return new("unavailable", asOf, [], "The Foundry project endpoint is not configured.");
        var (status, evals) = await GetAsync($"{_evalsBase}?limit=100&order=desc", cancellationToken);
        if (evals is null)
            return new(status, asOf, [], Reason(status));
        var tagged = Data(evals.Value).Where(IsAdventureWorksEval).Take(MaxEvals).ToList();
        var pages = await Task.WhenAll(tagged.Select(async eval =>
        {
            var id = Text(eval, "id");
            if (!IsValidId(id)) return [];
            var (_, runs) = await GetAsync($"{_evalsBase}/{id}/runs?limit={RunsPerEval}&order=desc", cancellationToken);
            return runs is null ? [] : Data(runs.Value).Select(run => ParseRun(eval, run)).OfType<AiQualityRun>().ToArray();
        }));
        var all = pages.SelectMany(page => page)
            .OrderByDescending(run => run.CreatedAt ?? DateTimeOffset.MinValue).Take(MaxRuns).ToList();
        return new(all.Count == 0 ? "no-data" : "available", asOf, all,
            all.Count == 0 ? "No AdventureWorks evaluation runs yet. Run tests/ai-quality/run_evals.py." : null);
    }

    /// <summary>Returns null when the eval/run is missing or is not an AdventureWorks evaluation.</summary>
    public async Task<AiQualityRunDetail?> GetRunAsync(string evalId, string runId, CancellationToken cancellationToken)
    {
        if (!IsValidId(evalId) || !IsValidId(runId))
            throw new ArgumentException("Invalid evaluation or run ID.");
        if (!IsConfigured)
            throw new InvalidOperationException("The Foundry project endpoint is not configured.");
        var (evalStatus, eval) = await GetAsync($"{_evalsBase}/{evalId}", cancellationToken);
        if (eval is null)
            return evalStatus == "no-data" ? null : throw new InvalidOperationException(Reason(evalStatus));
        if (!IsAdventureWorksEval(eval.Value)) return null;
        var (runStatus, run) = await GetAsync($"{_evalsBase}/{evalId}/runs/{runId}", cancellationToken);
        if (run is null)
            return runStatus == "no-data" ? null : throw new InvalidOperationException(Reason(runStatus));
        var summary = ParseRun(eval.Value, run.Value);
        if (summary is null) return null;
        var (_, items) = await GetAsync($"{_evalsBase}/{evalId}/runs/{runId}/output_items?limit={MaxItems}&order=asc",
            cancellationToken);
        var parsed = items is null ? [] : Data(items.Value).Select(ParseItem).OfType<AiQualityItem>().ToList();
        var truncated = items is not null && items.Value.TryGetProperty("has_more", out var more)
            && more.ValueKind == JsonValueKind.True;
        return new(summary, parsed, truncated);
    }

    public static bool IsAdventureWorksEval(JsonElement eval) =>
        eval.ValueKind == JsonValueKind.Object && eval.TryGetProperty("metadata", out var metadata)
        && metadata.ValueKind == JsonValueKind.Object
        && string.Equals(Text(metadata, "app"), AppTag, StringComparison.Ordinal);

    public static AiQualityRun? ParseRun(JsonElement eval, JsonElement run)
    {
        var evalId = Text(eval, "id");
        var runId = Text(run, "id");
        if (!IsValidId(evalId) || !IsValidId(runId)) return null;
        var evalMetadata = eval.TryGetProperty("metadata", out var em) && em.ValueKind == JsonValueKind.Object ? em : default;
        var runMetadata = run.TryGetProperty("metadata", out var rm) && rm.ValueKind == JsonValueKind.Object ? rm : default;
        string? Meta(string key) => Clean(Text(runMetadata, key) ?? Text(evalMetadata, key), 64);

        int passed = 0, failed = 0, errored = 0, total = 0;
        if (run.TryGetProperty("result_counts", out var counts) && counts.ValueKind == JsonValueKind.Object)
        {
            passed = Int(counts, "passed");
            failed = Int(counts, "failed");
            errored = Int(counts, "errored");
            total = Int(counts, "total");
        }
        var criteria = new List<AiQualityCriterion>();
        if (run.TryGetProperty("per_testing_criteria_results", out var perCriteria) && perCriteria.ValueKind == JsonValueKind.Array)
        {
            foreach (var criterion in perCriteria.EnumerateArray().Take(30))
            {
                var name = Clean(Text(criterion, "testing_criteria") ?? Text(criterion, "name"), 80);
                if (name is not null)
                    criteria.Add(new(name, Int(criterion, "passed"), Int(criterion, "failed")));
            }
        }
        return new(evalId!, runId!, Clean(Text(eval, "name"), 120) ?? evalId!, Clean(Text(run, "name"), 120),
            Meta("kind") ?? "evaluation", Meta("target") ?? "unknown", Meta("gitSha"),
            Clean(Text(run, "status"), 32) ?? "unknown", Timestamp(run, "created_at"),
            passed, failed, errored, total, criteria, SafeReportUrl(Text(run, "report_url")));
    }

    public static AiQualityItem? ParseItem(JsonElement item)
    {
        var id = Text(item, "id");
        if (!IsValidId(id)) return null;
        var results = new List<AiQualityItemResult>();
        if (item.TryGetProperty("results", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var result in array.EnumerateArray().Take(30))
            {
                var name = Clean(Text(result, "name") ?? Text(result, "metric"), 80);
                if (name is null) continue;
                double? score = result.TryGetProperty("score", out var s) && s.ValueKind == JsonValueKind.Number
                    && s.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;
                bool? passed = result.TryGetProperty("passed", out var p)
                    && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;
                results.Add(new(name, score, passed, Clean(Text(result, "label"), 32)));
            }
        }
        return new(id!, Clean(Text(item, "status"), 32) ?? "unknown", results);
    }

    /// <summary>Only Foundry portal links are surfaced; anything else is dropped.</summary>
    public static string? SafeReportUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host == "ai.azure.com" || uri.Host.EndsWith(".ai.azure.com", StringComparison.OrdinalIgnoreCase))
            ? uri.AbsoluteUri : null;

    private async Task<(string Status, JsonElement? Body)> GetAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            var token = await _credential!.GetTokenAsync(new TokenRequestContext([TokenScope]), cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            var client = _httpClientFactory!.CreateClient(HttpClientName);
            client.Timeout = TimeSpan.FromSeconds(20);
            using var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return ("forbidden", null);
            if (response.StatusCode == HttpStatusCode.NotFound) return ("no-data", null);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) return ("throttled", null);
            if (!response.IsSuccessStatusCode) return ("unavailable", null);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return ("available", document.RootElement.Clone());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
            or Azure.Identity.AuthenticationFailedException)
        {
            _logger?.LogWarning("Foundry evaluation read failed: {Error}", ex.GetType().Name);
            return ("unavailable", null);
        }
    }

    private static string Reason(string status) => status switch
    {
        "forbidden" => "The Functions identity cannot read Foundry evaluations.",
        "throttled" => "Foundry evaluation reads are throttled.",
        _ => "Foundry evaluations are unavailable.",
    };

    private static IEnumerable<JsonElement> Data(JsonElement page) =>
        page.ValueKind == JsonValueKind.Object && page.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray() : [];

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number) && number >= 0 ? number : 0;

    private static DateTimeOffset? Timestamp(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) && seconds > 0)
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        return value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(),
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
    }

    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = SafeText.Replace(value.Trim(), "");
        if (cleaned.Length == 0) return null;
        return cleaned.Length > max ? cleaned[..max] : cleaned;
    }
}
