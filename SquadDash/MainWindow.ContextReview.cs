using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SquadDash;

public partial class MainWindow {
    private SquadSdkProcess? _contextReviewProvider;
    private DateTimeOffset _contextReviewClock;

    private void InitializeContextReview() {
        var simulations = DeveloperMenuItem.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_Simulation"));
        var menu = new MenuItem { Header = "Context V1" };
        menu.SetResourceReference(MenuItem.ItemContainerStyleProperty, "ThemedMenuItemStyle");
        simulations.Items.Add(menu);
        if (WorkstreamReviewSession.Current is { } review) {
            if (!review.Scenario.StartsWith("Context", StringComparison.Ordinal))
                return;
            _contextReviewProvider = SquadSdkProcess.CreateContextReviewProvider(review);
            var clockPath = Path.Combine(review.StateRoot, "context-clock.json");
            _contextReviewClock = File.Exists(clockPath)
                ? JsonSerializer.Deserialize<DateTimeOffset>(File.ReadAllText(clockPath)) : WorkstreamReviewSession.ContextFixtureClock;
            ContextCommands.Clock = () => _contextReviewClock;
            ContextCommands.PrepareSessionAsync = (cwd, session, config) =>
                _contextReviewProvider.PrepareSessionAsync(cwd, session, config);
            ContextCommands.Committed += (target, saved, mutation) => _reviewControls?.SetStatus(
                $"{mutation} committed for {target.DisplayName}. Session: {saved.SessionId}. " +
                $"Boundary: {saved.ContextBoundaryId}. Stored coordinator turns: {saved.Turns.Count}.");
            var controls = new MenuItem { Header = "Review controls" };
            controls.Click += (_, _) => ShowWorkstreamReviewControls();
            menu.Items.Add(controls);
            Closed += async (_, _) => await _contextReviewProvider.DisposeAsync();
        }
        else {
            foreach (var (label, scenario) in new[] {
                ("Pressure", "ContextPressure"), ("Menu commands", "ContextMenus"),
                ("Boundary", "ContextBoundary"), ("Restart and failure", "ContextRestartFailure")
            }) {
                var item = new MenuItem { Header = label };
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

    private DateTimeOffset NextReviewTimestamp() {
        if (_contextReviewProvider is null)
            return DateTimeOffset.Now;
        _contextReviewClock = _contextReviewClock.AddSeconds(1);
        File.WriteAllText(Path.Combine(WorkstreamReviewSession.Current!.StateRoot, "context-clock.json"),
            JsonSerializer.Serialize(_contextReviewClock));
        return _contextReviewClock;
    }

    private async Task<bool> RunContextReviewActionAsync(WorkstreamReviewAction action) {
        if (action < WorkstreamReviewAction.ContextAdvanceAge)
            return false;
        var review = WorkstreamReviewSession.Current
            ?? throw new InvalidOperationException("Context controls require an isolated review.");
        ContextReviewProvider.Validate(review);
        var state = ViewedContextState ?? throw new InvalidOperationException("Select a workstream first.");
        switch (action) {
            case WorkstreamReviewAction.ContextAdvanceAge:
            case WorkstreamReviewAction.ContextAdvanceWeek:
                _contextReviewClock = _contextReviewClock.AddDays(
                    action == WorkstreamReviewAction.ContextAdvanceWeek ? 7 : 14);
                File.WriteAllText(Path.Combine(review.StateRoot, "context-clock.json"),
                    JsonSerializer.Serialize(_contextReviewClock));
                RefreshContextPresentation();
                break;
            case WorkstreamReviewAction.ContextTelemetry:
            case WorkstreamReviewAction.ContextInvalidateTelemetry:
                if (state.SessionId is null)
                    throw new InvalidOperationException("Freshen Context first to establish a real controlled provider session.");
                ContextPressureMonitor.Observe(state, new SquadSdkEvent {
                    Type = "context_usage", WorkstreamStableId = state.WorkstreamStableId, SessionId = state.SessionId,
                    WorkstreamContextBoundaryId = state.ContextBoundaryId,
                    WorkstreamContextRevision = ContextPressureMonitor.Revision(state.WorkstreamStableId!),
                    ContextTelemetryAt = _contextReviewClock.ToString("O"),
                    ContextTelemetryAvailable = action == WorkstreamReviewAction.ContextTelemetry,
                    RetainedTokens = 850, MaxContextWindowTokens = 1000
                });
                break;
            case WorkstreamReviewAction.ContextProviderFailure:
                File.WriteAllText(Path.Combine(review.StateRoot, "provider-failure"), "one-shot");
                _reviewControls?.SetStatus("Armed: next provider request fails. Use Freshen Context or Clear Transcript.");
                return true;
            case WorkstreamReviewAction.ContextStoreFailure:
                BeforeContextPersist = () => {
                    BeforeContextPersist = null;
                    throw new IOException("Controlled durable commit failure. Prior context remains unchanged.");
                };
                _reviewControls?.SetStatus("Armed: next durable context commit fails. Use Freshen Context or Clear Transcript.");
                return true;
            case WorkstreamReviewAction.ContextLightTheme:
                SwitchTheme("Light");
                break;
            case WorkstreamReviewAction.ContextDarkTheme:
                SwitchTheme("Dark");
                break;
            case WorkstreamReviewAction.ContextSend:
                await SendContextReviewInputAsync(review);
                return true;
        }
        _reviewControls?.SetStatus("Applied controlled input to production presentation. No external AI was contacted.");
        return true;
    }

    private async Task SendContextReviewInputAsync(WorkstreamReviewSession review) {
        if (!IsWorkstreamReviewIdle || _promptQueueCoordinator.RunningWorkstreamId is not null || ContextCommands.IsBusy)
            throw new InvalidOperationException("Finish current activity before sending the controlled input.");
        var target = CaptureViewedContextTarget() ?? throw new InvalidOperationException("Select a workstream.");
        var input = _reviewControls?.ContextInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(input))
            throw new InvalidOperationException("Enter the controlled review input.");
        using var lease = WorkspaceExecutionLease.TryAcquire(target.WorkspaceFolder)
            ?? throw new InvalidOperationException("Another operation owns this workspace.");
        await _conversationManager.WaitForPendingSavesAsync();
        await _conversationManager.LoadWorkstreamForExecutionAsync(target.WorkstreamId);
        var state = _conversationManager.ConversationState;
        if (state.SessionId is null)
            throw new InvalidOperationException("Freshen Context first to establish a controlled provider session.");
        var config = _conversationManager.ConversationStore.GetSessionConfigDirectory(target.WorkspaceFolder, target.WorkstreamId);
        var provider = _contextReviewProvider ?? throw new InvalidOperationException("The controlled provider is unavailable.");
        await provider.PrepareSessionAsync(target.WorkspaceFolder, state.SessionId, config);
        // This is the same automatic handoff builder used by production quick replies.
        var oldTurn = state.Turns.LastOrDefault(turn => !turn.IsSessionBoundary);
        var prompt = input;
        if (oldTurn is not null) {
            var section = new System.Windows.Documents.Section(
                new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(oldTurn.ResponseText)));
            var source = new TranscriptTurnView(CoordinatorThread, oldTurn.Prompt, oldTurn.StartedAt, section, []);
            source.ResponseTextBuilder.Append(oldTurn.ResponseText);
            prompt = _conversationManager.BuildQuickReplyHandoffContext(
                new TranscriptResponseEntry(source, 1, section), input, "Coordinator", "direct", null);
        }
        ContextPressureMonitor.BeginTurn(target.WorkstreamId);
        _contextReviewClock = _contextReviewClock.AddSeconds(1);
        BeginTranscriptTurn(CoordinatorThread, input, _contextReviewClock);
        await provider.RunPromptAsync(prompt, target.WorkspaceFolder, state.SessionId, config);
        AppendText(CoordinatorThread, "Controlled provider response received. No external AI was contacted.");
        FinalizeCurrentTurnResponse(CoordinatorThread);
        _contextReviewClock = _contextReviewClock.AddSeconds(1);
        _conversationManager.SaveCurrentTurnToConversation(_contextReviewClock, "context-review", completedProviderTurn: true);
        await _conversationManager.WaitForPendingSavesAsync();
        File.WriteAllText(Path.Combine(review.StateRoot, "context-clock.json"), JsonSerializer.Serialize(_contextReviewClock));
        OnViewedWorkstreamChanged();
        var record = File.ReadLines(Path.Combine(review.StateRoot, "context-requests.jsonl")).Last();
        using var request = JsonDocument.Parse(record);
        var outbound = request.RootElement.GetProperty("prompt").GetString() ?? "";
        var boundaryIndex = TranscriptConversationManager.FindContextBoundaryTurnIndex(state);
        var excluded = boundaryIndex >= 0 && !state.Turns.Take(boundaryIndex + 1)
            .Any(turn => !string.IsNullOrEmpty(turn.ResponseText) && outbound.Contains(turn.ResponseText, StringComparison.Ordinal));
        _reviewControls?.SetStatus($"Provider request completed; session {state.SessionId}. " +
            $"Stored records before send: {state.Turns.Count}. Pre-boundary response text excluded: {excluded}. " +
            "Captured request: " + Path.Combine(review.StateRoot, "context-requests.jsonl"));
    }
}
