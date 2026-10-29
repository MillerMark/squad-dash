using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;

namespace SquadDash.Tests;

[TestFixture, Apartment(ApartmentState.STA), NonParallelizable]
internal sealed class InlineRegionClipboardTests
{
    [TestCase("\n", "")]
    [TestCase("\r\n", "csharp")]
    [TestCase("\r", "csharp")]
    public void HostPaste_TaggedMultilineOnEmptyLine_WrapsWithLanguage_AndCreatesTwoUndoSteps(
        string newline,
        string language)
    {
        using var host = new InlineClipboardHost("prefix\n\nsuffix");
        host.Editor.SetCaretOffset("prefix\n".Length);
        host.SetClipboardText("one" + newline + "two", includeLanguage: true, language);
        var edits = new List<string>();
        host.Editor.TextChanged += (_, _) => edits.Add(host.Editor.GetPlainText());

        host.PasteInto(host.Editor);

        var expectedFence = EmbeddedFenceDetector.BuildFencedText("one\ntwo", language);
        Assert.Multiple(() =>
        {
            Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\n" + expectedFence + "\nsuffix"));
            Assert.That(host.InlinePasteCount, Is.EqualTo(1));
            Assert.That(host.FallbackPasteCount, Is.EqualTo(0));
            Assert.That(host.History.Count, Is.EqualTo(3));
            Assert.That(edits, Is.EqualTo(new[]
            {
                "prefix\none\ntwo\nsuffix",
                "prefix\n" + expectedFence + "\nsuffix",
            }));
        });

        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\none\ntwo\nsuffix"));
        Assert.That(host.Editor.GetCaretOffset(), Is.EqualTo("prefix\none\ntwo".Length));
        Assert.That(host.Editor.GetSelectionLength(), Is.Zero);
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\n\nsuffix"));
        Assert.That(host.Editor.GetCaretOffset(), Is.EqualTo("prefix\n".Length));
        Assert.That(host.History.Redo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\none\ntwo\nsuffix"));
        Assert.That(host.History.Redo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\n" + expectedFence + "\nsuffix"));

        host.Editor.ReplaceSelection("!");
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\n" + expectedFence + "\nsuffix"));
    }

    [TestCase("   ", 1)]
    [TestCase("prefix", 6)]
    [TestCase("suffix", 0)]
    [TestCase("before after", 7)]
    public void HostPaste_TaggedMultilineOnNonemptyLine_DoesNotWrap(string line, int offset)
    {
        using var host = new InlineClipboardHost("prefix\n" + line + "\nsuffix");
        host.Editor.SetCaretOffset("prefix\n".Length + offset);
        host.SetClipboardText("one\r\ntwo", includeLanguage: true, language: "csharp");

        host.PasteInto(host.Editor);

        Assert.Multiple(() =>
        {
            Assert.That(host.InlinePasteCount, Is.EqualTo(0));
            Assert.That(host.FallbackPasteCount, Is.EqualTo(1));
            Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\n" + line[..offset] + "one\ntwo" + line[offset..] + "\nsuffix"));
        });
    }

    [TestCase("")]
    [TestCase("before  after")]
    public void HostPaste_TaggedSingleLine_DoesNotWrap(string initial)
    {
        using var host = new InlineClipboardHost(initial);
        var offset = initial.Length == 0 ? 0 : "before ".Length;
        host.Editor.SetCaretOffset(offset);
        host.SetClipboardText("single-line", includeLanguage: true, language: "csharp");

        host.PasteInto(host.Editor);

        Assert.Multiple(() =>
        {
            Assert.That(host.InlinePasteCount, Is.EqualTo(0));
            Assert.That(host.FallbackPasteCount, Is.EqualTo(1));
            Assert.That(host.Editor.GetPlainText(), Is.EqualTo(initial[..offset] + "single-line" + initial[offset..]));
        });
    }

    [TestCase("one\r\ntwo", "one\ntwo")]
    [TestCase("```csharp\r\ncode\r\n```", "```csharp\ncode\n```")]
    public void HostPaste_UntaggedClipboard_DoesNotWrap(string text, string expected)
    {
        using var host = new InlineClipboardHost();
        host.SetClipboardText(text, includeLanguage: false, language: null);

        host.PasteInto(host.Editor);

        Assert.Multiple(() =>
        {
            Assert.That(host.InlinePasteCount, Is.EqualTo(0));
            Assert.That(host.FallbackPasteCount, Is.EqualTo(1));
            Assert.That(host.Editor.GetPlainText(), Is.EqualTo(expected));
        });
    }

    [Test]
    public void HostPaste_TaggedMultilineInsideUnmatchedFence_DoesNotWrap()
    {
        using var host = new InlineClipboardHost("```csharp\nx = 1\n");
        host.Editor.SetCaretOffset(host.Editor.GetTextLength());
        host.SetClipboardText("one\r\ntwo", includeLanguage: true, language: "csharp");

        host.PasteInto(host.Editor);

        Assert.Multiple(() =>
        {
            Assert.That(host.InlinePasteCount, Is.EqualTo(0));
            Assert.That(host.FallbackPasteCount, Is.EqualTo(1));
            Assert.That(host.Editor.GetPlainText(), Is.EqualTo("```csharp\nx = 1\none\ntwo"));
        });
    }

    [Test]
    public void RegionCopy_StampsLanguageMetadata_AndKeepsLiteralClipboardText()
    {
        using var host = new InlineClipboardHost("```csharp\nline one\nline two\n```", convertAllFences: true, useSystemClipboard: true);
        var region = host.GetSingleRegion();
        var editor = host.GetRegionEditor(region);
        editor.Select(0, editor.Text.Length);

        host.ExecuteEditorCommand(editor, ApplicationCommands.Copy);
        var data = host.GetClipboardDataObject();

        Assert.Multiple(() =>
        {
            Assert.That(data.GetData(InlineRegionClipboard.LanguageFormat, autoConvert: false), Is.EqualTo("csharp"));
            Assert.That(NormalizeLineEndings(data.GetData(DataFormats.UnicodeText) as string), Is.EqualTo("line one\nline two"));
        });
    }

    [Test]
    public void RegionCut_StampsEmptyLanguageMetadata_AndRemovesSelectedText()
    {
        using var host = new InlineClipboardHost("```\nline one\nline two\n```", convertAllFences: true, useSystemClipboard: true);
        var region = host.GetSingleRegion();
        var editor = host.GetRegionEditor(region);
        editor.Select(0, editor.Text.Length);

        host.ExecuteEditorCommand(editor, ApplicationCommands.Cut);
        var data = host.GetClipboardDataObject();

        Assert.Multiple(() =>
        {
            Assert.That(data.GetData(InlineRegionClipboard.LanguageFormat, autoConvert: false), Is.EqualTo(string.Empty));
            Assert.That(NormalizeLineEndings(data.GetData(DataFormats.UnicodeText) as string), Is.EqualTo("line one\nline two"));
            Assert.That(host.GetSingleRegion().Content, Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RegionPaste_TaggedMultiline_StaysLiteralInsideRegionEditor(bool useSystemClipboard)
    {
        using var host = new InlineClipboardHost("```csharp\noriginal\n```", convertAllFences: true, useSystemClipboard);
        var region = host.GetSingleRegion();
        var editor = host.GetRegionEditor(region);
        editor.Select(0, editor.Text.Length);
        host.SetClipboardText("alpha\r\nbeta", includeLanguage: true, language: "csharp");

        host.PasteInto(editor.TextArea);

        Assert.Multiple(() =>
        {
            Assert.That(NormalizeLineEndings(host.GetSingleRegion().Content), Is.EqualTo("alpha\nbeta"));
            Assert.That(host.Editor.GetPlainText(), Is.EqualTo("```csharp\nalpha\nbeta\n```"));
            Assert.That(host.InlinePasteCount, Is.EqualTo(0));
        });
    }

    [Test]
    public void HostPaste_FromRegionCopy_UsesStampedLanguageAndCreatesFence()
    {
        using var source = new InlineClipboardHost("```csharp\nline one\nline two\n```", convertAllFences: true, useSystemClipboard: true);
        var sourceRegion = source.GetSingleRegion();
        var sourceEditor = source.GetRegionEditor(sourceRegion);
        sourceEditor.Select(0, sourceEditor.Text.Length);
        source.ExecuteEditorCommand(sourceEditor, ApplicationCommands.Copy);

        using var destination = new InlineClipboardHost(useSystemClipboard: true);
        destination.PasteInto(destination.Editor);

        Assert.That(destination.Editor.GetPlainText(),
            Is.EqualTo("```csharp\nline one\nline two\n```"));
    }

    [Test]
    public void HostPaste_IntoEmptyParagraphAdjacentToRegion_Wraps()
    {
        using var host = new InlineClipboardHost("before\n```csharp\ncode\n```\n\nafter", convertAllFences: true);
        var insertionOffset = host.Editor.GetPlainText().IndexOf("\n\nafter", StringComparison.Ordinal) + 1;
        host.Editor.SetCaretOffset(insertionOffset);
        host.SetClipboardText("x\r\ny", includeLanguage: true, language: "csharp");

        host.PasteInto(host.Editor);

        Assert.That(host.Editor.GetPlainText(),
            Is.EqualTo("before\n```csharp\ncode\n```\n```csharp\nx\ny\n```\nafter"));
    }

    [TestCase("```csharp\n\n```")]
    [TestCase("````markdown\n```csharp\n\n```\n````")]
    public void HostPaste_InsideClosedFence_DoesNotWrap(string initial)
    {
        using var host = new InlineClipboardHost(initial);
        var offset = initial.IndexOf("\n\n", StringComparison.Ordinal) + 1;
        host.Editor.SetCaretOffset(offset);
        host.SetClipboardText("one\ntwo", includeLanguage: true, language: "csharp");
        host.PasteInto(host.Editor);
        Assert.That(host.InlinePasteCount, Is.Zero);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo(initial[..offset] + "one\ntwo" + initial[offset..]));
    }

    [Test]
    public void HostPaste_EmptySoftBreakLine_WrapsAndUndoes()
    {
        using var host = new InlineClipboardHost();
        host.Editor.Document.Blocks.Clear();
        host.Editor.Document.Blocks.Add(new Paragraph(new Run("prefix"))
        {
            Inlines = { new LineBreak(), new LineBreak(), new Run("suffix") },
        });
        host.History.CaptureBaseline();
        host.Editor.SetCaretOffset("prefix\n".Length);
        host.SetClipboardText("one\ntwo", includeLanguage: true, language: "csharp");
        host.PasteInto(host.Editor);
        Assert.That(host.InlinePasteCount, Is.EqualTo(1));
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\n```csharp\none\ntwo\n```\nsuffix"));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\none\ntwo\nsuffix"));
    }

    [Test]
    public void HostPaste_ReplacingEmptyLineBreak_KeepsClosingFenceSeparateFromRemainingText()
    {
        using var host = new InlineClipboardHost("prefix\n\nsuffix");
        host.Editor.SelectRange("prefix\n".Length, 1);
        host.SetClipboardText("one\ntwo", includeLanguage: true, language: "csharp");
        host.PasteInto(host.Editor);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\n```csharp\none\ntwo\n```\nsuffix"));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\none\ntwosuffix"));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\n\nsuffix"));
        Assert.That(host.Editor.GetSelectionStart(), Is.EqualTo("prefix\n".Length));
        Assert.That(host.Editor.GetSelectionLength(), Is.EqualTo(1));
    }

    [Test]
    public void HostPaste_SelectionFromEmptyLineIntoText_DoesNotWrap()
    {
        using var host = new InlineClipboardHost("prefix\n\nsuffix");
        host.Editor.SelectRange("prefix\n".Length, 4);
        host.SetClipboardText("one\ntwo", includeLanguage: true, language: "csharp");
        host.PasteInto(host.Editor);
        Assert.That(host.InlinePasteCount, Is.Zero);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("prefix\none\ntwofix"));
    }

    [Test]
    public void HostPaste_EmptyLandingParagraphAfterRegion_WrapsAndUndoes()
    {
        using var host = new InlineClipboardHost("```csharp\ncode\n```", convertAllFences: true);
        var landing = (Paragraph)host.Editor.Document.Blocks.LastBlock;
        host.Editor.CaretPosition = landing.ContentStart;
        host.SetClipboardText("one\ntwo", includeLanguage: true, language: "csharp");
        host.PasteInto(host.Editor);
        Assert.That(host.InlinePasteCount, Is.EqualTo(1));
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("```csharp\ncode\n```\n```csharp\none\ntwo\n```"));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("```csharp\ncode\n```\none\ntwo"));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo("```csharp\ncode\n```"));
    }

    [TestCase("one\ntwo")]
    [TestCase("one\n```text\ninner\n```")]
    [TestCase("one\ntwo\n")]
    public void HostPaste_ConversionPreservesBothUndoStepsAndLanguage(string literal)
    {
        using var host = new InlineClipboardHost();
        host.SetClipboardText(literal, includeLanguage: true, language: "csharp");
        host.PasteInto(host.Editor);
        host.ConvertFencesWithoutCapturingHistory();
        Assert.That(host.GetSingleRegion().Content, Is.EqualTo(literal));
        Assert.That(host.GetSingleRegion().Language, Is.EqualTo("csharp"));
        Assert.That(host.History.Count, Is.EqualTo(3));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo(literal));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.Empty);
        Assert.That(host.History.Redo(), Is.True);
        Assert.That(host.Editor.GetPlainText(), Is.EqualTo(literal));
        Assert.That(host.History.Redo(), Is.True);
        Assert.That(host.GetSingleRegion().Language, Is.EqualTo("csharp"));
        Assert.That(host.GetSingleRegion().Content, Is.EqualTo(literal));
    }

    [TestCase("")]
    [TestCase("csharp")]
    public void RegionCopy_RoutedEventStampsLanguageOnLiteralData(string language)
    {
        using var host = new InlineClipboardHost(EmbeddedFenceDetector.BuildFencedText("one\ntwo", language),
            convertAllFences: true);
        var editor = host.GetRegionEditor(host.GetSingleRegion());
        editor.Select(1, 4);
        var data = new DataObject(DataFormats.UnicodeText, editor.SelectedText);
        var e = new DataObjectCopyingEventArgs(data, false);
        editor.TextArea.RaiseEvent(e);
        Assert.That(e.CommandCancelled, Is.False);
        Assert.That(data.GetData(DataFormats.UnicodeText), Is.EqualTo("ne\nt"));
        Assert.That(data.GetData(InlineRegionClipboard.LanguageFormat, false), Is.EqualTo(language));
    }

    private static string NormalizeLineEndings(string? text)
        => (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');

    private sealed class InlineClipboardHost : IDisposable
    {
        private const int ClipboardCannotOpenHResult = unchecked((int)0x800401D0);
        private const int ClipboardAttemptCount = 4;
        private readonly IDataObject? _originalClipboard;
        private readonly Window _window;
        private readonly bool _useSystemClipboard;
        private DataObject? _pasteData;
        private bool _converting;

        internal RichTextBox Editor { get; } = new()
        {
            IsUndoEnabled = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        internal PromptUndoHistory History { get; }
        internal int InlinePasteCount { get; private set; }
        internal int FallbackPasteCount { get; private set; }

        internal InlineClipboardHost(string initialText = "", bool convertAllFences = false, bool useSystemClipboard = false)
        {
            _useSystemClipboard = useSystemClipboard;
            if (_useSystemClipboard)
                _originalClipboard = ReadClipboardOrIgnore();
            Editor.SetPlainText(initialText);
            if (convertAllFences)
                EmbeddedCodeRegionManager.ConvertAllFences(Editor);

            History = new PromptUndoHistory(Editor);
            History.CaptureBaseline();
            Editor.SelectionChanged += (_, _) =>
            {
                if (!History.IsApplying && !_converting)
                    History.RefreshSelection();
            };
            Editor.TextChanged += (_, _) =>
            {
                if (!History.IsApplying && !_converting)
                    History.PushSnapshot();
            };
            DataObject.AddPastingHandler(Editor, (_, e) =>
            {
                if (InlineRegionClipboard.TryPaste(Editor, History, e))
                {
                    InlinePasteCount++;
                    return;
                }

                FallbackPasteCount++;
                RichTextBoxExtensions.PreparePlainTextPaste(
                    e,
                    !_useSystemClipboard ? e.DataObject.GetDataPresent(DataFormats.UnicodeText) : ExecuteClipboardOperationOrIgnore(
                        Clipboard.ContainsText,
                        "inspect clipboard text during paste"));
            });

            _window = new Window
            {
                Content = new AdornerDecorator { Child = Editor },
                Width = 900,
                Height = 600,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -10000,
                Top = -10000,
            };
            _window.Show();
            Drain();
        }

        internal void SetClipboardText(string text, bool includeLanguage, string? language)
        {
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, text);
            data.SetData(DataFormats.Text, text);
            if (includeLanguage)
                data.SetData(InlineRegionClipboard.LanguageFormat, language ?? string.Empty);

            _pasteData = data;
            if (!_useSystemClipboard)
                return;
            ExecuteClipboardOperationOrIgnore(
                () => Clipboard.SetDataObject(data, false),
                "set test clipboard payload");
        }

        internal void PasteInto(IInputElement target)
        {
            if (_useSystemClipboard)
            {
                Assert.That(ApplicationCommands.Paste.CanExecute(null, target), Is.True);
                ApplicationCommands.Paste.Execute(null, target);
            }
            else
            {
                var e = new DataObjectPastingEventArgs(_pasteData!, false, DataFormats.UnicodeText);
                ((UIElement)target).RaiseEvent(e);
                if (!e.CommandCancelled)
                {
                    var text = (string)e.DataObject.GetData(e.FormatToApply);
                    if (target is RichTextBox host)
                        host.ReplaceSelection(text);
                    else
                        ((ICSharpCode.AvalonEdit.Editing.TextArea)target).Selection.ReplaceSelectionWithText(text);
                }
            }
            Drain();
        }

        internal void ExecuteEditorCommand(TextEditor editor, RoutedCommand command)
        {
            editor.Focus();
            editor.TextArea.Focus();
            Drain();
            Assert.That(command.CanExecute(null, editor.TextArea), Is.True);
            command.Execute(null, editor.TextArea);
            Drain();
        }

        internal EmbeddedCodeRegionBlock GetSingleRegion() =>
            RichTextBoxExtensions.EnumerateEmbeddedRegions(Editor).Single();

        internal void ConvertFencesWithoutCapturingHistory()
        {
            _converting = true;
            try { EmbeddedCodeRegionManager.ConvertAllFences(Editor); }
            finally { _converting = false; }
        }

        internal TextEditor GetRegionEditor(EmbeddedCodeRegionBlock region) =>
            (TextEditor)((Border)((StackPanel)region.Child).Children[1]).Child;

        internal IDataObject GetClipboardDataObject()
        {
            var data = ExecuteClipboardOperationOrIgnore(
                Clipboard.GetDataObject,
                "read clipboard payload");
            Assert.That(data, Is.Not.Null);
            return data!;
        }

        internal void Drain()
        {
            _window.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            _window.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }

        public void Dispose()
        {
            _window.Close();
            if (!_useSystemClipboard)
                return;
            try
            {
                ExecuteClipboardOperation(() =>
                {
                    if (_originalClipboard is null)
                        Clipboard.Clear();
                    else
                        Clipboard.SetDataObject(_originalClipboard, true);
                });
            }
            catch (COMException ex) when (IsClipboardBusy(ex))
            {
                TestContext.Progress.WriteLine(
                    "Clipboard remained busy during test cleanup; original clipboard could not be restored.");
            }
        }

        private static IDataObject? ReadClipboardOrIgnore()
        {
            try
            {
                return ExecuteClipboardOperation(Clipboard.GetDataObject);
            }
            catch (COMException ex) when (IsClipboardBusy(ex))
            {
                Assert.Ignore(
                    "Windows clipboard remained locked by another process after retries; " +
                    "clipboard integration could not be exercised.");
                return null;
            }
        }

        private static void ExecuteClipboardOperationOrIgnore(Action operation, string purpose)
        {
            try
            {
                ExecuteClipboardOperation(operation);
            }
            catch (COMException ex) when (IsClipboardBusy(ex))
            {
                Assert.Ignore(
                    $"Windows clipboard remained locked by another process while trying to {purpose}; " +
                    "clipboard integration could not be exercised.");
            }
        }

        private static T ExecuteClipboardOperationOrIgnore<T>(Func<T> operation, string purpose)
        {
            try
            {
                return ExecuteClipboardOperation(operation);
            }
            catch (COMException ex) when (IsClipboardBusy(ex))
            {
                Assert.Ignore(
                    $"Windows clipboard remained locked by another process while trying to {purpose}; " +
                    "clipboard integration could not be exercised.");
                return default!;
            }
        }

        private static void ExecuteClipboardOperation(Action operation)
            => ExecuteClipboardOperation(() =>
            {
                operation();
                return true;
            });

        private static T ExecuteClipboardOperation<T>(Func<T> operation)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return operation();
                }
                catch (COMException ex) when (IsClipboardBusy(ex) && attempt < ClipboardAttemptCount)
                {
                    Thread.Sleep(25 * attempt);
                }
            }
        }

        private static bool IsClipboardBusy(COMException exception) =>
            exception.HResult == ClipboardCannotOpenHResult;
    }
}
