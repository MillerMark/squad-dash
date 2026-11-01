using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace SquadDash;

internal sealed record WorkstreamTargetPresentation(bool ShowGlyph, string ToolTip) {
    public static WorkstreamTargetPresentation For(PromptQueueItem item, string? executionId,
        IReadOnlyList<WorkstreamDescriptor> workstreams) {
        var target = workstreams.FirstOrDefault(stream => stream.StableId == item.TargetWorkstreamStableId);
        if (target is null)
            return new(item.TargetWorkstreamStableId != executionId,
                "This prompt's target workstream is missing. Restore it or explicitly retarget the prompt.");
        return new(item.TargetWorkstreamStableId != executionId,
            $"This prompt will run in the {target.DisplayName} workstream.");
    }

    public FrameworkElement CreateGlyph(Func<FrameworkElement> loadExactGlyph, TextBlock label) {
        var glyph = loadExactGlyph();
        glyph.SetBinding(FrameworkElement.HeightProperty, new Binding(nameof(TextBlock.FontSize)) { Source = label });
        glyph.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(TextBlock.FontSize)) { Source = label });
        glyph.Margin = new Thickness(0, 0, 5, 0);
        glyph.VerticalAlignment = VerticalAlignment.Center;
        ApplyTo(glyph);
        return glyph;
    }

    public void ApplyTo(FrameworkElement glyph) {
        glyph.Visibility = ShowGlyph ? Visibility.Visible : Visibility.Collapsed;
        glyph.ToolTip = ToolTip;
        glyph.Tag = this;
    }
}
