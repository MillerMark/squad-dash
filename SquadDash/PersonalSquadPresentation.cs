namespace SquadDash;

internal static class PersonalSquadPresentation {
    public static bool IsAvailable(SquadRuntimeBinding? runtime) =>
        UnavailableReason(runtime) is null;

    public static string? UnavailableReason(SquadRuntimeBinding? runtime) {
        if (runtime is null || !runtime.IsCurrent())
            return SquadRuntimeBinding.StaleMessage;
        return runtime.Assessment.PersonalSquadEligible
            ? null
            : "Personal Squad is unsupported for the selected runtime. " + runtime.Assessment.Diagnostic;
    }

    public static SquadSdkEvent ForCurrentRuntime(SquadSdkEvent evt, SquadRuntimeBinding? runtime) {
        // Recheck after dispatcher queuing; a valid bridge result can become stale before display.
        var current = evt.ForCurrentRuntime();
        if (current?.Type == "personal_error")
            return current;

        var reason = UnavailableReason(runtime);
        if (reason is null && evt.RuntimeBinding is not null)
            return evt;

        return new SquadSdkEvent {
            Type = "personal_error",
            RequestId = evt.RequestId,
            Message = reason ?? SquadRuntimeBinding.StaleMessage
        };
    }
}
