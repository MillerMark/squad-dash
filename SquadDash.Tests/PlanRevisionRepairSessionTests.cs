using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRevisionRepairSessionTests
{
    [Test]
    public void RecordFailure_OwnsRetryLimitAndPreservesCandidateOriginAndDiagnostics()
    {
        var session = new PlanRevisionRepairSession();
        var payload = new PlanRevisionProposalPayload(
            "REPAIR-20261120",
            "base-1",
            "Preserve this candidate",
            null,
            Operations: [new PlanRevisionOperation("removeApprovalGate", "REPAIR-20261120-GATE-001")]);
        var origin = new PlanRevisionApprovalOrigin(
            payload.PlanId,
            payload.BaseRevision,
            "REPAIR-20261120-GATE-001",
            "target-1",
            3,
            ["legacy#1"],
            HadExplicitNo: true,
            IsProofGate: false);

        var first = session.RecordFailure("first error", payload, origin);
        var second = session.RecordFailure("second error", null);
        var exhausted = session.RecordFailure("third error", null);

        Assert.Multiple(() =>
        {
            Assert.That(first.Disposition, Is.EqualTo(PlanRevisionRepairFailureDisposition.QueueRepair));
            Assert.That(first.AttemptNumber, Is.EqualTo(1));
            Assert.That(second.Disposition, Is.EqualTo(PlanRevisionRepairFailureDisposition.QueueRepair));
            Assert.That(second.AttemptNumber, Is.EqualTo(2));
            Assert.That(exhausted.Disposition, Is.EqualTo(PlanRevisionRepairFailureDisposition.Exhausted));
            Assert.That(exhausted.Proposal, Is.SameAs(payload));
            Assert.That(exhausted.ApprovalOrigin, Is.SameAs(origin));
            Assert.That(exhausted.Diagnostics.Select(item => item.Error),
                Is.EqualTo(new[] { "first error", "second error", "third error" }));
            Assert.That(session.IsRepairPending, Is.False);
            Assert.That(session.ExpectedRepairProposal, Is.Null);
            Assert.That(session.ApprovalOrigin, Is.Null);
        });
    }

    [Test]
    public void ContinueFromRejectedRecovery_StartsANewDiagnosticCycleAndRetainsOrigin()
    {
        var session = new PlanRevisionRepairSession();
        var origin = new PlanRevisionApprovalOrigin(
            "REPAIR-20261120",
            "base-1",
            "REPAIR-20261120-GATE-001",
            "target-1",
            3,
            ["legacy#1"],
            HadExplicitNo: true,
            IsProofGate: false);
        session.ContinueFromRejectedRecovery(
            [new PlanRevisionRepairDiagnostic(2, "prior", Cycle: 4)],
            origin);
        var payload = new PlanRevisionProposalPayload(
            origin.PlanId,
            origin.BaseRevision,
            "Retry candidate",
            null,
            Operations: [new PlanRevisionOperation("removeApprovalGate", origin.GateId)]);

        var transition = session.RecordFailure(
            "retry error",
            payload,
            preserveRecovery: true);

        Assert.Multiple(() =>
        {
            Assert.That(transition.Disposition,
                Is.EqualTo(PlanRevisionRepairFailureDisposition.QueueRepair));
            Assert.That(transition.ApprovalOrigin, Is.SameAs(origin));
            Assert.That(transition.Diagnostics.Last().Cycle, Is.EqualTo(5));
        });
    }

    [Test]
    public void CaptureAndRestore_PreservesBoundedRepairStateAcrossRestart()
    {
        var payload = new PlanRevisionProposalPayload(
            "REPAIR-20261120",
            "base-1",
            "Preserve this candidate",
            null,
            Operations: [new PlanRevisionOperation("removeApprovalGate", "REPAIR-20261120-GATE-001")]);
        var origin = new PlanRevisionApprovalOrigin(
            payload.PlanId,
            payload.BaseRevision,
            "REPAIR-20261120-GATE-001",
            "target-1",
            3,
            ["legacy#1"],
            HadExplicitNo: true,
            IsProofGate: false);
        var original = new PlanRevisionRepairSession();
        original.RecordFailure("first error", payload, origin);

        var restored = new PlanRevisionRepairSession();
        restored.Restore(original.Capture());
        var second = restored.RecordFailure("second error", null);

        Assert.Multiple(() =>
        {
            Assert.That(second.AttemptNumber, Is.EqualTo(2));
            Assert.That(second.Proposal, Is.EqualTo(payload));
            Assert.That(second.ApprovalOrigin, Is.EqualTo(origin));
            Assert.That(second.Diagnostics.Select(item => item.Error),
                Is.EqualTo(new[] { "first error", "second error" }));
        });
    }

    [Test]
    public void WorkflowState_RequiresExactQueueItemAndConsistentPlanIdentity()
    {
        var origin = new PlanRevisionApprovalOrigin(
            "REPAIR-20261120",
            "base-1",
            "REPAIR-20261120-GATE-001",
            "target-1",
            3,
            ["legacy#1"],
            HadExplicitNo: true,
            IsProofGate: false);
        var state = PendingPlanRevisionWorkflowState.Create(
            "queue-1",
            "plan-review-correction-draft",
            origin.PlanId,
            origin.BaseRevision,
            PlanRevisionRepairSessionSnapshot.Initial(origin));

        Assert.Multiple(() =>
        {
            Assert.That(PendingPlanRevisionWorkflowState.MatchesDispatch(
                state, "queue-1", "plan-review-correction-draft"), Is.True);
            Assert.That(PendingPlanRevisionWorkflowState.MatchesDispatch(
                state, "queue-2", "plan-review-correction-draft"), Is.False);
            Assert.That(PendingPlanRevisionWorkflowState.Normalize(
                state with { PlanId = "OTHER-PLAN" }), Is.Null);
        });
    }

    [Test]
    public void WorkflowCollection_RetainsIndependentQueueItemsAndSupersedesOnlyItsRepairSource()
    {
        var coordinator = new PlanRevisionWorkflowCoordinator();
        var first = coordinator.CreateInitial(
            "queue-1",
            PlanRevisionWorkflowCoordinator.DraftSourceTag,
            "PLAN-ONE",
            "revision-1");
        var second = coordinator.CreateInitial(
            "queue-2",
            PlanRevisionWorkflowCoordinator.DraftSourceTag,
            "PLAN-TWO",
            "revision-2");
        var states = PendingPlanRevisionWorkflowState.Upsert(
            PendingPlanRevisionWorkflowState.Upsert([], first),
            second);

        coordinator.ResolveForDispatch(states, first.QueueItemId, first.SourceTag);
        coordinator.RecordFailure(
            "invalid response",
            new PlanRevisionProposalPayload(
                first.PlanId,
                first.BaseRevision,
                "Repair plan one",
                null,
                Operations: [new PlanRevisionOperation("updatePlan", Patch: null)]));
        var repair = coordinator.BindRepairQueueItem("repair-1", first);
        Assert.That(repair, Is.Not.Null);
        states = PendingPlanRevisionWorkflowState.Upsert(
            states,
            repair!,
            supersededQueueItemId: first.QueueItemId);

        Assert.Multiple(() =>
        {
            Assert.That(states.Select(state => state.QueueItemId),
                Is.EquivalentTo(new[] { "repair-1", "queue-2" }));
            Assert.That(PendingPlanRevisionWorkflowState.FindForQueueItem(states, "queue-2")?.PlanId,
                Is.EqualTo("PLAN-TWO"));
        });
    }

    [Test]
    public void RepairIdentity_RejectsConflictingProposalAndApprovalOriginWithoutThrowing()
    {
        var origin = new PlanRevisionApprovalOrigin(
            "PLAN-ONE",
            "revision-1",
            "PLAN-ONE-GATE-001",
            "target-1",
            1,
            ["item-1"],
            HadExplicitNo: true,
            IsProofGate: false);
        var snapshot = new PlanRevisionRepairSessionSnapshot(
            1,
            1,
            new PlanRevisionProposalPayload(
                "PLAN-TWO",
                "revision-2",
                "Wrong plan",
                null,
                Operations: [new PlanRevisionOperation("removeApprovalGate", "PLAN-TWO-GATE-001")]),
            origin,
            [],
            IsRepairPending: true);

        var resolved = PendingPlanRevisionWorkflowState.TryResolveIdentity(
            snapshot,
            prior: null,
            out _,
            out _);

        Assert.That(resolved, Is.False);
    }

    [Test]
    public void ResolveRestored_ClassifiesEachQueuedWorkflowIndependently()
    {
        var coordinator = new PlanRevisionWorkflowCoordinator();
        var active = coordinator.CreateInitial(
            "queue-1",
            PlanRevisionWorkflowCoordinator.DraftSourceTag,
            "PLAN-ONE",
            "revision-1");
        var orphan = coordinator.CreateInitial(
            "queue-2",
            PlanRevisionWorkflowCoordinator.DraftSourceTag,
            "PLAN-TWO",
            "revision-2");

        var resolutions = coordinator.ResolveRestored(
            [active, orphan],
            [(active.QueueItemId, active.SourceTag)],
            new HashSet<string>(StringComparer.Ordinal),
            rejectedRecoveries: null);

        Assert.Multiple(() =>
        {
            Assert.That(resolutions.Single(result => result.Workflow?.QueueItemId == "queue-1").Disposition,
                Is.EqualTo(PlanRevisionWorkflowRestoreDisposition.RestoreActive));
            Assert.That(resolutions.Single(result => result.Workflow?.QueueItemId == "queue-2").Disposition,
                Is.EqualTo(PlanRevisionWorkflowRestoreDisposition.AbandonAndRestoreApproval));
        });
    }

    [Test]
    public void RejectedRecoveryCatalog_RetainsIndependentPlansAndSuppressesTheirApprovals()
    {
        static RejectedPlanRevisionRecoveryState Recovery(string planId, string revision, int minute) =>
            new(
                new PlanRevisionProposalPayload(
                    planId,
                    revision,
                    $"Repair {planId}",
                    null,
                    Operations: [new PlanRevisionOperation("removeApprovalGate", $"{planId}-GATE-001")]),
                "invalid response",
                2,
                DateTimeOffset.UtcNow.AddMinutes(minute));

        var first = Recovery("PLAN-ONE", "revision-1", -2);
        var second = Recovery("PLAN-TWO", "revision-2", -1);
        var newerFirst = Recovery("PLAN-ONE", "revision-1", 0) with { LastError = "newer error" };
        IReadOnlyList<RejectedPlanRevisionRecoveryState> recoveries = [];
        recoveries = RejectedPlanRevisionRecoveryCatalog.Upsert(recoveries, first);
        recoveries = RejectedPlanRevisionRecoveryCatalog.Upsert(recoveries, second);
        recoveries = RejectedPlanRevisionRecoveryCatalog.Upsert(recoveries, newerFirst);

        var suppressed = PlanRevisionWorkflowCoordinator.ResolveSuppressedApprovalPlanIds(
            Array.Empty<PendingPlanRevisionProposal>(),
            currentPlans: [],
            persistedWorkflows: null,
            rejectedRecoveries: recoveries);

        Assert.Multiple(() =>
        {
            Assert.That(recoveries, Has.Count.EqualTo(2));
            Assert.That(RejectedPlanRevisionRecoveryCatalog.Find(recoveries, "PLAN-ONE")?.LastError,
                Is.EqualTo("newer error"));
            Assert.That(suppressed, Is.EquivalentTo(new[] { "PLAN-ONE", "PLAN-TWO" }));
        });
    }

    [Test]
    public void FailureEffects_RestoreCandidateLessTerminalWorkflowAndRetireRecoveryOnlyAfterQueuePersistence()
    {
        var coordinator = new PlanRevisionWorkflowCoordinator();
        var workflow = coordinator.CreateInitial(
            "queue-1",
            PlanRevisionWorkflowCoordinator.DraftSourceTag,
            "PLAN-ONE",
            "revision-1",
            reviewGateId: "GATE-ONE",
            reviewTaskId: "TASK-ONE");
        var proposal = new PlanRevisionProposalPayload(
            workflow.PlanId,
            workflow.BaseRevision,
            "Correct the plan",
            null,
            Operations: [new PlanRevisionOperation("removeApprovalGate", "PLAN-ONE-GATE-001")]);

        var queued = PlanRevisionWorkflowCoordinator.ResolveFailureEffects(
            new PlanRevisionRepairFailureTransition(
                PlanRevisionRepairFailureDisposition.QueueRepair,
                StartedNewCycle: true,
                AttemptNumber: 1,
                Proposal: proposal,
                ApprovalOrigin: null,
                Diagnostics: []),
            workflow);
        var candidateLessTerminal = PlanRevisionWorkflowCoordinator.ResolveFailureEffects(
            new PlanRevisionRepairFailureTransition(
                PlanRevisionRepairFailureDisposition.Exhausted,
                StartedNewCycle: false,
                AttemptNumber: 2,
                Proposal: null,
                ApprovalOrigin: null,
                Diagnostics: []),
            workflow);
        var preservedTerminal = PlanRevisionWorkflowCoordinator.ResolveFailureEffects(
            new PlanRevisionRepairFailureTransition(
                PlanRevisionRepairFailureDisposition.Exhausted,
                StartedNewCycle: false,
                AttemptNumber: 2,
                Proposal: proposal,
                ApprovalOrigin: null,
                Diagnostics: []),
            workflow);
        var matchingReviewContext = new PendingPlanReviewCorrectionContext(
            workflow.QueueItemId,
            workflow.PlanId,
            "GATE-ONE",
            "TASK-ONE");
        var unrelatedReviewContext = matchingReviewContext with { QueueItemId = "queue-other" };

        Assert.Multiple(() =>
        {
            Assert.That(queued.TerminalAction, Is.EqualTo(PlanRevisionRepairTerminalAction.None));
            Assert.That(queued.RetireRejectedRecoveryPlanIdAfterWorkflowPersisted,
                Is.EqualTo(workflow.PlanId));
            Assert.That(candidateLessTerminal.TerminalAction,
                Is.EqualTo(PlanRevisionRepairTerminalAction.RestoreApproval));
            Assert.That(candidateLessTerminal.ReviewContextRelease,
                Is.EqualTo(new PlanRevisionReviewContextRelease(
                    workflow.QueueItemId,
                    workflow.PlanId,
                    workflow.ReviewGateId,
                    RestoreCard: true)));
            Assert.That(preservedTerminal.TerminalAction,
                Is.EqualTo(PlanRevisionRepairTerminalAction.PreserveRejectedRecovery));
            Assert.That(preservedTerminal.ReviewContextRelease,
                Is.EqualTo(new PlanRevisionReviewContextRelease(
                    workflow.QueueItemId,
                    workflow.PlanId,
                    workflow.ReviewGateId,
                    RestoreCard: false)));
            Assert.That(PlanRevisionWorkflowCoordinator.ResolveCorrelatedReviewContextRelease(
                    candidateLessTerminal,
                    matchingReviewContext),
                Is.EqualTo(candidateLessTerminal.ReviewContextRelease));
            Assert.That(PlanRevisionWorkflowCoordinator.ResolveCorrelatedReviewContextRelease(
                    candidateLessTerminal,
                    unrelatedReviewContext),
                Is.Null);
            Assert.That(PlanRevisionWorkflowCoordinator.ResolveCorrelatedReviewContextRelease(
                    queued,
                    matchingReviewContext),
                Is.Null);
            Assert.That(PlanRevisionWorkflowCoordinator.ResolveCorrelatedReviewContextRelease(
                    candidateLessTerminal,
                    null),
                Is.Null);
            Assert.That(PlanRevisionWorkflowCoordinator.ShouldClearCorrelatedGateResponse(
                    candidateLessTerminal.ReviewContextRelease!,
                    (workflow.PlanId, workflow.ReviewGateId!)),
                Is.True);
            Assert.That(PlanRevisionWorkflowCoordinator.ShouldClearCorrelatedGateResponse(
                    candidateLessTerminal.ReviewContextRelease!,
                    (workflow.PlanId, "GATE-OTHER")),
                Is.False);
        });
    }
}
