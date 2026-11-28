extern alias ProductionApp;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using App = ProductionApp::SquadDash;

namespace SquadDash.Tests;

// Preservation fixtures exercise passive opening without authorized runnable work or a
// restored loop execution envelope. Previously authorized execution (including preflight)
// and documentation invalidation reacting to later external edits are explicit exceptions;
// explicit recovery/acceptance actions are not passive opening.
[TestFixture, NonParallelizable]
internal sealed class WorkspaceOpeningOrchestrationTests
{
    [TestCase("local", false)]
    [TestCase("local", true)]
    [TestCase("linked", false)]
    [TestCase("linked", true)]
    [TestCase("external", false)]
    [TestCase("external", true)]
    public async Task OpenAndReopen_DrainedProductionCallbacks_PreserveAllResolvedTrees(
        string topology, bool existingInbox)
    {
        using var workspace = new TestWorkspace();
        var project = workspace.GetPath("project");
        var external = workspace.GetPath("profile");
        var linked = workspace.GetPath("linked", ".squad");
        var team = topology switch
        {
            "linked" => linked,
            "external" => Path.Combine(external, "squad", "projects", "opening"),
            _ => Path.Combine(project, ".squad")
        };
        Directory.CreateDirectory(Path.Combine(project, ".squad"));
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        Directory.CreateDirectory(team);
        File.WriteAllText(Path.Combine(project, ".git", "HEAD"), "ref: refs/heads/main\n");
        var config = topology switch
        {
            "linked" => JsonSerializer.Serialize(new { version = 1, teamRoot = "..\\linked\\.squad" }),
            "external" => """{"version":1,"teamRoot":".","stateLocation":"external","projectKey":"opening"}""",
            _ => """{"version":1,"stateBackend":"local"}"""
        };
        File.WriteAllText(Path.Combine(project, ".squad", "config.json"), config);
        File.WriteAllText(Path.Combine(team, "team.md"), "# Existing team\n");
        var plans = new App.PlanStore(team);
        var waiting = plans.Save(MakePlan("WAITING", App.PlanLifecycleStatus.WaitingForCleanWorktree));
        var interrupted = plans.Save(MakePlan("INTERRUPTED", App.PlanLifecycleStatus.Interrupted));
        var message = RecoveryMessage(interrupted, DateTimeOffset.UtcNow, "old-head");
        var inbox = new App.InboxStore(team);
        if (existingInbox) WriteNoncanonicalMessage(team, message);
        var roots = new Dictionary<string, string>
        {
            ["project"] = project, ["linked"] = linked, ["external"] = external
        };
        var absent = new[] { Path.Combine(team, "inbox", "archive"), Path.Combine(team, "casting"),
            Path.Combine(project, ".squad", "inbox") };
        var before = CompatibilityTreeSnapshot.Capture(roots, absent);
        var previousAppData = Environment.GetEnvironmentVariable("APPDATA");
        Environment.SetEnvironmentVariable("APPDATA", external);
        try
        {
            for (var reopen = 0; reopen < 2; reopen++)
            {
                var scheduled = new ControlledCallbacks();
                var dispatches = 0;
                var readyPresentations = 0;
                var windows = new List<App.InboxMessage>();
                var refreshedMessages = new List<App.InboxMessage>();
                var surfaceRefreshes = 0;
                var panelRefreshes = 0;
                var candidate = new App.ResolvedCliCandidate(
                    App.CliSelectionMode.Auto, App.CliInstallSource.Custom, App.CliRuntimeType.NativeExecutable,
                    Path.Combine(project, "never-execute.exe"), null, "2.0.0", true,
                    App.CliCapabilityStatus.Unknown, null, new App.CliUpdateInstruction(null, false, null, null));
                var opening = new App.SquadWorkspaceOpeningService().Open(project, candidate);
                Assert.That(opening.InstallationState.SquadFolderPath, Is.EqualTo(team));
                var state = await App.SquadWorkspaceOpeningService.RestoreHostStateAsync(team,
                    new App.PlanApprovalRuntime(new App.DurableApprovalRequestManager(inbox),
                        new App.ApprovalActionCoordinator(), (_, _, _) =>
                            throw new AssertionException("Opening must not write approval evidence.")));
                Assert.That(state.Plans.Select(plan => plan.PlanId), Does.Contain(waiting.PlanId));
                Assert.That(state.Plans.Where(App.QueuedPlanRuntimeCommand.ShouldRestoreAutomaticResume), Is.Empty,
                    "Passive preservation requires no previously authorized plan eligible for automatic resume.");

                using var watchers = new App.WorkspaceFileWatcherCoordinator(
                    (action, _) => scheduled.Post(action),
                    (_, error, _) => throw new AssertionException(error.ToString()),
                    () => _ = inbox.LoadAll(), _ => { }, (_, _) => { }, () => { }, () => { },
                    _ => { }, _ => { }, () => { }, () => { });
                watchers.ConfigureInboxWatcher(Path.Combine(team, "inbox"));
                Assert.That(Directory.Exists(Path.Combine(team, "inbox")), Is.EqualTo(existingInbox));

                // The same readiness decision used by the DispatcherTimer: a clean
                // restored plan presents Resume without reaching durable execution.
                scheduled.Post(() => App.PlanRecoveryReadinessPolicy.Restored.HandleReadyAsync(
                    true, automatic =>
                    {
                        Assert.That(automatic, Is.False);
                        readyPresentations++;
                    }, () =>
                    {
                        dispatches++;
                        plans.Save(waiting with { LifecycleStatus = App.PlanLifecycleStatus.Executing });
                        return Task.CompletedTask;
                    }));
                scheduled.Post(() => RestoreRealWindows(
                    inbox, [message.Id, "missing-message"], windows, plans));

                var cache = new App.PlanRecoveryGitPresentationCache();
                foreach (var head in new[] { "initial-head", "changed-head" })
                {
                    scheduled.Post(() =>
                    {
                        var version = cache.BeginRefresh(project, refreshSurfaces: true);
                        App.WorkspaceOpeningPresentation.ApplyRecoverySnapshot(
                            cache, version, Snapshot(project, head), plans, (plan, mode) =>
                            {
                                surfaceRefreshes++;
                                var id = App.DecomposePlanInbox.BuildRecoveryMessageId(
                                    App.PendingDecomposePlanAdapter.FromPlan(plan), "TASK");
                                App.WorkspaceOpeningPresentation.RefreshRecoveryMessage(inbox, id,
                                    existing => RecoveryMessage(plan, existing.Timestamp, cache.Current!.Head!),
                                    refreshedMessages.Add, mode);
                            }, () => panelRefreshes++);
                        Assert.That(CompatibilityTreeSnapshot.Capture(roots, absent), Is.EqualTo(before),
                            $"The {head} activation refresh must not rewrite recovery-message bytes.");
                    });
                }
                await scheduled.DrainAsync();
                Assert.Multiple(() =>
                {
                    Assert.That(readyPresentations, Is.EqualTo(1));
                    Assert.That(dispatches, Is.Zero);
                    Assert.That(surfaceRefreshes, Is.EqualTo(2));
                    Assert.That(panelRefreshes, Is.EqualTo(2));
                    Assert.That(windows.Count, Is.EqualTo(existingInbox ? 1 : 0));
                    Assert.That(windows.All(item => !item.Read), Is.True);
                    Assert.That(refreshedMessages.Count, Is.EqualTo(existingInbox ? 2 : 0));
                    Assert.That(plans.Load(waiting.PlanId)!.LifecycleStatus,
                        Is.EqualTo(App.PlanLifecycleStatus.WaitingForCleanWorktree));
                    Assert.That(CompatibilityTreeSnapshot.Capture(roots, absent), Is.EqualTo(before));
                });
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPDATA", previousAppData);
        }
    }

    [Test]
    public async Task RestoredReadiness_StaleGitIndex_TimerDrained_PreservesRepositoryBytes()
    {
        using var workspace = new TestWorkspace();
        var query = new App.PlanRecoveryGitQuery(timeout: TimeSpan.FromSeconds(10));
        try
        {
            await query.RunRequiredAsync(workspace.RootPath, "init --quiet");
            await query.RunRequiredAsync(workspace.RootPath, "config core.autocrlf false");
            await query.RunRequiredAsync(workspace.RootPath, "config core.fsmonitor false");
            await query.RunRequiredAsync(workspace.RootPath, "config core.untrackedCache false");
            var tracked = workspace.GetPath("tracked.txt");
            File.WriteAllText(tracked, "unchanged tracked content\n");
            await query.RunRequiredAsync(workspace.RootPath, "add -- tracked.txt");
            await query.RunRequiredAsync(workspace.RootPath,
                "-c user.name=Test -c user.email=test@example.invalid -c commit.gpgSign=false -c core.hooksPath=NUL commit --quiet -m baseline");
            File.SetLastWriteTimeUtc(tracked, DateTime.UtcNow.AddHours(-2));
            var roots = new Dictionary<string, string> { ["project"] = workspace.RootPath };
            var before = CompatibilityTreeSnapshot.Capture(roots);
            var index = workspace.GetPath(".git", "index");
            var indexBytes = File.ReadAllBytes(index);
            var callbacks = new ControlledCallbacks();
            var dispatches = 0;
            var presentations = 0;
            for (var tick = 0; tick < 2; tick++)
                callbacks.Post(async () =>
                {
                    var dirty = await App.WorkspaceOpeningPresentation.ReadPreflightDirtyPathsAsync(
                        query, workspace.RootPath, []);
                    Assert.That(dirty, Is.Empty);
                    await App.PlanRecoveryReadinessPolicy.Restored.HandleReadyAsync(
                        dirty.Count == 0, _ => presentations++,
                        () => { dispatches++; return Task.CompletedTask; });
                });
            await callbacks.DrainAsync();
            Assert.Multiple(() =>
            {
                Assert.That(presentations, Is.EqualTo(2));
                Assert.That(dispatches, Is.Zero);
                Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
            });

            await AssertOrdinaryStatusRefreshesIndexAsync(workspace.RootPath, indexBytes);
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(workspace.RootPath, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [Test]
    public async Task RestoredInterruptedPrompt_StaleGitIndex_EnrichmentDrained_PreservesAllResolvedTrees()
    {
        using var workspace = new TestWorkspace();
        var project = workspace.GetPath("project");
        var external = workspace.GetPath("profile");
        var team = Path.Combine(external, "squad", "projects", "opening");
        Directory.CreateDirectory(Path.Combine(project, ".squad"));
        Directory.CreateDirectory(team);
        File.WriteAllText(Path.Combine(project, ".squad", "config.json"),
            """{"version":1,"teamRoot":".","stateLocation":"external","projectKey":"opening"}""");
        File.WriteAllText(Path.Combine(team, "team.md"), "# Existing team\n");
        var query = new App.PlanRecoveryGitQuery(timeout: TimeSpan.FromSeconds(10));
        var previousAppData = Environment.GetEnvironmentVariable("APPDATA");
        Environment.SetEnvironmentVariable("APPDATA", external);
        try
        {
            await query.RunRequiredAsync(project, "init --quiet");
            await query.RunRequiredAsync(project, "config core.autocrlf false");
            await query.RunRequiredAsync(project, "config core.fsmonitor false");
            await query.RunRequiredAsync(project, "config core.untrackedCache false");
            var tracked = Path.Combine(project, "tracked.txt");
            File.WriteAllText(tracked, "unchanged tracked content\n");
            File.WriteAllText(Path.Combine(project, "changed.txt"), "original content\n");
            await query.RunRequiredAsync(project, "add -- .");
            await query.RunRequiredAsync(project,
                "-c user.name=Test -c user.email=test@example.invalid -c commit.gpgSign=false -c core.hooksPath=NUL commit --quiet -m baseline");
            File.SetLastWriteTimeUtc(tracked, DateTime.UtcNow.AddHours(-2));
            File.WriteAllText(Path.Combine(project, "changed.txt"), "pending modified content\n");
            File.WriteAllText(Path.Combine(project, "untracked.txt"), "pending new content\n");

            var interruptedAt = DateTimeOffset.UtcNow;
            var recovery = new App.InterruptedPromptRecoveryState(
                App.InterruptedPromptRecoveryState.CurrentSchemaVersion, "current-recovery", interruptedAt,
                App.InterruptedPromptExecutionKind.Coordinator, "Finish the change", "Finish the change",
                [], null, null, null, "session-1", [], "Squad", null, 2,
                "Timed out waiting for Squad to finish responding after 600 seconds without bridge activity.",
                600, OriginalTurnStartedAt: interruptedAt.AddMinutes(-10));
            var conversation = new App.WorkspaceConversationState("session-1", interruptedAt, null, [],
                [new App.TranscriptTurnRecord(interruptedAt.AddMinutes(-10), interruptedAt,
                    recovery.Prompt, string.Empty,
                    "[error] The prompt stopped before Squad returned a complete answer.", false, [])]);
            // Recovery checkpoints are host state, outside both workspace-owned roots.
            var store = new App.InterruptedPromptRecoveryStore(workspace.GetPath("host-state"));
            store.Save(recovery);
            var roots = new Dictionary<string, string> { ["project"] = project, ["external"] = external };
            var absent = new[] { Path.Combine(project, ".git", "index.lock"), Path.Combine(team, "inbox") };
            var before = CompatibilityTreeSnapshot.Capture(roots, absent);
            var indexBytes = File.ReadAllBytes(Path.Combine(project, ".git", "index"));
            var candidate = new App.ResolvedCliCandidate(
                App.CliSelectionMode.Auto, App.CliInstallSource.Custom, App.CliRuntimeType.NativeExecutable,
                Path.Combine(project, "never-execute.exe"), null, "2.0.0", true,
                App.CliCapabilityStatus.Unknown, null, new App.CliUpdateInstruction(null, false, null, null));
            for (var reopen = 0; reopen < 2; reopen++)
            {
                var opening = new App.SquadWorkspaceOpeningService().Open(project, candidate);
                Assert.That(opening.InstallationState.SquadFolderPath, Is.EqualTo(team));
                var restored = store.Load();
                Assert.That(restored, Is.Not.Null);
                Assert.That(App.InterruptedPromptRecoveryPresentation.IsStillLatestUnresolved(restored!, conversation),
                    Is.True);
                var callbacks = new ControlledCallbacks();
                App.InterruptedPromptRecoveryState? presented = null;
                callbacks.Post(async () =>
                {
                    var enriched = await App.WorkspaceOpeningPresentation.EnrichInterruptedPromptRecoveryAsync(
                        query, project, restored!);
                    store.Save(enriched);
                    presented = enriched;
                });
                Assert.That(presented, Is.Null);
                await callbacks.DrainAsync();
                Assert.Multiple(() =>
                {
                    Assert.That(presented, Is.EqualTo(restored! with { PendingChangedFileCount = 2 }));
                    Assert.That(store.Load()!.PendingChangedFileCount, Is.EqualTo(2));
                    Assert.That(CompatibilityTreeSnapshot.Capture(roots, absent), Is.EqualTo(before));
                });
            }

            await AssertOrdinaryStatusRefreshesIndexAsync(project, indexBytes);
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPDATA", previousAppData);
            foreach (var file in Directory.EnumerateFiles(workspace.RootPath, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [Test]
    public async Task RestoredWaitingPlan_AlreadyClean_TimerDrained_NoWritesOrDispatchUntilExplicitResume()
    {
        using var workspace = new TestWorkspace();
        var team = workspace.GetPath(".squad");
        var store = new App.PlanStore(team);
        var plan = store.Save(MakePlan("WAITING", App.PlanLifecycleStatus.WaitingForCleanWorktree));
        var roots = new Dictionary<string, string> { ["project"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var callbacks = new ControlledCallbacks();
        var dispatches = 0;
        var presentations = 0;
        Task Resume()
        {
            dispatches++;
            store.Save(plan with { LifecycleStatus = App.PlanLifecycleStatus.Executing });
            return Task.CompletedTask;
        }
        callbacks.Post(() => App.PlanRecoveryReadinessPolicy.Restored.HandleReadyAsync(
            true, _ => presentations++, Resume));
        await callbacks.DrainAsync();
        Assert.That(presentations, Is.EqualTo(1));
        Assert.That(dispatches, Is.Zero);
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));

        await Resume();
        Assert.That(dispatches, Is.EqualTo(1));
        Assert.That(store.Load(plan.PlanId)!.LifecycleStatus, Is.EqualTo(App.PlanLifecycleStatus.Executing));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ActiveRecovery_ReadinessStillControlsAutomaticRetry(bool ready)
    {
        var retries = 0;
        var presentations = 0;
        await App.PlanRecoveryReadinessPolicy.Automatic.HandleReadyAsync(
            ready, automatic => { Assert.That(automatic, Is.True); presentations++; },
            () => { retries++; return Task.CompletedTask; });
        Assert.That(retries, Is.EqualTo(ready ? 1 : 0));
        Assert.That(presentations, Is.EqualTo(ready ? 1 : 0));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RestoredRecoveryGuidance_RequiresExplicitResume(bool clean)
    {
        var content = App.PlanPreflightRecoveryContent.FromWaitingForCleanWorktree(
            new App.PlanPreflightBlockedException("Uncommitted changes", clean ? [] : ["change.cs"], null),
            "Plan", null, autoRetryWhenReady: App.PlanRecoveryReadinessPolicy.Restored.AutoRetryWhenReady);
        Assert.That(content.RecoveryGuidance, Does.Contain("Resume"));
        Assert.That(content.RecoveryGuidance, Does.Contain("No work will start automatically"));
    }

    [Test]
    public void ExplicitRecoveryAction_PersistsRegeneratedMessage_AndPreservesReadState()
    {
        using var workspace = new TestWorkspace();
        var team = workspace.GetPath(".squad");
        var store = new App.InboxStore(team);
        var plan = MakePlan("INTERRUPTED", App.PlanLifecycleStatus.Interrupted);
        var original = RecoveryMessage(plan, DateTimeOffset.UtcNow, "old-head") with { Read = true };
        WriteNoncanonicalMessage(team, original);
        App.InboxMessage? presented = null;
        App.WorkspaceOpeningPresentation.RefreshRecoveryMessage(store, original.Id,
            existing => existing with { Body = "Explicitly updated", Read = false },
            message => presented = message, App.RecoveryInboxRefreshMode.ExplicitRecoveryAction);
        Assert.That(presented!.Read, Is.True);
        Assert.That(store.GetById(original.Id)!.Body, Is.EqualTo("Explicitly updated"));
        Assert.That(store.GetById(original.Id)!.Read, Is.True);
    }

    [Test]
    public async Task DeferredInboxWindowRestoration_PreservesUnreadNoncanonicalBytes()
    {
        using var workspace = new TestWorkspace();
        var team = workspace.GetPath(".squad");
        var store = new App.InboxStore(team);
        var original = new App.InboxMessage { Id = "unread", Subject = "Keep bytes", Body = "Body", Read = false };
        WriteNoncanonicalMessage(team, original);
        var roots = new Dictionary<string, string> { ["project"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var callbacks = new ControlledCallbacks();
        var windows = new List<App.InboxMessage>();
        callbacks.Post(() => RestoreRealWindows(store, [original.Id], windows, new App.PlanStore(team)));
        Assert.That(windows, Is.Empty);
        await callbacks.DrainAsync();
        Assert.That(windows.Single().Read, Is.False);
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        store.MarkRead(original.Id);
        Assert.That(store.GetById(original.Id)!.Read, Is.True, "Explicit read actions still persist.");
    }

    [Test]
    public void MainWindow_UsesObservationalSeamsForRestorationTimerAndActivation()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SquadDash", "MainWindow.xaml.cs")))
            directory = directory.Parent;
        Assert.That(directory, Is.Not.Null);
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "SquadDash", "MainWindow.xaml.cs"));
        string Region(string start, string end)
        {
            var first = source.IndexOf(start, StringComparison.Ordinal);
            Assert.That(first, Is.GreaterThanOrEqualTo(0));
            var last = source.IndexOf(end, first + start.Length, StringComparison.Ordinal);
            Assert.That(last, Is.GreaterThan(first));
            return source[first..last];
        }
        Assert.That(Region("private async Task RestoreWaitingForCleanWorktreeRecoverySurfaceAsync()",
            "private void RestoreFailedPlanValidationRecoverySurface()"),
            Does.Contain("readinessPolicy: PlanRecoveryReadinessPolicy.Restored"));
        Assert.That(Region("private void ShowTranscriptPlanPreflightRecovery(",
            "private async Task<bool> ApplyDecomposeDecisionAsync("),
            Does.Contain("await readinessPolicy.HandleReadyAsync("));
        Assert.That(Region("private async Task<IReadOnlyList<string>?> GetPlanPreflightDirtyPathsAsync(",
            "private async Task ShowPlanPreflightChangesAsync("),
            Does.Contain("WorkspaceOpeningPresentation.ReadPreflightDirtyPathsAsync(").And.Not.Contain("RunGitAsync("));
        Assert.That(Region("private async Task<InterruptedPromptRecoveryState> EnrichInterruptedPromptRecoveryAsync(",
            "private void TryStartPendingAutomaticInterruptedPromptRecovery()"),
            Does.Contain("WorkspaceOpeningPresentation.EnrichInterruptedPromptRecoveryAsync(")
                .And.Not.Contain("RunGitAsync(").And.Not.Contain("status --porcelain --untracked-files=all"));
        Assert.That(Region("private async Task RefreshRecoveryGitSnapshotAsync(",
            "private async Task RefreshBranchIfChangedAsync()"),
            Does.Contain("WorkspaceOpeningPresentation.ApplyRecoverySnapshot("));
        Assert.That(Region("private void RefreshRecoveryInboxMessage(",
            "private bool TryHandlePlanReviewActivityFromResponse("),
            Does.Contain("WorkspaceOpeningPresentation.RefreshRecoveryMessage(").And.Not.Contain("_inboxStore.Save("));
        var restoration = Region("// Restore any inbox viewer windows", "// Restore any plan viewer windows");
        Assert.That(restoration, Does.Contain("DispatcherPriority.ApplicationIdle"));
        Assert.That(restoration, Does.Contain("WorkspaceOpeningPresentation.RestoreInboxWindows(")
            .And.Not.Contain(".MarkRead(").And.Not.Contain("onMarkedRead:"));
    }

    private static async Task AssertOrdinaryStatusRefreshesIndexAsync(string project, byte[] indexBytes)
    {
        // Negative control: ordinary status must expose the stale-index mutation.
        var startInfo = new ProcessStartInfo("git", "status --porcelain --untracked-files=all")
        {
            WorkingDirectory = project,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "1";
        using var ordinaryStatus = Process.Start(startInfo)!;
        var output = ordinaryStatus.StandardOutput.ReadToEndAsync();
        var error = ordinaryStatus.StandardError.ReadToEndAsync();
        await Task.WhenAll(output, error, ordinaryStatus.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(ordinaryStatus.ExitCode, Is.Zero, await error);
        Assert.That(File.ReadAllBytes(Path.Combine(project, ".git", "index")), Is.Not.EqualTo(indexBytes));
    }

    private static void RestoreRealWindows(
        App.InboxStore store, string[] ids, List<App.InboxMessage> presented, App.PlanStore plans) =>
        Application.Current.Dispatcher.Invoke(() =>
        {
            var windows = new List<App.InboxMessageWindow>();
            var loaded = 0;
            var dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                    App.WorkspaceOpeningPresentation.RestoreInboxWindows(store, ids, message =>
                    {
                        presented.Add(message);
                        var window = new App.InboxMessageWindow(message, (_, _) => Task.FromResult(false),
                            onMarkedUnread: () => store.MarkUnread(message.Id),
                            loadPlan: plans.Load, resolveMessageFilePath: store.GetMessageFilePath);
                        window.ShowActivated = false;
                        window.ShowInTaskbar = false;
                        window.Loaded += (_, _) => loaded++;
                        windows.Add(window);
                        return window;
                    }));
                DrainDispatcher();
                Assert.That(loaded, Is.EqualTo(windows.Count));
                foreach (var window in windows)
                {
                    Assert.That(window.IsLoaded, Is.True);
                    // Deterministically drain the window's delayed read callback, without
                    // waiting three seconds or relying on wall-clock timer ordering.
                    dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                        typeof(App.InboxMessageWindow).GetMethod("FireMarkRead",
                            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null));
                }
                DrainDispatcher();
            }
            finally
            {
                foreach (var window in windows) window.Close();
                DrainDispatcher();
            }
        });

    private static void DrainDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.SystemIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static App.Plan MakePlan(string id, string status) =>
        new(id, "revision", App.PlanSource.DecomposeDecision, status, "Opening plan", "main", "Preserve",
            [new App.PlanTask("TASK", "Next task", "Do work", [], "high", App.PlanTaskStatus.Pending)],
            [], new App.PlanProgress(0, 1), new App.PlanTimestamps(DateTimeOffset.UtcNow),
            InterruptionData: status == App.PlanLifecycleStatus.Interrupted
                ? new App.PlanInterruptionData("Needs review", App.PlanRecoveryState.PendingRecovery, 1, "TASK")
                : null);

    private static App.InboxMessage RecoveryMessage(App.Plan plan, DateTimeOffset timestamp, string head) =>
        App.DecomposePlanInbox.BuildRecoveryMessage(App.PendingDecomposePlanAdapter.FromPlan(plan),
            "TASK", "Needs review", timestamp, durablePlan: plan, currentHead: head);

    private static App.PlanRecoveryGitSnapshot Snapshot(string project, string head) =>
        new(project, head, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    private static void WriteNoncanonicalMessage(string team, App.InboxMessage message)
    {
        Directory.CreateDirectory(Path.Combine(team, "inbox"));
        var json = JsonSerializer.Serialize(message);
        File.WriteAllText(Path.Combine(team, "inbox", message.Id + ".json"),
            "{ \"unknownPreservedField\" : [ 1, 2 ],\r\n" + json[1..] + "\r\n", new UTF8Encoding(true));
    }

    private sealed class ControlledCallbacks
    {
        private readonly ConcurrentQueue<Func<Task>> _callbacks = new();
        internal void Post(Action callback) => _callbacks.Enqueue(() => { callback(); return Task.CompletedTask; });
        internal void Post(Func<Task> callback) => _callbacks.Enqueue(callback);
        internal async Task DrainAsync()
        {
            while (_callbacks.TryDequeue(out var callback))
                await callback();
        }
    }
}
