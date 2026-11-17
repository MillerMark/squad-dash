extern alias ProductionApp;

using System.Diagnostics;
using System.Text.Json;
using P = ProductionApp::SquadDash;

namespace SquadDash.Tests;

internal sealed partial class WorkstreamReviewSessionTests {
    [Test]
    public async Task ContextProvider_UsesRealRequestsAndPersistsSessionsAcrossApplicationRestart() {
        var root = NewRoot();
        _ownedProfiles.Add((root, "ContextBoundary"));
        var stateRoot = Path.Combine(root, "state");
        var executable = Path.Combine(TestContext.CurrentContext.TestDirectory, "SquadDash.App.exe");
        Assert.That(File.Exists(executable), Is.True, "Build the production ProjectReference before running this test.");

        async Task<ContextRestartProof> Launch(string phase) {
            var start = new ProcessStartInfo(executable) {
                WorkingDirectory = _repo, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            // The fixture's logging profile must not leak into either real application.
            foreach (var name in EnvironmentNames) start.Environment.Remove(name);
            start.Environment.Remove("SQUADDASH_UI_TEST_SCENARIO");
            start.Environment["SQUADDASH_RESTART_TEST_PHASE"] = phase;
            foreach (var argument in new[] { "--app-root", _repo, "--workstream-review-profile", root,
                         "--workstream-review-scenario", "ContextBoundary" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var pid = process.Id;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                await process.WaitForExitAsync(timeout.Token);
                var errorPath = Path.Combine(stateRoot, "restart-test-error.txt");
                var diagnostics = await output + "\n" + await error +
                    (File.Exists(errorPath) ? "\n" + File.ReadAllText(errorPath) : "");
                Assert.That(process.ExitCode, Is.Zero, $"App {pid}, phase {phase}:\n{diagnostics}");
                var resultPath = Path.Combine(stateRoot, $"restart-{phase}-result.json");
                Assert.That(File.Exists(resultPath), Is.True,
                    $"App {pid} exited without completing the restart harness.\n{diagnostics}");
                var proof = JsonSerializer.Deserialize<ContextRestartProof>(File.ReadAllText(resultPath))!;
                Assert.Multiple(() => {
                    Assert.That(proof.ProcessId, Is.EqualTo(pid));
                    Assert.That(proof.ProcessId, Is.Not.EqualTo(Environment.ProcessId));
                    Assert.That(proof.ProcessPath, Is.EqualTo(executable).IgnoreCase);
                    Assert.That(proof.EntryAssembly, Is.EqualTo("SquadDash.App"));
                    Assert.That(proof.ProfileRoot, Is.EqualTo(root).IgnoreCase);
                    Assert.That(proof.OrdinaryProviderBlocked, Is.True);
                    Assert.That(proof.WindowClosed, Is.True, "Normal application Close must precede Exit.");
                    Assert.That(proof.ExitCode, Is.Zero);
                });
                var trace = File.ReadAllText(proof.TracePath);
                var shutdownStart = trace.IndexOf($"RestartHarness {pid}: closing", StringComparison.Ordinal);
                Assert.That(shutdownStart, Is.GreaterThanOrEqualTo(0), "PID-specific clean shutdown evidence required.");
                var shutdown = trace[shutdownStart..];
                Assert.Multiple(() => {
                    Assert.That(shutdown, Does.Contain("MainWindow_Closing: complete "));
                    Assert.That(shutdown, Does.Contain("MainWindow_Closed: WhenAll complete "));
                    Assert.That(shutdown, Does.Contain("MainWindow_Closed: complete "));
                    Assert.That(shutdown, Does.Contain("requesting explicit application shutdown after cleanup."));
                    Assert.That(shutdown, Does.Not.Contain("callback failed:").And.Not.Contain("[Unhandled]"));
                    Assert.That(shutdown, Does.Not.Contain("status=Faulted").And.Not.Contain("status=Canceled"));
                });
                TestContext.Out.WriteLine($"Actual SquadDash app PID {pid}, {phase}: clean exit; profile {root}");
                return proof;
            }
            catch (OperationCanceledException) {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                Assert.Fail($"Actual app {pid}, phase {phase} timed out (not a clean restart).\n{await output}\n{await error}");
                throw;
            }
            finally {
                if (!process.HasExited) {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
        }

        Assert.That(Directory.Exists(root), Is.False, "Only first app may create/seed this unique profile.");
        var first = await Launch("seed");
        var manifest = File.ReadAllText(Path.Combine(root, "review-owner.json"));
        var baseline = File.ReadAllText(Path.Combine(stateRoot, "restart-baseline.json"));
        var second = await Launch("resume"); // First app has exited; identical profile, deliberately no Reset.
        var before = first.State.Deserialize<P.WorkspaceConversationState>()!;
        var after = second.State.Deserialize<P.WorkspaceConversationState>()!;
        var expected = JsonSerializer.Deserialize<P.WorkspaceConversationState>(baseline)!;
        WorkstreamUiHarness.CheckRestartState(expected, before);
        WorkstreamUiHarness.CheckRestartState(before, after);
        WorkstreamUiHarness.CheckRestartTranscript(expected, before, 0, "First clean shutdown");
        WorkstreamUiHarness.CheckRestartTranscript(before, after, 1, "Second clean shutdown");
        var completed = after.Turns.Last(turn => !turn.IsSessionBoundary);
        Assert.Multiple(() => {
            Assert.That(second.ProcessId, Is.Not.EqualTo(first.ProcessId), "Two distinct actual application PIDs.");
            Assert.That(File.ReadAllText(Path.Combine(root, "review-owner.json")), Is.EqualTo(manifest));
            Assert.That(File.ReadAllText(Path.Combine(stateRoot, "restart-baseline.json")), Is.EqualTo(baseline));
            Assert.That(second.WorkspacePath, Is.EqualTo(first.WorkspacePath));
            Assert.That(second.AppDataPath, Is.EqualTo(first.AppDataPath));
            Assert.That(second.StorePath, Is.EqualTo(first.StorePath));
            Assert.That(second.ConfigPath, Is.EqualTo(first.ConfigPath));
            Assert.That(second.SettingsPath, Is.EqualTo(first.SettingsPath));
            Assert.That(before.SessionId, Is.EqualTo(expected.SessionId).And.StartWith("context-review-"));
            Assert.That(after.SessionId, Is.EqualTo(before.SessionId), "No fallback/new provider session.");
            Assert.That(after.ProviderSessionIdentity, Is.EqualTo(before.ProviderSessionIdentity));
            Assert.That(after.CoordinatorSessionIdentity, Is.EqualTo(before.CoordinatorSessionIdentity));
            Assert.That(after.ContextBoundaryId, Is.EqualTo(before.ContextBoundaryId));
            Assert.That(after.ContextBoundaryOriginAt, Is.EqualTo(before.ContextBoundaryOriginAt));
            Assert.That(WorkstreamUiHarness.RestartBoundaryOrdinal(before), Is.EqualTo(124));
            Assert.That(WorkstreamUiHarness.RestartBoundaryOrdinal(after), Is.EqualTo(124));
            Assert.That(before.CompletedCoordinatorTurnCount, Is.Zero, "First shutdown adds no context pressure.");
            Assert.That(completed.Prompt, Is.EqualTo(WorkstreamUiHarness.RestartInput));
            Assert.That(completed.CompletedAt, Is.Not.Null);
            Assert.That(after.CompletedCoordinatorTurnCount, Is.EqualTo(1));
        });
        var requests = File.ReadAllLines(Path.Combine(stateRoot, "context-requests.jsonl"))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.That(requests.Select(request => request.GetProperty("type").GetString()),
            Is.EqualTo(new[] { "prepare_session", "prepare_session", "prompt" }));
        Assert.That(requests.Select(request => request.GetProperty("sessionId").GetString()),
            Is.All.EqualTo(before.SessionId));
        Assert.That(JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(stateRoot, "provider-sessions.json"))),
            Is.EqualTo(new[] { before.SessionId }));
        var outbound = requests.Last().GetProperty("prompt").GetString()!;
        Assert.That(outbound, Does.Contain(WorkstreamUiHarness.RestartInput));
        WorkstreamUiHarness.CheckRestartOutbound(outbound, after);
        foreach (var turn in before.Turns)
            foreach (var text in new[] { turn.Prompt, turn.ResponseText }.Where(text => !string.IsNullOrEmpty(text)))
                Assert.That(outbound, Does.Not.Contain(text), "Actual provider request excludes pre-boundary history.");
    }

    [Test]
    public async Task ContextProvider_UsesRealRequestsAndPersistsSessionsAcrossProviderReopen() {
        var session = Open("ContextBoundary");
        var id = WorkstreamReviewSession.WorkstreamId("B");
        var before = Load(session, id);
        string prepared;
        await using (var bridge = SquadSdkProcess.CreateContextReviewProvider(session)) {
            prepared = await bridge.PrepareSessionAsync(session.WorkspacePath);
            Assert.That(prepared, Does.StartWith("context-review-"));
            var next = TranscriptConversationManager.BuildFreshContextState(before, prepared, DateTimeOffset.UtcNow);
            session.Store.Save(session.WorkspacePath, next);
            await bridge.RunPromptAsync("EXPLICIT_CONTEXT_REVIEW", session.WorkspacePath, prepared);
        }
        session = Reopen(session);
        await using var restored = SquadSdkProcess.CreateContextReviewProvider(session);
        var saved = Load(session, id);
        Assert.That(saved.SessionId, Is.EqualTo(prepared));
        Assert.That(saved.Turns, Has.Count.EqualTo(before.Turns.Count));
        Assert.That(TranscriptConversationManager.FindContextBoundaryTurnIndex(saved), Is.EqualTo(before.Turns.Count - 1));
        Assert.That(await restored.PrepareSessionAsync(session.WorkspacePath, saved.SessionId), Is.EqualTo(prepared));
        using var request = JsonDocument.Parse(File.ReadLines(Path.Combine(session.StateRoot, "context-requests.jsonl")).Last());
        Assert.That(request.RootElement.GetProperty("sessionId").GetString(), Is.EqualTo(prepared));
    }

    [Test]
    public async Task ContextProvider_FailureIsVisibleAndPreservesDurableState() {
        var session = Open("ContextRestartFailure");
        var before = Snapshot(session.StorePath);
        await using var bridge = SquadSdkProcess.CreateContextReviewProvider(session);
        File.WriteAllText(Path.Combine(session.StateRoot, "provider-failure"), "one-shot");
        var failure = Assert.ThrowsAsync<InvalidOperationException>(
            async () => await bridge.PrepareSessionAsync(session.WorkspacePath));
        Assert.That(failure!.Message, Does.Contain("Controlled provider replacement failure"));
        Assert.That(Snapshot(session.StorePath), Is.EqualTo(before));
        Assert.That(await bridge.PrepareSessionAsync(session.WorkspacePath), Does.StartWith("context-review-"));
    }

    [Test]
    public async Task ContextProvider_OnlyOwnedLiveContextInstanceCanPassBarrier() {
        var session = Open("ContextMenus");
        await using var controlled = SquadSdkProcess.CreateContextReviewProvider(session);
        await using var ordinary = new SquadSdkProcess(() => throw new AssertionException("Must not start arbitrary process."));
        Assert.ThrowsAsync<InvalidOperationException>(async () => await ordinary.PrepareSessionAsync(session.WorkspacePath));
        Assert.ThrowsAsync<InvalidOperationException>(async () => await controlled.PrepareSessionAsync(_repo));
        session.Dispose();
        Assert.ThrowsAsync<InvalidOperationException>(async () => await controlled.PrepareSessionAsync(session.WorkspacePath));
        WorkstreamReviewSession.ResetProcessForTests();
        var other = Open("Panes");
        Assert.Throws<InvalidOperationException>(() => SquadSdkProcess.CreateContextReviewProvider(other));
    }
}
