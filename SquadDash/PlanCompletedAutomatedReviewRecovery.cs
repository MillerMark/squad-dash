namespace SquadDash;

internal sealed record PlanCompletedAutomatedReviewRecoverySources(
    IReadOnlyList<PlanTurnResultCandidate> TurnResults,
    IReadOnlyList<PlanDelegatedVerificationReportCandidate> DelegatedReports,
    IReadOnlyList<PlanVerificationRelayQueueItem> RelayItems);

/// <summary>Snapshots the desktop transcript stores into protocol-only recovery candidates.</summary>
internal static class PlanCompletedAutomatedReviewRecoverySourceCapture
{
    internal static PlanCompletedAutomatedReviewRecoverySources Capture(
        TranscriptThreadState coordinatorThread,
        IEnumerable<TranscriptThreadState> agentThreads,
        IEnumerable<PromptQueueItem> promptQueueItems)
    {
        var savedTurnResults = coordinatorThread.SavedTurns
            .OrderBy(turn => turn.StartedAt)
            .SelectMany(turn => turn.Tools)
            .Select(tool => new PlanTurnResultCandidate(
                tool.ToolCallId ?? string.Empty,
                tool.Descriptor.ToolName,
                tool.OutputText,
                tool.IsCompleted,
                tool.Success));
        var currentTurnResults = (coordinatorThread.CurrentTurn?.ToolEntries ?? [])
            .Select(tool => new PlanTurnResultCandidate(
                tool.ToolCallId,
                tool.Descriptor.ToolName,
                tool.OutputText,
                tool.IsCompleted,
                tool.Success));
        var turnResults = savedTurnResults
            .Concat(currentTurnResults)
            .ToArray();
        var delegatedReports = agentThreads.SelectMany(thread =>
                thread.SavedTurns
                    .Select(turn => turn.ResponseText)
                    .Append(thread.LatestResponse)
                    .Append(thread.LastCoordinatorAnnouncedResponse)
                    .Where(report => !string.IsNullOrWhiteSpace(report))
                    .Distinct(StringComparer.Ordinal)
                    .Select(report => new PlanDelegatedVerificationReportCandidate(
                        thread.ThreadId,
                        thread.PlanId,
                        thread.PlanWorkItemKind,
                        thread.PlanWorkItemId,
                        report,
                        thread.RequestedAgentHandle,
                        thread.AgentDisplayName ?? thread.AgentName,
                        thread.RosterIdentityVerified)))
            .ToArray();
        var relayItems = promptQueueItems.Select(item => new PlanVerificationRelayQueueItem(
                item.Id,
                item.IsSystemInjected,
                item.Text))
            .ToArray();
        return new PlanCompletedAutomatedReviewRecoverySources(
            turnResults,
            delegatedReports,
            relayItems);
    }
}

/// <summary>
/// Finds an already-completed independent-review verdict using exact durable correlation. It never
/// asks AI to reinterpret output: the plan, task, revision, and candidate commit must all match.
/// </summary>
internal static class PlanCompletedAutomatedReviewRecovery
{
    internal static bool TryRecover(
        Plan plan,
        string taskId,
        PlanCompletedAutomatedReviewRecoverySources sources,
        out RecoveredPlanVerificationResult? recovered)
    {
        recovered = null;
        if (!PlanRuntimeVerificationPolicy.TryGetRecoverableResultCandidate(
                plan,
                taskId,
                out _,
                out var candidateCommit,
                out _) ||
            string.IsNullOrWhiteSpace(candidateCommit))
            return false;

        return PlanTurnResultResolver.TryRecoverVerificationFromAgentReports(
                   sources.DelegatedReports,
                   plan.PlanId,
                   taskId,
                   plan.Revision,
                   candidateCommit,
                   out recovered) ||
               PlanTurnResultResolver.TryRecoverVerification(
                   sources.TurnResults,
                   plan.PlanId,
                   taskId,
                   plan.Revision,
                   candidateCommit,
                   out recovered) ||
               PlanVerificationRelayQueuePolicy.TryRecoverVerification(
                   sources.RelayItems,
                   plan.PlanId,
                   taskId,
                   plan.Revision,
                   candidateCommit,
                   out recovered);
    }
}

/// <summary>
/// Owns the host side of the bounded saved-verdict recovery effect. A confirmed match re-enters
/// the state machine through its existing strict recovery command; a confirmed miss re-enters
/// through an explicit unavailable event, which is the only path that publishes the stop card.
/// </summary>
internal sealed class PlanCompletedAutomatedReviewRecoveryHost(
    Func<PlanCompletedAutomatedReviewRecoverySources> captureSources,
    Func<PlanRuntimeInput, Task<PlanRuntimeDecision>> applyRuntimeInput,
    Func<int>? getAutomaticCorrectionLimit = null)
{
    internal bool TryRecover(
        Plan plan,
        string taskId,
        out RecoveredPlanVerificationResult? recovered) =>
        PlanCompletedAutomatedReviewRecovery.TryRecover(
            plan,
            taskId,
            captureSources(),
            out recovered);

    internal async Task<PlanRuntimeDecision> RecoverAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        var taskId = effect.Context?.TaskId
            ?? throw new InvalidOperationException(
                "The completed-review recovery effect lost its task identity.");
        var repairKind = effect.Context?.RepairKind
            ?? throw new InvalidOperationException(
                "The completed-review recovery effect lost its repair kind.");
        var message = effect.Context?.Message
            ?? "The automated-review result could not be read after bounded repair attempts.";

        RecoveredPlanVerificationResult? recovered = null;
        try
        {
            if (TryRecover(plan, taskId, out recovered) && recovered is not null)
            {
                var decision = await applyRuntimeInput(new RecoverAutomatedReviewResultCommand(
                    CommandId: $"recover-completed-automated-review:{effect.EffectId}",
                    OperationId: effect.OperationId,
                    PlanId: plan.PlanId,
                    ExpectedRevision: plan.Revision,
                    OccurredAt: DateTimeOffset.UtcNow,
                    TaskId: taskId,
                    ResultText: recovered.RawText,
                    ReviewerAgentHandle: recovered.ReviewerAgentHandle,
                    ReviewerDisplayName: recovered.ReviewerDisplayName,
                    ReviewerIdentityVerified: recovered.ReviewerIdentityVerified,
                    AutomaticCorrectionLimit: getAutomaticCorrectionLimit?.Invoke() ??
                        PlanTaskVerificationRecoveryPolicy.DefaultAutomaticCorrectionLimit));
                if (decision.Applied || decision.IsDuplicate)
                {
                    SquadDashTrace.Write(
                        "PlanRuntime",
                        $"Recovered completed automated review plan={plan.PlanId} task={taskId} source={recovered.ToolCallId}.");
                    return decision;
                }

                SquadDashTrace.Write(
                    "PlanRuntime",
                    $"Exact completed-review candidate was rejected plan={plan.PlanId} task={taskId}: {decision.RejectionReason}");
            }
        }
        catch (Exception ex)
        {
            // Inspection is a best-effort, read-only recovery path. Its own transport/state failure
            // must fall back to the existing preserved-work card rather than create a new abrupt stop.
            SquadDashTrace.Write(
                "PlanRuntime",
                $"Completed-review recovery inspection failed plan={plan.PlanId} task={taskId}: {ex.Message}");
        }

        return await applyRuntimeInput(new CompletedAutomatedReviewRecoveryUnavailableEvent(
            CommandId: $"completed-automated-review-unavailable:{effect.EffectId}",
            OperationId: effect.OperationId,
            PlanId: plan.PlanId,
            ExpectedRevision: plan.Revision,
            OccurredAt: DateTimeOffset.UtcNow,
            TaskId: taskId,
            RepairKind: repairKind,
            Message: message));
    }
}
