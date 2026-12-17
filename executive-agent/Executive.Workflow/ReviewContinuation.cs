using System.Text.Json;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace AdventureWorks.Executive;

/// <summary>Persists the pending decision and its exact scope so a different worker can resume the graph.</summary>
public sealed record ReviewContinuation(string SessionId, string CheckpointId, string Request, ReviewScope Scope)
{
    /// <summary>Runs to the approval request, persisting a checkpoint without contacting any specialist.</summary>
    public static async Task<ReviewContinuation> PauseAsync(Investigation input, Department[] departments,
        ICheckpointStore<JsonElement> store)
    {
        var graph = BusinessReviewWorkflow.Build(input, departments,
            (_, _, _) => throw new InvalidOperationException("Delegation before approval."));
        await using var run = await InProcessExecution.RunAsync(graph, input, CheckpointManager.CreateJson(store));
        var events = run.NewEvents.ToArray();
        var request = events.OfType<RequestInfoEvent>().Single().Request;
        if (!request.TryGetDataAs<ReviewScope>(out var scope) || scope == null)
            throw new InvalidDataException("Workflow requested an invalid scope.");
        var checkpoint = events.OfType<SuperStepCompletedEvent>().Last().CompletionInfo?.Checkpoint
            ?? throw new InvalidOperationException("Missing review checkpoint.");
        return new(checkpoint.SessionId, checkpoint.CheckpointId, JsonSerializer.Serialize(request), scope);
    }

    /// <summary>Restores the graph and applies a decision only if it matches the persisted scope.</summary>
    public async Task<ReviewReport> ResumeAsync(Investigation input, Department[] departments, bool approved,
        ICheckpointStore<JsonElement> store, Func<Investigation, Department, CancellationToken, ValueTask<Finding>> dispatch)
    {
        var request = JsonSerializer.Deserialize<ExternalRequest>(Request) ?? throw new InvalidDataException();
        if (Scope.Review != input || !Scope.Departments.SequenceEqual(departments.Order()))
            throw new InvalidDataException("Persisted approval does not match this investigation.");
        var graph = BusinessReviewWorkflow.Build(input, departments, dispatch);
        var decision = new ReviewDecision(Scope, approved);
        await using var run = await InProcessExecution.ResumeAsync(graph, new CheckpointInfo(SessionId, CheckpointId),
            CheckpointManager.CreateJson(store));
        await run.ResumeAsync([request.CreateResponse(decision)]);
        var events = run.NewEvents.ToArray();
        if (events.OfType<WorkflowErrorEvent>().Any())
            throw new InvalidOperationException("Review graph failed.");
        return events.OfType<WorkflowOutputEvent>().Single().As<ReviewReport>() ?? throw new InvalidDataException();
    }
}
