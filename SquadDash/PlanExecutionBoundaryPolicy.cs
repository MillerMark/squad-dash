namespace SquadDash;

/// <summary>
/// Classifies the next host-owned operation at an executing-plan boundary. Validation
/// nodes take precedence over task-frontier and approval-stop classification because a
/// ready validation is executable plan work, not a human approval request.
/// </summary>
internal static class PlanExecutionBoundaryPolicy
{
    internal static PlanPreIterationBoundaryDecision ResolvePreIterationDecision(
        Plan? plan,
        DecomposeGroupExecutionState groupState)
    {
        if (plan is not null && HasFailedValidation(plan))
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Stop,
                PlanBoundarySurfaceOwner.FailedValidation);
        }

        if (plan is not null && PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Stop,
                plan.LifecycleStatus == PlanLifecycleStatus.Completed
                    ? PlanBoundarySurfaceOwner.Completion
                    : PlanBoundarySurfaceOwner.ExistingPlanBoundary);
        }

        if (plan is not null && plan.IsPaused)
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Stop,
                PlanBoundarySurfaceOwner.Pause);
        }

        if (plan is not null &&
            plan.LifecycleStatus is (
                PlanLifecycleStatus.Interrupted or
                PlanLifecycleStatus.Blocked or
                PlanLifecycleStatus.Executing) &&
            PlanRevisionReviewPolicy.TrySelectPendingAutomaticRecheck(plan, out var reviewTaskId))
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Reverify,
                PlanBoundarySurfaceOwner.None,
                BoundaryTaskId: reviewTaskId);
        }

        if (plan?.LifecycleStatus is PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked)
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Stop,
                PlanBoundarySurfaceOwner.InterruptedPlan);
        }

        if (plan?.LifecycleStatus == PlanLifecycleStatus.WaitingForCleanWorktree)
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Stop,
                PlanBoundarySurfaceOwner.WorkspaceBlock);
        }

        if (plan is not null &&
            plan.LifecycleStatus is not (PlanLifecycleStatus.Executing or
                PlanLifecycleStatus.AwaitingApproval))
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Stop,
                PlanBoundarySurfaceOwner.ExistingPlanBoundary);
        }

        if (plan is not null && SelectValidation(plan) is not null)
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Continue,
                PlanBoundarySurfaceOwner.None);
        }

        if (plan is not null && ShouldStopForHumanApproval(plan))
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.ActivateApproval,
                PlanBoundarySurfaceOwner.Approval,
                BoundaryTaskId: ResolveApprovalBoundaryTaskId(plan));
        }

        if (plan is not null &&
            plan.LifecycleStatus != PlanLifecycleStatus.Completed &&
            IsReadyToComplete(plan))
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Complete,
                PlanBoundarySurfaceOwner.Completion);
        }

        if (groupState == DecomposeGroupExecutionState.AwaitingApproval)
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Continue,
                PlanBoundarySurfaceOwner.None);
        }

        if (groupState is not (DecomposeGroupExecutionState.Blocked or
            DecomposeGroupExecutionState.AwaitingApproval or
            DecomposeGroupExecutionState.Complete or
            DecomposeGroupExecutionState.Missing or
            DecomposeGroupExecutionState.Unreadable))
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Continue,
                PlanBoundarySurfaceOwner.None);
        }

        var recovery = ResolveUnsatisfiedStop(plan, groupState);
        if (recovery is not null)
        {
            return new PlanPreIterationBoundaryDecision(
                PlanPreIterationBoundaryAction.Stop,
                PlanBoundarySurfaceOwner.Recovery,
                Recovery: recovery);
        }

        var owner = plan?.LifecycleStatus == PlanLifecycleStatus.Completed
            ? PlanBoundarySurfaceOwner.Completion
            : plan?.LifecycleStatus is PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked
                ? PlanBoundarySurfaceOwner.InterruptedPlan
                : groupState is DecomposeGroupExecutionState.Missing or DecomposeGroupExecutionState.Unreadable
                    ? PlanBoundarySurfaceOwner.HostDiagnostics
                    : PlanBoundarySurfaceOwner.ExistingPlanBoundary;
        return new PlanPreIterationBoundaryDecision(
            PlanPreIterationBoundaryAction.Stop,
            owner);
    }

    internal static PlanPreIterationBoundaryAction ResolvePreIteration(
        Plan? plan,
        DecomposeGroupExecutionState groupState) =>
        ResolvePreIterationDecision(plan, groupState).Action;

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
    /// Returns true when startup should restore the durable approval surface. The interrupted
    /// case is the bounded legacy/failure shape produced when a dependent gate became ready but
    /// the host nevertheless attempted a provider turn with no remaining task. A real task-owned
    /// interruption keeps its recovery surface and is never reclassified as an approval stop.
    /// </summary>
    internal static bool HasRestorableApprovalBoundary(Plan plan)
    {
        if (!plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval))
            return false;

        return plan.LifecycleStatus == PlanLifecycleStatus.AwaitingApproval ||
               plan.LifecycleStatus == PlanLifecycleStatus.Interrupted &&
               !PlanRecoveryControlPolicy.HasActionableInterruption(plan);
    }

    private static string ResolveApprovalBoundaryTaskId(Plan plan)
    {
        var readyGateIds = ApprovalGateReadinessEvaluator.GetReadyGateIds(
            ApprovalGateReadinessEvaluator.EvaluateGates(plan));
        return plan.ApprovalGates
                   .Where(gate => readyGateIds.Contains(gate.GateId, StringComparer.Ordinal))
                   .SelectMany(gate => gate.AfterTaskIds)
                   .LastOrDefault()
               ?? plan.Tasks.LastOrDefault(task =>
                   task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded)?.TaskId
               ?? plan.PlanId;
    }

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
    /// Supplies a deterministic recovery surface for a stop that has no existing owner. Normal
    /// terminal, interrupted, validation-failure, and clean-worktree states already own their
    /// presentation and are deliberately excluded.
    /// </summary>
    internal static PlanBoundaryStopRecovery? ResolveUnsatisfiedStop(
        Plan? plan,
        DecomposeGroupExecutionState groupState)
    {
        if (plan is null ||
            groupState is not (DecomposeGroupExecutionState.Blocked or
                DecomposeGroupExecutionState.AwaitingApproval or
                DecomposeGroupExecutionState.Complete) ||
            plan.LifecycleStatus is not (PlanLifecycleStatus.Executing or
                PlanLifecycleStatus.AwaitingApproval) ||
            HasFailedValidation(plan))
            return null;

        var verificationRecovery =
            PlanTaskVerificationBoundaryRecoveryPolicy.ResolveOrphaned(plan);
        if (verificationRecovery is not null)
        {
            return new PlanBoundaryStopRecovery(
                verificationRecovery.TaskId,
                verificationRecovery.Reason,
                verificationRecovery.AttentionCategory,
                verificationRecovery.AttentionSummary,
                verificationRecovery.CommitEvidence,
                verificationRecovery.AffectedPaths);
        }

        var taskId = plan.Progress.ExecutingTaskId
            ?? PlanStoreUpdater.InferUniqueRecoverableTaskId(plan)
            ?? plan.Tasks.FirstOrDefault(task =>
                task.Status is not (PlanTaskStatus.Complete or PlanTaskStatus.Superseded))?.TaskId
            ?? plan.Tasks.LastOrDefault()?.TaskId;
        if (string.IsNullOrWhiteSpace(taskId))
            return null;

        const string reason =
            "Plan scheduling reached a blocked boundary without an approval, validation, or " +
            "repository recovery action. Existing work is preserved for review.";
        return new PlanBoundaryStopRecovery(
            taskId,
            reason,
            PlanAttentionCategory.UnexpectedState,
            "SquadDash could not determine the next safe plan transition.",
            CommitEvidence: null,
            AffectedPaths: []);
    }

    /// <summary>
    /// Classifies the next effect after an accepted plan revision. Revision application already
    /// activates a ready approval gate durably; presentation code must never recreate that state
    /// transition after the proposal has been deleted.
    /// </summary>
    internal static PlanRevisionContinuationDecision ResolveAfterAcceptedRevision(Plan plan)
    {
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus) || plan.IsPaused)
            return new PlanRevisionContinuationDecision(PlanRevisionContinuationAction.None);
        if (IsReadyToComplete(plan))
            return new PlanRevisionContinuationDecision(PlanRevisionContinuationAction.Complete);
        if (plan.LifecycleStatus == PlanLifecycleStatus.AwaitingApproval)
        {
            return new PlanRevisionContinuationDecision(
                plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval)
                    ? PlanRevisionContinuationAction.RestoreApproval
                    : PlanRevisionContinuationAction.InvalidApprovalBoundary);
        }

        if (PlanRevisionReviewPolicy.TrySelectPendingAutomaticRecheck(plan, out var reviewTaskId))
        {
            return new PlanRevisionContinuationDecision(
                PlanRevisionContinuationAction.ReverifyHumanReview,
                reviewTaskId);
        }

        if (plan.LifecycleStatus is PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Executing)
        {
            var blockedTaskIds = ApprovalGateReadinessEvaluator.ComputeAllBlockedTaskIds(plan)
                .Concat(PlanValidationScheduler.ComputeBlockedTaskIds(plan))
                .ToHashSet(StringComparer.Ordinal);
            var nextTaskId = PlanExecutionSchedulePolicy.SelectNext(plan, blockedTaskIds).NextTaskId;
            return new PlanRevisionContinuationDecision(
                PlanRevisionContinuationAction.ResumeExecution,
                nextTaskId);
        }

        return new PlanRevisionContinuationDecision(PlanRevisionContinuationAction.None);
    }
}

/// <summary>
/// Identifies a preserved implementation candidate whose human-review verdict predates the latest
/// accepted plan revision. The implementation did not become runnable work again; its independent
/// review became stale because the approved task or downstream ownership contracts changed.
/// </summary>
internal static class PlanRevisionReviewPolicy
{
    internal static bool TrySelectStaleHumanReviewTask(Plan plan, out string? taskId)
    {
        taskId = null;
        if (plan.RevisedAt is not { } revisedAt)
            return false;

        var candidates = plan.Tasks.Where(task =>
        {
            if (task.Status != PlanTaskStatus.HumanReviewRequired ||
                task.Handoff is not { } handoff ||
                !string.Equals(
                    handoff.Verification?.Status,
                    "passed",
                    StringComparison.OrdinalIgnoreCase))
                return false;

            var report = task.VerificationHistory?.LastOrDefault();
            if (report is null ||
                !string.Equals(
                    report.Verdict,
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    StringComparison.Ordinal) ||
                report.CompletedAt >= revisedAt)
                return false;

            var candidateCommit = string.Equals(
                handoff.CompletionKind,
                DecomposeStepCompletionKind.VerifiedNoOp,
                StringComparison.Ordinal)
                ? handoff.EvaluatedCommit
                : handoff.Commit;
            return RecoveryCommitValidator.CommitIdentifiersMatch(
                report.EvaluatedCommit,
                candidateCommit);
        }).ToArray();
        if (candidates.Length != 1)
            return false;

        taskId = candidates[0].TaskId;
        return true;
    }

    internal static bool IsStaleHumanReviewTask(Plan plan, string taskId) =>
        TrySelectStaleHumanReviewTask(plan, out var selectedTaskId) &&
        string.Equals(selectedTaskId, taskId, StringComparison.Ordinal);

    /// <summary>
    /// Selects a stale verdict only before the revised plan has started its replacement review.
    /// Once any review operation owns the same task and revision, loop admission must let that
    /// operation dispatch or surface its durable result instead of recursively starting it again.
    /// </summary>
    internal static bool TrySelectPendingAutomaticRecheck(Plan plan, out string? taskId)
    {
        if (!TrySelectStaleHumanReviewTask(plan, out taskId) ||
            taskId is null ||
            HasCurrentRevisionReviewAttempt(plan, taskId))
        {
            taskId = null;
            return false;
        }

        return true;
    }

    internal static bool IsPendingAutomaticRecheck(Plan plan, string taskId) =>
        TrySelectPendingAutomaticRecheck(plan, out var selectedTaskId) &&
        string.Equals(selectedTaskId, taskId, StringComparison.Ordinal);

    internal static bool HasCurrentRevisionReviewAttempt(Plan plan, string taskId)
    {
        var verification = plan.RuntimeState?.Verification;
        return verification is not null &&
               string.Equals(verification.TaskId, taskId, StringComparison.Ordinal) &&
               string.Equals(verification.Revision, plan.Revision, StringComparison.Ordinal);
    }
}

internal enum PlanPreIterationBoundaryAction
{
    Continue,
    Reverify,
    ActivateApproval,
    Complete,
    Stop,
}

internal enum PlanBoundarySurfaceOwner
{
    None,
    Approval,
    Completion,
    FailedValidation,
    InterruptedPlan,
    Recovery,
    HostDiagnostics,
    ExistingPlanBoundary,
    Pause,
    WorkspaceBlock,
}

internal sealed record PlanPreIterationBoundaryDecision(
    PlanPreIterationBoundaryAction Action,
    PlanBoundarySurfaceOwner SurfaceOwner,
    string? BoundaryTaskId = null,
    PlanBoundaryStopRecovery? Recovery = null)
{
    internal bool HasStopOwner =>
        Action != PlanPreIterationBoundaryAction.Stop ||
        SurfaceOwner != PlanBoundarySurfaceOwner.None;
}

internal sealed record PlanBoundaryStopRecovery(
    string TaskId,
    string Reason,
    string AttentionCategory,
    string AttentionSummary,
    PlanTaskCommitEvidence? CommitEvidence,
    IReadOnlyList<string> AffectedPaths);

internal enum PlanRevisionContinuationAction
{
    None,
    Complete,
    RestoreApproval,
    ReverifyHumanReview,
    ResumeExecution,
    InvalidApprovalBoundary,
}

internal sealed record PlanRevisionContinuationDecision(
    PlanRevisionContinuationAction Action,
    string? TaskId = null);
