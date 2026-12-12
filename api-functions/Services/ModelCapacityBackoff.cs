using Azure;
using Azure.Data.Tables;

namespace api_functions.Services;

/// <summary>
/// Shared model-capacity pause for a queue-driven AI feature across Functions instances.
/// When the model reports rate limiting (exhausted token/request quota), every queued job for
/// that feature waits for the same window instead of each job independently retrying into the
/// exhausted budget. Each feature stores its row in its own existing config table.
/// </summary>
public sealed class ModelCapacityBackoff(TableClient table, TimeProvider clock)
{
    internal const string PartitionKey = "config";
    internal const string RowKey = "model-backoff";
    internal static readonly TimeSpan MinPause = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);
    internal static readonly TimeSpan EscalationWindow = TimeSpan.FromHours(1);

    public async Task<ModelCapacityBackoffState> GetAsync()
    {
        var response = await table.GetEntityIfExistsAsync<ModelCapacityBackoffState>(PartitionKey, RowKey);
        return response.HasValue
            ? response.Value ?? throw new InvalidOperationException("Model capacity backoff row was empty.")
            : new ModelCapacityBackoffState();
    }

    /// <summary>Remaining shared pause, or zero when jobs may call the model.</summary>
    public static TimeSpan Remaining(ModelCapacityBackoffState state, DateTimeOffset now) =>
        state.PauseUntil is { } until && until > now ? until - now : TimeSpan.Zero;

    /// <summary>
    /// Opens (or joins) a pause episode. Consecutive episodes double the pause up to
    /// <see cref="MaxPause"/>; a longer model Retry-After is always honoured.
    /// </summary>
    public async Task<ModelCapacityBackoffState> RecordThrottleAsync(int? retryAfterSeconds)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var state = await GetAsync();
            var now = clock.GetUtcNow();
            // Concurrent in-flight runs throttled together belong to the same episode.
            if (state.PauseUntil > now)
                return state;

            // Escalate only while capacity has not been proven by a successful run since.
            var recovering = state.ConsecutiveThrottles > 0 &&
                state.PauseUntil is { } previous && now - previous < EscalationWindow;
            state.ConsecutiveThrottles = recovering ? state.ConsecutiveThrottles + 1 : 1;
            state.LastThrottledAt = now;
            state.PauseUntil = now + PauseFor(state.ConsecutiveThrottles, retryAfterSeconds);
            if (await TrySaveAsync(state))
                return state;
        }

        throw new InvalidOperationException("Model capacity backoff update did not converge.");
    }

    /// <summary>Clears the escalation after a successful model call.</summary>
    public async Task RecordSuccessAsync()
    {
        var state = await GetAsync();
        // Never clear an episode opened by a concurrent throttle.
        if (state.ConsecutiveThrottles == 0 || state.PauseUntil > clock.GetUtcNow())
            return;
        state.ConsecutiveThrottles = 0;
        await TrySaveAsync(state);
    }

    public static TimeSpan PauseFor(int consecutiveThrottles, int? retryAfterSeconds)
    {
        var exponent = Math.Clamp(consecutiveThrottles - 1, 0, 10);
        var escalated = TimeSpan.FromTicks(Math.Min(MinPause.Ticks << exponent, MaxPause.Ticks));
        var retryAfter = retryAfterSeconds is > 0
            ? TimeSpan.FromSeconds(Math.Min(retryAfterSeconds.Value, MaxRetryAfter.TotalSeconds))
            : TimeSpan.Zero;
        return retryAfter > escalated ? retryAfter : escalated;
    }

    private async Task<bool> TrySaveAsync(ModelCapacityBackoffState state)
    {
        try
        {
            if (state.ETag == default)
                await table.AddEntityAsync(state);
            else
                await table.UpdateEntityAsync(state, state.ETag, TableUpdateMode.Replace);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            return false;
        }
    }
}

public sealed class ModelCapacityBackoffState : ITableEntity
{
    public string PartitionKey { get; set; } = ModelCapacityBackoff.PartitionKey;
    public string RowKey { get; set; } = ModelCapacityBackoff.RowKey;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }
    public int ConsecutiveThrottles { get; set; }
    public DateTimeOffset? LastThrottledAt { get; set; }
    public DateTimeOffset? PauseUntil { get; set; }
}
