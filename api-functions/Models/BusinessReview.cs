using System.Net;
using System.Text.Json.Serialization;
using AdventureWorks.Executive;
using ApiFunctions.Auth;

namespace api_functions.Models;

public sealed record StartReview(string Objective, DateOnly From, DateOnly To, string[] Departments, Guid? ParentId = null);
public sealed record ReviewAction(int Revision, string Action, string? Department = null, decimal? AmountUsd = null);
public sealed record ReviewPolicy(string Source, string Target, string Mode = "ManualOnly", bool RequireApproval = true)
{
    public bool Allows(bool automatic) => Mode == "AutomaticAndManual" || !automatic && Mode == "ManualOnly";
}
public sealed record LessonAction(string Action, string? Text = null, Guid? LessonId = null);
public sealed record ReviewLesson(Guid Id, Guid ReviewId, string Text, DateTimeOffset ExpiresAt, string Status,
    string ApprovedBy, string? RemoteId = null);
public sealed record ReviewAudit(string Actor, string Subject, string Action, DateTimeOffset At);
public sealed record ReviewComparison(DateOnly From, DateOnly To, decimal BaselineUsd, decimal ObservedUsd, DateTimeOffset RecordedAt);
public sealed record ReviewTask(string Department, string Status = "Planned", string? Summary = null,
    string? Recommendation = null, string? Protocol = null, long? DurationMs = null, int? Tokens = null,
    string? TraceId = null, bool Consent = false, CostEvidence[]? Costs = null);

public sealed class ReviewError(string message, HttpStatusCode status = HttpStatusCode.BadRequest) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

public sealed record ReviewActor(string Name, string Subject, bool Write, bool Approve, bool MemoryRead, bool MemoryManage)
{
    public static ReviewActor Resolve(FunctionUser user)
    {
        var subject = user.SubjectId;
        if (!user.IsInternal || user.Category == UserCategories.Service || string.IsNullOrWhiteSpace(subject) ||
            !user.HasScope(FunctionScopes.CollaborationRead))
            throw Denied();
        if (user.Roles.Contains("executive-admin") && user.HasScope(FunctionScopes.ExecutiveRead))
            return new("Executive", subject, user.HasScope(FunctionScopes.ExecutiveWrite),
                user.HasScope(FunctionScopes.ExecutiveApprove), user.HasScope(FunctionScopes.MemoryRead),
                user.HasScope(FunctionScopes.MemoryManage));
        if (user.Roles.Contains("it-admin") && user.HasScope(FunctionScopes.CollaborationDiagnostics))
            return new("Diagnostics", subject, false, false, false, false);
        foreach (var (role, name, read, write) in new[]
        {
            ("hr-admin", "People", FunctionScopes.PeopleRead, FunctionScopes.PeopleWrite),
            ("finance-admin", "Finance", FunctionScopes.FinanceRead, FunctionScopes.FinanceWrite),
            ("manufacturing-engineer", "Manufacturing", FunctionScopes.ManufacturingRead, FunctionScopes.ManufacturingWrite)
        })
            if (user.Roles.Contains(role) && user.HasScope(read))
                return new(name, subject, user.HasScope(write), false, false, false);
        throw Denied();
    }

    public static ReviewError Denied() => new("This review operation is not assigned to you.", HttpStatusCode.Forbidden);
}

public sealed class BusinessReview
{
    public static readonly string[] Specialists = Enum.GetNames<Department>();
    public static readonly string[] Sources = ["Executive", .. Specialists];
    public required Guid Id { get; init; }
    public required StartReview Scope { get; init; }
    public required string Origin { get; init; }
    public required string Owner { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; set; }
    public required ReviewTask[] Tasks { get; set; }
    public bool Automatic { get; init; }
    public bool Escalated { get; set; }
    public int Depth { get; init; }
    public int Calls { get; init; }
    public int Revision { get; set; } = 1;
    public string Status { get; set; } = "AwaitingApproval";
    public string? Report { get; set; }
    public string? Plan { get; set; }
    public string[] Limitations { get; set; } = [];
    public decimal? IdentifiedCostUsd { get; set; }
    public decimal? EstimatedUsd { get; set; }
    public decimal? SimulatedUsd { get; set; }
    public decimal? ActualUsd { get; set; }
    public List<ReviewComparison> Comparisons { get; init; } = [];
    public Guid[] MemoryUsed { get; set; } = [];
    public List<ReviewAudit> Audit { get; init; } = [];
    public ReviewContinuation? Continuation { get; set; }
    public DateTimeOffset? RetryAt { get; set; }
    [JsonIgnore] public Investigation Investigation => new(Id, 1, Scope.Objective, Scope.From, Scope.To);
    [JsonIgnore] public Department[] Targets => Scope.Departments.Select(Enum.Parse<Department>).ToArray();
    [JsonIgnore] public bool Closed => Status is "Declined" or "Cancelled" or "Failed" or "Completed" or "Expired";

    public static BusinessReview Create(ReviewActor actor, StartReview input, DateTimeOffset now,
        BusinessReview? parent = null, Guid? automaticId = null)
    {
        if (!actor.Write) throw ReviewActor.Denied();
        if (string.IsNullOrWhiteSpace(input.Objective) || input.Objective.Length > 500 ||
            input.From.Year < 1753 || input.To == DateOnly.MaxValue || input.To < input.From || input.To.DayNumber - input.From.DayNumber > 365 ||
            input.Departments is not { Length: >= 1 and <= 3 } ||
            input.Departments.Distinct().Count() != input.Departments.Length ||
            input.Departments.Any(d => !Specialists.Contains(d) || d == actor.Name) ||
            actor.Name != "Executive" && input.Departments.Length != 1)
            throw new ReviewError("Supply a business objective, 1-366 days and distinct eligible specialists.");
        if (parent != null)
        {
            var escalation = actor.Name == "Executive" && parent.Escalated && parent.Origin != "Executive";
            if ((!escalation && (parent.Owner != actor.Subject || parent.Origin != actor.Name)) ||
                input.From != parent.Scope.From || input.To != parent.Scope.To ||
                input.Departments.Except(parent.Scope.Departments).Any() ||
                parent.Status is not ("Ready" or "Partial" or "Completed")) throw ReviewActor.Denied();
        }
        var calls = (parent?.Calls ?? 0) + input.Departments.Length;
        if (parent?.Depth >= 2 || calls > 6) throw new ReviewError("Refinement or investigation budget exhausted.");
        return new()
        {
            Id = automaticId ?? Guid.NewGuid(), Scope = input, Origin = actor.Name, Owner = actor.Subject,
            CreatedAt = now, ExpiresAt = now.AddHours(24), Depth = parent == null ? 0 : parent.Depth + 1,
            Calls = calls, Tasks = input.Departments.Select(d => new ReviewTask(d)).ToArray(),
            Automatic = automaticId.HasValue, Audit = [new(actor.Name, actor.Subject, "created", now)]
        };
    }

    public void Decide(ReviewActor actor, ReviewAction decision, IReadOnlyList<ReviewPolicy> policies, DateTimeOffset now)
    {
        if (!actor.Write) throw ReviewActor.Denied();
        if (Revision != decision.Revision || Closed && decision.Action is not ("measure" or "compare" or "escalate") || !Closed && ExpiresAt <= now)
            throw new ReviewError("Review has changed, expired or closed.", HttpStatusCode.Conflict);
        var owner = actor.Name == Origin && actor.Subject == Owner;
        if (decision.AmountUsd is decimal amount && (amount < 0 || amount > 1_000_000_000 || decimal.Round(amount, 2) != amount))
            throw new ReviewError("Specify a non-negative USD amount with at most two decimals.");
        switch (decision.Action)
        {
            case "authorize" when owner && Status == "AwaitingApproval" && (Origin != "Executive" || actor.Approve):
                if (policies.Count != Tasks.Length || policies.Any(p => !p.Allows(Automatic)))
                    throw new ReviewError("Receiver policy prevents delegation.", HttpStatusCode.Conflict);
                Tasks = Tasks.Select(t => t with
                {
                    Status = policies.Single(p => p.Source == Origin && p.Target == t.Department).RequireApproval
                        ? "AwaitingConsent" : "Authorized"
                }).ToArray();
                Status = Tasks.Any(t => t.Status == "AwaitingConsent") ? "AwaitingConsent" : "Queued";
                break;
            case "decline" when owner && Status == "AwaitingApproval": Status = "Declined"; break;
            case "cancel" when owner && !Closed: Status = "Cancelled"; break;
            case "escalate" when actor.Name == Origin && Origin != "Executive" && Status == "Completed" && !Escalated:
                Escalated = true;
                break;
            case "simulate" when owner && actor.Approve && Status == "Ready" && SimulatedUsd == null && IdentifiedCostUsd != null:
                SimulatedUsd = decimal.Round(IdentifiedCostUsd.Value * 0.05m, 2);
                break;
            case "endorse" when owner && actor.Approve && Status is "Ready" or "Partial":
                if (!Tasks.Any(t => t.Status == "Reported")) throw new ReviewError("No recommendations available.");
                Tasks = Tasks.Select(t => t.Status == "Reported" ? t with { Status = "AwaitingDecision" } : t).ToArray();
                EstimatedUsd = decision.AmountUsd;
                Status = "AwaitingDepartment";
                break;
            case "accept" or "reject" when actor.Name == decision.Department && Status is "AwaitingConsent" or "AwaitingDepartment":
                var consent = Status == "AwaitingConsent";
                var index = Array.FindIndex(Tasks, t => t.Department == actor.Name &&
                    t.Status == (consent ? "AwaitingConsent" : "AwaitingDecision"));
                if (index < 0) throw ReviewActor.Denied();
                var accept = decision.Action == "accept";
                Tasks[index] = Tasks[index] with
                {
                    Consent = consent ? accept : Tasks[index].Consent,
                    Status = consent ? accept ? "Authorized" : "Declined" : accept ? "Accepted" : "Rejected"
                };
                if (consent && Tasks.All(t => t.Status != "AwaitingConsent"))
                    Status = Tasks.Any(t => t.Status == "Authorized") ? "Queued" : "Declined";
                if (!consent && Tasks.All(t => t.Status != "AwaitingDecision")) Status = "Completed";
                break;
            case "measure" when owner && actor.Approve && Status == "Completed" && ActualUsd == null &&
                decision.AmountUsd.HasValue && Tasks.Any(t => t.Status == "Accepted"):
                ActualUsd = decision.AmountUsd;
                break;
            case "compare" when owner && actor.Approve && Status == "Completed" && IdentifiedCostUsd.HasValue &&
                Tasks.Any(t => t.Status == "Accepted") && Comparisons.Count < 4:
                break;
            default: throw ReviewActor.Denied();
        }
        if (Status == "Queued") ExpiresAt = now.AddMinutes(15);
        if (decision.Action is "endorse" or "authorize" && Status != "Queued") ExpiresAt = now.AddHours(24);
        Audit.Add(new(actor.Name, actor.Subject, decision.Action, now));
        Revision++;
    }

    public object? Project(ReviewActor actor)
    {
        var diagnostics = actor.Name == "Diagnostics";
        var full = actor.Name == "Executive" || actor.Name == Origin;
        if (!full && !diagnostics && !Tasks.Any(t => t.Department == actor.Name && t.Status != "Planned")) return null;
        return new
        {
            Id, Revision, Status, Origin, CreatedAt, ExpiresAt, Automatic, Escalated,
            checkpointId = diagnostics ? Continuation?.CheckpointId : null,
            objective = full ? Scope.Objective : diagnostics ? "Review trace" : $"{Origin} aggregate consultation",
            Scope.From, Scope.To, parentId = full ? Scope.ParentId : null,
            departments = full || diagnostics ? Scope.Departments : [actor.Name],
            tasks = Tasks.Where(t => full || diagnostics || t.Department == actor.Name)
                .Select(t => diagnostics ? t with { Summary = null, Recommendation = null, Costs = null } :
                    actor.Name == "Executive" ? t : t with { Costs = null }),
            plan = full ? Plan : null, report = full ? Report : null, limitations = full ? Limitations : Array.Empty<string>(),
            memoryUsed = actor.MemoryRead ? MemoryUsed : Array.Empty<Guid>(),
            identifiedCostUsd = actor.Name == "Executive" ? IdentifiedCostUsd : null,
            estimatedUsd = actor.Name == "Executive" ? EstimatedUsd : null,
            simulatedUsd = actor.Name == "Executive" ? SimulatedUsd : null,
            actualUsd = actor.Name == "Executive" ? ActualUsd : null,
            comparisons = actor.Name == "Executive" ? Comparisons : [],
            history = Audit.Where(a => full || diagnostics || a.Actor == actor.Name).Select(a => new { a.Actor, a.Action, a.At })
        };
    }
}
