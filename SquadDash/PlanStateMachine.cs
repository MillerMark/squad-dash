namespace SquadDash;

internal abstract record PlanRuntimeInput(
    string CommandId,
    string OperationId,
    string PlanId,
    string ExpectedRevision,
    DateTimeOffset OccurredAt);

internal sealed record StartPlanCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record PausePlanCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record ResumePlanCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record AcceptStepAndContinueCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record RetryAutomatedReviewCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record WorkspacePreflightPassedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string? ObservedWorkspaceHead = null)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record WorkspaceChangedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string? ObservedWorkspaceHead = null)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record AutomatedReviewCandidatePreparedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string TaskId, string CandidateCommit, string BaselineCommit, string CandidateResultJson,
    IReadOnlyList<string> ChangedFiles, DateTimeOffset SubmittedAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record PlanRuntimeEffectFailedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string EffectKind, string Message)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record ProviderSendStartedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId, string? TaskId, int Attempt, string? SessionId = null, string? ProviderRequestId = null)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record ProviderSendFailedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId, string Message)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record ProviderSendSucceededEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record StepResultReceivedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId, string TaskId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record RepairFailedEvent(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string SendId, string Message)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record ApproveGateCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt,
    string GateId)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal sealed record AbortPlanCommand(
    string CommandId, string OperationId, string PlanId, string ExpectedRevision, DateTimeOffset OccurredAt)
    : PlanRuntimeInput(CommandId, OperationId, PlanId, ExpectedRevision, OccurredAt);

internal static class PlanRuntimeEffectKind
{
    internal const string RunWorkspacePreflight = "run-workspace-preflight";
    internal const string PrepareAutomatedReviewCandidate = "prepare-automated-review-candidate";
    internal const string BeginAutomatedReview = "begin-automated-review";
    internal const string BeginExecution = "begin-execution";
    internal const string RetractQueuedPlanTurns = "retract-queued-plan-turns";
    internal const string RetryProviderSend = "retry-provider-send";
    internal const string StopExecution = "stop-execution";
    internal const string PublishTerminalDiagnostics = "publish-terminal-diagnostics";
}
internal sealed record PlanRuntimeEffect(
    string Kind,
    string OperationId,
    string? SendId = null);

internal sealed record PlanRuntimeDecision(
    Plan Plan,
    IReadOnlyList<PlanRuntimeEffect> Effects,
    bool Applied,
    bool IsDuplicate = false,
    string? RejectionReason = null);

/// <summary>Pure legal transition authority for durable plan-runtime commands and events.</summary>
internal sealed class PlanStateMachine
{
    private const int ProcessedCommandLimit = 64;

    internal PlanRuntimeDecision Decide(Plan plan, PlanRuntimeInput input)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(input);

        if (!string.Equals(plan.PlanId, input.PlanId, StringComparison.Ordinal))
            return Reject(plan, "The command targets a different plan.");
        if (!string.Equals(plan.Revision, input.ExpectedRevision, StringComparison.Ordinal))
            return Reject(plan, "The command targets a stale plan revision.");

        var state = plan.RuntimeState ?? PlanRuntimeState.FromLegacy(plan);
        if (state.ProcessedCommandIds?.Contains(input.CommandId, StringComparer.Ordinal) == true)
            return new PlanRuntimeDecision(plan, [], Applied: false, IsDuplicate: true);

        return input switch
        {
            StartPlanCommand command => BeginPreflight(plan, state, command, PlanRuntimeOperationKind.Start),
            ResumePlanCommand command => BeginPreflight(plan, state, command, PlanRuntimeOperationKind.Resume),
            AcceptStepAndContinueCommand command => BeginPreflight(
                plan, state, command, PlanRuntimeOperationKind.AcceptStepAndContinue, command.TaskId),
            RetryAutomatedReviewCommand command => BeginAutomatedReviewRetry(plan, state, command),
            WorkspacePreflightPassedEvent evt => ApplyPreflightPassed(plan, state, evt),
            WorkspaceChangedEvent evt => ApplyWorkspaceChanged(plan, state, evt),
            AutomatedReviewCandidatePreparedEvent evt => ApplyAutomatedReviewCandidatePrepared(plan, state, evt),
            PlanRuntimeEffectFailedEvent evt => ApplyEffectFailed(plan, state, evt),
            PausePlanCommand command => ApplyPause(plan, state, command),
            ProviderSendStartedEvent evt => ApplySendStarted(plan, state, evt),
            ProviderSendFailedEvent evt => ApplySendFailed(plan, state, evt),
            ProviderSendSucceededEvent evt => ApplySendSucceeded(plan, state, evt),
            StepResultReceivedEvent evt => ApplyStepResult(plan, state, evt),
            RepairFailedEvent evt => ApplySendFailed(plan, state, new ProviderSendFailedEvent(
                evt.CommandId, evt.OperationId, evt.PlanId, evt.ExpectedRevision, evt.OccurredAt,
                evt.SendId, evt.Message)),
            ApproveGateCommand command => ApplyGateApproved(plan, state, command),
            AbortPlanCommand command => ApplyAbort(plan, state, command),
            _ => Reject(plan, $"Unsupported plan-runtime input '{input.GetType().Name}'."),
        };
    }

    private static PlanRuntimeDecision BeginPreflight(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeInput input,
        string kind,
        string? taskId = null)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return Reject(plan, $"Plan '{plan.PlanId}' is terminal and cannot begin '{kind}'.");

        var operation = new PlanRuntimeOperation(
            input.OperationId,
            kind,
            PlanRuntimeOperationStatus.Pending,
            input.OccurredAt,
            taskId);
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Preflighting,
            CurrentOperation = operation,
            CurrentSend = null,
            CurrentFailure = null,
            Recovery = new PlanRuntimeRecoveryState(),
            Verification = null,
        };
        return Apply(plan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.RunWorkspacePreflight, input.OperationId));
    }

    private static PlanRuntimeDecision BeginAutomatedReviewRetry(
        Plan plan,
        PlanRuntimeState state,
        RetryAutomatedReviewCommand input)
    {
        if (!PlanRuntimeVerificationPolicy.TryGetRetryCandidate(
                plan, input.TaskId, out _, out var candidateCommit, out var error))
            return Reject(plan, error ?? "The automated review candidate cannot be retried.");

        var operation = new PlanRuntimeOperation(
            input.OperationId,
            PlanRuntimeOperationKind.RetryAutomatedReview,
            PlanRuntimeOperationStatus.Pending,
            input.OccurredAt,
            input.TaskId);
        var verification = new PlanRuntimeVerificationState(
            input.OperationId,
            input.TaskId,
            plan.Revision,
            PlanRuntimeVerificationStatus.Preparing,
            candidateCommit!,
            Math.Max(0, plan.InterruptionData?.LoopIteration ?? 0));
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Preflighting,
            CurrentOperation = operation,
            CurrentSend = null,
            CurrentFailure = null,
            Recovery = new PlanRuntimeRecoveryState(),
            Verification = verification,
        };
        return Apply(plan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.PrepareAutomatedReviewCandidate, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyAutomatedReviewCandidatePrepared(
        Plan plan,
        PlanRuntimeState state,
        AutomatedReviewCandidatePreparedEvent input)
    {
        var verification = state.Verification;
        if (!OperationMatches(state, input.OperationId) ||
            state.CurrentOperation?.Kind != PlanRuntimeOperationKind.RetryAutomatedReview ||
            verification?.Status != PlanRuntimeVerificationStatus.Preparing ||
            !string.Equals(verification.TaskId, input.TaskId, StringComparison.Ordinal))
            return RecordSuperseded(plan, state, input, "A stale automated-review candidate was ignored.");
        if (string.IsNullOrWhiteSpace(input.CandidateCommit) ||
            string.IsNullOrWhiteSpace(input.BaselineCommit) ||
            string.IsNullOrWhiteSpace(input.CandidateResultJson))
            return Reject(plan, "The prepared automated-review candidate is incomplete.");

        var interruption = plan.InterruptionData is null
            ? null
            : plan.InterruptionData with { RecoveryState = PlanRecoveryState.Recovered };
        var updatedPlan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            IsPaused = false,
            InterruptionData = interruption,
            Timestamps = plan.Timestamps with
            {
                StartedAt = plan.Timestamps.StartedAt ?? input.OccurredAt,
            },
        };
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Executing,
            CurrentOperation = state.CurrentOperation! with { Status = PlanRuntimeOperationStatus.Active },
            Verification = verification with
            {
                Status = PlanRuntimeVerificationStatus.Running,
                CandidateCommit = input.CandidateCommit,
                BaselineCommit = input.BaselineCommit,
                CandidateResultJson = input.CandidateResultJson,
                ChangedFiles = input.ChangedFiles,
                SubmittedAt = input.SubmittedAt,
            },
        };
        return Apply(updatedPlan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.BeginAutomatedReview, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyEffectFailed(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeEffectFailedEvent input)
    {
        if (!OperationMatches(state, input.OperationId))
            return RecordSuperseded(plan, state, input, input.Message);

        var failure = new PlanRuntimeFailure(
            input.OperationId,
            string.Empty,
            PlanRuntimeFailureDisposition.Terminal,
            input.Message,
            input.OccurredAt);
        var interruption = plan.InterruptionData is null
            ? new PlanInterruptionData(
                input.Message,
                PlanRecoveryState.PendingRecovery,
                LoopIteration: state.Verification?.ResumeFromIteration ?? 0,
                InterruptedTaskId: state.CurrentOperation?.TaskId)
            : plan.InterruptionData with
            {
                Reason = input.Message,
                RecoveryState = PlanRecoveryState.PendingRecovery,
                InterruptedTaskId = state.CurrentOperation?.TaskId ?? plan.InterruptionData.InterruptedTaskId,
            };
        var updatedPlan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            InterruptionData = interruption,
            Timestamps = plan.Timestamps with { InterruptedAt = input.OccurredAt },
        };
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Interrupted,
            CurrentOperation = state.CurrentOperation! with
            {
                Status = PlanRuntimeOperationStatus.Failed,
                CompletedAt = input.OccurredAt,
            },
            CurrentFailure = failure,
            Verification = state.Verification is null
                ? null
                : state.Verification with { Status = PlanRuntimeVerificationStatus.Failed },
        };
        return Apply(updatedPlan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.PublishTerminalDiagnostics, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyPreflightPassed(
        Plan plan,
        PlanRuntimeState state,
        WorkspacePreflightPassedEvent input)
    {
        if (!OperationMatches(state, input.OperationId))
            return RecordSuperseded(plan, state, input, "A stale workspace preflight completed.");

        var interruption = plan.InterruptionData is null
            ? null
            : plan.InterruptionData with { RecoveryState = PlanRecoveryState.Recovered };
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Executing,
            CurrentOperation = state.CurrentOperation! with { Status = PlanRuntimeOperationStatus.Active },
            ObservedWorkspaceHead = input.ObservedWorkspaceHead ?? state.ObservedWorkspaceHead,
        };
        var updatedPlan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            IsPaused = false,
            InterruptionData = interruption,
            Timestamps = plan.Timestamps with
            {
                StartedAt = plan.Timestamps.StartedAt ?? input.OccurredAt,
            },
        };
        return Apply(updatedPlan, updatedState, input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.BeginExecution, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyWorkspaceChanged(
        Plan plan,
        PlanRuntimeState state,
        WorkspaceChangedEvent input)
    {
        if (!OperationMatches(state, input.OperationId))
            return RecordSuperseded(plan, state, input, "A stale workspace-change event was ignored.");

        var updatedPlan = plan with { LifecycleStatus = PlanLifecycleStatus.WaitingForCleanWorktree };
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.WaitingForCleanWorktree,
            ObservedWorkspaceHead = input.ObservedWorkspaceHead ?? state.ObservedWorkspaceHead,
        };
        return Apply(updatedPlan, updatedState, input);
    }

    private static PlanRuntimeDecision ApplyPause(
        Plan plan,
        PlanRuntimeState state,
        PausePlanCommand input)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return Reject(plan, "A terminal plan cannot be paused.");

        var sendPending = state.CurrentSend?.Status == PlanRuntimeSendStatus.Pending;
        var updatedState = state with
        {
            Phase = sendPending ? PlanRuntimePhase.PauseRequested : PlanRuntimePhase.Paused,
        };
        return Apply(
            plan with { IsPaused = true },
            updatedState,
            input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.RetractQueuedPlanTurns, input.OperationId));
    }

    private static PlanRuntimeDecision ApplySendStarted(
        Plan plan,
        PlanRuntimeState state,
        ProviderSendStartedEvent input)
    {
        if (plan.IsPaused && state.Phase != PlanRuntimePhase.PauseRequested)
            return Reject(plan, "A paused plan cannot start a new provider send.");

        var sameOperation = OperationMatches(state, input.OperationId);
        var operation = sameOperation
            ? state.CurrentOperation! with { Status = PlanRuntimeOperationStatus.Active }
            : new PlanRuntimeOperation(
                input.OperationId,
                PlanRuntimeOperationKind.ExecuteStep,
                PlanRuntimeOperationStatus.Active,
                input.OccurredAt,
                input.TaskId);
        var recovery = sameOperation
            ? state.Recovery ?? new PlanRuntimeRecoveryState()
            : new PlanRuntimeRecoveryState();
        var updatedState = state with
        {
            Phase = PlanRuntimePhase.Executing,
            CurrentOperation = operation,
            CurrentSend = new PlanRuntimeSend(
                input.SendId,
                input.OperationId,
                Math.Max(1, input.Attempt),
                PlanRuntimeSendStatus.Pending,
                input.OccurredAt,
                SessionId: input.SessionId,
                ProviderRequestId: input.ProviderRequestId),
            Recovery = recovery,
        };
        return Apply(plan, updatedState, input);
    }

    private static PlanRuntimeDecision ApplySendFailed(
        Plan plan,
        PlanRuntimeState state,
        ProviderSendFailedEvent input)
    {
        if (!SendMatches(state, input.OperationId, input.SendId))
            return RecordSuperseded(plan, state, input, input.Message, input.SendId);

        var recovery = state.Recovery ?? new PlanRuntimeRecoveryState();
        var failureCount = recovery.ProviderSendFailures + 1;
        var retrying = failureCount <= recovery.MaxProviderSendRetries;
        var disposition = retrying
            ? PlanRuntimeFailureDisposition.Retrying
            : PlanRuntimeFailureDisposition.Terminal;
        var failure = new PlanRuntimeFailure(
            input.OperationId,
            input.SendId,
            disposition,
            input.Message,
            input.OccurredAt);
        var updatedState = state with
        {
            Phase = retrying ? PlanRuntimePhase.Recovering : PlanRuntimePhase.Interrupted,
            CurrentSend = state.CurrentSend! with
            {
                Status = PlanRuntimeSendStatus.Failed,
                CompletedAt = input.OccurredAt,
            },
            CurrentOperation = retrying
                ? state.CurrentOperation
                : state.CurrentOperation! with
                {
                    Status = PlanRuntimeOperationStatus.Failed,
                    CompletedAt = input.OccurredAt,
                },
            CurrentFailure = failure,
            Recovery = recovery with { ProviderSendFailures = failureCount },
        };

        if (retrying)
            return Apply(plan, updatedState, input,
                new PlanRuntimeEffect(PlanRuntimeEffectKind.RetryProviderSend, input.OperationId, input.SendId));

        var interruption = plan.InterruptionData is null
            ? new PlanInterruptionData(
                input.Message,
                PlanRecoveryState.PendingRecovery,
                LoopIteration: 0,
                InterruptedTaskId: state.CurrentOperation?.TaskId)
            : plan.InterruptionData with
            {
                Reason = input.Message,
                RecoveryState = PlanRecoveryState.PendingRecovery,
                InterruptedTaskId = state.CurrentOperation?.TaskId ?? plan.InterruptionData.InterruptedTaskId,
            };
        var stoppedPlan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            InterruptionData = interruption,
            Timestamps = plan.Timestamps with { InterruptedAt = input.OccurredAt },
        };
        return Apply(
            stoppedPlan,
            updatedState,
            input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.StopExecution, input.OperationId, input.SendId),
            new PlanRuntimeEffect(PlanRuntimeEffectKind.PublishTerminalDiagnostics, input.OperationId, input.SendId));
    }

    private static PlanRuntimeDecision ApplySendSucceeded(
        Plan plan,
        PlanRuntimeState state,
        ProviderSendSucceededEvent input)
    {
        if (!SendMatches(state, input.OperationId, input.SendId))
            return Apply(plan, state, input);

        var recoveredFailure = state.CurrentFailure is null
            ? null
            : state.CurrentFailure with
            {
                Disposition = PlanRuntimeFailureDisposition.Recovered,
                RecordedAt = input.OccurredAt,
            };
        var updatedState = state with
        {
            Phase = plan.IsPaused ? PlanRuntimePhase.Paused : PlanRuntimePhase.Executing,
            CurrentSend = state.CurrentSend! with
            {
                Status = PlanRuntimeSendStatus.Succeeded,
                CompletedAt = input.OccurredAt,
            },
            CurrentFailure = recoveredFailure,
            Recovery = (state.Recovery ?? new PlanRuntimeRecoveryState()) with { ProviderSendFailures = 0 },
        };
        return Apply(plan, updatedState, input);
    }

    private static PlanRuntimeDecision ApplyStepResult(
        Plan plan,
        PlanRuntimeState state,
        StepResultReceivedEvent input)
    {
        if (!SendMatches(state, input.OperationId, input.SendId) ||
            !string.Equals(state.CurrentOperation?.TaskId, input.TaskId, StringComparison.Ordinal))
            return Apply(plan, state, input);

        var updatedState = state with
        {
            CurrentOperation = state.CurrentOperation! with
            {
                Status = PlanRuntimeOperationStatus.Completed,
                CompletedAt = input.OccurredAt,
            },
        };
        return Apply(plan, updatedState, input);
    }

    private static PlanRuntimeDecision ApplyGateApproved(
        Plan plan,
        PlanRuntimeState state,
        ApproveGateCommand input)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return Reject(plan, "A gate cannot be approved for a terminal plan.");
        var operation = new PlanRuntimeOperation(
            input.OperationId,
            PlanRuntimeOperationKind.ApproveGate,
            PlanRuntimeOperationStatus.Active,
            input.OccurredAt);
        return Apply(
            plan,
            state with { Phase = PlanRuntimePhase.Executing, CurrentOperation = operation },
            input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.BeginExecution, input.OperationId));
    }

    private static PlanRuntimeDecision ApplyAbort(
        Plan plan,
        PlanRuntimeState state,
        AbortPlanCommand input)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return Apply(plan, state, input);
        var operation = new PlanRuntimeOperation(
            input.OperationId,
            PlanRuntimeOperationKind.Abort,
            PlanRuntimeOperationStatus.Completed,
            input.OccurredAt,
            CompletedAt: input.OccurredAt);
        var updatedPlan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Stopped,
            IsPaused = false,
            Timestamps = plan.Timestamps with { StoppedAt = input.OccurredAt },
        };
        return Apply(
            updatedPlan,
            state with { Phase = PlanRuntimePhase.Stopped, CurrentOperation = operation },
            input,
            new PlanRuntimeEffect(PlanRuntimeEffectKind.StopExecution, input.OperationId));
    }

    private static PlanRuntimeDecision RecordSuperseded(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeInput input,
        string message,
        string? sendId = null)
    {
        var failure = new PlanRuntimeFailure(
            input.OperationId,
            sendId ?? string.Empty,
            PlanRuntimeFailureDisposition.Superseded,
            message,
            input.OccurredAt);
        return Apply(plan, state with { LastSupersededFailure = failure }, input);
    }

    private static bool OperationMatches(PlanRuntimeState state, string operationId) =>
        string.Equals(state.CurrentOperation?.OperationId, operationId, StringComparison.Ordinal);

    private static bool SendMatches(PlanRuntimeState state, string operationId, string sendId) =>
        OperationMatches(state, operationId) &&
        string.Equals(state.CurrentSend?.SendId, sendId, StringComparison.Ordinal);

    private static PlanRuntimeDecision Apply(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeInput input,
        params PlanRuntimeEffect[] effects)
    {
        var processed = (state.ProcessedCommandIds ?? [])
            .Where(id => !string.Equals(id, input.CommandId, StringComparison.Ordinal))
            .Append(input.CommandId)
            .TakeLast(ProcessedCommandLimit)
            .ToArray();
        var versioned = state with
        {
            Version = state.Version + 1,
            ProcessedCommandIds = processed,
        };
        return new PlanRuntimeDecision(
            plan with { RuntimeState = versioned },
            effects,
            Applied: true);
    }

    private static PlanRuntimeDecision Reject(Plan plan, string reason) =>
        new(plan, [], Applied: false, RejectionReason: reason);
}
