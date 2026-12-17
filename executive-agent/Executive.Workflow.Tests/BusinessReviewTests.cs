using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Xunit;

namespace AdventureWorks.Executive.Tests;

public class BusinessReviewTests
{
    private static readonly Investigation Review = new(Guid.NewGuid(), 1, "Review overtime",
        new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_approved_reviews_dispatch_and_shared_costs_are_not_added_twice(bool approve)
    {
        int calls = 0;
        Workflow Build() => BusinessReviewWorkflow.Build(Review, [Department.Finance, Department.People],
            (scope, department, _) =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult(new Finding(department, scope.From, scope.To,
                    [new CostEvidence($"{department}-ledger", "overtime", 150.25m)]));
            });
        var directory = Directory.CreateTempSubdirectory("aw-checkpoint-");
        try
        {
            CheckpointInfo checkpoint;
            ExternalResponse response;
            using (var store = new FileSystemJsonCheckpointStore(directory))
            {
                await using var run = await InProcessExecution.RunAsync(Build(), Review, CheckpointManager.CreateJson(store));
                var events = run.NewEvents.ToArray();
                var request = Assert.Single(events.OfType<RequestInfoEvent>()).Request;
                Assert.True(request.TryGetDataAs<ReviewScope>(out var scope));
                Assert.NotNull(scope);
                response = request.CreateResponse(new ReviewDecision(scope, approve));
                checkpoint = Assert.IsType<CheckpointInfo>(events.OfType<SuperStepCompletedEvent>().Last().CompletionInfo?.Checkpoint);
                Assert.Equal(0, calls);
            }
            using var restored = new FileSystemJsonCheckpointStore(directory);
            await using var resumed = await InProcessExecution.ResumeAsync(Build(), checkpoint, CheckpointManager.CreateJson(restored));
            await resumed.ResumeAsync([response]);
            Assert.Equal(approve ? 2 : 0, calls);
            var trace = resumed.NewEvents.ToArray();
            Assert.Empty(trace.OfType<WorkflowErrorEvent>());
            var output = Assert.Single(trace.OfType<WorkflowOutputEvent>()).As<ReviewReport>();
            Assert.NotNull(output);
            Assert.Equal(approve ? "Reconciled" : "Declined", output.Status);
            Assert.Equal(approve ? 150.25m : (decimal?)null, output.IdentifiedCostUsd);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Serialized_continuation_resumes_without_an_in_memory_request()
    {
        var dir = Directory.CreateTempSubdirectory("aw-review-");
        try
        {
            string persisted;
            using (var store = new FileSystemJsonCheckpointStore(dir))
                persisted = System.Text.Json.JsonSerializer.Serialize(
                    await ReviewContinuation.PauseAsync(Review, [Department.People], store));
            using var reopened = new FileSystemJsonCheckpointStore(dir);
            var state = System.Text.Json.JsonSerializer.Deserialize<ReviewContinuation>(persisted)!;
            await Assert.ThrowsAsync<InvalidDataException>(() => state.ResumeAsync(Review, [Department.Finance], true,
                reopened, (_, _, _) => throw new InvalidOperationException("Unapproved target")));
            var report = await state.ResumeAsync(Review, [Department.People], true, reopened,
                (_, d, _) => ValueTask.FromResult(new Finding(d, Review.From, Review.To, [new("a", "labor", 10)])));
            Assert.Equal(10, report.IdentifiedCostUsd);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task Revised_investigation_requires_a_fresh_decision()
    {
        var graph = BusinessReviewWorkflow.Build(Review, [Department.People],
            (_, _, _) => throw new InvalidOperationException("Unexpected dispatch"));
        await using var run = await InProcessExecution.RunAsync(graph, Review);
        var request = Assert.Single(run.NewEvents.OfType<RequestInfoEvent>()).Request;
        var stale = new ReviewScope(Review with { Revision = 2 }, [Department.People]);
        await run.ResumeAsync([request.CreateResponse(new ReviewDecision(stale, true))]);
        var error = Assert.Single(run.NewEvents.OfType<WorkflowErrorEvent>());
        Assert.Contains("Approved scope no longer matches", error.Data?.ToString());
    }

    [Fact]
    public void Conflicting_costs_and_mismatched_periods_do_not_produce_a_total()
    {
        var result = BusinessReviewWorkflow.Reconcile(Review, [
            new(Department.Finance, Review.From, Review.To, [new("a", "overtime", 130)]),
            new(Department.People, Review.From, Review.To, [new("b", "overtime", 100)]),
            new(Department.Manufacturing, Review.From.AddDays(-1), Review.To, [new("c", "scrap", 50)])
        ]);
        Assert.Null(result.IdentifiedCostUsd);
        Assert.Equal(2, result.Limitations.Length);
        Assert.DoesNotContain("c", result.EvidenceIds);
    }
}
