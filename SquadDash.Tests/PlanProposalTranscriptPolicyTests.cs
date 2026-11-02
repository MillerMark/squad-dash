namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanProposalTranscriptPolicyTests
{
    [TestCase("plan-visualizer-review")]
    [TestCase("plan-human-proof-coverage")]
    [TestCase("decompose-repair")]
    public void InternalPlanTurns_AreSuppressedFromConversation(string sourceTag)
    {
        Assert.That(
            PlanProposalTranscriptPolicy.ShouldSuppressInternalTurn(sourceTag),
            Is.True);
    }

    [Test]
    public void OrdinaryTurns_RemainVisible()
    {
        Assert.That(
            PlanProposalTranscriptPolicy.ShouldSuppressInternalTurn("user-follow-up"),
            Is.False);
    }

    [Test]
    public void SuppressedPlanTurn_DoesNotPromoteAgentReportOrStartSilentFollowUp()
    {
        var decision = PlanProposalTranscriptPolicy.DecideAgentCompletion(
            coordinatorTurnSuppressesTranscript: true,
            sourceTag: "decompose-repair");

        Assert.Multiple(() =>
        {
            Assert.That(decision.SuppressCoordinatorPromotion, Is.True);
            Assert.That(decision.RegisterSilentCompletionFollowUp, Is.False);
        });
    }

    [Test]
    public void OrdinaryTurn_KeepsExistingPromotionAndSilentFollowUpBehavior()
    {
        var decision = PlanProposalTranscriptPolicy.DecideAgentCompletion(
            coordinatorTurnSuppressesTranscript: false,
            sourceTag: "decompose-repair");

        Assert.Multiple(() =>
        {
            Assert.That(decision.SuppressCoordinatorPromotion, Is.False);
            Assert.That(decision.RegisterSilentCompletionFollowUp, Is.True);
        });
    }

    [Test]
    public void VisualizerReview_KeepsExistingRelayBehavior()
    {
        var decision = PlanProposalTranscriptPolicy.DecideAgentCompletion(
            coordinatorTurnSuppressesTranscript: true,
            sourceTag: "plan-visualizer-review");

        Assert.Multiple(() =>
        {
            Assert.That(decision.SuppressCoordinatorPromotion, Is.False);
            Assert.That(decision.RegisterSilentCompletionFollowUp, Is.True);
        });
    }

    [Test]
    public void DirectlyCapturedVerificationResult_SuppressesGenericRelayPrompt()
    {
        var decision = PlanProposalTranscriptPolicy.DecideAgentCompletion(
            coordinatorTurnSuppressesTranscript: true,
            sourceTag: "plan-loop",
            protocolResultCapturedDirectly: true);

        Assert.Multiple(() =>
        {
            Assert.That(decision.SuppressCoordinatorPromotion, Is.True);
            Assert.That(decision.RegisterSilentCompletionFollowUp, Is.False);
        });
    }

    [Test]
    public void DirectlyCapturedVerificationResult_DoesNotDependOnTranscriptPresentationFlag()
    {
        var decision = PlanProposalTranscriptPolicy.DecideAgentCompletion(
            coordinatorTurnSuppressesTranscript: false,
            sourceTag: null,
            protocolResultCapturedDirectly: true);

        Assert.Multiple(() =>
        {
            Assert.That(decision.SuppressCoordinatorPromotion, Is.True);
            Assert.That(decision.RegisterSilentCompletionFollowUp, Is.False);
        });
    }

    [Test]
    public void ProgressMessages_ExplainAgentPurposeAndReassureNoImplementationStarted()
    {
        var review = PlanProposalTranscriptPolicy.BuildContractReviewStatus(correctionReceived: false);
        var repair = PlanProposalTranscriptPolicy.BuildRepairStatus(1, 2, 3);

        Assert.Multiple(() =>
        {
            Assert.That(review, Does.Contain("validation specialist"));
            Assert.That(review, Does.Contain("No implementation has started"));
            Assert.That(repair, Does.Contain("planning specialist"));
            Assert.That(repair, Does.Contain("correction 1 of 2"));
            Assert.That(repair, Does.Contain("3 correctable issues"));
            Assert.That(repair, Does.Contain("No implementation has started"));
        });
    }

    [Test]
    public void ValidatedSummary_IsDerivedFromPersistedPlan()
    {
        var group = new DecomposedTaskGroup(
            "PLAN-20260911",
            "Validated plan title",
            "feature/validated-plan",
            "Authoritative summary from the parsed plan.",
            [
                new DecomposedSubTask("PLAN-20260911-001", "First", [], "high"),
                new DecomposedSubTask("PLAN-20260911-002", "Second", ["PLAN-20260911-001"], "high"),
            ],
            ApprovalGates: [new DecomposedGate("PLAN-20260911-GATE-001", "Review")],
            Validations:
            [
                new DecomposedValidationNode(
                    "PLAN-20260911-VAL-001",
                    "Validate",
                    "Validate the result.",
                    ["PLAN-20260911-002"],
                    [],
                    ["The result is correct."])
            ]);
        var plan = new PendingDecomposePlan("revision-123", group);

        var summary = PlanProposalTranscriptPolicy.BuildValidatedSummary(plan);

        Assert.Multiple(() =>
        {
            Assert.That(summary.Heading, Is.EqualTo("✓ Plan proposal “Validated plan title” is validated and ready for review."));
            Assert.That(summary.Summary, Is.EqualTo("Authoritative summary from the parsed plan."));
            Assert.That(summary.Counts, Is.EqualTo("2 tasks · 1 approval checkpoint · 1 validation"));
            Assert.That(summary.Branch, Is.EqualTo("feature/validated-plan"));
            Assert.That(summary.Identity, Is.EqualTo("Plan ID: PLAN-20260911 · Revision: revision-123"));
        });
    }

    [Test]
    public void Reload_MissingTranscriptAnchorRestoresApprovalAndKeepsInboxAsReminder()
    {
        var decision = PlanProposalTranscriptPolicy.ReconcilePendingPresentation(
            explicitlyRequestedInboxDelivery: false,
            hasActiveMatchingReminder: true,
            reminderExistsIncludingArchive: true,
            activeReminderIsUnread: true,
            createAutomaticReminder: true);

        Assert.Multiple(() =>
        {
            Assert.That(decision.RestoreTranscriptApproval, Is.True);
            Assert.That(decision.CreateInboxReminder, Is.False);
            Assert.That(decision.RefreshInboxReminder, Is.True);
            Assert.That(decision.ScheduleInboxCallout, Is.True);
        });
    }

    [Test]
    public void Reload_UnrepresentedValidatedProposalRestoresTranscriptAndCreatesOneReminder()
    {
        var decision = PlanProposalTranscriptPolicy.ReconcilePendingPresentation(
            explicitlyRequestedInboxDelivery: false,
            hasActiveMatchingReminder: false,
            reminderExistsIncludingArchive: false,
            activeReminderIsUnread: false,
            createAutomaticReminder: true);

        Assert.Multiple(() =>
        {
            Assert.That(decision.RestoreTranscriptApproval, Is.True);
            Assert.That(decision.CreateInboxReminder, Is.True);
            Assert.That(decision.RefreshInboxReminder, Is.False);
        });
    }

    [Test]
    public void CorrectedProposal_RemovesEarlierTerminalSoundingFailureOutcome()
    {
        var failed = new TranscriptTurnRecord(
            DateTimeOffset.Parse("2026-11-02T15:30:00-05:00"),
            DateTimeOffset.Parse("2026-11-02T15:31:00-05:00"),
            "Create a plan",
            string.Empty,
            string.Empty,
            false,
            [],
            HostNotices:
            [
                new TranscriptHostNoticeRecord(
                    "Plan was not staged. The semantic preflight referenced an unknown target.",
                    1,
                    DateTimeOffset.Parse("2026-11-02T15:31:00-05:00")),
            ]);
        var unrelated = failed with
        {
            StartedAt = DateTimeOffset.Parse("2026-11-02T15:32:00-05:00"),
            HostNotices =
            [
                new TranscriptHostNoticeRecord(
                    "A separate informational notice.",
                    1,
                    DateTimeOffset.Parse("2026-11-02T15:32:00-05:00")),
            ],
        };

        var result = PlanProposalTranscriptPolicy.SupersedeLatestStagingFailure(
            [failed, unrelated],
            "PLAN-20261102");

        Assert.Multiple(() =>
        {
            Assert.That(result.RemovedFailure, Is.True);
            Assert.That(result.Turns[0].GetHostNotices(), Is.Empty);
            Assert.That(result.Turns[1].GetHostNotices().Single().Text,
                Is.EqualTo("A separate informational notice."));
        });
    }

    [Test]
    public void CorrectedProposal_SupersedesOnlyItsCorrelatedFailure()
    {
        var now = DateTimeOffset.Parse("2026-11-02T15:31:00-05:00");
        var turn = new TranscriptTurnRecord(
            now,
            now,
            "Create plans",
            string.Empty,
            string.Empty,
            false,
            [],
            HostNotices:
            [
                new TranscriptHostNoticeRecord(
                    PlanProposalTranscriptPolicy.BuildStagingFailureNotice(
                        "PLAN-A", "First plan failed."),
                    1,
                    now),
                new TranscriptHostNoticeRecord(
                    PlanProposalTranscriptPolicy.BuildStagingFailureNotice(
                        "PLAN-B", "Second plan failed."),
                    2,
                    now),
            ]);

        var result = PlanProposalTranscriptPolicy.SupersedeLatestStagingFailure(
            [turn],
            "PLAN-A");

        Assert.Multiple(() =>
        {
            Assert.That(result.RemovedFailure, Is.True);
            Assert.That(result.Turns.Single().GetHostNotices().Single().Text,
                Does.StartWith("Plan proposal PLAN-B was not validated."));
        });
    }

    [Test]
    public void Reload_MultiplePendingPlansDoNotGuessWhichPlanOwnsLegacyFailure()
    {
        var now = DateTimeOffset.Parse("2026-11-02T15:31:00-05:00");
        var turn = new TranscriptTurnRecord(
            now,
            now,
            "Create plans",
            string.Empty,
            string.Empty,
            false,
            [],
            HostNotices:
            [
                new TranscriptHostNoticeRecord(
                    "Plan was not staged. Legacy failure without plan identity.",
                    1,
                    now),
            ]);

        var result = PlanProposalTranscriptPolicy.SupersedeLatestStagingFailure(
            [turn],
            "PLAN-A",
            includeLegacy: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.RemovedFailure, Is.False);
            Assert.That(result.Turns.Single().GetHostNotices(), Has.Count.EqualTo(1));
        });
    }
}
