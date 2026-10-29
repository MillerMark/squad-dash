using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SquadDash;

/// <summary>Shared clipboard helpers used across the application.</summary>
internal static class ClipboardUtilities
{
    private static readonly Lazy<Task<Dispatcher>> WriterDispatcher = new(StartWriterDispatcher);
    private static readonly ClipboardWriteCoordinator Writer = new(RunOnStaAsync);

    internal static async Task RunOnStaAsync(Action action)
    {
        var dispatcher = await WriterDispatcher.Value.ConfigureAwait(false);
        await dispatcher.InvokeAsync(action, DispatcherPriority.Background).Task.ConfigureAwait(false);
    }

    internal static Task<ClipboardWriteResult> SetTextAsync(string? text) =>
        string.IsNullOrEmpty(text)
            ? Task.FromResult(ClipboardWriteResult.Failure("There is no text to copy."))
            : Writer.WriteAsync(() => Clipboard.SetDataObject(text, copy: true));

    internal static Task<ClipboardWriteResult> SetImageAsync(BitmapSource? image)
    {
        if (image is null)
            return Task.FromResult(ClipboardWriteResult.Failure("There is no image to copy."));
        // Snapshot on the caller's STA before handing WPF data to the clipboard STA.
        var snapshot = image.Clone();
        snapshot.Freeze();
        return Writer.WriteAsync(() => Clipboard.SetImage(snapshot));
    }

    // Cut/command handlers must know the result before deleting text. Do not wait for
    // the async writer or add retry sleeps on these synchronous compatibility paths.
    internal static ClipboardWriteResult TrySetText(string? text) =>
        string.IsNullOrEmpty(text)
            ? ClipboardWriteResult.Failure("There is no text to copy.")
            : Writer.TryWrite(() => Clipboard.SetDataObject(text, copy: true));

    private static Task<Dispatcher> StartWriterDispatcher()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "SquadDash clipboard STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    /// <summary>
    /// Appends <paramref name="newText"/> to whatever text is already on the clipboard,
    /// separated by CRLF. If the clipboard is empty or holds non-text data the text
    /// simply replaces the current contents (same behaviour as a plain copy).
    /// </summary>
    internal static void AppendToClipboard(string newText)
    {
        var result = string.IsNullOrEmpty(newText)
            ? ClipboardWriteResult.Failure("There is no text to append.")
            : Writer.TryWrite(() =>
            {
                string existing = Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;
                string combined = string.IsNullOrEmpty(existing) ? newText : existing + "\r\n" + newText;
                Clipboard.SetDataObject(combined, copy: true);
            });
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Error);
    }
}

internal sealed record ClipboardWriteResult(bool Succeeded, string? Error)
{
    internal static ClipboardWriteResult Success() => new(true, null);

    internal static ClipboardWriteResult Failure(string error)
    {
        SquadDashTrace.Write("Clipboard", error);
        return new(false, error);
    }
}

internal sealed class ClipboardWriteCoordinator(Func<Action, Task> runOnSta)
{
    internal const int MaxAttempts = 3;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task<ClipboardWriteResult> WriteAsync(Action write)
    {
        // Reject overlapping requests rather than accumulating an unbounded queue of
        // stale clipboard writes. The user can retry after the active copy finishes.
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
            return ClipboardWriteResult.Failure("Another copy is in progress. Please try again.");
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await runOnSta(write).ConfigureAwait(false);
                    return ClipboardWriteResult.Success();
                }
                catch (ExternalException ex) when (attempt < MaxAttempts)
                {
                    SquadDashTrace.Write("Clipboard", $"Clipboard busy (attempt {attempt}): {ex.Message}");
                    await Task.Delay(TimeSpan.FromMilliseconds(UiTimingConstants.ClipboardRetryBackoffUnitMs * attempt)).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsExpectedFailure(ex))
                {
                    return ClipboardWriteResult.Failure($"Copy failed: {ex.Message}");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal ClipboardWriteResult TryWrite(Action write)
    {
        if (!_gate.Wait(0))
            return ClipboardWriteResult.Failure("Another copy is in progress. Please try again.");
        try
        {
            write();
            return ClipboardWriteResult.Success();
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            return ClipboardWriteResult.Failure($"Copy failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static bool IsExpectedFailure(Exception ex) =>
        ex is ExternalException or InvalidOperationException or ArgumentException
            or System.Security.SecurityException or NotSupportedException;
}
