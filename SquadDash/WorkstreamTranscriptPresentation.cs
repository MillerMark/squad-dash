using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadDash;

/// <summary>
/// Transcript objects for one viewed workstream, separate from provider session,
/// prompt history, draft and persistence ownership.
/// </summary>
internal sealed class WorkstreamTranscriptPresentation {
    private WorkstreamTranscriptPresentation(
        string workspaceFolder,
        WorkspaceConversationState state,
        TranscriptThreadState coordinator,
        IReadOnlyList<TranscriptThreadState> agents,
        bool isExecutionOwned) {
        WorkspaceFolder = workspaceFolder;
        WorkstreamStableId = state.WorkstreamStableId
            ?? throw new ArgumentException("A presentation requires a workstream identity.", nameof(state));
        DisplayName = state.WorkstreamDisplayName
            ?? throw new ArgumentException("A presentation requires a workstream name.", nameof(state));
        Coordinator = coordinator;
        Agents = agents.ToArray();
        InactiveSecondaryPanes = state.InactiveSecondaryPanes?.OrderBy(pane => pane.Order).ToArray()
            ?? Array.Empty<InactiveSecondaryPaneState>();
        IsExecutionOwned = isExecutionOwned;
        State = state;
    }

    internal string WorkspaceFolder { get; }
    internal string WorkstreamStableId { get; }
    internal string DisplayName { get; }
    internal TranscriptThreadState Coordinator { get; }
    internal IReadOnlyList<TranscriptThreadState> Agents { get; }
    internal IReadOnlyList<InactiveSecondaryPaneState> InactiveSecondaryPanes { get; }
    internal bool IsExecutionOwned { get; }
    internal WorkspaceConversationState State { get; set; }

    internal static WorkstreamTranscriptPresentation FromSavedState(
        string workspaceFolder, WorkspaceConversationState state) {
        var coordinator = new TranscriptThreadState(
            "coordinator", TranscriptThreadKind.Coordinator,
            state.WorkstreamDisplayName ?? "Coordinator",
            state.Turns.FirstOrDefault()?.StartedAt ?? DateTimeOffset.UtcNow);
        coordinator.SavedTurns.AddRange(state.Turns);
        var agents = state.GetThreads().OrderBy(thread => thread.StartedAt)
            .Select(AgentThreadRegistry.CreateRestoredThread).ToArray();
        return new(workspaceFolder, state, coordinator, agents, isExecutionOwned: false);
    }

    internal static WorkstreamTranscriptPresentation FromExecution(
        string workspaceFolder, WorkspaceConversationState state,
        TranscriptThreadState coordinator, IReadOnlyList<TranscriptThreadState> agents) =>
        new(workspaceFolder, state, coordinator, agents, isExecutionOwned: true);
}
