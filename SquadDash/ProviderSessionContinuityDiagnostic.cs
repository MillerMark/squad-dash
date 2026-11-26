using System.Diagnostics;
using System.Text;

namespace SquadDash;

internal enum ProviderSessionContinuityStatus
{
    Passed,
    InitialTurnFailed,
    ResumeFailedRecoverySucceeded,
    ResumeFailedRecoveryFailed,
    ContinuityLostRecoverySucceeded,
    ContinuityLostRecoveryFailed,
}

internal sealed record ProviderSessionContinuityResult(
    ProviderSessionContinuityStatus Status,
    string ProfileLabel,
    string? InitialSessionId,
    string? ResumedSessionId,
    bool ResumeReported,
    string? SessionReuseKind,
    int? SessionResumeDurationMs,
    TimeSpan InitialTurnDuration,
    TimeSpan ResumeTurnDuration,
    bool ContinuityTokenRetained,
    bool RecoverySucceeded,
    string? ErrorMessage)
{
    internal bool Passed => Status == ProviderSessionContinuityStatus.Passed;
}

/// <summary>
/// Runs an isolated provider session through create, resume, and—when needed—a
/// fresh-session recovery probe. The caller supplies a dedicated bridge so the
/// diagnostic cannot change the user's active conversation.
/// </summary>
internal static class ProviderSessionContinuityDiagnostic
{
    internal static async Task<ProviderSessionContinuityResult> RunAsync(
        SquadSdkProcess bridge,
        string workingDirectory,
        string? configDirectory,
        string profileLabel)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        if (string.IsNullOrWhiteSpace(workingDirectory))
            throw new ArgumentException("Working directory cannot be empty.", nameof(workingDirectory));

        var token = $"SQUADDASH-CONTINUITY-{Guid.NewGuid():N}";
        ProbeTurn initial;
        try
        {
            initial = await RunTurnAsync(
                bridge,
                "This is a provider session continuity diagnostic. Remember the exact token below for the next turn. " +
                "Do not use tools. Reply with only READY.\n\n" + token,
                workingDirectory,
                sessionId: null,
                configDirectory).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SquadRuntimeChangedException)
        {
            return new ProviderSessionContinuityResult(
                ProviderSessionContinuityStatus.InitialTurnFailed,
                profileLabel,
                null,
                null,
                false,
                null,
                null,
                TimeSpan.Zero,
                TimeSpan.Zero,
                false,
                false,
                ex.Message);
        }

        if (string.IsNullOrWhiteSpace(initial.SessionId))
        {
            return new ProviderSessionContinuityResult(
                ProviderSessionContinuityStatus.InitialTurnFailed,
                profileLabel,
                null,
                null,
                false,
                initial.SessionReuseKind,
                initial.SessionResumeDurationMs,
                initial.Duration,
                TimeSpan.Zero,
                false,
                false,
                "The provider completed the initial turn without returning a session identity.");
        }

        ProbeTurn? resumed = null;
        string? resumeError = null;
        try
        {
            resumed = await RunTurnAsync(
                bridge,
                "Without using tools, reply with only the exact continuity token I asked you to remember in the previous turn.",
                workingDirectory,
                initial.SessionId,
                configDirectory).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SquadRuntimeChangedException)
        {
            resumeError = ex.Message;
        }

        var resumeReported = resumed?.SessionResumed == true && !resumed.SawSessionReset;
        var tokenRetained = resumeReported && ContainsContinuityToken(resumed?.ResponseText, token);
        if (tokenRetained)
        {
            return new ProviderSessionContinuityResult(
                ProviderSessionContinuityStatus.Passed,
                profileLabel,
                initial.SessionId,
                resumed?.SessionId,
                true,
                resumed?.SessionReuseKind,
                resumed?.SessionResumeDurationMs,
                initial.Duration,
                resumed?.Duration ?? TimeSpan.Zero,
                true,
                false,
                null);
        }

        var hardResumeFailure = resumed is null || resumed.SawSessionReset || !resumeReported;
        var recovery = await TryRecoveryAsync(
            bridge,
            workingDirectory,
            configDirectory,
            token).ConfigureAwait(false);
        var recoverySucceeded = recovery.Turn is not null &&
                                ContainsContinuityToken(recovery.Turn.ResponseText, token);
        var status = hardResumeFailure
            ? recoverySucceeded
                ? ProviderSessionContinuityStatus.ResumeFailedRecoverySucceeded
                : ProviderSessionContinuityStatus.ResumeFailedRecoveryFailed
            : recoverySucceeded
                ? ProviderSessionContinuityStatus.ContinuityLostRecoverySucceeded
                : ProviderSessionContinuityStatus.ContinuityLostRecoveryFailed;

        return new ProviderSessionContinuityResult(
            status,
            profileLabel,
            initial.SessionId,
            resumed?.SessionId,
            resumeReported,
            resumed?.SessionReuseKind,
            resumed?.SessionResumeDurationMs,
            initial.Duration,
            resumed?.Duration ?? TimeSpan.Zero,
            false,
            recoverySucceeded,
            resumeError ?? recovery.ErrorMessage ?? resumed?.SessionResumeFailureMessage);
    }

    internal static bool ContainsContinuityToken(string? response, string token) =>
        !string.IsNullOrWhiteSpace(response) &&
        !string.IsNullOrWhiteSpace(token) &&
        response.Contains(token, StringComparison.Ordinal);

    private static async Task<(ProbeTurn? Turn, string? ErrorMessage)> TryRecoveryAsync(
        SquadSdkProcess bridge,
        string workingDirectory,
        string? configDirectory,
        string token)
    {
        try
        {
            var turn = await RunTurnAsync(
                bridge,
                "The prior provider session could not supply its earlier context. This is the explicit recovery context. " +
                "Do not use tools. Reply with only the token below.\n\n" + token,
                workingDirectory,
                sessionId: null,
                configDirectory).ConfigureAwait(false);
            return (turn, null);
        }
        catch (Exception ex) when (ex is not SquadRuntimeChangedException)
        {
            return (null, ex.Message);
        }
    }

    private static async Task<ProbeTurn> RunTurnAsync(
        SquadSdkProcess bridge,
        string prompt,
        string workingDirectory,
        string? sessionId,
        string? configDirectory)
    {
        var gate = new object();
        var response = new StringBuilder();
        string? observedSessionId = null;
        string? reuseKind = null;
        string? resumeFailureMessage = null;
        int? resumeDurationMs = null;
        bool? sessionResumed = null;
        var sawSessionReset = false;

        void Observe(object? _, SquadSdkEvent evt)
        {
            lock (gate)
            {
                if (string.Equals(evt.Type, "session_ready", StringComparison.Ordinal))
                {
                    observedSessionId = evt.SessionId;
                    sessionResumed = evt.SessionResumed;
                    reuseKind = evt.SessionReuseKind;
                    resumeDurationMs = evt.SessionResumeDurationMs;
                    resumeFailureMessage = evt.SessionResumeFailureMessage;
                }
                else if (string.Equals(evt.Type, "session_reset", StringComparison.Ordinal))
                {
                    sawSessionReset = true;
                }
                else if (string.Equals(evt.Type, "response_delta", StringComparison.Ordinal) && evt.Chunk is { Length: > 0 })
                {
                    response.Append(evt.Chunk);
                }
            }
        }

        bridge.EventReceived += Observe;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await bridge.RunPromptAsync(prompt, workingDirectory, sessionId, configDirectory).ConfigureAwait(false);
        }
        finally
        {
            stopwatch.Stop();
            bridge.EventReceived -= Observe;
        }

        lock (gate)
        {
            return new ProbeTurn(
                observedSessionId,
                sessionResumed,
                reuseKind,
                resumeDurationMs,
                resumeFailureMessage,
                sawSessionReset,
                response.ToString(),
                stopwatch.Elapsed);
        }
    }

    private sealed record ProbeTurn(
        string? SessionId,
        bool? SessionResumed,
        string? SessionReuseKind,
        int? SessionResumeDurationMs,
        string? SessionResumeFailureMessage,
        bool SawSessionReset,
        string ResponseText,
        TimeSpan Duration);
}

internal static class ProviderSessionContinuityPresentation
{
    internal static string Build(ProviderSessionContinuityResult result)
    {
        var outcome = result.Status switch
        {
            ProviderSessionContinuityStatus.Passed => "PASS — the resumed session retained the prior-turn token.",
            ProviderSessionContinuityStatus.InitialTurnFailed => "FAIL — the provider could not complete the initial session turn.",
            ProviderSessionContinuityStatus.ResumeFailedRecoverySucceeded =>
                "RECOVERED — exact session resumption failed, but a fresh session accepted explicit recovery context.",
            ProviderSessionContinuityStatus.ResumeFailedRecoveryFailed =>
                "FAIL — exact session resumption and the fresh-session recovery probe both failed.",
            ProviderSessionContinuityStatus.ContinuityLostRecoverySucceeded =>
                "RECOVERED — the provider reported a resume but lost the prior-turn token; a fresh session accepted explicit recovery context.",
            _ => "FAIL — the resumed session lost prior-turn context and the recovery probe also failed."
        };

        var builder = new StringBuilder()
            .AppendLine(outcome)
            .AppendLine()
            .AppendLine($"Profile: {result.ProfileLabel}")
            .AppendLine($"Initial session: {FormatSessionId(result.InitialSessionId)}")
            .AppendLine($"Resumed session: {FormatSessionId(result.ResumedSessionId)}")
            .AppendLine($"Resume reported: {(result.ResumeReported ? "yes" : "no")}")
            .AppendLine($"Reuse path: {result.SessionReuseKind ?? "not reported"}")
            .AppendLine($"Continuity token retained: {(result.ContinuityTokenRetained ? "yes" : "no")}")
            .AppendLine($"Fresh-session recovery: {(result.RecoverySucceeded ? "passed" : "not needed or failed")}")
            .AppendLine($"Initial turn duration: {result.InitialTurnDuration.TotalSeconds:0.0}s")
            .AppendLine($"Resume turn duration: {result.ResumeTurnDuration.TotalSeconds:0.0}s");

        if (result.SessionResumeDurationMs is { } durationMs)
            builder.AppendLine($"Provider resume duration: {durationMs}ms");
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            builder.AppendLine($"Provider/recovery message: {result.ErrorMessage}");

        builder.AppendLine()
            .Append("A recovered result means progress can continue with explicitly supplied context; it does not count as successful session continuity.");
        return builder.ToString();
    }

    private static string FormatSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return "not reported";
        return sessionId.Length <= 16 ? sessionId : sessionId[..16] + "…";
    }
}
