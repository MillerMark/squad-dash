using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanVerificationRelayQueuePolicyTests
{
    private const string PlanId = "PLAN-001";
    private const string TaskId = "PLAN-001-004";
    private const string Revision = "revision-1";
    private const string Commit = "abcdef1234567890";

    [Test]
    public void MatchingSystemRelay_IsRemovedWithoutRemovingUserRequestedJson()
    {
        var resultJson = JsonSerializer.Serialize(MakeResult());
        var relay = "The following subagents completed their work while your turn was active, " +
                    "but no response was generated.\n\nCaptured report:\n" + resultJson;
        var ids = PlanVerificationRelayQueuePolicy.FindObsoleteRelayIds(
        [
            new PlanVerificationRelayQueueItem("relay", true, relay),
            new PlanVerificationRelayQueueItem("user-json", false, resultJson),
            new PlanVerificationRelayQueueItem("other-system", true, "Explain this JSON to the user."),
        ],
        PlanId,
        TaskId,
        Revision,
        Commit);

        Assert.That(ids, Is.EqualTo(new[] { "relay" }));
    }

    [Test]
    public void MatchingSystemRelay_RecoversCompletedVerdictWithoutAnotherReview()
    {
        var resultJson = JsonSerializer.Serialize(MakeResult());
        var relay = "The following subagents completed their work while your turn was active, " +
                    "but no response was generated.\n\nCaptured report:\n" + resultJson;

        var found = PlanVerificationRelayQueuePolicy.TryRecoverVerification(
            [new PlanVerificationRelayQueueItem("relay", true, relay)],
            PlanId,
            TaskId,
            Revision,
            Commit,
            out var recovered);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(recovered!.Result.Verdict,
                Is.EqualTo(PlanTaskVerificationVerdict.ReworkRequired));
            Assert.That(recovered.ToolCallId, Is.EqualTo("relay"));
        });
    }

    [TestCase("different-plan", TaskId, Revision, Commit)]
    [TestCase(PlanId, "different-task", Revision, Commit)]
    [TestCase(PlanId, TaskId, "different-revision", Commit)]
    [TestCase(PlanId, TaskId, Revision, "9999999999999999")]
    public void SystemRelay_MustMatchEveryDurableIdentity(
        string planId,
        string taskId,
        string revision,
        string commit)
    {
        var items = new[]
        {
            new PlanVerificationRelayQueueItem(
                "relay",
                true,
                JsonSerializer.Serialize(MakeResult())),
        };

        var ids = PlanVerificationRelayQueuePolicy.FindObsoleteRelayIds(
            items,
            planId,
            taskId,
            revision,
            commit);

        Assert.That(ids, Is.Empty);
    }

    [Test]
    public void ReviewBoundary_MatchingMultiReportRelayIsRemovedAfterDurableReview()
    {
        var relay = "The following subagents completed their work while your turn was active, " +
                    "but no response was generated.\n\n" +
                    $"Review {PlanId} task {TaskId} at candidate {Commit}.\n" +
                    "Captured report:\nA prose-only inspection finding.";

        var ids = PlanVerificationRelayQueuePolicy.FindSupersededReviewRelayIds(
        [
            new PlanVerificationRelayQueueItem("matching", true, relay),
            new PlanVerificationRelayQueueItem("user", false, relay),
            new PlanVerificationRelayQueueItem(
                "different-commit",
                true,
                relay.Replace(Commit, "9999999999999999", StringComparison.Ordinal)),
            new PlanVerificationRelayQueueItem(
                "unrelated-system",
                true,
                $"Summarize {PlanId} task {TaskId} at {Commit}."),
        ],
        PlanId,
        TaskId,
        Commit);

        Assert.That(ids, Is.EqualTo(new[] { "matching" }));
    }

    private static PlanTaskVerificationResult MakeResult() => new(
        PlanId,
        TaskId,
        Revision,
        Commit,
        PlanTaskVerificationVerdict.ReworkRequired,
        "One deliverable remains.",
        [new PlanTaskVerificationFinding("Inbox procedure", "missing", "No Inbox message exists.")],
        ["Inbox procedure is missing."],
        "Tests passed.",
        ["Deliver the Inbox procedure."],
        null);
}
