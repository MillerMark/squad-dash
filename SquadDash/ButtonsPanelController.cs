using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace SquadDash;

internal sealed partial class ButtonsPanelController {
    private const double EmptyMinimumDockWidth = 185;
    private const double CaptionPaddingWidth = 30;
    private readonly StackPanel _listPanel;
    private readonly Action _newButton;
    private readonly Action<ButtonDefinition> _editButton;
    private readonly Action<ButtonDefinition> _deleteButton;
    private readonly Action<ButtonDefinition> _execute;

    internal ButtonsPanelViewModel ViewModel { get; } = new();
    internal Action ClearFilterAction { get; set; }
    internal Action<double>? DockWidthHintChanged { get; set; }

    internal ButtonsPanelController(StackPanel listPanel, FrameworkElement panel, TextBox filterBox,
        Action newButton, Action<ButtonDefinition> editButton,
        Action<ButtonDefinition> deleteButton, Action<ButtonDefinition> execute) {
        _listPanel = listPanel;
        _newButton = newButton;
        _editButton = editButton;
        _deleteButton = deleteButton;
        _execute = execute;
        InitializeReordering(panel);
        ClearFilterAction = () => filterBox.Clear();
        panel.ContextMenu = BuildContextMenu();
        // TextBox has a built-in menu that would otherwise hide the panel's New action.
        filterBox.ContextMenu = BuildContextMenu();
        panel.AddHandler(ContextMenuService.ContextMenuOpeningEvent,
            new ContextMenuEventHandler((_, e) => {
                FrameworkElement target = panel;
                for (var source = e.OriginalSource as DependencyObject; source is not null;) {
                    if (source is Button { Tag: ButtonDefinition } item) {
                        target = item;
                        break;
                    }
                    if (ReferenceEquals(source, panel)) break;
                    source = source is Visual ? VisualTreeHelper.GetParent(source)
                        : LogicalTreeHelper.GetParent(source);
                }
                // Also override native child menus (for example the scrollbar's Scroll Here).
                var menu = target.ContextMenu!;
                e.Handled = true;
                menu.PlacementTarget = target;
                menu.Placement = e.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint;
                menu.IsOpen = true;
            }), handledEventsToo: true);
    }

    internal void Refresh(IReadOnlyList<ButtonDefinition> buttons) {
        InvalidateReorder(dataChanged: true);
        ViewModel.Buttons = buttons;
        ViewModel.LoadError = null;
        Rebuild();
    }

    internal void SetFilter(string text) {
        InvalidateReorder();
        ViewModel.FilterText = text.Trim();
        Rebuild();
    }

    internal void ShowError(string message) {
        InvalidateReorder(dataChanged: true);
        ViewModel.Buttons = [];
        ViewModel.LoadError = message;
        Rebuild();
    }

    private void Rebuild() {
        if (_settling || _savingOrder) return;
        _listPanel.Children.Clear();
        if (ViewModel.LoadError is { } error) {
            var text = new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap };
            text.SetResourceReference(TextBlock.ForegroundProperty, "SystemErrorText");
            _listPanel.Children.Add(text);
            PublishDockWidthHint();
            return;
        }
        foreach (var definition in ViewModel.Buttons.OrderBy(item => item.SortOrder)) {
            if (!ButtonCaptionPresentation.Matches(definition.Content.Caption, ViewModel.FilterText))
                continue;
            _listPanel.Children.Add(BuildButton(definition));
        }
        if (_listPanel.Children.Count == 0 && ViewModel.FilterText.Length > 0) {
            _listPanel.Children.Add(FilterEmptyStateHelper.Build(ClearFilterAction));
        } else if (_listPanel.Children.Count == 0) {
            var empty = new TextBlock {
                Text = "Right-click to create a new button.",
                Margin = new Thickness(4, 8, 4, 4),
                TextWrapping = TextWrapping.Wrap
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
            _listPanel.Children.Add(empty);
        }
        PublishDockWidthHint();
    }

    internal Button BuildButton(ButtonDefinition definition) {
        var button = new Button {
            Content = ButtonCaptionPresentation.Render(definition.Content.Caption),
            Tag = definition,
            Margin = new Thickness(0, 4, 0, 0),
            Padding = new Thickness(2, 8, 2, 8),
            ClickMode = ClickMode.Release,
            ToolTip = string.IsNullOrEmpty(definition.Content.Tooltip) ? null : ToolTipHelper.MakeThemedToolTip(definition.Content.Tooltip),
            ContextMenu = BuildContextMenu(definition)
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "ThemedButtonStyle");
        button.SetResourceReference(Control.FontSizeProperty, "FontSizeNormal");
        ToolTipService.SetIsEnabled(button, true);
        WireReorderButton(button);
        button.Click += (_, e) => {
            e.Handled = true;
            RequestExecution(definition);
        };
        return button;
    }

    internal void RequestExecution(ButtonDefinition definition) {
        if (_settling || _savingOrder || _reorderGesture?.SuppressExecution == true) return;
        _execute(definition);
    }

    internal ContextMenu BuildContextMenu(ButtonDefinition? definition = null) {
        var menu = new ContextMenu();
        menu.SetResourceReference(FrameworkElement.StyleProperty, "ThemedContextMenuStyle");
        menu.SetResourceReference(Control.BackgroundProperty, "PopupSurface");
        menu.SetResourceReference(Control.ForegroundProperty, "LabelText");
        menu.SetResourceReference(Control.BorderBrushProperty, "InputBorder");
        Add("New button", _newButton);
        if (definition is not null) {
            var separator = new Separator();
            separator.SetResourceReference(FrameworkElement.StyleProperty, "ThemedSeparatorStyle");
            menu.Items.Add(separator);
            Add("Edit", () => _editButton(definition));
            Add("Delete", () => _deleteButton(definition));
            Add("Run", () => RequestExecution(definition));
        }
        return menu;

        void Add(string label, Action action) {
            var item = new MenuItem { Header = label };
            item.SetResourceReference(FrameworkElement.StyleProperty, "ThemedMenuItemStyle");
            item.Click += (_, e) => { e.Handled = true; action(); };
            menu.Items.Add(item);
        }
    }

    internal double? GetDockWidthHint() {
        var visibleButtons = _listPanel.Children.OfType<Button>().ToArray();
        if (visibleButtons.Length == 0)
            return EmptyMinimumDockWidth;
        var maxCaptionWidth = visibleButtons.Max(MeasureCaptionWidth);
        return Math.Ceiling(maxCaptionWidth + CaptionPaddingWidth);
    }

    private static double MeasureCaptionWidth(Button button) {
        if (button.Content is not TextBlock caption)
            return 0;
        // Measuring the live caption at infinity replaces its wrapped layout measurement.
        var probe = ButtonCaptionPresentation.Render(((ButtonDefinition)button.Tag).Content.Caption);
        probe.FontFamily = caption.FontFamily;
        probe.FontSize = caption.FontSize;
        probe.FontStyle = caption.FontStyle;
        probe.FontWeight = caption.FontWeight;
        probe.FontStretch = caption.FontStretch;
        probe.Language = caption.Language;
        probe.FlowDirection = caption.FlowDirection;
        TextOptions.SetTextFormattingMode(probe, TextOptions.GetTextFormattingMode(caption));
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private void PublishDockWidthHint() {
        if (DockWidthHintChanged is not null && GetDockWidthHint() is { } width)
            DockWidthHintChanged(width);
    }
}
