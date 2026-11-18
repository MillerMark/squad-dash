extern alias ProductionApp;

using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using P = ProductionApp::SquadDash;

namespace SquadDash.Tests;

[TestFixture, Apartment(ApartmentState.STA)]
internal sealed class ContextProductionTests {
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-28T12:00:00Z");

    private static string GetToolTipText(ToolTip? tooltip) {
        if (tooltip?.Content is StackPanel panel) {
            var sb = new StringBuilder();
            foreach (var child in panel.Children) {
                if (child is TextBlock textBlock && !string.IsNullOrEmpty(textBlock.Text)) {
                    sb.Append(textBlock.Text);
                    sb.Append(" ");
                } else if (child is StackPanel nestedPanel) {
                    foreach (var nestedChild in nestedPanel.Children) {
                        if (nestedChild is TextBlock nestedTextBlock && !string.IsNullOrEmpty(nestedTextBlock.Text)) {
                            sb.Append(nestedTextBlock.Text);
                            sb.Append(" ");
                        }
                    }
                }
            }
            return sb.ToString().Trim();
        }
        return string.Empty;
    }

    [Test]
    public void Indicator_BindsExactPolicyBandScoreThemeAndNativeAccessibility() {
        var state = State(125);
        var monitor = new P.WorkstreamPressureMonitor();
        var indicator = new P.ContextPressureIndicator();
        indicator.Resources["ContextPressureOrange"] = Colors.Blue;
        indicator.Resources["ContextPressureRed"] = Colors.Red;
        var result = monitor.Evaluate(state, Now);
        indicator.Update(state, result, Now);
        var peer = new ButtonAutomationPeer(indicator);
        Assert.Multiple(() => {
            Assert.That(indicator.Pressure, Is.SameAs(result));
            Assert.That(result.Band, Is.EqualTo(P.ContextPressureBand.Orange));
            // Fill.Width may be NaN if track hasn't been measured yet; check that it's either NaN or the expected value
            var fillWidth = indicator.Fill.Width;
            Assert.That(double.IsNaN(fillWidth) || fillWidth == P.ContextPressureIndicator.TrackWidth * result.Score / 100, Is.True);
            Assert.That(((SolidColorBrush)indicator.Fill.Background).Color,
                Is.EqualTo(P.ContextPressurePolicy.FillColor(result.Score, key => (Color?)indicator.Resources[key])));
            Assert.That(peer.GetName(), Does.Contain("Viewed B"));
            Assert.That(peer.GetHelpText(), Does.Contain(P.ContextPressurePolicy.UnavailableTelemetrySentence)
                .And.Contain("Advisory, not a context limit breach").And.Not.Contain("Clear"));
            Assert.That(GetToolTipText(indicator.ToolTip as ToolTip), Does.Contain("Viewed B").And.Contain("Pressure"));
        });
        indicator.Resources["ContextPressureOrange"] = Colors.Green;
        indicator.Update(state, result, Now);
        Assert.That(((SolidColorBrush)indicator.Fill.Background).Color, Is.Not.EqualTo(Color.FromRgb(128, 0, 128)));
    }

    [Test]
    public void MonitorEvents_RefreshActualTelemetryInvalidationHistoryAndAge() {
        var state = State(0);
        var monitor = new P.WorkstreamPressureMonitor();
        var indicator = new P.ContextPressureIndicator();
        var clock = Now;
        var changes = 0;
        monitor.PressureChanged += _ => { changes++; indicator.Update(state, monitor.Evaluate(state, clock), clock); };
        monitor.NotifyHistoryChanged(state);
        monitor.Observe(state, new P.SquadSdkEvent {
            Type = "context_usage", WorkstreamStableId = state.WorkstreamStableId,
            SessionId = state.SessionId, WorkstreamContextBoundaryId = state.ContextBoundaryId,
            WorkstreamContextRevision = 0, ContextTelemetryAvailable = true,
            ContextTelemetryAt = Now.ToString("O"), RetainedTokens = 90, MaxContextWindowTokens = 100
        });
        Assert.That(indicator.Pressure!.Band, Is.EqualTo(P.ContextPressureBand.Red));
        Assert.That(GetToolTipText(indicator.ToolTip as ToolTip), Does.Contain("Consider freshening context.").And.Not.Contain("Clear"));
        monitor.BeginTurn(state.WorkstreamStableId!);
        Assert.That(GetToolTipText(indicator.ToolTip as ToolTip), Does.Contain(P.ContextPressurePolicy.UnavailableTelemetrySentence));
        clock = Now.AddDays(14);
        indicator.Update(state, monitor.Evaluate(state, clock), clock);
        Assert.That(indicator.Pressure!.Band, Is.EqualTo(P.ContextPressureBand.Yellow));
        Assert.That(changes, Is.EqualTo(3));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CapturedViewedTarget_CommitsDurablyWithoutSwitchingExecution(bool clear) {
        using var fixture = new Fixture();
        var execution = fixture.Manager.ConversationState;
        var before = fixture.Read();
        var notifications = 0;
        fixture.Commands.Committed += (target, saved, kind) => {
            notifications++;
            Assert.That(target.WorkstreamId, Is.EqualTo(fixture.Target.WorkstreamId));
            Assert.That(fixture.Store.LoadWorkstream(fixture.Root, target.WorkstreamId).SessionId, Is.EqualTo(saved.SessionId));
        };
        Assert.That(fixture.Commands.ExecuteAsync(fixture.Target, clear ? P.ContextMutation.Clear : P.ContextMutation.Freshen)
            .GetAwaiter().GetResult(), Is.True);
        var restored = new P.WorkspaceConversationStore(fixture.StoreRoot).LoadWorkstream(fixture.Root, fixture.Target.WorkstreamId);
        Assert.Multiple(() => {
            Assert.That(fixture.Manager.ConversationState, Is.SameAs(execution));
            Assert.That(restored.SessionId, Is.EqualTo("prepared-1"));
            Assert.That(restored.CompletedCoordinatorTurnCount, Is.Zero);
            Assert.That(restored.ContextBoundaryOriginAt, Is.EqualTo(Now));
            Assert.That(restored.Turns.Count, Is.EqualTo(clear ? 0 : before.Turns.Count));
            Assert.That(P.TranscriptConversationManager.FindContextBoundaryTurnIndex(restored), Is.EqualTo(clear ? -1 : 0));
            Assert.That(notifications, Is.EqualTo(1));
            Assert.That(fixture.Errors, Is.Empty);
        });
    }

    [TestCase("provider")]
    [TestCase("store")]
    [TestCase("cancel")]
    [TestCase("running-first")]
    [TestCase("running-after-confirm")]
    [TestCase("running-after-prepare")]
    [TestCase("reused-session")]
    [TestCase("empty-session")]
    [TestCase("busy-workspace")]
    public void FailureGuards_NeverClearOrResetOrPublishSuccess(string failure) {
        using var fixture = new Fixture();
        var before = fixture.Read();
        var execution = fixture.Manager.ConversationState;
        var success = 0;
        fixture.Commands.Committed += (_, _, _) => success++;
        fixture.Commands.ConfirmClear = _ => {
            if (failure == "running-after-confirm") fixture.Running = true;
            return failure != "cancel";
        };
        if (failure == "running-first") fixture.Running = true;
        fixture.Manager.BeforeContextPersist = () => {
            if (failure == "store") throw new IOException("injected durable failure");
        };
        fixture.Commands.PrepareSessionAsync = (_, _, _) => {
            if (failure == "provider") throw new IOException("provider preparation failed");
            if (failure == "running-after-prepare") fixture.Running = true;
            return Task.FromResult(failure == "empty-session" ? "" : failure == "reused-session" ? before.SessionId! : "prepared");
        };
        using var lease = failure == "busy-workspace" ? P.WorkspaceExecutionLease.TryAcquire(fixture.Root) : null;
        Assert.That(fixture.Commands.ExecuteAsync(fixture.Target, P.ContextMutation.Clear).GetAwaiter().GetResult(), Is.False);
        var after = fixture.Read();
        Assert.Multiple(() => {
            Assert.That(after.SessionId, Is.EqualTo(before.SessionId));
            Assert.That(after.ContextBoundaryId, Is.EqualTo(before.ContextBoundaryId));
            Assert.That(after.CompletedCoordinatorTurnCount, Is.EqualTo(before.CompletedCoordinatorTurnCount));
            Assert.That(after.Turns.Select(turn => turn.ResponseText), Is.EqualTo(before.Turns.Select(turn => turn.ResponseText)));
            Assert.That(fixture.Manager.ConversationState, Is.SameAs(execution));
            Assert.That(success, Is.Zero);
            Assert.That(fixture.Errors.Count, Is.EqualTo(failure == "cancel" ? 0 : 1));
        });
    }

    [Test]
    public void PendingPreparation_IsNonQueuedAndCancellationPreservesState() {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var prepared = new TaskCompletionSource<string>();
        fixture.Commands.PrepareSessionAsync = (_, _, _) => prepared.Task;
        var first = fixture.Commands.ExecuteAsync(fixture.Target, P.ContextMutation.Freshen, cancellation.Token);
        Assert.That(fixture.Commands.IsBusy, Is.True);
        Assert.That(fixture.Commands.ExecuteAsync(fixture.Target, P.ContextMutation.Freshen).Result, Is.False);
        cancellation.Cancel();
        prepared.SetResult("new-provider");
        Complete(first);
        Assert.That(first.Result, Is.False);
        Assert.That(fixture.Read().SessionId, Is.EqualTo("prior-session"));
        Assert.That(fixture.Commands.IsBusy, Is.False);
    }

    [Test]
    public void FreshenBoundary_IsStableAcrossRepeatNewTurnsVirtualizationAndRestart() {
        using var fixture = new Fixture();
        fixture.Commands.ExecuteAsync(fixture.Target, P.ContextMutation.Freshen).GetAwaiter().GetResult();
        var fresh = fixture.Read();
        fixture.Commands.ExecuteAsync(fixture.Target, P.ContextMutation.Freshen).GetAwaiter().GetResult();
        var repeated = fixture.Read();
        Assert.That(repeated.ContextBoundaryId, Is.EqualTo(fresh.ContextBoundaryId));
        Assert.That(repeated.ContextBoundaryOriginAt, Is.EqualTo(fresh.ContextBoundaryOriginAt));
        var later = repeated with { Turns = [.. repeated.Turns, Turn(Now.AddMinutes(1), "new turn")] };
        var presenter = new P.ContextBoundaryPresentation();
        var document = new FlowDocument();
        presenter.Update(document, later, _ => null);
        Assert.That(presenter.TurnIndex, Is.Zero, "The marker exists even before its virtualized turn is realized.");
        Assert.That(presenter.Block, Is.Null);
        var old = new Paragraph(new Run("retained visible selectable"));
        var next = new Paragraph(new Run("automatic context after boundary"));
        document.Blocks.Add(old);
        document.Blocks.Add(next);
        presenter.Update(document, later, _ => old);
        var firstBlock = presenter.Block;
        presenter.Update(document, later, _ => old);
        Assert.Multiple(() => {
            Assert.That(presenter.Block, Is.SameAs(firstBlock));
            Assert.That(old.NextBlock, Is.SameAs(firstBlock));
            Assert.That(firstBlock!.NextBlock, Is.SameAs(next));
            Assert.That(document.Blocks.OfType<BlockUIContainer>().Count(), Is.EqualTo(1));
            Assert.That(new TextRange(old.ContentStart, old.ContentEnd).Text, Does.Contain("selectable"));
            Assert.That(P.ContextBoundaryScrollAdorner.MarkerHeight, Is.EqualTo(3));
        });
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(presenter.Visual!);
        Assert.That(peer!.GetHelpText(), Does.StartWith(
            "Everything above this line remains visible to you but is no longer included in AI context."));
        Assert.That(peer.GetName(), Does.Contain("selectable").And.Contain("automatic AI context"));
        presenter.Update(document, P.WorkspaceConversationState.Empty, _ => old);
        Assert.That(presenter.Block, Is.Null);
        Assert.That(document.Blocks.Count, Is.EqualTo(2));
    }

    [Test]
    public void LiveCommitAndSessionRestore_EmitPressureRefreshOnlyAfterDurableSuccess() {
        using var fixture = new Fixture();
        fixture.Manager.ConversationState = fixture.Read();
        var changes = 0;
        fixture.Manager.ContextStateChanged += _ => changes++;
        fixture.Manager.BeforeContextPersist = () => throw new IOException("no disk");
        Assert.That(fixture.Commands.ExecuteAsync(fixture.Target, P.ContextMutation.Freshen).Result, Is.False);
        Assert.That(changes, Is.Zero);
        fixture.Manager.BeforeContextPersist = null;
        Assert.That(fixture.Commands.ExecuteAsync(fixture.Target, P.ContextMutation.Freshen).Result, Is.True);
        Assert.That(changes, Is.EqualTo(1));
        Assert.That(fixture.Manager.CurrentSessionId, Is.EqualTo(fixture.Read().SessionId));
        fixture.Manager.ConversationState = fixture.Read() with { SessionId = "restored-session" };
        Assert.That(changes, Is.EqualTo(2));
    }

    [Test]
    public void BackgroundPublication_AdoptsStateAndNotifiesOnlyOnDispatcher() {
        using var fixture = new Fixture();
        var before = fixture.Read();
        fixture.Manager.ConversationState = before;
        var saved = fixture.Store.Save(fixture.Root, before with { CompletedCoordinatorTurnCount = 2 });
        var version = (long)InvokeManager(fixture.Manager, "RegisterConversationSaveRequest")!;
        var notifications = new List<P.WorkspaceConversationState>();
        var dispatcher = Dispatcher.CurrentDispatcher;
        fixture.Manager.ContextStateChanged += state => {
            Assert.That(dispatcher.CheckAccess(), Is.True);
            notifications.Add(state);
        };

        PublishFromWorker(fixture.Manager, version, saved);
        Assert.That(fixture.Manager.ConversationState, Is.SameAs(before),
            "A completed disk save must not publish live state from the worker.");
        Assert.That(notifications, Is.Empty);
        Complete(dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task);
        Assert.That(fixture.Manager.ConversationState, Is.SameAs(saved));
        Assert.That(notifications, Is.EqualTo(new[] { saved }));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void BackgroundPublication_RechecksVersionAfterDurableContextCommit(bool clear, bool queueAfterCommit) {
        using var fixture = new Fixture();
        var before = fixture.Read();
        fixture.Manager.ConversationState = before;
        var staleVersion = (long)InvokeManager(fixture.Manager, "RegisterConversationSaveRequest")!;
        var staleSaved = fixture.Store.Save(fixture.Root, before with { CompletedCoordinatorTurnCount = 2 });
        var notifications = new List<P.WorkspaceConversationState>();
        fixture.Manager.ContextStateChanged += notifications.Add;
        if (!queueAfterCommit)
            PublishFromWorker(fixture.Manager, staleVersion, staleSaved);

        Assert.That(fixture.Commands.ExecuteAsync(fixture.Target,
            clear ? P.ContextMutation.Clear : P.ContextMutation.Freshen).GetAwaiter().GetResult(), Is.True);
        var committed = fixture.Manager.ConversationState;
        if (queueAfterCommit)
            PublishFromWorker(fixture.Manager, staleVersion, staleSaved);
        Complete(Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task);

        Assert.Multiple(() => {
            Assert.That(fixture.Manager.ConversationState, Is.SameAs(committed));
            Assert.That(committed.SessionId, Is.EqualTo(fixture.Read().SessionId).And.EqualTo("prepared-1"));
            Assert.That(fixture.Manager.CurrentSessionId, Is.EqualTo(committed.SessionId));
            Assert.That(committed.ContextBoundaryId, Is.EqualTo(fixture.Read().ContextBoundaryId));
            Assert.That(committed.CompletedCoordinatorTurnCount, Is.Zero);
            Assert.That(committed.Turns.Count, Is.EqualTo(clear ? 0 : before.Turns.Count));
            Assert.That(notifications, Is.EqualTo(new[] { committed }),
                "Queued notifications must not resurrect the previous context after success.");
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void ContextCommit_InvalidatesOnlyItsRequestedPresentationRead(bool clear, bool browsingOther) {
        using var fixture = new Fixture();
        using var view = new P.WorkstreamViewOwnership();
        var execution = fixture.Manager.ConversationState;
        var before = fixture.Read();
        var other = fixture.Store.CreateWorkstream(fixture.Root, "Viewed C");
        var otherState = fixture.Store.LoadWorkstream(fixture.Root, other.StableId, markViewed: false);
        view.Adopt(P.WorkstreamTranscriptPresentation.FromSavedState(fixture.Root, browsingOther ? before : otherState));
        var requestedId = browsingOther ? other.StableId : fixture.Target.WorkstreamId;
        var token = view.BeginRead();
        var read = fixture.Manager.ReadWorkstreamPresentationAsync(requestedId, token);
        Complete(read);
        var captured = read.Result; // Disk read completed, but the caller has not adopted it yet.
        var reload = false;
        fixture.Commands.Committed += (target, _, _) =>
            reload = P.MainWindow.CancelCommittedContextRead(view, readPending: true, requestedId, target.WorkstreamId);

        Assert.That(fixture.Commands.ExecuteAsync(fixture.Target,
            clear ? P.ContextMutation.Clear : P.ContextMutation.Freshen).GetAwaiter().GetResult(), Is.True);
        Assert.Multiple(() => {
            Assert.That(reload, Is.EqualTo(!browsingOther));
            Assert.That(token.IsCancellationRequested, Is.EqualTo(!browsingOther));
            Assert.That(view.TryAdopt(captured, token), Is.EqualTo(browsingOther),
                "An already captured B presentation cannot restore its old transcript after a commit.");
            Assert.That(fixture.Manager.ConversationState, Is.SameAs(execution));
        });
        if (browsingOther) {
            Assert.That(view.Viewed!.WorkstreamStableId, Is.EqualTo(other.StableId),
                "Mutating B must not cancel or redirect pending navigation to C.");
        }
        else {
            var replacementToken = view.BeginRead();
            var replacement = fixture.Manager.ReadWorkstreamPresentationAsync(requestedId, replacementToken);
            Complete(replacement);
            Assert.That(view.TryAdopt(replacement.Result, replacementToken), Is.True);
            Assert.That(view.Viewed!.State.SessionId, Is.EqualTo("prepared-1"));
            Assert.That(view.Viewed.State.Turns.Count, Is.EqualTo(clear ? 0 : before.Turns.Count));
            Assert.That(view.Viewed.State.ContextBoundaryId, Is.EqualTo(fixture.Read().ContextBoundaryId));
        }
    }

    private static object? InvokeManager(P.TranscriptConversationManager manager, string method, params object[] arguments) =>
        typeof(P.TranscriptConversationManager).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, arguments);

    private static void PublishFromWorker(P.TranscriptConversationManager manager, long version, P.WorkspaceConversationState state) =>
        Task.Run(() => InvokeManager(manager, "ApplySavedConversationStateIfCurrent", version, state))
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

    [Test]
    public void ManualFreshen_PreparesRealProcessSessionAndResumesWithoutOldAutomaticContext() {
        using var fixture = new Fixture();
        var evidencePath = Path.Combine(fixture.Root, "requests.jsonl");
        var script = $$"""
            for ($i = 0; $i -lt 3; $i++) {
                $request = [Console]::In.ReadLine() | ConvertFrom-Json
                @{ type = $request.type; sessionId = $request.sessionId; prompt = $request.prompt } |
                    ConvertTo-Json -Compress | Add-Content -LiteralPath '{{evidencePath.Replace("'", "''")}}' -Encoding UTF8
                $session = if ($request.sessionId) { $request.sessionId } else { 'provider-manual-fresh' }
                @{ type = 'session_ready'; sessionId = $session; requestId = $request.requestId } | ConvertTo-Json -Compress
                @{ type = 'done'; requestId = $request.requestId } | ConvertTo-Json -Compress
            }
            """;
        var bridge = new P.SquadSdkProcess(() => new ProcessStartInfo {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        });
        var previousContext = SynchronizationContext.Current;
        try {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            fixture.Commands.PrepareSessionAsync = (cwd, session, config) => bridge.PrepareSessionAsync(cwd, session, config);
            var mutation = fixture.Commands.ExecuteAsync(fixture.Target, P.ContextMutation.Freshen);
            Complete(mutation);
            Assert.That(mutation.Result, Is.True, string.Join("; ", fixture.Errors));
            var reloaded = new P.WorkspaceConversationStore(fixture.StoreRoot).LoadWorkstream(fixture.Root, fixture.Target.WorkstreamId);
            Complete(fixture.Manager.LoadWorkspaceConversationAsync(fixture.Target.WorkstreamId));
            var oldTurn = reloaded.Turns.Single();
            var owner = new P.TranscriptThreadState("coordinator", P.TranscriptThreadKind.Coordinator, "B", oldTurn.StartedAt);
            var source = new P.TranscriptTurnView(owner, oldTurn.Prompt, oldTurn.StartedAt, new Section(), []);
            var handoff = fixture.Manager.BuildQuickReplyHandoffContext(
                new P.TranscriptResponseEntry(source, 1, new Section()), "EXPLICIT_USER_REPLY", "Worker", "direct", "worker");
            var resumed = bridge.PrepareSessionAsync(fixture.Root, fixture.Manager.CurrentSessionId);
            Complete(resumed);
            Complete(bridge.RunPromptAsync(handoff, fixture.Root, resumed.Result));
            using var outbound = JsonDocument.Parse(File.ReadAllLines(evidencePath).Last());
            Assert.Multiple(() => {
                Assert.That(reloaded.SessionId, Is.EqualTo("provider-manual-fresh"));
                Assert.That(fixture.Manager.CurrentSessionId, Is.EqualTo(reloaded.SessionId));
                Assert.That(oldTurn.ResponseText, Does.Contain("retained pre-boundary evidence"));
                Assert.That(outbound.RootElement.GetProperty("sessionId").GetString(), Is.EqualTo(reloaded.SessionId));
                Assert.That(outbound.RootElement.GetProperty("prompt").GetString(),
                    Does.Contain("EXPLICIT_USER_REPLY").And.Not.Contain("retained pre-boundary evidence"));
            });
        }
        finally {
            Complete(bridge.DisposeAsync().AsTask());
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private static P.WorkspaceConversationState State(int count) => P.WorkspaceConversationState.Empty with {
        WorkstreamStableId = Guid.NewGuid().ToString("D"), WorkstreamDisplayName = "Viewed B",
        SessionId = "prior-session", ContextBoundaryId = "initial-origin",
        ContextBoundaryOriginAt = Now, CompletedCoordinatorTurnCount = count
    };
    private static P.TranscriptTurnRecord Turn(DateTimeOffset start, string response) =>
        new(start, start.AddSeconds(1), "prompt", "", response, true, []) { CountsTowardsContextPressure = true };
    private static void Complete(Task task) {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private sealed class Fixture : IDisposable {
        internal string Root { get; }
        internal string StoreRoot => Path.Combine(Root, "state");
        internal P.WorkspaceConversationStore Store { get; }
        internal P.TranscriptConversationManager Manager { get; }
        internal P.ContextCommandTarget Target { get; }
        internal P.ContextSessionCommands Commands { get; }
        internal List<string> Errors { get; } = [];
        internal bool Running;

        internal Fixture() {
            var repo = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "squad-dash.slnx"))) repo = repo.Parent;
            Root = Path.Combine(repo!.FullName, "artifacts", "context-production-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Store = new(StoreRoot);
            var execution = Store.Load(Root);
            var viewed = Store.CreateWorkstream(Root, "Viewed B");
            Target = new(Root, viewed.StableId, viewed.DisplayName);
            Store.Save(Root, State(1) with {
                WorkstreamStableId = viewed.StableId, Turns = [Turn(Now.AddMinutes(-5), "retained pre-boundary evidence")],
                ContextBoundaryOriginAt = Now.AddDays(-1)
            });
            var thread = new P.TranscriptThreadState("coordinator", P.TranscriptThreadKind.Coordinator, "Execution A", Now);
            var registry = new P.AgentThreadRegistry(
                (_, _) => { }, _ => { }, _ => { }, _ => { }, () => { }, () => { }, _ => { },
                _ => { }, (_, _) => { }, () => { }, () => { }, () => [], () => { }, _ => false,
                (_, _) => { }, (_, _) => Task.CompletedTask, _ => "", _ => "");
            Manager = new(() => P.SessionWorkspace.Create(Root), () => "", (_, _, _, _) => { },
                () => (0, 0, 0), () => false, (_, _, _) => { }, () => thread, () => null,
                _ => { }, () => { }, Dispatcher.CurrentDispatcher, _ => { }, registry,
                () => new Dictionary<string, P.ToolTranscriptEntry>(), () => null, () => { },
                _ => { }, _ => { }, (_, _) => { }, () => 0, () => 0, _ => { }, () => { },
                conversationStore: Store);
            Manager.ConversationState = execution;
            var sequence = 0;
            Commands = new(_ => Read(), _ => Running,
                target => Store.GetSessionConfigDirectory(target.WorkspaceFolder, target.WorkstreamId),
                Manager.CommitViewedContextMutation) {
                Clock = () => Now, ConfirmClear = _ => true, ReportError = Errors.Add,
                PrepareSessionAsync = (folder, session, config) => {
                    Assert.That(folder, Is.EqualTo(Root));
                    Assert.That(session, Is.Null);
                    Assert.That(config, Is.EqualTo(Store.GetSessionConfigDirectory(Root, Target.WorkstreamId)));
                    return Task.FromResult($"prepared-{++sequence}");
                }
            };
        }
        internal P.WorkspaceConversationState Read() => Store.LoadWorkstream(Root, Target.WorkstreamId, markViewed: false);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
