using System.IO;
using System.Security.Cryptography;
using System.Text;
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
    [property: JsonPropertyName("payload")] PlanRevisionProposalPayload Payload,
    [property: JsonPropertyName("approvalOrigin")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    PlanRevisionApprovalOrigin? ApprovalOrigin = null,
    [property: JsonPropertyName("explicitlyRemovedApprovalGateIds")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? ExplicitlyRemovedApprovalGateIds = null);

/// <summary>
/// Host-owned correlation between a plan revision and the active approval checkpoint whose
/// rejected or unanswered item caused that revision. This is deliberately outside the AI-authored
/// payload so the model cannot invent or redirect the checkpoint being reconciled.
/// </summary>
internal sealed record PlanRevisionApprovalOrigin(
    [property: JsonPropertyName("planId")] string PlanId,
    [property: JsonPropertyName("baseRevision")] string BaseRevision,
    [property: JsonPropertyName("gateId")] string GateId,
    [property: JsonPropertyName("reviewTarget")] string ReviewTarget,
    [property: JsonPropertyName("requestVersion")] int RequestVersion,
    [property: JsonPropertyName("itemIds")] IReadOnlyList<string> ItemIds,
    [property: JsonPropertyName("hadExplicitNo")] bool HadExplicitNo,
    [property: JsonPropertyName("isProofGate")] bool IsProofGate,
    [property: JsonPropertyName("gateOrigins")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<PlanRevisionApprovalGateOrigin>? GateOrigins = null);

/// <summary>
/// The immutable, host-captured approval state for one gate in a correction submission. New
/// origins use this collection; the singular fields on <see cref="PlanRevisionApprovalOrigin"/>
/// remain readable so proposals saved by earlier SquadDash builds continue to recover.
/// </summary>
internal sealed record PlanRevisionApprovalGateOrigin(
    [property: JsonPropertyName("gateId")] string GateId,
    [property: JsonPropertyName("reviewTarget")] string ReviewTarget,
    [property: JsonPropertyName("reviewedTaskIds")] IReadOnlyList<string> ReviewedTaskIds,
    [property: JsonPropertyName("items")] IReadOnlyList<PlanRevisionApprovalItemOrigin> Items);

/// <summary>
/// Item-scoped contract identity. The fingerprint covers only the submitted checklist item, its
/// proof definition when present, and the reviewed task boundary, so an unrelated edit cannot
/// masquerade as reconciliation.
/// </summary>
internal sealed record PlanRevisionApprovalItemOrigin(
    [property: JsonPropertyName("itemId")] string ItemId,
    [property: JsonPropertyName("requirementId")] string RequirementId,
    [property: JsonPropertyName("structuralFingerprint")] string StructuralFingerprint,
    [property: JsonPropertyName("hadExplicitNo")] bool HadExplicitNo,
    [property: JsonPropertyName("isProofItem")] bool IsProofItem,
    [property: JsonPropertyName("fixtureTaskIds")] IReadOnlyList<string> FixtureTaskIds);

internal sealed record PlanRevisionRepairDiagnostic(
    int AttemptNumber,
    string Error,
    int Cycle = 1);

internal sealed record RejectedPlanRevisionRecoveryState(
    PlanRevisionProposalPayload Payload,
    string LastError,
    int RepairAttempts,
    DateTimeOffset RejectedAt,
    IReadOnlyList<PlanRevisionRepairDiagnostic>? Diagnostics = null,
    PlanRevisionApprovalOrigin? ApprovalOrigin = null);

internal static class RejectedPlanRevisionRecoveryCatalog
{
    internal static IReadOnlyList<RejectedPlanRevisionRecoveryState> NormalizeAll(
        IReadOnlyList<RejectedPlanRevisionRecoveryState>? recoveries,
        RejectedPlanRevisionRecoveryState? legacy = null) =>
        (recoveries ?? [])
            .Concat(legacy is null ? [] : [legacy])
            .Where(recovery =>
                recovery.Payload is not null &&
                !string.IsNullOrWhiteSpace(recovery.Payload.PlanId) &&
                !string.IsNullOrWhiteSpace(recovery.Payload.BaseRevision))
            .GroupBy(recovery => recovery.Payload.PlanId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(recovery => recovery.RejectedAt).First())
            .OrderBy(recovery => recovery.RejectedAt)
            .ToArray();

    internal static RejectedPlanRevisionRecoveryState? Find(
        IReadOnlyList<RejectedPlanRevisionRecoveryState>? recoveries,
        string planId,
        RejectedPlanRevisionRecoveryState? legacy = null) =>
        NormalizeAll(recoveries, legacy).FirstOrDefault(recovery =>
            string.Equals(recovery.Payload.PlanId, planId, StringComparison.Ordinal));

    internal static IReadOnlyList<RejectedPlanRevisionRecoveryState> Upsert(
        IReadOnlyList<RejectedPlanRevisionRecoveryState>? recoveries,
        RejectedPlanRevisionRecoveryState recovery) =>
        NormalizeAll(recoveries)
            .Where(existing => !string.Equals(
                existing.Payload.PlanId,
                recovery.Payload.PlanId,
                StringComparison.Ordinal))
            .Append(recovery)
            .OrderBy(existing => existing.RejectedAt)
            .ToArray();

    internal static IReadOnlyList<RejectedPlanRevisionRecoveryState> Remove(
        IReadOnlyList<RejectedPlanRevisionRecoveryState>? recoveries,
        string planId) =>
        NormalizeAll(recoveries)
            .Where(recovery => !string.Equals(
                recovery.Payload.PlanId,
                planId,
                StringComparison.Ordinal))
            .ToArray();
}

internal static class PlanRevisionApprovalOriginPolicy
{
    /// <summary>
    /// Captures an immutable origin whenever submitted items belong to an active approval token.
    /// Non-runtime review items may proceed without one; stale or partially covered active items
    /// are rejected instead of silently bypassing revision reconciliation.
    /// </summary>
    internal static bool TryCaptureSubmittedCorrection(
        Plan plan,
        ApprovalClickToken? token,
        IReadOnlyList<PlanHumanReviewChecklistItem> submittedItems,
        out PlanRevisionApprovalOrigin? origin,
        out string? error)
    {
        origin = null;
        error = null;
        var submittedGateIds = submittedItems
            .Select(item => item.GateId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var knownSubmittedGateIds = plan.ApprovalGates
            .Where(gate => submittedGateIds.Contains(gate.GateId, StringComparer.Ordinal))
            .Select(gate => gate.GateId)
            .ToArray();
        if (knownSubmittedGateIds.Length != submittedGateIds.Length)
        {
            error = "One or more submitted approval checkpoints are no longer present. " +
                    "Refresh the review and try again.";
            return false;
        }
        var activeSubmittedGateIds = plan.ApprovalGates
            .Where(gate => gate.Status == PlanGateStatus.AwaitingApproval &&
                           submittedGateIds.Contains(gate.GateId, StringComparer.Ordinal))
            .Select(gate => gate.GateId)
            .ToArray();
        if (activeSubmittedGateIds.Length == 0)
            return true;

        if (activeSubmittedGateIds.Length != submittedGateIds.Length)
        {
            error = "The submitted review items mix active and inactive approval checkpoints. " +
                    "Refresh the review and submit one current checkpoint set.";
            return false;
        }
        if (token is null || activeSubmittedGateIds.Any(gateId =>
                !token.GateIds.Contains(gateId, StringComparer.Ordinal)))
        {
            error = "The active approval checkpoint changed before the correction was submitted. " +
                    "Refresh it and try again.";
            return false;
        }

        return TryCreateBatch(plan, token, submittedItems, out origin, out error);
    }

    internal static PlanRevisionApprovalOrigin Create(
        Plan plan,
        PlanApprovalGate gate,
        ApprovalClickToken token,
        IReadOnlyList<PlanHumanReviewChecklistItem> items) =>
        CreateBatch(
            plan,
            token,
            items.Where(item => string.Equals(item.GateId, gate.GateId, StringComparison.Ordinal)).ToArray());

    /// <summary>
    /// Captures every submitted approval item across all represented gates. Call this when the
    /// correction is enqueued, not when its AI response returns.
    /// </summary>
    internal static PlanRevisionApprovalOrigin CreateBatch(
        Plan plan,
        ApprovalClickToken token,
        IReadOnlyList<PlanHumanReviewChecklistItem> submittedItems)
    {
        if (!TryCreateBatch(plan, token, submittedItems, out var origin, out var error) || origin is null)
            throw new ArgumentException(error ?? "The approval correction origin was invalid.", nameof(submittedItems));
        return origin;
    }

    internal static bool TryCreateBatch(
        Plan plan,
        ApprovalClickToken token,
        IReadOnlyList<PlanHumanReviewChecklistItem> submittedItems,
        out PlanRevisionApprovalOrigin? origin,
        out string? error)
    {
        origin = null;
        error = null;
        if (!string.Equals(plan.PlanId, token.PlanId, StringComparison.Ordinal) ||
            !string.Equals(plan.Revision, token.PlanRevision, StringComparison.Ordinal))
        {
            error = "The approval token does not identify the supplied plan revision.";
            return false;
        }

        var items = submittedItems
            .Where(item => item is not null)
            .GroupBy(item => (item.GateId, item.ItemId))
            .Select(group => group.First())
            .ToArray();
        if (items.Length == 0)
        {
            error = "At least one submitted approval item is required.";
            return false;
        }
        if (items.Any(item => item.IsChecked))
        {
            error = "A correction origin can contain only unapproved or unanswered items.";
            return false;
        }

        var gateOrigins = new List<PlanRevisionApprovalGateOrigin>();
        foreach (var itemGroup in items.GroupBy(item => item.GateId, StringComparer.Ordinal))
        {
            var gate = plan.ApprovalGates.FirstOrDefault(candidate =>
                string.Equals(candidate.GateId, itemGroup.Key, StringComparison.Ordinal));
            if (gate is null || gate.Status != PlanGateStatus.AwaitingApproval ||
                !token.GateIds.Contains(itemGroup.Key, StringComparer.Ordinal))
            {
                error = $"Approval gate {itemGroup.Key} is not an active gate in the supplied approval token.";
                return false;
            }

            var liveItems = PlanHumanReviewChecklist.Build(plan, [gate])
                .ToDictionary(item => item.ItemId, StringComparer.Ordinal);
            var itemOrigins = new List<PlanRevisionApprovalItemOrigin>();
            foreach (var submitted in itemGroup)
            {
                if (!liveItems.TryGetValue(submitted.ItemId, out var live) ||
                    live.IsChecked ||
                    live.IsExplicitNo != submitted.IsExplicitNo ||
                    !string.Equals(live.ReviewTarget, submitted.ReviewTarget, StringComparison.Ordinal) ||
                    !string.Equals(
                        BuildItemStructuralFingerprint(gate, live),
                        BuildItemStructuralFingerprint(gate, submitted),
                        StringComparison.Ordinal))
                {
                    error = $"Approval item {submitted.ItemId} in gate {gate.GateId} changed before it could be captured.";
                    return false;
                }

                itemOrigins.Add(CreateItemOrigin(gate, live));
            }

            gateOrigins.Add(new PlanRevisionApprovalGateOrigin(
                gate.GateId,
                PlanHumanReviewChecklist.ResolveReviewTarget(plan, gate),
                CanonicalizeTaskIds(gate.AfterTaskIds),
                itemOrigins));
        }

        var firstGate = gateOrigins[0];
        origin = new PlanRevisionApprovalOrigin(
            plan.PlanId,
            plan.Revision,
            firstGate.GateId,
            firstGate.ReviewTarget,
            token.RequestVersion,
            firstGate.Items.Select(item => item.ItemId).ToArray(),
            firstGate.Items.Any(item => item.HadExplicitNo),
            firstGate.Items.Any(item => item.IsProofItem),
            gateOrigins);
        return true;
    }

    /// <summary>
    /// Prevents a correction-origin revision from returning the user to the identical checkpoint.
    /// Removal, a changed decision question/review target, or reopened reviewed work are structural
    /// facts; no natural-language interpretation is performed here.
    /// </summary>
    internal static bool TryValidate(
        Plan current,
        Plan revised,
        IReadOnlySet<string> reopenedTaskIds,
        PlanRevisionApprovalOrigin? origin,
        out string? error,
        int? currentRequestVersion = null)
    {
        error = null;
        if (origin is null)
            return true;

        if (!string.Equals(origin.PlanId, current.PlanId, StringComparison.Ordinal) ||
            !string.Equals(origin.BaseRevision, current.Revision, StringComparison.Ordinal))
        {
            error = $"The approval-correction context targets plan {origin.PlanId} at revision " +
                    $"{origin.BaseRevision}, but the current plan is {current.PlanId} at revision {current.Revision}.";
            return false;
        }
        if (currentRequestVersion.HasValue && currentRequestVersion.Value != origin.RequestVersion)
        {
            error = $"The approval request changed from version {origin.RequestVersion} to " +
                    $"{currentRequestVersion.Value} after this correction began. Create a revision from the " +
                    "refreshed checkpoint instead.";
            return false;
        }

        if (origin.GateOrigins is not null)
        {
            if (origin.GateOrigins.Count == 0)
            {
                error = "The approval-correction context contains an empty gate-origin collection.";
                return false;
            }
            return TryValidateDetailedOrigins(current, revised, reopenedTaskIds, origin.GateOrigins, out error);
        }

        return TryValidateLegacyOrigin(current, revised, reopenedTaskIds, origin, out error);
    }

    private static bool TryValidateDetailedOrigins(
        Plan current,
        Plan revised,
        IReadOnlySet<string> reopenedTaskIds,
        IReadOnlyList<PlanRevisionApprovalGateOrigin> gateOrigins,
        out string? error)
    {
        error = null;
        foreach (var gateOrigin in gateOrigins)
        {
            if (gateOrigin.Items is not { Count: > 0 })
            {
                error = $"The approval-correction context for gate {gateOrigin.GateId} contains no submitted items.";
                return false;
            }

            var sourceGate = current.ApprovalGates.FirstOrDefault(gate =>
                string.Equals(gate.GateId, gateOrigin.GateId, StringComparison.Ordinal));
            if (sourceGate is null || sourceGate.Status != PlanGateStatus.AwaitingApproval)
            {
                error = $"The originating approval gate {gateOrigin.GateId} is no longer awaiting approval. " +
                        "Create a revision from the current checkpoint instead.";
                return false;
            }

            var currentTarget = PlanHumanReviewChecklist.ResolveReviewTarget(current, sourceGate);
            if (!string.Equals(currentTarget, gateOrigin.ReviewTarget, StringComparison.Ordinal))
            {
                error = $"The originating approval gate {gateOrigin.GateId} changed after this correction began. " +
                        "Create a revision from the refreshed checkpoint instead.";
                return false;
            }

            var currentItems = PlanHumanReviewChecklist.Build(current, [sourceGate])
                .ToDictionary(item => item.ItemId, StringComparer.Ordinal);
            foreach (var itemOrigin in gateOrigin.Items)
            {
                if (!currentItems.TryGetValue(itemOrigin.ItemId, out var currentItem) ||
                    currentItem.IsChecked ||
                    currentItem.IsExplicitNo != itemOrigin.HadExplicitNo ||
                    !string.Equals(
                        BuildItemStructuralFingerprint(sourceGate, currentItem),
                        itemOrigin.StructuralFingerprint,
                        StringComparison.Ordinal))
                {
                    error = $"Approval item {itemOrigin.ItemId} in gate {gateOrigin.GateId} changed after this " +
                            "correction began. Create a revision from the refreshed checkpoint instead.";
                    return false;
                }
            }

            var revisedGate = revised.ApprovalGates.FirstOrDefault(gate =>
                string.Equals(gate.GateId, gateOrigin.GateId, StringComparison.Ordinal));
            if (revisedGate is null)
                continue;

            var revisedItems = PlanHumanReviewChecklist.Build(revised, [revisedGate])
                .ToDictionary(item => item.ItemId, StringComparer.Ordinal);
            foreach (var itemOrigin in gateOrigin.Items)
            {
                if (!revisedItems.TryGetValue(itemOrigin.ItemId, out var revisedItem) ||
                    !string.Equals(
                        BuildItemStructuralFingerprint(revisedGate, revisedItem),
                        itemOrigin.StructuralFingerprint,
                        StringComparison.Ordinal))
                    continue;

                var reopenedReviewedWork = (gateOrigin.ReviewedTaskIds ?? []).Any(reopenedTaskIds.Contains);
                var reopenedFixture = (itemOrigin.FixtureTaskIds ?? []).Any(reopenedTaskIds.Contains);
                var workReopenReconciles = !itemOrigin.HadExplicitNo || itemOrigin.IsProofItem;
                if (workReopenReconciles && (reopenedReviewedWork || reopenedFixture))
                    continue;

                var reason = itemOrigin.HadExplicitNo && !itemOrigin.IsProofItem
                    ? $"The rejected decision item {itemOrigin.ItemId} would remain unchanged."
                    : $"Approval item {itemOrigin.ItemId} would retain the same review contract without its exact " +
                      "fixture or reviewed work being reopened.";
                error = BuildReconciliationError(gateOrigin.GateId, reason);
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateLegacyOrigin(
        Plan current,
        Plan revised,
        IReadOnlySet<string> reopenedTaskIds,
        PlanRevisionApprovalOrigin origin,
        out string? error)
    {
        error = null;

        var sourceGate = current.ApprovalGates.FirstOrDefault(gate =>
            string.Equals(gate.GateId, origin.GateId, StringComparison.Ordinal));
        if (sourceGate is null || sourceGate.Status != PlanGateStatus.AwaitingApproval)
        {
            error = $"The originating approval gate {origin.GateId} is no longer awaiting approval. " +
                    "Create a revision from the current checkpoint instead.";
            return false;
        }

        var currentTarget = PlanHumanReviewChecklist.ResolveReviewTarget(current, sourceGate);
        if (!string.Equals(currentTarget, origin.ReviewTarget, StringComparison.Ordinal))
        {
            error = $"The originating approval gate {origin.GateId} changed after this correction began. " +
                    "Create a revision from the refreshed checkpoint instead.";
            return false;
        }

        var revisedGate = revised.ApprovalGates.FirstOrDefault(gate =>
            string.Equals(gate.GateId, origin.GateId, StringComparison.Ordinal));
        if (revisedGate is null)
            return true;

        if (origin.HadExplicitNo && !origin.IsProofGate)
        {
            var decisionChanged = !string.IsNullOrWhiteSpace(sourceGate.Question)
                ? !string.Equals(sourceGate.Question, revisedGate.Question, StringComparison.Ordinal)
                : !string.Equals(sourceGate.Message, revisedGate.Message, StringComparison.Ordinal);
            if (decisionChanged)
                return true;

            error = BuildReconciliationError(
                origin.GateId,
                "The rejected decision question would remain unchanged.");
            return false;
        }

        var revisedTarget = PlanHumanReviewChecklist.ResolveReviewTarget(revised, revisedGate);
        if (!string.Equals(origin.ReviewTarget, revisedTarget, StringComparison.Ordinal) ||
            sourceGate.AfterTaskIds.Any(reopenedTaskIds.Contains))
            return true;

        error = BuildReconciliationError(
            origin.GateId,
            "The approval checkpoint would retain the same review target.");
        return false;
    }

    private static PlanRevisionApprovalItemOrigin CreateItemOrigin(
        PlanApprovalGate gate,
        PlanHumanReviewChecklistItem item)
    {
        var proof = FindProofRequirement(gate, item.RequirementId);
        var fixtureTaskIds = string.IsNullOrWhiteSpace(proof?.FixtureTaskId)
            ? []
            : new[] { proof!.FixtureTaskId!.Trim() };
        return new PlanRevisionApprovalItemOrigin(
            item.ItemId,
            item.RequirementId,
            BuildItemStructuralFingerprint(gate, item),
            item.IsExplicitNo,
            proof is not null,
            fixtureTaskIds);
    }

    private static string BuildItemStructuralFingerprint(
        PlanApprovalGate gate,
        PlanHumanReviewChecklistItem item)
    {
        var proof = FindProofRequirement(gate, item.RequirementId);
        var proofUsesOwnQuestion = !string.IsNullOrWhiteSpace(proof?.Question);
        var proofUsesGateQuestion = proof is not null &&
                                    !proofUsesOwnQuestion &&
                                    gate.ProofRequirements?.Count == 1 &&
                                    !string.IsNullOrWhiteSpace(gate.Question);
        var contract = JsonSerializer.Serialize(new
        {
            Version = 1,
            item.ItemId,
            item.RequirementId,
            item.Text,
            item.Title,
            ReviewedTaskIds = CanonicalizeTaskIds(gate.AfterTaskIds),
            ProofContract = proof is null
                ? null
                : new
                {
                    proof.RequirementId,
                    proof.ProofType,
                    // The exact question/description segment shown to the user is already in
                    // item.Text. Include the description separately only when it is supporting
                    // prose rather than the source that was split into checklist items.
                    SupportingDescription = proofUsesOwnQuestion || proofUsesGateQuestion
                        ? proof.Description
                        : null,
                    proof.AccessMode,
                    proof.VerificationRecipe,
                    proof.FixtureTaskId,
                    proof.FixtureOutputId,
                    proof.Title,
                },
        });
        return "v1:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contract)));
    }

    private static string[] CanonicalizeTaskIds(IEnumerable<string> taskIds) =>
        taskIds
            .Distinct(StringComparer.Ordinal)
            .OrderBy(taskId => taskId, StringComparer.Ordinal)
            .ToArray();

    private static PlanTaskProofRequirement? FindProofRequirement(
        PlanApprovalGate gate,
        string requirementId) =>
        gate.ProofRequirements?.FirstOrDefault(requirement =>
            string.Equals(requirement.RequirementId, requirementId, StringComparison.Ordinal));

    private static string BuildReconciliationError(string gateId, string reason) =>
        $"The revision came from approval gate {gateId}, but it does not reconcile that checkpoint. {reason} " +
        $"Add removeApprovalGate for {gateId} when the corrected plan incorporates the decision, or update " +
        "that gate's question/review contract when another decision or verification is still required. " +
        "Also update every affected plan summary, task, and validation in the same proposal.";
}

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
        When a revision answers or rejects an active approval question, reconcile that exact gate in the same delta. Remove it if the corrected plan incorporates the decision; otherwise update its question or review contract. Never leave the rejected checkpoint unchanged.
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
        PlanRevisionProposalPayload? proposal = null,
        string? planId = null,
        string? baseRevision = null,
        string? failedResponse = null)
    {
        var intent = proposal is null
            ? "Preserve the user's requested plan change."
            : $"Preserve this intended revision: {proposal.Summary}";
        var identity = proposal is null
            ? !string.IsNullOrWhiteSpace(planId) && !string.IsNullOrWhiteSpace(baseRevision)
                ? $"Use planId {planId} and baseRevision {baseRevision}."
                : "Use the exact planId and baseRevision from the original revision request."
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
        var normalizedFailedResponse = ToolTranscriptFormatter
            .StripSystemNotifications(failedResponse)
            .Trim();
        if (normalizedFailedResponse.Length > 12_000)
            normalizedFailedResponse = normalizedFailedResponse[..12_000];
        var failedCandidate = proposal is null && normalizedFailedResponse.Length > 0
            ? $$"""

                Repair this original response (transport notifications were removed):
                --- BEGIN ORIGINAL RESPONSE ---
                {{normalizedFailedResponse}}
                --- END ORIGINAL RESPONSE ---
                """
            : string.Empty;
        return $$"""
            Your PLAN_REVISION_JSON response did not satisfy SquadDash's required schema.

            Validation errors:
            {{validationError}}

            {{intent}}
            {{identity}}
            {{savedCandidate}}
            {{failedCandidate}}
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

    internal PendingPlanRevisionProposal Save(
        PlanRevisionProposalPayload payload,
        PlanRevisionApprovalOrigin? approvalOrigin = null)
    {
        Directory.CreateDirectory(_folder);
        var explicitlyRemovedGateIds =
            PlanRevisionDeltaApplier.GetExplicitlyRemovedApprovalGateIds(payload);
        var proposal = new PendingPlanRevisionProposal(
            "plan-revision-" + Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            payload,
            approvalOrigin,
            explicitlyRemovedGateIds.Count == 0 ? null : explicitlyRemovedGateIds.ToArray());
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
            its accepted execution history remains preserved. Update every affected plan summary, downstream pending task,
            approval gate, and validation when the new contract affects them. If the requested revision answers an active
            approval decision, remove that gate when the decision is incorporated or update its question when another
            decision remains; never leave the rejected question active and unchanged. The response creates a proposal only:
            a human must approve it before SquadDash changes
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
