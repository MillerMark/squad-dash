using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace SquadDash;

internal sealed class MarkdownDocumentTabState {
    private static readonly DependencyProperty PreviewBodyFontSizeProperty =
        DependencyProperty.RegisterAttached("PreviewBodyFontSize", typeof(double), typeof(MarkdownDocumentTabState),
            new PropertyMetadata(13.0, (sender, _) => {
                var state = (MarkdownDocumentTabState)((FrameworkElement)sender).Tag;
                state.ApplyPreviewBodyFontSize();
            }));
    private static readonly FractionConverter FontSizeRatioConverter = new();
    private bool _previewLoaded;

    private MarkdownDocumentTabState(string tabTitle, string filePath, string text, bool useAvalonEdit = false) {
        TabTitle = tabTitle;
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        var stripped = StripFrontMatter(text, out var frontMatter);
        if (useAvalonEdit)
            stripped = stripped.ReplaceLineEndings("\n");
        FrontMatter  = frontMatter;
        SavedText    = stripped;
        WorkingText  = stripped;

        WebBrowser = new WebBrowser();
        WebBrowser.Tag = this;
        FallbackViewer = new FlowDocumentScrollViewer {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        FallbackViewer.SetResourceReference(Control.BackgroundProperty, "TranscriptSurface");
        EditorTextBox = new RichTextBox {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas, Segoe UI Emoji"),
            BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed
        };
        EditorTextBox.SetPlainText(stripped);
        EditorTextBox.SetResourceReference(Control.FontSizeProperty, "FontSizeMedium");
        EditorTextBox.Document.SetResourceReference(TextElement.FontSizeProperty, "FontSizeMedium");
        EditorTextBox.Document.Resources[typeof(Paragraph)] = new Style(typeof(Paragraph))
        {
            Setters = { new Setter(Block.MarginProperty, new Thickness(0)) }
        };
        EditorTextBox.SetResourceReference(RichTextBox.BackgroundProperty, "InputSurface");
        EditorTextBox.SetResourceReference(RichTextBox.ForegroundProperty, "LabelText");
        EditorTextBox.SetResourceReference(RichTextBox.SelectionBrushProperty, "DocEditorSelectionBrush");
        EditorTextBox.SetResourceReference(RichTextBox.SelectionOpacityProperty, "DocEditorSelectionOpacity");
        
        // Force plain-text paste — RichTextBox defaults to rich paste which would preserve formatting
        DataObject.AddPastingHandler(EditorTextBox, PastePlainText);

        if (useAvalonEdit) {
            AvalonEditor = new AvalonEditMarkdownEditor { Visibility = Visibility.Collapsed };
            AvalonEditor.SetText(stripped);
        }

        PreviewHost = new Grid { Tag = this };
        PreviewHost.Children.Add(WebBrowser);
        PreviewHost.Children.Add(FallbackViewer);
        PreviewHost.SetResourceReference(PreviewBodyFontSizeProperty, "FontSizeBody");
        WebBrowser.LoadCompleted += (_, _) => {
            _previewLoaded = true;
            ApplyPreviewBodyFontSize();
        };
    }

    public string TabTitle { get; }
    public string FilePath { get; }
    public string FileName { get; }
    public string FrontMatter { get; set; } = string.Empty;
    public string SavedText { get; set; }
    public string WorkingText { get; set; }
    public bool IsDirty { get; set; }
    public WebBrowser WebBrowser { get; }
    public FlowDocumentScrollViewer FallbackViewer { get; }
    public RichTextBox EditorTextBox { get; }
    public AvalonEditMarkdownEditor? AvalonEditor { get; }
    public FrameworkElement EditorControl => AvalonEditor is { } editor ? editor : EditorTextBox;
    public string GetEditorText() => AvalonEditor?.GetText() ?? EditorTextBox.GetPlainText();
    internal void NavigatePreview(bool isDarkTheme) {
        var html = MarkdownHtmlBuilder.Build(WorkingText, FileName, FilePath,
            isDark: isDarkTheme, bodyFontSizePx: PreviewBodyFontSize);
        _previewLoaded = false;
        WebBrowser.NavigateToString(html);
    }

    private double PreviewBodyFontSize => (double)PreviewHost.GetValue(PreviewBodyFontSizeProperty);

    internal void RebuildFallbackDocument() {
        var fontSize = PreviewBodyFontSize;
        var document = MarkdownFlowDocumentBuilder.Build(WorkingText, fontSize);
        BindFontSizes(document, fontSize);
        FallbackViewer.Document = document;
    }

    private void BindFontSizes(DependencyObject element, double baseFontSize) {
        // Bind explicit heading/table/detail sizes too, without rebuilding selection or changing spacing.
        if (element.ReadLocalValue(TextElement.FontSizeProperty) is double size)
            BindingOperations.SetBinding(element, TextElement.FontSizeProperty, new Binding {
                Source = PreviewHost,
                Path = new PropertyPath(PreviewBodyFontSizeProperty),
                Converter = FontSizeRatioConverter,
                ConverterParameter = (size / baseFontSize).ToString("R", CultureInfo.InvariantCulture)
            });
        foreach (var child in LogicalTreeHelper.GetChildren(element))
            if (child is DependencyObject dependencyObject)
                BindFontSizes(dependencyObject, baseFontSize);
    }

    private void ApplyPreviewBodyFontSize() {
        // NavigateToString completes asynchronously; LoadCompleted applies the latest resource value.
        if (!_previewLoaded)
            return;
        try {
            if (WebBrowser.InvokeScript("SquadDashSetBodyFontPx", new object[] { PreviewBodyFontSize }) is not true)
                throw new InvalidOperationException("The markdown preview rejected its font size.");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) {
            SquadDashTrace.Write("MarkdownDocumentWindow", $"Preview font update failed; showing WPF preview: {ex.Message}");
            WebBrowser.Visibility = Visibility.Collapsed;
            FallbackViewer.Visibility = Visibility.Visible;
        }
    }

    internal void EnableNoteImagePaste(System.Func<IDataObject?>? getClipboard = null) {
        // Register after the window's revision-lock handler, so blocked pastes cannot write assets.
        DataObject.RemovePastingHandler(EditorTextBox, PastePlainText);
        DataObject.AddPastingHandler(EditorTextBox, (_, e) => {
            if (!NoteImagePaste.TryPaste(EditorTextBox, FilePath, e))
                PastePlainText(EditorTextBox, e);
        });
        NoteImagePaste.AttachCommandHandlers(EditorTextBox, getClipboard);
    }

    private static void PastePlainText(object sender, DataObjectPastingEventArgs e) {
        if (e.CommandCancelled)
            return;
        if (e.FormatToApply != DataFormats.UnicodeText && e.FormatToApply != DataFormats.Text) {
            if (e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText))
                e.FormatToApply = DataFormats.UnicodeText;
            else if (e.SourceDataObject.GetDataPresent(DataFormats.Text))
                e.FormatToApply = DataFormats.Text;
            else
                e.CancelCommand();
        }
    }

    public void UpdateWorkingText(string text) {
        WorkingText = text;
        IsDirty = !string.Equals(WorkingText, SavedText, System.StringComparison.Ordinal);
    }

    public void SetEditorText(string text) {
        if (AvalonEditor is { } editor)
            editor.SetText(text);
        else
            EditorTextBox.SetPlainText(text);
    }

    public void SaveEditorChanges() {
        WorkingText = GetEditorText();
        File.WriteAllText(FilePath, FrontMatter + WorkingText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        SavedText = WorkingText;
        IsDirty = false;
    }
    public Grid PreviewHost { get; }
    public TabItem? TabItem { get; set; }
    internal double? PendingScrollFraction { get; set; }
    internal bool IsReloadPending { get; set; }
    internal FileSystemWatcher? FileWatcher { get; set; }

    // ── Revision locks ─────────────────────────────────────────────────────────
    private readonly List<EditorRevisionLock> _lockedRanges = [];
    public bool HasLockedRanges => _lockedRanges.Count > 0;
    public IReadOnlyList<EditorRevisionLock> LockedRanges => _lockedRanges;
    public EditorRevisionLock AddRevisionLock(TextPointer start, TextPointer end) {
        var revLock = new EditorRevisionLock(start, end);
        _lockedRanges.Add(revLock);
        return revLock;
    }
    public void RemoveRevisionLock(EditorRevisionLock revLock) => _lockedRanges.Remove(revLock);

    public static MarkdownDocumentTabState Load(string tabTitle, string filePath, bool useAvalonEdit = false) {
        var text = File.Exists(filePath) ? File.ReadAllText(filePath) : string.Empty;
        return new MarkdownDocumentTabState(tabTitle, filePath, text, useAvalonEdit);
    }

    /// <summary>Creates a read-only tab state from an in-memory Markdown string (no backing file).</summary>
    public static MarkdownDocumentTabState FromContent(string tabTitle, string content) =>
        new MarkdownDocumentTabState(tabTitle, filePath: string.Empty, text: content);

    // Detects and strips a Jekyll/just-the-docs YAML frontmatter block (--- ... ---) from
    // the start of the text. The stripped block is returned via frontMatter; the remainder
    // is the return value. If no frontmatter is found, frontMatter is empty and the original
    // text is returned unchanged.
    private static readonly Regex s_frontMatterRegex = new(
        @"^---[ \t]*\r?\n[\s\S]*?\r?\n---[ \t]*\r?\n?",
        RegexOptions.Compiled);

    public static string StripFrontMatter(string rawText, out string frontMatter) {
        frontMatter = string.Empty;
        if (string.IsNullOrEmpty(rawText)) return rawText;
        var m = s_frontMatterRegex.Match(rawText);
        if (!m.Success) return rawText;
        var remainder = rawText[m.Length..];
        // If the entire file is within the front-matter delimiters (e.g. a pure YAML config
        // file like maintenance.md), treat it as plain text rather than stripping everything.
        if (string.IsNullOrWhiteSpace(remainder)) return rawText;
        frontMatter = m.Value;
        return remainder;
    }
}

/// <summary>Tracks one locked text range during an active AI revision.</summary>
internal sealed class EditorRevisionLock {
    public TextPointer Start { get; }
    public TextPointer End   { get; }
    public EditorRevisionLock(TextPointer start, TextPointer end) { Start = start; End = end; }
}
