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
            _ => plan));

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
            _ => plan));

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
            _ => plan));

        Assert.That(async () => await host.BeginRecoveredVerificationReworkAsync(
                plan,
                new PlanRuntimeEffect(
                    PlanRuntimeEffectKind.BeginRecoveredVerificationRework,
                    "operation-1",
                    Context: new PlanRuntimeEffectContext(TaskId: "PLAN-001-001"))),
            Throws.TypeOf<InvalidOperationException>());
        Assert.That(active, Is.SameAs(previous));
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
