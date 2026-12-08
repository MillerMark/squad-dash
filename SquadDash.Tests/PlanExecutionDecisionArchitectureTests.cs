using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanExecutionDecisionArchitectureTests
{
    [Test]
    public void ValidationFinalization_DoesNotChooseRetryBudgetsInsideMainWindow()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var region = SourceRegion(
            source,
            "private async Task FinalizeValidationTurnAsync(",
            "private void FailValidationWithRecovery(");

        Assert.Multiple(() =>
        {
            Assert.That(region, Does.Contain("PlanValidationTurnRecoveryPolicy.Resolve("));
            Assert.That(region, Does.Not.Contain("ValidationRepairCount <"));
            Assert.That(region, Does.Not.Contain("ValidationProviderRetryCount <="));
        });
    }

    [Test]
    public void PreIterationBoundary_UsesSingleExternalDecision()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var region = SourceRegion(
            source,
            "private async Task DrainQueueBeforeLoopIterationAsync(",
            "private bool LastTurnNeedsInput(");

        Assert.Multiple(() =>
        {
            Assert.That(region,
                Does.Contain("PlanExecutionBoundaryPolicy.ResolvePreIterationDecision("));
            Assert.That(region, Does.Not.Contain("ResolveUnsatisfiedStop("));
            Assert.That(region, Does.Not.Contain("ApprovalGateReadinessEvaluator.GetReadyGateIds("));
        });
    }

    [Test]
    public void AcceptedRevisionContinuation_DoesNotInspectPlanStateInsideMainWindow()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var region = SourceRegion(
            source,
            "private async Task ContinueAfterApprovedPlanRevisionAsync(",
            "private void AppendPlanRevisionApprovalCard(");

        Assert.Multiple(() =>
        {
            Assert.That(region,
                Does.Contain("PlanExecutionBoundaryPolicy.ResolveAfterAcceptedRevision("));
            Assert.That(region, Does.Not.Contain("PlanTaskStatus."));
            Assert.That(region, Does.Not.Contain("RevisedAt"));
            Assert.That(region, Does.Not.Contain("VerificationHistory"));
        });
    }

    [Test]
    public void StepResultRecovery_PrefersDurableRuntimeCounters()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var region = SourceRegion(
            source,
            "private async Task FinalizeExecutingPlanIterationAsync(",
            "private async Task<PlanExecutionRecoveryAction?> RecordAuthoritativeResultRejectionAsync(");

        Assert.Multiple(() =>
        {
            Assert.That(region, Does.Contain("PlanExecutionRecoveryPolicy.ResolvePersisted("));
            Assert.That(region, Does.Contain("PlanResultInterruptionPolicy.ResolvePersisted("));
            Assert.That(region, Does.Not.Contain("PlanExecutionRecoveryPolicy.Resolve(\n"));
        });
    }

    [Test]
    public void PlanSpecificStops_AreCataloguedOutsideMainWindow()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var stopReasons = new[]
        {
            "plan-validation-failed",
            "authoritative-plan-runtime-stop",
            "plan-revision-awaiting-approval",
            "pause-plan-after-step",
            "human-review-required",
            "plan-blocked",
            "gate-approval-required",
            "plan-complete",
        };

        Assert.Multiple(() =>
        {
            Assert.That(source, Does.Contain("PlanLoopStopSurfacePolicy.Resolve(reason)"));
            foreach (var reason in stopReasons)
                Assert.That(source, Does.Not.Contain($"SuppressLoopResume(\"{reason}\")"), reason);
        });
    }

    [Test]
    public void RecoveryStop_PersistsOwnerBeforeRequestingLoopStop()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var region = SourceRegion(
            source,
            "private void StopAndOfferDecomposeRecovery(",
            "private async Task ReconcileInterruptedPlanTaskEvidenceAsync(");
        var persistence = region.IndexOf(
            "PlanInterruptionPersistence.ApplyRecovery(",
            StringComparison.Ordinal);
        var stop = region.IndexOf(
            "RequestPlanLoopStop(PlanLoopStopReason.Recovery)",
            StringComparison.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(persistence, Is.GreaterThanOrEqualTo(0));
            Assert.That(stop, Is.GreaterThan(persistence),
                "A loop callback must never outrun persistence of its recovery owner.");
        });
    }

    [Test]
    public void RecoveryTransitions_AreNotImplementedInsideMainWindow()
    {
        var source = ReadSource("MainWindow.xaml.cs");

        Assert.Multiple(() =>
        {
            Assert.That(source, Does.Not.Contain("private void TryPublishPlanBlocked("));
            Assert.That(source, Does.Not.Contain("private void TryPublishPlanInterrupted("));
            Assert.That(source, Does.Contain("PlanInterruptionPersistence.ApplyRecovery("));
        });
    }

    [Test]
    public void VerificationResponseClassification_IsExternalAndCarriesRetryDisposition()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var region = SourceRegion(
            source,
            "private async Task FinalizeTaskVerificationTurnAsync(",
            "private void PublishPlanCompletionSummary(");

        Assert.Multiple(() =>
        {
            Assert.That(region, Does.Contain("PlanTaskVerificationResponsePolicy.Assess("));
            Assert.That(region, Does.Contain("responseAssessment.DiscardRawResponseBeforeRetry"));
            Assert.That(region, Does.Contain("responseAssessment.RetryKind"));
            Assert.That(region, Does.Not.Contain("PlanTaskVerificationRetryPolicy.Resolve("));
            Assert.That(region, Does.Not.Contain("verification.PlanId"));
            Assert.That(region, Does.Not.Contain("verification.EvaluatedCommit"));
        });
    }

    [Test]
    public void VerificationRetryPromptSelection_UsesDurableExternalRepairState()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var region = SourceRegion(
            source,
            "private async Task<string?> PrepareExecutingPlanIterationAsync()",
            "private async Task FinalizeExecutingPlanIterationAsync()");

        Assert.Multiple(() =>
        {
            Assert.That(region, Does.Contain("PlanTaskVerificationRepairState.Resolve("));
            Assert.That(region, Does.Not.Contain("PlanTaskVerificationRetryPolicy.Resolve("));
            Assert.That(region, Does.Not.Contain("VerificationEnvelopeRepairCount > 0"));
            Assert.That(source, Does.Not.Contain("VerificationEnvelopeRepairCount ="),
                "MainWindow must apply the external repair-state transition instead of mutating retry metadata.");
            Assert.That(source, Does.Not.Contain("VerificationRepairKind ="));
        });
    }

    [Test]
    public void RecoveryCardDetailLabelDecision_RemainsOutsideMainWindow()
    {
        var source = ReadSource("MainWindow.xaml.cs");

        Assert.Multiple(() =>
        {
            Assert.That(source, Does.Contain(
                "PlanAttentionCardPresentationBuilder.ResolveDetailLabel(attentionCard)"));
            Assert.That(source, Does.Not.Contain(
                "attentionCard.Category is PlanAttentionCategory.HumanVerificationRequired or"));
            Assert.That(source, Does.Not.Contain(
                "attentionCard.Category == PlanAttentionCategory.RecoveryDecisionRequired"));
        });
    }

    [Test]
    public void AcceptedVerificationFollowUpPresentation_RemainsOutsideMainWindow()
    {
        var source = ReadSource("MainWindow.xaml.cs");

        Assert.Multiple(() =>
        {
            Assert.That(source, Does.Contain(
                "PlanTaskVerificationAcceptancePresentation.Build("));
            Assert.That(source, Does.Not.Contain(
                "verification.OutOfScopeObservations"));
            Assert.That(source, Does.Not.Contain(
                "Non-blocking follow-up note"));
        });
    }

    [Test]
    public void RecoveryActionExecutionRouting_RemainsOutsideMainWindow()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var transcriptCard = SourceRegion(
            source,
            "private void AppendDecomposeRecoveryActions(",
            "private sealed record PendingPlanRecoveryAssessment(");
        var responseDispatch = SourceRegion(
            source,
            "private async Task<bool> TryApplyDecomposeRecoveryFromResponseAsync(",
            "private async Task<bool> ResumeSafelyResumablePlanAsync(");

        Assert.Multiple(() =>
        {
            Assert.That(transcriptCard,
                Does.Contain("PlanRecoveryExecutionRoutingPolicy.Resolve("));
            Assert.That(transcriptCard,
                Does.Not.Contain("primaryRecoveryAction?.Kind == PlanRecoveryPrimaryActionKind.ResumeVerification"));
            Assert.That(responseDispatch,
                Does.Contain("PlanRecoveryExecutionRoutingPolicy.ResolveProtocolAction(decision.Action)"));
            Assert.That(responseDispatch,
                Does.Not.Contain("decision.Action is \"resume-verification\" or \"assess-and-continue\""));
        });
    }

    [Test]
    public void RecoveryViewerFailure_NamesTheSelectedActionInsteadOfAssumingAcceptance()
    {
        var source = ReadSource("PlanViewerWindow.cs");
        var region = SourceRegion(
            source,
            "if (onAdoptVerifiedCommitRange is not null && interruptedTask is not null)",
            "if (!primaryOwnsContinuation && onContinueInterruptedTask is not null");

        Assert.Multiple(() =>
        {
            Assert.That(region, Does.Contain("recoveryActionLabel"));
            Assert.That(region, Does.Contain("Plan recovery action '{recoveryActionLabel}' failed"));
            Assert.That(region, Does.Not.Contain("The completed step could not be accepted"));
            Assert.That(region, Does.Not.Contain("Accept completed plan step failed"));
        });
    }

    [Test]
    public void InitialPlanActions_DoNotContainLegacyUserAcceptanceBranches()
    {
        var source = ReadSource("MainWindow.xaml.cs");

        Assert.Multiple(() =>
        {
            Assert.That(source, Does.Not.Contain("if (action == \"collect\")"));
            Assert.That(source, Does.Not.Contain("if (action == \"add-to-backlog\")"));
            Assert.That(source, Does.Not.Contain("MarkActionUsed(messageId, \"Add to Plans\")"));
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
