using System.Text.Json;
using System.Text.RegularExpressions;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>A validated HR proposal from the hosted people agent, ready to become a PeopleProposalEntity.</summary>
public sealed record PeopleRecommendation(
    string Kind,
    bool Executable,
    string Title,
    string? Rationale,
    IReadOnlyList<long> RosterIds,
    IReadOnlyList<long> TimecardIds,
    int? RequestId,
    string? Decision,
    int? BusinessEntityId,
    decimal? ProposedRate,
    int? DepartmentId,
    int? ShiftId,
    IReadOnlyList<int> CandidateIds,
    decimal EstimatedCostImpactUsd,
    string? Handoff);

/// <summary>The IDs a run may cite: roster drafts it created, and timecards / leave requests that exist.</summary>
public sealed record PeopleValidationContext(
    IReadOnlySet<long> RunRosterIds,
    IReadOnlySet<long> KnownTimecardIds,
    IReadOnlySet<int>? KnownRequestIds = null)
{
    public static readonly PeopleValidationContext Empty = new(new HashSet<long>(), new HashSet<long>());
}

/// <summary>The validated people-agent output (spec G).</summary>
public sealed record PeopleAgentResult(
    string Summary,
    IReadOnlyList<string> Findings,
    IReadOnlyList<PeopleAttentionItem> HumanAttention,
    IReadOnlyList<PeopleRecommendation> Proposals,
    IReadOnlyList<PeopleRecommendedHandoff> Handoffs,
    IReadOnlyList<string> Rejections,
    string? ToolEvidenceJson = null,
    string? MetricsJson = null);

/// <summary>
/// Strictly validates the people agent's output (spec G). Rejects unknown kinds, IDs the run did not
/// create or that do not exist, writes outside the configured mode, <c>pay_adjustment</c> without a positive
/// <c>proposedRate</c>, and any text referring to protected attributes. Rejections are reported (as
/// human-attention items) rather than silently dropped. Approval re-validates through the HR domain services.
/// </summary>
public static class PeopleProposalValidator
{
    public const int MaxProposals = 20;
    public const int MaxFindings = 20;
    public const int MaxAttention = 10;
    public const int MaxHandoffs = 3;
    public const int MaxIds = 200;
    public const int MaxTitleLength = 200;
    public const int MaxTextLength = 1000;
    public const int MaxSummaryLength = 4000;
    public const decimal MaxImpactUsd = 1_000_000_000m;
    public const decimal MaxRate = 10_000m;

    public const string WithheldSummary =
        "Summary withheld: the response referred to a protected attribute, which the HR assistant must never use.";

    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>(StringComparer.Ordinal)
    {
        PeopleProposalEntity.RosterAssignment, PeopleProposalEntity.ApproveTimecards,
        PeopleProposalEntity.TimeOffDecision, PeopleProposalEntity.PayAdjustment,
        PeopleProposalEntity.Transfer, PeopleProposalEntity.HiringRequest, PeopleProposalEntity.Advisory,
    };

    /// <summary>Kinds whose approval performs an HR action; the rest are acknowledged only.</summary>
    public static readonly IReadOnlySet<string> ExecutableKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        PeopleProposalEntity.RosterAssignment, PeopleProposalEntity.ApproveTimecards,
        PeopleProposalEntity.TimeOffDecision, PeopleProposalEntity.PayAdjustment,
    };

    /// <summary>The only kinds FullyAutonomous may execute without a person. Pay is never one of them.</summary>
    public static readonly IReadOnlySet<string> AutoExecutableKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        PeopleProposalEntity.RosterAssignment, PeopleProposalEntity.ApproveTimecards,
    };

    public static bool CanAutoExecute(PeopleAgentMode mode, string kind) =>
        mode == PeopleAgentMode.FullyAutonomous && AutoExecutableKinds.Contains(kind);

    /// <summary>Kinds whose approval needs people.pay.write in addition to people.write.</summary>
    public static bool RequiresPayWrite(string kind) => kind == PeopleProposalEntity.PayAdjustment;

    private static readonly Regex ProtectedAttribute = new(
        @"\b(ages?|aged|gender\w*|sex|sexes|sexual\w*|marital|married|unmarried|pregnan\w*|birth\w*|date\s+of\s+birth|national[\s_-]*ids?|ssns?|religio\w*|ethnic\w*|race|races|racial\w*|disab\w*|younger|older)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True when the text names a protected attribute (guard-rail; word-bounded so "average"/"manage" pass).</summary>
    public static bool MentionsProtectedAttribute(string? text) => text is not null && ProtectedAttribute.IsMatch(text);

    private static readonly HashSet<string> HandoffTargets = new(StringComparer.Ordinal)
    {
        AgentHandoffEntity.FinanceAgent, AgentHandoffEntity.ManufacturingAgent,
    };

    /// <summary>Validates the parsed findings object for the given mode and run context.</summary>
    public static PeopleAgentResult Validate(JsonElement inner, PeopleAgentMode mode, PeopleValidationContext context)
    {
        var rejections = new List<string>();
        var attention = new List<PeopleAttentionItem>();

        var summary = Text(inner, "summary", MaxSummaryLength) ?? string.Empty;
        if (MentionsProtectedAttribute(summary))
        {
            summary = WithheldSummary;
            rejections.Add("Summary referred to a protected attribute.");
        }

        var findings = new List<string>();
        foreach (var item in Array(inner, "findings"))
        {
            if (findings.Count == MaxFindings) break;
            if (item.ValueKind != JsonValueKind.String || Clean(item.GetString(), MaxTextLength) is not { } text) continue;
            if (MentionsProtectedAttribute(text))
            {
                rejections.Add("A finding referred to a protected attribute and was removed.");
                continue;
            }
            findings.Add(text);
        }

        foreach (var item in Array(inner, "humanAttention"))
        {
            if (attention.Count == MaxAttention) break;
            if (item.ValueKind != JsonValueKind.Object || Text(item, "reason", MaxTitleLength) is not { } reason) continue;
            var detail = Text(item, "detail", MaxTextLength);
            var action = Text(item, "suggestedAction", MaxTitleLength);
            if (MentionsProtectedAttribute(reason) || MentionsProtectedAttribute(detail) || MentionsProtectedAttribute(action))
            {
                rejections.Add("A human-attention item referred to a protected attribute and was removed.");
                continue;
            }
            attention.Add(new PeopleAttentionItem(reason, detail, action));
        }

        var proposals = new List<PeopleRecommendation>();
        var index = 0;
        foreach (var item in Array(inner, "proposals"))
        {
            index++;
            if (proposals.Count == MaxProposals) { rejections.Add($"Proposals beyond {MaxProposals} were ignored."); break; }
            if (mode == PeopleAgentMode.ReadOnly)
            {
                rejections.Add("ReadOnly mode: proposals are not accepted.");
                break;
            }
            if (ValidateProposal(item, context, out var error) is { } proposal) proposals.Add(proposal);
            else rejections.Add($"Proposal {index} rejected: {error}");
        }

        var handoffs = new List<PeopleRecommendedHandoff>();
        foreach (var item in Array(inner, "handoffs"))
        {
            if (handoffs.Count == MaxHandoffs) break;
            if (item.ValueKind != JsonValueKind.Object) continue;
            var target = Text(item, "targetAgent", 40);
            var text = Text(item, "summary", MaxTextLength);
            if (target != AgentHandoffEntity.FinanceAgent || text is null)
            {
                rejections.Add("A hand-off was rejected: only finance-agent hand-offs with a summary are accepted.");
                continue;
            }
            if (MentionsProtectedAttribute(text))
            {
                rejections.Add("A hand-off referred to a protected attribute and was removed.");
                continue;
            }
            handoffs.Add(new PeopleRecommendedHandoff(target, text));
        }

        foreach (var rejection in rejections.Distinct(StringComparer.Ordinal).Take(MaxAttention))
            attention.Add(new PeopleAttentionItem("guardrail", rejection, "Review the assistant output."));

        return new PeopleAgentResult(summary, findings, attention, proposals, handoffs, rejections);
    }

    /// <summary>Validates one proposal; returns null with an error when it must be rejected.</summary>
    public static PeopleRecommendation? ValidateProposal(JsonElement item, PeopleValidationContext context, out string? error)
    {
        error = null;
        if (item.ValueKind != JsonValueKind.Object) { error = "not an object."; return null; }
        var kind = Text(item, "kind", 40);
        if (kind is null || !Kinds.Contains(kind)) { error = "unknown kind."; return null; }
        var title = Text(item, "title", MaxTitleLength);
        if (title is null) { error = "missing title."; return null; }
        var rationale = Text(item, "rationale", MaxTextLength);
        if (MentionsProtectedAttribute(title) || MentionsProtectedAttribute(rationale))
        {
            error = "text referred to a protected attribute.";
            return null;
        }

        if (!TryIds(item, "rosterIds", out var rosterIds) || !TryIds(item, "timecardIds", out var timecardIds) ||
            !TryInts(item, "candidateIds", out var candidateIds))
        {
            error = "IDs must be arrays of positive integers.";
            return null;
        }
        var requestId = PositiveInt(item, "requestId");
        var businessEntityId = PositiveInt(item, "businessEntityId");
        var departmentId = PositiveInt(item, "departmentId");
        var shiftId = PositiveInt(item, "shiftId");
        decimal? rate = item.TryGetProperty("proposedRate", out var r) && r.ValueKind == JsonValueKind.Number &&
            r.TryGetDecimal(out var rv) ? rv : null;
        var impact = item.TryGetProperty("estimatedCostImpactUsd", out var i) && i.ValueKind == JsonValueKind.Number &&
            i.TryGetDecimal(out var iv) && Math.Abs(iv) <= MaxImpactUsd ? Math.Round(iv, 2) : 0m;
        var handoffText = Text(item, "handoff", 40)?.ToLowerInvariant();
        var handoff = handoffText is not null && HandoffTargets.Contains(handoffText) ? handoffText : null;
        var decision = Text(item, "decision", 10)?.ToLowerInvariant();

        switch (kind)
        {
            case PeopleProposalEntity.RosterAssignment:
                if (rosterIds.Count == 0) { error = "roster_assignment needs rosterIds."; return null; }
                if (rosterIds.Any(id => !context.RunRosterIds.Contains(id)))
                {
                    error = "roster_assignment cites roster IDs this run did not draft.";
                    return null;
                }
                break;
            case PeopleProposalEntity.ApproveTimecards:
                if (timecardIds.Count == 0) { error = "approve_timecards needs timecardIds."; return null; }
                if (timecardIds.Any(id => !context.KnownTimecardIds.Contains(id)))
                {
                    error = "approve_timecards cites unknown timecard IDs.";
                    return null;
                }
                break;
            case PeopleProposalEntity.TimeOffDecision:
                if (requestId is null) { error = "time_off_decision needs requestId."; return null; }
                if (context.KnownRequestIds is { } known && !known.Contains(requestId.Value))
                {
                    error = "time_off_decision cites an unknown request.";
                    return null;
                }
                if (decision is not (null or "approve" or "reject")) { error = "decision must be approve or reject."; return null; }
                break;
            case PeopleProposalEntity.PayAdjustment:
                if (businessEntityId is null) { error = "pay_adjustment needs businessEntityId."; return null; }
                if (rate is not { } value || value <= 0m || value > MaxRate)
                {
                    error = "pay_adjustment needs a positive proposedRate.";
                    return null;
                }
                rate = Math.Round(value, 4);
                break;
            case PeopleProposalEntity.Transfer:
                if (businessEntityId is null || (departmentId is null && shiftId is null))
                {
                    error = "transfer needs businessEntityId and a departmentId or shiftId.";
                    return null;
                }
                break;
        }

        return new PeopleRecommendation(kind, ExecutableKinds.Contains(kind), title, rationale,
            kind == PeopleProposalEntity.RosterAssignment ? rosterIds : [],
            kind == PeopleProposalEntity.ApproveTimecards ? timecardIds : [],
            kind == PeopleProposalEntity.TimeOffDecision ? requestId : null,
            kind == PeopleProposalEntity.TimeOffDecision ? decision : null,
            businessEntityId,
            kind == PeopleProposalEntity.PayAdjustment ? rate : null,
            departmentId, shiftId,
            kind == PeopleProposalEntity.HiringRequest ? candidateIds : [],
            impact, handoff);
    }

    /// <summary>The roster/timecard/request IDs a response cites, so the caller can look them up before validating.</summary>
    public static (HashSet<long> RosterIds, HashSet<long> TimecardIds, HashSet<int> RequestIds) CitedIds(JsonElement inner)
    {
        var roster = new HashSet<long>();
        var timecards = new HashSet<long>();
        var requests = new HashSet<int>();
        foreach (var item in Array(inner, "proposals").Take(MaxProposals))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (TryIds(item, "rosterIds", out var r)) roster.UnionWith(r);
            if (TryIds(item, "timecardIds", out var t)) timecards.UnionWith(t);
            if (PositiveInt(item, "requestId") is { } id) requests.Add(id);
        }
        return (roster, timecards, requests);
    }

    private static IEnumerable<JsonElement> Array(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray() : [];

    private static bool TryIds(JsonElement item, string name, out List<long> ids)
    {
        ids = [];
        if (!item.TryGetProperty(name, out var a) || a.ValueKind == JsonValueKind.Null) return true;
        if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > MaxIds) return false;
        foreach (var e in a.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var id) || id <= 0) return false;
            ids.Add(id);
        }
        ids = ids.Distinct().ToList();
        return true;
    }

    private static bool TryInts(JsonElement item, string name, out List<int> ids)
    {
        ids = [];
        if (!TryIds(item, name, out var longs) || longs.Any(v => v > int.MaxValue)) return false;
        ids = longs.Select(v => (int)v).ToList();
        return true;
    }

    private static int? PositiveInt(JsonElement item, string name) =>
        item.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var v) && v > 0 ? v : null;

    private static string? Text(JsonElement item, string name, int max) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String
            ? Clean(e.GetString(), max) : null;

    private static string? Clean(string? value, int max)
    {
        if (value is null) return null;
        var text = ManufacturingActivityEvidence.CleanText(value).Trim();
        if (text.Length == 0) return null;
        return text.Length > max ? text[..max] : text;
    }
}
