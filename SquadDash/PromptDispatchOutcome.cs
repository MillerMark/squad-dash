namespace SquadDash;

internal static class PromptDispatchStatus
{
    internal const string NotStarted = "not-started";
    internal const string Succeeded = "succeeded";
    internal const string Failed = "failed";
    internal const string Interrupted = "interrupted";
    internal const string Aborted = "aborted";
}

internal static class PromptDispatchFailureKind
{
    internal const string None = "none";
    internal const string ProviderFailure = "provider-failure";
    internal const string ProviderRejectedOwnedSession = "provider-rejected-owned-session";
    internal const string RecoverableTimeout = "recoverable-timeout";
    internal const string Interrupted = "interrupted";
    internal const string UserAbort = "user-abort";
}

internal enum PlanRuntimeFailureHandling
{
    NotHandled,
    Retrying,
    Superseded,
    Terminal,
}

internal sealed record PlanRuntimeDispatchContext(
    string PlanId,
    string Revision,
    string OperationId,
    string SendId,
    string? TaskId,
    int Attempt);

internal sealed record PromptDispatchOutcome(
    string Status,
    string FailureKind,
    string? Error,
    PlanRuntimeDispatchContext? PlanRuntime,
    PlanRuntimeFailureHandling PlanFailureHandling = PlanRuntimeFailureHandling.NotHandled)
{
    internal bool Succeeded => Status == PromptDispatchStatus.Succeeded;
}

internal sealed class PromptDispatchCapture
{
    private string _status = PromptDispatchStatus.NotStarted;
    private string _failureKind = PromptDispatchFailureKind.None;
    private string? _error;
    private PlanRuntimeFailureHandling _handling;

    internal PromptDispatchCapture(PlanRuntimeDispatchContext? planRuntime)
    {
        PlanRuntime = planRuntime;
    }

    internal PlanRuntimeDispatchContext? PlanRuntime { get; }

    internal void MarkSucceeded()
    {
        _status = PromptDispatchStatus.Succeeded;
        _failureKind = PromptDispatchFailureKind.None;
        _error = null;
        _handling = PlanRuntimeFailureHandling.NotHandled;
    }

    internal void MarkFailed(
        string error,
        string failureKind,
        PlanRuntimeFailureHandling handling = PlanRuntimeFailureHandling.NotHandled)
    {
        _status = PromptDispatchStatus.Failed;
        _failureKind = failureKind;
        _error = error;
        _handling = handling;
    }

    internal void MarkInterrupted(string error, bool userAbort)
    {
        _status = userAbort ? PromptDispatchStatus.Aborted : PromptDispatchStatus.Interrupted;
        _failureKind = userAbort
            ? PromptDispatchFailureKind.UserAbort
            : PromptDispatchFailureKind.Interrupted;
        _error = error;
    }

    internal PromptDispatchOutcome ToOutcome() =>
        new(_status, _failureKind, _error, PlanRuntime, _handling);
}
