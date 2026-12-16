namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanExecutionResumeEnvelopeTests
{
    [Test]
    public void RestartReclaim_PreservesAttemptRecoveryLimitsAndTaskBaseline()
    {
        var attempt = PlanExecutionAttemptState.CreateGeneric(
            "PLAN-1", "PLAN-1-007", "revision-1", "C:\\repo");
        var prior = new ActiveLoopExecutionState(
            "old-loop.md",
            "PLAN-1",
            "PLAN-1",
            "revision-1",
            attempt,
            LastCompletedIteration: 6,
            RecoveryTaskId: "PLAN-1-007",
            RecoveryAttemptId: attempt.AttemptId,
            RepairRequestCount: 1,
            FreshAttemptCount: 1,
            TaskBaselineCommit: "abc1234");

        var resumed = PlanExecutionResumeEnvelope.Create(
            "new-loop.md", "PLAN-1", "revision-1", 6, prior, true);

        Assert.Multiple(() =>
        {
            Assert.That(resumed.PlanExecutionAttempt?.AttemptId, Is.EqualTo(attempt.AttemptId));
            Assert.That(resumed.RepairRequestCount, Is.EqualTo(1));
            Assert.That(resumed.FreshAttemptCount, Is.EqualTo(1));
            Assert.That(resumed.TaskBaselineCommit, Is.EqualTo("abc1234"));
            Assert.That(resumed.LoopPath, Is.EqualTo("new-loop.md"));
        });
    }

    [Test]
    public void ManualStart_ArchivesPriorAttemptAndStartsWithCleanRecoveryBudget()
    {
        var attempt = PlanExecutionAttemptState.CreateGeneric(
            "PLAN-1", "PLAN-1-007", "revision-1", "C:\\repo");
        var prior = new ActiveLoopExecutionState(
            "old-loop.md", "PLAN-1", "PLAN-1", "revision-1", attempt,
            RecoveryTaskId: "PLAN-1-007",
            RepairRequestCount: 1,
            FreshAttemptCount: 1,
            TaskBaselineCommit: "abc1234");

        var started = PlanExecutionResumeEnvelope.Create(
            "new-loop.md", "PLAN-1", "revision-1", 0, prior, false);

        Assert.Multiple(() =>
        {
            Assert.That(started.PlanExecutionAttempt, Is.Null);
            Assert.That(started.PreviousPlanExecutionAttempts?.Single().Status, Is.EqualTo("interrupted"));
            Assert.That(started.RepairRequestCount, Is.Zero);
            Assert.That(started.FreshAttemptCount, Is.Zero);
            Assert.That(started.TaskBaselineCommit, Is.Null);
        });
    }

    [Test]
    public void AssessedPartialRecovery_IsPersistedInFreshExecutionAndRestartReclaim()
    {
        var assessed = new AssessedRecoveryContinuationState(
            "PLAN-1",
            "PLAN-1-001",
            "Most of the task is already implemented.",
            ["Set the attachment file reference."]);

        var started = PlanExecutionResumeEnvelope.Create(
            "loop.md", "PLAN-1", "revision-1", 0, null, false, assessed);
        var json = System.Text.Json.JsonSerializer.Serialize(started);
        var reloaded = ActiveLoopExecutionState.Normalize(
            System.Text.Json.JsonSerializer.Deserialize<ActiveLoopExecutionState>(json));
        var resumed = PlanExecutionResumeEnvelope.Create(
            "loop.md", "PLAN-1", "revision-1", 1, reloaded, true);

        Assert.Multiple(() =>
        {
            Assert.That(resumed.AssessedRecoveryContinuation?.TaskId, Is.EqualTo("PLAN-1-001"));
            Assert.That(resumed.AssessedRecoveryContinuation?.Summary,
                Is.EqualTo("Most of the task is already implemented."));
            Assert.That(resumed.AssessedRecoveryContinuation?.RemainingWork,
                Is.EqualTo(new[] { "Set the attachment file reference." }));
        });
    }

    [Test]
    public void PreservedWorkRecovery_RoundTripsAndSurvivesRestartReclaim()
    {
        var snapshot = new PlanRecoveryRepositorySnapshot(
            "abc1234",
            "fingerprint-1",
            " M src/App.cs");
        var continuation = new PlanRecoveryContinuationState(
            "PLAN-1",
            "revision-1",
            "PLAN-1-001",
            snapshot,
            ["src/App.cs"]);

        var started = PlanExecutionResumeEnvelope.Create(
            "loop.md", "PLAN-1", "revision-1", 0, null, false,
            recoveryContinuation: continuation);
        var json = System.Text.Json.JsonSerializer.Serialize(started);
        var reloaded = ActiveLoopExecutionState.Normalize(
            System.Text.Json.JsonSerializer.Deserialize<ActiveLoopExecutionState>(json));
        var resumed = PlanExecutionResumeEnvelope.Create(
            "loop.md", "PLAN-1", "revision-1", 0, reloaded, true);

        Assert.Multiple(() =>
        {
            Assert.That(resumed.RecoveryContinuation?.TaskId, Is.EqualTo("PLAN-1-001"));
            Assert.That(resumed.RecoveryContinuation?.RepositorySnapshot, Is.EqualTo(snapshot));
            Assert.That(resumed.RecoveryContinuation?.PreservedPaths,
                Is.EqualTo(new[] { "src/App.cs" }));
        });
    }

    [Test]
    public void BaselineOnlyRecovery_RoundTripsAndSurvivesRestartReclaim()
    {
        var snapshot = new PlanRecoveryRepositorySnapshot(
            "abc1234",
            "fingerprint-1",
            "?? pre-existing.wav",
            "worktree-1");
        var continuation = new PlanRecoveryContinuationState(
            "PLAN-1",
            "revision-1",
            "PLAN-1-001",
            snapshot,
            [],
            BaselineOnly: true);

        var started = PlanExecutionResumeEnvelope.Create(
            "loop.md", "PLAN-1", "revision-1", 0, null, false,
            recoveryContinuation: continuation);
        var json = System.Text.Json.JsonSerializer.Serialize(started);
        var reloaded = ActiveLoopExecutionState.Normalize(
            System.Text.Json.JsonSerializer.Deserialize<ActiveLoopExecutionState>(json));
        var resumed = PlanExecutionResumeEnvelope.Create(
            "loop.md", "PLAN-1", "revision-1", 0, reloaded, true);

        Assert.Multiple(() =>
        {
            Assert.That(resumed.RecoveryContinuation?.TaskId, Is.EqualTo("PLAN-1-001"));
            Assert.That(resumed.RecoveryContinuation?.RepositorySnapshot, Is.EqualTo(snapshot));
            Assert.That(resumed.RecoveryContinuation?.PreservedPaths, Is.Empty);
            Assert.That(resumed.RecoveryContinuation?.BaselineOnly, Is.True);
        });
    }

    [Test]
    public void EmptyPreservedPaths_WithoutBaselineOnlyLease_AreRejected()
    {
        var continuation = new PlanRecoveryContinuationState(
            "PLAN-1",
            "revision-1",
            "PLAN-1-001",
            new PlanRecoveryRepositorySnapshot("abc1234", "fingerprint-1"),
            []);

        var normalized = PlanRecoveryContinuationState.Normalize(
            continuation,
            "PLAN-1",
            "revision-1");

        Assert.That(normalized, Is.Null);
    }

    [Test]
    public void PreservedWorkRecovery_IsNotReusedForAnotherPlanRevision()
    {
        var continuation = new PlanRecoveryContinuationState(
            "PLAN-1",
            "revision-1",
            "PLAN-1-001",
            new PlanRecoveryRepositorySnapshot("abc1234", "fingerprint-1", " M src/App.cs"),
            ["src/App.cs"]);
        var prior = new ActiveLoopExecutionState(
            "loop.md", "PLAN-1", "PLAN-1", "revision-1",
            RecoveryContinuation: continuation);

        var normalizedForNewRevision = ActiveLoopExecutionState.Normalize(
            prior with { DecomposeRevision = "revision-2" });

        Assert.That(normalizedForNewRevision?.RecoveryContinuation, Is.Null);
    }

    [Test]
    public void ManualResume_RejectsPersistedRecoveryFromAnOlderDurableRevision()
    {
        var continuation = new PlanRecoveryContinuationState(
            "PLAN-1",
            "revision-1",
            "PLAN-1-001",
            new PlanRecoveryRepositorySnapshot("abc1234", "fingerprint-1", " M src/App.cs"),
            ["src/App.cs"]);

        var resolved = PlanRecoveryContinuationState.Normalize(
            continuation,
            "PLAN-1",
            activeRevision: "revision-2");

        Assert.That(resolved, Is.Null,
            "a manual resume must not let recovery from an older plan revision bypass preflight");
    }

    [TestCase(
        PlanRuntimeRepairKind.VerificationEnvelope,
        PlanTaskVerificationRetryKind.EnvelopeRepair)]
    [TestCase(
        PlanRuntimeRepairKind.VerificationNoResult,
        PlanTaskVerificationRetryKind.MissingResultRecovery)]
    public void VerificationRecovery_RoundTripsAndReclaimsPendingCandidateRetryKindAndActiveTask(
        string repairKind,
        PlanTaskVerificationRetryKind expectedRetryKind)
    {
        var pending = new PendingTaskVerification(
            "PLAN-1",
            "PLAN-1-007",
            "revision-1",
            "{\"status\":\"complete\"}",
            "abc1234",
            ["SquadDash/MainWindow.xaml.cs"],
            DateTimeOffset.UtcNow);
        var prior = new ActiveLoopExecutionState(
            "old-loop.md",
            "PLAN-1",
            "PLAN-1",
            "revision-1",
            TaskBaselineCommit: "abc1234",
            PendingTaskVerification: pending,
            ActiveVerificationTaskId: "PLAN-1-007",
            VerificationEnvelopeRepairCount: 1,
            VerificationRepairKind: repairKind);

        var json = System.Text.Json.JsonSerializer.Serialize(prior);
        var reloaded = ActiveLoopExecutionState.Normalize(
            System.Text.Json.JsonSerializer.Deserialize<ActiveLoopExecutionState>(json));

        var resumed = PlanExecutionResumeEnvelope.Create(
            "new-loop.md", "PLAN-1", "revision-1", 4, reloaded, true);

        Assert.Multiple(() =>
        {
            Assert.That(resumed.PendingTaskVerification?.TaskId, Is.EqualTo(pending.TaskId));
            Assert.That(resumed.ActiveVerificationTaskId, Is.EqualTo("PLAN-1-007"));
            Assert.That(resumed.VerificationEnvelopeRepairCount, Is.EqualTo(1));
            Assert.That(resumed.VerificationRepairKind, Is.EqualTo(repairKind));
            Assert.That(PlanTaskVerificationRepairState.Resolve(resumed, null),
                Is.EqualTo(expectedRetryKind));
            Assert.That(resumed.TaskBaselineCommit, Is.EqualTo("abc1234"));
            Assert.That(resumed.LastCompletedIteration, Is.EqualTo(4));
        });
    }
}
