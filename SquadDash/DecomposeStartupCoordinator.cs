namespace SquadDash;

internal sealed class DecomposeStartupCoordinator {
    internal const string PendingStartupMessage = "A decomposition startup is already in progress.";
    private readonly SemaphoreSlim _startupGate = new(1, 1);

    public string? ActiveGroupId { get; set; }
    public CodeHealthGroupRunner? GroupRunner { get; set; }
    public bool BlocksQueueDispatch => _startupGate.CurrentCount == 0 || ActiveGroupId is not null;

    public Task DrainQueueIfAllowedAsync(Func<Task> drainAsync) =>
        BlocksQueueDispatch ? Task.CompletedTask : drainAsync();

    public async Task<bool> StartAsync(
        string groupId,
        CodeHealthGroupRunner runner,
        Func<Task<string>> readGitHeadAsync,
        Action ensureRuntimeCurrent,
        Func<string, bool> publishPlanStarted,
        Func<Task> startLoopAsync) {
        if (!_startupGate.Wait(0))
            throw new InvalidOperationException(PendingStartupMessage);

        try {
            ensureRuntimeCurrent();
            // Only genuine pre-existing ownership can be captured: another pending startup
            // must never become a rollback target after its reservation has expired.
            var previousGroupId = ActiveGroupId;
            var previousRunner = GroupRunner;
            ActiveGroupId = groupId;
            GroupRunner = runner;
            var started = false;
            try {
                var head = (await readGitHeadAsync()).Trim();
                ensureRuntimeCurrent();
                if (ActiveGroupId != groupId || !ReferenceEquals(GroupRunner, runner))
                    throw new InvalidOperationException("Decomposition startup ownership changed before preparation completed.");
                if (!publishPlanStarted(head))
                    return false;
                await startLoopAsync();
                started = true;
                return true;
            }
            finally {
                if (!started && ActiveGroupId == groupId && ReferenceEquals(GroupRunner, runner)) {
                    ActiveGroupId = previousGroupId;
                    GroupRunner = previousRunner;
                    SquadDashTrace.Write("Loop", $"Released incomplete decomposition startup plan={groupId}.");
                }
            }
        }
        finally {
            _startupGate.Release();
        }
    }
}
