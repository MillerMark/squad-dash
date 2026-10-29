using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using ICSharpCode.AvalonEdit;

namespace SquadDash.GuidedTours;

internal static class GuidedTourInlineRegionTarget
{
    internal const string Suffix = "FirstInlineRegion";

    internal static bool TryParse(string targetId, out string baseName)
    {
        int colon = targetId.IndexOf(':');
        baseName = targetId;
        if (colon <= 0 || !targetId[(colon + 1)..].Trim().Equals(Suffix, StringComparison.OrdinalIgnoreCase))
            return false;

        baseName = targetId[..colon];
        return true;
    }

    internal static Rect ComputeScreenRect(RichTextBox editor) =>
        GuidedTourSelectionTarget.ComputeScreenRect(editor, ComputeLocalRect(editor), 0);

    /// <summary>
    /// Region chrome supplies top, bottom and left; the longest rendered code segment supplies right.
    /// Returns editor-local DIPs, or Empty to request the controller's normal base-element fallback.
    /// </summary>
    internal static Rect ComputeLocalRect(RichTextBox editor)
    {
        var region = editor.Document.Blocks.OfType<BlockUIContainer>()
            .Select(block => block.Child).OfType<EmbeddedCodeRegionBlock>().FirstOrDefault();
        if (region is null || region.IsDisposed || region.ActualHeight <= 0 ||
            !region.IsDescendantOf(editor))
            return Rect.Empty;

        var codeEditor = VisualTreeSearch.FindChild<TextEditor>(region);
        if (codeEditor is null)
            return Rect.Empty;

        var textView = codeEditor.TextArea.TextView;
        if (textView.ActualWidth <= 0 || textView.ActualHeight <= 0)
            return Rect.Empty;

        textView.EnsureVisualLines();
        double right = 0;
        // Construct off-viewport lines too: scrolling must not change which line is longest.
        for (var line = codeEditor.Document.GetLineByNumber(1); line is not null;)
        {
            var visualLine = textView.GetOrConstructVisualLine(line);
            foreach (var segment in visualLine.TextLines)
                right = Math.Max(right, segment.Start + segment.WidthIncludingTrailingWhitespace);
            line = visualLine.LastDocumentLine.NextLine;
        }

        double regionRight = textView.TranslatePoint(
            new Point(right - textView.ScrollOffset.X, 0), region).X;
        if (regionRight <= 0)
            return Rect.Empty;

        return region.TransformToAncestor(editor).TransformBounds(
            new Rect(0, 0, regionRight, region.ActualHeight));
    }
}
