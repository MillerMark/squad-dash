namespace SquadDash;

internal interface IPlanRuntimeEffectHandler
{
    bool CanHandle(PlanRuntimeEffect effect);

    Task<PlanRuntimeDecision> HandleAsync(
        PlanRuntimeDecision decision,
        PlanRuntimeEffect effect,
        CancellationToken cancellationToken);
}

internal sealed class DelegatingPlanRuntimeEffectHandler(
    string effectKind,
    Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>> handler) : IPlanRuntimeEffectHandler
{
    public bool CanHandle(PlanRuntimeEffect effect) =>
        string.Equals(effect.Kind, effectKind, StringComparison.Ordinal);

    public Task<PlanRuntimeDecision> HandleAsync(
        PlanRuntimeDecision decision,
        PlanRuntimeEffect effect,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return handler(decision.Plan, effect);
    }
}

internal sealed class PlanRuntimeEffectExecutionException(
    string message,
    PlanRuntimeDecision failedDecision,
    Exception innerException) : InvalidOperationException(message, innerException)
{
    internal PlanRuntimeDecision FailedDecision { get; } = failedDecision;
}

/// <summary>
/// Executes persisted state-machine effects in order and feeds every resulting event back through
/// the serialized coordinator. MainWindow supplies host ports but does not own lifecycle outcomes.
/// </summary>
internal sealed class PlanRuntimeEffectExecutor(
    PlanRuntimeCoordinator coordinator,
    IReadOnlyList<IPlanRuntimeEffectHandler> handlers)
{
    internal async Task<PlanRuntimeDecision> ExecuteAsync(
        PlanRuntimeDecision decision,
        CancellationToken cancellationToken = default)
    {
        var pending = new Queue<PlanRuntimeEffect>(decision.Effects);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var effect = pending.Dequeue();
            var handler = handlers.FirstOrDefault(candidate => candidate.CanHandle(effect));
            try
            {
                if (handler is null)
                    throw new InvalidOperationException($"No runtime port handles effect '{effect.Kind}'.");

                decision = await coordinator.HandleAsync(new PlanRuntimeEffectStartedEvent(
                    CommandId: $"plan-runtime-effect-started:{effect.EffectId}",
                    OperationId: effect.OperationId,
                    PlanId: decision.Plan.PlanId,
                    ExpectedRevision: decision.Plan.Revision,
                    OccurredAt: DateTimeOffset.UtcNow,
                    EffectId: effect.EffectId
                        ?? throw new InvalidOperationException(
                            "A persisted runtime effect must have an effect ID.")), cancellationToken);

                decision = await HandleWithBoundedRetryAsync(
                    handler,
                    decision,
                    effect,
                    cancellationToken);
                foreach (var nextEffect in decision.Effects)
                    pending.Enqueue(nextEffect);
                decision = await coordinator.HandleAsync(new PlanRuntimeEffectCompletedEvent(
                    CommandId: $"plan-runtime-effect-completed:{effect.EffectId}",
                    OperationId: effect.OperationId,
                    PlanId: decision.Plan.PlanId,
                    ExpectedRevision: decision.Plan.Revision,
                    OccurredAt: DateTimeOffset.UtcNow,
                    EffectId: effect.EffectId
                        ?? throw new InvalidOperationException(
                            "A persisted runtime effect must have an effect ID.")), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var failed = await coordinator.HandleAsync(new PlanRuntimeEffectFailedEvent(
                    CommandId: $"plan-runtime-effect-failed:{effect.OperationId}:{effect.Kind}",
                    OperationId: effect.OperationId,
                    PlanId: decision.Plan.PlanId,
                    ExpectedRevision: decision.Plan.Revision,
                    OccurredAt: DateTimeOffset.UtcNow,
                    EffectKind: effect.Kind,
                    Message: ex.Message,
                    EffectId: effect.EffectId), cancellationToken);
                if (failed.Plan.RuntimeState?.CurrentOperation?.Status ==
                    PlanRuntimeOperationStatus.Completed)
                    return failed;
                throw new PlanRuntimeEffectExecutionException(
                    "SquadDash could not complete the authoritative plan-runtime effect. " +
                    "The durable runtime state preserves the failed operation.",
                    failed,
                    ex);
            }
        }

        return decision;
    }

    private static async Task<PlanRuntimeDecision> HandleWithBoundedRetryAsync(
        IPlanRuntimeEffectHandler handler,
        PlanRuntimeDecision decision,
        PlanRuntimeEffect effect,
        CancellationToken cancellationToken)
    {
        for (var retry = 0;; retry++)
        {
            try
            {
                return await handler.HandleAsync(decision, effect, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (
                retry < PlanRuntimeEffectRetryPolicy.MaxAutomaticRetries &&
                PlanRuntimeEffectRetryPolicy.IsSafeToRetry(effect.Kind))
            {
                SquadDashTrace.Write(
                    "PlanRuntime",
                    $"Retrying safe preparation effect kind={effect.Kind} " +
                    $"operation={effect.OperationId} after retryable failure: {ex.Message}");
            }
        }
    }
}
