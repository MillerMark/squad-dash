namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRecoveryBaselineResolverTests
{
    private const string CandidateCommit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string TaskBaseline = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string PlanBaseline = "cccccccccccccccccccccccccccccccccccccccc";

    [Test]
    public void SelectRecordedCandidate_UsesCurrentTaskHandoffBeforePlanWideBaseline()
    {
        var task = new PlanTask(
            "PLAN-20261125-001",
            "Step 1",
            "Work",
            [],
            "high",
            PlanTaskStatus.Executing,
            Handoff: new PlanTaskHandoff(
                CandidateCommit,
                "Candidate",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                DateTimeOffset.UtcNow,
                BaselineCommit: TaskBaseline));
        var plan = MakePlan(task) with { ExecutionBaselineCommit = PlanBaseline };

        var candidate = PlanRecoveryBaselineResolver.SelectRecordedCandidate(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(candidate, Is.Not.Null);
            Assert.That(candidate!.Commit, Is.EqualTo(TaskBaseline));
            Assert.That(candidate.Source, Is.EqualTo("task-handoff"));
        });
    }

    [Test]
    public async Task ResolveAsync_UsesRecordedTaskHandoffWithoutHistoryGuessing()
    {
        var commands = new List<string>();
        var task = new PlanTask(
            "PLAN-20261125-001",
            "Step 1",
            "Work",
            [],
            "high",
            PlanTaskStatus.Executing,
            Handoff: new PlanTaskHandoff(
                CandidateCommit,
                "Candidate",
                ["Feature.cs"],
                null,
                DateTimeOffset.UtcNow,
                BaselineCommit: TaskBaseline));
        var resolver = new PlanRecoveryBaselineResolver((_, arguments) =>
        {
            commands.Add(arguments);
            return Task.FromResult("resolvedbaseline123\n");
        });

        var result = await resolver.ResolveAsync("C:\\repo", MakePlan(task), task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("resolvedbaseline123"));
            Assert.That(commands, Is.EqualTo(new[]
            {
                $"rev-parse --verify \"{TaskBaseline}^{{commit}}\"",
            }));
        });
    }

    [Test]
    public void SelectRecordedCandidate_IgnoresEvidenceForDifferentTask()
    {
        var task = new PlanTask(
            "PLAN-20261125-002",
            "Step 2",
            "Work",
            [],
            "high",
            PlanTaskStatus.Executing,
            Handoff: new PlanTaskHandoff(
                CandidateCommit,
                "Candidate",
                ["Feature.cs"],
                null,
                DateTimeOffset.UtcNow,
                BaselineCommit: TaskBaseline));
        var staleEvidence = new PlanTaskCommitEvidence(
            "PLAN-20261125-001",
            null,
            PlanBaseline,
            CandidateCommit,
            "Previous task");
        var plan = MakePlan(task) with
        {
            InterruptionData = new PlanInterruptionData(
                "Stopped",
                PlanRecoveryState.PendingRecovery,
                1,
                InterruptedTaskId: task.TaskId,
                TaskCommitEvidence: staleEvidence),
        };

        var candidate = PlanRecoveryBaselineResolver.SelectRecordedCandidate(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(candidate, Is.Not.Null);
            Assert.That(candidate!.Commit, Is.EqualTo(TaskBaseline));
            Assert.That(candidate.Source, Is.EqualTo("task-handoff"));
        });
    }

    [Test]
    public void SelectRecordedCandidate_CurrentHandoffWinsOverOlderEvidenceForSameTask()
    {
        var task = new PlanTask(
            "PLAN-20261125-002",
            "Step 2",
            "Work",
            [],
            "high",
            PlanTaskStatus.Executing,
            Handoff: new PlanTaskHandoff(
                CandidateCommit,
                "Current candidate",
                ["Feature.cs"],
                null,
                DateTimeOffset.UtcNow,
                BaselineCommit: TaskBaseline));
        var olderEvidence = new PlanTaskCommitEvidence(
            task.TaskId,
            "older-attempt",
            PlanBaseline,
            "dddddddddddddddddddddddddddddddddddddddd",
            "Older candidate");
        var plan = MakePlan(task) with
        {
            InterruptionData = new PlanInterruptionData(
                "Stopped",
                PlanRecoveryState.PendingRecovery,
                1,
                InterruptedTaskId: task.TaskId,
                TaskCommitEvidence: olderEvidence),
        };

        var candidate = PlanRecoveryBaselineResolver.SelectRecordedCandidate(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(candidate, Is.Not.Null);
            Assert.That(candidate!.Commit, Is.EqualTo(TaskBaseline));
            Assert.That(candidate.Source, Is.EqualTo("task-handoff"));
        });
    }

    private static Plan MakePlan(PlanTask task) => new(
        "PLAN-20261125",
        "revision-1",
        PlanSource.DecomposeDecision,
        PlanLifecycleStatus.Executing,
        "Plan",
        "feature/plan",
        "Summary",
        [task],
        [],
        new PlanProgress(0, 1, task.TaskId),
        new PlanTimestamps(DateTimeOffset.UtcNow));
}
