using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace SquadDash;

// A file handle is not thread-affine, unlike a Mutex held across await. Closing the
// process releases the lock; the persistent file itself is never evidence of activity.
internal sealed class WorkspaceExecutionLease : IDisposable {
    private FileStream? _handle;

    private WorkspaceExecutionLease(FileStream handle) => _handle = handle;

    public static WorkspaceExecutionLease? TryAcquire(string workspaceFolder) {
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceFolder)).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SquadDash", "execution-locks");
        Directory.CreateDirectory(directory);
        try {
            return new(new FileStream(Path.Combine(directory, key + ".lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) {
            return null;
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _handle, null)?.Dispose();
}
