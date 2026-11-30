using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace SquadDash;

internal sealed record TranscriptCardSectionHeadingMetrics(
    double FontSize,
    double Opacity,
    double TopSpacing,
    double BottomSpacing);

/// <summary>
/// Owns visual hierarchy for semantic headings inside transcript and plan cards. Metadata
/// prefixes, card titles, warnings, and button labels deliberately do not use this treatment.
/// </summary>
internal static class TranscriptCardSectionHeadingStyle
{
    internal const string FontScaleResourceKey = "TranscriptCardSectionHeadingFontScale";
    internal const string FontSizeResourceKey = "TranscriptCardSectionHeadingFontSize";
    internal const string EstimatedLineHeightScaleResourceKey =
        "TranscriptCardSectionHeadingEstimatedLineHeightScale";
    internal const string OpacityResourceKey = "TranscriptCardSectionHeadingOpacity";
    internal const string BottomSpacingResourceKey = "TranscriptCardSectionHeadingBottomSpacing";
    internal const string MarginResourceKey = "TranscriptCardSectionHeadingMargin";
    internal const string InsetMarginResourceKey = "TranscriptCardInsetSectionHeadingMargin";
    internal const string CollapsibleFontSizeResourceKey =
        "TranscriptCardCollapsibleHeadingFontSize";
    internal const string CollapsibleMarginResourceKey =
        "TranscriptCardCollapsibleHeadingMargin";

    private const double DefaultFontScale = 1.2;
    private const double DefaultContrastOpacity = 0.8;
    private const double DefaultEstimatedLineHeightScale = 1.2;
    private const double DefaultBottomSpacing = 3;

    internal static TranscriptCardSectionHeadingMetrics Measure(double bodyFontSize)
    {
        var normalizedBodyFontSize = Math.Max(1, bodyFontSize);
        var headingFontSize = normalizedBodyFontSize * ResolveDouble(
            FontScaleResourceKey,
            DefaultFontScale);
        var estimatedLineHeight = headingFontSize * ResolveDouble(
            EstimatedLineHeightScaleResourceKey,
            DefaultEstimatedLineHeightScale);
        return new TranscriptCardSectionHeadingMetrics(
            headingFontSize,
            ResolveDouble(OpacityResourceKey, DefaultContrastOpacity),
            estimatedLineHeight / 2,
            ResolveDouble(BottomSpacingResourceKey, DefaultBottomSpacing));
    }

    internal static void UpdateTranscriptScaledResources(
        ResourceDictionary resources,
        double bodyFontSize)
    {
        ArgumentNullException.ThrowIfNull(resources);
        var metrics = Measure(bodyFontSize);
        resources[FontSizeResourceKey] = metrics.FontSize;
        resources[MarginResourceKey] = new Thickness(
            0,
            metrics.TopSpacing,
            0,
            metrics.BottomSpacing);
        resources[InsetMarginResourceKey] = new Thickness(0, 0, 0, metrics.BottomSpacing);
        resources[CollapsibleFontSizeResourceKey] = Math.Max(1, bodyFontSize);
        resources[CollapsibleMarginResourceKey] = new Thickness(
            0,
            metrics.TopSpacing / 2,
            0,
            metrics.BottomSpacing);
    }

    internal static TextBlock Create(
        string text,
        double bodyFontSize,
        string foregroundResourceKey = "SubtleText",
        bool includeTopSpacing = true)
    {
        var metrics = Measure(bodyFontSize);
        var heading = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (Application.Current?.TryFindResource(FontSizeResourceKey) is double)
            heading.SetResourceReference(TextBlock.FontSizeProperty, FontSizeResourceKey);
        else
            heading.FontSize = metrics.FontSize;
        if (Application.Current?.TryFindResource(OpacityResourceKey) is double)
            heading.SetResourceReference(UIElement.OpacityProperty, OpacityResourceKey);
        else
            heading.Opacity = metrics.Opacity;
        var marginResourceKey = includeTopSpacing ? MarginResourceKey : InsetMarginResourceKey;
        if (Application.Current?.TryFindResource(marginResourceKey) is Thickness)
            heading.SetResourceReference(FrameworkElement.MarginProperty, marginResourceKey);
        else
            heading.Margin = new Thickness(
                0,
                includeTopSpacing ? metrics.TopSpacing : 0,
                0,
                metrics.BottomSpacing);
        heading.SetResourceReference(TextBlock.ForegroundProperty, foregroundResourceKey);
        return heading;
    }

    /// <summary>
    /// Applies the same resource-controlled hierarchy to cards outside the transcript.
    /// Their body font has a different owner, so the calculated values remain local.
    /// </summary>
    internal static TextBlock CreateForBodyFontSize(
        string text,
        double bodyFontSize,
        string foregroundResourceKey = "SubtleText",
        bool includeTopSpacing = true)
    {
        var metrics = Measure(bodyFontSize);
        var heading = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = metrics.FontSize,
            FontWeight = FontWeights.SemiBold,
            Opacity = metrics.Opacity,
            Margin = new Thickness(
                0,
                includeTopSpacing ? metrics.TopSpacing : 0,
                0,
                metrics.BottomSpacing),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, foregroundResourceKey);
        return heading;
    }

    internal static TextBlock CreateCollapsible(string text, double bodyFontSize)
    {
        var metrics = Measure(bodyFontSize);
        var heading = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (Application.Current?.TryFindResource(CollapsibleFontSizeResourceKey) is double)
            heading.SetResourceReference(TextBlock.FontSizeProperty, CollapsibleFontSizeResourceKey);
        else
            heading.FontSize = Math.Max(1, bodyFontSize);
        if (Application.Current?.TryFindResource(CollapsibleMarginResourceKey) is Thickness)
            heading.SetResourceReference(FrameworkElement.MarginProperty, CollapsibleMarginResourceKey);
        else
            heading.Margin = new Thickness(0, metrics.TopSpacing / 2, 0, metrics.BottomSpacing);
        heading.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
        return heading;
    }

    internal static TextBlock CreateCollapsibleForBodyFontSize(string text, double bodyFontSize)
    {
        var metrics = Measure(bodyFontSize);
        var heading = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = Math.Max(1, bodyFontSize),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, metrics.TopSpacing / 2, 0, metrics.BottomSpacing),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
        return heading;
    }

    internal static BlockUIContainer CreateFlowDocumentBlock(
        string text,
        double bodyFontSize,
        string foregroundResourceKey = "SubtleText",
        bool includeTopSpacing = true) =>
        new(Create(text, bodyFontSize, foregroundResourceKey, includeTopSpacing))
        {
            Margin = new Thickness(0),
        };

    private static double ResolveDouble(string resourceKey, double fallback) =>
        Application.Current?.TryFindResource(resourceKey) is double value
            ? value
            : fallback;
}
