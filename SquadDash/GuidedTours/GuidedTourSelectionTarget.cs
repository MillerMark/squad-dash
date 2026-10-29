using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;

namespace SquadDash.GuidedTours;

internal static class GuidedTourSelectionTarget
{
    internal static bool TryParse(string targetId, out string baseName, out int padding)
    {
        int selectionIndex = targetId.IndexOf(":selection", StringComparison.OrdinalIgnoreCase);
        baseName = targetId;
        padding = 0;
        if (selectionIndex <= 0)
            return false;

        baseName = targetId[..selectionIndex];
        string suffix = targetId[(selectionIndex + ":selection".Length)..].Trim();
        if (suffix.StartsWith("+", StringComparison.Ordinal) &&
            int.TryParse(suffix[1..], out int parsed))
            padding = Math.Max(0, parsed);
        return true;
    }

    /// <summary>Returns selection bounds in screen DIPs, with +N padding in editor-local DIPs.</summary>
    internal static Rect ComputeScreenRect(TextBoxBase editor, int padding)
        => ComputeScreenRect(editor, ComputeLocalRect(editor), padding);

    internal static Rect ComputeScreenRect(FrameworkElement editor, Rect localRect, int padding)
    {
        if (localRect.IsEmpty || localRect.Height <= 0)
            return Rect.Empty;

        localRect.Inflate(Math.Max(0, padding), Math.Max(0, padding));
        Rect screenRect = Rect.Empty;
        foreach (Point corner in new[] { localRect.TopLeft, localRect.TopRight, localRect.BottomLeft, localRect.BottomRight })
            screenRect.Union(DpiHelper.PhysicalToLogical(editor, editor.PointToScreen(corner)));
        return screenRect;
    }

    internal static Rect ComputeLocalRect(TextBoxBase editor)
    {
        switch (editor)
        {
            case RichTextBox richTextBox:
                return ComputeRichTextRect(richTextBox);
            case TextBox textBox:
                if (textBox.SelectionLength == 0)
                    return CaretRect(textBox.GetRectFromCharacterIndex(textBox.CaretIndex));

                Rect bounds = Rect.Empty;
                int end = textBox.SelectionStart + textBox.SelectionLength;
                for (int index = textBox.SelectionStart; index < end; index++)
                {
                    bounds.Union(textBox.GetRectFromCharacterIndex(index));
                    bounds.Union(textBox.GetRectFromCharacterIndex(index, trailingEdge: true));
                }
                return bounds;
            default:
                return Rect.Empty;
        }
    }

    private static Rect ComputeRichTextRect(RichTextBox editor)
    {
        if (editor.Selection.IsEmpty)
        {
            TextPointer caret = editor.CaretPosition;
            return CaretRect(caret.GetCharacterRect(caret.LogicalDirection));
        }

        // Native pointers avoid mixing FlowDocument symbols with serialized prompt offsets.
        TextPointer start = editor.Selection.Start;
        TextPointer end = editor.Selection.End;
        Rect bounds = start.GetCharacterRect(LogicalDirection.Forward);
        bounds.Union(end.GetCharacterRect(LogicalDirection.Backward));
        for (TextPointer? position = start.GetNextInsertionPosition(LogicalDirection.Forward);
             position is not null && position.CompareTo(end) < 0;
             position = position.GetNextInsertionPosition(LogicalDirection.Forward))
        {
            // Both affinities include the two visual edges at a wrap/paragraph boundary.
            bounds.Union(position.GetCharacterRect(LogicalDirection.Backward));
            bounds.Union(position.GetCharacterRect(LogicalDirection.Forward));
        }
        return bounds;
    }

    private static Rect CaretRect(Rect rect)
    {
        if (!rect.IsEmpty && rect.Height > 0)
            rect.Width = Math.Max(1, rect.Width);
        return rect;
    }
}
