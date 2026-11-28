namespace SquadDash;

// One selected-runtime (or global-menu) slot. Discovery never mutates the runtime binding.
internal sealed class SquadCliUpdateDiscoveryState
{
    private sealed record Identity(CliInstallSource Source, string Executable, string? Entry, string? Version);
    private readonly object _gate = new();
    private Identity? _identity;
    private CliUpdateInstruction? _instruction;
    private long _generation;
    private long _request;

    public static async Task<bool> ResolveGlobalAndDiscoverIfCurrentAsync(
        SquadRuntimeBinding? runtime,
        Func<Task<ResolvedCliCandidate?>> resolveGlobal,
        Func<SquadRuntimeBinding?> getCurrentRuntime,
        Func<ResolvedCliCandidate?, Task> applyAndDiscoverSelected,
        Func<Task> discoverGlobal)
    {
        bool IsCurrent() =>
            ReferenceEquals(runtime, getCurrentRuntime()) && (runtime is null || runtime.IsCurrent());

        // Keep the UI context so publication cannot interleave the guard and state application.
        var globalCandidate = await resolveGlobal().ConfigureAwait(true);
        if (!IsCurrent())
            return false;
        await applyAndDiscoverSelected(globalCandidate).ConfigureAwait(true);
        if (!IsCurrent())
            return false;
        await discoverGlobal().ConfigureAwait(true);
        return IsCurrent();
    }

    public ResolvedCliCandidate? Apply(ResolvedCliCandidate? candidate)
    {
        lock (_gate)
        {
            var identity = candidate is { IsAvailable: true, ProbeError: null }
                ? new Identity(candidate.DetectedSource, candidate.ExecutablePath, candidate.EntryScriptPath, candidate.Version)
                : null;
            if (_identity != identity)
            {
                _identity = identity;
                _instruction = null;
                ++_generation;
            }
            return candidate is not null && _instruction is not null
                ? candidate with { UpdateInstruction = _instruction } : candidate;
        }
    }

    public bool HasUpdate(ResolvedCliCandidate? candidate) =>
        Apply(candidate)?.UpdateInstruction is { CanAutoUpdate: true, TargetVersion: { Length: > 0 } };

    public async Task<ResolvedCliCandidate> DiscoverAsync(
        ResolvedCliCandidate candidate, ISquadCliResolutionService service)
    {
        long generation;
        long request;
        lock (_gate)
        {
            Apply(candidate);
            generation = _generation;
            request = ++_request;
        }
        var discovered = await service.DiscoverUpdateAsync(candidate).ConfigureAwait(false);
        lock (_gate)
        {
            if (generation != _generation || request != _request)
                return candidate;
            if (_identity is not null)
                _instruction = discovered.UpdateInstruction;
            return Apply(candidate)!;
        }
    }
}
