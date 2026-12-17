using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace AdventureWorks.Executive;

/// <summary>Persists private Agent Framework checkpoints by review, revision and session.</summary>
public sealed class ReviewCheckpointStore : ICheckpointStore<JsonElement>
{
    private readonly BlobContainerClient container;
    private readonly string prefix;

    /// <summary>Opens the checkpoint namespace for an existing review revision.</summary>
    public ReviewCheckpointStore(BlobServiceClient storage, Guid reviewId, int revision)
    {
        if (reviewId == Guid.Empty || revision < 1)
            throw new ArgumentException("A persisted review revision is required.");
        container = storage.GetBlobContainerClient("business-review-checkpoints");
        prefix = $"v1/{reviewId:N}/{revision}/";
    }

    private string Session(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return prefix + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(sessionId)) + "/";
    }

    private static string Key(string sessionId, CheckpointInfo checkpoint)
    {
        if (checkpoint.SessionId != sessionId || !Guid.TryParseExact(checkpoint.CheckpointId, "N", out var id))
            throw new ArgumentException("Invalid checkpoint or session mismatch.", nameof(checkpoint));
        return id.ToString("N");
    }

    /// <summary>Writes an immutable checkpoint with its optional parent in the same session.</summary>
    public async ValueTask<CheckpointInfo> CreateCheckpointAsync(string sessionId, JsonElement value, CheckpointInfo? parent)
    {
        var id = Guid.NewGuid().ToString("N");
        var parentId = parent is null ? null : Key(sessionId, parent);
        var blob = container.GetBlobClient(Session(sessionId) + id);
        await blob.UploadAsync(BinaryData.FromObjectAsJson(new Entry(parentId, value)), overwrite: false);
        return new CheckpointInfo(sessionId, id);
    }

    /// <summary>Reads the payload of a checkpoint from the specified session.</summary>
    public async ValueTask<JsonElement> RetrieveCheckpointAsync(string sessionId, CheckpointInfo key)
        => (await ReadAsync(Session(sessionId) + Key(sessionId, key))).Value;

    /// <summary>Lists session checkpoints, optionally restricted to the direct children of a parent.</summary>
    public async ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(string sessionId, CheckpointInfo? withParent)
    {
        var path = Session(sessionId);
        var parentId = withParent is null ? null : Key(sessionId, withParent);
        var results = new List<CheckpointInfo>();
        await foreach (var item in container.GetBlobsAsync(new GetBlobsOptions { Prefix = path }))
        {
            if (parentId is null || (await ReadAsync(item.Name)).ParentId == parentId)
                results.Add(new CheckpointInfo(sessionId, item.Name[path.Length..]));
        }
        return results;
    }

    private async Task<Entry> ReadAsync(string name)
    {
        var result = await container.GetBlobClient(name).DownloadContentAsync();
        return result.Value.Content.ToObjectFromJson<Entry>() ?? throw new InvalidDataException("Empty checkpoint.");
    }

    private sealed record Entry(string? ParentId, JsonElement Value);
}
