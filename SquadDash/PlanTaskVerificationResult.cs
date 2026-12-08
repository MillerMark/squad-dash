using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SquadDash;

internal static class PlanTaskVerificationVerdict
{
    internal const string Accepted = "accepted";
    internal const string ReworkRequired = "rework-required";
    internal const string HumanReviewRequired = "human-review-required";
}

internal static class PlanTaskHumanReviewRecommendedAction
{
    internal const string AcceptStep = "accept-step";
    internal const string ContinueWorking = "continue-working";
    internal const string RevisePlan = "revise-plan";
    internal const string RetryVerification = "retry-verification";

    internal static bool IsValid(string? value) => value is
        AcceptStep or ContinueWorking or RevisePlan or RetryVerification;
}

/// <summary>
/// AI-authored operator guidance for a human-review verdict. The host validates the action token
/// and owns the actual transition; it does not synthesize explanatory prose from technical fields.
/// </summary>
internal sealed record PlanTaskHumanReviewBrief(
    [property: JsonPropertyName("headline")] string Headline,
    [property: JsonPropertyName("situation")] string Situation,
    [property: JsonPropertyName("impact")] string Impact,
    [property: JsonPropertyName("recommendedAction")] string RecommendedAction,
    [property: JsonPropertyName("recommendation")] string Recommendation,
    [property: JsonPropertyName("alternativeGuidance")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AlternativeGuidance = null);

internal enum PlanTaskVerificationNextAction
{
    Accept,
    AutomaticRework,
    HumanReview,
}

internal static class PlanTaskVerificationRecoveryPolicy
{
    internal const int DefaultAutomaticCorrectionLimit = 2;

    internal static PlanTaskVerificationNextAction Resolve(
        string verdict,
        int completedAutomaticReworks,
        int automaticCorrectionLimit = DefaultAutomaticCorrectionLimit) =>
        verdict switch
        {
            PlanTaskVerificationVerdict.Accepted => PlanTaskVerificationNextAction.Accept,
            PlanTaskVerificationVerdict.ReworkRequired when
                completedAutomaticReworks < Math.Max(0, automaticCorrectionLimit) =>
                PlanTaskVerificationNextAction.AutomaticRework,
            _ => PlanTaskVerificationNextAction.HumanReview,
        };

    internal static int CountCompletedAutomaticReworks(PlanTask task)
    {
        var latestRecoveryBoundary = task.ProvenanceChain?.Entries
            .Where(entry =>
                entry.RecordedAt.HasValue &&
                string.Equals(
                    entry.RecoveryKind,
                    PlanTaskHumanReviewRecommendedAction.ContinueWorking,
                    StringComparison.Ordinal))
            .Max(entry => entry.RecordedAt);
        return task.VerificationHistory?.Count(report =>
            (!latestRecoveryBoundary.HasValue || report.CompletedAt > latestRecoveryBoundary.Value) &&
            string.Equals(
                report.Verdict,
                PlanTaskVerificationVerdict.ReworkRequired,
                StringComparison.Ordinal) &&
            // New reports explicitly distinguish a correction that was scheduled from the
            // terminal review that exhausted the budget. Legacy reports predate this field;
            // inside the current recovery boundary each prior rework report necessarily led
            // to the next automatic correction.
            report.AutomaticCorrectionScheduled is not false) ?? 0;
    }

    internal static string BuildAutomaticCorrectionStartedMessage(
        string taskTitle,
        int correctionNumber,
        int correctionLimit,
        string instructions) =>
        $"Verification found missing or overstated work in \"{taskTitle}\". " +
        $"SquadDash is starting automatic correction {correctionNumber} of " +
        $"{Math.Max(0, correctionLimit)}.\n\n{instructions}";

    /// <summary>
    /// Resolves host continuation from the authoritative task state written by the plan state
    /// machine. Presentation code must use this after a verdict is persisted; recalculating from
    /// a workspace-local retry counter can disagree with durable verification history after a
    /// restart or recovery.
    /// </summary>
    internal static PlanTaskVerificationNextAction ResolvePersisted(PlanTask task)
    {
        var report = task.VerificationHistory?.LastOrDefault()
            ?? throw new InvalidOperationException(
                $"Task '{task.TaskId}' has no persisted verification report.");

        return (task.Status, report.Verdict) switch
        {
            (PlanTaskStatus.Executing, PlanTaskVerificationVerdict.Accepted) =>
                PlanTaskVerificationNextAction.Accept,
            (PlanTaskStatus.Reworking, PlanTaskVerificationVerdict.ReworkRequired) =>
                PlanTaskVerificationNextAction.AutomaticRework,
            (PlanTaskStatus.HumanReviewRequired, _) =>
                PlanTaskVerificationNextAction.HumanReview,
            _ => throw new InvalidOperationException(
                $"Task '{task.TaskId}' has incompatible persisted verification state " +
                $"status='{task.Status}', verdict='{report.Verdict}'."),
        };
    }
}

/// <summary>
/// Builds the user-visible, non-blocking acceptance notice. State-transition code remains outside
/// presentation hosts; the host only renders this resolved text and continues the accepted plan.
/// </summary>
internal static class PlanTaskVerificationAcceptancePresentation
{
    internal static string Build(string taskTitle, PlanTaskVerificationResult result)
    {
        var message = $"Work verified · \"{taskTitle}\". {result.Summary}";
        var observations = (result.OutOfScopeObservations ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (observations.Length == 0) return message;

        var label = observations.Length == 1
            ? "Non-blocking follow-up note"
            : $"Non-blocking follow-up notes ({observations.Length})";
        return message + Environment.NewLine + Environment.NewLine +
               label + ":" + Environment.NewLine +
               string.Join(Environment.NewLine, observations.Select(item => "- " + item)) +
               Environment.NewLine +
               "The plan will continue. These notes remain in the final plan summary for follow-up.";
    }
}

internal static class PlanTaskVerificationFindingIdentity
{
    internal static IReadOnlyList<PlanTaskVerificationFinding> Normalize(
        IReadOnlyList<PlanTaskVerificationFinding>? findings)
    {
        var normalized = new List<PlanTaskVerificationFinding>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var finding in findings ?? [])
        {
            if (finding is null) continue;
            var claim = finding.Claim?.Trim() ?? string.Empty;
            var preferred = NormalizeProvidedId(finding.FindingId);
            var id = preferred ?? BuildFallbackId(claim);
            if (!used.Add(id))
            {
                var suffix = BuildHash(claim)[..8];
                id = $"{id}-{suffix}";
                var duplicate = 2;
                while (!used.Add(id)) id = $"{preferred ?? BuildFallbackId(claim)}-{suffix}-{duplicate++}";
            }

            normalized.Add(finding with
            {
                FindingId = id,
                Claim = claim,
                Evidence = finding.Evidence?.Trim() ?? string.Empty,
            });
        }

        return normalized;
    }

    internal static string Resolve(PlanTaskVerificationFinding finding) =>
        NormalizeProvidedId(finding.FindingId) ?? BuildFallbackId(finding.Claim);

    private static string? NormalizeProvidedId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var builder = new StringBuilder();
        var pendingSeparator = false;
        foreach (var character in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                if (pendingSeparator && builder.Length > 0) builder.Append('-');
                builder.Append(character);
                pendingSeparator = false;
            }
            else
            {
                pendingSeparator = true;
            }
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private static string BuildFallbackId(string? claim) => $"finding-{BuildHash(claim)[..12]}";

    private static string BuildHash(string? claim)
    {
        var canonical = string.Join(' ', (claim ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))
            .ToLowerInvariant();
    }
}

internal enum PlanTaskVerificationRetryKind
{
    MissingResultRecovery,
    EnvelopeRepair,
}

internal sealed record PlanTaskVerificationResponseAssessment(
    PlanTaskVerificationResult? Result,
    string? Error,
    PlanTaskVerificationRetryKind RetryKind,
    bool DiscardRawResponseBeforeRetry = false);

internal static class PlanTaskVerificationRetryPolicy
{
    internal const string UnavailableResultMarker = "PLAN_TASK_VERIFICATION_RESULT_UNAVAILABLE";

    internal static PlanTaskVerificationRetryKind Resolve(string? priorRawResponse)
    {
        if (string.IsNullOrWhiteSpace(priorRawResponse))
            return PlanTaskVerificationRetryKind.MissingResultRecovery;

        return IsUnavailableResult(priorRawResponse)
            ? PlanTaskVerificationRetryKind.MissingResultRecovery
            : PlanTaskVerificationRetryKind.EnvelopeRepair;
    }

    internal static PlanTaskVerificationRetryKind Resolve(
        string? persistedRuntimeRepairKind,
        string? priorRawResponse)
    {
        var normalizedKind = PlanTaskVerificationRepairState.NormalizeKind(
            persistedRuntimeRepairKind);
        return normalizedKind switch
        {
            PlanRuntimeRepairKind.VerificationEnvelope =>
                PlanTaskVerificationRetryKind.EnvelopeRepair,
            PlanRuntimeRepairKind.VerificationNoResult =>
                PlanTaskVerificationRetryKind.MissingResultRecovery,
            _ => Resolve(priorRawResponse),
        };
    }

    internal static bool IsUnavailableResult(string? rawResponse)
    {
        if (string.IsNullOrWhiteSpace(rawResponse))
            return false;

        var normalized = ToolTranscriptFormatter
            .StripSystemNotifications(rawResponse)
            .Trim();
        return string.Equals(normalized, UnavailableResultMarker, StringComparison.Ordinal);
    }
}

internal static class PlanTaskVerificationRepairState
{
    internal static ActiveLoopExecutionState Record(
        ActiveLoopExecutionState state,
        PlanRuntimeRecoveryState? recovery,
        PlanTaskVerificationRetryKind retryKind)
    {
        var (repairCount, repairKind) = retryKind switch
        {
            PlanTaskVerificationRetryKind.EnvelopeRepair => (
                recovery?.VerificationEnvelopeRepairRequests ?? 1,
                PlanRuntimeRepairKind.VerificationEnvelope),
            PlanTaskVerificationRetryKind.MissingResultRecovery => (
                recovery?.VerificationResultRecoveryRequests ?? 1,
                PlanRuntimeRepairKind.VerificationNoResult),
            _ => throw new ArgumentOutOfRangeException(nameof(retryKind)),
        };
        return state with
        {
            VerificationEnvelopeRepairCount = Math.Max(1, repairCount),
            VerificationRepairKind = repairKind,
        };
    }

    internal static ActiveLoopExecutionState Clear(ActiveLoopExecutionState state) =>
        state with
        {
            VerificationEnvelopeRepairCount = 0,
            VerificationRepairKind = null,
        };

    internal static PlanTaskVerificationRetryKind? Resolve(
        ActiveLoopExecutionState state,
        string? priorRawResponse) =>
        state.VerificationEnvelopeRepairCount > 0
            ? PlanTaskVerificationRetryPolicy.Resolve(
                state.VerificationRepairKind,
                priorRawResponse)
            : null;

    internal static string? NormalizeKind(string? repairKind) =>
        repairKind switch
        {
            PlanRuntimeRepairKind.VerificationEnvelope =>
                PlanRuntimeRepairKind.VerificationEnvelope,
            PlanRuntimeRepairKind.VerificationNoResult =>
                PlanRuntimeRepairKind.VerificationNoResult,
            _ => null,
        };
}

internal static class PlanTaskVerificationResponsePolicy
{
    internal static PlanTaskVerificationResponseAssessment Assess(
        PlanTaskVerificationResult? result,
        string? rawResponse,
        string expectedPlanId,
        string expectedTaskId,
        string expectedRevision,
        string? expectedCommit,
        string? parseError)
    {
        if (result is null)
        {
            var unavailable = PlanTaskVerificationRetryPolicy.IsUnavailableResult(rawResponse);
            return new PlanTaskVerificationResponseAssessment(
                null,
                unavailable
                    ? "No exact matching completed verification verdict was available."
                    : parseError,
                PlanTaskVerificationRetryPolicy.Resolve(rawResponse),
                DiscardRawResponseBeforeRetry: unavailable);
        }

        var scopeMatches =
            string.Equals(result.PlanId, expectedPlanId, StringComparison.Ordinal) &&
            string.Equals(result.TaskId, expectedTaskId, StringComparison.Ordinal) &&
            string.Equals(result.Revision, expectedRevision, StringComparison.Ordinal);
        var commitMatches =
            !string.IsNullOrWhiteSpace(expectedCommit) &&
            RecoveryCommitValidator.CommitIdentifiersMatch(result.EvaluatedCommit, expectedCommit);
        if (!commitMatches)
        {
            return new PlanTaskVerificationResponseAssessment(
                null,
                "The verification response did not match the active evaluated snapshot. " +
                "SquadDash will not relabel an earlier-candidate verdict as current.",
                PlanTaskVerificationRetryKind.MissingResultRecovery,
                DiscardRawResponseBeforeRetry: true);
        }
        if (!scopeMatches)
        {
            return new PlanTaskVerificationResponseAssessment(
                null,
                "The verification response matched the current candidate commit, but its plan, task, or revision " +
                "identity was incorrect.",
                PlanTaskVerificationRetryKind.EnvelopeRepair);
        }

        return new PlanTaskVerificationResponseAssessment(
            result,
            null,
            PlanTaskVerificationRetryPolicy.Resolve(rawResponse));
    }
}

internal sealed record PlanTaskVerificationResult(
    [property: JsonPropertyName("planId")] string PlanId,
    [property: JsonPropertyName("taskId")] string TaskId,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("evaluatedCommit")] string EvaluatedCommit,
    [property: JsonPropertyName("verdict")] string Verdict,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("claimFindings")] IReadOnlyList<PlanTaskVerificationFinding> ClaimFindings,
    [property: JsonPropertyName("missingOrOverstatedWork")]
    [property: JsonConverter(typeof(VerificationNarrativeListJsonConverter))]
    IReadOnlyList<string> MissingOrOverstatedWork,
    [property: JsonPropertyName("testAssessment")] string TestAssessment,
    [property: JsonPropertyName("reworkInstructions")]
    [property: JsonConverter(typeof(VerificationNarrativeListJsonConverter))]
    IReadOnlyList<string> ReworkInstructions,
    [property: JsonPropertyName("humanReview")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    PlanTaskHumanReviewBrief? HumanReview = null,
    [property: JsonPropertyName("outOfScopeObservations")]
    [property: JsonConverter(typeof(VerificationNarrativeListJsonConverter))]
    IReadOnlyList<string>? OutOfScopeObservations = null);

internal sealed class VerificationNarrativeListJsonConverter : JsonConverter<IReadOnlyList<string>>
{
    public override IReadOnlyList<string> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return [];

        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected an array of strings or structured finding objects.");

        var items = new List<string>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            var normalized = element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Object => FormatObject(element),
                JsonValueKind.Null => null,
                _ => throw new JsonException(
                    "Expected each array item to be a string or structured finding object."),
            };

            if (!string.IsNullOrWhiteSpace(normalized))
                items.Add(normalized.Trim());
        }

        return items;
    }

    public override void Write(
        Utf8JsonWriter writer,
        IReadOnlyList<string> value,
        JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value ?? [])
            writer.WriteStringValue(item);
        writer.WriteEndArray();
    }

    private static string FormatObject(JsonElement element)
    {
        string? priority = null;
        string? subject = null;
        var details = new List<string>();

        foreach (var property in element.EnumerateObject())
        {
            var value = FormatValue(property.Value);
            if (string.IsNullOrWhiteSpace(value))
                continue;

            if (string.Equals(property.Name, "priority", StringComparison.OrdinalIgnoreCase))
            {
                priority = value;
                continue;
            }

            if (subject is null && IsSubjectProperty(property.Name))
            {
                subject = value;
                continue;
            }

            details.Add($"{ToDisplayLabel(property.Name)}: {value}");
        }

        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(priority))
            builder.Append('[').Append(priority!.Trim().ToLowerInvariant()).Append("] ");
        if (!string.IsNullOrWhiteSpace(subject))
            builder.Append(subject!.Trim());
        if (details.Count > 0)
        {
            if (builder.Length > 0)
                builder.Append(": ");
            builder.AppendJoin("; ", details);
        }

        return builder.Length > 0 ? builder.ToString() : element.GetRawText();
    }

    private static string? FormatValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray()
            .Select(FormatValue)
            .Where(item => !string.IsNullOrWhiteSpace(item))),
        JsonValueKind.Null => null,
        _ => value.GetRawText(),
    };

    private static string ToDisplayLabel(string propertyName) => propertyName switch
    {
        "issue" => "Issue",
        "details" => "Details",
        "observation" => "Observation",
        "evidence" => "Evidence",
        "reason" => "Reason",
        "locations" => "Locations",
        _ => propertyName,
    };

    private static bool IsSubjectProperty(string propertyName) =>
        string.Equals(propertyName, "task", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(propertyName, "requirement", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(propertyName, "claim", StringComparison.OrdinalIgnoreCase);
}

internal static class PlanTaskVerificationResultParser
{
    internal const string Marker = "PLAN_TASK_VERIFICATION_JSON:";
    internal const string LegacyMarker = "PLAN_TASK_SCRUTINY_JSON:";
    private static readonly JsonSerializerOptions ParseOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    internal static bool TryParse(string? text, out PlanTaskVerificationResult? result, out string? error)
    {
        result = null;
        error = null;
        var extracted = StructuredJsonBlockParser.TryExtractObject<JsonElement>(
            text, Marker, out var extraction) ||
            StructuredJsonBlockParser.TryExtractObject<JsonElement>(
                text, LegacyMarker, out extraction) ||
            StructuredJsonBlockParser.TryExtractSingleObject<JsonElement>(text, out extraction);
        if (!extracted || extraction is null)
        {
            error = $"The response did not contain a valid {Marker} payload.";
            return false;
        }

        PlanTaskVerificationResult? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<PlanTaskVerificationResult>(
                extraction.JsonText,
                ParseOptions);
        }
        catch (JsonException exception)
        {
            var path = string.IsNullOrWhiteSpace(exception.Path)
                ? string.Empty
                : $" at {exception.Path}";
            error = $"The {Marker} payload could not be deserialized{path}: {exception.Message}";
            return false;
        }

        if (parsed is null)
        {
            error = $"The {Marker} payload deserialized to null.";
            return false;
        }

        // Normalize representation-only model variations at the protocol boundary. The verdict
        // consistency checks below still reject missing decision-critical evidence.
        parsed = parsed with
        {
            PlanId = PlanProtocolIdentity.Normalize(parsed.PlanId),
            TaskId = PlanProtocolIdentity.Normalize(parsed.TaskId),
            Revision = PlanProtocolIdentity.Normalize(parsed.Revision),
            EvaluatedCommit = PlanProtocolIdentity.Normalize(parsed.EvaluatedCommit),
            Verdict = parsed.Verdict?.Trim().ToLowerInvariant() ?? string.Empty,
            Summary = parsed.Summary?.Trim() ?? string.Empty,
            TestAssessment = parsed.TestAssessment?.Trim() ?? string.Empty,
            ClaimFindings = PlanTaskVerificationFindingIdentity.Normalize(parsed.ClaimFindings)
                .Select(finding => finding with
                {
                    Disposition = NormalizeDisposition(finding.Disposition),
                })
                .ToArray(),
            MissingOrOverstatedWork = (parsed.MissingOrOverstatedWork ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim())
                .ToArray(),
            ReworkInstructions = (parsed.ReworkInstructions ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim())
                .ToArray(),
            OutOfScopeObservations = parsed.OutOfScopeObservations is null
                ? null
                : parsed.OutOfScopeObservations
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
            HumanReview = parsed.HumanReview is null
                ? null
                : parsed.HumanReview with
                {
                    Headline = parsed.HumanReview.Headline?.Trim() ?? string.Empty,
                    Situation = parsed.HumanReview.Situation?.Trim() ?? string.Empty,
                    Impact = parsed.HumanReview.Impact?.Trim() ?? string.Empty,
                    RecommendedAction = parsed.HumanReview.RecommendedAction?.Trim().ToLowerInvariant() ?? string.Empty,
                    Recommendation = parsed.HumanReview.Recommendation?.Trim() ?? string.Empty,
                    AlternativeGuidance = string.IsNullOrWhiteSpace(parsed.HumanReview.AlternativeGuidance)
                        ? null
                        : parsed.HumanReview.AlternativeGuidance.Trim(),
                },
        };

        if (string.IsNullOrWhiteSpace(parsed.PlanId) || string.IsNullOrWhiteSpace(parsed.TaskId) ||
            string.IsNullOrWhiteSpace(parsed.Revision) || string.IsNullOrWhiteSpace(parsed.EvaluatedCommit) ||
            string.IsNullOrWhiteSpace(parsed.Summary) || string.IsNullOrWhiteSpace(parsed.TestAssessment))
        {
            error = "The verification result omitted its scope, evaluated commit, summary, or test assessment.";
            return false;
        }

        if (parsed.Verdict is not (PlanTaskVerificationVerdict.Accepted or
                                   PlanTaskVerificationVerdict.ReworkRequired or
                                   PlanTaskVerificationVerdict.HumanReviewRequired))
        {
            error = "The verification verdict must be accepted, rework-required, or human-review-required.";
            return false;
        }

        // A contradictory verdict is still a complete, useful verification result. Preserve all
        // findings and normalize toward the safest actionable decision instead of spending another
        // model call asking for representation-only repair. A separate unclear observation does not
        // invalidate definite, bounded corrections: perform those corrections first and preserve the
        // unclear finding for the later verification/approval boundary.
        var hasClassifiedFinding = parsed.ClaimFindings.Count > 0;
        var hasDefiniteFinding = parsed.ClaimFindings.Any(finding =>
            finding.Disposition is "missing" or "overstated") ||
            (!hasClassifiedFinding && parsed.MissingOrOverstatedWork.Count > 0);
        var hasUnclearFinding = parsed.ClaimFindings.Any(finding =>
            finding.Disposition == "unclear");
        if (parsed.Verdict == PlanTaskVerificationVerdict.Accepted &&
            (hasDefiniteFinding || hasUnclearFinding))
        {
            parsed = parsed with
            {
                Verdict = hasDefiniteFinding && parsed.ReworkInstructions.Count > 0
                    ? PlanTaskVerificationVerdict.ReworkRequired
                    : PlanTaskVerificationVerdict.HumanReviewRequired,
            };
        }

        if (parsed.Verdict == PlanTaskVerificationVerdict.ReworkRequired &&
            (parsed.ReworkInstructions.Count == 0 || !hasDefiniteFinding))
        {
            parsed = parsed with { Verdict = PlanTaskVerificationVerdict.HumanReviewRequired };
        }

        if (parsed.Verdict == PlanTaskVerificationVerdict.HumanReviewRequired &&
            (parsed.HumanReview is null ||
             string.IsNullOrWhiteSpace(parsed.HumanReview.Headline) ||
             string.IsNullOrWhiteSpace(parsed.HumanReview.Situation) ||
             string.IsNullOrWhiteSpace(parsed.HumanReview.Impact) ||
             string.IsNullOrWhiteSpace(parsed.HumanReview.Recommendation) ||
             !PlanTaskHumanReviewRecommendedAction.IsValid(parsed.HumanReview.RecommendedAction)))
        {
            error = "A human-review-required result must include a complete humanReview brief with a valid recommendedAction.";
            return false;
        }

        result = parsed;
        return true;
    }

    private static string NormalizeDisposition(string? disposition)
    {
        var normalized = disposition?.Trim().ToLowerInvariant();
        return normalized is "supported" or "missing" or "overstated" or "unclear"
            ? normalized
            : "unclear";
    }
}
