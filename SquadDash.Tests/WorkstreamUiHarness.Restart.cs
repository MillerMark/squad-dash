extern alias ProductionApp;

using System.IO;
using System.Reflection;
using System.Text.Json;
using P = ProductionApp::SquadDash;

namespace SquadDash.Tests;

internal sealed record ContextRestartProof(
    int ProcessId, string ProcessPath, string EntryAssembly, string ProfileRoot,
    string WorkspacePath, string AppDataPath, string StorePath, string ConfigPath,
    string SettingsPath, string TracePath, bool OrdinaryProviderBlocked,
    bool WindowClosed, int ExitCode, JsonElement State);

internal sealed partial class WorkstreamUiHarness {
    internal const string RestartInput = "RESTART_PROCESS_TWO_EXPLICIT_INPUT_8be7e461";

    // Called by the real SquadDash.App entry point, never by the test executable's Main.
    public static Task RunRestartInApplicationAsync(P.App app, string phase) =>
        new WorkstreamUiHarness("context-restart-" + phase, app).ContextApplicationRestart(phase);

    private async Task ContextApplicationRestart(string phase) {
        Check(ReferenceEquals(Assembly.GetEntryAssembly(), Production),
            "Restart proof must execute under the production application entry assembly");
        Check(Path.GetFileName(Environment.ProcessPath) == "SquadDash.App.exe",
            "Restart proof must execute in the actual SquadDash apphost");
        _window = _app.MainWindow;
        _window.ShowInTaskbar = false;
        await Ready();
        var window = (P.MainWindow)_window;
        var review = P.WorkstreamReviewSession.Current!;
        var manager = (P.TranscriptConversationManager)Read(_window, "_conversationManager")!;
        Check(review.HasLiveLease && review.Scenario == "ContextBoundary", "Live isolated Context profile");
        Check(window.Title.Contains("REVIEW PROFILE - ContextBoundary"), "Actual review window initialized");
        await Select("B");
        var target = window.CaptureViewedContextTarget()!;
        var config = manager.ConversationStore.GetSessionConfigDirectory(review.WorkspacePath, Id("B"));
        var settings = (string)Read(Read(_window, "_settingsStore")!, "_settingsPath")!;
        var store = manager.ConversationStore.GetWorkspaceStateDirectory(review.WorkspacePath);
        foreach (var path in new[] { review.WorkspacePath, P.SquadDashPaths.AppData, store, config,
                     settings, P.SquadDashTrace.CurrentLogPath })
            Check(Path.GetFullPath(path).StartsWith(review.StateRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase), "Application path is profile-owned: " + path);
        Check(P.SquadDashPaths.AppData == review.AppDataPath, "Production AppData uses exact review profile");

        var factoryCalled = false;
        await using (var ordinary = new P.SquadSdkProcess(() => {
            factoryCalled = true;
            throw new InvalidOperationException("Ordinary provider factory must never run.");
        })) {
            async Task Blocked(Func<Task> operation) {
                var blocked = false;
                try { await operation(); }
                catch (InvalidOperationException ex) when (ex.Message.Contains("real AI/provider execution is disabled")) {
                    blocked = true;
                }
                Check(blocked && !factoryCalled, "Ordinary provider is rejected before process creation");
            }
            await Blocked(async () => { await ordinary.PrepareSessionAsync(review.WorkspacePath); });
            await Blocked(() => ordinary.RunPromptAsync("must-not-send", review.WorkspacePath));
        }

        window.ContextCommands.ReportError = message => throw new InvalidOperationException(message);
        var baselinePath = Path.Combine(review.StateRoot, "restart-baseline.json");
        var requestsPath = Path.Combine(review.StateRoot, "context-requests.jsonl");
        if (phase == "seed") {
            Check(!File.Exists(baselinePath) && !File.Exists(requestsPath), "First app starts a new owned fixture");
            var before = window.ViewedContextState!;
            Check(before.Turns.Count == 125 && before.SessionId is null, "Real retained review history");
            Check(await window.ExecuteContextCommandAsync(target, P.ContextMutation.Freshen),
                "Production Freshen prepares a real controlled provider session and commits");
            await manager.WaitForPendingSavesAsync();
            var fresh = manager.ConversationStore.LoadWorkstream(review.WorkspacePath, Id("B"), markViewed: false);
            Check(fresh.SessionId?.StartsWith("context-review-", StringComparison.Ordinal) == true,
                "Session identity came from controlled provider");
            Check(JsonSerializer.Serialize(fresh.Turns) == JsonSerializer.Serialize(before.Turns),
                "Freshen retains every historical record");
            Check(RestartBoundaryOrdinal(fresh) == 124,
                "Real durable boundary anchors to the last retained completed turn");
            Check(await window.JumpToContextBoundaryAsync(target), "Real boundary is navigable before shutdown");
            File.WriteAllText(baselinePath, JsonSerializer.Serialize(fresh));
            Check(File.ReadAllLines(requestsPath).Length == 1, "Only Freshen preparation ran in first app");
        }
        else {
            var baseline = JsonSerializer.Deserialize<P.WorkspaceConversationState>(File.ReadAllText(baselinePath))!;
            var restored = window.ViewedContextState!;
            CheckRestartState(baseline, restored);
            CheckRestartTranscript(baseline, restored, 0, "Second app startup");
            Check(restored.CompletedCoordinatorTurnCount == 0,
                "Startup separators do not add completed turns to fresh context pressure");
            var clock = (DateTimeOffset)Read(_window, "_contextReviewClock")!;
            Check(window.ContextPressureMonitor.Evaluate(restored, clock) ==
                window.ContextPressureMonitor.Evaluate(baseline, clock),
                "Startup separators do not change pressure at the same clock");
            Check(File.ReadAllLines(requestsPath).Length == 1, "Startup did not silently replace the session");
            Check(await window.JumpToContextBoundaryAsync(target), "Restored boundary hydrates and navigates");
            Invoke(_window, "ShowWorkstreamReviewControls");
            ((P.WorkstreamReviewControls)Read(_window, "_reviewControls")!).ContextInput.Text = RestartInput;
            Check(await (Task<bool>)Invoke(_window, "RunContextReviewActionAsync", P.WorkstreamReviewAction.ContextSend)!,
                "Task 002 actual provider request seam completed");
            await manager.WaitForPendingSavesAsync();
            var requests = File.ReadAllLines(requestsPath).Select(line =>
                JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Check(requests.Select(request => request.GetProperty("type").GetString())
                .SequenceEqual(new[] { "prepare_session", "prepare_session", "prompt" }),
                "Exactly one original prepare, one resume and one actual outbound prompt; no fallback");
            Check(requests.All(request => request.GetProperty("sessionId").GetString() == baseline.SessionId),
                "Resume and actual request use the original persisted provider session");
            var outbound = requests.Last().GetProperty("prompt").GetString()!;
            Check(outbound.Contains(RestartInput, StringComparison.Ordinal), "Actual outbound includes explicit input");
            CheckRestartOutbound(outbound, restored);
            foreach (var turn in baseline.Turns)
                foreach (var text in new[] { turn.Prompt, turn.ResponseText })
                    Check(string.IsNullOrEmpty(text) || !outbound.Contains(text, StringComparison.Ordinal),
                        "No retained pre-boundary prompt or response leaked into actual outbound");
            var saved = manager.ConversationStore.LoadWorkstream(review.WorkspacePath, Id("B"), markViewed: false);
            CheckRestartState(baseline, saved);
            CheckRestartTranscript(baseline, saved, 1, "Resumed send");
            var completed = saved.Turns.Last(turn => !turn.IsSessionBoundary);
            Check(completed.Prompt == RestartInput && completed.CompletedAt is not null &&
                saved.CompletedCoordinatorTurnCount == 1, "Real request durably completed after restored boundary");
        }

        var sessionIds = JsonSerializer.Deserialize<string[]>(
            File.ReadAllText(Path.Combine(review.StateRoot, "provider-sessions.json")))!;
        var persisted = manager.ConversationStore.LoadWorkstream(review.WorkspacePath, Id("B"), markViewed: false);
        Check(sessionIds.SequenceEqual(new[] { persisted.SessionId }), "Provider retains exactly the original session");
        await manager.WaitForPendingSavesAsync();
        var closed = false;
        _window.Closed += (_, _) => closed = true;
        _app.Exit += (_, args) => {
            // Read after normal Closing/EmergencySave, not just the pre-shutdown in-memory snapshot.
            var final = manager.ConversationStore.LoadWorkstream(review.WorkspacePath, Id("B"), markViewed: false);
            var proof = new ContextRestartProof(Environment.ProcessId, Environment.ProcessPath!,
                Assembly.GetEntryAssembly()!.GetName().Name!, review.ProfileRoot, review.WorkspacePath,
                P.SquadDashPaths.AppData, store, config, settings, P.SquadDashTrace.CurrentLogPath,
                !factoryCalled, closed, args.ApplicationExitCode, JsonSerializer.SerializeToElement(final));
            File.WriteAllText(Path.Combine(review.StateRoot, $"restart-{phase}-result.json"),
                JsonSerializer.Serialize(proof));
        };
        P.SquadDashTrace.Write("Shutdown", $"RestartHarness {Environment.ProcessId}: closing");
        _window.Close();
    }

    internal static void CheckRestartState(P.WorkspaceConversationState expected, P.WorkspaceConversationState actual) {
        Check(actual.WorkstreamStableId == expected.WorkstreamStableId &&
            actual.SessionId == expected.SessionId &&
            actual.ProviderSessionIdentity == expected.ProviderSessionIdentity &&
            actual.CoordinatorSessionIdentity == expected.CoordinatorSessionIdentity &&
            actual.ContextBoundaryId == expected.ContextBoundaryId &&
            actual.ContextBoundaryOriginAt == expected.ContextBoundaryOriginAt &&
            actual.ClearedAt == expected.ClearedAt,
            "Exact workstream/session/boundary identity and origin survived application restart");
        Check(RestartBoundaryOrdinal(actual) == RestartBoundaryOrdinal(expected),
            "Durable boundary retains its ordinal among real transcript turns, not session separators");
        var expectedAnchor = expected.Turns[P.TranscriptConversationManager.FindContextBoundaryTurnIndex(expected)];
        var actualAnchor = actual.Turns[P.TranscriptConversationManager.FindContextBoundaryTurnIndex(actual)];
        CheckRestartRecord(expectedAnchor, actualAnchor, "Exact durable boundary anchor");
    }

    internal static int RestartBoundaryOrdinal(P.WorkspaceConversationState state) {
        var index = P.TranscriptConversationManager.FindContextBoundaryTurnIndex(state);
        Check(index >= 0 && index < state.Turns.Count, "Durable context boundary resolves to a retained record");
        Check(!state.Turns[index].IsSessionBoundary && state.Turns[index].CompletedAt is not null,
            "Durable context boundary anchors to a completed real turn, never a startup separator");
        return state.Turns.Take(index).Count(turn => !turn.IsSessionBoundary);
    }

    internal static void CheckRestartTranscript(
        P.WorkspaceConversationState expected, P.WorkspaceConversationState actual, int addedTurns, string phase) {
        CheckRestartSeparators(expected, phase + " baseline");
        CheckRestartSeparators(actual, phase);
        var retained = expected.Turns.Where(turn => !turn.IsSessionBoundary).ToArray();
        var restored = actual.Turns.Where(turn => !turn.IsSessionBoundary).ToArray();
        Check(restored.Length == retained.Length + addedTurns,
            $"{phase}: expected {retained.Length + addedTurns} real records, got {restored.Length}; " +
            $"session separators: baseline={expected.Turns.Count - retained.Length}, actual={actual.Turns.Count - restored.Length}");
        for (var i = 0; i < retained.Length; i++)
            CheckRestartRecord(retained[i], restored[i], $"{phase}: retained real record {i}");
    }

    private static void CheckRestartRecord(P.TranscriptTurnRecord expected, P.TranscriptTurnRecord actual, string label) {
        var before = JsonSerializer.SerializeToElement(expected);
        var after = JsonSerializer.SerializeToElement(actual);
        foreach (var field in before.EnumerateObject())
            Check(field.Value.GetRawText() == after.GetProperty(field.Name).GetRawText(),
                $"{label}: {field.Name} changed; expected {field.Value.GetRawText()}, actual {after.GetProperty(field.Name).GetRawText()}");
    }

    private static void CheckRestartSeparators(P.WorkspaceConversationState state, string phase) {
        foreach (var separator in state.Turns.Where(turn => turn.IsSessionBoundary)) {
            Check(separator.SessionBoundaryShutdownTime is { } shutdown && separator.StartedAt == shutdown &&
                separator.SessionBoundaryStartupTime is { } startup && startup >= shutdown &&
                separator.SessionBoundaryOfflineDuration is { } offline && offline >= TimeSpan.Zero &&
                !string.IsNullOrWhiteSpace(separator.SessionBoundaryAppVersion),
                $"{phase}: separator has ordinary application shutdown/startup metadata");
            // Match PrependSessionBoundary's complete record shape, not just its exclusion flag.
            var normal = new P.TranscriptTurnRecord(separator.StartedAt, null, "", "", "", false, []) {
                IsSessionBoundary = true,
                SessionBoundaryShutdownTime = separator.SessionBoundaryShutdownTime,
                SessionBoundaryOfflineDuration = separator.SessionBoundaryOfflineDuration,
                SessionBoundaryStartupTime = separator.SessionBoundaryStartupTime,
                SessionBoundaryAppVersion = separator.SessionBoundaryAppVersion
            };
            CheckRestartRecord(normal, separator, $"{phase}: normal session separator");
        }
    }

    internal static void CheckRestartOutbound(string outbound, P.WorkspaceConversationState state) {
        Check(!outbound.Contains("Source transcript context:", StringComparison.Ordinal) &&
            !outbound.Contains("Earlier transcript context:", StringComparison.Ordinal),
            "Fresh-context outbound contains neither retained history nor a fabricated separator source turn");
        foreach (var separator in state.Turns.Where(turn => turn.IsSessionBoundary))
            Check(!outbound.Contains(separator.StartedAt.ToString("u"), StringComparison.Ordinal) &&
                !outbound.Contains(separator.StartedAt.ToString("O"), StringComparison.Ordinal),
                "Session separator timestamps do not contribute outbound context");
    }
}
