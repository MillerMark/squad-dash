using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SquadDash;

public partial class MainWindow {
    private WorkstreamReviewControls? _reviewControls;
    private Window? _reviewWindow;
    private TranscriptThreadState? _reviewAgent;
    private WorkstreamReviewDispatcher? _reviewDispatcher;
    private bool _reviewCoordinatorActive => _reviewDispatcher?.CoordinatorActive == true;
    private bool _reviewAgentActive => _reviewDispatcher?.AgentActive == true;
    private bool _reviewActionPending;
    private bool? _reviewRestart;

    private bool IsWorkstreamReviewIdle => !_reviewCoordinatorActive && !_reviewAgentActive;

    private WorkstreamReviewDispatcher ReviewDispatcher => _reviewDispatcher ??= new(
        _promptQueueCoordinator, () => _currentWorkspace?.FolderPath,
        _conversationManager.LoadWorkstreamForExecutionAsync,
        async () => {
            SyncQueuePanel();
            await _conversationManager.WaitForPendingSavesAsync();
        }, NextQueueNumber);

    private void InitializeWorkstreamReviewUi() {
        var simulations = DeveloperMenuItem.Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, "_Simulation"));
        var menu = new MenuItem { Header = "Workstreams V1" };
        menu.SetResourceReference(MenuItem.ItemContainerStyleProperty, "ThemedMenuItemStyle");
        simulations.Items.Add(menu);
        if (WorkstreamReviewSession.Current is { } review) {
            DeveloperMenuItem.Visibility = Visibility.Visible;
            var controls = new MenuItem { Header = $"Review controls ({review.Scenario})" };
            controls.Click += (_, _) => ShowWorkstreamReviewControls();
            menu.Items.Add(controls);
            Closed += (_, _) => {
                _reviewWindow?.Close();
                if (_reviewRestart is { } reset)
                    LaunchWorkstreamReview(review.ApplicationRoot, review.Scenario, reset, Environment.ProcessId);
            };
        }
        else {
            foreach (var scenario in WorkstreamReviewSession.Scenarios.Where(value => !value.StartsWith("Context", StringComparison.Ordinal))) {
                var item = new MenuItem { Header = scenario };
                item.Click += (_, _) => {
                    try { LaunchWorkstreamReview(_workspacePaths.ApplicationRoot, scenario); }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) {
                        ReportWorkstreamError(ex);
                    }
                };
                menu.Items.Add(item);
            }
        }
    }

    private static void LaunchWorkstreamReview(string root, string scenario, bool reset = false, int? waitForPid = null) {
        var script = Path.Combine(root, "tools", waitForPid is null
            ? "Open-WorkstreamReview.ps1" : "Resume-WorkstreamReview.ps1");
        if (!File.Exists(script))
            throw new FileNotFoundException("The prepared review launcher is missing.", script);
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, WorkingDirectory = root };
        foreach (var argument in new[] { "-NoProfile", "-File", script, "-Scenario", scenario })
            start.ArgumentList.Add(argument);
        if (reset) start.ArgumentList.Add("-Reset");
        if (waitForPid is { } pid) {
            start.ArgumentList.Add("-WaitForProcessId");
            start.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the isolated review launcher.");
    }

    private void ShowWorkstreamReviewControls() {
        var review = WorkstreamReviewSession.Current
            ?? throw new InvalidOperationException("Review controls require an isolated review profile.");
        if (_reviewWindow is not null) {
            _reviewWindow.Activate();
            return;
        }
        _reviewControls = new WorkstreamReviewControls(review.Scenario);
        _reviewControls.CommandRequested += RunWorkstreamReviewAction;
        _reviewWindow = new Window {
            Title = $"REVIEW PROFILE - {review.Scenario}",
            Owner = this,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height - 40,
            Content = new ScrollViewer { Content = _reviewControls, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        _reviewWindow.Closed += (_, _) => {
            _reviewControls!.CommandRequested -= RunWorkstreamReviewAction;
            _reviewControls = null;
            _reviewWindow = null;
        };
        _reviewWindow.Show();
    }

    private async void RunWorkstreamReviewAction(WorkstreamReviewAction action) {
        if (_reviewActionPending) {
            _reviewControls?.SetStatus("Wait for the current review action to finish.");
            return;
        }
        _reviewActionPending = true;
        try {
            var review = WorkstreamReviewSession.Current
                ?? throw new InvalidOperationException("Review controls require an isolated review profile.");
            WorkstreamReviewSession.ThrowIfWorkspaceForbidden(_currentWorkspace?.FolderPath);
            if (!_promptQueueCoordinator.IsConfigured)
                throw new InvalidOperationException("Wait for the review workspace to finish loading.");
            if (await RunContextReviewActionAsync(action))
                return;
            switch (action) {
                case WorkstreamReviewAction.StartA:
                case WorkstreamReviewAction.StartB:
                    await StartWorkstreamReviewActivity(action == WorkstreamReviewAction.StartA ? "A" : "B");
                    break;
                case WorkstreamReviewAction.DispatchFirstWaiting:
                    await StartWorkstreamReviewActivity();
                    break;
                case WorkstreamReviewAction.EmitOutput:
                    RequireWorkstreamReviewActivity();
                    if (_reviewCoordinatorActive) AppendText(CoordinatorThread, "\nControlled coordinator output.");
                    if (_reviewAgentActive) AppendText(_reviewAgent!, "\nControlled agent output.");
                    _leadAgent?.FireActivityPulse(SpinnerActivityKind.Reading);
                    _reviewAgent?.SpinnerActivity.FireActivityPulse(SpinnerActivityKind.Reading);
                    break;
                case WorkstreamReviewAction.CompleteCoordinator:
                    RequireWorkstreamReviewActivity();
                    ReviewDispatcher.CompleteCoordinator(() => {
                        FinalizeCurrentTurnResponse(CoordinatorThread);
                        _conversationManager.SaveCurrentTurnToConversation(NextReviewTimestamp(), "workstream-review",
                            completedProviderTurn: _contextReviewProvider is not null);
                    });
                    UpdateLeadAgent("Working", "", "Coordinator complete; review agent and finalization are still active.");
                    _leadAgent?.FireActivityPulse(SpinnerActivityKind.Thinking);
                    break;
                case WorkstreamReviewAction.CompleteAgent:
                    RequireWorkstreamReviewActivity();
                    await ReviewDispatcher.CompleteAgentAndFinalizationAsync(async () => {
                        FinalizeCurrentTurnResponse(_reviewAgent!);
                        _reviewAgent!.StatusText = "Completed";
                        _reviewAgent.CompletedAt = DateTimeOffset.Now;
                        _reviewAgent.IsCurrentBackgroundRun = false;
                        _reviewAgent.SpinnerActivity.NotifyTurnEnded();
                        SyncThreadChip(_reviewAgent);
                        UpdateAgentCardFromThread(_reviewAgent, syncBuckets: true);
                        _conversationManager.PersistAgentThreadSnapshot(_reviewAgent);
                        await _conversationManager.WaitForPendingSavesAsync();
                    });
                    _leadAgent?.NotifyTurnEnded();
                    UpdateLeadAgent("Ready", "", "Controlled review activity finished.");
                    _reviewAgent = null;
                    SyncQueuePanel();
                    break;
                case WorkstreamReviewAction.ActivateCoordinator:
                    RequireWorkstreamReviewActivity();
                    Activate();
                    var runningId = _promptQueueCoordinator.RunningWorkstreamId!;
                    _workstreamsPanel!.SelectWorkstream(runningId);
                    break;
                case WorkstreamReviewAction.QueueDraft:
                    if (_activeTabId is not null)
                        throw new InvalidOperationException("Select the active draft tab, not a queued tab.");
                    if (string.IsNullOrWhiteSpace(PromptTextBox.GetPlainText()))
                        throw new InvalidOperationException("Type a review draft first.");
                    EnqueueCurrentPrompt();
                    foreach (var item in _promptQueue.Items) {
                        item.IsHeld = true;
                        item.HoldReason = "review-only";
                    }
                    SyncQueuePanel();
                    break;
                case WorkstreamReviewAction.NoRecency:
                    if (!IsWorkstreamReviewIdle || _promptQueue.Count != 0 || !string.IsNullOrWhiteSpace(PromptTextBox.GetPlainText()))
                        throw new InvalidOperationException("Complete activity, clear the draft and remove queued prompts before clearing recency.");
                    _conversationManager.ConversationStore.ClearViewedRecencyForReview(review.WorkspacePath);
                    break;
                case WorkstreamReviewAction.Reset:
                case WorkstreamReviewAction.Reopen:
                case WorkstreamReviewAction.Exit:
                    if (!IsWorkstreamReviewIdle)
                        throw new InvalidOperationException("Complete coordinator, agent and finalization before closing or resetting.");
                    SaveViewedWorkstreamPanesCore();
                    await _conversationManager.WaitForPendingSavesAsync();
                    _reviewRestart = action == WorkstreamReviewAction.Exit ? null : action == WorkstreamReviewAction.Reset;
                    Close();
                    if (IsVisible) _reviewRestart = null;
                    break;
            }
            RefreshWorkstreamPresentationLabels();
            _reviewControls?.SetStatus(_promptQueueCoordinator.RunningWorkstreamId is null
                ? "Idle. Profile and queue remain isolated."
                : $"Queued item #{ReviewDispatcher.ActiveItem!.QueueNumber} claimed for {_promptQueueCoordinator.RunningWorkstreamId}. " +
                    (_reviewCoordinatorActive ? "Coordinator and agent active." : "Agent and finalization active; coordinator complete."));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) {
            _reviewControls?.SetStatus(ex.Message);
            ReportWorkstreamError(ex);
        }
        finally { _reviewActionPending = false; }
    }

    private void RequireWorkstreamReviewActivity() {
        ReviewDispatcher.RequireActivity();
    }

    private async Task StartWorkstreamReviewActivity(string? syntheticName = null) {
        var item = syntheticName is null
            ? await ReviewDispatcher.DispatchFirstWaitingAsync()
            : await ReviewDispatcher.EnqueueAndDispatchSyntheticAsync(syntheticName);
        var name = _promptQueueCoordinator.GetWorkstreams()
            .Single(stream => stream.StableId == item.TargetWorkstreamStableId).DisplayName;
        BeginTranscriptTurn(CoordinatorThread, item.Text, NextReviewTimestamp());
        AppendText(CoordinatorThread, $"{name}: review coordinator is running. No provider is connected.");
        _reviewAgent = _agentThreadRegistry.GetOrCreateAgentThread(
            "review-live-" + Guid.NewGuid().ToString("N"), "review-agent-" + name,
            "review-agent", $"{name} running agent", "Controlled review activity", "Working",
            $"Controlled {name} agent activity", DateTimeOffset.Now.ToString("O"));
        _reviewAgent.IsCurrentBackgroundRun = true;
        _reviewAgent.WasObservedAsBackgroundTask = true;
        _agentThreadRegistry.EnsureAgentThreadTurnStarted(_reviewAgent);
        AppendText(_reviewAgent, $"{name}: review agent is running.");
        SyncThreadChip(_reviewAgent);
        UpdateAgentCardFromThread(_reviewAgent, syncBuckets: true);
        UpdateLeadAgent("Working", "", $"{name}: controlled review activity.");
        _leadAgent?.FireActivityPulse(SpinnerActivityKind.Thinking);
        _reviewAgent.SpinnerActivity.FireActivityPulse(SpinnerActivityKind.Thinking);
        RetainRunningWorkstreamPanels();
        SyncQueuePanel();
    }
}
