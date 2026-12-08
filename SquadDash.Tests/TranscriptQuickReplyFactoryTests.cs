using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
internal sealed class TranscriptQuickReplyFactoryTests
{
    [Test, Apartment(ApartmentState.STA)]
    public void CorrectedPlan_RemovesLiveFailureNoticesWithoutTouchingOtherTranscriptContent()
    {
        var document = new FlowDocument();
        var nested = new Section();
        var failure = new Paragraph(new Run("Plan was not staged."))
        {
            Tag = new PlanStagingFailureTag("PLAN-A"),
        };
        nested.Blocks.Add(failure);
        nested.Blocks.Add(new Paragraph(new Run("Ordinary transcript content.")));
        document.Blocks.Add(nested);

        var removed = TranscriptQuickReplyFactory.RemovePlanStagingFailureNotices(
            document.Blocks,
            "PLAN-A");

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.EqualTo(1));
            Assert.That(nested.Blocks.Contains(failure), Is.False);
            Assert.That(nested.Blocks, Has.Count.EqualTo(1));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void MultiplePendingPlans_DoNotRemoveUncorrelatedLegacyFailure()
    {
        var document = new FlowDocument();
        var failure = new Paragraph(new Run("Plan was not staged."))
        {
            Tag = new PlanStagingFailureTag(null),
        };
        document.Blocks.Add(failure);

        var removed = TranscriptQuickReplyFactory.RemovePlanStagingFailureNotices(
            document.Blocks,
            "PLAN-A",
            includeLegacy: false);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.Zero);
            Assert.That(document.Blocks.Contains(failure), Is.True);
        });
    }

    [Test]
    public void CreateButton_UsesTranscriptFontAndSharedGeometry()
    {
        _ = Application.Current ?? new Application();

        var button = TranscriptQuickReplyFactory.CreateButton("Run plan", 19, tag: "payload");

        Assert.Multiple(() =>
        {
            Assert.That(button.FontSize, Is.EqualTo(19));
            Assert.That(button.Padding, Is.EqualTo(new Thickness(10, 4, 10, 4)));
            Assert.That(button.Margin, Is.EqualTo(new Thickness(0, 0, 8, 8)));
            Assert.That(button.MinHeight, Is.EqualTo(28));
            Assert.That(button.Tag, Is.EqualTo("payload"));
        });
    }

    [Test]
    public void CreateContainer_MarksPlanButtonsForLaterTranscriptZoomUpdates()
    {
        _ = Application.Current ?? new Application();
        var panel = new WrapPanel();
        var button = TranscriptQuickReplyFactory.CreateButton("Run plan", 14);
        panel.Children.Add(button);

        var container = TranscriptQuickReplyFactory.CreateContainer(panel);
        var buttons = TranscriptQuickReplyFactory.EnumerateButtons(container.Child).ToArray();

        Assert.That(TranscriptQuickReplyFactory.IsQuickReplyContainer(container), Is.True);
        Assert.That(buttons, Is.EqualTo(new[] { button }));
    }

    [Test]
    public void CreateContainer_MakesEmbeddedCardResponsiveToTranscriptWidth()
    {
        var card = new Border
        {
            Width = 400,
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var container = TranscriptQuickReplyFactory.CreateContainer(card);

        Assert.Multiple(() =>
        {
            Assert.That(container.Child, Is.SameAs(card));
            Assert.That(double.IsNaN(card.Width), Is.True);
            Assert.That(double.IsPositiveInfinity(card.MaxWidth), Is.True);
            Assert.That(card.HorizontalAlignment, Is.EqualTo(HorizontalAlignment.Stretch));
        });
    }

    [Test]
    public void CreateContainer_CardRegistersCopyableWithoutReplacingIdentityTag()
    {
        var identity = new PlanPreflightRecoveryTag("PLAN-1", "revision");
        var label = new TextBlock { Text = "Plan recovery details" };
        var card = new Border { Child = label };

        var container = TranscriptQuickReplyFactory.CreateContainer(card, identity);
        var copyable = TranscriptCardLayout.GetCopyable(container);

        Assert.Multiple(() =>
        {
            Assert.That(container.Tag, Is.SameAs(identity));
            Assert.That(copyable, Is.Not.Null);
            Assert.That(copyable!.GetCopyText(), Is.EqualTo("Plan recovery details"));
            Assert.That(TranscriptCardLayout.FindContainer(label), Is.SameAs(container));
        });
    }

    [TestCase(PlanAttentionCategory.HumanVerificationRequired, "Human Verification Is Required")]
    [TestCase(PlanAttentionCategory.AutomaticWorkExhausted, "Automatic Work Is Exhausted")]
    [TestCase(PlanAttentionCategory.UnexpectedState, "Unexpected State Encountered")]
    public void RecoveryCard_CopyProviderWorksForEveryAttentionCategory(
        string category,
        string title)
    {
        var presentation = new PlanAttentionCardPresentation(
            category,
            title,
            "Card explanation.",
            "Recorded evidence.",
            ShowDiagnosticsActions: category == PlanAttentionCategory.UnexpectedState);
        var tag = new DecomposeRecoveryCardTag(
            new DecomposeRecoveryTag("PLAN-1", "revision", "TASK-1"),
            new WrapPanel())
        {
            CopyTextProvider = () => PlanAttentionCardPresentationBuilder.BuildCopyText(
                presentation,
                "Plan",
                "Step 1",
                "Task",
                "Diagnostic details"),
        };
        var container = TranscriptQuickReplyFactory.CreateContainer(new Border(), tag);

        var copied = TranscriptCardLayout.GetCopyable(container)?.GetCopyText();

        Assert.Multiple(() =>
        {
            Assert.That(copied, Does.Contain(title));
            Assert.That(copied, Does.Contain("Recorded evidence."));
            Assert.That(copied, Does.Contain("Diagnostic details"));
        });
    }

    [TestCase("warning", QuickReplyTone.Warning)]
    [TestCase(" WARNING ", QuickReplyTone.Warning)]
    [TestCase("destructive", QuickReplyTone.Destructive)]
    [TestCase("unknown", QuickReplyTone.Default)]
    [TestCase(null, QuickReplyTone.Default)]
    public void ParseTone_RecognizesSupportedValues(string? value, QuickReplyTone expected)
    {
        Assert.That(TranscriptQuickReplyFactory.ParseTone(value), Is.EqualTo(expected));
    }

    [Test]
    public void RemovePendingDecomposeExecutionContainers_RemovesOnlyPlanActionsRecursively()
    {
        var document = new FlowDocument();
        var section = new Section();
        var planActions = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new PendingDecomposeExecutionTag("PLAN-20260725", "revision"));
        var ordinaryReplies = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new QuickReplyCopyData(["Continue"], null));
        section.Blocks.Add(new Paragraph(new Run("View task plan and dependencies"))
        {
            Tag = new PendingDecomposePlanLinkTag("PLAN-20260725", "revision"),
        });
        section.Blocks.Add(planActions);
        section.Blocks.Add(ordinaryReplies);
        document.Blocks.Add(section);

        TranscriptQuickReplyFactory.RemovePendingDecomposeExecutionContainers(document.Blocks);

        Assert.Multiple(() =>
        {
            Assert.That(section.Blocks.Contains(planActions), Is.False);
            Assert.That(section.Blocks.Contains(ordinaryReplies), Is.True);
            Assert.That(section.Blocks.OfType<Paragraph>().Single().Inlines.OfType<Run>().Single().Text,
                Is.EqualTo("View task plan and dependencies"));
        });
    }

    [Test]
    public void RemovePendingDecomposeExecutionContainers_RepairsMissingPlanLinkBeforeRemovingActions()
    {
        var document = new FlowDocument();
        var section = new Section();
        var planActions = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new PendingDecomposeExecutionTag("PLAN-20260725", "revision"));
        section.Blocks.Add(planActions);
        document.Blocks.Add(section);

        TranscriptQuickReplyFactory.RemovePendingDecomposeExecutionContainers(
            document.Blocks,
            tag => new Paragraph(new Run("View task plan and dependencies"))
            {
                Tag = new PendingDecomposePlanLinkTag(tag.GroupId, tag.Revision),
            });

        var link = section.Blocks.OfType<Paragraph>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(section.Blocks.Contains(planActions), Is.False);
            Assert.That(link.Tag, Is.EqualTo(new PendingDecomposePlanLinkTag("PLAN-20260725", "revision")));
            Assert.That(link.Inlines.OfType<Run>().Single().Text,
                Is.EqualTo("View task plan and dependencies"));
        });
    }

    [Test]
    public void RemovePlanPauseRequestedContainers_RemovesNestedCardsForOnlyRequestedPlan()
    {
        var document = new FlowDocument();
        var nested = new Section();
        var target = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new PlanPauseRequestedTag("PLAN-A", "revision-1"));
        var unrelated = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new PlanPauseRequestedTag("PLAN-B", "revision-1"));
        nested.Blocks.Add(target);
        nested.Blocks.Add(unrelated);
        document.Blocks.Add(nested);

        var removed = TranscriptQuickReplyFactory.RemovePlanPauseRequestedContainers(
            document.Blocks,
            "PLAN-A");

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.EqualTo(1));
            Assert.That(nested.Blocks.Contains(target), Is.False);
            Assert.That(nested.Blocks.Contains(unrelated), Is.True);
        });
    }

    [Test]
    public void ReplacePendingDecomposeExecutionSurface_PlanTurnThenEmptySystemTurn_RestoresOneActionCardAtEnd()
    {
        var document = new FlowDocument();
        var planTurn = new Section();
        planTurn.Blocks.Add(new Paragraph(new Run("Historical plan receipt"))
        {
            Tag = new PendingDecomposePlanLinkTag("PLAN-RESTART", "revision-1"),
        });
        document.Blocks.Add(planTurn);
        document.Blocks.Add(new Section(new Paragraph(new Run(string.Empty)))
        {
            Tag = "empty-system-turn",
        });

        var restoredLink = new Paragraph(new Run("Restored plan receipt"))
        {
            Tag = new PendingDecomposePlanLinkTag("PLAN-RESTART", "revision-1"),
        };
        var restoredActions = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new PendingDecomposeExecutionTag("PLAN-RESTART", "revision-1"));

        TranscriptQuickReplyFactory.ReplacePendingDecomposeExecutionSurface(
            document.Blocks,
            "PLAN-RESTART",
            restoredLink,
            restoredActions);

        var allBlocks = EnumerateBlocks(document.Blocks).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(allBlocks.Count(block => block.Tag is PendingDecomposePlanLinkTag), Is.EqualTo(1));
            Assert.That(allBlocks.Count(block => block.Tag is PendingDecomposeExecutionTag), Is.EqualTo(1));
            Assert.That(document.Blocks.LastBlock, Is.SameAs(restoredActions));
            Assert.That(restoredActions.PreviousBlock, Is.SameAs(restoredLink));
            Assert.That(document.Blocks.OfType<Section>().Any(section => Equals(section.Tag, "empty-system-turn")), Is.True);
            Assert.That(
                TranscriptQuickReplyFactory.ContainsPendingDecomposeExecutionSurface(
                    document.Blocks, "PLAN-RESTART", "revision-1"),
                Is.True);
            Assert.That(
                TranscriptQuickReplyFactory.ContainsPendingDecomposeExecutionSurface(
                    document.Blocks, "PLAN-RESTART", "obsolete-revision"),
                Is.False);
        });
    }

    [Test]
    public void RefreshPendingDecomposeExecutionSurface_RebindsRevisionAtOriginalPosition()
    {
        var document = new FlowDocument();
        var planTurn = new Section();
        var historicalLink = new Paragraph(new Run("Historical plan receipt"))
        {
            Tag = new PendingDecomposePlanLinkTag("PLAN-EDITED", "revision-1"),
        };
        var historicalActions = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new PendingDecomposeExecutionTag("PLAN-EDITED", "revision-1"));
        planTurn.Blocks.Add(historicalLink);
        planTurn.Blocks.Add(historicalActions);
        document.Blocks.Add(planTurn);
        var laterTurn = new Section(new Paragraph(new Run("Later transcript content")));
        document.Blocks.Add(laterTurn);

        var refreshedLink = new Paragraph(new Run("Current plan receipt"))
        {
            Tag = new PendingDecomposePlanLinkTag("PLAN-EDITED", "revision-2"),
        };
        var refreshedActions = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new PendingDecomposeExecutionTag("PLAN-EDITED", "revision-2"));

        var refreshed = TranscriptQuickReplyFactory.RefreshPendingDecomposeExecutionSurface(
            document.Blocks,
            "PLAN-EDITED",
            refreshedLink,
            refreshedActions);

        var allBlocks = EnumerateBlocks(document.Blocks).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(refreshed, Is.True);
            Assert.That(planTurn.Blocks.FirstBlock, Is.SameAs(refreshedLink));
            Assert.That(refreshedLink.NextBlock, Is.SameAs(refreshedActions));
            Assert.That(document.Blocks.LastBlock, Is.SameAs(laterTurn));
            Assert.That(allBlocks.Count(block => block.Tag is PendingDecomposePlanLinkTag), Is.EqualTo(1));
            Assert.That(allBlocks.Count(block => block.Tag is PendingDecomposeExecutionTag), Is.EqualTo(1));
            Assert.That(
                TranscriptQuickReplyFactory.ContainsPendingDecomposeExecutionSurface(
                    document.Blocks, "PLAN-EDITED", "revision-2"),
                Is.True);
            Assert.That(
                TranscriptQuickReplyFactory.ContainsPendingDecomposeExecutionSurface(
                    document.Blocks, "PLAN-EDITED", "revision-1"),
                Is.False);
        });
    }

    [Test]
    public void RefreshPendingDecomposeExecutionSurface_WithoutAnchorDoesNotInventTranscriptPosition()
    {
        var document = new FlowDocument(new Paragraph(new Run("Ordinary transcript content")));
        var refreshedLink = new Paragraph(new Run("Current plan receipt"))
        {
            Tag = new PendingDecomposePlanLinkTag("PLAN-HIDDEN", "revision-2"),
        };
        var refreshedActions = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new PendingDecomposeExecutionTag("PLAN-HIDDEN", "revision-2"));

        var refreshed = TranscriptQuickReplyFactory.RefreshPendingDecomposeExecutionSurface(
            document.Blocks,
            "PLAN-HIDDEN",
            refreshedLink,
            refreshedActions);

        Assert.Multiple(() =>
        {
            Assert.That(refreshed, Is.False);
            Assert.That(document.Blocks, Has.Count.EqualTo(1));
            Assert.That(document.Blocks.Contains(refreshedLink), Is.False);
            Assert.That(document.Blocks.Contains(refreshedActions), Is.False);
        });
    }

    [Test]
    public void ContainsPlanPreflightRecovery_MatchesRevisionAndAction()
    {
        var document = new FlowDocument();
        var section = new Section();
        section.Blocks.Add(TranscriptQuickReplyFactory.CreateContainer(
            new Border(),
            new PlanPreflightRecoveryTag("PLAN-WAIT", "revision-1", "execute-active-branch")));
        document.Blocks.Add(section);

        Assert.Multiple(() =>
        {
            Assert.That(
                TranscriptQuickReplyFactory.ContainsPlanPreflightRecovery(
                    document.Blocks,
                    "PLAN-WAIT",
                    "revision-1",
                    action => string.Equals(action, "execute-active-branch", StringComparison.Ordinal)),
                Is.True);
            Assert.That(
                TranscriptQuickReplyFactory.ContainsPlanPreflightRecovery(
                    document.Blocks,
                    "PLAN-WAIT",
                    "revision-1",
                    action => string.Equals(action, "collect", StringComparison.Ordinal)),
                Is.False);
            Assert.That(
                TranscriptQuickReplyFactory.ContainsPlanPreflightRecovery(
                    document.Blocks,
                    "PLAN-WAIT",
                    "obsolete",
                    _ => true),
                Is.False);
        });
    }

    [Test]
    public void ReplacePendingDecomposeExecutionSurfaceWithInboxBanner_PreservesOriginalPlanTurnPosition()
    {
        var document = new FlowDocument();
        var planTurn = new Section();
        var historicalLink = new Paragraph(new Run("Historical plan receipt"))
        {
            Tag = new PendingDecomposePlanLinkTag("PLAN-INBOX", "revision-1"),
        };
        planTurn.Blocks.Add(historicalLink);
        document.Blocks.Add(planTurn);
        var actions = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new PendingDecomposeExecutionTag("PLAN-INBOX", "revision-1"));
        document.Blocks.Add(actions);
        var laterTurn = new Section(new Paragraph(new Run("A later unrelated turn")));
        document.Blocks.Add(laterTurn);
        var banner = new Paragraph(new Run("Plan moved to Inbox"))
        {
            Tag = new PendingDecomposeInboxBannerTag("PLAN-INBOX", "revision-1"),
        };

        var replaced = TranscriptQuickReplyFactory.ReplacePendingDecomposeExecutionSurfaceWithInboxBanner(
            document.Blocks,
            "PLAN-INBOX",
            banner);

        var allBlocks = EnumerateBlocks(document.Blocks).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.True);
            Assert.That(planTurn.Blocks.Single(), Is.SameAs(banner));
            Assert.That(document.Blocks.LastBlock, Is.SameAs(laterTurn));
            Assert.That(allBlocks.Any(block => block.Tag is PendingDecomposePlanLinkTag), Is.False);
            Assert.That(allBlocks.Any(block => block.Tag is PendingDecomposeExecutionTag), Is.False);
            Assert.That(allBlocks.Count(block => block.Tag is PendingDecomposeInboxBannerTag), Is.EqualTo(1));
        });
    }

    [Test]
    public void ReplacePendingDecomposeExecutionSurfaceWithInboxBanner_NoAnchorLeavesTranscriptUnchanged()
    {
        var document = new FlowDocument(new Paragraph(new Run("Unrelated transcript")));
        var banner = new Paragraph(new Run("Plan moved to Inbox"))
        {
            Tag = new PendingDecomposeInboxBannerTag("PLAN-MISSING", "revision-1"),
        };

        var replaced = TranscriptQuickReplyFactory.ReplacePendingDecomposeExecutionSurfaceWithInboxBanner(
            document.Blocks,
            "PLAN-MISSING",
            banner);

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.False);
            Assert.That(document.Blocks.Contains(banner), Is.False);
        });
    }

    [Test]
    public void RemoveDecomposeRecoveryContainers_RemovesEntireTaggedSurfaceRecursively()
    {
        var document = new FlowDocument();
        var historySection = new Section();
        var recoverySurface = new Section
        {
            Tag = new DecomposeRecoveryTag("PLAN-RECOVERY", "revision-2", "TASK-005"),
        };
        recoverySurface.Blocks.Add(new Paragraph(new Run("Recovery explanation")));
        recoverySurface.Blocks.Add(TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new DecomposeRecoveryTag("PLAN-RECOVERY", "revision-2", "TASK-005")));
        historySection.Blocks.Add(recoverySurface);
        historySection.Blocks.Add(new Paragraph(new Run("Historical narrative")));
        document.Blocks.Add(historySection);

        TranscriptQuickReplyFactory.RemoveDecomposeRecoveryContainers(document.Blocks);

        Assert.That(historySection.Blocks.Contains(recoverySurface), Is.False);
        Assert.That(historySection.Blocks.OfType<Paragraph>().Single().Inlines
            .OfType<Run>().Single().Text, Is.EqualTo("Historical narrative"));
    }

    [TestCase(MouseButtonState.Pressed, true)]
    [TestCase(MouseButtonState.Released, false)]
    public void ShouldSuppressPointerBringIntoView_OnlySuppressesActivePointerClicks(
        MouseButtonState leftButton,
        bool expected)
    {
        Assert.That(
            TranscriptCardLayout.ShouldSuppressPointerBringIntoView(leftButton),
            Is.EqualTo(expected));
    }

    [Test]
    public void RemoveDecomposeRecoveryContainers_ForPlan_ReplacesOnlyThatPlansWholeCard()
    {
        var document = new FlowDocument();
        var planA = new Section
        {
            Tag = new DecomposeRecoveryTag("PLAN-A", "revision-a", "TASK-A"),
        };
        planA.Blocks.Add(TranscriptQuickReplyFactory.CreateContainer(
            new Border(),
            new DecomposeRecoveryCardTag(
                new DecomposeRecoveryTag("PLAN-A", "revision-a", "TASK-A"),
                new WrapPanel())));
        var planB = new Section
        {
            Tag = new DecomposeRecoveryTag("PLAN-B", "revision-b", "TASK-B"),
        };
        document.Blocks.Add(planA);
        document.Blocks.Add(planB);

        TranscriptQuickReplyFactory.RemoveDecomposeRecoveryContainers(document.Blocks, "PLAN-A");

        Assert.Multiple(() =>
        {
            Assert.That(document.Blocks.Contains(planA), Is.False);
            Assert.That(document.Blocks.Contains(planB), Is.True);
        });
    }

    [Test]
    public void RemovePlanApprovalContainers_RemovesHistoricalAndNestedCardsForOnlyThatPlan()
    {
        var document = new FlowDocument();
        var historicalPlanACard = TranscriptQuickReplyFactory.CreateContainer(
            new Border(),
            new TranscriptApprovalCardTag("PLAN-A", "gate-old", 1));
        var planBCard = TranscriptQuickReplyFactory.CreateContainer(
            new Border(),
            new TranscriptApprovalCardTag("PLAN-B", "gate-current", 2));
        var nestedTurn = new Section();
        var nestedPlanACard = TranscriptQuickReplyFactory.CreateContainer(
            new Border(),
            new PlanGateApprovalTag("PLAN-A", "gate-current"));
        nestedTurn.Blocks.Add(nestedPlanACard);
        var revisionPlanACard = TranscriptQuickReplyFactory.CreateContainer(
            new Border(),
            new PlanRevisionApprovalTag("PLAN-A", "proposal-1"));
        var ordinaryTranscriptCard = TranscriptQuickReplyFactory.CreateContainer(new Border());

        document.Blocks.Add(historicalPlanACard);
        document.Blocks.Add(planBCard);
        document.Blocks.Add(nestedTurn);
        document.Blocks.Add(revisionPlanACard);
        document.Blocks.Add(ordinaryTranscriptCard);

        var removed = TranscriptQuickReplyFactory.RemovePlanApprovalContainers(
            document.Blocks,
            "PLAN-A");

        Assert.That(removed, Is.EqualTo(3));
        Assert.That(document.Blocks.Contains(historicalPlanACard), Is.False);
        Assert.That(nestedTurn.Blocks.Contains(nestedPlanACard), Is.False);
        Assert.That(document.Blocks.Contains(revisionPlanACard), Is.False);
        Assert.That(document.Blocks.Contains(planBCard), Is.True);
        Assert.That(document.Blocks.Contains(ordinaryTranscriptCard), Is.True);
    }

    [Test]
    public void RemoveDecomposeRecoveryActions_PreservesNarrativeAndUnrelatedPlanActions()
    {
        var document = new FlowDocument();
        var recoverySurface = new Section
        {
            Tag = new DecomposeRecoveryTag("PLAN-A", "revision-a", "TASK-A"),
        };
        var explanation = new Paragraph(new Run("Why Plan A stopped"));
        var planAActions = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new DecomposeRecoveryTag("PLAN-A", "revision-a", "TASK-A"));
        var planBActions = TranscriptQuickReplyFactory.CreateContainer(
            new WrapPanel(),
            new DecomposeRecoveryTag("PLAN-B", "revision-b", "TASK-B"));
        recoverySurface.Blocks.Add(explanation);
        recoverySurface.Blocks.Add(planAActions);
        document.Blocks.Add(recoverySurface);
        document.Blocks.Add(planBActions);

        TranscriptQuickReplyFactory.RemoveDecomposeRecoveryActions(document.Blocks, "PLAN-A");

        Assert.Multiple(() =>
        {
            Assert.That(document.Blocks.Contains(recoverySurface), Is.True);
            Assert.That(recoverySurface.Blocks.Contains(explanation), Is.True);
            Assert.That(recoverySurface.Blocks.Contains(planAActions), Is.False);
            Assert.That(document.Blocks.Contains(planBActions), Is.True);
        });
    }

    [Test]
    public void RemoveDecomposeRecoveryActions_HidesButtonsButPreservesRecoveryCard()
    {
        var document = new FlowDocument();
        var section = new Section
        {
            Tag = new DecomposeRecoveryTag("PLAN-A", "revision-a", "TASK-A"),
        };
        var actions = new WrapPanel();
        actions.Children.Add(new Button { Content = "Assess & Continue" });
        var reassessmentActions = new WrapPanel();
        reassessmentActions.Children.Add(new Button { Content = "Reassess with AI" });
        var tag = new DecomposeRecoveryCardTag(
            new DecomposeRecoveryTag("PLAN-A", "revision-a", "TASK-A"),
            actions)
        {
            CopyText = "Human review required",
        };
        tag.RegisterActionSurface(reassessmentActions);
        var card = TranscriptQuickReplyFactory.CreateContainer(new Border { Child = actions }, tag);
        section.Blocks.Add(card);
        document.Blocks.Add(section);

        TranscriptQuickReplyFactory.RemoveDecomposeRecoveryActions(document.Blocks, "PLAN-A");

        Assert.Multiple(() =>
        {
            Assert.That(section.Blocks.Contains(card), Is.True);
            Assert.That(actions.Visibility, Is.EqualTo(Visibility.Collapsed));
            Assert.That(reassessmentActions.Visibility, Is.EqualTo(Visibility.Collapsed));
            Assert.That(tag.GetCopyText(), Is.EqualTo("Human review required"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void RecoveryCardCopy_AppendsVisibleActionLabelsAtBottom()
    {
        var actions = new WrapPanel();
        actions.Children.Add(TranscriptQuickReplyFactory.CreateButton("Step 2 Is Complete", 14));
        actions.Children.Add(TranscriptQuickReplyFactory.CreateButton("Continue Working on Step 2", 14));
        var tag = new DecomposeRecoveryCardTag(
            new DecomposeRecoveryTag("PLAN-A", "revision-a", "TASK-A"),
            actions)
        {
            CopyText = "Review Required",
        };

        Assert.That(tag.GetCopyText(), Is.EqualTo(
            "Review Required" + Environment.NewLine + Environment.NewLine +
            "[Step 2 Is Complete]  [Continue Working on Step 2]"));
    }

    [Test]
    public void RecoveryCardActionState_LocksPrimaryAndReassessmentButtonsTogether()
    {
        var primaryActions = new WrapPanel();
        var reassessmentActions = new WrapPanel();
        var tag = new DecomposeRecoveryCardTag(
            new DecomposeRecoveryTag("PLAN-A", "revision-a", "TASK-A"),
            primaryActions);
        tag.RegisterActionSurface(reassessmentActions);

        tag.SetActionsEnabled(false);

        Assert.Multiple(() =>
        {
            Assert.That(primaryActions.IsEnabled, Is.False);
            Assert.That(reassessmentActions.IsEnabled, Is.False);
        });

        tag.SetActionsEnabled(true);

        Assert.Multiple(() =>
        {
            Assert.That(primaryActions.IsEnabled, Is.True);
            Assert.That(reassessmentActions.IsEnabled, Is.True);
        });
    }

    [Test]
    public void FindLatestActionButtons_DiscoversEnabledButtonsInsideNewestCard()
    {
        _ = Application.Current ?? new Application();
        var document = new FlowDocument();
        var oldPanel = new WrapPanel();
        oldPanel.Children.Add(TranscriptQuickReplyFactory.CreateButton("Old action", 14));
        document.Blocks.Add(TranscriptQuickReplyFactory.CreateContainer(oldPanel));
        var section = new Section();
        var cardPanel = new WrapPanel();
        var disabled = TranscriptQuickReplyFactory.CreateButton("Step 7 Is Complete", 14);
        disabled.IsEnabled = false;
        var address = TranscriptQuickReplyFactory.CreateButton(
            PlanReviewActionPresentation.AddressUnapprovedItemsLabel,
            14);
        cardPanel.Children.Add(disabled);
        cardPanel.Children.Add(address);
        section.Blocks.Add(TranscriptQuickReplyFactory.CreateContainer(
            new Border { Child = cardPanel },
            new DecomposeRecoveryTag("PLAN", "revision", "PLAN-007")));
        document.Blocks.Add(section);

        var buttons = TranscriptQuickReplyFactory.FindLatestActionButtons(document.Blocks);

        Assert.That(buttons.Select(button => button.Content),
            Is.EqualTo(new object[] { PlanReviewActionPresentation.AddressUnapprovedItemsLabel }));
    }

    [Test]
    public void RemoveProtocolJsonIndicators_RemovesNestedDiagnosticButtonsOnly()
    {
        var document = new FlowDocument();
        var section = new Section();
        var narrative = new Paragraph(new Run("Recovery summary"));
        var jsonIndicator = new Paragraph
        {
            Tag = new TranscriptProtocolJsonIndicatorTag("DECOMPOSE_STEP_RESULT_JSON"),
        };
        jsonIndicator.Inlines.Add(new InlineUIContainer(new Button { Content = "{ } JSON received" }));
        section.Blocks.Add(narrative);
        section.Blocks.Add(jsonIndicator);
        document.Blocks.Add(section);

        TranscriptQuickReplyFactory.RemoveProtocolJsonIndicators(document.Blocks);

        Assert.Multiple(() =>
        {
            Assert.That(section.Blocks.Contains(narrative), Is.True);
            Assert.That(section.Blocks.Contains(jsonIndicator), Is.False);
        });
    }

    private static IEnumerable<Block> EnumerateBlocks(BlockCollection blocks)
    {
        foreach (var block in blocks)
        {
            yield return block;
            if (block is not Section section)
                continue;
            foreach (var nested in EnumerateBlocks(section.Blocks))
                yield return nested;
        }
    }
}
