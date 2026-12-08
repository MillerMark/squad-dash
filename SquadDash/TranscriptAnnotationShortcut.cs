using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SquadDash;

internal static class TranscriptAnnotationShortcut
{
    internal const int MaxAttachmentsPerPrompt = 20;

    internal static void RegisterPasteCommandHandlers(
        UIElement scope,
        Func<RichTextBox, bool> isTranscript,
        Func<RichTextBox, string, bool> startAnnotation)
    {
        // Transcript boxes are read-only, so native Paste would otherwise be disabled.
        CommandManager.AddPreviewCanExecuteHandler(scope, (_, e) =>
        {
            if (e.Command == ApplicationCommands.Paste &&
                CanPaste(e.OriginalSource as RichTextBox, isTranscript))
            {
                e.CanExecute = true;
                e.Handled = true;
            }
        });
        CommandManager.AddPreviewExecutedHandler(scope, (_, e) =>
        {
            if (e.Command == ApplicationCommands.Paste &&
                TryPaste(e.OriginalSource as RichTextBox, isTranscript, startAnnotation))
                e.Handled = true;
        });
    }

    internal static bool TryPaste(
        RichTextBox? transcript,
        Func<RichTextBox, bool> isTranscript,
        Func<RichTextBox, string, bool> startAnnotation)
    {
        if (transcript is null || !CanPaste(transcript, isTranscript))
            return false;

        return startAnnotation(transcript, Clipboard.GetText());
    }

    private static bool CanPaste(RichTextBox? transcript, Func<RichTextBox, bool> isTranscript) =>
        transcript is { IsEnabled: true } && isTranscript(transcript) &&
        !transcript.Selection.IsEmpty && Clipboard.ContainsText();

    internal static bool TryStart(
        RichTextBox? transcript,
        string? typedText,
        bool startDictation,
        Func<RichTextBox, FollowUpAttachment?> ensureAttachment,
        Action<FollowUpAttachment, string?, bool> openEditor,
        bool isPaste = false)
    {
        // A paste command can explicitly target the transcript while its menu has focus.
        if (transcript is null || (!isPaste && !transcript.IsKeyboardFocusWithin) || transcript.Selection.IsEmpty)
            return false;
        if (!startDictation && (string.IsNullOrEmpty(typedText) || (!isPaste && typedText.All(char.IsControl))))
            return false;
        if (ensureAttachment(transcript) is not { } attachment)
            return false;

        openEditor(attachment, typedText, startDictation);
        return true;
    }

    internal static FollowUpAttachment? EnsureAttachment(
        List<FollowUpAttachment> attachments, FollowUpAttachment attachment) =>
        EnsureAttachment(attachments, attachment, out _);

    internal static FollowUpAttachment? EnsureAttachment(
        List<FollowUpAttachment> attachments, FollowUpAttachment attachment, out bool wasAdded)
    {
        wasAdded = false;
        var existing = attachments.FirstOrDefault(item => item.TranscriptQuote == attachment.TranscriptQuote);
        if (existing is not null)
            return existing;
        if (attachments.Count >= TranscriptAnnotationShortcut.MaxAttachmentsPerPrompt)
            return null;

        attachments.Add(attachment);
        wasAdded = true;
        return attachment;
    }
}
