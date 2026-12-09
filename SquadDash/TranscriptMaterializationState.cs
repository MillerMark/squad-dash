using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SquadDash;

/// <summary>
/// Owns the logical and rendered state of a virtualized coordinator transcript.
/// Every persisted record has a stable, ordered slot in the FlowDocument. An
/// unmaterialized slot is represented by a lightweight placeholder and is replaced
/// in place when its turn is rendered, so a pinned live tail always remains last.
/// </summary>
internal sealed class TranscriptMaterializationState
{
    private const int MaxMeasuredHeightCacheEntries = 4096;

    internal sealed class Slot
    {
        internal Slot(string key, int index, TranscriptTurnRecord record, BlockUIContainer placeholder, double estimatedHeight)
        {
            Key = key;
            Index = index;
            Record = record;
            Placeholder = placeholder;
            EstimatedHeight = estimatedHeight;
        }

        internal string Key { get; }
        internal int Index { get; set; }
        internal TranscriptTurnRecord Record { get; set; }
        internal BlockUIContainer Placeholder { get; }
        internal double EstimatedHeight { get; set; }
        internal List<Block> MaterializedBlocks { get; } = [];
        internal bool IsMaterialized => MaterializedBlocks.Count > 0 || Placeholder.Parent is null;
    }

    private readonly List<Slot> _slots = [];
    private readonly Dictionary<string, Slot> _slotsByKey = new(StringComparer.Ordinal);
    private readonly Queue<int> _visibleFill = new();
    private readonly Dictionary<(string Key, int WidthBucket), double> _measuredHeightCache = new();
    private readonly Queue<(string Key, int WidthBucket)> _measuredHeightCacheOrder = new();
    private TranscriptThreadState? _thread;
    private int _generation;

    internal int Generation => _generation;
    internal int AnchorIndex { get; private set; } = -1;
    internal int LastInteractiveIndex { get; private set; } = -1;
    internal IReadOnlyList<Slot> Slots => _slots;
    internal IReadOnlyList<TranscriptTurnRecord> Records => _slots.Select(slot => slot.Record).ToArray();
    internal int Count => _slots.Count;
    internal bool IsFullyMaterialized => _slots.All(slot => slot.IsMaterialized);
    internal bool HasVisibleFill => _visibleFill.Count > 0;
    internal int PendingVisibleFillCount => _visibleFill.Count(index => !IsMaterialized(index));

    internal IReadOnlySet<Block> GetExternalTailBlocks(TranscriptThreadState thread)
    {
        var managedBlocks = new HashSet<Block>(_slots.SelectMany(slot =>
            slot.MaterializedBlocks.Append<Block>(slot.Placeholder)));
        return thread.Document.Blocks
            .Where(block =>
                !managedBlocks.Contains(block) &&
                !ReferenceEquals(block, thread.TransientFooterParagraph) &&
                !ReferenceEquals(block, thread.CompletedTimeParagraph))
            .ToHashSet();
    }

    internal void Reset(
        TranscriptThreadState thread,
        IReadOnlyList<TranscriptTurnRecord> records,
        int anchorIndex,
        double viewportHeight,
        double viewportWidth = 0,
        bool preserveExternalTail = true,
        IReadOnlySet<Block>? externalTailSnapshot = null)
    {
        _generation++;
        _thread = thread;

        var externalTailBlocks = preserveExternalTail
            ? (externalTailSnapshot ?? GetExternalTailBlocks(thread))
                .Where(block => ReferenceEquals(block.Parent, thread.Document))
                .ToArray()
            : [];
        _slots.Clear();
        _slotsByKey.Clear();
        _visibleFill.Clear();

        var liveBlocks = thread.CurrentTurn?.TopLevelBlocks
            .Where(block => ReferenceEquals(block.Parent, thread.Document))
            .ToArray() ?? [];
        var preservedTailBlocks = externalTailBlocks
            .Concat(liveBlocks)
            .Distinct()
            .ToArray();
        var liveBlockSet = new HashSet<Block>(liveBlocks);
        var livePrompts = thread.PromptParagraphs
            .Where(entry => FindTopLevelBlock(entry.Paragraph) is { } block && liveBlockSet.Contains(block))
            .ToArray();

        foreach (var block in preservedTailBlocks)
            thread.Document.Blocks.Remove(block);
        thread.Document.Blocks.Clear();
        thread.PromptParagraphs.Clear();

        var keyOccurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            var key = BuildStableKey(record, keyOccurrences);
            var estimatedHeight = ResolvePlaceholderHeight(key, record, viewportWidth);
            var placeholder = CreatePlaceholder(key, estimatedHeight, record.IsSessionBoundary);
            var slot = new Slot(key, index, record, placeholder, estimatedHeight);
            _slots.Add(slot);
            _slotsByKey[key] = slot;
            thread.Document.Blocks.Add(placeholder);
        }

        foreach (var block in preservedTailBlocks)
            thread.Document.Blocks.Add(block);
        thread.PromptParagraphs.AddRange(livePrompts);

        // A completion can be persisted while its mutable turn is still installed as
        // CurrentTurn. Adopt those exact blocks into the logical slot instead of
        // rendering a duplicate copy during the immediate-tail pass.
        if (thread.CurrentTurn is { } liveTurn && liveBlocks.Length > 0)
        {
            var liveSlot = liveTurn.PersistedRecord is { } persistedRecord
                ? _slots.FirstOrDefault(slot => ReferenceEquals(slot.Record, persistedRecord))
                : null;
            liveSlot ??= _slots.FirstOrDefault(slot =>
                TranscriptTurnIdentity.AreSame(
                    slot.Record,
                    liveTurn.CompletionId,
                    liveTurn.StartedAt,
                    liveTurn.Prompt));
            if (liveSlot is not null)
            {
                thread.Document.Blocks.Remove(liveSlot.Placeholder);
                liveSlot.MaterializedBlocks.AddRange(liveBlocks);
                liveTurn.PersistedRecord = liveSlot.Record;
            }
        }

        LastInteractiveIndex = FindLastInteractiveIndex(records);
        AnchorIndex = records.Count == 0
            ? -1
            : Math.Clamp(anchorIndex, 0, records.Count - 1);

        // The visible anchor is rendered synchronously. Queue enough following
        // records to cover roughly one viewport; the renderer will replace these
        // at Background priority before true idle backfill begins.
        var estimated = 0d;
        var targetHeight = Math.Max(1, viewportHeight);
        for (var index = AnchorIndex + 1; index < records.Count && estimated < targetHeight; index++)
        {
            if (index == LastInteractiveIndex || index == records.Count - 1)
                continue;
            _visibleFill.Enqueue(index);
            estimated += _slots[index].EstimatedHeight;
        }

        // Startup anchors at the newest interactive turn and then scrolls to the
        // document end. There may be no records after that anchor beyond the trailing
        // boundary, while the viewport still extends upward across older placeholders.
        // Use any unfilled viewport budget on the nearest preceding records so the
        // visible tail is materialized bottom-up instead of waiting for user scroll.
        for (var index = AnchorIndex - 1; index >= 0 && estimated < targetHeight; index--)
        {
            if (index == LastInteractiveIndex || index == records.Count - 1 || IsMaterialized(index))
                continue;
            _visibleFill.Enqueue(index);
            estimated += _slots[index].EstimatedHeight;
        }
    }

    internal IReadOnlyList<int> GetImmediateIndices()
    {
        if (_slots.Count == 0)
            return [];

        var indices = new List<int>();
        void Add(int index)
        {
            if (index >= 0 && !indices.Contains(index))
                indices.Add(index);
        }

        // The newest actionable persisted turn is first so a new live turn can be
        // appended safely and tail controls are available before viewport history.
        if (LastInteractiveIndex >= 0)
            Add(LastInteractiveIndex);
        Add(_slots.Count - 1); // preserve a trailing session boundary immediately
        Add(AnchorIndex);
        return indices;
    }

    internal bool TryTakeVisibleFill(out int index)
    {
        while (_visibleFill.Count > 0)
        {
            index = _visibleFill.Dequeue();
            if (!IsMaterialized(index))
                return true;
        }
        index = -1;
        return false;
    }

    /// <summary>Returns remaining slots newest-first, as requested by the idle policy.</summary>
    internal IEnumerable<int> EnumerateIdlePriority()
    {
        for (var index = _slots.Count - 1; index >= 0; index--)
            if (!IsMaterialized(index))
                yield return index;
    }

    internal IReadOnlyList<int> GetOlderIndices(int maxCount)
    {
        var boundary = _slots.Where(slot => slot.IsMaterialized).Select(slot => slot.Index).DefaultIfEmpty(AnchorIndex).Min();
        return Enumerable.Range(0, Math.Max(0, boundary))
            .Reverse()
            .Where(index => !IsMaterialized(index))
            .Take(Math.Max(1, maxCount))
            .OrderBy(index => index)
            .ToArray();
    }

    internal IReadOnlyList<int> GetNewerIndices(int maxCount)
    {
        var boundary = _slots.Where(slot => slot.IsMaterialized).Select(slot => slot.Index).DefaultIfEmpty(AnchorIndex).Max();
        return Enumerable.Range(Math.Min(_slots.Count, boundary + 1), Math.Max(0, _slots.Count - boundary - 1))
            .Where(index => !IsMaterialized(index))
            .Take(Math.Max(1, maxCount))
            .ToArray();
    }

    /// <summary>
    /// Returns a bounded forward range after the turn at the viewport top. This is
    /// intentionally based on logical adjacency rather than the greatest materialized
    /// index because the pinned live tail creates a disjoint rendered island at the end.
    /// </summary>
    internal IReadOnlyList<int> GetForwardViewportFillIndices(
        int startIndex,
        double viewportHeight,
        int maxCount = 8)
    {
        if (startIndex < 0 || startIndex >= _slots.Count - 1)
            return [];

        var targetHeight = viewportHeight > 0 ? viewportHeight : 800d;
        var estimatedHeight = 0d;
        var indices = new List<int>();
        for (var index = startIndex + 1;
             index < _slots.Count && indices.Count < Math.Max(1, maxCount) && estimatedHeight < targetHeight;
             index++)
        {
            estimatedHeight += _slots[index].EstimatedHeight;
            if (!IsMaterialized(index))
                indices.Add(index);
        }
        return indices;
    }

    internal bool IsMaterialized(int index) =>
        index >= 0 && index < _slots.Count && _slots[index].IsMaterialized;

    internal int FindIndex(DateTimeOffset timestamp)
    {
        for (var index = 0; index < _slots.Count; index++)
            if (_slots[index].Record.StartedAt == timestamp)
                return index;
        return -1;
    }

    internal int FindIndex(Guid materializationId)
    {
        for (var index = 0; index < _slots.Count; index++)
            if (_slots[index].Record.MaterializationId == materializationId)
                return index;
        return -1;
    }

    internal int FindIndex(TextPointer pointer)
    {
        for (var index = 0; index < _slots.Count; index++)
        {
            var slot = _slots[index];
            try
            {
                if (ReferenceEquals(slot.Placeholder.Parent, _thread?.Document) &&
                    pointer.CompareTo(slot.Placeholder.ContentStart) >= 0 &&
                    pointer.CompareTo(slot.Placeholder.ContentEnd) <= 0)
                    return index;

                foreach (var block in slot.MaterializedBlocks)
                    if (ReferenceEquals(block.Parent, _thread?.Document) &&
                        pointer.CompareTo(block.ContentStart) >= 0 &&
                        pointer.CompareTo(block.ContentEnd) <= 0)
                        return index;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                // A queued pointer can become detached when another slot is replaced.
            }
        }
        return -1;
    }

    internal DateTimeOffset? GetStartedAt(int index) =>
        index >= 0 && index < _slots.Count ? _slots[index].Record.StartedAt : null;

    internal TextPointer? GetPointer(DateTimeOffset timestamp)
    {
        return GetPointer(FindIndex(timestamp));
    }

    internal TextPointer? GetPointer(int index)
    {
        if (index < 0 || index >= _slots.Count)
            return null;
        var slot = _slots[index];
        if (ReferenceEquals(slot.Placeholder.Parent, _thread?.Document))
            return slot.Placeholder.ContentStart;
        return slot.MaterializedBlocks.FirstOrDefault(block =>
            ReferenceEquals(block.Parent, _thread?.Document))?.ContentStart;
    }

    internal TextPointer? GetPromptPointer(int index, bool afterPrompt)
    {
        if (index < 0 || index >= _slots.Count || _thread is null)
            return null;

        var slot = _slots[index];
        var entry = _thread.PromptParagraphs.FirstOrDefault(candidate =>
            FindTopLevelBlock(candidate.Paragraph) is { } block &&
            slot.MaterializedBlocks.Contains(block));
        if (entry is null)
            return null;
        return afterPrompt ? entry.Paragraph.ContentEnd : entry.Paragraph.ContentStart;
    }

    internal Paragraph? GetPromptParagraph(int index)
    {
        if (index < 0 || index >= _slots.Count || _thread is null)
            return null;

        var slot = _slots[index];
        return _thread.PromptParagraphs.FirstOrDefault(candidate =>
            FindTopLevelBlock(candidate.Paragraph) is { } block &&
            slot.MaterializedBlocks.Contains(block))?.Paragraph;
    }

    internal string GetTurnText(int index)
    {
        if (index < 0 || index >= _slots.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        var turn = _slots[index].Record;
        return string.Concat(turn.Prompt ?? string.Empty, "\n\n", turn.ResponseText ?? string.Empty);
    }

    internal double GetEstimatedRelativePosition(int index)
    {
        if (_slots.Count == 0)
            return 0;
        index = Math.Clamp(index, 0, _slots.Count - 1);
        var totalHeight = _slots.Sum(slot => slot.EstimatedHeight);
        if (totalHeight <= 0)
            return (index + 0.5) / _slots.Count;
        var precedingHeight = _slots.Take(index).Sum(slot => slot.EstimatedHeight);
        return Math.Clamp(
            (precedingHeight + (_slots[index].EstimatedHeight * 0.5)) / totalHeight,
            0,
            1);
    }

    internal bool ApplyPlaceholderHeights(double viewportWidth)
    {
        var changed = false;
        foreach (var slot in _slots)
        {
            var height = ResolvePlaceholderHeight(slot.Key, slot.Record, viewportWidth);
            if (Math.Abs(height - slot.EstimatedHeight) < 0.5)
                continue;
            slot.EstimatedHeight = height;
            if (!slot.IsMaterialized && slot.Placeholder.Child is FrameworkElement child)
                child.MinHeight = height;
            changed = true;
        }
        return changed;
    }

    internal void RecordMeasuredHeights(IEnumerable<int> indices, double viewportWidth)
    {
        if (_thread is null || viewportWidth <= 0)
            return;
        foreach (var index in indices.Distinct())
        {
            if (index < 0 || index >= _slots.Count || !_slots[index].IsMaterialized)
                continue;
            var start = GetSlotStartPointer(index);
            var end = index + 1 < _slots.Count
                ? GetSlotStartPointer(index + 1)
                : _thread.Document.ContentEnd;
            var height = TryMeasurePointerDistance(start, end);
            if (height is null or < 12 or > 20000)
                continue;
            _slots[index].EstimatedHeight = height.Value;
            RememberMeasuredHeight(_slots[index].Key, viewportWidth, height.Value);
        }
    }

    /// <summary>
    /// Renders a slot through the application's normal persisted-turn renderer, then
    /// moves the newly-created blocks from the document tail into the placeholder's
    /// exact position. Returns false if the slot was stale or already materialized.
    /// </summary>
    internal bool Materialize(
        int index,
        Action<TranscriptThreadState, TranscriptTurnRecord, bool> render,
        bool allowActionableTail)
    {
        if (_thread is null || index < 0 || index >= _slots.Count)
            return false;
        var slot = _slots[index];
        if (slot.IsMaterialized || !ReferenceEquals(slot.Placeholder.Parent, _thread.Document))
            return false;

        var document = _thread.Document;
        // Renderers are allowed to maintain transient/completion footers at the document
        // tail. That maintenance removes and re-adds an existing block, so identifying
        // new output by the old block count can capture the moved footer while missing the
        // genuinely new turn (session-boundary stripes were consequently stranded at the
        // very end). Capture by identity instead.
        var existingBlocks = document.Blocks.ToHashSet();
        Block[] renderedBlocks;
        try
        {
            render(_thread, slot.Record, allowActionableTail && index == LastInteractiveIndex);
            renderedBlocks = document.Blocks.Where(block => !existingBlocks.Contains(block)).ToArray();
        }
        catch
        {
            foreach (var block in document.Blocks.Where(block => !existingBlocks.Contains(block)).ToArray())
                document.Blocks.Remove(block);
            SortPromptEntries(_thread);
            throw;
        }
        foreach (var block in renderedBlocks)
            document.Blocks.Remove(block);
        foreach (var block in renderedBlocks)
            document.Blocks.InsertBefore(slot.Placeholder, block);
        document.Blocks.Remove(slot.Placeholder);
        slot.MaterializedBlocks.AddRange(renderedBlocks);
        SortPromptEntries(_thread);
        return true;
    }

    /// <summary>
    /// Adopts a newly persisted live turn without rebuilding its existing blocks.
    /// This keeps the source list current for search and guarantees all future slots
    /// remain before the live/persisted tail.
    /// </summary>
    internal void AdoptLiveTurn(TranscriptTurnRecord record, TranscriptTurnView view)
    {
        if (_thread is null || !ReferenceEquals(view.OwnerThread, _thread))
            return;

        var existing = view.PersistedRecord is { } persistedRecord
            ? _slots.FirstOrDefault(slot => ReferenceEquals(slot.Record, persistedRecord))
            : null;
        existing ??= _slots.FirstOrDefault(slot =>
            TranscriptTurnIdentity.AreSame(slot.Record, record));
        if (existing is not null)
        {
            SetSlotRecord(existing, record);
            if (!existing.IsMaterialized)
            {
                _thread.Document.Blocks.Remove(existing.Placeholder);
                existing.MaterializedBlocks.AddRange(view.TopLevelBlocks
                    .Where(block => ReferenceEquals(block.Parent, _thread.Document)));
            }
            view.PersistedRecord = record;
            return;
        }

        var key = BuildStableKey(record, new Dictionary<string, int>());
        var estimatedHeight = ResolvePlaceholderHeight(key, record, 0);
        var placeholder = CreatePlaceholder(key, estimatedHeight, record.IsSessionBoundary);
        var slot = new Slot(((FrameworkElement)placeholder.Child).Tag?.ToString() ?? Guid.NewGuid().ToString("N"), _slots.Count, record, placeholder, estimatedHeight);
        foreach (var block in view.TopLevelBlocks.Where(block => ReferenceEquals(block.Parent, _thread.Document)))
            slot.MaterializedBlocks.Add(block);
        _slots.Add(slot);
        _slotsByKey[slot.Key] = slot;
        view.PersistedRecord = record;
        LastInteractiveIndex = record.IsSessionBoundary ? LastInteractiveIndex : slot.Index;
    }

    internal void UpdateRecord(TranscriptTurnRecord record)
    {
        var matches = _slots
            .Where(candidate => TranscriptTurnIdentity.AreSame(candidate.Record, record))
            .Take(2)
            .ToArray();
        if (matches.Length == 1)
            SetSlotRecord(matches[0], record);
    }

    internal void UpdateRecord(TranscriptTurnRecord previousRecord, TranscriptTurnRecord updatedRecord)
    {
        var slot = _slots.FirstOrDefault(candidate => ReferenceEquals(candidate.Record, previousRecord));
        if (slot is null)
        {
            var matches = _slots
                .Where(candidate => TranscriptTurnIdentity.AreSame(candidate.Record, previousRecord))
                .Take(2)
                .ToArray();
            if (matches.Length != 1)
                return;
            slot = matches[0];
        }

        SetSlotRecord(slot, updatedRecord);
    }

    internal void UpdateRecords(IReadOnlyList<TranscriptTurnRecord> records)
    {
        if (records.Count == _slots.Count &&
            records.Select((record, index) => CanReplaceInPlace(_slots[index].Record, record)).All(value => value))
        {
            for (var index = 0; index < records.Count; index++)
                SetSlotRecord(_slots[index], records[index]);
            return;
        }

        // A normalized save may collapse legacy duplicates. Update only records
        // with a unique remaining identity; never guess among conflicting slots.
        foreach (var record in records)
            UpdateRecord(record);
    }

    private static bool CanReplaceInPlace(TranscriptTurnRecord current, TranscriptTurnRecord replacement)
    {
        if (current.IsSessionBoundary || replacement.IsSessionBoundary)
        {
            return current.IsSessionBoundary && replacement.IsSessionBoundary &&
                   current.Timestamp.ToUniversalTime() == replacement.Timestamp.ToUniversalTime();
        }

        return TranscriptTurnIdentity.AreSame(current, replacement);
    }

    private static void SetSlotRecord(Slot slot, TranscriptTurnRecord record)
    {
        slot.Record = record;
        foreach (var view in slot.MaterializedBlocks
                     .OfType<Section>()
                     .Select(section => section.Tag)
                     .OfType<TranscriptTurnView>())
            view.PersistedRecord = record;
    }

    internal void Clear()
    {
        _generation++;
        _thread = null;
        _slots.Clear();
        _slotsByKey.Clear();
        _visibleFill.Clear();
        _measuredHeightCache.Clear();
        _measuredHeightCacheOrder.Clear();
        AnchorIndex = -1;
        LastInteractiveIndex = -1;
    }

    private static Block? FindTopLevelBlock(TextElement element)
    {
        DependencyObject? current = element;
        while (current is not null)
        {
            if (current is Block block && block.Parent is FlowDocument)
                return block;
            current = (current as FrameworkContentElement)?.Parent;
        }
        return null;
    }

    private static void SortPromptEntries(TranscriptThreadState thread)
    {
        thread.PromptParagraphs.RemoveAll(entry => FindTopLevelBlock(entry.Paragraph) is null);
        thread.PromptParagraphs.Sort((left, right) =>
        {
            try { return left.Paragraph.ContentStart.CompareTo(right.Paragraph.ContentStart); }
            catch (InvalidOperationException) { return left.Timestamp.CompareTo(right.Timestamp); }
        });
        thread.PromptNavIndex = Math.Clamp(thread.PromptNavIndex, -1, thread.PromptParagraphs.Count - 1);
    }

    private static int FindLastInteractiveIndex(IReadOnlyList<TranscriptTurnRecord> records)
    {
        for (var index = records.Count - 1; index >= 0; index--)
            if (!records[index].IsSessionBoundary)
                return index;
        return -1;
    }

    private static string BuildStableKey(TranscriptTurnRecord record, Dictionary<string, int> occurrences)
    {
        if (record.MaterializationId is { } id)
            return id.ToString("N");
        var baseKey = $"legacy:{record.StartedAt.UtcTicks}:{(record.IsSessionBoundary ? "boundary" : "turn")}";
        var occurrence = occurrences.GetValueOrDefault(baseKey);
        occurrences[baseKey] = occurrence + 1;
        return $"{baseKey}:{occurrence}";
    }

    private double ResolvePlaceholderHeight(string key, TranscriptTurnRecord record, double viewportWidth)
    {
        var bucket = GetWidthBucket(viewportWidth);
        return bucket > 0 && _measuredHeightCache.TryGetValue((key, bucket), out var measured)
            ? measured
            : EstimateHeight(record, viewportWidth);
    }

    private void RememberMeasuredHeight(string key, double viewportWidth, double height)
    {
        var cacheKey = (key, GetWidthBucket(viewportWidth));
        if (cacheKey.Item2 <= 0)
            return;
        if (!_measuredHeightCache.ContainsKey(cacheKey))
            _measuredHeightCacheOrder.Enqueue(cacheKey);
        _measuredHeightCache[cacheKey] = height;
        while (_measuredHeightCache.Count > MaxMeasuredHeightCacheEntries &&
               _measuredHeightCacheOrder.TryDequeue(out var oldest))
            _measuredHeightCache.Remove(oldest);
    }

    private TextPointer? GetSlotStartPointer(int index)
    {
        if (index < 0 || index >= _slots.Count)
            return null;
        var slot = _slots[index];
        if (ReferenceEquals(slot.Placeholder.Parent, _thread?.Document))
            return slot.Placeholder.ContentStart;
        return slot.MaterializedBlocks.FirstOrDefault(block =>
            ReferenceEquals(block.Parent, _thread?.Document))?.ContentStart;
    }

    private static double? TryMeasurePointerDistance(TextPointer? start, TextPointer? end)
    {
        if (start is null || end is null)
            return null;
        try
        {
            var startRect = start.GetCharacterRect(LogicalDirection.Forward);
            var endRect = end.GetCharacterRect(LogicalDirection.Forward);
            if (startRect.IsEmpty || endRect.IsEmpty ||
                double.IsNaN(startRect.Top) || double.IsNaN(endRect.Top) ||
                double.IsInfinity(startRect.Top) || double.IsInfinity(endRect.Top))
                return null;
            return endRect.Top - startRect.Top;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static int GetWidthBucket(double viewportWidth) =>
        viewportWidth <= 0 ? 0 : Math.Max(1, (int)Math.Round(viewportWidth / 8d));

    private static double EstimateHeight(TranscriptTurnRecord record, double viewportWidth)
    {
        if (record.IsSessionBoundary)
            return 34;
        var chars = (record.Prompt?.Length ?? 0) + (record.ThinkingText?.Length ?? 0) + (record.ResponseText?.Length ?? 0);
        var charsPerLine = viewportWidth > 0
            ? Math.Clamp((viewportWidth - 72) / 7.2, 24, 140)
            : 92d;
        var lines = Math.Max(2, (int)Math.Ceiling(chars / charsPerLine));
        var toolRows = record.Tools.Count * 2;
        return Math.Clamp((lines + toolRows) * 18d + 26d, 48d, 720d);
    }

    private static BlockUIContainer CreatePlaceholder(string key, double height, bool boundary)
    {
        var label = new TextBlock
        {
            Text = boundary ? "Loading session boundary…" : "Loading transcript turn…",
            Foreground = Brushes.Gray,
            Margin = new Thickness(12, 6, 12, 0),
            Opacity = 0.7,
        };
        var border = new Border
        {
            MinHeight = height,
            Child = label,
            Tag = key,
            Background = Brushes.Transparent,
        };
        return new BlockUIContainer(border) { Margin = new Thickness(0) };
    }
}
