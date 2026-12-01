using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace SquadDash;

// The qualified 0.12 source also patches these two dependency files. Never snapshot
// only the file list printed by --dry-run: it omits most runEnsureChecks writes.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class WorkspaceUpgradeSnapshot
{
    internal static readonly string[] Scope =
    [
        ".squad", ".ai-team", ".github", ".copilot", ".gitignore", ".gitattributes", ".mcp.json",
        @"node_modules\vscode-jsonrpc\package.json",
        @"node_modules\@github\copilot-sdk\dist\session.js",
        @"packages\squad-cli\node_modules\vscode-jsonrpc\package.json",
        @"packages\squad-cli\node_modules\@github\copilot-sdk\dist\session.js",
        @"node_modules\@bradygaster\squad-cli", @"node_modules\@bradygaster\squad-sdk",
        @"node_modules\@bradygaster\squad-cli\node_modules",
        @"node_modules\@bradygaster\squad-sdk\node_modules"
    ];

    [JsonRequired]
    public SortedDictionary<string, string> Entries { get; set; } = new(StringComparer.Ordinal);
    internal string Fingerprint => Hash(Encoding.UTF8.GetBytes(string.Concat(
        Entries.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Key + "\0" + e.Value + "\n"))));

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static void AssertSafePath(string path)
    {
        var full = Path.GetFullPath(path);
        for (var current = full; current is not null; current = Path.GetDirectoryName(current))
        {
            // GetAttributes also sees dangling reparse points, unlike File.Exists.
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"Upgrade safety refuses linked/reparse path: {current}");
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    using var handle = File.OpenHandle(current, FileMode.Open, FileAccess.Read, FileShare.Read);
                    AssertSafeFileHandle(handle, current);
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
        ref byte information, uint size);

    internal static void WriteExpectedFile(string path, string? expectedHash, byte[] bytes)
    {
        AssertSafePath(path);
        using var stream = new FileStream(path, expectedHash is null ? FileMode.CreateNew : FileMode.Open,
            FileAccess.ReadWrite, FileShare.None);
        AssertSafeFileHandle(stream.SafeFileHandle, path);
        if (expectedHash is not null)
        {
            using var existing = new MemoryStream();
            stream.CopyTo(existing);
            if (Hash(existing.ToArray()) != expectedHash)
                throw new InvalidOperationException($"Upgrade conflict at {path}; file changed before write.");
        }
        stream.Position = 0;
        stream.Write(bytes);
        stream.SetLength(bytes.Length);
        stream.Flush(true);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);

    internal static void CreateNewDirectory(string path)
    {
        AssertSafePath(path);
        if (!CreateDirectoryW(path, IntPtr.Zero))
            throw new IOException($"Upgrade conflict creating directory: {path}",
                new Win32Exception(Marshal.GetLastWin32Error()));
    }

    internal static void DeleteExpectedDirectory(string path)
    {
        AssertSafePath(path);
        using var handle = CreateFileW(path, 0x00010000, 0, IntPtr.Zero,
            3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var information))
            throw new IOException($"Upgrade could not lock directory for deletion: {path}",
                new Win32Exception(Marshal.GetLastWin32Error()));
        if ((information.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            (information.FileAttributes & (uint)FileAttributes.Directory) == 0)
            throw new InvalidOperationException($"Upgrade conflict deleting directory: {path}");
        // The kernel refuses nonempty directories; never recursively delete new content.
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
            throw new IOException($"Upgrade could not delete empty directory: {path}",
                new Win32Exception(Marshal.GetLastWin32Error()));
    }

    internal static void DeleteExpectedFile(string path, string expectedHash)
    {
        AssertSafePath(path);
        // Exclusive read + DELETE access keeps the validated file from changing
        // between comparison and deletion. DeleteOnClose would delete on conflict too.
        using var handle = CreateFileW(path, 0x80000000 | 0x00010000, 0, IntPtr.Zero,
            3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException($"Recovery could not lock file for deletion: {path}",
                new Win32Exception(Marshal.GetLastWin32Error()));
        AssertSafeFileHandle(handle, path);
        using var stream = new FileStream(handle, FileAccess.Read);
        using var content = new MemoryStream();
        stream.CopyTo(content);
        if (Hash(content.ToArray()) != expectedHash)
            throw new InvalidOperationException($"Recovery conflict at {path}; file changed before deletion.");
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
            throw new IOException($"Recovery could not delete validated file: {path}",
                new Win32Exception(Marshal.GetLastWin32Error()));
    }

    internal static void AssertSafeFileHandle(SafeFileHandle handle, string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("Upgrade safety requires Windows handle-based hardlink inspection.");
        ByHandleFileInformation information;
        try
        {
            if (!GetFileInformationByHandle(handle, out information))
                throw new IOException($"Upgrade safety could not inspect file links: {path}",
                    new Win32Exception(Marshal.GetLastWin32Error()));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException("Upgrade safety cannot inspect hardlinks; native file information is unavailable.", ex);
        }
        if ((information.FileAttributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidOperationException($"Upgrade safety expected a regular, unlinked file: {path}");
        if (information.NumberOfLinks != 1)
            throw new InvalidOperationException($"Upgrade safety refuses hardlinked files or unknown link counts: {path}");
    }

    internal static byte[] ReadFileBytes(string path)
    {
        AssertSafePath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        AssertSafeFileHandle(stream.SafeFileHandle, path);
        using var content = new MemoryStream();
        stream.CopyTo(content);
        return content.ToArray();
    }

    private static void ValidateRelativePath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('/') ||
            relative.Split('\\').Any(p => p is ".." or "." or "" ||
                p.EndsWith('.') || p.EndsWith(' ') || p.Any(c => c < 32 || "<>:\"|?*".Contains(c)) ||
                IsDeviceName(p)))
            throw new InvalidOperationException("Invalid or noncanonical path in upgrade snapshot.");
    }

    private static bool IsDeviceName(string component)
    {
        var name = component.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) ||
                name.StartsWith("LPT", StringComparison.Ordinal)) && "123456789\u00b9\u00b2\u00b3".Contains(name[3]));
    }

    internal void ValidateEntries()
    {
        if (Entries is null || Entries.Count > 50000)
            throw new InvalidOperationException("Upgrade snapshot entries are missing or exceed the safety limit.");
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Entries)
        {
            ValidateRelativePath(entry.Key);
            if (entry.Value != "directory" && (entry.Value is null || entry.Value.Length != 64 ||
                entry.Value.Any(c => !char.IsAsciiHexDigit(c) || char.IsLower(c))))
                throw new InvalidOperationException($"Invalid SHA256 or directory marker in upgrade snapshot: {entry.Key}");
            if (!paths.TryAdd(entry.Key, entry.Value))
                throw new InvalidOperationException($"Aliased paths in upgrade snapshot: {entry.Key}");
        }
        foreach (var path in Entries.Keys)
            for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (paths.TryGetValue(parent, out var value) && value != "directory")
                    throw new InvalidOperationException($"File used as a directory in upgrade snapshot: {parent}");
    }

    internal static bool IsWorkspacePath(string relative) =>
        Scope.Any(scope => relative.Equals(scope, StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(scope + "\\", StringComparison.OrdinalIgnoreCase)) ||
        relative.Equals(@".git\config", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals(@".git\HEAD", StringComparison.OrdinalIgnoreCase) ||
        (!relative.Contains('\\') && IsProjectMarker(relative));

    private static bool IsProjectMarker(string name) =>
        name is "package.json" or "go.mod" or "requirements.txt" or "pyproject.toml" or
            "pom.xml" or "build.gradle" or "build.gradle.kts" or "squad-hub.json" ||
        Path.GetExtension(name) is ".csproj" or ".sln" or ".slnx" or ".fsproj" or ".vbproj";

    internal static string Resolve(string root, string relative)
    {
        ValidateRelativePath(relative);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Upgrade snapshot path escapes its root.");
        AssertSafePath(full);
        return full;
    }

    internal static WorkspaceUpgradeSnapshot Capture(string root)
    {
        AssertSafePath(root);
        if (!Directory.Exists(root))
            throw new IOException("Workspace directory does not exist.");
        var snapshot = new WorkspaceUpgradeSnapshot();
        long bytes = 0;
        foreach (var relative in Scope)
            snapshot.Add(root, relative, ref bytes);
        // Project markers determine workflows. Do not copy unrelated root files
        // (especially .env) into a preview or backup.
        foreach (var file in Directory.EnumerateFiles(root))
        {
            var name = Path.GetFileName(file);
            if (IsProjectMarker(name))
                snapshot.Add(root, name, ref bytes);
        }
        if (File.Exists(Path.Combine(root, ".git")))
            throw new InvalidOperationException("Worktree .git pointers require separately qualified external scope; upgrade is blocked.");
        snapshot.Add(root, @".git\config", ref bytes);
        snapshot.Add(root, @".git\HEAD", ref bytes);
        return snapshot;
    }

    internal static WorkspaceUpgradeSnapshot CaptureTree(string root)
    {
        AssertSafePath(root);
        if (!Directory.Exists(root))
            throw new IOException($"Qualified source directory is missing: {root}");
        var snapshot = new WorkspaceUpgradeSnapshot();
        long bytes = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            snapshot.Add(root, Path.GetFileName(entry), ref bytes);
        return snapshot;
    }

    private void Add(string root, string relative, ref long bytes)
    {
        var path = Resolve(root, relative);
        if (Entries.ContainsKey(relative))
            return;
        if (Directory.Exists(path))
        {
            if (Entries.Count > 50000)
                throw new InvalidOperationException("Upgrade snapshot entry limit exceeded.");
            Entries.Add(relative, "directory");
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
                Add(root, Path.Combine(relative, Path.GetFileName(child)), ref bytes);
        }
        else if (File.Exists(path))
        {
            bytes += new FileInfo(path).Length;
            if (bytes > 512L * 1024 * 1024 || Entries.Count > 50000)
                throw new InvalidOperationException("Upgrade safety snapshot limit exceeded (512 MiB / 50,000 entries). Use a reviewed manual upgrade.");
            Entries.Add(relative, Hash(ReadFileBytes(path)));
        }
    }

    internal void CopyTo(string source, string destination)
    {
        ValidateEntries();
        AssertSafePath(source);
        AssertSafePath(destination);
        foreach (var entry in Entries)
        {
            Resolve(source, entry.Key);
            Resolve(destination, entry.Key);
        }
        Directory.CreateDirectory(destination);
        foreach (var entry in Entries)
        {
            var target = Resolve(destination, entry.Key);
            if (entry.Value == "directory")
                Directory.CreateDirectory(target);
            else
            {
                var content = ReadFileBytes(Resolve(source, entry.Key));
                if (Hash(content) != entry.Value)
                    throw new InvalidOperationException("Workspace changed while copying the upgrade snapshot.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                AssertSafeFileHandle(stream.SafeFileHandle, target);
                stream.Write(content);
                stream.Flush(true);
            }
        }
        if (File.Exists(Path.Combine(destination, ".git", "HEAD")))
        {
            // git remote get-url needs a recognizable repository, not its objects.
            Directory.CreateDirectory(Path.Combine(destination, ".git", "objects"));
            Directory.CreateDirectory(Path.Combine(destination, ".git", "refs"));
        }
    }

    internal IEnumerable<string> ChangesFrom(WorkspaceUpgradeSnapshot before) =>
        Entries.Keys.Union(before.Entries.Keys, StringComparer.Ordinal)
            .Where(p => Entries.GetValueOrDefault(p) != before.Entries.GetValueOrDefault(p))
            .OrderBy(p => p, StringComparer.Ordinal);
}
