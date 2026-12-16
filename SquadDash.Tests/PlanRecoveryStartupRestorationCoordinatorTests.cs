namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRecoveryStartupRestorationCoordinatorTests
{
    [Test]
    public void RestoreAfterQueueHydration_ReconcilesCorrectionBeforeRenderingOnce()
    {
        var calls = new List<string>();

        PlanRecoveryStartupRestorationCoordinator.RestoreAfterQueueHydration(
            () => calls.Add("reconcile-correction"),
            () => calls.Add("restore-surface"));

        Assert.That(calls, Is.EqualTo(new[]
        {
            "reconcile-correction",
            "restore-surface",
        }));
    }

    [Test]
    public void RestoredCorrectionDraft_OwnsGuidedActionsAndDirectContinuation()
    {
        const string taskId = "TASK-10";
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        var task = new PlanTask(
            taskId,
            "Deploy candidate",
            "Deploy candidate",
            [],
            "high",
            PlanTaskStatus.Partial,
            Commit: commit,
            DisplayStepLabel: "10");
        var evidence = new PlanTaskCommitEvidence(
            taskId,
            "attempt-1",
            "300baebabd377af8f47d10fa02c35512323b53ca",
            commit,
            "Prepared the candidate.",
            new DecomposeStepVerification("passed", "dotnet test", "Tests passed."));
        var plan = new Plan(
            "PLAN-1",
            "revision-1",
            PlanSource.DecomposeDecision,
            PlanLifecycleStatus.Interrupted,
            "Deploy plan",
            "feature/deploy",
            "Deploy candidate",
            [task],
            [],
            new PlanProgress(0, 1, taskId),
            new PlanTimestamps(DateTimeOffset.UtcNow),
            new PlanInterruptionData(
                "Human input required",
                PlanRecoveryState.PendingRecovery,
                1,
                InterruptedTaskId: taskId,
                TaskCommitEvidence: evidence,
                RecoveryCorrection: new PlanRecoveryCorrectionContext(
                    commit,
                    DateTimeOffset.UtcNow),
                AttentionCategory: PlanAttentionCategory.HumanInputRequired));
        var draft = new PromptQueueItem
        {
            Id = "queue-1",
            Text = "Guide Step 10",
            IsEditing = true,
            SourceTag = PromptQueueDraftAttentionCoordinator.CorrectionDraftSourceTag,
            PlanScopeId = plan.PlanId,
        };

        var resolution = PlanTaskCorrectionDraftResolver.Resolve(
            [draft],
            planId => string.Equals(planId, plan.PlanId, StringComparison.Ordinal)
                ? plan
                : null,
            _ => []);
        Assert.That(resolution, Is.Not.Null);

        var activity = PlanTaskCorrectionActivityPolicy.Resolve(
            resolution!.Context,
            plan.PlanId,
            taskId,
            isPromptRunning: false,
            dispatchedItemId: null,
            dispatchedSourceTag: null);
        var actionSet = PlanRecoveryActionSetBuilder.Build(
            plan,
            taskId,
            currentHead: commit,
            isAncestor: (_, _) => true,
            correctionActivity: activity);

        Assert.Multiple(() =>
        {
            Assert.That(activity, Is.EqualTo(PlanTaskCorrectionActivityState.Drafting));
            Assert.That(actionSet.Actions.Select(action =>
                    (action.Label, action.ProtocolAction)),
                Is.EqualTo(new[]
                {
                    ("Step 10 Is Complete", "accept-step-complete"),
                    ("✎ Guide Step 10…", "request-corrections"),
                }));
            Assert.That(
                PlanRecoveryExecutionRoutingPolicy.ResolveDirectTaskContinuation(plan, taskId),
                Is.EqualTo(PlanRecoveryExecutionRoute.RequestCorrections));
        });
    }
}
