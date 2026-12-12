using Azure;
using Azure.Data.Tables;

namespace api_functions.Services;

/// <summary>Shared model-pressure feedback and queue admission across Functions instances.</summary>
public sealed class ShoppingSimulatorBackoff(TableClient table, TimeProvider clock)
{
    public async Task<ShoppingSimulatorBackoffState> GetAsync()
    {
        var response = await table.GetEntityIfExistsAsync<ShoppingSimulatorBackoffState>("shopping", "backoff");
        return response.HasValue
            ? response.Value ?? throw new InvalidOperationException("Shopping simulator backoff row was empty.")
            : new ShoppingSimulatorBackoffState();
    }

    public Task ResetAsync() =>
        table.UpsertEntityAsync(new ShoppingSimulatorBackoffState(), TableUpdateMode.Replace);

    public async Task<ShoppingSimulatorBackoffState> RecordThrottleAsync(int configuredRate, int? retryAfterSeconds)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var state = await GetAsync();
            var now = clock.GetUtcNow();
            // Concurrent in-flight requests belong to the same pressure episode.
            if (state.PauseUntil > now)
                return state;

            state.RateLimit = Math.Max(1, Math.Min(configuredRate, state.RateLimit) / 2);
            state.LastThrottledAt = now;
            state.PauseUntil = now.AddSeconds(Math.Max(60, retryAfterSeconds ?? 60));
            state.NextOrderAt = state.PauseUntil;
            if (await TrySaveAsync(state))
                return state;
        }

        throw new InvalidOperationException("Shopping simulator backoff update did not converge.");
    }

    /// <summary>Returns a delay instead of admitting work while paused or between paced starts.</summary>
    public async Task<TimeSpan> AcquireAsync(int configuredRate)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var state = await GetAsync();
            if (state.LastThrottledAt is null)
                return TimeSpan.Zero;

            var now = clock.GetUtcNow();
            var next = state.NextOrderAt > state.PauseUntil ? state.NextOrderAt : state.PauseUntil;
            if (next > now)
                return next.Value - now;

            state.NextOrderAt = now.AddMinutes(1.0 / Math.Min(configuredRate, state.RateLimit));
            if (await TrySaveAsync(state))
                return TimeSpan.Zero;
        }

        throw new InvalidOperationException("Shopping simulator queue admission did not converge.");
    }

    private async Task<bool> TrySaveAsync(ShoppingSimulatorBackoffState state)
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

public sealed class ShoppingSimulatorBackoffState : ITableEntity
{
    public string PartitionKey { get; set; } = "shopping";
    public string RowKey { get; set; } = "backoff";
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }
    public int RateLimit { get; set; } = 60;
    public DateTimeOffset? LastThrottledAt { get; set; }
    public DateTimeOffset? PauseUntil { get; set; }
    public DateTimeOffset? NextOrderAt { get; set; }
}
