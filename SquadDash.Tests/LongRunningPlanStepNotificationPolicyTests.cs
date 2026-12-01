using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class LongRunningPlanStepNotificationPolicyTests
{
    [Test]
    public void Evaluate_NotifiesAtThirtyMinutesAndEveryTenMinutesAfterward()
    {
        var policy = new LongRunningPlanStepNotificationPolicy();
        var startedAt = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var observation = Observation(startedAt);

        Assert.That(policy.Evaluate(startedAt.AddMinutes(29), [observation]), Is.Empty);

        var first = policy.Evaluate(startedAt.AddMinutes(30), [observation]);
        Assert.That(first, Has.Count.EqualTo(1));
        Assert.That(first[0].ElapsedMinutes, Is.EqualTo(30));

        Assert.That(policy.Evaluate(startedAt.AddMinutes(39), [observation]), Is.Empty);

        var second = policy.Evaluate(startedAt.AddMinutes(40), [observation]);
        Assert.That(second, Has.Count.EqualTo(1));
        Assert.That(second[0].ElapsedMinutes, Is.EqualTo(40));
    }

    [Test]
    public void Evaluate_LateTickEmitsOneNoticeAndSchedulesTheNextBoundary()
    {
        var policy = new LongRunningPlanStepNotificationPolicy();
        var startedAt = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var observation = Observation(startedAt);

        var late = policy.Evaluate(startedAt.AddMinutes(55), [observation]);

        Assert.That(late, Has.Count.EqualTo(1));
        Assert.That(late[0].ElapsedMinutes, Is.EqualTo(55));
        Assert.That(policy.Evaluate(startedAt.AddMinutes(59), [observation]), Is.Empty);
        Assert.That(policy.Evaluate(startedAt.AddMinutes(60), [observation]), Has.Count.EqualTo(1));
    }

    [Test]
    public void Evaluate_CompletedStepClearsItsScheduleForALaterRun()
    {
        var policy = new LongRunningPlanStepNotificationPolicy();
        var firstStartedAt = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        Assert.That(
            policy.Evaluate(firstStartedAt.AddMinutes(30), [Observation(firstStartedAt)]),
            Has.Count.EqualTo(1));
        Assert.That(policy.Evaluate(firstStartedAt.AddMinutes(31), []), Is.Empty);

        var secondStartedAt = firstStartedAt.AddHours(2);
        Assert.That(
            policy.Evaluate(secondStartedAt.AddMinutes(30), [Observation(secondStartedAt)]),
            Has.Count.EqualTo(1));
    }

    [Test]
    public void Evaluate_SeamlessAgentHandoffDoesNotResetStepClock()
    {
        var policy = new LongRunningPlanStepNotificationPolicy();
        var firstStartedAt = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        Assert.That(
            policy.Evaluate(firstStartedAt.AddMinutes(20), [Observation(firstStartedAt)]),
            Is.Empty);

        var replacementRun = Observation(firstStartedAt.AddMinutes(20));
        var notice = policy.Evaluate(firstStartedAt.AddMinutes(30), [replacementRun]);

        Assert.That(notice, Has.Count.EqualTo(1));
        Assert.That(notice[0].ElapsedMinutes, Is.EqualTo(30));
    }

    [Test]
    public void Presentation_IncludesPlanStepAndTimeRelatedMetrics()
    {
        var startedAt = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var notice = new LongRunningPlanStepNotice(Observation(startedAt), ElapsedMinutes: 40);

        var content = LongRunningPlanStepNotificationPresentation.Build(
            "Safe Squad compatibility",
            "8",
            "Protect upgrade preview",
            notice,
            new WorkMetricsAggregateSnapshot(
                RunCount: 7,
                LiveRunCount: 3,
                AgentCount: 4,
                ChildRunCount: 5,
                DelegationCalls: 6,
                WallClockElapsed: TimeSpan.FromMinutes(40),
                RecordedSessionTime: TimeSpan.FromHours(2)));

        Assert.That(content.Title, Is.EqualTo("Plan: Safe Squad compatibility · Step 8"));
        Assert.That(content.Message, Does.Contain("40 minutes"));
        Assert.That(content.Message, Does.Contain("Protect upgrade preview"));
        Assert.That(content.Message, Does.Contain("Active AI sessions: 3"));
        Assert.That(content.Message, Does.Contain("Delegations: 6"));
        Assert.That(content.Message, Does.Contain("Runs: 7"));
        Assert.That(content.Message, Does.Contain("child runs: 5"));
        Assert.That(content.Message, Does.Contain("recorded session time: 2h 0m 00s"));
    }

    private static LongRunningPlanStepObservation Observation(DateTimeOffset startedAt) =>
        new(
            "PLAN-1",
            "PLAN-1-001",
            startedAt,
            ActiveSessionCount: 3,
            DelegationCount: 2,
            WorkItemKind: PlanWorkItemKinds.Implementation);
}
