using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanGateManagerTests
{
    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static Plan MakePlan(params (string Id, string[] DependsOn)[] taskSpecs)
    {
        var tasks = taskSpecs.Select(spec => new PlanTask(
            TaskId:      spec.Id,
            Title:       spec.Id,
            Description: "desc",
            DependsOn:   spec.DependsOn,
            Priority:    "mid",
            Status:      PlanTaskStatus.Pending)).ToArray();
        return new Plan(
            PlanId:          "TEST-20260101",
            Revision:        "rev1",
            Source:          PlanSource.TasksJson,
            LifecycleStatus: PlanLifecycleStatus.Approved,
            Title:           "Test Plan",
            Branch:          "feature/test",
            Summary:         "Test",
            Tasks:           tasks,
            ApprovalGates:   [],
            Progress:        new PlanProgress(0, tasks.Length),
            Timestamps:      new PlanTimestamps(DateTimeOffset.UtcNow));
    }

    // ─── IsRootTask ──────────────────────────────────────────────────────────

    [Test]
    public void IsRootTask_ReturnsTrueForTaskWithNoDependsOn()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        Assert.That(PlanGateManager.IsRootTask(plan, "TEST-20260101-001"), Is.True);
    }

    [Test]
    public void IsRootTask_ReturnsFalseForTaskWithDependencies()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        Assert.That(PlanGateManager.IsRootTask(plan, "TEST-20260101-002"), Is.False);
    }

    [Test]
    public void IsRootTask_ReturnsFalseForUnknownTask()
    {
        var plan = MakePlan(("TEST-20260101-001", []));
        Assert.That(PlanGateManager.IsRootTask(plan, "UNKNOWN"), Is.False);
    }

    // ─── IsLeafTask ──────────────────────────────────────────────────────────

    [Test]
    public void IsLeafTask_ReturnsTrueForTaskWithNoDependants()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        Assert.That(PlanGateManager.IsLeafTask(plan, "TEST-20260101-002"), Is.True);
    }

    [Test]
    public void IsLeafTask_ReturnsFalseForTaskThatOthersDependOn()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        Assert.That(PlanGateManager.IsLeafTask(plan, "TEST-20260101-001"), Is.False);
    }

    // ─── NewGateId ───────────────────────────────────────────────────────────

    [Test]
    public void NewGateId_GeneratesGate001ForFirstGate()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        Assert.That(PlanGateManager.NewGateId(plan), Is.EqualTo("TEST-20260101-GATE-001"));
    }

    [Test]
    public void NewGateId_GeneratesGate002ForSecondGate()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]), ("TEST-20260101-003", ["TEST-20260101-002"]));
        var existingGate = new PlanApprovalGate(
            GateId: "TEST-20260101-GATE-001",
            Message: "First gate",
            AfterTaskIds: ["TEST-20260101-001"],
            BeforeTaskIds: ["TEST-20260101-002"],
            Status: PlanGateStatus.Pending);
        plan = plan with { ApprovalGates = [existingGate] };
        Assert.That(PlanGateManager.NewGateId(plan), Is.EqualTo("TEST-20260101-GATE-002"));
    }

    // ─── AddGateBefore ───────────────────────────────────────────────────────

    [Test]
    public void AddGateBefore_OnRootTask_ReturnsPlanUnchanged()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        var result = PlanGateManager.AddGateBefore(plan, "TEST-20260101-001", "msg");
        Assert.That(ReferenceEquals(result, plan), Is.True);
    }

    [Test]
    public void AddGateBefore_OnNonRootTask_AddsGateWithCorrectBoundary()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        var result = PlanGateManager.AddGateBefore(plan, "TEST-20260101-002", "Review before 002");

        Assert.That(result.ApprovalGates, Has.Count.EqualTo(1));
        var gate = result.ApprovalGates[0];
        Assert.Multiple(() =>
        {
            Assert.That(gate.AfterTaskIds,  Is.EquivalentTo(new[] { "TEST-20260101-001" }));
            Assert.That(gate.BeforeTaskIds, Is.EquivalentTo(new[] { "TEST-20260101-002" }));
            Assert.That(gate.Message,       Is.EqualTo("Review before 002"));
            Assert.That(gate.Question,      Is.Not.Null.And.Not.Empty);
            Assert.That(gate.Status,        Is.EqualTo(PlanGateStatus.Pending));
            Assert.That(StagedPlanEditor.TryValidate(
                PendingDecomposePlanAdapter.FromPlan(result).Group,
                out _, out var error), Is.True, error);
        });
    }

    [Test]
    public void AddGateBefore_CompatibleSiblingBoundary_ExtendsExistingGate()
    {
        var plan = MakePlan(
            ("TEST-20260101-001", []),
            ("TEST-20260101-002", ["TEST-20260101-001"]),
            ("TEST-20260101-004", ["TEST-20260101-001"]),
            ("TEST-20260101-006", ["TEST-20260101-001"]));
        var authored = new PlanApprovalGate(
            "TEST-20260101-GATE-001",
            "Review the SDK capability assessment.",
            ["TEST-20260101-001"],
            ["TEST-20260101-002"],
            PlanGateStatus.Pending,
            PlanRevision: plan.Revision,
            PresentationAnchor: "task-after:TEST-20260101-001",
            Question: "Does the SDK assessment support the proposed downstream implementation?");
        plan = plan with { ApprovalGates = [authored] };

        var updated = PlanGateManager.AddGateBefore(
            plan, "TEST-20260101-004", "Review before 004");

        Assert.That(updated.ApprovalGates, Has.Count.EqualTo(1));
        var gate = updated.ApprovalGates.Single();
        Assert.Multiple(() =>
        {
            Assert.That(gate.GateId, Is.EqualTo(authored.GateId));
            Assert.That(gate.BeforeTaskIds, Is.EquivalentTo(new[]
            {
                "TEST-20260101-002", "TEST-20260101-004",
            }));
            Assert.That(gate.Message, Is.EqualTo(authored.Message));
            Assert.That(gate.Question, Is.EqualTo(authored.Question));
            Assert.That(gate.PresentationAnchor, Is.EqualTo(authored.PresentationAnchor));
            Assert.That(StagedPlanEditor.TryValidate(
                PendingDecomposePlanAdapter.FromPlan(updated).Group,
                out _, out var error), Is.True, error);
        });
    }

    [Test]
    public void AddGateBefore_WhenEquivalentGateExists_ReturnsPlanUnchanged()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        var first = PlanGateManager.AddGateBefore(plan, "TEST-20260101-002", "First gate");
        var second = PlanGateManager.AddGateBefore(first, "TEST-20260101-002", "Duplicate gate");

        Assert.That(second.ApprovalGates, Has.Count.EqualTo(1));
    }

    // ─── AddGateAfter ────────────────────────────────────────────────────────

    [Test]
    public void AddGateAfter_OnLeafTask_ReturnsPlanUnchanged()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        var result = PlanGateManager.AddGateAfter(plan, "TEST-20260101-002", "msg");
        Assert.That(ReferenceEquals(result, plan), Is.True);
    }

    [Test]
    public void AddGateAfter_OnNonLeafTask_AddsGateWithCorrectBoundary()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        var result = PlanGateManager.AddGateAfter(plan, "TEST-20260101-001", "Review after 001");

        Assert.That(result.ApprovalGates, Has.Count.EqualTo(1));
        var gate = result.ApprovalGates[0];
        Assert.Multiple(() =>
        {
            Assert.That(gate.AfterTaskIds,  Is.EquivalentTo(new[] { "TEST-20260101-001" }));
            Assert.That(gate.BeforeTaskIds, Is.EquivalentTo(new[] { "TEST-20260101-002" }));
            Assert.That(gate.Message,       Is.EqualTo("Review after 001"));
            Assert.That(gate.Question,      Is.Not.Null.And.Not.Empty);
            Assert.That(gate.Status,        Is.EqualTo(PlanGateStatus.Pending));
        });
    }

    [Test]
    public void AddGateAfter_CompatiblePartialBoundary_ExtendsExistingGate()
    {
        var plan = MakePlan(
            ("TEST-20260101-001", []),
            ("TEST-20260101-002", ["TEST-20260101-001"]),
            ("TEST-20260101-004", ["TEST-20260101-001"]),
            ("TEST-20260101-006", ["TEST-20260101-001"]));
        plan = plan with
        {
            ApprovalGates =
            [
                new PlanApprovalGate(
                    "TEST-20260101-GATE-001", "Review assessment",
                    ["TEST-20260101-001"], ["TEST-20260101-002"],
                    PlanGateStatus.Pending,
                    Question: "Is the assessment ready for review?"),
            ],
        };

        var updated = PlanGateManager.AddGateAfter(
            plan, "TEST-20260101-001", "Review after 001");

        Assert.That(updated.ApprovalGates, Has.Count.EqualTo(1));
        Assert.That(updated.ApprovalGates.Single().BeforeTaskIds, Is.EquivalentTo(new[]
        {
            "TEST-20260101-002", "TEST-20260101-004", "TEST-20260101-006",
        }));
    }

    [Test]
    public void AddGateAfter_WhenEquivalentGateExists_ReturnsPlanUnchanged()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        var first = PlanGateManager.AddGateAfter(plan, "TEST-20260101-001", "First gate");
        var second = PlanGateManager.AddGateAfter(first, "TEST-20260101-001", "Duplicate gate");

        Assert.That(second.ApprovalGates, Has.Count.EqualTo(1));
    }

    // ─── Arbitrary graph boundaries ─────────────────────────────────────────

    [Test]
    public void AddBoundaryGate_CreatesSingleMultiTaskMilestone()
    {
        var plan = MakePlan(
            ("TEST-20260101-001", []),
            ("TEST-20260101-002", []),
            ("TEST-20260101-003", ["TEST-20260101-001", "TEST-20260101-002"]));

        var result = PlanGateManager.AddBoundaryGate(
            plan,
            ["TEST-20260101-001", "TEST-20260101-002"],
            ["TEST-20260101-003"],
            "Review the milestone");

        Assert.That(result.ApprovalGates, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(result.ApprovalGates[0].AfterTaskIds,
                Is.EquivalentTo(new[] { "TEST-20260101-001", "TEST-20260101-002" }));
            Assert.That(result.ApprovalGates[0].BeforeTaskIds,
                Is.EquivalentTo(new[] { "TEST-20260101-003" }));
        });
    }

    [Test]
    public void AddBoundaryGate_RejectsUnknownOrOverlappingTaskSets()
    {
        var plan = MakePlan(
            ("TEST-20260101-001", []),
            ("TEST-20260101-002", ["TEST-20260101-001"]));

        var unknown = PlanGateManager.AddBoundaryGate(
            plan, ["TEST-20260101-001"], ["UNKNOWN"], "Unknown");
        var overlapping = PlanGateManager.AddBoundaryGate(
            plan, ["TEST-20260101-001"], ["TEST-20260101-001"], "Overlap");

        Assert.Multiple(() =>
        {
            Assert.That(ReferenceEquals(unknown, plan), Is.True);
            Assert.That(ReferenceEquals(overlapping, plan), Is.True);
        });
    }

    [Test]
    public void AddBoundaryGate_WithGroupNormalization_RemovesOnlyFullySubsumedTaskGate()
    {
        var plan = MakePlan(
            ("A", []), ("B", []),
            ("C", ["A", "B"]),
            ("D", ["A"]));
        plan = PlanGateManager.AddGateAfter(plan, "A", "Review A");
        plan = PlanGateManager.AddGateAfter(plan, "B", "Review B");

        var result = PlanGateManager.AddBoundaryGate(
            plan, ["A", "B"], ["C"], "Review ALL", "all:C",
            removeSubsumedTaskGates: true);

        Assert.That(result.ApprovalGates, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(result.ApprovalGates.Any(g => g.AfterTaskIds.SequenceEqual(new[] { "B" })), Is.False);
            Assert.That(result.ApprovalGates.Any(g => g.AfterTaskIds.SequenceEqual(new[] { "A" })), Is.True,
                "A's additional edge to D means its exit approval is not redundant.");
            Assert.That(result.ApprovalGates.Single(g => g.AfterTaskIds.Count == 2).PresentationAnchor,
                Is.EqualTo("all:C"));
        });
    }

    [Test]
    public void SetPresentationAnchor_TransfersEquivalentControlsWithoutChangingBoundary()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        plan = PlanGateManager.AddBoundaryGate(plan, ["A"], ["B"], "Review", "all:B");

        var result = PlanGateManager.SetPresentationAnchor(
            plan, plan.ApprovalGates[0].GateId, "task-before:B");

        Assert.Multiple(() =>
        {
            Assert.That(result.ApprovalGates, Has.Count.EqualTo(1));
            Assert.That(result.ApprovalGates[0].AfterTaskIds, Is.EquivalentTo(new[] { "A" }));
            Assert.That(result.ApprovalGates[0].BeforeTaskIds, Is.EquivalentTo(new[] { "B" }));
            Assert.That(result.ApprovalGates[0].PresentationAnchor, Is.EqualTo("task-before:B"));
        });
    }

    // ─── RemoveGate ──────────────────────────────────────────────────────────

    [Test]
    public void RemoveGate_RemovesCorrectGate()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]), ("TEST-20260101-003", ["TEST-20260101-002"]));
        var withGate = PlanGateManager.AddGateAfter(plan, "TEST-20260101-001", "Gate A");
        var withGate2 = PlanGateManager.AddGateAfter(withGate, "TEST-20260101-002", "Gate B");
        Assert.That(withGate2.ApprovalGates, Has.Count.EqualTo(2));

        var gateId = withGate2.ApprovalGates[0].GateId;
        var result = PlanGateManager.RemoveGate(withGate2, gateId);

        Assert.That(result.ApprovalGates, Has.Count.EqualTo(1));
        Assert.That(result.ApprovalGates[0].Message, Is.EqualTo("Gate B"));
        Assert.That(result.SuppressedApprovalGates, Has.Count.EqualTo(1));
    }

    [Test]
    public void ToggleGateOffAndOn_AcrossSerialization_RestoresAuthoredReviewContract()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        var authored = new PlanApprovalGate(
            "TEST-20260101-GATE-001",
            "Backend foundation complete",
            ["A"],
            ["B"],
            PlanGateStatus.Pending,
            PlanRevision: plan.Revision,
            PresentationAnchor: "stage:1",
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "review-contract", "human-observation", "Review the architecture.",
                    "Does the architecture meet the approved constraints?"),
            ],
            Question: "Are you satisfied with the architecture before UI work begins?");
        plan = plan with { ApprovalGates = [authored] };

        var suppressed = PlanGateManager.RemoveGate(plan, authored.GateId);
        var reloaded = JsonSerializer.Deserialize<Plan>(JsonSerializer.Serialize(suppressed));
        var restored = PlanGateManager.AddBoundaryGate(
            reloaded!, ["A"], ["B"], "Generic replacement", "stage:1");

        Assert.Multiple(() =>
        {
            Assert.That(restored.SuppressedApprovalGates, Is.Null);
            Assert.That(restored.ApprovalGates, Has.Count.EqualTo(1));
            Assert.That(restored.ApprovalGates[0].GateId, Is.EqualTo(authored.GateId));
            Assert.That(restored.ApprovalGates[0].Message, Is.EqualTo(authored.Message));
            Assert.That(restored.ApprovalGates[0].Question, Is.EqualTo(authored.Question));
            Assert.That(restored.ApprovalGates[0].ProofRequirements,
                Is.EqualTo(authored.ProofRequirements));
        });
    }

    [Test]
    public void NewGateId_DoesNotReuseSuppressedGateIdentity()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]), ("C", ["B"]));
        plan = plan with
        {
            SuppressedApprovalGates =
            [
                new PlanApprovalGate(
                    "TEST-20260101-GATE-001", "Saved review", ["A"], ["B"],
                    PlanGateStatus.Pending),
            ],
        };

        Assert.That(PlanGateManager.NewGateId(plan), Is.EqualTo("TEST-20260101-GATE-002"));
    }

    [Test]
    public void RemoveGate_OnMissingGateId_ReturnsPlanUnchanged()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"]));
        var result = PlanGateManager.RemoveGate(plan, "DOES-NOT-EXIST-GATE-001");
        Assert.That(ReferenceEquals(result, plan), Is.True);
    }

    [Test]
    public void RemoveGate_SoleVerificationProofCheckpoint_ReturnsPlanUnchanged()
    {
        var taskId = "TEST-20260101-001";
        var proof = new PlanTaskProofRequirement(
            "visual-check", "human-observation", "Inspect the rendered plan.",
            "Does the rendered plan look correct?");
        var plan = MakePlan((taskId, []));
        plan = plan with
        {
            Tasks = [plan.Tasks[0] with { ExecutionMode = PlanTaskExecutionMode.Verification }],
            ApprovalGates =
            [
                new PlanApprovalGate(
                    taskId + "-HUMAN-PROOF", "Confirm the rendered plan.", [taskId], [],
                    PlanGateStatus.Pending, ProofRequirements: [proof],
                    Question: proof.Question),
            ],
        };

        var result = PlanGateManager.RemoveGate(plan, plan.ApprovalGates[0].GateId);

        Assert.Multiple(() =>
        {
            Assert.That(PlanGateManager.CanRemoveGate(plan, plan.ApprovalGates[0]), Is.False);
            Assert.That(ReferenceEquals(result, plan), Is.True);
            Assert.That(result.ApprovalGates, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void RemoveGate_OrdinaryCheckpointFromProofBearingPlan_RemovesGate()
    {
        var verificationId = "TEST-20260101-002";
        var plan = MakePlan(("TEST-20260101-001", []), (verificationId, ["TEST-20260101-001"]));
        var proof = new PlanTaskProofRequirement(
            "visual-check", "human-observation", "Inspect the rendered plan.");
        var ordinaryGate = new PlanApprovalGate(
            "TEST-20260101-GATE-001", "Review setup.", ["TEST-20260101-001"], [verificationId],
            PlanGateStatus.Pending);
        var proofGate = new PlanApprovalGate(
            verificationId + "-HUMAN-PROOF", "Confirm the rendered plan.", [verificationId], [],
            PlanGateStatus.Pending, ProofRequirements: [proof]);
        plan = plan with
        {
            Tasks =
            [
                plan.Tasks[0],
                plan.Tasks[1] with { ExecutionMode = PlanTaskExecutionMode.Verification },
            ],
            ApprovalGates = [ordinaryGate, proofGate],
        };

        var result = PlanGateManager.RemoveGate(plan, ordinaryGate.GateId);

        Assert.Multiple(() =>
        {
            Assert.That(PlanGateManager.CanRemoveGate(plan, ordinaryGate), Is.True);
            Assert.That(result.ApprovalGates.Select(gate => gate.GateId),
                Is.EqualTo(new[] { proofGate.GateId }));
        });
    }

    [Test]
    public void AddGateAfter_OnLeafBeforeFinalValidation_AddsTerminalGate()
    {
        var plan = MakePlan(("TEST-20260101-001", []), ("TEST-20260101-002", ["TEST-20260101-001"])) with
        {
            Validations =
            [
                new PlanValidationNode(
                    "VAL-001", "Final validation", "Validate the result",
                    ["TEST-20260101-002"], [], ["Result works."], [], "evidence", [], true,
                    PlanValidationStatus.Pending),
            ],
        };

        var result = PlanGateManager.AddGateAfter(
            plan, "TEST-20260101-002", "Approve before final validation");

        Assert.That(result.ApprovalGates, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(result.ApprovalGates[0].AfterTaskIds,
                Is.EqualTo(new[] { "TEST-20260101-002" }));
            Assert.That(result.ApprovalGates[0].BeforeTaskIds, Is.Empty);
            Assert.That(result.ApprovalGates[0].PresentationAnchor,
                Is.EqualTo("task-after:TEST-20260101-002"));
            Assert.That(result.ApprovalGates[0].Question, Is.Not.Null.And.Not.Empty);
        });
    }

    [TestCase(PlanGateStatus.AwaitingApproval)]
    [TestCase(PlanGateStatus.Approved)]
    [TestCase(PlanGateStatus.Skipped)]
    public void RemoveGate_NonPendingGate_PreservesDurableDecision(string status)
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        plan = PlanGateManager.AddGateAfter(plan, "A", "Review A");
        plan = plan with
        {
            ApprovalGates = [plan.ApprovalGates[0] with { Status = status }],
        };

        var result = PlanGateManager.RemoveGate(plan, plan.ApprovalGates[0].GateId);

        Assert.That(ReferenceEquals(result, plan), Is.True);
    }

    [Test]
    public void UpdateReviewContract_AwaitingGate_ChangesOnlyHumanGuidance()
    {
        var requestedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var plan = MakePlan(("A", []), ("B", ["A"]));
        plan = plan with
        {
            ApprovalGates =
            [
                new PlanApprovalGate(
                    "TEST-20260101-GATE-001", "Original message", ["A"], ["B"],
                    PlanGateStatus.AwaitingApproval,
                    RequestedAt: requestedAt,
                    PlanRevision: plan.Revision,
                    PresentationAnchor: "stage:1",
                    Question: "Original question?"),
            ],
        };

        var updated = PlanGateManager.UpdateReviewContract(
            plan,
            "TEST-20260101-GATE-001",
            "Clarified message",
            "Does the clarified contract meet your expectations?",
            [new PlanTaskProofRequirement(
                "human-review", "human-observation", "Inspect the completed behavior.")]);
        var gate = updated.ApprovalGates.Single();

        Assert.Multiple(() =>
        {
            Assert.That(gate.Message, Is.EqualTo("Clarified message"));
            Assert.That(gate.Question,
                Is.EqualTo("Does the clarified contract meet your expectations?"));
            Assert.That(gate.ProofRequirements, Has.Count.EqualTo(1));
            Assert.That(gate.GateId, Is.EqualTo("TEST-20260101-GATE-001"));
            Assert.That(gate.AfterTaskIds, Is.EqualTo(new[] { "A" }));
            Assert.That(gate.BeforeTaskIds, Is.EqualTo(new[] { "B" }));
            Assert.That(gate.Status, Is.EqualTo(PlanGateStatus.AwaitingApproval));
            Assert.That(gate.RequestedAt, Is.EqualTo(requestedAt));
            Assert.That(updated.Revision, Is.Not.EqualTo(plan.Revision));
            Assert.That(gate.PlanRevision, Is.EqualTo(updated.Revision));
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(updated), Is.True);
        });
    }

    [Test]
    public void UpdateReviewContract_ChangesOneQuestion_PreservesOnlyUnchangedResponsesAndNotes()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        var gate = new PlanApprovalGate(
            "TEST-20260101-GATE-001",
            "Review both behaviors",
            ["A"],
            ["B"],
            PlanGateStatus.AwaitingApproval,
            Question: "Review the behaviors?",
            ProofRequirements:
            [
                new PlanTaskProofRequirement("first", "human-observation", "Inspect first.", "Does first pass?"),
                new PlanTaskProofRequirement("second", "human-observation", "Inspect second.", "Does second pass?"),
            ]);
        plan = plan with { ApprovalGates = [gate] };
        var items = PlanHumanReviewChecklist.Build(plan, [gate]);
        gate = gate with
        {
            HumanReviewSelections = items.Select((item, index) => new PlanHumanReviewSelection(
                item.ItemId,
                IsChecked: index == 0,
                item.CandidateCommit,
                DateTimeOffset.UtcNow.AddMinutes(-2 + index),
                item.ReviewTarget,
                Answer: index == 0 ? PlanHumanReviewAnswer.Yes : PlanHumanReviewAnswer.No,
                Note: index == 0 ? "First note" : "Second note")).ToArray(),
        };
        plan = plan with { ApprovalGates = [gate] };

        var updated = PlanGateManager.UpdateReviewContract(
            plan,
            gate.GateId,
            gate.Message,
            gate.Question!,
            [
                gate.ProofRequirements![0],
                gate.ProofRequirements[1] with { Question = "Does the revised second behavior pass?" },
            ]);

        var updatedItems = PlanHumanReviewChecklist.Build(updated, updated.ApprovalGates);
        var first = updatedItems.Single(item => item.ItemId == "first");
        var second = updatedItems.Single(item => item.ItemId == "second");
        Assert.Multiple(() =>
        {
            Assert.That(first.Answer, Is.EqualTo(PlanHumanReviewAnswer.Yes));
            Assert.That(first.Note, Is.EqualTo("First note"));
            Assert.That(second.Answer, Is.Null);
            Assert.That(second.Note, Is.Null);
            Assert.That(second.PreviousAnswer, Is.Null,
                "A changed question is reset, not presented as an uncertain answer to the new wording.");
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(updated), Is.True);
        });
    }

    [Test]
    public void UpdateReviewContract_MessageOnlyChange_PreservesAllResponsesAndNotes()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        var gate = new PlanApprovalGate(
            "TEST-20260101-GATE-001",
            "Original message",
            ["A"],
            ["B"],
            PlanGateStatus.AwaitingApproval,
            Question: "Does it pass?",
            ProofRequirements:
            [
                new PlanTaskProofRequirement("first", "human-observation", "Inspect it.", "Does it pass?"),
            ]);
        plan = plan with { ApprovalGates = [gate] };
        var item = PlanHumanReviewChecklist.Build(plan, [gate]).Single();
        gate = gate with
        {
            HumanReviewSelections =
            [
                new PlanHumanReviewSelection(
                    item.ItemId,
                    true,
                    item.CandidateCommit,
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    item.ReviewTarget,
                    PlanHumanReviewAnswer.Yes,
                    "Keep this note"),
            ],
        };
        plan = plan with { ApprovalGates = [gate] };

        var updated = PlanGateManager.UpdateReviewContract(
            plan,
            gate.GateId,
            "Clarified message",
            gate.Question!,
            gate.ProofRequirements);
        var updatedItem = PlanHumanReviewChecklist.Build(updated, updated.ApprovalGates).Single();

        Assert.Multiple(() =>
        {
            Assert.That(updatedItem.Answer, Is.EqualTo(PlanHumanReviewAnswer.Yes));
            Assert.That(updatedItem.Note, Is.EqualTo("Keep this note"));
            Assert.That(updated.ApprovalGates.Single().HumanReviewSelections, Has.Count.EqualTo(1));
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(updated), Is.True);
        });
    }

    [Test]
    public void ApplyEditableGateChanges_ActiveGuidanceUsesFieldDeltaAndPreservesOtherGateUpdates()
    {
        var baseline = MakePlan(("A", []), ("B", ["A"]), ("C", ["B"]));
        var first = new PlanApprovalGate(
            "TEST-20260101-GATE-001", "First message", ["A"], ["B"],
            PlanGateStatus.AwaitingApproval,
            Question: "First question?");
        var second = new PlanApprovalGate(
            "TEST-20260101-GATE-002", "Second message", ["B"], ["C"],
            PlanGateStatus.AwaitingApproval,
            Question: "Second question?");
        baseline = baseline with { ApprovalGates = [first, second] };

        // Another surface updates the first gate's message and all guidance on the second gate
        // after this viewer opened.
        var current = baseline with
        {
            ApprovalGates =
            [
                first with { Message = "Concurrent first message" },
                second with { Message = "Concurrent second message", Question = "Concurrent second question?" },
            ],
        };
        // The stale viewer changes only the first question.
        var proposed = baseline with
        {
            ApprovalGates =
            [
                first with { Question = "Edited first question?" },
                second,
            ],
        };

        var merged = PlanGateManager.ApplyEditableGateChanges(current, proposed, baseline);

        Assert.Multiple(() =>
        {
            Assert.That(merged.ApprovalGates[0].Message, Is.EqualTo("Concurrent first message"));
            Assert.That(merged.ApprovalGates[0].Question, Is.EqualTo("Edited first question?"));
            Assert.That(merged.ApprovalGates[1].Message, Is.EqualTo("Concurrent second message"));
            Assert.That(merged.ApprovalGates[1].Question, Is.EqualTo("Concurrent second question?"));
        });
    }

    [Test]
    public void ApplyEditableGateChanges_MergesIndependentProofQuestionEdits()
    {
        var baseline = MakePlan(("A", []), ("B", ["A"]));
        var gate = new PlanApprovalGate(
            "TEST-20260101-GATE-001", "Review", ["A"], ["B"],
            PlanGateStatus.AwaitingApproval,
            Question: "Review both?",
            ProofRequirements:
            [
                new PlanTaskProofRequirement("first", "human-observation", "First", "First?"),
                new PlanTaskProofRequirement("second", "human-observation", "Second", "Second?"),
            ]);
        baseline = baseline with { ApprovalGates = [gate] };
        var current = baseline with
        {
            ApprovalGates =
            [
                gate with
                {
                    ProofRequirements =
                    [
                        gate.ProofRequirements![0] with { Question = "Concurrent first?" },
                        gate.ProofRequirements[1],
                    ],
                },
            ],
        };
        var proposed = baseline with
        {
            ApprovalGates =
            [
                gate with
                {
                    ProofRequirements =
                    [
                        gate.ProofRequirements![0],
                        gate.ProofRequirements[1] with { Question = "Edited second?" },
                    ],
                },
            ],
        };

        var merged = PlanGateManager.ApplyEditableGateChanges(current, proposed, baseline);
        var proofs = merged.ApprovalGates.Single().ProofRequirements!;

        Assert.Multiple(() =>
        {
            Assert.That(proofs[0].Question, Is.EqualTo("Concurrent first?"));
            Assert.That(proofs[1].Question, Is.EqualTo("Edited second?"));
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(merged), Is.True);
        });
    }

    [Test]
    public void ApplyEditableGateChanges_PendingGateEditDoesNotRestoreStaleActiveGuidance()
    {
        var baseline = MakePlan(("A", []), ("B", ["A"]), ("C", ["B"]));
        var active = new PlanApprovalGate(
            "TEST-20260101-GATE-001", "Active", ["A"], ["B"],
            PlanGateStatus.AwaitingApproval,
            Question: "Original active question?");
        var pending = new PlanApprovalGate(
            "TEST-20260101-GATE-002", "Pending", ["B"], ["C"],
            PlanGateStatus.Pending,
            Question: "Pending question?");
        baseline = baseline with { ApprovalGates = [active, pending] };
        var current = baseline with
        {
            ApprovalGates = [active with { Question = "Concurrent active question?" }, pending],
        };
        var proposed = baseline with
        {
            ApprovalGates = [active, pending with { Message = "Edited pending" }],
        };

        var merged = PlanGateManager.ApplyEditableGateChanges(current, proposed, baseline);

        Assert.Multiple(() =>
        {
            Assert.That(merged.ApprovalGates[0].Question, Is.EqualTo("Concurrent active question?"));
            Assert.That(merged.ApprovalGates[1].Message, Is.EqualTo("Edited pending"));
        });
    }

    [Test]
    public void UpdateReviewContract_ChangedQuestionClearsHistoricalAnswerAndNote()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        var gate = new PlanApprovalGate(
            "TEST-20260101-GATE-001", "Review", ["A"], ["B"],
            PlanGateStatus.AwaitingApproval,
            Question: "Original question?",
            HumanReviewSelections:
            [
                new PlanHumanReviewSelection(
                    "legacy#1",
                    false,
                    "stale-candidate",
                    DateTimeOffset.UtcNow.AddMinutes(-5),
                    "stale-target",
                    PlanHumanReviewAnswer.No,
                    "Historical note"),
            ]);
        plan = plan with { ApprovalGates = [gate] };

        var updated = PlanGateManager.UpdateReviewContract(
            plan,
            gate.GateId,
            gate.Message,
            "Revised question?",
            gate.ProofRequirements);
        var item = PlanHumanReviewChecklist.Build(updated, updated.ApprovalGates).Single();

        Assert.Multiple(() =>
        {
            Assert.That(item.Answer, Is.Null);
            Assert.That(item.Note, Is.Null);
            Assert.That(item.PreviousAnswer, Is.Null);
        });
    }

    [Test]
    public void UpdateReviewContract_RebasesActiveClarificationDispositionToNewRevision()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        var gate = new PlanApprovalGate(
            "TEST-20260101-GATE-001", "Review", ["A"], ["B"],
            PlanGateStatus.AwaitingApproval,
            PlanRevision: plan.Revision,
            Question: "Original question?",
            HumanReviewDispositions:
            [
                new PlanHumanReviewRequirementDisposition(
                    "legacy#1",
                    ["legacy#1"],
                    "Original question?",
                    PlanHumanReviewClarificationAction.Remove,
                    "No longer required",
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    "reviewer",
                    plan.Revision,
                    PlanHumanReviewChecklist.UncommittedCandidate),
            ]);
        plan = plan with { ApprovalGates = [gate] };
        Assert.That(PlanHumanReviewChecklist.Build(plan, [gate]), Is.Empty);

        var updated = PlanGateManager.UpdateReviewContract(
            plan,
            gate.GateId,
            "Clarified review message",
            gate.Question!,
            gate.ProofRequirements);

        Assert.Multiple(() =>
        {
            Assert.That(PlanHumanReviewChecklist.Build(updated, updated.ApprovalGates), Is.Empty);
            Assert.That(updated.ApprovalGates.Single().HumanReviewDispositions!.Single().PlanRevision,
                Is.EqualTo(updated.Revision));
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(updated), Is.True);
        });
    }

    [Test]
    public void UpdateReviewContract_DirectQuestionEditDoesNotRebaseRewordDisposition()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        var gate = new PlanApprovalGate(
            "TEST-20260101-GATE-001", "Review", ["A"], ["B"],
            PlanGateStatus.AwaitingApproval,
            PlanRevision: plan.Revision,
            Question: "Review the behavior?",
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "first", "human-observation", "Inspect the behavior.", "Original question?"),
            ],
            HumanReviewDispositions:
            [
                new PlanHumanReviewRequirementDisposition(
                    "first",
                    ["first"],
                    "Original question?",
                    PlanHumanReviewClarificationAction.Reword,
                    "Clarify the observation",
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    "reviewer",
                    plan.Revision,
                    PlanHumanReviewChecklist.UncommittedCandidate,
                    ReplacementText: "Clarified by the prior disposition?"),
            ]);
        plan = plan with { ApprovalGates = [gate] };
        Assert.That(
            PlanHumanReviewChecklist.Build(plan, [gate]).Single().Text,
            Is.EqualTo("Clarified by the prior disposition?"));

        var updated = PlanGateManager.UpdateReviewContract(
            plan,
            gate.GateId,
            gate.Message,
            gate.Question!,
            [gate.ProofRequirements![0] with { Question = "Directly edited question?" }]);

        var updatedGate = updated.ApprovalGates.Single();
        Assert.Multiple(() =>
        {
            Assert.That(
                PlanHumanReviewChecklist.Build(updated, [updatedGate]).Single().Text,
                Is.EqualTo("Directly edited question?"));
            Assert.That(updatedGate.HumanReviewDispositions!.Single().PlanRevision,
                Is.EqualTo(plan.Revision));
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(updated), Is.True);
        });
    }

    [Test]
    public void UpdateReviewContract_DirectEditRetiringRewordClearsCurrentAnswerAndNote()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        var gate = new PlanApprovalGate(
            "TEST-20260101-GATE-001", "Review", ["A"], ["B"],
            PlanGateStatus.AwaitingApproval,
            PlanRevision: plan.Revision,
            Question: "Review the behavior?",
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "first", "human-observation", "Inspect the behavior.", "Original question?"),
            ],
            HumanReviewDispositions:
            [
                new PlanHumanReviewRequirementDisposition(
                    "first",
                    ["first"],
                    "Original question?",
                    PlanHumanReviewClarificationAction.Reword,
                    "Clarify the observation",
                    DateTimeOffset.UtcNow.AddMinutes(-2),
                    "reviewer",
                    plan.Revision,
                    PlanHumanReviewChecklist.UncommittedCandidate,
                    ReplacementText: "Clarified by the prior disposition?"),
            ]);
        plan = plan with { ApprovalGates = [gate] };
        var originalItem = PlanHumanReviewChecklist.Build(plan, [gate]).Single();
        gate = gate with
        {
            HumanReviewSelections =
            [
                new PlanHumanReviewSelection(
                    originalItem.ItemId,
                    true,
                    originalItem.CandidateCommit,
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    originalItem.ReviewTarget,
                    PlanHumanReviewAnswer.Yes,
                    "Answer to the old wording"),
            ],
        };
        plan = plan with { ApprovalGates = [gate] };

        var updated = PlanGateManager.UpdateReviewContract(
            plan,
            gate.GateId,
            gate.Message,
            gate.Question!,
            [gate.ProofRequirements![0] with { Question = "Directly edited question?" }]);
        var updatedItem = PlanHumanReviewChecklist.Build(updated, updated.ApprovalGates).Single();

        Assert.Multiple(() =>
        {
            Assert.That(updatedItem.Text, Is.EqualTo("Directly edited question?"));
            Assert.That(updatedItem.Answer, Is.Null);
            Assert.That(updatedItem.Note, Is.Null);
            Assert.That(updatedItem.PreviousAnswer, Is.Null);
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(updated), Is.True);
        });
    }

    [Test]
    public void UpdateReviewContract_DirectQuestionEditDoesNotRebaseRemoveDisposition()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        var gate = new PlanApprovalGate(
            "TEST-20260101-GATE-001", "Review", ["A"], ["B"],
            PlanGateStatus.AwaitingApproval,
            PlanRevision: plan.Revision,
            Question: "Review the behavior?",
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "first", "human-observation", "Inspect the behavior.", "Original question?"),
            ],
            HumanReviewDispositions:
            [
                new PlanHumanReviewRequirementDisposition(
                    "first",
                    ["first"],
                    "Original question?",
                    PlanHumanReviewClarificationAction.Remove,
                    "No longer required",
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    "reviewer",
                    plan.Revision,
                    PlanHumanReviewChecklist.UncommittedCandidate),
            ]);
        plan = plan with { ApprovalGates = [gate] };
        Assert.That(PlanHumanReviewChecklist.Build(plan, [gate]), Is.Empty);

        var updated = PlanGateManager.UpdateReviewContract(
            plan,
            gate.GateId,
            gate.Message,
            gate.Question!,
            [gate.ProofRequirements![0] with { Question = "Directly edited question?" }]);

        var updatedGate = updated.ApprovalGates.Single();
        Assert.Multiple(() =>
        {
            Assert.That(
                PlanHumanReviewChecklist.Build(updated, [updatedGate]).Single().Text,
                Is.EqualTo("Directly edited question?"));
            Assert.That(updatedGate.HumanReviewDispositions!.Single().PlanRevision,
                Is.EqualTo(plan.Revision));
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(updated), Is.True);
        });
    }

    [Test]
    public void UpdateReviewContract_DirectEditRetiringRemoveDoesNotResurrectLegacyAnswer()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        var gate = new PlanApprovalGate(
            "TEST-20260101-GATE-001", "Review", ["A"], ["B"],
            PlanGateStatus.AwaitingApproval,
            PlanRevision: plan.Revision,
            Question: "Review the behavior?",
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "first", "human-observation", "Inspect the behavior.", "Original question?"),
            ],
            HumanReviewDispositions:
            [
                new PlanHumanReviewRequirementDisposition(
                    "first",
                    ["first"],
                    "Original question?",
                    PlanHumanReviewClarificationAction.Remove,
                    "No longer required",
                    DateTimeOffset.UtcNow.AddMinutes(-2),
                    "reviewer",
                    plan.Revision,
                    PlanHumanReviewChecklist.UncommittedCandidate),
            ],
            HumanReviewSelections:
            [
                new PlanHumanReviewSelection(
                    "first",
                    true,
                    PlanHumanReviewChecklist.UncommittedCandidate,
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    ReviewTarget: null,
                    Answer: PlanHumanReviewAnswer.Yes,
                    Note: "Legacy answer to the removed question"),
            ]);
        plan = plan with { ApprovalGates = [gate] };
        Assert.That(PlanHumanReviewChecklist.Build(plan, [gate]), Is.Empty);

        var updated = PlanGateManager.UpdateReviewContract(
            plan,
            gate.GateId,
            gate.Message,
            gate.Question!,
            [gate.ProofRequirements![0] with { Question = "Directly edited question?" }]);
        var updatedItem = PlanHumanReviewChecklist.Build(updated, updated.ApprovalGates).Single();

        Assert.Multiple(() =>
        {
            Assert.That(updatedItem.Text, Is.EqualTo("Directly edited question?"));
            Assert.That(updatedItem.Answer, Is.Null);
            Assert.That(updatedItem.Note, Is.Null);
            Assert.That(updatedItem.PreviousAnswer, Is.Null);
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(updated), Is.True);
        });
    }

    [Test]
    public void UpdateReviewContract_ResolvedGate_IsImmutable()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        plan = plan with
        {
            ApprovalGates =
            [
                new PlanApprovalGate(
                    "TEST-20260101-GATE-001", "Accepted contract", ["A"], ["B"],
                    PlanGateStatus.Approved,
                    Question: "Was this accepted?"),
            ],
        };

        var updated = PlanGateManager.UpdateReviewContract(
            plan, "TEST-20260101-GATE-001", "Changed", "Changed?", null);

        Assert.That(ReferenceEquals(updated, plan), Is.True);
    }

    [Test]
    public void SetPresentationAnchor_ApprovedGate_PreservesAcceptedAnchor()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        plan = PlanGateManager.AddBoundaryGate(plan, ["A"], ["B"], "Review", "task-after:A");
        plan = plan with
        {
            ApprovalGates = [plan.ApprovalGates[0] with { Status = PlanGateStatus.Approved }],
        };

        var result = PlanGateManager.SetPresentationAnchor(
            plan, plan.ApprovalGates[0].GateId, "task-before:B");

        Assert.That(ReferenceEquals(result, plan), Is.True);
        Assert.That(result.ApprovalGates[0].PresentationAnchor, Is.EqualTo("task-after:A"));
    }

    [Test]
    public void ApplyEditableGateChanges_StaleViewerCannotDeleteApprovedGate()
    {
        var current = MakePlan(("A", []), ("B", ["A"]));
        current = PlanGateManager.AddBoundaryGate(current, ["A"], ["B"], "Review", "task-after:A");
        current = current with
        {
            ApprovalGates = [current.ApprovalGates[0] with
            {
                Status = PlanGateStatus.Approved,
                ResolvedBy = "Human",
                ResolutionNote = "Accepted",
            }],
        };
        var staleViewerProposal = current with { ApprovalGates = [] };

        var result = PlanGateManager.ApplyEditableGateChanges(current, staleViewerProposal);

        Assert.That(ReferenceEquals(result, current), Is.True);
        Assert.That(result.ApprovalGates.Single().Status, Is.EqualTo(PlanGateStatus.Approved));
        Assert.That(result.ApprovalGates.Single().ResolvedBy, Is.EqualTo("Human"));
    }

    [Test]
    public void ApplyEditableGateChanges_AwaitingGate_AllowsGuidanceButNotRuntimeMutation()
    {
        var requestedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var current = MakePlan(("A", []), ("B", ["A"]));
        current = current with
        {
            ApprovalGates =
            [
                new PlanApprovalGate(
                    "TEST-20260101-GATE-001", "Original", ["A"], ["B"],
                    PlanGateStatus.AwaitingApproval,
                    RequestedAt: requestedAt,
                    Question: "Original?"),
            ],
        };
        var proposal = current with
        {
            ApprovalGates =
            [
                current.ApprovalGates[0] with
                {
                    Message = "Clarified",
                    Question = "Clarified?",
                    Status = PlanGateStatus.Approved,
                    RequestedAt = DateTimeOffset.UtcNow,
                },
            ],
        };

        var result = PlanGateManager.ApplyEditableGateChanges(current, proposal);
        var gate = result.ApprovalGates.Single();

        Assert.Multiple(() =>
        {
            Assert.That(gate.Message, Is.EqualTo("Clarified"));
            Assert.That(gate.Question, Is.EqualTo("Clarified?"));
            Assert.That(gate.Status, Is.EqualTo(PlanGateStatus.AwaitingApproval));
            Assert.That(gate.RequestedAt, Is.EqualTo(requestedAt));
            Assert.That(gate.AfterTaskIds, Is.EqualTo(new[] { "A" }));
            Assert.That(gate.BeforeTaskIds, Is.EqualTo(new[] { "B" }));
        });
    }

    [Test]
    public void UnapproveGate_ApprovedWaitingPlan_ReopensCheckpoint()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        plan = PlanGateManager.AddBoundaryGate(plan, ["A"], ["B"], "Review", "task-after:A");
        plan = plan with
        {
            ApprovalGates = [plan.ApprovalGates[0] with { Status = PlanGateStatus.Approved }],
        };

        Assert.That(PlanGateManager.CanUnapproveGate(plan, plan.ApprovalGates[0].GateId), Is.True);
        var updated = PlanGateManager.UnapproveGate(plan, plan.ApprovalGates[0].GateId);

        Assert.Multiple(() =>
        {
            Assert.That(updated.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.AwaitingApproval));
            Assert.That(updated.ApprovalGates[0].Status, Is.EqualTo(PlanGateStatus.AwaitingApproval));
        });
    }

    [Test]
    public void CanUnapproveGate_UnrelatedSameStageWorkDoesNotConsumeBoundary()
    {
        var plan = MakePlan(("A", []), ("B", []), ("C", ["A", "B"]));
        plan = PlanGateManager.AddBoundaryGate(plan, ["A"], ["C"], "Review A", "task-after:A");
        plan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = plan.Tasks.Select(task => task.TaskId switch
            {
                "A" => task with { Status = PlanTaskStatus.Complete },
                "B" => task with { Status = PlanTaskStatus.Verifying },
                _ => task,
            }).ToArray(),
            ApprovalGates = [plan.ApprovalGates[0] with { Status = PlanGateStatus.Approved }],
        };

        Assert.That(PlanGateManager.CanUnapproveGate(plan, plan.ApprovalGates[0].GateId), Is.True);
    }

    [Test]
    public void CanUnapproveGate_DownstreamWorkStarted_ReturnsFalse()
    {
        var plan = MakePlan(("A", []), ("B", ["A"]));
        plan = PlanGateManager.AddBoundaryGate(plan, ["A"], ["B"], "Review", "task-after:A");
        plan = plan with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks = plan.Tasks.Select(task => task.TaskId == "B"
                ? task with { Status = PlanTaskStatus.Executing }
                : task).ToArray(),
            ApprovalGates = [plan.ApprovalGates[0] with { Status = PlanGateStatus.Approved }],
        };

        Assert.That(PlanGateManager.CanUnapproveGate(plan, plan.ApprovalGates[0].GateId), Is.False);
    }

    // ─── ApplyGateConsolidation (DecomposedTaskGroup) ────────────────────────

    private static DecomposedTaskGroup MakeDecomposedGroup(
        IReadOnlyList<DecomposedGate>? gates = null)
    {
        var tasks = new[]
        {
            new DecomposedSubTask("T001", "Task 1", [], "mid"),
            new DecomposedSubTask("T002", "Task 2", ["T001"], "mid"),
            new DecomposedSubTask("T004", "Task 4", ["T001"], "mid"),
        };
        return new DecomposedTaskGroup(
            GroupId:       "GATE-TEST",
            GroupTitle:    "Gate Consolidation Tests",
            Branch:        "feature/test",
            Summary:       "Test group",
            Tasks:         tasks,
            ApprovalGates: gates);
    }

    [Test]
    public void ApplyGateConsolidation_ExtendsExistingGate_WhenSameBoundary()
    {
        var original = new DecomposedGate(
            GateId:       "GATE-TEST-GATE-001",
            Message:      "Phase review",
            AfterTaskIds: ["T001"],
            BeforeTaskIds: ["T002"],
            Question:     "Is T001 ready to proceed?");
        var group = MakeDecomposedGroup([original]);

        var result = PlanGateManager.ApplyGateConsolidation(
            group, ["T001"], "T004", include: true,
            newGateId: "GATE-TEST-GATE-NEW",
            message:   "Fallback message",
            question:  "Fallback question?");

        Assert.That(result.ApprovalGates, Has.Count.EqualTo(1));
        var gate = result.ApprovalGates!.Single();
        Assert.Multiple(() =>
        {
            Assert.That(gate.GateId, Is.EqualTo(original.GateId));
            Assert.That(gate.BeforeTaskIds, Is.EquivalentTo(new[] { "T002", "T004" }));
        });
    }

    [Test]
    public void ApplyGateConsolidation_CreatesNewGate_WhenNoBoundaryMatch()
    {
        var existing = new DecomposedGate(
            GateId:       "GATE-TEST-GATE-001",
            Message:      "Phase review",
            AfterTaskIds: ["T001"],
            BeforeTaskIds: ["T002"]);
        var group = MakeDecomposedGroup([existing]);

        var result = PlanGateManager.ApplyGateConsolidation(
            group, ["T002"], "T004", include: true,
            newGateId: "GATE-TEST-GATE-002",
            message:   "New gate message",
            question:  "New question?");

        Assert.That(result.ApprovalGates, Has.Count.EqualTo(2));
    }

    [Test]
    public void ApplyGateConsolidation_ContractsExistingGate_WhenRemovingTask()
    {
        var original = new DecomposedGate(
            GateId:       "GATE-TEST-GATE-001",
            Message:      "Phase review",
            AfterTaskIds: ["T001"],
            BeforeTaskIds: ["T002", "T004"]);
        var group = MakeDecomposedGroup([original]);

        var result = PlanGateManager.ApplyGateConsolidation(
            group, ["T001"], "T004", include: false,
            newGateId: "GATE-TEST-GATE-NEW",
            message:   "Fallback",
            question:  "Fallback?");

        Assert.That(result.ApprovalGates, Has.Count.EqualTo(1));
        var gate = result.ApprovalGates!.Single();
        Assert.That(gate.BeforeTaskIds, Is.EquivalentTo(new[] { "T002" }));
    }

    [Test]
    public void ApplyGateConsolidation_PreservesGateIdentityAndReviewContract()
    {
        var proofReqs = new[]
        {
            new DecomposedTaskProofRequirement("req-1", "human-observation", "Inspect the result.",
                "Does the output match the spec?"),
        };
        var original = new DecomposedGate(
            GateId:            "GATE-TEST-GATE-001",
            Message:           "Architecture review",
            AfterTaskIds:      ["T001"],
            BeforeTaskIds:     ["T002"],
            ProofRequirements: proofReqs,
            Question:          "Is the architecture solid?");
        var group = MakeDecomposedGroup([original]);

        var result = PlanGateManager.ApplyGateConsolidation(
            group, ["T001"], "T004", include: true,
            newGateId: "GATE-TEST-GATE-NEW",
            message:   "Fallback message",
            question:  "Fallback question?");

        var gate = result.ApprovalGates!.Single();
        Assert.Multiple(() =>
        {
            Assert.That(gate.GateId,            Is.EqualTo(original.GateId));
            Assert.That(gate.Message,           Is.EqualTo(original.Message));
            Assert.That(gate.Question,          Is.EqualTo(original.Question));
            Assert.That(gate.ProofRequirements, Is.EqualTo(original.ProofRequirements));
        });
    }

    [Test]
    public void ApplyGateConsolidation_DoesNotDuplicateTaskId_WhenAlreadyPresent()
    {
        var original = new DecomposedGate(
            GateId:       "GATE-TEST-GATE-001",
            Message:      "Phase review",
            AfterTaskIds: ["T001"],
            BeforeTaskIds: ["T002", "T004"]);
        var group = MakeDecomposedGroup([original]);

        var result = PlanGateManager.ApplyGateConsolidation(
            group, ["T001"], "T004", include: true,
            newGateId: "GATE-TEST-GATE-NEW",
            message:   "Fallback",
            question:  "Fallback?");

        Assert.That(result.ApprovalGates!.Single().BeforeTaskIds, Has.Count.EqualTo(2));
    }

    [Test]
    public void GetApprovalBlockingCandidates_OmitsUncheckedDescendantsOfBlockedTasks()
    {
        var tasks = new[]
        {
            new DecomposedSubTask("T001", "Task 1", [], "mid"),
            new DecomposedSubTask("T010", "Task 10", ["T001"], "mid"),
            new DecomposedSubTask("T011", "Task 11", ["T010"], "mid"),
            new DecomposedSubTask("T012", "Task 12", ["T001"], "mid"),
        };
        var gate = new DecomposedGate(
            GateId: "GATE-001", Message: "Review", AfterTaskIds: ["T001"],
            BeforeTaskIds: ["T010"], Question: "Ready?");
        var group = new DecomposedTaskGroup(
            "GROUP", "Group", "feature/test", "Summary", tasks, ApprovalGates: [gate]);

        var candidates = PlanGateManager.GetApprovalBlockingCandidates(group, gate);

        Assert.That(candidates.Select(task => task.Id), Is.EqualTo(new[] { "T010", "T012" }));
    }

    [Test]
    public void GetApprovalBlockingCandidates_KeepsRedundantCheckedDescendantRemovable()
    {
        var tasks = new[]
        {
            new DecomposedSubTask("T001", "Task 1", [], "mid"),
            new DecomposedSubTask("T010", "Task 10", ["T001"], "mid"),
            new DecomposedSubTask("T011", "Task 11", ["T010"], "mid"),
        };
        var gate = new DecomposedGate(
            GateId: "GATE-001", Message: "Review", AfterTaskIds: ["T001"],
            BeforeTaskIds: ["T010", "T011"], Question: "Ready?");
        var group = new DecomposedTaskGroup(
            "GROUP", "Group", "feature/test", "Summary", tasks, ApprovalGates: [gate]);

        var candidates = PlanGateManager.GetApprovalBlockingCandidates(group, gate);

        Assert.That(candidates.Select(task => task.Id), Is.EqualTo(new[] { "T010", "T011" }));
    }
}
