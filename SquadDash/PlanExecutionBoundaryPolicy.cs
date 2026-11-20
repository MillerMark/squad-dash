namespace SquadDash;

/// <summary>
/// Classifies the next host-owned operation at an executing-plan boundary. Validation
/// nodes take precedence over task-frontier and approval-stop classification because a
/// ready validation is executable plan work, not a human approval request.
/// </summary>
internal static class PlanExecutionBoundaryPolicy
{
    internal static PlanPreIterationBoundaryAction ResolvePreIteration(
        Plan? plan,
        DecomposeGroupExecutionState groupState)
    {
        if (groupState == DecomposeGroupExecutionState.AwaitingApproval && plan is not null)
            return ShouldStopForHumanApproval(plan)
                ? PlanPreIterationBoundaryAction.ActivateApproval
                : PlanPreIterationBoundaryAction.Continue;

        return groupState is DecomposeGroupExecutionState.Blocked or
            DecomposeGroupExecutionState.AwaitingApproval or
            DecomposeGroupExecutionState.Complete or
            DecomposeGroupExecutionState.Missing or
            DecomposeGroupExecutionState.Unreadable
                ? PlanPreIterationBoundaryAction.Stop
                : PlanPreIterationBoundaryAction.Continue;
    }

    internal static PlanValidationNode? SelectValidation(
        Plan plan,
        string? activeValidationId = null)
    {
        var validations = plan.Validations ?? [];
        if (!string.IsNullOrWhiteSpace(activeValidationId))
        {
            var active = validations.FirstOrDefault(validation =>
                string.Equals(validation.ValidationId, activeValidationId, StringComparison.Ordinal) &&
                validation.Status is PlanValidationStatus.Ready or PlanValidationStatus.Validating);
            if (active is not null)
                return active;
        }

        var inProgress = PlanValidationScheduler.GetInProgressValidation(plan);
        if (inProgress is not null) return inProgress;

        var readyIds = PlanValidationReadinessEvaluator.Evaluate(plan)
            .Where(state => state.IsReady)
            .Select(state => state.ValidationId)
            .ToHashSet(StringComparer.Ordinal);
        var ordered = validations
            .OrderByDescending(validation =>
                string.Equals(validation.ValidationId, activeValidationId, StringComparison.Ordinal));
        return ordered.FirstOrDefault(validation =>
            readyIds.Contains(validation.ValidationId) &&
            !ApprovalGateReadinessEvaluator.IsValidationBlockedByApproval(plan, validation));
    }

    internal static bool ShouldStopForHumanApproval(Plan plan) =>
        SelectValidation(plan) is null &&
        ApprovalGateReadinessEvaluator.ShouldStopForApproval(plan);

    /// <summary>
    /// Returns true when an awaiting-approval plan has host-runnable work that was inserted at
    /// the approval boundary. In particular, an approval amendment deliberately leaves the
    /// original gate unresolved while its new task runs; lifecycle alone therefore cannot decide
    /// whether resume should restore the approval surface or restart execution.
    /// </summary>
    internal static bool HasRunnableApprovalBoundaryWork(Plan plan)
    {
        if (!plan.Tasks.Any(task =>
                !string.IsNullOrWhiteSpace(task.AmendmentGateId) &&
                task.Status is PlanTaskStatus.Pending or PlanTaskStatus.Executing or PlanTaskStatus.Reworking))
            return false;

        var blockedTaskIds = ApprovalGateReadinessEvaluator.ComputeAllBlockedTaskIds(plan)
            .Concat(PlanValidationScheduler.ComputeBlockedTaskIds(plan))
            .ToHashSet(StringComparer.Ordinal);
        var schedule = PlanExecutionSchedulePolicy.SelectNext(plan, blockedTaskIds);
        return schedule.State == DecomposeGroupExecutionState.Eligible &&
               plan.Tasks.Any(task =>
                   string.Equals(task.TaskId, schedule.NextTaskId, StringComparison.Ordinal) &&
                   !string.IsNullOrWhiteSpace(task.AmendmentGateId));
    }

    /// <summary>
    /// Returns true when a revision has removed the gate that owned an AwaitingApproval stop or
    /// moved that gate to a later, not-yet-ready boundary.
    /// </summary>
    internal static bool ShouldReleaseApprovalBoundaryAfterRevision(Plan plan)
    {
        if (plan.LifecycleStatus != PlanLifecycleStatus.AwaitingApproval ||
            plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval))
            return false;

        var readyGateIds = ApprovalGateReadinessEvaluator.EvaluateGates(plan)
            .Where(state => state.IsReady)
            .Select(state => state.GateId)
            .ToHashSet(StringComparer.Ordinal);
        return !plan.ApprovalGates.Any(gate =>
            gate.Status == PlanGateStatus.Pending && readyGateIds.Contains(gate.GateId));
    }

    internal static bool HasFailedValidation(Plan plan) =>
        (plan.Validations ?? []).Any(validation =>
            validation.Status == PlanValidationStatus.Failed);

    /// <summary>
    /// The single terminal-boundary invariant for a successfully completed plan. Callers that
    /// own lifecycle transitions must consult this before starting work or recording a generic
    /// interruption; otherwise a late loop callback can turn a fully accepted plan back into a
    /// recoverable one with no task identity.
    /// </summary>
    internal static bool IsReadyToComplete(Plan plan) =>
        plan.Tasks.Count > 0 &&
        plan.Tasks.All(task =>
            task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded) &&
        PlanValidationReadinessEvaluator.AllRequiredPassed(plan) &&
        ApprovalGateReadinessEvaluator.AllRequiredApproved(plan);

    /// <summary>
    /// Identifies plans written by the pre-fix validation boundary path: the validation passed,
    /// a pending human gate became the only remaining frontier, and shutdown recorded a generic
    /// interruption before the approval runtime could activate that gate.
    /// </summary>
    internal static bool ShouldRecoverInterruptedApprovalBoundary(Plan plan) =>
        plan.LifecycleStatus == PlanLifecycleStatus.Interrupted &&
        plan.Progress.ExecutingTaskId is null &&
        plan.InterruptionData is
        {
            InterruptedTaskId: null,
            Reason: "Plan execution stopped before the current task was accepted."
        } &&
        SelectValidation(plan) is null &&
        plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.Pending) &&
        ApprovalGateReadinessEvaluator.ShouldStopForApproval(plan);

    /// <summary>
    /// Classifies the next effect after an accepted plan revision. Revision application already
    /// activates a ready approval gate durably; presentation code must never recreate that state
    /// transition after the proposal has been deleted.
    /// </summary>
    internal static PlanRevisionContinuationAction ResolveAfterAcceptedRevision(Plan plan)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus) || plan.IsPaused)
            return PlanRevisionContinuationAction.None;
        if (IsReadyToComplete(plan))
            return PlanRevisionContinuationAction.Complete;
        if (plan.LifecycleStatus == PlanLifecycleStatus.AwaitingApproval)
        {
            return plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval)
                ? PlanRevisionContinuationAction.RestoreApproval
                : PlanRevisionContinuationAction.InvalidApprovalBoundary;
        }
        return plan.LifecycleStatus is PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Executing
            ? PlanRevisionContinuationAction.ResumeExecution
            : PlanRevisionContinuationAction.None;
    }
}

internal enum PlanPreIterationBoundaryAction
{
    Continue,
    ActivateApproval,
    Stop,
}

internal enum PlanRevisionContinuationAction
{
    None,
    Complete,
    RestoreApproval,
    ResumeExecution,
    InvalidApprovalBoundary,
}
