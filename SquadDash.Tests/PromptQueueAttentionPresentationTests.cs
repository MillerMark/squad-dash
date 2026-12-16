using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PromptQueueAttentionPresentationTests
{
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
}
