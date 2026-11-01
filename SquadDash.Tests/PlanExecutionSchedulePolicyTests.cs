namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanExecutionSchedulePolicyTests
{
    [Test]
    public void SelectNext_AfterAcceptedStep_UsesDurableDependencyState()
    {
        var plan = MakePlan(
            new PlanTask("PLAN-001-001", "First", "First", [], "high", PlanTaskStatus.Complete),
            new PlanTask(
                "PLAN-001-002", "Second", "Second", ["PLAN-001-001"], "high", PlanTaskStatus.Pending));

        var schedule = PlanExecutionSchedulePolicy.SelectNext(plan);

        Assert.Multiple(() =>
        {
            Assert.That(schedule.State, Is.EqualTo(DecomposeGroupExecutionState.Eligible));
            Assert.That(schedule.NextTaskId, Is.EqualTo("PLAN-001-002"));
        });
    }

    [Test]
    public void SelectNext_ApprovalBlockedTask_ReturnsAwaitingApprovalWithoutLiveRunner()
    {
        var plan = MakePlan(
            new PlanTask("PLAN-001-001", "First", "First", [], "high", PlanTaskStatus.Complete),
            new PlanTask(
                "PLAN-001-002", "Second", "Second", ["PLAN-001-001"], "high", PlanTaskStatus.Pending));

        var schedule = PlanExecutionSchedulePolicy.SelectNext(
            plan,
            new HashSet<string>(["PLAN-001-002"], StringComparer.Ordinal));

        Assert.Multiple(() =>
        {
            Assert.That(schedule.State, Is.EqualTo(DecomposeGroupExecutionState.AwaitingApproval));
            Assert.That(schedule.NextTaskId, Is.Null);
        });
    }

    private static Plan MakePlan(params PlanTask[] tasks) => new(
        "PLAN-001",
        "revision-1",
        PlanSource.DecomposeDecision,
        PlanLifecycleStatus.Executing,
        "Plan",
        "feature/plan",
        "Summary",
        tasks,
        [],
        new PlanProgress(tasks.Count(task => task.Status == PlanTaskStatus.Complete), tasks.Length),
        new PlanTimestamps(DateTimeOffset.UtcNow));
}
