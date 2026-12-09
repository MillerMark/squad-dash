using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace SquadDash.Tests;

[TestFixture, Apartment(ApartmentState.STA), NonParallelizable]
internal sealed class TranscriptMaterializationStateTests
{
    [Test]
    public void TailAnchor_QueuesNearestPredecessorsToFillVisibleViewport()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-7);
        var records = Enumerable.Range(0, 7)
            .Select(index => MakeRecord(started.AddMinutes(index), index, boundary: index == 6))
            .ToArray();
        var thread = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var state = new TranscriptMaterializationState();

        state.Reset(thread, records, anchorIndex: 5, viewportHeight: 190, viewportWidth: 640);
        foreach (var index in state.GetImmediateIndices())
            state.Materialize(index, RenderRecord, allowActionableTail: true);

        var queued = new List<int>();
        while (state.TryTakeVisibleFill(out var index))
            queued.Add(index);

        Assert.Multiple(() =>
        {
            Assert.That(queued, Is.EqualTo(new[] { 4, 3, 2, 1 }),
                "A tail viewport must fill upward from the newest visible predecessor.");
            Assert.That(state.IsMaterialized(5), Is.True);
            Assert.That(state.IsMaterialized(6), Is.True);
            Assert.That(state.IsMaterialized(0), Is.False,
                "History outside the estimated viewport must remain virtualized.");
        });

        static void RenderRecord(TranscriptThreadState owner, TranscriptTurnRecord record, bool _)
        {
            owner.Document.Blocks.Add(new Paragraph(new Run(record.ResponseText)));
        }
    }

    [Test]
    public void RealFlowDocument_MiddleAnchorLiveTailAndIdleBackfill_PreserveOrderAndRegistrations()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-10);
        var records = Enumerable.Range(0, 7)
            .Select(index => MakeRecord(started.AddMinutes(index), index, boundary: index == 4 || index == 6))
            .ToArray();
        var thread = MakeThreadWithLiveTail(started.AddMinutes(8), out var liveSection);
        var state = new TranscriptMaterializationState();
        var actionableTailRenders = 0;
        var transcriptBox = new RichTextBox(thread.Document)
        {
            Width = 640,
            Height = 400,
        };

        state.Reset(thread, records, anchorIndex: 2, viewportHeight: 160);
        Layout(transcriptBox);

        Assert.Multiple(() =>
        {
            Assert.That(thread.Document.Blocks.OfType<BlockUIContainer>().Count(), Is.EqualTo(records.Length));
            Assert.That(thread.Document.Blocks.LastBlock, Is.SameAs(liveSection));
            Assert.That(state.FindIndex(state.Slots[1].Placeholder.ContentStart), Is.EqualTo(1));
        });

        foreach (var index in state.GetImmediateIndices())
            state.Materialize(index, RenderRecord, allowActionableTail: true);

        // Simulate streaming while history is still represented by placeholders.
        liveSection.Blocks.Add(new Paragraph(new Run("live continuation")));

        while (state.TryTakeVisibleFill(out var visibleIndex))
            state.Materialize(visibleIndex, RenderRecord, allowActionableTail: true);
        foreach (var index in state.EnumerateIdlePriority().ToArray())
            state.Materialize(index, RenderRecord, allowActionableTail: true);
        Layout(transcriptBox);

        var materializedMarkers = thread.Document.Blocks
            .OfType<Section>()
            .Where(section => section.Tag is int)
            .Select(section => (int)section.Tag)
            .ToArray();
        var steeringTitles = thread.PromptParagraphs
            .Where(entry => entry.Title is not null)
            .Select(entry => entry.Title)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(state.IsFullyMaterialized, Is.True);
            Assert.That(transcriptBox.IsMeasureValid, Is.True);
            Assert.That(transcriptBox.IsArrangeValid, Is.True);
            Assert.That(materializedMarkers, Is.EqualTo(Enumerable.Range(0, 7)));
            Assert.That(thread.Document.Blocks.LastBlock, Is.SameAs(liveSection));
            Assert.That(new TextRange(liveSection.ContentStart, liveSection.ContentEnd).Text,
                Does.Contain("live continuation"));
            Assert.That(steeringTitles, Is.EqualTo(new[] { "question-1", "question-3", "question-5" }));
            Assert.That(thread.PromptParagraphs.Select(entry => entry.Timestamp), Is.Ordered);
            Assert.That(actionableTailRenders, Is.EqualTo(1),
                "Only the latest persisted interactive turn may recreate actionable controls.");
            Assert.That(thread.Document.Blocks.OfType<BlockUIContainer>()
                .Select(block => block.Child).OfType<StackPanel>()
                .SelectMany(panel => panel.Children.OfType<FrameworkElement>())
                .Select(element => element.Tag),
                Is.EquivalentTo(new[] { "tool-entry", "approval-card", "quick-reply" }));
        });

        void RenderRecord(TranscriptThreadState owner, TranscriptTurnRecord record, bool isActionableTail)
        {
            var index = (int)(record.StartedAt - started).TotalMinutes;
            var section = new Section { Tag = index };
            owner.Document.Blocks.Add(section);
            if (record.IsSessionBoundary)
            {
                section.Blocks.Add(new Paragraph(new Run($"boundary-{index}")));
                return;
            }

            var prompt = new Paragraph(new Run($"prompt-{index}"));
            section.Blocks.Add(prompt);
            owner.PromptParagraphs.Add(new PromptEntry(prompt, record.StartedAt));

            if (!record.IsSessionBoundary && index % 2 == 1)
            {
                var steering = new Paragraph(new Run($"question-{index}?"));
                section.Blocks.Add(steering);
                owner.PromptParagraphs.Add(new PromptEntry(steering, record.StartedAt.AddTicks(1), $"question-{index}"));
            }

            if (isActionableTail)
            {
                actionableTailRenders++;
                var controls = new StackPanel();
                controls.Children.Add(new Expander { Tag = "tool-entry" });
                controls.Children.Add(new Border { Tag = "approval-card" });
                controls.Children.Add(new Button { Tag = "quick-reply" });
                owner.Document.Blocks.Add(new BlockUIContainer(controls));
            }
        }
    }

    [Test]
    public void WidthRewindow_PreservesStandaloneActionableTailControls()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-2);
        var records = new[] { MakeRecord(started, 0), MakeRecord(started.AddMinutes(1), 1) };
        var thread = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var state = new TranscriptMaterializationState();
        state.Reset(thread, records, anchorIndex: 1, viewportHeight: 100, preserveExternalTail: false);
        foreach (var index in state.EnumerateIdlePriority().Concat(state.GetImmediateIndices()).Distinct().ToArray())
            state.Materialize(index, Render, allowActionableTail: true);

        var approvalCard = new BlockUIContainer(new Button { Tag = "approval-card" });
        var planActions = new BlockUIContainer(new Button { Tag = "pending-plan-actions" });
        var recoveryActions = new BlockUIContainer(new Button { Tag = "recovery-actions" });
        thread.Document.Blocks.Add(approvalCard);
        thread.Document.Blocks.Add(planActions);
        thread.Document.Blocks.Add(recoveryActions);

        state.Reset(thread, records, anchorIndex: 0, viewportHeight: 100, preserveExternalTail: true);

        Assert.Multiple(() =>
        {
            Assert.That(approvalCard.Parent, Is.SameAs(thread.Document));
            Assert.That(planActions.Parent, Is.SameAs(thread.Document));
            Assert.That(recoveryActions.Parent, Is.SameAs(thread.Document));
            Assert.That(thread.Document.Blocks.TakeLast(3),
                Is.EqualTo(new Block[] { approvalCard, planActions, recoveryActions }));
        });

        void Render(TranscriptThreadState owner, TranscriptTurnRecord record, bool _)
        {
            owner.Document.Blocks.Add(new Paragraph(new Run(record.ResponseText)));
        }
    }

    [Test]
    public void Reset_WhenPersistedRecordIsStillLive_AdoptsMutableBlocksWithoutDuplicateRender()
    {
        var started = DateTimeOffset.UtcNow;
        var thread = MakeThreadWithLiveTail(started, out var liveSection);
        var liveTurn = thread.CurrentTurn!;
        var record = MakeRecord(started, 0) with { MaterializationId = liveTurn.CompletionId };
        var state = new TranscriptMaterializationState();
        var renders = 0;

        state.Reset(thread, [record], anchorIndex: 0, viewportHeight: 100);
        foreach (var index in state.GetImmediateIndices())
            state.Materialize(index, (_, _, _) => renders++, allowActionableTail: true);

        Assert.Multiple(() =>
        {
            Assert.That(renders, Is.Zero);
            Assert.That(state.IsFullyMaterialized, Is.True);
            Assert.That(thread.Document.Blocks.OfType<Section>().Single(), Is.SameAs(liveSection));
            Assert.That(thread.Document.Blocks.OfType<BlockUIContainer>(), Is.Empty);
        });
    }

    [Test]
    public void Reset_WhenLegacyPersistedPromptWasTrimmed_AdoptsMutableBlocksWithoutDuplicateRender()
    {
        var started = DateTimeOffset.UtcNow;
        var thread = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var liveSection = new Section(new Paragraph(new Run("live prompt"))) { Tag = "live" };
        thread.Document.Blocks.Add(liveSection);
        thread.CurrentTurn = new TranscriptTurnView(
            thread, "  live prompt  ", started, liveSection, [liveSection]);
        var record = MakeRecord(started, 0) with
        {
            MaterializationId = null,
            Prompt = "live prompt"
        };
        var state = new TranscriptMaterializationState();
        var renders = 0;

        state.Reset(thread, [record], anchorIndex: 0, viewportHeight: 100);
        foreach (var index in state.GetImmediateIndices())
            state.Materialize(index, (_, _, _) => renders++, allowActionableTail: true);

        Assert.Multiple(() =>
        {
            Assert.That(renders, Is.Zero);
            Assert.That(state.IsFullyMaterialized, Is.True);
            Assert.That(thread.Document.Blocks.OfType<Section>().Single(), Is.SameAs(liveSection));
        });
    }

    [Test]
    public void UpdateRecords_ConflictingLegacyVariants_PreservesOrderedSlots()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-2);
        var first = MakeRecord(started, 0) with {
            MaterializationId = null,
            Prompt = "same prompt",
            ResponseText = "first"
        };
        var second = first with { ResponseText = "second" };
        var updatedFirst = first with { ResponseText = "first updated" };
        var updatedSecond = second with { ResponseText = "second updated" };
        var thread = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var state = new TranscriptMaterializationState();
        state.Reset(thread, [first, second], anchorIndex: 0, viewportHeight: 100);

        state.UpdateRecords([updatedFirst, updatedSecond]);

        Assert.That(state.Records.Select(record => record.ResponseText),
            Is.EqualTo(new[] { "first updated", "second updated" }));
    }

    [Test]
    public void UpdateRecord_WithPreviousRecord_UpdatesExactConflictingLegacySlot()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-2);
        var first = MakeRecord(started, 0) with {
            MaterializationId = null,
            Prompt = "same prompt",
            ResponseText = "first"
        };
        var second = first with { ResponseText = "second" };
        var updatedSecond = second with { ResponseText = "second with report" };
        var thread = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var state = new TranscriptMaterializationState();
        state.Reset(thread, [first, second], anchorIndex: 0, viewportHeight: 100);

        state.UpdateRecord(second, updatedSecond);

        Assert.That(state.Records.Select(record => record.ResponseText),
            Is.EqualTo(new[] { "first", "second with report" }));
    }

    [Test]
    public void AdoptLiveTurn_ConflictingLegacyVariants_UsesViewsBoundRecord()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-2);
        var first = MakeRecord(started, 0) with {
            MaterializationId = null,
            Prompt = "same prompt",
            ResponseText = "first"
        };
        var second = first with { ResponseText = "second" };
        var thread = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var state = new TranscriptMaterializationState();
        state.Reset(thread, [first, second], anchorIndex: 0, viewportHeight: 100);
        var liveSection = new Section(new Paragraph(new Run("live")));
        thread.Document.Blocks.Add(liveSection);
        var view = new TranscriptTurnView(
            thread, "same prompt", started, liveSection, [liveSection]) {
            PersistedRecord = second
        };
        var updatedSecond = second with {
            MaterializationId = view.CompletionId,
            ResponseText = "second updated"
        };

        state.AdoptLiveTurn(updatedSecond, view);

        Assert.Multiple(() => {
            Assert.That(state.Records.Select(record => record.ResponseText),
                Is.EqualTo(new[] { "first", "second updated" }));
            Assert.That(view.PersistedRecord, Is.SameAs(updatedSecond));
        });
    }

    [Test]
    public void SlotIndexedPromptPointer_DisambiguatesSameTimestampLegacyVariants()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-2);
        var first = MakeRecord(started, 0) with {
            MaterializationId = null,
            Prompt = "same prompt",
            ResponseText = "first"
        };
        var second = first with { ResponseText = "second" };
        var thread = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var state = new TranscriptMaterializationState();
        state.Reset(thread, [first, second], anchorIndex: 0, viewportHeight: 100);
        state.Materialize(1, Render, allowActionableTail: true);
        var secondSlotBeforeAdjacentMaterialization = state.GetPointer(1);
        state.Materialize(0, Render, allowActionableTail: true);

        var secondPrompt = state.GetPromptPointer(1, afterPrompt: false);

        Assert.Multiple(() => {
            Assert.That(secondSlotBeforeAdjacentMaterialization, Is.Not.Null);
            Assert.That(state.FindIndex(secondSlotBeforeAdjacentMaterialization!), Is.EqualTo(1));
            Assert.That(secondPrompt, Is.Not.Null);
            Assert.That(state.FindIndex(secondPrompt!), Is.EqualTo(1));
            Assert.That(state.FindIndex(state.GetPointer(1)!), Is.EqualTo(1));
        });

        void Render(TranscriptThreadState owner, TranscriptTurnRecord record, bool _)
        {
            var section = new Section();
            var prompt = new Paragraph(new Run(record.ResponseText));
            section.Blocks.Add(prompt);
            owner.Document.Blocks.Add(section);
            owner.PromptParagraphs.Add(new PromptEntry(prompt, record.StartedAt));
        }
    }

    [Test]
    public void MaterializationIdLookup_DisambiguatesSameTimestampAndPrompt()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-2);
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var first = MakeRecord(started, 0) with {
            MaterializationId = firstId,
            Prompt = "same prompt",
            ResponseText = "first"
        };
        var second = first with { MaterializationId = secondId, ResponseText = "second" };
        var thread = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var state = new TranscriptMaterializationState();
        state.Reset(thread, [first, second], anchorIndex: 0, viewportHeight: 100);
        state.Materialize(0, Render, allowActionableTail: true);
        state.Materialize(1, Render, allowActionableTail: true);

        Assert.Multiple(() => {
            Assert.That(state.FindIndex(firstId), Is.EqualTo(0));
            Assert.That(state.FindIndex(secondId), Is.EqualTo(1));
            Assert.That(new TextRange(
                    state.GetPromptParagraph(state.FindIndex(secondId))!.ContentStart,
                    state.GetPromptParagraph(state.FindIndex(secondId))!.ContentEnd).Text,
                Does.Contain("second"));
        });

        void Render(TranscriptThreadState owner, TranscriptTurnRecord record, bool _)
        {
            var section = new Section();
            var prompt = new Paragraph(new Run(record.ResponseText));
            section.Blocks.Add(prompt);
            owner.Document.Blocks.Add(section);
            owner.PromptParagraphs.Add(new PromptEntry(prompt, record.StartedAt));
        }
    }

    [Test]
    public void Reset_InvalidatesOldPlaceholders_AndKeepsReplacementWorkstreamIsolated()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-5);
        var firstThread = new TranscriptThreadState("first", TranscriptThreadKind.Coordinator, "First", started);
        var secondThread = new TranscriptThreadState("second", TranscriptThreadKind.Coordinator, "Second", started);
        var state = new TranscriptMaterializationState();
        var firstRecords = new[] { MakeRecord(started, 0), MakeRecord(started.AddMinutes(1), 1) };
        var secondRecords = new[] { MakeRecord(started.AddMinutes(2), 2) };

        state.Reset(firstThread, firstRecords, anchorIndex: 0, viewportHeight: 10);
        var stalePointer = state.Slots[1].Placeholder.ContentStart;
        var previousGeneration = state.Generation;
        state.Reset(secondThread, secondRecords, anchorIndex: 0, viewportHeight: 10);

        Assert.Multiple(() =>
        {
            Assert.That(state.Generation, Is.GreaterThan(previousGeneration));
            Assert.That(state.FindIndex(stalePointer), Is.EqualTo(-1));
            Assert.That(firstThread.Document.Blocks.Count, Is.EqualTo(2),
                "Replacing materialization ownership must not mutate the previous workstream document.");
            Assert.That(secondThread.Document.Blocks.Count, Is.EqualTo(1));
        });
    }

    [Test]
    public void PlaceholderEstimates_UseEffectiveWrappingWidth()
    {
        var started = DateTimeOffset.UtcNow;
        var records = new[]
        {
            MakeRecord(started, 0) with { ResponseText = string.Join(' ', Enumerable.Repeat("wrapped", 180)) },
            MakeRecord(started.AddMinutes(1), 1),
        };
        var thread = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var state = new TranscriptMaterializationState();

        state.Reset(thread, records, anchorIndex: 1, viewportHeight: 100, viewportWidth: 960);
        var wideEstimate = state.Slots[0].EstimatedHeight;
        state.Reset(thread, records, anchorIndex: 1, viewportHeight: 100, viewportWidth: 320);
        var narrowEstimate = state.Slots[0].EstimatedHeight;

        Assert.That(narrowEstimate, Is.GreaterThan(wideEstimate));
    }

    [Test]
    public void MeasuredHeightCache_ReusesTurnHeightAtSameWidth()
    {
        var started = DateTimeOffset.UtcNow;
        var records = new[]
        {
            MakeRecord(started, 0) with { ResponseText = string.Join(' ', Enumerable.Repeat("measured", 420)) },
            MakeRecord(started.AddMinutes(1), 1),
        };
        var thread = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var state = new TranscriptMaterializationState();
        var transcriptBox = new RichTextBox(thread.Document) { Width = 520, Height = 1200 };

        state.Reset(thread, records, anchorIndex: 1, viewportHeight: 100, viewportWidth: 520);
        var originalEstimate = state.Slots[0].EstimatedHeight;
        state.Materialize(0, (owner, record, _) =>
        {
            owner.Document.Blocks.Add(new Section(
                new Paragraph(new Run(record.ResponseText))));
        }, allowActionableTail: false);
        Layout(transcriptBox);
        state.RecordMeasuredHeights([0], viewportWidth: 520);
        var measuredHeight = state.Slots[0].EstimatedHeight;

        state.Reset(thread, records, anchorIndex: 1, viewportHeight: 100, viewportWidth: 520);

        Assert.Multiple(() =>
        {
            Assert.That(measuredHeight, Is.Not.EqualTo(originalEstimate).Within(0.5),
                "The test must exercise a real WPF measurement rather than the fallback estimate.");
            Assert.That(state.Slots[0].EstimatedHeight, Is.EqualTo(measuredHeight).Within(0.5));
        });
    }

    [Test]
    public void Materialize_WhenRendererReordersFooter_KeepsSessionBoundariesInLogicalOrder()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-4);
        var records = new[]
        {
            MakeRecord(started, 0),
            MakeRecord(started.AddMinutes(1), 1, boundary: true),
            MakeRecord(started.AddMinutes(2), 2),
            MakeRecord(started.AddMinutes(3), 3, boundary: true),
        };
        var thread = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Squad", started);
        var footer = new Paragraph(new Run("footer")) { Tag = "footer" };
        thread.Document.Blocks.Add(footer);
        var state = new TranscriptMaterializationState();
        state.Reset(thread, records, anchorIndex: records.Length - 1, viewportHeight: 100);

        foreach (var index in state.EnumerateIdlePriority().Concat(state.GetImmediateIndices()).Distinct().ToArray())
            state.Materialize(index, RenderAndMaintainFooter, allowActionableTail: true);

        var orderedTags = thread.Document.Blocks
            .Select(block => block.Tag?.ToString())
            .Where(tag => tag is not null)
            .ToArray();
        Assert.That(orderedTags, Is.EqualTo(new[]
        {
            "turn-0", "boundary-1", "turn-2", "boundary-3", "footer",
        }));

        void RenderAndMaintainFooter(TranscriptThreadState owner, TranscriptTurnRecord record, bool _)
        {
            var index = (int)(record.StartedAt - started).TotalMinutes;
            Block block = record.IsSessionBoundary
                ? new BlockUIContainer(new Border()) { Tag = $"boundary-{index}" }
                : new Section(new Paragraph(new Run(record.ResponseText))) { Tag = $"turn-{index}" };
            owner.Document.Blocks.Add(block);

            // Matches EnsureThreadFooterAtEnd, which may reorder a pre-existing block
            // after the renderer has appended its new content.
            owner.Document.Blocks.Remove(footer);
            owner.Document.Blocks.Add(footer);
        }
    }

    private static TranscriptThreadState MakeThreadWithLiveTail(
        DateTimeOffset startedAt,
        out Section liveSection)
    {
        var thread = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Squad", startedAt);
        liveSection = new Section(new Paragraph(new Run("live prompt"))) { Tag = "live" };
        thread.Document.Blocks.Add(liveSection);
        var livePrompt = liveSection.Blocks.OfType<Paragraph>().Single();
        thread.PromptParagraphs.Add(new PromptEntry(livePrompt, startedAt));
        thread.CurrentTurn = new TranscriptTurnView(thread, "live prompt", startedAt, liveSection, [liveSection]);
        return thread;
    }

    private static TranscriptTurnRecord MakeRecord(
        DateTimeOffset startedAt,
        int index,
        bool boundary = false) =>
        new(
            startedAt,
            startedAt.AddSeconds(1),
            boundary ? string.Empty : $"prompt-{index}",
            string.Empty,
            boundary ? string.Empty : $"response-{index}",
            true,
            Array.Empty<TranscriptToolRecord>())
        {
            MaterializationId = Guid.NewGuid(),
            IsSessionBoundary = boundary,
        };

    private static void Layout(RichTextBox box)
    {
        box.Measure(new Size(box.Width, box.Height));
        box.Arrange(new Rect(0, 0, box.Width, box.Height));
        box.UpdateLayout();
    }
}
