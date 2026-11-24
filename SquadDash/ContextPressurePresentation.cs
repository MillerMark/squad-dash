using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SquadDash;

internal sealed class ContextPressureIndicator : Button {
    internal Border Fill { get; } = new() { 
        Name = "ContextPressureFill",
        Width = 0,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Stretch
    };
    internal ContextPressureResult? Pressure { get; private set; }
    private readonly TextBlock _label;
    private readonly Grid _track;
    
    // Reference to the Ctx label for coordinated visibility
    internal TextBlock? CtxLabel { get; set; }

    public ContextPressureIndicator() {
        Padding = new Thickness(0, 0, 10, 0);
        BorderThickness = new Thickness(0);
        Background = Brushes.Transparent;
        Foreground = Brushes.Transparent;
        VerticalAlignment = VerticalAlignment.Stretch;
        // Overlay the track and hidden label so they share the same line metrics.
        var panel = new Grid {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _track = new Grid {
            Name = "ContextPressureTrack",
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _track.SetResourceReference(Panel.BackgroundProperty, "SubtleBorder");
        _track.SizeChanged += (_, _) => UpdateFillWidth();
        // Hidden (not Collapsed) preserves the title text's line metrics without
        // drawing a label. The bottom of the gauge sits on that text baseline.
        _label = new TextBlock { Text = "Ag", Visibility = Visibility.Hidden };
        _label.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeBody");
        _label.SizeChanged += (_, _) => UpdateTrackBaseline();
        _label.Loaded += (_, _) => UpdateTrackBaseline();
        panel.Children.Add(_label);
        _track.Children.Add(Fill);
        panel.Children.Add(_track);
        Content = panel;
        AutomationProperties.SetAutomationId(this, "ContextPressureIndicator");
        
        // Override button template to remove hover background color and stretch to fill available space
        var template = new ControlTemplate(typeof(ContextPressureIndicator));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.BorderThicknessProperty, new Thickness(0));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        border.SetValue(VerticalAlignmentProperty, VerticalAlignment.Stretch);
        border.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;
        Template = template;
        
        // Configure context menu with themed styling
        var menu = new ContextMenu();
        menu.SetResourceReference(StyleProperty, "ThemedContextMenuStyle");
        var refreshItem = new MenuItem { Header = "Refresh context" };
        refreshItem.SetResourceReference(StyleProperty, "ThemedMenuItemStyle");
        menu.Items.Add(refreshItem);
        ContextMenu = menu;
    }
    
    private void UpdateTrackBaseline() {
        // Preserve the 122-DIP track at the largest system font (13 * 1.6).
        _track.Width = 122 * _label.FontSize / 20.8;
        double trackHeight = _label.FontSize * 0.35;
        _track.Height = trackHeight;
        _track.Margin = new Thickness(0, Math.Max(0, _label.BaselineOffset - trackHeight), 0, 0);
    }

    private void UpdateFillWidth() =>
        Fill.Width = _track.ActualWidth * (Pressure?.Score ?? 0) / 100;

    internal void Update(WorkspaceConversationState state, ContextPressureResult result, DateTimeOffset now) {
        Pressure = result;
        UpdateFillWidth();
        Fill.Background = new SolidColorBrush(ContextPressurePolicy.FillColor(result.Score, key =>
            TryFindResource(key) switch { SolidColorBrush brush => brush.Color, Color color => color, _ => null }));
        
        // Build structured tooltip with title and formatted content
        var tooltipPanel = new StackPanel { Orientation = Orientation.Vertical };
        
        // Title: "Context Pressure"
        var title = new TextBlock { Text = "Context Pressure", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 8) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "BodyText");
        title.FontSize = title.FontSize * 1.2;
        tooltipPanel.Children.Add(title);
        
        // Workstream
        var wsPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var wsLabel = new TextBlock { Text = "Workstream:", Margin = new Thickness(0, 0, 8, 0) };
        wsLabel.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        var wsData = new TextBlock { Text = state.WorkstreamDisplayName ?? state.WorkstreamStableId };
        wsData.SetResourceReference(TextBlock.ForegroundProperty, "ImportantText");
        wsPanel.Children.Add(wsLabel);
        wsPanel.Children.Add(wsData);
        tooltipPanel.Children.Add(wsPanel);
        
        // Context Pressure Band and Score
        var pressurePanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var pressureLabel = new TextBlock { Text = "Pressure:", Margin = new Thickness(0, 0, 8, 0) };
        pressureLabel.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        var pressureData = new TextBlock { Text = $"{result.Band}, {result.Score:F1}%" };
        pressureData.SetResourceReference(TextBlock.ForegroundProperty, "ImportantText");
        pressurePanel.Children.Add(pressureLabel);
        pressurePanel.Children.Add(pressureData);
        tooltipPanel.Children.Add(pressurePanel);
        
        // Basis: Completed coordinator turns
        var turnsPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var turnsLabel = new TextBlock { Text = "Completed Turns:", Margin = new Thickness(0, 0, 8, 0) };
        turnsLabel.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        var turnsData = new TextBlock { Text = $"{state.CompletedCoordinatorTurnCount ?? 0}" };
        turnsData.SetResourceReference(TextBlock.ForegroundProperty, "ImportantText");
        turnsPanel.Children.Add(turnsLabel);
        turnsPanel.Children.Add(turnsData);
        tooltipPanel.Children.Add(turnsPanel);
        
        // Days since context origin
        var daysPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var daysLabel = new TextBlock { Text = "Days Since Origin:", Margin = new Thickness(0, 0, 8, 0) };
        daysLabel.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        var daysData = new TextBlock { Text = $"{Math.Max(0, (now - state.ContextBoundaryOriginAt!.Value).TotalDays):F1}" };
        daysData.SetResourceReference(TextBlock.ForegroundProperty, "ImportantText");
        daysPanel.Children.Add(daysLabel);
        daysPanel.Children.Add(daysData);
        tooltipPanel.Children.Add(daysPanel);
        
        // Advisory text
        var advisoryText = new TextBlock { Text = "Advisory, not a context limit breach.", Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
        advisoryText.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
        tooltipPanel.Children.Add(advisoryText);
        
        // Guidance
        var guidanceText = new TextBlock { Text = result.Guidance, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
        guidanceText.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
        tooltipPanel.Children.Add(guidanceText);
        
        var tooltip = new ToolTip { Content = tooltipPanel, Padding = new Thickness(12), BorderThickness = new Thickness(1) };
        tooltip.SetResourceReference(Control.BackgroundProperty, "InputSurface");
        tooltip.SetResourceReference(Control.BorderBrushProperty, "InputBorder");
        ToolTip = tooltip;
        
        // Plain text for accessibility
        var plainText = $"Context Pressure. Workstream: {state.WorkstreamDisplayName ?? state.WorkstreamStableId}. " +
            $"Pressure: {result.Band}, {result.Score:F1}%. " +
            $"Completed turns: {state.CompletedCoordinatorTurnCount ?? 0}. " +
            $"Days since origin: {Math.Max(0, (now - state.ContextBoundaryOriginAt!.Value).TotalDays):F1}. " +
            $"Advisory, not a context limit breach. {result.Guidance}";
        AutomationProperties.SetName(this, plainText);
        AutomationProperties.SetHelpText(this, plainText);
    }
    
    /// <summary>
    /// Updates visibility of the context indicator and Ctx label based on available space.
    /// Both are hidden when space is insufficient to prevent Ctx from overlapping the search box.
    /// </summary>
    internal void UpdateResponsiveVisibility(double availableWidth) {
        // At large font sizes, need more clearance. Conservative threshold to ensure no overlap.
        const double minRequiredWidth = 350; // Minimum width needed for Ctx label + indicator + search box clearance
        
        bool shouldBeVisible = availableWidth >= minRequiredWidth;
        Visibility newVisibility = shouldBeVisible ? Visibility.Visible : Visibility.Collapsed;
        
        // Hide/show indicator
        if (Visibility != newVisibility) {
            Visibility = newVisibility;
        }
        
        // Hide/show Ctx label in sync
        if (CtxLabel != null && CtxLabel.Visibility != newVisibility) {
            CtxLabel.Visibility = newVisibility;
        }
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
        var fade = new Border { Margin = new Thickness(0, 0, 0, 2) };
        fade.SetResourceReference(BackgroundProperty, "FreshContextGradient");
        var line = new Border { Height = 2, VerticalAlignment = VerticalAlignment.Bottom };
        line.SetResourceReference(BackgroundProperty, "PriorityLow");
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
    // Use the fresh green color (#50BA55) for consistency with context boundary visual
    internal Brush MarkerBrush { get; set; } = new SolidColorBrush(Color.FromRgb(80, 186, 85));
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
        // Create gradient from transparent to 50% opacity green for smooth fade effect
        var solidBrush = MarkerBrush as SolidColorBrush ?? new SolidColorBrush(Color.FromRgb(80, 186, 85));
        var gradientBrush = new LinearGradientBrush(
            Color.FromArgb(0, solidBrush.Color.R, solidBrush.Color.G, solidBrush.Color.B),
            Color.FromArgb(128, solidBrush.Color.R, solidBrush.Color.G, solidBrush.Color.B),
            90);
        drawingContext.DrawRectangle(gradientBrush, null,
            new Rect(Math.Max(0, AdornedElement.RenderSize.Width - SystemParameters.VerticalScrollBarWidth),
                y, SystemParameters.VerticalScrollBarWidth, MarkerHeight));
    }
}
