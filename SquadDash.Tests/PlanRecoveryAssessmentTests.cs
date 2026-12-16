namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRecoveryAssessmentTests
{
    private const string Prefix = """
        PLAN_RECOVERY_ASSESSMENT_JSON:
        """;

    [TestCase(false, PlanRecoveryClassification.Complete, true)]
    [TestCase(false, PlanRecoveryClassification.Partial, true)]
    [TestCase(false, PlanRecoveryClassification.NotStarted, true)]
    [TestCase(false, PlanRecoveryClassification.Inconclusive, false)]
    [TestCase(true, PlanRecoveryClassification.Complete, false)]
    [TestCase(true, PlanRecoveryClassification.Partial, false)]
    [TestCase(true, PlanRecoveryClassification.NotStarted, false)]
    public void ContinuationPolicy_RestrictsAdvisoryAssessmentsToRecommendations(
        bool advisoryOnly,
        string classification,
        bool expected)
    {
        Assert.That(
            PlanRecoveryAssessmentContinuationPolicy.MayContinueAutomatically(
                advisoryOnly,
                classification),
            Is.EqualTo(expected));
    }

    [Test]
    public void ContinuationRequest_EmptyTaskPathsStillConfirmExactBaseline()
    {
        var snapshot = new PlanRecoveryRepositorySnapshot("head-1", "fingerprint-1");

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanRecoveryContinuationPolicy.IsConfirmedRequest(
                    "PLAN-1-001", [], snapshot),
                Is.True);
            Assert.That(
                PlanRecoveryContinuationPolicy.IsConfirmedRequest(
                    "PLAN-1-001", null, snapshot),
                Is.False);
        });
    }

    [Test]
    public void SnapshotFingerprint_IsStableForSameRepositoryContent()
    {
        var untracked = new[] { (Path: "new.txt", ContentHash: "abc123") };
        var first = PlanRecoveryAssessmentSnapshotPolicy.CreateFingerprint(
            "head-1", "tracked diff\n", untracked);
        var second = PlanRecoveryAssessmentSnapshotPolicy.CreateFingerprint(
            "head-1", "tracked diff\r\n", untracked);
        var evidence = new PlanRecoveryDecisionEvidence(
            "Recommendation.",
            [],
            DateTimeOffset.UtcNow,
            HeadCommit: "head-1",
            RepositoryFingerprint: first);

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.EqualTo(first));
            Assert.That(
                PlanRecoveryAssessmentSnapshotPolicy.IsCurrent(
                    evidence,
                    new PlanRecoveryRepositorySnapshot("head-1", second)),
                Is.True);
        });
    }

    [Test]
    public void SnapshotFingerprint_ChangesWhenRepositoryContentChanges()
    {
        var first = PlanRecoveryAssessmentSnapshotPolicy.CreateFingerprint(
            "head-1",
            "tracked diff",
            [("new.txt", "abc123")]);
        var changedTracked = PlanRecoveryAssessmentSnapshotPolicy.CreateFingerprint(
            "head-1",
            "different diff",
            [("new.txt", "abc123")]);
        var changedUntracked = PlanRecoveryAssessmentSnapshotPolicy.CreateFingerprint(
            "head-1",
            "tracked diff",
            [("new.txt", "def456")]);

        Assert.Multiple(() =>
        {
            Assert.That(changedTracked, Is.Not.EqualTo(first));
            Assert.That(changedUntracked, Is.Not.EqualTo(first));
        });
    }

    [Test]
    public void WorktreeFingerprint_IgnoresHeadButStillTracksLocalContent()
    {
        var worktree = PlanRecoveryAssessmentSnapshotPolicy.CreateWorktreeFingerprint(
            "tracked diff",
            [("SkeletonSam/line.wav", "audio-hash"), ("pi-diag.log", "log-hash")]);
        var baseline = new PlanRecoveryRepositorySnapshot(
            "head-1", "repository-1", "?? SkeletonSam/line.wav\n?? pi-diag.log", worktree);
        var afterExternalWork = baseline with
        {
            HeadCommit = "head-2",
            Fingerprint = "repository-2",
        };
        var changedLocalFile = afterExternalWork with { WorktreeFingerprint = "changed-worktree" };

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanRecoveryAssessmentSnapshotPolicy.MatchesWorktree(
                    baseline, afterExternalWork),
                Is.True);
            Assert.That(
                PlanRecoveryAssessmentSnapshotPolicy.MatchesWorktree(
                    baseline, changedLocalFile),
                Is.False);
        });
    }

    [Test]
    public void CorrectionCompletion_NoCommitAndUnchangedCapturedWorktree_IsValid()
    {
        var baseline = new PlanRecoveryRepositorySnapshot(
            "head-1", "repository-1", "?? SkeletonSam/line.wav", "worktree-1");
        var current = baseline with { Fingerprint = "repository-2" };

        var assessment = PlanRecoveryCorrectionCompletionPolicy.Assess(
            baseline, current, correctionCommitCount: 0);

        Assert.Multiple(() =>
        {
            Assert.That(assessment.CanRecord, Is.True);
            Assert.That(assessment.Kind,
                Is.EqualTo(PlanRecoveryCorrectionCompletionKind.NoRepositoryChanges));
        });
    }

    [Test]
    public void CorrectionCompletion_NoCommitWithoutCapturedBaseline_IsRejected()
    {
        var assessment = PlanRecoveryCorrectionCompletionPolicy.Assess(
            baseline: null,
            new PlanRecoveryRepositorySnapshot("head-1", "repository-1"),
            correctionCommitCount: 0);

        Assert.Multiple(() =>
        {
            Assert.That(assessment.CanRecord, Is.False);
            Assert.That(assessment.Error, Does.Contain("no captured workspace baseline"));
        });
    }

    [Test]
    public void CorrectionCompletion_EmptyCommit_IsRejected()
    {
        var baseline = new PlanRecoveryRepositorySnapshot(
            "head-1", "repository-1", "?? SkeletonSam/line.wav", "worktree-1");
        var current = baseline with
        {
            HeadCommit = "head-2",
            Fingerprint = "repository-2",
        };

        var assessment = PlanRecoveryCorrectionCompletionPolicy.Assess(
            baseline,
            current,
            correctionCommitCount: 1,
            hasCommittedContentChanges: false);

        Assert.Multiple(() =>
        {
            Assert.That(assessment.CanRecord, Is.False);
            Assert.That(assessment.Error, Does.Contain("empty or unrelated commit"));
        });
    }

    [Test]
    public void TaskRelativeDirtyPaths_ExcludeUnchangedPreExistingFiles()
    {
        var baseline = new PlanRecoveryRepositorySnapshot(
            "head-1", "repository-1",
            "?? SkeletonSam/line.wav\n?? pi-diag.log", "worktree-1");
        var current = baseline with
        {
            HeadCommit = "head-2",
            Fingerprint = "repository-2",
        };

        var paths = PlanRecoveryWorktreeBaselinePolicy.SelectTaskRelativeDirtyPaths(
            baseline,
            current,
            ["SkeletonSam/line.wav", "pi-diag.log"]);

        Assert.That(paths, Is.Empty);
    }

    [Test]
    public void TaskRelativeDirtyPaths_IncludeOnlyPathsChangedAfterBaseline()
    {
        var oldEntry = new PlanRecoveryWorktreeEntry(
            "SkeletonSam/old line.wav",
            "old-file-fingerprint");
        var baseline = new PlanRecoveryRepositorySnapshot(
            "head-1",
            "repository-1",
            "?? SkeletonSam/old line.wav",
            "worktree-1",
            [oldEntry]);
        var current = new PlanRecoveryRepositorySnapshot(
            "head-1",
            "repository-2",
            "?? SkeletonSam/old line.wav\n?? src/new.cs",
            "worktree-2",
            [
                oldEntry,
                new PlanRecoveryWorktreeEntry("src/new.cs", "new-file-fingerprint"),
            ]);

        var paths = PlanRecoveryWorktreeBaselinePolicy.SelectTaskRelativeDirtyPaths(
            baseline,
            current,
            ["SkeletonSam/old line.wav", "src/new.cs"]);

        Assert.That(paths, Is.EqualTo(new[] { "src/new.cs" }));
    }

    [Test]
    public void SnapshotMatch_RequiresTheExactAssessedRepositoryState()
    {
        var expected = new PlanRecoveryRepositorySnapshot("head-1", "fingerprint-1", " M src/App.cs");

        Assert.Multiple(() =>
        {
            Assert.That(
                PlanRecoveryAssessmentSnapshotPolicy.Matches(
                    expected,
                    new PlanRecoveryRepositorySnapshot("HEAD-1", "FINGERPRINT-1", " M src/App.cs")),
                Is.True);
            Assert.That(
                PlanRecoveryAssessmentSnapshotPolicy.Matches(
                    expected,
                    expected with { HeadCommit = "head-2" }),
                Is.False);
            Assert.That(
                PlanRecoveryAssessmentSnapshotPolicy.Matches(
                    expected,
                    expected with { Fingerprint = "fingerprint-2" }),
                Is.False);
            Assert.That(
                PlanRecoveryAssessmentSnapshotPolicy.Matches(
                    expected,
                    expected with { StatusSnapshot = " M src/Other.cs" }),
                Is.False);
        });
    }

    [Test]
    public void ContinuationTransition_AcceptsTheExactAssessedState()
    {
        var snapshot = Snapshot("head-1", "fingerprint-1", " M src/App.cs");
        var continuation = Continuation(snapshot);

        Assert.That(
            PlanRecoveryContinuationPolicy.Evaluate(
                continuation, "PLAN-1", "revision-1", "PLAN-1-001", snapshot),
            Is.EqualTo(PlanRecoveryContinuationDisposition.Ready));
    }

    [TestCase("head-2", "fingerprint-1", " M src/App.cs")]
    [TestCase("head-1", "fingerprint-2", " M src/App.cs")]
    [TestCase("head-1", "fingerprint-2", " M src/App.cs\n M src/Other.cs")]
    [TestCase("head-1", "fingerprint-2", " M src/Other.cs")]
    public void ContinuationTransition_PausesForAnySourceSnapshotChange(
        string head,
        string fingerprint,
        string status)
    {
        var continuation = Continuation(
            Snapshot("head-1", "fingerprint-1", " M src/App.cs"));

        Assert.That(
            PlanRecoveryContinuationPolicy.Evaluate(
                continuation,
                "PLAN-1",
                "revision-1",
                "PLAN-1-001",
                Snapshot(head, fingerprint, status)),
            Is.EqualTo(PlanRecoveryContinuationDisposition.SourceChanged));
    }

    [TestCase("PLAN-2", "revision-1", "PLAN-1-001")]
    [TestCase("PLAN-1", "revision-2", "PLAN-1-001")]
    [TestCase("PLAN-1", "revision-1", "PLAN-1-002")]
    public void ContinuationTransition_RejectsAnotherPlanRevisionOrTask(
        string planId,
        string revision,
        string taskId)
    {
        var snapshot = Snapshot("head-1", "fingerprint-1", " M src/App.cs");

        Assert.That(
            PlanRecoveryContinuationPolicy.Evaluate(
                Continuation(snapshot), planId, revision, taskId, snapshot),
            Is.EqualTo(PlanRecoveryContinuationDisposition.WrongScope));
    }

    [Test]
    public void ContinuationTransition_ClearsOnlyAfterPromptCompletesForTheSameTask()
    {
        var continuation = Continuation(
            Snapshot("head-1", "fingerprint-1", " M src/App.cs"));

        Assert.Multiple(() =>
        {
            Assert.That(PlanRecoveryContinuationPolicy.ShouldClearAfterPromptCompletion(
                continuation, "PLAN-1", "PLAN-1-001", promptCompleted: true), Is.True);
            Assert.That(PlanRecoveryContinuationPolicy.ShouldClearAfterPromptCompletion(
                continuation, "PLAN-1", "PLAN-1-001", promptCompleted: false), Is.False);
            Assert.That(PlanRecoveryContinuationPolicy.ShouldClearAfterPromptCompletion(
                continuation, "PLAN-1", "PLAN-1-002", promptCompleted: true), Is.False);
            Assert.That(PlanRecoveryContinuationPolicy.ShouldClearAfterPromptCompletion(
                null, "PLAN-1", "PLAN-1-001", promptCompleted: true), Is.False);
        });
    }

    private static PlanRecoveryRepositorySnapshot Snapshot(
        string head,
        string fingerprint,
        string status) => new(head, fingerprint, status);

    private static PlanRecoveryContinuationState Continuation(
        PlanRecoveryRepositorySnapshot snapshot) => new(
        "PLAN-1",
        "revision-1",
        "PLAN-1-001",
        snapshot,
        ["src/App.cs"]);

    [Test]
    public void SnapshotPathspec_ExcludesHostOwnedStateButKeepsProjectFiles()
    {
        var hostOwnedPaths = DecomposeWorktreePolicy.GetHostOwnedRuntimePaths(".squad");
        var pathspec = PlanRecoveryAssessmentSnapshotPolicy.BuildGitPathspec(hostOwnedPaths);

        Assert.Multiple(() =>
        {
            Assert.That(pathspec, Does.Contain("\":(exclude).squad/diagnostics/**\""));
            Assert.That(pathspec, Does.Contain("\":(exclude).squad/tasks.md\""));
            Assert.That(pathspec, Does.Not.Contain("\":(exclude).squad/**\""));
            Assert.That(pathspec, Does.Not.Contain(".squad/team.md"));
            Assert.That(pathspec, Does.Not.Contain(".squad/decisions.md"));
            Assert.That(pathspec, Does.Not.Contain("src/"));
        });
    }

    [Test]
    public void CompleteAssessment_WithPassedVerificationAndAttributedCommit_Parses()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":" assessment-1 ","classification":"complete",
             "summary":" Task is complete. ","remainingWork":[],
             "verification":{"status":"passed","command":"dotnet test","summary":"All tests passed."},
             "commits":[{"commitId":" c001 ","relation":"task","reason":"Implements the task."}]}
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out var response, out var error), Is.True, error);
        Assert.Multiple(() =>
        {
            Assert.That(response!.Classification, Is.EqualTo(PlanRecoveryClassification.Complete));
            Assert.That(response.Commits.Single().Relation, Is.EqualTo(PlanRecoveryCommitRelation.Task));
            Assert.That(response.RecoveryAssessmentId, Is.EqualTo("assessment-1"));
            Assert.That(response.Commits.Single().CommitId, Is.EqualTo("c001"));
        });
    }

    [Test]
    public void Assessment_WithTrailingCommasAndComments_ParsesTolerantly()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":"assessment-1","classification":"inconclusive","summary":"Needs review.",
             "remainingWork":[],"verification":null,
             "commits":[
               {"commitId":"c001","relation":"unknown","reason":"Unclear.",},
             ], // repairable JSON style emitted by some models
            }
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out var response, out var error), Is.True, error);
        Assert.That(response!.Classification, Is.EqualTo(PlanRecoveryClassification.Inconclusive));
    }

    [Test]
    public void UnrelatedCommit_MayOmitReasonForCompactResponse()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":"assessment-1","classification":"not_started",
             "summary":"No current task work exists.","remainingWork":[],"verification":null,
             "commits":[{"commitId":"c001","relation":"unrelated"}]}
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out var response, out var error), Is.True, error);
        Assert.That(response!.Commits.Single().Reason, Does.Contain("unrelated"));
    }

    [Test]
    public void RelevantCommit_MustExplainItsRelation()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":"assessment-1","classification":"inconclusive",
             "summary":"Potential task work exists.","remainingWork":[],"verification":null,
             "commits":[{"commitId":"c001","relation":"unknown"}]}
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Does.Contain("require a reason"));
    }

    [Test]
    public void InconclusiveAssessment_PreservesChronologicalSupportingCommits()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":"assessment-1","classification":"inconclusive",
             "summary":"Older work may implement the step.",
             "remainingWork":[],"verification":null,
             "commits":[{"commitId":"c001","relation":"unrelated","reason":"Recovery infrastructure."}],
             "supportingCommits":[
               {"commit":"bbbbbbbb","relation":"task","reason":"Introduced the feature."},
               {"commit":"cccccccc","relation":"unknown","reason":"May refine the feature."}
             ]}
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out var response, out var error), Is.True, error);
        Assert.Multiple(() =>
        {
            Assert.That(response!.SupportingCommits!.Select(commit => commit.Commit),
                Is.EqualTo(new[] { "bbbbbbbb", "cccccccc" }));
            Assert.That(response.SupportingCommits![1].Relation, Is.EqualTo(PlanRecoveryCommitRelation.Unknown));
        });
    }

    [Test]
    public void MarkerlessAssessment_NormalizesNullCollectionsAndClassificationCasing()
    {
        var text = """
            ```json
            {"recoveryAssessmentId":"assessment-1","classification":" Inconclusive ",
             "summary":"Needs review.",
             "remainingWork":null,"verification":null,"commits":null}
            ```
            """;

        var parsed = PlanRecoveryAssessmentParser.TryParse(text, out var response, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.True, error);
            Assert.That(response!.Classification, Is.EqualTo(PlanRecoveryClassification.Inconclusive));
            Assert.That(response.RemainingWork, Is.Empty);
            Assert.That(response.Commits, Is.Empty);
        });
    }

    [Test]
    public void CompleteAssessment_WithoutPassedVerification_IsRejected()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":"assessment-1","classification":"complete",
             "summary":"Looks complete.","remainingWork":[],
             "verification":{"status":"not_run","command":null,"summary":"Not run."},
             "commits":[]}
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Does.Contain("passed verification"));
    }

    [Test]
    public void CompleteAssessment_VerifiedNoOpWithEvidence_ParsesWithoutCommits()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":"assessment-1","classification":"complete",
             "completionKind":"verified-no-op","evaluatedCommit":"abcdef1",
             "summary":"The task was already satisfied.","remainingWork":[],
             "verification":{"status":"passed","command":"dotnet test","summary":"Passed."},
             "commits":[],
             "noOpEvidence":[{"requirement":"Existing behavior","observation":"Production wiring exists.","locations":["src/App.cs"]}]}
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out var response, out var error), Is.True, error);
        Assert.Multiple(() =>
        {
            Assert.That(response!.IsVerifiedNoOp, Is.True);
            Assert.That(response.EvaluatedCommit, Is.EqualTo("abcdef1"));
            Assert.That(response.NoOpEvidence, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void InvalidAssessment_ReportsAllRepairableFindingsTogether()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":"assessment-1","classification":"complete",
             "summary":"Looks complete.","remainingWork":[],
             "verification":{"status":"not_run","command":null,"summary":"Not run."},
             "commits":[{"commitId":"c001"}]}
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out _, out var error), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain("valid relation"));
            Assert.That(error, Does.Contain("passed verification"));
        });
    }

    [Test]
    public void PartialAssessment_WithoutRemainingWork_IsRejected()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":"assessment-1","classification":"partial",
             "summary":"Some work exists.","remainingWork":[],
             "verification":null,"commits":[]}
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Does.Contain("remaining work"));
    }

    [Test]
    public void UnknownCommitRelation_IsRejected()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":"assessment-1","classification":"inconclusive",
             "summary":"Cannot tell.","remainingWork":[],
             "verification":null,
             "commits":[{"commitId":"c001","relation":"maybe","reason":"Unclear."}]}
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out _, out var error), Is.False);
        Assert.That(error, Does.Contain("valid relation"));
    }

    [Test]
    public void SupersededCommitRelation_ParsesForRevisedTaskEvidence()
    {
        var text = Prefix + """
            {"recoveryAssessmentId":"assessment-1","classification":"not_started",
             "summary":"Only replaced work exists.","remainingWork":[],
             "verification":null,
             "commits":[{"commitId":"c001","relation":"superseded","reason":"Implements the old specification."}]}
            """;

        Assert.That(PlanRecoveryAssessmentParser.TryParse(text, out var response, out var error), Is.True, error);
        Assert.That(response!.Commits.Single().Relation, Is.EqualTo(PlanRecoveryCommitRelation.Superseded));
    }

    [Test]
    public void MatchesRequest_RejectsWrongAssessmentNonce()
    {
        var response = Response(
            PlanRecoveryClassification.Inconclusive,
            [Commit("c001", PlanRecoveryCommitRelation.Unknown)]);

        Assert.That(PlanRecoveryAssessmentValidator.MatchesRequest(
            response, "another-assessment"), Is.False);
    }

    [Test]
    public void CommitReferences_UseDeterministicShortIdsWithoutChangingShas()
    {
        var references = References("aaaaaaaa", "bbbbbbbb", "cccccccc");

        Assert.Multiple(() =>
        {
            Assert.That(references.Select(reference => reference.Id),
                Is.EqualTo(new[] { "c001", "c002", "c003" }));
            Assert.That(references.Select(reference => reference.Commit),
                Is.EqualTo(new[] { "aaaaaaaa", "bbbbbbbb", "cccccccc" }));
        });
    }

    [Test]
    public void EvidenceLog_PairsShortIdsWithRealShasForReadOnlyGitTools()
    {
        const string first = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string second = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var formatted = MainWindow.FormatPlanRecoveryCommitLog(
            $"{first}\tFirst commit\n{second}\tSecond commit",
            References(first, second));

        Assert.That(formatted, Is.EqualTo(
            $"c001\t{first}\tFirst commit\nc002\t{second}\tSecond commit"));
    }

    [Test]
    public void CompactResponse_SerializesOnlyNonceAndSemanticAssessmentData()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(Response(
            PlanRecoveryClassification.NotStarted,
            [Commit("c001", PlanRecoveryCommitRelation.Unrelated)]));

        Assert.Multiple(() =>
        {
            Assert.That(json, Does.Contain("\"recoveryAssessmentId\":\"assessment-1\""));
            Assert.That(json, Does.Contain("\"commitId\":\"c001\""));
            Assert.That(json, Does.Not.Contain("planId"));
            Assert.That(json, Does.Not.Contain("taskId"));
            Assert.That(json, Does.Not.Contain("revision"));
            Assert.That(json, Does.Not.Contain("baselineCommit"));
            Assert.That(json, Does.Not.Contain("assessedHead"));
        });
    }

    [Test]
    public void CommitCoverage_RejectsOmittedCommit()
    {
        var response = Response(
            PlanRecoveryClassification.Partial,
            [Commit("c001", PlanRecoveryCommitRelation.Task)]) with
        {
            RemainingWork = ["Finish tests"],
        };

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateCommitCoverage(
            response, References("bbbbbbbb", "cccccccc"), out _, out var error), Is.False);
        Assert.That(error, Does.Contain("every commit"));
    }

    [Test]
    public void CommitCoverage_ReportsMistypedAndMissingCommitIdsBeforeGitResolution()
    {
        var response = Response(
            PlanRecoveryClassification.NotStarted,
            [Commit("c003", PlanRecoveryCommitRelation.Unrelated)]);

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateCommitCoverage(
            response, References("bbbbbbbb", "cccccccc"), out _, out var error), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain("Missing: c001, c002"));
            Assert.That(error, Does.Contain("Not in the captured range: c003"));
        });
    }

    [Test]
    public void CommitCoverage_AggregatesListAndClassificationErrorsForSingleRepair()
    {
        var response = Response(
            PlanRecoveryClassification.NotStarted,
            [
                Commit("c001", PlanRecoveryCommitRelation.Task),
                Commit("c003", PlanRecoveryCommitRelation.Unrelated),
            ]);

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateCommitCoverage(
            response, References("bbbbbbbb", "cccccccc"), out _, out var error), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain("Missing: c002"));
            Assert.That(error, Does.Contain("Not in the captured range: c003"));
            Assert.That(error, Does.Contain("not started"));
            Assert.That(error, Does.Contain("superseded"));
        });
    }

    [Test]
    public void CommitCoverage_NotStartedAllowsSupersededOlderSpecification()
    {
        var response = Response(
            PlanRecoveryClassification.NotStarted,
            [Commit("c001", PlanRecoveryCommitRelation.Superseded)]);

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateCommitCoverage(
            response, References("bbbbbbbb"), out var attributed, out var error), Is.True, error);
        Assert.That(attributed, Is.Empty);
    }

    [TestCase("0123456789abcdef0123456789abcdef01234567", true)]
    [TestCase("0123456", true)]
    [TestCase("012345", false)]
    [TestCase("not-a-commit", false)]
    [TestCase("0123456\" --help", false)]
    public void SafeGitCommitIdentifier_AllowsOnlyBoundedHexadecimalIds(
        string value,
        bool expected)
    {
        Assert.That(
            PlanRecoveryAssessmentValidator.IsSafeGitCommitIdentifier(value),
            Is.EqualTo(expected));
    }

    [Test]
    public void ErrorReportLink_RoundTripsDetailedValidationFindings()
    {
        var report = PlanRecoveryAssessmentErrorReport.Build(
            "PLAN-1",
            "TASK-2",
            "assessment-3",
            "Missing commit abc. Classification contradicted relation task.");

        var target = PlanRecoveryAssessmentErrorReport.CreateLinkTarget(report);
        var decoded = PlanRecoveryAssessmentErrorReport.TryDecodeLinkTarget(target, out var restored);

        Assert.Multiple(() =>
        {
            Assert.That(decoded, Is.True);
            Assert.That(target, Does.StartWith(PlanRecoveryAssessmentErrorReport.LinkPrefix));
            Assert.That(restored, Is.EqualTo(report));
            Assert.That(restored, Does.Contain("Plan: PLAN-1"));
            Assert.That(restored, Does.Contain("Task: TASK-2"));
            Assert.That(restored, Does.Contain("Missing commit abc"));
            Assert.That(restored, Does.Contain("requested one corrected structured response"));
        });
    }

    [Test]
    public void ErrorReport_CorrectedAttemptExplainsTerminalSafeStop()
    {
        var report = PlanRecoveryAssessmentErrorReport.Build(
            "PLAN-1",
            "TASK-2",
            "assessment-3",
            "Passed verification was missing.",
            "Corrected assessment response");

        Assert.Multiple(() =>
        {
            Assert.That(report, Does.Contain("Response attempt: Corrected assessment response"));
            Assert.That(report, Does.Contain("corrected response still did not satisfy"));
            Assert.That(report, Does.Not.Contain("requested one corrected structured response"));
        });
    }

    [TestCase("https://example.com")]
    [TestCase("app://plan-recovery-assessment-error/not-base64!")]
    public void ErrorReportLink_RejectsUnrelatedOrMalformedTargets(string target)
    {
        Assert.That(
            PlanRecoveryAssessmentErrorReport.TryDecodeLinkTarget(target, out _),
            Is.False);
    }

    [Test]
    public void CommitCoverage_RejectsCompleteWithoutAttributedCommit()
    {
        var response = Response(
            PlanRecoveryClassification.Complete,
            [Commit("c001", PlanRecoveryCommitRelation.Unrelated)]);

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateCommitCoverage(
            response, References("bbbbbbbb"), out _, out var error), Is.False);
        Assert.That(error, Does.Contain("without identifying"));
    }

    [Test]
    public void CommitCoverage_VerifiedNoOpAllowsEmptyBaselineRange()
    {
        var response = Response(PlanRecoveryClassification.Complete, []) with
        {
            CompletionKind = DecomposeStepCompletionKind.VerifiedNoOp,
            EvaluatedCommit = "abcdef1",
            NoOpEvidence =
            [
                new PlanTaskNoOpEvidence("Existing behavior", "Production wiring exists.", ["src/App.cs"]),
            ],
        };

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateCommitCoverage(
            response, [], out var attributed, out var error), Is.True, error);
        Assert.That(attributed, Is.Empty);
    }

    [Test]
    public void CommitCoverage_VerifiedNoOpAllowsConcurrentUnattributedCommits()
    {
        var response = Response(
            PlanRecoveryClassification.Complete,
            [Commit("c001", PlanRecoveryCommitRelation.Unrelated)]) with
        {
            CompletionKind = DecomposeStepCompletionKind.VerifiedNoOp,
            EvaluatedCommit = "abcdef1",
            NoOpEvidence =
            [
                new PlanTaskNoOpEvidence("Existing behavior", "Production wiring exists.", ["src/App.cs"]),
            ],
        };

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateCommitCoverage(
            response, References("bbbbbbbb"), out var attributed, out var error), Is.True, error);
        Assert.That(attributed, Is.Empty);
    }

    [Test]
    public void CommitCoverage_VerifiedNoOpRejectsTaskAttributedCommit()
    {
        var response = Response(
            PlanRecoveryClassification.Complete,
            [Commit("c001", PlanRecoveryCommitRelation.Task)]) with
        {
            CompletionKind = DecomposeStepCompletionKind.VerifiedNoOp,
            EvaluatedCommit = "abcdef1",
            NoOpEvidence =
            [
                new PlanTaskNoOpEvidence("Existing behavior", "Production wiring exists.", ["src/App.cs"]),
            ],
        };

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateCommitCoverage(
            response, References("bbbbbbbb"), out _, out var error), Is.False);
        Assert.That(error, Does.Contain("cannot attribute intervening commits"));
    }

    [Test]
    public void CommitCoverage_PreservesHistoryOrderForAttributedCommits()
    {
        var response = Response(
            PlanRecoveryClassification.Partial,
            [
                Commit("c002", PlanRecoveryCommitRelation.Mixed),
                Commit("c001", PlanRecoveryCommitRelation.Task),
                Commit("c003", PlanRecoveryCommitRelation.Unrelated),
            ]) with
        {
            RemainingWork = ["Finish tests"],
        };

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateCommitCoverage(
            response,
            References("bbbbbbbb", "cccccccc", "dddddddd"),
            out var attributed,
            out var error), Is.True, error);
        Assert.That(attributed, Is.EqualTo(new[] { "bbbbbbbb", "cccccccc" }));
    }

    [Test]
    public void PlanEvidence_RejectsCompleteWhileIndependentVerificationIsUnresolved()
    {
        var task = new PlanTask(
            "TASK-1", "Task", "Task", [], "high", PlanTaskStatus.HumanReviewRequired,
            VerificationHistory:
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    "Production approval actions were not guarded.", [], ["Missing action guard"],
                    "No production action test.", ["Guard approve and reject."], "bbbbbbbb",
                    DateTimeOffset.UtcNow),
            ]);
        var plan = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(DateTimeOffset.UtcNow));
        var response = Response(
            PlanRecoveryClassification.Complete,
            [Commit("c001", PlanRecoveryCommitRelation.Task)]);

        var valid = PlanRecoveryAssessmentValidator.TryValidateAgainstPlanEvidence(
            plan, "TASK-1", response, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(valid, Is.False);
            Assert.That(error, Does.Contain("verification remains unresolved"));
            Assert.That(error, Does.Contain("Production approval actions were not guarded"));
        });
    }

    [Test]
    public void PlanEvidence_AllowsPartialWhileIndependentVerificationIsUnresolved()
    {
        var task = new PlanTask(
            "TASK-1", "Task", "Task", [], "high", PlanTaskStatus.HumanReviewRequired,
            VerificationHistory:
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.ReworkRequired, "Missing guard", [], ["Missing guard"],
                    "Tests incomplete", ["Add guard"], "bbbbbbbb", DateTimeOffset.UtcNow),
            ]);
        var plan = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(DateTimeOffset.UtcNow));
        var response = Response(
            PlanRecoveryClassification.Partial,
            [Commit("c001", PlanRecoveryCommitRelation.Task)]) with
        {
            RemainingWork = ["Add guard"],
        };

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateAgainstPlanEvidence(
            plan, "TASK-1", response, out var error), Is.True, error);
    }

    [Test]
    public void PlanEvidence_AllowsCompleteAfterLaterVerificationAcceptsTheWork()
    {
        var now = DateTimeOffset.UtcNow;
        var task = new PlanTask(
            "TASK-1", "Task", "Task", [], "high", PlanTaskStatus.HumanReviewRequired,
            VerificationHistory:
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.ReworkRequired, "Missing guard", [], ["Missing guard"],
                    "Tests incomplete", ["Add guard"], "bbbbbbbb", now.AddMinutes(-1)),
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.Accepted, "Guard and tests verified.", [], [],
                    "Tests passed", [], "cccccccc", now),
            ]);
        var plan = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(now));
        var response = Response(
            PlanRecoveryClassification.Complete,
            [Commit("c001", PlanRecoveryCommitRelation.Task)]);

        Assert.That(PlanRecoveryAssessmentValidator.TryValidateAgainstPlanEvidence(
            plan, "TASK-1", response, out var error), Is.True, error);
    }

    [Test]
    public void VerificationRecovery_ReconstructsCandidateFromDurableVerifyingHandoff()
    {
        var handoff = new PlanTaskHandoff(
            "abcdef1",
            "Implemented the completion footer.",
            ["SquadDash/MainWindow.xaml.cs"],
            new DecomposeStepVerification("passed", "dotnet build", "Build succeeded."),
            DateTimeOffset.UtcNow,
            [],
            ProofEvidence:
            [
                new PlanTaskProofEvidence("build", "build", "Build succeeded.", ["build.log"]),
            ]);
        var task = new PlanTask(
            "TASK-1", "Task", "Task", [], "high", PlanTaskStatus.Verifying,
            Handoff: handoff);
        var plan = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(DateTimeOffset.UtcNow));

        var created = PlanVerificationRecoveryPolicy.TryCreateCandidate(
            plan, "TASK-1", "abcdef1234567890", out var candidate, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(PlanVerificationRecoveryPolicy.CanResume(plan, "TASK-1"), Is.True);
            Assert.That(PlanVerificationRecoveryPolicy.TryGetAtomicCandidateCommit(
                plan, "TASK-1", out var atomicCandidate), Is.True);
            Assert.That(atomicCandidate, Is.EqualTo("abcdef1"));
            Assert.That(created, Is.True, error);
            Assert.That(candidate, Is.Not.Null);
            Assert.That(candidate!.Status, Is.EqualTo("complete"));
            Assert.That(candidate.Commit, Is.EqualTo("abcdef1234567890"));
            Assert.That(candidate.Verification?.Status, Is.EqualTo("passed"));
            Assert.That(candidate.ProofEvidence?.Single().RequirementId, Is.EqualTo("build"));
        });
    }

    [Test]
    public void VerificationRecovery_ReconstructsCandidateFromCleanWorktreePauseAfterRestart()
    {
        var handoff = new PlanTaskHandoff(
            "abcdef1",
            "Implemented the completion footer.",
            ["SquadDash/MainWindow.xaml.cs"],
            new DecomposeStepVerification("passed", "dotnet build", "Build succeeded."),
            DateTimeOffset.UtcNow,
            [],
            BaselineCommit: "1234567");
        var task = new PlanTask(
            "TASK-1", "Task", "Task", [], "high", PlanTaskStatus.VerificationPending,
            Handoff: handoff);
        var plan = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.WaitingForCleanWorktree,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(DateTimeOffset.UtcNow));

        var created = PlanVerificationRecoveryPolicy.TryCreateCandidate(
            plan, "TASK-1", "abcdef1234567890", out var candidate, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(PlanVerificationRecoveryPolicy.CanResume(plan, "TASK-1"), Is.True);
            Assert.That(created, Is.True, error);
            Assert.That(candidate, Is.Not.Null);
            Assert.That(candidate!.Commit, Is.EqualTo("abcdef1234567890"));
            Assert.That(candidate.Verification?.Status, Is.EqualTo("passed"));
        });
    }

    [Test]
    public void VerificationRecovery_RuntimeOwnedPreparationCanReconstructWhilePlanIsExecuting()
    {
        var task = new PlanTask(
            "TASK-1", "Task", "Task", [], "high", PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff(
                "abcdef1", "Candidate", ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                DateTimeOffset.UtcNow,
                BaselineCommit: "1234567"));
        var source = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.Executing,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(DateTimeOffset.UtcNow));
        var plan = source with
        {
            RuntimeState = PlanRuntimeState.FromLegacy(source) with
            {
                CurrentOperation = new PlanRuntimeOperation(
                    "review-operation", PlanRuntimeOperationKind.RetryAutomatedReview,
                    PlanRuntimeOperationStatus.Pending, DateTimeOffset.UtcNow, task.TaskId),
                Verification = new PlanRuntimeVerificationState(
                    "review-operation", task.TaskId, source.Revision,
                    PlanRuntimeVerificationStatus.Preparing, "abcdef1", 0),
            },
        };

        var created = PlanVerificationRecoveryPolicy.TryCreateCandidate(
            plan, task.TaskId, "abcdef1234567890", out var candidate, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(PlanVerificationRecoveryPolicy.CanResume(plan, task.TaskId), Is.False);
            Assert.That(created, Is.True, error);
            Assert.That(candidate!.Commit, Is.EqualTo("abcdef1234567890"));
        });
    }

    [Test]
    public void VerificationRecovery_RuntimeOwnedAcceptedCompletionCanReconstructWhilePlanIsExecuting()
    {
        const string commit = "abcdef1234567890";
        var now = DateTimeOffset.UtcNow;
        var task = new PlanTask(
            "TASK-1", "Task", "Task", [], "high", PlanTaskStatus.Executing,
            Handoff: new PlanTaskHandoff(
                commit, "Candidate", ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                now,
                BaselineCommit: "1234567"),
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
            ]);
        var source = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.Executing,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(now));
        var plan = source with
        {
            RuntimeState = PlanRuntimeState.FromLegacy(source) with
            {
                CurrentOperation = new PlanRuntimeOperation(
                    "completion-operation", PlanRuntimeOperationKind.CompleteAcceptedReview,
                    PlanRuntimeOperationStatus.Pending, now, task.TaskId),
                Verification = new PlanRuntimeVerificationState(
                    "completion-operation", task.TaskId, source.Revision,
                    PlanRuntimeVerificationStatus.PreparingCompletion, commit, 0),
            },
        };

        var created = PlanVerificationRecoveryPolicy.TryCreateCandidate(
            plan, task.TaskId, commit, out var candidate, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(PlanVerificationRecoveryPolicy.CanResume(plan, task.TaskId), Is.False);
            Assert.That(
                PlanRuntimeVerificationPolicy.OwnsCandidatePreparation(plan, task.TaskId),
                Is.True);
            Assert.That(created, Is.True, error);
            Assert.That(candidate!.Commit, Is.EqualTo(commit));
        });
    }

    [Test]
    public void VerificationRecovery_LegacySynthesizedHumanReviewCanRetryAutomatedReview()
    {
        var handoff = new PlanTaskHandoff(
            "abcdef1",
            "Implemented the completion footer.",
            ["SquadDash/MainWindow.xaml.cs"],
            new DecomposeStepVerification("passed", "dotnet test", "Tests passed."),
            DateTimeOffset.UtcNow);
        var task = new PlanTask(
            "TASK-1", "Task", "Task", [], "high", PlanTaskStatus.HumanReviewRequired,
            Handoff: handoff);
        var plan = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(DateTimeOffset.UtcNow),
            new PlanInterruptionData(
                "Independent verification did not return the required structured result after two attempts.",
                PlanRecoveryState.PendingRecovery,
                1,
                InterruptedTaskId: task.TaskId,
                AttentionCategory: PlanAttentionCategory.RecoveryDecisionRequired));

        Assert.That(PlanVerificationRecoveryPolicy.CanResume(plan, task.TaskId), Is.True);
    }

    [Test]
    public void VerificationRecovery_RuntimeRetryEvidenceSurvivesGenericUnexpectedState()
    {
        var task = new PlanTask(
            "TASK-1",
            "Task",
            "Task",
            [],
            "high",
            PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff(
                "abcdef1",
                "Implemented the candidate.",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Tests passed."),
                DateTimeOffset.UtcNow),
            VerificationHistory:
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    "Independent verification could not produce a trustworthy structured verdict after one envelope repair.",
                    [],
                    ["Missing verification result."],
                    "Test adequacy could not be independently classified.",
                    [],
                    "abcdef1",
                    DateTimeOffset.UtcNow),
            ]);
        var plan = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(DateTimeOffset.UtcNow),
            new PlanInterruptionData(
                "Plan execution stopped before the current task was accepted.",
                PlanRecoveryState.PendingRecovery,
                0,
                InterruptedTaskId: task.TaskId,
                AttentionCategory: PlanAttentionCategory.UnexpectedState));

        Assert.That(PlanVerificationRecoveryPolicy.CanResume(plan, task.TaskId), Is.True);
    }

    [Test]
    public void VerificationRecovery_ReconstructsVerifiedNoOpWithoutInventingTaskCommit()
    {
        var evidence = new PlanTaskNoOpEvidence(
            "Existing behavior", "Production wiring already satisfies the task.", ["src/App.cs"]);
        var task = new PlanTask(
            "TASK-1", "Task", "Task", [], "high", PlanTaskStatus.Verifying,
            Handoff: new PlanTaskHandoff(
                null,
                "The task was already satisfied.",
                [],
                new DecomposeStepVerification("passed", "dotnet test", "Build succeeded."),
                DateTimeOffset.UtcNow,
                CompletionKind: DecomposeStepCompletionKind.VerifiedNoOp,
                EvaluatedCommit: "abcdef1",
                NoOpEvidence: [evidence]));
        var plan = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(DateTimeOffset.UtcNow));

        var created = PlanVerificationRecoveryPolicy.TryCreateCandidate(
            plan, "TASK-1", "abcdef1234567890", out var candidate, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(PlanVerificationRecoveryPolicy.CanResume(plan, "TASK-1"), Is.True);
            Assert.That(PlanVerificationRecoveryPolicy.TryGetAtomicCandidateCommit(plan, "TASK-1", out _), Is.False);
            Assert.That(created, Is.True, error);
            Assert.That(candidate!.IsVerifiedNoOp, Is.True);
            Assert.That(candidate.Commit, Is.Null);
            Assert.That(candidate.EvaluatedCommit, Is.EqualTo("abcdef1234567890"));
            Assert.That(candidate.NoOpEvidence, Is.EqualTo(new[] { evidence }));
        });
    }

    [TestCase(PlanTaskStatus.Executing, "passed")]
    [TestCase(PlanTaskStatus.Verifying, "not_run")]
    public void VerificationRecovery_RequiresVerificationStageAndPassedCandidateBuild(
        string taskStatus,
        string buildStatus)
    {
        var task = new PlanTask(
            "TASK-1", "Task", "Task", [], "high", taskStatus,
            Handoff: new PlanTaskHandoff(
                "abcdef1", "Candidate", [],
                new DecomposeStepVerification(buildStatus, null, null),
                DateTimeOffset.UtcNow));
        var plan = new Plan(
            "PLAN-1", "rev-1", PlanSource.Inbox, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [task], [], new PlanProgress(0, 1),
            new PlanTimestamps(DateTimeOffset.UtcNow));

        Assert.Multiple(() =>
        {
            Assert.That(PlanVerificationRecoveryPolicy.CanResume(plan, "TASK-1"), Is.False);
            Assert.That(PlanVerificationRecoveryPolicy.TryGetAtomicCandidateCommit(
                plan, "TASK-1", out _), Is.False);
        });
    }

    [Test]
    public void RecoveryFallback_PreservesSoleUnverifiedCompletionAsInconclusive()
    {
        var response = Response(
            PlanRecoveryClassification.Complete,
            [Commit("c001", PlanRecoveryCommitRelation.Task)]) with
        {
            Verification = new DecomposeStepVerification("not_run", null, "Build unavailable."),
        };

        var downgraded = PlanRecoveryAssessmentFallbackPolicy.TryDowngradeUnverifiedComplete(
            response,
            PlanRecoveryAssessmentFallbackPolicy.UnverifiedCompleteError,
            out var result);

        Assert.Multiple(() =>
        {
            Assert.That(downgraded, Is.True);
            Assert.That(result!.Classification, Is.EqualTo(PlanRecoveryClassification.Inconclusive));
            Assert.That(result.Summary, Does.Contain("independent verification was not passed"));
            Assert.That(result.Commits, Is.EqualTo(response.Commits));
        });
    }

    [Test]
    public void RecoveryFallback_DoesNotHideAdditionalValidationFailures()
    {
        var response = Response(
            PlanRecoveryClassification.Complete,
            [Commit("c001", PlanRecoveryCommitRelation.Task)]) with
        {
            Verification = new DecomposeStepVerification("not_run", null, "Build unavailable."),
        };

        Assert.That(PlanRecoveryAssessmentFallbackPolicy.TryDowngradeUnverifiedComplete(
            response,
            PlanRecoveryAssessmentFallbackPolicy.UnverifiedCompleteError +
            " Every assessed commit requires a valid relation.",
            out _), Is.False);
    }

    [Test]
    public void RepositoryChangeRetryPolicy_AllowsExactlyOneAutomaticReassessment()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PlanRecoveryAssessmentRetryPolicy.CanRetryRepositoryChange(0), Is.True);
            Assert.That(PlanRecoveryAssessmentRetryPolicy.CanRetryRepositoryChange(1), Is.False);
            Assert.That(PlanRecoveryAssessmentRetryPolicy.CanRetryRepositoryChange(2), Is.False);
        });
    }

    private static PlanRecoveryCommitAssessment Commit(string commitId, string relation) =>
        new(commitId, relation, "Evidence");

    private static IReadOnlyList<PlanRecoveryCommitReference> References(params string[] commits) =>
        PlanRecoveryAssessmentValidator.CreateCommitReferences(commits);

    private static PlanRecoveryAssessmentResponse Response(
        string classification,
        IReadOnlyList<PlanRecoveryCommitAssessment> commits) =>
        new(
            "assessment-1",
            classification,
            "Summary",
            [],
            new DecomposeStepVerification("passed", "dotnet test", "Passed"),
            commits);
}
