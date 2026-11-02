namespace SquadDash;

public partial class MainWindow
{
    /// <summary>
    /// Composes WPF operations into the plan engine's host boundary. Durable effect routing and
    /// continuation decisions live in <see cref="PlanExecutionHostAdapter"/>, not MainWindow.
    /// </summary>
    private PlanExecutionHostAdapter CreatePlanExecutionHostAdapter() =>
        new(new PlanExecutionHostPorts(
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
            BeginRecoveredVerificationReworkHostAsync,
            ContinueAfterHumanAcceptedStepHostAsync,
            ContinueAfterAutomatedReviewAcceptedStepHostAsync,
            () => _conversationManager.ConversationState.ActiveLoopExecution));
}
