using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SquadDash;

internal sealed record PlanRevisionProposalPayload(
    [property: JsonPropertyName("planId")] string PlanId,
    [property: JsonPropertyName("baseRevision")] string BaseRevision,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("reopenTaskIds")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? ReopenTaskIds,
    // Retained only so approval proposals created by older SquadDash builds remain recoverable.
    // New model responses must use Operations and never regenerate the complete plan.
    [property: JsonPropertyName("revisedPlan")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DecomposedTaskGroup? RevisedPlan = null,
    [property: JsonPropertyName("operations")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<PlanRevisionOperation>? Operations = null);

internal sealed record PlanRevisionOperation(
    [property: JsonPropertyName("op")] string Op,
    [property: JsonPropertyName("targetId")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? TargetId = null,
    [property: JsonPropertyName("patch")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Patch = null,
    [property: JsonPropertyName("task")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DecomposedSubTask? Task = null,
    [property: JsonPropertyName("approvalGate")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DecomposedGate? ApprovalGate = null,
    [property: JsonPropertyName("validation")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DecomposedValidationNode? Validation = null,
    [property: JsonPropertyName("path")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Path = null,
    [property: JsonPropertyName("oldText")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? OldText = null,
    [property: JsonPropertyName("newText")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? NewText = null,
    [property: JsonPropertyName("targetRef")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? TargetRef = null);

internal sealed record PendingPlanRevisionProposal(
    [property: JsonPropertyName("proposalId")] string ProposalId,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("payload")] PlanRevisionProposalPayload Payload);

internal sealed record PlanRevisionRepairDiagnostic(
    int AttemptNumber,
    string Error,
    int Cycle = 1);

internal sealed record RejectedPlanRevisionRecoveryState(
    PlanRevisionProposalPayload Payload,
    string LastError,
    int RepairAttempts,
    DateTimeOffset RejectedAt,
    IReadOnlyList<PlanRevisionRepairDiagnostic>? Diagnostics = null);

internal sealed record PlanRevisionRecoveryPresentation(
    bool CanRetry,
    string Summary,
    string Explanation,
    string Recommendation,
    string TechnicalDetails);

internal static class PlanRevisionRepairRetryPolicy
{
    internal const int MaxAutomaticAttempts = 2;

    internal static bool CanQueue(int attemptsAlreadyQueued) =>
        attemptsAlreadyQueued >= 0 && attemptsAlreadyQueued < MaxAutomaticAttempts;
}

internal static class PlanRevisionRecoveryPresentationBuilder
{
    internal static PlanRevisionRecoveryPresentation Build(
        Plan? current,
        RejectedPlanRevisionRecoveryState recovery)
    {
        var payload = recovery.Payload;
        var hasPersistedDiagnostics = recovery.Diagnostics is { Count: > 0 };
        var diagnostics = hasPersistedDiagnostics
            ? recovery.Diagnostics!
            : [new PlanRevisionRepairDiagnostic(recovery.RepairAttempts, recovery.LastError)];
        var recordedAutomaticAttempts = hasPersistedDiagnostics
            ? diagnostics.Count(diagnostic => diagnostic.AttemptNumber > 0)
            : recovery.RepairAttempts;
        var recordedCycles = diagnostics.Max(diagnostic => diagnostic.Cycle);
        var attemptDescription = recordedCycles > 1
            ? $"{recordedAutomaticAttempts} recorded automatic repair attempts across {recordedCycles} retry cycles"
            : $"{recovery.RepairAttempts} automatic repair attempts";
        var baseIsCurrent = current is not null &&
                            string.Equals(current.PlanId, payload.PlanId, StringComparison.Ordinal) &&
                            string.Equals(current.Revision, payload.BaseRevision, StringComparison.Ordinal);
        var isCurrent = PlanRevisionRecoveryPolicy.CanRetry(current, payload);
        var changedValidationIds = (payload.Operations ?? [])
            .Where(operation => operation is not null &&
                                string.Equals(operation.Op, "updateValidation", StringComparison.Ordinal))
            .Select(operation => operation!.TargetId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var relatedFailedValidation = current?.Validations?.FirstOrDefault(validation =>
            validation.Status == PlanValidationStatus.Failed &&
            changedValidationIds.Contains(validation.ValidationId));

        var explanation =
            $"SquadDash did not apply this saved proposal after {attemptDescription}. ";
        if (baseIsCurrent)
        {
            explanation += $"Plan {payload.PlanId} remains unchanged at base revision {payload.BaseRevision}.";
        }
        else if (current is not null && string.Equals(current.PlanId, payload.PlanId, StringComparison.Ordinal))
        {
            explanation += $"Plan {payload.PlanId} is now at revision {current.Revision}; the saved proposal targets " +
                           $"base revision {payload.BaseRevision}.";
        }
        else
        {
            explanation += $"The current durable state of plan {payload.PlanId} could not be resolved.";
        }
        if (relatedFailedValidation is not null)
            explanation += $" The earlier validation “{relatedFailedValidation.Title}” remains failed because " +
                           "the revision that changes it was never applied.";

        var recommendation = isCurrent
            ? "Retry the saved proposal. SquadDash will reuse the preserved revision data and run the normal " +
              "validation checks again."
            : baseIsCurrent
                ? "Retry is unavailable while the plan is outside a safe revision boundary. Finish or stop the " +
                  "current transition before retrying."
                : current is null || !string.Equals(current.PlanId, payload.PlanId, StringComparison.Ordinal)
                    ? "Retry is unavailable because the current durable plan state could not be resolved. " +
                      "Restore or reopen the plan before trying again."
                    : "Retry is unavailable because the durable plan no longer matches this proposal's base revision. " +
                      "Review the current plan before creating another revision.";

        var operationSummary = string.Join(
            ", ",
            (payload.Operations ?? []).Select(operation =>
            {
                if (operation is null)
                    return "invalid null operation";
                var target = operation.TargetId ?? operation.TargetRef;
                return string.IsNullOrWhiteSpace(target)
                    ? operation.Op
                    : $"{operation.Op} {target}";
            }));
        var diagnosticSummary = string.Join(
            Environment.NewLine,
            diagnostics.Select(diagnostic =>
                diagnostic.Cycle <= 1 && diagnostic.AttemptNumber <= 0
                    ? $"- Initial response: {diagnostic.Error}"
                    : diagnostic.Cycle <= 1
                        ? $"- Automatic repair {diagnostic.AttemptNumber}: {diagnostic.Error}"
                        : $"- Retry cycle {diagnostic.Cycle}, automatic repair {diagnostic.AttemptNumber}: " +
                          diagnostic.Error));
        var details =
            $"Plan: {payload.PlanId}{Environment.NewLine}" +
            $"Base revision: {payload.BaseRevision}{Environment.NewLine}" +
            $"Saved proposal: {payload.Summary}{Environment.NewLine}" +
            $"Operations preserved: {payload.Operations?.Count ?? 0}{Environment.NewLine}" +
            $"Operations: {(operationSummary.Length == 0 ? "none" : operationSummary)}{Environment.NewLine}" +
            $"Recorded automatic repair attempts: {recordedAutomaticAttempts}{Environment.NewLine}" +
            $"Rejected at: {recovery.RejectedAt.LocalDateTime:g}{Environment.NewLine}" +
            $"Failure history:{Environment.NewLine}{diagnosticSummary}";

        return new PlanRevisionRecoveryPresentation(
            isCurrent,
            payload.Summary,
            explanation,
            recommendation.TrimStart(),
            details);
    }
}

internal static class PlanRevisionRecoveryPolicy
{
    internal static bool CanRetry(Plan? current, PlanRevisionProposalPayload payload) =>
        current is not null &&
        string.Equals(current.PlanId, payload.PlanId, StringComparison.Ordinal) &&
        string.Equals(current.Revision, payload.BaseRevision, StringComparison.Ordinal) &&
        IsSafeRevisionBoundary(current);

    internal static bool IsSafeRevisionBoundary(Plan plan) =>
        plan.Tasks.Any(task => task.Status is not (PlanTaskStatus.Complete or PlanTaskStatus.Superseded)) &&
        plan.LifecycleStatus is PlanLifecycleStatus.AwaitingApproval or
            PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked or PlanLifecycleStatus.Executing;
}

internal static class PlanRevisionRepairCorrelationPolicy
{
    internal static bool MatchesIdentity(
        PlanRevisionProposalPayload expected,
        PlanRevisionProposalPayload candidate) =>
        string.Equals(expected.PlanId, candidate.PlanId, StringComparison.Ordinal) &&
        string.Equals(expected.BaseRevision, candidate.BaseRevision, StringComparison.Ordinal);
}

internal sealed record PlanRevisionProposalParseResult(
    bool IsProtocolResponse,
    bool UsedMarkerlessRepairFallback,
    PlanRevisionProposalPayload? Payload,
    PlanRevisionProposalPayload? DecodedCandidate,
    StructuredJsonBlockExtraction<PlanRevisionProposalPayload>? Extraction,
    string? Error);

internal static class PlanRevisionRepairTranscriptNormalizer
{
    internal static string BuildCanonicalProtocolText(
        StructuredJsonBlockExtraction<PlanRevisionProposalPayload> extraction) =>
        PlanRevisionProposalParser.Marker + Environment.NewLine + extraction.JsonText;
}

internal static class PlanRevisionProposalParser
{
    internal const string Marker = "PLAN_REVISION_JSON:";
    internal const string PatchFieldGuidance = """
        Allowed update patch fields:
        - updatePlan: groupTitle, branch, summary
        - updateTask: title, description, dependsOn, priority, parentTaskId, agentAssignments, parallelEligible, agentRoutingMode, genericAgentReason, outputs, inputs, proofRequirements, amendmentGateId, executionMode, verificationLevel, contractExamples
        - updateApprovalGate: message, afterTaskIds, beforeTaskIds, proofRequirements, question
        - updateValidation: title, description, afterTaskIds, beforeTaskIds, assertions, outputIds, mode, commands, revalidateAtCompletion
        Runtime fields such as status, timestamps, resolution metadata, evidence, commits, and human selections are host-owned. Never include them in an update patch.
        Do not set status to pending to request another approval or validation run. After an approved definition change, SquadDash resets affected gates and validations itself when reevaluation is required.
        """;

    internal static bool TryParse(
        string? text,
        out PlanRevisionProposalPayload? proposal,
        out string? error)
    {
        var result = Parse(text, allowMarkerlessRepairFallback: false);
        proposal = result.Payload;
        error = result.Error;
        return result.Payload is not null;
    }

    internal static PlanRevisionProposalParseResult Parse(
        string? text,
        bool allowMarkerlessRepairFallback)
    {
        var protocolText = ToolTranscriptFormatter.StripSystemNotifications(text);
        var usedMarkerlessFallback = false;
        StructuredJsonBlockExtraction<PlanRevisionProposalPayload>? extraction;
        if (!StructuredJsonBlockParser.TryExtractSingleMarkedProtocolObject<PlanRevisionProposalPayload>(
                protocolText,
                Marker,
                out extraction,
                out var envelopeCount,
                out var parseError) || extraction is null)
        {
            if (envelopeCount > 1)
            {
                return new PlanRevisionProposalParseResult(
                    true,
                    false,
                    null,
                    null,
                    null,
                    $"Return exactly one PLAN_REVISION_JSON object; found {envelopeCount} protocol blocks.");
            }

            if (envelopeCount == 1)
            {
                return new PlanRevisionProposalParseResult(
                    true,
                    false,
                    null,
                    null,
                    null,
                    string.IsNullOrWhiteSpace(parseError)
                        ? "The PLAN_REVISION_JSON object was missing or was not valid JSON."
                        : $"The PLAN_REVISION_JSON object was invalid: {parseError}");
            }

            if (!allowMarkerlessRepairFallback ||
                !StructuredJsonBlockParser.TryExtractSingleObject<PlanRevisionProposalPayload>(
                    protocolText, out extraction) || extraction is null)
            {
                return new PlanRevisionProposalParseResult(false, false, null, null, null, null);
            }

            usedMarkerlessFallback = true;
        }

        var payload = extraction.Payload;
        var decodedCandidate = payload with
        {
            PlanId = payload.PlanId?.Trim() ?? string.Empty,
            BaseRevision = payload.BaseRevision?.Trim() ?? string.Empty,
            Summary = payload.Summary?.Trim() ?? string.Empty,
        };
        var schemaErrors = new List<string>();
        if (string.IsNullOrWhiteSpace(payload.PlanId)) schemaErrors.Add("planId is required.");
        if (string.IsNullOrWhiteSpace(payload.BaseRevision)) schemaErrors.Add("baseRevision is required.");
        if (string.IsNullOrWhiteSpace(payload.Summary)) schemaErrors.Add("summary is required.");
        if (payload.Operations is not { Count: > 0 })
            schemaErrors.Add("operations must contain at least one delta operation. Do not return revisedPlan.");
        else
        {
            foreach (var entry in payload.Operations.Select((operation, index) => (operation, index)))
            {
                if (entry.operation is null)
                {
                    continue;
                }
                if (string.Equals(entry.operation.Op?.Trim(), "addTask", StringComparison.Ordinal) &&
                    entry.operation.Task is not null && string.IsNullOrWhiteSpace(entry.operation.Task.Id))
                    schemaErrors.Add($"operations[{entry.index}].addTask.task.taskId is required. " +
                                     "Use taskId for new tasks; legacy id is accepted only for compatibility.");
            }
            schemaErrors.AddRange(PlanRevisionDeltaApplier.GetOperationSchemaErrors(payload.Operations));
        }
        if (schemaErrors.Count > 0)
        {
            return new PlanRevisionProposalParseResult(
                true,
                usedMarkerlessFallback,
                null,
                decodedCandidate,
                extraction,
                "Plan revision schema errors:" + Environment.NewLine +
                string.Join(Environment.NewLine, schemaErrors.Select(item => "- " + item)));
        }

        var proposal = decodedCandidate with
        {
            ReopenTaskIds = null,
            RevisedPlan = null,
            Operations = payload.Operations!.Select(operation => operation with
            {
                Op = operation.Op?.Trim() ?? string.Empty,
                TargetId = string.IsNullOrWhiteSpace(operation.TargetId) ? null : operation.TargetId.Trim(),
                TargetRef = string.IsNullOrWhiteSpace(operation.TargetRef) ? null : operation.TargetRef.Trim(),
                Path = string.IsNullOrWhiteSpace(operation.Path) ? null : operation.Path.Trim(),
            }).ToArray(),
        };
        return new PlanRevisionProposalParseResult(
            true,
            usedMarkerlessFallback,
            proposal,
            decodedCandidate,
            extraction,
            null);
    }

    internal static string BuildRepairPrompt(
        string validationError,
        PlanRevisionProposalPayload? proposal = null)
    {
        var intent = proposal is null
            ? "Preserve the user's requested plan change."
            : $"Preserve this intended revision: {proposal.Summary}";
        var identity = proposal is null
            ? "Use the exact planId and baseRevision from the original revision request."
            : $"Use planId {proposal.PlanId} and baseRevision {proposal.BaseRevision}.";
        var savedCandidate = proposal is not null
            ? $$"""

                Repair this saved candidate (it may no longer be present in recent conversation context):
                {{Marker}}
                {{JsonSerializer.Serialize(proposal, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                })}}
                """
            : string.Empty;
        return $$"""
            Your PLAN_REVISION_JSON response did not satisfy SquadDash's required schema.

            Validation errors:
            {{validationError}}

            {{intent}}
            {{identity}}
            {{savedCandidate}}
            Correct only the listed validation errors. Preserve every unaffected operation, field, and value from
            the saved or immediately preceding PLAN_REVISION_JSON. Do not introduce new plan changes. If an error requires
            combining duplicate operations, preserve their complete combined intent.
            Return exactly one corrected PLAN_REVISION_JSON block. Its first non-whitespace line must be exactly
            PLAN_REVISION_JSON:. Do not add commentary, return a complete plan, or make source changes.
            The object must contain planId, baseRevision, summary, and a non-empty operations array.
            Use only these delta operations: updatePlan, editPlanText, reopenTask, updateTask,
            editTaskText, addTask, removeTask,
            updateApprovalGate, addApprovalGate, removeApprovalGate, updateValidation, addValidation,
            removeValidation, editApprovalGateText, and editValidationText. Update operations require
            targetId and a patch containing only changed fields. Text-edit operations require a JSON
            pointer path, non-empty oldText that occurs exactly once, and newText; prefer them over
            replacing a long description or assertion array.
            Add operations require the complete task, approvalGate, or validation being added. New tasks must
            use taskId as their identifier; do not emit id. Remove and reopen operations require targetId.
            Keep planId and baseRevision unchanged.

            {{PlanRevisionProposalParser.PatchFieldGuidance}}
            """;
    }
}

internal sealed class PendingPlanRevisionProposalStore(string squadFolderPath)
{
    private readonly string _folder = Path.Combine(squadFolderPath, "plans", "pending-revisions");
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal PendingPlanRevisionProposal Save(PlanRevisionProposalPayload payload)
    {
        Directory.CreateDirectory(_folder);
        var proposal = new PendingPlanRevisionProposal(
            "plan-revision-" + Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            payload);
        JsonFileStorage.AtomicWrite(GetPath(payload.PlanId), proposal, Options);
        return proposal;
    }

    internal void Replace(PendingPlanRevisionProposal proposal)
    {
        Directory.CreateDirectory(_folder);
        JsonFileStorage.AtomicWrite(GetPath(proposal.Payload.PlanId), proposal, Options);
    }

    internal PendingPlanRevisionProposal? Load(string planId)
    {
        var path = GetPath(planId);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<PendingPlanRevisionProposal>(File.ReadAllText(path), Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal IReadOnlyList<PendingPlanRevisionProposal> LoadAll()
    {
        if (!Directory.Exists(_folder)) return [];
        var proposals = new List<PendingPlanRevisionProposal>();
        foreach (var path in Directory.EnumerateFiles(_folder, "*.json"))
        {
            try
            {
                var proposal = JsonSerializer.Deserialize<PendingPlanRevisionProposal>(
                    File.ReadAllText(path), Options);
                if (proposal is not null) proposals.Add(proposal);
            }
            catch (JsonException) { }
        }
        return proposals.OrderBy(proposal => proposal.CreatedAt).ToArray();
    }

    internal void Delete(string planId)
    {
        var path = GetPath(planId);
        if (File.Exists(path)) File.Delete(path);
    }

    private string GetPath(string planId) => Path.Combine(_folder, Sanitize(planId) + ".json");

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        return new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }
}

internal static class PlanRevisionPromptInjection
{
    internal static string Build(string squadFolderPath, bool includeExecutingPlan)
    {
        var eligible = new PlanStore(squadFolderPath).LoadAll()
            .Where(plan => IsEligible(plan, includeExecutingPlan))
            .OrderBy(plan => plan.Timestamps.CreatedAt)
            .ToArray();
        if (eligible.Length == 0) return string.Empty;

        var lines = eligible.Select(plan =>
        {
            var path = $".squad/plans/{plan.PlanId}.json";
            var reopenable = plan.Tasks
                .Where(task => task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Partial or
                    PlanTaskStatus.Failed or PlanTaskStatus.HumanReviewRequired)
                .Select(task => task.TaskId)
                .ToArray();
            return $"- planId={plan.PlanId}; baseRevision={plan.Revision}; status={plan.LifecycleStatus}; " +
                   $"definition={path}; reopenableTaskIds=[{string.Join(", ", reopenable)}]";
        });

        return $$"""
            ## Optional revision of an unfinished plan

            The plan executor is currently at a durable boundary. A plan revision does not require the user to say the literal words "revise the plan"; use this protocol when the request reasonably appears to ask for a change to the specification or graph of one of the unfinished plans below. In that case, do not edit source files in this turn. Read the exact durable plan file, then propose only the requested changes with exactly one `PLAN_REVISION_JSON:` object. Mere overlap with the same repository, files, feature area, or unfinished task is not enough to infer a revision. Direct implementation remains allowed in those areas. If the user says to implement the work now or directly, or says not to make it a plan revision, treat it as ordinary direct work and do not emit `PLAN_REVISION_JSON`. A conversational correction to implementation while the approved task specification remains unchanged is not a plan revision; follow the injected human-review activity protocol instead.

            {{string.Join("\n", lines)}}

            Schema:
            ```json
            {
              "planId": "exact eligible plan ID",
              "baseRevision": "exact current revision",
              "summary": "short user-facing description of the proposed change",
              "operations": [
                { "op": "reopenTask", "targetId": "completed task ID whose specification must change" },
                { "op": "updateTask", "targetId": "task ID", "patch": { "priority": "high" } },
                { "op": "addTask", "task": { "taskId": "PLAN-YYYYMMDD-010", "title": "New step", "description": "Complete task contract", "dependsOn": [], "priority": "high" } },
                { "op": "editTaskText", "targetId": "task ID", "path": "/description", "oldText": "exact existing clause", "newText": "replacement clause" },
                { "op": "editValidationText", "targetId": "validation ID", "path": "/assertions/0", "oldText": "exact existing clause", "newText": "replacement clause" }
              ]
            }
            ```

            Allowed operations are updatePlan, editPlanText, reopenTask, updateTask, editTaskText, addTask,
            removeTask, updateApprovalGate, editApprovalGateText, addApprovalGate, removeApprovalGate,
            updateValidation, editValidationText, addValidation, and removeValidation. Update operations
            require `targetId` and `patch`; include only fields that change. Text-edit operations require a
            JSON Pointer `path`, non-empty `oldText` that occurs exactly once at that path, and `newText`.
            Prefer a text edit for a clause-level correction within a long string or string array instead of
            replacing the complete property. Add operations require one complete `task`,
            `approvalGate`, or `validation`. A new task uses `taskId` as its identifier; do not emit `id`.
            {{PlanRevisionProposalParser.PatchFieldGuidance}}
            Remove and reopen operations require `targetId`. Never return `revisedPlan`
            or copy unaffected definitions. A completed task can change only when preceded by a reopenTask operation;
            its accepted execution history remains preserved. Update downstream pending tasks and validations when the new
            contract affects them. The response creates a proposal only: a human must approve it before SquadDash changes
            the durable plan or resumes execution. If several plans are listed and the user did not identify one
            unambiguously, ask one concise question and do not emit PLAN_REVISION_JSON.
            """;
    }

    private static bool IsEligible(Plan plan, bool includeExecutingPlan) =>
        plan.Tasks.Any(task => task.Status is not (PlanTaskStatus.Complete or PlanTaskStatus.Superseded)) &&
        (plan.LifecycleStatus is PlanLifecycleStatus.AwaitingApproval or
             PlanLifecycleStatus.WaitingForCleanWorktree or
             PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked ||
         includeExecutingPlan && plan.LifecycleStatus == PlanLifecycleStatus.Executing);
}
