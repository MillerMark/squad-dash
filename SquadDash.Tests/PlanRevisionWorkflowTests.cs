using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRevisionWorkflowTests
{
    [Test]
    public void TranscriptPresentation_UsesSingularAndPluralNoChangeSummaries()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                PlanRevisionTranscriptPresentation.BuildNoChanges(0),
                Is.EqualTo("No changes found in the plan revision."));
            Assert.That(
                PlanRevisionTranscriptPresentation.BuildNoChanges(1),
                Is.EqualTo("No changes found in the plan revision. Preserved 1 completed or active task."));
            Assert.That(
                PlanRevisionTranscriptPresentation.BuildNoChanges(2),
                Is.EqualTo("No changes found in the plan revision. Preserved 2 completed or active tasks."));
        });
    }

    [Test]
    public void TranscriptPresentation_DeterministicallyNamesPreservedReopenedAndUpdatedSteps()
    {
        var group = MakeGroup() with
        {
            Tasks =
            [
                .. MakeGroup().Tasks,
                MakeTask("004", "Prepare release", ["REVISION-20260806-003"]),
            ],
        };
        var revision = PendingDecomposePlanStore.ComputeRevision(group);
        var original = PendingDecomposePlanAdapter.ToPlan(
            new PendingDecomposePlan(revision, group),
            new DateTimeOffset(2026, 8, 6, 12, 0, 0, TimeSpan.Zero));
        var before = original with
        {
            RevisionNumber = 1,
            Tasks = original.Tasks.Select((task, index) => index is 0 or 1
                ? task with { Status = PlanTaskStatus.Complete }
                : task).ToArray(),
            Progress = new PlanProgress(2, 4),
        };
        var after = before with
        {
            Revision = "revision-2",
            RevisionNumber = 2,
            Tasks = before.Tasks.Select((task, index) => index switch
            {
                1 => task with
                {
                    Description = "Run revised safe gaze",
                    Status = PlanTaskStatus.Pending,
                },
                2 => task with { Description = "Verify revised gaze behavior" },
                3 => task with { Description = "Prepare revised release" },
                _ => task,
            }).ToArray(),
            Progress = new PlanProgress(1, 4),
        };

        var summary = PlanRevisionTranscriptPresentation.BuildApplied(
            before,
            after,
            new HashSet<string>([before.Tasks[1].TaskId], StringComparer.Ordinal));

        Assert.That(summary, Is.EqualTo(
            "✅ Plan revision 2 approved. Step 1 remains complete. " +
            "Step 2 was reopened because its requirements changed; Steps 3–4 were updated."));
    }

    [Test]
    public void TranscriptPresentation_UsesSingularStepGrammarForOneUpdatedStep()
    {
        var before = MakePlan() with
        {
            RevisionNumber = 2,
            Tasks = MakePlan().Tasks.Select((task, index) => index == 2
                ? task with { DisplayStepLabel = "7" }
                : task).ToArray(),
        };
        var after = before with
        {
            Revision = "revision-3",
            RevisionNumber = 3,
            Tasks = before.Tasks.Select((task, index) => index == 2
                ? task with { Description = "Revised final verification" }
                : task).ToArray(),
        };

        var summary = PlanRevisionTranscriptPresentation.BuildApplied(
            before,
            after,
            new HashSet<string>(StringComparer.Ordinal));

        Assert.That(summary, Is.EqualTo(
            "✅ Plan revision 3 approved. Step 7 was updated."));
    }

    [Test]
    public void TranscriptPresentation_NamesTheStepWhereExecutionResumed()
    {
        var plan = MakePlan();

        Assert.That(
            PlanRevisionTranscriptPresentation.BuildExecutionResumed(
                plan,
                plan.Tasks[1].TaskId),
            Is.EqualTo("↩ Execution resumed at Step 2."));
    }

    [Test]
    public void ApprovalPresentation_CombinesInterruptedRecoveryWithCurrentSavedRevision()
    {
        var plan = MakePlan() with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            InterruptionData = new PlanInterruptionData(
                "The step result was invalid after automatic repair.",
                PlanRecoveryState.PendingRecovery,
                3,
                InterruptedTaskId: "REVISION-20260806-002",
                AttentionCategory: PlanAttentionCategory.AutomaticWorkExhausted),
        };
        var pending = new PendingPlanRevisionProposal(
            "proposal-1",
            new DateTimeOffset(2026, 10, 12, 8, 46, 0, TimeSpan.FromHours(-4)),
            new PlanRevisionProposalPayload(
                plan.PlanId,
                plan.Revision,
                "Use the narrower supervised path.",
                null,
                Operations: []));

        var presentation = PlanRevisionApprovalPresentationBuilder.Build(plan, pending);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.OwnsInterruptedRecovery, Is.True);
            Assert.That(presentation.Title, Is.EqualTo("Plan stopped - saved revision ready"));
            Assert.That(presentation.Context, Does.Contain("Build feature"));
            Assert.That(presentation.RecordedReason, Does.Contain("invalid after automatic repair"));
            Assert.That(presentation.Recommendation, Does.Contain("saved on Oct 12, 2026"));
            Assert.That(presentation.Recommendation, Does.Contain("review the proposed plan, then approve it"));
            Assert.That(presentation.Status, Does.Contain("continue from the preserved interruption"));
        });
    }

    [Test]
    public void ApprovalPresentation_DoesNotReplaceRecoveryForStaleProposal()
    {
        var plan = MakePlan() with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            InterruptionData = new PlanInterruptionData(
                "Stopped",
                PlanRecoveryState.PendingRecovery,
                1,
                InterruptedTaskId: "REVISION-20260806-002"),
        };
        var pending = new PendingPlanRevisionProposal(
            "proposal-stale",
            DateTimeOffset.UtcNow,
            new PlanRevisionProposalPayload(
                plan.PlanId,
                "older-revision",
                "Old proposal",
                null,
                Operations: []));

        var presentation = PlanRevisionApprovalPresentationBuilder.Build(plan, pending);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.OwnsInterruptedRecovery, Is.False);
            Assert.That(presentation.Title, Is.EqualTo("Plan Revision - Approval Required"));
            Assert.That(presentation.Context, Is.Null);
        });
    }

    [Test]
    public void PromptAttachment_RoundTripsPlanIdentityAndBaseRevision()
    {
        var plan = MakePlan();

        var attachment = PlanRevisionPromptContextParser.BuildAttachment(plan);

        Assert.That(PlanRevisionPromptContextParser.TryParse(attachment, out var context), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(context!.PlanId, Is.EqualTo(plan.PlanId));
            Assert.That(context.BaseRevision, Is.EqualTo(plan.Revision));
            Assert.That(attachment, Does.Contain("CURRENT_PLAN_JSON:"));
            Assert.That(attachment, Does.Contain("delta operations only"));
            Assert.That(attachment, Does.Contain("reference input only"));
            Assert.That(attachment, Does.Contain("approval gate"));
            Assert.That(attachment, Does.Contain("never leave the rejected question unchanged"));
        });
    }

    [Test]
    public void Apply_IdenticalDefinition_ReturnsNoChanges()
    {
        var plan = MakePlan();
        var proposal = PendingDecomposePlanAdapter.FromPlan(plan).Group;

        var result = PlanRevisionApplier.Apply(plan, proposal, plan.Revision, DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.NoChanges));
            Assert.That(result.AppliedChangeCount, Is.Zero);
            Assert.That(result.UpdatedPlan, Is.Null);
        });
    }

    [Test]
    public void Apply_ChangedPendingTask_IncrementsRevisionAndPreservesRuntimeState()
    {
        var plan = MakePlan() with { LifecycleStatus = PlanLifecycleStatus.Approved };
        var proposal = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        proposal = proposal with
        {
            Tasks = proposal.Tasks.Select(task => task.Id.EndsWith("003", StringComparison.Ordinal)
                ? task with { Description = "Revised downstream implementation" }
                : task).ToArray(),
        };
        var revisedAt = new DateTimeOffset(2026, 8, 6, 15, 0, 0, TimeSpan.Zero);

        var result = PlanRevisionApplier.Apply(plan, proposal, plan.Revision, revisedAt);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied));
            Assert.That(result.AppliedChangeCount, Is.EqualTo(1));
            Assert.That(result.UpdatedPlan!.Revision, Is.Not.EqualTo(plan.Revision));
            Assert.That(result.UpdatedPlan.RevisionNumber, Is.EqualTo(2));
            Assert.That(result.UpdatedPlan.RevisedAt, Is.EqualTo(revisedAt));
            Assert.That(result.UpdatedPlan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Approved));
            Assert.That(result.UpdatedPlan.Tasks[2].Description, Is.EqualTo("Revised downstream implementation"));
        });
    }

    [Test]
    public void Apply_ChangedApprovedGateDefinition_ResetsItToPending()
    {
        var plan = MakePlanWithTerminalGateAndValidation();
        var source = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        var proposal = source with
        {
            ApprovalGates = source.ApprovalGates!.Select(gate => gate with
            {
                Message = "Review the revised production boundary",
                BeforeTaskIds = ["REVISION-20260806-003"],
            }).ToArray(),
        };

        var result = PlanRevisionApplier.Apply(plan, proposal, plan.Revision, DateTimeOffset.UtcNow);
        var revised = result.UpdatedPlan!.ApprovalGates.Single();

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
            Assert.That(revised.Message, Is.EqualTo("Review the revised production boundary"));
            Assert.That(revised.Status, Is.EqualTo(PlanGateStatus.Pending));
            Assert.That(revised.ResolvedAt, Is.Null);
            Assert.That(revised.ResolvedBy, Is.Null);
            Assert.That(revised.ResolutionNote, Is.Null);
        });
    }

    [Test]
    public void Apply_ChangedAwaitingApprovalGateDefinition_LeavesPlanAwaitingReopenedGate()
    {
        var basePlan = MakePlan();
        var taskId = basePlan.Tasks[1].TaskId;
        var gate = new PlanApprovalGate(
            taskId + "-HUMAN-PROOF",
            "Confirm the old editor behavior.",
            [taskId],
            [basePlan.Tasks[2].TaskId],
            PlanGateStatus.AwaitingApproval,
            RequestedAt: DateTimeOffset.UtcNow,
            PlanRevision: basePlan.Revision,
            NotifiedAt: DateTimeOffset.UtcNow,
            ReworkCount: 1,
            LastReworkRequestedAt: DateTimeOffset.UtcNow,
            LastReworkInstructions: "Recheck the old editor.",
            ProofEvidence:
            [
                new PlanTaskProofEvidence("legacy", "human-review", "Old observation"),
            ],
            Question: "Is the old editor behavior correct?",
            HumanReviewSelections:
            [
                new PlanHumanReviewSelection(
                    "legacy#1",
                    false,
                    "abc123",
                    DateTimeOffset.UtcNow,
                    Answer: PlanHumanReviewAnswer.No,
                    Note: "The old behavior is wrong."),
            ]);
        var plan = basePlan with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks = basePlan.Tasks.Select(task => task.TaskId == taskId
                ? task with { Status = PlanTaskStatus.Complete, Commit = "abc123" }
                : task).ToArray(),
            ApprovalGates = [gate],
            Progress = new PlanProgress(1, 3),
        };
        var proposal = PendingDecomposePlanAdapter.FromPlan(plan).Group with
        {
            ApprovalGates =
            [
                new DecomposedGate(
                    gate.GateId,
                    "Confirm the revised editor behavior.",
                    [taskId],
                    [basePlan.Tasks[2].TaskId],
                    null,
                    "Is the revised editor behavior correct?"),
            ],
        };

        var result = PlanRevisionApplier.Apply(plan, proposal, plan.Revision, DateTimeOffset.UtcNow);
        var revisedGate = result.UpdatedPlan!.ApprovalGates.Single();

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
            Assert.That(result.UpdatedPlan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.AwaitingApproval));
            Assert.That(revisedGate.Status, Is.EqualTo(PlanGateStatus.AwaitingApproval));
            Assert.That(revisedGate.Message, Is.EqualTo("Confirm the revised editor behavior."));
            Assert.That(revisedGate.Question, Is.EqualTo("Is the revised editor behavior correct?"));
            Assert.That(revisedGate.RequestedAt, Is.Not.Null);
            Assert.That(revisedGate.NotifiedAt, Is.Not.Null);
            Assert.That(revisedGate.PlanRevision, Is.EqualTo(result.UpdatedPlan.Revision));
            Assert.That(revisedGate.ReworkCount, Is.Zero);
            Assert.That(revisedGate.LastReworkRequestedAt, Is.Null);
            Assert.That(revisedGate.LastReworkInstructions, Is.Null);
            Assert.That(revisedGate.ProofEvidence, Is.Null);
            Assert.That(revisedGate.HumanReviewSelections, Is.Null);
        });
    }

    [Test]
    public void Apply_RemovedAwaitingApprovalGate_DoesNotResurrectIt()
    {
        var basePlan = MakePlan();
        var gate = new PlanApprovalGate(
            "REVISION-20260806-GATE-REMOVE",
            "Resolve the old decision.",
            [basePlan.Tasks[0].TaskId],
            [basePlan.Tasks[1].TaskId],
            PlanGateStatus.AwaitingApproval,
            RequestedAt: DateTimeOffset.UtcNow,
            PlanRevision: basePlan.Revision,
            Question: "Is the old decision correct?",
            HumanReviewSelections:
            [
                new PlanHumanReviewSelection(
                    "legacy#1",
                    false,
                    PlanHumanReviewChecklist.UncommittedCandidate,
                    DateTimeOffset.UtcNow,
                    Answer: PlanHumanReviewAnswer.No,
                    Note: "Use the corrected contract."),
            ]);
        var plan = basePlan with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            ApprovalGates = [gate],
        };
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "The old decision is incorporated into the corrected contract.",
            null,
            Operations:
            [
                new PlanRevisionOperation("removeApprovalGate", gate.GateId),
            ]);
        var materialized = PlanRevisionDeltaApplier.TryPrepare(
            plan,
            payload,
            out var prepared,
            out var materializationError);

        var result = PlanRevisionApplier.Apply(
            plan,
            prepared!,
            DateTimeOffset.UtcNow);
        var editedPending = new PendingPlanRevisionProposal(
            "edited-removal",
            DateTimeOffset.UtcNow,
            payload with
            {
                RevisedPlan = prepared!.RevisedPlan with { Summary = "User-edited removal proposal." },
                Operations = null,
            },
            ExplicitlyRemovedApprovalGateIds: [gate.GateId]);
        var editedPrepared = PlanRevisionDeltaApplier.TryPrepare(
            plan,
            editedPending,
            out var preparedAfterEdit,
            out var editedPreparationError);
        var editedResult = PlanRevisionApplier.Apply(
            plan,
            preparedAfterEdit!,
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(materialized, Is.True, materializationError);
            Assert.That(prepared!.ExplicitlyRemovedApprovalGateIds, Does.Contain(gate.GateId));
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
            Assert.That(result.UpdatedPlan!.ApprovalGates, Is.Empty);
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(result.UpdatedPlan), Is.True);
            Assert.That(editedPrepared, Is.True, editedPreparationError);
            Assert.That(preparedAfterEdit!.ExplicitlyRemovedApprovalGateIds, Does.Contain(gate.GateId));
            Assert.That(editedResult.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), editedResult.Error);
            Assert.That(editedResult.UpdatedPlan!.ApprovalGates, Is.Empty);
        });
    }

    [Test]
    public void Apply_LegacyWholePlanOmission_PreservesResolvedGateAndValidRevision()
    {
        var basePlan = MakePlan();
        var gate = new PlanApprovalGate(
            "REVISION-20260806-GATE-RESOLVED",
            "Preserve the resolved decision history.",
            [basePlan.Tasks[0].TaskId],
            [basePlan.Tasks[1].TaskId],
            PlanGateStatus.Approved,
            RequestedAt: DateTimeOffset.UtcNow.AddMinutes(-2),
            ResolvedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            ResolutionNote: "Approved before the legacy revision was proposed.",
            PlanRevision: basePlan.Revision,
            ResolvedBy: "user",
            Question: "Was the original boundary approved?");
        var plan = basePlan with { ApprovalGates = [gate] };
        var legacyProposal = PendingDecomposePlanAdapter.FromPlan(plan).Group with
        {
            Summary = "A legacy whole-plan proposal changed the summary.",
            ApprovalGates = [],
        };
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Legacy proposal",
            null,
            RevisedPlan: legacyProposal);
        var materialized = PlanRevisionDeltaApplier.TryPrepare(
            plan,
            payload,
            out var prepared,
            out var materializationError);

        var result = PlanRevisionApplier.Apply(
            plan,
            prepared!,
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(materialized, Is.True, materializationError);
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
            Assert.That(result.UpdatedPlan!.ApprovalGates, Has.Count.EqualTo(1));
            Assert.That(result.UpdatedPlan.ApprovalGates[0].GateId, Is.EqualTo(gate.GateId));
            Assert.That(result.UpdatedPlan.ApprovalGates[0].Status, Is.EqualTo(PlanGateStatus.Approved));
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(result.UpdatedPlan), Is.True);
        });
    }

    [Test]
    public void ApprovalOriginPolicy_ActiveSubmissionCannotSilentlyProceedWithoutCurrentToken()
    {
        var (plan, _) = MakeRejectedDecisionOrigin();
        var gate = plan.ApprovalGates.Single();
        var items = PlanHumanReviewChecklist.Build(plan, [gate])
            .Where(item => !item.IsChecked)
            .ToArray();

        var captured = PlanRevisionApprovalOriginPolicy.TryCaptureSubmittedCorrection(
            plan,
            null,
            items,
            out var origin,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(captured, Is.False);
            Assert.That(origin, Is.Null);
            Assert.That(error, Does.Contain("changed"));
            Assert.That(error, Does.Contain("Refresh"));
        });
    }

    [Test]
    public void ApprovalOriginPolicy_RejectsCorrectionWhenDurableRequestVersionAdvanced()
    {
        var (plan, origin) = MakeRejectedDecisionOrigin();

        var accepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan,
            plan,
            new HashSet<string>(StringComparer.Ordinal),
            origin,
            out var error,
            currentRequestVersion: origin.RequestVersion + 1);

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.False);
            Assert.That(error, Does.Contain($"version {origin.RequestVersion}"));
            Assert.That(error, Does.Contain($"{origin.RequestVersion + 1}"));
        });
    }

    [Test]
    public void ApprovalOriginPolicy_RejectsTaskOnlyRevisionThatLeavesRejectedDecisionUnchanged()
    {
        var (plan, origin) = MakeRejectedDecisionOrigin();
        var revised = plan with
        {
            Revision = "revised-definition",
            Tasks = plan.Tasks.Select(task => task.TaskId.EndsWith("003", StringComparison.Ordinal)
                ? task with { Description = "Corrected downstream task contract." }
                : task).ToArray(),
        };

        var accepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan,
            revised,
            new HashSet<string>(StringComparer.Ordinal),
            origin,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.False);
            Assert.That(error, Does.Contain(origin.GateId));
            Assert.That(error, Does.Contain("removeApprovalGate"));
            Assert.That(error, Does.Contain("update"));
        });
    }

    [Test]
    public void ApprovalOriginPolicy_AcceptsRemovedOrRewordedRejectedDecisionGate()
    {
        var (plan, origin) = MakeRejectedDecisionOrigin();
        var removed = plan with
        {
            Revision = "removed-gate-revision",
            ApprovalGates = [],
        };
        var reworded = plan with
        {
            Revision = "reworded-gate-revision",
            ApprovalGates =
            [
                plan.ApprovalGates.Single() with
                {
                    Status = PlanGateStatus.Pending,
                    Question = "Does each corrected control use one horizontal and one vertical channel?",
                    RequestedAt = null,
                    NotifiedAt = null,
                    HumanReviewSelections = null,
                },
            ],
        };

        var removedAccepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, removed, new HashSet<string>(StringComparer.Ordinal), origin, out var removedError);
        var rewordedAccepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, reworded, new HashSet<string>(StringComparer.Ordinal), origin, out var rewordedError);

        Assert.Multiple(() =>
        {
            Assert.That(removedAccepted, Is.True, removedError);
            Assert.That(rewordedAccepted, Is.True, rewordedError);
        });
    }

    [Test]
    public void ApprovalOriginPolicy_RejectedDecisionDoesNotAcceptReviewedWorkReopen()
    {
        var (plan, origin) = MakeRejectedDecisionOrigin();

        var accepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan,
            plan,
            new HashSet<string>(plan.ApprovalGates.Single().AfterTaskIds, StringComparer.Ordinal),
            origin,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.False);
            Assert.That(error, Does.Contain("rejected decision item"));
        });
    }

    [Test]
    public void ApprovalOriginPolicy_RejectsChangeToDifferentQuestionInSameDecisionGate()
    {
        var basePlan = MakePlan();
        var gate = MakeRejectedDecisionGate(
            "REVISION-20260806-GATE-MULTI",
            "Should the rejected decision remain? Should the unrelated decision remain?",
            basePlan.Tasks[0].TaskId);
        var plan = basePlan with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            ApprovalGates = [gate],
        };
        var token = new ApprovalClickToken(plan.PlanId, plan.Revision, 6, [gate.GateId]);
        var rejectedItem = PlanHumanReviewChecklist.Build(plan, [gate]).Single(item =>
            string.Equals(item.ItemId, "legacy#1", StringComparison.Ordinal));
        var origin = PlanRevisionApprovalOriginPolicy.CreateBatch(plan, token, [rejectedItem]);
        var revised = plan with
        {
            ApprovalGates =
            [
                gate with
                {
                    Question = "Should the rejected decision remain? Is the unrelated decision now acceptable?",
                },
            ],
        };

        var accepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, revised, new HashSet<string>(StringComparer.Ordinal), origin, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.False);
            Assert.That(error, Does.Contain("legacy#1"));
        });
    }

    [Test]
    public void ApprovalOriginPolicy_ProofItemRejectsUnrelatedGateChangesAndReopens()
    {
        var (plan, origin, rejectedRequirementId, unrelatedFixtureTaskId) = MakeRejectedProofOrigin();
        var gate = plan.ApprovalGates.Single();
        var changedMessage = plan with
        {
            ApprovalGates = [gate with { Message = "A different gate heading." }],
        };
        var changedOtherProof = plan with
        {
            ApprovalGates =
            [
                gate with
                {
                    ProofRequirements = gate.ProofRequirements!.Select(requirement =>
                        string.Equals(requirement.RequirementId, rejectedRequirementId, StringComparison.Ordinal)
                            ? requirement
                            : requirement with { Description = "Changed unrelated proof contract." }).ToArray(),
                },
            ],
        };

        var messageAccepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, changedMessage, new HashSet<string>(StringComparer.Ordinal), origin, out var messageError);
        var otherProofAccepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, changedOtherProof, new HashSet<string>(StringComparer.Ordinal), origin, out var otherProofError);
        var unrelatedReopenAccepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, plan, new HashSet<string>([unrelatedFixtureTaskId], StringComparer.Ordinal), origin,
            out var unrelatedReopenError);

        Assert.Multiple(() =>
        {
            Assert.That(messageAccepted, Is.False, messageError);
            Assert.That(otherProofAccepted, Is.False, otherProofError);
            Assert.That(unrelatedReopenAccepted, Is.False, unrelatedReopenError);
        });
    }

    [Test]
    public void ApprovalOriginPolicy_ProofItemAcceptsExactContractFixtureOrReviewedWorkChange()
    {
        var (plan, origin, rejectedRequirementId, _) = MakeRejectedProofOrigin();
        var gate = plan.ApprovalGates.Single();
        var rejectedProof = gate.ProofRequirements!.Single(requirement =>
            string.Equals(requirement.RequirementId, rejectedRequirementId, StringComparison.Ordinal));
        var changedExactProof = plan with
        {
            ApprovalGates =
            [
                gate with
                {
                    ProofRequirements = gate.ProofRequirements!.Select(requirement =>
                        string.Equals(requirement.RequirementId, rejectedRequirementId, StringComparison.Ordinal)
                            ? requirement with { Question = "Does the corrected exact proof now pass?" }
                            : requirement).ToArray(),
                },
            ],
        };

        var contractAccepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, changedExactProof, new HashSet<string>(StringComparer.Ordinal), origin, out var contractError);
        var fixtureAccepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, plan, new HashSet<string>([rejectedProof.FixtureTaskId!], StringComparer.Ordinal), origin,
            out var fixtureError);
        var reviewedWorkAccepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, plan, new HashSet<string>(gate.AfterTaskIds, StringComparer.Ordinal), origin,
            out var reviewedWorkError);

        Assert.Multiple(() =>
        {
            Assert.That(contractAccepted, Is.True, contractError);
            Assert.That(fixtureAccepted, Is.True, fixtureError);
            Assert.That(reviewedWorkAccepted, Is.True, reviewedWorkError);
        });
    }

    [Test]
    public void ApprovalOriginPolicy_ReorderingReviewedTasksDoesNotReconcileUnchangedProofItem()
    {
        var (basePlan, _, rejectedRequirementId, _) = MakeRejectedProofOrigin();
        var sourceGate = basePlan.ApprovalGates.Single() with
        {
            AfterTaskIds = [basePlan.Tasks[0].TaskId, basePlan.Tasks[1].TaskId],
        };
        var plan = basePlan with { ApprovalGates = [sourceGate] };
        var token = new ApprovalClickToken(plan.PlanId, plan.Revision, 5, [sourceGate.GateId]);
        var submittedItem = PlanHumanReviewChecklist.Build(plan, [sourceGate]).Single(item =>
            string.Equals(item.ItemId, rejectedRequirementId, StringComparison.Ordinal));
        var origin = PlanRevisionApprovalOriginPolicy.CreateBatch(plan, token, [submittedItem]);
        var revised = plan with
        {
            ApprovalGates =
            [
                sourceGate with
                {
                    AfterTaskIds = [basePlan.Tasks[1].TaskId, basePlan.Tasks[0].TaskId],
                },
            ],
        };

        var accepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan,
            revised,
            new HashSet<string>(StringComparer.Ordinal),
            origin,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(origin.GateOrigins!.Single().ReviewedTaskIds,
                Is.EqualTo(sourceGate.AfterTaskIds.OrderBy(taskId => taskId, StringComparer.Ordinal)));
            Assert.That(accepted, Is.False);
            Assert.That(error, Does.Contain("would retain the same review contract"));
        });
    }

    [Test]
    public void ApprovalOriginPolicy_BatchRequiresEverySubmittedGateToReconcile()
    {
        var basePlan = MakePlan();
        var first = MakeRejectedDecisionGate(
            "REVISION-20260806-GATE-FIRST",
            "Should the first decision remain?",
            basePlan.Tasks[0].TaskId);
        var second = MakeRejectedDecisionGate(
            "REVISION-20260806-GATE-SECOND",
            "Should the second decision remain?",
            basePlan.Tasks[1].TaskId);
        var plan = basePlan with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            ApprovalGates = [first, second],
        };
        var token = new ApprovalClickToken(plan.PlanId, plan.Revision, 8, [first.GateId, second.GateId]);
        var items = PlanHumanReviewChecklist.Build(plan, plan.ApprovalGates)
            .Where(item => !item.IsChecked)
            .ToArray();
        var origin = PlanRevisionApprovalOriginPolicy.CreateBatch(plan, token, items);
        var onlyFirstChanged = plan with
        {
            ApprovalGates =
            [
                first with { Question = "Is the corrected first decision acceptable?" },
                second,
            ],
        };
        var bothChanged = plan with
        {
            ApprovalGates =
            [
                first with { Question = "Is the corrected first decision acceptable?" },
                second with { Question = "Is the corrected second decision acceptable?" },
            ],
        };

        var partialAccepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, onlyFirstChanged, new HashSet<string>(StringComparer.Ordinal), origin, out var partialError);
        var completeAccepted = PlanRevisionApprovalOriginPolicy.TryValidate(
            plan, bothChanged, new HashSet<string>(StringComparer.Ordinal), origin, out var completeError);

        Assert.Multiple(() =>
        {
            Assert.That(origin.GateOrigins, Has.Count.EqualTo(2));
            Assert.That(partialAccepted, Is.False);
            Assert.That(partialError, Does.Contain(second.GateId));
            Assert.That(completeAccepted, Is.True, completeError);
        });
    }

    [Test]
    public void Apply_ChangedFailedValidationDefinition_ResetsItToPending()
    {
        var plan = MakePlanWithTerminalGateAndValidation();
        var source = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        var proposal = source with
        {
            Validations = source.Validations!.Select(validation => validation with
            {
                Title = "Revised production and commissioning boundary",
                AfterTaskIds = ["REVISION-20260806-001", "REVISION-20260806-002"],
            }).ToArray(),
        };

        var result = PlanRevisionApplier.Apply(plan, proposal, plan.Revision, DateTimeOffset.UtcNow);
        var revised = result.UpdatedPlan!.Validations!.Single();

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
            Assert.That(revised.Title, Is.EqualTo("Revised production and commissioning boundary"));
            Assert.That(revised.Status, Is.EqualTo(PlanValidationStatus.Pending));
            Assert.That(revised.StartedAt, Is.Null);
            Assert.That(revised.CompletedAt, Is.Null);
            Assert.That(revised.ValidatedCommit, Is.Null);
            Assert.That(revised.Summary, Is.Null);
            Assert.That(revised.Evidence, Is.Null);
        });
    }

    [Test]
    public void Apply_UnchangedTerminalGateAndValidation_PreservesTheirRuntimeHistory()
    {
        var plan = MakePlanWithTerminalGateAndValidation();
        var source = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        var proposal = source with
        {
            Tasks = source.Tasks.Select(task => task.Id.EndsWith("003", StringComparison.Ordinal)
                ? task with { Description = "Revised downstream implementation" }
                : task).ToArray(),
        };

        var result = PlanRevisionApplier.Apply(plan, proposal, plan.Revision, DateTimeOffset.UtcNow);
        var gate = result.UpdatedPlan!.ApprovalGates.Single();
        var validation = result.UpdatedPlan.Validations!.Single();

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
            Assert.That(gate.Status, Is.EqualTo(PlanGateStatus.Approved));
            Assert.That(gate.ResolvedBy, Is.EqualTo("Mark"));
            Assert.That(gate.ResolutionNote, Is.EqualTo("Approved original boundary"));
            Assert.That(validation.Status, Is.EqualTo(PlanValidationStatus.Failed));
            Assert.That(validation.ValidatedCommit, Is.EqualTo("abc123"));
            Assert.That(validation.Summary, Is.EqualTo("Original validation failed"));
            Assert.That(validation.Evidence, Is.EqualTo(new[] { "original evidence" }));
        });
    }

    [Test]
    public void Apply_AfterExecutionStarts_PreservesExistingLabelsAndOrigins()
    {
        var original = MakePlan();
        var addedAt = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var origin = new PlanTaskExecutionOrigin(
            original.Tasks[2].TaskId, "Talia Rune", "A prerequisite was required.",
            addedAt, "attempt-1");
        var automatic = new PlanTask(
            "REVISION-20260806-AMD-001", "Prepare prerequisite", "Original prerequisite.",
            [original.Tasks[1].TaskId], "high", PlanTaskStatus.Pending,
            AgentRoutingMode: "generic",
            GenericAgentReason: "This prerequisite was added by the coordinator during execution and has no preapproved roster assignment.",
            DisplayStepLabel: "2a",
            ExecutionOrigin: origin,
            ResumeInstructions: "Resume Step 3 afterward.",
            AutomaticContinuationCount: 1);
        var plan = original with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = [original.Tasks[0], original.Tasks[1], automatic,
                original.Tasks[2] with { DependsOn = [automatic.TaskId] }],
            Progress = new PlanProgress(0, 4),
            Timestamps = original.Timestamps with { StartedAt = addedAt },
        };
        var proposal = PendingDecomposePlanAdapter.FromPlan(plan).Group with
        {
            Tasks = PendingDecomposePlanAdapter.FromPlan(plan).Group.Tasks.Select(task =>
                task.Id == automatic.TaskId
                    ? task with { Description = "Revised prerequisite." }
                    : task).ToArray(),
        };

        var result = PlanRevisionApplier.Apply(plan, proposal, plan.Revision, addedAt.AddMinutes(5));
        var revised = result.UpdatedPlan!.Tasks.Single(task => task.TaskId == automatic.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
            Assert.That(revised.Description, Is.EqualTo("Revised prerequisite."));
            Assert.That(revised.DisplayStepLabel, Is.EqualTo("2a"));
            Assert.That(revised.ExecutionOrigin, Is.EqualTo(origin));
            Assert.That(revised.ResumeInstructions, Is.EqualTo("Resume Step 3 afterward."));
            Assert.That(revised.AutomaticContinuationCount, Is.EqualTo(1));
            Assert.That(result.UpdatedPlan.Tasks.Single(task => task.TaskId == original.Tasks[2].TaskId)
                .DisplayStepLabel, Is.EqualTo("3"));
        });
    }

    [Test]
    public void Apply_AfterExecutionStarts_AssignsSuffixToNewTaskWithoutRenumberingExistingTasks()
    {
        var original = MakePlan();
        var startedAt = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var plan = original with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Timestamps = original.Timestamps with { StartedAt = startedAt },
        };
        var group = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        var inserted = new DecomposedSubTask(
            "REVISION-20260806-004", "Prepare verification", [group.Tasks[1].Id],
            "high", "Prepare verification");
        var proposal = group with
        {
            Tasks = [group.Tasks[0], group.Tasks[1], inserted,
                group.Tasks[2] with { DependsOn = [inserted.Id] }],
        };

        var result = PlanRevisionApplier.Apply(plan, proposal, plan.Revision, startedAt.AddMinutes(5));

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
            Assert.That(result.UpdatedPlan!.Tasks.Select(task => task.DisplayStepLabel),
                Is.EqualTo(new[] { "1", "2", "2a", "3" }));
            Assert.That(result.UpdatedPlan.Tasks.Single(task => task.TaskId == original.Tasks[2].TaskId)
                .DisplayStepLabel, Is.EqualTo("3"));
        });
    }

    [Test]
    public void Apply_DuringExecution_PreservesCompletedAndActiveTasksButRevisesDownstreamTask()
    {
        var original = MakePlan();
        var runtimeTasks = original.Tasks.Select((task, index) => index switch
        {
            0 => task with
            {
                Status = PlanTaskStatus.Complete,
                Commit = "abc123",
                CompletionSummary = "Completed safely",
            },
            1 => task with { Status = PlanTaskStatus.Executing },
            _ => task,
        }).ToArray();
        var plan = original with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = runtimeTasks,
            Progress = new PlanProgress(1, 3, runtimeTasks[1].TaskId),
        };
        var proposal = PendingDecomposePlanAdapter.FromPlan(plan).Group with
        {
            Tasks = PendingDecomposePlanAdapter.FromPlan(plan).Group.Tasks.Select(task =>
                task with { Description = "AI changed " + task.Id }).ToArray(),
        };

        var result = PlanRevisionApplier.Apply(plan, proposal, plan.Revision, DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied));
            Assert.That(result.PreservedLockedTaskCount, Is.EqualTo(2));
            Assert.That(result.UpdatedPlan!.Tasks[0].Description, Is.EqualTo(original.Tasks[0].Description));
            Assert.That(result.UpdatedPlan.Tasks[0].Commit, Is.EqualTo("abc123"));
            Assert.That(result.UpdatedPlan.Tasks[1].Description, Is.EqualTo(original.Tasks[1].Description));
            Assert.That(result.UpdatedPlan.Tasks[1].Status, Is.EqualTo(PlanTaskStatus.Executing));
            Assert.That(result.UpdatedPlan.Tasks[2].Description, Is.EqualTo("AI changed " + runtimeTasks[2].TaskId));
            Assert.That(result.UpdatedPlan.Progress.ExecutingTaskId, Is.EqualTo(runtimeTasks[1].TaskId));
        });
    }

    [Test]
    public void Apply_StaleBaseRevision_IsRejected()
    {
        var plan = MakePlan();
        var proposal = PendingDecomposePlanAdapter.FromPlan(plan).Group;

        var result = PlanRevisionApplier.Apply(plan, proposal, "old-revision", DateTimeOffset.UtcNow);

        Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Stale));
        Assert.That(result.Error, Does.Contain("current plan"));
    }

    [Test]
    public void Apply_ArchivedUnstartedPlan_ReactivatesLatestRevisionAsStaged()
    {
        var plan = MakePlan() with
        {
            LifecycleStatus = PlanLifecycleStatus.Archived,
            Timestamps = MakePlan().Timestamps with { ArchivedAt = DateTimeOffset.UtcNow },
        };
        var proposal = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        proposal = proposal with { Summary = "A newly revised archived plan" };

        var result = PlanRevisionApplier.Apply(plan, proposal, plan.Revision, DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied));
            Assert.That(result.UpdatedPlan!.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Staged));
            Assert.That(result.UpdatedPlan.Timestamps.ArchivedAt, Is.Null);
        });
    }

    [Test]
    public void ActiveExecution_Normalize_PreservesPendingFutureRevision()
    {
        var state = new ActiveLoopExecutionState(
            LoopPath: "loop.md",
            FilterText: "revision",
            DecomposeGroupId: "REVISION-20260806",
            DecomposeRevision: "revision-1",
            PendingDecomposeRevision: "revision-2");

        var normalized = ActiveLoopExecutionState.Normalize(state);

        Assert.That(normalized!.PendingDecomposeRevision, Is.EqualTo("revision-2"));
    }

    [Test]
    public void ArtifactResponse_IsResolvedAsTasksJson()
    {
        using var workspace = new TestWorkspace();
        var group = MakeGroup();
        var relativePath = Path.Combine(".squad", "tmp", "agent-artifacts", "revised-plan.json");
        workspace.CreateFile(relativePath, JsonSerializer.Serialize(group));
        var response = $$"""
            SQUADDASH_ARTIFACT_JSON:
            { "path": "{{relativePath.Replace('\\', '/')}}", "language": "json", "display": "code_block" }
            """;

        var resolved = TaskPlanResponseResolver.TryResolve(
            response, workspace.RootPath, out var parserInput, out var source);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.True);
            Assert.That(parserInput, Does.StartWith("TASKS_JSON:"));
            Assert.That(source, Is.EqualTo(relativePath));
            Assert.That(TasksJsonParser.TryParse(parserInput, out var parsed), Is.True);
            Assert.That(parsed!.GroupId, Is.EqualTo(group.GroupId));
        });
    }

    [Test]
    public void HiddenPlanFileResponse_IsResolvedAsTasksJson()
    {
        using var workspace = new TestWorkspace();
        var group = MakeGroup();
        var relativePath = Path.Combine(".squad", "tmp", "agent-artifacts", "hidden-plan.json");
        workspace.CreateFile(relativePath, JsonSerializer.Serialize(group));
        var response = $$"""
            TASKS_JSON_FILE:
            { "path": "{{relativePath.Replace('\\', '/')}}" }
            """;

        var resolved = TaskPlanResponseResolver.TryResolve(
            response, workspace.RootPath, out var parserInput, out var source);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.True);
            Assert.That(parserInput, Does.StartWith("TASKS_JSON:"));
            Assert.That(source, Is.EqualTo(relativePath));
            Assert.That(TasksJsonParser.TryParse(parserInput, out var parsed), Is.True);
            Assert.That(parsed!.GroupId, Is.EqualTo(group.GroupId));
        });
    }

    [Test]
    public void HiddenPlanFileResponse_CrLfOnlyHashMismatch_IsResolvedAsTasksJson()
    {
        using var workspace = new TestWorkspace();
        var group = MakeGroup();
        var relativePath = Path.Combine(".squad", "tmp", "agent-artifacts", "windows-plan.json");
        var lfJson = JsonSerializer.Serialize(group, new JsonSerializerOptions { WriteIndented = true });
        var crLfJson = lfJson.Replace("\n", "\r\n", StringComparison.Ordinal);
        workspace.CreateFile(relativePath, crLfJson);
        var expectedLfHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(lfJson))).ToLowerInvariant();
        var response = $$"""
            TASKS_JSON_FILE:
            { "path": "{{relativePath.Replace('\\', '/')}}", "sha256": "{{expectedLfHash}}" }
            """;

        var resolved = TaskPlanResponseResolver.TryResolve(
            response,
            responseSegments: null,
            protocolJsonBlocks: null,
            workspace.RootPath,
            out var parserInput,
            out var source,
            out var diagnostic,
            out var payloadDetected);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.True, diagnostic);
            Assert.That(payloadDetected, Is.True);
            Assert.That(source, Is.EqualTo(relativePath));
            Assert.That(TasksJsonParser.TryParse(parserInput, out var parsed), Is.True);
            Assert.That(parsed!.GroupId, Is.EqualTo(group.GroupId));
        });
    }

    [Test]
    public void ProtocolBlockFallback_IsResolvedWhenCombinedResponseOmitsPlan()
    {
        using var workspace = new TestWorkspace();
        var group = MakeGroup();
        var protocolBlock = new TranscriptProtocolJsonBlock(
            "TASKS_JSON",
            JsonSerializer.Serialize(group));

        var resolved = TaskPlanResponseResolver.TryResolve(
            "Submitting the plan proposal now.",
            responseSegments: ["Submitting the plan proposal now."],
            protocolJsonBlocks: [protocolBlock],
            workspace.RootPath,
            out var parserInput,
            out var source,
            out var diagnostic,
            out var payloadDetected);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.True);
            Assert.That(payloadDetected, Is.True);
            Assert.That(source, Is.EqualTo("protocol-block"));
            Assert.That(diagnostic, Is.Null);
            Assert.That(TasksJsonParser.TryParse(parserInput, out var parsed), Is.True);
            Assert.That(parsed!.GroupId, Is.EqualTo(group.GroupId));
        });
    }

    [Test]
    public void ActiveRepair_AcceptsWholeResponsePlanObjectWithoutMarker()
    {
        using var workspace = new TestWorkspace();
        var group = MakeGroup();
        var response = JsonSerializer.Serialize(group);

        var ordinaryResolved = TaskPlanResponseResolver.TryResolve(
            response,
            responseSegments: null,
            protocolJsonBlocks: null,
            workspace.RootPath,
            out _,
            out _,
            out _,
            out _,
            allowUnmarkedSingleObject: false);
        var repairResolved = TaskPlanResponseResolver.TryResolve(
            response,
            responseSegments: null,
            protocolJsonBlocks: null,
            workspace.RootPath,
            out var parserInput,
            out var source,
            out var diagnostic,
            out var payloadDetected,
            allowUnmarkedSingleObject: true);

        Assert.Multiple(() =>
        {
            Assert.That(ordinaryResolved, Is.False);
            Assert.That(repairResolved, Is.True, diagnostic);
            Assert.That(payloadDetected, Is.True);
            Assert.That(source, Is.EqualTo("inline-unmarked-repair"));
            Assert.That(TasksJsonParser.TryParse(parserInput, out var parsed), Is.True);
            Assert.That(parsed!.GroupId, Is.EqualTo(group.GroupId));
        });
    }

    [Test]
    public void ResponseSegmentFallback_IsResolvedWhenCombinedResponseOmitsPlan()
    {
        using var workspace = new TestWorkspace();
        var group = MakeGroup();
        var segment = "TASKS_JSON:\n" + JsonSerializer.Serialize(group);

        var resolved = TaskPlanResponseResolver.TryResolve(
            "Submitting the plan proposal now.",
            responseSegments: [segment],
            protocolJsonBlocks: null,
            workspace.RootPath,
            out var parserInput,
            out var source,
            out var diagnostic,
            out var payloadDetected);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.True);
            Assert.That(payloadDetected, Is.True);
            Assert.That(source, Is.EqualTo("response-segments"));
            Assert.That(diagnostic, Is.Null);
            Assert.That(TasksJsonParser.TryParse(parserInput, out var parsed), Is.True);
            Assert.That(parsed!.GroupId, Is.EqualTo(group.GroupId));
        });
    }

    [Test]
    public void MissingArtifact_ReturnsActionableResolutionDiagnostic()
    {
        using var workspace = new TestWorkspace();
        const string response = """
            SQUADDASH_ARTIFACT_JSON:
            { "path": ".squad/tmp/agent-artifacts/missing-plan.json", "language": "json" }
            """;

        var resolved = TaskPlanResponseResolver.TryResolve(
            response,
            responseSegments: null,
            protocolJsonBlocks: null,
            workspace.RootPath,
            out _,
            out _,
            out var diagnostic,
            out var payloadDetected);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.False);
            Assert.That(payloadDetected, Is.True);
            Assert.That(diagnostic, Does.Contain("was not found"));
            Assert.That(diagnostic, Does.Contain("missing-plan.json"));
        });
    }

    [Test]
    public void HistoryStore_SavesPreviousRevisionSnapshot()
    {
        using var workspace = new TestWorkspace();
        var plan = MakePlan();
        var store = new PlanRevisionHistoryStore(workspace.GetPath(".squad"));

        var path = store.SaveSnapshot(plan);
        var snapshots = store.LoadSnapshots(plan.PlanId);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(path), Is.True);
            Assert.That(snapshots, Has.Count.EqualTo(1));
            Assert.That(snapshots[0].Revision, Is.EqualTo(plan.Revision));
        });
    }

    [Test]
    public void ProposalParser_ParsesDeltaOperations()
    {
        var group = MakeGroup();
        var json = JsonSerializer.Serialize(new
        {
            planId = group.GroupId,
            baseRevision = "base-1",
            summary = "Move attribution into the completion footer.",
            operations = new[]
            {
                new { op = "reopenTask", targetId = "REVISION-20260806-002" },
            },
        });

        var parsed = PlanRevisionProposalParser.TryParse(
            PlanRevisionProposalParser.Marker + "\n" + json,
            out var proposal,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.True, error);
            Assert.That(proposal!.PlanId, Is.EqualTo(group.GroupId));
            Assert.That(proposal.Operations, Has.Count.EqualTo(1));
            Assert.That(proposal.Operations![0].Op, Is.EqualTo("reopenTask"));
            Assert.That(proposal.Operations[0].TargetId, Is.EqualTo("REVISION-20260806-002"));
            Assert.That(proposal.RevisedPlan, Is.Null);
        });
    }

    [Test]
    public void ProposalParser_IgnoresMarkerTextInsideSystemNotification()
    {
        const string text = """
            PLAN_REVISION_JSON:
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Change the plan",
              "operations": [{ "op": "updatePlan", "patch": { "summary": "Changed" } }]
            }
            <system_notification>{"notification":"Corrected PLAN_REVISION_JSON: response"}</system_notification>
            """;

        var parsed = PlanRevisionProposalParser.TryParse(text, out var proposal, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.True, error);
            Assert.That(proposal!.PlanId, Is.EqualTo("REVISION-20260806"));
        });
    }

    [Test]
    public void ProposalParser_IgnoresMarkerTextInsidePayloadStrings()
    {
        const string text = """
            PLAN_REVISION_JSON:
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Document PLAN_REVISION_JSON: without treating it as another block",
              "operations": [{ "op": "updatePlan", "patch": { "summary": "Changed" } }]
            }
            """;

        Assert.That(
            PlanRevisionProposalParser.TryParse(text, out _, out var error),
            Is.True,
            error);
    }

    [Test]
    public void ProposalParser_AcceptsInlineMarkerOutsideCode()
    {
        const string text = """
            Revision follows. PLAN_REVISION_JSON:
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Change the plan",
              "operations": [{ "op": "updatePlan", "patch": { "summary": "Changed" } }]
            }
            """;

        Assert.That(
            PlanRevisionProposalParser.TryParse(text, out _, out var error),
            Is.True,
            error);
    }

    [Test]
    public void ProposalParser_DoesNotTreatInlineCodeAsProtocolEnvelope()
    {
        const string text = "Use `PLAN_REVISION_JSON:` for a revision response.";

        var result = PlanRevisionProposalParser.Parse(text, allowMarkerlessRepairFallback: false);

        Assert.That(result.IsProtocolResponse, Is.False);
    }

    [Test]
    public void ProposalParser_DoesNotTreatMarkerInsideOrdinaryJsonFenceAsProtocolEnvelope()
    {
        const string text = """
            ```json
            PLAN_REVISION_JSON:
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Example only",
              "operations": [{ "op": "updatePlan", "patch": { "summary": "Changed" } }]
            }
            ```
            """;

        var result = PlanRevisionProposalParser.Parse(text, allowMarkerlessRepairFallback: false);

        Assert.That(result.IsProtocolResponse, Is.False);
    }

    [Test]
    public void ProposalParser_RejectsUnclosedProtocolLabeledFence()
    {
        const string text = """
            ```PLAN_REVISION_JSON
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Change the plan",
              "operations": [{ "op": "updatePlan", "patch": { "summary": "Changed" } }]
            }
            """;

        var result = PlanRevisionProposalParser.Parse(text, allowMarkerlessRepairFallback: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsProtocolResponse, Is.True);
            Assert.That(result.Payload, Is.Null);
            Assert.That(result.Error, Does.Contain("fence was not closed"));
        });
    }

    [Test]
    public void ProposalParser_StrictModeRejectsMarkerlessObject()
    {
        const string text = """
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Change the plan",
              "operations": [{ "op": "updatePlan", "patch": { "summary": "Changed" } }]
            }
            """;

        Assert.That(PlanRevisionProposalParser.TryParse(text, out _, out _), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ProposalParser_RepairModeAcceptsOnlyWholeMarkerlessObject(bool fenced)
    {
        const string json = """
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Change the plan",
              "operations": [{ "op": "updatePlan", "patch": { "summary": "Changed" } }]
            }
            """;
        var objectText = fenced ? $"```json\n{json}\n```" : json;
        var text = objectText +
            "\n<system_notification>{\"notification\":\"Corrected revision response\"}</system_notification>";

        var result = PlanRevisionProposalParser.Parse(text, allowMarkerlessRepairFallback: true);
        var canonical = PlanRevisionRepairTranscriptNormalizer.BuildCanonicalProtocolText(result.Extraction!);
        var protocolBlocks = TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(canonical);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsProtocolResponse, Is.True);
            Assert.That(result.UsedMarkerlessRepairFallback, Is.True);
            Assert.That(result.Payload, Is.Not.Null, result.Error);
            Assert.That(result.Payload!.PlanId, Is.EqualTo("REVISION-20260806"));
            Assert.That(TranscriptTextUtilities.SanitizeResponseText(canonical), Is.Empty);
            Assert.That(protocolBlocks, Has.Count.EqualTo(1));
            Assert.That(protocolBlocks[0].Marker, Is.EqualTo("PLAN_REVISION_JSON"));
        });
    }

    [Test]
    public void ProposalParser_RepairModeRejectsProseWithUnlabeledFence()
    {
        const string text = """
            Here is the revision.
            ```json
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Change the plan",
              "operations": [{ "op": "updatePlan", "patch": { "summary": "Changed" } }]
            }
            ```
            """;

        var result = PlanRevisionProposalParser.Parse(text, allowMarkerlessRepairFallback: true);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsProtocolResponse, Is.False);
            Assert.That(result.Payload, Is.Null);
        });
    }

    [Test]
    public void ProposalParser_PreservesDecodedCandidateWhenSchemaValidationFails()
    {
        const string text = """
            PLAN_REVISION_JSON:
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Preserve this candidate",
              "operations": []
            }
            """;

        var result = PlanRevisionProposalParser.Parse(text, allowMarkerlessRepairFallback: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.Payload, Is.Null);
            Assert.That(result.DecodedCandidate, Is.Not.Null);
            Assert.That(result.DecodedCandidate!.Summary, Is.EqualTo("Preserve this candidate"));
            Assert.That(result.Error, Does.Contain("operations must contain"));
        });
    }

    [Test]
    public void RepairCorrelation_RequiresExactPlanAndBaseRevision()
    {
        var expected = new PlanRevisionProposalPayload(
            "REVISION-20260806", "base-1", "Expected", null);

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanRevisionRepairCorrelationPolicy.MatchesIdentity(
                    expected,
                    expected with { Summary = "Corrected" }),
                Is.True);
            Assert.That(
                PlanRevisionRepairCorrelationPolicy.MatchesIdentity(
                    expected,
                    expected with { PlanId = "OTHER" }),
                Is.False);
            Assert.That(
                PlanRevisionRepairCorrelationPolicy.MatchesIdentity(
                    expected,
                    expected with { BaseRevision = "base-2" }),
                Is.False);
        });
    }

    [TestCase("taskId")]
    [TestCase("id")]
    public void ProposalParser_AcceptsCanonicalAndLegacyAddedTaskIdentity(string identityProperty)
    {
        var identity = "REVISION-20260806-010";
        var text = $$"""
            PLAN_REVISION_JSON:
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Add a follow-up task",
              "operations": [{
                "op": "addTask",
                "task": {
                  "{{identityProperty}}": "{{identity}}",
                  "title": "Follow up",
                  "description": "Complete the follow-up work.",
                  "dependsOn": [],
                  "priority": "high"
                }
              }]
            }
            """;

        var parsed = PlanRevisionProposalParser.TryParse(text, out var proposal, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.True, error);
            Assert.That(proposal!.Operations!.Single().Task!.Id, Is.EqualTo(identity));
        });
    }

    [Test]
    public void ProposalParser_ReportsConflictingTaskIdentityForRepair()
    {
        var text = """
            PLAN_REVISION_JSON:
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Add a follow-up task",
              "operations": [{
                "op": "addTask",
                "task": {
                  "taskId": "REVISION-20260806-010",
                  "id": "REVISION-20260806-011",
                  "description": "Complete the follow-up work.",
                  "dependsOn": [],
                  "priority": "high"
                }
              }]
            }
            """;

        var parsed = PlanRevisionProposalParser.TryParse(text, out _, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.False);
            Assert.That(error, Does.Contain("conflicting taskId"));
            Assert.That(error, Does.Contain("legacy id"));
        });
    }

    [Test]
    public void ProposalParser_ReportsMissingAddedTaskIdentityForRepair()
    {
        var text = """
            PLAN_REVISION_JSON:
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "Add a follow-up task",
              "operations": [{
                "op": "addTask",
                "task": {
                  "description": "Complete the follow-up work.",
                  "dependsOn": [],
                  "priority": "high"
                }
              }]
            }
            """;

        var parsed = PlanRevisionProposalParser.TryParse(text, out _, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.False);
            Assert.That(error, Does.Contain("taskId is required"));
        });
    }

    [Test]
    public void ProposalParser_ReportsAllTopLevelSchemaErrorsTogether()
    {
        var text = """
            PLAN_REVISION_JSON:
            {
              "planId": "",
              "baseRevision": "",
              "summary": "",
              "operations": [null]
            }
            """;

        var parsed = PlanRevisionProposalParser.TryParse(text, out _, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.False);
            Assert.That(error, Does.Contain("planId is required"));
            Assert.That(error, Does.Contain("baseRevision is required"));
            Assert.That(error, Does.Contain("summary is required"));
            Assert.That(error, Does.Contain("operations cannot contain null entries"));
        });
    }

    [Test]
    public void ProposalParser_ReportsTopLevelAndOperationSchemaErrorsTogether()
    {
        var text = """
            PLAN_REVISION_JSON:
            {
              "planId": "REVISION-20260806",
              "baseRevision": "base-1",
              "summary": "",
              "operations": [{
                "op": "updateValidation",
                "targetId": "REVISION-20260806-VAL-001",
                "patch": { "status": "Pending" }
              }]
            }
            """;

        var parsed = PlanRevisionProposalParser.TryParse(text, out _, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.False);
            Assert.That(error, Does.Contain("summary is required"));
            Assert.That(error, Does.Contain("updateValidation cannot patch 'status'"));
        });
    }

    [Test]
    public void DecomposedTaskSerialization_WritesOnlyCanonicalTaskId()
    {
        var json = JsonSerializer.Serialize(new DecomposedSubTask(
            "REVISION-20260806-010", "Complete the follow-up work.", [], "high"));

        Assert.Multiple(() =>
        {
            Assert.That(json, Does.Contain("\"taskId\":\"REVISION-20260806-010\""));
            Assert.That(json, Does.Not.Contain("\"id\":"));
        });
    }

    [Test]
    public void ProposalParser_RejectsLegacyFullPlanResponse()
    {
        var group = MakeGroup();
        var json = JsonSerializer.Serialize(new
        {
            planId = group.GroupId,
            baseRevision = "base-1",
            summary = "Change it",
            revisedPlan = group,
        });

        var parsed = PlanRevisionProposalParser.TryParse(
            PlanRevisionProposalParser.Marker + "\n" + json,
            out _,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.False);
            Assert.That(error, Does.Contain("operations"));
            Assert.That(error, Does.Contain("Do not return revisedPlan"));
        });
    }

    [Test]
    public void ProposalParser_RejectsMultipleRevisionObjects()
    {
        var group = MakeGroup();
        var json = JsonSerializer.Serialize(new
        {
            planId = group.GroupId,
            baseRevision = "base-1",
            summary = "Change it",
            operations = new[] { new { op = "updatePlan", patch = new { summary = "Changed" } } },
        });

        var parsed = PlanRevisionProposalParser.TryParse(
            $"{PlanRevisionProposalParser.Marker}\n{json}\n{PlanRevisionProposalParser.Marker}\n{json}",
            out _,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.False);
            Assert.That(error, Does.Contain("exactly one"));
        });
    }

    [Test]
    public void ProposalStore_RoundTripsAndReplacesPriorProposalForPlan()
    {
        using var workspace = new TestWorkspace();
        var group = MakeGroup();
        var payload = new PlanRevisionProposalPayload(
            group.GroupId, "base-1", "First proposal", null, group);
        var store = new PendingPlanRevisionProposalStore(workspace.GetPath(".squad"));
        var origin = new PlanRevisionApprovalOrigin(
            group.GroupId,
            "base-1",
            "GATE-001",
            "review-target-1",
            4,
            ["legacy#1"],
            HadExplicitNo: true,
            IsProofGate: false);

        var first = store.Save(payload, origin);
        var second = store.Save(payload with { Summary = "Replacement proposal" }, origin);
        var loaded = store.Load(group.GroupId);
        var all = store.LoadAll();

        Assert.Multiple(() =>
        {
            Assert.That(second.ProposalId, Is.Not.EqualTo(first.ProposalId));
            Assert.That(loaded!.ProposalId, Is.EqualTo(second.ProposalId));
            Assert.That(loaded.Payload.Summary, Is.EqualTo("Replacement proposal"));
            Assert.That(loaded.ApprovalOrigin, Is.Not.Null);
            Assert.That(loaded.ApprovalOrigin!.GateId, Is.EqualTo(origin.GateId));
            Assert.That(loaded.ApprovalOrigin.ReviewTarget, Is.EqualTo(origin.ReviewTarget));
            Assert.That(loaded.ApprovalOrigin.ItemIds, Is.EqualTo(origin.ItemIds));
            Assert.That(loaded.ApprovalOrigin.HadExplicitNo, Is.True);
            Assert.That(loaded.ApprovalOrigin.GateOrigins, Is.Null,
                "Origins saved with the earlier singular shape must remain readable.");
            Assert.That(all.Select(item => item.ProposalId), Is.EqualTo(new[] { second.ProposalId }));
        });
    }

    [Test]
    public void ProposalStore_LoadsLegacyProposalWithoutApprovalOrigin()
    {
        using var workspace = new TestWorkspace();
        var squadFolder = workspace.GetPath(".squad");
        var folder = Path.Combine(squadFolder, "plans", "pending-revisions");
        Directory.CreateDirectory(folder);
        var group = MakeGroup();
        var payload = new PlanRevisionProposalPayload(
            group.GroupId,
            "base-1",
            "Legacy proposal",
            null,
            group);
        var legacy = JsonSerializer.Serialize(new
        {
            proposalId = "legacy-proposal",
            createdAt = DateTimeOffset.UtcNow,
            payload,
        });
        File.WriteAllText(Path.Combine(folder, group.GroupId + ".json"), legacy);

        var loaded = new PendingPlanRevisionProposalStore(squadFolder).Load(group.GroupId);

        Assert.Multiple(() =>
        {
            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded!.ProposalId, Is.EqualTo("legacy-proposal"));
            Assert.That(loaded.ApprovalOrigin, Is.Null);
        });
    }

    [Test]
    public void ProposalStore_ReplacePreservesProposalIdentityForUserEdits()
    {
        using var workspace = new TestWorkspace();
        var group = MakeGroup();
        var store = new PendingPlanRevisionProposalStore(workspace.GetPath(".squad"));
        var origin = new PlanRevisionApprovalOrigin(
            group.GroupId,
            "base-1",
            "GATE-EDIT",
            "review-target-edit",
            2,
            ["legacy#1"],
            HadExplicitNo: true,
            IsProofGate: false);
        var proposal = store.Save(new PlanRevisionProposalPayload(
            group.GroupId,
            "base-1",
            "AI proposal",
            null,
            Operations: [new PlanRevisionOperation("removeApprovalGate", "GATE-EDIT")]), origin);

        var editedGroup = group with { Summary = "User-edited proposal" };
        store.Replace(proposal with
        {
            Payload = proposal.Payload with
            {
                Summary = "AI proposal (edited by user)",
                RevisedPlan = editedGroup,
                Operations = null,
            },
        });
        var loaded = store.Load(group.GroupId);

        Assert.Multiple(() =>
        {
            Assert.That(loaded!.ProposalId, Is.EqualTo(proposal.ProposalId));
            Assert.That(loaded.Payload.Summary, Is.EqualTo("AI proposal (edited by user)"));
            Assert.That(loaded.Payload.RevisedPlan!.Summary, Is.EqualTo("User-edited proposal"));
            Assert.That(loaded.ApprovalOrigin!.GateId, Is.EqualTo("GATE-EDIT"));
            Assert.That(loaded.ExplicitlyRemovedApprovalGateIds, Is.EqualTo(new[] { "GATE-EDIT" }));
        });
    }

    [Test]
    public void PromptInjection_IncludesExecutingPlanOnlyAfterLoopYields()
    {
        using var workspace = new TestWorkspace();
        var squadFolder = workspace.GetPath(".squad");
        Directory.CreateDirectory(squadFolder);
        var plan = MakePlan() with { LifecycleStatus = PlanLifecycleStatus.Executing };
        new PlanStore(squadFolder).Save(plan);

        var whileLoopRuns = PlanRevisionPromptInjection.Build(squadFolder, includeExecutingPlan: false);
        var afterLoopYields = PlanRevisionPromptInjection.Build(squadFolder, includeExecutingPlan: true);

        Assert.Multiple(() =>
        {
            Assert.That(whileLoopRuns, Is.Empty);
            Assert.That(afterLoopYields, Does.Contain(plan.PlanId));
            Assert.That(afterLoopYields, Does.Contain(PlanRevisionProposalParser.Marker));
            Assert.That(afterLoopYields, Does.Contain("editTaskText"));
            Assert.That(afterLoopYields, Does.Contain("oldText` that occurs exactly once"));
            Assert.That(afterLoopYields, Does.Contain("human must approve"));
            Assert.That(afterLoopYields, Does.Contain("approval gate"));
            Assert.That(afterLoopYields, Does.Contain("never leave the rejected question active and unchanged"));
        });
    }

    [Test]
    public void PromptInjection_IncludesAwaitingApprovalWithoutExecutingOverride()
    {
        using var workspace = new TestWorkspace();
        var squadFolder = workspace.GetPath(".squad");
        Directory.CreateDirectory(squadFolder);
        var plan = MakePlan() with { LifecycleStatus = PlanLifecycleStatus.AwaitingApproval };
        new PlanStore(squadFolder).Save(plan);

        var injection = PlanRevisionPromptInjection.Build(squadFolder, includeExecutingPlan: false);

        Assert.That(injection, Does.Contain(plan.PlanId));
    }

    [Test]
    public void PromptInjection_DirectOverlappingWorkDoesNotImplyRecoveryOrRevision()
    {
        using var workspace = new TestWorkspace();
        var squadFolder = workspace.GetPath(".squad");
        Directory.CreateDirectory(squadFolder);
        var plan = MakePlan() with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            InterruptionData = new PlanInterruptionData(
                "Stopped before the provider began work.",
                PlanRecoveryState.PendingRecovery,
                1,
                InterruptedTaskId: "REVISION-20260806-001"),
        };
        new PlanStore(squadFolder).Save(plan);

        var recoveryContext = DecomposePlanningInstructions.BuildPendingPlanContext(squadFolder);
        var revisionContext = PlanRevisionPromptInjection.Build(
            squadFolder,
            includeExecutingPlan: false);

        Assert.Multiple(() =>
        {
            Assert.That(recoveryContext, Does.Contain("Plan recovery is opt-in"));
            Assert.That(recoveryContext, Does.Contain("only when the user explicitly asks"));
            Assert.That(recoveryContext, Does.Contain("same repository, files, or feature area"));
            Assert.That(recoveryContext, Does.Contain("implement work directly without resuming the plan"));
            Assert.That(recoveryContext, Does.Contain("do not emit DECOMPOSE_RECOVERY_JSON"));
            Assert.That(recoveryContext, Does.Contain("leave the interrupted plan unchanged"));

            Assert.That(revisionContext, Does.Contain("does not require the user to say the literal words"));
            Assert.That(revisionContext, Does.Contain("reasonably appears to ask"));
            Assert.That(revisionContext, Does.Contain("Mere overlap with the same repository"));
            Assert.That(revisionContext, Does.Contain("Direct implementation remains allowed"));
            Assert.That(revisionContext, Does.Contain("says not to make it a plan revision"));
            Assert.That(revisionContext, Does.Contain("ordinary direct work"));
        });
    }

    [Test]
    public void DispatchPolicy_AllowsUserQueueItemAtRunningLoopBoundaryButNotPlanTurn()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                PromptExecutionController.ShouldAllowExecutingPlanRevision(true, dispatchedItem: null),
                Is.False);
            Assert.That(
                PromptExecutionController.ShouldAllowExecutingPlanRevision(
                    true,
                    new PromptQueueItem { Text = "Revise step 7", IsSystemInjected = false }),
                Is.True);
            Assert.That(
                PromptExecutionController.ShouldAllowExecutingPlanRevision(
                    true,
                    new PromptQueueItem { Text = "Continue plan", IsSystemInjected = true }),
                Is.False);
        });
    }

    [Test]
    public void Apply_ApprovedRevisionReopensChangedCompletedTaskAndPreservesPriorAttempt()
    {
        var original = MakePlan();
        var completedTask = original.Tasks[1] with
        {
            Status = PlanTaskStatus.Complete,
            Commit = "abc123",
            CompletedAt = DateTimeOffset.UtcNow,
            CompletionSummary = "Original implementation",
        };
        var plan = original with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks = original.Tasks.Select((task, index) => index == 1 ? completedTask : task).ToArray(),
            Progress = new PlanProgress(1, 3),
        };
        var proposal = PendingDecomposePlanAdapter.FromPlan(plan).Group with
        {
            Tasks = PendingDecomposePlanAdapter.FromPlan(plan).Group.Tasks.Select(task =>
                task.Id == completedTask.TaskId
                    ? task with { Description = "Revised completion-footer attribution" }
                    : task).ToArray(),
        };

        var result = PlanRevisionApplier.Apply(
            plan,
            proposal,
            plan.Revision,
            DateTimeOffset.UtcNow,
            new HashSet<string>(StringComparer.Ordinal) { completedTask.TaskId });

        var reopened = result.UpdatedPlan!.Tasks[1];
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied));
            Assert.That(result.UpdatedPlan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(reopened.Status, Is.EqualTo(PlanTaskStatus.Pending));
            Assert.That(reopened.Description, Is.EqualTo("Revised completion-footer attribution"));
            Assert.That(reopened.Commit, Is.Null);
            Assert.That(reopened.AttemptHistory, Has.Count.EqualTo(1));
            Assert.That(reopened.AttemptHistory![0].Commit, Is.EqualTo("abc123"));
            Assert.That(reopened.AttemptHistory[0].Disposition, Is.EqualTo("plan-revision"));
        });
    }

    [Test]
    public void Apply_ReopenedTaskUsesRevisedCheckpointDefinitionAndResetsItsRuntimeState()
    {
        var basePlan = MakePlan();
        var taskId = basePlan.Tasks[1].TaskId;
        var oldGate = new PlanApprovalGate(
            taskId + "-HUMAN-PROOF",
            "Confirm the old transcript attribution.",
            [taskId],
            [basePlan.Tasks[2].TaskId],
            PlanGateStatus.AwaitingApproval,
            RequestedAt: DateTimeOffset.UtcNow,
            PlanRevision: basePlan.Revision,
            Question: "Is the old attribution visible?");
        var plan = basePlan with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks = basePlan.Tasks.Select(task => task.TaskId == taskId
                ? task with { Status = PlanTaskStatus.Complete, Commit = "abc123" }
                : task).ToArray(),
            ApprovalGates = [oldGate],
            Progress = new PlanProgress(1, 3),
        };
        var proposal = PendingDecomposePlanAdapter.FromPlan(plan).Group with
        {
            Tasks = PendingDecomposePlanAdapter.FromPlan(plan).Group.Tasks.Select(task => task.Id == taskId
                ? task with { Description = "Show attribution in the completion footer." }
                : task).ToArray(),
            ApprovalGates =
            [
                new DecomposedGate(
                    oldGate.GateId,
                    "Confirm the revised completion footer.",
                    [taskId],
                    [basePlan.Tasks[2].TaskId],
                    null,
                    "Is the model profile shown in the completion footer?"),
            ],
        };

        var result = PlanRevisionApplier.Apply(
            plan, proposal, plan.Revision, DateTimeOffset.UtcNow,
            new HashSet<string>([taskId], StringComparer.Ordinal));

        Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
        var gate = result.UpdatedPlan!.ApprovalGates.Single();
        Assert.Multiple(() =>
        {
            Assert.That(gate.Status, Is.EqualTo(PlanGateStatus.Pending));
            Assert.That(gate.Message, Is.EqualTo("Confirm the revised completion footer."));
            Assert.That(gate.Question, Is.EqualTo("Is the model profile shown in the completion footer?"));
            Assert.That(gate.RequestedAt, Is.Null);
        });
    }

    [Test]
    public void DeltaMaterializer_ReopensCompletedTaskAndChangesOnlyTargetedDefinitions()
    {
        var original = MakePlan();
        var completed = original.Tasks[1] with
        {
            Status = PlanTaskStatus.Complete,
            Commit = "abc123",
            CompletionSummary = "Original implementation",
        };
        var plan = original with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks = original.Tasks.Select((task, index) => index == 1 ? completed : task).ToArray(),
            Progress = new PlanProgress(1, 3),
        };
        using var patchDocument = JsonDocument.Parse("""{"description":"Footer attribution"}""");
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Revise Step 2",
            null,
            Operations:
            [
                new PlanRevisionOperation("reopenTask", completed.TaskId),
                new PlanRevisionOperation("updateTask", completed.TaskId, patchDocument.RootElement.Clone()),
            ]);

        var materialized = PlanRevisionDeltaApplier.TryMaterialize(
            plan, payload, out var revised, out var reopened, out var error);
        var result = PlanRevisionApplier.Apply(
            plan, revised!, plan.Revision, DateTimeOffset.UtcNow, reopened);

        Assert.Multiple(() =>
        {
            Assert.That(materialized, Is.True, error);
            Assert.That(reopened, Does.Contain(completed.TaskId));
            Assert.That(revised!.Tasks[0].Description, Is.EqualTo(original.Tasks[0].Description));
            Assert.That(revised.Tasks[1].Description, Is.EqualTo("Footer attribution"));
            Assert.That(revised.Tasks[2].Description, Is.EqualTo(original.Tasks[2].Description));
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied));
            Assert.That(result.UpdatedPlan!.Tasks[1].AttemptHistory, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void DeltaMaterializer_RejectsCompletedTaskUpdateWithoutReopen()
    {
        var original = MakePlan();
        var completed = original.Tasks[1] with { Status = PlanTaskStatus.Complete };
        var plan = original with
        {
            Tasks = original.Tasks.Select((task, index) => index == 1 ? completed : task).ToArray(),
        };
        using var patchDocument = JsonDocument.Parse("""{"description":"Changed"}""");
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Invalid revision",
            null,
            Operations:
            [
                new PlanRevisionOperation("updateTask", completed.TaskId, patchDocument.RootElement.Clone()),
            ]);

        var materialized = PlanRevisionDeltaApplier.TryMaterialize(
            plan, payload, out _, out _, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(materialized, Is.False);
            Assert.That(error, Does.Contain("must be reopened"));
        });
    }

    [Test]
    public void DeltaMaterializer_ReopensCompletedTaskForPropertyLevelTextEdit()
    {
        var original = MakePlan();
        var completed = original.Tasks[1] with
        {
            Status = PlanTaskStatus.Complete,
            Description = "Implement the complete model profile workflow and preserve provider settings.",
        };
        var plan = original with
        {
            Tasks = original.Tasks.Select((task, index) => index == 1 ? completed : task).ToArray(),
        };
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Refine one completed-task clause",
            null,
            Operations:
            [
                new PlanRevisionOperation("reopenTask", completed.TaskId),
                new PlanRevisionOperation("editTaskText", completed.TaskId, Path: "/description",
                    OldText: "complete model profile workflow", NewText: "multi-provider model profile workflow"),
            ]);

        var materialized = PlanRevisionDeltaApplier.TryMaterialize(
            plan, payload, out var revised, out var reopened, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(materialized, Is.True, error);
            Assert.That(reopened, Does.Contain(completed.TaskId));
            Assert.That(revised!.Tasks[1].Description,
                Is.EqualTo("Implement the multi-provider model profile workflow and preserve provider settings."));
        });
    }

    [Test]
    public void DeltaMaterializer_RejectsUnknownPatchField()
    {
        var plan = MakePlan();
        using var patchDocument = JsonDocument.Parse("""{"status":"complete"}""");
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Invalid runtime mutation",
            null,
            Operations:
            [
                new PlanRevisionOperation("updateTask", plan.Tasks[2].TaskId, patchDocument.RootElement.Clone()),
            ]);

        var materialized = PlanRevisionDeltaApplier.TryMaterialize(
            plan, payload, out _, out _, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(materialized, Is.False);
            Assert.That(error, Does.Contain("cannot patch 'status'"));
        });
    }

    [Test]
    public void DeltaMaterializer_ReportsAllSchemaErrorsAcrossOperations()
    {
        var plan = MakePlanWithTerminalGateAndValidation();
        using var gatePatch = JsonDocument.Parse("""{"status":"pending","resolvedAt":null,"resolvedBy":null}""");
        using var validationPatch = JsonDocument.Parse("""{"status":"pending","title":"Revised validation"}""");
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Invalid runtime mutations",
            null,
            Operations:
            [
                new PlanRevisionOperation(
                    "updateApprovalGate",
                    plan.ApprovalGates.Single().GateId,
                    gatePatch.RootElement.Clone()),
                new PlanRevisionOperation(
                    "updateValidation",
                    plan.Validations!.Single().ValidationId,
                    validationPatch.RootElement.Clone()),
            ]);

        var materialized = PlanRevisionDeltaApplier.TryMaterialize(
            plan, payload, out _, out _, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(materialized, Is.False);
            Assert.That(error, Does.Contain("Plan revision schema errors:"));
            Assert.That(error, Does.Contain("updateApprovalGate cannot patch 'status'"));
            Assert.That(error, Does.Contain("updateApprovalGate cannot patch 'resolvedAt'"));
            Assert.That(error, Does.Contain("updateApprovalGate cannot patch 'resolvedBy'"));
            Assert.That(error, Does.Contain("updateValidation cannot patch 'status'"));
            Assert.That(error, Does.Not.Contain("Revised validation"),
                "Allowed values must not be misreported as schema errors.");
        });
    }

    [Test]
    public void RepairPrompt_RequiresSurgicalCorrectionAndListsPatchFields()
    {
        var plan = MakePlan();
        using var patch = JsonDocument.Parse("""{"summary":"Revised summary"}""");
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Preserve the intended change",
            null,
            Operations:
            [
                new PlanRevisionOperation("updatePlan", Patch: patch.RootElement.Clone()),
            ]);

        var prompt = PlanRevisionProposalParser.BuildRepairPrompt("bad patch", payload);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("Correct only the listed validation errors"));
            Assert.That(prompt, Does.Contain("Preserve every unaffected operation, field, and value"));
            Assert.That(prompt, Does.Contain("updateApprovalGate: message, afterTaskIds, beforeTaskIds, proofRequirements, question"));
            Assert.That(prompt, Does.Contain("updateValidation: title, description, afterTaskIds, beforeTaskIds, assertions, outputIds, mode, commands, revalidateAtCompletion"));
            Assert.That(prompt, Does.Contain("Runtime fields such as status"));
            Assert.That(prompt, Does.Contain("Do not set status to pending"));
            Assert.That(prompt, Does.Contain("SquadDash resets affected gates and validations itself"));
            Assert.That(prompt, Does.Contain("Repair this saved candidate"));
            Assert.That(prompt, Does.Contain("\"summary\": \"Revised summary\""));
            Assert.That(prompt, Does.Contain("first non-whitespace line"));
        });
    }

    [Test]
    public void RepairPrompt_AlwaysEmbedsSavedCandidate()
    {
        var plan = MakePlan();
        using var patch = JsonDocument.Parse("""{"status":"Pending"}""");
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Preserve the intended validation change",
            null,
            Operations:
            [
                new PlanRevisionOperation(
                    "updateValidation",
                    "REVISION-20260806-VAL-001",
                    patch.RootElement.Clone()),
            ]);

        var prompt = PlanRevisionProposalParser.BuildRepairPrompt(
            "updateValidation cannot patch 'status'.",
            payload);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("may no longer be present in recent conversation context"));
            Assert.That(prompt, Does.Contain(PlanRevisionProposalParser.Marker));
            Assert.That(prompt, Does.Contain("\"planId\": \"REVISION-20260806\""));
            Assert.That(prompt, Does.Contain("\"status\": \"Pending\""));
        });
    }

    [Test]
    public void RepairPrompt_WithoutDecodedCandidate_EmbedsDurableIdentityAndSanitizedResponse()
    {
        var prompt = PlanRevisionProposalParser.BuildRepairPrompt(
            "The JSON object was malformed.",
            proposal: null,
            planId: "REVISION-20260806",
            baseRevision: "base-revision-1",
            failedResponse: "PLAN_REVISION_JSON:\n{\"planId\":\"REVISION-20260806\"");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("Use planId REVISION-20260806 and baseRevision base-revision-1."));
            Assert.That(prompt, Does.Contain("--- BEGIN ORIGINAL RESPONSE ---"));
            Assert.That(prompt, Does.Contain("{\"planId\":\"REVISION-20260806\""));
            Assert.That(prompt, Does.Contain("Return exactly one corrected PLAN_REVISION_JSON block"));
        });
    }

    [Test]
    public void RejectedRevisionRecovery_RecommendsSavedCandidateOnlyWhileBaseIsCurrent()
    {
        var plan = MakePlanWithTerminalGateAndValidation() with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
        };
        using var patch = JsonDocument.Parse("""{"title":"Revised validation"}""");
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Introduce a supervised commissioning path",
            null,
            Operations:
            [
                new PlanRevisionOperation(
                    "updateValidation",
                    plan.Validations!.Single().ValidationId,
                    patch.RootElement.Clone()),
            ]);
        var recovery = new RejectedPlanRevisionRecoveryState(
            payload,
            "updateValidation cannot patch 'status'.",
            2,
            new DateTimeOffset(2026, 10, 11, 13, 54, 31, TimeSpan.Zero),
            [
                new PlanRevisionRepairDiagnostic(0, "Initial schema error."),
                new PlanRevisionRepairDiagnostic(1, "First repair error."),
                new PlanRevisionRepairDiagnostic(2, "updateValidation cannot patch 'status'."),
                new PlanRevisionRepairDiagnostic(1, "Retry failed again.", Cycle: 2),
            ]);

        var current = PlanRevisionRecoveryPresentationBuilder.Build(plan, recovery);
        var stale = PlanRevisionRecoveryPresentationBuilder.Build(
            plan with { Revision = "new-revision" }, recovery);
        var unsafeBoundary = PlanRevisionRecoveryPresentationBuilder.Build(
            plan with { LifecycleStatus = PlanLifecycleStatus.Archived }, recovery);
        var unresolved = PlanRevisionRecoveryPresentationBuilder.Build(null, recovery);

        Assert.Multiple(() =>
        {
            Assert.That(current.CanRetry, Is.True);
            Assert.That(current.Explanation, Does.Contain("did not apply this saved proposal"));
            Assert.That(current.Explanation, Does.Contain($"remains unchanged at base revision {plan.Revision}"));
            Assert.That(current.Explanation, Does.Contain("remains failed because the revision that changes it was never applied"));
            Assert.That(current.Explanation, Does.Not.Contain(payload.Summary));
            Assert.That(current.Recommendation, Does.StartWith("Retry the saved proposal"));
            Assert.That(current.TechnicalDetails, Does.Contain("Saved proposal: " + payload.Summary));
            Assert.That(current.TechnicalDetails, Does.Contain("Operations preserved: 1"));
            Assert.That(current.TechnicalDetails, Does.Contain("Initial response: Initial schema error."));
            Assert.That(current.TechnicalDetails, Does.Contain("Automatic repair 1: First repair error."));
            Assert.That(current.TechnicalDetails, Does.Contain("Automatic repair 2: updateValidation cannot patch 'status'."));
            Assert.That(current.TechnicalDetails, Does.Contain("Retry cycle 2, automatic repair 1: Retry failed again."));
            Assert.That(stale.CanRetry, Is.False);
            Assert.That(stale.Explanation, Does.Contain("is now at revision new-revision"));
            Assert.That(stale.Explanation, Does.Not.Contain("remains unchanged at base revision"));
            Assert.That(stale.Recommendation, Does.Contain("no longer matches"));
            Assert.That(unsafeBoundary.CanRetry, Is.False);
            Assert.That(unsafeBoundary.Recommendation, Does.Contain("outside a safe revision boundary"));
            Assert.That(unresolved.CanRetry, Is.False);
            Assert.That(unresolved.Explanation, Does.Contain("could not be resolved"));
            Assert.That(unresolved.Recommendation, Does.Contain("current durable plan state could not be resolved"));
            Assert.That(unresolved.Recommendation, Does.Not.Contain("no longer matches"));
        });
    }

    [Test]
    public void RepairRetryPolicy_AllowsExactlyTwoAutomaticAttempts()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PlanRevisionRepairRetryPolicy.MaxAutomaticAttempts, Is.EqualTo(2));
            Assert.That(PlanRevisionRepairRetryPolicy.CanQueue(0), Is.True);
            Assert.That(PlanRevisionRepairRetryPolicy.CanQueue(1), Is.True);
            Assert.That(PlanRevisionRepairRetryPolicy.CanQueue(2), Is.False);
        });
    }

    private static (Plan Plan, PlanRevisionApprovalOrigin Origin) MakeRejectedDecisionOrigin()
    {
        var basePlan = MakePlan();
        var gate = new PlanApprovalGate(
            "REVISION-20260806-GATE-DECISION",
            "Resolve the channel grouping decision.",
            [basePlan.Tasks[0].TaskId],
            [basePlan.Tasks[2].TaskId],
            PlanGateStatus.AwaitingApproval,
            RequestedAt: DateTimeOffset.UtcNow,
            PlanRevision: basePlan.Revision,
            Question: "Should each control use four channels?",
            HumanReviewSelections:
            [
                new PlanHumanReviewSelection(
                    "legacy#1",
                    false,
                    PlanHumanReviewChecklist.UncommittedCandidate,
                    DateTimeOffset.UtcNow,
                    Answer: PlanHumanReviewAnswer.No,
                    Note: "Use one horizontal and one vertical channel."),
            ]);
        var plan = basePlan with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            ApprovalGates = [gate],
        };
        var token = new ApprovalClickToken(plan.PlanId, plan.Revision, 3, [gate.GateId]);
        var items = PlanHumanReviewChecklist.Build(plan, [gate]);
        return (plan, PlanRevisionApprovalOriginPolicy.Create(plan, gate, token, items));
    }

    private static (
        Plan Plan,
        PlanRevisionApprovalOrigin Origin,
        string RejectedRequirementId,
        string UnrelatedFixtureTaskId) MakeRejectedProofOrigin()
    {
        var basePlan = MakePlan();
        const string rejectedRequirementId = "proof-rejected";
        const string unrelatedRequirementId = "proof-unrelated";
        var rejectedFixtureTaskId = basePlan.Tasks[1].TaskId;
        var unrelatedFixtureTaskId = basePlan.Tasks[2].TaskId;
        var gate = new PlanApprovalGate(
            "REVISION-20260806-GATE-PROOF",
            "Review both proof contracts.",
            [basePlan.Tasks[0].TaskId],
            [],
            PlanGateStatus.AwaitingApproval,
            RequestedAt: DateTimeOffset.UtcNow,
            PlanRevision: basePlan.Revision,
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    rejectedRequirementId,
                    "human-review",
                    "Inspect the rejected behavior.",
                    Question: "Does the rejected behavior pass?",
                    FixtureTaskId: rejectedFixtureTaskId,
                    Title: "Rejected behavior"),
                new PlanTaskProofRequirement(
                    unrelatedRequirementId,
                    "human-review",
                    "Inspect unrelated behavior.",
                    Question: "Does the unrelated behavior pass?",
                    FixtureTaskId: unrelatedFixtureTaskId,
                    Title: "Unrelated behavior"),
            ],
            HumanReviewSelections:
            [
                new PlanHumanReviewSelection(
                    rejectedRequirementId,
                    false,
                    PlanHumanReviewChecklist.UncommittedCandidate,
                    DateTimeOffset.UtcNow,
                    Answer: PlanHumanReviewAnswer.No,
                    Note: "Correct this proof."),
            ]);
        var plan = basePlan with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            ApprovalGates = [gate],
        };
        var token = new ApprovalClickToken(plan.PlanId, plan.Revision, 5, [gate.GateId]);
        var item = PlanHumanReviewChecklist.Build(plan, [gate]).Single(candidate =>
            string.Equals(candidate.ItemId, rejectedRequirementId, StringComparison.Ordinal));
        return (
            plan,
            PlanRevisionApprovalOriginPolicy.CreateBatch(plan, token, [item]),
            rejectedRequirementId,
            unrelatedFixtureTaskId);
    }

    private static PlanApprovalGate MakeRejectedDecisionGate(
        string gateId,
        string question,
        string afterTaskId) =>
        new(
            gateId,
            "Resolve this decision.",
            [afterTaskId],
            [],
            PlanGateStatus.AwaitingApproval,
            RequestedAt: DateTimeOffset.UtcNow,
            Question: question,
            HumanReviewSelections:
            [
                new PlanHumanReviewSelection(
                    "legacy#1",
                    false,
                    PlanHumanReviewChecklist.UncommittedCandidate,
                    DateTimeOffset.UtcNow,
                    Answer: PlanHumanReviewAnswer.No),
            ]);

    private static Plan MakePlan()
    {
        var group = MakeGroup();
        var revision = PendingDecomposePlanStore.ComputeRevision(group);
        return PendingDecomposePlanAdapter.ToPlan(
            new PendingDecomposePlan(revision, group),
            new DateTimeOffset(2026, 8, 6, 12, 0, 0, TimeSpan.Zero));
    }

    private static Plan MakePlanWithTerminalGateAndValidation()
    {
        var group = MakeGroup() with
        {
            ApprovalGates =
            [
                new DecomposedGate(
                    "REVISION-20260806-GATE-001",
                    "Review the original boundary",
                    ["REVISION-20260806-001"],
                    ["REVISION-20260806-002"],
                    Question: "Is the original boundary acceptable?"),
            ],
            Validations =
            [
                new DecomposedValidationNode(
                    "REVISION-20260806-VAL-001",
                    "Original boundary validation",
                    "Validate the original boundary.",
                    ["REVISION-20260806-001"],
                    ["REVISION-20260806-003"],
                    ["The original boundary is valid."],
                    [],
                    "evidence",
                    null,
                    true),
            ],
        };
        var revision = PendingDecomposePlanStore.ComputeRevision(group);
        var timestamp = new DateTimeOffset(2026, 8, 6, 12, 0, 0, TimeSpan.Zero);
        var plan = PendingDecomposePlanAdapter.ToPlan(new PendingDecomposePlan(revision, group), timestamp);

        return plan with
        {
            ApprovalGates =
            [
                plan.ApprovalGates.Single() with
                {
                    Status = PlanGateStatus.Approved,
                    RequestedAt = timestamp.AddMinutes(1),
                    ResolvedAt = timestamp.AddMinutes(2),
                    ResolutionNote = "Approved original boundary",
                    ResolvedBy = "Mark",
                },
            ],
            Validations =
            [
                plan.Validations!.Single() with
                {
                    Status = PlanValidationStatus.Failed,
                    StartedAt = timestamp.AddMinutes(3),
                    CompletedAt = timestamp.AddMinutes(4),
                    ValidatedCommit = "abc123",
                    Summary = "Original validation failed",
                    Evidence = ["original evidence"],
                },
            ],
        };
    }

    private static DecomposedTaskGroup MakeGroup() => new(
        GroupId: "REVISION-20260806",
        GroupTitle: "Revision workflow",
        Branch: "feature/revision-workflow",
        Summary: "Exercise plan revision behavior",
        Tasks:
        [
            MakeTask("001", "Create foundation", []),
            MakeTask("002", "Build feature", ["REVISION-20260806-001"]),
            MakeTask("003", "Verify behavior", ["REVISION-20260806-002"]),
        ]);

    private static DecomposedSubTask MakeTask(string suffix, string description, IReadOnlyList<string> dependsOn) =>
        new(
            Id: $"REVISION-20260806-{suffix}",
            Description: description,
            DependsOn: dependsOn,
            Priority: "high",
            Title: description);
}
