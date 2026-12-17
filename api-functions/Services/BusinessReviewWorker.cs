using System.Text.Json;
using AdventureWorks.Executive;
using api_functions.Functions;
using api_functions.Models;
using Azure;
using Azure.Data.Tables;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed partial class BusinessReviewService
{
    /// <summary>Revalidates up to four executive lessons backed by accepted work in the requested departments.</summary>
    private async Task<string[]> Recall(BusinessReview review, CancellationToken ct)
    {
        if (review.Origin != "Executive") return [];
        var recalled = new Dictionary<Guid, string>();
        foreach (var lesson in (await ActiveLessons()).OrderByDescending(l => l.ExpiresAt))
        {
            var source = Read<BusinessReview>(await Load(lesson.ReviewId));
            if (!source.Tasks.Any(t => t.Status == "Accepted" && review.Scope.Departments.Contains(t.Department))) continue;
            var text = await memory.RecallAsync(lesson.Id.ToString("N"), lesson.RemoteId!, ct);
            if (text != lesson.Text || lesson.ExpiresAt <= DateTimeOffset.UtcNow) continue;
            var current = await lessons.GetEntityAsync<TableEntity>("lessons", lesson.Id.ToString("N"), cancellationToken: ct);
            if (Read<ReviewLesson>(current.Value) == lesson) recalled[lesson.Id] = text;
            if (recalled.Count == 4) break;
        }
        review.MemoryUsed = recalled.Keys.ToArray();
        return recalled.Values.ToArray();
    }

    /// <summary>Claims an authorized consultation, rechecks consent before delegation and records the outcome for retries.</summary>
    private async Task<ReviewTask> Consult(BusinessReview review, ReviewTask task, CancellationToken ct)
    {
        if (task.Status != "Authorized") return task;
        var partition = review.Id.ToString("N");
        var existing = await tasks.GetEntityIfExistsAsync<TableEntity>(partition, task.Department, cancellationToken: ct);
        if (existing.HasValue)
        {
            var prior = Read<ReviewTask>(existing.Value!);
            if (prior.Status != "Throttled") return prior.Status == "Running" ? prior with { Status = "Interrupted" } : prior;
        }
        var running = Row(partition, task.Department, task with { Status = "Running" });
        var claim = existing.HasValue
            ? await tasks.UpdateEntityAsync(running, existing.Value!.ETag, TableUpdateMode.Replace, ct)
            : await tasks.AddEntityAsync(running, ct);
        await Notify();
        ReviewTask result;
        try
        {
            var policy = await EffectivePolicy(review.Origin, task.Department, review.Automatic);
            if (!policy.Allows(review.Automatic) || policy.RequireApproval && !task.Consent)
                result = task with { Status = "Blocked" };
            else
            {
                var metrics = await evidence.ReadAsync(task.Department, review.Scope.From, review.Scope.To, ct);
                var live = Read<BusinessReview>(await Load(review.Id));
                var latest = await EffectivePolicy(review.Origin, task.Department, review.Automatic);
                if (live.Status != "Investigating" || live.ExpiresAt <= DateTimeOffset.UtcNow ||
                    !latest.Allows(review.Automatic) || latest.RequireApproval && !task.Consent)
                    result = task with { Status = "Blocked" };
                else
                    result = await agents.InvestigateAsync(review, task.Department, metrics, ct);
            }
        }
        catch (ManufacturingAgentRateLimitedException ex)
        {
            await backoff.RecordThrottleAsync(ex.RetryAfterSeconds);
            result = task with { Status = "Throttled" };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or InvalidOperationException
            or KeyNotFoundException or SqlException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Review {ReviewId} {Department} unavailable ({Failure})", review.Id, task.Department, ex.GetType().Name);
            result = task with { Status = "Unavailable" };
        }
        await tasks.UpdateEntityAsync(Row(partition, task.Department, result),
            claim.Headers.ETag ?? throw new InvalidDataException("Missing delegation version."), TableUpdateMode.Replace, ct);
        await Notify();
        return result;
    }

    /// <summary>Claims a queued review, resumes its approved workflow and persists a result or capacity pause.</summary>
    public async Task Process(Guid id, CancellationToken cancellation)
    {
        var row = await Load(id);
        var review = Read<BusinessReview>(row);
        var now = DateTimeOffset.UtcNow;
        if (review.Status != "Queued" || review.ExpiresAt <= now || review.RetryAt > now) return;
        review.Status = "Investigating";
        review.RetryAt = now.AddMinutes(7);
        try { await Persist(review, row.ETag); }
        catch (RequestFailedException ex) when (ex.Status == 412) { return; }
        row = await Load(id);
        if (Read<BusinessReview>(row).Status != "Investigating") return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(review.ExpiresAt - now);
        var ct = deadline.Token;
        try
        {
            var delay = ModelCapacityBackoff.Remaining(await backoff.GetAsync(), now);
            if (delay > TimeSpan.Zero) throw new ManufacturingAgentRateLimitedException((int)delay.TotalSeconds);
            var prior = review.Scope.ParentId is Guid parentId ? Read<BusinessReview>(await Load(parentId)).Report : null;
            var context = prior == null ? Array.Empty<string>() : ["Prior case (not current evidence): " + prior];
            if (review.Origin == "Executive" && review.Plan == null)
            {
                review.Plan = await agents.AdviseAsync(review, "plan", context, await Recall(review, ct), ct);
                review.RetryAt = DateTimeOffset.UtcNow.AddMinutes(7);
                await Persist(review, row.ETag);
                row = await Load(id);
                if (Read<BusinessReview>(row).Status != "Investigating") return;
            }

            var results = new ReviewTask[review.Tasks.Length];
            async ValueTask<Finding> Dispatch(Investigation scope, Department department, CancellationToken _)
            {
                int i = Array.FindIndex(review.Tasks, t => t.Department == department.ToString());
                var result = await Consult(review, review.Tasks[i], ct);
                results[i] = result;
                return new(department, scope.From, scope.To, result.Costs ?? [],
                    result.Status == "Reported" ? null : result.Status);
            }
            var continuation = review.Continuation ?? throw new InvalidDataException("Missing approval checkpoint.");
            var report = await continuation.ResumeAsync(review.Investigation, review.Targets, true,
                new ReviewCheckpointStore(blobs, id, 1), Dispatch);
            if (results.Any(t => t.Status == "Throttled")) throw new ManufacturingAgentRateLimitedException(null);
            review.Tasks = results;
            review.Limitations = report.Limitations;
            review.IdentifiedCostUsd = report.IdentifiedCostUsd;
            review.Status = report.Status == "Reconciled" ? "Ready" : "Partial";
            if (results.All(t => t.Status != "Reported"))
                review.Status = "Failed";
            else if (review.Origin == "Executive")
            {
                if (Read<BusinessReview>(await Load(id)).Status != "Investigating") return;
                string[] findings = [.. context, $"Plan: {review.Plan}", .. results.Select(t =>
                    JsonSerializer.Serialize(new { t.Department, t.Status, t.Summary, t.Recommendation, t.Costs })),
                    .. report.Limitations];
                review.Report = await agents.AdviseAsync(review, "synthesize", findings, await Recall(review, ct), ct);
            }
            else
            {
                review.Report = results.Single().Summary;
                review.Status = "Completed";
            }
            review.ExpiresAt = DateTimeOffset.UtcNow.AddHours(24);
            await backoff.RecordSuccessAsync();
        }
        catch (ManufacturingAgentRateLimitedException ex)
        {
            var pause = await backoff.RecordThrottleAsync(ex.RetryAfterSeconds);
            review.RetryAt = pause.PauseUntil;
            review.Status = "Queued";
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            review.Status = "Expired";
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonException or
            KeyNotFoundException or HttpRequestException or ManufacturingAgentThrottledException)
        {
            logger.LogError("Review {ReviewId} could not finish ({Failure})", id, ex.GetType().Name);
            review.Status = "Failed";
            review.Limitations = ["Review computation failed. Inspect correlated service diagnostics."];
        }
        try { await Persist(review, row.ETag); }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            logger.LogInformation("Review {ReviewId} changed while running; stale output discarded.", id);
        }
    }

    /// <summary>Expires overdue reviews, requeues due work and removes retired or expired remote lessons.</summary>
    public async Task Maintain()
    {
        var now = DateTimeOffset.UtcNow;
        await foreach (var row in reviews.QueryAsync<TableEntity>("PartitionKey eq 'reviews' and Active eq true"))
        {
            var review = Read<BusinessReview>(row);
            if (review.ExpiresAt <= now)
            {
                review.Status = "Expired";
                try { await Persist(review, row.ETag); }
                catch (RequestFailedException ex) when (ex.Status == 412) { continue; }
            }
            else if (review.Status == "Queued" && !(review.RetryAt > now))
                await queue.SendMessageAsync(review.Id.ToString("N"));
            else if (review.Status == "Investigating" && review.RetryAt <= now)
            {
                // Resume from the approved scope; task claims prevent replaying an ambiguous model call.
                review.Status = "Queued";
                review.RetryAt = null;
                try { await Persist(review, row.ETag); }
                catch (RequestFailedException ex) when (ex.Status == 412) { continue; }
            }
        }
        await foreach (var row in lessons.QueryAsync<TableEntity>("PartitionKey eq 'lessons'"))
        {
            var lesson = Read<ReviewLesson>(row);
            if (lesson.RemoteId == null || (lesson.Status != "Retired" && lesson.ExpiresAt > now)) continue;
            await memory.ForgetAsync(lesson.Id.ToString("N"), lesson.RemoteId, CancellationToken.None);
            await lessons.UpdateEntityAsync(Row("lessons", row.RowKey, lesson with { Status = "Forgotten", RemoteId = null, Text = "" }),
                row.ETag, TableUpdateMode.Replace);
            await Notify();
        }
    }
}
