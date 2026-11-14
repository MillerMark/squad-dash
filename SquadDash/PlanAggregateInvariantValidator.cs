namespace SquadDash;

internal sealed record PlanAggregateInvariantViolation(string Code, string Message);

/// <summary>
/// Defines the invariants spanning the legacy plan projection and the authoritative runtime state.
/// All durable writes are rejected when these invariants are broken. Legacy or interrupted records
/// are reconciled deterministically when loaded so restart recovery never has to guess.
/// </summary>
internal static class PlanAggregateInvariantValidator
{
    internal static IReadOnlyList<PlanAggregateInvariantViolation> Validate(Plan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var state = plan.RuntimeState;
        if (state is null)
            return [];

        var violations = new List<PlanAggregateInvariantViolation>();
        var operation = state.CurrentOperation;
        var send = state.CurrentSend;
        var pending = state.PendingEffects ?? [];

        if (operation is not null && send is not null &&
            !string.Equals(operation.OperationId, send.OperationId, StringComparison.Ordinal))
        {
            violations.Add(new(
                "send-operation-mismatch",
                "The current provider send does not belong to the current runtime operation."));
        }

        if (operation is not null && pending.Any(effect =>
                !IsEffectOwnedByCurrentOperationOrPause(plan, state, effect)))
        {
            violations.Add(new(
                "effect-operation-mismatch",
                "A pending runtime effect does not belong to the current runtime operation."));
        }

        if (send is not null && pending.Any(effect =>
                string.Equals(effect.Kind, PlanRuntimeEffectKind.RunWorkspacePreflight, StringComparison.Ordinal)))
        {
            violations.Add(new(
                "provider-send-before-preflight-completed",
                "A provider send cannot coexist with a pending workspace readiness effect."));
        }

        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus) &&
            operation?.Status is PlanRuntimeOperationStatus.Pending or PlanRuntimeOperationStatus.Active)
        {
            violations.Add(new(
                "active-operation-on-terminal-plan",
                "A terminal plan cannot retain an active runtime operation."));
        }

        var isLegitimateInterruptedRuntimeWork =
            plan.LifecycleStatus == PlanLifecycleStatus.Interrupted &&
            state.Phase is PlanRuntimePhase.Preflighting or PlanRuntimePhase.Executing or PlanRuntimePhase.Recovering &&
            operation?.Status is PlanRuntimeOperationStatus.Pending or PlanRuntimeOperationStatus.Active &&
            send is null &&
            pending.Count > 0;
        if ((plan.LifecycleStatus is PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked) &&
            (operation?.Status is PlanRuntimeOperationStatus.Pending or PlanRuntimeOperationStatus.Active) &&
            !isLegitimateInterruptedRuntimeWork)
        {
            violations.Add(new(
                "active-operation-on-interrupted-plan",
                "An interrupted plan cannot retain an active runtime operation."));
        }

        if (plan.LifecycleStatus == PlanLifecycleStatus.Interrupted &&
            !isLegitimateInterruptedRuntimeWork &&
            !string.Equals(state.Phase, PlanRuntimePhase.Interrupted, StringComparison.Ordinal))
        {
            violations.Add(new(
                "interrupted-phase-mismatch",
                "An interrupted plan must expose an interrupted runtime phase."));
        }

        return violations;
    }

    internal static Plan EnsureValid(Plan plan)
    {
        var violations = Validate(plan);
        if (violations.Count == 0)
            return plan;

        throw new PlanAggregateInvariantException(plan.PlanId, violations);
    }

    internal static Plan ReconcileLoadedPlan(Plan plan, DateTimeOffset reconciledAt)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var state = plan.RuntimeState;
        if (state is null)
            return plan;

        var operation = state.CurrentOperation;
        var pending = state.PendingEffects ?? [];
        var send = state.CurrentSend;
        var changed = false;

        if (operation is not null && send is not null &&
            !string.Equals(operation.OperationId, send.OperationId, StringComparison.Ordinal))
        {
            send = null;
            changed = true;
        }

        if (operation is not null)
        {
            var matching = pending
                .Where(effect => IsEffectOwnedByCurrentOperationOrPause(plan, state, effect))
                .ToArray();
            changed |= matching.Length != pending.Count;
            pending = matching;
        }

        if (send is not null)
        {
            var withoutPreflight = pending
                .Where(effect => !string.Equals(
                    effect.Kind,
                    PlanRuntimeEffectKind.RunWorkspacePreflight,
                    StringComparison.Ordinal))
                .ToArray();
            changed |= withoutPreflight.Length != pending.Count;
            pending = withoutPreflight;
        }

        var isLegitimateInterruptedRuntimeWork =
            plan.LifecycleStatus == PlanLifecycleStatus.Interrupted &&
            state.Phase is PlanRuntimePhase.Preflighting or PlanRuntimePhase.Executing or PlanRuntimePhase.Recovering &&
            operation?.Status is PlanRuntimeOperationStatus.Pending or PlanRuntimeOperationStatus.Active &&
            send is null &&
            pending.Count > 0;
        if ((plan.LifecycleStatus is PlanLifecycleStatus.Interrupted or PlanLifecycleStatus.Blocked) &&
            !isLegitimateInterruptedRuntimeWork)
        {
            if (operation?.Status is PlanRuntimeOperationStatus.Pending or PlanRuntimeOperationStatus.Active)
            {
                operation = operation with
                {
                    Status = PlanRuntimeOperationStatus.Failed,
                    CompletedAt = reconciledAt,
                };
                changed = true;
            }

            if (pending.Count > 0)
            {
                // The user-visible interruption is the durable decision boundary. Replaying an
                // older work-producing host effect would silently cross it and repeat work.
                // A terminal diagnostic is presentation-only and remains safely replayable.
                var safeEffects = pending.Where(effect => string.Equals(
                    effect.Kind,
                    PlanRuntimeEffectKind.PublishTerminalDiagnostics,
                    StringComparison.Ordinal)).ToArray();
                changed |= safeEffects.Length != pending.Count;
                pending = safeEffects;
            }

            changed |= !string.Equals(state.Phase, PlanRuntimePhase.Interrupted, StringComparison.Ordinal);
            state = state with { Phase = PlanRuntimePhase.Interrupted };
        }
        else if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus) &&
                 operation?.Status is PlanRuntimeOperationStatus.Pending or PlanRuntimeOperationStatus.Active)
        {
            operation = operation with
            {
                Status = plan.LifecycleStatus == PlanLifecycleStatus.Completed
                    ? PlanRuntimeOperationStatus.Completed
                    : PlanRuntimeOperationStatus.Failed,
                CompletedAt = reconciledAt,
            };
            pending = [];
            state = state with
            {
                Phase = plan.LifecycleStatus == PlanLifecycleStatus.Completed
                    ? PlanRuntimePhase.Completed
                    : PlanRuntimePhase.Stopped,
            };
            changed = true;
        }

        if (!changed)
            return plan;

        var reconciled = plan with
        {
            RuntimeState = state with
            {
                Version = state.Version + 1,
                CurrentOperation = operation,
                CurrentSend = send,
                PendingEffects = pending,
            },
        };
        return EnsureValid(reconciled);
    }

    /// <summary>
    /// A pause is a control-plane operation layered over the current execution operation. While a
    /// provider send is in flight, its operation correlation must remain current so the eventual
    /// response can still be accepted. The pause-owned queue-retraction effect is therefore the
    /// one durable effect allowed to correlate through <see cref="PlanRuntimeState.Pause"/> rather
    /// than <see cref="PlanRuntimeState.CurrentOperation"/>.
    /// </summary>
    private static bool IsEffectOwnedByCurrentOperationOrPause(
        Plan plan,
        PlanRuntimeState state,
        PlanRuntimeEffect effect) =>
        string.Equals(
            effect.OperationId,
            state.CurrentOperation?.OperationId,
            StringComparison.Ordinal) ||
        plan.IsPaused &&
        string.Equals(effect.Kind, PlanRuntimeEffectKind.RetractQueuedPlanTurns, StringComparison.Ordinal) &&
        string.Equals(effect.OperationId, state.Pause?.OperationId, StringComparison.Ordinal);
}

internal sealed class PlanAggregateInvariantException : InvalidOperationException
{
    internal PlanAggregateInvariantException(
        string planId,
        IReadOnlyList<PlanAggregateInvariantViolation> violations)
        : base($"Plan '{planId}' violates durable execution invariants: " +
               string.Join(" ", violations.Select(violation => $"[{violation.Code}] {violation.Message}")))
    {
        Violations = violations;
    }

    internal IReadOnlyList<PlanAggregateInvariantViolation> Violations { get; }
}
