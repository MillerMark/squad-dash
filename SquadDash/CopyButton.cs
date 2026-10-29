using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;

namespace SquadDash;

public class CopyButton : Button
{
    private readonly DispatcherTimer _resetTimer;
    private readonly Popup _copiedPopup;
    private readonly TextBlock _feedbackText;
    private bool _isCopying;
    private int _feedbackGeneration;
    private string? _failureMessage;

    internal Func<string?>? CopyTextProvider { get; set; }
    internal Func<Task<ClipboardWriteResult>>? CopyAction { get; set; }

    public static readonly DependencyProperty CopyTooltipProperty =
        DependencyProperty.Register(
            nameof(CopyTooltip),
            typeof(string),
            typeof(CopyButton),
            new PropertyMetadata("Copy to clipboard", OnCopyTooltipChanged));

    public static readonly DependencyProperty FeedbackDurationProperty =
        DependencyProperty.Register(
            nameof(FeedbackDuration),
            typeof(TimeSpan),
            typeof(CopyButton),
            new PropertyMetadata(TimeSpan.FromSeconds(5), OnFeedbackDurationChanged));

    private static readonly DependencyPropertyKey IsCopiedPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsCopied),
            typeof(bool),
            typeof(CopyButton),
            new PropertyMetadata(false, OnIsCopiedChanged));

    public static readonly DependencyProperty IsCopiedProperty = IsCopiedPropertyKey.DependencyProperty;

    private static readonly DependencyPropertyKey IsCopyFailedPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsCopyFailed), typeof(bool), typeof(CopyButton),
            new PropertyMetadata(false, OnIsCopiedChanged));

    public static readonly DependencyProperty IsCopyFailedProperty = IsCopyFailedPropertyKey.DependencyProperty;

    public bool IsCopyFailed
    {
        get => (bool)GetValue(IsCopyFailedProperty);
        private set => SetValue(IsCopyFailedPropertyKey, value);
    }

    public string CopyTooltip
    {
        get => (string)GetValue(CopyTooltipProperty);
        set => SetValue(CopyTooltipProperty, value);
    }

    public TimeSpan FeedbackDuration
    {
        get => (TimeSpan)GetValue(FeedbackDurationProperty);
        set => SetValue(FeedbackDurationProperty, value);
    }

    public bool IsCopied
    {
        get => (bool)GetValue(IsCopiedProperty);
        private set => SetValue(IsCopiedPropertyKey, value);
    }

    public CopyButton()
    {
        // Keep icon-only copy actions tied to the application's live font scale even
        // when a caller replaces the implicit CopyButton style with a keyed style.
        SetResourceReference(FontSizeProperty, "FontSizeNormal");

        _feedbackText = new TextBlock
        {
            Text = "Copied.",
            MaxWidth = 420,
            TextWrapping = TextWrapping.Wrap
        };
        _feedbackText.SetResourceReference(TextBlock.ForegroundProperty, "ToolTipForeground");

        var popupBorder = new Border
        {
            Child = _feedbackText,
            Padding = new Thickness(6, 4, 6, 4),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            SnapsToDevicePixels = true
        };
        popupBorder.SetResourceReference(Border.BackgroundProperty, "InputSurface");
        popupBorder.SetResourceReference(Border.BorderBrushProperty, "InputBorder");

        _copiedPopup = new Popup
        {
            PlacementTarget = this,
            Placement = PlacementMode.Top,
            VerticalOffset = -4,
            StaysOpen = true,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Focusable = false,
            IsHitTestVisible = false,
            Child = popupBorder
        };

        _resetTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = FeedbackDuration
        };
        _resetTimer.Tick += (_, _) =>
        {
            DismissFeedback();
        };
        Unloaded += (_, _) =>
        {
            DismissFeedback();
        };
        UpdateVisualState();
    }

    protected override async void OnClick()
    {
        if (_isCopying)
            return;
        base.OnClick();
        await PerformCopyAsync();
    }

    internal async Task<ClipboardWriteResult> PerformCopyAsync()
    {
        if (_isCopying)
            return ClipboardWriteResult.Failure("Another copy is in progress. Please try again.");
        DismissFeedback();
        var generation = _feedbackGeneration;
        _isCopying = true;
        ClipboardWriteResult result;
        try
        {
            result = CopyAction is not null
                ? await CopyAction()
                : CopyTextProvider is not null
                    ? await ClipboardUtilities.SetTextAsync(CopyTextProvider())
                    : ClipboardWriteResult.Failure("No copy operation is available.");
        }
        catch (Exception ex) when (ClipboardWriteCoordinator.IsExpectedFailure(ex))
        {
            result = ClipboardWriteResult.Failure($"Copy failed: {ex.Message}");
        }
        finally
        {
            _isCopying = false;
        }
        if (generation != _feedbackGeneration)
            return result;
        _failureMessage = result.Succeeded ? null : result.Error ?? "Copy failed.";
        IsCopied = result.Succeeded;
        IsCopyFailed = !result.Succeeded;
        UpdateVisualState();
        _copiedPopup.IsOpen = false;
        _copiedPopup.IsOpen = IsLoaded;
        _resetTimer.Stop();
        _resetTimer.Interval = FeedbackDuration;
        _resetTimer.Start();
        return result;
    }

    /// <summary>
    /// Closes transient copied feedback and restores the copy icon. Sticky transcript
    /// actions call this as soon as their viewport scrolls so a detached Popup never
    /// appears to float independently from its code block.
    /// </summary>
    internal void DismissFeedback()
    {
        _feedbackGeneration++;
        _resetTimer.Stop();
        _copiedPopup.IsOpen = false;
        IsCopied = false;
        IsCopyFailed = false;
        _failureMessage = null;
        UpdateVisualState();
    }

    private static void OnCopyTooltipChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CopyButton button && !button.IsCopied && !button.IsCopyFailed)
            button.UpdateVisualState();
    }

    private static void OnFeedbackDurationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not CopyButton button)
            return;

        button._resetTimer.Interval = button.FeedbackDuration;
    }

    private static void OnIsCopiedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CopyButton button)
            button.UpdateVisualState();
    }

    private void UpdateVisualState()
    {
        _feedbackText.Text = IsCopyFailed ? _failureMessage : "Copied.";
        _feedbackText.FontWeight = IsCopyFailed ? FontWeights.Bold : FontWeights.Normal;
        _feedbackText.SetResourceReference(TextBlock.ForegroundProperty,
            IsCopyFailed ? "AbortButtonText" : "ToolTipForeground");
        if (IsCopyFailed)
        {
            var hint = new TextBlock
            {
                Text = _failureMessage,
                FontWeight = FontWeights.Bold,
                MaxWidth = 420,
                TextWrapping = TextWrapping.Wrap
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "AbortButtonText");
            ToolTip = hint;
        }
        else
            ToolTip = IsCopied ? "Copied." : CopyTooltip;

        var resourceKey = IsCopyFailed ? "CopyFailedFeedback" : IsCopied ? "CopiedFeedback" : "CopyButton";
        var icon = TryFindResource(resourceKey);
        var application = Application.Current;
        if (icon is null && application?.Dispatcher.CheckAccess() == true)
            icon = application.TryFindResource(resourceKey);
        if (icon is FrameworkElement iconElement)
        {
            var fontSizeBinding = new Binding(nameof(FontSize)) { Source = this };
            BindingOperations.SetBinding(iconElement, FrameworkElement.WidthProperty, fontSizeBinding);
            BindingOperations.SetBinding(
                iconElement,
                FrameworkElement.HeightProperty,
                new Binding(nameof(FontSize)) { Source = this });
        }
        if (icon is null && IsCopyFailed)
        {
            var failureIcon = new TextBlock { Text = "X", FontWeight = FontWeights.Bold };
            failureIcon.SetResourceReference(TextBlock.ForegroundProperty, "AbortButtonText");
            icon = failureIcon;
        }
        Content = icon ?? (IsCopied ? "✔" : "⧉");
    }
}
