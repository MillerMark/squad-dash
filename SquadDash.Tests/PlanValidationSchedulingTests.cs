using System.Text.Json;
using NUnit.Framework;

namespace SquadDash.Tests;

/// <summary>
/// Tests for validation scheduling, prompt building, result parsing, durable restart behavior,
/// and stale-attempt handling.
/// </summary>
[TestFixture]
internal sealed class PlanValidationSchedulingTests
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    // ─── Prompt Building ─────────────────────────────────────────────────────────

    [Test]
    public void ValidationPrompt_IncludesAssertionsAndPlanObjective()
    {
        var plan = MakePlanWithReadyValidation();
        var validation = plan.Validations![0];

        var prompt = PlanValidationPromptBuilder.Build(plan, validation, "abc1234");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("`delegate_roster_agent`"));
            Assert.That(prompt, Does.Contain("`agent_handle` set to `fact-checker`"));
            Assert.That(prompt, Does.Contain("Do not use the generic `task` tool"));
        });

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("Validation Assignment"));
            Assert.That(prompt, Does.Contain("Plan Objective"));
            Assert.That(prompt, Does.Contain(plan.Title));
            Assert.That(prompt, Does.Contain(plan.Summary));
            Assert.That(prompt, Does.Contain(validation.Title));
            Assert.That(prompt, Does.Contain(validation.ValidationId));
            Assert.That(prompt, Does.Contain("Assertions to Evaluate"));
            Assert.That(prompt, Does.Contain("A produces the declared output."));
            Assert.That(prompt, Does.Contain("abc1234"));
            Assert.That(prompt, Does.Contain(PlanValidationResultParser.Marker));
            Assert.That(prompt, Does.Contain("Do not create any commits"));
            Assert.That(prompt, Does.Contain("Verity Cross"));
            Assert.That(prompt, Does.Contain("roster `fact-checker` utility agent"));
            Assert.That(prompt, Does.Contain("`delegate_roster_agent`"));
            Assert.That(prompt, Does.Contain("`agent_handle` set to `fact-checker`"));
            Assert.That(prompt, Does.Not.Contain("using the CLI's `general-purpose` agent type"));
            Assert.That(prompt, Does.Contain("Do not perform the validation yourself"));
            Assert.That(prompt, Does.Contain("human approval checkpoint"));
            Assert.That(prompt, Does.Contain("\"description\": \"what this observation proves\""));
            Assert.That(prompt, Does.Contain("at least one assertionEvidence item must be false"));
            Assert.That(prompt, Does.Contain("Only the passed outcome may have every assertionEvidence item set to true"));
        });
    }

    [Test]
    public void ValidationPrompt_IncludesAcceptedTaskOutputs()
    {
        var plan = MakePlanWithReadyValidation();
        var validation = plan.Validations![0];

        var prompt = PlanValidationPromptBuilder.Build(plan, validation, "abc1234");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("Accepted Task Outputs"));
            Assert.That(prompt, Does.Contain("T1"));
            Assert.That(prompt, Does.Contain("contract-a"));
        });
    }

    [Test]
    public void ValidationPrompt_IncludesVerificationCommands()
    {
        var validation = new PlanValidationNode(
            "V1", "Validate", "Validate A", ["T1"], ["T2"],
            ["Works."], ["contract-a"], "evidence", ["dotnet test", "dotnet build"], true,
            PlanValidationStatus.Ready);
        var plan = MakePlan(validation);

        var prompt = PlanValidationPromptBuilder.Build(plan, validation, "abc1234");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("Verification Commands"));
            Assert.That(prompt, Does.Contain("`dotnet test`"));
            Assert.That(prompt, Does.Contain("`dotnet build`"));
        });
    }

    [Test]
    public void ValidationPrompt_IncludesScopedHumanProofEvidenceForCommandValidationRerun()
    {
        var validation = new PlanValidationNode(
            "V1", "Validate", "Validate A", ["T1"], ["T2"],
            ["A produces the declared output."], ["contract-a"],
            "command", ["dotnet test"], true,
            PlanValidationStatus.Ready);
        var proofRequirement = new PlanTaskProofRequirement(
            "observe-output",
            "human-observation",
            "Observe the output in the running application.",
            "Does the output appear in the running application?",
            HumanVerificationAccessMode.DirectlyReachable);
        var approvedProofGate = new PlanApprovalGate(
            "V1-HUMAN-PROOF", "Review human proof.", ["T1"], ["T2"],
            PlanGateStatus.Approved,
            ResolvedAt: DateTimeOffset.UtcNow,
            PlanRevision: "rev",
            PresentationAnchor: "validation:V1",
            ResolvedBy: "MillerMark",
            ProofRequirements: [proofRequirement],
            ProofEvidence:
            [
                new PlanTaskProofEvidence(
                    "observe-output",
                    "human-observation",
                    "MillerMark confirmed the output appears.")
            ]);
        var unrelatedProofGate = new PlanApprovalGate(
            "V2-HUMAN-PROOF", "Review other proof.", ["T1"], ["T2"],
            PlanGateStatus.Approved,
            PresentationAnchor: "validation:V2",
            ProofRequirements: [proofRequirement],
            ProofEvidence:
            [
                new PlanTaskProofEvidence(
                    "observe-output",
                    "human-observation",
                    "Unrelated proof should not appear.")
            ]);
        var plan = MakePlan(validation) with
        {
            ApprovalGates = [approvedProofGate, unrelatedProofGate],
        };

        var prompt = PlanValidationPromptBuilder.Build(plan, validation, "abc1234");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("## Human Proof Checkpoints"));
            Assert.That(prompt, Does.Contain("V1-HUMAN-PROOF"));
            Assert.That(prompt, Does.Contain("status: `approved`; reviewer: `MillerMark`"));
            Assert.That(prompt, Does.Contain("Human evidence (human-observation): MillerMark confirmed the output appears."));
            Assert.That(prompt, Does.Not.Contain("V2-HUMAN-PROOF"));
            Assert.That(prompt, Does.Not.Contain("Unrelated proof should not appear."));
        });
    }

    [Test]
    public void CompactPlanContext_IncludesCompletedTasksAndOutputs()
    {
        var plan = MakePlanWithReadyValidation();

        var context = PlanValidationPromptBuilder.BuildCompactPlanContext(plan);

        Assert.Multiple(() =>
        {
            Assert.That(context, Does.Contain("Accepted Task Outputs"));
            Assert.That(context, Does.Contain("T1"));
            Assert.That(context, Does.Contain("Task A completed"));
            Assert.That(context, Does.Contain("contract-a"));
        });
    }

    [Test]
    public void CompactPlanContext_HandlesNoCompletedTasks()
    {
        var plan = new Plan(
            "P1", "rev", PlanSource.TasksJson, PlanLifecycleStatus.Executing,
            "Plan", "feature/plan", "Summary",
            [new PlanTask("T1", "A", "A", [], "high", PlanTaskStatus.Pending)],
            [],
            new PlanProgress(0, 1), new PlanTimestamps(DateTimeOffset.UtcNow));

        var context = PlanValidationPromptBuilder.BuildCompactPlanContext(plan);

        Assert.That(context, Does.Contain("No tasks have been completed yet"));
    }

    // ─── Result Parsing ──────────────────────────────────────────────────────────

    [Test]
    public void Parser_AcceptsValidPassedResult()
    {
        const string response = """
            Some preamble text.

            PLAN_VALIDATION_RESULT_JSON:
            {
              "validationId": "V1",
              "planId": "P1",
              "passed": true,
              "summary": "All assertions verified.",
              "assertionEvidence": [
                { "assertion": "A produces the declared output.", "passed": true, "evidence": "File exports.ts contains the expected interface." }
              ],
              "validatedCommit": "abc1234"
            }
            """;

        Assert.That(PlanValidationResultParser.TryParse(response, out var result, out var error), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(error, Is.Null);
            Assert.That(result!.ValidationId, Is.EqualTo("V1"));
            Assert.That(result.PlanId, Is.EqualTo("P1"));
            Assert.That(result.Passed, Is.True);
            Assert.That(result.Summary, Is.EqualTo("All assertions verified."));
            Assert.That(result.AssertionEvidence, Has.Count.EqualTo(1));
            Assert.That(result.AssertionEvidence[0].Assertion, Is.EqualTo("A produces the declared output."));
            Assert.That(result.AssertionEvidence[0].Passed, Is.True);
            Assert.That(result.ValidatedCommit, Is.EqualTo("abc1234"));
        });
    }

    [Test]
    public void Parser_AcceptsFailedResult()
    {
        const string response = """
            PLAN_VALIDATION_RESULT_JSON:
            {
              "validationId": "V1",
              "planId": "P1",
              "passed": false,
              "summary": "Assertion failed.",
              "assertionEvidence": [
                { "assertion": "A produces output.", "passed": false, "evidence": "No export found." }
              ]
            }
            """;

        Assert.That(PlanValidationResultParser.TryParse(response, out var result, out _), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(result!.Passed, Is.False);
            Assert.That(result.ValidatedCommit, Is.Null);
            Assert.That(result.AssertionEvidence[0].Passed, Is.False);
        });
    }

    [Test]
    public void Parser_DerivesChecklistDescriptionFromAtomicQuestion_WhenLegacySchemaOmitsIt()
    {
        const string response = """
            PLAN_VALIDATION_RESULT_JSON:
            {
              "validationId": "V1",
              "planId": "P1",
              "passed": false,
              "outcome": "needs-human-proof",
              "summary": "Automated evidence passed; one live observation remains.",
              "assertionEvidence": [
                { "assertion": "A produces the declared output.", "passed": false, "evidence": "Requires human observation." }
              ],
              "humanProofRequirements": [
                {
                  "requirementId": "observe-output",
                  "proofType": "human-observation",
                  "title": "Running application output",
                  "question": "Does the output appear in the running application?",
                  "accessMode": "directly-reachable"
                }
              ],
              "validatedCommit": "abc1234"
            }
            """;

        Assert.That(PlanValidationResultParser.TryParse(response, out var result, out var error), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(error, Is.Null);
            Assert.That(result!.HumanProofRequirements, Has.Count.EqualTo(1));
            Assert.That(result.HumanProofRequirements![0].Description,
                Is.EqualTo("Does the output appear in the running application?"));
            Assert.That(PlanValidationEvidencePolicy.Validate(
                MakePlanWithReadyValidation().Validations![0], result), Is.Null);
        });
    }

    [Test]
    public void ResultContractPolicy_ReportsAllScopeMismatchesForOneRepair()
    {
        var validation = MakePlanWithReadyValidation().Validations![0];
        var result = new PlanValidationResultPayload(
            "WRONG-VALIDATION",
            "WRONG-PLAN",
            true,
            "All assertions verified.",
            [new PlanAssertionEvidence(
                "A produces the declared output.",
                true,
                "")],
            ValidatedCommit: null,
            Outcome: PlanValidationResultPayload.PassedOutcome);

        var error = PlanValidationResultContractPolicy.Validate(
            "P1", "V1", validation, result);

        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain("planId must be 'P1'"));
            Assert.That(error, Does.Contain("validationId must be 'V1'"));
            Assert.That(error, Does.Contain("empty assertion evidence"));
            Assert.That(error, Does.Contain("did not identify the commit"));
        });
    }

    [Test]
    public void Parser_TrimsCorrelationIdentityWithoutChangingCase()
    {
        const string response = """
            PLAN_VALIDATION_RESULT_JSON:
            {
              "validationId": " V1 ",
              "planId": " P1 ",
              "passed": true,
              "summary": " All assertions verified. ",
              "assertionEvidence": [
                { "assertion": "A produces the declared output.", "passed": true, "evidence": "Found." }
              ],
              "validatedCommit": " abc1234 "
            }
            """;

        Assert.That(PlanValidationResultParser.TryParse(response, out var result, out var error), Is.True, error);
        Assert.Multiple(() =>
        {
            Assert.That(result!.ValidationId, Is.EqualTo("V1"));
            Assert.That(result.PlanId, Is.EqualTo("P1"));
            Assert.That(result.ValidatedCommit, Is.EqualTo("abc1234"));
        });
    }

    [Test]
    public void Parser_RejectsMissingAssertionEvidence()
    {
        const string response = """
            PLAN_VALIDATION_RESULT_JSON:
            {
              "validationId": "V1",
              "planId": "P1",
              "passed": true,
              "summary": "All good.",
              "assertionEvidence": []
            }
            """;

        Assert.That(PlanValidationResultParser.TryParse(response, out _, out var error), Is.False);
        Assert.That(error, Does.Contain("assertion evidence"));
    }

    [Test]
    public void Parser_RejectsMissingMarker()
    {
        const string response = "Just some text without a validation result.";

        Assert.That(PlanValidationResultParser.TryParse(response, out _, out var error), Is.False);
        Assert.That(error, Does.Contain("PLAN_VALIDATION_RESULT_JSON"));
    }

    [Test]
    public void Parser_RejectsMissingSummary()
    {
        const string response = """
            PLAN_VALIDATION_RESULT_JSON:
            {
              "validationId": "V1",
              "planId": "P1",
              "passed": true,
              "summary": "",
              "assertionEvidence": [
                { "assertion": "A", "passed": true, "evidence": "B" }
              ]
            }
            """;

        Assert.That(PlanValidationResultParser.TryParse(response, out _, out var error), Is.False);
        Assert.That(error, Does.Contain("summary"));
    }

    [Test]
    public void Parser_ReportsAllMissingRequiredFieldsForOneRepair()
    {
        const string response = """
            PLAN_VALIDATION_RESULT_JSON:
            {
              "validationId": "",
              "planId": "",
              "passed": false,
              "summary": "",
              "assertionEvidence": []
            }
            """;

        Assert.That(PlanValidationResultParser.TryParse(response, out _, out var error), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain("validationId is required"));
            Assert.That(error, Does.Contain("planId is required"));
            Assert.That(error, Does.Contain("summary is required"));
            Assert.That(error, Does.Contain("assertionEvidence must contain"));
        });
    }

    [Test]
    public void Parser_AcceptsMultipleAssertions()
    {
        const string response = """
            PLAN_VALIDATION_RESULT_JSON:
            {
              "validationId": "V1",
              "planId": "P1",
              "passed": true,
              "summary": "All verified.",
              "assertionEvidence": [
                { "assertion": "First assertion.", "passed": true, "evidence": "Evidence 1." },
                { "assertion": "Second assertion.", "passed": true, "evidence": "Evidence 2." },
                { "assertion": "Third assertion.", "passed": false, "evidence": "Failed evidence." }
              ],
              "validatedCommit": "def5678"
            }
            """;

        Assert.That(PlanValidationResultParser.TryParse(response, out var result, out _), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(result!.AssertionEvidence, Has.Count.EqualTo(3));
            Assert.That(result.AssertionEvidence[2].Passed, Is.False);
        });
    }

    // ─── Restart & Durable State ─────────────────────────────────────────────────

    [Test]
    public void ActiveLoopExecutionState_PersistsValidationFields()
    {
        var state = new ActiveLoopExecutionState(
            "/loop", "filter",
            DecomposeGroupId: "P1",
            DecomposeRevision: "rev1",
            ActiveValidationId: "V1",
            ValidationRepairCount: 1,
            ValidationRepairReason: " missing envelope ",
            ValidationProviderRetryCount: 1,
            ValidationProviderFailureReason: " provider exited ");

        var normalized = ActiveLoopExecutionState.Normalize(state);

        Assert.Multiple(() =>
        {
            Assert.That(normalized, Is.Not.Null);
            Assert.That(normalized!.ActiveValidationId, Is.EqualTo("V1"));
            Assert.That(normalized.ValidationRepairCount, Is.EqualTo(1));
            Assert.That(normalized.ValidationRepairReason, Is.EqualTo("missing envelope"));
            Assert.That(normalized.ValidationProviderRetryCount, Is.EqualTo(1));
            Assert.That(normalized.ValidationProviderFailureReason, Is.EqualTo("provider exited"));
        });
    }

    [Test]
    public void ActiveLoopExecutionState_NormalizesEmptyValidationId()
    {
        var state = new ActiveLoopExecutionState(
            "/loop", "filter",
            DecomposeGroupId: "P1",
            DecomposeRevision: "rev1",
            ActiveValidationId: "  ",
            ValidationRepairCount: 2);

        var normalized = ActiveLoopExecutionState.Normalize(state);

        Assert.Multiple(() =>
        {
            Assert.That(normalized!.ActiveValidationId, Is.Null);
            Assert.That(normalized.ValidationRepairCount, Is.EqualTo(2));
        });
    }

    [Test]
    public void ActiveLoopExecutionState_RoundTripsValidationFields()
    {
        var state = new ActiveLoopExecutionState(
            "/loop", "filter",
            DecomposeGroupId: "P1",
            DecomposeRevision: "rev1",
            ActiveValidationId: "V1",
            ValidationRepairCount: 1,
            ValidationRepairReason: "missing envelope",
            ValidationProviderRetryCount: 1,
            ValidationProviderFailureReason: "provider exited");

        var json = JsonSerializer.Serialize(state);
        var deserialized = JsonSerializer.Deserialize<ActiveLoopExecutionState>(json, ReadOptions);
        var normalized = ActiveLoopExecutionState.Normalize(deserialized);

        Assert.Multiple(() =>
        {
            Assert.That(normalized!.ActiveValidationId, Is.EqualTo("V1"));
            Assert.That(normalized.ValidationRepairCount, Is.EqualTo(1));
            Assert.That(normalized.ValidationRepairReason, Is.EqualTo("missing envelope"));
            Assert.That(normalized.ValidationProviderRetryCount, Is.EqualTo(1));
            Assert.That(normalized.ValidationProviderFailureReason, Is.EqualTo("provider exited"));
            Assert.That(normalized.DecomposeGroupId, Is.EqualTo("P1"));
        });
    }

    [Test]
    public void ActiveLoopExecutionState_LegacyWithoutValidationFields_DeserializesWithDefaults()
    {
        // Simulate a persisted state from before validation fields were added
        const string json = """
            {
              "LoopPath": "/loop",
              "FilterText": "filter",
              "DecomposeGroupId": "P1",
              "DecomposeRevision": "rev1"
            }
            """;

        var deserialized = JsonSerializer.Deserialize<ActiveLoopExecutionState>(json, ReadOptions);
        var normalized = ActiveLoopExecutionState.Normalize(deserialized);

        Assert.Multiple(() =>
        {
            Assert.That(normalized!.ActiveValidationId, Is.Null);
            Assert.That(normalized.ValidationRepairCount, Is.EqualTo(0));
            Assert.That(normalized.ValidationProviderRetryCount, Is.EqualTo(0));
            Assert.That(normalized.ValidationProviderFailureReason, Is.Null);
        });
    }

    // ─── Stale Attempt ───────────────────────────────────────────────────────────

    [Test]
    public void StaleValidation_CanBeReScheduled_AfterRereadiness()
    {
        // Start with a passed validation using task IDs that match the plan
        var validation = new PlanValidationNode(
            "V1", "Verify", "Verify A", ["T1"], ["T2"],
            ["A is correct."], [], "evidence", [], true,
            PlanValidationStatus.Passed,
            Summary: "All good.",
            Evidence: ["evidence1"],
            ValidatedCommit: "abc1234");
        var plan = MakePlan(validation);

        // Mark stale (e.g., prerequisite reworked)
        plan = PlanStoreUpdater.ApplyValidationStale(plan, "V1", "Prerequisite A was reworked.");
        Assert.That(plan.Validations![0].Status, Is.EqualTo(PlanValidationStatus.Stale));

        // Stale can be re-readied (T1 is Complete, so readiness triggers)
        plan = PlanStoreUpdater.ApplyReadyValidations(plan);
        Assert.That(plan.Validations![0].Status, Is.EqualTo(PlanValidationStatus.Ready));

        // Re-ready validation can be scheduled
        var next = PlanValidationScheduler.SelectNextSchedulable(plan);
        Assert.That(next, Is.Not.Null);
        Assert.That(next!.ValidationId, Is.EqualTo("V1"));
    }

    [Test]
    public void StaleValidation_BlocksDownstream_UntilRepassed()
    {
        var validation = new PlanValidationNode(
            "V1", "Verify", "Verify A", ["T1"], ["T2"],
            ["A is correct."], [], "evidence", [], true,
            PlanValidationStatus.Stale);
        var plan = MakePlan(validation);

        var blocked = PlanValidationScheduler.ComputeBlockedTaskIds(plan);

        Assert.That(blocked, Is.Not.Empty);
        Assert.That(blocked, Does.Contain("T2"));
    }

    [Test]
    public void ValidationScheduler_NoReadyValidation_ReturnsNull()
    {
        var validation = new PlanValidationNode(
            "V1", "Verify", "Verify A", ["A"], ["B"],
            ["A is correct."], [], "evidence", [], true,
            PlanValidationStatus.Pending);
        var plan = new Plan(
            "P1", "rev", PlanSource.TasksJson, PlanLifecycleStatus.Executing,
            "Plan", "feature/plan", "Summary",
            [
                new PlanTask("A", "A", "A", [], "high", PlanTaskStatus.Pending),
                new PlanTask("B", "B", "B", ["A"], "high", PlanTaskStatus.Pending),
            ],
            [],
            new PlanProgress(0, 2), new PlanTimestamps(DateTimeOffset.UtcNow),
            Validations: [validation]);

        var next = PlanValidationScheduler.SelectNextSchedulable(plan);

        Assert.That(next, Is.Null);
    }

    [Test]
    public void ValidationScheduler_DetectsInProgressValidation()
    {
        var validation = new PlanValidationNode(
            "V1", "Verify", "Verify A", ["A"], ["B"],
            ["A is correct."], [], "evidence", [], true,
            PlanValidationStatus.Validating,
            StartedAt: DateTimeOffset.UtcNow);
        var plan = MakePlan(validation);

        Assert.Multiple(() =>
        {
            Assert.That(PlanValidationScheduler.IsValidationInProgress(plan), Is.True);
            var inProgress = PlanValidationScheduler.GetInProgressValidation(plan);
            Assert.That(inProgress, Is.Not.Null);
            Assert.That(inProgress!.ValidationId, Is.EqualTo("V1"));
        });
    }

    [Test]
    public void ValidationScheduler_NoValidation_InProgress_ReturnsFalse()
    {
        var plan = MakePlanWithReadyValidation();

        Assert.Multiple(() =>
        {
            Assert.That(PlanValidationScheduler.IsValidationInProgress(plan), Is.False);
            Assert.That(PlanValidationScheduler.GetInProgressValidation(plan), Is.Null);
        });
    }

    // ─── Validation Does Not Produce Commits ─────────────────────────────────────

    [Test]
    public void ValidationPrompt_ExplicitlyForbidsCommits()
    {
        var plan = MakePlanWithReadyValidation();
        var validation = plan.Validations![0];

        var prompt = PlanValidationPromptBuilder.Build(plan, validation, "abc1234");

        Assert.That(prompt, Does.Contain("must NOT create"));
    }

    // ─── Repair Prompt ───────────────────────────────────────────────────────────

    [Test]
    public void RepairPrompt_IncludesExpectedFields()
    {
        var plan = MakePlanWithReadyValidation();
        var validation = plan.Validations![0];
        var prompt = PlanValidationRepairPrompt.Build(
            plan, validation, "no result returned", "abc1234");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain(plan.PlanId));
            Assert.That(prompt, Does.Contain(validation.ValidationId));
            Assert.That(prompt, Does.Contain("no result returned"));
            Assert.That(prompt, Does.Contain(PlanValidationResultParser.Marker));
            Assert.That(prompt, Does.Contain("Do NOT create any commits"));
            Assert.That(prompt, Does.Contain("exactly 1 assertionEvidence item"));
            Assert.That(prompt, Does.Contain("A produces the declared output."));
            Assert.That(prompt, Does.Contain("abc1234"));
            Assert.That(prompt, Does.Contain(
                "must contain requirementId, proofType, title, description, question,"));
            Assert.That(prompt, Does.Contain("requirementId must be lowercase and hyphenated"));
            Assert.That(prompt, Does.Contain("at least one assertionEvidence item must"));
            Assert.That(prompt, Does.Contain("Only the passed outcome may have every assertionEvidence item set to true"));
        });
    }

    // ─── Task Blocking Integration ───────────────────────────────────────────────

    [Test]
    public void ValidationBlocking_UnionsWithGateBlocking()
    {
        var validation = new PlanValidationNode(
            "V1", "Verify", "Verify A", ["A"], ["C"],
            ["A is correct."], [], "evidence", [], true,
            PlanValidationStatus.Ready);
        var gate = new PlanApprovalGate(
            "G1", "Approve B", ["B"], ["D"],
            PlanGateStatus.Pending);
        var plan = new Plan(
            "P1", "rev", PlanSource.TasksJson, PlanLifecycleStatus.Executing,
            "Plan", "feature/plan", "Summary",
            [
                new PlanTask("A", "A", "A", [], "high", PlanTaskStatus.Complete),
                new PlanTask("B", "B", "B", [], "high", PlanTaskStatus.Complete),
                new PlanTask("C", "C", "C", ["A"], "high", PlanTaskStatus.Pending),
                new PlanTask("D", "D", "D", ["B"], "high", PlanTaskStatus.Pending),
            ],
            [gate],
            new PlanProgress(2, 4), new PlanTimestamps(DateTimeOffset.UtcNow),
            Validations: [validation]);

        var validationBlocked = PlanValidationScheduler.ComputeBlockedTaskIds(plan);
        var gateBlocked = ApprovalGateReadinessEvaluator.ComputeAllBlockedTaskIds(plan);

        Assert.Multiple(() =>
        {
            Assert.That(validationBlocked, Does.Contain("C"));
            Assert.That(gateBlocked, Does.Contain("D"));
        });
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────────

    private static Plan MakePlanWithReadyValidation()
    {
        var validation = new PlanValidationNode(
            "V1", "Verify Contract", "Verify A produces what B consumes.",
            ["T1"], ["T2"],
            ["A produces the declared output."],
            ["contract-a"],
            "evidence", [], true,
            PlanValidationStatus.Ready);
        return MakePlan(validation);
    }

    private static Plan MakePlan(PlanValidationNode validation)
    {
        return new Plan(
            "P1", "rev", PlanSource.TasksJson, PlanLifecycleStatus.Executing,
            "Integration Plan", "feature/plan", "Verify cross-task integration contracts.",
            [
                new PlanTask("T1", "Task A", "Create A", [], "high", PlanTaskStatus.Complete,
                    CompletionSummary: "Task A completed",
                    Commit: "aaa1111",
                    Outputs: [new PlanTaskOutput("contract-a", "Public contract produced by A")]),
                new PlanTask("T2", "Task B", "Use A", ["T1"], "high", PlanTaskStatus.Pending,
                    Inputs: ["contract-a"]),
            ],
            [],
            new PlanProgress(1, 2), new PlanTimestamps(DateTimeOffset.UtcNow),
            Validations: [validation]);
    }
}
