using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PromptQueueAttentionPresentationTests
{
    [Test]
    public void CorrectionDraftCallout_UsesApprovedCopy()
    {
        Assert.That(
            PromptQueueAttentionPresentation.CorrectionDraftCalloutMarkdown,
            Is.EqualTo(
                "**This correction is still a draft**\n\n" +
                "Select this prompt, confirm the guidance, then press **Enter** or click **Send**.\n\n" +
                "It will not be sent automatically."));
    }

    [Test]
    public void EditableCorrectionTab_AddsPencilWithoutDependingOnSelectionState()
    {
        var item = new PromptQueueItem
        {
            IsEditing = true,
            DisplayLabel = "Correct Step 10",
        };

        // Selection state deliberately is not an input: selecting a tab must not rename it.
        var label = PromptQueueAttentionPresentation.BuildTabLabel(item, item.DisplayLabel);

        Assert.That(label, Is.EqualTo("✎ Correct Step 10"));
    }

    [Test]
    public void EditingItemAtHead_ReportsWaitingForEditsUsingSemanticLabel()
    {
        var items = new[]
        {
            new PromptQueueItem
            {
                IsEditing = true,
                DisplayLabel = "Correct Step 10",
                QueueNumber = 3,
            },
        };

        Assert.That(
            PromptQueueAttentionPresentation.BuildWaitingForEditsStatus(items),
            Is.EqualTo("Waiting for edits on \"Correct Step 10\""));
    }

    [Test]
    public void ReadyItemAtHead_DoesNotReplaceQueueDrainStatus()
    {
        var items = new[]
        {
            new PromptQueueItem
            {
                DisplayLabel = "Run verification",
                QueueNumber = 3,
            },
        };

        Assert.That(
            PromptQueueAttentionPresentation.BuildWaitingForEditsStatus(items),
            Is.Null);
    }

    [Test]
    public void EditingItemBehindHead_DoesNotReplaceHeadQueueStatus()
    {
        var items = new[]
        {
            new PromptQueueItem { DisplayLabel = "Run verification", QueueNumber = 3 },
            new PromptQueueItem
            {
                IsEditing = true,
                DisplayLabel = "Correct Step 10",
                QueueNumber = 4,
            },
        };

        Assert.That(
            PromptQueueAttentionPresentation.BuildWaitingForEditsStatus(items),
            Is.Null);
    }

    [TestCase(null)]
    [TestCase("another-queued-prompt")]
    public void LeavingCorrectionDraft_RequestsCallout(string? nextTabId)
    {
        var correction = CorrectionDraft("correction");
        var items = new List<PromptQueueItem> { correction };
        if (nextTabId is not null)
            items.Add(new PromptQueueItem { Id = nextTabId });
        var coordinator = new PromptQueueDraftAttentionCoordinator();

        var command = coordinator.OnActiveTabChanged(correction.Id, nextTabId, items);

        Assert.Multiple(() =>
        {
            Assert.That(
                command.Kind,
                Is.EqualTo(PromptQueueDraftAttentionCommandKind.ShowCorrectionDraftCallout));
            Assert.That(command.QueueItemId, Is.EqualTo(correction.Id));
            Assert.That(
                coordinator.ShouldShow(correction.Id, command.Version, nextTabId, items),
                Is.True);
        });
    }

    [Test]
    public void ReselectingCorrectionDraft_ClosesCalloutAndCancelsDeferredShow()
    {
        var correction = CorrectionDraft("correction");
        var items = new[] { correction };
        var coordinator = new PromptQueueDraftAttentionCoordinator();
        var showCommand = coordinator.OnActiveTabChanged(correction.Id, null, items);

        var command = coordinator.OnActiveTabChanged(null, correction.Id, items);

        Assert.Multiple(() =>
        {
            Assert.That(
                command.Kind,
                Is.EqualTo(PromptQueueDraftAttentionCommandKind.CloseCorrectionDraftCallout));
            Assert.That(
                coordinator.ShouldShow(
                    correction.Id,
                    showCommand.Version,
                    correction.Id,
                    items),
                Is.False);
        });
    }

    [Test]
    public void RapidReselection_OnlyLatestDeferredCalloutMayShow()
    {
        var correction = CorrectionDraft("correction");
        var items = new[] { correction };
        var coordinator = new PromptQueueDraftAttentionCoordinator();
        var firstShow = coordinator.OnActiveTabChanged(correction.Id, null, items);
        _ = coordinator.OnActiveTabChanged(null, correction.Id, items);
        var latestShow = coordinator.OnActiveTabChanged(correction.Id, null, items);

        Assert.Multiple(() =>
        {
            Assert.That(
                coordinator.ShouldShow(correction.Id, firstShow.Version, null, items),
                Is.False);
            Assert.That(
                coordinator.ShouldShow(correction.Id, latestShow.Version, null, items),
                Is.True);
        });
    }

    [Test]
    public void RemovedCorrectionDraft_ClosesCallout()
    {
        var correction = CorrectionDraft("correction");
        var coordinator = new PromptQueueDraftAttentionCoordinator();
        var showCommand = coordinator.OnActiveTabChanged(correction.Id, null, [correction]);

        Assert.That(coordinator.Reconcile(null, []), Is.True);
        Assert.That(
            coordinator.ShouldShow(correction.Id, showCommand.Version, null, []),
            Is.False);
    }

    [Test]
    public void LeavingOrdinaryEditablePrompt_DoesNotRequestCorrectionCallout()
    {
        var ordinaryDraft = new PromptQueueItem
        {
            Id = "ordinary",
            IsEditing = true,
            SourceTag = "another-editable-workflow",
        };
        var coordinator = new PromptQueueDraftAttentionCoordinator();

        var command = coordinator.OnActiveTabChanged(ordinaryDraft.Id, null, [ordinaryDraft]);

        Assert.That(command, Is.SameAs(PromptQueueDraftAttentionCommand.None));
    }

    [Test]
    public void ActiveCorrectionDraft_SuppressesGenericActiveTabHoldCallout()
    {
        var correction = CorrectionDraft("correction");

        Assert.That(
            PromptQueueDraftAttentionCoordinator.IsCorrectionDraftActive(
                correction.Id,
                [correction]),
            Is.True);
    }

    private static PromptQueueItem CorrectionDraft(string id) => new()
    {
        Id = id,
        IsEditing = true,
        SourceTag = PromptQueueDraftAttentionCoordinator.CorrectionDraftSourceTag,
        DisplayLabel = "Correct Step 10",
    };
}
