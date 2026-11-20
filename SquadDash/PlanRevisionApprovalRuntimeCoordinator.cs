namespace SquadDash;

internal sealed record PlanRevisionApprovalReconciliationResult(
    Plan Plan,
    string? ActiveGateId,
    bool ReconciliationRemainsCurrent = true);

internal sealed record PendingPlanRevisionApprovalSuppressionResult(
    string PlanId,
    bool SuppressionRemainsCurrent,
    Plan? RestoredPlan,
    string? ActiveGateId);

/// <summary>
/// Owns approval-runtime state transitions around a pending or newly accepted plan revision.
/// UI hosts consume the returned state only to refresh their presentation surfaces.
/// </summary>
internal sealed class PlanRevisionApprovalRuntimeCoordinator
{
    private sealed class DesiredPlanState
    {
        internal SemaphoreSlim ApplyLock { get; } = new(1, 1);
        internal long Generation { get; set; }
        internal long AppliedGeneration { get; set; }
        internal Plan? AuthoritativePlan { get; set; }
        internal bool RefreshGuidance { get; set; }
        internal CancellationTokenSource GenerationCancellation { get; set; } = new();
    }

    private readonly record struct DesiredPlanSnapshot(
        long Generation,
        Plan? AuthoritativePlan,
        bool RefreshGuidance,
        CancellationToken GenerationCancellation);

    private readonly PlanApprovalRuntime _runtime;
    private readonly object _sync = new();
    private readonly Dictionary<string, DesiredPlanState> _states = new(StringComparer.Ordinal);

    internal PlanRevisionApprovalRuntimeCoordinator(PlanApprovalRuntime runtime)
    {
        _runtime = runtime;
    }

    /// <summary>
    /// Restores one workspace without ever publishing actions for plans whose revision decision
    /// is still pending. Suppression is applied before ordinary restoration so startup cannot
    /// briefly expose a stale approval action.
    /// </summary>
    internal async Task RestoreWorkspaceAsync(
        IReadOnlyList<Plan> plans,
        IReadOnlySet<string> suppressedPlanIds,
        CancellationToken cancellationToken = default)
    {
        foreach (var planId in suppressedPlanIds)
        {
            await SuppressForPendingRevisionAsync(planId, cancellationToken)
                .ConfigureAwait(false);
        }

        await _runtime.RestoreAsync(
                plans.Where(plan => !suppressedPlanIds.Contains(plan.PlanId)).ToArray(),
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Invalidates existing click tokens synchronously, then removes durable Inbox actions. If a
    /// Keep/Apply decision supersedes this write while it is waiting, the newest authoritative
    /// plan is restored again before the operation completes.
    /// </summary>
    internal Task<PendingPlanRevisionApprovalSuppressionResult> SuppressForPendingRevisionAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        var (state, generation, supersededCancellation) = SetDesiredState(planId, null);

        // Do not leave an older token clickable while a slower durable Inbox write catches up.
        _runtime.Actions.Unregister(planId);
        supersededCancellation.Cancel();
        return SuppressForPendingRevisionCoreAsync(
            planId,
            state,
            generation,
            cancellationToken);
    }

    /// <summary>
    /// Reconciles durable requests and click tokens to an accepted authoritative revision. Plan
    /// lifecycle normalization belongs to the revision applier and must already be reflected in
    /// <paramref name="authoritativePlan"/>.
    /// </summary>
    internal async Task<PlanRevisionApprovalReconciliationResult> ReconcileAuthoritativeRevisionAsync(
        Plan authoritativePlan,
        CancellationToken cancellationToken = default)
    {
        var (state, generation, supersededCancellation) = SetDesiredState(
            authoritativePlan.PlanId,
            authoritativePlan);
        supersededCancellation.Cancel();

        var settled = await ApplyLatestDesiredStateAsync(
                authoritativePlan.PlanId,
                state,
                cancellationToken)
            .ConfigureAwait(false);
        var reconciliationRemainsCurrent = settled.Generation == generation &&
                                           settled.AuthoritativePlan is not null;
        var settledPlan = settled.AuthoritativePlan ?? authoritativePlan;
        return new PlanRevisionApprovalReconciliationResult(
            settledPlan,
            settled.AuthoritativePlan is null ? null : ResolveActiveGateId(settledPlan),
            reconciliationRemainsCurrent);
    }

    /// <summary>
    /// Serializes a guidance edit with revision suppression/restoration. The durable request
    /// version and live click token advance together, and a newer pending revision still wins.
    /// </summary>
    internal async Task<PlanRevisionApprovalReconciliationResult> RefreshAuthoritativeGuidanceAsync(
        Plan authoritativePlan,
        CancellationToken cancellationToken = default)
    {
        var (state, generation, supersededCancellation) = SetDesiredState(
            authoritativePlan.PlanId,
            authoritativePlan,
            refreshGuidance: true);
        supersededCancellation.Cancel();

        var settled = await ApplyLatestDesiredStateAsync(
                authoritativePlan.PlanId,
                state,
                cancellationToken)
            .ConfigureAwait(false);
        var remainsCurrent = settled.Generation == generation &&
                             settled.AuthoritativePlan is not null;
        var settledPlan = settled.AuthoritativePlan ?? authoritativePlan;
        return new PlanRevisionApprovalReconciliationResult(
            settledPlan,
            settled.AuthoritativePlan is null ? null : ResolveActiveGateId(settledPlan),
            remainsCurrent);
    }

    private async Task<PendingPlanRevisionApprovalSuppressionResult> SuppressForPendingRevisionCoreAsync(
        string planId,
        DesiredPlanState state,
        long generation,
        CancellationToken cancellationToken)
    {
        var settled = await ApplyLatestDesiredStateAsync(planId, state, cancellationToken)
            .ConfigureAwait(false);
        var planToRestore = settled.AuthoritativePlan;
        var suppressionRemainsCurrent = settled.Generation == generation && planToRestore is null;

        return new PendingPlanRevisionApprovalSuppressionResult(
            planId,
            suppressionRemainsCurrent,
            planToRestore,
            planToRestore is null ? null : ResolveActiveGateId(planToRestore));
    }

    /// <summary>
    /// Serializes writes for one plan and keeps applying the newest requested state until it is
    /// stable. A generation cancellation interrupts cooperative older restores. The loop is still
    /// required because snapshot builders and persistence adapters are allowed to finish late.
    /// </summary>
    private async Task<DesiredPlanSnapshot> ApplyLatestDesiredStateAsync(
        string planId,
        DesiredPlanState state,
        CancellationToken cancellationToken)
    {
        await state.ApplyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DesiredPlanSnapshot desired;
                lock (_sync)
                {
                    desired = Snapshot(state);
                    if (state.AppliedGeneration == desired.Generation)
                        return desired;
                }

                using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    desired.GenerationCancellation);
                try
                {
                    if (desired.AuthoritativePlan is null)
                    {
                        _runtime.Actions.Unregister(planId);
                        await _runtime.Requests
                            .SuppressActionsAsync(planId, linkedCancellation.Token)
                            .ConfigureAwait(false);
                    }
                    else if (desired.RefreshGuidance)
                    {
                        await _runtime.RefreshGuidanceAsync(
                                desired.AuthoritativePlan,
                                linkedCancellation.Token)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await _runtime.RestoreAsync(
                                [desired.AuthoritativePlan],
                                linkedCancellation.Token)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (
                    !cancellationToken.IsCancellationRequested &&
                    desired.GenerationCancellation.IsCancellationRequested)
                {
                    // A newer desired state superseded this write. Converge to it while this plan's
                    // serialization lock is still held so a late restore cannot win the race.
                    continue;
                }

                lock (_sync)
                {
                    if (state.Generation != desired.Generation)
                        continue;

                    state.AppliedGeneration = desired.Generation;
                    return desired;
                }
            }
        }
        finally
        {
            state.ApplyLock.Release();
        }
    }

    private (DesiredPlanState State, long Generation, CancellationTokenSource SupersededCancellation)
        SetDesiredState(
            string planId,
            Plan? authoritativePlan,
            bool refreshGuidance = false)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(planId, out var state))
            {
                state = new DesiredPlanState();
                _states[planId] = state;
            }

            var supersededCancellation = state.GenerationCancellation;
            state.Generation = checked(state.Generation + 1);
            state.AuthoritativePlan = authoritativePlan;
            state.RefreshGuidance = refreshGuidance;
            state.GenerationCancellation = new CancellationTokenSource();
            return (state, state.Generation, supersededCancellation);
        }
    }

    private static DesiredPlanSnapshot Snapshot(DesiredPlanState state) =>
        new(
            state.Generation,
            state.AuthoritativePlan,
            state.RefreshGuidance,
            state.GenerationCancellation.Token);

    private static string? ResolveActiveGateId(Plan plan) =>
        plan.ApprovalGates
            .FirstOrDefault(gate => gate.Status == PlanGateStatus.AwaitingApproval)
            ?.GateId;
}
