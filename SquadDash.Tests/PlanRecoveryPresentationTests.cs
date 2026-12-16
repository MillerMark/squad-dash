namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRecoveryPresentationTests
{
    [Test]
    public void RecoveryActionLabels_DistinguishDirectExecutionFromEditableGuidance()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                PlanRecoveryActionLabels.ContinueWork("Step 10"),
                Is.EqualTo("Continue Work on Step 10"));
            Assert.That(
                PlanRecoveryActionLabels.Guide("Step 10"),
                Is.EqualTo("✎ Guide Step 10…"));
        });
    }

    [Test]
    public void AssessmentCard_PartialWorkRecommendsContinuingOnlyRemainingWork()
    {
        var assessment = new PlanRecoveryDecisionEvidence(
            "The service migration is present, but registration is missing.",
            [],
            DateTimeOffset.UtcNow,
            Classification: PlanRecoveryClassification.Partial,
            RemainingWork: ["Register the service."]);

        var presentation = PlanRecoveryAssessmentCardPresentationBuilder.Build(
            assessment,
            "Step 5");

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Finding, Does.Contain("partial work"));
            Assert.That(presentation.Recommendation, Does.Contain("continue working"));
        });
    }

    [Test]
    public void AssessmentCard_VerifiedNoOpExplainsAlreadySatisfiedResult()
    {
        var assessment = new PlanRecoveryDecisionEvidence(
            "The production route already forwards the configured value.",
            [],
            DateTimeOffset.UtcNow,
            PlanRecoveryClassification.Complete,
            CompletionKind: DecomposeStepCompletionKind.VerifiedNoOp,
            EvaluatedCommit: "abcdef1",
            NoOpEvidence:
            [
                new PlanTaskNoOpEvidence("Forward max reasoning", "The existing route forwards it.", ["src/App.cs"]),
            ]);

        var presentation = PlanRecoveryAssessmentCardPresentationBuilder.Build(assessment, "Step 3");

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Finding, Does.Contain("already satisfied at the inspected snapshot"));
            Assert.That(presentation.Recommendation, Does.Contain("review the no-op evidence"));
        });
    }

    [Test]
    public void AssessedHumanReview_SuppressesDuplicatedGenericReason()
    {
        var assessment = new PlanRecoveryDecisionEvidence(
            "The evidence needs human review.",
            [new PlanEvidenceCommit("abcdef12", PlanRecoveryCommitRelation.Unknown, "Attribution is uncertain.")],
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(PlanRecoveryPresentationBuilder.ShouldShowGenericReason(assessment), Is.False);
            Assert.That(PlanRecoveryPresentationBuilder.AssessmentStoppedMessage,
                Is.EqualTo("Assessment finished — plan still stopped."));
        });
    }

    [Test]
    public void OrdinaryInterruption_KeepsGenericReason()
    {
        Assert.That(PlanRecoveryPresentationBuilder.ShouldShowGenericReason(null), Is.True);
    }

    [TestCase("5", "Task title", "Step 5")]
    [TestCase(" 5 ", "Task title", "Step 5")]
    [TestCase("5A", "Task title", "Step 5A")]
    [TestCase("15 Repair 1", "Task title", "Step 15 Repair 1")]
    [TestCase("Step 5", "Task title", "Step 5")]
    [TestCase(null, "Add profile grid", "Add profile grid")]
    public void FormatStepLabel_AddsStepPrefixToNumericLeadingLabels(
        string? displayLabel,
        string fallbackTitle,
        string expected)
    {
        Assert.That(
            PlanRecoveryPresentationBuilder.FormatStepLabel(displayLabel, fallbackTitle),
            Is.EqualTo(expected));
    }

    [Test]
    public void FormatStepLabel_MissingDisplayLabelAndFallback_UsesSafeGenericLabel()
    {
        Assert.That(
            PlanRecoveryPresentationBuilder.FormatStepLabel(null, null),
            Is.EqualTo("Step"));
    }

    [Test]
    public void ResolveTaskEvidence_UsesRecoveryCommitsForActiveIncompleteStep()
    {
        var task = new PlanTask(
            "PLAN-001", "Active step", "Work", [], "high", PlanTaskStatus.Executing,
            DisplayStepLabel: "5");
        var commits = new[]
        {
            new PlanEvidenceCommit("commit-1", PlanRecoveryCommitRelation.Task, "Feature work."),
            new PlanEvidenceCommit("commit-2", PlanRecoveryCommitRelation.Unknown, "Attribution uncertain."),
        };
        var plan = TestPlan(null) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                RecoveryAssessment = new PlanRecoveryDecisionEvidence(
                    "Needs review.", commits, DateTimeOffset.UtcNow),
            },
        };

        var resolved = PlanRecoveryPresentationBuilder.ResolveTaskEvidence(plan, task);

        Assert.Multiple(() =>
        {
            Assert.That(task.Commit, Is.Null, "The active step must remain incomplete.");
            Assert.That(resolved.Select(commit => commit.Commit),
                Is.EqualTo(new[] { "commit-1", "commit-2" }));
        });
    }

    [Test]
    public void BuildStatusMessage_WithCommitEvidence_LeadsWithCommittedWorkState()
    {
        Assert.That(
            PlanRecoveryPresentationBuilder.BuildStatusMessage(hasCommittedWork: true),
            Is.EqualTo("Plan execution stopped unexpectedly after producing committed work. Recovery is available."));
    }

    [Test]
    public void SummarizeReason_MissingVerificationEnvelope_ProducesConcisePrimaryReason()
    {
        var reason =
            "Independent verification requires human review. Verification summary: Independent verification could not produce a trustworthy structured verdict after one envelope repair. " +
            "Missing or overstated work: - Missing verification result. Test assessment: Test adequacy could not be independently classified.";

        Assert.That(
            PlanRecoveryPresentationBuilder.SummarizeReason(reason),
            Is.EqualTo(PlanAutomatedReviewInterruptionPolicy.AttentionSummary));
    }

    [Test]
    public void SummarizeReason_LegacyAdditionalGenericWorker_ExplainsCorrectedPolicy()
    {
        var summary = PlanRecoveryPresentationBuilder.SummarizeReason(
            "Task PLAN-001 launched more than one generic primary worker.");

        Assert.Multiple(() =>
        {
            Assert.That(summary, Does.Contain("earlier SquadDash build"));
            Assert.That(summary, Does.Contain("preserved"));
            Assert.That(summary, Does.Contain("advisory rather than fatal"));
        });
    }

    [Test]
    public void BuildCompactTestSummary_OmitsCommandLine()
    {
        var verification = new DecomposeStepVerification(
            "passed",
            "dotnet test SquadDash.Tests --filter FullyQualifiedName~SimulationSessionManager",
            "11 tests passed");

        Assert.That(
            PlanRecoveryPresentationBuilder.BuildCompactTestSummary(verification),
            Is.EqualTo("Focused tests: 11 tests passed."));
    }

    [Test]
    public void BuildHumanReviewCard_PresentsQuestionAndStructuredAiAnalysis()
    {
        var report = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.HumanReviewRequired,
            "All code-verifiable claims are supported by the diff and current file state. " +
            "The build passes with 0 errors.",
            [],
            ["Runtime rendering still needs human observation."],
            "The build passes with 0 errors. AppendModelAttributionLine was removed.",
            [],
            "commit-1",
            DateTimeOffset.UtcNow);
        var task = new PlanTask(
            "PLAN-007",
            "Show model profile in completion footer",
            "Show the selected profile.",
            [],
            "high",
            PlanTaskStatus.HumanReviewRequired,
            VerificationHistory: [report],
            DisplayStepLabel: "7");
        var gate = new PlanApprovalGate(
            "GATE-007",
            "Confirm the completion footer.",
            [task.TaskId],
            [],
            PlanGateStatus.AwaitingApproval,
            Question: "Does the completed footer identify the selected model profile?");
        var plan = TestPlan(null) with
        {
            Tasks = [task],
            ApprovalGates = [gate],
        };

        var presentation = PlanRecoveryPresentationBuilder.BuildHumanReviewCard(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(presentation, Is.Not.Null);
            Assert.That(presentation!.Title, Is.EqualTo("Review Required"));
            Assert.That(presentation.Question,
                Is.EqualTo("Does the completed footer identify the selected model profile?"));
            Assert.That(presentation.AnalysisBullets.Select(item => item.Text), Does.Contain(
                "All code-verifiable claims are supported by the diff and current file state."));
            Assert.That(presentation.AnalysisBullets.Select(item => item.Text), Does.Contain(
                "Runtime rendering still needs human observation."));
            Assert.That(presentation.AnalysisBullets.Select(item => item.Text), Does.Contain(
                "AppendModelAttributionLine was removed."));
            Assert.That(presentation.AnalysisBullets.Count(bullet =>
                bullet.Text.StartsWith("The build passes", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(presentation.AnalysisBullets.Single(item =>
                item.Text == "AppendModelAttributionLine was removed.").Severity,
                Is.EqualTo(PlanHumanReviewAnalysisSeverity.Warning));
        });
    }

    [Test]
    public void BuildHumanReviewCard_ReworkRequiredShowsDeterministicProgressAndOnlyRemainingIssues()
    {
        var findings = new[]
        {
            new PlanTaskVerificationFinding("Runtime assessment is centralized.", "supported", "Verified."),
            new PlanTaskVerificationFinding("Stale loop cleanup is preserved.", "supported", "Verified."),
            new PlanTaskVerificationFinding("Upgrade revocation is safe.", "supported", "Verified."),
            new PlanTaskVerificationFinding("Document revision captures identity at submission.", "overstated", "Capture is delayed."),
            new PlanTaskVerificationFinding("Reviewer identity is retained.", "missing", "Identity was not persisted."),
        };
        var previousReport = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.ReworkRequired,
            "Four issues remained.",
            [
                new PlanTaskVerificationFinding("Issue A", "missing", "Missing."),
                new PlanTaskVerificationFinding("Issue B", "missing", "Missing."),
                new PlanTaskVerificationFinding("Issue C", "overstated", "Overstated."),
                new PlanTaskVerificationFinding("Issue D", "missing", "Missing."),
            ],
            ["Issue A", "Issue B", "Issue C", "Issue D"],
            "Four issues remained.",
            ["Correct the four issues."],
            "commit-1",
            DateTimeOffset.UtcNow.AddMinutes(-1));
        var report = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.ReworkRequired,
            "A long summary that belongs in technical details.",
            findings,
            ["Document revision can bind to a replacement runtime.", "Reviewer identity is not retained."],
            "A long test assessment that belongs in technical details.",
            ["Capture the runtime binding before Task.Run and add regression coverage."],
            "commit-2",
            DateTimeOffset.UtcNow,
            AutomaticCorrectionsUsed: 2,
            AutomaticCorrectionLimit: 2);
        var task = new PlanTask(
            "PLAN-002",
            "Centralize runtime decisions",
            "Bind every runtime consumer.",
            [],
            "high",
            PlanTaskStatus.HumanReviewRequired,
            AgentAssignments: [new PlanAgentAssignment("arjun-sen", "primary")],
            VerificationHistory:
            [
                previousReport with { CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-3) },
                previousReport with { CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-2) },
                previousReport,
                report,
            ],
            DisplayStepLabel: "2");
        var plan = TestPlan(null) with { Tasks = [task] };

        var presentation = PlanRecoveryPresentationBuilder.BuildHumanReviewCard(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(presentation, Is.Not.Null);
            Assert.That(presentation!.Situation,
                Is.EqualTo("Arjun Sen reported Step 2 complete. Independent review found 2 remaining issues " +
                           "(previous review found 4). SquadDash used all available automatic corrections " +
                           "for this step attempt (2), so the plan paused before trying another correction."));
            Assert.That(presentation.Impact,
                Is.EqualTo("3 of 5 reviewed claims passed; 2 still need work."));
            Assert.That(presentation.AnalysisBullets.Select(item => item.Text),
                Is.EqualTo(new[]
                {
                    "Document revision can bind to a replacement runtime.",
                    "Reviewer identity is not retained.",
                }));
            Assert.That(presentation.Recommendation,
                Is.EqualTo("Continue working on Step 2 to address the remaining issues. " +
                           "Full findings and repair instructions are under Technical details."));
            Assert.That(presentation.AnalysisBullets.Select(item => item.Text),
                Does.Not.Contain(report.Summary).And.Not.Contain(report.TestAssessment));
        });
    }

    [Test]
    public void BuildHumanReviewCard_LegacyReviewDoesNotInventExactCorrectionCount()
    {
        var report = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.ReworkRequired,
            "One issue remains.",
            [new PlanTaskVerificationFinding("Production wiring exists.", "missing", "No call site.")],
            ["Production wiring is missing."],
            "Tests cover only the helper.",
            ["Wire the production consumer."],
            "commit-1",
            DateTimeOffset.UtcNow);
        var task = new PlanTask(
            "PLAN-002", "Centralize runtime decisions", "Bind every runtime consumer.", [], "high",
            PlanTaskStatus.HumanReviewRequired,
            VerificationHistory: [report],
            DisplayStepLabel: "2");

        var summary = PlanReviewSummaryPresentationBuilder.Build(task, report, "Step 2");

        Assert.Multiple(() =>
        {
            Assert.That(summary.Situation,
                Does.Contain("reached its automatic correction limit"));
            Assert.That(summary.Situation, Does.Not.Contain("(2)"));
            Assert.That(summary.Situation, Does.Not.Contain("all 2"));
        });
    }

    [Test]
    public void ExhaustedAutomatedReview_OffersAcceptanceCorrectionAndPlanRevision()
    {
        var report = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.ReworkRequired,
            "One residual issue remains.",
            [new PlanTaskVerificationFinding("Direct mutation is denied", "overstated", "One literal form remains.")],
            ["One literal form remains."],
            "Focused tests otherwise pass.",
            ["Handle the remaining literal form."],
            "2222222",
            DateTimeOffset.UtcNow,
            AutomaticCorrectionsUsed: 2,
            AutomaticCorrectionLimit: 2,
            AutomaticCorrectionScheduled: false);
        var task = new PlanTask(
            "PLAN-001",
            "Protect files",
            "Keep ordinary coding available.",
            [],
            "high",
            PlanTaskStatus.HumanReviewRequired,
            VerificationHistory: [report with { CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-1) }, report],
            DisplayStepLabel: "6",
            Commits:
            [
                new PlanEvidenceCommit("1111111", PlanRecoveryCommitRelation.Task, "Initial implementation"),
                new PlanEvidenceCommit("2222222", PlanRecoveryCommitRelation.Task, "Correction"),
            ]);
        var evidence = new PlanTaskCommitEvidence(
            task.TaskId,
            "attempt-1",
            "0000000",
            "2222222",
            "Implemented targeted protection.",
            new DecomposeStepVerification("passed", "dotnet test", "green"),
            ChangedFiles: ["Squad.SDK/squadService.ts"]);
        var plan = TestPlan(evidence) with { Tasks = [task] };

        var presentation = PlanRecoveryActionSetBuilder.Build(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.DecisionPrompt, Does.Contain("2 verification rounds"));
            Assert.That(presentation.DecisionPrompt, Does.Contain("2/2"));
            Assert.That(presentation.DecisionPrompt, Does.Contain("Preserved task commits: 2"));
            Assert.That(presentation.Actions.Select(action => action.Label), Is.EqualTo(new[]
            {
                "Accept Current Work",
                "✎ Try Another Correction…",
                "✎ Revise the Plan…",
            }));
            Assert.That(presentation.IsExhaustedReviewDecision, Is.True);
            Assert.That(presentation.Actions.Single(action => action.Label == "✎ Try Another Correction…").Hint,
                Does.Contain("usage or cost"));
        });
    }

    [Test]
    public void HumanReviewGatePolicy_CombinesSingleDirectHumanProofGate()
    {
        var reviewed = new PlanTask(
            "PLAN-007", "Review me", "Work", [], "high",
            PlanTaskStatus.HumanReviewRequired);
        var downstream = new PlanTask(
            "PLAN-008", "Continue", "Next", [reviewed.TaskId], "high",
            PlanTaskStatus.Pending);
        var gate = new PlanApprovalGate(
            "GATE-007",
            "Observe the completed behavior.",
            [reviewed.TaskId],
            [downstream.TaskId],
            PlanGateStatus.Pending,
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "proof-007", "live-ui-observation", "Observe the footer."),
            ],
            Question: "Does the footer show the alias?");
        var plan = TestPlan(null) with
        {
            Tasks = [reviewed, downstream],
            ApprovalGates = [gate],
        };

        Assert.That(
            PlanHumanReviewGatePolicy.FindCombinableGates(plan, reviewed.TaskId),
            Is.EqualTo(new[] { gate }));
    }

    [Test]
    public void HumanReviewWorkflow_MultipleSiblingGatesAreOneCompleteCurrentPhase()
    {
        var reviewed = ReviewTask();
        var downstream = new PlanTask(
            "PLAN-008", "Continue", "Next", [reviewed.TaskId], "high",
            PlanTaskStatus.Pending);
        var observeGate = ReviewGate(
            "GATE-OBSERVE", reviewed.TaskId, downstream.TaskId,
            "observe-motion", "Did the servo visibly respond?");
        var authorizeGate = ReviewGate(
            "GATE-AUTHORIZE", reviewed.TaskId, downstream.TaskId,
            "authorize-motion", "Are the commissioning safety conditions satisfied?");
        var plan = TestPlan(null) with
        {
            Tasks = [reviewed, downstream],
            ApprovalGates = [observeGate, authorizeGate],
        };

        var workflow = PlanHumanReviewWorkflowResolver.Resolve(plan, reviewed.TaskId);
        var attention = PlanReviewAttentionPresentationResolver.Resolve(plan, reviewed.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(workflow, Is.Not.Null);
            Assert.That(workflow!.CurrentGates.Select(gate => gate.GateId),
                Is.EqualTo(new[] { observeGate.GateId, authorizeGate.GateId }));
            Assert.That(workflow.Checklist, Has.Count.EqualTo(2));
            Assert.That(workflow.IsFinalPhase, Is.True);
            Assert.That(workflow.HasActionableInstructions, Is.True);
            Assert.That(PlanHumanReviewGatePolicy.FindCombinableGates(plan, reviewed.TaskId),
                Has.Count.EqualTo(2));
            Assert.That(attention, Is.Not.Null);
            Assert.That(attention!.Gates, Has.Count.EqualTo(2));
            Assert.That(attention.Checklist, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void HumanReviewWorkflow_DependsOnGateIdsCreatesOrderedPhases()
    {
        var reviewed = ReviewTask();
        var downstream = new PlanTask(
            "PLAN-008", "Continue", "Next", [reviewed.TaskId], "high",
            PlanTaskStatus.Pending);
        var authorizeGate = ReviewGate(
            "GATE-AUTHORIZE", reviewed.TaskId, downstream.TaskId,
            "authorize-motion", "Are the commissioning safety conditions satisfied?");
        var observeGate = ReviewGate(
            "GATE-OBSERVE", reviewed.TaskId, downstream.TaskId,
            "observe-motion", "Did the servo visibly respond?") with
        {
            DependsOnGateIds = [authorizeGate.GateId],
        };
        var plan = TestPlan(null) with
        {
            Tasks = [reviewed, downstream],
            ApprovalGates = [authorizeGate, observeGate],
        };

        var first = PlanHumanReviewWorkflowResolver.Resolve(plan, reviewed.TaskId);
        var afterAuthorization = plan with
        {
            ApprovalGates =
            [
                authorizeGate with { Status = PlanGateStatus.Approved },
                observeGate,
            ],
        };
        var second = PlanHumanReviewWorkflowResolver.Resolve(afterAuthorization, reviewed.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(first!.CurrentGates.Single().GateId, Is.EqualTo(authorizeGate.GateId));
            Assert.That(first.PhaseNumber, Is.EqualTo(1));
            Assert.That(first.TotalPhases, Is.EqualTo(2));
            Assert.That(first.IsFinalPhase, Is.False);
            Assert.That(PlanReviewAttentionPresentationResolver.Resolve(plan, reviewed.TaskId), Is.Null,
                "The first checkpoint must not complete the reviewed task while a later phase remains.");
            Assert.That(second!.CurrentGates.Single().GateId, Is.EqualTo(observeGate.GateId));
            Assert.That(second.PhaseNumber, Is.EqualTo(2));
            Assert.That(second.IsFinalPhase, Is.True);
            Assert.That(PlanReviewAttentionPresentationResolver.Resolve(
                afterAuthorization, reviewed.TaskId), Is.Not.Null);
        });
    }

    [Test]
    public void HumanReviewWorkflow_MissingProcedureOffersRepairInsteadOfAcceptance()
    {
        var reviewed = ReviewTask();
        var gate = ReviewGate(
            "GATE-REPAIR", reviewed.TaskId, "PLAN-008",
            "missing-procedure", "Can you confirm the result?") with
        {
            ProofRequirements =
            [
                new PlanTaskProofRequirement(
                    "missing-procedure",
                    "human-observation",
                    "Confirm the result.",
                    Question: "Can you confirm the result?",
                    AccessMode: HumanVerificationAccessMode.Recipe),
            ],
        };
        var plan = TestPlan(null) with
        {
            Tasks =
            [
                reviewed,
                new PlanTask("PLAN-008", "Continue", "Next", [reviewed.TaskId], "high", PlanTaskStatus.Pending),
            ],
            ApprovalGates = [gate],
        };

        var workflow = PlanHumanReviewWorkflowResolver.Resolve(plan, reviewed.TaskId);
        var actions = PlanRecoveryActionSetBuilder.Build(plan, reviewed.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(workflow!.HasActionableInstructions, Is.False);
            Assert.That(actions.Actions.Select(action => action.Kind),
                Does.Contain(PlanRecoverySurfaceActionKind.RepairReviewInstructions));
            Assert.That(actions.Actions.Select(action => action.Kind),
                Does.Not.Contain(PlanRecoverySurfaceActionKind.AcceptStep));
        });
    }

    [Test]
    public void HumanReviewGatePolicy_DoesNotCombineAutomatedOrAmbiguousGate()
    {
        var reviewed = new PlanTask(
            "PLAN-007", "Review me", "Work", [], "high",
            PlanTaskStatus.HumanReviewRequired);
        var automatedGate = new PlanApprovalGate(
            "GATE-007",
            "Automated proof.",
            [reviewed.TaskId],
            [],
            PlanGateStatus.Pending,
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "proof-007", "build", "Build the project."),
            ]);
        var plan = TestPlan(null) with
        {
            Tasks = [reviewed],
            ApprovalGates = [automatedGate],
        };

        Assert.That(
            PlanHumanReviewGatePolicy.FindCombinableGates(plan, reviewed.TaskId),
            Is.Empty);
    }

    [Test]
    public void HumanReviewGatePolicy_DoesNotAbsorbExplicitReworkState()
    {
        var reworking = new PlanTask(
            "PLAN-007", "Needs changes", "Work", [], "high",
            PlanTaskStatus.Reworking);
        var gate = new PlanApprovalGate(
            "GATE-007",
            "Observe the completed behavior.",
            [reworking.TaskId],
            [],
            PlanGateStatus.Pending,
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "proof-007", "live-ui-observation", "Observe the footer."),
            ]);
        var plan = TestPlan(null) with
        {
            Tasks = [reworking],
            ApprovalGates = [gate],
        };

        Assert.That(
            PlanHumanReviewGatePolicy.FindCombinableGates(plan, reworking.TaskId),
            Is.Empty);
    }

    [Test]
    public void RecoveryAction_WithHostRecordedRepairCandidatePrefixesDisplayLabelWithStep()
    {
        const string commit = "abcdef1234567890";
        var evidence = new PlanTaskCommitEvidence(
            "PLAN-007",
            "attempt-1",
            "baseline",
            commit,
            "Implemented the task.",
            new DecomposeStepVerification("passed", "dotnet test", "12 tests passed"));
        var task = new PlanTask(
            "PLAN-007", "Review me", "Work", [], "high",
            PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff(
                commit, "Implemented the task.", ["Feature.cs"], evidence.Verification,
                DateTimeOffset.UtcNow),
            DisplayStepLabel: "15 Repair 1");
        var plan = TestPlan(evidence) with { Tasks = [task] };

        var action = PlanRecoveryActionPresentationBuilder.Build(plan, task.TaskId, currentHead: commit);

        Assert.Multiple(() =>
        {
            Assert.That(action.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.AcceptStep));
            Assert.That(action.Label, Is.EqualTo("Step 15 Repair 1 Is Complete"));
            Assert.That(action.ProtocolAction, Is.EqualTo("accept-step-complete"));
            Assert.That(action.Hint, Does.Contain("No additional AI assessment"));
        });
    }

    [Test]
    public void RecoveryAction_DefinitiveReworkAtExhaustionOffersExplicitProductDecision()
    {
        const string baseline = "300baebabd377af8f47d10fa02c35512323b53ca";
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        var verification = new DecomposeStepVerification("passed", "dotnet test", "Tests passed.");
        var report = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.ReworkRequired,
            "Production wiring is missing.",
            [new PlanTaskVerificationFinding(
                "Production wiring exists", "missing", "No production call site.", "production-wiring")],
            ["Production wiring is missing."],
            "Tests cover only the helper.",
            ["Wire the production consumer."],
            commit,
            DateTimeOffset.UtcNow,
            AutomaticCorrectionsUsed: 2,
            AutomaticCorrectionLimit: 2);
        var task = new PlanTask(
            "PLAN-002", "Centralize runtime decisions", "Bind every runtime consumer.", [], "high",
            PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff(
                commit, "Implemented the task.", ["Feature.cs"], verification,
                DateTimeOffset.UtcNow, BaselineCommit: baseline),
            VerificationHistory: [report],
            DisplayStepLabel: "2");
        var evidence = new PlanTaskCommitEvidence(
            task.TaskId, "attempt-1", baseline, commit, "Implemented the task.", verification,
            ChangedFiles: ["Feature.cs"]);
        var plan = TestPlan(evidence) with { Tasks = [task] };

        var primary = PlanRecoveryActionPresentationBuilder.Build(
            plan, task.TaskId, currentHead: commit, isAncestor: (_, _) => true);
        var actions = PlanRecoveryActionSetBuilder.Build(
            plan, task.TaskId, currentHead: commit, isAncestor: (_, _) => true);

        Assert.Multiple(() =>
        {
            Assert.That(primary.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.ContinueWorking));
            Assert.That(primary.Label, Is.EqualTo("Continue Work on Step 2"));
            Assert.That(actions.Actions.Select(action => action.Kind),
                Is.EqualTo(new[]
                {
                    PlanRecoverySurfaceActionKind.AcceptStep,
                    PlanRecoverySurfaceActionKind.ContinueWorking,
                    PlanRecoverySurfaceActionKind.RepairReviewInstructions,
                }));
            Assert.That(actions.Actions.Select(action => action.ProtocolAction),
                Does.Contain("accept-step-complete"));
            Assert.That(actions.IsExhaustedReviewDecision, Is.True);
        });
    }

    [Test]
    public void CardContentReflectsLatestTaskEvidenceAfterRefresh()
    {
        const string latestCommit = "f8f3dd89b9";
        var latestEvidence = new PlanTaskCommitEvidence(
            "PLAN-001",
            "attempt-2",
            "baseline",
            latestCommit,
            "Retry completed with refreshed evidence.",
            new DecomposeStepVerification(
                "passed",
                "dotnet test",
                "98/98 tests passed",
                new DecomposeStepTestResults(98, 98, 0, 0)));
        var plan = TestPlan(latestEvidence) with
        {
            Tasks =
            [
                new PlanTask("PLAN-001", "Footer", "Work", [], "high", PlanTaskStatus.HumanReviewRequired),
            ],
        };

        var recovery = PlanRecoveryPresentationBuilder.Build(plan, "PLAN-001", hasPreservedWork: false);
        var completedWorkReview = CompletedWorkReviewPresentationBuilder.Build(plan, "PLAN-001");

        Assert.Multiple(() =>
        {
            Assert.That(recovery.CommitEvidence, Is.Not.Null);
            Assert.That(recovery.CommitEvidence!.Commit, Is.EqualTo(latestCommit));
            Assert.That(recovery.CommitEvidence.Commit, Is.Not.EqualTo("ddc9136669"));
            Assert.That(recovery.CommitEvidence.Verification!.Summary, Does.Contain("98/98"));
            Assert.That(recovery.CommitEvidence.Verification!.Summary, Does.Not.Contain("93/93"));
            Assert.That(completedWorkReview, Is.Not.Null);
            Assert.That(completedWorkReview!.Commit!.Sha, Is.EqualTo(latestCommit));
            Assert.That(completedWorkReview.Commit.ShortSha, Is.EqualTo("f8f3dd8"));
            Assert.That(completedWorkReview.TestSummary,
                Is.EqualTo("Implementation agent reported 98 tests passed"));
        });
    }

    [Test]
    public void RecoveryAction_WithStaleEvidenceAndAdvancedHead_RequiresUnattributedAcceptance()
    {
        const string recordedCommit = "ddc9136669";
        const string currentHead = "f8f3dd89b9";
        var evidence = new PlanTaskCommitEvidence(
            "PLAN-001",
            "attempt-1",
            "baseline",
            recordedCommit,
            "Older evidence.",
            new DecomposeStepVerification("passed", "dotnet test", "93/93 tests passed"));
        var task = new PlanTask(
            "PLAN-001",
            "Review me",
            "Work",
            [],
            "high",
            PlanTaskStatus.HumanReviewRequired,
            DisplayStepLabel: "1");
        var plan = TestPlan(evidence) with { Tasks = [task] };

        var action = PlanRecoveryActionPresentationBuilder.Build(
            plan,
            task.TaskId,
            currentHead,
            (ancestor, descendant) =>
                string.Equals(ancestor, recordedCommit, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(descendant, currentHead, StringComparison.OrdinalIgnoreCase));

        Assert.Multiple(() =>
        {
            Assert.That(action.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.AcceptUnattributedStep));
            Assert.That(action.Kind, Is.Not.EqualTo(PlanRecoveryPrimaryActionKind.AcceptStep));
            Assert.That(action.Hint, Does.Contain("Newer commits are on this branch"));
            Assert.That(action.Hint, Does.Not.Contain("Refresh the card before accepting"));
        });
    }

    [Test]
    public void RecoveryAction_AmendmentForHumanProofGate_AcceptsTaskWithoutApprovingChecklist()
    {
        const string commit = "abcdef1234567890";
        var evidence = new PlanTaskCommitEvidence(
            "PLAN-AMD-001", "attempt-1", "baseline", commit, "Added fixture.",
            new DecomposeStepVerification("passed", "dotnet test", "12 tests passed"));
        var task = new PlanTask(
            "PLAN-AMD-001", "Add review fixture", "Work", [], "high",
            PlanTaskStatus.Executing,
            AmendmentGateId: "GATE-HUMAN",
            DisplayStepLabel: "5A");
        var gate = new PlanApprovalGate(
            "GATE-HUMAN", "Perform the live checks.", [task.TaskId], [],
            PlanGateStatus.Pending,
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "live-check", "live-ui-observation", "Observe the simulated flow."),
            ]);
        var plan = TestPlan(evidence) with { Tasks = [task], ApprovalGates = [gate] };

        var action = PlanRecoveryActionPresentationBuilder.Build(plan, task.TaskId, currentHead: commit);

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanAmendmentGateAcceptancePolicy.CanCombineWithTaskAcceptance(plan, task),
                Is.False);
            Assert.That(action.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.AcceptStep));
            Assert.That(action.Label, Is.EqualTo("Step 5A Is Complete"));
            Assert.That(action.Hint, Does.Not.Contain("approve its checkpoint"));
        });
    }

    [Test]
    public void RecoveryAction_AmendmentForOrdinaryGate_OffersCombinedApproval()
    {
        var evidence = new PlanTaskCommitEvidence(
            "PLAN-AMD-001", "attempt-1", "baseline", "abcdef1234567890", "Amended.", null);
        var task = new PlanTask(
            "PLAN-AMD-001", "Amendment", "Work", [], "high", PlanTaskStatus.Executing,
            AmendmentGateId: "GATE-PLAIN");
        var gate = new PlanApprovalGate(
            "GATE-PLAIN", "Approve the amendment.", [task.TaskId], [], PlanGateStatus.Pending);
        var plan = TestPlan(evidence) with { Tasks = [task], ApprovalGates = [gate] };

        var action = PlanRecoveryActionPresentationBuilder.Build(plan, task.TaskId, currentHead: evidence.Commit);

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanAmendmentGateAcceptancePolicy.CanCombineWithTaskAcceptance(plan, task),
                Is.True);
            Assert.That(action.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.ApproveAmendment));
            Assert.That(action.Label, Is.EqualTo("Approve Amendment & Continue"));
        });
    }

    [Test]
    public void RecoveryAction_WhenHumanExplicitlyPaused_OmitsRedundantStayPausedSuffix()
    {
        const string commit = "abcdef1234567890";
        var evidence = new PlanTaskCommitEvidence(
            "PLAN-007", "attempt-1", "baseline", commit, "Implemented the task.",
            new DecomposeStepVerification("passed", "dotnet test", "12 tests passed"));
        var task = new PlanTask(
            "PLAN-007", "Review me", "Work", [], "high",
            PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff(
                commit, "Implemented the task.", ["Feature.cs"], evidence.Verification,
                DateTimeOffset.UtcNow),
            DisplayStepLabel: "7");
        var plan = TestPlan(evidence) with { Tasks = [task], IsPaused = true };

        var action = PlanRecoveryActionPresentationBuilder.Build(plan, task.TaskId, currentHead: commit);

        Assert.Multiple(() =>
        {
            Assert.That(action.Label, Is.EqualTo("Step 7 Is Complete"));
            Assert.That(action.Label, Does.Not.Contain("Stay Paused"));
            Assert.That(action.Hint, Does.Contain("keep the plan paused"));
        });
    }

    [Test]
    public void AcceptancePreflight_OnlyUnpausedContinueRequiresCleanWorktree()
    {
        var interrupted = TestPlan(null);

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanRecoveryAcceptancePolicy.RequiresCleanWorktreeBeforeAcceptance(interrupted),
                Is.True,
                "An operational interruption should continue through the normal safety preflight.");
            Assert.That(
                PlanRecoveryAcceptancePolicy.RequiresCleanWorktreeBeforeAcceptance(
                    interrupted with { IsPaused = true }),
                Is.False,
                "An explicit human hold accepts the reviewed commit now and defers safety checks to Resume.");
            Assert.That(
                PlanRecoveryAcceptancePolicy.ShouldAdvanceAfterAcceptance(interrupted),
                Is.True,
                "An operational interruption continues after the human resolves it.");
            Assert.That(
                PlanRecoveryAcceptancePolicy.ShouldAdvanceAfterAcceptance(
                    interrupted with { IsPaused = true }),
                Is.False,
                "An explicit human hold must not start a step or open the next boundary.");
        });
    }

    [Test]
    public void RecoveryAction_WithoutHostRecordedCandidateOffersExplicitHumanCompletion()
    {
        var task = new PlanTask(
            "PLAN-007", "Review me", "Work", [], "high",
            PlanTaskStatus.Failed,
            DisplayStepLabel: "7");
        var plan = TestPlan(null) with { Tasks = [task] };

        var action = PlanRecoveryActionPresentationBuilder.Build(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(action.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.AcceptUnattributedStep));
            Assert.That(action.Label, Is.EqualTo("Step 7 Is Complete"));
            Assert.That(action.ProtocolAction, Is.EqualTo("accept-step-complete"));
            Assert.That(action.Hint, Does.Contain("reviewing the repository changes"));
            Assert.That(action.Hint, Does.Contain("attribution remains marked as uncertain"));
        });
    }

    [Test]
    public void RecoveryAction_WithSavedVerificationCandidateNamesDirectVerification()
    {
        var task = new PlanTask(
            "PLAN-001", "Verify me", "Work", [], "high",
            PlanTaskStatus.Verifying,
            Handoff: new PlanTaskHandoff(
                "abcdef1",
                "Implemented the task.",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet build", "Build passed."),
                DateTimeOffset.UtcNow),
            DisplayStepLabel: "1");
        var plan = TestPlan(null) with { Tasks = [task] };

        var action = PlanRecoveryActionPresentationBuilder.Build(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(action.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.ResumeVerification));
            Assert.That(action.Label, Is.EqualTo("Resume Verification for Step 1"));
            Assert.That(action.ProtocolAction, Is.EqualTo("resume-verification"));
            Assert.That(action.Hint, Does.Contain("directly to independent verification"));
            Assert.That(action.Hint, Does.Contain("will not be repeated"));
        });
    }

    [Test]
    public void RecoveryAction_VerificationInProgressTakesPrecedenceOverExactWorkerCommit()
    {
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        const string baseline = "300baebabd377af8f47d10fa02c35512323b53ca";
        var verification = new DecomposeStepVerification(
            "passed", "dotnet test", "Tests passed.");
        var task = new PlanTask(
            "PLAN-001", "Verify me", "Work", [], "high",
            PlanTaskStatus.Verifying,
            Handoff: new PlanTaskHandoff(
                commit,
                "Implemented the task.",
                ["Feature.cs"],
                verification,
                DateTimeOffset.UtcNow,
                BaselineCommit: baseline),
            DisplayStepLabel: "4");
        var evidence = new PlanTaskCommitEvidence(
            task.TaskId,
            "attempt-1",
            baseline,
            commit,
            "Implemented the task.",
            verification,
            ChangedFiles: ["Feature.cs"]);
        var plan = TestPlan(evidence) with { Tasks = [task] };

        var action = PlanRecoveryActionPresentationBuilder.Build(
            plan,
            task.TaskId,
            currentHead: commit,
            isAncestor: (_, _) => true);
        var actionSet = PlanRecoveryActionSetBuilder.Build(
            plan,
            task.TaskId,
            currentHead: commit,
            isAncestor: (_, _) => true);

        Assert.Multiple(() =>
        {
            Assert.That(action.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.ResumeVerification));
            Assert.That(action.Label, Is.EqualTo("Resume Verification for Step 4"));
            Assert.That(actionSet.Actions.Select(candidate => (candidate.Kind, candidate.Label)),
                Is.EqualTo(new[]
                {
                    (PlanRecoverySurfaceActionKind.ResumeVerification, "Resume Verification for Step 4"),
                }));
            Assert.That(actionSet.Actions,
                Has.None.Matches<PlanRecoverySurfaceActionPresentation>(candidate =>
                    candidate.Kind == PlanRecoverySurfaceActionKind.AcceptStep));
            Assert.That(actionSet.DecisionPrompt,
                Is.EqualTo(
                    "Resume independent verification for the preserved Step 4 candidate; implementation will not repeat."));
        });
    }

    [Test]
    public void RecoveryAction_AcceptedCandidateFinishesAcceptanceWithoutRepeatingVerification()
    {
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        var now = DateTimeOffset.UtcNow;
        var verification = new DecomposeStepVerification(
            "passed", "dotnet test", "Tests passed.");
        var task = new PlanTask(
            "PLAN-001", "Verify me", "Work", [], "high",
            PlanTaskStatus.Executing,
            Handoff: new PlanTaskHandoff(
                commit,
                "Implemented the task.",
                ["Feature.cs"],
                verification,
                now,
                BaselineCommit: "300baebabd377af8f47d10fa02c35512323b53ca"),
            VerificationHistory:
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.Accepted,
                    "Independent verification accepted the candidate.",
                    [],
                    [],
                    "Focused tests passed.",
                    [],
                    commit,
                    now),
            ],
            DisplayStepLabel: "10");
        var plan = TestPlan(null) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                InterruptedTaskId = task.TaskId,
            },
        };

        var action = PlanRecoveryActionPresentationBuilder.Build(plan, task.TaskId);
        var actionSet = PlanRecoveryActionSetBuilder.Build(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(action.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.ResumeVerification));
            Assert.That(action.Label, Is.EqualTo("Finish Accepting Step 10"));
            Assert.That(action.Hint, Does.Contain("already accepted"));
            Assert.That(action.Hint, Does.Contain("without repeating verification or implementation"));
            Assert.That(actionSet.Actions.Select(candidate => (candidate.Kind, candidate.Label)),
                Is.EqualTo(new[]
                {
                    (PlanRecoverySurfaceActionKind.ResumeVerification, "Finish Accepting Step 10"),
                }));
            Assert.That(actionSet.DecisionPrompt,
                Is.EqualTo(
                    "Independent verification already accepted the preserved Step 10 candidate. Finish recording that acceptance and continue; verification and implementation will not repeat."));
        });
    }

    [Test]
    public void RecoveryAction_RejectedVerifiedNoOpOffersExplicitHumanAcceptanceAndContinue()
    {
        var task = new PlanTask(
            "PLAN-001", "Verify contracts", "Run non-mutating checks", [], "high",
            PlanTaskStatus.Pending,
            DisplayStepLabel: "11",
            ExecutionMode: PlanTaskExecutionMode.Verification);
        var plan = TestPlan(null) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                Reason = "SquadDash rejected the step result after repair attempt: A verified-no-op result was rejected.",
            },
        };

        var action = PlanRecoveryActionPresentationBuilder.Build(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(action.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.AcceptRejectedNoOp));
            Assert.That(action.Label, Is.EqualTo("Accept Step 11 as Complete & Continue"));
            Assert.That(action.ProtocolAction, Is.EqualTo("accept-step-complete"));
            Assert.That(action.Hint, Does.Contain("Intervening commits remain unattributed"));
        });
    }

    [Test]
    public void RecoveryAction_DirtyVerifiedNoOpOffersOnlyReviewAndContinue()
    {
        var task = new PlanTask(
            "PLAN-001", "Implement contracts", "Change production code", [], "high",
            PlanTaskStatus.Pending,
            DisplayStepLabel: "11");
        var plan = TestPlan(null) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                Reason = "A verified-no-op result was rejected because the worktree was dirty.",
                AttentionCategory = PlanAttentionCategory.UncommittedChangesNeedReview,
                AttentionSummary = "Uncommitted changes need review.",
                AffectedPaths = ["src/Feature.cs"],
            },
        };

        var actions = PlanRecoveryActionSetBuilder.Build(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(RejectedVerifiedNoOpRecoveryPolicy.CanAccept(plan, task.TaskId), Is.False);
            Assert.That(actions.DecisionPrompt, Does.Contain("Review the uncommitted changes"));
            Assert.That(actions.Actions.Select(action => (action.Kind, action.Label)),
                Is.EqualTo(new[]
                {
                    (PlanRecoverySurfaceActionKind.ContinueWorking, "Review & Continue Step 11"),
                }));
            Assert.That(actions.Actions, Has.None.Matches<PlanRecoverySurfaceActionPresentation>(action =>
                action.Kind == PlanRecoverySurfaceActionKind.AcceptStep));
        });
    }

    [Test]
    public void RecoveryAction_RepositoryTrustFailureCannotAcceptReportedNoOp()
    {
        var task = new PlanTask(
            "PLAN-001", "Implement contracts", "Change production code", [], "high",
            PlanTaskStatus.Pending,
            DisplayStepLabel: "11");
        var plan = TestPlan(null) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                Reason = "A verified-no-op result could not be trusted after the branch changed.",
                AttentionCategory = PlanAttentionCategory.RepositoryStateNeedsReview,
                AttentionSummary = "The branch lease check failed.",
            },
        };

        var actions = PlanRecoveryActionSetBuilder.Build(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(RejectedVerifiedNoOpRecoveryPolicy.CanAccept(plan, task.TaskId), Is.False);
            Assert.That(actions.Actions.Select(action => (action.Kind, action.Label)),
                Is.EqualTo(new[]
                {
                    (PlanRecoverySurfaceActionKind.ContinueWorking,
                        "Resolve Repository State & Continue Step 11"),
                }));
            Assert.That(actions.Actions, Has.None.Matches<PlanRecoverySurfaceActionPresentation>(action =>
                action.Kind == PlanRecoverySurfaceActionKind.AcceptStep));
        });
    }

    [Test]
    public void RecoveryAction_OrdinaryVerificationFailureStillOffersRetry()
    {
        var task = new PlanTask(
            "PLAN-001", "Verify contracts", "Run non-mutating checks", [], "high",
            PlanTaskStatus.Pending,
            DisplayStepLabel: "11",
            ExecutionMode: PlanTaskExecutionMode.Verification);
        var plan = TestPlan(null) with { Tasks = [task] };

        var action = PlanRecoveryActionPresentationBuilder.Build(plan, task.TaskId);

        Assert.That(action.Kind, Is.EqualTo(PlanRecoveryPrimaryActionKind.RetryVerification));
    }

    [Test]
    public void SplitAnalysisSentences_PreservesCodeReferencesWhileSeparatingClaims()
    {
        var bullets = PlanRecoveryPresentationBuilder.SplitAnalysisSentences(
            "MainWindow.xaml.cs contains the handler. ResponseTextBuilder has no remaining attribution write.");

        Assert.That(bullets, Is.EqualTo(new[]
        {
            "MainWindow.xaml.cs contains the handler.",
            "ResponseTextBuilder has no remaining attribution write.",
        }));
    }

    [Test]
    public void Build_WithTaskScopedCommitEvidence_RecommendsReviewAndWarnsOnRetry()
    {
        var evidence = new PlanTaskCommitEvidence(
            "PLAN-001",
            "attempt-1",
            "baseline123",
            "commit456",
            "Implemented durable replay.",
            new DecomposeStepVerification("passed", "dotnet test", "14 tests passed"));
        var plan = TestPlan(evidence);

        var presentation = PlanRecoveryPresentationBuilder.Build(
            plan, "PLAN-001", hasPreservedWork: false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.CommitEvidence, Is.SameAs(evidence));
            Assert.That(presentation.Heading, Does.Contain("Committed Work"));
            Assert.That(presentation.RetryLabel, Is.EqualTo("Retry Task Anyway…"));
            Assert.That(presentation.RetryIsWarning, Is.True);
        });
    }

    [Test]
    public void ReviewProvenance_WithoutReviewReport_DoesNotInventEarlierReview()
    {
        var evidence = new PlanTaskCommitEvidence(
            "PLAN-001",
            "attempt-1",
            "baseline123",
            "commit456",
            "Implemented durable replay.",
            new DecomposeStepVerification("passed", "dotnet test", "14 tests passed"));
        var plan = TestPlan(evidence);

        var notice = PlanRecoveryPresentationBuilder.BuildReviewProvenanceNotice(
            plan, "PLAN-001");

        Assert.That(notice, Is.Null);
    }

    [Test]
    public void Build_WithEvidenceForDifferentTask_DoesNotMisattributeCommit()
    {
        var plan = TestPlan(new PlanTaskCommitEvidence(
            "PLAN-OTHER", null, "baseline123", "commit456", "Other task", null));

        var presentation = PlanRecoveryPresentationBuilder.Build(
            plan, "PLAN-001", hasPreservedWork: false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.CommitEvidence, Is.Null);
            Assert.That(presentation.Heading, Is.EqualTo("SquadDash Could Not Confirm Whether This Task Finished"));
            Assert.That(presentation.Explanation, Does.Contain("may include unrelated work"));
            Assert.That(presentation.Recommendation, Is.EqualTo(
                "Recommended: review the current work, then decide whether to mark PLAN-001 complete or continue working on it."));
        });
    }

    [Test]
    public void Build_WithAmendmentEvidence_RecommendsOneCombinedReviewAndApproval()
    {
        var evidence = new PlanTaskCommitEvidence(
            "PLAN-001", "attempt-1", "baseline123", "commit456", "Amended.", null);
        var plan = TestPlan(evidence) with
        {
            Tasks =
            [
                new PlanTask("PLAN-001", "Amendment", "Amendment", [], "high",
                    PlanTaskStatus.Executing, AmendmentGateId: "PLAN-GATE-001"),
            ],
            ApprovalGates =
            [
                new PlanApprovalGate(
                    "PLAN-GATE-001", "Approve amendment", ["PLAN-001"], [],
                    PlanGateStatus.Pending),
            ],
        };

        var presentation = PlanRecoveryPresentationBuilder.Build(
            plan, "PLAN-001", hasPreservedWork: false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Heading, Does.StartWith("Amendment"));
            Assert.That(presentation.Recommendation, Does.Contain("Approve the amendment"));
        });
    }

    [Test]
    public void Build_WithPreservedFiles_ExplainsUncommittedResumeAsWarning()
    {
        var task = new PlanTask(
            "PLAN-001", "Resume work", "Resume work", [], "high",
            PlanTaskStatus.Partial,
            DisplayStepLabel: "4");
        var presentation = PlanRecoveryPresentationBuilder.Build(
            TestPlan(null) with { Tasks = [task] },
            task.TaskId,
            hasPreservedWork: true);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.RetryLabel,
                Is.EqualTo("Continue Step 4 with these Uncommitted Files…"));
            Assert.That(presentation.RetryIsWarning, Is.True);
        });
    }

    [Test]
    public void HumanChecklist_SplitsLegacyBundledQuestionsIntoAtomicItems()
    {
        var task = new PlanTask(
            "PLAN-007", "Review", "Review", [], "high", PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff("abcdef123456", "Done", [], null, DateTimeOffset.UtcNow));
        var gate = new PlanApprovalGate(
            "GATE-007", "Observe", [task.TaskId], [], PlanGateStatus.AwaitingApproval,
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "visual", "live-ui-observation", "Observe the UI",
                    "Does the footer show the alias? Does it survive restart? Does search exclude it?"),
            ]);
        var plan = TestPlan(null) with { Tasks = [task], ApprovalGates = [gate] };

        var items = PlanHumanReviewChecklist.Build(plan, [gate]);

        Assert.Multiple(() =>
        {
            Assert.That(items.Select(item => item.ItemId),
                Is.EqualTo(new[] { "visual#1", "visual#2", "visual#3" }));
            Assert.That(items.All(item => item.CandidateCommit == "abcdef123456"), Is.True);
            Assert.That(items.All(item => !item.IsChecked), Is.True);
        });
    }

    [Test]
    public void HumanChecklist_SingleProofUsesGateQuestionWhenProofHasNoQuestion()
    {
        var gate = new PlanApprovalGate(
            "GATE-007", "Review", [], [], PlanGateStatus.AwaitingApproval,
            Question: "Does the clarified behavior work?",
            ProofRequirements:
            [new PlanTaskProofRequirement("visual", "live-ui-observation", "Inspect the UI")]);
        var plan = TestPlan(null) with { ApprovalGates = [gate] };

        var item = PlanHumanReviewChecklist.Build(plan, [gate]).Single();

        Assert.That(item.Text, Is.EqualTo("Does the clarified behavior work?"));
    }

    [Test]
    public void HumanChecklist_NewCandidateRequiresFreshChecksButShowsPriorVerification()
    {
        var task = new PlanTask(
            "PLAN-007", "Review", "Review", [], "high", PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff("newcommit123", "Updated", [], null, DateTimeOffset.UtcNow));
        var gate = new PlanApprovalGate(
            "GATE-007", "Observe", [task.TaskId], [], PlanGateStatus.AwaitingApproval,
            ProofRequirements:
            [new PlanTaskProofRequirement("visual", "live-ui-observation", "Observe", "Does it work?")],
            HumanReviewSelections:
            [new PlanHumanReviewSelection("visual", true, "oldcommit456", DateTimeOffset.UtcNow.AddMinutes(-5))]);
        var plan = TestPlan(null) with { Tasks = [task], ApprovalGates = [gate] };

        var item = PlanHumanReviewChecklist.Build(plan, [gate]).Single();

        Assert.Multiple(() =>
        {
            Assert.That(item.IsChecked, Is.False);
            Assert.That(item.WasPreviouslyChecked, Is.True);
            Assert.That(item.PreviouslyCheckedCommit, Is.EqualTo("oldcommit456"));
            Assert.That(item.PreviousAnswer, Is.EqualTo(PlanHumanReviewAnswer.Yes));
        });
    }

    [Test]
    public void HumanChecklist_NewCandidateShowsPriorExplicitNoForReconfirmation()
    {
        var task = new PlanTask(
            "PLAN-007", "Review", "Review", [], "high", PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff("newcommit123", "Updated", [], null, DateTimeOffset.UtcNow));
        var gate = new PlanApprovalGate(
            "GATE-007", "Observe", [task.TaskId], [], PlanGateStatus.AwaitingApproval,
            ProofRequirements:
            [new PlanTaskProofRequirement("visual", "live-ui-observation", "Observe", "Does it work?")],
            HumanReviewSelections:
            [new PlanHumanReviewSelection(
                "visual",
                false,
                "oldcommit456",
                DateTimeOffset.UtcNow.AddMinutes(-5),
                Answer: PlanHumanReviewAnswer.No)]);
        var plan = TestPlan(null) with { Tasks = [task], ApprovalGates = [gate] };

        var item = PlanHumanReviewChecklist.Build(plan, [gate]).Single();

        Assert.Multiple(() =>
        {
            Assert.That(item.IsChecked, Is.False);
            Assert.That(item.WasPreviouslyChecked, Is.False);
            Assert.That(item.WasPreviouslyAnsweredNo, Is.True);
            Assert.That(item.PreviousAnswer, Is.EqualTo(PlanHumanReviewAnswer.No));
        });
    }

    [Test]
    public void ApplyGateHumanReviewSelection_PreservesEarlierCandidateHistory()
    {
        var gate = new PlanApprovalGate(
            "GATE-007", "Observe", ["PLAN-007"], [], PlanGateStatus.AwaitingApproval);
        var plan = TestPlan(null) with { ApprovalGates = [gate] };

        var oldCandidate = PlanStoreUpdater.ApplyGateHumanReviewSelection(
            plan, gate.GateId, "visual", true, "oldcommit");
        var newCandidate = PlanStoreUpdater.ApplyGateHumanReviewSelection(
            oldCandidate, gate.GateId, "visual", false, "newcommit");

        Assert.That(newCandidate.ApprovalGates.Single().HumanReviewSelections,
            Has.Count.EqualTo(2));
    }

    [Test]
    public void HumanChecklist_PartialApprovalFollowedByCorrection_BecomesUncertainUntilReconfirmed()
    {
        var confirmedAt = DateTimeOffset.Parse("2026-09-23T12:00:00Z");
        var correctedAt = confirmedAt.AddMinutes(5);
        var task = new PlanTask(
            "PLAN-007", "Review", "Review", [], "high", PlanTaskStatus.Complete,
            Commit: "abcdef123456");
        var gate = new PlanApprovalGate(
            "GATE-007", "Observe", [task.TaskId], [], PlanGateStatus.AwaitingApproval,
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "first", "live-ui-observation", "Observe first", "Does the first result work?"),
                new PlanTaskProofRequirement(
                    "second", "live-ui-observation", "Observe second", "Does the second result work?"),
            ],
            HumanReviewSelections:
            [new PlanHumanReviewSelection("first", true, task.Commit!, confirmedAt)]);
        var plan = TestPlan(null) with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks = [task],
            ApprovalGates = [gate],
        };

        var corrected = PlanStoreUpdater.ApplyManualReviewActivity(
            plan, [task.TaskId], "Rebuilt the reviewed package after a relevant fix.", correctedAt);
        var afterCorrection = PlanHumanReviewChecklist.Build(corrected, [corrected.ApprovalGates.Single()]);

        Assert.Multiple(() =>
        {
            Assert.That(afterCorrection.Single(item => item.ItemId == "first").IsChecked, Is.False);
            Assert.That(afterCorrection.Single(item => item.ItemId == "first").WasPreviouslyChecked, Is.True);
            Assert.That(afterCorrection.Single(item => item.ItemId == "second").IsChecked, Is.False);
            Assert.That(afterCorrection.Single(item => item.ItemId == "second").WasPreviouslyChecked, Is.False);
        });

        var uncertain = afterCorrection.Single(item => item.ItemId == "first");
        var reconfirmed = PlanStoreUpdater.ApplyGateHumanReviewSelection(
            corrected,
            gate.GateId,
            uncertain.ItemId,
            true,
            uncertain.CandidateCommit,
            uncertain.ReviewTarget,
            correctedAt.AddMinutes(1));
        var current = PlanHumanReviewChecklist.Build(reconfirmed, [reconfirmed.ApprovalGates.Single()]);

        Assert.Multiple(() =>
        {
            Assert.That(current.Single(item => item.ItemId == "first").IsChecked, Is.True);
            Assert.That(current.Single(item => item.ItemId == "first").WasPreviouslyChecked, Is.False);
            Assert.That(reconfirmed.ApprovalGates.Single().HumanReviewSelections, Has.Count.EqualTo(2),
                "The earlier confirmation remains as history while the new one applies to the current target.");
        });
    }

    [Test]
    public void HumanChecklist_ExplicitlyClearedCurrentSelection_DoesNotResurfaceHistoricalQuestionMark()
    {
        var task = new PlanTask(
            "PLAN-007", "Review", "Review", [], "high", PlanTaskStatus.Complete,
            Commit: "abcdef123456");
        var gate = new PlanApprovalGate(
            "GATE-007", "Observe", [task.TaskId], [], PlanGateStatus.AwaitingApproval,
            ProofRequirements:
            [new PlanTaskProofRequirement("visual", "live-ui-observation", "Observe", "Does it work?")]);
        var plan = TestPlan(null) with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks = [task],
            ApprovalGates = [gate],
        };
        var target = PlanHumanReviewChecklist.Build(plan, [gate]).Single();
        var checkedPlan = PlanStoreUpdater.ApplyGateHumanReviewSelection(
            plan, gate.GateId, target.ItemId, true, target.CandidateCommit, target.ReviewTarget);
        var clearedPlan = PlanStoreUpdater.ApplyGateHumanReviewSelection(
            checkedPlan, gate.GateId, target.ItemId, false, target.CandidateCommit, target.ReviewTarget);

        var cleared = PlanHumanReviewChecklist.Build(clearedPlan, [clearedPlan.ApprovalGates.Single()]).Single();

        Assert.Multiple(() =>
        {
            Assert.That(cleared.IsChecked, Is.False);
            Assert.That(cleared.WasPreviouslyChecked, Is.False);
        });
    }

    [TestCase(PlanAttentionCategory.AutomaticWorkExhausted, "Automatic Work Is Exhausted", false)]
    [TestCase(PlanAttentionCategory.UncommittedChangesNeedReview, "Uncommitted Changes Need Review", false)]
    [TestCase(PlanAttentionCategory.RepositoryStateNeedsReview, "Repository State Needs Review", false)]
    [TestCase(PlanAttentionCategory.HumanInputRequired, "Human Input Is Required", false)]
    [TestCase(PlanAttentionCategory.UnexpectedState, "Plan Needs Help Continuing", true)]
    public void AttentionCard_UsesPersistedCategoryWithoutParsingReason(
        string category,
        string expectedTitle,
        bool expectedDiagnostics)
    {
        var plan = TestPlan(null) with
        {
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                Reason = "opaque recorded reason",
                AttentionCategory = category,
                AttentionSummary = "Recorded evidence summary.",
            }
        };

        var presentation = PlanAttentionCardPresentationBuilder.Build(
            plan, "PLAN-001", humanReview: null, hasHumanChecklist: false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Category, Is.EqualTo(category));
            Assert.That(presentation.Title, Is.EqualTo(expectedTitle));
            Assert.That(presentation.RecordedReason, Is.EqualTo("Recorded evidence summary."));
            Assert.That(presentation.ShowDiagnosticsActions, Is.EqualTo(expectedDiagnostics));
        });
    }

    [Test]
    public void AttentionCard_AutomatedReviewIncompleteUsesDeterministicSummary()
    {
        var plan = TestPlan(null) with
        {
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                Reason = "Parser-specific diagnostic detail.",
                AttentionCategory = PlanAttentionCategory.AutomatedReviewIncomplete,
                AttentionSummary = "Stale caller-provided summary.",
            },
        };

        var presentation = PlanAttentionCardPresentationBuilder.Build(
            plan, "PLAN-001", humanReview: null, hasHumanChecklist: false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Category,
                Is.EqualTo(PlanAttentionCategory.AutomatedReviewIncomplete));
            Assert.That(presentation.Title, Is.EqualTo("Automated Review Incomplete"));
            Assert.That(presentation.RecordedReason,
                Is.EqualTo(PlanAutomatedReviewInterruptionPolicy.AttentionSummary));
            Assert.That(PlanRecoveryPresentationBuilder.BuildHumanReviewCard(plan, "PLAN-001"),
                Is.Null);
        });
    }

    [Test]
    public void LegacyGenericStop_DuringVerificationRecovery_IsClassifiedFromDurableState()
    {
        const string baseline = "300baebabd377af8f47d10fa02c35512323b53ca";
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        var task = new PlanTask(
            "PLAN-001", "Verify implementation", "Verify implementation", [], "high",
            PlanTaskStatus.Verifying,
            Handoff: new PlanTaskHandoff(
                commit,
                "Implemented the change.",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Tests passed."),
                DateTimeOffset.UtcNow,
                BaselineCommit: baseline),
            DisplayStepLabel: "4");
        var seed = TestPlan(null);
        var plan = seed with
        {
            Tasks = [task],
            InterruptionData = seed.InterruptionData! with
            {
                Reason = PlanAutomatedReviewInterruptionPolicy.GenericUnacceptedStopReason,
                AttentionCategory = PlanAttentionCategory.UnexpectedState,
                AttentionSummary = PlanAutomatedReviewInterruptionPolicy.GenericUnacceptedStopReason,
            },
            RuntimeState = PlanRuntimeState.FromLegacy(seed) with
            {
                Recovery = new PlanRuntimeRecoveryState(
                    VerificationResultRecoveryRequests: 2,
                    MaxVerificationResultRecoveryRequests: 2),
            },
        };

        var card = PlanAttentionCardPresentationBuilder.Build(
            plan, task.TaskId, humanReview: null, hasHumanChecklist: false);
        var actions = PlanRecoveryActionSetBuilder.Build(
            plan, task.TaskId, currentHead: commit, isAncestor: (_, _) => true);
        var recoveryGitCommits = PlanRecoveryGitPresentationPolicy.CollectRelevantCommits([plan]);

        Assert.Multiple(() =>
        {
            Assert.That(card.Category, Is.EqualTo(PlanAttentionCategory.AutomatedReviewIncomplete));
            Assert.That(card.Title, Is.EqualTo("Automated Review Incomplete"));
            Assert.That(card.RecordedReason,
                Is.EqualTo(PlanAutomatedReviewInterruptionPolicy.LegacyRunnerStoppedDuringReviewSummary));
            Assert.That(actions.Actions.Select(action => (action.Kind, action.Label)), Is.EqualTo(new[]
            {
                (PlanRecoverySurfaceActionKind.ResumeVerification, "Continue Automated Review"),
                (PlanRecoverySurfaceActionKind.AcceptStep, "Continue Without Review"),
            }));
            Assert.That(recoveryGitCommits, Is.EquivalentTo(new[] { baseline, commit }));
        });
    }

    [Test]
    public void AttentionCard_MissingRunnerAfterRestartExplainsPreservationAndNextDecision()
    {
        var plan = TestPlan(null) with
        {
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                Reason = "No matching workspace execution envelope was available after restart.",
                AttentionCategory = PlanAttentionCategory.UnexpectedState,
                AttentionSummary = null,
            },
        };

        var presentation = PlanAttentionCardPresentationBuilder.Build(
            plan, "PLAN-001", humanReview: null, hasHumanChecklist: false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Title, Is.EqualTo("Plan Stopped After Restart"));
            Assert.That(presentation.Explanation, Does.Contain("No work was discarded"));
            Assert.That(presentation.RecordedReason, Does.Contain("choose how the plan should continue"));
            Assert.That(presentation.ShowDiagnosticsActions, Is.True);
        });
    }

    [TestCase(null, PlanAutomatedReviewInterruptionPolicy.NoDecisionOnRetrySummary)]
    [TestCase("", PlanAutomatedReviewInterruptionPolicy.NoDecisionOnRetrySummary)]
    [TestCase("PLAN_TASK_VERIFICATION_JSON: { malformed }", PlanAutomatedReviewInterruptionPolicy.UnreadableDecisionOnRetrySummary)]
    public void AutomatedReviewIncompleteSummary_DescribesTheObservedRetryFailure(
        string? retryResponse,
        string expected)
    {
        Assert.That(
            PlanAutomatedReviewInterruptionPolicy.BuildAttentionSummary(retryResponse),
            Is.EqualTo(expected));
    }

    [TestCase(
        PlanRuntimeRepairKind.VerificationNoResult,
        "after two result-only requests",
        "searched completed review outputs")]
    [TestCase(
        PlanRuntimeRepairKind.VerificationEnvelope,
        "after one format-repair attempt",
        "searched completed review outputs")]
    public void AutomatedReviewIncompleteTechnicalReason_ExplainsRepairAndExactSearchMiss(
        string repairKind,
        string expectedRepair,
        string expectedSearch)
    {
        var reason = PlanAutomatedReviewInterruptionPolicy
            .BuildCompletedOutputSearchTechnicalReason(repairKind, "Parser rejected the response.");

        Assert.Multiple(() =>
        {
            Assert.That(reason, Does.Contain(expectedRepair));
            Assert.That(reason, Does.Contain(expectedSearch));
            Assert.That(reason, Does.Contain("plan, step, revision, and candidate commit"));
            Assert.That(reason, Does.EndWith("Parser rejected the response."));
        });
    }

    [Test]
    public void AutomatedReviewTerminalPresentation_RebuildsCardFromDurablePlanWithoutLiveExecution()
    {
        const string baseline = "300baebabd377af8f47d10fa02c35512323b53ca";
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        var task = new PlanTask(
            "PLAN-001", "Verify implementation", "Verify implementation", [], "high",
            PlanTaskStatus.Verifying,
            Handoff: new PlanTaskHandoff(
                commit,
                "Implemented the change.",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Tests passed."),
                DateTimeOffset.UtcNow,
                BaselineCommit: baseline),
            DisplayStepLabel: "3");
        var seed = TestPlan(null);
        var plan = seed with
        {
            Tasks = [task],
            InterruptionData = seed.InterruptionData! with
            {
                InterruptedTaskId = task.TaskId,
                AttentionCategory = PlanAttentionCategory.AutomatedReviewIncomplete,
            },
        };
        var effect = new PlanRuntimeEffect(
            PlanRuntimeEffectKind.PublishTerminalDiagnostics,
            "operation-1",
            Context: new PlanRuntimeEffectContext(
                TaskId: task.TaskId,
                RepairKind: PlanRuntimeRepairKind.VerificationNoResult,
                Message: "No result was returned."));

        var built = PlanAutomatedReviewTerminalPresentationPolicy.TryBuild(
            plan,
            effect,
            out var presentation);

        Assert.Multiple(() =>
        {
            Assert.That(built, Is.True);
            Assert.That(presentation?.TaskId, Is.EqualTo(task.TaskId));
            Assert.That(presentation?.CommitEvidence?.BaselineCommit, Is.EqualTo(baseline));
            Assert.That(presentation?.CommitEvidence?.Commit, Is.EqualTo(commit));
            Assert.That(presentation?.Reason, Does.Contain("searched completed review outputs"));
            Assert.That(presentation?.AttentionSummary,
                Is.EqualTo(
                    PlanAutomatedReviewInterruptionPolicy.NoDecisionAfterCompletedOutputSearchSummary));
        });
    }

    [Test]
    public void AttentionCard_LegacyMissingVerificationResultUsesAutomatedReviewIncompleteCopy()
    {
        var plan = TestPlan(null) with
        {
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                Reason = "Independent verification did not return the required structured result after two attempts. " +
                         "Test adequacy could not be independently classified.",
                AttentionCategory = PlanAttentionCategory.RecoveryDecisionRequired,
            },
        };

        var presentation = PlanAttentionCardPresentationBuilder.Build(
            plan, "PLAN-001", humanReview: null, hasHumanChecklist: false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Category,
                Is.EqualTo(PlanAttentionCategory.AutomatedReviewIncomplete));
            Assert.That(presentation.Title, Is.EqualTo("Automated Review Incomplete"));
            Assert.That(presentation.Explanation, Does.Not.Contain("human judgment"));
            Assert.That(presentation.RecordedReason,
                Is.EqualTo(PlanAutomatedReviewInterruptionPolicy.AttentionSummary));
        });
    }

    [Test]
    public void AttentionCard_RuntimeRetryEvidenceRepairsGenericUnexpectedStateProjection()
    {
        var task = ReviewTask() with
        {
            TaskId = "PLAN-001",
            VerificationHistory =
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    "Independent verification could not produce a trustworthy structured verdict after one envelope repair.",
                    [],
                    ["Missing verification result."],
                    "Test adequacy could not be independently classified.",
                    [],
                    "abcdef1234567",
                    DateTimeOffset.UtcNow),
            ],
        };
        var plan = TestPlan(null) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                Reason = "Plan execution stopped before the current task was accepted.",
                AttentionCategory = PlanAttentionCategory.UnexpectedState,
            },
        };

        var presentation = PlanAttentionCardPresentationBuilder.Build(
            plan, task.TaskId, humanReview: null, hasHumanChecklist: false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Category,
                Is.EqualTo(PlanAttentionCategory.AutomatedReviewIncomplete));
            Assert.That(presentation.Title, Is.EqualTo("Automated Review Incomplete"));
        });
    }

    [Test]
    public void AttentionCard_AcceptedRevisionExplainsAutomaticRecheckInPlainLanguage()
    {
        var plan = StaleRevisionReviewPlan();

        var presentation = PlanAttentionCardPresentationBuilder.Build(
            plan, "PLAN-001", humanReview: null, hasHumanChecklist: false);
        var actions = PlanRecoveryActionSetBuilder.Build(plan, "PLAN-001");

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Title,
                Is.EqualTo("Recheck Step 10 Against the Revised Plan"));
            Assert.That(presentation.Explanation,
                Does.Contain("completed work has not changed"));
            Assert.That(presentation.RecordedReason,
                Does.Contain("will not redo the implementation"));
            Assert.That(actions.Actions[0].Kind,
                Is.EqualTo(PlanRecoverySurfaceActionKind.ResumeVerification));
            Assert.That(actions.Actions[0].Label,
                Is.EqualTo("Recheck Step 10 Against Revised Plan"));
        });
    }

    [Test]
    public void AttentionCard_RevisionRecheckFailedBeforeDispatch_ShowsReviewFailureNotFirstRecheck()
    {
        var source = StaleRevisionReviewPlan();
        var failedOperation = new PlanRuntimeOperation(
            "failed-preparation",
            PlanRuntimeOperationKind.RetryAutomatedReview,
            PlanRuntimeOperationStatus.Failed,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            "PLAN-001",
            DateTimeOffset.UtcNow);
        var plan = source with
        {
            InterruptionData = source.InterruptionData! with
            {
                Reason = "Candidate preparation failed before dispatch.",
            },
            RuntimeState = PlanRuntimeState.FromLegacy(source) with
            {
                CurrentOperation = failedOperation,
                CurrentFailure = new PlanRuntimeFailure(
                    failedOperation.OperationId,
                    string.Empty,
                    PlanRuntimeFailureDisposition.Terminal,
                    "Candidate preparation failed before dispatch.",
                    DateTimeOffset.UtcNow,
                    PlanRuntimeFailureKind.Host),
                Verification = new PlanRuntimeVerificationState(
                    failedOperation.OperationId,
                    "PLAN-001",
                    source.Revision,
                    PlanRuntimeVerificationStatus.Failed,
                    "abcdef1234567",
                    0),
            },
        };

        var presentation = PlanAttentionCardPresentationBuilder.Build(
            plan, "PLAN-001", humanReview: null, hasHumanChecklist: false);
        var actions = PlanRecoveryActionSetBuilder.Build(plan, "PLAN-001");

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Title, Is.EqualTo("Automated Review Incomplete"));
            Assert.That(actions.Actions[0].Label, Is.EqualTo("Continue Automated Review"));
            Assert.That(actions.Actions[0].Label, Does.Not.Contain("Recheck"));
        });
    }

    [Test]
    public void AttentionCard_HumanVerificationRequiresActionableChecklistNotQuestionAlone()
    {
        var plan = TestPlan(null) with
        {
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                AttentionCategory = PlanAttentionCategory.HumanVerificationRequired,
            }
        };
        var missingQuestion = new PlanHumanReviewCardPresentation("Review Required", null, []);
        var concreteQuestion = missingQuestion with { Question = "Does the interaction remain readable?" };

        var rejected = PlanAttentionCardPresentationBuilder.Build(
            plan, "PLAN-001", missingQuestion, hasHumanChecklist: false);
        var questionOnly = PlanAttentionCardPresentationBuilder.Build(
            plan, "PLAN-001", concreteQuestion, hasHumanChecklist: false);
        var accepted = PlanAttentionCardPresentationBuilder.Build(
            plan, "PLAN-001", concreteQuestion, hasHumanChecklist: true);

        Assert.Multiple(() =>
        {
            Assert.That(rejected.Category, Is.EqualTo(PlanAttentionCategory.UnexpectedState));
            Assert.That(rejected.Title, Is.EqualTo("Review Instructions Are Incomplete"));
            Assert.That(questionOnly.Category, Is.EqualTo(PlanAttentionCategory.UnexpectedState));
            Assert.That(accepted.Category, Is.EqualTo(PlanAttentionCategory.HumanVerificationRequired));
            Assert.That(accepted.Title, Is.EqualTo("Human Verification Is Required"));
            Assert.That(accepted.RecordedReason, Is.EqualTo("Does the interaction remain readable?"));
        });
    }

    [Test]
    public void HumanizePlanText_ReplacesInternalTaskIdAndPrefixesRepairStepLabel()
    {
        var task = new PlanTask(
            "PLAN-AMD-001",
            "Stabilize tests",
            "Stabilize tests",
            [],
            "high",
            PlanTaskStatus.Pending,
            DisplayStepLabel: "15 Repair 1");
        var plan = TestPlan(null) with { Tasks = [task] };

        var result = PlanRecoveryPresentationBuilder.HumanizePlanText(
            plan,
            "Task PLAN-AMD-001 failed. 15 Repair 1 needs verification.");

        Assert.That(result, Is.EqualTo(
            "Step 15 Repair 1 failed. Step 15 Repair 1 needs verification."));
    }

    [Test]
    public void AttentionCard_WithPreservedCommitAndNoCurrentReview_UsesPlainVerificationMessage()
    {
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        var task = new PlanTask(
            "PLAN-AMD-001",
            "Stabilize tests",
            "Stabilize tests",
            [],
            "high",
            PlanTaskStatus.Pending,
            DisplayStepLabel: "15 Repair 1");
        var evidence = new PlanTaskCommitEvidence(
            task.TaskId,
            "attempt-1",
            "300baebabd377af8f47d10fa02c35512323b53ca",
            commit,
            "Preserved work.",
            new DecomposeStepVerification("passed", "dotnet build", "Build passed"));
        var plan = TestPlan(evidence) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(evidence).InterruptionData! with
            {
                AttentionCategory = PlanAttentionCategory.AutomaticWorkExhausted,
                AttentionSummary = $"Task {task.TaskId} did not complete.",
            }
        };

        var presentation = PlanAttentionCardPresentationBuilder.Build(
            plan, task.TaskId, humanReview: null, hasHumanChecklist: false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Title, Is.EqualTo("Step Needs Verification"));
            Assert.That(presentation.RecordedReason, Does.Contain("ba17861"));
            Assert.That(presentation.RecordedReason, Does.Not.Contain(commit));
            Assert.That(presentation.RecordedReason, Does.Not.Contain(task.TaskId));
            Assert.That(presentation.RecordedReason, Does.Contain("No independent review is recorded"));
        });
    }

    [Test]
    public void RecoveryActionSet_WithPreservedCommitAndNoCurrentReview_OffersAcceptanceEverywhere()
    {
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        var task = new PlanTask(
            "PLAN-AMD-001", "Stabilize tests", "Stabilize tests", [], "high",
            PlanTaskStatus.Pending, DisplayStepLabel: "14a");
        var evidence = new PlanTaskCommitEvidence(
            task.TaskId, "attempt-1", "300baebabd377af8f47d10fa02c35512323b53ca",
            commit, "Preserved work.",
            new DecomposeStepVerification("passed", "dotnet build", "Build passed"));
        var plan = TestPlan(evidence) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(evidence).InterruptionData! with
            {
                InterruptedTaskId = task.TaskId,
                AttentionCategory = PlanAttentionCategory.AutomaticWorkExhausted,
            },
        };

        var presentation = PlanRecoveryActionSetBuilder.Build(
            plan, task.TaskId, currentHead: commit);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Primary?.Kind,
                Is.EqualTo(PlanRecoverySurfaceActionKind.AcceptStep));
            Assert.That(presentation.Primary?.Label,
                Is.EqualTo("Step 14a Is Complete"));
            Assert.That(presentation.Actions.Select(action => action.Label),
                Does.Not.Contain("Resume Verification for Step 14a"));
            Assert.That(presentation.Actions.Select(action => action.Kind), Is.EqualTo(new[]
            {
                PlanRecoverySurfaceActionKind.AcceptStep,
                PlanRecoverySurfaceActionKind.ContinueWorking,
            }));
        });
    }

    [Test]
    public void AcceptedWorkContinuation_IgnoresStaleFailurePresentationAndOffersOneResume()
    {
        var completed = new PlanTask(
            "PLAN-AMD-001", "Stabilize tests", "Stabilize tests", [], "high",
            PlanTaskStatus.Complete, Commit: "dfcac58", DisplayStepLabel: "14a");
        var next = new PlanTask(
            "PLAN-AMD-002", "Establish rollback", "Establish rollback", [completed.TaskId], "high",
            PlanTaskStatus.Pending, DisplayStepLabel: "14b");
        var staleEvidence = new PlanTaskCommitEvidence(
            completed.TaskId, "attempt-1", "300baeb", "dfcac58", "Old evidence.");
        var plan = TestPlan(staleEvidence) with
        {
            Tasks = [completed, next],
            Progress = new PlanProgress(1, 2),
            IsPaused = true,
            InterruptionData = TestPlan(staleEvidence).InterruptionData! with
            {
                Reason = PlanRecoveryResumePolicy.BuildAcceptedWorkContinuationReason(
                    "Preserved work for PLAN-AMD-001 was adopted as dfcac58."),
                InterruptedTaskId = next.TaskId,
                LastCompletedTaskId = completed.TaskId,
                AttentionCategory = PlanAttentionCategory.AutomaticWorkExhausted,
                AttentionSummary = "The old result envelope failed.",
            },
        };

        var card = PlanAttentionCardPresentationBuilder.Build(
            plan, next.TaskId, humanReview: null, hasHumanChecklist: false);
        var actions = PlanRecoveryActionSetBuilder.Build(plan, next.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(card.Category, Is.EqualTo(PlanAttentionCategory.ReadyToResume));
            Assert.That(card.Title, Is.EqualTo("Step Complete — Ready to Resume"));
            Assert.That(card.Explanation, Is.EqualTo("Step 14a is complete. Step 14b has not started."));
            Assert.That(card.RecordedReason, Does.Contain("Resume it to start Step 14b"));
            Assert.That(card.RecordedReason, Does.Not.Contain("exhausted").IgnoreCase);
            Assert.That(actions.Primary?.Kind, Is.EqualTo(PlanRecoverySurfaceActionKind.ResumePlan));
            Assert.That(actions.Actions.Select(action => action.Kind), Is.EqualTo(new[]
            {
                PlanRecoverySurfaceActionKind.ResumePlan,
            }));
            Assert.That(actions.Actions[0].Label, Is.EqualTo("Resume Plan"));
        });
    }

    [Test]
    public void AcceptedWorkContinuationCheckpoint_DropsAllPriorFailureState()
    {
        var staleEvidence = new PlanTaskCommitEvidence(
            "PLAN-AMD-001", "attempt-1", "300baeb", "dfcac58", "Old evidence.");
        var previous = new PlanInterruptionData(
            "Old failure",
            PlanRecoveryState.PendingRecovery,
            7,
            InterruptedTaskId: "PLAN-AMD-001",
            TaskCommitEvidence: staleEvidence,
            RecoveryAssessment: new PlanRecoveryDecisionEvidence(
                "Old assessment", [], DateTimeOffset.UtcNow),
            RecoveryCorrection: new PlanRecoveryCorrectionContext("300baeb", DateTimeOffset.UtcNow),
            LastCorrectionError: "Old correction error",
            WorkCompletePendingAcceptance: new PlanWorkCompletePendingAcceptance(
                "PLAN-AMD-001", "{}", ["Old validation problem"], DateTimeOffset.UtcNow),
            AttentionCategory: PlanAttentionCategory.AutomaticWorkExhausted,
            AttentionSummary: "Old failure summary");

        var checkpoint = PlanRecoveryAcceptancePolicy.CreateAcceptedWorkContinuation(
            previous,
            "PLAN-AMD-001",
            "PLAN-AMD-002",
            "dfcac58",
            ["Viewport.razor"],
            "dfcac58");

        Assert.Multiple(() =>
        {
            Assert.That(checkpoint.LoopIteration, Is.EqualTo(7));
            Assert.That(checkpoint.LastCompletedTaskId, Is.EqualTo("PLAN-AMD-001"));
            Assert.That(checkpoint.InterruptedTaskId, Is.EqualTo("PLAN-AMD-002"));
            Assert.That(checkpoint.LastCommit, Is.EqualTo("dfcac58"));
            Assert.That(checkpoint.AffectedPaths, Is.EqualTo(new[] { "Viewport.razor" }));
            Assert.That(checkpoint.TaskCommitEvidence, Is.Null);
            Assert.That(checkpoint.RecoveryAssessment, Is.Null);
            Assert.That(checkpoint.RecoveryCorrection, Is.Null);
            Assert.That(checkpoint.LastCorrectionError, Is.Null);
            Assert.That(checkpoint.WorkCompletePendingAcceptance, Is.Null);
            Assert.That(checkpoint.AttentionCategory, Is.Null);
            Assert.That(checkpoint.AttentionSummary, Is.Null);
        });
    }

    [Test]
    public void RecoveryActionSet_WithoutRecordedEvidence_StillOffersExplicitAcceptance()
    {
        var task = new PlanTask(
            "PLAN-001", "Stabilize tests", "Stabilize tests", [], "high",
            PlanTaskStatus.Executing, DisplayStepLabel: "14a");
        var plan = TestPlan(null) with { Tasks = [task] };

        var presentation = PlanRecoveryActionSetBuilder.Build(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Primary?.Kind,
                Is.EqualTo(PlanRecoverySurfaceActionKind.AcceptStep));
            Assert.That(presentation.Primary?.PrimaryKind,
                Is.EqualTo(PlanRecoveryPrimaryActionKind.AcceptUnattributedStep));
            Assert.That(presentation.Primary?.Label,
                Is.EqualTo("Step 14a Is Complete"));
        });
    }

    [Test]
    public void RecoveryActionSet_AutomatedReviewIncompleteOffersReviewOrExplicitAcceptanceWithoutRepeatingImplementation()
    {
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        var verification = new DecomposeStepVerification(
            "passed", "dotnet test", "Tests passed.");
        var task = new PlanTask(
            "PLAN-001", "Verify implementation", "Verify implementation", [], "high",
            PlanTaskStatus.Verifying,
            Handoff: new PlanTaskHandoff(
                commit,
                "Implemented the change.",
                ["Feature.cs"],
                verification,
                DateTimeOffset.UtcNow),
            DisplayStepLabel: "3");
        var evidence = new PlanTaskCommitEvidence(
            task.TaskId,
            "attempt-1",
            "300baebabd377af8f47d10fa02c35512323b53ca",
            commit,
            "Implemented the change.",
            verification,
            ChangedFiles: ["Feature.cs"]);
        var plan = TestPlan(evidence) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(evidence).InterruptionData! with
            {
                Reason = "Automated review did not return a usable structured result.",
                AttentionCategory = PlanAttentionCategory.AutomatedReviewIncomplete,
                AttentionSummary = PlanAutomatedReviewInterruptionPolicy.AttentionSummary,
            },
        };

        var presentation = PlanRecoveryActionSetBuilder.Build(
            plan,
            task.TaskId,
            currentHead: commit,
            isAncestor: (_, _) => true);
        var afterHeadAdvanced = PlanRecoveryActionSetBuilder.Build(
            plan,
            task.TaskId,
            currentHead: "9e4326ee533b20912c2b2a7440ca0fbad11d7c80",
            isAncestor: (_, _) => true);
        var afterRepositoryMismatch = PlanRecoveryActionSetBuilder.Build(
            plan,
            task.TaskId,
            currentHead: "77b79ea8ee5d374c66fc5b2bcbf1eb36f3996bd1",
            isAncestor: (_, _) => false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.DecisionPrompt,
                Is.EqualTo("Choose whether to continue automated review or continue without it."));
            Assert.That(presentation.Actions.Select(action => (action.Kind, action.Label)), Is.EqualTo(new[]
            {
                (PlanRecoverySurfaceActionKind.ResumeVerification, "Continue Automated Review"),
                (PlanRecoverySurfaceActionKind.AcceptStep, "Continue Without Review"),
            }));
            Assert.That(presentation.Actions,
                Has.None.Matches<PlanRecoverySurfaceActionPresentation>(action =>
                    action.Kind == PlanRecoverySurfaceActionKind.ContinueWorking));
            Assert.That(afterHeadAdvanced.DecisionPrompt,
                Is.EqualTo("Choose whether to continue automated review or continue without it."));
            Assert.That(afterHeadAdvanced.Actions.Select(action => action.Kind),
                Is.EqualTo(presentation.Actions.Select(action => action.Kind)));
            Assert.That(afterRepositoryMismatch.Actions.Select(action => action.Kind),
                Is.EqualTo(presentation.Actions.Select(action => action.Kind)));
        });
    }

    [Test]
    public void RecoveryActionSet_CompletedOutputSearchMissExplainsFreshReviewAndRealChoice()
    {
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        var verification = new DecomposeStepVerification(
            "passed", "dotnet test", "Tests passed.");
        var task = new PlanTask(
            "PLAN-001", "Verify implementation", "Verify implementation", [], "high",
            PlanTaskStatus.Verifying,
            Handoff: new PlanTaskHandoff(
                commit,
                "Implemented the change.",
                ["Feature.cs"],
                verification,
                DateTimeOffset.UtcNow),
            DisplayStepLabel: "3");
        var evidence = new PlanTaskCommitEvidence(
            task.TaskId,
            "attempt-1",
            "300baebabd377af8f47d10fa02c35512323b53ca",
            commit,
            "Implemented the change.",
            verification,
            ChangedFiles: ["Feature.cs"]);
        var seed = TestPlan(evidence);
        var plan = seed with
        {
            Tasks = [task],
            InterruptionData = seed.InterruptionData! with
            {
                AttentionCategory = PlanAttentionCategory.AutomatedReviewIncomplete,
                AttentionSummary =
                    PlanAutomatedReviewInterruptionPolicy.NoDecisionAfterCompletedOutputSearchSummary,
            },
        };

        var withAcceptance = PlanRecoveryActionSetBuilder.Build(
            plan,
            task.TaskId,
            currentHead: commit,
            isAncestor: (_, _) => true);
        var afterHeadAdvanced = PlanRecoveryActionSetBuilder.Build(
            plan,
            task.TaskId,
            currentHead: "9e4326ee533b20912c2b2a7440ca0fbad11d7c80",
            isAncestor: (_, _) => true);
        var afterRepositoryMismatch = PlanRecoveryActionSetBuilder.Build(
            plan,
            task.TaskId,
            currentHead: "77b79ea8ee5d374c66fc5b2bcbf1eb36f3996bd1",
            isAncestor: (_, _) => false);
        var beforeGitSnapshot = PlanRecoveryActionSetBuilder.Build(
            plan,
            task.TaskId,
            currentHead: null,
            isAncestor: null);
        var legacySavedPlan = plan with
        {
            InterruptionData = plan.InterruptionData! with
            {
                AttentionSummary =
                    PlanAutomatedReviewInterruptionPolicy.LegacyNoDecisionAfterCompletedOutputSearchSummary,
            },
        };
        var legacySavedActions = PlanRecoveryActionSetBuilder.Build(
            legacySavedPlan,
            task.TaskId,
            currentHead: null,
            isAncestor: null);
        var legacySavedCard = PlanAttentionCardPresentationBuilder.Build(
            legacySavedPlan,
            task.TaskId,
            humanReview: null,
            hasHumanChecklist: false);
        var card = PlanAttentionCardPresentationBuilder.Build(
            plan,
            task.TaskId,
            humanReview: null,
            hasHumanChecklist: false);

        Assert.Multiple(() =>
        {
            Assert.That(card.RecordedReason, Does.Contain("searched completed review outputs"));
            Assert.That(withAcceptance.DecisionPrompt,
                Is.EqualTo(
                    "Choose whether to run independent review again or explicitly accept the preserved Step 3 candidate without an automated verdict."));
            Assert.That(withAcceptance.Actions.Select(action => action.Label), Is.EqualTo(new[]
            {
                "Run Automated Review Again",
                "Continue Without Review",
            }));
            Assert.That(afterHeadAdvanced.DecisionPrompt,
                Is.EqualTo(withAcceptance.DecisionPrompt));
            Assert.That(afterHeadAdvanced.Actions.Select(action => action.Label),
                Is.EqualTo(withAcceptance.Actions.Select(action => action.Label)));
            Assert.That(afterRepositoryMismatch.Actions.Select(action => action.Label),
                Is.EqualTo(withAcceptance.Actions.Select(action => action.Label)));
            Assert.That(beforeGitSnapshot.Actions.Select(action => action.Label),
                Is.EqualTo(withAcceptance.Actions.Select(action => action.Label)));
            Assert.That(withAcceptance.Actions.Last().Hint,
                Does.Contain("revalidate the branch, commit, ancestry, and changed paths"));
            Assert.That(legacySavedActions.Actions.First().Label,
                Is.EqualTo("Run Automated Review Again"));
            Assert.That(legacySavedCard.RecordedReason,
                Is.EqualTo(PlanAutomatedReviewInterruptionPolicy.NoDecisionAfterCompletedOutputSearchSummary));
        });
    }

    [Test]
    public void LifecycleToolbar_IsHiddenWhileCanonicalRecoveryActionsOwnTheDecision()
    {
        var plan = TestPlan(null);
        var actions = PlanRecoveryActionSetBuilder.Build(plan, "PLAN-001");

        Assert.Multiple(() =>
        {
            Assert.That(PlanRecoveryLifecycleControlPolicy.ShouldShowOrdinaryControls(plan, actions),
                Is.False);
            Assert.That(PlanRecoveryLifecycleControlPolicy.ShouldShowOrdinaryControls(
                    plan with { LifecycleStatus = PlanLifecycleStatus.Executing, InterruptionData = null },
                    actions),
                Is.True);
        });
    }

    [Test]
    public void DecisionPrompt_AlwaysUsesCanonicalSingleActionPromptAcrossAttentionCategories()
    {
        var attention = new PlanAttentionCardPresentation(
            PlanAttentionCategory.UncommittedChangesNeedReview,
            "Uncommitted Changes Need Review",
            "Work is preserved.",
            "Review the files.",
            ShowDiagnosticsActions: false);
        var actions = new PlanRecoveryActionSetPresentation(
            "Review the uncommitted changes before continuing this step.",
            [
                new PlanRecoverySurfaceActionPresentation(
                    PlanRecoverySurfaceActionKind.ContinueWorking,
                    "Review & Continue Step 4",
                    "Review first.",
                    "continue-working"),
            ]);

        var prompt = PlanRecoveryDecisionPromptResolver.Resolve(attention, actions);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Is.EqualTo(actions.DecisionPrompt));
            Assert.That(prompt, Does.Not.Contain("Choose").IgnoreCase);
        });
    }

    [Test]
    public void DecisionPrompt_WithoutActions_DoesNotClaimTheUserHasAChoice()
    {
        var attention = new PlanAttentionCardPresentation(
            PlanAttentionCategory.UnexpectedState,
            "Unexpected State",
            "Work is preserved.",
            "No action available.",
            ShowDiagnosticsActions: true);

        var prompt = PlanRecoveryDecisionPromptResolver.Resolve(attention, actions: null);

        Assert.That(prompt,
            Is.EqualTo("The plan state is preserved, but no continuation action is currently available."));
    }

    [Test]
    public void RecoveryActionSet_WithDurableCorrection_ContinuesExistingRepair()
    {
        var task = new PlanTask(
            "PLAN-001", "Repair camera state", "Repair camera state", [], "high",
            PlanTaskStatus.Pending, DisplayStepLabel: "14a");
        var plan = TestPlan(null) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                RecoveryCorrection = new PlanRecoveryCorrectionContext(
                    "ba178610112bf6d7cbc8237eabbaad21465bdfd3",
                    DateTimeOffset.UtcNow),
            },
        };

        var presentation = PlanRecoveryActionSetBuilder.Build(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Primary?.Kind,
                Is.EqualTo(PlanRecoverySurfaceActionKind.ContinueWorking));
            Assert.That(presentation.Primary?.Label, Is.EqualTo("✎ Guide Step 14a…"));
            Assert.That(presentation.Primary?.ProtocolAction, Is.EqualTo("request-corrections"));
        });
    }

    [Test]
    public void HumanInputRecovery_WithDurableCorrection_OffersAcceptanceOrGuidance()
    {
        const string baseline = "300baebabd377af8f47d10fa02c35512323b53ca";
        const string commit = "ba178610112bf6d7cbc8237eabbaad21465bdfd3";
        var task = new PlanTask(
            "PLAN-001", "Deploy candidate", "Deploy candidate", [], "high",
            PlanTaskStatus.Partial,
            Commit: commit,
            DisplayStepLabel: "10");
        var evidence = new PlanTaskCommitEvidence(
            task.TaskId,
            "attempt-1",
            baseline,
            commit,
            "Prepared the candidate.",
            new DecomposeStepVerification("passed", "dotnet test", "Tests passed."));
        var plan = TestPlan(evidence) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(evidence).InterruptionData! with
            {
                AttentionCategory = PlanAttentionCategory.HumanInputRequired,
                RecoveryCorrection = new PlanRecoveryCorrectionContext(
                    commit,
                    DateTimeOffset.UtcNow),
            },
        };

        var presentation = PlanRecoveryActionSetBuilder.Build(
            plan,
            task.TaskId,
            currentHead: commit,
            isAncestor: (_, _) => true,
            correctionActivity: PlanTaskCorrectionActivityState.Drafting);

        Assert.That(
            presentation.Actions.Select(action =>
                (action.Kind, action.Label, action.ProtocolAction)),
            Is.EqualTo(new[]
            {
                (PlanRecoverySurfaceActionKind.AcceptStep,
                    "Step 10 Is Complete",
                    "accept-step-complete"),
                (PlanRecoverySurfaceActionKind.ContinueWorking,
                    "✎ Guide Step 10…",
                    "request-corrections"),
            }));
    }

    [Test]
    public void DraftingCorrection_KeepsGuideActionAvailable()
    {
        var task = new PlanTask(
            "PLAN-001", "Deploy candidate", "Deploy candidate", [], "high",
            PlanTaskStatus.Partial,
            DisplayStepLabel: "10");
        var plan = TestPlan(null) with { Tasks = [task] };

        var presentation = PlanRecoveryActionSetBuilder.Build(
            plan,
            task.TaskId,
            correctionActivity: PlanTaskCorrectionActivityState.Drafting);

        Assert.That(presentation.Actions.Select(action =>
                (action.Label, action.ProtocolAction)),
            Is.EqualTo(new[]
            {
                ("✎ Guide Step 10…", "request-corrections"),
            }));
    }

    [Test]
    public void RecoveryActionSet_WithoutDurablePlan_UsesConservativeSharedActions()
    {
        var presentation = PlanRecoveryActionSetBuilder.BuildConservativeFallback("Step 14a");

        Assert.That(presentation.Actions.Select(action => (action.Kind, action.Label)), Is.EqualTo(new[]
        {
            (PlanRecoverySurfaceActionKind.ContinueWorking, "Continue Work on Step 14a"),
        }));
    }

    [Test]
    public void RecoveryActionSet_UnexpectedState_OmitsPlanRevisionAndTerminationActions()
    {
        var task = new PlanTask(
            "PLAN-001", "Integrate authoring", "Integrate authoring", [], "high",
            PlanTaskStatus.Pending, DisplayStepLabel: "4");
        var plan = TestPlan(null) with
        {
            Tasks = [task],
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                AttentionCategory = PlanAttentionCategory.UnexpectedState,
                InterruptedTaskId = task.TaskId,
            },
        };

        var presentation = PlanRecoveryActionSetBuilder.Build(plan, task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Actions.Any(action =>
                action.Kind == PlanRecoverySurfaceActionKind.ContinueWorking), Is.True);
            Assert.That(presentation.Actions.Select(action => action.Kind), Is.EqualTo(new[]
            {
                PlanRecoverySurfaceActionKind.AcceptStep,
                PlanRecoverySurfaceActionKind.ContinueWorking,
            }));
        });
    }

    [Test]
    public void RecoveryActionSet_SafelyResumableUnexpectedState_StillOmitsTermination()
    {
        var completed = new PlanTask(
            "PLAN-001", "Completed", "Completed", [], "high",
            PlanTaskStatus.Complete, DisplayStepLabel: "3");
        var next = new PlanTask(
            "PLAN-002", "Continue", "Continue", [completed.TaskId], "high",
            PlanTaskStatus.Pending, DisplayStepLabel: "4");
        var plan = TestPlan(null) with
        {
            Tasks = [completed, next],
            Progress = new PlanProgress(1, 2),
            IsPaused = true,
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                Reason = PlanRecoveryResumePolicy.BuildAcceptedWorkContinuationReason(
                    "The previous step was accepted."),
                AttentionCategory = PlanAttentionCategory.UnexpectedState,
                LastCompletedTaskId = completed.TaskId,
                InterruptedTaskId = next.TaskId,
            },
        };

        var presentation = PlanRecoveryActionSetBuilder.Build(plan, next.TaskId);

        Assert.That(presentation.Actions.Select(action => action.Kind), Is.EqualTo(new[]
        {
            PlanRecoverySurfaceActionKind.ResumePlan,
        }));
    }

    [Test]
    public void AttentionCard_InterruptedPreflight_UsesPlainWorkspaceLanguage()
    {
        var reason = "Plan 'PLAN' has pending runtime effect 'run-workspace-preflight' that this command cannot safely resume.";
        var plan = TestPlan(null) with
        {
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                AttentionCategory = PlanAttentionCategory.UnexpectedState,
                AttentionSummary = reason,
                Reason = reason,
            },
        };

        var presentation = PlanAttentionCardPresentationBuilder.Build(
            plan, "PLAN-001", humanReview: null, hasHumanChecklist: false);

        Assert.Multiple(() =>
        {
            Assert.That(presentation.Title, Is.EqualTo("Plan Paused Before Continuing"));
            Assert.That(presentation.RecordedReason, Does.Contain("workspace were ready"));
            Assert.That(presentation.RecordedReason, Does.Not.Contain("runtime effect"));
        });
    }

    [Test]
    public void AttentionCard_CopyTextIncludesVisibleReasonAndDiagnostics()
    {
        var presentation = new PlanAttentionCardPresentation(
            PlanAttentionCategory.UnexpectedState,
            "Unexpected State Encountered",
            "SquadDash stopped safely.",
            "The saved state was inconsistent.",
            ShowDiagnosticsActions: true);

        var copied = PlanAttentionCardPresentationBuilder.BuildCopyText(
            presentation,
            "Plan",
            "Step 4",
            "Integrate authoring",
            "Execution attempt: attempt-1");

        Assert.Multiple(() =>
        {
            Assert.That(copied, Does.Contain("Unexpected State Encountered"));
            Assert.That(copied, Does.Contain("What happened: The saved state was inconsistent."));
            Assert.That(copied, Does.Contain("Execution attempt: attempt-1"));
        });
    }

    [Test]
    public void AttentionCard_RecoveryDecisionLabelsConsequenceAsImpact()
    {
        var presentation = new PlanAttentionCardPresentation(
            PlanAttentionCategory.RecoveryDecisionRequired,
            "Choose How Engineering Should Continue",
            "The current implementation is supported, but a future plan revision has no execution owner.",
            "The current step can be accepted; later promotion remains blocked.",
            ShowDiagnosticsActions: false);

        var copied = PlanAttentionCardPresentationBuilder.BuildCopyText(
            presentation,
            "Plan",
            "Step 10",
            "Qualify release");

        Assert.Multiple(() =>
        {
            Assert.That(PlanAttentionCardPresentationBuilder.ResolveDetailLabel(presentation),
                Is.EqualTo("Impact"));
            Assert.That(copied, Does.Contain(
                "Impact: The current step can be accepted; later promotion remains blocked."));
            Assert.That(copied, Does.Not.Contain("What happened: The current step can be accepted"));
        });
    }

    private static Plan TestPlan(PlanTaskCommitEvidence? evidence) => new(
        PlanId: "PLAN",
        Revision: "revision",
        Source: PlanSource.DecomposeDecision,
        LifecycleStatus: PlanLifecycleStatus.Interrupted,
        Title: "Plan",
        Branch: "feature/plan",
        Summary: "Summary",
        Tasks: [],
        ApprovalGates: [],
        Progress: new PlanProgress(0, 1, null),
        Timestamps: new PlanTimestamps(DateTimeOffset.UtcNow),
        InterruptionData: new PlanInterruptionData(
            "Stopped", PlanRecoveryState.PendingRecovery, 1,
            InterruptedTaskId: "PLAN-001",
            TaskCommitEvidence: evidence));

    private static Plan StaleRevisionReviewPlan()
    {
        var reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var task = new PlanTask(
            "PLAN-001", "Qualify composed flows", "Qualify composed flows", [], "high",
            PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff(
                "abcdef1234567", "Candidate", ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                reviewedAt,
                BaselineCommit: "1234567890abc"),
            VerificationHistory:
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    "The candidate is supported; downstream ownership was unclear.",
                    [], [], "Focused tests passed.", [], "abcdef1234567", reviewedAt,
                    new PlanTaskHumanReviewBrief(
                        "Clarify downstream ownership",
                        "A later task did not own the deferred work.",
                        "The current implementation can be accepted.",
                        PlanTaskHumanReviewRecommendedAction.AcceptStep,
                        "Accept the current step and revise the downstream plan.")),
            ],
            DisplayStepLabel: "10");
        return TestPlan(null) with
        {
            Revision = "revision-2",
            RevisionNumber = 2,
            RevisedAt = reviewedAt.AddMinutes(1),
            Tasks = [task],
            InterruptionData = TestPlan(null).InterruptionData! with
            {
                InterruptedTaskId = task.TaskId,
                AttentionCategory = PlanAttentionCategory.UnexpectedState,
                AttentionSummary = "SquadDash could not determine the next safe plan transition.",
            },
        };
    }

    private static PlanTask ReviewTask() => new(
        "PLAN-007",
        "Commission hardware",
        "Prepare the bounded commissioning action.",
        [],
        "high",
        PlanTaskStatus.HumanReviewRequired,
        Handoff: new PlanTaskHandoff(
            "abcdef1234567",
            "Prepared commissioning.",
            ["commissioning.cs"],
            new DecomposeStepVerification("passed", "dotnet test", "Tests passed."),
            DateTimeOffset.UtcNow),
        DisplayStepLabel: "7");

    private static PlanApprovalGate ReviewGate(
        string gateId,
        string taskId,
        string downstreamTaskId,
        string requirementId,
        string question) => new(
        gateId,
        question,
        [taskId],
        [downstreamTaskId],
        PlanGateStatus.Pending,
        ProofRequirements:
        [
            new PlanTaskProofRequirement(
                requirementId,
                "human-observation",
                question,
                Question: question,
                AccessMode: HumanVerificationAccessMode.Recipe,
                VerificationRecipe: new HumanVerificationRecipe(
                    "Prepare the safe test state.",
                    "Open the prepared fixture and perform the bounded action.",
                    "Observe the stated result.",
                    "Stop and restore the safe state.")),
        ],
        Question: question);
}
