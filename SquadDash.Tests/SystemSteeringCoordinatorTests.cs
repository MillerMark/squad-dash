using SquadDash;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SystemSteeringCoordinatorTests
{
    private static readonly DateTimeOffset Start =
        new(2026, 11, 17, 15, 0, 0, TimeSpan.Zero);

    [Test]
    public void AcceptedRepeatedPollNotice_DoesNotAdvanceNoWriteNoticeSchedule()
    {
        var coordinator = new SystemSteeringCoordinator();
        var tools = new[]
        {
            Poll("poll-one", Start, Start.AddMinutes(2)),
            Poll("poll-two", Start.AddMinutes(2), Start.AddMinutes(4)),
        };
        var turn = Turn(tools);

        var pollNotice = coordinator.Evaluate(Start.AddMinutes(4), [turn]).Single();
        Assert.That(pollNotice.Kind, Is.EqualTo(SystemSteeringNoticeKind.RepeatedShellPoll));
        Assert.That(coordinator.Accept(pollNotice, Start.AddMinutes(4), tools), Is.True);
        coordinator.CompleteDelivery(pollNotice.TurnKey);

        var noWriteNotice = coordinator.Evaluate(Start.AddMinutes(18), [turn]).Single();

        Assert.Multiple(() =>
        {
            Assert.That(noWriteNotice.Kind, Is.EqualTo(SystemSteeringNoticeKind.NoWriteGentle));
            Assert.That(noWriteNotice.MinutesSinceWrite, Is.EqualTo(18));
            Assert.That(noWriteNotice.Message, Does.StartWith(
                "Squad Dash has not observed a successful source or implementation-bearing file change"));
        });
    }

    [Test]
    public void CompletedWorkspaceWrite_PreventsOldPollsFromCreatingAStaleNotice()
    {
        var coordinator = new SystemSteeringCoordinator();
        var tools = new[]
        {
            Poll("poll-one", Start, Start.AddMinutes(2)),
            Poll("poll-two", Start.AddMinutes(2), Start.AddMinutes(4)),
            new SystemSteeringToolObservation(
                "write",
                "apply_patch",
                null,
                "Done!",
                Start.AddMinutes(5),
                Start.AddMinutes(5).AddSeconds(1),
                IsCompleted: true,
                Success: true,
                ChangedPaths: ["source.cs"]),
        };
        var turn = Turn(tools);

        Assert.That(coordinator.Evaluate(Start.AddMinutes(6), [turn]), Is.Empty);
        Assert.That(coordinator.Evaluate(Start.AddMinutes(6).AddSeconds(15), [turn]), Is.Empty);
    }

    private static SystemSteeringTurnObservation Turn(
        IReadOnlyList<SystemSteeringToolObservation> tools) =>
        new(
            SystemSteeringCoordinator.BuildTurnKey("thread-one", Start),
            "thread-one",
            Start,
            HasLiveDescendant: false,
            ThrottleRetryAt: null,
            DirectLastActivityAt: null,
            ExpectsWorkspaceWrites: true,
            tools);

    private static SystemSteeringToolObservation Poll(
        string toolCallId,
        DateTimeOffset startedAt,
        DateTimeOffset finishedAt) =>
        new(
            toolCallId,
            "read_powershell",
            """{"delay":120,"shellId":"73"}""",
            "building",
            startedAt,
            finishedAt,
            IsCompleted: true,
            Success: true,
            ChangedPaths: []);
}
