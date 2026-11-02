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
    EmitOutput,
    CompleteCoordinator,
    CompleteAgent,
    ActivateCoordinator,
    QueueDraft,
    NoRecency,
    Exit
}

internal sealed class WorkstreamReviewControls : StackPanel {
    internal static IReadOnlyList<(WorkstreamReviewAction Action, string Label)> Commands { get; } = [
        (WorkstreamReviewAction.Reset, "Reset scenario"),
        (WorkstreamReviewAction.Reopen, "Save and reopen"),
        (WorkstreamReviewAction.StartA, "Start A activity"),
        (WorkstreamReviewAction.StartB, "Start B activity"),
        (WorkstreamReviewAction.EmitOutput, "Emit output"),
        (WorkstreamReviewAction.CompleteCoordinator, "Complete coordinator"),
        (WorkstreamReviewAction.CompleteAgent, "Complete agent and finalization"),
        (WorkstreamReviewAction.ActivateCoordinator, "Activate running coordinator"),
        (WorkstreamReviewAction.QueueDraft, "Queue active draft (held)"),
        (WorkstreamReviewAction.NoRecency, "No recency preset"),
        (WorkstreamReviewAction.Exit, "Exit simulation")
    ];

    private readonly TextBlock _status;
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
                "Queued prompts stay held. Close/reopen preserves this isolated profile.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        safety.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        Children.Add(safety);
        foreach (var (action, label) in Commands) {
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
