using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SquadDash;

internal sealed record ContextCommandTarget(string WorkspaceFolder, string WorkstreamId, string DisplayName);
internal enum ContextMutation { Freshen, Clear }

/// <summary>Non-queued, captured-target session mutations shared by both production menus.</summary>
internal sealed class ContextSessionCommands(
    Func<ContextCommandTarget, WorkspaceConversationState> read,
    Func<ContextCommandTarget, bool> isRunning,
    Func<ContextCommandTarget, string> configDirectory,
    Func<ContextCommandTarget, WorkspaceConversationState, string, ContextMutation, DateTimeOffset,
        WorkspaceConversationState> commit) {
    private readonly SemaphoreSlim _gate = new(1, 1);
    internal required Func<string, string?, string?, Task<string>> PrepareSessionAsync { get; set; }
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;
    internal Func<ContextCommandTarget, bool> ConfirmClear { get; set; } = _ => false;
    internal required Action<string> ReportError { get; set; }
    internal event Action<ContextCommandTarget, WorkspaceConversationState, ContextMutation>? Committed;
    internal bool IsBusy => _gate.CurrentCount == 0;

    internal async Task<bool> ExecuteAsync(ContextCommandTarget target, ContextMutation mutation,
        CancellationToken cancellationToken = default) {
        if (!_gate.Wait(0))
            return Fail("Another context operation is already running.");
        try {
            cancellationToken.ThrowIfCancellationRequested();
            if (isRunning(target))
                return Fail("Context cannot be changed while this workstream is running.");
            if (mutation == ContextMutation.Clear && !ConfirmClear(target))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            if (isRunning(target))
                return Fail("Context cannot be changed while this workstream is running.");
            using var ownership = WorkspaceExecutionLease.TryAcquire(target.WorkspaceFolder);
            if (ownership is null)
                return Fail("Another operation owns execution in this workspace. Retry after it finishes.");
            var before = read(target);
            if (before.WorkstreamStableId != target.WorkstreamId)
                throw new InvalidOperationException("The captured workstream is no longer available.");
            var prepared = await PrepareSessionAsync(target.WorkspaceFolder, null, configDirectory(target));
            cancellationToken.ThrowIfCancellationRequested();
            if (isRunning(target))
                return Fail("The workstream started running; context was not changed.");
            if (string.IsNullOrWhiteSpace(prepared) || prepared == before.SessionId ||
                before.GetRecentSessionIds().Contains(prepared))
                throw new InvalidOperationException("The provider did not prepare a new session.");
            var current = read(target);
            if (current.SessionId != before.SessionId || current.ContextBoundaryId != before.ContextBoundaryId ||
                current.ContextBoundaryOriginAt != before.ContextBoundaryOriginAt ||
                current.CompletedCoordinatorTurnCount != before.CompletedCoordinatorTurnCount)
                throw new InvalidOperationException("The captured context changed; retry the operation.");
            var saved = commit(target, current, prepared, mutation, Clock());
            try { Committed?.Invoke(target, saved, mutation); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) {
                ReportError($"Context was saved, but its presentation could not refresh: {ex.Message}");
            }
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or
            UnauthorizedAccessException or TimeoutException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException) {
            return Fail($"Context was not changed: {ex.Message}");
        }
        finally { _gate.Release(); }
    }

    private bool Fail(string message) {
        ReportError(message);
        return false;
    }
}
