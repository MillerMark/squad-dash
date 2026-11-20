using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanReviewCorrectionPromptBuilderTests
{
    [Test]
    public void BuildContext_RequiresEverySubmittedGateAndPreservesItemSpecificAnswers()
    {
        var plan = new Plan(
            "PROMPT-20261120",
            "revision-1",
            PlanSource.DecomposeDecision,
            PlanLifecycleStatus.AwaitingApproval,
            "Prompt contract",
            "feature/prompt-contract",
            "Exercise correction prompt construction.",
            [new PlanTask(
                "PROMPT-20261120-001",
                "Task",
                "Do work",
                [],
                "high",
                PlanTaskStatus.Pending)],
            [],
            new PlanProgress(0, 1),
            new PlanTimestamps(DateTimeOffset.UtcNow));
        var items = new[]
        {
            new PlanHumanReviewChecklistItem(
                "PROMPT-20261120-GATE-001",
                "legacy#1",
                "legacy",
                "Should the first contract remain?",
                "abc123",
                false,
                false,
                null,
                Answer: PlanHumanReviewAnswer.No,
                Note: "Use the corrected contract."),
            new PlanHumanReviewChecklistItem(
                "PROMPT-20261120-GATE-002",
                "proof-2",
                "proof-2",
                "Does the second proof pass?",
                "def456",
                false,
                false,
                null),
        };

        var context = PlanReviewCorrectionPromptBuilder.BuildContext(
            plan,
            plan.Tasks[0].TaskId,
            items,
            activityGate: null,
            approvalToken: null);

        Assert.Multiple(() =>
        {
            Assert.That(context, Does.Contain(
                "must reconcile every originating approval gate (PROMPT-20261120-GATE-001, PROMPT-20261120-GATE-002)"));
            Assert.That(context, Does.Contain("Answer: No"));
            Assert.That(context, Does.Contain("User note: Use the corrected contract."));
            Assert.That(context, Does.Contain("Answer: Unanswered"));
            Assert.That(context, Does.Contain(
                "Gate ID: PROMPT-20261120-GATE-001\n  Item ID: legacy#1\n  Requirement ID: legacy\n  Candidate commit: abc123"));
            Assert.That(context, Does.Contain(
                "Gate ID: PROMPT-20261120-GATE-002\n  Item ID: proof-2\n  Requirement ID: proof-2\n  Candidate commit: def456"));
            Assert.That(context, Does.Not.Contain("Task ID: PROMPT-20261120-001\nCandidate commit:"));
        });
    }
}
