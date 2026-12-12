using System.Diagnostics.CodeAnalysis;
using api_functions.Services;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Xunit;

namespace ApiFunctions.Tests;

public class ModelCapacityBackoffTests
{
    [Theory]
    [InlineData(1, null, 60)]
    [InlineData(3, null, 240)]
    [InlineData(20, null, 900)]
    [InlineData(1, 300, 300)]
    [InlineData(1, 99999, 3600)]
    public void Pause_escalates_and_honours_retry_after(int throttles, int? retryAfter, int expectedSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), ModelCapacityBackoff.PauseFor(throttles, retryAfter));

    [Fact]
    public async Task Concurrent_throttles_join_one_episode_and_later_episodes_escalate_until_success()
    {
        var clock = new Clock();
        var backoff = new ModelCapacityBackoff(new MemoryTable(), clock);

        var first = await backoff.RecordThrottleAsync(null);
        Assert.Equal(1, first.ConsecutiveThrottles);
        Assert.Equal(TimeSpan.FromSeconds(60), ModelCapacityBackoff.Remaining(first, clock.Now));

        clock.Now = clock.Now.AddSeconds(10);
        var joined = await backoff.RecordThrottleAsync(null);
        Assert.Equal(1, joined.ConsecutiveThrottles);
        Assert.Equal(first.PauseUntil, joined.PauseUntil);

        // Success during an active pause must not clear the episode.
        await backoff.RecordSuccessAsync();
        Assert.Equal(1, (await backoff.GetAsync()).ConsecutiveThrottles);

        clock.Now = first.PauseUntil!.Value.AddSeconds(1);
        var second = await backoff.RecordThrottleAsync(null);
        Assert.Equal(2, second.ConsecutiveThrottles);
        Assert.Equal(TimeSpan.FromSeconds(120), ModelCapacityBackoff.Remaining(second, clock.Now));

        clock.Now = second.PauseUntil!.Value.AddSeconds(1);
        await backoff.RecordSuccessAsync();
        var reset = await backoff.RecordThrottleAsync(null);
        Assert.Equal(1, reset.ConsecutiveThrottles);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MemoryTable : TableClient
    {
        private ModelCapacityBackoffState? _row;

        public override Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(string partitionKey, string rowKey,
            IEnumerable<string>? select = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<NullableResponse<T>>(_row is null ? new Missing<T>()
                : Response.FromValue((T)(ITableEntity)Copy(_row), new FakeResponse(200)));

        public override Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken = default)
        {
            if (_row is not null)
                throw new RequestFailedException(409, "exists");
            return Store(entity);
        }

        public override Task<Response> UpdateEntityAsync<T>(T entity, ETag ifMatch,
            TableUpdateMode mode = TableUpdateMode.Merge, CancellationToken cancellationToken = default)
        {
            if (_row is null || _row.ETag != ifMatch)
                throw new RequestFailedException(412, "precondition failed");
            return Store(entity);
        }

        private Task<Response> Store<T>(T entity)
        {
            _row = Copy(Assert.IsType<ModelCapacityBackoffState>(entity));
            _row.ETag = new ETag(Guid.NewGuid().ToString());
            return Task.FromResult<Response>(new FakeResponse(204));
        }

        private static ModelCapacityBackoffState Copy(ModelCapacityBackoffState row) => new()
        {
            ConsecutiveThrottles = row.ConsecutiveThrottles,
            LastThrottledAt = row.LastThrottledAt,
            PauseUntil = row.PauseUntil,
            ETag = row.ETag
        };
    }

    private sealed class Missing<T> : NullableResponse<T>
    {
        public override bool HasValue => false;
        public override T? Value => default;
        public override Response GetRawResponse() => new FakeResponse(404);
    }

    private sealed class FakeResponse(int status) : Response
    {
        public override int Status => status;
        public override string ReasonPhrase => "";
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = "";
        public override void Dispose() { }
        protected override bool ContainsHeader(string name) => false;
        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value) { value = null; return false; }
        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values) { values = null; return false; }
    }
}
