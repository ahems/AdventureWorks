using System.ClientModel;
using System.ClientModel.Primitives;
using McpTools;
using Xunit;

namespace ApiFunctions.Tests;

public class ManufacturingAgentModelCapacityTests
{
    [Fact]
    public void Wrapped_model_429_becomes_content_free_rate_limit_signal()
    {
        var upstream = new ClientResultException(new FakeResponse(429, ("Retry-After", "17")));
        var capacity = ModelCapacityException.From(new InvalidOperationException("agent failed", upstream));

        Assert.NotNull(capacity);
        Assert.Equal(17, capacity.RetryAfterSeconds);
        Assert.Equal("rate_limit_exceeded retry_after=17", capacity.Message);
    }

    [Fact]
    public void Retry_after_ms_takes_precedence_and_is_rounded_up()
    {
        var capacity = ModelCapacityException.From(new ClientResultException(
            new FakeResponse(429, ("retry-after-ms", "1500"), ("Retry-After", "30"))));
        Assert.Equal("rate_limit_exceeded retry_after=2", capacity!.Message);
    }

    [Fact]
    public void Other_failures_are_not_reported_as_model_capacity()
    {
        Assert.Null(ModelCapacityException.From(new ClientResultException(new FakeResponse(500))));
        Assert.Null(ModelCapacityException.From(new HttpRequestException("rate limit", null, System.Net.HttpStatusCode.TooManyRequests)));
    }

    private sealed class FakeResponse(int status, params (string Name, string Value)[] headers) : PipelineResponse
    {
        public override int Status => status;
        public override string ReasonPhrase => "";
        public override Stream? ContentStream { get; set; }
        public override BinaryData Content => BinaryData.Empty;
        protected override PipelineResponseHeaders HeadersCore => new FakeHeaders(headers);
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => BinaryData.Empty;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => new(BinaryData.Empty);
        public override void Dispose() { }
    }

    private sealed class FakeHeaders((string Name, string Value)[] headers) : PipelineResponseHeaders
    {
        public override bool TryGetValue(string name, out string? value)
        {
            value = headers.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)).Value;
            return value is not null;
        }

        public override bool TryGetValues(string name, out IEnumerable<string>? values)
        {
            values = TryGetValue(name, out var value) ? [value!] : null;
            return values is not null;
        }

        public override IEnumerator<KeyValuePair<string, string>> GetEnumerator() =>
            headers.Select(h => new KeyValuePair<string, string>(h.Name, h.Value)).GetEnumerator();
    }
}
