using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace SquadDash;

internal enum WorkstreamReviewAction {
    Reset,
    Reopen,
    StartA,
    StartB,
    DispatchFirstWaiting,
    EmitOutput,
    CompleteCoordinator,
    CompleteAgent,
    ActivateCoordinator,
    QueueDraft,
    NoRecency,
    Exit,
    ContextAdvanceAge,
    ContextAdvanceWeek,
    ContextTelemetry,
    ContextInvalidateTelemetry,
    ContextProviderFailure,
    ContextStoreFailure,
    ContextSend,
    ContextLightTheme,
    ContextDarkTheme
}

internal sealed class WorkstreamReviewControls : StackPanel {
    internal static IReadOnlyList<(WorkstreamReviewAction Action, string Label)> Commands { get; } = [
        (WorkstreamReviewAction.Reset, "Reset scenario"),
        (WorkstreamReviewAction.Reopen, "Save and reopen"),
        (WorkstreamReviewAction.StartA, "Enqueue and dispatch synthetic A"),
        (WorkstreamReviewAction.StartB, "Enqueue and dispatch synthetic B"),
        (WorkstreamReviewAction.DispatchFirstWaiting, "Dispatch first waiting queued item"),
        (WorkstreamReviewAction.EmitOutput, "Emit output"),
        (WorkstreamReviewAction.CompleteCoordinator, "Complete coordinator"),
        (WorkstreamReviewAction.CompleteAgent, "Complete agent and finalization"),
        (WorkstreamReviewAction.ActivateCoordinator, "Activate running coordinator"),
        (WorkstreamReviewAction.QueueDraft, "Queue active draft (held)"),
        (WorkstreamReviewAction.NoRecency, "No recency preset"),
        (WorkstreamReviewAction.Exit, "Exit simulation")
    ];

    private readonly TextBlock _status;
    internal TextBox ContextInput { get; } = new() { Text = "CONTEXT_REVIEW_AFTER", Margin = new Thickness(0, 4, 0, 4) };
    internal static IReadOnlyList<(WorkstreamReviewAction Action, string Label)> ContextCommands { get; } = [
        (WorkstreamReviewAction.ContextAdvanceWeek, "Advance controlled clock 7 days"),
        (WorkstreamReviewAction.ContextAdvanceAge, "Advance controlled clock 14 days"),
        (WorkstreamReviewAction.ContextTelemetry, "Exact token sample 85%"),
        (WorkstreamReviewAction.ContextInvalidateTelemetry, "Invalidate token sample"),
        (WorkstreamReviewAction.ContextProviderFailure, "Fail next provider replacement"),
        (WorkstreamReviewAction.ContextStoreFailure, "Fail next durable commit"),
        (WorkstreamReviewAction.ContextSend, "Send controlled input"),
        (WorkstreamReviewAction.ContextLightTheme, "Light theme"),
        (WorkstreamReviewAction.ContextDarkTheme, "Dark theme")
    ];
    public event Action<WorkstreamReviewAction>? CommandRequested;

    public WorkstreamReviewControls(string scenario) {
        Margin = new Thickness(12);
        var title = new TextBlock {
            Text = $"WORKSTREAM REVIEW: {scenario}",
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 8)
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        Children.Add(title);
        var safety = new TextBlock {
            Text = "Synthetic workspace only. Provider execution is disabled. " +
                "No automatic dispatch. Dispatch first waiting uses its stored target, not the viewed workstream, " +
                "and overrides only the review-only hold. A/B enqueue dedicated synthetic items. " +
                "Select Active Draft to finish editing a queued item before dispatch. " +
                "Complete coordinator, then agent and finalization, to remove the claimed item. " +
                "Close/reopen preserves this isolated profile.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        safety.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        Children.Add(safety);
        var context = scenario.StartsWith("Context", StringComparison.Ordinal);
        if (context) {
            safety.Text = "CONTEXT V1: isolated workspace and persistent local provider responder; no external AI. " +
                "Use the real Context indicator or Edit menu for Freshen/Clear. " +
                "Failures are injected before provider preparation or durable commit, never as successful UI states. " +
                "Save and reopen preserves actual state; Reset discards only this review profile.";
            Children.Add(ContextInput);
        }
        var commands = context ? System.Linq.Enumerable.Concat(ContextCommands, Commands) : Commands;
        foreach (var (action, label) in commands) {
            var button = new Button {
                Content = label,
                Tag = action,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 0, 2),
                Padding = new Thickness(8, 5, 8, 5)
            };
            button.Click += (_, _) => CommandRequested?.Invoke(action);
            Children.Add(button);
        }
        _status = new TextBlock {
            Text = "Idle. Choose a controlled action; no real AI is contacted.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        };
        _status.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        Children.Add(_status);
    }

    public void SetStatus(string text) => _status.Text = text;
}
