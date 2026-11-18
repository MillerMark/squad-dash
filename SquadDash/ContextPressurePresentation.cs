using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SquadDash;

internal sealed class ContextPressureIndicator : Button {
    internal const double TrackWidth = 72;
    internal Border Fill { get; } = new() { HorizontalAlignment = HorizontalAlignment.Left };
    internal ContextPressureResult? Pressure { get; private set; }
    private TextBlock? _label;
    private Grid? _track;

    public ContextPressureIndicator() {
        Padding = new Thickness(0);
        BorderThickness = new Thickness(0);
        Background = Brushes.Transparent;
        Foreground = Brushes.Transparent;
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _label = new TextBlock { Text = "Context:", Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        _label.SetResourceReference(TextBlock.ForegroundProperty, "BodyText");
        _label.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeBody");
        panel.Children.Add(_label);
        _track = new Grid { Width = TrackWidth, VerticalAlignment = VerticalAlignment.Center };
        _track.SetResourceReference(BackgroundProperty, "SubtleBorder");
        // Baseline offset: scale margin to position gauge at label baseline
        _track.Loaded += (s, e) => UpdateTrackBaseline();
        _label.Loaded += (s, e) => UpdateTrackBaseline();
        _track.Children.Add(Fill);
        panel.Children.Add(_track);
        Content = panel;
        AutomationProperties.SetAutomationId(this, "ContextPressureIndicator");
        
        // Override button template to remove hover background color
        var template = new ControlTemplate(typeof(ContextPressureIndicator));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.BorderThicknessProperty, new Thickness(0));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;
        Template = template;
    }
    
    private void UpdateTrackBaseline() {
        if (_label == null || _track == null) return;
        // Scale both height and baseline offset with font size
        double fontSize = _label.FontSize;
        // Height scales to approximately 35% of font size to remain proportional
        double trackHeight = fontSize * 0.35;
        _track.Height = trackHeight;
        Fill.Height = trackHeight;
        // Gauge is centered vertically like the label; offset it down from center to sit at the label's baseline
        // Baseline is typically around 25-30% from the bottom of the font height
        double baselineOffset = fontSize * -0.15;  // Negative margin to move gauge down from center
        _track.Margin = new Thickness(0, baselineOffset, 0, 0);
    }
    
    internal void UpdateLabel(double availableWidth) {
        if (_label == null) return;
        // If space is tight (less than 142 pixels), abbreviate
        if (availableWidth < 95) {
            _label.Text = "CTX:";
        } else {
            _label.Text = "Context:";
        }
    }

    internal void Update(WorkspaceConversationState state, ContextPressureResult result, DateTimeOffset now) {
        Pressure = result;
        Fill.Width = TrackWidth * result.Score / 100;
        Fill.Background = new SolidColorBrush(ContextPressurePolicy.FillColor(result.Score, key =>
            TryFindResource(key) switch { SolidColorBrush brush => brush.Color, Color color => color, _ => null }));
        var text = $"Workstream: {state.WorkstreamDisplayName ?? state.WorkstreamStableId} ({state.WorkstreamStableId}). " +
            $"Context pressure: {result.Band}, {result.Score:F1}%. " +
            $"Basis: {state.CompletedCoordinatorTurnCount ?? 0} completed coordinator turns; " +
            $"{Math.Max(0, (now - state.ContextBoundaryOriginAt!.Value).TotalDays):F1} days since context origin. " +
            "Advisory, not a context limit breach. " + result.Guidance;
        ToolTip = text;
        AutomationProperties.SetName(this, text);
        AutomationProperties.SetHelpText(this, text);
    }
}

internal sealed class ContextBoundaryVisual : Border {
    internal const string Explanation =
        "Everything above this line remains visible to you but is no longer included in AI context.";
    internal const string Help = Explanation +
        " Older transcript records remain selectable and are excluded from automatic AI context.";

    internal ContextBoundaryVisual() {
        Height = 18;
        var grid = new Grid();
        var fade = new Border {
            Background = new LinearGradientBrush(Colors.Transparent, Color.FromArgb(100, 128, 128, 128), 90),
            Margin = new Thickness(0, 0, 0, 2)
        };
        var line = new Border { Height = 2, VerticalAlignment = VerticalAlignment.Bottom };
        line.SetResourceReference(BackgroundProperty, "BodyText");
        grid.Children.Add(fade);
        grid.Children.Add(line);
        Child = grid;
        ToolTip = Help;
        AutomationProperties.SetName(this, "Context boundary. " + Help);
        AutomationProperties.SetHelpText(this, Help);
        AutomationProperties.SetAutomationId(this, "ContextBoundary");
    }
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}

/// <summary>A single visual anchor; the durable turn and boundary identity remain untouched.</summary>
internal sealed class ContextBoundaryPresentation {
    internal BlockUIContainer? Block { get; private set; }
    internal ContextBoundaryVisual? Visual => Block?.Child as ContextBoundaryVisual;
    internal string? BoundaryId { get; private set; }
    internal int TurnIndex { get; private set; } = -1;
    private FlowDocument? _document;

    internal void Update(FlowDocument document, WorkspaceConversationState state, Func<int, Block?> findTurnEnd) {
        var index = TranscriptConversationManager.FindContextBoundaryTurnIndex(state);
        if (index < 0) { Remove(); return; }
        if (_document == document && BoundaryId == state.ContextBoundaryId && Block?.Parent == document) {
            TurnIndex = index;
            return;
        }
        Remove();
        TurnIndex = index;
        BoundaryId = state.ContextBoundaryId;
        _document = document;
        var anchor = findTurnEnd(index);
        if (anchor?.Parent != document)
            return; // The scrollbar marker still exists; Jump hydrates the virtualized turn.
        Block = new BlockUIContainer(new ContextBoundaryVisual()) { Margin = new Thickness(0, 3, 0, 3) };
        document.Blocks.InsertAfter(anchor, Block);
    }

    internal void Remove() {
        if (Block?.Parent is FlowDocument document)
            document.Blocks.Remove(Block);
        Block = null;
        _document = null;
        BoundaryId = null;
        TurnIndex = -1;
    }
}

internal sealed class ContextBoundaryScrollAdorner(UIElement host) : Adorner(host) {
    internal double Fraction { get; private set; }
    internal Brush MarkerBrush { get; set; } = Brushes.White;
    internal const double MarkerHeight = 3;
    private Brush? _renderedBrush;
    internal void UpdatePosition(double fraction) {
        fraction = Math.Clamp(fraction, 0, 1);
        if (Math.Abs(Fraction - fraction) < 0.00001 && ReferenceEquals(_renderedBrush, MarkerBrush))
            return;
        Fraction = fraction;
        _renderedBrush = MarkerBrush;
        InvalidateVisual();
    }
    protected override void OnRender(DrawingContext drawingContext) {
        var height = AdornedElement.RenderSize.Height;
        var inset = SystemParameters.VerticalScrollBarButtonHeight;
        var y = inset + Math.Clamp(Fraction, 0, 1) * Math.Max(0, height - 2 * inset - MarkerHeight);
        drawingContext.DrawRectangle(MarkerBrush, null,
            new Rect(Math.Max(0, AdornedElement.RenderSize.Width - SystemParameters.VerticalScrollBarWidth),
                y, SystemParameters.VerticalScrollBarWidth, MarkerHeight));
    }
}
