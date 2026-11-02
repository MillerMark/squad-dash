namespace SquadDash;

/// <summary>Serializes commands for one workspace and persists state-machine decisions.</summary>
internal sealed class PlanRuntimeCoordinator
{
    private readonly PlanStore _store;
    private readonly PlanStateMachine _stateMachine;
    private readonly IReadOnlyList<IPlanRuntimeEffectHandler> _recoveryHandlers;
    private readonly Dictionary<string, SemaphoreSlim> _planGates = new(StringComparer.Ordinal);
    private readonly object _gateSync = new();

    internal PlanRuntimeCoordinator(
        PlanStore store,
        PlanStateMachine? stateMachine = null,
        IReadOnlyList<IPlanRuntimeEffectHandler>? recoveryHandlers = null)
    {
        _store = store;
        _stateMachine = stateMachine ?? new PlanStateMachine();
        _recoveryHandlers = recoveryHandlers ?? [];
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
        var effectiveHandlers = MergeHandlers(handlers, _recoveryHandlers);
        var existing = _store.Load(input.PlanId)
            ?? throw new InvalidOperationException($"Plan '{input.PlanId}' could not be loaded.");
        var pending = existing.RuntimeState?.PendingEffects ?? [];
        if (pending.Count > 0 && !PlanStateMachine.CanSupersedePendingEffects(existing, input))
        {
            var unhandled = pending.FirstOrDefault(effect =>
                !effectiveHandlers.Any(handler => handler.CanHandle(effect)));
            if (unhandled is not null)
            {
                SquadDashTrace.Write(
                    "PlanRuntime",
                    $"Pending effect has no recovery port plan={input.PlanId} effect={unhandled.Kind} command={input.GetType().Name}.");
                throw new InvalidOperationException(
                    "SquadDash could not restore an interrupted plan transition. " +
                    "Existing repository work and plan progress are preserved.");
            }

            await new PlanRuntimeEffectExecutor(this, effectiveHandlers).ExecuteAsync(
                new PlanRuntimeDecision(existing, pending, Applied: true),
                cancellationToken);
        }

        var decision = await HandleAsync(input, cancellationToken);
        if (!decision.Applied || decision.Effects.Count == 0)
            return decision;
        return await new PlanRuntimeEffectExecutor(this, effectiveHandlers)
            .ExecuteAsync(decision, cancellationToken);
    }

    /// <summary>
    /// Replays effects that were durably committed before a process stop. Effect IDs and
    /// completion events make replay idempotent; handlers must preserve the same property for
    /// their external side effects.
    /// </summary>
    internal async Task<PlanRuntimeDecision> ResumePendingEffectsAsync(
        string planId,
        IReadOnlyList<IPlanRuntimeEffectHandler> handlers,
        CancellationToken cancellationToken = default)
    {
        var plan = _store.Load(planId)
            ?? throw new InvalidOperationException($"Plan '{planId}' could not be loaded.");
        var pending = plan.RuntimeState?.PendingEffects ?? [];
        var decision = new PlanRuntimeDecision(plan, pending, Applied: pending.Count > 0);
        if (pending.Count == 0)
            return decision;
        return await new PlanRuntimeEffectExecutor(
                this,
                MergeHandlers(handlers, _recoveryHandlers))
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

    private static IReadOnlyList<IPlanRuntimeEffectHandler> MergeHandlers(
        IReadOnlyList<IPlanRuntimeEffectHandler> commandHandlers,
        IReadOnlyList<IPlanRuntimeEffectHandler> recoveryHandlers)
    {
        if (recoveryHandlers.Count == 0)
            return commandHandlers;
        if (commandHandlers.Count == 0)
            return recoveryHandlers;

        // Command-specific handlers take precedence. This preserves deliberately specialized
        // behavior while making durable effects replayable from any later command surface.
        return commandHandlers.Concat(recoveryHandlers).ToArray();
    }
}
