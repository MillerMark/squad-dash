namespace SquadDash.Tests;

[TestFixture]
internal sealed class TaskPlanRepairRetryPolicyTests
{
    [Test]
    public void Evaluate_AllowsFirstRepair()
    {
        var decision = TaskPlanRepairRetryPolicy.Evaluate(
            0,
            [],
            ["issue"],
            null,
            "candidate-a");

        Assert.That(decision.ShouldRetry, Is.True);
    }

    [TestCase(3, 2, true)]
    [TestCase(3, 3, true)]
    [TestCase(3, 4, true)]
    public void Evaluate_SecondRepairAllowsEveryChangedCandidateWithinTheBudget(
        int previousCount,
        int currentCount,
        bool expected)
    {
        var previous = Enumerable.Range(1, previousCount).Select(index => $"old-{index}").ToArray();
        var current = Enumerable.Range(1, currentCount).Select(index => $"new-{index}").ToArray();

        var decision = TaskPlanRepairRetryPolicy.Evaluate(
            1,
            previous,
            current,
            "candidate-a",
            "candidate-b");

        Assert.That(decision.ShouldRetry, Is.EqualTo(expected), decision.Reason);
    }

    [Test]
    public void Evaluate_StopsOnlyWhenCandidateDidNotChange()
    {
        var sameCandidate = TaskPlanRepairRetryPolicy.Evaluate(
            1,
            ["issue-a"],
            ["issue-b"],
            "candidate-a",
            "candidate-a");
        var sameIssues = TaskPlanRepairRetryPolicy.Evaluate(
            1,
            ["issue-a"],
            [" issue-a "],
            "candidate-a",
            "candidate-b");

        Assert.Multiple(() =>
        {
            Assert.That(sameCandidate.ShouldRetry, Is.False);
            Assert.That(sameIssues.ShouldRetry, Is.True);
        });
    }

    [Test]
    public void Evaluate_StopsAfterTwoRepairs()
    {
        var decision = TaskPlanRepairRetryPolicy.Evaluate(
            2,
            ["issue-a"],
            ["issue-b"],
            "candidate-a",
            "candidate-b");

        Assert.That(decision.ShouldRetry, Is.False);
    }

    [TestCase(0, true)]
    [TestCase(1, true)]
    [TestCase(2, false)]
    public void MissingEnvelope_UsesTheSameBoundedRepairBudget(int attempts, bool expected)
    {
        var decision = TaskPlanRepairRetryPolicy.EvaluateMissingEnvelope(attempts);

        Assert.That(decision.ShouldRetry, Is.EqualTo(expected), decision.Reason);
    }

    [Test]
    public void RepairCoordinator_PreservesLastCandidateAcrossFormatFailureAndStop()
    {
        var coordinator = new TaskPlanRepairCoordinator();
        var first = coordinator.EvaluateCandidate(
            ["unknown target"],
            "TASKS_JSON: { valid candidate }");
        var retry = coordinator.EvaluateResponseFailure("TASKS_JSON was missing");
        var stop = coordinator.EvaluateResponseFailure("TASKS_JSON was missing again");

        Assert.Multiple(() =>
        {
            Assert.That(first.ShouldQueue, Is.True);
            Assert.That(first.AttemptsQueued, Is.EqualTo(1));
            Assert.That(retry.ShouldQueue, Is.True);
            Assert.That(retry.AttemptsQueued, Is.EqualTo(2));
            Assert.That(retry.Candidate,
                Is.EqualTo("TASKS_JSON: { valid candidate }"));
            Assert.That(stop.ShouldQueue, Is.False);
            Assert.That(stop.Candidate,
                Is.EqualTo("TASKS_JSON: { valid candidate }"));
        });
    }

    [Test]
    public void RepairCoordinator_UsesNewestCandidateAndResetClearsPendingState()
    {
        var coordinator = new TaskPlanRepairCoordinator();
        coordinator.EvaluateCandidate(["first"], "candidate-a");
        var second = coordinator.EvaluateCandidate(["second"], "candidate-b");
        coordinator.Reset();

        Assert.Multiple(() =>
        {
            Assert.That(second.ShouldQueue, Is.True);
            Assert.That(second.AttemptsQueued, Is.EqualTo(2));
            Assert.That(second.Candidate, Is.EqualTo("candidate-b"));
            Assert.That(coordinator.IsPending, Is.False);
        });
    }
}
