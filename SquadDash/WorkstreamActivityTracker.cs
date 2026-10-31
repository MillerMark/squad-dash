using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadDash;

internal sealed class WorkstreamActivityTracker {
    private readonly object _gate = new();
    private readonly HashSet<string> _agents = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _snapshots = new(StringComparer.Ordinal);

    public bool IsIdle {
        get { lock (_gate) return _agents.Count == 0 && _tools.Count == 0 && !_snapshots.Values.Any(active => active); }
    }

    public void Observe(SquadSdkEvent evt) {
        lock (_gate) {
            var session = evt.BridgeProcessGeneration + ":" + evt.SessionId;
            var agent = session + ":" + (evt.ToolCallId ?? evt.AgentId ?? evt.ParentToolCallId);
            var tool = session + ":" + (evt.ParentToolCallId ?? evt.AgentId) + ":" + evt.ToolCallId;
            switch (evt.Type) {
                case "subagent_started":
                case "subagent_resumed":
                    _agents.Add(agent);
                    break;
                case "subagent_completed":
                case "subagent_failed":
                case "subagent_cancelled":
                    _agents.Remove(agent);
                    _tools.RemoveWhere(key => key.StartsWith(agent + ":", StringComparison.Ordinal));
                    break;
                case "tool_start":
                case "subagent_tool_start":
                    _tools.Add(tool);
                    break;
                case "tool_complete":
                case "subagent_tool_complete":
                    _tools.Remove(tool);
                    break;
                case "background_tasks_changed":
                    _snapshots[session] = (evt.BackgroundAgents ?? []).Any(a => !IsTerminal(a.Status)) ||
                        (evt.BackgroundShells ?? []).Any(s => !IsTerminal(s.Status));
                    foreach (var completed in (evt.BackgroundAgents ?? []).Where(a => IsTerminal(a.Status))) {
                        var completedAgent = session + ":" + (completed.ToolCallId ?? completed.AgentId);
                        _agents.Remove(completedAgent);
                        _tools.RemoveWhere(key => key.StartsWith(completedAgent + ":", StringComparison.Ordinal));
                    }
                    break;
            }
        }
    }

    public void ResetAfterProcessExit() {
        lock (_gate) {
            _agents.Clear();
            _tools.Clear();
            _snapshots.Clear();
        }
    }

    public void RetireProcess(int generation) {
        lock (_gate) {
            var prefix = generation + ":";
            _agents.RemoveWhere(key => key.StartsWith(prefix, StringComparison.Ordinal));
            _tools.RemoveWhere(key => key.StartsWith(prefix, StringComparison.Ordinal));
            foreach (var key in _snapshots.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                _snapshots.Remove(key);
        }
    }

    private static bool IsTerminal(string? status) =>
        status?.ToLowerInvariant() is "completed" or "failed" or "cancelled" or "canceled" or "stopped" or "exited";
}
