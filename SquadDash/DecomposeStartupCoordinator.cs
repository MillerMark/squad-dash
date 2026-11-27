namespace SquadDash;

internal sealed class DecomposeStartupCoordinator {
    public string? ActiveGroupId { get; set; }
    public CodeHealthGroupRunner? GroupRunner { get; set; }
    public bool BlocksQueueDispatch => ActiveGroupId is not null;

    public async Task<string> PrepareAsync(
        string groupId,
        CodeHealthGroupRunner runner,
        Func<Task<string>> readGitHeadAsync,
        Action ensureRuntimeCurrent) {
        ensureRuntimeCurrent();
        var previousGroupId = ActiveGroupId;
        var previousRunner = GroupRunner;
        ActiveGroupId = groupId;
        GroupRunner = runner;
        var prepared = false;
        try {
            var head = (await readGitHeadAsync()).Trim();
            ensureRuntimeCurrent();
            if (ActiveGroupId != groupId || !ReferenceEquals(GroupRunner, runner))
                throw new InvalidOperationException("Decomposition startup ownership changed before preparation completed.");
            prepared = true;
            return head;
        }
        finally {
            if (ActiveGroupId == groupId && ReferenceEquals(GroupRunner, runner)) {
                ActiveGroupId = previousGroupId;
                GroupRunner = previousRunner;
                if (!prepared)
                    SquadDashTrace.Write("Loop", $"Released incomplete decomposition startup plan={groupId}.");
            }
        }
    }
}
