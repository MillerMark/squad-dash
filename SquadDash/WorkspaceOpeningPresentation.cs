namespace SquadDash;

internal sealed record PlanRecoveryReadinessPolicy(bool AutoRetryWhenReady)
{
    internal static PlanRecoveryReadinessPolicy Restored { get; } = new(false);
    internal static PlanRecoveryReadinessPolicy Automatic { get; } = new(true);

    internal async Task HandleReadyAsync(bool ready, Action<bool> presentReady, Func<Task> retry)
    {
        if (!ready) return;
        presentReady(AutoRetryWhenReady);
        if (AutoRetryWhenReady)
            await retry();
    }
}

internal enum RecoveryInboxRefreshMode
{
    PresentationOnly,
    ExplicitRecoveryAction
}

/// <summary>
/// Passive opening, discovery and diagnostic reads preserve workspace-owned trees.
/// Previously authorized restored execution (including resume preflight) and reactive
/// documentation invalidation after opening are explicit exceptions, not passive reads.
/// User-initiated recovery and acceptance actions are also outside this guarantee.
/// </summary>
internal static class WorkspaceOpeningPresentation
{
    internal static async Task<InterruptedPromptRecoveryState> EnrichInterruptedPromptRecoveryAsync(
        PlanRecoveryGitQuery query, string workspace, InterruptedPromptRecoveryState recovery)
    {
        var status = await query.RunRequiredAsync(workspace, "status --porcelain --untracked-files=all");
        DecomposeWorktreePolicy.HasOnlyAllowedChanges(status, Array.Empty<string>(), out var userOwnedPaths);
        return recovery with { PendingChangedFileCount = userOwnedPaths.Count };
    }

    internal static async Task<IReadOnlyList<string>> ReadPreflightDirtyPathsAsync(
        PlanRecoveryGitQuery query, string workspace, IReadOnlyList<string> allowedPaths)
    {
        var status = await query.RunRequiredAsync(workspace, "status --porcelain --untracked-files=all");
        if (DecomposeWorktreePolicy.HasOnlyAllowedChanges(status, allowedPaths, out var candidates))
            return [];
        return await DecomposeWorktreePolicy.FilterMetadataOnlyAsync(
            candidates, status, command => query.RunRequiredAsync(workspace, command));
    }

    internal static void ApplyRecoverySnapshot(
        PlanRecoveryGitPresentationCache cache, int version, PlanRecoveryGitSnapshot snapshot,
        PlanStore store, Action<Plan, RecoveryInboxRefreshMode> refreshSurfaces, Action syncPlans)
    {
        if (!cache.TryApply(version, snapshot, out var shouldRefreshSurfaces) || !shouldRefreshSurfaces)
            return;
        foreach (var plan in store.LoadAll().Where(plan =>
                     plan.LifecycleStatus is PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked))
            refreshSurfaces(plan, RecoveryInboxRefreshMode.PresentationOnly);
        syncPlans();
        cache.MarkRendered();
    }

    internal static void RefreshRecoveryMessage(
        InboxStore store,
        string messageId,
        Func<InboxMessage, InboxMessage> regenerate,
        Action<InboxMessage> present,
        RecoveryInboxRefreshMode mode = RecoveryInboxRefreshMode.PresentationOnly)
    {
        var existing = store.GetById(messageId);
        if (existing is null) return;
        var refreshed = regenerate(existing) with { Read = existing.Read };
        if (mode == RecoveryInboxRefreshMode.ExplicitRecoveryAction)
            store.Save(refreshed);
        present(refreshed);
    }

    internal static void RestoreInboxWindows(
        InboxStore store, IEnumerable<string> messageIds, Func<InboxMessage, InboxMessageWindow> createWindow)
    {
        foreach (var id in messageIds)
        {
            var message = store.GetById(id);
            if (message is not null)
                createWindow(message).Show();
        }
    }
}
