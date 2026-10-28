using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
internal sealed class NoteImagePasteTests
{
    private string _directory = null!;
    private string _notePath = null!;
    private Window? _window;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"note images # & {Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _notePath = Path.Combine(_directory, "note.md");
    }

    [TearDown]
    public void TearDown()
    {
        _window?.Close();
        _window = null;
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public void BitmapPaste_WritesPng_ReplacesSelection_AutosaveCanObserveChange_AndUndoIsOneStep()
    {
        var state = CreateNote("before selected after", ImageData);
        var editor = state.EditorTextBox;
        // Native WPF undo requires an editor attached to a visual tree.
        _ = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        editor.Visibility = Visibility.Visible;
        _window = new Window { Content = editor, Width = 300, Height = 100, ShowActivated = false, ShowInTaskbar = false };
        _window.Show();
        _window.UpdateLayout();
        editor.SelectRange(7, 8);
        var notifications = 0;
        editor.TextChanged += (_, _) =>
        {
            notifications++;
            state.UpdateWorkingText(state.GetEditorText());
        };

        DataObjectPastingEventArgs? args = null;
        DataObject.AddPastingHandler(editor, (_, e) => args = e);
        ApplicationCommands.Paste.Execute(null, editor);
        var imagePath = Directory.GetFiles(Path.Combine(_directory, "images")).Single();
        var markdown = $"![Pasted image](images/{Path.GetFileName(imagePath)})";
        Assert.Multiple(() =>
        {
            Assert.That(args?.CommandCancelled, Is.True, "Native bitmap insertion must be suppressed.");
            Assert.That(state.GetEditorText(), Is.EqualTo($"before {markdown} after"));
            Assert.That(state.WorkingText, Is.EqualTo(state.GetEditorText()));
            Assert.That(state.IsDirty, Is.True);
            Assert.That(notifications, Is.EqualTo(1));
            Assert.That(editor.GetSelectionLength(), Is.Zero);
            Assert.That(editor.GetCaretOffset(), Is.EqualTo(7 + markdown.Length));
        });
        using (var stream = File.OpenRead(imagePath))
        {
            var decoded = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Assert.That(decoded.Frames[0].PixelWidth, Is.EqualTo(2));
            Assert.That(decoded.Frames[0].PixelHeight, Is.EqualTo(2));
        }

        Assert.That(editor.CanUndo, Is.True);
        editor.Undo();
        Assert.That(state.GetEditorText(), Is.EqualTo("before selected after"));
        editor.Redo();
        Assert.That(state.GetEditorText(), Is.EqualTo($"before {markdown} after"));
        Assert.That(File.Exists(imagePath), Is.True, "Undo must not delete assets needed by redo.");
    }

    [Test]
    public void SavedNote_ReopensWithRelativeImageLink_AndRendererResolvesEscapedDirectory()
    {
        var state = CreateNote("");
        Paste(state, ImageData(), DataFormats.Bitmap);
        state.SaveEditorChanges();
        var reopened = MarkdownDocumentTabState.Load("Note", _notePath);
        var imagePath = Directory.GetFiles(Path.Combine(_directory, "images")).Single();
        var relativePath = $"images/{Path.GetFileName(imagePath)}";
        var html = MarkdownHtmlBuilder.Build(reopened.GetEditorText(), "Note", _notePath);
        var baseStart = html.IndexOf("<base href=\"", StringComparison.Ordinal) + "<base href=\"".Length;
        var baseEnd = html.IndexOf('"', baseStart);
        var baseUri = new Uri(WebUtility.HtmlDecode(html[baseStart..baseEnd]));

        Assert.Multiple(() =>
        {
            Assert.That(reopened.GetEditorText(), Is.EqualTo(state.GetEditorText()));
            Assert.That(html, Does.Contain($"<img src=\"{relativePath}\""));
            Assert.That(new Uri(baseUri, relativePath).LocalPath, Is.EqualTo(imagePath));
            Assert.That(File.Exists(new Uri(baseUri, relativePath).LocalPath), Is.True);
        });
    }

    [Test]
    public void RepeatedBitmapPastes_CreateDistinctAssets_WithoutOverwriting()
    {
        var state = CreateNote("");
        Paste(state, ImageData(), DataFormats.Bitmap);
        var firstPath = Directory.GetFiles(Path.Combine(_directory, "images")).Single();
        var firstBytes = File.ReadAllBytes(firstPath);
        Paste(state, ImageData(), DataFormats.Bitmap);
        var paths = Directory.GetFiles(Path.Combine(_directory, "images"));
        Assert.Multiple(() =>
        {
            Assert.That(paths, Has.Length.EqualTo(2));
            Assert.That(File.ReadAllBytes(firstPath), Is.EqualTo(firstBytes));
            Assert.That(paths.All(path => state.GetEditorText().Contains(Path.GetFileName(path))), Is.True);
        });
    }

    [TestCase("ordinary text\r\nsecond line")]
    [TestCase("https://example.com/article")]
    [TestCase("https://example.com/page?image=photo.png")]
    [TestCase("https://example.com/photo.png.html")]
    [TestCase("Look at https://example.com/photo.png")]
    [TestCase("https://example.com/a.png\nhttps://example.com/b.png")]
    [TestCase("file:///C:/photo.png")]
    [TestCase("ftp://example.com/photo.png")]
    [TestCase("![Existing](https://example.com/photo.png)")]
    public void NonImageText_IsLeftToNativePaste_Unchanged(string text)
    {
        var state = CreateNote("existing");
        var data = new DataObject(DataFormats.UnicodeText, text);
        var args = Paste(state, data, DataFormats.UnicodeText);
        Assert.Multiple(() =>
        {
            Assert.That(args.CommandCancelled, Is.False);
            Assert.That(args.DataObject.GetData(DataFormats.UnicodeText), Is.EqualTo(text));
            Assert.That(args.FormatToApply, Is.EqualTo(DataFormats.UnicodeText));
            Assert.That(state.GetEditorText(), Is.EqualTo("existing"), "Native paste retains control.");
            Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
        });
    }

    [TestCase("https://example.com/photo.png")]
    [TestCase("http://example.com/photo.JPG?size=2&quality=90#preview")]
    [TestCase("https://example.com/photo.gif")]
    [TestCase("https://example.com/photo.webp")]
    [TestCase("https://example.com/photo.svg")]
    public void DirectImageUrl_IsInsertedAsImageMarkdown(string url)
    {
        var state = CreateNote("replace me");
        state.EditorTextBox.SelectAll();
        var args = Paste(state, new DataObject(DataFormats.UnicodeText, url), DataFormats.UnicodeText);
        var expectedUrl = new Uri(url).AbsoluteUri;
        Assert.Multiple(() =>
        {
            Assert.That(args.CommandCancelled, Is.True);
            Assert.That(state.GetEditorText(), Is.EqualTo($"![Image]({expectedUrl})"));
            Assert.That(MarkdownHtmlBuilder.Build(state.GetEditorText(), "Note", _notePath),
                Does.Contain($"<img src=\"{WebUtility.HtmlEncode(expectedUrl)}\""));
            Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
        });
    }

    [Test]
    public void UrlDelimiters_DoNotBreakInlineImageRendering()
    {
        const string url = "https://example.com/photo(1)*[large].png?q=*x*";
        var state = CreateNote("prefix suffix");
        state.EditorTextBox.SetCaretOffset(7);
        Paste(state, new DataObject(DataFormats.UnicodeText, url), DataFormats.UnicodeText);
        const string escaped = "https://example.com/photo%281%29%2A%5Blarge%5D.png?q=%2Ax%2A";
        var html = MarkdownHtmlBuilder.Build(state.GetEditorText(), "Note", _notePath);
        Assert.That(state.GetEditorText(), Is.EqualTo($"prefix ![Image]({escaped})suffix"));
        Assert.That(html, Does.Contain($"<img src=\"{escaped}\""));
    }

    [Test]
    public void BitmapTakesPrecedenceOverAccompanyingClipboardText()
    {
        var state = CreateNote("");
        var data = ImageData();
        data.SetData(DataFormats.UnicodeText, "https://example.com/not-the-image");
        Paste(state, data, DataFormats.UnicodeText);
        Assert.That(state.GetEditorText(), Does.StartWith("![Pasted image](images/"));
        Assert.That(Directory.GetFiles(Path.Combine(_directory, "images")), Has.Length.EqualTo(1));
    }

    [Test]
    public void RevisionLockCancellation_PreventsAssetCreationAndInsertion()
    {
        var state = MarkdownDocumentTabState.Load("Note", _notePath);
        DataObject.AddPastingHandler(state.EditorTextBox, (_, e) => e.CancelCommand());
        state.EnableNoteImagePaste();
        Paste(state, ImageData(), DataFormats.Bitmap);
        Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
        Assert.That(state.GetEditorText(), Is.Empty);
    }

    [Test]
    public void ReadOnlyNote_DoesNotCreateAnAssetOrChangeText()
    {
        var state = CreateNote("read only");
        state.EditorTextBox.IsReadOnly = true;
        Paste(state, ImageData(), DataFormats.Bitmap);
        Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
        Assert.That(state.GetEditorText(), Is.EqualTo("read only"));
    }

    [Test]
    public void NonNoteEditor_DoesNotAutoConvertImageUrls()
    {
        var state = MarkdownDocumentTabState.Load("Document", _notePath);
        const string url = "https://example.com/photo.png";
        var args = Paste(state, new DataObject(DataFormats.UnicodeText, url), DataFormats.UnicodeText);
        Assert.That(args.CommandCancelled, Is.False);
        Assert.That(args.DataObject.GetData(DataFormats.UnicodeText), Is.EqualTo(url));
        Assert.That(state.GetEditorText(), Is.Empty);
    }

    [Test]
    public void RichTextWithPlainText_PreservesExistingPlainTextPastePolicy()
    {
        var state = CreateNote("");
        var data = new DataObject(DataFormats.Rtf, @"{\rtf1\b bold}");
        data.SetData(DataFormats.UnicodeText, "bold");
        var args = Paste(state, data, DataFormats.Rtf);
        Assert.That(args.CommandCancelled, Is.False);
        Assert.That(args.FormatToApply, Is.EqualTo(DataFormats.UnicodeText));
        Assert.That(args.DataObject.GetData(DataFormats.UnicodeText), Is.EqualTo("bold"));
    }

    [Test]
    public void AssetWriteFailure_PropagatesInsteadOfReturningBrokenMarkdown()
    {
        File.WriteAllText(Path.Combine(_directory, "images"), "not a directory");
        Assert.Throws<IOException>(() => NoteImagePaste.CreateMarkdown(ImageData(), _notePath));
    }

    [TestCase("PNG", false)]
    [TestCase("PNG", true)]
    [TestCase("image/png", false)]
    [TestCase("image/png", true)]
    public void PngOnly_RoutedPasteCommand_InsertsMarkdownAndAsset(string format, bool asBytes)
    {
        using var stream = PngStream();
        var originalPosition = stream.Position;
        var data = new DataObject(format, asBytes ? stream.ToArray() : stream, autoConvert: false);
        Assert.That(data.GetDataPresent(DataFormats.Bitmap), Is.False,
            "This clipboard payload must not have a native WPF bitmap fallback.");
        var state = CreateNote("replace", () => data);
        state.EditorTextBox.SelectAll();
        var pasteEvents = 0;
        DataObject.AddPastingHandler(state.EditorTextBox, (_, _) => pasteEvents++);

        Assert.That(ApplicationCommands.Paste.CanExecute(null, state.EditorTextBox), Is.True);
        Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False,
            "Querying command availability must not decode or save the image.");
        ApplicationCommands.Paste.Execute(null, state.EditorTextBox);

        Assert.Multiple(() =>
        {
            Assert.That(pasteEvents, Is.EqualTo(1));
            Assert.That(state.GetEditorText(), Does.StartWith("![Pasted image](images/"));
            Assert.That(Directory.GetFiles(Path.Combine(_directory, "images")), Has.Length.EqualTo(1));
            Assert.That(stream.CanRead, Is.True, "Clipboard-owned streams must not be disposed.");
            Assert.That(stream.Position, Is.EqualTo(originalPosition));
        });
        using var savedStream = File.OpenRead(Directory.GetFiles(Path.Combine(_directory, "images")).Single());
        var saved = new PngBitmapDecoder(savedStream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var pixels = new byte[16];
        new FormatConvertedBitmap(saved, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, 8, 0);
        Assert.That(pixels[15], Is.Zero, "PNG transparency must survive decoding and persistence.");
    }

    [Test]
    public void PngPastingEvent_TakesPrecedenceOverBitmapAndText()
    {
        using var png = PngStream();
        var data = ImageData();
        data.SetData("PNG", png, autoConvert: false);
        data.SetData(DataFormats.UnicodeText, "https://example.com/article");
        Assert.That(NoteImagePaste.GetImageFormat(data), Is.EqualTo("PNG"));
        var state = CreateNote("");
        Assert.That(Paste(state, data, DataFormats.UnicodeText).CommandCancelled, Is.True);
        Assert.That(state.GetEditorText(), Does.StartWith("![Pasted image](images/"));
    }

    [TestCase(12, 24, 0)]
    [TestCase(40, 24, 0)]
    [TestCase(40, 8, 0)]
    [TestCase(40, 32, 3)]
    [TestCase(108, 24, 0)]
    [TestCase(108, 32, 3)]
    [TestCase(124, 24, 0)]
    [TestCase(124, 32, 3)]
    public void DibOnly_RoutedPasteCommand_DecodesHeadersPalettesAndMasks(int headerSize, int bits, int compression)
    {
        var format = headerSize == 124 ? DataFormats.GetDataFormat(17).Name : DataFormats.Dib;
        using var dib = new MemoryStream(DibBytes(headerSize, bits, compression));
        var data = new DataObject(format, dib, autoConvert: false);
        var state = CreateNote("", () => data);

        Assert.That(ApplicationCommands.Paste.CanExecute(null, state.EditorTextBox), Is.True);
        ApplicationCommands.Paste.Execute(null, state.EditorTextBox);

        var path = Directory.GetFiles(Path.Combine(_directory, "images")).Single();
        using var savedStream = File.OpenRead(path);
        var saved = new PngBitmapDecoder(savedStream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var pixels = new byte[3];
        new FormatConvertedBitmap(saved, PixelFormats.Bgr24, null, 0).CopyPixels(pixels, 3, 0);
        Assert.That(pixels, Is.EqualTo(new byte[] { 0, 0, 255 }));
        Assert.That(state.GetEditorText(), Is.EqualTo($"![Pasted image](images/{Path.GetFileName(path)})"));
    }

    [Test]
    public void BmpMimePayload_IsDecoded()
    {
        using var stream = new MemoryStream();
        var encoder = new BmpBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(CreateBitmap()));
        encoder.Save(stream);
        var state = CreateNote("", () => new DataObject("image/bmp", stream, autoConvert: false));
        ApplicationCommands.Paste.Execute(null, state.EditorTextBox);
        Assert.That(state.GetEditorText(), Does.StartWith("![Pasted image](images/"));
    }

    [Test]
    public void PngOnly_RoutedPaste_RespectsRevisionCancellationBeforeReadingImage()
    {
        var state = MarkdownDocumentTabState.Load("Note", _notePath);
        state.SetEditorText("locked");
        var pasteEvents = 0;
        DataObject.AddPastingHandler(state.EditorTextBox, (_, e) =>
        {
            pasteEvents++;
            e.CancelCommand();
        });
        // Invalid image data would throw/show an error if decoding ran before the lock.
        state.EnableNoteImagePaste(() => new DataObject("PNG", new byte[] { 1 }, autoConvert: false));
        ApplicationCommands.Paste.Execute(null, state.EditorTextBox);
        Assert.Multiple(() =>
        {
            Assert.That(pasteEvents, Is.EqualTo(1));
            Assert.That(state.GetEditorText(), Is.EqualTo("locked"));
            Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void PngOnly_RoutedPaste_RespectsReadOnlyAndDisabledEditors(bool readOnly)
    {
        var clipboardReads = 0;
        var state = CreateNote("protected", () =>
        {
            clipboardReads++;
            return new DataObject("PNG", new byte[] { 1 }, autoConvert: false);
        });
        state.EditorTextBox.IsReadOnly = readOnly;
        state.EditorTextBox.IsEnabled = readOnly;
        Assert.That(ApplicationCommands.Paste.CanExecute(null, state.EditorTextBox), Is.False);
        ApplicationCommands.Paste.Execute(null, state.EditorTextBox);
        Assert.Multiple(() =>
        {
            Assert.That(clipboardReads, Is.Zero);
            Assert.That(state.GetEditorText(), Is.EqualTo("protected"));
            Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
        });
    }

    [Test]
    public void NonNoteEditor_CancelsImageOnlyPasteWithoutCreatingAssets()
    {
        var state = MarkdownDocumentTabState.Load("Document", _notePath);
        using var stream = PngStream();
        var args = Paste(state, new DataObject("PNG", stream, autoConvert: false), "PNG");
        Assert.That(args.CommandCancelled, Is.True);
        Assert.That(state.GetEditorText(), Is.Empty);
        Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
    }

    [Test]
    public void DragDropImage_DoesNotAutoEmbed()
    {
        var state = CreateNote("");
        var args = new DataObjectPastingEventArgs(ImageData(), true, DataFormats.Bitmap);
        state.EditorTextBox.RaiseEvent(args);
        Assert.That(state.GetEditorText(), Is.Empty);
        Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
    }

    [TestCase("PNG")]
    [TestCase("image/png")]
    [TestCase("DeviceIndependentBitmap")]
    public void CorruptImage_ThrowsWithoutWritingAssetsOrFallingBackToText(string format)
    {
        var data = new DataObject(format, new byte[] { 1, 2, 3 }, autoConvert: false);
        data.SetText("https://example.com/fallback.png");
        Assert.That(() => NoteImagePaste.CreateMarkdown(data, _notePath),
            Throws.InstanceOf<InvalidDataException>().Or.InstanceOf<NotSupportedException>().Or.InstanceOf<FileFormatException>());
        Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
    }

    [Test]
    public void UnsupportedImagePayload_ThrowsRatherThanReturningNoOp()
    {
        var data = new DataObject("PNG", "not image bytes", autoConvert: false);
        Assert.Throws<NotSupportedException>(() => NoteImagePaste.CreateMarkdown(data, _notePath));
        Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void MalformedDibHeader_ThrowsBeforeAssetCreation(int corruption)
    {
        var dib = DibBytes(40, 24, 0);
        if (corruption == 0)
            BinaryPrimitives.WriteUInt32LittleEndian(dib, 124); // Truncated V5 header.
        else if (corruption == 1)
            BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(32), uint.MaxValue);
        else
            dib = dib[..40]; // No pixel data.
        var data = new DataObject(DataFormats.Dib, dib, autoConvert: false);
        Assert.Throws<InvalidDataException>(() => NoteImagePaste.CreateMarkdown(data, _notePath));
        Assert.That(Directory.Exists(Path.Combine(_directory, "images")), Is.False);
    }

    private static MemoryStream PngStream()
    {
        var stream = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(CreateBitmap()));
        encoder.Save(stream);
        return stream;
    }

    private static byte[] DibBytes(int headerSize, int bits, int compression)
    {
        var paletteSize = bits == 8 ? 1024 : 0;
        var masksSize = headerSize == 40 && compression == 3 ? 12 : 0;
        var dib = new byte[headerSize + paletteSize + masksSize + 4];
        BinaryPrimitives.WriteInt32LittleEndian(dib, headerSize);
        if (headerSize == 12)
        {
            BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(4), 1);
            BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(6), 1);
            BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(8), 1);
            BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(10), (short)bits);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);
            BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
            BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), (short)bits);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(16), compression);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20), 4);
        }
        if (compression == 3)
        {
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(40), 0xFF0000);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(44), 0x00FF00);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(48), 0x0000FF);
            if (headerSize >= 108)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(52), 0xFF000000);
                dib[^1] = 255;
            }
        }
        dib[bits == 8 ? headerSize + 2 : dib.Length - 2] = 255;
        return dib;
    }

    private MarkdownDocumentTabState CreateNote(string text)
        => CreateNote(text, null);

    private MarkdownDocumentTabState CreateNote(string text, Func<IDataObject?>? getClipboard)
    {
        var state = MarkdownDocumentTabState.Load("Note", _notePath);
        state.SetEditorText(text);
        state.EnableNoteImagePaste(getClipboard);
        return state;
    }

    private static DataObject ImageData()
        => new DataObject(DataFormats.Bitmap, CreateBitmap());

    private static BitmapSource CreateBitmap()
    {
        return BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { 0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 255, 255, 255, 0 }, 8);
    }

    private static DataObjectPastingEventArgs Paste(MarkdownDocumentTabState state, DataObject data, string format)
    {
        var args = new DataObjectPastingEventArgs(data, false, format);
        state.EditorTextBox.RaiseEvent(args);
        return args;
    }
}
