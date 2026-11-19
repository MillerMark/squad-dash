using System.Threading;

namespace SquadDash;

/// <summary>
/// Prevents a delayed prompt submission from consuming a draft after another
/// submission path has already claimed it.
/// </summary>
internal sealed class PromptSubmissionGate
{
    private long _version;

    public long Capture() => Volatile.Read(ref _version);

    public void RecordSubmission() => Interlocked.Increment(ref _version);

    public bool TryClaim(long capturedVersion) =>
        Interlocked.CompareExchange(ref _version, capturedVersion + 1, capturedVersion) == capturedVersion;
}
