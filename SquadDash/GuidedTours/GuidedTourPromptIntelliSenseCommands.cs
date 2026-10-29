using System;
using System.Windows;
using System.Windows.Controls;

namespace SquadDash.GuidedTours;

internal static class GuidedTourPromptIntelliSenseCommands
{
    public static void Register(
        GuidedTourCommandRegistry registry,
        RichTextBox prompt,
        Action<string, int, string> setBuffer,
        Action<string, int> updateIntelliSense,
        Action<string> keepOpen)
    {
        registry.Register("ShowSlashIntelliSense", () =>
        {
            var current = prompt.GetPlainText();
            if (current.Length > 0 && current[0] != '/')
            {
                SquadDashTrace.Write(TraceCategory.UI,
                    "[TourIntelliSense] Cannot show slash commands in a non-slash prompt.");
                return;
            }

            FocusPrompt(prompt);
            if (current.Length == 0)
                setBuffer("/", 1, "tour-slash-intellisense");
            else
                prompt.SetCaretOffset(current.Length);

            updateIntelliSense(prompt.GetPlainText(), prompt.GetCaretOffset());
            keepOpen("slash");
        });

        registry.Register("ShowAtIntelliSense", () =>
        {
            var current = prompt.GetPlainText();
            FocusPrompt(prompt);
            if (!current.EndsWith('@'))
            {
                var newText = current + "@";
                setBuffer(newText, newText.Length, "tour-at-intellisense");
            }
            else
                prompt.SetCaretOffset(current.Length);

            updateIntelliSense(prompt.GetPlainText(), prompt.GetCaretOffset());
            keepOpen("at");
        });
    }

    private static void FocusPrompt(RichTextBox prompt)
    {
        // Tour navigation can own focus in another window or an embedded editor.
        if (Window.GetWindow(prompt) is { IsActive: false } owner)
            owner.Activate();
        prompt.Focus();
    }
}
