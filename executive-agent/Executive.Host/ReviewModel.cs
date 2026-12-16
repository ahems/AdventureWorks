using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.AI.AgentServer.Core;
using Azure.Core;
using Azure.Identity;

namespace AdventureWorks.Reviews;

internal sealed record TokenUsage(int InputTokens, int OutputTokens, int TotalTokens,
    InputDetails? InputTokensDetails, OutputDetails? OutputTokensDetails);
internal sealed record InputDetails(int CachedTokens);
internal sealed record OutputDetails(int ReasoningTokens);
internal sealed record ModelResult(string Text, TokenUsage? Usage);

internal sealed class ReviewModel(Uri project, string deployment, HttpClient http, TokenCredential credential)
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };
    private static readonly JsonSerializerOptions UsageJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static Uri Register(AgentHostBuilder builder)
    {
        var endpoint = new Uri(builder.Configuration["FOUNDRY_PROJECT_ENDPOINT"]
            ?? throw new InvalidOperationException("Missing FOUNDRY_PROJECT_ENDPOINT."));
        var model = builder.Configuration["AZURE_AI_MODEL_DEPLOYMENT_NAME"]
            ?? throw new InvalidOperationException("Missing AZURE_AI_MODEL_DEPLOYMENT_NAME.");
        if (endpoint.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Invalid Foundry configuration.");

        // Only the opaque call ID is propagated to the project, never the user's identity.
        builder.Services.AddHttpClient("review-model")
            .ConfigurePrimaryHttpMessageHandler(() => new FoundryCallIdHandler(new HttpClientHandler { AllowAutoRedirect = false }));
        builder.Services.AddSingleton(sp => new ReviewModel(endpoint, model,
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("review-model"), new DefaultAzureCredential()));
        return endpoint;
    }

    public async Task<ModelResult> GenerateAsync(string instructions, object input, string[] fields, int maxLength, CancellationToken ct)
    {
        var format = new
        {
            type = "json_schema", name = "review", strict = true,
            schema = new
            {
                type = "object", additionalProperties = false, required = fields,
                properties = fields.ToDictionary(field => field, _ => new { type = "string" })
            }
        };
        var token = await credential.GetTokenAsync(new TokenRequestContext(["https://ai.azure.com/.default"]), ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{project.AbsoluteUri.TrimEnd('/')}/openai/v1/responses");
        request.Headers.Authorization = new("Bearer", token.Token);
        request.Content = JsonContent.Create(new
        {
            model = deployment, store = false, max_output_tokens = 2048, instructions,
            input = JsonSerializer.Serialize(input, Json), text = new { format }
        });
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = body.RootElement;
        if (root.GetProperty("status").GetString() != "completed")
            throw new InvalidDataException("Incomplete model response.");
        var text = root.GetProperty("output").EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == "message")
            .SelectMany(item => item.GetProperty("content").EnumerateArray())
            .Single(part => part.GetProperty("type").GetString() == "output_text")
            .GetProperty("text").GetString();
        var result = JsonSerializer.Deserialize<Dictionary<string, string>>(text ?? "", Json);
        if (result?.Count != fields.Length || fields.Any(field => !result.TryGetValue(field, out var value)
            || string.IsNullOrWhiteSpace(value) || value.Length > maxLength))
            throw new InvalidDataException("Invalid model response.");

        var usage = root.TryGetProperty("usage", out var details) ? details.Deserialize<TokenUsage>(UsageJson) : null;
        Activity.Current?.SetTag("gen_ai.request.model", deployment)
            .SetTag("gen_ai.usage.input_tokens", usage?.InputTokens)
            .SetTag("gen_ai.usage.output_tokens", usage?.OutputTokens);
        return new(JsonSerializer.Serialize(result), usage);
    }
}
