using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Microsoft.ApplicationInsights;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed record DecisionChoice(string Value, string Description);

/// <summary>
/// Result of a Decisions API call. Callers act only when <see cref="IsConfident"/> is true;
/// every other status means "abstain" and the caller keeps its non-Decision behaviour.
/// </summary>
public sealed record DecisionOutcome(string UseCase, string Status, string? Choice, double Confidence)
{
    public const string Decided = "decided";
    public const string Abstained = "abstained";
    public const string Refused = "refused";
    public const string Failed = "failed";
    public const string Disabled = "disabled";

    public bool IsConfident => Status == Decided && Choice is not null;
}

/// <summary>
/// Calls the Azure OpenAI Decisions API (<c>POST /openai/v1/decisions</c>) with a typed
/// <c>choice</c> question. Never throws for service failures: errors, timeouts, refusals and
/// low-confidence answers all abstain so callers can fall back safely.
/// </summary>
public class DecisionService
{
    public const string HttpClientName = "Decisions";
    private const string TokenScope = "https://cognitiveservices.azure.com/.default";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    private readonly TokenCredential? _credential;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly TelemetryClient? _telemetry;
    private readonly ILogger<DecisionService>? _logger;
    private readonly Uri? _decisionsUri;
    private readonly string? _deployment;
    private readonly TimeSpan _timeout;

    public DecisionService(TokenCredential credential, IHttpClientFactory httpClientFactory, TelemetryClient telemetry,
        ILogger<DecisionService> logger, string? endpoint, string? deployment, TimeSpan? timeout = null)
    {
        _credential = credential;
        _httpClientFactory = httpClientFactory;
        _telemetry = telemetry;
        _logger = logger;
        _timeout = timeout ?? DefaultTimeout;
        if (!string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(deployment)
            && Uri.TryCreate(endpoint.TrimEnd('/') + "/openai/v1/decisions", UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps)
        {
            _decisionsUri = uri;
            _deployment = deployment.Trim();
        }
    }

    /// <summary>Disabled instance for tests and callers that have no Decisions deployment.</summary>
    protected DecisionService() => _timeout = DefaultTimeout;

    /// <summary>A gate that is never configured; callers keep their pre-Decisions behaviour.</summary>
    public static DecisionService Disabled { get; } = new();

    public virtual bool IsEnabled => _decisionsUri is not null;

    public virtual async Task<DecisionOutcome> ChooseAsync(string useCase, string input, string instructions,
        IReadOnlyList<DecisionChoice> choices, double threshold, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(useCase);
        ArgumentNullException.ThrowIfNull(choices);
        if (choices.Count < 2)
            throw new ArgumentException("A choice question needs at least two options.", nameof(choices));
        if (!IsEnabled)
            return new DecisionOutcome(useCase, DecisionOutcome.Disabled, null, 0);

        var stopwatch = Stopwatch.StartNew();
        DecisionOutcome outcome;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            outcome = await InvokeAsync(useCase, input, instructions, choices, threshold, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger!.LogWarning("Decision {UseCase} timed out after {TimeoutMs} ms; abstaining", useCase,
                (int)_timeout.TotalMilliseconds);
            outcome = new DecisionOutcome(useCase, DecisionOutcome.Failed, null, 0);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                       or Azure.Identity.AuthenticationFailedException)
        {
            _logger!.LogWarning("Decision {UseCase} failed ({ErrorType}); abstaining", useCase, ex.GetType().Name);
            outcome = new DecisionOutcome(useCase, DecisionOutcome.Failed, null, 0);
        }

        _telemetry!.TrackEvent("Decision.Evaluated", new Dictionary<string, string>
        {
            ["UseCase"] = useCase,
            ["Status"] = outcome.Status,
            ["Choice"] = outcome.Choice ?? "none",
            ["Confidence"] = outcome.Confidence.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
            ["Threshold"] = threshold.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
            ["DurationMs"] = stopwatch.ElapsedMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });
        return outcome;
    }

    private async Task<DecisionOutcome> InvokeAsync(string useCase, string input, string instructions,
        IReadOnlyList<DecisionChoice> choices, double threshold, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["model"] = _deployment,
            ["input"] = input,
            ["questions"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "choice",
                    ["name"] = useCase,
                    ["instructions"] = instructions,
                    ["choices"] = new JsonArray(choices
                        .Select(choice => (JsonNode)new JsonObject
                        {
                            ["value"] = choice.Value,
                            ["description"] = choice.Description
                        }).ToArray())
                }
            }
        };

        var token = await _credential!.GetTokenAsync(new TokenRequestContext([TokenScope]), cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, _decisionsUri)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        var client = _httpClientFactory!.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Decisions API returned {(int)response.StatusCode}", null, response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return ParseChoice(useCase, document.RootElement, choices, threshold);
    }

    internal static DecisionOutcome ParseChoice(string useCase, JsonElement root, IReadOnlyList<DecisionChoice> choices,
        double threshold)
    {
        if (!root.TryGetProperty("answers", out var answers) || answers.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Decisions response has no answers.");
        foreach (var answer in answers.EnumerateArray())
        {
            if (answer.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && name.GetString() != useCase)
                continue;
            var type = answer.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
            if (type == "refusal")
                return new DecisionOutcome(useCase, DecisionOutcome.Refused, null, 0);
            if (type != "choice")
                throw new InvalidOperationException("Decisions response answer is not a choice.");

            var value = answer.TryGetProperty("choice", out var choiceElement) && choiceElement.ValueKind == JsonValueKind.String
                ? choiceElement.GetString()
                : null;
            var confidence = answer.TryGetProperty("confidence", out var confidenceElement)
                             && confidenceElement.TryGetDouble(out var parsed) && double.IsFinite(parsed)
                ? Math.Clamp(parsed, 0, 1)
                : 0;
            var known = choices.FirstOrDefault(choice => string.Equals(choice.Value, value, StringComparison.Ordinal));
            return known is not null && confidence >= threshold
                ? new DecisionOutcome(useCase, DecisionOutcome.Decided, known.Value, confidence)
                : new DecisionOutcome(useCase, DecisionOutcome.Abstained, known?.Value, confidence);
        }
        throw new InvalidOperationException("Decisions response has no answer for the question.");
    }
}
