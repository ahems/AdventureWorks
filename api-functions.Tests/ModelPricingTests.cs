using Xunit;
using api_functions.Services;

namespace api_functions.Tests;

public class ModelPricingTests
{
    private static readonly RetailMeter[] Meters =
    [
        new("Azure OpenAI GPT6", "61 terra ShortCo Inp Std Gl 1M Tokens", "1M", 1.00m),
        new("Azure OpenAI GPT6", "61 terra ShortCo Cd Inp Std Gl 1M Tokens", "1M", 0.05m),
        new("Azure OpenAI GPT6", "61 terra ShortCo Opt std Gl 1M Tokens", "1M", 5.00m),
        new("Azure OpenAI GPT6", "61 terra LongCo Inp Std Gl 1M Tokens", "1M", 2.00m),
        new("Azure OpenAI GPT6", "61 terra ShortCo Inp Std DZ 1M Tokens", "1M", 1.10m),
        new("Azure OpenAI GPT6", "61 terra ShortCo Cd Wr Std Gl 1M Tokens", "1M", 1.25m),
        new("Azure OpenAI GPT6", "61 terra codex ShortCo Inp Std Gl 1M Tokens", "1M", 9.00m),
        new("Azure OpenAI GPT6", "6-luna ShortCo Inp Std Gl 1M Tokens", "1M", 0.10m),
        new("Azure OpenAI GPT6", "6-luna ShortCo Opt Std Gl 1M Tokens", "1M", 0.50m),
        new("Azure Grok Models", "Grok 4.1 Inp Glbl Tokens", "1K", 0.0002m),
        new("Azure Grok Models", "Grok 4.1 Outp Glbl Tokens", "1K", 0.0005m),
        new("Azure Grok Models", "Grok 4.1 Outp DZone Tokens", "1K", 0.00055m),
        new("Azure Grok Models", "Grok-4 Inp glbl Tokens", "1K", 0.003m),
        new("Azure Grok Models", "Grok-4 Outp glbl Tokens", "1K", 0.015m),
        new("Azure Grok Models", "Grok4 Fast Inp glbl Tokens", "1K", 0.0002m),
        new("Azure Grok Models", "Grok4 Fast Outp glbl Tokens", "1K", 0.0005m),
    ];

    [Theory]
    [InlineData("gpt-6.1-terra", 1.00, 0.05, 5.00)]
    [InlineData("gpt-6-luna", 0.10, null, 0.50)]
    [InlineData("grok-4-1-fast-reasoning", 0.20, null, 0.50)]
    [InlineData("grok-4-fast-reasoning", 0.20, null, 0.50)]
    [InlineData("grok-4", 3.00, null, 15.00)]
    public void MatchRates_SelectsGlobalShortContextMetersForTheModel(string model, double input, double? cached, double output)
    {
        var rates = ModelPricingService.MatchRates(model, Meters);

        Assert.NotNull(rates);
        Assert.Equal((decimal)input, rates.InputPerMillion);
        Assert.Equal((decimal?)cached, rates.CachedInputPerMillion);
        Assert.Equal((decimal)output, rates.OutputPerMillion);
    }

    [Theory]
    [InlineData("gpt-6-sol")]
    [InlineData("gpt-6.1-sol")]
    [InlineData("model-router")]
    [InlineData("chat")]
    public void MatchRates_ReturnsNullWithoutAnExactSkuMatch(string model) =>
        Assert.Null(ModelPricingService.MatchRates(model, Meters));

    [Fact]
    public void Calculate_PricesCachedInputSeparatelyAndAddsRouterFeeToAllInput()
    {
        var rates = new ModelTokenRates("gpt-6.1-terra", 1.00m, 0.05m, 5.00m, "in", "out");

        var plain = ModelPricingService.Calculate(rates, "chat", 10_000, 1_000, 4_000, null);
        var routed = ModelPricingService.Calculate(rates, null, 10_000, 1_000, 4_000, 0.14m);

        Assert.Equal(0.0112m, plain.EstimatedUsd); // 6k·1 + 4k·0.05 + 1k·5 per 1M
        Assert.Equal(0.0126m, routed.EstimatedUsd);
        Assert.Contains("Model Router", routed.Basis);
    }
}
