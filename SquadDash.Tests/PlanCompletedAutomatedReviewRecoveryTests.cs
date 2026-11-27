using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanCompletedAutomatedReviewRecoveryTests
{
    private const string Commit = "abcdef1234567890abcdef1234567890abcdef12";

    [Test]
    public void TryRecover_RequiresExactPlanTaskRevisionAndCommit()
    {
        var plan = MakePlan();
        var exact = MakeResult(plan);
        var stale = exact with { Revision = "stale-revision" };
        var sources = new PlanCompletedAutomatedReviewRecoverySources(
            [
                Candidate("stale", stale),
                Candidate("exact", exact),
            ],
            [],
            []);

        var found = PlanCompletedAutomatedReviewRecovery.TryRecover(
            plan,
            "PLAN-001-001",
            sources,
            out var recovered);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(recovered?.ToolCallId, Is.EqualTo("exact"));
            Assert.That(recovered?.Result, Is.EqualTo(exact));
        });
    }

    [Test]
    public void TryRecover_PrefersCorrelatedAgentReportAndPreservesReviewerIdentity()
    {
        var plan = MakePlan();
        var result = MakeResult(plan);
        var reportText = PlanTaskVerificationResultParser.Marker + "\n" +
                         JsonSerializer.Serialize(result);
        var sources = new PlanCompletedAutomatedReviewRecoverySources(
            [Candidate("generic-tool-output", result)],
            [new PlanDelegatedVerificationReportCandidate(
                "reviewer-thread",
                plan.PlanId,
                PlanWorkItemKinds.Verification,
                "PLAN-001-001",
                reportText,
                "fact-checker",
                "Verity Cross",
                true)],
            []);

        var found = PlanCompletedAutomatedReviewRecovery.TryRecover(
            plan,
            "PLAN-001-001",
            sources,
            out var recovered);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(recovered?.ToolCallId, Is.EqualTo("reviewer-thread"));
            Assert.That(recovered?.ReviewerAgentHandle, Is.EqualTo("fact-checker"));
            Assert.That(recovered?.ReviewerDisplayName, Is.EqualTo("Verity Cross"));
            Assert.That(recovered?.ReviewerIdentityVerified, Is.True);
        });
    }

    [Test]
    public async Task Host_ExactCompletedVerdictReentersStrictRecoveryCommand()
    {
        var plan = MakePlan();
        PlanRuntimeInput? observed = null;
        var host = new PlanCompletedAutomatedReviewRecoveryHost(
            () => new PlanCompletedAutomatedReviewRecoverySources(
                [Candidate("tool-1", MakeResult(plan))],
                [],
                []),
            input =>
            {
                observed = input;
                return Task.FromResult(new PlanRuntimeDecision(plan, [], Applied: true));
            });

        await host.RecoverAsync(plan, MakeEffect());

        Assert.That(observed, Is.TypeOf<RecoverAutomatedReviewResultCommand>());
        var command = (RecoverAutomatedReviewResultCommand)observed!;
        Assert.Multiple(() =>
        {
            Assert.That(command.TaskId, Is.EqualTo("PLAN-001-001"));
            Assert.That(command.ResultText, Does.Contain(PlanTaskVerificationResultParser.Marker));
            Assert.That(command.OperationId, Is.EqualTo("operation-1"));
        });
    }

    [Test]
    public async Task Host_ConfirmedMissReentersUnavailableEventInsteadOfThrowing()
    {
        var plan = MakePlan();
        PlanRuntimeInput? observed = null;
        var host = new PlanCompletedAutomatedReviewRecoveryHost(
            () => new PlanCompletedAutomatedReviewRecoverySources([], [], []),
            input =>
            {
                observed = input;
                return Task.FromResult(new PlanRuntimeDecision(plan, [], Applied: true));
            });

        await host.RecoverAsync(plan, MakeEffect());

        Assert.That(observed, Is.TypeOf<CompletedAutomatedReviewRecoveryUnavailableEvent>());
        var unavailable = (CompletedAutomatedReviewRecoveryUnavailableEvent)observed!;
        Assert.Multiple(() =>
        {
            Assert.That(unavailable.RepairKind,
                Is.EqualTo(PlanRuntimeRepairKind.VerificationNoResult));
            Assert.That(unavailable.Message, Is.EqualTo("No verifier result."));
        });
    }

    private static PlanTurnResultCandidate Candidate(
        string id,
        PlanTaskVerificationResult result) =>
        new(
            id,
            "delegate_roster_agent",
            PlanTaskVerificationResultParser.Marker + "\n" + JsonSerializer.Serialize(result),
            IsCompleted: true,
            Success: true);

    private static PlanTaskVerificationResult MakeResult(Plan plan) => new(
        plan.PlanId,
        "PLAN-001-001",
        plan.Revision,
        Commit,
        PlanTaskVerificationVerdict.Accepted,
        "Independent review accepted the candidate.",
        [],
        [],
        "Focused tests passed.",
        []);

    private static PlanRuntimeEffect MakeEffect() => new(
        PlanRuntimeEffectKind.RecoverCompletedAutomatedReview,
        "operation-1",
        EffectId: "effect-1",
        Context: new PlanRuntimeEffectContext(
            TaskId: "PLAN-001-001",
            RepairKind: PlanRuntimeRepairKind.VerificationNoResult,
            Message: "No verifier result."));

    private static Plan MakePlan()
    {
        var now = DateTimeOffset.UtcNow;
        var task = new PlanTask(
            "PLAN-001-001",
            "Implement feature",
            "Work",
            [],
            "high",
            PlanTaskStatus.Verifying,
            Handoff: new PlanTaskHandoff(
                Commit,
                "Candidate",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                now,
                BaselineCommit: "1111111111111111111111111111111111111111",
                CompletionKind: DecomposeStepCompletionKind.Changed));
        return new Plan(
            "PLAN-001",
            "revision-1",
            PlanSource.DecomposeDecision,
            PlanLifecycleStatus.Interrupted,
            "Plan",
            "feature/plan",
            "Summary",
            [task],
            [],
            new PlanProgress(0, 1, task.TaskId),
            new PlanTimestamps(now),
            InterruptionData: new PlanInterruptionData(
                "No verifier result.",
                PlanRecoveryState.PendingRecovery,
                0,
                InterruptedTaskId: task.TaskId));
    }
}
