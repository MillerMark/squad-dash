using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadDash;

/// <summary>
/// Pure-logic helper: transforms <see cref="Plan"/> objects in response to execution
/// lifecycle events.  No UI or I/O dependencies; fully testable without WPF.
/// </summary>
internal static class PlanStoreUpdater
{
    private const string AutomaticPrerequisiteGenericAgentReason =
        "This prerequisite was added by the coordinator during execution and has no preapproved roster assignment.";

    internal static Plan ApplyPause(Plan existing) => existing with { IsPaused = true };

    internal static Plan ApplyResume(Plan existing) => existing with { IsPaused = false };

    /// <summary>
    /// Re-seals the immutable plan-definition identity after an authorized definition edit.
    /// Runtime-only state is excluded by <see cref="PendingDecomposePlanAdapter.FromPlan"/>.
    /// </summary>
    internal static Plan RefreshDefinitionRevision(Plan plan, Plan previousDefinition)
    {
        var previousRevision = previousDefinition.Revision;
        var revision = PendingDecomposePlanStore.ComputeRevision(
            PendingDecomposePlanAdapter.FromPlan(plan).Group);
        var previousGates = previousDefinition.ApprovalGates
            .GroupBy(gate => gate.GateId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        return plan with
        {
            Revision = revision,
            HostRevision = revision,
            ApprovalGates = plan.ApprovalGates
                .Select(gate => gate with
                {
                    PlanRevision = revision,
                    HumanReviewDispositions = RebaseCurrentHumanReviewDispositions(
                        previousGates.GetValueOrDefault(gate.GateId),
                        gate,
                        previousRevision,
                        revision),
                })
                .ToArray(),
        };
    }

    /// <summary>
    /// Keeps a clarification disposition current only when the source questions it interpreted
    /// are unchanged by the authorized definition edit. A direct edit to one of those questions
    /// supersedes the old interpretation; the disposition remains in history at its old revision
    /// instead of hiding or overriding the newly authored wording.
    /// </summary>
    internal static IReadOnlyList<PlanHumanReviewRequirementDisposition>?
        RebaseCurrentHumanReviewDispositions(
            PlanApprovalGate? previousGate,
            PlanApprovalGate updatedGate,
            string previousRevision,
            string revision)
    {
        if (updatedGate.HumanReviewDispositions is not { Count: > 0 } dispositions ||
            previousGate is null)
            return updatedGate.HumanReviewDispositions;

        // Ignore presentation overlays, but retain disposition history used by legacy item IDs.
        var previousSourceText = PlanHumanReviewChecklist.BuildSourceTextByItemId(previousGate);
        var updatedSourceText = PlanHumanReviewChecklist.BuildSourceTextByItemId(updatedGate);
        return dispositions
            .Select(disposition => string.Equals(
                    disposition.PlanRevision,
                    previousRevision,
                    StringComparison.Ordinal) &&
                DispositionTargetsUnchanged(
                    disposition,
                    previousSourceText,
                    updatedSourceText)
                    ? disposition with { PlanRevision = revision }
                    : disposition)
            .ToArray();
    }

    private static bool DispositionTargetsUnchanged(
        PlanHumanReviewRequirementDisposition disposition,
        IReadOnlyDictionary<string, string> previousSourceText,
        IReadOnlyDictionary<string, string> updatedSourceText)
    {
        var targetIds = disposition.TargetItemIds
            .Where(itemId => !string.IsNullOrWhiteSpace(itemId))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (targetIds.Length == 0)
            return false;

        return targetIds.All(itemId =>
            previousSourceText.TryGetValue(itemId, out var previousText) &&
            updatedSourceText.TryGetValue(itemId, out var updatedText) &&
            string.Equals(previousText, updatedText, StringComparison.Ordinal));
    }

    internal static Plan RepairValidationHumanProofGateSchema(Plan plan)
    {
        if (plan.ApprovalGates.Count == 0 || plan.Validations is not { Count: > 0 })
            return plan;

        var validationIds = plan.Validations
            .Select(validation => validation.ValidationId)
            .ToHashSet(StringComparer.Ordinal);
        var changed = false;
        var gates = plan.ApprovalGates.Select(gate =>
        {
            if (!IsValidationHumanProofGate(gate, validationIds))
                return gate;

            var repaired = NormalizeValidationHumanProofGate(gate, out var gateChanged);
            changed |= gateChanged;
            return repaired;
        }).ToArray();

        return changed ? plan with { ApprovalGates = gates } : plan;
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a new <see cref="Plan"/> or updates an existing one when a plan loop starts
    /// or resumes.  Sets lifecycle status to <see cref="PlanLifecycleStatus.Executing"/>,
    /// reconciles task definitions/statuses without discarding accepted-result provenance, and sets
    /// <see cref="PlanProgress.ExecutingTaskId"/> to <paramref name="executingTaskId"/>.
    /// </summary>
    internal static Plan ApplyExecutionStarted(
        Plan?                    existing,
        DecomposedTaskGroup      group,
        string                   revision,
        IReadOnlyList<TaskItem>  items,
        string?                  executingTaskId,
        string?                  executionBaselineCommit = null)
    {
        var now      = DateTimeOffset.UtcNow;
        var tasks    = existing is null
            ? MapTasks(group.Tasks, items)
            : MapTasks(existing.Tasks, group.Tasks, items);
        var progress = BuildProgress(items, executingTaskId);
        var projectedGates = PendingDecomposePlanAdapter.MapApprovalGates(group, revision);
        var projectedValidations = PendingDecomposePlanAdapter.MapValidations(group);

        if (existing is not null)
        {
            var approvalGates = string.Equals(existing.Revision, revision, StringComparison.Ordinal) &&
                                existing.ApprovalGates.Count > 0
                ? existing.ApprovalGates
                : projectedGates;
            var validations = string.Equals(existing.Revision, revision, StringComparison.Ordinal) &&
                              existing.Validations is { Count: > 0 }
                ? existing.Validations
                : projectedValidations;
            return existing with
            {
                Revision         = revision,
                Title            = group.GroupTitle,
                Branch           = group.Branch,
                Summary          = group.Summary,
                LifecycleStatus  = PlanLifecycleStatus.Executing,
                Tasks            = tasks,
                ApprovalGates    = approvalGates,
                Validations      = validations,
                Progress         = progress,
                InterruptionData = null,
                HostRevision     = group.HostRevision ?? revision,
                ExecutionBaselineCommit = existing.ExecutionBaselineCommit ??
                    (existing.Timestamps.StartedAt is null ? executionBaselineCommit : null),
                Timestamps       = existing.Timestamps with
                {
                    StartedAt = existing.Timestamps.StartedAt ?? now,
                    LastRunAt = now,
                },
            };
        }

        return new Plan(
            PlanId:          group.GroupId,
            Revision:        revision,
            Source:          PlanSource.DecomposeDecision,
            LifecycleStatus: PlanLifecycleStatus.Executing,
            Title:           group.GroupTitle,
            Branch:          group.Branch,
            Summary:         group.Summary,
            Tasks:           tasks,
            ApprovalGates:   projectedGates,
            Progress:        progress,
            Timestamps:      new PlanTimestamps(
                CreatedAt: now,
                StartedAt: now,
                LastRunAt: now),
            HostRevision:    group.HostRevision ?? revision,
            Validations:     projectedValidations,
            ExecutionBaselineCommit: executionBaselineCommit);
    }

    /// <summary>
    /// Resumes an existing canonical plan without consulting its Markdown projection.
    /// Definition and task status both remain sourced from the durable record.
    /// </summary>
    internal static Plan ApplyExecutionStarted(
        Plan existing,
        string? executingTaskId,
        string? executionBaselineCommit = null)
    {
        var now = DateTimeOffset.UtcNow;
        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Progress = BuildProgress(existing.Tasks, executingTaskId),
            InterruptionData = null,
            ExecutionBaselineCommit = existing.ExecutionBaselineCommit ??
                (existing.Timestamps.StartedAt is null ? executionBaselineCommit : null),
            Timestamps = existing.Timestamps with
            {
                StartedAt = existing.Timestamps.StartedAt ?? now,
                LastRunAt = now,
            },
        };
    }

    /// <summary>
    /// Marks an individual scheduled task as executing. This transition occurs at the start of
    /// every iteration, after the scheduler has selected the task, so live UI never depends on
    /// the earlier plan-start projection having guessed the next task correctly.
    /// </summary>
    internal static Plan ApplyTaskStarted(Plan existing, string taskId)
    {
        if (!existing.Tasks.Any(task =>
                string.Equals(task.TaskId, taskId, StringComparison.Ordinal) &&
                task.Status is not (PlanTaskStatus.Complete or PlanTaskStatus.Superseded)))
            return existing;

        var now = DateTimeOffset.UtcNow;
        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = existing.Tasks.Select(task =>
                string.Equals(task.TaskId, taskId, StringComparison.Ordinal) &&
                task.Status is not (PlanTaskStatus.Complete or PlanTaskStatus.Superseded)
                    ? task with { Status = PlanTaskStatus.Executing }
                    : task).ToArray(),
            Progress = existing.Progress with { ExecutingTaskId = taskId },
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
    }

    internal static Plan ApplyTaskVerificationPending(
        Plan existing,
        string taskId,
        DecomposeStepResult candidate,
        IReadOnlyList<string> changedFiles,
        string? baselineCommit = null)
    {
        var now = DateTimeOffset.UtcNow;
        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = existing.Tasks.Select(task =>
                string.Equals(task.TaskId, taskId, StringComparison.Ordinal)
                    ? task with
                    {
                        Status = PlanTaskStatus.VerificationPending,
                        Handoff = new PlanTaskHandoff(
                            candidate.Commit,
                            candidate.Summary,
                            changedFiles,
                            candidate.Verification,
                            now,
                            candidate.DeferredWork,
                            candidate.CompletedWork,
                            baselineCommit,
                            candidate.CompletionKind,
                            candidate.EvaluatedCommit,
                            candidate.NoOpEvidence,
                            candidate.ProofEvidence?.Select(evidence => new PlanTaskProofEvidence(
                                evidence.RequirementId,
                                evidence.ProofType,
                                evidence.Summary,
                                evidence.Artifacts)).ToArray(),
                            candidate.ExecutionAttemptId),
                    }
                    : task).ToArray(),
            Progress = existing.Progress with { ExecutingTaskId = taskId },
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
    }

    internal static Plan ApplyTaskVerificationStarted(Plan existing, string taskId)
    {
        var now = DateTimeOffset.UtcNow;
        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = existing.Tasks.Select(task =>
                string.Equals(task.TaskId, taskId, StringComparison.Ordinal)
                    ? task with { Status = PlanTaskStatus.Verifying }
                    : task).ToArray(),
            Progress = existing.Progress with { ExecutingTaskId = taskId },
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
    }

    internal static Plan ApplyTaskVerificationResult(
        Plan existing,
        string taskId,
        PlanTaskVerificationResult result,
        bool automaticReworkAvailable,
        string? reviewerAgentHandle = null,
        string? reviewerDisplayName = null,
        bool? reviewerIdentityVerified = null,
        int? automaticCorrectionsUsed = null,
        int? automaticCorrectionLimit = null)
    {
        var now = DateTimeOffset.UtcNow;
        var report = new PlanTaskVerificationReport(
            result.Verdict,
            result.Summary,
            result.ClaimFindings,
            result.MissingOrOverstatedWork,
            result.TestAssessment,
            result.ReworkInstructions,
            result.EvaluatedCommit,
            now,
            result.HumanReview,
            string.IsNullOrWhiteSpace(reviewerAgentHandle) ? null : reviewerAgentHandle.Trim(),
            string.IsNullOrWhiteSpace(reviewerDisplayName) ? null : reviewerDisplayName.Trim(),
            reviewerIdentityVerified,
            existing.Tasks.FirstOrDefault(task =>
                string.Equals(task.TaskId, taskId, StringComparison.Ordinal))?.Handoff?.ExecutionAttemptId,
            automaticCorrectionsUsed,
            automaticCorrectionLimit,
            AutomaticCorrectionScheduled: automaticReworkAvailable,
            OutOfScopeObservations: result.OutOfScopeObservations);
        var targetStatus = result.Verdict switch
        {
            PlanTaskVerificationVerdict.Accepted => PlanTaskStatus.Executing,
            PlanTaskVerificationVerdict.ReworkRequired when automaticReworkAvailable => PlanTaskStatus.Reworking,
            _ => PlanTaskStatus.HumanReviewRequired,
        };

        return existing with
        {
            LifecycleStatus = result.Verdict == PlanTaskVerificationVerdict.Accepted || automaticReworkAvailable
                ? PlanLifecycleStatus.Executing
                : PlanLifecycleStatus.AwaitingApproval,
            Tasks = existing.Tasks.Select(task =>
            {
                if (!string.Equals(task.TaskId, taskId, StringComparison.Ordinal)) return task;
                var history = (task.VerificationHistory ?? []).Append(report).ToArray();
                return task with { Status = targetStatus, VerificationHistory = history };
            }).ToArray(),
            Progress = existing.Progress with { ExecutingTaskId = taskId },
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
    }

    /// <summary>
    /// Updates progress and durable result provenance after a single step result is accepted by
    /// SquadDash. Re-reads item statuses from <paramref name="items"/> and points
    /// <see cref="PlanProgress.ExecutingTaskId"/> at <paramref name="nextExecutingTaskId"/>.
    /// </summary>
    internal static Plan ApplyStepAccepted(
        Plan                    existing,
        IReadOnlyList<TaskItem> items,
        string?                 nextExecutingTaskId,
        DecomposeStepResult?    acceptedResult = null)
    {
        var updated = MapTasks(existing.Tasks, items);
        if (acceptedResult is not null)
            updated = ApplyAcceptedResult(updated, acceptedResult);
        var progress = BuildProgress(items, nextExecutingTaskId);
        var plan = existing with
        {
            Tasks    = updated,
            Progress = progress,
            Timestamps = existing.Timestamps with { LastRunAt = DateTimeOffset.UtcNow },
        };

        // Detect tasks that transitioned to Complete in this acceptance and invalidate
        // any passed validations whose afterTaskIds reference them (output change scenario).
        var changedIds = DetectNewlyCompletedTaskIds(existing.Tasks, plan.Tasks);
        plan = InvalidateCoveredValidations(plan, changedIds);

        return ApplyReadyValidations(plan);
    }

    /// <summary>
    /// Applies an accepted worker result directly to the canonical durable plan. This is the
    /// execution-path overload; it deliberately has no tasks.md/TaskItem input.
    /// </summary>
    internal static Plan ApplyStepAccepted(
        Plan existing,
        string? nextExecutingTaskId,
        DecomposeStepResult acceptedResult)
    {
        var now = DateTimeOffset.UtcNow;
        var tasks = existing.Tasks.Select(task =>
        {
            if (!string.Equals(task.TaskId, acceptedResult.TaskId, StringComparison.Ordinal))
                return task;
            var status = acceptedResult.Status switch
            {
                "complete" => PlanTaskStatus.Complete,
                "partial" => PlanTaskStatus.Partial,
                "failed" => PlanTaskStatus.Failed,
                _ => task.Status,
            };
            return task with
            {
                Status = status,
                Commit = acceptedResult.IsVerifiedNoOp
                    ? null
                    : string.IsNullOrWhiteSpace(acceptedResult.Commit) ? task.Commit : acceptedResult.Commit,
                Commits = acceptedResult.IsVerifiedNoOp
                    ? []
                    : MergePlanEvidenceCommits(task.Commits, acceptedResult.Commits),
                ExecutionAnomalies = MergeExecutionAnomalies(task.ExecutionAnomalies, acceptedResult.ExecutionAnomalies),
                CompletedAt = acceptedResult.Status == "complete" ? task.CompletedAt ?? now : task.CompletedAt,
                CompletionSummary = acceptedResult.Summary,
                CompletionSummaryItems = acceptedResult.CompletedWork,
                CompletionKind = acceptedResult.Status == "complete" ? acceptedResult.CompletionKind : null,
                EvaluatedCommit = acceptedResult.IsVerifiedNoOp ? acceptedResult.EvaluatedCommit : null,
                NoOpEvidence = acceptedResult.IsVerifiedNoOp ? acceptedResult.NoOpEvidence : null,
                ProofEvidence = acceptedResult.ProofEvidence?.Select(evidence => new PlanTaskProofEvidence(
                    evidence.RequirementId,
                    evidence.ProofType,
                    evidence.Summary,
                    evidence.Artifacts)).ToArray(),
                ResumeInstructions = acceptedResult.Status == "complete" ? null : task.ResumeInstructions,
            };
        }).ToArray();
        var plan = existing with
        {
            Tasks = tasks,
            Progress = BuildProgress(tasks, nextExecutingTaskId),
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
        var changedIds = DetectNewlyCompletedTaskIds(existing.Tasks, plan.Tasks);
        plan = InvalidateCoveredValidations(plan, changedIds);
        return ApplyReadyValidations(plan);
    }

    /// <summary>
    /// Records a truthful non-complete result and schedules a bounded, focused retry of the same
    /// approved task. The focused instructions supplement the original contract; they do not
    /// replace it.
    /// </summary>
    internal static Plan ApplyAutomaticTaskRetry(
        Plan existing,
        DecomposeStepResult result,
        string instructions)
    {
        var recorded = ApplyStepAccepted(existing, nextExecutingTaskId: null, result);
        var tasks = recorded.Tasks.Select(task =>
            string.Equals(task.TaskId, result.TaskId, StringComparison.Ordinal)
                ? task with
                {
                    Status = PlanTaskStatus.Pending,
                    CompletedAt = null,
                    CompletionSummary = null,
                    CompletionSummaryItems = null,
                    AttemptHistory = AppendAutomaticContinuationAttempt(task, result),
                    ResumeInstructions = instructions.Trim(),
                    AutomaticContinuationCount = task.AutomaticContinuationCount + 1,
                }
                : task).ToArray();
        return recorded with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = tasks,
            Progress = BuildProgress(tasks, executingTaskId: null),
            InterruptionData = null,
        };
    }

    /// <summary>
    /// Records a non-complete result, inserts host-identified generic repair work immediately
    /// before its origin task, and makes the origin depend on every inserted repair. The origin
    /// task remains the approved contract and resumes after those prerequisites complete.
    /// </summary>
    internal static Plan ApplyAutomaticPrerequisiteTasks(
        Plan existing,
        DecomposeStepResult result,
        DecomposeStepContinuation continuation,
        DateTimeOffset addedAt)
    {
        if (continuation.Tasks is not { Count: > 0 })
            return existing;

        var recorded = ApplyStepAccepted(existing, nextExecutingTaskId: null, result);
        var originIndex = recorded.Tasks.ToList().FindIndex(task =>
            string.Equals(task.TaskId, continuation.OriginTaskId, StringComparison.Ordinal));
        if (originIndex < 0)
            return existing;

        var origin = recorded.Tasks[originIndex];
        var usedIds = recorded.Tasks.Select(task => task.TaskId).ToHashSet(StringComparer.Ordinal);
        var nextNumber = 1;
        string NextId()
        {
            string id;
            do id = $"{existing.PlanId}-AMD-{nextNumber++:000}";
            while (!usedIds.Add(id));
            return id;
        }

        var insertedLabels = AllocateAutomaticPrerequisiteLabels(
            recorded.Tasks,
            origin,
            continuation.Tasks.Count);
        var inheritedAssignments = origin.AgentAssignments is { Count: > 0 }
            ? origin.AgentAssignments.ToArray()
            : null;
        var inserted = continuation.Tasks.Select((definition, index) => new PlanTask(
            TaskId: NextId(),
            Title: definition.Title,
            Description: definition.Description,
            DependsOn: origin.DependsOn.ToArray(),
            Priority: string.IsNullOrWhiteSpace(definition.Priority) ? "high" : definition.Priority,
            Status: PlanTaskStatus.Pending,
            AgentAssignments: inheritedAssignments,
            AgentRoutingMode: inheritedAssignments is { Length: > 0 }
                ? "assigned"
                : "generic",
            GenericAgentReason: inheritedAssignments is { Length: > 0 }
                ? null
                : AutomaticPrerequisiteGenericAgentReason,
            ExecutionMode: definition.ExecutionMode ?? PlanTaskExecutionMode.Implementation,
            VerificationLevel: definition.VerificationLevel,
            DisplayStepLabel: insertedLabels[index],
            ExecutionOrigin: new PlanTaskExecutionOrigin(
                continuation.OriginTaskId,
                definition.ReportedByAgent,
                definition.Reason,
                addedAt,
                result.ExecutionAttemptId))).ToArray();
        var insertedIds = inserted.Select(task => task.TaskId).ToArray();

        var tasks = recorded.Tasks.Select(task =>
            string.Equals(task.TaskId, continuation.OriginTaskId, StringComparison.Ordinal)
                ? task with
                {
                    Status = PlanTaskStatus.Pending,
                    CompletedAt = null,
                    CompletionSummary = null,
                    CompletionSummaryItems = null,
                    AttemptHistory = AppendAutomaticContinuationAttempt(task, result),
                    DependsOn = insertedIds,
                    ResumeInstructions = continuation.Instructions,
                    AutomaticContinuationCount = task.AutomaticContinuationCount + 1,
                }
                : task).ToList();
        tasks.InsertRange(originIndex, inserted);

        var preliminary = recorded with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = tasks,
            Progress = BuildProgress(tasks, executingTaskId: null),
            InterruptionData = null,
            Timestamps = recorded.Timestamps with { LastRunAt = addedAt },
        };
        var revision = PendingDecomposePlanStore.ComputeRevision(
            PendingDecomposePlanAdapter.FromPlan(preliminary).Group);
        return preliminary with
        {
            Revision = revision,
            HostRevision = revision,
            ApprovalGates = preliminary.ApprovalGates
                .Select(gate => gate with { PlanRevision = revision })
                .ToArray(),
        };
    }

    private static IReadOnlyList<PlanTaskAttempt> AppendAutomaticContinuationAttempt(
        PlanTask task,
        DecomposeStepResult result) =>
        (task.AttemptHistory ?? []).Append(new PlanTaskAttempt(
            result.Status,
            result.Commit,
            CompletedAt: null,
            result.Summary,
            "automatic-continuation",
            result.Continuation?.Summary,
            result.CompletedWork)).ToArray();

    /// <summary>
    /// Accepts task work discovered during interrupted-plan assessment and returns the plan to
    /// the ordinary executing boundary. The caller must then schedule the same next boundary as
    /// a normally accepted task (validation, human approval, another task, or completion).
    /// </summary>
    internal static Plan ApplyAssessedStepAccepted(
        Plan                    existing,
        IReadOnlyList<TaskItem> items,
        string?                 nextExecutingTaskId,
        DecomposeStepResult     acceptedResult)
    {
        var accepted = ApplyStepAccepted(existing, items, nextExecutingTaskId, acceptedResult);
        return accepted with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            InterruptionData = null,
            Progress = accepted.Progress with { ExecutingTaskId = nextExecutingTaskId },
        };
    }

    /// <summary>
    /// Returns the set of task IDs that were already Complete before but now have a different
    /// commit (re-accepted with new work), indicating their outputs may have changed.
    /// </summary>
    private static IReadOnlySet<string>? DetectNewlyCompletedTaskIds(
        IReadOnlyList<PlanTask> before,
        IReadOnlyList<PlanTask> after)
    {
        HashSet<string>? changed = null;
        var beforeByTaskId = before
            .Where(t => t.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded)
            .ToDictionary(t => t.TaskId, t => t.Commit, StringComparer.Ordinal);

        foreach (var task in after)
        {
            if (task.Status is not (PlanTaskStatus.Complete or PlanTaskStatus.Superseded))
                continue;
            if (!beforeByTaskId.TryGetValue(task.TaskId, out var previousCommit))
                continue; // newly completed, not a re-acceptance
            if (string.Equals(previousCommit, task.Commit, StringComparison.Ordinal))
                continue; // same commit, no change
            changed ??= new HashSet<string>(StringComparer.Ordinal);
            changed.Add(task.TaskId);
        }
        return changed;
    }

    /// <summary>
    /// Transitions a plan to <see cref="PlanLifecycleStatus.Blocked"/>.
    /// Clears <see cref="PlanProgress.ExecutingTaskId"/> so the panel does not show a stale step.
    /// </summary>
    internal static Plan ApplyBlocked(Plan existing, string? blockedTaskId)
    {
        var now = DateTimeOffset.UtcNow;
        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Blocked,
            Progress        = existing.Progress with { ExecutingTaskId = null },
            Timestamps      = existing.Timestamps with
            {
                InterruptedAt = now,
                LastRunAt = now,
            },
        };
    }

    /// <summary>
    /// Transitions a plan to <see cref="PlanLifecycleStatus.Interrupted"/>.
    /// Records interruption details for restart-safe recovery.
    /// </summary>
    internal static Plan ApplyInterrupted(
        Plan   existing,
        string reason,
        int    loopIteration,
        string? interruptedTaskId   = null,
        string? lastCompletedTaskId = null,
        string? lastCommit          = null,
        IReadOnlyList<string>? affectedPaths     = null,
        string? partialWorkEvidence = null,
        PlanTaskCommitEvidence? taskCommitEvidence = null,
        PlanWorkCompletePendingAcceptance? workCompletePendingAcceptance = null,
        string? attentionCategory = null,
        string? attentionSummary = null)
    {
        var now = DateTimeOffset.UtcNow;
        var existingData = existing.InterruptionData;
        interruptedTaskId ??= existing.Progress.ExecutingTaskId;
        interruptedTaskId ??= existingData?.InterruptedTaskId;
        interruptedTaskId ??= InferUniqueRecoverableTaskId(existing);
        var interruptedTask = existing.Tasks.FirstOrDefault(task =>
            string.Equals(task.TaskId, interruptedTaskId, StringComparison.Ordinal));
        var interruptionData = new PlanInterruptionData(
            Reason:              reason,
            RecoveryState:       PlanRecoveryState.PendingRecovery,
            LoopIteration:       loopIteration,
            InterruptedTaskId:   interruptedTaskId,
            LastCompletedTaskId: lastCompletedTaskId ?? existingData?.LastCompletedTaskId,
            LastCommit:          lastCommit ?? existingData?.LastCommit ?? interruptedTask?.Handoff?.Commit,
            AffectedPaths:       affectedPaths ?? taskCommitEvidence?.ChangedFiles ??
                                 existingData?.AffectedPaths ?? interruptedTask?.Handoff?.ChangedFiles,
            PartialWorkEvidence: partialWorkEvidence ?? existingData?.PartialWorkEvidence ?? interruptedTask?.Handoff?.Summary,
            TaskCommitEvidence:  taskCommitEvidence ?? existingData?.TaskCommitEvidence,
            RecoveryAssessment:  existingData?.RecoveryAssessment,
            RecoveryCorrection:  existingData?.RecoveryCorrection,
            LastCorrectionError: existingData?.LastCorrectionError,
            WorkCompletePendingAcceptance: workCompletePendingAcceptance ?? existingData?.WorkCompletePendingAcceptance,
            AttentionCategory: PlanAttentionCategory.IsValid(attentionCategory)
                ? attentionCategory
                : existingData?.AttentionCategory ?? PlanAttentionCategory.UnexpectedState,
            AttentionSummary: string.IsNullOrWhiteSpace(attentionSummary)
                ? reason
                : attentionSummary.Trim());
        return existing with
        {
            LifecycleStatus  = PlanLifecycleStatus.Interrupted,
            InterruptionData = interruptionData,
            Progress         = existing.Progress with { ExecutingTaskId = null },
            Timestamps       = existing.Timestamps with { InterruptedAt = now, LastRunAt = now },
        };
    }

    /// <summary>
    /// Atomically installs a validated, correlated human-decision boundary. The runtime state,
    /// generic recovery presentation, and every UI surface read this same durable request.
    /// </summary>
    internal static Plan ApplyDecisionRequested(Plan existing, PlanDecisionRequest request)
    {
        if (PlanLifecycleStatus.IsTerminal(existing.LifecycleStatus) ||
            existing.IsPaused ||
            existing.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval) ||
            existing.InterruptionData?.DecisionRequest is not null ||
            !string.Equals(existing.PlanId, request.PlanId, StringComparison.Ordinal) ||
            !string.Equals(existing.Revision, request.Revision, StringComparison.Ordinal) ||
            !string.Equals(
                PlanDecisionRequestPolicy.ResolveCurrentTaskId(existing),
                request.TaskId,
                StringComparison.Ordinal) ||
            !existing.Tasks.Any(task => string.Equals(task.TaskId, request.TaskId, StringComparison.Ordinal)))
            return existing;

        var task = existing.Tasks.First(candidate =>
            string.Equals(candidate.TaskId, request.TaskId, StringComparison.Ordinal));
        var prior = existing.InterruptionData;
        var interruption = new PlanInterruptionData(
            Reason: request.WhyHuman,
            RecoveryState: PlanRecoveryState.PendingRecovery,
            LoopIteration: prior?.LoopIteration ?? 0,
            InterruptedTaskId: request.TaskId,
            LastCompletedTaskId: prior?.LastCompletedTaskId,
            LastCommit: prior?.LastCommit ?? task.Commit ?? task.Handoff?.Commit,
            AffectedPaths: prior?.AffectedPaths ?? task.Handoff?.ChangedFiles,
            PartialWorkEvidence: prior?.PartialWorkEvidence ?? task.Handoff?.Summary,
            TaskCommitEvidence: prior?.TaskCommitEvidence,
            RecoveryAssessment: prior?.RecoveryAssessment,
            RecoveryCorrection: prior?.RecoveryCorrection,
            LastCorrectionError: prior?.LastCorrectionError,
            WorkCompletePendingAcceptance: prior?.WorkCompletePendingAcceptance,
            AttentionCategory: PlanAttentionCategory.RecoveryDecisionRequired,
            AttentionSummary: request.Question,
            DecisionRequest: request);
        var tasks = existing.Tasks.Select(candidate =>
            string.Equals(candidate.TaskId, request.TaskId, StringComparison.Ordinal) &&
            PlanTaskStatus.IsWorkInProgress(candidate.Status)
                ? candidate with { Status = PlanTaskStatus.HumanReviewRequired }
                : candidate).ToArray();
        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            Tasks = tasks,
            Progress = BuildProgress(tasks, executingTaskId: null),
            InterruptionData = interruption,
            Timestamps = existing.Timestamps with
            {
                InterruptedAt = request.RequestedAt,
                LastRunAt = request.RequestedAt,
            },
        };
    }

    /// <summary>
    /// Resolves the exact durable decision and prepares only that task for continuation. The
    /// chosen instructions become host-owned remaining-work context; a restored runtime command
    /// can therefore continue safely after a restart without asking the question again.
    /// </summary>
    internal static Plan ApplyDecisionResolved(
        Plan existing,
        string decisionId,
        string choiceId,
        DateTimeOffset resolvedAt)
    {
        if (!PlanDecisionRequestPolicy.TryResolve(
                existing, decisionId, choiceId, out var choice, out _) || choice is null ||
            !PlanDecisionContinuation.IsSupported(choice.Continuation))
            return existing;

        var request = existing.InterruptionData!.DecisionRequest!;
        var priorTask = existing.Tasks.First(task =>
            string.Equals(task.TaskId, request.TaskId, StringComparison.Ordinal));
        var recovered = ApplyRecoveryWithProvenance(
            existing,
            request.TaskId,
            existing.InterruptionData.TaskCommitEvidence?.Commit ?? existing.InterruptionData.LastCommit,
            "human-decision");
        var tasks = recovered.Tasks.Select(task =>
            string.Equals(task.TaskId, request.TaskId, StringComparison.Ordinal)
                ? task with
                {
                    ResumeInstructions = choice.Instructions,
                    AttemptHistory = (task.AttemptHistory ?? []).Append(new PlanTaskAttempt(
                        priorTask.Status,
                        existing.InterruptionData.TaskCommitEvidence?.Commit ?? priorTask.Commit,
                        priorTask.CompletedAt,
                        priorTask.CompletionSummary,
                        "human-decision",
                        $"{choice.Label}: {choice.Consequence}\nContinuation: {choice.Instructions}",
                        priorTask.CompletionSummaryItems)).ToArray(),
                }
                : task).ToArray();
        return recovered with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = tasks,
            Progress = BuildProgress(tasks, executingTaskId: null),
            InterruptionData = null,
            Timestamps = recovered.Timestamps with
            {
                InterruptedAt = null,
                LastRunAt = resolvedAt,
            },
        };
    }

    internal static string? InferUniqueRecoverableTaskId(Plan plan)
    {
        var candidates = plan.Tasks.Where(task =>
            task.Status == PlanTaskStatus.HumanReviewRequired ||
            PlanTaskStatus.IsWorkInProgress(task.Status)).ToArray();
        return candidates.Length == 1 ? candidates[0].TaskId : null;
    }

    /// <summary>
    /// Transitions a plan to <see cref="PlanLifecycleStatus.Stopped"/>.
    /// Preserves the task history and any interruption context for audit purposes,
    /// but clears the recovery state so no further recovery reminders are shown.
    /// </summary>
    internal static Plan ApplyStopped(Plan existing)
    {
        var now = DateTimeOffset.UtcNow;
        return existing with
        {
            LifecycleStatus  = PlanLifecycleStatus.Stopped,
            InterruptionData = existing.InterruptionData is null ? null
                : existing.InterruptionData with { RecoveryState = PlanRecoveryState.Ended },
            Progress         = existing.Progress with { ExecutingTaskId = null },
            Timestamps       = existing.Timestamps with { StoppedAt = now, LastRunAt = now },
        };
    }

    /// <summary>
    /// Transitions a plan to <see cref="PlanLifecycleStatus.Completed"/>.
    /// Sets <see cref="PlanProgress.ExecutingTaskId"/> to null and records the timestamp.
    /// </summary>
    internal static Plan ApplyCompleted(Plan existing)
    {
        var now = DateTimeOffset.UtcNow;
        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Completed,
            Progress        = existing.Progress with { ExecutingTaskId = null },
            Timestamps      = existing.Timestamps with
            {
                CompletedAt = now,
                LastRunAt = now,
            },
        };
    }

    /// <summary>
    /// Transitions a plan task through recovery (retry or replan), preserving the proof provenance
    /// from the prior attempt. Generates a <see cref="ProofProvenanceEntry"/> for the previous
    /// execution and appends it to the task's provenance chain. Resets the task status to pending.
    /// Returns the plan unchanged if <paramref name="taskId"/> is not found.
    /// </summary>
    internal static Plan ApplyRecoveryWithProvenance(
        Plan    plan,
        string  taskId,
        string? previousAttemptCommit,
        string  recoveryKind)
    {
        var taskIndex = -1;
        for (int i = 0; i < plan.Tasks.Count; i++)
        {
            if (string.Equals(plan.Tasks[i].TaskId, taskId, StringComparison.Ordinal))
            {
                taskIndex = i;
                break;
            }
        }

        if (taskIndex < 0)
            return plan;

        var task = plan.Tasks[taskIndex];

        // Build provenance from the prior attempt using ProofProvenancePresenter
        var provenanceContent = ProofProvenancePresenter.BuildForTask(task);

        var sourceKind = provenanceContent?.SourceKind ?? EvidenceSourceKind.HostRecorded;
        var sourceLabel = provenanceContent?.SourceLabel
            ?? ProofProvenancePresenter.FormatSourceLabel(EvidenceSourceKind.HostRecorded);

        var summary = provenanceContent?.ReturnedSummaries is { Count: > 0 } summaries
            ? string.Join("; ", summaries)
            : task.CompletionSummary;

        var entry = new ProofProvenanceEntry(
            TaskId: taskId,
            SourceLabel: sourceLabel,
            SourceKind: sourceKind.ToString(),
            CommitShortSha: ProofProvenancePresenter.FormatShortSha(previousAttemptCommit ?? task.Commit),
            CommitFullSha: previousAttemptCommit ?? task.Commit,
            Summary: summary,
            RecoveryKind: recoveryKind,
            RecordedAt: DateTimeOffset.UtcNow);

        var existingChain = task.ProvenanceChain ?? ProofProvenanceChain.Empty;
        var updatedChain = existingChain.Append(entry);

        var updatedTask = task with
        {
            Status = PlanTaskStatus.Pending,
            Commit = null,
            CompletedAt = null,
            CompletionSummary = null,
            CompletionSummaryItems = null,
            CompletionKind = null,
            EvaluatedCommit = null,
            NoOpEvidence = null,
            ProvenanceChain = updatedChain,
        };

        var updatedTasks = plan.Tasks.ToList();
        updatedTasks[taskIndex] = updatedTask;

        var recovered = plan with
        {
            Tasks = updatedTasks,
            Progress = RecalculateProgressAfterRecovery(plan, updatedTasks),
            InterruptionData = plan.InterruptionData is null ? null
                : plan.InterruptionData with
                {
                    RecoveryState = PlanRecoveryState.RecoveryInProgress,
                },
        };

        // Atomically invalidate dependent validations: any validation node whose
        // AfterTaskIds includes the recovered task must be reset to Pending so it
        // re-runs against the new attempt's output.
        recovered = InvalidateDependentValidationsForRecovery(recovered, taskId);

        return recovered;
    }

    /// <summary>
    /// Transitions all validation nodes that depend on the recovered task to
    /// <see cref="PlanValidationStatus.Stale"/>, preserving their prior evidence for audit.
    /// Called atomically within <see cref="ApplyRecoveryWithProvenance"/>.
    /// </summary>
    internal static Plan InvalidateDependentValidationsForRecovery(Plan plan, string recoveredTaskId)
    {
        if (plan.Validations is not { Count: > 0 })
            return plan;

        var anyReset = false;
        var updated = plan.Validations.Select(validation =>
        {
            if (!validation.AfterTaskIds.Contains(recoveredTaskId))
                return validation;
            if (validation.Status is PlanValidationStatus.Pending or PlanValidationStatus.Stale)
                return validation;

            anyReset = true;
            return validation with
            {
                Status = PlanValidationStatus.Stale,
                Summary = $"Stale: upstream task '{recoveredTaskId}' was recovered.",
                CompletedAt = null,
            };
        }).ToArray();

        return anyReset ? plan with { Validations = updated } : plan;
    }

    /// <summary>
    /// Recalculates <see cref="PlanProgress.CompletedCount"/> after a recovery transition
    /// changes a task from Complete to Pending.
    /// </summary>
    private static PlanProgress RecalculateProgressAfterRecovery(Plan original, IReadOnlyList<PlanTask> updatedTasks)
    {
        var completed = updatedTasks.Count(t =>
            t.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded);
        return original.Progress with { CompletedCount = completed };
    }

    /// <summary>Archives a non-running plan without deleting its durable history.</summary>
    internal static Plan ApplyArchived(Plan existing)
    {
        if (!PlanArchivePolicy.IsAvailable(existing))
            return existing;

        return existing with
        {
            PreArchiveLifecycleStatus = existing.LifecycleStatus,
            LifecycleStatus = PlanLifecycleStatus.Archived,
            Timestamps = existing.Timestamps with { ArchivedAt = DateTimeOffset.UtcNow },
        };
    }

    /// <summary>
    /// Restores an archived plan so a newly proposed definition can enter the normal approval
    /// flow. The most specific durable terminal/recovery state is recovered when possible;
    /// otherwise a never-run collected plan returns to Approved.
    /// </summary>
    internal static Plan ApplyRestoredForRevision(Plan existing)
    {
        if (existing.LifecycleStatus != PlanLifecycleStatus.Archived)
            return existing;

        var restoredStatus = existing.PreArchiveLifecycleStatus ?? (existing.Timestamps.CompletedAt is not null
            ? PlanLifecycleStatus.Completed
            : existing.Timestamps.StoppedAt is not null
                ? PlanLifecycleStatus.Stopped
                : existing.InterruptionData is not null
                    ? PlanLifecycleStatus.Interrupted
                    : PlanLifecycleStatus.Approved);

        return existing with
        {
            LifecycleStatus = restoredStatus,
            PreArchiveLifecycleStatus = null,
            Timestamps = existing.Timestamps with { ArchivedAt = null },
        };
    }

    /// <summary>
    /// Transitions the gate to <see cref="PlanGateStatus.AwaitingApproval"/> and the plan to
    /// <see cref="PlanLifecycleStatus.AwaitingApproval"/>. Sets <see cref="PlanApprovalGate.RequestedAt"/>
    /// to now and clears <see cref="PlanProgress.ExecutingTaskId"/>.
    /// Returns the plan unchanged if <paramref name="gateId"/> is not found.
    /// </summary>
    internal static Plan ApplyGateActivated(Plan existing, string gateId)
    {
        var gate = existing.ApprovalGates.FirstOrDefault(g =>
            string.Equals(g.GateId, gateId, StringComparison.Ordinal));
        if (gate is null) return existing;

        var now         = DateTimeOffset.UtcNow;
        var updatedGate = gate with
        {
            Status      = PlanGateStatus.AwaitingApproval,
            RequestedAt = now,
            NotifiedAt  = gate.NotifiedAt ?? now,
        };
        var updatedGates = existing.ApprovalGates
            .Select(g => string.Equals(g.GateId, gateId, StringComparison.Ordinal) ? updatedGate : g)
            .ToList<PlanApprovalGate>();
        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            ApprovalGates   = updatedGates,
            Progress        = existing.Progress with { ExecutingTaskId = null },
            Timestamps      = existing.Timestamps with { LastRunAt = now },
        };
    }

    /// <summary>
    /// Marks the gate <see cref="PlanGateStatus.Approved"/>, sets <see cref="PlanApprovalGate.ResolvedAt"/>
    /// and <see cref="PlanApprovalGate.ResolutionNote"/>. A plan paused at the checkpoint moves
    /// to <see cref="PlanLifecycleStatus.Approved"/> when no other gates are still awaiting
    /// approval; the host changes it to <see cref="PlanLifecycleStatus.Executing"/> only after
    /// acquiring an execution slot. A plan already running independent work remains executing.
    /// Returns the plan unchanged if <paramref name="gateId"/> is not found or the gate is not
    /// in <see cref="PlanGateStatus.AwaitingApproval"/> status.
    /// </summary>
    internal static Plan ApplyGateApproved(
        Plan existing,
        string gateId,
        string? note,
        string? resolvedBy = null)
    {
        var gate = existing.ApprovalGates.FirstOrDefault(g =>
            string.Equals(g.GateId, gateId, StringComparison.Ordinal));
        if (gate is null || gate.Status != PlanGateStatus.AwaitingApproval)
            return existing;

        var now = DateTimeOffset.UtcNow;
        var updatedGate  = gate with
        {
            Status = PlanGateStatus.Approved,
            ResolvedAt = now,
            ResolutionNote = note,
            ResolvedBy = resolvedBy,
            ProofEvidence = gate.ProofRequirements?.Select(requirement =>
                new PlanTaskProofEvidence(
                    requirement.RequirementId,
                    requirement.ProofType,
                    BuildHumanProofSummary(requirement, resolvedBy, note),
                    [$"squaddash://approval/{existing.PlanId}/{gate.GateId}"])).ToArray(),
        };
        var updatedGates = existing.ApprovalGates
            .Select(g => string.Equals(g.GateId, gateId, StringComparison.Ordinal) ? updatedGate : g)
            .ToList<PlanApprovalGate>();
        var anyStillAwaiting = updatedGates.Any(g => g.Status == PlanGateStatus.AwaitingApproval);
        var lifecycleStatus = anyStillAwaiting
            ? PlanLifecycleStatus.AwaitingApproval
            : existing.LifecycleStatus == PlanLifecycleStatus.AwaitingApproval
                ? PlanLifecycleStatus.Approved
                : existing.LifecycleStatus;
        return existing with
        {
            LifecycleStatus = lifecycleStatus,
            ApprovalGates   = updatedGates,
            Timestamps      = existing.Timestamps with { LastRunAt = now },
        };
    }

    private static string BuildHumanProofSummary(
        PlanTaskProofRequirement requirement,
        string? resolvedBy,
        string? note)
    {
        var identity = string.IsNullOrWhiteSpace(resolvedBy) ? "the human reviewer" : resolvedBy;
        var attestation = string.IsNullOrWhiteSpace(note)
            ? "The checkpoint was explicitly approved."
            : note.Trim();
        return $"{identity} confirmed: {requirement.Description} {attestation}";
    }

    /// <summary>
    /// Auto-transitions pending or stale validation nodes to <see cref="PlanValidationStatus.Ready"/>
    /// when all of their prerequisite tasks (<see cref="PlanValidationNode.AfterTaskIds"/>) have
    /// reached a terminal status. Called automatically by <see cref="ApplyStepAccepted"/> so that
    /// validation readiness is re-evaluated every time a task completes.
    /// </summary>
    internal static Plan ApplyReadyValidations(Plan plan)
    {
        if (plan.Validations is not { Count: > 0 }) return plan;

        var readinessStates = PlanValidationReadinessEvaluator.Evaluate(plan);
        var readyIds = readinessStates
            .Where(state => state.IsReady)
            .Select(state => state.ValidationId)
            .ToHashSet(StringComparer.Ordinal);

        if (readyIds.Count == 0) return plan;

        var updated = plan.Validations.Select(validation =>
            readyIds.Contains(validation.ValidationId) &&
            validation.Status is PlanValidationStatus.Pending or PlanValidationStatus.Stale
                ? validation with { Status = PlanValidationStatus.Ready }
                : validation).ToArray();

        return ReferenceEquals(plan.Validations, updated) ? plan : plan with { Validations = updated };
    }

    internal static Plan ApplyValidationReady(Plan existing, string validationId)
    {
        var validations = existing.Validations ?? [];
        if (!validations.Any(validation =>
                string.Equals(validation.ValidationId, validationId, StringComparison.Ordinal) &&
                validation.Status is PlanValidationStatus.Pending or PlanValidationStatus.Stale))
            return existing;
        return existing with
        {
            Validations = validations.Select(validation =>
                string.Equals(validation.ValidationId, validationId, StringComparison.Ordinal)
                    ? validation with { Status = PlanValidationStatus.Ready }
                    : validation).ToArray(),
        };
    }

    internal static Plan ApplyValidationStarted(Plan existing, string validationId)
    {
        var validations = existing.Validations ?? [];
        if (!validations.Any(validation =>
                string.Equals(validation.ValidationId, validationId, StringComparison.Ordinal) &&
                validation.Status == PlanValidationStatus.Ready))
            return existing;
        var now = DateTimeOffset.UtcNow;
        return existing with
        {
            Validations = validations.Select(validation =>
                string.Equals(validation.ValidationId, validationId, StringComparison.Ordinal)
                    ? validation with
                    {
                        Status = PlanValidationStatus.Validating,
                        StartedAt = now,
                        CompletedAt = null,
                        Summary = null,
                        Evidence = null,
                    }
                    : validation).ToArray(),
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
    }

    internal static Plan ApplyValidationResult(
        Plan existing,
        string validationId,
        bool passed,
        string summary,
        IReadOnlyList<string> evidence,
        string? validatedCommit)
    {
        var validations = existing.Validations ?? [];
        if (!validations.Any(validation =>
                string.Equals(validation.ValidationId, validationId, StringComparison.Ordinal) &&
                validation.Status is PlanValidationStatus.Ready or PlanValidationStatus.Validating))
            return existing;
        var now = DateTimeOffset.UtcNow;
        var updated = existing with
        {
            Validations = validations.Select(validation =>
                string.Equals(validation.ValidationId, validationId, StringComparison.Ordinal)
                    ? validation with
                    {
                        Status = passed ? PlanValidationStatus.Passed : PlanValidationStatus.Failed,
                        CompletedAt = now,
                        ValidatedCommit = validatedCommit,
                        Summary = summary,
                        Evidence = evidence,
                    }
                    : validation).ToArray(),
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
        if (!passed)
            return ApplyBlocked(updated, blockedTaskId: null);
        return updated.Tasks.All(task =>
                   task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded) &&
               PlanValidationReadinessEvaluator.AllRequiredPassed(updated)
            ? ApplyCompleted(updated)
            : updated;
    }

    /// <summary>
    /// Converts a validation whose only unresolved evidence is human-observable into the normal
    /// approval-checkpoint workflow. The validation remains pending and is rerun after approval,
    /// so human attestation supplements rather than bypasses the independent audit.
    /// </summary>
    internal static Plan ApplyValidationHumanReviewRequired(
        Plan existing,
        string validationId,
        string summary,
        IReadOnlyList<string> evidence,
        string? validatedCommit,
        IReadOnlyList<PlanTaskProofRequirement> proofRequirements)
    {
        var validations = existing.Validations ?? [];
        var validation = validations.FirstOrDefault(candidate =>
            string.Equals(candidate.ValidationId, validationId, StringComparison.Ordinal) &&
            candidate.Status is PlanValidationStatus.Ready or PlanValidationStatus.Validating);
        if (validation is null || proofRequirements.Count == 0)
            return existing;

        var normalizedProofRequirements = NormalizeValidationHumanProofRequirements(
            proofRequirements,
            out _,
            out _);
        var baseGateId = $"{validationId}-HUMAN-PROOF";
        var gateId = baseGateId;
        for (var suffix = 2; existing.ApprovalGates.Any(gate =>
                 string.Equals(gate.GateId, gateId, StringComparison.Ordinal)); suffix++)
            gateId = $"{baseGateId}-{suffix}";

        var now = DateTimeOffset.UtcNow;
        var gate = new PlanApprovalGate(
            GateId: gateId,
            Message: $"Review the human-observable evidence needed to complete “{validation.Title}”.",
            AfterTaskIds: validation.AfterTaskIds,
            BeforeTaskIds: validation.BeforeTaskIds,
            Status: PlanGateStatus.Pending,
            PlanRevision: existing.Revision,
            PresentationAnchor: $"validation:{validationId}",
            ProofRequirements: normalizedProofRequirements,
            AfterTaskIdsSpecified: true,
            BeforeTaskIdsSpecified: true,
            Question: PlanProofCapabilityPolicy.BuildHumanQuestion(normalizedProofRequirements)
                      ?? $"Does the human-observable evidence for {validation.Title} pass?");

        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            ApprovalGates = [..existing.ApprovalGates, gate],
            Validations = validations.Select(candidate =>
                string.Equals(candidate.ValidationId, validationId, StringComparison.Ordinal)
                    ? candidate with
                    {
                        Status = PlanValidationStatus.Pending,
                        StartedAt = null,
                        CompletedAt = null,
                        ValidatedCommit = validatedCommit,
                        Summary = summary,
                        Evidence = evidence,
                    }
                    : candidate).ToArray(),
            Progress = existing.Progress with { ExecutingTaskId = null },
            InterruptionData = null,
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
    }

    internal static Plan ApplyValidationStale(Plan existing, string validationId, string reason)
    {
        var validations = existing.Validations ?? [];
        if (!validations.Any(validation =>
                string.Equals(validation.ValidationId, validationId, StringComparison.Ordinal) &&
                validation.Status == PlanValidationStatus.Passed))
            return existing;
        return existing with
        {
            Validations = validations.Select(validation =>
                string.Equals(validation.ValidationId, validationId, StringComparison.Ordinal)
                    ? validation with
                    {
                        Status = PlanValidationStatus.Stale,
                        Summary = reason,
                    }
                    : validation).ToArray(),
        };
    }

    /// <summary>
    /// Transitions a failed validation back to <see cref="PlanValidationStatus.Ready"/> for retry.
    /// Distinguishes evidence repair (missing envelope, parse failure) from a genuinely failed
    /// contract. The commit produced by the prerequisite tasks is preserved; only the validation
    /// evidence is cleared for a fresh attempt.
    /// </summary>
    internal static Plan ApplyValidationRetry(Plan existing, string validationId)
    {
        var validations = existing.Validations ?? [];
        if (!validations.Any(validation =>
                string.Equals(validation.ValidationId, validationId, StringComparison.Ordinal) &&
                validation.Status == PlanValidationStatus.Failed))
            return existing;

        var now = DateTimeOffset.UtcNow;
        var updated = existing with
        {
            Validations = validations.Select(validation =>
                string.Equals(validation.ValidationId, validationId, StringComparison.Ordinal)
                    ? validation with
                    {
                        Status = PlanValidationStatus.Ready,
                        StartedAt = null,
                        CompletedAt = null,
                        Summary = null,
                        Evidence = null,
                    }
                    : validation).ToArray(),
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };

        // Unblock the plan if it was blocked solely due to this failed validation.
        if (updated.LifecycleStatus == PlanLifecycleStatus.Blocked)
            updated = updated with { LifecycleStatus = PlanLifecycleStatus.Executing };

        return updated;
    }

    /// <summary>
    /// Inserts one bounded repair task after the work covered by a failed validation. Completed
    /// tasks and commits remain accepted. The validation becomes pending behind the repair task
    /// and therefore reruns automatically when that task is accepted.
    /// </summary>
    internal static Plan ApplyValidationRepairRequested(Plan existing, string validationId)
    {
        var validation = (existing.Validations ?? []).FirstOrDefault(candidate =>
            string.Equals(candidate.ValidationId, validationId, StringComparison.Ordinal) &&
            candidate.Status == PlanValidationStatus.Failed);
        if (validation is null || existing.LifecycleStatus != PlanLifecycleStatus.Blocked)
            return existing;

        var repairNumber = 1;
        string repairTaskId;
        do
        {
            repairTaskId = $"{validationId}-FIX-{repairNumber:000}";
            repairNumber++;
        } while (existing.Tasks.Any(task =>
                     string.Equals(task.TaskId, repairTaskId, StringComparison.Ordinal)));

        var failedEvidence = (validation.Evidence ?? [])
            .Where(item => item.StartsWith("[FAIL] ", StringComparison.Ordinal))
            .ToArray();
        var evidenceText = failedEvidence.Length == 0
            ? validation.Summary ?? "The validation failed without assertion-specific evidence."
            : string.Join("\n", failedEvidence);
        var repairTask = new PlanTask(
            repairTaskId,
            $"Repair validation failure: {validation.Title}",
            "A non-mutating plan validation found a real defect in the accumulated implementation. " +
            "Preserve all accepted work, inspect the current repository, implement the smallest complete correction, " +
            "add regression coverage for the failed assertion, and return the normal committed task handoff. " +
            "SquadDash will automatically rerun the validation after this repair is accepted.\n\n" +
            $"Validation summary: {validation.Summary ?? "No summary was recorded."}\n\n" +
            "Failed assertion evidence:\n" + evidenceText,
            validation.AfterTaskIds.Distinct(StringComparer.Ordinal).ToArray(),
            "high",
            PlanTaskStatus.Pending,
            AgentRoutingMode: "generic",
            GenericAgentReason:
                "This host-created repair may cross the contracts joined by the failed validation and has no preapproved single-specialist assignment.",
            DisplayStepLabel: $"Validation Repair {repairNumber - 1}");

        var beforeIds = validation.BeforeTaskIds.ToHashSet(StringComparer.Ordinal);
        var indexedTasks = existing.Tasks.Select((task, index) => (task, index)).ToArray();
        var insertionIndex = indexedTasks
            .Where(entry => beforeIds.Contains(entry.task.TaskId))
            .Select(entry => entry.index)
            .DefaultIfEmpty(existing.Tasks.Count)
            .Min();
        var tasks = existing.Tasks.ToList();
        tasks.Insert(insertionIndex, repairTask);

        var updatedValidation = validation with
        {
            AfterTaskIds = validation.AfterTaskIds.Append(repairTaskId).ToArray(),
            Status = PlanValidationStatus.Pending,
            StartedAt = null,
            CompletedAt = null,
        };
        var now = DateTimeOffset.UtcNow;
        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = tasks,
            Validations = existing.Validations!.Select(candidate =>
                string.Equals(candidate.ValidationId, validationId, StringComparison.Ordinal)
                    ? updatedValidation
                    : candidate).ToArray(),
            Progress = new PlanProgress(
                tasks.Count(task => task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded),
                tasks.Count),
            InterruptionData = null,
            Timestamps = existing.Timestamps with { InterruptedAt = null, LastRunAt = now },
        };
    }

    /// <summary>
    /// Detects completed validation verdicts whose covered outputs have changed (i.e., the task
    /// producing the output was reopened or re-accepted with new work) and marks them
    /// <see cref="PlanValidationStatus.Stale"/>. Called at both transitions so stale verdicts
    /// disappear immediately and remain restart-safe.
    /// </summary>
    internal static Plan InvalidateCoveredValidations(Plan plan, IReadOnlySet<string>? changedTaskIds = null)
    {
        if (plan.Validations is not { Count: > 0 } || changedTaskIds is not { Count: > 0 })
            return plan;

        var anyStale = false;
        var updated = plan.Validations.Select(validation =>
        {
            if (validation.Status is not (PlanValidationStatus.Passed or PlanValidationStatus.Failed))
                return validation;
            var covered = validation.AfterTaskIds.Any(changedTaskIds.Contains);
            if (!covered) return validation;
            anyStale = true;
            return validation with
            {
                Status = PlanValidationStatus.Stale,
                Summary = "Covered output changed after validation passed.",
            };
        }).ToArray();

        return anyStale ? plan with { Validations = updated } : plan;
    }

    /// <summary>
    /// Sends one or more completed tasks at an awaiting approval boundary back for another
    /// host-owned attempt. Previous accepted-result provenance is appended to the immutable
    /// attempt history; the current result fields are cleared so normal scheduling can select
    /// the task again. Approved boundaries are deliberately ineligible for this transition.
    /// </summary>
    internal static Plan ApplyGateReworkRequested(
        Plan existing,
        string gateId,
        IReadOnlyCollection<string> taskIds,
        string instructions)
    {
        if (taskIds.Count == 0 || string.IsNullOrWhiteSpace(instructions)) return existing;
        var gate = existing.ApprovalGates.FirstOrDefault(candidate =>
            string.Equals(candidate.GateId, gateId, StringComparison.Ordinal));
        if (gate is null || gate.Status != PlanGateStatus.AwaitingApproval) return existing;

        var targetIds = taskIds.ToHashSet(StringComparer.Ordinal);
        if (targetIds.Any(id => !gate.AfterTaskIds.Contains(id, StringComparer.Ordinal)))
            return existing;
        if (targetIds.Any(id => !existing.Tasks.Any(task =>
                string.Equals(task.TaskId, id, StringComparison.Ordinal) &&
                task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Partial)))
            return existing;

        var updatedTasks = existing.Tasks.Select(task =>
        {
            if (!targetIds.Contains(task.TaskId)) return task;
            var priorAttempt = new PlanTaskAttempt(
                task.Status,
                task.Commit,
                task.CompletedAt,
                task.CompletionSummary,
                "changes-requested",
                instructions.Trim(),
                task.CompletionSummaryItems);
            return task with
            {
                Status = PlanTaskStatus.Pending,
                Commit = null,
                CompletedAt = null,
                CompletionSummary = null,
                CompletionSummaryItems = null,
                CompletionKind = null,
                EvaluatedCommit = null,
                NoOpEvidence = null,
                AttemptHistory = (task.AttemptHistory ?? []).Append(priorAttempt).ToArray(),
            };
        }).ToArray();

        var now = DateTimeOffset.UtcNow;
        var updatedGate = gate with
        {
            Status = PlanGateStatus.Pending,
            RequestedAt = null,
            NotifiedAt = null,
            ResolvedAt = null,
            ResolutionNote = null,
            ResolvedBy = null,
            ProofEvidence = null,
            ReworkCount = gate.ReworkCount + 1,
            LastReworkRequestedAt = now,
            LastReworkInstructions = instructions.Trim(),
        };
        var updatedGates = existing.ApprovalGates
            .Select(candidate => string.Equals(candidate.GateId, gateId, StringComparison.Ordinal)
                ? updatedGate
                : candidate)
            .ToArray();
        var completedCount = updatedTasks.Count(task =>
            task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded);

        var updated = existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = updatedTasks,
            ApprovalGates = updatedGates,
            Progress = new PlanProgress(completedCount, updatedTasks.Length),
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };

        // Reopening an accepted task immediately invalidates every verdict that was based on
        // that task's previous output. Do this in the same immutable transition so live viewers
        // can never observe a pending task beside a still-passed dependent validation.
        return InvalidateCoveredValidations(updated, targetIds);
    }

    /// <summary>
    /// Records direct conversational work performed while a plan remains paused for human
    /// review. This deliberately leaves task, gate, progress, and lifecycle state unchanged;
    /// the next host-owned assessment uses the activity as context and validates repository
    /// evidence before any plan work is accepted or resumed.
    /// </summary>
    internal static Plan ApplyManualReviewActivity(
        Plan existing,
        IReadOnlyCollection<string> taskIds,
        string summary,
        DateTimeOffset? recordedAt = null)
    {
        if (taskIds.Count == 0 || string.IsNullOrWhiteSpace(summary)) return existing;
        var targetIds = taskIds.ToHashSet(StringComparer.Ordinal);
        if (targetIds.Any(id => !PlanReviewActivityResponseParser.IsActiveTarget(existing, id)))
            return existing;

        var activity = new PlanTaskReviewActivity(
            PlanReviewActivityKind.ManualCorrection,
            summary.Trim(),
            recordedAt ?? DateTimeOffset.UtcNow);
        var changed = false;
        var tasks = existing.Tasks.Select(task =>
        {
            if (!targetIds.Contains(task.TaskId)) return task;
            changed = true;
            return task with
            {
                ReviewActivity = (task.ReviewActivity ?? []).Append(activity).ToArray(),
            };
        }).ToArray();
        return changed ? existing with { Tasks = tasks } : existing;
    }

    /// <summary>
    /// Starts a bounded correction at an interrupted task and durably captures the complete
    /// non-host-owned worktree. Later completion checks compare against this baseline instead of
    /// treating unrelated files that were already present as task output.
    /// </summary>
    internal static Plan ApplyRecoveryCorrectionStarted(
        Plan existing,
        string taskId,
        string baselineCommit,
        PlanRecoveryRepositorySnapshot repositorySnapshot,
        DateTimeOffset requestedAt)
    {
        var interruption = existing.InterruptionData;
        var evidence = interruption?.TaskCommitEvidence;
        if (existing.LifecycleStatus is not (PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked) ||
            interruption is null || evidence is null ||
            !string.Equals(interruption.InterruptedTaskId, taskId, StringComparison.Ordinal) ||
            !string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(baselineCommit))
            return existing;

        return existing with
        {
            InterruptionData = interruption with
            {
                RecoveryCorrection = new PlanRecoveryCorrectionContext(
                    baselineCommit.Trim(), requestedAt),
                RecoveryWorktreeBaseline = repositorySnapshot,
                LastCorrectionError = null,
            },
        };
    }

    /// <summary>
    /// Extends interrupted-task evidence after a bounded correction. An empty correction-commit
    /// list is a valid, explicit no-repository-change outcome; the prior evidence commit remains
    /// authoritative while deployment or other external work is recorded in the summary.
    /// </summary>
    internal static Plan ApplyRecoveryCorrectionEvidence(
        Plan existing,
        string taskId,
        string summary,
        string headCommit,
        IReadOnlyList<string> correctionCommits)
    {
        var interruption = existing.InterruptionData;
        var evidence = interruption?.TaskCommitEvidence;
        if (interruption?.RecoveryCorrection is null || evidence is null ||
            !string.Equals(interruption.InterruptedTaskId, taskId, StringComparison.Ordinal) ||
            !string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(summary))
            return existing;

        var normalizedCommits = correctionCommits
            .Where(commit => !string.IsNullOrWhiteSpace(commit))
            .Select(commit => commit.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedCommits.Length > 0 &&
            (string.IsNullOrWhiteSpace(headCommit) ||
             !string.Equals(normalizedCommits[^1], headCommit.Trim(), StringComparison.OrdinalIgnoreCase)))
            return existing;

        var combinedCommits = (evidence.Commits ??
                [new PlanEvidenceCommit(evidence.Commit, "task", "Original host-recorded task result.")])
            .Concat(normalizedCommits.Select(commit => new PlanEvidenceCommit(
                commit,
                "task",
                normalizedCommits.Length > 1
                    ? "One of multiple commits produced by the bounded correction; history was preserved."
                    : "Bounded correction requested from the recovery card.")))
            .ToArray();
        var terminalCommit = normalizedCommits.Length == 0
            ? evidence.Commit
            : headCommit.Trim();

        return existing with
        {
            InterruptionData = interruption with
            {
                TaskCommitEvidence = evidence with
                {
                    Commit = terminalCommit,
                    Summary = evidence.Summary + " Correction: " + summary.Trim(),
                    Verification = null,
                    Commits = combinedCommits,
                },
                RecoveryCorrection = null,
                LastCorrectionError = null,
            },
        };
    }

    internal static Plan ApplyRecoveryCorrectionFailure(
        Plan existing,
        string taskId,
        string error)
    {
        var interruption = existing.InterruptionData;
        if (interruption?.RecoveryCorrection is null ||
            interruption.TaskCommitEvidence is not { } evidence ||
            !string.Equals(interruption.InterruptedTaskId, taskId, StringComparison.Ordinal) ||
            !string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(error))
            return existing;

        return existing with
        {
            InterruptionData = interruption with { LastCorrectionError = error.Trim() },
        };
    }

    /// <summary>
    /// Adds bounded work discovered during human review without withdrawing any accepted task
    /// result. The amendment becomes part of the reviewed side of the same gate, and validations
    /// covering the affected joined result are rescheduled after the amendment.
    /// </summary>
    internal static Plan ApplyGateAmendmentRequested(
        Plan existing,
        string gateId,
        IReadOnlyCollection<string>? relatedTaskIds,
        string title,
        string instructions)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(instructions)) return existing;
        var gate = existing.ApprovalGates.FirstOrDefault(candidate =>
            string.Equals(candidate.GateId, gateId, StringComparison.Ordinal));
        if (gate is null || gate.Status != PlanGateStatus.AwaitingApproval) return existing;

        var related = relatedTaskIds is { Count: > 0 }
            ? relatedTaskIds.Distinct(StringComparer.Ordinal).ToArray()
            : gate.AfterTaskIds.Distinct(StringComparer.Ordinal).ToArray();
        if (related.Length == 0 ||
            PlanApprovalBoundaryTargetPolicy.FindInvalidTargets(existing, gate, related).Length > 0)
            return existing;

        // An approval-boundary amendment is a graph insertion, not an independent sibling task.
        // Only the unstarted side of the boundary may be rewritten. Unrelated plan branches may
        // continue running, but accepted or active downstream history is immutable.
        var beforeIds = gate.BeforeTaskIds.ToHashSet(StringComparer.Ordinal);
        if (existing.Tasks
                .Where(task => beforeIds.Contains(task.TaskId))
                .Any(task => task.Status != PlanTaskStatus.Pending))
            return existing;

        var taskById = existing.Tasks.ToDictionary(task => task.TaskId, StringComparer.Ordinal);
        if (beforeIds.Any(id => !taskById.ContainsKey(id))) return existing;

        // Gates retain previously reviewed task IDs as durable evidence. Repeated amendments need
        // only the latest frontier, otherwise every amendment accumulates redundant ancestor edges.
        var reviewedIds = gate.AfterTaskIds
            .Where(taskById.ContainsKey)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var reviewedSet = reviewedIds.ToHashSet(StringComparer.Ordinal);
        bool IsAncestorOf(string possibleAncestor, string taskId)
        {
            var pending = new Stack<string>(taskById[taskId].DependsOn);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (pending.Count > 0)
            {
                var candidate = pending.Pop();
                if (!visited.Add(candidate)) continue;
                if (string.Equals(candidate, possibleAncestor, StringComparison.Ordinal)) return true;
                if (!taskById.TryGetValue(candidate, out var prerequisite)) continue;
                foreach (var dependency in prerequisite.DependsOn) pending.Push(dependency);
            }
            return false;
        }
        var reviewedFrontier = reviewedIds
            .Where(candidate => !reviewedIds.Any(other =>
                !string.Equals(candidate, other, StringComparison.Ordinal) &&
                IsAncestorOf(candidate, other)))
            .ToArray();
        if (reviewedFrontier.Length == 0) return existing;

        var amendmentNumber = 1;
        string amendmentId;
        do
        {
            amendmentId = $"{existing.PlanId}-AMD-{amendmentNumber:000}";
            amendmentNumber++;
        } while (existing.Tasks.Any(task => string.Equals(task.TaskId, amendmentId, StringComparison.Ordinal)));

        var amendment = new PlanTask(
            amendmentId,
            title.Trim(),
            "This is additional work requested at a human approval boundary. Preserve the accepted " +
            "results of the tasks below; inspect the current repository because the user may already " +
            "have implemented part of this amendment during the approval pause. Complete only the " +
            "remaining bounded work, integrate it with the accumulated result, and return normal task " +
            $"handoff evidence. Requested amendment: {instructions.Trim().ReplaceLineEndings(" ")}",
            reviewedFrontier,
            "high",
            PlanTaskStatus.Pending,
            AgentRoutingMode: "generic",
            GenericAgentReason: "This user-authored boundary amendment may span accepted task contracts and has no preapproved roster assignment.",
            AmendmentGateId: gateId);

        var indexedTasks = existing.Tasks
            .Select((task, index) => (task, index))
            .ToArray();
        var insertionIndex = beforeIds.Count > 0
            ? indexedTasks.Where(entry => beforeIds.Contains(entry.task.TaskId))
                .Min(entry => entry.index)
            : indexedTasks.Where(entry => reviewedSet.Contains(entry.task.TaskId))
                .Max(entry => entry.index) + 1;
        var now = DateTimeOffset.UtcNow;
        var updatedTasks = existing.Tasks
            .Select(task =>
            {
                if (beforeIds.Contains(task.TaskId))
                {
                    return task with
                    {
                        DependsOn = task.DependsOn
                            .Where(id => !reviewedSet.Contains(id))
                            .Append(amendmentId)
                            .Distinct(StringComparer.Ordinal)
                            .ToArray(),
                    };
                }
                return reviewedSet.Contains(task.TaskId) &&
                       task.Status == PlanTaskStatus.HumanReviewRequired
                    ? CompleteImplementationBeforeMovedGate(task, now)
                    : task;
            })
            .ToList();
        updatedTasks.Insert(insertionIndex, amendment);
        updatedTasks = AssignDisplayStepLabels(existing, updatedTasks).ToList();
        var updatedGate = gate with
        {
            AfterTaskIds = gate.AfterTaskIds.Append(amendmentId).Distinct(StringComparer.Ordinal).ToArray(),
            PresentationAnchor = $"task-after:{amendmentId}",
            Status = PlanGateStatus.Pending,
            RequestedAt = null,
            NotifiedAt = null,
            ResolvedAt = null,
            ResolutionNote = null,
            ResolvedBy = null,
            ProofEvidence = null,
            ReworkCount = gate.ReworkCount + 1,
            LastReworkRequestedAt = now,
            LastReworkInstructions = instructions.Trim(),
        };
        var updatedGates = existing.ApprovalGates
            .Select(candidate => string.Equals(candidate.GateId, gateId, StringComparison.Ordinal)
                ? updatedGate
                : candidate)
            .ToArray();

        var affected = gate.AfterTaskIds.ToHashSet(StringComparer.Ordinal);
        var updatedValidations = existing.Validations?.Select(validation =>
        {
            if (!validation.AfterTaskIds.Any(affected.Contains)) return validation;
            return validation with
            {
                AfterTaskIds = validation.AfterTaskIds.Append(amendmentId)
                    .Distinct(StringComparer.Ordinal).ToArray(),
                Status = PlanValidationStatus.Pending,
                StartedAt = null,
                CompletedAt = null,
                ValidatedCommit = null,
                Summary = null,
                Evidence = null,
            };
        }).ToArray();

        var preliminary = existing with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = updatedTasks,
            ApprovalGates = updatedGates,
            Validations = updatedValidations,
            Progress = new PlanProgress(
                updatedTasks.Count(task => task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded),
                updatedTasks.Count(task => task.Status != PlanTaskStatus.Superseded)),
            InterruptionData = null,
            Timestamps = existing.Timestamps with
            {
                InterruptedAt = null,
                CompletedAt = null,
                LastRunAt = now,
            },
        };
        var revisedGroup = PendingDecomposePlanAdapter.FromPlan(preliminary).Group;
        var revision = PendingDecomposePlanStore.ComputeRevision(revisedGroup);
        return preliminary with
        {
            Revision = revision,
            HostRevision = revision,
            ApprovalGates = preliminary.ApprovalGates
                .Select(candidate => candidate with { PlanRevision = revision })
                .ToArray(),
        };
    }

    private static PlanTask CompleteImplementationBeforeMovedGate(
        PlanTask task,
        DateTimeOffset completedAt) =>
        task with
        {
            Status = PlanTaskStatus.Complete,
            Commit = task.Commit ?? task.Handoff?.Commit,
            CompletedAt = task.CompletedAt ?? task.Handoff?.SubmittedAt ?? completedAt,
            CompletionSummary = task.CompletionSummary ?? task.Handoff?.Summary ??
                "Implementation completed before its human-review gate moved to an amendment.",
            CompletionSummaryItems = task.CompletionSummaryItems ?? task.Handoff?.CompletedWork,
            CompletionKind = task.CompletionKind ?? task.Handoff?.CompletionKind,
            EvaluatedCommit = task.EvaluatedCommit ?? task.Handoff?.EvaluatedCommit,
            NoOpEvidence = task.NoOpEvidence ?? task.Handoff?.NoOpEvidence,
        };

    /// <summary>
    /// Before execution starts, labels follow the current plan order. Once execution has started,
    /// every existing label is durable history; newly inserted tasks receive lowercase suffixes
    /// without renumbering any existing task.
    /// </summary>
    internal static IReadOnlyList<PlanTask> AssignDisplayStepLabels(
        Plan existing,
        IReadOnlyList<PlanTask> reorderedTasks)
    {
        if (existing.Timestamps.StartedAt is null)
        {
            return reorderedTasks.Select((task, index) => task with
            {
                DisplayStepLabel = (index + 1).ToString(),
            }).ToArray();
        }

        var originalById = existing.Tasks
            .Select((task, index) => (task.TaskId, Label: task.DisplayStepLabel ?? (index + 1).ToString()))
            .ToDictionary(entry => entry.TaskId, entry => entry.Label, StringComparer.Ordinal);
        var labels = new string?[reorderedTasks.Count];
        for (var index = 0; index < reorderedTasks.Count; index++)
        {
            var task = reorderedTasks[index];
            if (originalById.TryGetValue(task.TaskId, out var fixedLabel))
                labels[index] = fixedLabel;
        }

        var usedLabels = labels
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Select(label => label!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var segmentStart = 0;
        while (segmentStart < reorderedTasks.Count)
        {
            if (labels[segmentStart] is not null)
            {
                segmentStart++;
                continue;
            }

            var segmentEnd = segmentStart;
            while (segmentEnd + 1 < reorderedTasks.Count && labels[segmentEnd + 1] is null)
                segmentEnd++;

            var previousNumber = 0;
            var previousSuffix = string.Empty;
            var nextNumber = 0;
            var nextSuffix = string.Empty;
            var hasPrevious = segmentStart > 0 &&
                              TryParseDisplayStepLabel(
                                  labels[segmentStart - 1], out previousNumber, out previousSuffix);
            var hasNext = segmentEnd + 1 < reorderedTasks.Count &&
                          TryParseDisplayStepLabel(
                              labels[segmentEnd + 1], out nextNumber, out nextSuffix);
            var count = segmentEnd - segmentStart + 1;

            // Appending after the final plain numeric step has an unambiguous numeric sequence.
            if (!hasNext && hasPrevious && previousSuffix.Length == 0)
            {
                for (var offset = 0; offset < count; offset++)
                {
                    var candidateNumber = previousNumber + offset + 1;
                    var candidate = candidateNumber.ToString();
                    while (!usedLabels.Add(candidate))
                        candidate = (++candidateNumber).ToString();
                    labels[segmentStart + offset] = candidate;
                }
                segmentStart = segmentEnd + 1;
                continue;
            }

            var baseNumber = hasNext
                ? (nextSuffix.Length == 0 ? Math.Max(0, nextNumber - 1) : nextNumber)
                : hasPrevious
                    ? previousNumber
                    : 0;
            var suffixNumber = HighestUsedAlphabeticSuffix(usedLabels, baseNumber);
            for (var offset = 0; offset < count; offset++)
            {
                string candidate;
                do candidate = $"{baseNumber}{ToAlphabeticSuffix(++suffixNumber)}";
                while (!usedLabels.Add(candidate));
                labels[segmentStart + offset] = candidate;
            }
            segmentStart = segmentEnd + 1;
        }

        return reorderedTasks.Select((task, index) => task with
        {
            DisplayStepLabel = labels[index] ?? (index + 1).ToString(),
        }).ToArray();
    }

    private static string ToAlphabeticSuffix(int value)
    {
        var chars = new Stack<char>();
        do
        {
            value--;
            chars.Push((char)('a' + value % 26));
            value /= 26;
        } while (value > 0);
        return new string(chars.ToArray());
    }

    private static IReadOnlyList<string> AllocateAutomaticPrerequisiteLabels(
        IReadOnlyList<PlanTask> tasks,
        PlanTask origin,
        int count)
    {
        var originIndex = tasks.ToList().FindIndex(task =>
            string.Equals(task.TaskId, origin.TaskId, StringComparison.Ordinal));
        var originLabel = origin.DisplayStepLabel ?? (originIndex + 1).ToString();
        int baseNumber;
        if (TryParseDisplayStepLabel(originLabel, out var originNumber, out var originSuffix))
        {
            baseNumber = originSuffix.Length == 0 ? Math.Max(0, originNumber - 1) : originNumber;
        }
        else if (originIndex > 0 &&
                 TryParseDisplayStepLabel(tasks[originIndex - 1].DisplayStepLabel,
                     out var previousNumber, out _))
        {
            baseNumber = previousNumber;
        }
        else
        {
            baseNumber = Math.Max(0, originIndex);
        }

        var usedLabels = tasks
            .Select(task => task.DisplayStepLabel)
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Select(label => label!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var suffixNumber = HighestUsedAlphabeticSuffix(usedLabels, baseNumber);
        var result = new string[count];
        for (var index = 0; index < count; index++)
        {
            string candidate;
            do candidate = $"{baseNumber}{ToAlphabeticSuffix(++suffixNumber)}";
            while (!usedLabels.Add(candidate));
            result[index] = candidate;
        }
        return result;
    }

    private static int HighestUsedAlphabeticSuffix(IEnumerable<string> labels, int baseNumber)
    {
        var highest = 0;
        foreach (var label in labels)
        {
            if (!TryParseDisplayStepLabel(label, out var number, out var suffix) ||
                number != baseNumber || suffix.Length == 0)
                continue;
            highest = Math.Max(highest, AlphabeticSuffixToNumber(suffix));
        }
        return highest;
    }

    private static bool TryParseDisplayStepLabel(
        string? label,
        out int number,
        out string suffix)
    {
        number = 0;
        suffix = string.Empty;
        if (string.IsNullOrWhiteSpace(label)) return false;

        var value = label.Trim();
        var digitCount = 0;
        while (digitCount < value.Length && char.IsDigit(value[digitCount])) digitCount++;
        if (digitCount == 0 || !int.TryParse(value[..digitCount], out number)) return false;

        suffix = value[digitCount..].ToLowerInvariant();
        return suffix.All(character => character is >= 'a' and <= 'z');
    }

    private static int AlphabeticSuffixToNumber(string suffix)
    {
        var value = 0;
        foreach (var character in suffix.ToLowerInvariant())
            value = checked(value * 26 + character - 'a' + 1);
        return value;
    }

    internal static bool CanInsertTask(Plan plan, string targetTaskId, bool insertAfter)
    {
        var target = plan.Tasks.FirstOrDefault(task =>
            string.Equals(task.TaskId, targetTaskId, StringComparison.Ordinal));
        if (target is null || target.Status != PlanTaskStatus.Pending) return false;
        if (!insertAfter) return true;

        return plan.Tasks
            .Where(task => task.DependsOn.Contains(targetTaskId, StringComparer.Ordinal))
            .All(task => task.Status == PlanTaskStatus.Pending);
    }

    /// <summary>
    /// Inserts user-authored work into the still-mutable plan graph. This operation is valid while
    /// a different task is executing, but it never rewrites a task that has started or completed.
    /// </summary>
    internal static Plan ApplyTaskInserted(
        Plan existing,
        string targetTaskId,
        bool insertAfter,
        string title,
        string description)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(description) ||
            !CanInsertTask(existing, targetTaskId, insertAfter))
            return existing;

        var targetIndex = existing.Tasks.ToList().FindIndex(task =>
            string.Equals(task.TaskId, targetTaskId, StringComparison.Ordinal));
        if (targetIndex < 0) return existing;
        var target = existing.Tasks[targetIndex];
        var insertionNumber = 1;
        string insertionId;
        do
        {
            insertionId = $"{existing.PlanId}-INS-{insertionNumber:000}";
            insertionNumber++;
        } while (existing.Tasks.Any(task => string.Equals(task.TaskId, insertionId, StringComparison.Ordinal)));

        var insertion = new PlanTask(
            insertionId,
            title.Trim(),
            description.Trim(),
            insertAfter ? [targetTaskId] : target.DependsOn.ToArray(),
            "high",
            PlanTaskStatus.Pending,
            AgentRoutingMode: "generic",
            GenericAgentReason: "This task was added interactively after plan approval and has no preapproved roster assignment.");

        var immediateDependents = existing.Tasks
            .Where(task => task.DependsOn.Contains(targetTaskId, StringComparer.Ordinal))
            .Select(task => task.TaskId)
            .ToHashSet(StringComparer.Ordinal);
        var tasks = existing.Tasks.Select(task =>
        {
            if (!insertAfter && string.Equals(task.TaskId, targetTaskId, StringComparison.Ordinal))
                return task with { DependsOn = [insertionId] };
            if (insertAfter && immediateDependents.Contains(task.TaskId))
                return task with
                {
                    DependsOn = task.DependsOn
                        .Select(id => string.Equals(id, targetTaskId, StringComparison.Ordinal)
                            ? insertionId
                            : id)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray(),
                };
            return task;
        }).ToList();
        tasks.Insert(targetIndex + (insertAfter ? 1 : 0), insertion);
        tasks = AssignDisplayStepLabels(existing, tasks).ToList();

        IReadOnlyList<string> MoveBeforeBoundary(IReadOnlyList<string> ids) =>
            ids.Select(id => string.Equals(id, targetTaskId, StringComparison.Ordinal) ? insertionId : id)
                .Distinct(StringComparer.Ordinal).ToArray();
        var gates = existing.ApprovalGates.Select(gate =>
        {
            if (!insertAfter && gate.BeforeTaskIds.Contains(targetTaskId, StringComparer.Ordinal))
                return gate with { BeforeTaskIds = MoveBeforeBoundary(gate.BeforeTaskIds) };
            if (insertAfter && gate.AfterTaskIds.Contains(targetTaskId, StringComparer.Ordinal))
            {
                var anchor = string.Equals(gate.PresentationAnchor, $"task-after:{targetTaskId}", StringComparison.Ordinal)
                    ? $"task-after:{insertionId}"
                    : gate.PresentationAnchor;
                return gate with
                {
                    AfterTaskIds = gate.AfterTaskIds.Append(insertionId)
                        .Distinct(StringComparer.Ordinal).ToArray(),
                    PresentationAnchor = anchor,
                };
            }
            return gate;
        }).ToArray();

        var validations = existing.Validations?.Select(validation =>
        {
            if (!insertAfter && validation.BeforeTaskIds.Contains(targetTaskId, StringComparer.Ordinal))
                return validation with
                {
                    BeforeTaskIds = MoveBeforeBoundary(validation.BeforeTaskIds),
                    Status = PlanValidationStatus.Pending,
                    StartedAt = null,
                    CompletedAt = null,
                    ValidatedCommit = null,
                    Summary = null,
                    Evidence = null,
                };
            if (insertAfter && validation.AfterTaskIds.Contains(targetTaskId, StringComparer.Ordinal))
                return validation with
                {
                    AfterTaskIds = validation.AfterTaskIds.Append(insertionId)
                        .Distinct(StringComparer.Ordinal).ToArray(),
                    Status = PlanValidationStatus.Pending,
                    StartedAt = null,
                    CompletedAt = null,
                    ValidatedCommit = null,
                    Summary = null,
                    Evidence = null,
                };
            return validation;
        }).ToArray();

        var preliminary = existing with
        {
            Tasks = tasks,
            ApprovalGates = gates,
            Validations = validations,
            Progress = new PlanProgress(
                tasks.Count(task => task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded),
                tasks.Count(task => task.Status != PlanTaskStatus.Superseded),
                existing.Progress.ExecutingTaskId),
            Timestamps = existing.Timestamps with { LastRunAt = DateTimeOffset.UtcNow },
        };
        var revision = PendingDecomposePlanStore.ComputeRevision(
            PendingDecomposePlanAdapter.FromPlan(preliminary).Group);
        return preliminary with
        {
            Revision = revision,
            HostRevision = revision,
            ApprovalGates = preliminary.ApprovalGates
                .Select(gate => gate with { PlanRevision = revision }).ToArray(),
        };
    }

    /// <summary>
    /// Repairs a legacy gate response that reopened accepted tasks before the host could express
    /// boundary amendments. This is valid only before a replacement attempt starts.
    /// </summary>
    internal static Plan ConvertUnstartedGateReworkToAmendment(
        Plan existing,
        string gateId,
        IReadOnlyCollection<string> reopenedTaskIds,
        string title,
        string instructions)
    {
        if (reopenedTaskIds.Count == 0) return existing;
        var ids = reopenedTaskIds.ToHashSet(StringComparer.Ordinal);
        var gate = existing.ApprovalGates.FirstOrDefault(candidate =>
            string.Equals(candidate.GateId, gateId, StringComparison.Ordinal));
        if (gate is null || ids.Any(id => !gate.AfterTaskIds.Contains(id, StringComparer.Ordinal)))
            return existing;

        var invalid = existing.Tasks.Where(task => ids.Contains(task.TaskId)).Any(task =>
            task.Status != PlanTaskStatus.Pending ||
            task.AttemptHistory is not { Count: > 0 } history ||
            history[^1].Disposition != "changes-requested");
        if (invalid) return existing;

        var restoredTasks = existing.Tasks.Select(task =>
        {
            if (!ids.Contains(task.TaskId)) return task;
            var history = task.AttemptHistory!;
            var accepted = history[^1];
            return task with
            {
                Status = accepted.Status,
                Commit = accepted.Commit,
                CompletedAt = accepted.CompletedAt,
                CompletionSummary = accepted.Summary,
                CompletionSummaryItems = accepted.CompletedWork,
                AttemptHistory = history.Count == 1 ? null : history.Take(history.Count - 1).ToArray(),
            };
        }).ToArray();
        var restoredGate = gate with
        {
            Status = PlanGateStatus.AwaitingApproval,
            ReworkCount = Math.Max(0, gate.ReworkCount - 1),
        };
        var restored = existing with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks = restoredTasks,
            ApprovalGates = existing.ApprovalGates.Select(candidate =>
                string.Equals(candidate.GateId, gateId, StringComparison.Ordinal) ? restoredGate : candidate).ToArray(),
            Progress = new PlanProgress(
                restoredTasks.Count(task => task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded),
                restoredTasks.Count(task => task.Status != PlanTaskStatus.Superseded)),
            InterruptionData = null,
            Timestamps = existing.Timestamps with { InterruptedAt = null },
        };
        return ApplyGateAmendmentRequested(restored, gateId, null, title, instructions);
    }

    /// <summary>
    /// Marks a gate as ready for approval without transitioning the plan to awaiting-approval.
    /// Sets the gate status to <see cref="PlanGateStatus.AwaitingApproval"/> and records
    /// <see cref="PlanApprovalGate.RequestedAt"/>, but keeps the plan in
    /// <see cref="PlanLifecycleStatus.Executing"/> so ungated tasks continue running.
    /// </summary>
    internal static Plan ApplyGateReady(Plan existing, string gateId)
    {
        var gate = existing.ApprovalGates.FirstOrDefault(g =>
            string.Equals(g.GateId, gateId, StringComparison.Ordinal));
        if (gate is null || gate.Status != PlanGateStatus.Pending) return existing;

        var now = DateTimeOffset.UtcNow;
        var updatedGate = gate with
        {
            Status = PlanGateStatus.AwaitingApproval,
            RequestedAt = now,
            NotifiedAt = gate.NotifiedAt ?? now,
        };
        var updatedGates = existing.ApprovalGates
            .Select(g => string.Equals(g.GateId, gateId, StringComparison.Ordinal) ? updatedGate : g)
            .ToList<PlanApprovalGate>();

        // Keep lifecycle as Executing — the loop continues with ungated work
        return existing with
        {
            ApprovalGates = updatedGates,
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
    }

    /// <summary>
    /// Clears a generic interruption while handing accepted work or a passed validation off to
    /// a ready human-approval boundary. The approval runtime immediately follows this transition
    /// and owns activation of the gate itself.
    /// </summary>
    internal static Plan ApplyApprovalBoundaryRecovery(Plan existing) => existing with
    {
        LifecycleStatus = PlanLifecycleStatus.Executing,
        InterruptionData = null,
        Progress = existing.Progress with { ExecutingTaskId = null },
    };

    /// <summary>
    /// Reconciles the durable approval boundary after a plan-content revision. A revised gate
    /// whose completed prerequisites still make it ready is activated in the same persisted
    /// write as the revision; a removed or moved boundary releases execution. Keeping this
    /// transition in the plan layer prevents a process exit between proposal acceptance and UI
    /// refresh from leaving an AwaitingApproval plan with no restorable awaiting gate.
    /// </summary>
    internal static Plan ApplyApprovalBoundaryAfterRevision(Plan existing)
    {
        if (existing.LifecycleStatus != PlanLifecycleStatus.AwaitingApproval ||
            existing.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval))
            return existing;

        var readyPendingGateIds = ApprovalGateReadinessEvaluator.EvaluateGates(existing)
            .Where(state => state.IsReady)
            .Select(state => state.GateId)
            .Where(gateId => existing.ApprovalGates.Any(gate =>
                string.Equals(gate.GateId, gateId, StringComparison.Ordinal) &&
                gate.Status == PlanGateStatus.Pending))
            .ToArray();

        if (readyPendingGateIds.Length > 0)
            return ApplyFullStopAtGates(existing, readyPendingGateIds);

        return PlanExecutionBoundaryPolicy.ShouldReleaseApprovalBoundaryAfterRevision(existing)
            ? ApplyApprovalBoundaryRecovery(existing)
            : existing;
    }

    /// <summary>
    /// Resolves all provided ready gate IDs at once and transitions to
    /// <see cref="PlanLifecycleStatus.AwaitingApproval"/> only when used as a full-stop boundary.
    /// Each gate in <paramref name="readyGateIds"/> that is in
    /// <see cref="PlanGateStatus.Pending"/> is moved to <see cref="PlanGateStatus.AwaitingApproval"/>.
    /// The plan lifecycle transitions to AwaitingApproval and clears ExecutingTaskId.
    /// </summary>
    internal static Plan ApplyFullStopAtGates(Plan existing, IReadOnlyList<string> readyGateIds)
    {
        if (readyGateIds.Count == 0) return existing;

        var readySet = readyGateIds.ToHashSet(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        var updatedGates = existing.ApprovalGates.Select(g =>
        {
            if (!readySet.Contains(g.GateId) || g.Status != PlanGateStatus.Pending) return g;
            return g with
            {
                Status = PlanGateStatus.AwaitingApproval,
                RequestedAt = now,
                NotifiedAt = g.NotifiedAt ?? now,
            };
        }).ToList<PlanApprovalGate>();

        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            ApprovalGates = updatedGates,
            Progress = existing.Progress with { ExecutingTaskId = null },
            InterruptionData = null,
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Counts completed and total items to build a <see cref="PlanProgress"/>.</summary>
    internal static PlanProgress BuildProgress(
        IReadOnlyList<TaskItem> items,
        string?                 executingTaskId)
    {
        int completed = items.Count(i => i.IsChecked || i.IsSuperseded);
        return new PlanProgress(
            CompletedCount:  completed,
            TotalCount:      items.Count,
            ExecutingTaskId: executingTaskId);
    }

    /// <summary>
    /// Counts completed tasks from a <see cref="PlanTask"/> list to build a <see cref="PlanProgress"/>.
    /// Used by <see cref="RepairInconsistentState"/> where <see cref="TaskItem"/> data is unavailable.
    /// </summary>
    internal static PlanProgress BuildProgress(
        IReadOnlyList<PlanTask> tasks,
        string?                 executingTaskId)
    {
        var completed = tasks.Count(t =>
            t.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded);
        return new PlanProgress(
            CompletedCount:  completed,
            TotalCount:      tasks.Count,
            ExecutingTaskId: executingTaskId);
    }

    /// <summary>
    /// Detects and repairs impossible plan state combinations that can arise from
    /// interrupted writes. Called on load to ensure the PlanStore is self-consistent.
    /// Safe to call on already-consistent plans — returns the input unchanged when no repair is needed.
    /// </summary>
    /// <remarks>
    /// Repair cases are checked in priority order; the first match is repaired and returned.
    /// Interrupted plans are modified only when every terminal requirement is already satisfied;
    /// ordinary interrupted and blocked plans retain their dedicated recovery flows.
    /// </remarks>
    internal static Plan RepairInconsistentState(Plan plan, IReadOnlyList<TaskItem>? currentItems = null)
    {
        plan = RepairMissingAutomaticPrerequisiteOrigins(plan);
        plan = RepairLegacyAutomaticPrerequisiteLabels(plan);
        plan = RepairLegacyAutomaticPrerequisiteAssignments(plan);
        plan = RepairValidationHumanProofGateSchema(plan);
        plan = RepairLegacyAmendmentTopology(plan);
        plan = RepairLegacyAmendmentReviewFrontier(plan);
        plan = RepairLegacyAmendmentDisplayLabels(plan);
        plan = RepairContradictoryRecoveryAcceptance(plan);
        plan = RepairLostPlanRevisionReopen(plan);
        plan = RepairPausedPreflightBypassInterruption(plan);
        plan = RepairInterruptedMissingTaskIdentity(plan);
        plan = RepairLegacyImplicitHumanProofApproval(plan);
        plan = RepairTasklessAcceptedWorkBoundary(plan);
        plan = RepairOrphanedTaskVerificationBoundary(plan);
        plan = RepairAwaitingApprovalPendingBoundary(plan);

        // A terminal plan cannot legitimately have a recovery action. This also repairs plans
        // written by the old final-acceptance/empty-runner race even when its generic stop reason
        // replaced the more specific accepted-work continuation evidence.
        if (plan.LifecycleStatus == PlanLifecycleStatus.Interrupted &&
            PlanExecutionBoundaryPolicy.IsReadyToComplete(plan))
            return ApplyCompleted(plan with { InterruptionData = null });

        // Never repair plans that have their own recovery flows.
        if (plan.LifecycleStatus is PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked)
            return plan;

        // Case A — Completed lifecycle with unfinished tasks.
        // tasks.md was not yet written when ApplyCompleted was saved (or vice versa).
        if (plan.LifecycleStatus == PlanLifecycleStatus.Completed &&
            plan.Tasks.Any(t => t.Status is PlanTaskStatus.Pending or PlanTaskStatus.Executing))
        {
            var repairedTasks = plan.Tasks
                .Select(t => t.Status is PlanTaskStatus.Pending or PlanTaskStatus.Executing
                    ? t with { Status = PlanTaskStatus.Complete }
                    : t)
                .ToList<PlanTask>();
            return plan with
            {
                Tasks    = repairedTasks,
                Progress = plan.Progress with { ExecutingTaskId = null },
            };
        }

        // Case B — Executing lifecycle but all tasks are terminal.
        // ApplyStepResult updated tasks.md for the final step but the PlanStore was not saved.
        if (plan.LifecycleStatus == PlanLifecycleStatus.Executing &&
            plan.Tasks.Count > 0 &&
            plan.Tasks.All(t => t.Status is PlanTaskStatus.Complete or PlanTaskStatus.Failed
                                           or PlanTaskStatus.Partial  or PlanTaskStatus.Superseded))
        {
            if (plan.Tasks.Any(t => t.Status is PlanTaskStatus.Failed or PlanTaskStatus.Partial))
                return ApplyBlocked(plan, blockedTaskId: null);
            // Only complete if all mandatory validations have passed; otherwise stay Executing.
            return PlanExecutionBoundaryPolicy.IsReadyToComplete(plan)
                ? ApplyCompleted(plan)
                : plan with { Progress = plan.Progress with { ExecutingTaskId = null } };
        }

        // Case C — Progress count does not match actual task statuses.
        var expectedCompleted = plan.Tasks.Count(t =>
            t.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded);
        if (plan.Progress.CompletedCount != expectedCompleted)
        {
            var repairedProgress = BuildProgress(plan.Tasks, plan.Progress.ExecutingTaskId);
            return plan with { Progress = repairedProgress };
        }

        // Case D — ExecutingTaskId points to a task that is no longer executing.
        if (plan.Progress.ExecutingTaskId is not null)
        {
            var pointedTask = plan.Tasks.FirstOrDefault(t =>
                string.Equals(t.TaskId, plan.Progress.ExecutingTaskId, StringComparison.Ordinal));
            if (pointedTask is null || !PlanTaskStatus.IsWorkInProgress(pointedTask.Status))
                return plan with { Progress = plan.Progress with { ExecutingTaskId = null } };
        }

        return plan;
    }

    /// <summary>
    /// Repairs the bounded failure produced by older hosts that restarted a clean-worktree
    /// recovery by calling the plan loop directly. That path marked the task executing while the
    /// authoritative resume operation remained blocked and IsPaused remained true; the first
    /// provider send was therefore rejected before any provider work began.
    /// </summary>
    private static Plan RepairPausedPreflightBypassInterruption(Plan plan)
    {
        var state = plan.RuntimeState;
        var operation = state?.CurrentOperation;
        var block = state?.WorkspaceBlock;
        var interruption = plan.InterruptionData;
        var taskId = interruption?.InterruptedTaskId;
        var task = string.IsNullOrWhiteSpace(taskId)
            ? null
            : plan.Tasks.FirstOrDefault(candidate =>
                string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var pendingEffects = state?.PendingEffects ?? [];

        var isExactPreProviderFailure =
            plan.LifecycleStatus == PlanLifecycleStatus.Interrupted &&
            plan.IsPaused &&
            state is not null &&
            string.Equals(state.Phase, PlanRuntimePhase.Interrupted, StringComparison.Ordinal) &&
            operation is not null &&
            string.Equals(operation.Kind, PlanRuntimeOperationKind.Resume, StringComparison.Ordinal) &&
            string.Equals(operation.Status, PlanRuntimeOperationStatus.Blocked, StringComparison.Ordinal) &&
            block is not null &&
            string.Equals(block.OperationId, operation.OperationId, StringComparison.Ordinal) &&
            state.CurrentSend is null &&
            state.CurrentFailure is null &&
            state.Pause is null &&
            pendingEffects.Count == 0 &&
            interruption is not null &&
            interruption.Reason.Contains(
                PlanRuntimeFailureMessage.PausedPlanProviderSend,
                StringComparison.Ordinal) &&
            interruption.TaskCommitEvidence is null &&
            interruption.WorkCompletePendingAcceptance is null &&
            task is not null &&
            task.Status == PlanTaskStatus.Executing &&
            string.IsNullOrWhiteSpace(task.Commit) &&
            task.Handoff is null;
        if (!isExactPreProviderFailure)
            return plan;

        var interruptedState = state!;
        var interruptedTaskId = task!.TaskId;
        var tasks = plan.Tasks.Select(candidate =>
            string.Equals(candidate.TaskId, interruptedTaskId, StringComparison.Ordinal)
                ? candidate with { Status = PlanTaskStatus.Pending }
                : candidate).ToArray();
        return plan with
        {
            LifecycleStatus = PlanLifecycleStatus.WaitingForCleanWorktree,
            Tasks = tasks,
            Progress = BuildProgress(tasks, executingTaskId: null),
            InterruptionData = null,
            Timestamps = plan.Timestamps with { InterruptedAt = null },
            RuntimeState = interruptedState with
            {
                Version = interruptedState.Version + 1,
                Phase = PlanRuntimePhase.WaitingForCleanWorktree,
            },
        };
    }

    private static Plan RepairAwaitingApprovalPendingBoundary(Plan plan)
    {
        if (plan.LifecycleStatus != PlanLifecycleStatus.AwaitingApproval ||
            plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval))
            return plan;

        var readyPendingGateIds = ApprovalGateReadinessEvaluator.EvaluateGates(plan)
            .Where(state => state.IsReady)
            .Select(state => state.GateId)
            .Where(gateId => plan.ApprovalGates.Any(gate =>
                string.Equals(gate.GateId, gateId, StringComparison.Ordinal) &&
                gate.Status == PlanGateStatus.Pending))
            .ToArray();

        return readyPendingGateIds.Length == 0
            ? plan
            : ApplyFullStopAtGates(plan, readyPendingGateIds);
    }

    /// <summary>
    /// Repairs the persisted shape left when verification selected human review but the host
    /// stopped before recording an interruption. With no awaiting gate and no interruption,
    /// neither approval restoration nor interrupted-plan restoration can render an action card.
    /// </summary>
    private static Plan RepairOrphanedTaskVerificationBoundary(Plan plan)
    {
        var recovery = PlanTaskVerificationBoundaryRecoveryPolicy.ResolveOrphaned(plan);
        if (recovery is null)
            return plan;

        return ApplyInterrupted(
            plan,
            recovery.Reason,
            loopIteration: 0,
            interruptedTaskId: recovery.TaskId,
            lastCommit: recovery.CommitEvidence?.BaselineCommit ??
                        plan.Tasks.First(task => string.Equals(
                            task.TaskId,
                            recovery.TaskId,
                            StringComparison.Ordinal)).Handoff?.BaselineCommit,
            affectedPaths: recovery.AffectedPaths,
            taskCommitEvidence: recovery.CommitEvidence,
            attentionCategory: recovery.AttentionCategory,
            attentionSummary: recovery.AttentionSummary);
    }

    /// <summary>
    /// Repairs the one legacy write shape that retained an automatic prerequisite task but omitted
    /// its origin record. The relationship is reconstructed only when one origin task depends on
    /// the orphan and a sibling from that same continuation still carries unambiguous provenance.
    /// </summary>
    private static Plan RepairMissingAutomaticPrerequisiteOrigins(Plan plan)
    {
        var tasks = plan.Tasks.ToArray();
        var changed = false;
        for (var index = 0; index < tasks.Length; index++)
        {
            var orphan = tasks[index];
            if (orphan.ExecutionOrigin is not null ||
                !string.Equals(orphan.GenericAgentReason,
                    AutomaticPrerequisiteGenericAgentReason, StringComparison.Ordinal))
                continue;

            var originCandidates = tasks.Where(candidate =>
                    candidate.DependsOn.Contains(orphan.TaskId, StringComparer.Ordinal) &&
                    candidate.AttemptHistory?.Any(attempt =>
                        string.Equals(attempt.Disposition, "automatic-continuation", StringComparison.Ordinal)) == true)
                .ToArray();
            if (originCandidates.Length != 1) continue;

            var origin = originCandidates[0];
            var siblingEvidence = origin.DependsOn
                .Where(id => !string.Equals(id, orphan.TaskId, StringComparison.Ordinal))
                .Select(id => tasks.FirstOrDefault(task => string.Equals(task.TaskId, id, StringComparison.Ordinal)))
                .Where(task => task?.ExecutionOrigin is not null &&
                               string.Equals(task.ExecutionOrigin.OriginTaskId,
                                   origin.TaskId, StringComparison.Ordinal))
                .Select(task => task!.ExecutionOrigin!)
                .GroupBy(evidence => new
                {
                    evidence.ReportedByAgent,
                    evidence.AddedAt,
                    evidence.ExecutionAttemptId,
                })
                .ToArray();
            if (siblingEvidence.Length != 1) continue;

            var sibling = siblingEvidence[0].First();
            var continuationNote = origin.AttemptHistory!
                .Last(attempt => string.Equals(
                    attempt.Disposition, "automatic-continuation", StringComparison.Ordinal)).Note;
            var recoveredReason = string.IsNullOrWhiteSpace(continuationNote)
                ? $"Recovered automatic prerequisite: {orphan.Title ?? orphan.TaskId}."
                : $"{continuationNote.Trim()} Prerequisite: {orphan.Title ?? orphan.TaskId}.";
            tasks[index] = orphan with
            {
                ExecutionOrigin = new PlanTaskExecutionOrigin(
                    origin.TaskId,
                    sibling.ReportedByAgent,
                    recoveredReason,
                    sibling.AddedAt,
                    sibling.ExecutionAttemptId),
            };
            changed = true;
        }

        return changed ? plan with { Tasks = tasks } : plan;
    }

    /// <summary>
    /// Migrates the short-lived "15 Repair 1" label format. That implementation also shifted the
    /// origin and downstream numeric labels. The legacy marker supplies the original origin number,
    /// so the migration can restore those labels without guessing.
    /// </summary>
    private static Plan RepairLegacyAutomaticPrerequisiteLabels(Plan plan)
    {
        var tasks = plan.Tasks.ToArray();
        var changed = false;
        foreach (var group in tasks
                     .Where(task => task.ExecutionOrigin is not null)
                     .GroupBy(task => task.ExecutionOrigin!.OriginTaskId, StringComparer.Ordinal))
        {
            var originIndex = Array.FindIndex(tasks, task =>
                string.Equals(task.TaskId, group.Key, StringComparison.Ordinal));
            if (originIndex < 0) continue;

            var prerequisites = group
                .Select(task => (Task: task, Index: Array.FindIndex(tasks, candidate =>
                    string.Equals(candidate.TaskId, task.TaskId, StringComparison.Ordinal))))
                .Where(entry => entry.Index >= 0 && entry.Index < originIndex)
                .OrderBy(entry => entry.Index)
                .ToArray();
            if (prerequisites.Length == 0 ||
                prerequisites[^1].Index != originIndex - 1 ||
                prerequisites.Select((entry, offset) => entry.Index ==
                    originIndex - prerequisites.Length + offset).Any(matches => !matches))
                continue;

            var legacyNumbers = prerequisites
                .Select(entry => TryParseLegacyRepairLabel(entry.Task.DisplayStepLabel, out var number)
                    ? number
                    : (int?)null)
                .Where(number => number.HasValue)
                .Select(number => number!.Value)
                .Distinct()
                .ToArray();
            if (legacyNumbers.Length != 1) continue;

            var originalOriginNumber = legacyNumbers[0];
            var origin = tasks[originIndex];
            var shifted = int.TryParse(origin.DisplayStepLabel, out var currentOriginNumber) &&
                          currentOriginNumber == originalOriginNumber + prerequisites.Length;
            if (!shifted && !string.Equals(origin.DisplayStepLabel,
                    originalOriginNumber.ToString(), StringComparison.Ordinal))
                continue;

            var baseNumber = Math.Max(0, originalOriginNumber - 1);
            var excludedIds = prerequisites.Select(entry => entry.Task.TaskId)
                .ToHashSet(StringComparer.Ordinal);
            var usedLabels = tasks
                .Where(task => !excludedIds.Contains(task.TaskId))
                .Select(task => task.DisplayStepLabel)
                .Where(label => !string.IsNullOrWhiteSpace(label))
                .Select(label => label!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var suffixNumber = HighestUsedAlphabeticSuffix(usedLabels, baseNumber);
            foreach (var prerequisite in prerequisites)
            {
                string label;
                do label = $"{baseNumber}{ToAlphabeticSuffix(++suffixNumber)}";
                while (!usedLabels.Add(label));
                tasks[prerequisite.Index] = tasks[prerequisite.Index] with { DisplayStepLabel = label };
            }

            if (shifted)
            {
                for (var index = originIndex; index < tasks.Length; index++)
                {
                    if (int.TryParse(tasks[index].DisplayStepLabel, out var numericLabel) &&
                        numericLabel >= currentOriginNumber)
                    {
                        tasks[index] = tasks[index] with
                        {
                            DisplayStepLabel = (numericLabel - prerequisites.Length).ToString(),
                        };
                    }
                }
            }
            changed = true;
        }

        if (!changed) return plan;
        var preliminary = plan with { Tasks = tasks };
        var revision = PendingDecomposePlanStore.ComputeRevision(
            PendingDecomposePlanAdapter.FromPlan(preliminary).Group);
        return preliminary with
        {
            Revision = revision,
            HostRevision = revision,
            ApprovalGates = preliminary.ApprovalGates.Select(gate =>
                gate with { PlanRevision = revision }).ToArray(),
        };
    }

    /// <summary>
    /// Backfills automatic prerequisites created before assignment inheritance was supported.
    /// Provenance supplies the exact blocked origin task, so this migration does not infer an
    /// owner from names, task text, or workspace-specific agents.
    /// </summary>
    private static Plan RepairLegacyAutomaticPrerequisiteAssignments(Plan plan)
    {
        var byId = plan.Tasks.ToDictionary(task => task.TaskId, StringComparer.Ordinal);
        var changed = false;
        var tasks = plan.Tasks.Select(task =>
        {
            if (task.ExecutionOrigin is not { } executionOrigin ||
                task.AgentAssignments is { Count: > 0 } ||
                !string.Equals(task.AgentRoutingMode, "generic", StringComparison.Ordinal) ||
                !string.Equals(task.GenericAgentReason,
                    AutomaticPrerequisiteGenericAgentReason, StringComparison.Ordinal) ||
                !byId.TryGetValue(executionOrigin.OriginTaskId, out var origin) ||
                origin.AgentAssignments is not { Count: > 0 })
                return task;

            changed = true;
            return task with
            {
                AgentAssignments = origin.AgentAssignments.ToArray(),
                AgentRoutingMode = "assigned",
                GenericAgentReason = null,
            };
        }).ToArray();

        if (!changed) return plan;
        var preliminary = plan with { Tasks = tasks };
        var revision = PendingDecomposePlanStore.ComputeRevision(
            PendingDecomposePlanAdapter.FromPlan(preliminary).Group);
        return preliminary with
        {
            Revision = revision,
            HostRevision = revision,
            ApprovalGates = preliminary.ApprovalGates.Select(gate =>
                gate with { PlanRevision = revision }).ToArray(),
        };
    }

    private static bool TryParseLegacyRepairLabel(string? label, out int originNumber)
    {
        originNumber = 0;
        if (string.IsNullOrWhiteSpace(label)) return false;
        const string marker = " Repair ";
        var markerIndex = label.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return markerIndex > 0 && int.TryParse(label[..markerIndex], out originNumber);
    }

    private static bool IsValidationHumanProofGate(
        PlanApprovalGate gate,
        IReadOnlySet<string> validationIds)
    {
        if (gate.ProofRequirements is not { Count: > 0 })
            return false;
        if (gate.PresentationAnchor?.StartsWith("validation:", StringComparison.Ordinal) == true &&
            validationIds.Contains(gate.PresentationAnchor["validation:".Length..]))
            return true;

        return validationIds.Any(validationId =>
            string.Equals(gate.GateId, $"{validationId}-HUMAN-PROOF", StringComparison.Ordinal) ||
            gate.GateId.StartsWith($"{validationId}-HUMAN-PROOF-", StringComparison.Ordinal));
    }

    private static PlanApprovalGate NormalizeValidationHumanProofGate(
        PlanApprovalGate gate,
        out bool changed)
    {
        changed = false;
        var normalizedRequirements = NormalizeValidationHumanProofRequirements(
            gate.ProofRequirements ?? [],
            out var requirementIdMap,
            out var requirementsChanged);
        changed |= requirementsChanged;

        var question = gate.Question?.Trim();
        if (string.IsNullOrWhiteSpace(question))
        {
            question = PlanProofCapabilityPolicy.BuildHumanQuestion(normalizedRequirements)
                       ?? $"Does the human proof checkpoint {gate.GateId} pass?";
            changed = true;
        }
        else if (!string.Equals(question, gate.Question, StringComparison.Ordinal))
        {
            changed = true;
        }

        var proofEvidence = gate.ProofEvidence;
        if (proofEvidence is { Count: > 0 } && requirementIdMap.Count > 0)
        {
            var evidenceChanged = false;
            proofEvidence = proofEvidence.Select(evidence =>
            {
                if (!requirementIdMap.TryGetValue(evidence.RequirementId, out var normalizedId))
                    return evidence;
                evidenceChanged = true;
                return evidence with { RequirementId = normalizedId };
            }).ToArray();
            changed |= evidenceChanged;
        }

        return changed
            ? gate with
            {
                Question = question,
                ProofRequirements = normalizedRequirements,
                ProofEvidence = proofEvidence,
            }
            : gate;
    }

    private static IReadOnlyList<PlanTaskProofRequirement> NormalizeValidationHumanProofRequirements(
        IReadOnlyList<PlanTaskProofRequirement> requirements,
        out IReadOnlyDictionary<string, string> requirementIdMap,
        out bool changed)
    {
        var anyChanged = false;
        var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var normalized = requirements.Select((requirement, index) =>
        {
            var normalizedId = PlanProofCapabilityPolicy.CanonicalizeRequirementId(
                requirement.RequirementId,
                $"human-proof-{index + 1}",
                usedIds);
            var description = requirement.Description.Trim();
            var question = string.IsNullOrWhiteSpace(requirement.Question)
                ? null
                : requirement.Question.Trim();
            var title = string.IsNullOrWhiteSpace(requirement.Title)
                ? null
                : requirement.Title.Trim();
            if (!string.Equals(normalizedId, requirement.RequirementId, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(requirement.RequirementId))
                idMap[requirement.RequirementId] = normalizedId;
            if (!string.Equals(normalizedId, requirement.RequirementId, StringComparison.Ordinal) ||
                !string.Equals(description, requirement.Description, StringComparison.Ordinal) ||
                !string.Equals(question, requirement.Question, StringComparison.Ordinal) ||
                !string.Equals(title, requirement.Title, StringComparison.Ordinal))
                anyChanged = true;

            return requirement with
            {
                RequirementId = normalizedId,
                Description = description,
                Question = question,
                Title = title,
            };
        }).ToArray();

        changed = anyChanged;
        requirementIdMap = idMap;
        return normalized;
    }

    private static Plan RepairLegacyImplicitHumanProofApproval(Plan plan)
    {
        var affectedGateIds = plan.ApprovalGates
            .Where(gate => PlanAmendmentGateAcceptancePolicy.IsLegacyImplicitHumanProofApproval(plan, gate))
            .Select(gate => gate.GateId)
            .ToHashSet(StringComparer.Ordinal);
        if (affectedGateIds.Count == 0) return plan;

        return plan with
        {
            ApprovalGates = plan.ApprovalGates.Select(gate =>
                affectedGateIds.Contains(gate.GateId)
                    ? gate with
                    {
                        Status = PlanGateStatus.Pending,
                        RequestedAt = null,
                        NotifiedAt = null,
                        ResolvedAt = null,
                        ResolutionNote = null,
                        ResolvedBy = null,
                        ProofEvidence = null,
                    }
                    : gate).ToArray(),
        };
    }

    private static Plan RepairTasklessAcceptedWorkBoundary(Plan plan)
    {
        if (plan.LifecycleStatus != PlanLifecycleStatus.Interrupted ||
            plan.Progress.ExecutingTaskId is not null ||
            !string.IsNullOrWhiteSpace(plan.InterruptionData?.InterruptedTaskId) ||
            plan.InterruptionData?.Reason.StartsWith(
                PlanRecoveryResumePolicy.AcceptedWorkContinuationReasonPrefix,
                StringComparison.Ordinal) != true)
            return plan;

        var readyGateIds = ApprovalGateReadinessEvaluator.EvaluateGates(plan)
            .Where(state => state.IsReady && plan.ApprovalGates.Any(gate =>
                string.Equals(gate.GateId, state.GateId, StringComparison.Ordinal) &&
                gate.Status == PlanGateStatus.Pending))
            .Select(state => state.GateId)
            .ToArray();
        if (readyGateIds.Length > 0)
            return ApplyFullStopAtGates(plan, readyGateIds);

        if (plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval))
            return plan with
            {
                LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
                InterruptionData = null,
            };

        if (PlanValidationReadinessEvaluator.SelectNextReady(plan) is not null)
            return plan with
            {
                LifecycleStatus = PlanLifecycleStatus.Executing,
                InterruptionData = null,
            };

        return PlanExecutionBoundaryPolicy.IsReadyToComplete(plan)
            ? ApplyCompleted(plan with { InterruptionData = null })
            : plan;
    }

    private static Plan RepairInterruptedMissingTaskIdentity(Plan plan)
    {
        if (plan.LifecycleStatus != PlanLifecycleStatus.Interrupted ||
            !string.IsNullOrWhiteSpace(plan.InterruptionData?.InterruptedTaskId))
            return plan;

        var taskId = InferUniqueRecoverableTaskId(plan);
        if (taskId is null) return plan;
        var task = plan.Tasks.First(candidate => candidate.TaskId == taskId);
        var interruption = (plan.InterruptionData ?? new PlanInterruptionData(
            "Recovered an interrupted review boundary.", PlanRecoveryState.PendingRecovery, 0)) with
        {
            InterruptedTaskId = taskId,
            LastCommit = plan.InterruptionData?.LastCommit ?? task.Handoff?.Commit,
            AffectedPaths = plan.InterruptionData?.AffectedPaths ?? task.Handoff?.ChangedFiles,
            PartialWorkEvidence = plan.InterruptionData?.PartialWorkEvidence ?? task.Handoff?.Summary,
        };
        return plan with { InterruptionData = interruption };
    }

    /// <summary>
    /// Repairs the short-lived revision bug that rewrote an explicitly reopened task with its
    /// former completed Markdown marker. The audit entry is an exact host-authored signature:
    /// the current attempt has no completion evidence while the displaced attempt was retained
    /// with disposition <c>plan-revision</c>. Stale checkpoints from the preceding definition are
    /// removed and the checkpoint/validation owned by the current revision is reset with the task.
    /// </summary>
    private static Plan RepairLostPlanRevisionReopen(Plan plan)
    {
        if (plan.LifecycleStatus is PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked ||
            PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            return plan;

        var reopenedIds = plan.Tasks
            .Where(task =>
                task.Status == PlanTaskStatus.Complete &&
                task.Commit is null &&
                task.CompletedAt is null &&
                task.CompletionSummary is null &&
                task.AttemptHistory?.LastOrDefault()?.Disposition == "plan-revision")
            .Select(task => task.TaskId)
            .ToHashSet(StringComparer.Ordinal);
        if (reopenedIds.Count == 0)
            return plan;

        var tasks = plan.Tasks.Select(task => reopenedIds.Contains(task.TaskId)
            ? task with { Status = PlanTaskStatus.Pending }
            : task).ToArray();
        var gates = plan.ApprovalGates
            .Where(gate =>
                !gate.AfterTaskIds.Any(reopenedIds.Contains) ||
                string.IsNullOrWhiteSpace(gate.PlanRevision) ||
                string.Equals(gate.PlanRevision, plan.Revision, StringComparison.Ordinal))
            .Select(gate => gate.AfterTaskIds.Any(reopenedIds.Contains)
                ? gate with
                {
                    Status = PlanGateStatus.Pending,
                    RequestedAt = null,
                    ResolvedAt = null,
                    ResolutionNote = null,
                    NotifiedAt = null,
                    ResolvedBy = null,
                    ProofEvidence = null,
                }
                : gate)
            .ToArray();
        var validations = (plan.Validations ?? []).Select(validation =>
            validation.AfterTaskIds.Any(reopenedIds.Contains)
                ? validation with
                {
                    Status = PlanValidationStatus.Pending,
                    StartedAt = null,
                    CompletedAt = null,
                    ValidatedCommit = null,
                    Summary = null,
                    Evidence = null,
                }
                : validation).ToArray();
        var firstReopened = plan.Tasks.First(task => reopenedIds.Contains(task.TaskId)).TaskId;
        var now = DateTimeOffset.UtcNow;
        var interruption = (plan.InterruptionData ?? new PlanInterruptionData(
            "An approved plan revision reopened completed work.",
            "plan-revision-approved",
            0,
            firstReopened)) with
        {
            Reason = "An approved plan revision reopened completed work and is ready to continue.",
            RecoveryState = "plan-revision-approved",
            InterruptedTaskId = firstReopened,
        };

        return plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            Tasks = tasks,
            ApprovalGates = gates,
            Validations = validations,
            Progress = BuildProgress(tasks, executingTaskId: null),
            InterruptionData = interruption,
            Timestamps = plan.Timestamps with { InterruptedAt = now, LastRunAt = now },
        };
    }

    /// <summary>Records one human-review checkbox without resolving or reopening the gate.</summary>
    internal static Plan ApplyGateHumanReviewSelection(
        Plan existing,
        string gateId,
        string itemId,
        bool isChecked,
        string candidateCommit,
        string? reviewTarget = null,
        DateTimeOffset? updatedAt = null)
        => ApplyGateHumanReviewResponse(
            existing,
            gateId,
            itemId,
            isChecked ? true : null,
            note: null,
            candidateCommit: candidateCommit,
            reviewTarget: reviewTarget,
            updatedAt: updatedAt);

    /// <summary>Records one human-review answer and note without resolving or reopening the gate.</summary>
    internal static Plan ApplyGateHumanReviewResponse(
        Plan existing,
        string gateId,
        string itemId,
        bool? isApproved,
        string? note,
        string candidateCommit,
        string? reviewTarget = null,
        DateTimeOffset? updatedAt = null)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(candidateCommit))
            return existing;
        var gate = existing.ApprovalGates.FirstOrDefault(candidate =>
            string.Equals(candidate.GateId, gateId, StringComparison.Ordinal));
        if (gate is null || gate.Status is not (PlanGateStatus.Pending or PlanGateStatus.AwaitingApproval))
            return existing;

        var normalizedNote = PlanHumanReviewItemResponse.NormalizeNote(note);
        var selection = new PlanHumanReviewSelection(
            itemId.Trim(),
            isApproved == true,
            candidateCommit.Trim(),
            updatedAt ?? DateTimeOffset.UtcNow,
            reviewTarget,
            PlanHumanReviewAnswer.FromApproval(isApproved),
            normalizedNote);
        var selections = (gate.HumanReviewSelections ?? [])
            .Where(existingSelection =>
                !string.Equals(existingSelection.ItemId, selection.ItemId, StringComparison.Ordinal) ||
                !SelectionsShareReviewTarget(existingSelection, selection))
            .Append(selection)
            .ToArray();
        var updatedGate = gate with { HumanReviewSelections = selections };
        return existing with
        {
            ApprovalGates = existing.ApprovalGates
                .Select(candidate => string.Equals(candidate.GateId, gateId, StringComparison.Ordinal)
                    ? updatedGate
                    : candidate)
                .ToArray(),
            Timestamps = existing.Timestamps with { LastRunAt = selection.UpdatedAt },
        };
    }

    private static bool SelectionsShareReviewTarget(
        PlanHumanReviewSelection left,
        PlanHumanReviewSelection right)
    {
        var leftHasTarget = !string.IsNullOrWhiteSpace(left.ReviewTarget);
        var rightHasTarget = !string.IsNullOrWhiteSpace(right.ReviewTarget);
        if (leftHasTarget || rightHasTarget)
            return leftHasTarget && rightHasTarget &&
                   string.Equals(left.ReviewTarget, right.ReviewTarget, StringComparison.Ordinal);

        return PlanHumanReviewChecklist.CandidateCommitsMatch(
            left.CandidateCommit,
            right.CandidateCommit);
    }

    /// <summary>
    /// Pauses before dispatch while user-owned worktree changes are present. This is neither a
    /// failed task nor an interrupted attempt, so task status and recovery history are preserved.
    /// </summary>
    internal static Plan ApplyWaitingForCleanWorktree(Plan existing)
    {
        var now = DateTimeOffset.UtcNow;
        return existing with
        {
            LifecycleStatus = PlanLifecycleStatus.WaitingForCleanWorktree,
            Progress = existing.Progress with { ExecutingTaskId = null },
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
    }

    /// <summary>
    /// Applies a host-validated clarification disposition without resolving the gate. The approved
    /// task graph remains unchanged; review-only wording is overlaid from durable disposition history.
    /// </summary>
    internal static Plan ApplyHumanReviewClarification(
        Plan existing,
        PlanHumanReviewClarificationResponse response,
        PlanHumanReviewChecklistItem item,
        string recordedBy,
        DateTimeOffset? recordedAt = null)
    {
        var gate = existing.ApprovalGates.FirstOrDefault(candidate =>
            string.Equals(candidate.GateId, response.GateId, StringComparison.Ordinal));
        if (gate is null || gate.Status is not (PlanGateStatus.Pending or PlanGateStatus.AwaitingApproval))
            return existing;

        var now = recordedAt ?? DateTimeOffset.UtcNow;
        var targetItemIds = (response.TargetItemIds is { Count: > 0 }
                ? response.TargetItemIds
                : [response.ItemId])
            .Append(response.ItemId)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string? automatedValidationId = null;
        if (response.Action == PlanHumanReviewClarificationAction.Automate)
        {
            var validation = (existing.Validations ?? []).FirstOrDefault(candidate =>
                string.Equals(candidate.ValidationId, response.ExistingValidationId, StringComparison.Ordinal));
            if (validation is null ||
                !validation.AfterTaskIds.ToHashSet(StringComparer.Ordinal).SetEquals(gate.AfterTaskIds) ||
                !validation.BeforeTaskIds.ToHashSet(StringComparer.Ordinal).SetEquals(gate.BeforeTaskIds))
                return existing;
            automatedValidationId = validation.ValidationId;
        }

        var disposition = new PlanHumanReviewRequirementDisposition(
            item.ItemId,
            targetItemIds,
            item.Text,
            response.Action,
            response.Reason,
            now,
            recordedBy,
            existing.Revision,
            item.CandidateCommit,
            response.ReplacementText,
            response.ReplacementItems,
            automatedValidationId);
        var selections = gate.HumanReviewSelections?.ToList() ?? [];
        if (!response.PreserveCheckedSelections)
        {
            foreach (var targetId in targetItemIds)
            {
                selections.RemoveAll(selection =>
                    string.Equals(selection.ItemId, targetId, StringComparison.Ordinal) &&
                    PlanHumanReviewChecklist.CandidateCommitsMatch(
                        selection.CandidateCommit,
                        item.CandidateCommit));
                selections.Add(new PlanHumanReviewSelection(
                    targetId, false, item.CandidateCommit, now));
            }
        }

        var updatedGate = gate with
        {
            HumanReviewSelections = selections,
            HumanReviewDispositions = (gate.HumanReviewDispositions ?? [])
                .Append(disposition)
                .ToArray(),
        };
        return existing with
        {
            ApprovalGates = existing.ApprovalGates
                .Select(candidate => string.Equals(candidate.GateId, gate.GateId, StringComparison.Ordinal)
                    ? updatedGate
                    : candidate)
                .ToArray(),
            Timestamps = existing.Timestamps with { LastRunAt = now },
        };
    }

    /// <summary>
    /// Repairs builds that allowed a generic AI recovery assessment to mark work complete despite
    /// an unresolved independent-verification verdict. Human acceptance remains authoritative; this
    /// repair is limited to completion summaries explicitly produced by AI recovery assessment.
    /// </summary>
    private static Plan RepairContradictoryRecoveryAcceptance(Plan plan)
    {
        var target = plan.Tasks.FirstOrDefault(task =>
            task.Status == PlanTaskStatus.Complete &&
            task.CompletionSummary?.StartsWith("AI-assessed recovery:", StringComparison.Ordinal) == true &&
            task.VerificationHistory?.LastOrDefault() is { } report &&
             !string.Equals(report.Verdict, PlanTaskVerificationVerdict.Accepted, StringComparison.Ordinal));
        if (target is null) return plan;

        var tasks = plan.Tasks.Select(task => string.Equals(task.TaskId, target.TaskId, StringComparison.Ordinal)
            ? task with
            {
                Status = PlanTaskStatus.HumanReviewRequired,
                Commit = null,
                CompletedAt = null,
                CompletionSummary = null,
                CompletionSummaryItems = null,
                CompletionKind = null,
                EvaluatedCommit = null,
                NoOpEvidence = null,
            }
            : task).ToArray();
        var targetIndex = Array.FindIndex(tasks, task =>
            string.Equals(task.TaskId, target.TaskId, StringComparison.Ordinal));
        var lastAccepted = tasks.Take(Math.Max(0, targetIndex)).LastOrDefault(task =>
            task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded);
        var now = DateTimeOffset.UtcNow;
        var interruption = (plan.InterruptionData ?? new PlanInterruptionData(
            "Recovery acceptance contradicted unresolved verification.",
            PlanRecoveryState.PendingRecovery,
            0)) with
        {
            Reason = $"AI recovery acceptance for {target.TaskId} was withdrawn because independent verification remains unresolved.",
            RecoveryState = PlanRecoveryState.PendingRecovery,
            InterruptedTaskId = target.TaskId,
            LastCompletedTaskId = lastAccepted?.TaskId,
            LastCommit = lastAccepted?.Commit,
            PartialWorkEvidence = target.Handoff?.Summary ?? plan.InterruptionData?.PartialWorkEvidence,
        };
        var repaired = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            Tasks = tasks,
            Progress = BuildProgress(tasks, executingTaskId: null),
            InterruptionData = interruption,
            Timestamps = plan.Timestamps with { InterruptedAt = now, LastRunAt = now },
        };
        return InvalidateDependentValidationsForRecovery(repaired, target.TaskId);
    }

    /// <summary>
    /// Repairs labels produced by the original amendment implementation, which appended the new
    /// task number and then shifted the mutable suffix by that number. A repair is safe only when
    /// the prefix is the canonical accepted sequence and no non-amendment task after the insertion
    /// has been accepted. Once later work is accepted, its displayed identity is history.
    /// </summary>
    private static Plan RepairLegacyAmendmentDisplayLabels(Plan plan)
    {
        var firstAmendmentIndex = plan.Tasks.ToList().FindIndex(task =>
            !string.IsNullOrWhiteSpace(task.AmendmentGateId));
        if (firstAmendmentIndex < 0) return plan;

        for (var index = 0; index < firstAmendmentIndex; index++)
        {
            if (!string.Equals(plan.Tasks[index].DisplayStepLabel, (index + 1).ToString(),
                    StringComparison.Ordinal))
                return plan;
        }

        if (plan.Tasks.Skip(firstAmendmentIndex + 1).Any(task =>
                string.IsNullOrWhiteSpace(task.AmendmentGateId) &&
                task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded))
            return plan;

        var numericLabels = new int[plan.Tasks.Count - firstAmendmentIndex];
        for (var offset = 0; offset < numericLabels.Length; offset++)
        {
            if (!int.TryParse(plan.Tasks[firstAmendmentIndex + offset].DisplayStepLabel,
                    out numericLabels[offset]))
                return plan;
            if (offset > 0 && numericLabels[offset] != numericLabels[offset - 1] + 1)
                return plan;
        }

        var expectedFirstLabel = firstAmendmentIndex + 1;
        if (numericLabels[0] <= expectedFirstLabel) return plan;

        var tasks = plan.Tasks.Select((task, index) => index < firstAmendmentIndex
            ? task
            : task with { DisplayStepLabel = (index + 1).ToString() }).ToArray();
        var preliminary = plan with { Tasks = tasks };
        var revision = PendingDecomposePlanStore.ComputeRevision(
            PendingDecomposePlanAdapter.FromPlan(preliminary).Group);
        return preliminary with
        {
            Revision = revision,
            HostRevision = revision,
            ApprovalGates = preliminary.ApprovalGates.Select(gate =>
                gate with { PlanRevision = revision }).ToArray(),
        };
    }

    /// <summary>
    /// Earlier builds appended approval amendments as sibling tasks. Repair that durable shape on
    /// load when its downstream boundary is still entirely unstarted. Interrupted amendment work
    /// is preserved; only the future graph, primary anchor, and display ordering are corrected.
    /// </summary>
    private static Plan RepairLegacyAmendmentTopology(Plan plan)
    {
        var tasks = plan.Tasks.ToList();
        var gates = plan.ApprovalGates.ToArray();
        var changed = false;

        for (var gateIndex = 0; gateIndex < gates.Length; gateIndex++)
        {
            var gate = gates[gateIndex];
            var amendmentTasks = tasks
                .Where(task => string.Equals(task.AmendmentGateId, gate.GateId, StringComparison.Ordinal))
                .ToArray();
            if (amendmentTasks.Length == 0) continue;

            var beforeIds = gate.BeforeTaskIds.ToHashSet(StringComparer.Ordinal);
            if (beforeIds.Count == 0 || beforeIds.Any(id => !tasks.Any(task =>
                    string.Equals(task.TaskId, id, StringComparison.Ordinal))) || tasks
                    .Where(task => beforeIds.Contains(task.TaskId))
                    .Any(task => task.Status != PlanTaskStatus.Pending))
                continue;

            var latestAmendment = amendmentTasks[^1];
            var topologyIsCurrent = tasks
                .Where(task => beforeIds.Contains(task.TaskId))
                .All(task => task.DependsOn.Contains(latestAmendment.TaskId, StringComparer.Ordinal)) &&
                string.Equals(gate.PresentationAnchor,
                    $"task-after:{latestAmendment.TaskId}", StringComparison.Ordinal) &&
                tasks.IndexOf(latestAmendment) < tasks.FindIndex(task => beforeIds.Contains(task.TaskId));
            if (topologyIsCurrent) continue;

            var amendmentIds = amendmentTasks.Select(task => task.TaskId)
                .ToHashSet(StringComparer.Ordinal);
            var reviewedIds = gate.AfterTaskIds.ToHashSet(StringComparer.Ordinal);
            for (var amendmentIndex = 0; amendmentIndex < amendmentTasks.Length; amendmentIndex++)
            {
                var amendment = amendmentTasks[amendmentIndex];
                var dependencies = amendmentIndex == 0
                    ? amendment.DependsOn.Where(id => !amendmentIds.Contains(id)).ToArray()
                    : [amendmentTasks[amendmentIndex - 1].TaskId];
                var position = tasks.FindIndex(task =>
                    string.Equals(task.TaskId, amendment.TaskId, StringComparison.Ordinal));
                tasks[position] = amendment with { DependsOn = dependencies };
            }

            tasks = tasks.Select(task => beforeIds.Contains(task.TaskId)
                ? task with
                {
                    DependsOn = task.DependsOn
                        .Where(id => !reviewedIds.Contains(id))
                        .Append(latestAmendment.TaskId)
                        .Distinct(StringComparer.Ordinal).ToArray(),
                }
                : task).ToList();
            var orderedAmendments = tasks.Where(task => amendmentIds.Contains(task.TaskId)).ToArray();
            tasks.RemoveAll(task => amendmentIds.Contains(task.TaskId));
            var insertionIndex = tasks.FindIndex(task => beforeIds.Contains(task.TaskId));
            tasks.InsertRange(insertionIndex, orderedAmendments);
            gates[gateIndex] = gate with
            {
                PresentationAnchor = $"task-after:{latestAmendment.TaskId}",
            };
            changed = true;
        }

        if (!changed) return plan;
        tasks = AssignDisplayStepLabels(plan, tasks).ToList();
        var preliminary = plan with { Tasks = tasks, ApprovalGates = gates };
        var revision = PendingDecomposePlanStore.ComputeRevision(
            PendingDecomposePlanAdapter.FromPlan(preliminary).Group);
        return preliminary with
        {
            Revision = revision,
            HostRevision = revision,
            ApprovalGates = gates.Select(gate => gate with { PlanRevision = revision }).ToArray(),
        };
    }

    /// <summary>
    /// Maps <paramref name="subtasks"/> to <see cref="PlanTask"/> records,
    /// reading each task's current status from the matching <see cref="TaskItem"/>.
    /// </summary>
    private static IReadOnlyList<PlanTask> MapTasks(
        IReadOnlyList<DecomposedSubTask> subtasks,
        IReadOnlyList<TaskItem>          items)
    {
        var byId = items
            .Where(i => i.TaskId is not null)
            .ToDictionary(i => i.TaskId!, StringComparer.Ordinal);

        return subtasks.Select((sub, index) =>
        {
            byId.TryGetValue(sub.Id, out var item);
            return new PlanTask(
                TaskId:      sub.Id,
                Title:       sub.Title,
                Description: sub.Description,
                DependsOn:   sub.DependsOn,
                Priority:    sub.Priority,
                Status:      MapTaskStatus(item),
                ParentTaskId: sub.ParentTaskId,
                AgentAssignments: MapAgentAssignments(sub.AgentAssignments),
                ParallelEligible: sub.ParallelEligible,
                AgentRoutingMode: sub.AgentRoutingMode,
                GenericAgentReason: sub.GenericAgentReason,
                Outputs: MapOutputs(sub.Outputs),
                Inputs: sub.Inputs,
                ProofRequirements: MapProofRequirements(sub.ProofRequirements),
                DisplayStepLabel: (index + 1).ToString(),
                ExecutionMode: sub.ExecutionMode,
                VerificationLevel: sub.VerificationLevel,
                ContractExamples: MapContractExamples(sub.ContractExamples));
        }).ToList();
    }

    /// <summary>
    /// Reconciles the latest plan definition and tasks.md projection into an existing durable
    /// plan without discarding accepted-result provenance already stored on its tasks.
    /// </summary>
    private static IReadOnlyList<PlanTask> MapTasks(
        IReadOnlyList<PlanTask>          existing,
        IReadOnlyList<DecomposedSubTask> subtasks,
        IReadOnlyList<TaskItem>          items)
    {
        var existingById = existing.ToDictionary(task => task.TaskId, StringComparer.Ordinal);
        var itemsById = items
            .Where(item => item.TaskId is not null)
            .ToDictionary(item => item.TaskId!, StringComparer.Ordinal);

        return subtasks.Select((sub, index) =>
        {
            itemsById.TryGetValue(sub.Id, out var item);
            if (!existingById.TryGetValue(sub.Id, out var durable))
                return CreatePlanTask(sub, item) with { DisplayStepLabel = (index + 1).ToString() };

            return durable with
            {
                Title              = sub.Title,
                Description        = sub.Description,
                DependsOn          = sub.DependsOn,
                Priority           = sub.Priority,
                Status             = ReconcileProjectedTaskStatus(durable.Status, item),
                ParentTaskId       = sub.ParentTaskId,
                AgentAssignments   = MapAgentAssignments(sub.AgentAssignments),
                ParallelEligible   = sub.ParallelEligible,
                AgentRoutingMode   = sub.AgentRoutingMode,
                GenericAgentReason = sub.GenericAgentReason,
                Outputs            = MapOutputs(sub.Outputs),
                Inputs             = sub.Inputs,
                ProofRequirements  = MapProofRequirements(sub.ProofRequirements),
                ContractExamples   = MapContractExamples(sub.ContractExamples),
                VerificationLevel = sub.VerificationLevel,
                DisplayStepLabel   = durable.DisplayStepLabel ?? (index + 1).ToString(),
            };
        }).ToList();
    }

    /// <summary>
    /// Updates the status of existing <see cref="PlanTask"/> records from fresh item data
    /// without losing any fields (commit, completionSummary, etc.) already on the PlanTask.
    /// </summary>
    private static IReadOnlyList<PlanTask> MapTasks(
        IReadOnlyList<PlanTask>  existing,
        IReadOnlyList<TaskItem>  items)
    {
        var byId = items
            .Where(i => i.TaskId is not null)
            .ToDictionary(i => i.TaskId!, StringComparer.Ordinal);

        return existing.Select(pt =>
        {
            byId.TryGetValue(pt.TaskId, out var item);
            return pt with { Status = ReconcileProjectedTaskStatus(pt.Status, item) };
        }).ToList();
    }

    private static string ReconcileProjectedTaskStatus(string durableStatus, TaskItem? item)
    {
        var projectedStatus = MapTaskStatus(item);
        if (projectedStatus == PlanTaskStatus.Pending &&
            durableStatus is PlanTaskStatus.VerificationPending or PlanTaskStatus.Verifying)
            return durableStatus;
        return projectedStatus;
    }

    private static IReadOnlyList<PlanTask> ApplyAcceptedResult(
        IReadOnlyList<PlanTask> tasks,
        DecomposeStepResult result)
    {
        var completedAt = DateTimeOffset.UtcNow;
        return tasks.Select(task =>
        {
            if (!string.Equals(task.TaskId, result.TaskId, StringComparison.Ordinal))
                return task;

            return task with
            {
                Commit = result.IsVerifiedNoOp
                    ? null
                    : string.IsNullOrWhiteSpace(result.Commit) ? task.Commit : result.Commit,
                Commits = result.IsVerifiedNoOp
                    ? []
                    : MergePlanEvidenceCommits(task.Commits, result.Commits),
                ExecutionAnomalies = MergeExecutionAnomalies(task.ExecutionAnomalies, result.ExecutionAnomalies),
                CompletedAt = result.Status == "complete"
                    ? task.CompletedAt ?? completedAt
                    : task.CompletedAt,
                CompletionSummary = result.Summary,
                CompletionSummaryItems = result.CompletedWork,
                CompletionKind = result.Status == "complete" ? result.CompletionKind : null,
                EvaluatedCommit = result.IsVerifiedNoOp ? result.EvaluatedCommit : null,
                NoOpEvidence = result.IsVerifiedNoOp ? result.NoOpEvidence : null,
                ProofEvidence = result.ProofEvidence?.Select(evidence => new PlanTaskProofEvidence(
                    evidence.RequirementId,
                    evidence.ProofType,
                    evidence.Summary,
                    evidence.Artifacts)).ToArray(),
            };
        }).ToList();
    }

    private static IReadOnlyList<PlanEvidenceCommit>? MergePlanEvidenceCommits(
        IReadOnlyList<PlanEvidenceCommit>? existing,
        IReadOnlyList<PlanEvidenceCommit>? additional)
    {
        if (additional is not { Count: > 0 }) return existing;
        if (existing is not { Count: > 0 }) return additional;
        return existing.Concat(additional)
            .GroupBy(item => item.Commit, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToArray();
    }

    /// <summary>
    /// Repairs amendments created while the reviewed implementation task remained labelled as
    /// human-review-required. The unresolved gate now belongs to the amendment frontier, while
    /// the implementation result behind it is complete and remains part of the gate evidence.
    /// </summary>
    private static Plan RepairLegacyAmendmentReviewFrontier(Plan plan)
    {
        var amendmentGateIds = plan.Tasks
            .Where(task => !string.IsNullOrWhiteSpace(task.AmendmentGateId))
            .Select(task => task.AmendmentGateId!)
            .ToHashSet(StringComparer.Ordinal);
        if (amendmentGateIds.Count == 0) return plan;

        var reviewedIds = plan.ApprovalGates
            .Where(gate => amendmentGateIds.Contains(gate.GateId) &&
                           gate.Status is PlanGateStatus.Pending or PlanGateStatus.AwaitingApproval)
            .SelectMany(gate => gate.AfterTaskIds)
            .ToHashSet(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        var changed = false;
        var tasks = plan.Tasks.Select(task =>
        {
            if (!reviewedIds.Contains(task.TaskId) ||
                task.Status != PlanTaskStatus.HumanReviewRequired ||
                !string.IsNullOrWhiteSpace(task.AmendmentGateId))
                return task;
            changed = true;
            return CompleteImplementationBeforeMovedGate(task, now);
        }).ToArray();
        if (!changed) return plan;

        return plan with
        {
            Tasks = tasks,
            Progress = new PlanProgress(
                tasks.Count(task => task.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded),
                tasks.Count(task => task.Status != PlanTaskStatus.Superseded),
                plan.Progress.ExecutingTaskId),
        };
    }

    private static IReadOnlyList<PlanExecutionAnomaly>? MergeExecutionAnomalies(
        IReadOnlyList<PlanExecutionAnomaly>? existing,
        IReadOnlyList<PlanExecutionAnomaly>? incoming)
    {
        if (incoming is not { Count: > 0 }) return existing;
        return (existing ?? [])
            .Concat(incoming)
            .GroupBy(anomaly => $"{anomaly.Kind}\n{anomaly.Summary}", StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToArray();
    }

    private static PlanTask CreatePlanTask(DecomposedSubTask sub, TaskItem? item) =>
        new(
            TaskId:             sub.Id,
            Title:              sub.Title,
            Description:        sub.Description,
            DependsOn:          sub.DependsOn,
            Priority:           sub.Priority,
            Status:             MapTaskStatus(item),
            ParentTaskId:       sub.ParentTaskId,
            AgentAssignments:   MapAgentAssignments(sub.AgentAssignments),
            ParallelEligible:   sub.ParallelEligible,
            AgentRoutingMode:   sub.AgentRoutingMode,
            GenericAgentReason: sub.GenericAgentReason,
            Outputs:            MapOutputs(sub.Outputs),
            Inputs:             sub.Inputs,
            ProofRequirements:  MapProofRequirements(sub.ProofRequirements),
            ExecutionMode:      sub.ExecutionMode,
            VerificationLevel:  sub.VerificationLevel,
            ContractExamples:   MapContractExamples(sub.ContractExamples));

    private static IReadOnlyList<PlanTaskContractExample>? MapContractExamples(
        IReadOnlyList<DecomposedTaskContractExample>? examples) =>
        examples?.Select(example => new PlanTaskContractExample(
            example.ExampleId,
            example.Title,
            example.Input,
            example.ExpectedBehavior,
            example.Language)).ToArray();

    private static IReadOnlyList<PlanTaskOutput>? MapOutputs(
        IReadOnlyList<DecomposedTaskOutput>? outputs) =>
        outputs?.Select(output => new PlanTaskOutput(output.OutputId, output.Description)).ToArray();

    private static IReadOnlyList<PlanTaskProofRequirement>? MapProofRequirements(
        IReadOnlyList<DecomposedTaskProofRequirement>? requirements) =>
        requirements?.Select(requirement => new PlanTaskProofRequirement(
            requirement.RequirementId,
            requirement.ProofType,
            requirement.Description,
            requirement.Question,
            requirement.AccessMode,
            requirement.VerificationRecipe,
            requirement.FixtureTaskId,
            requirement.FixtureOutputId,
            requirement.Title)).ToArray();

    private static IReadOnlyList<PlanAgentAssignment>? MapAgentAssignments(
        IReadOnlyList<DecomposedAgentAssignment>? assignments) =>
        assignments?.Select(assignment => new PlanAgentAssignment(
            assignment.AgentHandle,
            assignment.Role,
            assignment.AllowGenericChildren)).ToArray();

    private static string MapTaskStatus(TaskItem? item)
    {
        if (item is null)          return PlanTaskStatus.Pending;
        if (item.IsChecked)        return PlanTaskStatus.Complete;
        if (item.IsSuperseded)     return PlanTaskStatus.Superseded;
        if (item.IsFailed)         return PlanTaskStatus.Failed;
        if (item.IsPartial)        return PlanTaskStatus.Partial;
        return PlanTaskStatus.Pending;
    }
}
