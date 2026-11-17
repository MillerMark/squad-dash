using SquadDash;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class RepeatedShellPollSteeringPolicyTests
{
    private static readonly DateTimeOffset Start =
        new(2026, 11, 17, 15, 0, 0, TimeSpan.Zero);

    [Test]
    public void TwoUnchangedLongPolls_SendOneWorkspaceAgnosticNotice()
    {
        var tracker = new RepeatedShellPollSteeringTracker();

        Assert.That(tracker.Observe(Poll("one", "73", 120, "building\n")), Is.Null);
        var notice = tracker.Observe(Poll("two", "73", 120, "building\n"));

        Assert.Multiple(() =>
        {
            Assert.That(notice?.ShellId, Is.EqualTo("73"));
            Assert.That(notice?.PollCount, Is.EqualTo(2));
            Assert.That(notice?.UnchangedWait, Is.EqualTo(TimeSpan.FromMinutes(4)));
            Assert.That(RepeatedShellPollSteeringTracker.Guidance,
                Is.EqualTo("Repeated long polls returned no new output. Before waiting again, inspect the command’s progress source—such as its log, output file, or process state. If it is progressing, use a shorter poll; otherwise diagnose, isolate, or stop the stalled command."));
            Assert.That(RepeatedShellPollSteeringTracker.Guidance, Does.Not.Contain("SquadDash"));
        });
    }

    [Test]
    public void ShorterPolls_DoNotResetNoticeLatch()
    {
        var tracker = new RepeatedShellPollSteeringTracker();
        tracker.Observe(Poll("one", "73", 120, "building\n", footerDelay: 120));
        Assert.That(tracker.Observe(Poll("two", "73", 120, "building\n", footerDelay: 120)), Is.Not.Null);

        for (var index = 0; index < 30; index++)
            Assert.That(tracker.Observe(Poll($"short-{index}", "73", 10, "building\n", footerDelay: 10)), Is.Null);
    }

    [Test]
    public void SubstantiveOutputChange_StartsOneNewEpisode()
    {
        var tracker = new RepeatedShellPollSteeringTracker();
        tracker.Observe(Poll("one", "73", 120, "phase one"));
        Assert.That(tracker.Observe(Poll("two", "73", 120, "phase one")), Is.Not.Null);

        Assert.That(tracker.Observe(Poll("three", "73", 120, "phase two")), Is.Null);
        Assert.That(tracker.Observe(Poll("four", "73", 120, "phase two")), Is.Not.Null);
        Assert.That(tracker.Observe(Poll("five", "73", 120, "phase two")), Is.Null);
    }

    [Test]
    public void CommandExit_ClearsLatchForAReusedShellIdentifier()
    {
        var tracker = new RepeatedShellPollSteeringTracker();
        tracker.Observe(Poll("one", "73", 120, "phase one"));
        Assert.That(tracker.Observe(Poll("two", "73", 120, "phase one")), Is.Not.Null);
        Assert.That(tracker.Observe(Poll("exit", "73", 5,
            "phase one\n<command with id: 73 exited with exit code 0>")), Is.Null);

        Assert.That(tracker.Observe(Poll("new-one", "73", 120, "new command")), Is.Null);
        Assert.That(tracker.Observe(Poll("new-two", "73", 120, "new command")), Is.Not.Null);
    }

    [Test]
    public void NewCommandWrittenToShell_ClearsLatch()
    {
        var tracker = new RepeatedShellPollSteeringTracker();
        tracker.Observe(Poll("one", "73", 120, "phase one"));
        Assert.That(tracker.Observe(Poll("two", "73", 120, "phase one")), Is.Not.Null);
        Assert.That(tracker.Observe(new RepeatedShellPollObservation(
            "write",
            "write_powershell",
            """{"shellId":"73","input":"run next command"}""",
            null,
            Start,
            Start.AddSeconds(1),
            IsCompleted: true,
            Success: true)), Is.Null);

        Assert.That(tracker.Observe(Poll("new-one", "73", 120, "phase two")), Is.Null);
        Assert.That(tracker.Observe(Poll("new-two", "73", 120, "phase two")), Is.Not.Null);
    }

    [Test]
    public void RepeatedShortPolls_UseCumulativeThreeMinuteBoundary()
    {
        var tracker = new RepeatedShellPollSteeringTracker();
        for (var index = 0; index < 17; index++)
            Assert.That(tracker.Observe(Poll($"poll-{index}", "73", 10, "still working")), Is.Null);

        Assert.That(tracker.Observe(Poll("poll-17", "73", 10, "still working")), Is.Not.Null);
        Assert.That(tracker.Observe(Poll("poll-18", "73", 10, "still working")), Is.Null);
    }

    [Test]
    public void DifferentShells_HaveIndependentLatches()
    {
        var tracker = new RepeatedShellPollSteeringTracker();
        tracker.Observe(Poll("73-one", "73", 120, "same"));
        tracker.Observe(Poll("74-one", "74", 120, "same"));

        Assert.That(tracker.Observe(Poll("73-two", "73", 120, "same"))?.ShellId, Is.EqualTo("73"));
        Assert.That(tracker.Observe(Poll("74-two", "74", 120, "same"))?.ShellId, Is.EqualTo("74"));
    }

    [Test]
    public void PollFooterDelay_IsNotSubstantiveOutput()
    {
        var longOutput = Output("progress", 120);
        var shortOutput = Output("progress", 10);

        Assert.That(
            RepeatedShellPollSteeringTracker.NormalizeSubstantiveOutput(longOutput),
            Is.EqualTo(RepeatedShellPollSteeringTracker.NormalizeSubstantiveOutput(shortOutput)));
    }

    private static RepeatedShellPollObservation Poll(
        string id,
        string shellId,
        int seconds,
        string output,
        int? footerDelay = null) =>
        new(
            id,
            "read_powershell",
            $"{{\"shellId\":\"{shellId}\",\"delay\":{seconds}}}",
            footerDelay is { } delay ? Output(output.TrimEnd(), delay) : output,
            Start,
            Start.AddSeconds(seconds),
            IsCompleted: true,
            Success: true);

    private static string Output(string substantive, int delay) =>
        $"{substantive}\n<command with shellId: 73 is still running after {delay} seconds. The command is still running. Check again.>";
}
