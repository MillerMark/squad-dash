using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceConversationStoreTests {
    private TestWorkspace _workspace = null!;
    private string _workspacePath = null!;
    private WorkspaceConversationStore _store = null!;

    [SetUp]
    public void SetUp() {
        _workspace = new TestWorkspace();
        _workspacePath = _workspace.GetPath("WpfCalc");
        Directory.CreateDirectory(_workspacePath);
        _store = new WorkspaceConversationStore(_workspace.GetPath("store"));
    }

    [TearDown]
    public void TearDown() => _workspace.Dispose();

    [Test]
    public void SaveAndLoad_CollapsesLegacyTurnSnapshotsAndMergesReportsBeforeBoundary() {
        var startedAt = DateTimeOffset.UtcNow.AddDays(-2);
        var completedAt = startedAt.AddMinutes(4);
        var firstReport = new AgentReportInfo(
            "Temporary Agent",
            _workspace.GetPath("reports", "first.md"),
            7,
            startedAt.AddMinutes(1),
            ThreadId: "thread-temporary",
            ToolCallId: "call-temporary");
        var secondReport = new AgentReportInfo(
            "Lucan Frost",
            _workspace.GetPath("reports", "second.md"),
            8,
            startedAt.AddMinutes(2));
        var partialTool = new TranscriptToolRecord(
            "call-temporary",
            new ToolTranscriptDescriptor("delegate_temporary_agent", DisplayText: "Temporary Agent"),
            "{\"prompt\":\"inspect\"}",
            startedAt.AddSeconds(5),
            null,
            "Working",
            null,
            null,
            false,
            false);
        partialTool = partialTool with {
            DetailContent = ToolTranscriptDetailContent.Build(new ToolTranscriptDetail(
                partialTool.Descriptor,
                partialTool.ArgsJson,
                partialTool.OutputText,
                partialTool.StartedAt,
                partialTool.FinishedAt,
                partialTool.ProgressText,
                partialTool.IsCompleted,
                partialTool.Success))
        };
        var partial = new TranscriptTurnRecord(
            startedAt,
            null,
            "  prompt with saved whitespace  ",
            "thinking",
            "",
            false,
            [partialTool],
            Thoughts: [new TranscriptThoughtRecord(
                "Coordinator", "thinking", TranscriptThoughtPlacement.BeforeTools) { Sequence = 1 }]) {
            AgentReports = [firstReport],
            CommentarySegments = [new TranscriptCommentaryRecord("Still working", 2, "comment-1", "Coordinator")]
        };
        var richerPartial = partial with {
            Prompt = "prompt with saved whitespace",
            AgentReports = [firstReport, secondReport]
        };
        var completed = richerPartial with {
            CompletedAt = completedAt,
            ThinkingText = "thinking\nmore",
            ResponseText = "completed response",
            Tools = [partialTool with {
                FinishedAt = completedAt.AddSeconds(-1),
                ProgressText = "Working",
                OutputText = "inspection complete",
                DetailContent = "Completed: inspection complete",
                IsCompleted = true,
                Success = true
            }],
            Thoughts = [
                new TranscriptThoughtRecord(
                    "Coordinator", "thinking", TranscriptThoughtPlacement.BeforeTools) { Sequence = 1 },
                new TranscriptThoughtRecord(
                    "Coordinator", "more", TranscriptThoughtPlacement.AfterTools) { Sequence = 3 }
            ],
            ResponseSegments = [new TranscriptResponseSegmentRecord("completed response") { Sequence = 4 }],
            HostNotices = [new TranscriptHostNoticeRecord("Saved", 5, completedAt)],
            CountsTowardsContextPressure = true
        };
        var boundary = new TranscriptTurnRecord(
            completedAt.AddMinutes(1), null, "", "", "", false, []) {
            IsSessionBoundary = true,
            SessionBoundaryStartupTime = completedAt.AddMinutes(1)
        };

        _store.Save(_workspacePath, new WorkspaceConversationState(
            "session", completedAt, "", [], [partial, richerPartial, completed, boundary]));

        var restored = _store.Load(_workspacePath);
        Assert.Multiple(() => {
            Assert.That(restored.Turns, Has.Count.EqualTo(2));
            Assert.That(restored.Turns[0].ResponseText, Is.EqualTo("completed response"));
            Assert.That(restored.Turns[0].CompletedAt, Is.EqualTo(completedAt.ToUniversalTime()));
            Assert.That(restored.Turns[0].CountsTowardsContextPressure, Is.True);
            Assert.That(restored.Turns[0].AgentReports, Has.Count.EqualTo(2));
            Assert.That(restored.Turns[0].AgentReports!.Select(report => report.ReportPath),
                Is.EqualTo(new[] { firstReport.ReportPath, secondReport.ReportPath }));
            Assert.That(restored.Turns[0].AgentReports![0].ThreadId, Is.EqualTo("thread-temporary"));
            Assert.That(restored.Turns[0].AgentReports![0].ToolCallId, Is.EqualTo("call-temporary"));
            Assert.That(restored.Turns[0].Tools.Single().IsCompleted, Is.True);
            Assert.That(restored.Turns[0].GetThoughts(), Has.Count.EqualTo(2));
            Assert.That(restored.Turns[0].GetHostNotices().Single().Text, Is.EqualTo("Saved"));
            Assert.That(restored.Turns[1].IsSessionBoundary, Is.True);
        });
    }

    [Test]
    public void SaveAndLoad_PreservesIncompleteVariantWithUniqueToolProgressAndDetail() {
        var startedAt = DateTimeOffset.UtcNow.AddHours(-4);
        var partialTool = new TranscriptToolRecord(
            "call-custom",
            new ToolTranscriptDescriptor("shell"),
            null,
            startedAt.AddSeconds(1),
            null,
            "Reached a custom checkpoint",
            null,
            "Operator-specific diagnostic detail",
            false,
            false);
        var partial = new TranscriptTurnRecord(
            startedAt, null, "same", "", "", false, [partialTool]);
        var completed = partial with {
            CompletedAt = startedAt.AddMinutes(1),
            ResponseText = "done",
            Tools = [partialTool with {
                FinishedAt = startedAt.AddSeconds(10),
                ProgressText = null,
                OutputText = "completed output",
                DetailContent = "completed detail",
                IsCompleted = true,
                Success = true
            }]
        };

        _store.Save(_workspacePath, new WorkspaceConversationState(
            "session", DateTimeOffset.UtcNow, "", [], [partial, completed]));

        var restored = _store.Load(_workspacePath).Turns;
        Assert.Multiple(() => {
            Assert.That(restored, Has.Count.EqualTo(2));
            Assert.That(restored.SelectMany(turn => turn.Tools).Select(tool => tool.ProgressText),
                Does.Contain("Reached a custom checkpoint"));
            Assert.That(restored.SelectMany(turn => turn.Tools).Select(tool => tool.DetailContent),
                Does.Contain("Operator-specific diagnostic detail"));
        });
    }

    [Test]
    public void SaveAndLoad_DoesNotCollapseConflictingCompletedLegacyTurns() {
        var startedAt = DateTimeOffset.UtcNow.AddHours(-1);
        var first = new TranscriptTurnRecord(
            startedAt, startedAt.AddMinutes(1), "same", "", "first answer", true, []);
        var second = first with {
            CompletedAt = startedAt.AddMinutes(2),
            ResponseText = "different answer"
        };

        _store.Save(_workspacePath, new WorkspaceConversationState(
            "session", DateTimeOffset.UtcNow, "", [], [first, second]));

        Assert.That(_store.Load(_workspacePath).Turns, Has.Count.EqualTo(2));
    }

    [Test]
    public void SaveAndLoad_PreservesUniqueDurableContentAcrossAmbiguousLegacyVariants() {
        var startedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var descriptor = new ToolTranscriptDescriptor("shell");
        var first = new TranscriptTurnRecord(
            startedAt,
            startedAt.AddMinutes(1),
            "same",
            "",
            "same answer",
            true,
            [new TranscriptToolRecord(
                "call-first", descriptor, null, startedAt, startedAt.AddSeconds(5), null,
                "first output", "first detail", true, true)],
            HostNotices: [new TranscriptHostNoticeRecord("first notice", 3, startedAt.AddSeconds(10))]) {
            CommentarySegments = [new TranscriptCommentaryRecord("first commentary", 2, "first", "Coordinator")]
        };
        var second = first with {
            CompletedAt = startedAt.AddMinutes(2),
            Tools = [new TranscriptToolRecord(
                "call-second", descriptor, null, startedAt, startedAt.AddSeconds(6), null,
                "second output", "second detail", true, true)],
            HostNotices = [new TranscriptHostNoticeRecord("second notice", 3, startedAt.AddSeconds(11))],
            CommentarySegments = [new TranscriptCommentaryRecord("second commentary", 2, "second", "Coordinator")]
        };

        _store.Save(_workspacePath, new WorkspaceConversationState(
            "session", DateTimeOffset.UtcNow, "", [], [first, second]));

        var restored = _store.Load(_workspacePath).Turns;
        Assert.Multiple(() => {
            Assert.That(restored, Has.Count.EqualTo(2));
            Assert.That(restored.SelectMany(turn => turn.Tools).Select(tool => tool.ToolCallId),
                Is.EquivalentTo(new[] { "call-first", "call-second" }));
            Assert.That(restored.SelectMany(turn => turn.GetCommentarySegments()).Select(item => item.Text),
                Is.EquivalentTo(new[] { "first commentary", "second commentary" }));
            Assert.That(restored.SelectMany(turn => turn.GetHostNotices()).Select(item => item.Text),
                Is.EquivalentTo(new[] { "first notice", "second notice" }));
        });
    }

    [Test]
    public void SaveAndLoad_CollapsesExactCopiesWhileRetainingConflictingVariant() {
        var startedAt = DateTimeOffset.UtcNow.AddHours(-3);
        var first = new TranscriptTurnRecord(
            startedAt, startedAt.AddMinutes(1), "same", "", "first answer", true, []);
        var duplicate = first with { CompletedAt = startedAt.AddMinutes(2) };
        var conflict = first with {
            CompletedAt = startedAt.AddMinutes(3),
            ResponseText = "first answer extended"
        };

        _store.Save(_workspacePath, new WorkspaceConversationState(
            "session", DateTimeOffset.UtcNow, "", [], [first, duplicate, conflict]));

        var restored = _store.Load(_workspacePath).Turns;
        Assert.Multiple(() => {
            Assert.That(restored, Has.Count.EqualTo(2));
            Assert.That(restored.Select(turn => turn.ResponseText),
                Is.EquivalentTo(new[] { "first answer", "first answer extended" }));
            Assert.That(restored.Single(turn => turn.ResponseText == "first answer").CompletedAt,
                Is.EqualTo(startedAt.AddMinutes(1).ToUniversalTime()));
        });
    }

    [Test]
    public void SaveAndLoad_SameReportPathWithConflictingOwnership_PreservesBothIdentities() {
        var startedAt = DateTimeOffset.UtcNow.AddHours(-3);
        var reportPath = _workspace.GetPath("reports", "shared.md");
        var first = new TranscriptTurnRecord(
            startedAt, startedAt.AddMinutes(1), "same", "", "answer", true, []) {
            AgentReports = [new AgentReportInfo(
                "Explore", reportPath, ThreadId: "thread-a", ToolCallId: "call-a")]
        };
        var duplicateWithConflictingOwnership = first with {
            CompletedAt = startedAt.AddMinutes(2),
            AgentReports = [new AgentReportInfo(
                "Explore", reportPath, ThreadId: "thread-b", ToolCallId: "call-b")]
        };

        _store.Save(_workspacePath, new WorkspaceConversationState(
            "session", DateTimeOffset.UtcNow, "", [], [first, duplicateWithConflictingOwnership]));

        var restored = _store.Load(_workspacePath).Turns;
        Assert.Multiple(() => {
            Assert.That(restored, Has.Count.EqualTo(1));
            Assert.That(restored[0].AgentReports, Has.Count.EqualTo(2));
            Assert.That(restored[0].AgentReports!.Select(report => report.ThreadId),
                Is.EquivalentTo(new[] { "thread-a", "thread-b" }));
            Assert.That(restored[0].AgentReports!.Select(report => report.ToolCallId),
                Is.EquivalentTo(new[] { "call-a", "call-b" }));
        });
    }

    [Test]
    public void SaveAndLoad_SameReportPathWithComplementaryPartialOwnership_DoesNotInventOwnerTuple() {
        var startedAt = DateTimeOffset.UtcNow.AddHours(-3);
        var reportPath = _workspace.GetPath("reports", "shared-partial.md");
        var first = new TranscriptTurnRecord(
            startedAt, startedAt.AddMinutes(1), "same", "", "answer", true, []) {
            AgentReports = [new AgentReportInfo(
                "Explore", reportPath, ThreadId: "thread-a")]
        };
        var duplicate = first with {
            CompletedAt = startedAt.AddMinutes(2),
            AgentReports = [new AgentReportInfo(
                "Explore", reportPath, ToolCallId: "call-b")]
        };

        _store.Save(_workspacePath, new WorkspaceConversationState(
            "session", DateTimeOffset.UtcNow, "", [], [first, duplicate]));

        var reports = _store.Load(_workspacePath).Turns.Single().AgentReports!;
        Assert.Multiple(() => {
            Assert.That(reports, Has.Count.EqualTo(2));
            Assert.That(reports.Any(report => report.ThreadId == "thread-a" && report.ToolCallId is null), Is.True);
            Assert.That(reports.Any(report => report.ThreadId is null && report.ToolCallId == "call-b"), Is.True);
            Assert.That(reports.Any(report => report.ThreadId == "thread-a" && report.ToolCallId == "call-b"), Is.False);
        });
    }

    [Test]
    public void SaveAndLoad_DistinctMaterializationIdsRemainDistinct() {
        var startedAt = DateTimeOffset.UtcNow.AddHours(-1);
        var first = new TranscriptTurnRecord(
            startedAt, startedAt.AddMinutes(1), "same", "", "answer", true, []) {
            MaterializationId = Guid.NewGuid()
        };
        var second = first with { MaterializationId = Guid.NewGuid() };

        _store.Save(_workspacePath, new WorkspaceConversationState(
            "session", DateTimeOffset.UtcNow, "", [], [first, second]));

        Assert.That(_store.Load(_workspacePath).Turns, Has.Count.EqualTo(2));
    }

    [TestCase(1, false, true)]
    [TestCase(4, false, true)]
    [TestCase(8, false, true)]
    [TestCase(1, true, true)]
    public void CapturedEditPatch_RoundTripsWithoutRetentionCompaction(
        int ageDays, bool oversized, bool canOpen) {
        var startedAt = DateTimeOffset.UtcNow.AddDays(-ageDays);
        var descriptor = new ToolTranscriptDescriptor("edit", DisplayText: "file.cs");
        const string patch = "--- a/file.cs\n+++ b/file.cs\n@@ -1 +1 @@\n-old\n+new";
        var output = oversized ? patch + "\n" + new string('x', 100_001) : patch;
        var tool = new TranscriptToolRecord("edit-1", descriptor, null, startedAt, startedAt.AddSeconds(1),
            null, output, null, IsCompleted: true, Success: true);
        _store.Save(_workspacePath, new WorkspaceConversationState(
            "patch-session", DateTimeOffset.UtcNow, "", [],
            [new TranscriptTurnRecord(startedAt, startedAt.AddSeconds(1), "Edit file", "", "", true, [tool])]));

        var restored = _store.Load(_workspacePath).Turns.Single().Tools.Single();
        var liveOutput = ToolTranscriptOutputLimiter.TrimForLiveTranscript(restored.Descriptor, restored.OutputText);
        var extracted = restored.CapturedEdits?.Single().UnifiedDiff ??
            ToolTranscriptFormatter.TryExtractEditUnifiedDiff(restored.Descriptor, liveOutput);

        Assert.That(extracted, canOpen ? Is.EqualTo(patch) : Is.Null);
        Assert.That(restored.OutputText, Is.Not.Null);
    }

    [Test]
    public void SaveAndLoad_RoundTripsConversationStateForWorkspace() {
        var startedAt = DateTimeOffset.UtcNow.AddDays(-2);
        var finishedAt = startedAt.AddMinutes(2);
        var expectedConfigDirectory = _store.GetSessionConfigDirectory(_workspacePath);

        var saved = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                " session-123 ",
                finishedAt,
                "line one\r\nline two",
                ["status?", "who is on the team?"],
                [
                    new TranscriptTurnRecord(
                        startedAt,
                        finishedAt,
                        "  status?  ",
                        "  Looking around the repo.  ",
                        "Ready.\r\n",
                        true,
                        [
                            new TranscriptToolRecord(
                                "tool-1",
                                new ToolTranscriptDescriptor(
                                    " powershell ",
                                    " Check git status ",
                                    " git status ",
                                    DisplayText: " status "),
                                " { \"command\": \"git status\" } ",
                                startedAt,
                                finishedAt,
                                " Still running ",
                                " Clean ",
                                " details ",
                                IsCompleted: true,
                                Success: true) {
                                ThinkingBlockSequence = 2
                            }
                        ],
                        [
                            new TranscriptThoughtRecord(" Coordinator ", " Let me inspect the repo. ", TranscriptThoughtPlacement.BeforeTools) {
                                Sequence = 1
                            },
                            new TranscriptThoughtRecord(" Coordinator ", " I have enough context to summarize. ", TranscriptThoughtPlacement.AfterTools) {
                                Sequence = 3
                            }
                        ],
                        [
                            new TranscriptResponseSegmentRecord("First streamed response segment.") {
                                Sequence = 4,
                                ProtocolJsonBlocks = [
                                    new TranscriptProtocolJsonBlock(
                                        "PLAN_TASK_RESULT_JSON",
                                        "{\"taskId\":\"PVINSPCTR-20260806-001\"}")
                                ]
                            },
                            new TranscriptResponseSegmentRecord("Second streamed response segment.") {
                                Sequence = 6
                            }
                        ],
                        [
                            new TranscriptHostNoticeRecord(
                                " Provider reported a rate limit. Throttled; retrying in 30s. ",
                                5,
                                startedAt.AddSeconds(30))
                        ])
                    {
                        PlanId = " PLAN-ROUNDTRIP ",
                        PlanWorkItemKind = " implementation ",
                        PlanWorkItemId = " TASK-ROUNDTRIP ",
                    }
                ],
                RecentSessionIds: [" session-123 ", " session-456 ", "session-123"]));

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() => {
            Assert.That(Directory.Exists(expectedConfigDirectory), Is.True);
            Assert.That(saved.SessionId, Is.EqualTo("session-123"));
            Assert.That(loaded.SessionId, Is.EqualTo("session-123"));
            Assert.That(loaded.GetRecentSessionIds(), Is.EqualTo(new[] { "session-123", "session-456" }));
            Assert.That(loaded.PromptDraft, Is.EqualTo("line one\nline two"));
            Assert.That(loaded.PromptHistory, Is.EqualTo(new[] { "status?", "who is on the team?" }));
            Assert.That(loaded.Turns, Has.Count.EqualTo(1));
            Assert.That(loaded.Turns[0].Prompt, Is.EqualTo("status?"));
            Assert.That(loaded.Turns[0].ThinkingText, Is.EqualTo("Looking around the repo."));
            Assert.That(loaded.Turns[0].Thoughts, Has.Count.EqualTo(2));
            Assert.That(loaded.Turns[0].GetThoughts()[0].Speaker, Is.EqualTo("Coordinator"));
            Assert.That(loaded.Turns[0].GetThoughts()[0].Text, Is.EqualTo("Let me inspect the repo."));
            Assert.That(loaded.Turns[0].GetThoughts()[0].Placement, Is.EqualTo(TranscriptThoughtPlacement.BeforeTools));
            Assert.That(loaded.Turns[0].GetThoughts()[0].Sequence, Is.EqualTo(1));
            Assert.That(loaded.Turns[0].GetThoughts()[1].Text, Is.EqualTo("I have enough context to summarize."));
            Assert.That(loaded.Turns[0].GetThoughts()[1].Placement, Is.EqualTo(TranscriptThoughtPlacement.AfterTools));
            Assert.That(loaded.Turns[0].GetThoughts()[1].Sequence, Is.EqualTo(3));
            Assert.That(loaded.Turns[0].ResponseText, Is.EqualTo("Ready."));
            Assert.That(loaded.Turns[0].GetResponseSegments(), Has.Count.EqualTo(2));
            Assert.That(loaded.Turns[0].GetResponseSegments()[0].Text, Is.EqualTo("First streamed response segment."));
            Assert.That(loaded.Turns[0].GetResponseSegments()[0].Sequence, Is.EqualTo(4));
            Assert.That(loaded.Turns[0].GetResponseSegments()[0].ProtocolJsonBlocks, Has.Count.EqualTo(1));
            Assert.That(loaded.Turns[0].GetResponseSegments()[0].ProtocolJsonBlocks![0].Marker,
                Is.EqualTo("PLAN_TASK_RESULT_JSON"));
            Assert.That(loaded.Turns[0].GetResponseSegments()[0].ProtocolJsonBlocks![0].Json,
                Is.EqualTo("{\"taskId\":\"PVINSPCTR-20260806-001\"}"));
            Assert.That(loaded.Turns[0].GetResponseSegments()[1].Text, Is.EqualTo("Second streamed response segment."));
            Assert.That(loaded.Turns[0].GetResponseSegments()[1].Sequence, Is.EqualTo(6));
            Assert.That(loaded.Turns[0].GetHostNotices(), Has.Count.EqualTo(1));
            Assert.That(loaded.Turns[0].GetHostNotices()[0].Text,
                Is.EqualTo("Provider reported a rate limit. Throttled; retrying in 30s."));
            Assert.That(loaded.Turns[0].GetHostNotices()[0].Sequence, Is.EqualTo(5));
            Assert.That(loaded.Turns[0].GetHostNotices()[0].OccurredAt,
                Is.EqualTo(startedAt.AddSeconds(30).ToUniversalTime()));
            Assert.That(loaded.Turns[0].StartedAt, Is.EqualTo(startedAt.ToUniversalTime()));
            Assert.That(loaded.Turns[0].CompletedAt, Is.EqualTo(finishedAt.ToUniversalTime()));
            Assert.That(loaded.Turns[0].PlanId, Is.EqualTo("PLAN-ROUNDTRIP"));
            Assert.That(loaded.Turns[0].PlanWorkItemKind, Is.EqualTo("implementation"));
            Assert.That(loaded.Turns[0].PlanWorkItemId, Is.EqualTo("TASK-ROUNDTRIP"));
            Assert.That(loaded.Turns[0].Tools, Has.Count.EqualTo(1));
            Assert.That(loaded.Turns[0].Tools[0].Descriptor.ToolName, Is.EqualTo("powershell"));
            Assert.That(loaded.Turns[0].Tools[0].Descriptor.Description, Is.EqualTo("Check git status"));
            Assert.That(loaded.Turns[0].Tools[0].Descriptor.Command, Is.EqualTo("git status"));
            Assert.That(loaded.Turns[0].Tools[0].Descriptor.DisplayText, Is.EqualTo("status"));
            Assert.That(loaded.Turns[0].Tools[0].ArgsJson, Is.EqualTo("{ \"command\": \"git status\" }"));
            Assert.That(loaded.Turns[0].Tools[0].OutputText, Is.EqualTo(" Clean "));
            Assert.That(loaded.Turns[0].Tools[0].DetailContent, Is.EqualTo(" details "));
            Assert.That(loaded.Turns[0].Tools[0].ThinkingBlockSequence, Is.EqualTo(2));
        });
    }

    [Test]
    public void SaveAndLoad_PreservesRejectedPlanRevisionRecovery() {
        using var patch = JsonDocument.Parse("""{"status":"Pending"}""");
        var rejectedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var recovery = new RejectedPlanRevisionRecoveryState(
            new PlanRevisionProposalPayload(
                "PLAN-RECOVERY",
                "revision-1",
                "Correct the validation",
                null,
                Operations:
                [
                    new PlanRevisionOperation(
                        "updateValidation",
                        "PLAN-RECOVERY-VAL-001",
                        patch.RootElement.Clone()),
                ]),
            "updateValidation cannot patch 'status'.",
            2,
            rejectedAt,
            [
                new PlanRevisionRepairDiagnostic(0, "Initial response failed."),
                new PlanRevisionRepairDiagnostic(1, "First repair failed."),
                new PlanRevisionRepairDiagnostic(2, "updateValidation cannot patch 'status'."),
            ],
            new PlanRevisionApprovalOrigin(
                "PLAN-RECOVERY",
                "revision-1",
                "PLAN-RECOVERY-GATE-001",
                "review-target-1",
                7,
                ["legacy#1"],
                HadExplicitNo: true,
                IsProofGate: false));

        var saved = _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with
            {
                RejectedPlanRevisionRecovery = recovery,
            });
        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() =>
        {
            Assert.That(saved.RejectedPlanRevisionRecovery, Is.Null);
            Assert.That(loaded.RejectedPlanRevisionRecovery, Is.Null);
            Assert.That(saved.RejectedPlanRevisionRecoveries, Has.Count.EqualTo(1));
            Assert.That(loaded.RejectedPlanRevisionRecoveries, Has.Count.EqualTo(1));
            var loadedRecovery = loaded.RejectedPlanRevisionRecoveries!.Single();
            Assert.That(loadedRecovery.Payload.PlanId, Is.EqualTo("PLAN-RECOVERY"));
            Assert.That(loadedRecovery.Payload.Operations, Has.Count.EqualTo(1));
            Assert.That(loadedRecovery.Payload.Operations![0].Patch!.Value
                .GetProperty("status").GetString(), Is.EqualTo("Pending"));
            Assert.That(loadedRecovery.LastError,
                Does.Contain("cannot patch 'status'"));
            Assert.That(loadedRecovery.RepairAttempts, Is.EqualTo(2));
            Assert.That(loadedRecovery.Diagnostics, Has.Count.EqualTo(3));
            Assert.That(loadedRecovery.Diagnostics![0].AttemptNumber, Is.EqualTo(0));
            Assert.That(loadedRecovery.Diagnostics[1].Error,
                Is.EqualTo("First repair failed."));
            Assert.That(loadedRecovery.ApprovalOrigin, Is.Not.Null);
            Assert.That(loadedRecovery.ApprovalOrigin!.GateId,
                Is.EqualTo("PLAN-RECOVERY-GATE-001"));
            Assert.That(loadedRecovery.ApprovalOrigin.HadExplicitNo, Is.True);
        });
    }

    [Test]
    public void SaveAndLoad_PreservesQueueScopedPlanRevisionWorkflow() {
        var origin = new PlanRevisionApprovalOrigin(
            "PLAN-WORKFLOW",
            "revision-1",
            "PLAN-WORKFLOW-GATE-001",
            "review-target-1",
            4,
            ["PLAN-WORKFLOW-GATE-001#1"],
            HadExplicitNo: true,
            IsProofGate: false);
        var repairSession = new PlanRevisionRepairSessionSnapshot(
            1,
            2,
            new PlanRevisionProposalPayload(
                origin.PlanId,
                origin.BaseRevision,
                "Correct the approval boundary",
                null,
                Operations: [new PlanRevisionOperation("removeApprovalGate", origin.GateId)]),
            origin,
            [new PlanRevisionRepairDiagnostic(0, "Initial response failed.", Cycle: 2)],
            IsRepairPending: true);
        var workflow = PendingPlanRevisionWorkflowState.Create(
            "queue-item-1",
            "plan-revision-repair",
            origin.PlanId,
            origin.BaseRevision,
            repairSession,
            reviewGateId: origin.GateId,
            reviewTaskId: "PLAN-WORKFLOW-001",
            isDirectReviewSubmission: true);
        var secondWorkflow = PendingPlanRevisionWorkflowState.Create(
            "queue-item-2",
            PlanRevisionWorkflowCoordinator.DraftSourceTag,
            "PLAN-WORKFLOW-TWO",
            "revision-2",
            PlanRevisionRepairSessionSnapshot.Initial());

        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with
            {
                PendingPlanRevisionWorkflows = [workflow, secondWorkflow],
            });
        var loadedWorkflows = _store.Load(_workspacePath).PendingPlanRevisionWorkflows;
        var loaded = loadedWorkflows?.SingleOrDefault(candidate =>
            candidate.QueueItemId == workflow.QueueItemId);

        Assert.Multiple(() =>
        {
            Assert.That(loaded, Is.Not.Null);
            Assert.That(loadedWorkflows, Has.Count.EqualTo(2));
            Assert.That(loaded!.QueueItemId, Is.EqualTo("queue-item-1"));
            Assert.That(loaded.PlanId, Is.EqualTo(origin.PlanId));
            Assert.That(loaded.RepairSession.AttemptCount, Is.EqualTo(1));
            Assert.That(loaded.RepairSession.IsRepairPending, Is.True);
            Assert.That(loaded.RepairSession.Proposal!.Summary,
                Is.EqualTo("Correct the approval boundary"));
            Assert.That(loaded.RepairSession.ApprovalOrigin, Is.Not.Null);
            Assert.That(loaded.RepairSession.ApprovalOrigin!.PlanId, Is.EqualTo(origin.PlanId));
            Assert.That(loaded.RepairSession.ApprovalOrigin.ItemIds, Is.EqualTo(origin.ItemIds));
            Assert.That(loaded.ReviewGateId, Is.EqualTo(origin.GateId));
            Assert.That(loaded.ReviewTaskId, Is.EqualTo("PLAN-WORKFLOW-001"));
            Assert.That(loaded.IsDirectReviewSubmission, Is.True);
        });
    }

    [Test]
    public void SaveAndLoad_RoundTripsForceStoppedPromptFreshnessBaseline()
    {
        var stoppedAt = new DateTimeOffset(2026, 8, 19, 17, 46, 8, TimeSpan.Zero);
        const string stoppedHead = "866c01e000000000000000000000000000000000";

        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with
            {
                ForceStoppedPromptAt = stoppedAt,
                ForceStoppedPromptHeadCommit = stoppedHead,
            });

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() =>
        {
            Assert.That(loaded.ForceStoppedPromptAt, Is.EqualTo(stoppedAt));
            Assert.That(loaded.ForceStoppedPromptHeadCommit, Is.EqualTo(stoppedHead));
        });
    }

    [Test]
    public void Load_LegacyThinkingTextAppearsAsCoordinatorThoughtBeforeTools() {
        _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-123",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [
                    new TranscriptTurnRecord(
                        DateTimeOffset.UtcNow.AddMinutes(-1),
                        DateTimeOffset.UtcNow,
                        "status?",
                        "Legacy thinking text",
                        "Ready.",
                        false,
                        Array.Empty<TranscriptToolRecord>())
                ]));

        var loaded = _store.Load(_workspacePath);
        var thought = loaded.Turns.Single().GetThoughts().Single();

        Assert.Multiple(() => {
            Assert.That(thought.Speaker, Is.EqualTo("Coordinator"));
            Assert.That(thought.Text, Is.EqualTo("Legacy thinking text"));
            Assert.That(thought.Placement, Is.EqualTo(TranscriptThoughtPlacement.BeforeTools));
        });
    }

    [Test]
    public void SaveAndLoad_RepairsFusedResponseTextAndSegments() {
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var finishedAt = DateTimeOffset.UtcNow;

        _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-123",
                finishedAt,
                null,
                Array.Empty<string>(),
                [
                    new TranscriptTurnRecord(
                        startedAt,
                        finishedAt,
                        "fix transcript",
                        string.Empty,
                        "The fix: update the helper.Now run tests.",
                        true,
                        Array.Empty<TranscriptToolRecord>(),
                        ResponseSegments: [
                            new TranscriptResponseSegmentRecord("ApplyQueueTabActiveState:Now add the helper method:Committed") {
                                Sequence = 1
                            }
                        ])
                ]));

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() => {
            Assert.That(loaded.Turns[0].ResponseText, Is.EqualTo("The fix: update the helper. Now run tests."));
            Assert.That(
                loaded.Turns[0].GetResponseSegments()[0].Text,
                Is.EqualTo("ApplyQueueTabActiveState: Now add the helper method: Committed"));
        });
    }

    [Test]
    public void Save_PreservesAllTurnsWithoutRetentionPruning() {
        var now = DateTimeOffset.UtcNow;
        var turns = Enumerable.Range(0, 205)
            .Select(index => new TranscriptTurnRecord(
                now.AddMinutes(-205 + index),
                now.AddMinutes(-205 + index).AddSeconds(15),
                $"prompt-{index}",
                string.Empty,
                $"response-{index}",
                true,
                Array.Empty<TranscriptToolRecord>()))
            .Prepend(new TranscriptTurnRecord(
                now.AddDays(-20),
                now.AddDays(-20).AddMinutes(1),
                "stale",
                string.Empty,
                "stale",
                true,
                Array.Empty<TranscriptToolRecord>()))
            .ToArray();

        var saved = _store.Save(
            _workspacePath,
            new WorkspaceConversationState("session-123", now, null, Array.Empty<string>(), turns));

        var prompts = saved.Turns.Select(turn => turn.Prompt).ToArray();

        Assert.Multiple(() => {
            Assert.That(saved.Turns, Has.Count.EqualTo(206));
            Assert.That(prompts[0], Is.EqualTo("stale"));
            Assert.That(prompts, Does.Contain("prompt-0"));
            Assert.That(prompts[^1], Is.EqualTo("prompt-204"));
        });
    }

    [Test]
    public void Save_SortsTurnsChronologicallyBeforePersisting() {
        var promptStartedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var localCommandStartedAt = promptStartedAt.AddMinutes(1);
        var promptTurn = new TranscriptTurnRecord(
            promptStartedAt,
            promptStartedAt.AddMinutes(3),
            "Show me Lyra's full plan",
            string.Empty,
            "Here is the plan.",
            true,
            Array.Empty<TranscriptToolRecord>());
        var localCommandTurn = new TranscriptTurnRecord(
            localCommandStartedAt,
            localCommandStartedAt.AddSeconds(5),
            "/tasks",
            string.Empty,
            "Current turn:\n• Coordinator [Working] - Still responding to the current prompt.",
            true,
            Array.Empty<TranscriptToolRecord>());

        var saved = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-123",
                promptStartedAt.AddMinutes(3),
                null,
                Array.Empty<string>(),
                [localCommandTurn, promptTurn]));

        var loaded = _store.Load(_workspacePath);
        var savedPrompts = saved.Turns.Select(turn => turn.Prompt).ToArray();
        var loadedPrompts = loaded.Turns.Select(turn => turn.Prompt).ToArray();

        Assert.Multiple(() => {
            Assert.That(savedPrompts, Is.EqualTo(new[] { "Show me Lyra's full plan", "/tasks" }));
            Assert.That(loadedPrompts, Is.EqualTo(new[] { "Show me Lyra's full plan", "/tasks" }));
        });
    }

    [Test]
    public void Save_PreservesSessionIdentityWithoutRetentionExpiry() {
        var saved = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-123",
                DateTimeOffset.UtcNow.AddDays(-20),
                null,
                Array.Empty<string>(),
                Array.Empty<TranscriptTurnRecord>()));

        Assert.Multiple(() => {
            Assert.That(saved.SessionId, Is.EqualTo("session-123"));
            Assert.That(saved.SessionUpdatedAt, Is.Not.Null);
            Assert.That(saved.Turns, Is.Empty);
        });
    }

    [Test]
    public void SaveAndLoad_RoundTripsPersistedAgentThreads() {
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var completedAt = startedAt.AddMinutes(3);

        _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-123",
                completedAt,
                null,
                Array.Empty<string>(),
                Array.Empty<TranscriptTurnRecord>(),
                [
                    new TranscriptThreadRecord(
                        " thread-1 ",
                        " Wanda Maximoff ",
                        " wanda-review-3 ",
                        " tool-123 ",
                        " wanda-review-3 ",
                        " Wanda Maximoff ",
                        " Review options page changes ",
                        " general-purpose ",
                        " wanda-maximoff ",
                        " Review the model options page changes. ",
                        " Looks solid overall. \r\n",
                        " Looks solid overall. ",
                        " Review options page changes ",
                        [" Tool execution completed ", " Waiting on code review "],
                        "  ",
                        " Completed ",
                        " Looks solid overall. ",
                        startedAt,
                        completedAt,
                        [
                            new TranscriptTurnRecord(
                                startedAt,
                                completedAt,
                                "Review options page changes",
                                string.Empty,
                                "Looks solid overall.",
                                true,
                                Array.Empty<TranscriptToolRecord>())
                        ],
                        SuppressCoordinatorPromotion: true,
                        InternalPlanProtocolSourceTag: "decompose-repair")
                ]));

        var loaded = _store.Load(_workspacePath);
        var thread = loaded.GetThreads().Single();

        Assert.Multiple(() => {
            Assert.That(loaded.GetThreads(), Has.Count.EqualTo(1));
            Assert.That(thread.ThreadId, Is.EqualTo("thread-1"));
            Assert.That(thread.Title, Is.EqualTo("Wanda Maximoff"));
            Assert.That(thread.AgentId, Is.EqualTo("wanda-review-3"));
            Assert.That(thread.ToolCallId, Is.EqualTo("tool-123"));
            Assert.That(thread.AgentDisplayName, Is.EqualTo("Wanda Maximoff"));
            Assert.That(thread.AgentCardKey, Is.EqualTo("wanda-maximoff"));
            Assert.That(thread.Prompt, Is.EqualTo("Review the model options page changes."));
            Assert.That(thread.LatestResponse, Is.EqualTo(" Looks solid overall."));
            Assert.That(thread.LastCoordinatorAnnouncedResponse, Is.EqualTo(" Looks solid overall."));
            Assert.That(thread.LatestIntent, Is.EqualTo("Review options page changes"));
            Assert.That(thread.RecentActivity, Is.EqualTo(new[] { "Tool execution completed", "Waiting on code review" }));
            Assert.That(thread.StatusText, Is.EqualTo("Completed"));
            Assert.That(thread.DetailText, Is.EqualTo("Looks solid overall."));
            Assert.That(thread.StartedAt, Is.EqualTo(startedAt.ToUniversalTime()));
            Assert.That(thread.CompletedAt, Is.EqualTo(completedAt.ToUniversalTime()));
            Assert.That(thread.Turns, Has.Count.EqualTo(1));
            Assert.That(thread.Turns[0].ResponseText, Is.EqualTo("Looks solid overall."));
            Assert.That(thread.SuppressCoordinatorPromotion, Is.True);
            Assert.That(thread.InternalPlanProtocolSourceTag, Is.EqualTo("decompose-repair"));
        });
    }

    [Test]
    public void Load_ReconcilesIncompleteToolEntriesForCompletedAgentThreads() {
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var completedAt = startedAt.AddMinutes(1);

        _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-123",
                completedAt,
                null,
                Array.Empty<string>(),
                Array.Empty<TranscriptTurnRecord>(),
                [
                    new TranscriptThreadRecord(
                        "thread-2",
                        "R2-D2",
                        "r2d2-session-recovery",
                        "tool-456",
                        "r2d2-session-recovery",
                        "R2-D2",
                        "Fix stale session after idle",
                        "worker",
                        "r2-d2",
                        "Fix stale session after idle",
                        "All set.",
                        "All set.",
                        "Fix stale session after idle",
                        Array.Empty<string>(),
                        null,
                        "Completed",
                        "All set.",
                        startedAt,
                        completedAt,
                        [
                            new TranscriptTurnRecord(
                                startedAt,
                                completedAt,
                                "Fix stale session after idle",
                                string.Empty,
                                "All set.",
                                true,
                                [
                                    new TranscriptToolRecord(
                                        "tool-report-intent",
                                        new ToolTranscriptDescriptor("report_intent", Intent: "Fixing quick reply keyboard bug"),
                                        "{\n  \"intent\": \"Fixing quick reply keyboard bug\"\n}",
                                        startedAt,
                                        null,
                                        null,
                                        null,
                                        null,
                                        IsCompleted: false,
                                        Success: false)
                                ])
                        ])
                ]));

        var loaded = _store.Load(_workspacePath);
        var tool = loaded.GetThreads().Single().Turns.Single().Tools.Single();

        Assert.Multiple(() => {
            Assert.That(tool.IsCompleted, Is.True);
            Assert.That(tool.Success, Is.True);
            Assert.That(tool.FinishedAt, Is.EqualTo(completedAt.ToUniversalTime()));
            Assert.That(tool.DetailContent, Does.Contain("Status: Succeeded"));
            Assert.That(tool.DetailContent, Does.Not.Contain("Status: Running"));
        });
    }

    [Test]
    public void Load_RestoresBackupWhenPrimaryConversationFileIsEmpty() {
        var saved = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-restore",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [
                    new TranscriptTurnRecord(
                        DateTimeOffset.UtcNow.AddMinutes(-1),
                        DateTimeOffset.UtcNow,
                        "status?",
                        string.Empty,
                        "Ready.",
                        false,
                        Array.Empty<TranscriptToolRecord>())
                ]));

        var workspaceDirectory = GetDefaultWorkstreamDirectory();
        var conversationPath = Path.Combine(workspaceDirectory, "conversation.json");
        var backupPath = conversationPath + ".bak";

        _store.Save(_workspacePath, saved with { PromptDraft = "updated" });
        File.WriteAllText(conversationPath, string.Empty);

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() => {
            Assert.That(File.Exists(backupPath), Is.True);
            Assert.That(loaded.SessionId, Is.EqualTo("session-restore"));
            Assert.That(loaded.Turns, Has.Count.EqualTo(1));
            Assert.That(new FileInfo(conversationPath).Length, Is.GreaterThan(0));
        });
    }

    [Test]
    public void Load_RestoresBackupWhenPrimaryConversationStateIsAccidentallyEmpty() {
        var meaningful = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-restore",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [
                    new TranscriptTurnRecord(
                        DateTimeOffset.UtcNow.AddMinutes(-1),
                        DateTimeOffset.UtcNow,
                        "status?",
                        string.Empty,
                        "Ready.",
                        false,
                        Array.Empty<TranscriptToolRecord>())
                ]));

        var workspaceDirectory = GetDefaultWorkstreamDirectory();
        var conversationPath = Path.Combine(workspaceDirectory, "conversation.json");

        _store.Save(_workspacePath, meaningful with { PromptDraft = "updated" });
        File.WriteAllText(conversationPath, """
            {
              "SessionId": null,
              "SessionUpdatedAt": null,
              "PromptDraft": "",
              "PromptHistory": [],
              "Turns": [],
              "Threads": [],
              "RecentSessionIds": []
            }
            """);

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() => {
            Assert.That(loaded.SessionId, Is.EqualTo("session-restore"));
            Assert.That(loaded.Turns, Has.Count.EqualTo(1));
            Assert.That(new FileInfo(conversationPath).Length, Is.GreaterThan(200));
        });
    }

    [Test]
    public void Load_DoesNotRestoreBackupWhenPrimaryStateWasExplicitlyCleared() {
        var meaningful = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-restore",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [
                    new TranscriptTurnRecord(
                        DateTimeOffset.UtcNow.AddMinutes(-1),
                        DateTimeOffset.UtcNow,
                        "status?",
                        string.Empty,
                        "Ready.",
                        false,
                        Array.Empty<TranscriptToolRecord>())
                ]));

        var workspaceDirectory = GetDefaultWorkstreamDirectory();
        var conversationPath = Path.Combine(workspaceDirectory, "conversation.json");

        _store.Save(_workspacePath, meaningful with { PromptDraft = "updated" });
        File.WriteAllText(conversationPath, $$"""
            {
              "SessionId": null,
              "SessionUpdatedAt": null,
              "PromptDraft": "",
              "PromptHistory": [],
              "Turns": [],
              "Threads": [],
              "RecentSessionIds": [],
              "ClearedAt": "{{DateTimeOffset.UtcNow:O}}"
            }
            """);

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() => {
            Assert.That(loaded.Turns, Is.Empty);
            Assert.That(loaded.SessionId, Is.Null);
            Assert.That(loaded.ClearedAt, Is.Not.Null);
        });
    }

    [Test]
    public void Save_PreservesRecentSessionIdsEvenWhenCurrentSessionIsCleared() {
        var saved = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                null,
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                Array.Empty<TranscriptTurnRecord>(),
                RecentSessionIds: [" session-a ", "session-b", "session-a"]));

        Assert.That(saved.GetRecentSessionIds(), Is.EqualTo(new[] { "session-a", "session-b" }));
    }

    // ── QueuedPromptEntries (dictation flag) ──────────────────────────────────

    [Test]
    public void SaveAndLoad_RoundTripsQueuedPromptEntriesWithDictationFlags() {
        var queueLastChangedAt = new DateTimeOffset(2026, 5, 18, 18, 42, 17, TimeSpan.Zero);
        _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-q",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                Array.Empty<TranscriptTurnRecord>()) {
                QueuedPromptEntries = [
                    new QueuedPromptEntry("typed prompt",    IsDictated: false),
                    new QueuedPromptEntry("dictated prompt", IsDictated: true),
                    new QueuedPromptEntry(
                        "system follow-up",
                        IsDictated: false,
                        IsSystemInjected: true,
                        SourceTag: "plan-continuation",
                        IsLocked: true,
                        DisplayLabel: "Plan Step 3",
                        ReadOnlyDisplayText: "Locked plan continuation",
                        CaretIndex: 17,
                        SelectionStart: 5,
                        SelectionLength: 6,
                        IsEditing: true)
                ],
                QueueLastChangedAt = queueLastChangedAt
            });

        var loaded = _store.Load(_workspacePath);
        var entries = loaded.QueuedPromptEntries;

        Assert.Multiple(() => {
            Assert.That(entries, Is.Not.Null);
            Assert.That(entries!, Has.Count.EqualTo(3));
            Assert.That(entries![0].Text,       Is.EqualTo("typed prompt"));
            Assert.That(entries![0].IsDictated, Is.False);
            Assert.That(entries![0].IsSystemInjected, Is.False);
            Assert.That(entries![1].Text,       Is.EqualTo("dictated prompt"));
            Assert.That(entries![1].IsDictated, Is.True);
            Assert.That(entries![1].IsSystemInjected, Is.False);
            Assert.That(entries![2].Text,       Is.EqualTo("system follow-up"));
            Assert.That(entries![2].IsSystemInjected, Is.True);
            Assert.That(entries![2].IsLocked, Is.True);
            Assert.That(entries![2].DisplayLabel, Is.EqualTo("Plan Step 3"));
            Assert.That(entries![2].ReadOnlyDisplayText, Is.EqualTo("Locked plan continuation"));
            Assert.That(entries![2].CaretIndex, Is.EqualTo(17));
            Assert.That(entries![2].IsEditing, Is.True);
            Assert.That(entries![2].SelectionStart, Is.EqualTo(5));
            Assert.That(entries![2].SelectionLength, Is.EqualTo(6));
            Assert.That(loaded.QueueLastChangedAt, Is.EqualTo(queueLastChangedAt));
        });
    }

    [Test]
    public void SaveAndLoad_RoundTripsQueueTargetsAndHolds() {
        const string targetWorkstreamId = "b6a1f994-57c8-4185-a39b-19dbfca20c1c";
        _store.SaveWorkstream(_workspacePath, targetWorkstreamId, WorkspaceConversationState.Empty);
        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with {
                QueuedPromptEntries = [
                    new QueuedPromptEntry(
                        "queued target",
                        IsDictated: false,
                        TargetWorkstreamStableId: targetWorkstreamId,
                        HoldReason: "manual-review",
                        IsHeld: true,
                        SourceQueueItemId: "item-001",
                        TargetPlanId: "plan-001")
                ]
            });

        var loadedEntry = _store.Load(_workspacePath).QueuedPromptEntries!.Single();
        Assert.Multiple(() => {
            Assert.That(loadedEntry.TargetWorkstreamStableId, Is.EqualTo(targetWorkstreamId));
            Assert.That(loadedEntry.HoldReason, Is.EqualTo("manual-review"));
            Assert.That(loadedEntry.IsHeld, Is.True);
            Assert.That(loadedEntry.SourceQueueItemId, Is.EqualTo("item-001"));
            Assert.That(loadedEntry.TargetPlanId, Is.EqualTo("plan-001"));
        });
    }

    [Test]
    public void SaveAndLoad_RoundTripsWorkstreamMetadataAndPaneSnapshots() {
        var workstreamId = _store.Load(_workspacePath).WorkstreamStableId!;
        _store.RenameWorkstream(_workspacePath, workstreamId, "Default Stream");
        var saved = _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with {
                WorkstreamDisplayName = "Default Stream",
                CoordinatorSessionIdentity = "coordinator-123",
                ProviderSessionIdentity = "provider-456",
                ContextBoundaryId = "ctx-789",
                ContextBoundaryOriginAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                CompletedCoordinatorTurnCount = 12,
                RunningWorkstreamIdentity = "run-active",
                LastRunWorkstreamIdentity = "run-last",
                PromptDraftAttachments = [new FollowUpAttachmentDto("abc", "desc", "orig", "quote")],
                HistoryDraft = "history draft",
                HistoryDraftAttachments = [new FollowUpAttachmentDto("def", "desc2", "orig2", "quote2")],
                InactiveSecondaryPanes = [
                    new InactiveSecondaryPaneState("pane-2", 2, "right", 22.5, 1, 2),
                    new InactiveSecondaryPaneState("pane-1", 1, "left", 11.5, 0, 1)
                ]
            });

        var loaded = _store.Load(_workspacePath);
        Assert.Multiple(() => {
            Assert.That(saved.WorkstreamStableId, Is.Not.Null);
            Assert.That(loaded.WorkstreamDisplayName, Is.EqualTo("Default Stream"));
            Assert.That(loaded.CoordinatorSessionIdentity, Is.EqualTo("coordinator-123"));
            Assert.That(loaded.ProviderSessionIdentity, Is.EqualTo("provider-456"));
            Assert.That(loaded.ContextBoundaryId, Is.EqualTo("ctx-789"));
            Assert.That(loaded.CompletedCoordinatorTurnCount, Is.EqualTo(12));
            Assert.That(loaded.RunningWorkstreamIdentity, Is.EqualTo("run-active"));
            Assert.That(loaded.LastRunWorkstreamIdentity, Is.EqualTo("run-last"));
            Assert.That(loaded.PromptDraftAttachments, Has.Count.EqualTo(1));
            Assert.That(loaded.HistoryDraftAttachments, Has.Count.EqualTo(1));
            Assert.That(loaded.InactiveSecondaryPanes, Has.Count.EqualTo(2));
            Assert.That(loaded.InactiveSecondaryPanes![0].PaneId, Is.EqualTo("pane-2"));
        });
    }

    [Test]
    public void Save_NullsQueuedPromptEntriesWhenListIsEmpty() {
        var saved = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-q",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                Array.Empty<TranscriptTurnRecord>()) {
                QueuedPromptEntries = []
            });

        Assert.That(saved.QueuedPromptEntries, Is.Null);
    }

    [Test]
    public void Save_AllowsAQueueOnlyWorkspaceToBeDrainedExplicitly()
    {
        var queuedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with
            {
                QueuedPromptEntries = [new QueuedPromptEntry("queued prompt", false)],
                QueueLastChangedAt = queuedAt,
            });

        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with
            {
                QueueLastChangedAt = queuedAt.AddSeconds(30),
            });

        var loaded = _store.Load(_workspacePath);
        Assert.Multiple(() =>
        {
            Assert.That(loaded.QueuedPromptEntries, Is.Null);
            Assert.That(loaded.QueueLastChangedAt, Is.EqualTo(queuedAt.AddSeconds(30)));
        });
    }

    // ── Clear persistence ─────────────────────────────────────────────────────

    [Test]
    public void Clear_PersistsAcrossLoad() {
        _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-clear",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [MakeDurableTurn()]));

        var clearedAt = DateTimeOffset.UtcNow;
        _store.Save(_workspacePath, WorkspaceConversationState.Empty with { ClearedAt = clearedAt });

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() => {
            Assert.That(loaded.Turns, Is.Empty);
            Assert.That(loaded.ClearedAt, Is.Not.Null);
        });
    }

    [Test]
    public void Clear_ThenPlainEmptySave_DoesNotWipeClear() {
        var clearedAt = DateTimeOffset.UtcNow;
        _store.Save(_workspacePath, WorkspaceConversationState.Empty with { ClearedAt = clearedAt });

        // Simulate a plain-empty state save (e.g. from a stale background save or SaveWorkspaceInputState).
        _store.Save(_workspacePath, WorkspaceConversationState.Empty);

        var loaded = _store.Load(_workspacePath);

        Assert.That(loaded.ClearedAt, Is.Not.Null,
            "A plain-empty save must not overwrite an explicit clear.");
    }

    [Test]
    public void SaveAndLoad_RoundTripsActiveExecutingPlanGroupId()
    {
        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with {
                ActiveExecutingPlanGroupId = "  GODCLASS-20260725  ",
            });

        var loaded = _store.Load(_workspacePath);

        Assert.That(
            loaded.ActiveExecutingPlanGroupId,
            Is.EqualTo("GODCLASS-20260725"));
    }

    [Test]
    public void SaveAndLoad_RoundTripsActiveLoopExecutionIdentity()
    {
        var pendingVerification = new PendingTaskVerification(
            "GODCLASS-20260725",
            "GODCLASS-20260725-004",
            "revision-123",
            "{}",
            "abcdef1234567890",
            ["src/App.cs"],
            DateTimeOffset.UtcNow);
        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with {
                ActiveLoopExecution = new ActiveLoopExecutionState(
                    "  D:/repo/.squad/loop-executing-plan.md  ",
                    "  GODCLASS-20260725  ",
                    "  GODCLASS-20260725  ",
                    "  revision-123  ",
                    LastCompletedIteration: 4,
                    PendingTaskVerification: pendingVerification,
                    ActiveVerificationTaskId: pendingVerification.TaskId,
                    VerificationEnvelopeRepairCount: 1,
                    BranchLease: new PlanBranchLease(
                        "GODCLASS-20260725",
                        "revision-123",
                        "  feature/canonical  ",
                        "  abcdef1234567890  ",
                        DateTimeOffset.UtcNow),
                    VerificationRepairKind: PlanRuntimeRepairKind.VerificationEnvelope),
            });

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() =>
        {
            Assert.That(
                loaded.ActiveLoopExecution?.LoopPath,
                Is.EqualTo("D:/repo/.squad/loop-executing-plan.md"));
            Assert.That(loaded.ActiveLoopExecution?.FilterText, Is.EqualTo("GODCLASS-20260725"));
            Assert.That(loaded.ActiveLoopExecution?.DecomposeGroupId, Is.EqualTo("GODCLASS-20260725"));
            Assert.That(loaded.ActiveLoopExecution?.DecomposeRevision, Is.EqualTo("revision-123"));
            Assert.That(loaded.ActiveLoopExecution?.LastCompletedIteration, Is.EqualTo(4));
            Assert.That(loaded.ActiveLoopExecution?.VerificationEnvelopeRepairCount, Is.EqualTo(1));
            Assert.That(loaded.ActiveLoopExecution?.VerificationRepairKind,
                Is.EqualTo(PlanRuntimeRepairKind.VerificationEnvelope));
            Assert.That(loaded.ActiveLoopExecution?.BranchLease?.CanonicalBranch, Is.EqualTo("feature/canonical"));
            Assert.That(loaded.ActiveLoopExecution?.BranchLease?.BaselineCommit, Is.EqualTo("abcdef1234567890"));
        });
    }

    [Test]
    public void Normalize_ClearsOrphanedVerificationActivityAndRetryMetadata()
    {
        var pending = new PendingTaskVerification(
            "PLAN-1",
            "PLAN-1-002",
            "revision-1",
            "{}",
            "abc1234",
            ["src/App.cs"],
            DateTimeOffset.UtcNow);
        var states = new[]
        {
            new ActiveLoopExecutionState(
                "loop.md", "PLAN-1", "PLAN-1", "revision-1",
                ActiveVerificationTaskId: "PLAN-1-002",
                VerificationEnvelopeRepairCount: 1,
                VerificationRepairKind: PlanRuntimeRepairKind.VerificationEnvelope),
            new ActiveLoopExecutionState(
                "loop.md", "PLAN-1", "PLAN-1", "revision-1",
                PendingTaskVerification: pending with { PlanId = "OTHER" },
                ActiveVerificationTaskId: "PLAN-1-002",
                VerificationEnvelopeRepairCount: 1,
                VerificationRepairKind: PlanRuntimeRepairKind.VerificationEnvelope),
            new ActiveLoopExecutionState(
                "loop.md", "PLAN-1", "PLAN-1", "revision-1",
                PendingTaskVerification: pending,
                ActiveVerificationTaskId: "PLAN-1-003",
                VerificationEnvelopeRepairCount: 1,
                VerificationRepairKind: PlanRuntimeRepairKind.VerificationEnvelope),
        };

        var normalized = states.Select(ActiveLoopExecutionState.Normalize).ToArray();

        Assert.Multiple(() =>
        {
            foreach (var state in normalized)
            {
                Assert.That(state, Is.Not.Null);
                Assert.That(state!.ActiveVerificationTaskId, Is.Null);
                Assert.That(state.VerificationEnvelopeRepairCount, Is.Zero);
                Assert.That(state.VerificationRepairKind, Is.Null);
            }
            Assert.That(normalized[2]!.PendingTaskVerification?.TaskId,
                Is.EqualTo(pending.TaskId),
                "An inactive candidate may still be needed by terminal recovery presentation.");
        });
    }

    [Test]
    public void SaveAndLoad_RoundTripsPendingManualLoopResume()
    {
        var pending = new ActiveLoopExecutionState(
            @"D:\repo\.squad\loop.md",
            "queued scope",
            LastCompletedIteration: 6);

        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with { PendingManualLoopResume = pending });

        var loaded = _store.Load(_workspacePath).PendingManualLoopResume;

        Assert.Multiple(() =>
        {
            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded!.LoopPath, Is.EqualTo(pending.LoopPath));
            Assert.That(loaded.FilterText, Is.EqualTo("queued scope"));
            Assert.That(loaded.LastCompletedIteration, Is.EqualTo(6));
        });
    }

    [Test]
    public void SaveAndLoad_RoundTripsPendingPlanContinuation()
    {
        var recordedAt = DateTimeOffset.Parse("2026-09-28T13:58:37-04:00");
        var pending = new PendingPlanContinuationState(
            "PLAN-20260928",
            "revision-1",
            "continue-working",
            recordedAt,
            ExplicitPausedResumeAuthorized: true);

        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with { PendingPlanContinuation = pending });

        var loaded = _store.Load(_workspacePath).PendingPlanContinuation;

        Assert.Multiple(() =>
        {
            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded!.PlanId, Is.EqualTo("PLAN-20260928"));
            Assert.That(loaded.Revision, Is.EqualTo("revision-1"));
            Assert.That(loaded.Action, Is.EqualTo("continue-working"));
            Assert.That(loaded.RecordedAt, Is.EqualTo(recordedAt.ToUniversalTime()));
            Assert.That(loaded.ExplicitPausedResumeAuthorized, Is.True);
            Assert.That(loaded.BuildProtocolResponse(), Does.Contain(DecomposeRecoveryDecisionParser.Marker));
        });
    }

    [Test]
    public void SaveAndLoad_PreservesIncompleteToolWhileCoordinatorTurnIsStillPending() {
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var pendingTool = new TranscriptToolRecord(
            "delegate-1",
            new ToolTranscriptDescriptor("delegate_roster_agent", DisplayText: "Lyra Morn"),
            null,
            startedAt,
            FinishedAt: null,
            ProgressText: "Running",
            OutputText: null,
            DetailContent: null,
            IsCompleted: false,
            Success: false);

        _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-pending",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [
                    new TranscriptTurnRecord(
                        startedAt,
                        null,
                        "Executing plan",
                        string.Empty,
                        string.Empty,
                        true,
                        [pendingTool])
                ]));

        var turn = _store.Load(_workspacePath).Turns.Single();
        var tool = turn.Tools.Single();

        Assert.Multiple(() =>
        {
            Assert.That(turn.CompletedAt, Is.Null);
            Assert.That(tool.IsCompleted, Is.False);
            Assert.That(tool.FinishedAt, Is.Null);
        });
    }

    [Test]
    public void SaveAndLoad_RoundTripsPlanRestartCheckpoint()
    {
        var checkpointAt = DateTimeOffset.Parse("2026-09-28T11:27:58-04:00");
        var execution = new ActiveLoopExecutionState(
            "D:/repo/.squad/loop-executing-plan.md",
            "PLAN-20260928",
            "PLAN-20260928",
            "revision-1",
            LastCompletedIteration: 4,
            RestartCheckpointRequestedAt: checkpointAt);

        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with { ActiveLoopExecution = execution });

        var loaded = _store.Load(_workspacePath).ActiveLoopExecution;
        Assert.That(loaded?.RestartCheckpointRequestedAt, Is.EqualTo(checkpointAt.ToUniversalTime()));
    }

    [Test]
    public void StartupResume_IsOwnedByTheWorkspaceThatPersistedTheEnvelope()
    {
        var otherWorkspace = _workspace.GetPath("other-workspace");
        Directory.CreateDirectory(otherWorkspace);
        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with {
                ActiveLoopExecution = new ActiveLoopExecutionState(
                    "D:/repo-a/.squad/loop-executing-plan.md",
                    "PLAN-A",
                    "PLAN-A",
                    "revision-a",
                    LastCompletedIteration: 1)
            });
        _store.Save(otherWorkspace, WorkspaceConversationState.Empty);

        var ownerState = _store.Load(_workspacePath);
        var unrelatedState = _store.Load(otherWorkspace);

        Assert.Multiple(() =>
        {
            Assert.That(
                LoopStartupResumePolicy.Resolve(ownerState.ActiveLoopExecution, false, false, false, false),
                Is.EqualTo(LoopStartupResumeAction.StartImmediately));
            Assert.That(
                LoopStartupResumePolicy.Resolve(unrelatedState.ActiveLoopExecution, false, false, false, false),
                Is.EqualTo(LoopStartupResumeAction.None));
            Assert.That(
                _store.Load(_workspacePath).ActiveLoopExecution?.DecomposeGroupId,
                Is.EqualTo("PLAN-A"),
                "Opening an unrelated workspace must not consume the owner's restart envelope.");
        });
    }

    [Test]
    public void SaveAndLoad_RoundTripsPlanExecutionAttemptAndLaunchEvidence()
    {
        var assignment = new PlanExecutionAssignmentAttempt(
            "talia-rune",
            "SDK",
            true,
            "capability-1",
            Path.Combine(_workspacePath, ".squad", "agents", "talia-rune", "charter.md"),
            "charter-hash",
            [Path.Combine(_workspacePath, ".squad", "agents", "talia-rune", "history.md")],
            PrimaryToolCallId: "tool-primary",
            LaunchedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow,
            Succeeded: true,
            ObservedContextPaths: [Path.Combine(_workspacePath, ".squad", "agents", "talia-rune", "history.md")],
            ChildToolCallIds: ["tool-child"]);
        var attempt = new PlanExecutionAttemptState(
            "attempt-1",
            "GODCLASS-20260725",
            "GODCLASS-20260725-001",
            "revision-123",
            _workspacePath,
            DateTimeOffset.UtcNow,
            [assignment]);

        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with {
                ActiveLoopExecution = new ActiveLoopExecutionState(
                    "D:/repo/.squad/loop-executing-plan.md",
                    "GODCLASS-20260725",
                    "GODCLASS-20260725",
                    "revision-123",
                    attempt)
            });

        var restored = _store.Load(_workspacePath).ActiveLoopExecution?.PlanExecutionAttempt;
        Assert.Multiple(() => {
            Assert.That(restored?.AttemptId, Is.EqualTo("attempt-1"));
            Assert.That(restored?.Assignments.Single().Capability, Is.EqualTo("capability-1"));
            Assert.That(restored?.Assignments.Single().PrimaryToolCallId, Is.EqualTo("tool-primary"));
            Assert.That(restored?.Assignments.Single().Succeeded, Is.True);
            Assert.That(restored?.Assignments.Single().ChildToolCallIds, Is.EqualTo(new[] { "tool-child" }));
        });
    }

    [Test]
    public void SaveAndLoad_RoundTripsPriorAttemptHistoryForRestartAudit()
    {
        var prior = new PlanExecutionAttemptState(
            "attempt-old",
            "GODCLASS-20260725",
            "GODCLASS-20260725-001",
            "revision-123",
            _workspacePath,
            DateTimeOffset.UtcNow.AddMinutes(-2),
            [],
            Status: "interrupted",
            AllowsGenericPrimary: true,
            GenericPrimaryToolCallId: "tool-old",
            GenericCompletedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            GenericSucceeded: false);
        var current = PlanExecutionAttemptState.CreateGeneric(
            "GODCLASS-20260725",
            "GODCLASS-20260725-001",
            "revision-123",
            _workspacePath);

        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with {
                ActiveLoopExecution = new ActiveLoopExecutionState(
                    "D:/repo/.squad/loop-executing-plan.md",
                    "GODCLASS-20260725",
                    "GODCLASS-20260725",
                    "revision-123",
                    current,
                    [prior])
            });

        var restored = _store.Load(_workspacePath).ActiveLoopExecution;
        Assert.Multiple(() =>
        {
            Assert.That(restored?.PlanExecutionAttempt?.AttemptId, Is.EqualTo(current.AttemptId));
            Assert.That(restored?.PreviousPlanExecutionAttempts?.Single().AttemptId, Is.EqualTo("attempt-old"));
            Assert.That(restored?.PreviousPlanExecutionAttempts?.Single().Status, Is.EqualTo("interrupted"));
            Assert.That(restored?.PreviousPlanExecutionAttempts?.Single().GenericSucceeded, Is.False);
        });
    }

    [Test]
    public void SaveAndLoad_RoundTripsBoundedPlanRecoveryCounters()
    {
        var attempt = PlanExecutionAttemptState.CreateGeneric(
            "GODCLASS-20260725",
            "GODCLASS-20260725-007",
            "revision-123",
            _workspacePath);
        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with {
                ActiveLoopExecution = new ActiveLoopExecutionState(
                    "D:/repo/.squad/loop-executing-plan.md",
                    "GODCLASS-20260725",
                    "GODCLASS-20260725",
                    "revision-123",
                    attempt,
                    LastCompletedIteration: 6,
                    RecoveryTaskId: " GODCLASS-20260725-007 ",
                    RecoveryAttemptId: $" {attempt.AttemptId} ",
                    RepairRequestCount: 1,
                    FreshAttemptCount: 1,
                    TaskBaselineCommit: " abc1234 ",
                    PendingInboxLinkRepairError: " broken Inbox link ",
                    PendingInboxDeliveryRawResponse: "INBOX_MESSAGE_JSON_FILE:\n{\"path\":\".squad/tmp/agent-artifacts/review.json\"}")
            });

        var restored = _store.Load(_workspacePath).ActiveLoopExecution;

        Assert.Multiple(() =>
        {
            Assert.That(restored?.RecoveryTaskId, Is.EqualTo("GODCLASS-20260725-007"));
            Assert.That(restored?.RecoveryAttemptId, Is.EqualTo(attempt.AttemptId));
            Assert.That(restored?.RepairRequestCount, Is.EqualTo(1));
            Assert.That(restored?.FreshAttemptCount, Is.EqualTo(1));
            Assert.That(restored?.TaskBaselineCommit, Is.EqualTo("abc1234"));
            Assert.That(restored?.PendingInboxLinkRepairError, Is.EqualTo("broken Inbox link"));
            Assert.That(
                restored?.PendingInboxDeliveryRawResponse,
                Does.Contain(".squad/tmp/agent-artifacts/review.json"));
        });
    }

    [Test]
    public void Clear_ThenDraftSave_DoesNotRecoverOldTranscriptBackup() {
        _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-old",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [MakeDurableTurn()]));

        var clearedAt = DateTimeOffset.UtcNow;
        _store.Save(_workspacePath, WorkspaceConversationState.Empty with { ClearedAt = clearedAt });
        _store.Save(
            _workspacePath,
            WorkspaceConversationState.Empty with {
                ClearedAt = clearedAt,
                PromptDraft = "still typing"
            });

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() => {
            Assert.That(loaded.Turns, Is.Empty);
            Assert.That(loaded.ClearedAt, Is.Not.Null);
            Assert.That(loaded.PromptDraft, Is.EqualTo("still typing"));
            Assert.That(loaded.SessionId, Is.Null);
        });
    }

    [Test]
    public void Load_ClearMarkerWithOnlySessionBoundary_DoesNotRecoverOldTranscriptBackup() {
        _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-old",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [MakeDurableTurn()]));

        var clearedAt = DateTimeOffset.UtcNow;
        _store.Save(_workspacePath, WorkspaceConversationState.Empty with { ClearedAt = clearedAt });

        var workspaceDirectory = GetDefaultWorkstreamDirectory();
        var primaryPath = Path.Combine(workspaceDirectory, "conversation.json");
        var boundaryOnlyClear = WorkspaceConversationState.Empty with {
            ClearedAt = clearedAt,
            Turns = [MakeBoundary()]
        };
        File.WriteAllText(primaryPath, JsonSerializer.Serialize(boundaryOnlyClear));

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() => {
            Assert.That(loaded.Turns, Is.Empty);
            Assert.That(loaded.ClearedAt, Is.Not.Null);
            Assert.That(loaded.SessionId, Is.Null);
        });
    }

    [Test]
    public void Clear_ThenNewContent_OverwritesSuccessfully() {
        _store.Save(_workspacePath, WorkspaceConversationState.Empty with { ClearedAt = DateTimeOffset.UtcNow });

        _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-new",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [MakeDurableTurn()]));

        var loaded = _store.Load(_workspacePath);

        Assert.Multiple(() => {
            Assert.That(loaded.Turns, Has.Count.EqualTo(1));
            Assert.That(loaded.SessionId, Is.EqualTo("session-new"));
        });
    }

    [Test]
    public void LiveSnapshot_AppendsAmendmentWithoutRewritingBase_ThenFullSaveCompactsIt() {
        var turnId = Guid.NewGuid();
        var originalTurn = MakeDurableTurn() with {
            MaterializationId = turnId,
            ResponseText = "partial response",
            CompletedAt = null
        };
        var original = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-live",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [originalTurn]));
        var directory = GetDefaultWorkstreamDirectory();
        var basePath = Path.Combine(directory, "conversation.json");
        var changesPath = Path.Combine(directory, "conversation.changes.jsonl");
        var baseBefore = File.ReadAllText(basePath);
        var updatedTurn = original.Turns.Single() with { ResponseText = "streamed response" };
        var updated = original with { Turns = [updatedTurn] };

        _store.Save(
            _workspacePath,
            updated,
            default,
            $"PersistTranscriptTurnSnapshot:Coordinator:coordinator:{turnId:D}:{updatedTurn.StartedAt.UtcTicks}:stream");

        Assert.Multiple(() => {
            Assert.That(File.ReadAllText(basePath), Is.EqualTo(baseBefore));
            Assert.That(File.Exists(changesPath), Is.True);
            Assert.That(_store.Load(_workspacePath).Turns.Single().ResponseText, Is.EqualTo("streamed response"));
        });

        _store.Save(_workspacePath, updated);

        Assert.Multiple(() => {
            Assert.That(File.Exists(changesPath), Is.False);
            Assert.That(_store.Load(_workspacePath).Turns.Single().ResponseText, Is.EqualTo("streamed response"));
        });
    }

    [Test]
    public void Load_IgnoresOnlyAnIncompleteFinalAmendmentLine() {
        var turnId = Guid.NewGuid();
        var original = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-live",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [MakeDurableTurn() with { MaterializationId = turnId }]));
        var updated = original with {
            Turns = [original.Turns.Single() with { ResponseText = "durable amendment" }]
        };
        _store.Save(
            _workspacePath,
            updated,
            default,
            $"PersistTranscriptTurnSnapshot:Coordinator:coordinator:{turnId:D}:{updated.Turns.Single().StartedAt.UtcTicks}:stream");
        var changesPath = Path.Combine(GetDefaultWorkstreamDirectory(), "conversation.changes.jsonl");
        File.AppendAllText(changesPath, "{\"Version\":1");

        var loaded = _store.Load(_workspacePath);

        Assert.That(loaded.Turns.Single().ResponseText, Is.EqualTo("durable amendment"));

        var next = loaded with {
            Turns = [loaded.Turns.Single() with { ResponseText = "amendment after recovery" }]
        };
        _store.Save(
            _workspacePath,
            next,
            default,
            $"PersistTranscriptTurnSnapshot:Coordinator:coordinator:{turnId:D}:{next.Turns.Single().StartedAt.UtcTicks}:stream");

        Assert.That(_store.Load(_workspacePath).Turns.Single().ResponseText,
            Is.EqualTo("amendment after recovery"));
    }

    [Test]
    public void LiveSnapshot_UpdatesTheIdentifiedOlderCoordinatorTurn() {
        var olderId = Guid.NewGuid();
        var newerId = Guid.NewGuid();
        var older = MakeDurableTurn() with {
            MaterializationId = olderId,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            ResponseText = "older original"
        };
        var newer = MakeDurableTurn() with {
            MaterializationId = newerId,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            ResponseText = "newer unchanged"
        };
        var original = _store.Save(
            _workspacePath,
            new WorkspaceConversationState(
                "session-live",
                DateTimeOffset.UtcNow,
                null,
                Array.Empty<string>(),
                [older, newer]));
        var updatedOlder = original.Turns.Single(turn => turn.MaterializationId == olderId) with {
            ResponseText = "older amended"
        };
        var updated = original with {
            Turns = original.Turns
                .Select(turn => turn.MaterializationId == olderId ? updatedOlder : turn)
                .ToArray()
        };

        _store.Save(
            _workspacePath,
            updated,
            default,
            $"PersistTranscriptTurnSnapshot:Coordinator:coordinator:{olderId:D}:{updatedOlder.StartedAt.UtcTicks}:late-notice");

        var loaded = _store.Load(_workspacePath);
        Assert.Multiple(() => {
            Assert.That(loaded.Turns.Single(turn => turn.MaterializationId == olderId).ResponseText,
                Is.EqualTo("older amended"));
            Assert.That(loaded.Turns.Single(turn => turn.MaterializationId == newerId).ResponseText,
                Is.EqualTo("newer unchanged"));
        });
    }

    private static TranscriptTurnRecord MakeDurableTurn() =>
        new(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow,
            "test prompt",
            string.Empty,
            "test response",
            true,
            Array.Empty<TranscriptToolRecord>());

    private static TranscriptTurnRecord MakeBoundary() =>
        new(
            DateTimeOffset.UtcNow,
            null,
            string.Empty,
            string.Empty,
            string.Empty,
            false,
            Array.Empty<TranscriptToolRecord>()) {
            IsSessionBoundary = true
        };

    private string GetDefaultWorkstreamDirectory() {
        var defaultId = _store.GetDefaultWorkstreamStableId(_workspacePath);
        return _store.GetWorkstreamStateDirectory(_workspacePath, defaultId);
    }
}
