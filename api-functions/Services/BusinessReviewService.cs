using System.Net;
using System.Text.Json;
using AdventureWorks.Executive;
using api_functions.Models;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

/// <summary>Owns review admission, receiver policies, persisted decisions and caller-specific views.</summary>
public sealed partial class BusinessReviewService
{
    private readonly TableClient reviews, tasks, policies, lessons;
    private readonly BlobServiceClient blobs;
    private readonly QueueClient queue;
    private readonly BusinessReviewMemory memory;
    private readonly BusinessReviewEvidence evidence;
    private readonly ReviewAgentClient agents;
    private readonly WebPubSubService push;
    private readonly PeopleAgentConfigService people;
    private readonly ILogger<BusinessReviewService> logger;
    private readonly ModelCapacityBackoff backoff;
    public const string QueueName = "business-review-queue";

    /// <summary>Connects the review workflow to its preprovisioned queues, tables and checkpoint storage.</summary>
    public BusinessReviewService(IConfiguration config, DefaultAzureCredential credential, WebPubSubService push,
        BusinessReviewMemory memory, BusinessReviewEvidence evidence, ReviewAgentClient agents,
        PeopleAgentConfigService people, ILogger<BusinessReviewService> logger)
    {
        Uri Endpoint(string kind) => new(config[$"AzureWebJobsStorage:{kind}ServiceUri"] ??
            $"https://{config["AzureWebJobsStorage:accountName"]}.{kind}.core.windows.net");
        var tables = new TableServiceClient(Endpoint("table"), credential);
        reviews = tables.GetTableClient("awBusinessReviews");
        tasks = tables.GetTableClient("awReviewTasks");
        policies = tables.GetTableClient("awAgentCollaborationPolicies");
        lessons = tables.GetTableClient("awOrganizationalMemoryIndex");
        backoff = new(policies, TimeProvider.System);
        blobs = new(Endpoint("blob"), credential);
        queue = new QueueServiceClient(Endpoint("queue"), credential,
            new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 }).GetQueueClient(QueueName);
        this.memory = memory;
        this.evidence = evidence;
        this.agents = agents;
        this.push = push;
        this.people = people;
        this.logger = logger;
    }

    /// <summary>Splits UTF-8 JSON into numbered binary properties below the 64 KiB Table property limit.</summary>
    internal static TableEntity Row<T>(string partition, string key, T data)
    {
        const int size = 60 * 1024;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
        var row = new TableEntity(partition, key);
        for (int offset = 0; offset < bytes.Length; offset += size)
            row[$"Body{offset / size}"] = bytes[offset..Math.Min(bytes.Length, offset + size)];
        return row;
    }

    /// <summary>Reassembles contiguous Body properties in numeric order before deserializing the document.</summary>
    internal static T Read<T>(TableEntity row)
    {
        using var stream = new MemoryStream();
        for (int i = 0; row.ContainsKey($"Body{i}"); i++) stream.Write(row.GetBinary($"Body{i}"));
        stream.Position = 0;
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("Missing review data.");
    }

    /// <summary>Signals a dashboard reread without sending review identifiers or evidence to the group.</summary>
    private Task Notify() => push.SendToGroupAsync("business-reviews", new { @event = "business-reviews-changed" });

    /// <summary>Loads the case and its concurrency token, or reports a missing review as HTTP 404.</summary>
    private async Task<TableEntity> Load(Guid id)
    {
        var row = await reviews.GetEntityIfExistsAsync<TableEntity>("reviews", id.ToString("N"));
        return row.HasValue ? row.Value! : throw new ReviewError("Review not found.", HttpStatusCode.NotFound);
    }

    /// <summary>Exposes activity, expiry and status as queryable columns alongside the serialized review.</summary>
    private static TableEntity Document(BusinessReview review)
    {
        var row = Row("reviews", review.Id.ToString("N"), review);
        row["Active"] = !review.Closed;
        row["Expires"] = review.ExpiresAt;
        row["Status"] = review.Status;
        return row;
    }

    /// <summary>Replaces the expected case version, notifies clients and queues work unless a retry is scheduled.</summary>
    private async Task Persist(BusinessReview review, ETag version)
    {
        await reviews.UpdateEntityAsync(Document(review), version, TableUpdateMode.Replace);
        await Notify();
        if (review.Status == "Queued" && review.RetryAt == null)
            await queue.SendMessageAsync(review.Id.ToString("N"));
    }

    /// <summary>Reads the receiver's policy for a sender, using the pair's defaults when no policy is stored.</summary>
    private async Task<ReviewPolicy> Policy(string source, string target)
    {
        var row = await policies.GetEntityIfExistsAsync<TableEntity>("policies", source + "-" + target);
        return row.HasValue ? Read<ReviewPolicy>(row.Value!) : new(source, target);
    }

    /// <summary>Applies the HR Assistant's intake restrictions to Finance and Manufacturing referrals to People.</summary>
    private async Task<ReviewPolicy> EffectivePolicy(string source, string target, bool automatic)
    {
        var policy = await Policy(source, target);
        if (target == "People" && source is "Finance" or "Manufacturing")
        {
            var hr = await people.GetConfigAsync();
            if (!hr.Enabled || (source == "Finance" ? !hr.AllowsHandoff(PeopleAgentTriggerNames.FinanceHandoff, automatic)
                    : !hr.AcceptManufacturingRequests))
                return policy with { Mode = "Disabled" };
        }
        return policy;
    }

    /// <summary>Updates the policy for one sender and receiver pair on behalf of the receiving department.</summary>
    public async Task SetPolicy(ReviewActor actor, ReviewPolicy policy)
    {
        if (!actor.Write || actor.Name != policy.Target || !BusinessReview.Specialists.Contains(policy.Target))
            throw ReviewActor.Denied();
        if (!BusinessReview.Sources.Contains(policy.Source) || policy.Source == policy.Target ||
            policy.Mode is not ("Disabled" or "ManualOnly" or "AutomaticAndManual"))
            throw new ReviewError("Invalid receiver policy.");
        var row = Row("policies", policy.Source + "-" + policy.Target, policy);
        row["ChangedBy"] = actor.Subject;
        await policies.UpsertEntityAsync(row, TableUpdateMode.Replace);
        await Notify();
    }

    /// <summary>Admits a bounded review, reserves its daily budget and persists its approval checkpoint.</summary>
    public async Task<Guid> Start(ReviewActor actor, StartReview scope, Guid? automaticId = null)
    {
        var now = DateTimeOffset.UtcNow;
        var parent = scope.ParentId is Guid id ? Read<BusinessReview>(await Load(id)) : null;
        var review = BusinessReview.Create(actor, scope, now, parent, automaticId);
        var rules = await Task.WhenAll(scope.Departments.Select(target => EffectivePolicy(actor.Name, target, review.Automatic)));
        if (rules.Any(p => !p.Allows(review.Automatic)))
            throw new ReviewError("A receiver has disabled this review path.", HttpStatusCode.Conflict);
        var key = $"{actor.Name}-{now:yyyyMMdd}";
        var quota = await reviews.GetEntityIfExistsAsync<TableEntity>("reviews", key);
        var counter = quota.HasValue ? quota.Value! : new TableEntity("reviews", key);
        int count = counter.GetInt32("Count") ?? 0;
        if (count >= 5) throw new ReviewError("Daily review budget exhausted.", HttpStatusCode.TooManyRequests);
        counter["Count"] = count + 1;
        review.Continuation = await ReviewContinuation.PauseAsync(review.Investigation, review.Targets,
            new ReviewCheckpointStore(blobs, review.Id, 1));
        if (review.Automatic) review.Decide(actor, new(1, "authorize"), rules, now);
        // A single partition transaction admits the case and charges its budget once.
        var batch = new List<TableTransactionAction>
        {
            new(TableTransactionActionType.Add, Document(review)),
            new(quota.HasValue ? TableTransactionActionType.UpdateReplace : TableTransactionActionType.Add, counter, counter.ETag)
        };
        if (scope.ParentId is Guid parentId)
            batch.Add(new(TableTransactionActionType.Add, new TableEntity("reviews", $"followup-{parentId:N}")));
        await reviews.SubmitTransactionAsync(batch);
        await Notify();
        if (review.Status == "Queued") await queue.SendMessageAsync(review.Id.ToString("N"));
        return review.Id;
    }

    /// <summary>Refers staffing or purchasing shortfalls to receivers that allow automatic consultations.</summary>
    public async Task ReferManufacturing(string runId, List<ManufacturingAttentionItem> attention)
    {
        foreach (var target in attention.Where(a => a.Shortfall > 0)
            .Select(a => a.Reason.StartsWith("labour:", StringComparison.OrdinalIgnoreCase) ? "People" : "Finance").Distinct())
        {
            try
            {
                if (!(await EffectivePolicy("Manufacturing", target, true)).Allows(true)) continue;
                var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"mfg:{runId}:{target}"));
                var to = DateOnly.FromDateTime(DateTime.UtcNow);
                var scope = new StartReview(target == "People" ? "Assess recent overtime against a reported staffing shortfall."
                    : "Review freight exposure before an urgent purchase.", to.AddDays(-27), to, [target]);
                await Start(new("Manufacturing", "manufacturing-agent", true, false, false, false),
                    scope, new Guid(hash.AsSpan(0, 16)));
            }
            catch (Exception ex) when (ex is ReviewError or RequestFailedException or InvalidOperationException)
            {
                // The manufacturing run is already committed; never replay its operations to retry a referral.
                logger.LogWarning("Manufacturing {Run} referral to {Target} not started ({Reason}).", runId, target, ex.GetType().Name);
            }
        }
    }

    /// <summary>Applies an authorized case action and rejects concurrent changes through the row version.</summary>
    public async Task Decide(ReviewActor actor, Guid id, ReviewAction action, CancellationToken ct)
    {
        var row = await Load(id);
        var review = Read<BusinessReview>(row);
        var rules = await Task.WhenAll(review.Scope.Departments.Select(t => EffectivePolicy(review.Origin, t, review.Automatic)));
        review.Decide(actor, action, rules, DateTimeOffset.UtcNow);
        if (action.Action == "compare")
        {
            var start = (review.Comparisons.LastOrDefault()?.To ?? review.Scope.To).AddDays(1);
            var days = review.Scope.To.DayNumber - review.Scope.From.DayNumber;
            if (start.DayNumber + days >= DateOnly.FromDateTime(DateTime.UtcNow).DayNumber)
                throw new ReviewError("The next equivalent reporting period has not closed.");
            var end = start.AddDays(days);
            decimal observed = 0;
            foreach (var task in review.Tasks)
            {
                var rule = rules.Single(p => p.Target == task.Department);
                if (!rule.Allows(false) || rule.RequireApproval)
                    throw new ReviewError("The receiver requires a new approved review for the next reporting period.");
                var data = await evidence.ReadAsync(task.Department, start, end, ct);
                var cost = ReviewAgentClient.Cost(review, task.Department, data);
                if (cost == null || task.Costs is not [var baseline] || baseline.Component != cost.Component)
                    throw new ReviewError($"No comparable {task.Department} evidence for {start:yyyy-MM-dd} to {end:yyyy-MM-dd}.");
                observed += cost.AmountUsd;
            }
            review.Comparisons.Add(new(start, end, review.IdentifiedCostUsd!.Value, observed, DateTimeOffset.UtcNow));
        }
        await Persist(review, row.ETag);
    }

    /// <summary>Lists locally approved, unexpired lessons; remote content is verified separately during recall.</summary>
    private async Task<List<ReviewLesson>> ActiveLessons()
    {
        var result = new List<ReviewLesson>();
        await foreach (var row in lessons.QueryAsync<TableEntity>("PartitionKey eq 'lessons'"))
        {
            var lesson = Read<ReviewLesson>(row);
            if (lesson.Status == "Approved" && lesson.ExpiresAt > DateTimeOffset.UtcNow)
                result.Add(lesson);
        }
        return result;
    }

    /// <summary>Approves a catalog lesson from an eligible executive case or retires its lesson before remote deletion.</summary>
    public async Task ManageLesson(ReviewActor actor, Guid id, LessonAction action, CancellationToken ct)
    {
        if (!actor.MemoryManage || !actor.MemoryRead) throw ReviewActor.Denied();
        var review = Read<BusinessReview>(await Load(id));
        if (review.Owner != actor.Subject || review.Origin != "Executive") throw ReviewActor.Denied();
        if (action.Action == "approve" && action.Text != null && BusinessReviewMemory.LessonOptions.Contains(action.Text)
            && review.Status == "Completed" && review.Tasks.Any(t => t.Status == "Accepted" && t.Costs?.Length > 0))
        {
            var lesson = new ReviewLesson(id, id, action.Text,
                DateTimeOffset.UtcNow.AddDays(BusinessReviewMemory.RetentionDays), "Pending", actor.Subject);
            var pending = Row("lessons", id.ToString("N"), lesson);
            var created = await lessons.AddEntityAsync(pending, ct);
            var remote = await memory.RememberAsync(id.ToString("N"), action.Text, ct);
            await lessons.UpdateEntityAsync(Row("lessons", pending.RowKey, lesson with { Status = "Approved", RemoteId = remote }),
                created.Headers.ETag ?? throw new InvalidDataException("Missing lesson version."), TableUpdateMode.Replace, ct);
        }
        else if (action.Action == "forget" && action.LessonId == id)
        {
            var row = await lessons.GetEntityAsync<TableEntity>("lessons", id.ToString("N"), cancellationToken: ct);
            var lesson = Read<ReviewLesson>(row.Value);
            if (lesson.RemoteId == null) throw new ReviewError("Lesson has not been confirmed.");
            await lessons.UpdateEntityAsync(Row("lessons", row.Value.RowKey, lesson with { Status = "Retired" }),
                row.Value.ETag, TableUpdateMode.Replace, ct);
            await Notify();
            await memory.ForgetAsync(id.ToString("N"), lesson.RemoteId, ct);
            return;
        }
        else throw new ReviewError("Approve a catalog lesson from a completed, accepted investigation or forget its lesson.");
        await Notify();
    }

    /// <summary>Projects review progress, receiver policies and approved lessons through the caller's permissions.</summary>
    public async Task<object> Dashboard(ReviewActor actor)
    {
        var items = new List<BusinessReview>();
        await foreach (var row in reviews.QueryAsync<TableEntity>("PartitionKey eq 'reviews' and (Active eq true or Active eq false)"))
        {
            var review = Read<BusinessReview>(row);
            if (review.Status == "Investigating")
            {
                await foreach (var step in tasks.QueryAsync<TableEntity>($"PartitionKey eq '{review.Id:N}'"))
                {
                    int i = Array.FindIndex(review.Tasks, t => t.Department == step.RowKey);
                    if (i >= 0) review.Tasks[i] = Read<ReviewTask>(step);
                }
            }
            items.Add(review);
        }
        var rules = BusinessReview.Sources.Where(s => s != actor.Name && BusinessReview.Specialists.Contains(actor.Name))
            .Select(s => Policy(s, actor.Name));
        var approved = actor.MemoryRead ? await ActiveLessons() : [];
        return new
        {
            actor = actor.Name, items = items.OrderByDescending(r => r.CreatedAt).Select(r => r.Project(actor)).OfType<object>(),
            policies = await Task.WhenAll(rules),
            lessons = approved.Select(l => new { l.Id, l.ReviewId, l.Text, l.ExpiresAt, l.Status }),
            lessonOptions = actor.MemoryManage ? BusinessReviewMemory.LessonOptions : []
        };
    }
}
