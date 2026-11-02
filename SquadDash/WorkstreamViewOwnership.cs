using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

namespace SquadDash;

/// <summary>Presentation lifetime and pane identity, never execution or conversation persistence.</summary>
internal sealed class WorkstreamViewOwnership : IDisposable {
    private CancellationTokenSource? _read;
    private sealed class RenderState { internal bool Started; }
    private readonly ConditionalWeakTable<TranscriptThreadState, RenderState> _detached = new();
    internal WorkstreamTranscriptPresentation? Viewed { get; private set; }
    internal bool IsExecutionTransition { get; private set; }

    internal void BeginExecutionTransition() {
        CancelRead();
        IsExecutionTransition = true;
    }

    internal void EndExecutionTransition() => IsExecutionTransition = false;

    internal CancellationToken BeginRead() {
        CancelRead();
        if (IsExecutionTransition)
            return new CancellationToken(canceled: true);
        _read = new();
        return _read.Token;
    }

    internal void CancelRead() {
        _read?.Cancel();
        _read?.Dispose();
        _read = null;
    }

    internal bool IsCurrent(CancellationToken token) =>
        !IsExecutionTransition && !token.IsCancellationRequested && _read is not null && token == _read.Token;

    internal bool TryAdopt(WorkstreamTranscriptPresentation presentation, CancellationToken token) {
        if (!IsCurrent(token))
            return false;
        Adopt(presentation);
        return true;
    }

    internal void Adopt(WorkstreamTranscriptPresentation presentation) {
        Viewed = presentation;
        if (!presentation.IsExecutionOwned) {
            _detached.GetOrCreateValue(presentation.Coordinator);
            foreach (var thread in presentation.Agents)
                _detached.GetOrCreateValue(thread);
        }
    }

    internal bool IsDetached(TranscriptThreadState thread) => _detached.TryGetValue(thread, out _);
    internal bool TryBeginRender(TranscriptThreadState thread) {
        if (!_detached.TryGetValue(thread, out var state) || state.Started)
            return false;
        state.Started = true;
        return true;
    }
    internal bool OwnsViewed(TranscriptThreadState thread) => Viewed is { } view &&
        (ReferenceEquals(view.Coordinator, thread) || view.Agents.Contains(thread));

    internal static bool CanActivatePrimaryCoordinator(string? viewedId, string? executionId) =>
        viewedId is null || string.Equals(viewedId, executionId, StringComparison.Ordinal);

    internal static IReadOnlyList<InactiveSecondaryPaneState> CapturePanes(
        IEnumerable<TranscriptThreadState> panes, Func<TranscriptThreadState, bool> belongsToView,
        Func<TranscriptThreadState, bool> running) =>
        panes.Where(thread => belongsToView(thread) && !running(thread))
            .Select((thread, order) => new InactiveSecondaryPaneState(
                thread.ThreadId, order, ThreadId: thread.ThreadId)).ToArray();

    internal static IReadOnlyList<TranscriptThreadState> ResolvePanes(
        WorkstreamTranscriptPresentation presentation, IEnumerable<InactiveSecondaryPaneState> panes) {
        var threads = presentation.Agents.Prepend(presentation.Coordinator).ToDictionary(thread => thread.ThreadId);
        return panes.OrderBy(pane => pane.Order)
            .Select(pane => threads.GetValueOrDefault(pane.ThreadId ?? pane.PaneId))
            .OfType<TranscriptThreadState>().Distinct().ToArray();
    }

    public void Dispose() {
        CancelRead();
        Viewed = null;
        IsExecutionTransition = false;
        _detached.Clear();
    }
}

/// <summary>Separate UI file prevents a pending execution save from overwriting viewed pane layout.</summary>
internal sealed class WorkstreamPaneLayoutStore(string workspaceStateDirectory) {
    private sealed record PaneIdentity(string PaneId, int Order, string? Layout, string? ThreadId);
    private string PathFor(string id) => Path.Combine(workspaceStateDirectory,
        $"workstream-panes-{Guid.Parse(id):D}.json");

    internal IReadOnlyList<InactiveSecondaryPaneState> Load(string id, IReadOnlyList<InactiveSecondaryPaneState> initial) {
        var path = PathFor(id);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<InactiveSecondaryPaneState[]>(File.ReadAllText(path))
                ?? throw new InvalidDataException("The workstream pane layout is empty.")
            : initial;
    }

    internal void Save(string id, IReadOnlyList<InactiveSecondaryPaneState> panes) {
        Directory.CreateDirectory(workspaceStateDirectory);
        JsonFileStorage.AtomicWritePreservingPrevious(PathFor(id),
            panes.Select(pane => new PaneIdentity(pane.PaneId, pane.Order, pane.Layout, pane.ThreadId)).ToArray());
    }

    internal void Delete(string id) => File.Delete(PathFor(id));
}
