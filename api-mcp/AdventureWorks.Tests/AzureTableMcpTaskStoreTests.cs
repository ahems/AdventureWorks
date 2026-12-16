using System.Text.Json;
using AdventureWorks.Auth;
using AdventureWorks.Services;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AdventureWorks.Tests;

public sealed class AzureTableMcpTaskStoreTests
{
    [Fact]
    public async Task Results_larger_than_a_table_property_round_trip_in_parts()
    {
        var ownership = new McpTaskOwnership(new AuthorizationServerOptions());
        var table = new McpTaskOwnershipTests.MemoryTable();
        var store = new AzureTableMcpTaskStore(table, ownership);
        using var binding = ownership.Bind(McpTaskOwnershipTests.Caller(71), "get_categories_with_products", NullLogger.Instance);
        var task = await store.CreateTaskAsync();
        var cells = Enumerable.Range(0, 1500).Select(i => new { workDate = "2026-12-21", shiftId = i, status = "gap" });
        var result = JsonSerializer.SerializeToElement(new { cells });
        Assert.True(result.GetRawText().Length > 64_000);

        await store.SetCompletedAsync(task.TaskId, result);

        Assert.All(table.StringLengths(task.TaskId), length => Assert.True(length <= 32_000));
        var stored = (await store.GetTaskAsync(task.TaskId))!;
        Assert.Equal(McpTaskStatus.Completed, stored.Status);
        Assert.Equal(result.GetRawText(), stored.Result!.Value.GetRawText());
    }
}
