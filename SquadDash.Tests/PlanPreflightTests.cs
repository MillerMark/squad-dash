using NUnit.Framework;
using System.Collections.Generic;

namespace SquadDash.Tests;

/// <summary>
/// Verifies the shape and contract of <see cref="PlanPreflightBlockedException"/>.
/// </summary>
[TestFixture]
internal sealed class PlanPreflightTests
{
    [Test]
    public void RepositoryRequired_OffersInitializationAndAutomaticPlanContinuation()
    {
        var exception = new PlanPreflightBlockedException(
            PlanPreflightBlockedException.RepositoryInitializationRequiredCondition,
            [],
            "feature/calculator");

        var content = PlanPreflightRecoveryContent.From(exception);

        Assert.Multiple(() =>
        {
            Assert.That(exception.RequiresRepositoryInitialization, Is.True);
            Assert.That(content.Title, Is.EqualTo("Git repository required"));
            Assert.That(content.Summary, Does.Contain("does not have an active Git branch"));
            Assert.That(content.Summary, Does.Contain("No plan work was started"));
            Assert.That(content.ChangedFilesSummary, Is.Empty);
            Assert.That(content.RecoveryGuidance, Does.Contain("Initialize repository and start plan"));
            Assert.That(content.RecoveryGuidance, Does.Contain("continue the interrupted plan action automatically"));
            Assert.That(content.TechnicalDetails, Does.Contain("feature/calculator"));
        });
    }

    [Test]
    public void RecoveryContent_ExplainsThatPlanDidNotStartAndListsEveryPath()
    {
        var exception = new PlanPreflightBlockedException(
            "Uncommitted changes", [".squad/tasks.md", "src/App.cs"], "feature/recovery");

        var content = PlanPreflightRecoveryContent.From(exception);

        Assert.Multiple(() =>
        {
            Assert.That(content.Title, Is.EqualTo("Plan not started"));
            Assert.That(content.Summary, Does.Contain("No plan work was started"));
            Assert.That(content.Summary, Does.Contain("feature/recovery"));
            Assert.That(content.ChangedFilesSummary, Does.Contain(".squad/tasks.md"));
            Assert.That(content.ChangedFilesSummary, Does.Contain("src/App.cs"));
            Assert.That(content.RecoveryGuidance, Does.Contain("commit or stash"));
            Assert.That(content.RecoveryGuidance, Does.Contain("will not discard"));
            Assert.That(content.TechnicalDetails, Does.Contain("Changed files: 2"));
            Assert.That(content.ClipboardText, Does.Contain("Plan not started"));
            Assert.That(content.ClipboardText, Does.Contain("feature/recovery"));
            Assert.That(content.ClipboardText, Does.Contain("src/App.cs"));
        });
    }

    [Test]
    public void WaitingForCleanWorktreeVerification_ExplainsPreservedHandoffAndAutomaticResume()
    {
        var exception = new PlanPreflightBlockedException(
            "Uncommitted changes", ["SquadDash/PlanViewerLiveSyncHandler.cs"], targetBranch: null);

        var content = PlanPreflightRecoveryContent.FromWaitingForCleanWorktree(
            exception,
            "AvalonEdit Region Editor & Language Picker",
            "Bundle custom grammars",
            "abc123");

        Assert.Multiple(() =>
        {
            Assert.That(content.Title, Is.EqualTo("Verification paused — workspace changes detected"));
            Assert.That(content.Summary, Is.EqualTo(
                "SquadDash found uncommitted changes outside this step’s recorded commit. " +
                "Plan execution has paused to avoid mixing these changes with plan work."));
            Assert.That(content.ChangedFilesSummary, Does.Contain("PlanViewerLiveSyncHandler.cs"));
            Assert.That(content.RecoveryGuidance, Is.EqualTo(
                "Commit or stash these files and plan execution will resume automatically."));
        });
    }

    [Test]
    public void WaitingForCleanWorktreePlan_UsesPlanWordingWithoutClaimingARecordedStepCommit()
    {
        var exception = new PlanPreflightBlockedException(
            "Uncommitted changes", ["src/Unrelated.cs"], targetBranch: null);

        var content = PlanPreflightRecoveryContent.FromWaitingForCleanWorktree(
            exception,
            "Safe Squad compatibility",
            verificationTaskTitle: null);

        Assert.Multiple(() =>
        {
            Assert.That(content.Title, Is.EqualTo("Plan paused — workspace changes detected"));
            Assert.That(content.Summary, Is.EqualTo(
                "SquadDash found uncommitted changes outside the plan’s recorded work. " +
                "Plan execution has paused to avoid mixing these changes with plan work."));
            Assert.That(content.Summary, Does.Not.Contain("step’s recorded commit"));
            Assert.That(content.RecoveryGuidance, Is.EqualTo(
                "Commit or stash these files and plan execution will resume automatically."));
        });
    }

    [Test]
    public void WaitingForCleanWorktreeVerificationWithoutCommit_DoesNotClaimARecordedStepCommit()
    {
        var exception = new PlanPreflightBlockedException(
            "Uncommitted changes", ["src/Unrelated.cs"], targetBranch: null);

        var content = PlanPreflightRecoveryContent.FromWaitingForCleanWorktree(
            exception,
            "Safe Squad compatibility",
            "Centralize capability decisions",
            recordedTaskCommit: null);

        Assert.That(content.Summary, Is.EqualTo(
            "SquadDash found uncommitted changes outside the plan’s recorded work. " +
            "Plan execution has paused to avoid mixing these changes with plan work."));
    }

    [Test]
    public void RestoredCleanVerificationHandoff_DoesNotShowZeroFileWarning()
    {
        var exception = new PlanPreflightBlockedException(
            "Uncommitted changes", [], targetBranch: null);

        var content = PlanPreflightRecoveryContent.FromWaitingForCleanWorktree(
            exception,
            "AvalonEdit Region Editor & Language Picker",
            "Bundle custom grammars",
            "abc123");

        Assert.Multiple(() =>
        {
            Assert.That(content.Title, Is.EqualTo("Verification ready to resume"));
            Assert.That(content.Summary, Does.Contain("after restart"));
            Assert.That(content.Summary, Does.Not.Contain("0 uncommitted"));
            Assert.That(content.ChangedFilesSummary, Is.Empty);
            Assert.That(content.RecoveryGuidance, Does.Contain("resume").And.Contain("automatically"));
        });
    }

    [Test]
    public void RecoveryContent_CapsVisiblePathsButCopiesEveryPath()
    {
        var paths = new[]
        {
            "src/One.cs",
            "src/Two.cs",
            "src/Three.cs",
            "src/Four.cs",
            "src/Five.cs",
        };
        var exception = new PlanPreflightBlockedException(
            "Uncommitted changes", paths, "feature/recovery");

        var content = PlanPreflightRecoveryContent.FromAmendment(
            exception,
            "Build guided-tour fixtures",
            "Clean up fixtures on every exit");

        Assert.Multiple(() =>
        {
            Assert.That(content.ChangedFilesSummary, Does.Contain("src/One.cs"));
            Assert.That(content.ChangedFilesSummary, Does.Contain("src/Three.cs"));
            Assert.That(content.ChangedFilesSummary, Does.Not.Contain("src/Four.cs"));
            Assert.That(content.ChangedFilesSummary, Does.Contain("+ 2 more files"));
            Assert.That(content.TechnicalDetails, Does.Not.Contain("src/Five.cs"));
            Assert.That(content.ClipboardText, Does.Contain("src/Four.cs"));
            Assert.That(content.ClipboardText, Does.Contain("src/Five.cs"));
        });
    }

    [Test]
    public void PreservedWorkRecoveryContent_WaitsInTranscriptAndExplainsAutomaticResume()
    {
        var exception = new PlanPreflightBlockedException(
            "Preserved work is uncommitted",
            ["SquadDash/MainWindow.xaml.cs", "SquadDash.Tests/RecoveryTests.cs"],
            "feature/recovery");

        var content = PlanPreflightRecoveryContent.FromPreservedWork(
            exception,
            "PLAN-005",
            "Step 10");

        Assert.Multiple(() =>
        {
            Assert.That(content.Title, Is.EqualTo("Waiting for task changes to be resolved"));
            Assert.That(content.Summary, Does.Contain("PLAN-005"));
            Assert.That(content.Summary, Does.Contain("plan remains stopped").IgnoreCase);
            Assert.That(content.RecoveryGuidance, Does.Contain("saved workspace baseline"));
            Assert.That(content.RecoveryGuidance,
                Does.Contain("Continue Step 10 with these Uncommitted Files"));
            Assert.That(content.RecoveryGuidance,
                Does.Contain("resume Step 10 using these files"));
            Assert.That(content.RecoveryGuidance,
                Does.Contain("commit only changes that belong to that step"));
            Assert.That(content.ChangedFilesSummary, Does.Contain("SquadDash/MainWindow.xaml.cs"));
            Assert.That(content.ClipboardText, Does.Contain("SquadDash.Tests/RecoveryTests.cs"));
        });
    }

    [Test]
    public void RecoveryRefresh_EmptyDirtyPaths_DoesNotBuildZeroFileWarning()
    {
        var exception = new PlanPreflightBlockedException(
            "Preserved work is uncommitted",
            ["SquadDash/MainWindow.xaml.cs"],
            "feature/recovery");

        var refreshed = PlanPreflightRecoveryContent.TryRefreshFromDirtyPaths(
            exception,
            [],
            current => PlanPreflightRecoveryContent.FromPreservedWork(current, "PLAN-005"));

        Assert.That(refreshed, Is.Null);
    }

    [Test]
    public void RecoveryRefresh_DirtyPaths_RebuildsContentFromCurrentPaths()
    {
        var exception = new PlanPreflightBlockedException(
            "Preserved work is uncommitted",
            ["old/path.cs"],
            "feature/recovery");

        var refreshed = PlanPreflightRecoveryContent.TryRefreshFromDirtyPaths(
            exception,
            ["new/path.cs"],
            current => PlanPreflightRecoveryContent.FromPreservedWork(current, "PLAN-005"));

        Assert.Multiple(() =>
        {
            Assert.That(refreshed, Is.Not.Null);
            Assert.That(refreshed!.Summary, Does.Contain("1 file changed"));
            Assert.That(refreshed.ChangedFilesSummary, Does.Contain("new/path.cs"));
            Assert.That(refreshed.ChangedFilesSummary, Does.Not.Contain("old/path.cs"));
            Assert.That(refreshed.TechnicalDetails, Does.Contain("Changed files: 1"));
        });
    }

    [TestCase(true, "abc123", "def456", true)]
    [TestCase(false, "abc123", "def456", false)]
    [TestCase(true, "abc123", "abc123", false)]
    [TestCase(true, null, "def456", false)]
    [TestCase(true, "abc123", null, false)]
    public void PreservedWorkCommitReadiness_RequiresCleanWorkspaceAndAdvancedHead(
        bool workspaceClean,
        string? headBeforeWait,
        string? currentHead,
        bool expected)
    {
        Assert.That(
            PlanRecoveryCommitReadiness.IsReady(workspaceClean, headBeforeWait, currentHead),
            Is.EqualTo(expected));
    }

    [TestCase(2, false, true)]
    [TestCase(2, true, false)]
    [TestCase(0, false, false)]
    public void PreservedWorkCommitReadiness_AllowsExplicitManualBypass(
        int preservedPathCount,
        bool allowUncommittedPreservedWork,
        bool expected)
    {
        Assert.That(
            PlanRecoveryCommitReadiness.RequiresCommit(
                preservedPathCount,
                allowUncommittedPreservedWork),
            Is.EqualTo(expected));
    }

    [Test]
    public void ReworkRecoveryContent_ExplainsThatReopenIsPreservedAndOffersResume()
    {
        var exception = new PlanPreflightBlockedException(
            "Uncommitted changes", [".squad/tasks.md", "tour.json"], "feature/rework");

        var content = PlanPreflightRecoveryContent.FromRework(
            exception,
            "Build guided-tour fixtures",
            "Add simulated notes");

        Assert.Multiple(() =>
        {
            Assert.That(content.Title, Is.EqualTo("Rework ready — execution paused"));
            Assert.That(content.Summary, Does.Contain("Add simulated notes"));
            Assert.That(content.Summary, Does.Contain("no new task work started"));
            Assert.That(content.RecoveryGuidance, Does.Contain("Resume Rework"));
            Assert.That(content.RecoveryGuidance, Does.Contain("will not submit them again"));
            Assert.That(content.ChangedFilesSummary, Does.Contain("tour.json"));
        });
    }

    [Test]
    public void ReworkPreflightPause_IsSafelyResumableAndRecognizesPendingAttempt()
    {
        var attempted = new PlanTaskAttempt(
            PlanTaskStatus.Complete,
            "abcdef1",
            System.DateTimeOffset.UtcNow,
            "Initial implementation",
            "changes-requested",
            "Adjust the guided tour.");
        var task = new PlanTask(
            "P-1", "Add simulated notes", "Description", [], "mid", PlanTaskStatus.Pending,
            AttemptHistory: [attempted]);
        var executing = new Plan(
            "P", "rev", PlanSource.Manual, PlanLifecycleStatus.Executing,
            "Build guided-tour fixtures", "feature/rework", "Summary",
            [task], [], new PlanProgress(0, 1), new PlanTimestamps(System.DateTimeOffset.UtcNow));
        var paused = PlanStoreUpdater.ApplyInterrupted(
            executing,
            PlanRecoveryResumePolicy.BuildReworkPreflightReason("Two files are dirty."),
            loopIteration: 0,
            interruptedTaskId: task.TaskId);

        Assert.Multiple(() =>
        {
            Assert.That(PlanRecoveryResumePolicy.HasPendingRework(executing), Is.True);
            Assert.That(PlanRecoveryResumePolicy.IsReworkPreflightPause(paused), Is.True);
            Assert.That(PlanRecoveryResumePolicy.IsSafelyResumable(paused), Is.True);
            Assert.That(paused.Progress.ExecutingTaskId, Is.Null);
        });
    }

    [Test]
    public void AcceptedWorkContinuation_IsSafelyResumableWithoutRepeatingCompletedTask()
    {
        var completed = new PlanTask(
            "P-1", "Accepted amendment", "Description", [], "high", PlanTaskStatus.Complete,
            Commit: "abcdef1");
        var next = new PlanTask(
            "P-2", "Next task", "Description", [completed.TaskId], "normal", PlanTaskStatus.Pending);
        var interruption = new PlanInterruptionData(
            "Preserved work for P-1 was adopted as abcdef1.",
            PlanRecoveryState.PendingRecovery,
            0,
            InterruptedTaskId: next.TaskId,
            LastCompletedTaskId: completed.TaskId,
            LastCommit: "abcdef1");
        var plan = new Plan(
            "P", "rev", PlanSource.Manual, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [completed, next], [],
            new PlanProgress(1, 2), new PlanTimestamps(System.DateTimeOffset.UtcNow),
            InterruptionData: interruption);

        Assert.Multiple(() =>
        {
            Assert.That(PlanRecoveryResumePolicy.IsAcceptedWorkContinuation(plan), Is.True);
            Assert.That(PlanRecoveryResumePolicy.IsSafelyResumable(plan), Is.True);
        });
    }

    [Test]
    public void TasklessAcceptedWorkTransition_HasNoPauseOrEndRecoveryTarget()
    {
        var completed = new PlanTask(
            "P-1", "Accepted amendment", "Description", [], "high", PlanTaskStatus.Complete,
            Commit: "abcdef1");
        var plan = new Plan(
            "P", "rev", PlanSource.Manual, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [completed], [],
            new PlanProgress(1, 1), new PlanTimestamps(System.DateTimeOffset.UtcNow),
            InterruptionData: new PlanInterruptionData(
                PlanRecoveryResumePolicy.BuildAcceptedWorkContinuationReason(
                    "Preserved work for P-1 was adopted as abcdef1."),
                PlanRecoveryState.PendingRecovery,
                0,
                LastCompletedTaskId: completed.TaskId,
                LastCommit: "abcdef1"));

        Assert.Multiple(() =>
        {
            Assert.That(PlanRecoveryResumePolicy.IsSafelyResumable(plan), Is.False);
            Assert.That(PlanRecoveryControlPolicy.HasActionableInterruption(plan), Is.False);
        });
    }

    [Test]
    public void RestorableApprovalBoundary_IncludesTasklessInterruptedGate()
    {
        var task = new PlanTask(
            "P-1", "Completed work", "Description", [], "high", PlanTaskStatus.Complete,
            Commit: "abcdef1");
        var gate = new PlanApprovalGate(
            "P-GATE", "Review completed work", [task.TaskId], [],
            PlanGateStatus.AwaitingApproval,
            ProofRequirements:
            [
                new PlanTaskProofRequirement(
                    "human-check", "human-observation", "Reviewer confirms the behavior."),
            ]);
        var plan = new Plan(
            "P", "rev", PlanSource.Manual, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [task], [gate],
            new PlanProgress(1, 1), new PlanTimestamps(System.DateTimeOffset.UtcNow),
            InterruptionData: new PlanInterruptionData(
                "The loop stopped before its first provider turn was dispatched.",
                PlanRecoveryState.PendingRecovery,
                0));

        Assert.Multiple(() =>
        {
            Assert.That(PlanRecoveryControlPolicy.HasActionableInterruption(plan), Is.False);
            Assert.That(PlanExecutionBoundaryPolicy.HasRestorableApprovalBoundary(plan), Is.True,
                "Startup must restore the gate card even though the stale top-level lifecycle says interrupted.");
        });
    }

    [Test]
    public void RestorableApprovalBoundary_DoesNotReplaceTaskOwnedInterruption()
    {
        var task = new PlanTask(
            "P-1", "Interrupted work", "Description", [], "high", PlanTaskStatus.Pending);
        var gate = new PlanApprovalGate(
            "P-GATE", "Independent review", [], [], PlanGateStatus.AwaitingApproval);
        var plan = new Plan(
            "P", "rev", PlanSource.Manual, PlanLifecycleStatus.Interrupted,
            "Plan", "feature/plan", "Summary", [task], [gate],
            new PlanProgress(0, 1), new PlanTimestamps(System.DateTimeOffset.UtcNow),
            InterruptionData: new PlanInterruptionData(
                "Task execution failed.", PlanRecoveryState.PendingRecovery, 0,
                InterruptedTaskId: task.TaskId));

        Assert.Multiple(() =>
        {
            Assert.That(PlanRecoveryControlPolicy.HasActionableInterruption(plan), Is.True);
            Assert.That(PlanExecutionBoundaryPolicy.HasRestorableApprovalBoundary(plan), Is.False,
                "A real task interruption must retain its recovery owner.");
        });
    }

    [Test]
    public void WaitingForCleanWorktree_IsSafelyResumableWithoutTaskFailure()
    {
        var task = new PlanTask(
            "P-1", "Pending work", "Description", [], "normal", PlanTaskStatus.Pending);
        var plan = new Plan(
            "P", "rev", PlanSource.Manual, PlanLifecycleStatus.Approved,
            "Plan", "feature/plan", "Summary", [task], [],
            new PlanProgress(0, 1), new PlanTimestamps(System.DateTimeOffset.UtcNow));

        var waiting = PlanStoreUpdater.ApplyWaitingForCleanWorktree(plan);

        Assert.Multiple(() =>
        {
            Assert.That(PlanRecoveryResumePolicy.IsSafelyResumable(waiting), Is.True);
            Assert.That(waiting.Tasks[0].Status, Is.EqualTo(PlanTaskStatus.Pending));
            Assert.That(waiting.InterruptionData, Is.Null);
        });
    }

    [Test]
    public void PlanPreflightBlockedException_Properties_StoredCorrectly()
    {
        var paths = new List<string> { "src/Foo.cs", "src/Bar.cs" };
        var ex = new PlanPreflightBlockedException("Uncommitted changes", paths, "feature/my-branch");

        Assert.Multiple(() =>
        {
            Assert.That(ex.Condition,     Is.EqualTo("Uncommitted changes"));
            Assert.That(ex.TargetBranch,  Is.EqualTo("feature/my-branch"));
            Assert.That(ex.ChangedPaths,  Has.Count.EqualTo(2));
            Assert.That(ex.ChangedPaths,  Does.Contain("src/Foo.cs"));
            Assert.That(ex.ChangedPaths,  Does.Contain("src/Bar.cs"));
        });
    }

    [Test]
    public void PlanPreflightBlockedException_IsNotInvalidOperationException()
    {
        var ex = new PlanPreflightBlockedException("Uncommitted changes", [], "main");

        Assert.That(ex, Is.Not.InstanceOf<System.InvalidOperationException>(),
            "PlanPreflightBlockedException must be its own type, not a subclass of InvalidOperationException.");
    }

    [Test]
    public void PlanPreflightBlockedException_Message_IncludesConditionAndBranch()
    {
        var ex = new PlanPreflightBlockedException(
            "Uncommitted changes",
            ["src/A.cs"],
            "feature/xyz");

        Assert.That(ex.Message, Does.Contain("Uncommitted changes"));
        Assert.That(ex.Message, Does.Contain("feature/xyz"));
    }

    [Test]
    public void PlanPreflightBlockedException_NullBranch_MessageOmitsBranchClause()
    {
        var ex = new PlanPreflightBlockedException("Uncommitted changes", ["src/A.cs"], targetBranch: null);

        // No branch text — message must still be well-formed
        Assert.That(ex.Message, Does.Contain("Uncommitted changes"));
        Assert.That(ex.Message, Does.Not.Contain("branch"));
    }

    [Test]
    public void PlanPreflightBlockedException_EmptyPaths_ZeroCount()
    {
        var ex = new PlanPreflightBlockedException("Uncommitted changes", [], "main");

        Assert.That(ex.ChangedPaths, Is.Empty);
        Assert.That(ex.Message,      Does.Contain("0 file(s)"));
    }

    [Test]
    public void PlanPreflightBlockedException_IsException()
    {
        var ex = new PlanPreflightBlockedException("Uncommitted changes", [], null);

        Assert.That(ex, Is.InstanceOf<System.Exception>());
    }
}
