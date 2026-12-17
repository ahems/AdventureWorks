using Microsoft.Agents.AI.Workflows;

namespace AdventureWorks.Executive;

public enum Department { Finance, People, Manufacturing }
public sealed record Investigation(Guid ReviewId, int Revision, string Objective, DateOnly From, DateOnly To);
public sealed record ReviewScope(Investigation Review, Department[] Departments);
public sealed record ReviewDecision(ReviewScope Scope, bool Approved);
public sealed record CostEvidence(string EvidenceId, string Component, decimal AmountUsd);
public sealed record Finding(Department Source, DateOnly From, DateOnly To, CostEvidence[] Costs, string? Limitation = null);
public sealed record ReviewReport(string Status, decimal? IdentifiedCostUsd, string[] EvidenceIds, string[] Limitations);

/// <summary>Defines the approval gate, specialist fan-out and deterministic evidence reconciliation.</summary>
public static class BusinessReviewWorkflow
{
    /// <summary>Builds a graph whose specialist calls require approval of the exact review scope.</summary>
    public static Workflow Build(Investigation review, IReadOnlyCollection<Department> departments,
        Func<Investigation, Department, CancellationToken, ValueTask<Finding>> dispatch)
    {
        if (review.ReviewId == Guid.Empty || review.Revision < 1 || review.To < review.From ||
            string.IsNullOrWhiteSpace(review.Objective) || review.Objective.Length > 1000)
            throw new ArgumentException("Invalid investigation scope.", nameof(review));
        if (departments.Count is < 1 or > 3 || departments.Distinct().Count() != departments.Count ||
            departments.Any(d => !Enum.IsDefined(d)))
            throw new ArgumentException("Select distinct specialist departments.", nameof(departments));

        var targets = departments.Order().ToArray();
        var validate = ((Func<Investigation, ReviewScope>)(input => input == review
            ? new(input, [.. targets]) : throw new InvalidOperationException("Investigation scope changed."))).BindAsExecutor("Validate");
        var decision = RequestPort.Create<ReviewScope, ReviewDecision>("ReviewScope");
        var decline = ((Func<ReviewDecision, ReviewReport>)(_ => new("Declined", null, [], [])))
            .BindAsExecutor("Decline");
        var authorize = ((Func<ReviewDecision, Investigation>)(d =>
            d.Scope.Review == review && targets.SequenceEqual(d.Scope.Departments)
                ? review : throw new InvalidOperationException("Approved scope no longer matches the review.")))
            .BindAsExecutor("ApprovedScope");
        var slots = new SemaphoreSlim(2);
        var specialists = targets.Select(department =>
        {
            async ValueTask<Finding> Investigate(Investigation input, CancellationToken cancellation)
            {
                await slots.WaitAsync(cancellation);
                try
                {
                    var result = await dispatch(input, department, cancellation);
                    if (result.Source != department)
                        throw new InvalidOperationException("Response does not match the assigned specialist.");
                    return result;
                }
                finally { slots.Release(); }
            }
            return ((Func<Investigation, CancellationToken, ValueTask<Finding>>)Investigate)
                .BindAsExecutor(department.ToString());
        }).ToArray();
        // A barrier releases individual findings in one superstep, not a list.
        var items = new List<Finding>();
        ReviewReport? Collect(Finding finding)
        {
            items.Add(finding);
            if (items.Count < specialists.Length) return null;
            var report = Reconcile(review, items);
            items.Clear();
            return report;
        }
        var reconcile = ((Func<Finding, ReviewReport?>)Collect).BindAsExecutor("Reconcile");
        return new WorkflowBuilder(validate)
            .AddEdge(validate, decision)
            .AddEdge<ReviewDecision>(decision, decline, d => d is { Approved: false })
            .AddEdge<ReviewDecision>(decision, authorize, d => d is { Approved: true })
            .AddFanOutEdge(authorize, specialists)
            .AddFanInBarrierEdge(specialists, reconcile)
            .WithOutputFrom(decline, reconcile)
            .Build();
    }

    /// <summary>Totals distinct cost components only when the evidence is comparable and complete.</summary>
    public static ReviewReport Reconcile(Investigation review, IReadOnlyList<Finding> findings)
    {
        var evidence = new SortedSet<string>(StringComparer.Ordinal);
        var components = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        var limitations = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var finding in findings)
        {
            if (finding.From != review.From || finding.To != review.To)
            {
                limitations.Add($"{finding.Source}: reporting period mismatch.");
                continue;
            }
            if (finding.Limitation is not null || finding.Costs.Length == 0)
            {
                limitations.Add($"{finding.Source}: incomplete evidence.");
                continue;
            }
            foreach (var item in finding.Costs)
            {
                if (string.IsNullOrWhiteSpace(item.EvidenceId) || string.IsNullOrWhiteSpace(item.Component) ||
                    item.AmountUsd < 0 || decimal.Round(item.AmountUsd, 2) != item.AmountUsd)
                {
                    limitations.Add($"{finding.Source}: invalid cost evidence.");
                    continue;
                }
                evidence.Add(item.EvidenceId);
                if (!sources.TryAdd(item.EvidenceId, item.Component) && sources[item.EvidenceId] != item.Component)
                    limitations.Add("The same evidence was attributed to different cost components.");
                if (!components.TryAdd(item.Component, item.AmountUsd) && components[item.Component] != item.AmountUsd)
                    limitations.Add("Conflicting estimates for the same cost component.");
            }
        }
        if (components.Count == 0) limitations.Add("No comparable cost evidence.");
        return limitations.Count == 0
            ? new("Reconciled", components.Values.Sum(), [.. evidence], [])
            : new("Partial", null, [.. evidence], [.. limitations]);
    }
}
