using System.ClientModel;
using System.Globalization;
using Azure;

namespace McpTools;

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
