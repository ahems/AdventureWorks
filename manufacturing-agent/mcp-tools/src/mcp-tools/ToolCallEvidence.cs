#pragma warning disable MEAI001 // MCP server tool contents are experimental
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AdventureWorks.ManufacturingAgent;

/// <summary>
/// The Foundry hosting adapter drops server-side MCP call contents from the Responses
/// envelope, so callers never see which tools ran or what they returned. Re-expose each
/// completed MCP call as an informational function_call / function_call_output pair so
/// Azure Functions can project allowlisted activity evidence. Nothing is re-invoked.
/// </summary>
internal static class ToolCallEvidence
{
    internal const int MaxResultChars = 8_000;

    public static async Task<AgentResponse> RunAsync(IEnumerable<ChatMessage> messages, AgentSession? session,
        AgentRunOptions? options, AIAgent inner, CancellationToken cancellationToken)
    {
        var response = await inner.RunAsync(messages, session, options, cancellationToken);
        foreach (var message in response.Messages)
        {
            ThrowIfStreamError(message.Contents);
            Rewrite(message.Contents);
        }
        return response;
    }

    public static async IAsyncEnumerable<AgentResponseUpdate> RunStreamingAsync(IEnumerable<ChatMessage> messages,
        AgentSession? session, AgentRunOptions? options, AIAgent inner,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var update in inner.RunStreamingAsync(messages, session, options, cancellationToken))
        {
            ThrowIfStreamError(update.Contents);
            Rewrite(update.Contents);
            yield return update;
        }
    }

    /// <summary>
    /// A model error inside the stream (not an exception) would otherwise be emitted by the
    /// hosting adapter as a generic server_error. Tool-level errors are nested in MCP result
    /// contents and are evidence, not run failures, so only top-level errors are checked.
    /// </summary>
    internal static void ThrowIfStreamError(IList<AIContent> contents)
    {
        foreach (var content in contents)
        {
            if (content is ErrorContent error) throw McpTools.ModelCapacityException.FromStreamError(error.ErrorCode, error.Message);
        }
    }

    internal static void Rewrite(IList<AIContent> contents)
    {
        for (var i = 0; i < contents.Count; i++)
        {
            contents[i] = contents[i] switch
            {
                McpServerToolCallContent call => new FunctionCallContent(call.CallId, call.Name,
                    call.Arguments is null ? null : new Dictionary<string, object?>(call.Arguments))
                {
                    InformationalOnly = true,
                },
                // Same {"response": text} wrapper Foundry uses for MCP results, which callers already project.
                McpServerToolResultContent result => new FunctionResultContent(result.CallId,
                    JsonSerializer.Serialize(new { response = ResultText(result) })),
                var other => other,
            };
        }
    }

    private static string ResultText(McpServerToolResultContent result)
    {
        var text = string.Join("\n", (result.Outputs ?? []).Select(output => output switch
        {
            TextContent value => value.Text,
            ErrorContent error => $"Error: {error.Message}",
            _ => null,
        }).Where(value => !string.IsNullOrEmpty(value)));
        return text.Length <= MaxResultChars ? text : text[..MaxResultChars];
    }
}
