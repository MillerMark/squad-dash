using System;
using System.IO;

namespace SquadDash;

internal static class FileSystemPaths {
    internal static string Normalize(string path) {
        var fullPath = Path.GetFullPath(path);
        var ordinaryPath = fullPath;
        if (fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            ordinaryPath = @"\\" + fullPath[8..];
        else if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                 fullPath.Length >= 7 && char.IsAsciiLetter(fullPath[4]) &&
                 fullPath[5] == ':' && fullPath[6] == '\\')
            ordinaryPath = fullPath[4..];

        // Other device namespaces (for example volume GUIDs) have no ordinary path equivalent.
        if (ordinaryPath != fullPath && !RequiresExtendedSyntax(ordinaryPath))
            fullPath = ordinaryPath;
        return Path.TrimEndingDirectorySeparator(fullPath);
    }

    internal static string ToExtendedPath(string path) {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            return fullPath;
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    private static bool RequiresExtendedSyntax(string path) {
        if (path.Contains('/'))
            return true;
        foreach (var component in path.Split('\\')) {
            // Stripping the prefix must not redirect deletion to a differently named directory.
            if (component.EndsWith('.') || component.EndsWith(' '))
                return true;
            var name = component.Split('.')[0].TrimEnd(' ');
            if (name.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
                return true;
            if (name.Length == 4 &&
                (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                (name[3] is >= '0' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3'))
                return true;
        }
        return false;
    }
}
