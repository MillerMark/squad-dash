namespace SquadDash;

public partial class MainWindow
{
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
            }));

    /// <summary>
    /// Composes WPF operations into the plan engine's host boundary. Durable effect routing and
    /// continuation decisions live in <see cref="PlanExecutionHostAdapter"/>, not MainWindow.
    /// </summary>
    private PlanExecutionHostAdapter CreatePlanExecutionHostAdapter()
    {
        var wpfHost = new PlanExecutionWpfHost(new PlanExecutionWpfHostPorts(
            () => _currentWorkspace?.SquadFolderPath,
            () => _conversationManager.ConversationState.ActiveLoopExecution,
            execution => _conversationManager.UpdateActiveLoopExecutionState(execution),
            message => ScheduleDecomposeSystemEntry(message),
            (planId, iteration, revision) => StartDecomposeLoopAsync(
                planId,
                resumeFromIteration: iteration,
                expectedRevision: revision),
            planId => _planStore?.Load(planId)));

        return new PlanExecutionHostAdapter(new PlanExecutionHostPorts(
            RunWorkspacePreflightHostAsync,
            BeginPlanExecutionHostAsync,
            RestorePlanApprovalSurfaceHostAsync,
            PresentWorkspaceBlockHostAsync,
            RetryPlanProviderSendHostAsync,
            StopPlanRuntimeExecutionHostAsync,
            PublishVerificationTerminalHostAsync,
            PublishGenericPlanRuntimeTerminalDiagnosticsHostAsync,
            RetractQueuedPlanTurnsHostAsync,
            PrepareAutomatedReviewCandidateHostAsync,
            BeginAutomatedReviewHostAsync,
            PrepareAcceptedReviewCandidateHostAsync,
            CommitAcceptedReviewHostAsync,
            RequestVerificationResultRepairHostAsync,
            wpfHost.BeginRecoveredVerificationReworkAsync,
            ContinueAfterHumanAcceptedStepHostAsync,
            ContinueAfterAutomatedReviewAcceptedStepHostAsync,
            () => _conversationManager.ConversationState.ActiveLoopExecution));
    }
}
