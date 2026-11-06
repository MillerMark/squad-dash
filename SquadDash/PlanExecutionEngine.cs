namespace SquadDash;

/// <summary>
/// The single application-facing authority for durable plan execution. UI code submits intents
/// and supplies host effect ports; it never coordinates state-machine persistence itself.
/// </summary>
internal sealed partial class PlanExecutionEngine
{
    private readonly PlanStore _store;
    private readonly PlanStateMachine _stateMachine;
    private readonly PlanRuntimeCoordinator _coordinator;

    internal PlanExecutionEngine(
        PlanStore store,
        IReadOnlyList<IPlanRuntimeEffectHandler>? recoveryHandlers = null,
        PlanStateMachine? stateMachine = null)
    {
        _store = store;
        _stateMachine = stateMachine ?? new PlanStateMachine();
        _coordinator = new PlanRuntimeCoordinator(store, _stateMachine, recoveryHandlers);
    }

    internal PlanExecutionEngine(
        PlanStore store,
        PlanExecutionHostAdapter host,
        PlanStateMachine? stateMachine = null)
        : this(store, host.Handlers, stateMachine)
    {
    }

    internal Task<PlanRuntimeDecision> HandleAsync(
        PlanRuntimeInput input,
        CancellationToken cancellationToken = default) =>
        _coordinator.HandleAsync(input, cancellationToken);

    internal Task<PlanRuntimeDecision> HandleAndExecuteAsync(
        PlanRuntimeInput input,
        IReadOnlyList<IPlanRuntimeEffectHandler> handlers,
        CancellationToken cancellationToken = default) =>
        _coordinator.HandleAndExecuteAsync(input, handlers, cancellationToken);

    internal Task<PlanRuntimeDecision> HandleAndExecuteAsync(
        PlanRuntimeInput input,
        CancellationToken cancellationToken = default) =>
        _coordinator.HandleAndExecuteAsync(input, [], cancellationToken);

    internal Task<PlanRuntimeDecision> ResumePendingEffectsAsync(
        string planId,
        IReadOnlyList<IPlanRuntimeEffectHandler> handlers,
        CancellationToken cancellationToken = default) =>
        _coordinator.ResumePendingEffectsAsync(planId, handlers, cancellationToken);

    internal Task<PlanRuntimeDecision> ResumePendingEffectsAsync(
        string planId,
        CancellationToken cancellationToken = default) =>
        _coordinator.ResumePendingEffectsAsync(planId, [], cancellationToken);

    /// <summary>
    /// Collects a validated proposal through the same application-facing authority used for
    /// every later durable transition. The collection service remains the transition
    /// implementation; UI hosts do not invoke it directly.
    /// </summary>
    internal PlanCollectionService.CollectionResult CollectValidatedPlan(
        PendingDecomposePlan pending,
        PendingDecomposePlanStore? pendingStore,
        DateTimeOffset timestamp) =>
        new PlanCollectionService(_store, pendingStore).Collect(pending, timestamp);

    /// <summary>
    /// Reconciles legacy pending proposals through the plan authority during workspace startup.
    /// </summary>
    internal IReadOnlyList<PendingDecomposePlan> ReconcilePendingPlans(
        PendingDecomposePlanStore pendingStore) =>
        PendingPlanCollectionReconciler.Reconcile(_store, pendingStore);

    internal Plan PersistProjection(Plan plan) => _store.Save(plan);

    internal Plan PersistRecoveryTransition(Plan expected, Plan plan) =>
        _store.SaveRecoveryTransition(expected, plan);
}
