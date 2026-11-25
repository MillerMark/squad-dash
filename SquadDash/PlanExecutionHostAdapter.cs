namespace SquadDash;

/// <summary>
/// WPF-independent boundary between durable plan effects and the desktop host. It owns effect
/// registration, backward-compatible context recovery, and continuation routing. MainWindow only
/// supplies concrete UI/workspace operations.
/// </summary>
internal sealed class PlanExecutionHostAdapter
{
    private readonly PlanExecutionHostPorts _ports;

    internal PlanExecutionHostAdapter(PlanExecutionHostPorts ports)
    {
        _ports = ports;
        Handlers =
        [
            Handler(PlanRuntimeEffectKind.RunWorkspacePreflight, ports.RunWorkspacePreflightAsync),
            Handler(PlanRuntimeEffectKind.BeginExecution, ResumePendingBeginExecutionAsync),
            Handler(PlanRuntimeEffectKind.RestoreApprovalSurface, ports.RestoreApprovalSurfaceAsync),
            Handler(PlanRuntimeEffectKind.PresentWorkspaceBlock, PresentWorkspaceBlockAsync),
            Handler(PlanRuntimeEffectKind.RetryProviderSend, ports.RetryProviderSendAsync),
            Handler(
                PlanRuntimeEffectKind.RecoverCompletedAutomatedReview,
                ports.RecoverCompletedAutomatedReviewAsync),
            Handler(PlanRuntimeEffectKind.StopExecution, ports.StopExecutionAsync),
            Handler(PlanRuntimeEffectKind.PublishTerminalDiagnostics, PublishTerminalDiagnosticsAsync),
            Handler(PlanRuntimeEffectKind.RetractQueuedPlanTurns, ports.RetractQueuedPlanTurnsAsync),
            Handler(PlanRuntimeEffectKind.PrepareAutomatedReviewCandidate, ports.PrepareAutomatedReviewCandidateAsync),
            Handler(PlanRuntimeEffectKind.BeginAutomatedReview, ports.BeginAutomatedReviewAsync),
            Handler(PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate, ports.PrepareAcceptedReviewCandidateAsync),
            Handler(PlanRuntimeEffectKind.CommitAcceptedReview, ports.CommitAcceptedReviewAsync),
            Handler(PlanRuntimeEffectKind.RequestResultRepair, RequestResultRepairAsync),
            Handler(PlanRuntimeEffectKind.RetractRecoveredVerificationRelay, ports.RetractRecoveredVerificationRelayAsync),
            Handler(PlanRuntimeEffectKind.BeginRecoveredVerificationRework, ports.BeginRecoveredVerificationReworkAsync),
            Handler(PlanRuntimeEffectKind.ContinueAfterAcceptedStep, ContinueAfterAcceptedStepAsync),
        ];
    }

    internal IReadOnlyList<IPlanRuntimeEffectHandler> Handlers { get; }

    private static IPlanRuntimeEffectHandler Handler(
        string kind,
        Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> operation) =>
        new DelegatingPlanRuntimeEffectHandler(kind, operation);

    private Task<PlanRuntimeDecision> ResumePendingBeginExecutionAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        return plan.RuntimeState?.CurrentOperation?.TaskId is not null
            ? Task.FromResult(new PlanRuntimeDecision(plan, [], Applied: true))
            : _ports.BeginExecutionAsync(plan, effect);
    }

    private async Task<PlanRuntimeDecision> PresentWorkspaceBlockAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        // The durable workspace block is already committed before this effect runs. Stop the
        // active loop before rendering its recovery surface so another iteration cannot displace
        // the card or expose generic loop bookkeeping after the plan has paused.
        await _ports.EnterWorkspaceBlockHoldAsync(plan, effect);
        return await _ports.PresentWorkspaceBlockAsync(plan, effect);
    }

    private Task<PlanRuntimeDecision> RequestResultRepairAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        var repairKind = ResolveRepairKind(plan, effect);
        if (!string.Equals(repairKind, PlanRuntimeRepairKind.VerificationEnvelope, StringComparison.Ordinal) &&
            !string.Equals(repairKind, PlanRuntimeRepairKind.VerificationNoResult, StringComparison.Ordinal))
            return Task.FromResult(new PlanRuntimeDecision(plan, [], Applied: true));

        var activeExecution = _ports.GetActiveExecution();
        if (activeExecution?.IsExecutingPlan != true ||
            !string.Equals(activeExecution.DecomposeGroupId, plan.PlanId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The durable verification repair no longer has its plan execution envelope.");

        var retryKind = string.Equals(
            repairKind,
            PlanRuntimeRepairKind.VerificationEnvelope,
            StringComparison.Ordinal)
            ? PlanTaskVerificationRetryKind.EnvelopeRepair
            : PlanTaskVerificationRetryKind.MissingResultRecovery;
        return _ports.RequestVerificationResultRepairAsync(
            plan,
            effect,
            activeExecution,
            retryKind);
    }

    private Task<PlanRuntimeDecision> PublishTerminalDiagnosticsAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        var repairKind = ResolveRepairKind(plan, effect);
        if (string.Equals(repairKind, PlanRuntimeRepairKind.StepResultEnvelope, StringComparison.Ordinal))
            return Task.FromResult(new PlanRuntimeDecision(plan, [], Applied: true));
        if (string.Equals(repairKind, PlanRuntimeRepairKind.VerificationEnvelope, StringComparison.Ordinal) ||
            string.Equals(repairKind, PlanRuntimeRepairKind.VerificationNoResult, StringComparison.Ordinal))
            return _ports.PublishVerificationTerminalAsync(plan, effect);

        return _ports.PublishGenericTerminalDiagnosticsAsync(plan, effect);
    }

    private string? ResolveRepairKind(Plan plan, PlanRuntimeEffect effect)
    {
        if (!string.IsNullOrWhiteSpace(effect.Context?.RepairKind))
            return effect.Context.RepairKind;
        if (!string.Equals(
                plan.RuntimeState?.CurrentFailure?.Kind,
                PlanRuntimeFailureKind.ResultContract,
                StringComparison.Ordinal))
            return null;

        var execution = _ports.GetActiveExecution();
        if (!string.Equals(execution?.DecomposeGroupId, plan.PlanId, StringComparison.Ordinal) ||
            execution?.PendingTaskVerification is null)
            return PlanRuntimeRepairKind.StepResultEnvelope;
        var recovery = plan.RuntimeState?.Recovery;
        return (recovery?.VerificationResultRecoveryRequests ?? 0) >
               (recovery?.VerificationEnvelopeRepairRequests ?? 0)
            ? PlanRuntimeRepairKind.VerificationNoResult
            : PlanRuntimeRepairKind.VerificationEnvelope;
    }

    private Task<PlanRuntimeDecision> ContinueAfterAcceptedStepAsync(
        Plan plan,
        PlanRuntimeEffect effect)
    {
        var context = effect.Context;
        var operation = plan.RuntimeState?.CurrentOperation;
        var continuationKind = context?.ContinuationKind ?? operation?.Kind switch
        {
            PlanRuntimeOperationKind.AcceptStepAndContinue => PlanRuntimeContinuationKind.HumanAcceptance,
            PlanRuntimeOperationKind.CompleteAcceptedReview => PlanRuntimeContinuationKind.AcceptedReview,
            _ => null,
        };
        if (string.Equals(
                continuationKind,
                PlanRuntimeContinuationKind.HumanAcceptance,
                StringComparison.Ordinal))
        {
            var taskId = context?.TaskId ?? operation?.TaskId
                ?? throw new InvalidOperationException("The accepted-step continuation lost its task identity.");
            var task = plan.Tasks.FirstOrDefault(candidate =>
                string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
            var stepLabel = context?.StepLabel ?? PlanRecoveryPresentationBuilder.FormatStepLabel(
                task?.DisplayStepLabel,
                task?.Title ?? task?.Description ?? taskId);
            var rangeLabel = context?.RangeLabel ??
                             (string.IsNullOrWhiteSpace(task?.Commit)
                                 ? "the saved reviewed work"
                                 : task.Commit[..Math.Min(7, task.Commit.Length)]);
            return _ports.ContinueAfterHumanAcceptedStepAsync(
                plan,
                effect,
                taskId,
                stepLabel,
                rangeLabel,
                context?.ApprovedAmendment == true,
                context?.ApprovedHumanReview == true);
        }

        if (!string.Equals(
                continuationKind,
                PlanRuntimeContinuationKind.AcceptedReview,
                StringComparison.Ordinal))
            throw new InvalidOperationException("The accepted-step continuation has no durable continuation type.");

        var activeExecution = _ports.GetActiveExecution();
        if (!string.Equals(activeExecution?.DecomposeGroupId, plan.PlanId, StringComparison.Ordinal))
            activeExecution = null;
        return _ports.ContinueAfterAutomatedReviewAcceptedStepAsync(plan, effect, activeExecution);
    }
}

internal sealed record PlanExecutionHostPorts(
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> RunWorkspacePreflightAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> BeginExecutionAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> RestoreApprovalSurfaceAsync,
    Func<Plan, PlanRuntimeEffect, Task> EnterWorkspaceBlockHoldAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> PresentWorkspaceBlockAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> RetryProviderSendAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> RecoverCompletedAutomatedReviewAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> StopExecutionAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> PublishVerificationTerminalAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> PublishGenericTerminalDiagnosticsAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> RetractQueuedPlanTurnsAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> PrepareAutomatedReviewCandidateAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> BeginAutomatedReviewAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> PrepareAcceptedReviewCandidateAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> CommitAcceptedReviewAsync,
    Func<Plan, PlanRuntimeEffect, ActiveLoopExecutionState, PlanTaskVerificationRetryKind,
        Task<PlanRuntimeDecision>> RequestVerificationResultRepairAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> RetractRecoveredVerificationRelayAsync,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> BeginRecoveredVerificationReworkAsync,
    Func<Plan, PlanRuntimeEffect, string, string, string, bool, bool,
        Task<PlanRuntimeDecision>> ContinueAfterHumanAcceptedStepAsync,
    Func<Plan, PlanRuntimeEffect, ActiveLoopExecutionState?, Task<PlanRuntimeDecision>>
        ContinueAfterAutomatedReviewAcceptedStepAsync,
    Func<ActiveLoopExecutionState?> GetActiveExecution);
