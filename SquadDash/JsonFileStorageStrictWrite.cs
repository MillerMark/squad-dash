using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace SquadDash;

internal sealed class JsonFileCommitRetrySettings {
    private readonly Func<int, int> _delayMillisecondsForAttempt;

    public static JsonFileCommitRetrySettings Default { get; } =
        new(20, attempt => Math.Min(10 * attempt, 250));

    public int MaxAttempts { get; }

    public JsonFileCommitRetrySettings(int maxAttempts, Func<int, int> delayMillisecondsForAttempt) {
        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        ArgumentNullException.ThrowIfNull(delayMillisecondsForAttempt);
        MaxAttempts = maxAttempts;
        _delayMillisecondsForAttempt = delayMillisecondsForAttempt;
    }

    public int GetDelayMilliseconds(int attempt) {
        if (attempt < 1)
            throw new ArgumentOutOfRangeException(nameof(attempt));
        var delay = _delayMillisecondsForAttempt(attempt);
        return delay >= 0
            ? delay
            : throw new InvalidOperationException("A commit retry delay cannot be negative.");
    }
}

internal static partial class JsonFileStorage {
    private const long SlowAtomicWriteTraceMilliseconds = 1_000;

    // Windows ReplaceFile/MoveFile can transiently fail with IOException
    // ("Unable to remove the file to be replaced") or UnauthorizedAccessException when the
    // destination is briefly locked by another process (antivirus, Search indexer, Explorer,
    // or a lingering read handle) even though the caller has serialized its own writers.
    // A bounded retry-with-backoff absorbs these transient locks without masking real errors.
    /// <summary>
    /// Opt-in replace-only commit: a failed write leaves the previous destination intact.
    /// Unlike AtomicWrite, this never falls back to overwriting the destination in place.
    /// The caller must serialize writers and create the containing directory.
    /// </summary>
    public static void AtomicWritePreservingPrevious<T>(
        string path,
        T payload,
        JsonFileCommitRetrySettings? retrySettings = null) {
        retrySettings ??= JsonFileCommitRetrySettings.Default;
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var totalSw = Stopwatch.StartNew();
        var phaseSw = Stopwatch.StartNew();
        var gc0Before = GC.CollectionCount(0);
        var gc1Before = GC.CollectionCount(1);
        var gc2Before = GC.CollectionCount(2);
        long serializedBytes = 0;
        long serializeMs = 0;
        long durableFlushMs = 0;
        long commitMs = 0;
        JsonFileCommitDiagnostics commitDiagnostics = default;
        try {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                JsonSerializer.Serialize(stream, payload, PrettyPrint);
                serializedBytes = stream.Position;
                serializeMs = phaseSw.ElapsedMilliseconds;
                phaseSw.Restart();
                stream.Flush(flushToDisk: true);
                durableFlushMs = phaseSw.ElapsedMilliseconds;
            }

            phaseSw.Restart();
            commitDiagnostics = CommitReplacingPreviousWithDiagnostics(temporaryPath, path, retrySettings);
            commitMs = phaseSw.ElapsedMilliseconds;
            totalSw.Stop();
            if (totalSw.ElapsedMilliseconds >= SlowAtomicWriteTraceMilliseconds) {
                try {
                    SquadDashTrace.Write(
                        TraceCategory.Performance,
                        $"JSON_ATOMIC_WRITE_SLOW totalMs={totalSw.ElapsedMilliseconds} serializeMs={serializeMs} " +
                        $"durableFlushMs={durableFlushMs} commitMs={commitMs} commitAttempts={commitDiagnostics.Attempts} " +
                        $"retryDelayMs={commitDiagnostics.RetryDelayMilliseconds} bytes={serializedBytes} " +
                        $"gc0Delta={GC.CollectionCount(0) - gc0Before} gc1Delta={GC.CollectionCount(1) - gc1Before} " +
                        $"gc2Delta={GC.CollectionCount(2) - gc2Before} managedThreadId={Environment.CurrentManagedThreadId} path={path}");
                }
                catch {
                    // Diagnostics must never turn a durable write into an apparent failure.
                }
            }
        }
        finally {
            try {
                File.Delete(temporaryPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) {
                // Cleanup must not hide the commit error or turn a durable commit into a false failure.
                SquadDashTrace.Write("ButtonsStore", $"Temporary JSON cleanup failed for '{temporaryPath}': {ex.Message}");
            }
        }
    }

    // Commits the already-written temp file onto the destination, retrying transient Windows
    // sharing locks. On failure the destination is left untouched (ReplaceFile/MoveFile do not
    // modify the destination when they throw), preserving the "previous destination intact" guarantee.
    private static void CommitReplacingPrevious(
        string temporaryPath,
        string path,
        JsonFileCommitRetrySettings retrySettings) =>
        _ = CommitReplacingPreviousWithDiagnostics(temporaryPath, path, retrySettings);

    private static JsonFileCommitDiagnostics CommitReplacingPreviousWithDiagnostics(
        string temporaryPath,
        string path,
        JsonFileCommitRetrySettings retrySettings) {
        long retryDelayMilliseconds = 0;
        for (var attempt = 1; ; attempt++) {
            try {
                if (File.Exists(path))
                    File.Replace(temporaryPath, path, destinationBackupFileName: null);
                else
                    File.Move(temporaryPath, path);
                return new JsonFileCommitDiagnostics(attempt, retryDelayMilliseconds);
            }
            catch (Exception ex) when (attempt < retrySettings.MaxAttempts && IsTransientCommitLock(ex)) {
                var delayMilliseconds = retrySettings.GetDelayMilliseconds(attempt);
                retryDelayMilliseconds += delayMilliseconds;
                Thread.Sleep(delayMilliseconds);
            }
        }
    }

    private readonly record struct JsonFileCommitDiagnostics(int Attempts, long RetryDelayMilliseconds);

    // FileNotFoundException/DirectoryNotFoundException indicate the temp file or directory is
    // genuinely gone, not a transient lock, so they are not retried.
    private static bool IsTransientCommitLock(Exception ex) =>
        ex is UnauthorizedAccessException ||
        (ex is IOException and not FileNotFoundException and not DirectoryNotFoundException);
}
