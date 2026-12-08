namespace SquadDash;

public partial class MainWindow
{
    private PlanExecutionWpfHost? _planExecutionWpfHost;
    private PlanCompletedAutomatedReviewRecoveryHost? _completedAutomatedReviewRecoveryHost;
    private PlanRecoveryBaselineResolver? _planRecoveryBaselineResolver;

    private PlanProviderResponseCaptureHost CreatePlanProviderResponseCaptureHost() =>
        new(new PlanProviderResponseCapturePorts(
            () => _conversationManager.ConversationState.ActiveLoopExecution,
            execution => _conversationManager.UpdateActiveLoopExecutionState(execution),
            () =>
            {
                var item = _pec.CurrentDispatchedItem;
                return new PlanProviderDispatchContext(
                    item is not null,
                    item?.IsSystemInjected == true,
                    item?.SourceTag);
            },
            () => _activeDecomposeGroupId,
            () => _CodeHealthGroupRunner?.CurrentStepId,
            () => _CodeHealthGroupRunner?.CurrentRevision,
            ValidateDeliveredPlanInboxOpenPaths,
            () => new PlanTaskVerificationResponseCaptureState(
                _capturedTaskVerificationRawResponse,
                _capturedTaskVerificationResult,
                _capturedTaskVerificationResultError),
            snapshot =>
            {
                _capturedPlanInboxOpenPathError = snapshot.InboxOpenPathError;
                _capturedTaskVerificationRawResponse = snapshot.VerificationRawResponse;
                _capturedTaskVerificationResult = snapshot.VerificationResult;
                _capturedTaskVerificationResultError = snapshot.VerificationError;
                _capturedValidationResult = snapshot.ValidationResult;
                _capturedValidationResultError = snapshot.ValidationError;
                _capturedDecomposeStepResult = snapshot.StepResult;
                _capturedDecomposeStepResultError = snapshot.StepResultError;
                _capturedDecomposeStepResultViolations = snapshot.StepResultViolations;
            },
            _ => RemoveObsoletePlanResultRepairQueueItems("repair-result-captured")));

    private int RemoveObsoletePlanResultRepairQueueItems(string reason)
    {
        var execution = _conversationManager.ConversationState.ActiveLoopExecution;
        var obsoleteIds = PlanRepairReplayPolicy.FindObsoleteRepairQueueItemIds(
            execution,
            _promptQueue.Items);
        foreach (var id in obsoleteIds)
        {
            _promptQueue.Remove(id);
            _followUpAttachments.Remove(id);
        }

        if (obsoleteIds.Count > 0)
        {
            SquadDashTrace.Write(
                "PlanRepair",
                $"Removed {obsoleteIds.Count} obsolete result repair queue item(s) " +
                $"plan={execution?.DecomposeGroupId ?? "(none)"} reason={reason}.");
            SyncQueuePanel();
        }

        return obsoleteIds.Count;
    }

    /// <summary>
    /// Composes WPF operations into the plan engine's host boundary. Durable effect routing and
    /// continuation decisions live in <see cref="PlanExecutionHostAdapter"/>, not MainWindow.
    /// </summary>
    private PlanExecutionHostAdapter CreatePlanExecutionHostAdapter()
    {
        var wpfHost = GetPlanExecutionWpfHost();

        return new PlanExecutionHostAdapter(new PlanExecutionHostPorts(
            RunWorkspacePreflightHostAsync,
            BeginPlanExecutionHostAsync,
            RestorePlanApprovalSurfaceHostAsync,
            EnterWorkspaceBlockHoldHostAsync,
            PresentWorkspaceBlockHostAsync,
            RetryPlanProviderSendHostAsync,
            GetCompletedAutomatedReviewRecoveryHost().RecoverAsync,
            StopPlanRuntimeExecutionHostAsync,
            PublishVerificationTerminalHostAsync,
            PublishGenericPlanRuntimeTerminalDiagnosticsHostAsync,
            RetractQueuedPlanTurnsHostAsync,
            PrepareAutomatedReviewCandidateHostAsync,
            BeginAutomatedReviewHostAsync,
            PrepareAcceptedReviewCandidateHostAsync,
            CommitAcceptedReviewHostAsync,
            RequestVerificationResultRepairHostAsync,
            wpfHost.RetractRecoveredVerificationRelayAsync,
            wpfHost.BeginRecoveredVerificationReworkAsync,
            ContinueAfterHumanAcceptedStepHostAsync,
            ContinueAfterAutomatedReviewAcceptedStepHostAsync,
            () => _conversationManager.ConversationState.ActiveLoopExecution));
    }

    private PlanCompletedAutomatedReviewRecoveryHost GetCompletedAutomatedReviewRecoveryHost() =>
        _completedAutomatedReviewRecoveryHost ??= new PlanCompletedAutomatedReviewRecoveryHost(
            () => PlanCompletedAutomatedReviewRecoverySourceCapture.Capture(
                CoordinatorThread,
                _agentThreadRegistry.ThreadOrder,
                _promptQueue.Items),
            input => _planRuntimeCoordinator?.HandleAsync(input)
                ?? throw new InvalidOperationException("The authoritative plan runtime is unavailable."),
            () => _settingsSnapshot.PlanAutomaticCorrectionRetries);

    private PlanRecoveryBaselineResolver GetPlanRecoveryBaselineResolver() =>
        _planRecoveryBaselineResolver ??= new PlanRecoveryBaselineResolver(RunGitAsync);

    private Task EnterWorkspaceBlockHoldHostAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        SuppressLoopResume("waiting-for-clean-worktree");
        _loopController.RequestRecoveryHold();
        return Task.CompletedTask;
    }

    private PlanExecutionWpfHost GetPlanExecutionWpfHost() =>
        _planExecutionWpfHost ??= new PlanExecutionWpfHost(new PlanExecutionWpfHostPorts(
            () => _currentWorkspace?.SquadFolderPath,
            () => _conversationManager.ConversationState.ActiveLoopExecution,
            execution => _conversationManager.UpdateActiveLoopExecutionState(execution),
            message => ScheduleDecomposeSystemEntry(message),
            RemoveRecoveredVerificationRelayPrompts,
            (planId, iteration, revision) => StartDecomposeLoopAsync(
                planId,
                resumeFromIteration: iteration,
                expectedRevision: revision,
                confirmFirstPromptDispatch: true),
            planId => _planStore?.Load(planId),
            () => _promptQueue.Items.Select(item => new PlanVerificationRelayQueueItem(
                item.Id,
                item.IsSystemInjected,
                item.Text)).ToArray(),
            (tag, planId) => _promptQueue.RemoveByTagAndPlanScope(tag, planId),
            id => _promptQueue.Remove(id),
            SyncQueuePanel));

    private void RemoveRecoveredVerificationRelayPrompts(
        string planId,
        string taskId,
        string revision,
        string evaluatedCommit)
    {
        var obsoleteIds = PlanVerificationRelayQueuePolicy.FindObsoleteRelayIds(
            _promptQueue.Items.Select(item => new PlanVerificationRelayQueueItem(
                item.Id,
                item.IsSystemInjected,
                item.Text)),
            planId,
            taskId,
            revision,
            evaluatedCommit);
        foreach (var id in obsoleteIds)
            _promptQueue.Remove(id);
    }

}
