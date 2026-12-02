using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class HumanCheckpointEditorTests
{
    [Test]
    public void NewRequirementId_IsSchemaSafeAndUniqueAcrossPlanAndCurrentRows()
    {
        var ids = new List<string> { "human-check-1", "human-check-3", "HUMAN-CHECK-4", "fixture-output" };
        Assert.That(HumanCheckpointEditor.NewRequirementId(ids), Is.EqualTo("human-check-2"));
        for (var index = 0; index < 100; index++)
        {
            var id = HumanCheckpointEditor.NewRequirementId(ids);
            Assert.That(id, Does.Match("^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$"));
            Assert.That(ids, Does.Not.Contain(id));
            ids.Add(id);
        }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    public void BuildRequirement_DefaultsOptionalInstructionsAndHiddenMetadata(string? description)
    {
        var proof = HumanCheckpointEditor.BuildRequirement(" new-check ", " Does the preview open? ", description);
        Assert.Multiple(() =>
        {
            Assert.That(proof.RequirementId, Is.EqualTo("new-check"));
            Assert.That(proof.Question, Is.EqualTo("Does the preview open?"));
            Assert.That(proof.Description, Is.EqualTo(proof.Question));
            Assert.That(proof.Title, Is.EqualTo(proof.Question));
            Assert.That(proof.ProofType, Is.EqualTo("human-observation"));
            Assert.That(proof.AccessMode, Is.EqualTo(HumanVerificationAccessMode.DirectlyReachable));
            Assert.That(proof.VerificationRecipe, Is.Null);
            Assert.That(proof.FixtureTaskId, Is.Null);
            Assert.That(proof.FixtureOutputId, Is.Null);
        });
    }

    [Test]
    public void BuildRequirement_ExistingRowPreservesIdentityTitleAndFixtureMetadata()
    {
        var original = new DecomposedTaskProofRequirement(
            "existing-check", "visual-inspection", "Original instructions", "Original question?",
            HumanVerificationAccessMode.Fixture,
            new HumanVerificationRecipe("Setup", "Open", "Observe", "Cleanup"),
            "CHECK-20261202-001", "fixture-output", "Original title");
        var edited = HumanCheckpointEditor.BuildRequirement(
            "replacement-id-must-not-win", " Does it work now? ", " Inspect the preview. ", original);
        Assert.That(edited, Is.EqualTo(original with
        {
            Question = "Does it work now?",
            Description = "Inspect the preview.",
        }));
        Assert.That(HumanCheckpointEditor.BuildRequirement("ignored", " New question? ", null, original)
            .Description, Is.EqualTo("New question?"));
    }

    [TestCase(null, false)]
    [TestCase("", false)]
    [TestCase("  ", false)]
    [TestCase("Does it work?", true)]
    [TestCase("Does it work? Check the preview.", true)]
    [TestCase("Does it work?\nUse the preview to check.", true)]
    [TestCase("Does it work? Does it persist?", false)]
    [TestCase("Does it work? Check the preview. Does it persist? Save first.", false)]
    [TestCase("The preview opens correctly.", true)]
    public void ValidateQuestion_RequiresOneReviewQuestion(string? question, bool valid)
    {
        Assert.That(HumanCheckpointEditor.ValidateQuestion(question) is null, Is.EqualTo(valid));
    }

    [TestCase(0, true)]
    [TestCase(1, true)]
    [TestCase(32, true)]
    [TestCase(33, false)]
    public void Validate_EnforcesSharedCheckLimit(int count, bool valid)
    {
        var checks = Enumerable.Range(1, count)
            .Select(index => HumanCheckpointEditor.BuildRequirement($"check-{index}", "Does it work?", null))
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(HumanCheckpointEditor.MaxChecks,
                Is.EqualTo(TasksJsonParser.MaxHumanProofRequirementsPerCheckpoint));
            Assert.That(HumanCheckpointEditor.Validate("Preview", "Does it work?", checks) is null,
                Is.EqualTo(valid));
        });
    }

    [Test]
    public void Validate_IdentifiesMissingTitleMainQuestionAndIndividualQuestion()
    {
        var invalidRow = new DecomposedTaskProofRequirement("check", "human-observation", "Instructions");
        Assert.Multiple(() =>
        {
            Assert.That(HumanCheckpointEditor.Validate(" ", "Does it work?", []), Does.Contain("title"));
            Assert.That(HumanCheckpointEditor.Validate("Preview", null, []), Does.Contain("question"));
            Assert.That(HumanCheckpointEditor.Validate("Preview", "Does it work? Does it save?", []),
                Does.Contain("one Yes/No"));
            Assert.That(HumanCheckpointEditor.Validate("Preview", "Does it work?", [invalidRow]),
                Does.StartWith("Check 1:"));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" ")]
    public void LegacyTitleFallback_DoesNotUseInstructions(string? title)
    {
        Assert.That(HumanCheckpointEditor.ResolveTitle(title), Is.EqualTo("Human checkpoint"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TitleAndEmptyInstructions_RoundTripThroughParserAndDurableAdapter(bool omitMessage)
    {
        var group = MakeGroup();
        var json = JsonSerializer.SerializeToNode(group)!.AsObject();
        if (omitMessage)
            json["approvalGates"]![0]!.AsObject().Remove("message");
        Assert.That(TasksJsonParser.TryParse("TASKS_JSON:\n" + json, out var parsed, out var diagnostic),
            Is.True, diagnostic?.Message);
        var plan = ToPlan(parsed!);
        var restoredPlan = JsonSerializer.Deserialize<Plan>(JsonSerializer.Serialize(plan))!;
        var restoredGroup = PendingDecomposePlanAdapter.FromPlan(restoredPlan).Group;
        Assert.Multiple(() =>
        {
            Assert.That(parsed!.ApprovalGates![0].Message, Is.Empty);
            Assert.That(restoredPlan.ApprovalGates[0].Title, Is.EqualTo("Preview review"));
            Assert.That(restoredGroup.ApprovalGates![0].Title, Is.EqualTo("Preview review"));
            Assert.That(restoredGroup.ApprovalGates[0].Message, Is.Empty);
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(restoredPlan), Is.True);
        });
        Assert.That(StagedPlanEditor.TryValidate(restoredGroup, out var normalized, out var error),
            Is.True, error);
        Assert.That(normalized!.ApprovalGates![0].Message, Is.Empty);
    }

    [Test]
    public void LegacyMessage_IsPreservedAsInstructionsAndNullTitleIsOmitted()
    {
        var group = MakeGroup();
        group = group with { ApprovalGates = [group.ApprovalGates![0] with { Title = null, Message = "Open preview." }] };
        var gateJson = JsonSerializer.SerializeToNode(group.ApprovalGates![0])!.AsObject();
        Assert.That(gateJson.ContainsKey("title"), Is.False);
        var plan = ToPlan(group);
        var restored = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        Assert.Multiple(() =>
        {
            Assert.That(restored.ApprovalGates![0].Title, Is.Null);
            Assert.That(restored.ApprovalGates[0].Message, Is.EqualTo("Open preview."));
            Assert.That(PendingDecomposePlanStore.ComputeRevision(restored),
                Is.EqualTo(PendingDecomposePlanStore.ComputeRevision(group)));
        });
    }

    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(true, false)]
    public void ParserAndNormalizedValidation_IgnoreTrailingStatementsButRejectMultipleQuestions(
        bool individualCheck, bool valid)
    {
        var question = valid
            ? "Does the preview open? Use the preview window."
            : "Does the preview open? Does it persist? Use the preview window.";
        var group = MakeGroup();
        var gate = group.ApprovalGates![0] with { Message = "Inspect the preview." };
        gate = individualCheck
            ? gate with { ProofRequirements = [HumanCheckpointEditor.BuildRequirement("preview-check", question, null)] }
            : gate with { Question = question };
        group = group with { ApprovalGates = [gate] };
        var parsed = TasksJsonParser.TryParse("TASKS_JSON:\n" + JsonSerializer.Serialize(group),
            out _, out var diagnostic);
        Assert.That(parsed, Is.EqualTo(valid), diagnostic?.Message);
        var normalized = StagedPlanEditor.TryValidate(group, out _, out var error);
        Assert.That(normalized, Is.EqualTo(valid), error);
        if (!valid)
            Assert.That(diagnostic!.Code, Is.EqualTo(
                individualCheck ? "non-atomic-human-proof" : "non-atomic-gate-question"));
    }

    [Test]
    public void StagedUpdate_TitleOnlyChangesRevisionAndOptionalNullPreservesTitle()
    {
        var group = MakeGroup();
        var gate = group.ApprovalGates![0];
        var edited = StagedPlanEditor.UpdateGate(group, gate.GateId, gate.Message, gate.Question,
            gate.AfterTaskIds!, gate.BeforeTaskIds!, gate.ProofRequirements, title: " Updated title ");
        var preserved = StagedPlanEditor.UpdateGate(edited, gate.GateId, gate.Message, gate.Question,
            gate.AfterTaskIds!, gate.BeforeTaskIds!, gate.ProofRequirements);
        Assert.Multiple(() =>
        {
            Assert.That(edited.ApprovalGates![0].Title, Is.EqualTo("Updated title"));
            Assert.That(preserved.ApprovalGates![0].Title, Is.EqualTo("Updated title"));
            Assert.That(edited.ApprovalGates[0].Message, Is.Empty);
            Assert.That(PendingDecomposePlanStore.ComputeRevision(edited),
                Is.Not.EqualTo(PendingDecomposePlanStore.ComputeRevision(group)));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReviewContract_TitleOnlyChangePreservesResponsesAndInstructions(bool individualCheck)
    {
        var plan = MakeAnsweredPlan(individualCheck);
        var gate = plan.ApprovalGates[0];
        var edited = PlanGateManager.UpdateReviewContract(plan, gate.GateId, gate.Message,
            gate.Question!, gate.ProofRequirements, title: " Renamed checkpoint ");
        var item = PlanHumanReviewChecklist.Build(edited, edited.ApprovalGates).Single();
        Assert.Multiple(() =>
        {
            Assert.That(edited.ApprovalGates[0].Title, Is.EqualTo("Renamed checkpoint"));
            Assert.That(edited.ApprovalGates[0].Message, Is.Empty);
            Assert.That(edited.Revision, Is.Not.EqualTo(plan.Revision));
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(edited), Is.True);
            Assert.That(item.ItemId, Is.EqualTo(individualCheck ? "preview-check" : "legacy#1"));
            Assert.That(item.Answer, Is.EqualTo(PlanHumanReviewAnswer.Yes));
            Assert.That(item.Note, Is.EqualTo("Keep this answer"));
            Assert.That(edited.ApprovalGates[0].ProofRequirements, Is.EqualTo(gate.ProofRequirements));
        });
        var noTitleArgument = PlanGateManager.UpdateReviewContract(edited, gate.GateId, "Open preview.",
            gate.Question!, gate.ProofRequirements);
        Assert.That(noTitleArgument.ApprovalGates[0].Title, Is.EqualTo("Renamed checkpoint"));
        var clearedInstructions = PlanGateManager.UpdateReviewContract(noTitleArgument, gate.GateId, "",
            gate.Question!, gate.ProofRequirements);
        Assert.That(clearedInstructions.ApprovalGates[0].Message, Is.Empty);
    }

    [Test]
    public void ReviewDelta_TitleOnlyChangePreservesConcurrentQuestionAndInstructions()
    {
        var baseline = MakeAnsweredPlan(true);
        var gate = baseline.ApprovalGates[0];
        var current = PlanGateManager.UpdateReviewContract(baseline, gate.GateId,
            "Concurrent instructions", "Does the preview still open?", gate.ProofRequirements);
        var proposed = baseline with { ApprovalGates = [gate with { Title = "Edited title" }] };
        var merged = PlanGateManager.ApplyEditableGateChanges(current, proposed, baseline);
        Assert.Multiple(() =>
        {
            Assert.That(merged.ApprovalGates[0].Title, Is.EqualTo("Edited title"));
            Assert.That(merged.ApprovalGates[0].Message, Is.EqualTo("Concurrent instructions"));
            Assert.That(merged.ApprovalGates[0].Question, Is.EqualTo("Does the preview still open?"));
            Assert.That(PlanHumanReviewChecklist.Build(merged, merged.ApprovalGates).Single().IsChecked, Is.True);
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(merged), Is.True);
        });
        var withoutBaseline = PlanGateManager.ApplyEditableGateChanges(baseline, proposed);
        Assert.That(withoutBaseline.ApprovalGates[0].Title, Is.EqualTo("Edited title"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RevisionDelta_TitlePatchAndTextEditPersist(bool textEdit)
    {
        var plan = MakeAnsweredPlan(true);
        var gate = plan.ApprovalGates[0];
        var operation = textEdit
            ? new PlanRevisionOperation("editApprovalGateText", gate.GateId,
                Path: "/title", OldText: "Preview review", NewText: "Renamed checkpoint")
            : new PlanRevisionOperation("updateApprovalGate", gate.GateId,
                Patch: JsonSerializer.SerializeToElement(new { title = "Renamed checkpoint" }));
        var proposal = new PlanRevisionProposalPayload(plan.PlanId, plan.Revision, "Rename checkpoint",
            null, Operations: [operation]);
        Assert.That(PlanRevisionDeltaApplier.TryPrepare(plan, proposal, out var prepared, out var error),
            Is.True, error);
        var result = PlanRevisionApplier.Apply(plan, prepared!, DateTimeOffset.UtcNow);
        Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
        Assert.Multiple(() =>
        {
            Assert.That(result.UpdatedPlan!.ApprovalGates[0].Title, Is.EqualTo("Renamed checkpoint"));
            Assert.That(result.UpdatedPlan.ApprovalGates[0].Message, Is.Empty);
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(result.UpdatedPlan), Is.True);
        });
    }

    [TestCase(PlanGateStatus.AwaitingApproval)]
    [TestCase(PlanGateStatus.Approved)]
    public void RevisionApplier_TitleOnlyEditPreservesRuntimeAndResponseIdentity(string status)
    {
        var plan = MakeAnsweredPlan(true);
        var gate = plan.ApprovalGates[0] with { Status = status };
        plan = plan with { ApprovalGates = [gate] };
        var group = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        group = group with { ApprovalGates = [group.ApprovalGates![0] with { Title = "Revised title" }] };
        var result = PlanRevisionApplier.Apply(plan, group, plan.Revision, DateTimeOffset.UtcNow);
        Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
        var updated = result.UpdatedPlan!;
        Assert.Multiple(() =>
        {
            Assert.That(updated.ApprovalGates[0].Title, Is.EqualTo("Revised title"));
            Assert.That(updated.ApprovalGates[0].Status, Is.EqualTo(status));
            Assert.That(updated.ApprovalGates[0].HumanReviewSelections, Is.EqualTo(gate.HumanReviewSelections));
            Assert.That(PlanHumanReviewChecklist.Build(updated, updated.ApprovalGates).Single().IsChecked, Is.True);
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(updated), Is.True);
        });
    }

    [TestCase(PlanHumanReviewClarificationAction.Reword, false)]
    [TestCase(PlanHumanReviewClarificationAction.Split, false)]
    [TestCase(PlanHumanReviewClarificationAction.Remove, false)]
    [TestCase(PlanHumanReviewClarificationAction.Split, true)]
    public void RevisionApplier_TitleOnlyEditPreservesActiveClarifications(string action, bool editOtherGate)
    {
        var plan = MakeAnsweredPlan(true);
        var gate = plan.ApprovalGates[0];
        gate = gate with
        {
            HumanReviewDispositions =
            [
                new PlanHumanReviewRequirementDisposition(
                    "preview-check", ["preview-check"], "Does the preview open?", action,
                    "Clarify the preview", DateTimeOffset.UtcNow, "reviewer", plan.Revision,
                    PlanHumanReviewChecklist.UncommittedCandidate,
                    ReplacementText: "Does the correct preview open?",
                    ReplacementItems: ["Does the preview open?", "Is it the correct preview?"]),
            ],
        };
        plan = plan with { ApprovalGates = [gate] };
        var before = PlanHumanReviewChecklist.Build(plan, [gate]);
        gate = gate with
        {
            HumanReviewSelections = before.Select(item =>
                new PlanHumanReviewSelection(item.ItemId, true, item.CandidateCommit,
                    DateTimeOffset.UtcNow, item.ReviewTarget, PlanHumanReviewAnswer.Yes, "Clarified answer")).ToArray(),
        };
        plan = plan with { ApprovalGates = [gate] };
        if (editOtherGate)
            plan = PlanStoreUpdater.RefreshDefinitionRevision(plan with
            {
                ApprovalGates = [gate, gate with
                {
                    GateId = "CHECK-20261202-GATE-002",
                    HumanReviewSelections = null,
                    HumanReviewDispositions = null,
                }],
            }, plan);
        var group = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        var editedGateId = plan.ApprovalGates[editOtherGate ? 1 : 0].GateId;
        group = group with
        {
            ApprovalGates = group.ApprovalGates!.Select(candidate => candidate.GateId == editedGateId
                ? candidate with { Title = "Renamed title" }
                : candidate).ToArray(),
        };
        var result = PlanRevisionApplier.Apply(plan, group, plan.Revision, DateTimeOffset.UtcNow);
        Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
        var updated = result.UpdatedPlan!;
        var after = PlanHumanReviewChecklist.Build(updated, [updated.ApprovalGates[0]]);
        Assert.Multiple(() =>
        {
            Assert.That(after.Select(item => (item.ItemId, item.Text)),
                Is.EqualTo(before.Select(item => (item.ItemId, item.Text))));
            Assert.That(after.All(item => item.IsChecked && item.Note == "Clarified answer"), Is.True);
            Assert.That(updated.ApprovalGates[0].HumanReviewDispositions![0].PlanRevision,
                Is.EqualTo(updated.Revision));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LegacyTrailingInstructions_PreserveSuffixedResponseAndClarificationIdentity(bool clarified)
    {
        var plan = MakeAnsweredPlan(true);
        var gate = plan.ApprovalGates[0];
        gate = gate with
        {
            ProofRequirements = [gate.ProofRequirements![0] with
            {
                Question = "Does the preview open? Open the preview window.",
            }],
            HumanReviewSelections = null,
        };
        var oldItemId = clarified ? "preview-check#1::clarified#1" : "preview-check#1";
        gate = gate with
        {
            HumanReviewSelections =
            [
                new PlanHumanReviewSelection(oldItemId, true,
                    PlanHumanReviewChecklist.ResolveCandidateCommit(plan, gate), DateTimeOffset.UtcNow,
                    PlanHumanReviewChecklist.ResolveReviewTarget(plan, gate), PlanHumanReviewAnswer.Yes, "Old answer"),
            ],
            HumanReviewDispositions = clarified
                ? [new PlanHumanReviewRequirementDisposition(
                    "preview-check#1", ["preview-check#1"], "Does the preview open?",
                    PlanHumanReviewClarificationAction.Split, "Clarify", DateTimeOffset.UtcNow,
                    "reviewer", plan.Revision, PlanHumanReviewChecklist.UncommittedCandidate,
                    ReplacementItems: ["Does the correct preview open?"])]
                : null,
        };
        plan = plan with { ApprovalGates = [gate] };
        var restored = JsonSerializer.Deserialize<Plan>(JsonSerializer.Serialize(plan))!;
        var item = PlanHumanReviewChecklist.Build(restored, restored.ApprovalGates).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.ItemId, Is.EqualTo(oldItemId));
            Assert.That(item.IsChecked, Is.True);
            Assert.That(item.Note, Is.EqualTo("Old answer"));
        });
        var edited = PlanGateManager.UpdateReviewContract(restored, gate.GateId, gate.Message,
            gate.Question!, gate.ProofRequirements, title: "New title");
        var editedItem = PlanHumanReviewChecklist.Build(edited, edited.ApprovalGates).Single();
        Assert.That(editedItem.ItemId, Is.EqualTo(oldItemId));
        Assert.That(editedItem.IsChecked, Is.True);
    }

    [TestCase(PlanHumanReviewClarificationAction.Reword)]
    [TestCase(PlanHumanReviewClarificationAction.Split)]
    [TestCase(PlanHumanReviewClarificationAction.Remove)]
    public void TitleEdit_PreservesUnansweredLegacyClarifications(string action)
    {
        var plan = MakeAnsweredPlan(true);
        var gate = plan.ApprovalGates[0] with
        {
            ProofRequirements = [plan.ApprovalGates[0].ProofRequirements![0] with
            {
                Question = "Does the preview open? Open the preview window.",
            }],
            HumanReviewSelections = null,
            HumanReviewDispositions =
            [
                new PlanHumanReviewRequirementDisposition(
                    "preview-check#1", ["preview-check#1"], "Does the preview open?",
                    action, "Clarify", DateTimeOffset.UtcNow,
                    "reviewer", plan.Revision, PlanHumanReviewChecklist.UncommittedCandidate,
                    ReplacementText: "Does the correct preview open?",
                    ReplacementItems: ["Does the preview open?", "Is it the correct preview?"]),
            ],
        };
        plan = plan with { ApprovalGates = [gate] };
        var before = PlanHumanReviewChecklist.Build(plan, [gate]);
        var edited = PlanGateManager.UpdateReviewContract(plan, gate.GateId, gate.Message,
            gate.Question!, gate.ProofRequirements, title: "New title");
        var after = PlanHumanReviewChecklist.Build(edited, edited.ApprovalGates);
        Assert.Multiple(() =>
        {
            Assert.That(edited.ApprovalGates[0].HumanReviewDispositions![0].PlanRevision,
                Is.EqualTo(edited.Revision));
            Assert.That(after.Select(item => (item.ItemId, item.Text)),
                Is.EqualTo(before.Select(item => (item.ItemId, item.Text))));
            Assert.That(after.All(item => item.IsUnanswered), Is.True);
        });
    }

    private static Plan MakeAnsweredPlan(bool individualCheck)
    {
        var group = MakeGroup();
        if (individualCheck)
            group = group with
            {
                ApprovalGates = [group.ApprovalGates![0] with
                {
                    ProofRequirements =
                    [
                        HumanCheckpointEditor.BuildRequirement("preview-check", "Does the preview open?", null),
                    ],
                }],
            };
        var plan = ToPlan(group) with { LifecycleStatus = PlanLifecycleStatus.Approved };
        var gate = plan.ApprovalGates[0] with { Status = PlanGateStatus.AwaitingApproval };
        plan = plan with { ApprovalGates = [gate] };
        var item = PlanHumanReviewChecklist.Build(plan, [gate]).Single();
        return plan with
        {
            ApprovalGates = [gate with
            {
                HumanReviewSelections =
                [
                    new PlanHumanReviewSelection(item.ItemId, true, item.CandidateCommit,
                        DateTimeOffset.UtcNow, item.ReviewTarget, PlanHumanReviewAnswer.Yes, "Keep this answer"),
                ],
            }],
        };
    }

    private static Plan ToPlan(DecomposedTaskGroup group) =>
        PendingDecomposePlanAdapter.ToPlan(
            new PendingDecomposePlan(PendingDecomposePlanStore.ComputeRevision(group), group, DateTimeOffset.UtcNow),
            DateTimeOffset.UtcNow);

    private static DecomposedTaskGroup MakeGroup() => new(
        "CHECK-20261202", "Checkpoint tests", "feature/checkpoints", "Exercise checkpoint authoring.",
        [
            new DecomposedSubTask("CHECK-20261202-001", "Implement the preview.", [], "high", "Implement preview"),
            new DecomposedSubTask("CHECK-20261202-002", "Complete the feature.", ["CHECK-20261202-001"], "mid", "Finish"),
        ],
        ApprovalGates:
        [
            new DecomposedGate("CHECK-20261202-GATE-001", "", ["CHECK-20261202-001"], ["CHECK-20261202-002"],
                Question: "Does the preview open?", Title: "Preview review"),
        ]);
}
