using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace SquadDash;

internal static class InlineRegionClipboard
{
    internal const string LanguageFormat = "SquadDash.InlineRegion.Language";

    internal static bool TryPaste(RichTextBox editor, PromptUndoHistory history, DataObjectPastingEventArgs e)
    {
        // Pasting bubbles from nested AvalonEdit controls too; those must keep their native paste.
        if (!ReferenceEquals(e.OriginalSource, editor) || e.IsDragDrop || editor.IsReadOnly
            || e.DataObject.GetData(LanguageFormat, autoConvert: false) is not string language
            || e.DataObject.GetData(DataFormats.UnicodeText) is not string text
            || !text.Contains('\r') && !text.Contains('\n'))
            return false;

        var paragraph = editor.Selection.Start.Paragraph;
        if (paragraph is null)
            return false;

        var paragraphText = RichTextBoxExtensions.GetParagraphText(paragraph);
        var localOffset = Normalize(new TextRange(paragraph.ContentStart, editor.Selection.Start).Text).Length;
        if (!IsEmptyLine(paragraphText, localOffset))
            return false;

        var document = editor.GetPlainText();
        var start = editor.GetSelectionStart();
        if (document.AsSpan(start, editor.GetSelectionLength()).IndexOfAnyExcept('\r', '\n') >= 0)
            return false;

        var precedingLines = document[..start].Split('\n');
        if (EmbeddedFenceDetector.FindOpenFenceWithNoClose(precedingLines) is not null)
            return false;

        e.CancelCommand();
        var literal = Normalize(text);
        history.RefreshSelection();
        history.CloseCoalescingWindow();
        editor.BeginChange();
        try
        {
            editor.ReplaceSelection(literal);
            editor.Selection.Select(editor.Selection.End, editor.Selection.End);
        }
        finally { editor.EndChange(); }
        history.PushSnapshot();
        history.CloseCoalescingWindow();

        // Commit the literal paste before formatting so one Undo removes only the fences.
        var end = editor.GetSelectionStart();
        var pastedText = editor.GetPlainText();
        var fenced = EmbeddedFenceDetector.BuildFencedText(literal, language);
        if (end < pastedText.Length && pastedText[end] != '\n')
            fenced += "\n";
        editor.BeginChange();
        try
        {
            editor.SelectRange(end - literal.Length, literal.Length);
            editor.ReplaceSelection(fenced);
            editor.Selection.Select(editor.Selection.End, editor.Selection.End);
        }
        finally { editor.EndChange(); }
        history.PushSnapshot();
        history.CloseCoalescingWindow();
        return true;
    }

    private static bool IsEmptyLine(string text, int offset)
    {
        var start = offset;
        while (start > 0 && text[start - 1] is not ('\r' or '\n'))
            start--;
        var end = offset;
        while (end < text.Length && text[end] is not ('\r' or '\n'))
            end++;
        return start == end;
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');
}
