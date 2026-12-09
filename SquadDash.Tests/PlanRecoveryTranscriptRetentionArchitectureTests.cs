namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRecoveryTranscriptRetentionArchitectureTests
{
    [Test]
    public void HostStatusEntry_DoesNotRetireCurrentApprovalCard()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var systemEntry = SourceRegion(
            source,
            "private TranscriptResponseEntry? ShowSystemTranscriptEntry(string text)",
            "private void MaybePublishRoutingIssueSystemEntry(");

        Assert.That(
            systemEntry,
            Does.Contain("preserveApprovalTranscriptCards: true"),
            "A host-owned status item must not consume a replacement approval card.");
    }

    [Test]
    public void ConversationTurn_StillRetiresEarlierApprovalCards()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var turnStart = SourceRegion(
            source,
            "private TranscriptTurnView BeginTranscriptTurn(TranscriptThreadState thread, string? prompt",
            "private TranscriptTurnView CreateTranscriptTurnView(");
        var guard = turnStart.IndexOf("if (!preserveApprovalTranscriptCards)", StringComparison.Ordinal);
        var retirement = turnStart.IndexOf(
            "RetireHistoricalApprovalTranscriptCards();",
            StringComparison.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(source, Does.Contain("bool preserveApprovalTranscriptCards = false"),
                "Normal coordinator turns must retain the historical-card default.");
            Assert.That(guard, Is.GreaterThanOrEqualTo(0));
            Assert.That(retirement, Is.GreaterThan(guard),
                "Only the explicit host-status exception may bypass approval-card retirement.");
        });
    }

    [Test]
    public void CoordinatorTurnStart_DoesNotRetireDurableInterruptedPlanRecoveryCard()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var turnStart = SourceRegion(
            source,
            "private TranscriptTurnView BeginTranscriptTurn(TranscriptThreadState thread, string? prompt",
            "private TranscriptTurnView CreateTranscriptTurnView(");

        Assert.That(turnStart, Does.Not.Contain("RemoveDecomposeRecoveryContainers"),
            "An unrelated queued or system turn must not erase the actionable recovery card.");
    }

    [Test]
    public void ExplicitRecoveryResolution_RetiresInterruptedPlanRecoveryCard()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var resolution = SourceRegion(
            source,
            "private void ResolveRecoveryTranscript(string outcome)",
            "private bool ReplaceLatestRenderedRecoveryStatus(");

        Assert.That(resolution, Does.Contain("RemoveDecomposeRecoveryContainers"),
            "The recovery card must be retired once an explicit recovery transition resolves it.");
    }

    [Test]
    public void SuccessfulAutomatedReviewRestart_RetiresInterruptedPlanRecoveryCard()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var reviewStart = SourceRegion(
            source,
            "private async Task<PlanRuntimeDecision> BeginAutomatedReviewHostAsync(",
            "private async Task QueuePlanRecoveryAssessmentAsync(");
        var startup = reviewStart.IndexOf("await StartDecomposeLoopAsync(", StringComparison.Ordinal);
        var retirement = reviewStart.IndexOf(
            "TranscriptQuickReplyFactory.RemoveDecomposeRecoveryContainers(",
            StringComparison.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(startup, Is.GreaterThanOrEqualTo(0));
            Assert.That(retirement, Is.GreaterThan(startup),
                "The old recovery card must remain available unless automated-review startup succeeds.");
            Assert.That(reviewStart[retirement..], Does.Contain("plan.PlanId"),
                "Only the resumed plan's recovery card should be retired.");
        });
    }

    [Test]
    public void RecoveryBaselineDecision_IsOwnedOutsideMainWindow()
    {
        var mainWindow = ReadSource("MainWindow.xaml.cs");
        var resolver = ReadSource("PlanRecoveryBaselineResolver.cs");

        Assert.Multiple(() =>
        {
            Assert.That(mainWindow, Does.Not.Contain("ResolvePlanRecoveryBaselineAsync("));
            Assert.That(resolver, Does.Contain("SelectRecordedCandidate("));
            Assert.That(resolver, Does.Contain("\"task-handoff\""));
        });
    }

    [Test]
    public void WorkspaceRestoration_ReconstructsInterruptedPlanRecoveryCardFromDurableState()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var restoration = SourceRegion(
            source,
            "private void RestoreInterruptedPlanRecoverySurfaces(string? onlyPlanId = null, bool readOnly = false)",
            "private async Task RestoreWaitingForCleanWorktreeRecoverySurfaceAsync()");

        Assert.Multiple(() =>
        {
            Assert.That(restoration, Does.Contain("ResolvePlanRecoverySurfaceOwner(plan)"));
            Assert.That(restoration, Does.Contain("owner != PlanRecoverySurfaceOwner.InterruptedPlan"));
            Assert.That(restoration, Does.Contain("AppendDecomposeRecoveryActions(pendingPlan, taskId)"),
                "Hydration must rebuild the live controls when the durable interruption remains actionable.");
            Assert.That(source, Does.Contain(
                "TraceWorkspaceLoadPhase(\"interrupted-plan-recovery-surfaces\", () => RestoreInterruptedPlanRecoverySurfaces(readOnly: true))"),
                "Workspace hydration must reconstruct controls without persisting recovery repairs.");
        });
    }

    private static string ReadSource(string fileName)
    {
        var root = TestContext.CurrentContext.TestDirectory;
        while (!string.IsNullOrEmpty(root))
        {
            var candidate = Path.Combine(root, "SquadDash", fileName);
            if (File.Exists(candidate))
                return File.ReadAllText(candidate);
            root = Path.GetDirectoryName(root)!;
        }

        throw new FileNotFoundException($"Could not locate {fileName} under repository root.");
    }

    private static string SourceRegion(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"Missing start marker: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.That(end, Is.GreaterThan(start), $"Missing end marker: {endMarker}");
        return source[start..end];
    }
}
