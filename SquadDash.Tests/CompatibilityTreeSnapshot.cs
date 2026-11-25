using System.Security.Cryptography;

namespace SquadDash.Tests;

internal static class CompatibilityTreeSnapshot {
    // Roots include project, main checkout, linked team and isolated external profile.
    // Missing paths and directory entries are evidence too, even with no file bytes.
    public static SortedDictionary<string, string> Capture(
        IReadOnlyDictionary<string, string> roots,
        IEnumerable<string>? expectedAbsentPaths = null) {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, root) in roots.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            CaptureEntry(root, name, result);
        foreach (var path in expectedAbsentPaths ?? [])
            result.Add("watched:" + path, File.Exists(path) ? Hash(path) :
                Directory.Exists(path) ? "directory" : "absent");
        return result;
    }

    private static void CaptureEntry(string path, string key, IDictionary<string, string> result) {
        if (!File.Exists(path) && !Directory.Exists(path)) {
            result.Add(key, "absent");
            return;
        }
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Snapshot refuses unbounded reparse target: {path}");
        if (File.Exists(path)) {
            result.Add(key, Hash(path));
            return;
        }
        result.Add(key, "directory");
        foreach (var entry in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
            CaptureEntry(entry, key + "\\" + Path.GetFileName(entry), result);
    }

    private static string Hash(string path) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
}
