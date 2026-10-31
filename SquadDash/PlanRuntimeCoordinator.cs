namespace SquadDash;

/// <summary>Serializes commands for one workspace and persists state-machine decisions.</summary>
internal sealed class PlanRuntimeCoordinator
{
    private readonly PlanStore _store;
    private readonly PlanStateMachine _stateMachine;
    private readonly Dictionary<string, SemaphoreSlim> _planGates = new(StringComparer.Ordinal);
    private readonly object _gateSync = new();

    internal PlanRuntimeCoordinator(PlanStore store, PlanStateMachine? stateMachine = null)
    {
        _store = store;
        _stateMachine = stateMachine ?? new PlanStateMachine();
    }

    internal async Task<PlanRuntimeDecision> HandleAsync(
        PlanRuntimeInput input,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(input.PlanId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var current = _store.Load(input.PlanId)
                    ?? throw new InvalidOperationException($"Plan '{input.PlanId}' could not be loaded.");
                var decision = _stateMachine.Decide(current, input);
                if (!decision.Applied)
                    return decision;

                try
                {
                    var persisted = _store.SaveRuntimeTransition(current, decision.Plan);
                    return decision with { Plan = persisted };
                }
                catch (PlanRuntimeConcurrencyException) when (attempt < 2)
                {
                    // Reload and decide against the winner. Command IDs make the retry idempotent.
                }
            }

            throw new PlanRuntimeConcurrencyException(
                $"Plan '{input.PlanId}' changed repeatedly while applying runtime command '{input.CommandId}'.");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Applies one command and executes its persisted effects through explicit host ports. Every
    /// event produced by an effect re-enters <see cref="HandleAsync"/> before the next effect runs.
    /// </summary>
    internal async Task<PlanRuntimeDecision> HandleAndExecuteAsync(
        PlanRuntimeInput input,
        IReadOnlyList<IPlanRuntimeEffectHandler> handlers,
        CancellationToken cancellationToken = default)
    {
        var decision = await HandleAsync(input, cancellationToken);
        if (!decision.Applied || decision.Effects.Count == 0)
            return decision;
        return await new PlanRuntimeEffectExecutor(this, handlers)
            .ExecuteAsync(decision, cancellationToken);
    }

    private SemaphoreSlim GetGate(string planId)
    {
        lock (_gateSync)
        {
            if (_planGates.TryGetValue(planId, out var existing))
                return existing;
            var created = new SemaphoreSlim(1, 1);
            _planGates.Add(planId, created);
            return created;
        }
    }
}
