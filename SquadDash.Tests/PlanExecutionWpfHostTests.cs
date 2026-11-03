namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanExecutionWpfHostTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 20, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task RecoveredRework_BuildsExecutionEnvelopeAndStartsOnlyReworkLoop()
    {
        ActiveLoopExecutionState? active = new(
            "previous-loop.md",
            "previous",
            PreviousPlanExecutionAttempts: []);
        string? transcript = null;
        (string PlanId, string TaskId, string Revision, string Commit)? removedRelay = null;
        (string PlanId, int Iteration, string Revision)? started = null;
        var plan = MakeReworkPlan();
        var host = new PlanExecutionWpfHost(new PlanExecutionWpfHostPorts(
            () => "D:\\repo\\.squad",
            () => active,
            execution => active = execution,
            text => transcript = text,
            (planId, taskId, revision, commit) =>
                removedRelay = (planId, taskId, revision, commit),
            (planId, iteration, revision) =>
            {
                started = (planId, iteration, revision);
                return Task.FromResult(true);
            },
            _ => plan,
            () => [],
            (_, _) => 0,
            _ => { },
            () => { }));

        var decision = await host.BeginRecoveredVerificationReworkAsync(
            plan,
            new PlanRuntimeEffect(
                PlanRuntimeEffectKind.BeginRecoveredVerificationRework,
                "operation-1",
                Context: new PlanRuntimeEffectContext(TaskId: "PLAN-001-001")));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Applied, Is.True);
            Assert.That(active!.DecomposeGroupId, Is.EqualTo(plan.PlanId));
            Assert.That(active.DecomposeRevision, Is.EqualTo(plan.Revision));
            Assert.That(active.VerificationReworkInstructions, Does.Contain("Deliver the approval procedure."));
            Assert.That(started, Is.EqualTo((plan.PlanId, 4, plan.Revision)));
            Assert.That(transcript, Does.Contain("continuing only that rework"));
            Assert.That(removedRelay, Is.Null);
        });
    }

    [Test]
    public async Task RecoveredVerdict_RetractsItsObsoleteSystemRelay()
    {
        (string PlanId, string TaskId, string Revision, string Commit)? removedRelay = null;
        var plan = MakeReworkPlan();
        var host = new PlanExecutionWpfHost(new PlanExecutionWpfHostPorts(
            () => "D:\\repo\\.squad",
            () => null,
            _ => { },
            _ => { },
            (planId, taskId, revision, commit) =>
                removedRelay = (planId, taskId, revision, commit),
            (_, _, _) => Task.FromResult(true),
            _ => plan,
            () => [],
            (_, _) => 0,
            _ => { },
            () => { }));

        await host.RetractRecoveredVerificationRelayAsync(
            plan,
            new PlanRuntimeEffect(
                PlanRuntimeEffectKind.RetractRecoveredVerificationRelay,
                "operation-1",
                Context: new PlanRuntimeEffectContext(TaskId: "PLAN-001-001")));

        Assert.That(removedRelay, Is.EqualTo((
            plan.PlanId,
            "PLAN-001-001",
            plan.Revision,
            "abcdef1234567890")));
    }

    [Test]
    public void RecoveredRework_StartFailure_RestoresPreviousExecutionEnvelope()
    {
        var previous = new ActiveLoopExecutionState("previous-loop.md", "previous");
        ActiveLoopExecutionState? active = previous;
        var plan = MakeReworkPlan();
        var host = new PlanExecutionWpfHost(new PlanExecutionWpfHostPorts(
            () => "D:\\repo\\.squad",
            () => active,
            execution => active = execution,
            _ => { },
            (_, _, _, _) => { },
            (_, _, _) => Task.FromResult(false),
            _ => plan,
            () => [],
            (_, _) => 0,
            _ => { },
            () => { }));

        Assert.That(async () => await host.BeginRecoveredVerificationReworkAsync(
                plan,
                new PlanRuntimeEffect(
                    PlanRuntimeEffectKind.BeginRecoveredVerificationRework,
                    "operation-1",
                    Context: new PlanRuntimeEffectContext(TaskId: "PLAN-001-001"))),
            Throws.TypeOf<InvalidOperationException>());
        Assert.That(active, Is.SameAs(previous));
    }

    [Test]
    public void ApprovalBoundary_RemovesOnlySupersededPlanReviewQueueItems()
    {
        var original = MakeReworkPlan();
        var task = original.Tasks[0] with { Status = PlanTaskStatus.HumanReviewRequired };
        var gate = new PlanApprovalGate(
            "PLAN-001-GATE-001",
            "Review the step",
            [task.TaskId],
            ["PLAN-001-002"],
            PlanGateStatus.AwaitingApproval);
        var plan = original with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks = [task],
            ApprovalGates = [gate],
        };
        var relayText =
            "The following subagents completed their work while your turn was active, but no response was generated.\n" +
            $"Review {plan.PlanId} task {task.TaskId} at abcdef1234567890.\nCaptured report:\nFinding.";
        var queue = new List<PlanVerificationRelayQueueItem>
        {
            new("relay", true, relayText),
            new("user", false, relayText),
        };
        var removedIds = new List<string>();
        var refreshCount = 0;
        var host = new PlanExecutionWpfHost(new PlanExecutionWpfHostPorts(
            () => "D:\\repo\\.squad",
            () => null,
            _ => { },
            _ => { },
            (_, _, _, _) => { },
            (_, _, _) => Task.FromResult(true),
            _ => plan,
            () => queue,
            (tag, planId) =>
                tag == PlanRepairReplayPolicy.TaskResultRepairSourceTag && planId == plan.PlanId ? 1 : 0,
            id => removedIds.Add(id),
            () => refreshCount++));

        var removed = host.ReconcileApprovalQueue(plan);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.EqualTo(2));
            Assert.That(removedIds, Is.EqualTo(new[] { "relay" }));
            Assert.That(refreshCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void RestoredApprovalQueues_ReconcilesOnlyAfterQueueHydrationAndOnlyForApprovalPlans()
    {
        var original = MakeReworkPlan();
        var task = original.Tasks[0] with { Status = PlanTaskStatus.HumanReviewRequired };
        var gate = new PlanApprovalGate(
            "PLAN-001-GATE-001",
            "Review the step",
            [task.TaskId],
            ["PLAN-001-002"],
            PlanGateStatus.AwaitingApproval);
        var approvalPlan = original with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks = [task],
            ApprovalGates = [gate],
        };
        var executingPlan = approvalPlan with
        {
            PlanId = "PLAN-002",
            LifecycleStatus = PlanLifecycleStatus.Executing,
        };
        var queue = new List<PlanVerificationRelayQueueItem>();
        var removedIds = new List<string>();
        var repairPresent = false;
        var host = new PlanExecutionWpfHost(new PlanExecutionWpfHostPorts(
            () => "D:\\repo\\.squad",
            () => null,
            _ => { },
            _ => { },
            (_, _, _, _) => { },
            (_, _, _) => Task.FromResult(true),
            _ => approvalPlan,
            () => queue,
            (tag, planId) =>
            {
                if (!repairPresent ||
                    tag != PlanRepairReplayPolicy.TaskResultRepairSourceTag ||
                    planId != approvalPlan.PlanId)
                    return 0;
                repairPresent = false;
                return 1;
            },
            id => removedIds.Add(id),
            () => { }));

        Assert.That(
            host.ReconcileRestoredApprovalQueues([approvalPlan, executingPlan]),
            Is.Zero,
            "Nothing is visible to reconcile before persisted queue hydration.");

        repairPresent = true;
        queue.Add(new PlanVerificationRelayQueueItem(
            "relay",
            true,
            "The following subagents completed their work while your turn was active, but no response was generated.\n" +
            $"Review {approvalPlan.PlanId} task {task.TaskId} at abcdef1234567890."));

        var removed = host.ReconcileRestoredApprovalQueues([approvalPlan, executingPlan]);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.EqualTo(2));
            Assert.That(repairPresent, Is.False);
            Assert.That(removedIds, Is.EqualTo(new[] { "relay" }));
        });
    }

    private static Plan MakeReworkPlan()
    {
        var report = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.ReworkRequired,
            "One correction remains.",
            [],
            ["Approval procedure is missing."],
            "Tests passed.",
            ["Deliver the approval procedure."],
            "abcdef1234567890",
            Now);
        var task = new PlanTask(
            "PLAN-001-001",
            "Integrate workstream navigation",
            "Work",
            [],
            "high",
            PlanTaskStatus.Reworking,
            Handoff: new PlanTaskHandoff(
                "abcdef1234567890",
                "Candidate",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                Now,
                BaselineCommit: "1234567abcdef0"),
            VerificationHistory: [report]);
        return new Plan(
            "PLAN-001",
            "revision-1",
            PlanSource.DecomposeDecision,
            PlanLifecycleStatus.Executing,
            "Plan",
            "feature/plan",
            "Summary",
            [task],
            [],
            new PlanProgress(0, 1),
            new PlanTimestamps(Now),
            InterruptionData: new PlanInterruptionData(
                "Interrupted",
                PlanRecoveryState.PendingRecovery,
                4,
                InterruptedTaskId: task.TaskId));
    }
}
