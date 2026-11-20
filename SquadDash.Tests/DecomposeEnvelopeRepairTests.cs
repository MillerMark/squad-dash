using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
public class DecomposeEnvelopeRepairTests
{
    // ── TryParse: valid input ──────────────────────────────────────────────────

    [Test]
    public void TryParse_ValidComplete_ReturnsTrue()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId": "g1",
              "taskId": "t1",
              "revision": "r1",
              "status": "complete",
              "commit": "abc1234",
              "summary": "did the work",
              "remainingWork": [],
              "verification": { "status": "passed", "command": "dotnet test", "summary": "all pass" }
            }
            """;
        Assert.That(DecomposeStepResultParser.TryParse(text, out var result, out var error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.GroupId, Is.EqualTo("g1"));
    }

    [Test]
    public void TryParse_BareObjectNormalizesNullCollectionsAndStatusCasing()
    {
        var text = """
            ```json
            {
              "groupId": "g1", "taskId": "t1", "revision": "r1",
              "status": " Complete ", "commit": "abc1234", "summary": "did the work",
              "remainingWork": null, "deferredWork": null,
              "verification": { "status": "Passed", "command": "dotnet test", "summary": "all pass" }
            }
            ```
            """;

        var parsed = DecomposeStepResultParser.TryParse(text, out var result, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.True, error);
            Assert.That(result!.Status, Is.EqualTo("complete"));
            Assert.That(result.RemainingWork, Is.Empty);
            Assert.That(result.DeferredWork, Is.Empty);
            Assert.That(result.Verification!.Status, Is.EqualTo("passed"));
        });
    }

    [Test]
    public void TryParse_DeferredWorkRequiresNamedOwner()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId": "g1", "taskId": "t1", "revision": "r1", "status": "complete",
              "commit": "abc1234", "summary": "did the work", "remainingWork": [],
              "deferredWork": [{"requirement":"Later wiring","reason":"Later task","ownerTaskIds":[]}],
              "verification": { "status": "passed", "command": "dotnet test", "summary": "all pass" }
            }
            """;

        Assert.That(DecomposeStepResultParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Does.Contain("at least one named owner task"));
    }

    [Test]
    public void TryParse_ProofEvidenceWithDetailInsteadOfSummary_ReportsSchemaError()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId": "g1", "taskId": "t1", "revision": "r1", "status": "complete",
              "commit": "abc1234", "summary": "did the work", "remainingWork": [],
              "verification": { "status": "passed", "command": "dotnet test", "summary": "all pass" },
              "proofEvidence": [
                { "requirementId": "build", "proofType": "build", "detail": "0 errors" }
              ]
            }
            """;

        Assert.That(DecomposeStepResultParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Is.EqualTo("Proof evidence requires requirementId, proofType, and summary."));
    }

    [Test]
    public void TryParse_MissingGroupId_ReturnsFalse()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "taskId": "t1",
              "revision": "r1",
              "status": "complete",
              "commit": "abc1234",
              "summary": "did the work",
              "remainingWork": [],
              "verification": { "status": "passed", "command": "dotnet test", "summary": "all pass" }
            }
            """;
        Assert.That(DecomposeStepResultParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Is.Not.Null);
    }

    [Test]
    public void TryParse_MissingSummary_ReturnsFalse()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId": "g1",
              "taskId": "t1",
              "revision": "r1",
              "status": "complete",
              "commit": "abc1234",
              "remainingWork": [],
              "verification": { "status": "passed", "command": "dotnet test", "summary": "all pass" }
            }
            """;
        Assert.That(DecomposeStepResultParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Is.Not.Null);
    }

    [Test]
    public void TryParse_CompleteStatusWithoutCommit_ReturnsFalse()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId": "g1",
              "taskId": "t1",
              "revision": "r1",
              "status": "complete",
              "summary": "did the work",
              "remainingWork": [],
              "verification": { "status": "passed", "command": "dotnet test", "summary": "all pass" }
            }
            """;
        Assert.That(DecomposeStepResultParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Is.Not.Null);
    }

    [Test]
    public void TryParse_CompleteStatusWithoutPassedVerification_ReturnsFalse()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId": "g1",
              "taskId": "t1",
              "revision": "r1",
              "status": "complete",
              "commit": "abc1234",
              "summary": "did the work",
              "remainingWork": [],
              "verification": { "status": "failed", "command": "dotnet test", "summary": "some fail" }
            }
            """;
        Assert.That(DecomposeStepResultParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Is.Not.Null);
    }

    [Test]
    public void TryParse_PartialStatusWithoutRemainingWork_ReturnsFalse()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId": "g1",
              "taskId": "t1",
              "revision": "r1",
              "status": "partial",
              "summary": "did some work",
              "remainingWork": []
            }
            """;
        Assert.That(DecomposeStepResultParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Is.Not.Null);
    }

    [Test]
    public void TryParse_MalformedJson_ReturnsFalse()
    {
        var text = "DECOMPOSE_STEP_RESULT_JSON:\n{ this is not valid json }";
        Assert.That(DecomposeStepResultParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Is.Not.Null);
    }

    [Test]
    public void TryParse_StringContinuation_ReportsPreciseSchemaPath()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId":"g1", "taskId":"t1", "revision":"r1",
              "status":"partial", "summary":"some work finished",
              "completedWork":["implemented the safe portion"],
              "remainingWork":["finish validation"],
              "continuation":"retry-current-task"
            }
            """;

        Assert.That(DecomposeStepResultParser.TryParse(text, out _, out var error), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain("required schema"));
            Assert.That(error, Does.Contain("$.continuation"));
            Assert.That(error, Does.Not.Contain("did not contain a valid"));
            Assert.That(DecomposeStepResultParser.TryReadStatus(text), Is.EqualTo("partial"));
        });
    }

    [Test]
    public void TryReadStatus_InvalidTypedEnvelope_PreservesFailedStatusForRepair()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId":"g1", "taskId":"t1", "revision":"r1",
              "status":"failed", "summary":"blocked",
              "remainingWork":["resolve blocker"],
              "continuation":"human-required"
            }
            """;

        Assert.That(DecomposeStepResultParser.TryReadStatus(text), Is.EqualTo("failed"));
    }

    [Test]
    public void TryParse_NullInput_ReturnsFalse()
    {
        Assert.That(DecomposeStepResultParser.TryParse(null, out _, out var error), Is.False);
        Assert.That(error, Is.Not.Null);
    }

    // ── RepairPrompt: content checks ──────────────────────────────────────────

    [Test]
    public void RepairPrompt_ContainsGroupId()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build("my-group", "t1", "r1", "test reason");
        Assert.That(prompt, Does.Contain("my-group"));
    }

    [Test]
    public void RepairPrompt_ContainsTaskId()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build("g1", "my-task", "r1", "test reason");
        Assert.That(prompt, Does.Contain("my-task"));
    }

    [Test]
    public void RepairPrompt_ContainsRevision()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build("g1", "t1", "my-revision", "test reason");
        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("my-revision"));
            Assert.That(prompt, Does.Contain("authoritative current revision `my-revision`"));
            Assert.That(prompt, Does.Contain("Do not reuse a revision from earlier conversation or review context"));
        });
    }

    [Test]
    public void RepairPrompt_ContainsReason()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build("g1", "t1", "r1", "the specific reason");
        Assert.That(prompt, Does.Contain("the specific reason"));
    }

    [Test]
    public void RepairPrompt_NoNewCommit_OffersEvidenceBackedVerifiedNoOp()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1", "t1", "r1", "The step reported completion without creating a new commit.",
            envelopeWasPresent: true);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("\"completionKind\": \"verified-no-op\""));
            Assert.That(prompt, Does.Contain("\"commit\": null"));
            Assert.That(prompt, Does.Contain("\"evaluatedCommit\""));
            Assert.That(prompt, Does.Contain("\"noOpEvidence\""));
            Assert.That(prompt, Does.Contain("do not claim verified-no-op"));
            Assert.That(prompt, Does.Contain("independent Fact Checker"));
        });
    }

    [Test]
    public void RepairPrompt_SchemaInvalid_ExplainsCorrectionWithoutRepeatingWork()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1",
            "t1",
            "r1",
            "Proof evidence requires requirementId, proofType, and summary.",
            envelopeWasPresent: true);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("did not match the required schema"));
            Assert.That(prompt, Does.Contain("Proof evidence requires requirementId, proofType, and summary."));
            Assert.That(prompt, Does.Contain("Correct every listed validation error in one response"));
            Assert.That(prompt, Does.Contain("Do not re-run any tools"));
            Assert.That(prompt, Does.Contain("`completionKind` is only valid when `status` is `complete`"));
            Assert.That(prompt, Does.Contain("For `partial` or `failed`, omit `completionKind`"));
        });
    }

    [Test]
    public void RepairPrompt_MultipleValidationErrors_RequestsOneCompleteCorrection()
    {
        var errors = DecomposeStepResultContractDiagnostics.Combine(
        [
            "Proof evidence requires requirementId, proofType, and summary.",
            "Task EYE returned empty evidence for eye-profile-compatibility.",
        ])!;

        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1", "t1", "r1", errors,
            envelopeWasPresent: true);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("correct every item listed"));
            Assert.That(prompt, Does.Contain("Correct every listed validation error in one response"));
            Assert.That(prompt, Does.Contain("Proof evidence requires requirementId, proofType, and summary."));
            Assert.That(prompt, Does.Contain("Task EYE returned empty evidence for eye-profile-compatibility."));
        });
    }

    [Test]
    public void RepairPrompt_TypedViolation_ProvidesFieldSpecificPatchAndChangedVariantRule()
    {
        var violation = new DecomposeStepResultViolation(
            DecomposeStepResultViolationCode.NoOpFieldsOnChangedResult,
            "noOpEvidence is only valid for a verified-no-op result.",
            "/noOpEvidence",
            "remove from the changed result");

        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1", "t1", "r1", violation.Message,
            envelopeWasPresent: true,
            violations: [violation]);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("JSON-Patch semantics"));
            Assert.That(prompt, Does.Contain("`/noOpEvidence`: remove"));
            Assert.That(prompt, Does.Contain("a `changed` object uses `commit`"));
            Assert.That(prompt, Does.Not.Contain("independent Fact Checker"));
        });
    }

    [Test]
    public void RepairPrompt_GenericSchemaRepair_PreservesExecutionAttemptWithoutAgentExecutions()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1",
            "t1",
            "r1",
            "completionKind is only valid for a complete result.",
            envelopeWasPresent: true,
            executionAttemptId: "attempt-generic",
            previousStatus: "failed");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("\"executionAttemptId\": \"attempt-generic\""));
            Assert.That(prompt, Does.Not.Contain("\"agentExecutions\":"));
            Assert.That(prompt, Does.Contain("Preserve the `executionAttemptId` field shown in the corrected envelope"));
            Assert.That(prompt, Does.Contain("Do not add `agentExecutions` unless the corrected envelope schema above includes it"));
            Assert.That(prompt, Does.Contain("\"status\": \"failed\""));
            Assert.That(prompt, Does.Not.Contain("\"completionKind\":"));
            Assert.That(prompt, Does.Contain("Do not re-run tools"));
        });
    }

    [Test]
    public void RepairPrompt_StringContinuation_ShowsRequiredObjectWithoutChangingPartialToComplete()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1",
            "t1",
            "r1",
            "The DECOMPOSE_STEP_RESULT_JSON: payload did not match the required schema. Path: $.continuation",
            envelopeWasPresent: true,
            previousStatus: "partial");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("\"status\": \"partial\""));
            Assert.That(prompt, Does.Contain("\"continuation\": {"));
            Assert.That(prompt, Does.Contain("\"action\": \"retry-current-task\""));
            Assert.That(prompt, Does.Contain("\"originTaskId\": \"t1\""));
            Assert.That(prompt, Does.Contain("never a string"));
            Assert.That(prompt, Does.Not.Contain("\"status\": \"complete\""));
        });
    }

    [Test]
    public void TryParse_ChangedResultWithMirroredEvaluatedCommit_IsCanonicalized()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId":"g1", "taskId":"t1", "revision":"r1",
              "status":"complete", "completionKind":"changed",
              "commit":"abc1234", "evaluatedCommit":"abc1234",
              "summary":"done", "remainingWork":[],
              "verification":{"status":"passed","command":"test","summary":"passed"}
            }
            """;

        var parsed = DecomposeStepResultParser.TryParse(text, out var result, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.True, error);
            Assert.That(result!.Commit, Is.EqualTo("abc1234"));
            Assert.That(result.EvaluatedCommit, Is.Null);
            Assert.That(result.CompletionKind, Is.EqualTo(DecomposeStepCompletionKind.Changed));
        });
    }

    [Test]
    public void TryParse_ChangedResultWithMirroredNoOpMetadata_IsCanonicalized()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId":"g1", "taskId":"t1", "revision":"r1",
              "status":"complete", "completionKind":"changed",
              "commit":"abc1234", "evaluatedCommit":"abc1234",
              "summary":"done", "remainingWork":[],
              "noOpEvidence":[{"requirement":"R","observation":"O","locations":["src/A.cs"]}],
              "verification":{"status":"passed","command":"test","summary":"passed"}
            }
            """;

        var parsed = DecomposeStepResultParser.TryParse(text, out var result, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.True, error);
            Assert.That(result!.Commit, Is.EqualTo("abc1234"));
            Assert.That(result.EvaluatedCommit, Is.Null);
            Assert.That(result.NoOpEvidence, Is.Null);
            Assert.That(result.CompletionKind, Is.EqualTo(DecomposeStepCompletionKind.Changed));
        });
    }

    [Test]
    public void ParseDetailed_InvalidSchema_RetainsCandidateAndTypedViolations()
    {
        var text = """
            DECOMPOSE_STEP_RESULT_JSON:
            {
              "completionKind":"changed", "commit":"abc1234", "summary":"done",
              "remainingWork":[],
              "verification":{"status":"passed","command":"test","summary":"passed"}
            }
            """;

        var outcome = DecomposeStepResultParser.ParseDetailed(
            text, "g1", "t1", "r1", "attempt-1");

        Assert.Multiple(() =>
        {
            Assert.That(outcome.IsValid, Is.False);
            Assert.That(outcome.Candidate, Is.Not.Null);
            Assert.That(outcome.Candidate!.GroupId, Is.EqualTo("g1"));
            Assert.That(outcome.Candidate.ExecutionAttemptId, Is.EqualTo("attempt-1"));
            Assert.That(outcome.Violations.Select(item => item.Code),
                Does.Contain(DecomposeStepResultViolationCode.InvalidStatus));
            Assert.That(outcome.Canonicalizations, Has.Count.GreaterThanOrEqualTo(4));
        });
    }

    [Test]
    public void RepairPrompt_VerificationOnlySchemaRepair_DoesNotSuggestChangedCommit()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1",
            "t1",
            "r1",
            "Proof evidence requires requirementId, proofType, and summary.",
            envelopeWasPresent: true,
            executionAttemptId: "attempt-verification",
            verificationOnly: true);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("\"completionKind\": \"verified-no-op\""));
            Assert.That(prompt, Does.Contain("\"commit\": null"));
            Assert.That(prompt, Does.Contain("\"executionAttemptId\": \"attempt-verification\""));
            Assert.That(prompt, Does.Not.Contain("\"completionKind\": \"changed\""));
        });
    }

    [Test]
    public void RepairPrompt_AssignedSchemaRepair_PreservesExecutionAttemptWrapUp()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1",
            "t1",
            "r1",
            "Proof evidence requires requirementId, proofType, and summary.",
            envelopeWasPresent: true,
            executionAttemptId: "attempt-123",
            assignments: [new DecomposedAgentAssignment("brucebanner", "QA")]);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("\"executionAttemptId\": \"attempt-123\""));
            Assert.That(prompt, Does.Contain("\"agentExecutions\":"));
            Assert.That(prompt, Does.Contain("\"requestedAgent\":\"brucebanner\""));
            Assert.That(prompt, Does.Contain("\"actualPrimaryAgent\":\"brucebanner\""));
            Assert.That(prompt, Does.Contain("already has host-observed completion for brucebanner"));
            Assert.That(prompt, Does.Contain("will reject the repair if they are omitted or changed"));
        });
    }

    [Test]
    public void RepairPrompt_AssignedVerifiedNoOpRepair_PreservesExecutionAttemptWrapUp()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1",
            "t1",
            "r1",
            "The step reported completion without creating a new commit.",
            envelopeWasPresent: true,
            executionAttemptId: "attempt-456",
            assignments:
            [
                new DecomposedAgentAssignment("brucebanner", "QA"),
                new DecomposedAgentAssignment("shuri", "AiGen"),
            ]);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("\"completionKind\": \"verified-no-op\""));
            Assert.That(prompt, Does.Contain("\"executionAttemptId\": \"attempt-456\""));
            Assert.That(prompt, Does.Contain("\"requestedAgent\":\"brucebanner\""));
            Assert.That(prompt, Does.Contain("\"requestedAgent\":\"shuri\""));
            Assert.That(prompt, Does.Contain("Preserve the `executionAttemptId` and `agentExecutions` fields"));
        });
    }

    [Test]
    public void RepairPrompt_GenericVerifiedNoOpRepair_PreservesExecutionAttemptWithoutAgentExecutions()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1",
            "t1",
            "r1",
            "The step reported completion without creating a new commit.",
            envelopeWasPresent: true,
            executionAttemptId: "attempt-generic");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("\"completionKind\": \"verified-no-op\""));
            Assert.That(prompt, Does.Contain("\"executionAttemptId\": \"attempt-generic\""));
            Assert.That(prompt, Does.Not.Contain("\"agentExecutions\":"));
            Assert.That(prompt, Does.Contain("Preserve the `executionAttemptId` field shown in the corrected envelope"));
        });
    }

    [Test]
    public void RepairPrompt_UnresolvableCommit_AllowsOnlyReadOnlyHeadLookup()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.Build(
            "g1",
            "t1",
            "r1",
            "Git validation failed: fatal: Needed a single revision.",
            envelopeWasPresent: true);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("The reported commit did not resolve"));
            Assert.That(prompt, Does.Contain("git rev-parse --short HEAD"));
            Assert.That(prompt, Does.Contain("do not inspect or change any files"));
            Assert.That(prompt, Does.Not.Contain("Do not re-run any tools"));
        });
    }

    [Test]
    public void ProofEvidenceCorrection_ShowsActualResultSchemaWithRequiredSummary()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.BuildProofEvidenceCorrection(
        [
            new DecomposedTaskProofRequirement(
                "modelprof-build-007",
                "build",
                "Project builds without errors."),
        ]);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("\"requirementId\":\"modelprof-build-007\""));
            Assert.That(prompt, Does.Contain("\"proofType\":\"build\""));
            Assert.That(prompt, Does.Contain("\"summary\":"));
            Assert.That(prompt, Does.Contain("`summary` is required"));
            Assert.That(prompt, Does.Not.Contain("\"description\":"));
            Assert.That(prompt, Does.Not.Contain("\"detail\":"));
            Assert.That(prompt, Does.Not.Contain("\"passed\":"));
        });
    }

    [Test]
    public void InboxLinkCorrection_ReEmitsDeliveryWithoutRepeatingImplementation()
    {
        var prompt = DecomposeEnvelopeRepairPrompt.BuildInboxLinkCorrection(
            "Resolved path did not exist: C:\\repo\\Package\\Plugins\\Sample.sln");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("INBOX_MESSAGE_JSON or INBOX_MESSAGE_JSON_FILE"));
            Assert.That(prompt, Does.Contain("authoritative opened-project workspace root"));
            Assert.That(prompt, Does.Contain("never use a SquadDash session"));
            Assert.That(prompt, Does.Contain("use its absolute path"));
            Assert.That(prompt, Does.Contain("Confirm each resolved file or folder exists"));
            Assert.That(prompt, Does.Contain("Do not repeat implementation work"));
            Assert.That(prompt, Does.Contain("Correct every error below"));
            Assert.That(prompt, Does.Contain("approval-check:requirement-id"));
            Assert.That(prompt, Does.Contain("Return all corrections together"));
        });
    }
}
