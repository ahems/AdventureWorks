using System.Collections.Concurrent;
using System.Text.Json;
using Azure.Data.Tables;
using Azure.Identity;
using AdventureWorks.Auth;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace AdventureWorks.Services;

/// <summary>
/// Durable <see cref="IMcpTaskStore"/> backed by Azure Table Storage.
/// Survives process restarts and works across horizontally-scaled instances.
/// </summary>
public sealed class AzureTableMcpTaskStore : IMcpTaskStore
{
    private const string TableName = "awMcpTasks";
    private const string PartitionKey = "task";
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);

    private readonly TableClient _table;
    private readonly McpTaskOwnership _ownership;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IDictionary<string, InputResponse>>> _inputWaiters = new();

    public event Action<InputResponseReceivedEventArgs>? InputResponseReceived;

    public AzureTableMcpTaskStore(string storageAccountName, McpTaskOwnership ownership)
    {
        var serviceUri = new Uri($"https://{storageAccountName}.table.core.windows.net");
        var serviceClient = new TableServiceClient(serviceUri, new DefaultAzureCredential());
        _table = serviceClient.GetTableClient(TableName);
        _ownership = ownership;
    }

    public AzureTableMcpTaskStore(TableClient table, McpTaskOwnership ownership)
    {
        _table = table;
        _ownership = ownership;
    }

    private async Task<TableEntity?> ReadAuthorizedAsync(string taskId, CancellationToken cancellationToken)
    {
        TableEntity? entity;
        try
        {
            entity = (await _table.GetEntityAsync<TableEntity>(
                PartitionKey, taskId, cancellationToken: cancellationToken)).Value;
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            entity = null;
        }
        _ownership.AuthorizeAccess(entity is null ? null : new(
            entity.GetString("OwnerSubject") ?? "",
            entity.GetString("OwnerApplication") ?? "",
            entity.GetString("OwnerCategory") ?? "",
            entity.GetString("OwnerTool") ?? "",
            entity.GetString("RequiredScope") ?? ""));
        return entity;
    }

    public async Task<McpTaskInfo> CreateTaskAsync(CancellationToken cancellationToken = default)
    {
        var owner = _ownership.AuthorizeCreation();
        var taskId = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        var entity = new TableEntity(PartitionKey, taskId)
        {
            ["Status"] = McpTaskStatus.Working.ToString(),
            ["CreatedAt"] = now,
            ["UpdatedAt"] = now,
            ["PollIntervalMs"] = (long)DefaultPollInterval.TotalMilliseconds,
            ["OwnerSubject"] = owner.Subject,
            ["OwnerApplication"] = owner.Application,
            ["OwnerCategory"] = owner.Category,
            ["OwnerTool"] = owner.Tool,
            ["RequiredScope"] = owner.RequiredScope,
        };

        await _table.AddEntityAsync(entity, cancellationToken);

        return new McpTaskInfo(
            taskId,
            McpTaskStatus.Working,
            now,
            now,
            DefaultPollInterval,
            null,
            null,
            null,
            null,
            null);
    }

    public async Task<McpTaskInfo?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        var entity = await ReadAuthorizedAsync(taskId, cancellationToken);
        return entity is null ? null : MapToTaskInfo(entity);
    }

    public async Task SetCompletedAsync(string taskId, JsonElement result, CancellationToken cancellationToken = default)
    {
        await ReadAuthorizedAsync(taskId, cancellationToken);
        var entity = new TableEntity(PartitionKey, taskId)
        {
            ["Status"] = McpTaskStatus.Completed.ToString(),
            ["UpdatedAt"] = DateTimeOffset.UtcNow,
            ["ProgressPercentage"] = 100L,
        };
        WriteJson(entity, "Result", result.GetRawText());
        await _table.UpdateEntityAsync(entity, Azure.ETag.All, TableUpdateMode.Merge, cancellationToken);
    }

    public async Task SetFailedAsync(string taskId, JsonElement error, CancellationToken cancellationToken = default)
    {
        await ReadAuthorizedAsync(taskId, cancellationToken);
        var entity = new TableEntity(PartitionKey, taskId)
        {
            ["Status"] = McpTaskStatus.Failed.ToString(),
            ["UpdatedAt"] = DateTimeOffset.UtcNow,
        };
        WriteJson(entity, "Error", error.GetRawText());
        await _table.UpdateEntityAsync(entity, Azure.ETag.All, TableUpdateMode.Merge, cancellationToken);
    }

    public async Task<bool> SetCancelledAsync(string taskId, CancellationToken cancellationToken = default)
    {
        await ReadAuthorizedAsync(taskId, cancellationToken);
        try
        {
            var entity = new TableEntity(PartitionKey, taskId)
            {
                ["Status"] = McpTaskStatus.Cancelled.ToString(),
                ["UpdatedAt"] = DateTimeOffset.UtcNow,
            };
            await _table.UpdateEntityAsync(entity, Azure.ETag.All, TableUpdateMode.Merge, cancellationToken);
            return true;
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    public async Task SetInputRequestsAsync(string taskId, IDictionary<string, InputRequest> inputRequests, CancellationToken cancellationToken = default)
    {
        await ReadAuthorizedAsync(taskId, cancellationToken);
        var entity = new TableEntity(PartitionKey, taskId)
        {
            ["Status"] = McpTaskStatus.InputRequired.ToString(),
            ["UpdatedAt"] = DateTimeOffset.UtcNow,
            ["InputRequests"] = JsonSerializer.Serialize(inputRequests),
        };
        await _table.UpdateEntityAsync(entity, Azure.ETag.All, TableUpdateMode.Merge, cancellationToken);
    }

    public async Task ResolveInputRequestsAsync(string taskId, IDictionary<string, InputResponse> inputResponses, CancellationToken cancellationToken = default)
    {
        await ReadAuthorizedAsync(taskId, cancellationToken);
        var entity = new TableEntity(PartitionKey, taskId)
        {
            ["Status"] = McpTaskStatus.Working.ToString(),
            ["UpdatedAt"] = DateTimeOffset.UtcNow,
            ["InputRequests"] = string.Empty,
        };
        await _table.UpdateEntityAsync(entity, Azure.ETag.All, TableUpdateMode.Merge, cancellationToken);

        foreach (var kvp in inputResponses)
        {
            InputResponseReceived?.Invoke(new InputResponseReceivedEventArgs
            {
                TaskId = taskId,
                RequestId = kvp.Key,
                Response = kvp.Value
            });
        }

        // Notify any in-process waiters (same instance that created the task)
        if (_inputWaiters.TryRemove(taskId, out var tcs))
            tcs.TrySetResult(inputResponses);
    }

    // Allows the tool implementation to await input responses on the same instance
    internal Task<IDictionary<string, InputResponse>> WaitForInputAsync(string taskId, CancellationToken cancellationToken)
    {
        var tcs = _inputWaiters.GetOrAdd(taskId, _ => new TaskCompletionSource<IDictionary<string, InputResponse>>());
        cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        return tcs.Task;
    }

    // Table string properties are limited to 64 KiB (32K UTF-16 chars) and entities to 1 MiB,
    // so larger tool results are split across Name_0..Name_{n-1} with a NameParts count.
    internal const int JsonPartLength = 30_000;
    internal const int MaxJsonParts = 14;

    internal static void WriteJson(TableEntity entity, string name, string json)
    {
        if (json.Length <= JsonPartLength)
        {
            entity[name] = json;
            entity[name + "Parts"] = 0L;
            return;
        }
        var parts = (json.Length + JsonPartLength - 1) / JsonPartLength;
        if (parts > MaxJsonParts)
            throw new InvalidOperationException(
                $"MCP task {name.ToLowerInvariant()} is {json.Length} characters, above the {JsonPartLength * MaxJsonParts}-character task store limit.");
        entity[name] = string.Empty;
        entity[name + "Parts"] = (long)parts;
        for (var i = 0; i < parts; i++)
            entity[$"{name}_{i}"] = json.Substring(i * JsonPartLength, Math.Min(JsonPartLength, json.Length - i * JsonPartLength));
    }

    internal static string? ReadJson(TableEntity entity, string name)
    {
        var parts = entity.GetInt64(name + "Parts") ?? 0;
        if (parts <= 0) return entity.GetString(name);
        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < parts; i++)
            builder.Append(entity.GetString($"{name}_{i}"));
        return builder.ToString();
    }

    private static McpTaskInfo MapToTaskInfo(TableEntity entity)
    {
        var status = Enum.Parse<McpTaskStatus>(entity.GetString("Status"));
        var createdAt = entity.GetDateTimeOffset("CreatedAt") ?? DateTimeOffset.UtcNow;
        var updatedAt = entity.GetDateTimeOffset("UpdatedAt") ?? DateTimeOffset.UtcNow;
        var pollMs = entity.GetInt64("PollIntervalMs");
        var progressPct = entity.GetInt64("ProgressPercentage");
        var progressMsg = entity.GetString("ProgressMessage");
        var resultJson = ReadJson(entity, "Result");
        var errorJson = ReadJson(entity, "Error");
        var inputRequestsJson = entity.GetString("InputRequests");

        JsonElement? result = string.IsNullOrEmpty(resultJson) ? null : JsonDocument.Parse(resultJson).RootElement;
        JsonElement? error = string.IsNullOrEmpty(errorJson) ? null : JsonDocument.Parse(errorJson).RootElement;

        IReadOnlyDictionary<string, InputRequest>? inputRequests = null;
        if (!string.IsNullOrEmpty(inputRequestsJson))
            inputRequests = JsonSerializer.Deserialize<Dictionary<string, InputRequest>>(inputRequestsJson);

        return new McpTaskInfo(
            entity.RowKey!,
            status,
            createdAt,
            updatedAt,
            pollMs.HasValue ? TimeSpan.FromMilliseconds(pollMs.Value) : DefaultPollInterval,
            progressPct,
            progressMsg,
            result,
            error,
            inputRequests);
    }
}
