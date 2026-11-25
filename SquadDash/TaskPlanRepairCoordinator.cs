namespace SquadDash;

internal enum TaskPlanRepairTransitionKind
{
    QueueRepair,
    Stop,
}

internal sealed record TaskPlanRepairTransition(
    TaskPlanRepairTransitionKind Kind,
    string Reason,
    IReadOnlyList<string> Diagnostics,
    string? Candidate,
    int AttemptsQueued)
{
    internal bool ShouldQueue => Kind == TaskPlanRepairTransitionKind.QueueRepair;
}

/// <summary>
/// Owns one bounded task-plan repair state machine. MainWindow applies the returned UI and queue
/// effects but does not decide whether another attempt is legal or which candidate survives.
/// </summary>
internal sealed class TaskPlanRepairCoordinator
{
    private RepairState _state = RepairState.Empty;

    internal bool IsPending => _state.IsPending;

    internal TaskPlanRepairTransition EvaluateCandidate(
        IReadOnlyList<string> validationDiagnostics,
        string? rejectedCandidate)
    {
        var diagnostics = TaskPlanRepairRetryPolicy.NormalizeForTracking(validationDiagnostics);
        var candidateHash = string.IsNullOrWhiteSpace(rejectedCandidate)
            ? null
            : PlanHumanProofCoverageReview.ComputeCandidateHash(rejectedCandidate);
        var decision = TaskPlanRepairRetryPolicy.Evaluate(
            _state.AttemptsQueued,
            _state.Diagnostics,
            diagnostics,
            _state.CandidateHash,
            candidateHash);
        var candidate = _state.ResolveCandidate(rejectedCandidate);
        if (!decision.ShouldRetry)
        {
            return new TaskPlanRepairTransition(
                TaskPlanRepairTransitionKind.Stop,
                decision.Reason,
                diagnostics,
                candidate,
                _state.AttemptsQueued);
        }

        _state = _state.QueueNext(diagnostics, candidateHash, rejectedCandidate);
        return new TaskPlanRepairTransition(
            TaskPlanRepairTransitionKind.QueueRepair,
            decision.Reason,
            _state.Diagnostics,
            _state.LatestCandidate,
            _state.AttemptsQueued);
    }

    internal TaskPlanRepairTransition EvaluateResponseFailure(string responseError)
    {
        var decision = TaskPlanRepairRetryPolicy.EvaluateMissingEnvelope(_state.AttemptsQueued);
        if (!decision.ShouldRetry)
        {
            return new TaskPlanRepairTransition(
                TaskPlanRepairTransitionKind.Stop,
                decision.Reason,
                _state.Diagnostics,
                _state.LatestCandidate,
                _state.AttemptsQueued);
        }

        var diagnostics = TaskPlanRepairRetryPolicy.NormalizeForTracking(
            _state.Diagnostics.Append(responseError));
        _state = _state.QueueNext(diagnostics, _state.CandidateHash, candidate: null);
        return new TaskPlanRepairTransition(
            TaskPlanRepairTransitionKind.QueueRepair,
            decision.Reason,
            _state.Diagnostics,
            _state.LatestCandidate,
            _state.AttemptsQueued);
    }

    internal void Reset() => _state = RepairState.Empty;

    private sealed record RepairState(
        bool IsPending,
        int AttemptsQueued,
        IReadOnlyList<string> Diagnostics,
        string? CandidateHash,
        string? LatestCandidate)
    {
        internal static RepairState Empty { get; } = new(false, 0, [], null, null);

        internal RepairState QueueNext(
            IReadOnlyList<string> diagnostics,
            string? candidateHash,
            string? candidate) =>
            new(
                true,
                AttemptsQueued + 1,
                diagnostics,
                candidateHash,
                ResolveCandidate(candidate));

        internal string? ResolveCandidate(string? candidate) =>
            string.IsNullOrWhiteSpace(candidate) ? LatestCandidate : candidate;
    }
}
