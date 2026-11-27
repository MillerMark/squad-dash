namespace SquadDash;

internal enum PlanRevisionRepairFailureDisposition
{
    QueueRepair,
    Exhausted,
}

internal sealed record PlanRevisionRepairFailureTransition(
    PlanRevisionRepairFailureDisposition Disposition,
    bool StartedNewCycle,
    int AttemptNumber,
    PlanRevisionProposalPayload? Proposal,
    PlanRevisionApprovalOrigin? ApprovalOrigin,
    IReadOnlyList<PlanRevisionRepairDiagnostic> Diagnostics);

internal enum PlanRevisionRepairTerminalAction
{
    None,
    PreserveRejectedRecovery,
    RestoreApproval,
}

internal sealed record PlanRevisionRepairFailureEffects(
    PlanRevisionRepairTerminalAction TerminalAction,
    string? RetireRejectedRecoveryPlanIdAfterWorkflowPersisted,
    PlanRevisionReviewContextRelease? ReviewContextRelease);

internal sealed record PlanRevisionReviewContextRelease(
    string QueueItemId,
    string PlanId,
    string? GateId,
    bool RestoreCard);

/// <summary>
/// Serializable state for one bounded repair session. The snapshot is persisted beside the
/// queue item that owns it so a process restart cannot reset the attempt limit or lose the
/// host-captured approval origin.
/// </summary>
internal sealed record PlanRevisionRepairSessionSnapshot(
    int AttemptCount,
    int Cycle,
    PlanRevisionProposalPayload? Proposal,
    PlanRevisionApprovalOrigin? ApprovalOrigin,
    IReadOnlyList<PlanRevisionRepairDiagnostic> Diagnostics,
    bool IsRepairPending)
{
    internal static PlanRevisionRepairSessionSnapshot Initial(
        PlanRevisionApprovalOrigin? approvalOrigin = null) =>
        new(0, 1, null, approvalOrigin, [], IsRepairPending: false);
}

/// <summary>
/// Durable ownership record for an accepted-plan revision prompt. Queue identity is part of the
/// trust boundary: only the exact restored or currently dispatched item may reuse the saved
/// approval origin and repair state.
/// </summary>
internal sealed record PendingPlanRevisionWorkflowState(
    string QueueItemId,
    string SourceTag,
    string PlanId,
    string BaseRevision,
    PlanRevisionRepairSessionSnapshot RepairSession,
    DateTimeOffset UpdatedAt,
    string? ReviewGateId = null,
    string? ReviewTaskId = null,
    bool IsDirectReviewSubmission = false)
{
    internal static PendingPlanRevisionWorkflowState? Normalize(
        PendingPlanRevisionWorkflowState? state)
    {
        if (state is null ||
            string.IsNullOrWhiteSpace(state.QueueItemId) ||
            string.IsNullOrWhiteSpace(state.SourceTag) ||
            string.IsNullOrWhiteSpace(state.PlanId) ||
            string.IsNullOrWhiteSpace(state.BaseRevision))
            return null;

        var planId = state.PlanId.Trim();
        var baseRevision = state.BaseRevision.Trim();
        var session = NormalizeSession(state.RepairSession, planId, baseRevision);
        if (session is null)
            return null;

        return state with
        {
            QueueItemId = state.QueueItemId.Trim(),
            SourceTag = state.SourceTag.Trim(),
            PlanId = planId,
            BaseRevision = baseRevision,
            RepairSession = session,
            UpdatedAt = state.UpdatedAt.ToUniversalTime(),
            ReviewGateId = NormalizeValue(state.ReviewGateId),
            ReviewTaskId = NormalizeValue(state.ReviewTaskId),
        };
    }

    internal static bool MatchesDispatch(
        PendingPlanRevisionWorkflowState? state,
        string? queueItemId,
        string? sourceTag) =>
        state is not null &&
        string.Equals(state.QueueItemId, queueItemId, StringComparison.Ordinal) &&
        string.Equals(state.SourceTag, sourceTag, StringComparison.Ordinal);

    internal static bool MatchesQueueItem(
        PendingPlanRevisionWorkflowState? state,
        string? queueItemId) =>
        state is not null &&
        string.Equals(state.QueueItemId, queueItemId, StringComparison.Ordinal);

    internal static IReadOnlyList<PendingPlanRevisionWorkflowState> NormalizeAll(
        IReadOnlyList<PendingPlanRevisionWorkflowState>? states) =>
        (states ?? [])
            .Select(Normalize)
            .Where(state => state is not null)
            .Select(state => state!)
            .GroupBy(state => state.QueueItemId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(state => state.UpdatedAt).First())
            .OrderBy(state => state.UpdatedAt)
            .ToArray();

    internal static PendingPlanRevisionWorkflowState? FindForDispatch(
        IReadOnlyList<PendingPlanRevisionWorkflowState>? states,
        string? queueItemId,
        string? sourceTag) =>
        NormalizeAll(states).FirstOrDefault(state =>
            MatchesDispatch(state, queueItemId, sourceTag));

    internal static PendingPlanRevisionWorkflowState? FindForQueueItem(
        IReadOnlyList<PendingPlanRevisionWorkflowState>? states,
        string? queueItemId) =>
        NormalizeAll(states).FirstOrDefault(state => MatchesQueueItem(state, queueItemId));

    internal static IReadOnlyList<PendingPlanRevisionWorkflowState> Upsert(
        IReadOnlyList<PendingPlanRevisionWorkflowState>? states,
        PendingPlanRevisionWorkflowState workflow,
        string? supersededQueueItemId = null) =>
        NormalizeAll(states)
            .Where(state =>
                !string.Equals(state.QueueItemId, workflow.QueueItemId, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(supersededQueueItemId) ||
                 !string.Equals(state.QueueItemId, supersededQueueItemId, StringComparison.Ordinal)))
            .Append(workflow)
            .OrderBy(state => state.UpdatedAt)
            .ToArray();

    internal static IReadOnlyList<PendingPlanRevisionWorkflowState> Remove(
        IReadOnlyList<PendingPlanRevisionWorkflowState>? states,
        string queueItemId) =>
        NormalizeAll(states)
            .Where(state => !string.Equals(state.QueueItemId, queueItemId, StringComparison.Ordinal))
            .ToArray();

    internal static bool ContainsPlan(
        IReadOnlyList<PendingPlanRevisionWorkflowState>? states,
        string planId) =>
        NormalizeAll(states).Any(state =>
            string.Equals(state.PlanId, planId, StringComparison.Ordinal));

    internal bool MatchesPayload(PlanRevisionProposalPayload payload) =>
        string.Equals(PlanId, payload.PlanId, StringComparison.Ordinal) &&
        string.Equals(BaseRevision, payload.BaseRevision, StringComparison.Ordinal);

    internal static PendingPlanRevisionWorkflowState Create(
        string queueItemId,
        string sourceTag,
        string planId,
        string baseRevision,
        PlanRevisionRepairSessionSnapshot repairSession,
        PendingPlanRevisionWorkflowState? prior = null,
        string? reviewGateId = null,
        string? reviewTaskId = null,
        bool isDirectReviewSubmission = false)
    {
        var candidate = new PendingPlanRevisionWorkflowState(
            queueItemId,
            sourceTag,
            planId,
            baseRevision,
            repairSession,
            DateTimeOffset.UtcNow,
            reviewGateId ?? prior?.ReviewGateId,
            reviewTaskId ?? prior?.ReviewTaskId,
            isDirectReviewSubmission || prior?.IsDirectReviewSubmission == true);
        return Normalize(candidate) ??
               throw new InvalidOperationException("The plan-revision workflow identity is invalid.");
    }

    internal static bool TryResolveIdentity(
        PlanRevisionRepairSessionSnapshot snapshot,
        PendingPlanRevisionWorkflowState? prior,
        out string planId,
        out string baseRevision)
    {
        var identities = new (string? PlanId, string? BaseRevision)[]
        {
            (snapshot.Proposal?.PlanId, snapshot.Proposal?.BaseRevision),
            (snapshot.ApprovalOrigin?.PlanId, snapshot.ApprovalOrigin?.BaseRevision),
            (prior?.PlanId, prior?.BaseRevision),
        };
        var resolved = identities
            .Where(identity =>
                !string.IsNullOrWhiteSpace(identity.PlanId) &&
                !string.IsNullOrWhiteSpace(identity.BaseRevision))
            .Select(identity => (identity.PlanId!.Trim(), identity.BaseRevision!.Trim()))
            .Distinct()
            .ToArray();
        if (resolved.Length != 1)
        {
            planId = string.Empty;
            baseRevision = string.Empty;
            return false;
        }

        (planId, baseRevision) = resolved[0];
        return true;
    }

    private static PlanRevisionRepairSessionSnapshot? NormalizeSession(
        PlanRevisionRepairSessionSnapshot? snapshot,
        string planId,
        string baseRevision)
    {
        if (snapshot is null)
            return null;
        if (snapshot.Proposal is { } proposal &&
            (!string.Equals(proposal.PlanId, planId, StringComparison.Ordinal) ||
             !string.Equals(proposal.BaseRevision, baseRevision, StringComparison.Ordinal)))
            return null;
        if (snapshot.ApprovalOrigin is { } origin &&
            (!string.Equals(origin.PlanId, planId, StringComparison.Ordinal) ||
             !string.Equals(origin.BaseRevision, baseRevision, StringComparison.Ordinal)))
            return null;

        var diagnostics = (snapshot.Diagnostics ?? [])
            .Where(diagnostic => !string.IsNullOrWhiteSpace(diagnostic.Error))
            .Select(diagnostic => diagnostic with
            {
                Error = diagnostic.Error.Trim(),
                AttemptNumber = Math.Max(0, diagnostic.AttemptNumber),
                Cycle = Math.Max(1, diagnostic.Cycle),
            })
            .ToArray();
        return snapshot with
        {
            AttemptCount = Math.Clamp(
                snapshot.AttemptCount,
                0,
                PlanRevisionRepairRetryPolicy.MaxAutomaticAttempts),
            Cycle = Math.Max(1, snapshot.Cycle),
            Diagnostics = diagnostics,
        };
    }

    private static string? NormalizeValue(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

internal enum PlanRevisionWorkflowRestoreDisposition
{
    None,
    DiscardInvalid,
    RestoreActive,
    AbandonPreservingRecovery,
    AbandonAndRestoreApproval,
}

internal sealed record PlanRevisionWorkflowRestoreResolution(
    PlanRevisionWorkflowRestoreDisposition Disposition,
    PendingPlanRevisionWorkflowState? Workflow);

/// <summary>
/// Owns plan-revision workflow state decisions independently of the WPF host. The window supplies
/// queue and persistence facts, then performs only the storage and presentation effects returned
/// by this coordinator.
/// </summary>
internal sealed class PlanRevisionWorkflowCoordinator
{
    internal const string DraftSourceTag = "plan-revision-draft";
    internal const string RepairSourceTag = "plan-revision-repair";
    internal const string ReviewCorrectionSourceTag = "plan-review-correction-draft";

    private readonly PlanRevisionRepairSession _repairSession = new();

    internal bool IsRepairPending => _repairSession.IsRepairPending;
    internal PlanRevisionProposalPayload? ExpectedRepairProposal =>
        _repairSession.ExpectedRepairProposal;

    internal PendingPlanRevisionWorkflowState? ResolveForDispatch(
        IReadOnlyList<PendingPlanRevisionWorkflowState>? persisted,
        string? queueItemId,
        string? sourceTag)
    {
        var workflow = PendingPlanRevisionWorkflowState.FindForDispatch(
            persisted,
            queueItemId,
            sourceTag);
        if (workflow is not null)
        {
            _repairSession.Restore(workflow.RepairSession);
            return workflow;
        }

        if (_repairSession.IsRepairPending)
            _repairSession.Reset();
        return null;
    }

    internal PlanRevisionRepairFailureTransition RecordFailure(
        string error,
        PlanRevisionProposalPayload? proposal,
        PlanRevisionApprovalOrigin? approvalOrigin = null,
        bool preserveRecovery = false,
        bool recordDiagnostic = true) =>
        _repairSession.RecordFailure(
            error,
            proposal,
            approvalOrigin,
            preserveRecovery,
            recordDiagnostic);

    internal static PlanRevisionRepairFailureEffects ResolveFailureEffects(
        PlanRevisionRepairFailureTransition transition,
        PendingPlanRevisionWorkflowState? priorWorkflow)
    {
        if (transition.Disposition == PlanRevisionRepairFailureDisposition.Exhausted)
        {
            var terminalAction = transition.Proposal is not null
                ? PlanRevisionRepairTerminalAction.PreserveRejectedRecovery
                : priorWorkflow is not null
                    ? PlanRevisionRepairTerminalAction.RestoreApproval
                    : PlanRevisionRepairTerminalAction.None;
            return new PlanRevisionRepairFailureEffects(
                terminalAction,
                null,
                priorWorkflow is null
                    ? null
                    : new PlanRevisionReviewContextRelease(
                        priorWorkflow.QueueItemId,
                        priorWorkflow.PlanId,
                        priorWorkflow.ReviewGateId,
                        RestoreCard: terminalAction == PlanRevisionRepairTerminalAction.RestoreApproval));
        }

        var planId = priorWorkflow?.PlanId ?? transition.Proposal?.PlanId;
        return new PlanRevisionRepairFailureEffects(
            PlanRevisionRepairTerminalAction.None,
            transition.StartedNewCycle && !string.IsNullOrWhiteSpace(planId)
                ? planId
                : null,
            null);
    }

    internal static PlanRevisionReviewContextRelease? ResolveCorrelatedReviewContextRelease(
        PlanRevisionRepairFailureEffects effects,
        PendingPlanReviewCorrectionContext? reviewContext) =>
        reviewContext is not null &&
        effects.ReviewContextRelease is { } release &&
        string.Equals(reviewContext.QueueItemId, release.QueueItemId, StringComparison.Ordinal) &&
        string.Equals(reviewContext.PlanId, release.PlanId, StringComparison.Ordinal) &&
        (string.IsNullOrWhiteSpace(release.GateId) ||
         string.Equals(reviewContext.GateId, release.GateId, StringComparison.Ordinal))
            ? string.IsNullOrWhiteSpace(release.GateId)
                ? release with { GateId = reviewContext.GateId }
                : release
            : null;

    internal static bool ShouldClearCorrelatedGateResponse(
        PlanRevisionReviewContextRelease release,
        (string PlanId, string GateId)? gateResponse) =>
        gateResponse is { } response &&
        string.Equals(response.PlanId, release.PlanId, StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(release.GateId) &&
        string.Equals(response.GateId, release.GateId, StringComparison.Ordinal);

    internal PendingPlanRevisionWorkflowState? BindRepairQueueItem(
        string queueItemId,
        PendingPlanRevisionWorkflowState? prior)
    {
        var snapshot = _repairSession.Capture();
        if (!PendingPlanRevisionWorkflowState.TryResolveIdentity(
                snapshot,
                prior,
                out var planId,
                out var baseRevision))
            return null;

        return PendingPlanRevisionWorkflowState.Create(
            queueItemId,
            RepairSourceTag,
            planId,
            baseRevision,
            snapshot,
            prior);
    }

    internal bool TryResolveRepairIdentity(
        PendingPlanRevisionWorkflowState? prior,
        out string planId,
        out string baseRevision) =>
        PendingPlanRevisionWorkflowState.TryResolveIdentity(
            _repairSession.Capture(),
            prior,
            out planId,
            out baseRevision);

    internal PendingPlanRevisionWorkflowState CreateInitial(
        string queueItemId,
        string sourceTag,
        string planId,
        string baseRevision,
        PlanRevisionApprovalOrigin? approvalOrigin = null,
        string? reviewGateId = null,
        string? reviewTaskId = null,
        bool isDirectReviewSubmission = false) =>
        PendingPlanRevisionWorkflowState.Create(
            queueItemId,
            sourceTag,
            planId,
            baseRevision,
            PlanRevisionRepairSessionSnapshot.Initial(approvalOrigin),
            reviewGateId: reviewGateId,
            reviewTaskId: reviewTaskId,
            isDirectReviewSubmission: isDirectReviewSubmission);

    internal IReadOnlyList<PlanRevisionWorkflowRestoreResolution> ResolveRestored(
        IReadOnlyList<PendingPlanRevisionWorkflowState>? persisted,
        IReadOnlyCollection<(string QueueItemId, string? SourceTag)> queueItems,
        IReadOnlySet<string> pendingProposalPlanIds,
        IReadOnlyList<RejectedPlanRevisionRecoveryState>? rejectedRecoveries)
    {
        var normalized = PendingPlanRevisionWorkflowState.NormalizeAll(persisted);
        var results = new List<PlanRevisionWorkflowRestoreResolution>();
        if (normalized.Count != (persisted?.Count ?? 0))
        {
            results.Add(new PlanRevisionWorkflowRestoreResolution(
                PlanRevisionWorkflowRestoreDisposition.DiscardInvalid,
                null));
        }
        if (normalized.Count == 0)
        {
            _repairSession.Reset();
            if (results.Count == 0)
            {
                results.Add(new PlanRevisionWorkflowRestoreResolution(
                    PlanRevisionWorkflowRestoreDisposition.None,
                    null));
            }
            return results;
        }

        foreach (var workflow in normalized)
        {
            var hasMatchingQueueItem = queueItems.Any(item =>
                PendingPlanRevisionWorkflowState.MatchesDispatch(
                    workflow,
                    item.QueueItemId,
                    item.SourceTag));
            if (hasMatchingQueueItem)
            {
                results.Add(new PlanRevisionWorkflowRestoreResolution(
                    PlanRevisionWorkflowRestoreDisposition.RestoreActive,
                    workflow));
                continue;
            }

            var hasMatchingRejectedRecovery = RejectedPlanRevisionRecoveryCatalog
                .NormalizeAll(rejectedRecoveries)
                .Any(recovery =>
                    string.Equals(recovery.Payload.PlanId, workflow.PlanId, StringComparison.Ordinal) &&
                    string.Equals(
                        recovery.Payload.BaseRevision,
                        workflow.BaseRevision,
                        StringComparison.Ordinal));
            results.Add(new PlanRevisionWorkflowRestoreResolution(
                pendingProposalPlanIds.Contains(workflow.PlanId) || hasMatchingRejectedRecovery
                    ? PlanRevisionWorkflowRestoreDisposition.AbandonPreservingRecovery
                    : PlanRevisionWorkflowRestoreDisposition.AbandonAndRestoreApproval,
                workflow));
        }
        return results;
    }

    internal PendingPlanRevisionWorkflowState? ResolveCancellation(
        IReadOnlyList<PendingPlanRevisionWorkflowState>? persisted,
        string queueItemId) =>
        PendingPlanRevisionWorkflowState.FindForQueueItem(persisted, queueItemId);

    internal void ContinueFromRejectedRecovery(
        IReadOnlyList<PlanRevisionRepairDiagnostic> priorDiagnostics,
        PlanRevisionApprovalOrigin? approvalOrigin) =>
        _repairSession.ContinueFromRejectedRecovery(priorDiagnostics, approvalOrigin);

    internal void Reset() => _repairSession.Reset();

    internal static IReadOnlySet<string> ResolveSuppressedApprovalPlanIds(
        IEnumerable<PendingPlanRevisionProposal> pendingProposals,
        IReadOnlyList<Plan> currentPlans,
        IReadOnlyList<PendingPlanRevisionWorkflowState>? persistedWorkflows,
        IEnumerable<RejectedPlanRevisionRecoveryState>? rejectedRecoveries = null)
    {
        var plansById = currentPlans.ToDictionary(plan => plan.PlanId, StringComparer.Ordinal);
        var planIds = pendingProposals
            .Where(proposal => proposal.Payload is { } payload &&
                !string.IsNullOrWhiteSpace(payload.PlanId) &&
                plansById.TryGetValue(payload.PlanId, out var current) &&
                PendingPlanRevisionEligibility.IsEligible(current, proposal))
            .Select(proposal => proposal.Payload.PlanId)
            .Where(planId => !string.IsNullOrWhiteSpace(planId))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var workflow in PendingPlanRevisionWorkflowState.NormalizeAll(persistedWorkflows))
            planIds.Add(workflow.PlanId);
        foreach (var recovery in rejectedRecoveries ?? [])
        {
            if (!string.IsNullOrWhiteSpace(recovery.Payload.PlanId))
                planIds.Add(recovery.Payload.PlanId);
        }
        return planIds;
    }
}

/// <summary>
/// Owns the host-side state for one plan-revision repair workflow. UI code reports failures and
/// renders the returned transition; it does not manage retry counters, candidate retention, or
/// approval-origin correlation itself.
/// </summary>
internal sealed class PlanRevisionRepairSession
{
    private readonly List<PlanRevisionRepairDiagnostic> _diagnostics = [];
    private int _attemptCount;
    private int _cycle = 1;
    private PlanRevisionProposalPayload? _proposal;
    private PlanRevisionApprovalOrigin? _approvalOrigin;

    internal bool IsRepairPending { get; private set; }

    internal PlanRevisionProposalPayload? ExpectedRepairProposal =>
        IsRepairPending ? _proposal : null;

    internal PlanRevisionApprovalOrigin? ApprovalOrigin => _approvalOrigin;

    internal PlanRevisionRepairSessionSnapshot Capture() =>
        new(
            _attemptCount,
            _cycle,
            _proposal,
            _approvalOrigin,
            _diagnostics.ToArray(),
            IsRepairPending);

    internal void Restore(PlanRevisionRepairSessionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _attemptCount = Math.Clamp(
            snapshot.AttemptCount,
            0,
            PlanRevisionRepairRetryPolicy.MaxAutomaticAttempts);
        _cycle = Math.Max(1, snapshot.Cycle);
        _proposal = snapshot.Proposal;
        _approvalOrigin = snapshot.ApprovalOrigin;
        _diagnostics.Clear();
        _diagnostics.AddRange(snapshot.Diagnostics ?? []);
        IsRepairPending = snapshot.IsRepairPending;
    }

    internal PlanRevisionRepairFailureTransition RecordFailure(
        string error,
        PlanRevisionProposalPayload? proposal,
        PlanRevisionApprovalOrigin? approvalOrigin = null,
        bool preserveRecovery = false,
        bool recordDiagnostic = true)
    {
        var startedNewCycle = _attemptCount == 0 && !preserveRecovery;
        if (startedNewCycle)
        {
            _diagnostics.Clear();
            _cycle = 1;
        }

        if (recordDiagnostic)
        {
            _diagnostics.Add(new PlanRevisionRepairDiagnostic(
                _attemptCount,
                error,
                _cycle));
        }

        if (proposal is not null)
            _proposal = proposal;
        if (approvalOrigin is not null)
            _approvalOrigin = approvalOrigin;

        if (!PlanRevisionRepairRetryPolicy.CanQueue(_attemptCount))
        {
            var exhausted = new PlanRevisionRepairFailureTransition(
                PlanRevisionRepairFailureDisposition.Exhausted,
                startedNewCycle,
                _attemptCount,
                _proposal,
                _approvalOrigin,
                _diagnostics.ToArray());
            Reset();
            return exhausted;
        }

        _attemptCount++;
        IsRepairPending = true;
        return new PlanRevisionRepairFailureTransition(
            PlanRevisionRepairFailureDisposition.QueueRepair,
            startedNewCycle,
            _attemptCount,
            _proposal,
            _approvalOrigin,
            _diagnostics.ToArray());
    }

    internal void ContinueFromRejectedRecovery(
        IReadOnlyList<PlanRevisionRepairDiagnostic> priorDiagnostics,
        PlanRevisionApprovalOrigin? approvalOrigin)
    {
        Reset();
        _diagnostics.AddRange(priorDiagnostics);
        _cycle = priorDiagnostics.Count == 0
            ? 1
            : priorDiagnostics.Max(diagnostic => diagnostic.Cycle) + 1;
        _approvalOrigin = approvalOrigin;
    }

    internal void PreserveApprovalOrigin(PlanRevisionApprovalOrigin? approvalOrigin)
    {
        if (approvalOrigin is not null)
            _approvalOrigin = approvalOrigin;
    }

    internal void Reset()
    {
        IsRepairPending = false;
        _attemptCount = 0;
        _cycle = 1;
        _proposal = null;
        _approvalOrigin = null;
        _diagnostics.Clear();
    }
}
