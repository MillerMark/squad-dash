using System;
using System.Collections.Generic;
using System.Globalization;

namespace SquadDash;

internal sealed class WorkstreamPressureMonitor {
    private readonly Dictionary<string, long> _revisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExactContextTelemetry> _samples = new(StringComparer.Ordinal);
    public event Action<string>? PressureChanged;

    public void NotifyHistoryChanged(WorkspaceConversationState state) {
        if (state.WorkstreamStableId is { } id)
            PressureChanged?.Invoke(id);
    }

    public void BeginTurn(string workstreamId) {
        _revisions[workstreamId] = Revision(workstreamId) + 1;
        _samples.Remove(workstreamId);
        PressureChanged?.Invoke(workstreamId);
    }

    public void Observe(WorkspaceConversationState state, SquadSdkEvent evt) {
        if (evt.Type != "context_usage" || state.WorkstreamStableId is not { } id ||
            evt.WorkstreamStableId != id || evt.SessionId != state.SessionId ||
            evt.WorkstreamContextBoundaryId != state.ContextBoundaryId ||
            evt.WorkstreamContextRevision != Revision(id) ||
            !string.IsNullOrWhiteSpace(evt.AgentId))
            return;
        _samples.Remove(id);
        if (evt.ContextTelemetryAvailable == true &&
            evt.RetainedTokens is >= 0 && evt.MaxContextWindowTokens is > 0 &&
            DateTimeOffset.TryParse(evt.ContextTelemetryAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var observedAt))
            _samples[id] = new(id, evt.SessionId!, state.ContextBoundaryId,
                Revision(id), observedAt, evt.RetainedTokens.Value, evt.MaxContextWindowTokens.Value);
        PressureChanged?.Invoke(id);
    }

    public ContextPressureResult Evaluate(WorkspaceConversationState state, DateTimeOffset now) {
        var id = state.WorkstreamStableId
            ?? throw new InvalidOperationException("Pressure requires a persisted workstream identity.");
        var origin = state.ContextBoundaryOriginAt
            ?? throw new InvalidOperationException("Pressure requires a persisted session/context origin.");
        _samples.TryGetValue(id, out var sample);
        return ContextPressurePolicy.Evaluate(
            new(id, state.SessionId, state.ContextBoundaryId, origin,
                state.CompletedCoordinatorTurnCount ?? 0, Revision(id)), now, sample);
    }

    internal long Revision(string id) => _revisions.GetValueOrDefault(id);
}
