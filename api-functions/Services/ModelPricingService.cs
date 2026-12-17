using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public record RetailMeter(string ProductName, string MeterName, string UnitOfMeasure, decimal RetailPrice);

/// <summary>Per-1M-token Global Standard list prices matched for one model.</summary>
public record ModelTokenRates(string Model, decimal InputPerMillion, decimal? CachedInputPerMillion,
    decimal OutputPerMillion, string InputMeter, string OutputMeter);

/// <summary>Usage-based list-price estimate shown with AI activity. Not an invoice amount.</summary>
public record ModelCostEstimate(string PricedModel, string? Deployment, decimal EstimatedUsd,
    decimal InputPerMillion, decimal? CachedInputPerMillion, decimal OutputPerMillion,
    decimal? RouterFeePerMillion, string Basis);

/// <summary>
/// Estimates AI activity cost from reported token usage and the public Azure Retail
/// Prices API. Deployment aliases ("chat") resolve to model names through the Foundry
/// project deployments API. Both catalogs are cached, and every failure yields null so
/// history reads never fail because pricing is unavailable.
/// </summary>
public class ModelPricingService
{
    private const string PricesUrl = "https://prices.azure.com/api/retail/prices";
    // Global Standard token prices are the same in every region; eastus2 lists the broadest catalog.
    private const string ModelsFilter = "serviceName eq 'Foundry Models' and armRegionName eq 'eastus2' and priceType eq 'Consumption'";
    private const string RouterFilter = "serviceName eq 'Foundry Tools' and armRegionName eq 'eastus2' and priceType eq 'Consumption' and contains(meterName, 'Model Router')";
    private const string FoundryTokenScope = "https://ai.azure.com/.default";
    private static readonly TimeSpan PricesTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan DeploymentsTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TokenCredential _credential;
    private readonly string? _projectEndpoint;
    private readonly ILogger<ModelPricingService> _logger;
    private readonly SemaphoreSlim _pricesLock = new(1, 1);
    private readonly SemaphoreSlim _deploymentsLock = new(1, 1);
    private (DateTimeOffset Expires, IReadOnlyList<RetailMeter>? Meters, decimal? RouterFee) _prices;
    private (DateTimeOffset Expires, IReadOnlyDictionary<string, string>? Models) _deployments;

    public ModelPricingService(IHttpClientFactory httpClientFactory, TokenCredential credential,
        string? projectEndpoint, ILogger<ModelPricingService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _credential = credential;
        _projectEndpoint = string.IsNullOrWhiteSpace(projectEndpoint) ? null : projectEndpoint.TrimEnd('/');
        _logger = logger;
    }

    public async Task<ModelCostEstimate?> EstimateAsync(string? reportedModel, long? inputTokens, long? outputTokens,
        long? cachedTokens = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reportedModel) || reportedModel == "unknown" ||
            (inputTokens ?? 0) <= 0 && (outputTokens ?? 0) <= 0) return null;
        try
        {
            var deployments = await GetDeploymentsAsync(cancellationToken);
            var (meters, routerFee) = await GetPricesAsync(cancellationToken);
            if (meters is null) return null;
            string? deployment = null;
            var model = reportedModel;
            if (deployments?.TryGetValue(reportedModel, out var deployed) == true)
            {
                deployment = reportedModel;
                model = deployed;
            }
            // Model Router responses report the routed model, which is not one of this
            // project's deployment names, so the routing fee applies to that usage.
            var routed = deployment is null && deployments?.Values.Contains("model-router") == true;
            var rates = MatchRates(model, meters);
            return rates is null ? null : Calculate(rates, deployment, inputTokens ?? 0, outputTokens ?? 0,
                cachedTokens ?? 0, routed ? routerFee : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Model cost estimate unavailable for {Model}", reportedModel);
            return null;
        }
    }

    public static ModelCostEstimate Calculate(ModelTokenRates rates, string? deployment, long input, long output,
        long cached, decimal? routerFeePerMillion)
    {
        cached = Math.Clamp(cached, 0, input);
        var cost = (input - cached) * rates.InputPerMillion
            + cached * (rates.CachedInputPerMillion ?? rates.InputPerMillion)
            + output * rates.OutputPerMillion
            + input * (routerFeePerMillion ?? 0);
        return new ModelCostEstimate(rates.Model, deployment, Math.Round(cost / 1_000_000m, 6),
            rates.InputPerMillion, rates.CachedInputPerMillion, rates.OutputPerMillion, routerFeePerMillion,
            routerFeePerMillion.HasValue
                ? "Azure list price, Global Standard, plus Model Router fee per 1M input tokens"
                : "Azure list price, Global Standard");
    }

    // ── Meter matching ─────────────────────────────────────────────────────────
    // Retail meter names are abbreviated inconsistently ("61 terra ShortCo Opt std Gl",
    // "6-luna ShortCo Inp Std Gl", "Grok 4.1 Inp Glbl"), so match by structure: the same
    // version digits, a Global non-long-context input/cached/output meter, and no variant
    // words the model name lacks.

    private static readonly HashSet<string> IgnoredWords = new(StringComparer.Ordinal)
    {
        "std", "standard", "shortco", "shco", "short", "tokens", "token", "tokns", "azure", "models", "model",
    };
    private static readonly HashSet<string> GlobalWords = new(StringComparer.Ordinal) { "gl", "glbl", "global" };
    private enum MeterKind { Input, Cached, Output }

    public static ModelTokenRates? MatchRates(string model, IEnumerable<RetailMeter> meters)
    {
        var name = Regex.Replace(model.ToLowerInvariant(), @"[-_.]?\d{4}-\d{2}-\d{2}$", "");
        var modelTokens = Tokens(name);
        if (modelTokens.Count == 0 || !Regex.IsMatch(modelTokens[0], "^[a-z]+$")) return null;
        var family = modelTokens[0];
        var version = LeadingNumber(modelTokens.Skip(1));
        if (version.Length == 0) return null;
        var variants = modelTokens.Skip(1).Where(t => !char.IsDigit(t[0])).ToHashSet(StringComparer.Ordinal);

        var best = new Dictionary<MeterKind, (int Score, RetailMeter Meter)>();
        foreach (var meter in meters)
        {
            var product = meter.ProductName.ToLowerInvariant();
            var words = Tokens(Regex.Replace(meter.MeterName.ToLowerInvariant(), @"\b1[mk]\b", " "));
            if (!product.Contains(family, StringComparison.Ordinal) && !words.Contains(family)) continue;
            words.Remove(family);
            if (LeadingNumber(words) != version) continue;
            if (!words.Any(GlobalWords.Contains)) continue;
            MeterKind kind;
            if (words.Contains("cd") || words.Contains("cached") || words.Contains("cache")) kind = MeterKind.Cached;
            else if (words.Contains("inp") || words.Contains("input")) kind = MeterKind.Input;
            else if (words.Contains("opt") || words.Contains("outp") || words.Contains("output")) kind = MeterKind.Output;
            else continue;
            // Anything not structural (e.g. dz, l, longco, batch, wr, mini, luna) must be a
            // variant word of this model; otherwise the meter belongs to a different SKU.
            var extra = words.Where(w => !char.IsDigit(w[0]) && !IgnoredWords.Contains(w) && !GlobalWords.Contains(w)
                && w is not ("cd" or "cached" or "cache" or "inp" or "input" or "opt" or "outp" or "output")).ToList();
            if (extra.Any(w => !variants.Contains(w))) continue;
            if (PerMillion(meter) is null) continue;
            if (!best.TryGetValue(kind, out var current) || extra.Count > current.Score)
                best[kind] = (extra.Count, meter);
        }
        if (!best.TryGetValue(MeterKind.Input, out var inp) || !best.TryGetValue(MeterKind.Output, out var outp)) return null;
        // Input and output meters must describe the same SKU variant.
        if (inp.Score != outp.Score) return null;
        decimal? cachedRate = best.TryGetValue(MeterKind.Cached, out var cd) && cd.Score == inp.Score ? PerMillion(cd.Meter) : null;
        return new ModelTokenRates(model, PerMillion(inp.Meter)!.Value, cachedRate, PerMillion(outp.Meter)!.Value,
            inp.Meter.MeterName, outp.Meter.MeterName);
    }

    private static List<string> Tokens(string value) =>
        Regex.Matches(value, @"[a-z]+|\d+").Select(m => m.Value).ToList();

    private static string LeadingNumber(IEnumerable<string> tokens) =>
        string.Concat(tokens.SkipWhile(t => !char.IsDigit(t[0])).TakeWhile(t => char.IsDigit(t[0])));

    private static decimal? PerMillion(RetailMeter meter) => meter.UnitOfMeasure.Trim().ToUpperInvariant() switch
    {
        "1M" => meter.RetailPrice,
        "1K" => meter.RetailPrice * 1000m,
        "1" => meter.RetailPrice * 1_000_000m,
        _ => null,
    };

    // ── Catalog loading ────────────────────────────────────────────────────────

    private async Task<(IReadOnlyList<RetailMeter>? Meters, decimal? RouterFee)> GetPricesAsync(CancellationToken ct)
    {
        if (_prices.Expires > DateTimeOffset.UtcNow) return (_prices.Meters, _prices.RouterFee);
        await _pricesLock.WaitAsync(ct);
        try
        {
            if (_prices.Expires > DateTimeOffset.UtcNow) return (_prices.Meters, _prices.RouterFee);
            try
            {
                var meters = await FetchMetersAsync(ModelsFilter, ct);
                var router = (await FetchMetersAsync(RouterFilter, ct))
                    .Where(m => Tokens(m.MeterName.ToLowerInvariant()).Any(GlobalWords.Contains))
                    .Select(PerMillion).FirstOrDefault(p => p.HasValue);
                _prices = (DateTimeOffset.UtcNow + PricesTtl, meters, router);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Azure Retail Prices API unavailable; cost estimates disabled temporarily");
                _prices = (DateTimeOffset.UtcNow + FailureTtl, _prices.Meters, _prices.RouterFee);
            }
            return (_prices.Meters, _prices.RouterFee);
        }
        finally { _pricesLock.Release(); }
    }

    private async Task<List<RetailMeter>> FetchMetersAsync(string filter, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient();
        var meters = new List<RetailMeter>();
        string? url = $"{PricesUrl}?$filter={Uri.EscapeDataString(filter)}";
        for (var page = 0; url != null && page < 20; page++)
        {
            using var doc = await GetJsonWithRetryAsync(client, url, ct);
            foreach (var item in doc.RootElement.GetProperty("Items").EnumerateArray())
                meters.Add(new RetailMeter(item.GetProperty("productName").GetString() ?? "",
                    item.GetProperty("meterName").GetString() ?? "", item.GetProperty("unitOfMeasure").GetString() ?? "",
                    item.GetProperty("retailPrice").GetDecimal()));
            url = doc.RootElement.TryGetProperty("NextPageLink", out var next) && next.ValueKind == JsonValueKind.String
                ? next.GetString() : null;
        }
        return meters;
    }

    private static async Task<JsonDocument> GetJsonWithRetryAsync(HttpClient client, string url, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await client.GetAsync(url, ct);
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadAsStringAsync(ct);
                // The public API occasionally returns an empty 200 body when throttling.
                if (!string.IsNullOrWhiteSpace(body)) return JsonDocument.Parse(body);
                if (attempt >= 3) throw new InvalidOperationException("Retail Prices API returned an empty response.");
            }
            catch (Exception ex) when (attempt < 3 && ex is HttpRequestException or JsonException) { }
            await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
        }
    }

    private async Task<IReadOnlyDictionary<string, string>?> GetDeploymentsAsync(CancellationToken ct)
    {
        if (_projectEndpoint is null) return null;
        if (_deployments.Expires > DateTimeOffset.UtcNow) return _deployments.Models;
        await _deploymentsLock.WaitAsync(ct);
        try
        {
            if (_deployments.Expires > DateTimeOffset.UtcNow) return _deployments.Models;
            try
            {
                var token = await _credential.GetTokenAsync(new TokenRequestContext([FoundryTokenScope]), ct);
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{_projectEndpoint}/deployments?api-version=v1");
                request.Headers.Authorization = new("Bearer", token.Token);
                using var response = await _httpClientFactory.CreateClient().SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var models = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in doc.RootElement.GetProperty("value").EnumerateArray())
                    if (item.TryGetProperty("name", out var n) && n.GetString() is { } name &&
                        item.TryGetProperty("modelName", out var m) && m.GetString() is { } modelName)
                        models[name] = modelName;
                _deployments = (DateTimeOffset.UtcNow + DeploymentsTtl, models);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Foundry deployments unavailable; reported model names are priced as-is");
                _deployments = (DateTimeOffset.UtcNow + FailureTtl, _deployments.Models);
            }
            return _deployments.Models;
        }
        finally { _deploymentsLock.Release(); }
    }
}
