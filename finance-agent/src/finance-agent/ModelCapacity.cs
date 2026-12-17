using System.ClientModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Azure;

namespace AdventureWorks.FinanceAgent;

/// <summary>
/// Translates a model rate-limit failure (after the SDK's own retries) into a fixed,
/// content-free error message. The Foundry hosting adapter reports every agent exception
/// as <c>server_error</c> with the exception message; Functions recognises this exact
/// message and applies its shared model-capacity backoff instead of failing the run.
/// </summary>
internal sealed class ModelCapacityException(int? retryAfterSeconds)
    : Exception(retryAfterSeconds is { } seconds
        ? $"rate_limit_exceeded retry_after={seconds.ToString(CultureInfo.InvariantCulture)}"
        : "rate_limit_exceeded")
{
    private const int MaxRetryAfterSeconds = 3600;

    public int? RetryAfterSeconds { get; } = retryAfterSeconds;

    /// <summary>Returns a sanitized replacement for model throttling, or null for any other failure.</summary>
    public static ModelCapacityException? From(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case ModelCapacityException capacity:
                    return capacity;
                case ClientResultException { Status: 429 } client:
                    var raw = client.GetRawResponse();
                    return new ModelCapacityException(RetryAfter(name =>
                        raw is not null && raw.Headers.TryGetValue(name, out var value) ? value : null));
                case RequestFailedException { Status: 429 } azure:
                    var response = azure.GetRawResponse();
                    return new ModelCapacityException(RetryAfter(name =>
                        response is not null && response.Headers.TryGetValue(name, out var value) ? value : null));
            }
        }
        return null;
    }

    private static readonly Regex RateLimitText = new(
        @"rate[ _-]?limit|too many requests|tokens per min|token rate limit",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RetryAfterText = new(
        @"(?:try again|retry after|retry)\s+(?:in\s+)?(\d{1,5})\s*(?:s\b|sec|second)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SafeCode = new(@"\A[A-Za-z0-9_.-]{1,64}\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// The Foundry hosting adapter turns a model error that arrives inside the response stream
    /// (for example a mid-run 429 while the Responses service runs MCP tools) into
    /// <c>server_error</c> carrying the upstream message, which callers cannot classify. Converts
    /// it to the content-free rate-limit signal, or to <c>model_error code=X</c> for anything else.
    /// Upstream message text is only pattern-matched, never echoed.
    /// </summary>
    public static Exception FromStreamError(string? code, string? message)
    {
        var normalized = code?.Trim().ToLowerInvariant();
        if (normalized is "rate_limit_exceeded" or "too_many_requests" or "429" or "ratelimitexceeded" ||
            (message is not null && RateLimitText.IsMatch(message)))
        {
            var retry = message is null ? null : RetryAfterText.Match(message);
            return new ModelCapacityException(retry is { Success: true } &&
                int.TryParse(retry.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
                    ? Clamp(seconds) : null);
        }
        return new ModelStreamException(normalized is not null && SafeCode.IsMatch(normalized) ? normalized : "unspecified");
    }

    internal static int? RetryAfter(Func<string, string?> header)
    {
        if (double.TryParse(header("retry-after-ms"), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && ms > 0)
            return Clamp(ms / 1000);
        var retryAfter = header("Retry-After");
        if (double.TryParse(retryAfter, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            return Clamp(seconds);
        if (DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
        {
            var delta = (at - DateTimeOffset.UtcNow).TotalSeconds;
            return delta > 0 ? Clamp(delta) : null;
        }
        return null;
    }

    private static int Clamp(double seconds) => (int)Math.Ceiling(Math.Min(seconds, MaxRetryAfterSeconds));
}

/// <summary>A non-throttling model error reported inside the response stream; the message carries only the sanitized code.</summary>
internal sealed class ModelStreamException(string code) : Exception($"model_error code={code}")
{
    public string Code { get; } = code;
}
