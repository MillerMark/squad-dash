using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace SquadDash;

internal static class NoteImagePaste
{
    private static readonly string[] EncodedImageFormats =
        ["PNG", "image/png", "image/bmp", DataFormats.GetDataFormat(17).Name, DataFormats.Dib];

    internal static void AttachCommandHandlers(RichTextBox editor, Func<IDataObject?>? getClipboard = null)
    {
        getClipboard ??= Clipboard.GetDataObject;
        CommandManager.AddPreviewCanExecuteHandler(editor, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Paste || editor.IsReadOnly || !editor.IsEnabled)
                return;
            try
            {
                if (getClipboard() is { } data && GetImageFormat(data) is not null)
                {
                    e.CanExecute = true;
                    e.Handled = true;
                }
            }
            catch (ExternalException ex)
            {
                SquadDashTrace.Write("NoteImagePaste", $"Could not query clipboard: {ex.Message}");
                e.CanExecute = false;
                e.Handled = true;
            }
        });
        CommandManager.AddPreviewExecutedHandler(editor, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Paste || editor.IsReadOnly || !editor.IsEnabled)
                return;
            try
            {
                if (getClipboard() is not { } data || GetImageFormat(data) is not { } format)
                    return;

                // WPF may reject PNG/DIB-only data before raising Pasting. Route it ourselves,
                // but still run the existing revision-lock handler before decoding/writing assets.
                e.Handled = true;
                editor.RaiseEvent(new DataObjectPastingEventArgs(data, false, format));
            }
            catch (ExternalException ex)
            {
                e.Handled = true;
                ShowPasteError(editor, ex);
            }
        });
    }

    internal static string? GetImageFormat(IDataObject data) =>
        EncodedImageFormats.FirstOrDefault(format => data.GetDataPresent(format, autoConvert: false))
        ?? (data.GetDataPresent(DataFormats.Bitmap) ? DataFormats.Bitmap : null);

    internal static bool TryPaste(RichTextBox editor, string notePath, DataObjectPastingEventArgs e)
    {
        if (e.CommandCancelled || e.IsDragDrop || editor.IsReadOnly)
            return false;

        string? markdown;
        try
        {
            markdown = CreateMarkdown(e.SourceDataObject, notePath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ExternalException or NotSupportedException or FileFormatException or ArgumentException)
        {
            e.CancelCommand();
            ShowPasteError(editor, ex);
            return true;
        }

        if (markdown is null)
            return false;

        // Replace the selection as one native undo unit; TextChanged still drives note autosave.
        editor.BeginChange();
        try
        {
            editor.Selection.Text = markdown;
            editor.CaretPosition = editor.Selection.End;
        }
        finally
        {
            editor.EndChange();
        }
        e.CancelCommand();
        return true;
    }

    internal static string? CreateMarkdown(IDataObject data, string notePath)
    {
        if (GetImageFormat(data) is { } format)
        {
            var image = ReadImage(data.GetData(format), format);
            ArgumentException.ThrowIfNullOrWhiteSpace(notePath);
            var directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(notePath))!, "images");
            var fileName = $"{Guid.NewGuid():N}.png";
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var encoded = new MemoryStream();
            encoder.Save(encoded);
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(Path.Combine(directory, fileName), FileMode.CreateNew,
                FileAccess.Write, FileShare.None))
            {
                encoded.Position = 0;
                encoded.CopyTo(stream);
            }
            return $"![Pasted image](images/{fileName})";
        }

        var text = data.GetData(DataFormats.UnicodeText) as string
            ?? data.GetData(DataFormats.Text) as string;
        if (text is null)
            return null;

        var candidate = text.Trim();
        if (candidate.Any(char.IsWhiteSpace) ||
            !Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;

        // Match the image formats recognized by FollowUpAttachment, without probing the network.
        if (Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is not
            (".png" or ".jpg" or ".jpeg" or ".jfif" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff" or ".ico" or ".svg"))
            return null;

        // Keep Markdown delimiters (and inline formatting) out of the renderer's URL capture.
        var target = uri.AbsoluteUri.Replace("(", "%28").Replace(")", "%29")
            .Replace("[", "%5B").Replace("]", "%5D").Replace("*", "%2A").Replace("`", "%60");
        return $"![Image]({target})";
    }

    private static void ShowPasteError(RichTextBox editor, Exception ex)
    {
        SquadDashTrace.Write("NoteImagePaste", $"Could not paste image: {ex.Message}");
        UIErrorHelper.ShowError("Paste Image", $"The image could not be read or saved. The note was not changed.\n\n{ex.Message}",
            Window.GetWindow(editor));
    }

    private static BitmapSource ReadImage(object? value, string format)
    {
        if (value is BitmapSource bitmap)
            return bitmap;

        using var encoded = new MemoryStream();
        if (value is byte[] bytes)
            encoded.Write(bytes);
        else if (value is Stream source)
        {
            var position = source.CanSeek ? source.Position : (long?)null;
            try
            {
                if (position.HasValue)
                    source.Position = 0;
                source.CopyTo(encoded);
            }
            finally
            {
                if (position.HasValue)
                    source.Position = position.Value;
            }
        }
        else
            throw new NotSupportedException($"Clipboard image format '{format}' has unsupported data ({value?.GetType().Name ?? "null"}).");

        if (format == DataFormats.Dib || format == DataFormats.GetDataFormat(17).Name)
        {
            using var bmp = new MemoryStream(WrapDibAsBmp(encoded.ToArray()));
            return BitmapDecoder.Create(bmp, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        }
        encoded.Position = 0;
        return BitmapDecoder.Create(encoded, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
    }

    private static byte[] WrapDibAsBmp(byte[] dib)
    {
        // CF_DIB/CF_DIBV5 omit the 14-byte BMP file header required by WIC.
        if (dib.Length < 12)
            throw new InvalidDataException("Clipboard DIB header is truncated.");
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (headerSize is not (12 or 40 or 108 or 124) || headerSize > dib.Length)
            throw new InvalidDataException("Clipboard DIB header is unsupported or truncated.");

        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(headerSize == 12 ? 10 : 14));
        var colorsUsed = headerSize == 12 ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(32));
        var colorCount = colorsUsed != 0 ? colorsUsed : bitCount <= 8 ? 1u << bitCount : 0;
        long pixelOffset = headerSize + (long)colorCount * (headerSize == 12 ? 3 : 4);
        if (headerSize == 40)
        {
            var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16));
            pixelOffset += compression switch { 3 => 12, 6 => 16, _ => 0 };
        }
        if (headerSize == 124)
        {
            var profileOffset = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(112));
            var profileSize = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(116));
            if (profileSize != 0 && profileOffset == pixelOffset)
                pixelOffset += profileSize;
        }
        if (pixelOffset >= dib.Length)
            throw new InvalidDataException("Clipboard DIB pixel data is missing or truncated.");

        var bmp = new byte[checked(dib.Length + 14)];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2), (uint)bmp.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10), (uint)(pixelOffset + 14));
        dib.CopyTo(bmp, 14);
        return bmp;
    }
}
