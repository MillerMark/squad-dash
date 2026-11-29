namespace SquadDash.Tests;

[TestFixture]
internal sealed class TranscriptTextUtilitiesTests {

    [TestCase("TASKS_JSON")]
    [TestCase("TASKS_JSON:")]
    public void BuildProtocolJsonClipboardText_IncludesOneProtocolMarkerColon(string marker) {
        var result = TranscriptTextUtilities.BuildProtocolJsonClipboardText(
            marker,
            "{\n  \"groupId\": \"CALC-20260806\"\n}");

        Assert.That(result, Is.EqualTo(
            $"TASKS_JSON:{Environment.NewLine}{{\n  \"groupId\": \"CALC-20260806\"\n}}"));
    }

    [Test]
    public void FormatThinkingText_SuffixSplit_FusesSpaceSeparatedSuffixes() {
        // The SuffixSplitRegex removes whitespace between a 4+-letter root and a recognised
        // grammatical suffix, repairing thinking-text that arrives with spurious mid-word spaces.
        Assert.Multiple(() => {
            Assert.That(TranscriptTextUtilities.FormatThinkingText("comput ing"),    Is.EqualTo("computing"));
            Assert.That(TranscriptTextUtilities.FormatThinkingText("organiz ation"), Is.EqualTo("organization"));
            Assert.That(TranscriptTextUtilities.FormatThinkingText("nation ality"),  Is.EqualTo("nationality"));
            Assert.That(TranscriptTextUtilities.FormatThinkingText("manage ment"),   Is.EqualTo("management"));
            // Short roots (< 4 letters) must not be fused.
            Assert.That(TranscriptTextUtilities.FormatThinkingText("go ing"),        Is.EqualTo("go ing"));
        });
    }

    [Test]
    public void SanitizeResponseText_InlineInboxSentinelMention_DoesNotStripText() {
        const string text = "The parser only accepts a bare `INBOX_MESSAGE_JSON:` line at the end.";

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.EqualTo(text));
    }

    [Test]
    public void SanitizeResponseText_BacktickInlineWithJson_DoesNotStripOrLeaveOrphanBacktick() {
        // An inline code span like `INBOX_MESSAGE_JSON: { "from": "argus-weld" }` is NOT a real
        // block — it should be left fully intact, not stripped to a lone backtick.
        const string text = "See this example: `INBOX_MESSAGE_JSON: { \"from\": \"argus-weld\" }` for details.";

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.EqualTo(text));
    }

    [Test]
    public void SanitizeResponseText_BacktickInlineFollowedByTopLevelBlock_StripsOnlyBlock() {
        // When there is BOTH an inline backtick mention AND a real top-level block, only the
        // real block should be stripped. The inline mention should survive.
        const string text = """
            Example syntax: `INBOX_MESSAGE_JSON: {...}` — use this format.

            INBOX_MESSAGE_JSON:
            { "subject": "Real", "from": "argus-weld", "body": "Done", "attachments": [] }
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Does.Contain("`INBOX_MESSAGE_JSON:"));
        Assert.That(sanitized, Does.Not.Contain("\"subject\": \"Real\""));
    }

    /// <summary>
    /// Previously the parser stripped everything after a valid inbox block. It should now keep
    /// trailing visible prose while still removing the machine-readable JSON payload.
    /// </summary>
    [Test]
    public void SanitizeResponseText_CodeFencedInboxBlockWithTrailingText_PreservesTrailingText() {
        const string text = """
            Example:

            ```json
            INBOX_MESSAGE_JSON:
            { "subject": "Example", "from": "", "body": "", "attachments": [] }
            ```

            The real response continues here.
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized.ReplaceLineEndings("\n"), Is.EqualTo("""
            Example:

            The real response continues here.
            """.ReplaceLineEndings("\n")));
    }

    [Test]
    public void SanitizeResponseText_TopLevelPartialInboxBlock_StripsWhileStreaming() {
        const string text = """
            Report ready.

            INBOX_MESSAGE_JSON:
            {
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.EqualTo("Report ready."));
    }

    [Test]
    public void SanitizeResponseText_FencedInboxBlockAtEnd_StripsDeliveredPayload() {
        const string text = """
            Report ready.

            ```
            INBOX_MESSAGE_JSON:
            {
              "subject": "README report",
              "from": "argus-weld",
              "body": "Done",
              "attachments": []
            }
            ```
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.EqualTo("Report ready."));
    }

    [Test]
    public void SanitizeResponseText_TasksJsonBlock_DefersAllNarrationToValidatedHostSummary()
    {
        const string text = """
            Here is the proposed plan.

            TASKS_JSON:

            ```json
            {
              "groupId": "PLAN-20260725",
              "groupTitle": "Plan",
              "branch": "feature/plan",
              "summary": "Summary",
              "tasks": [{ "id": "PLAN-20260725-001", "description": "First", "dependsOn": [], "priority": "high" }]
            }
            ```

            This trailing explanation remains visible.
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.Empty);
    }

    [Test]
    public void SanitizeResponseText_PartialTopLevelTasksJson_StripsWhileStreaming()
    {
        const string text = "Plan ready.\n\nTASKS_JSON:\n{\n  \"groupId\": \"PLAN-20260725\",";
        Assert.That(TranscriptTextUtilities.SanitizeResponseText(text), Is.Empty);
    }

    [Test]
    public void SanitizeResponseText_DecomposeStepResult_StripsHostPayload()
    {
        const string text = """
            Implemented and verified the assigned step.

            DECOMPOSE_STEP_RESULT_JSON:
            {"groupId":"PLAN-20260725","taskId":"PLAN-20260725-001","revision":"abc",
             "status":"complete","commit":"abcdef1","summary":"Done","remainingWork":[],
             "verification":{"status":"passed","command":"dotnet test","summary":"Passed"}}
            """;

        Assert.That(
            TranscriptTextUtilities.SanitizeResponseText(text),
            Is.EqualTo("Implemented and verified the assigned step."));
    }

    [Test]
    public void SanitizeResponseText_UnmarkedStepResultFence_StripsHostPayload()
    {
        const string text = """
            Step 4 is ready for acceptance.

            ```json
            {
              "status": "complete",
              "completionKind": "changed",
              "groupId": "WORKSTREAMS-20261027",
              "taskId": "WORKSTREAMS-20261027-004",
              "revision": "c8c27e6864d8d337",
              "commit": "f7c287c54a74d47eb0f3087a2f559fbbdb2f34d3",
              "deferredWork": []
            }
            ```

            Human-readable follow-up remains visible.
            """;

        Assert.That(
            TranscriptTextUtilities.SanitizeResponseText(text).ReplaceLineEndings("\n"),
            Is.EqualTo("Step 4 is ready for acceptance.\n\nHuman-readable follow-up remains visible."));
    }

    [Test]
    public void NamedProtocolFences_AreExtractedButNeverRenderedInTranscript()
    {
        const string text = """
            Step 14a is complete.

            ```DECOMPOSE_STEP_RESULT_JSON
            {
              "groupId": "PLAN-20260725",
              "taskId": "PLAN-20260725-001",
              "status": "complete"
            }
            ```

            ```APPROVAL_GROUP_JSON
            {
              "groupId": "PLAN-20260725",
              "approved": true
            }
            ```
            """;

        var blocks = TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(text);
        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.Multiple(() =>
        {
            Assert.That(sanitized, Is.EqualTo("Step 14a is complete."));
            Assert.That(
                TranscriptTextUtilities.SanitizeResponseText(sanitized),
                Is.EqualTo("Step 14a is complete."),
                "Hydrating an already-saved transcript must not reveal protocol JSON.");
            Assert.That(blocks, Has.Count.EqualTo(1));
            Assert.That(blocks[0].Marker, Is.EqualTo("DECOMPOSE_STEP_RESULT_JSON"));
            Assert.That(blocks[0].Json, Does.Contain("PLAN-20260725-001"));
        });
    }

    [Test]
    public void SimilarNamedFence_IsNotMistakenForProtocolPayload()
    {
        const string text = """
            Example:

            ```DECOMPOSE_STEP_RESULT_JSON_EXAMPLE
            { "groupId": "not-a-result" }
            ```
            """;

        Assert.Multiple(() =>
        {
            Assert.That(
                TranscriptTextUtilities.SanitizeResponseText(text).ReplaceLineEndings("\n"),
                Is.EqualTo(text.ReplaceLineEndings("\n")));
            Assert.That(TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(text), Is.Empty);
        });
    }

    [Test]
    public void SanitizeResponseText_InlineDecomposeStepResult_StripsAcceptedHostPayload()
    {
        const string text = """
            I’m starting the fresh attempt now. DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId": "MODELPROF-20260810",
              "taskId": "MODELPROF-20260810-005",
              "revision": "abc",
              "status": "failed",
              "summary": "The provider launch failed.",
              "remainingWork": []
            }
            """;

        Assert.That(
            TranscriptTextUtilities.SanitizeResponseText(text),
            Is.EqualTo("I’m starting the fresh attempt now."));
    }

    [Test]
    public void InspectableProtocolJson_InlineDecomposeStepResult_IsRetainedAsMetadata()
    {
        const string text = """
            I’m starting the fresh attempt now. DECOMPOSE_STEP_RESULT_JSON:
            { "groupId": "MODELPROF-20260810", "summary": "Failed" }
            """;

        var blocks = TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(text);

        Assert.Multiple(() => {
            Assert.That(blocks, Has.Count.EqualTo(1));
            Assert.That(blocks[0].Marker, Is.EqualTo("DECOMPOSE_STEP_RESULT_JSON"));
            Assert.That(blocks[0].Json, Does.Contain("MODELPROF-20260810"));
        });
    }

    [Test]
    public void SanitizeResponseText_InlineCodeDecomposeMarker_RemainsVisible()
    {
        const string text = "Explain `DECOMPOSE_STEP_RESULT_JSON: { \"groupId\": \"example\" }` to the user.";

        Assert.That(TranscriptTextUtilities.SanitizeResponseText(text), Is.EqualTo(text));
    }

    [Test]
    public void InspectableProtocolJson_RetainsStrippedPayloadAsMetadata()
    {
        const string text = """
            Implemented and verified the assigned step.

            DECOMPOSE_STEP_RESULT_JSON:
            {
              "groupId": "PLAN-20260725",
              "summary": "A closing brace inside a string: } is preserved"
            }
            """;

        var blocks = TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(text);

        Assert.Multiple(() =>
        {
            Assert.That(blocks, Has.Count.EqualTo(1));
            Assert.That(blocks[0].Marker, Is.EqualTo("DECOMPOSE_STEP_RESULT_JSON"));
            Assert.That(blocks[0].Json, Does.Contain("\"groupId\": \"PLAN-20260725\""));
            Assert.That(blocks[0].Json, Does.Contain("A closing brace inside a string: } is preserved"));
        });
    }

    [Test]
    public void SanitizeResponseText_PlanValidationResult_StripsPayloadAndPreservesAssessment()
    {
        const string text = """
            All three assertions passed.

            PLAN_VALIDATION_RESULT_JSON:
            {
              "validationId": "PLAN-VAL-003",
              "planId": "PLAN-001",
              "passed": true,
              "summary": "Ready for the live soak.",
              "assertionEvidence": [
                { "assertion": "Build passes.", "passed": true, "evidence": "0 errors." }
              ],
              "validatedCommit": "98353d5755d1406d52a013e9024684457c4e73c5"
            }
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);
        var protocolBlocks = TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(text);

        Assert.Multiple(() =>
        {
            Assert.That(sanitized, Is.EqualTo("All three assertions passed."));
            Assert.That(protocolBlocks, Is.Empty,
                "Host-consumed validation JSON must not become a copyable transcript card.");
            Assert.That(
                TranscriptTextUtilities.ShouldRenderProtocolJsonIndicator("PLAN_VALIDATION_RESULT_JSON"),
                Is.False,
                "Previously persisted validation envelopes must also stay hidden after restart.");
        });
    }

    [Test]
    public void SanitizeResponseText_HidesVerificationUnavailableProtocolResponse()
    {
        var text = PlanTaskVerificationRetryPolicy.UnavailableResultMarker +
                   "\n<system_notification>internal retry notice</system_notification>";

        Assert.That(TranscriptTextUtilities.SanitizeResponseText(text), Is.Empty);
    }

    [Test]
    public void SanitizeResponseText_PreservesExplanatoryMentionOfVerificationUnavailableToken()
    {
        var text = "Diagnostic documentation mentions `" +
                   PlanTaskVerificationRetryPolicy.UnavailableResultMarker + "` as an example.";

        Assert.That(TranscriptTextUtilities.SanitizeResponseText(text), Is.EqualTo(text));
    }

    [Test]
    public void SanitizeResponseText_HiddenVerdictSurvivesAdjacentChannelsAndLaterMarkerMention()
    {
        var text = "Review recovered.\n\n" +
                   "PLAN_TASK_VERIFICATION_JSON:\n" +
                   "{\"planId\":\"PLAN-001\",\"verdict\":\"accepted\"}\n\n" +
                   "<system_notification>{\"notification\":\"Recovered.\"}</system_notification>\n\n" +
                   "HOST_COMMAND_JSON:\n[{\"command\":\"stop_loop\"}]\n\n" +
                   "The literal `PLAN_TASK_VERIFICATION_JSON:` marker was used above.";

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.Multiple(() =>
        {
            Assert.That(sanitized, Does.Contain("Review recovered."));
            Assert.That(sanitized, Does.Contain("literal `PLAN_TASK_VERIFICATION_JSON:` marker"));
            Assert.That(sanitized, Does.Not.Contain("\"planId\""));
            Assert.That(sanitized, Does.Not.Contain("HOST_COMMAND_JSON"));
            Assert.That(sanitized, Does.Not.Contain("system_notification"));
        });
    }

    [Test]
    public void SanitizeResponseText_LaterMalformedDuplicateDoesNotExposeEarlierHiddenVerdict()
    {
        var text = "Review recovered.\n\n" +
                   "PLAN_TASK_VERIFICATION_JSON:\n" +
                   "{\"planId\":\"PLAN-001\",\"verdict\":\"accepted\"}\n\n" +
                   "PLAN_TASK_VERIFICATION_JSON:\n{\"planId\":\"truncated\"";

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.EqualTo("Review recovered."));
    }

    [Test]
    public void FormatThinkingText_PreservesParagraphsListsAndIndentation() {
        const string text = "First paragraph.\r\n\r\nI need to add:\r\n  - `afterTaskIds`: value\r\n  - `beforeTaskIds`: value";

        var result = TranscriptTextUtilities.FormatThinkingText(text);

        Assert.That(result, Is.EqualTo(
            "First paragraph.\n\nI need to add:\n  - `afterTaskIds`: value\n  - `beforeTaskIds`: value"));
    }

    [TestCase("a.b.c")]
    [TestCase("System.Text.Json")]
    [TestCase("Foo.Bar")]
    [TestCase("`System.Text.Json`")]
    [TestCase("```csharp\nSystem.Text.Json\n```")]
    [TestCase("Giving a direct instruction to proceed.So I should respond.")]
    public void FormatThinkingText_PreservesDottedText(string text)
    {
        var result = TranscriptTextUtilities.FormatThinkingText(text);

        Assert.That(result, Is.EqualTo(text));
    }

    [Test]
    public void SanitizeResponseText_PartialPlanValidationResult_HidesStreamingPayload()
    {
        const string text = "Validation complete.\n\nPLAN_VALIDATION_RESULT_JSON:\n{\n  \"validationId\": \"V1\",";

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.EqualTo("Validation complete."));
    }

    [Test]
    public void SanitizeResponseText_HumanProofCoverageEnvelope_IsHiddenWithTrailingProse()
    {
        const string text = """
            Internal assessment complete.

            PLAN_HUMAN_PROOF_COVERAGE_JSON:
            {"checkId":"check-1","candidateHash":"abc","status":"ready","summary":"Ready.","issues":[]}

            The host will present the validated plan.
            """;

        Assert.Multiple(() =>
        {
            Assert.That(
                TranscriptTextUtilities.SanitizeResponseText(text).ReplaceLineEndings("\n"),
                Is.EqualTo("Internal assessment complete.\n\nThe host will present the validated plan."));
            Assert.That(TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(text), Is.Empty);
            Assert.That(
                TranscriptTextUtilities.ShouldRenderProtocolJsonIndicator(
                    "PLAN_HUMAN_PROOF_COVERAGE_JSON"),
                Is.False,
                "Persisted proof-coverage envelopes must remain hidden after restart.");
        });
    }

    [Test]
    public void SanitizeResponseText_PartialHumanProofCoverageEnvelope_HidesStreamingPayload()
    {
        const string text = "Checking coverage.\n\nPLAN_HUMAN_PROOF_COVERAGE_JSON:\n{\n  \"checkId\": \"check-1\",";

        Assert.That(
            TranscriptTextUtilities.SanitizeResponseText(text),
            Is.EqualTo("Checking coverage."));
    }

    [Test]
    public void SanitizeResponseText_FencedHumanProofCoverageEnvelope_RemovesFenceAndPayload()
    {
        const string text = """
            Checking coverage.

            ```json
            PLAN_HUMAN_PROOF_COVERAGE_JSON:
            {"checkId":"check-1","candidateHash":"abc","status":"ready","summary":"Ready.","issues":[]}
            ```

            Finished.
            """;

        Assert.That(
            TranscriptTextUtilities.SanitizeResponseText(text).ReplaceLineEndings("\n"),
            Is.EqualTo("Checking coverage.\n\nFinished."));
    }

    [Test]
    public void SanitizeResponseText_PlanGateResponse_StripsPayloadAndPreservesVisibleText()
    {
        const string text = """
            The requested correction is understood.

            PLAN_GATE_RESPONSE_JSON:
            {"planId":"PLAN-1","gateId":"GATE-1","revision":"rev","requestVersion":2,
             "disposition":"request-rework","taskIds":["TASK-1"],"instructions":"Wire the runtime."}
            """;

        Assert.That(
            TranscriptTextUtilities.SanitizeResponseText(text),
            Is.EqualTo("The requested correction is understood."));
    }

    [Test]
    public void SanitizeResponseText_PartialPlanGateResponse_HidesStreamingPayload()
    {
        const string text = "Classifying the requested correction.\n\nPLAN_GATE_RESPONSE_JSON:\n{\n  \"planId\": \"PLAN-1\",";

        Assert.That(
            TranscriptTextUtilities.SanitizeResponseText(text),
            Is.EqualTo("Classifying the requested correction."));
    }

    [Test]
    public void SanitizeResponseText_PlanRecoveryAssessment_StripsCompleteAndStreamingPayloads()
    {
        const string complete = """
            Recovery evidence assessed.

            PLAN_RECOVERY_ASSESSMENT_JSON:
            { "planId": "PLAN-1", "classification": "partial", "remainingWork": ["Wire it."] }

            The recovery workflow will continue.
            """;
        const string streaming =
            "Recovery evidence assessed.\n\nPLAN_RECOVERY_ASSESSMENT_JSON:\n{\n  \"planId\": \"PLAN-1\",";

        Assert.Multiple(() =>
        {
            Assert.That(
                TranscriptTextUtilities.SanitizeResponseText(complete).ReplaceLineEndings("\n"),
                Is.EqualTo("Recovery evidence assessed.\n\nThe recovery workflow will continue."));
            Assert.That(
                TranscriptTextUtilities.SanitizeResponseText(streaming),
                Is.EqualTo("Recovery evidence assessed."));
        });
    }

    [Test]
    public void SanitizeResponseText_PlanReviewActivity_StripsPayloadAndPreservesVisibleText()
    {
        const string response = """
            I adjusted the completion footer while leaving the plan paused.

            PLAN_REVIEW_ACTIVITY_JSON:
            {"planId":"PLAN-1","revision":"rev","activity":"manual-correction","taskIds":["TASK-1"],"summary":"Adjusted footer."}
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(response);

        Assert.Multiple(() =>
        {
            Assert.That(sanitized, Is.EqualTo(
                "I adjusted the completion footer while leaving the plan paused."));
            Assert.That(sanitized, Does.Not.Contain("PLAN_REVIEW_ACTIVITY_JSON"));
        });
    }

    [Test]
    public void SanitizeResponseText_InlinePlanRecoveryAssessment_StripsPayloadAndKeepsJsonInspectable()
    {
        const string text = "Review complete. PLAN_RECOVERY_ASSESSMENT_JSON:\n" +
            "{ \"planId\": \"PLAN-1\", \"classification\": \"complete\" }";

        var blocks = TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(text);

        Assert.Multiple(() =>
        {
            Assert.That(TranscriptTextUtilities.SanitizeResponseText(text), Is.EqualTo("Review complete."));
            Assert.That(blocks, Has.Count.EqualTo(1));
            Assert.That(blocks[0].Marker, Is.EqualTo("PLAN_RECOVERY_ASSESSMENT_JSON"));
            Assert.That(blocks[0].Json, Does.Contain("\"classification\": \"complete\""));
        });
    }

    [Test]
    public void SanitizeResponseText_RecoveryOptionsAndGateApproval_StripsHostPayloads()
    {
        const string recoveryOptions = """
            Recovery choices prepared.

            PLAN_RECOVERY_OPTIONS_JSON:
            { "planId": "PLAN-1", "actions": [{ "action": "resume", "label": "Resume" }] }
            """;
        const string gateApproval = """
            Approval recorded.

            PLAN_GATE_APPROVAL_JSON:
            { "planId": "PLAN-1", "gateId": "GATE-1", "approved": true }
            """;

        Assert.Multiple(() =>
        {
            Assert.That(TranscriptTextUtilities.SanitizeResponseText(recoveryOptions),
                Is.EqualTo("Recovery choices prepared."));
            Assert.That(TranscriptTextUtilities.SanitizeResponseText(gateApproval),
                Is.EqualTo("Approval recorded."));
        });
    }

    [Test]
    public void SanitizeResponseText_PlanRevision_StripsPayloadAndKeepsJsonInspectable()
    {
        const string text = "Revision proposed.\n\nPLAN_REVISION_JSON:\n" +
            "{ \"planId\": \"PLAN-1\", \"baseRevision\": \"rev-1\", \"summary\": \"Change step 7\", " +
            "\"revisedPlan\": { \"groupId\": \"PLAN-1\" } }";

        var blocks = TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(text);

        Assert.Multiple(() =>
        {
            Assert.That(TranscriptTextUtilities.SanitizeResponseText(text), Is.EqualTo("Revision proposed."));
            Assert.That(blocks, Has.Count.EqualTo(1));
            Assert.That(blocks[0].Marker, Is.EqualTo("PLAN_REVISION_JSON"));
            Assert.That(blocks[0].Json, Does.Contain("Change step 7"));
        });
    }

    [Test]
    public void SanitizeResponseText_UnifiedPlanReviewResponse_StripsPayloadAndPreservesVisibleText()
    {
        const string text = """
            The requested amendment is ready for host processing.

            PLAN_REVIEW_RESPONSE_JSON:
            {"planId":"PLAN-1","gateId":"GATE-1","revision":"rev","requestVersion":2,
             "action":"add-amendment","taskIds":["TASK-1"],"title":"Add fixture","instructions":"Wire it."}
            """;

        Assert.That(
            TranscriptTextUtilities.SanitizeResponseText(text),
            Is.EqualTo("The requested amendment is ready for host processing."));
    }

    [Test]
    public void SanitizeResponseText_TaskPlanFileTransport_StripsCompleteAndStreamingPayloads()
    {
        const string complete = """
            Submitting the plan proposal now.

            TASKS_JSON_FILE:
            {"path":".squad/tmp/agent-artifacts/plan.json","sha256":"abc"}
            """;
        const string streaming = "Submitting the plan proposal now.\n\nTASKS_JSON_FILE:\n{\"path\":";

        Assert.Multiple(() =>
        {
            Assert.That(TranscriptTextUtilities.SanitizeResponseText(complete), Is.Empty);
            Assert.That(TranscriptTextUtilities.SanitizeResponseText(streaming), Is.Empty);
        });
    }

    [Test]
    public void SanitizeResponseText_StagedPlanRevision_UsesDistinctInspectableMarker()
    {
        const string text = "Staged correction proposed.\n\nSTAGED_PLAN_REVISION_JSON:\n" +
            "{ \"groupId\": \"PLAN-1\", \"baseRevision\": \"rev-1\", \"summary\": \"Change step 7\", " +
            "\"operations\": [{ \"op\": \"updateTask\", \"targetId\": \"PLAN-1-007\", " +
            "\"patch\": { \"title\": \"Changed\" } }] }";

        var blocks = TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(text);

        Assert.Multiple(() =>
        {
            Assert.That(TranscriptTextUtilities.SanitizeResponseText(text),
                Is.EqualTo("Staged correction proposed."));
            Assert.That(blocks, Has.Count.EqualTo(1));
            Assert.That(blocks[0].Marker, Is.EqualTo("STAGED_PLAN_REVISION_JSON"));
            Assert.That(blocks[0].Json, Does.Contain("updateTask"));
        });
    }

    [Test]
    public void SanitizeResponseText_InlinePlanRevisionMarker_StripsAcceptedPayloadAndKeepsJsonInspectable()
    {
        const string text = "Doing this myself. PLAN_REVISION_JSON:\n" +
            "{ \"planId\": \"PLAN-1\", \"baseRevision\": \"rev-1\", \"summary\": \"Change step 7\", " +
            "\"operations\": [{ \"op\": \"updatePlan\", \"patch\": { \"summary\": \"Changed\" } }] }";

        var blocks = TranscriptTextUtilities.ExtractInspectableProtocolJsonBlocks(text);

        Assert.Multiple(() =>
        {
            Assert.That(TranscriptTextUtilities.SanitizeResponseText(text), Is.EqualTo("Doing this myself."));
            Assert.That(blocks, Has.Count.EqualTo(1));
            Assert.That(blocks[0].Marker, Is.EqualTo("PLAN_REVISION_JSON"));
            Assert.That(blocks[0].Json, Does.Contain("operations"));
        });
    }

    [Test]
    public void SanitizeResponseText_FencedTasksJsonExample_RemainsVisible()
    {
        const string text = """
            Example only:
            ```json
            TASKS_JSON:
            { "groupId": "PLAN-20260725" }
            ```
            """;
        Assert.That(TranscriptTextUtilities.SanitizeResponseText(text).ReplaceLineEndings("\n"), Is.EqualTo(text.ReplaceLineEndings("\n")));
    }

    [Test]
    public void SanitizeResponseText_InboxMessageJsonFileBlock_StripsDeliveredPayload() {
        const string text = """
            Report ready.

            INBOX_MESSAGE_JSON_FILE:
            { "path": ".squad/tmp/agent-artifacts/inbox.json" }
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.EqualTo("Report ready."));
    }

    [Test]
    public void SanitizeResponseText_MultipleInboxMessageJsonFileBlocks_StripsEveryPayload()
    {
        const string text = """
            Reports ready.

            INBOX_MESSAGE_JSON_FILE:
            { "path": ".squad/tmp/agent-artifacts/lyra.json" }

            INBOX_MESSAGE_JSON_FILE:
            { "path": ".squad/tmp/agent-artifacts/vesper.json" }
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.EqualTo("Reports ready."));
    }

    [Test]
    public void SanitizeResponseText_TopLevelApprovalGroupBlock_StripsFromDisplay() {
        const string text = """
            Committed: abc1234

            APPROVAL_GROUP_JSON:
            {"sha":"abc1234","group":"UI Polish"}
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.EqualTo("Committed: abc1234"));
    }

    [Test]
    public void SanitizeResponseText_ApprovalGroupBlockWithTrailingText_StripsMachineBlock() {
        const string text = """
            Committed: abc1234

            APPROVAL_GROUP_JSON:
            {"sha":"abc1234","group":"UI Polish"}

            trailing accidental text
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Is.EqualTo("Committed: abc1234"));
    }

    [Test]
    public void SanitizeResponseText_ApprovalGroupBeforeQuickReplies_PreservesQuickRepliesForRenderer() {
        const string text = """
            Want CassianRook to continue, or would you like to review the code first?

            APPROVAL_GROUP_JSON:
            {"sha":"86f4988","group":"GitHub Copilot Integration"}

            QUICK_REPLIES_JSON:
            [
              {
                "label": "Continue — implement VS account provider next",
                "routeMode": "start_named_agent",
                "targetAgent": "cassian-rook",
                "reason": "CassianRook owns the AI model integration."
              }
            ]

            <system_notification>{"notification":"Copilot provider committed."}</system_notification>
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);
        var parsed = QuickReplyOptionParser.TryExtractWithMetadata(
            sanitized,
            out var body,
            out QuickReplyOptionMetadata[] options);

        Assert.That(parsed, Is.True);
        Assert.That(body, Is.EqualTo("Want CassianRook to continue, or would you like to review the code first?"));
        Assert.That(options, Has.Length.EqualTo(1));
        Assert.That(options[0].Label, Is.EqualTo("Continue — implement VS account provider next"));
        Assert.That(options[0].RouteMode, Is.EqualTo("start_named_agent"));
        Assert.That(options[0].TargetAgent, Is.EqualTo("cassian-rook"));
    }

    [Test]
    public void MergeStreamingAndFinalResponse_AppendsTail_WhenFinalStartsWithStreamedText() {
        const string streamed = "Okay, now I have everything I need to solve the problem.";
        const string final = """
            Okay, now I have everything I need to solve the problem.

            ## Findings

            The report continues with the actual analysis.
            """;

        var merged = TranscriptTextUtilities.MergeStreamingAndFinalResponse(
            streamed,
            final,
            out var tail);

        Assert.Multiple(() => {
            Assert.That(merged, Is.EqualTo(final));
            Assert.That(tail, Does.Contain("## Findings"));
        });
    }

    [Test]
    public void MergeStreamingAndFinalResponse_UsesLongerFinal_WhenStreamedTextIsIncomplete() {
        const string streamed = "Short partial opening.";
        const string final = "Full final response with more detail, but a slightly different opening.";

        var merged = TranscriptTextUtilities.MergeStreamingAndFinalResponse(
            streamed,
            final,
            out var tail);

        Assert.Multiple(() => {
            Assert.That(merged, Is.EqualTo(final));
            Assert.That(tail, Is.Null);
        });
    }

    [Test]
    public void MergeStreamingAndFinalResponse_DedupesThinkingText_WhenFinalDiffersOnlyByWhitespace() {
        // Simulates the SDK bug being fixed independently: the final reasoning block repeats
        // everything already streamed, but with natural paragraph breaks where the streamed
        // deltas only had plain spaces.
        const string streamed = "Let me look at the file structure first. Then I'll check the tests.";
        const string final = "Let me look at the file structure first.\n\nThen I'll check the tests.";

        var merged = TranscriptTextUtilities.MergeStreamingAndFinalResponse(
            streamed,
            final,
            out var tail);

        Assert.Multiple(() => {
            Assert.That(merged, Is.EqualTo(final));
            // The well-formatted final text replaces the streamed text wholesale (no distinct
            // tail chunk) — the caller is expected to swap in the merged text rather than
            // append it, so it shows exactly once instead of duplicated.
            Assert.That(tail, Is.Null);
        });
    }

    [Test]
    public void MergeStreamingAndFinalResponse_ShowsExactlyOnce_WhenStreamedAndFinalThinkingTextMatch() {
        const string streamed = "Reviewing the reconciliation logic for duplicate thinking text.";

        var merged = TranscriptTextUtilities.MergeStreamingAndFinalResponse(
            streamed,
            streamed,
            out var tail);

        Assert.Multiple(() => {
            Assert.That(merged, Is.EqualTo(streamed));
            Assert.That(tail, Is.Null);
        });
    }

    [Test]
    public void MergeStreamingAndFinalResponse_AppendsNewTail_WhenFinalThinkingTextIsGenuineContinuation() {
        const string streamed = "First I'll inspect the event handlers.";
        const string final = "First I'll inspect the event handlers. Then I'll add a reconciliation step.";

        var merged = TranscriptTextUtilities.MergeStreamingAndFinalResponse(
            streamed,
            final,
            out var tail);

        Assert.Multiple(() => {
            Assert.That(merged, Is.EqualTo(final));
            Assert.That(tail, Is.EqualTo(" Then I'll add a reconciliation step."));
        });
    }

    [Test]
    public void LooksLikeFullReasoningResend_IsFalse_ForGenuineSmallIncrementalDelta() {
        const string current = "Let me look at the file structure first. Then I'll check ";
        const string chunk = "the tests.";

        Assert.That(TranscriptTextUtilities.LooksLikeFullReasoningResend(current, chunk), Is.False);
    }

    [Test]
    public void LooksLikeFullReasoningResend_IsTrue_ForWhitespaceOnlyVariantOfWholeStreamedText() {
        const string current = "Let me look at the file structure first. Then I'll check the tests.";
        const string chunk = "Let me look at the file structure first.\n\nThen I'll check the tests.";

        Assert.That(TranscriptTextUtilities.LooksLikeFullReasoningResend(current, chunk), Is.True);
    }

    [Test]
    public void LooksLikeFullReasoningResend_IsFalse_WhenChunkIsShorterThanStreamedText() {
        const string current = "Let me look at the file structure first. Then I'll check the tests.";
        const string chunk = "Then I'll check";

        Assert.That(TranscriptTextUtilities.LooksLikeFullReasoningResend(current, chunk), Is.False);
    }

    [Test]
    public void LooksLikeFullReasoningResend_IsFalse_WhenLongerChunkDoesNotShareOpening() {
        const string current = "Let me look at the file structure first.";
        const string chunk = "Totally unrelated new reasoning that happens to be just as long as before.";

        Assert.That(TranscriptTextUtilities.LooksLikeFullReasoningResend(current, chunk), Is.False);
    }

    [Test]
    public void EnsureResponseParagraphBreak_AppendsBlankLineAfterText() {
        var builder = new System.Text.StringBuilder("Finished a sentence.");

        TranscriptTextUtilities.EnsureResponseParagraphBreak(builder);

        Assert.That(builder.ToString(), Is.EqualTo("Finished a sentence.\n\n"));
    }

    [Test]
    public void EnsureResponseParagraphBreak_CompletesSingleTrailingNewline() {
        var builder = new System.Text.StringBuilder("Finished a sentence.\n");

        TranscriptTextUtilities.EnsureResponseParagraphBreak(builder);

        Assert.That(builder.ToString(), Is.EqualTo("Finished a sentence.\n\n"));
    }

    [Test, Apartment(System.Threading.ApartmentState.STA)]
    public void GetSanitizedTurnResponseText_UsesSegmentBreaks_WhenFlatBuilderIsFused() {
        var thread = new TranscriptThreadState(
            "coordinator",
            TranscriptThreadKind.Coordinator,
            "Coordinator",
            DateTimeOffset.UtcNow);
        var turn = new TranscriptTurnView(
            thread,
            "prompt",
            DateTimeOffset.UtcNow,
            new System.Windows.Documents.Section(),
            Array.Empty<System.Windows.Documents.Block>());
        var first = new TranscriptResponseEntry(turn, 1, new System.Windows.Documents.Section());
        first.RawTextBuilder.Append("Doing this myself because it's a quick code fix with a small, well-defined scope.");
        var second = new TranscriptResponseEntry(turn, 3, new System.Windows.Documents.Section());
        second.RawTextBuilder.Append("Let me read the relevant lines from all three files:");
        turn.ResponseEntries.Add(first);
        turn.ResponseEntries.Add(second);
        turn.ResponseTextBuilder.Append("Doing this myself because it's a quick code fix with a small, well-defined scope.Let me read the relevant lines from all three files:");

        var sanitized = TranscriptTextUtilities.GetSanitizedTurnResponseText(turn);

        Assert.That(
            sanitized,
            Is.EqualTo("Doing this myself because it's a quick code fix with a small, well-defined scope.\n\nLet me read the relevant lines from all three files:"));
    }

    [Test]
    public void SanitizeResponseText_RepairsObviousFusedProseBoundaries() {
        const string text = "The fix: update the helper.Now I'll run tests.ApplyQueueTabActiveState:Now add the helper method:Committed";

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(
            sanitized,
            Is.EqualTo("The fix: update the helper. Now I'll run tests. ApplyQueueTabActiveState: Now add the helper method: Committed"));
    }

    [Test]
    public void SanitizeResponseText_DoesNotRepairInsideInlineCodeOrFencedCode() {
        const string text = """
            Keep `helper.Now` unchanged.

            ```
            ApplyQueueTabActiveState:Now
            ```

            But repair outside:Now.
            """;

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(sanitized, Does.Contain("`helper.Now`"));
        Assert.That(sanitized, Does.Contain("ApplyQueueTabActiveState:Now"));
        Assert.That(sanitized, Does.Contain("outside: Now."));
    }

    [Test]
    public void SanitizeResponseText_DoesNotRepairUrlsPathsOrNumbers() {
        const string text = "Open https://example.com/a.B and C:\\Temp\\file. Version 1.2:3 stays. Then fix:Now.";

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(text);

        Assert.That(
            sanitized,
            Is.EqualTo("Open https://example.com/a.B and C:\\Temp\\file. Version 1.2:3 stays. Then fix: Now."));
    }
}
