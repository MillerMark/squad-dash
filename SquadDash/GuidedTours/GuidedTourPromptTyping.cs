using System.Windows.Controls;

namespace SquadDash.GuidedTours;

internal static class GuidedTourPromptTyping
{
    internal static bool TryInsertText(RichTextBox prompt, string expectedText, string text)
    {
        if (!string.Equals(prompt.GetPlainText(), expectedText, StringComparison.Ordinal))
            return false;

        if (text.Length == 0)
            return true;

        var regions = RichTextBoxExtensions.EnumerateEmbeddedRegions(prompt).ToList();
        var region = regions.FirstOrDefault(candidate => candidate.HasContentKeyboardFocus)
            ?? regions.FirstOrDefault(candidate => ReferenceEquals(candidate, EmbeddedCodeRegionBlock.ActiveRegion));
        if (region?.IsAttachedToHost() == true)
        {
            region.InsertHostText(text);
            return true;
        }

        prompt.SelectRange(expectedText.Length, 0);
        prompt.ReplaceSelection(text);
        prompt.SetCaretOffset(expectedText.Length + text.Length);

        // Settle conversion outside the insertion's change block. The next tick must see
        // the new region's serialization and keep its editor, rather than reload raw fences.
        while (EmbeddedCodeRegionManager.TryConvertNextFence(prompt)) { }
        EmbeddedCodeRegionManager.TryConvertOpenFence(prompt);
        return true;
    }
}
