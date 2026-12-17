using System.Diagnostics.CodeAnalysis;
using api_functions.Services;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Xunit;

namespace ApiFunctions.Tests;

public class ShoppingSimulatorBackoffTests
{
    [Fact]
    public async Task Throttling_halves_rate_each_episode_down_to_one_and_honors_retry_delay()
    {
        var clock = new Clock();
        var backoff = new ShoppingSimulatorBackoff(new MemoryTable(), clock);

        foreach (var expected in new[] { 10, 5, 2, 1, 1 })
        {
            var state = await backoff.RecordThrottleAsync(20, 90);
            Assert.Equal(expected, state.RateLimit);
            Assert.Equal(clock.Now.AddSeconds(90), state.PauseUntil);
            Assert.Equal(TimeSpan.FromSeconds(90), await backoff.AcquireAsync(20));
            clock.Now = clock.Now.AddSeconds(90);
        }
    }

    [Fact]
    public async Task Concurrent_throttles_are_one_episode_and_pacing_is_shared_across_instances()
    {
        var table = new MemoryTable();
        var clock = new Clock();
        var workers = Enumerable.Range(0, 20).Select(_ => new ShoppingSimulatorBackoff(table, clock)).ToArray();

        var throttles = await Task.WhenAll(workers.Select(worker => worker.RecordThrottleAsync(20, 1)));
        Assert.All(throttles, state => Assert.Equal(10, state.RateLimit));
        Assert.All(throttles, state => Assert.Equal(clock.Now.AddMinutes(1), state.PauseUntil));

        clock.Now = clock.Now.AddMinutes(1);
        var admissions = await Task.WhenAll(workers.Select(worker => worker.AcquireAsync(20)));
        Assert.Single(admissions, delay => delay == TimeSpan.Zero);
        Assert.All(admissions.Where(delay => delay > TimeSpan.Zero),
            delay => Assert.Equal(TimeSpan.FromSeconds(6), delay));

        clock.Now = clock.Now.AddSeconds(5);
        Assert.Equal(TimeSpan.FromSeconds(1), await workers[0].AcquireAsync(20));
        clock.Now = clock.Now.AddSeconds(1);
        Assert.Equal(TimeSpan.Zero, await workers[1].AcquireAsync(20));
    }

    [Fact]
    public async Task Normal_operation_is_unrestricted_and_reset_clears_backoff()
    {
        var clock = new Clock();
        var backoff = new ShoppingSimulatorBackoff(new MemoryTable(), clock);
        Assert.Equal(TimeSpan.Zero, await backoff.AcquireAsync(20));
        Assert.Equal(TimeSpan.Zero, await backoff.AcquireAsync(20));

        await backoff.RecordThrottleAsync(20, null);
        await backoff.ResetAsync();

        var state = await backoff.GetAsync();
        Assert.Null(state.LastThrottledAt);
        Assert.Null(state.PauseUntil);
        Assert.Equal(60, state.RateLimit);
        Assert.Equal(TimeSpan.Zero, await backoff.AcquireAsync(20));
        Assert.Equal(TimeSpan.Zero, await backoff.AcquireAsync(20));
        Assert.Equal(10, (await backoff.RecordThrottleAsync(20, null)).RateLimit);
    }

    [Fact]
    public async Task Pacing_respects_a_lower_configured_rate_and_storage_errors_are_not_hidden()
    {
        var clock = new Clock();
        var table = new MemoryTable();
        var backoff = new ShoppingSimulatorBackoff(table, clock);
        await backoff.RecordThrottleAsync(20, null);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Equal(TimeSpan.Zero, await backoff.AcquireAsync(2));
        Assert.Equal(TimeSpan.FromSeconds(30), await backoff.AcquireAsync(2));

        table.Unavailable = true;
        await Assert.ThrowsAsync<RequestFailedException>(() => backoff.AcquireAsync(20));
        await Assert.ThrowsAsync<RequestFailedException>(() => backoff.RecordThrottleAsync(20, null));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MemoryTable : TableClient
    {
        private readonly object _gate = new();
        private ShoppingSimulatorBackoffState? _row;
        public bool Unavailable { get; set; }

        public override async Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(string partitionKey, string rowKey,
            IEnumerable<string>? select = null, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (Unavailable)
                throw new RequestFailedException(503, "unavailable");
            lock (_gate)
            {
                return _row is null ? new Missing<T>()
                    : Response.FromValue((T)(ITableEntity)Copy(_row), new FakeResponse(200));
            }
        }

        public override async Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            lock (_gate)
            {
                if (_row is not null)
                    throw new RequestFailedException(409, "exists");
                Store(entity);
                return new FakeResponse(204);
            }
        }

        public override async Task<Response> UpdateEntityAsync<T>(T entity, ETag ifMatch,
            TableUpdateMode mode = TableUpdateMode.Merge, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            lock (_gate)
            {
                if (_row is null || _row.ETag != ifMatch)
                    throw new RequestFailedException(412, "precondition failed");
                Store(entity);
                return new FakeResponse(204);
            }
        }

        public override Task<Response> UpsertEntityAsync<T>(T entity,
            TableUpdateMode mode = TableUpdateMode.Merge, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                Store(entity);
                return Task.FromResult<Response>(new FakeResponse(204));
            }
        }

        private void Store<T>(T entity)
        {
            _row = Copy(Assert.IsType<ShoppingSimulatorBackoffState>(entity));
            _row.ETag = new ETag(Guid.NewGuid().ToString());
        }

        private static ShoppingSimulatorBackoffState Copy(ShoppingSimulatorBackoffState row) => new()
        {
            RateLimit = row.RateLimit,
            LastThrottledAt = row.LastThrottledAt,
            PauseUntil = row.PauseUntil,
            NextOrderAt = row.NextOrderAt,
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
