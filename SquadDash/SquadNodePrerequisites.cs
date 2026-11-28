using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace SquadDash;

internal static class SquadNodePrerequisites
{
    // The bridge's qualified dependency graph is stricter than the CLI package's own floor.
    public const string BridgeNodeEngine = "^22.13.0 || >=24";
    public const string Cli2NodeEngine = ">=22.5.0";
    public const string BaselineCliNodeEngine = ">=22.5.0";
    public const string BaselineAcquisitionNodeEngine = ">=22.12.0";
    public static readonly Version BridgeMinimumVersion = new(22, 13, 0);

    public static bool TryParseVersion(string? value, out Version version) =>
        SquadRuntimeCompatibility.TryParseVersion(value?.Trim(), out version);

    public static string? GetCliEngineRequirement(string? cliVersion, string? installedEngine)
    {
        if (!string.IsNullOrWhiteSpace(installedEngine))
            return installedEngine;
        if (cliVersion?.TrimStart('v', 'V') == SquadRuntimeCompatibility.BaselineCliVersion)
            return BaselineCliNodeEngine;
        return TryParseVersion(cliVersion, out var cli) && cli.Major == 2 ? Cli2NodeEngine : null;
    }

    // Unknown engine syntax fails closed rather than treating an unchecked runtime as suitable.
    public static bool SatisfiesEngine(string? nodeVersion, string? engine)
    {
        if (!TryParseVersion(nodeVersion, out var node) ||
            nodeVersion!.Split('+')[0].Contains('-') || string.IsNullOrWhiteSpace(engine))
            return false;
        foreach (var alternative in engine.Split("||", StringSplitOptions.TrimEntries))
        {
            var terms = Regex.Matches(alternative, @"(>=|<=|>|<|=|\^|~)?\s*(\d+)(?:\.(\d+|[xX*]))?(?:\.(\d+|[xX*]))?|\*");
            var remainder = Regex.Replace(alternative, @"(>=|<=|>|<|=|\^|~)?\s*(\d+)(?:\.(\d+|[xX*]))?(?:\.(\d+|[xX*]))?|\*", "");
            if (terms.Count == 0 || !string.IsNullOrWhiteSpace(remainder))
                continue;
            var matches = true;
            foreach (Match term in terms)
            {
                if (term.Value == "*") continue;
                if (!int.TryParse(term.Groups[2].Value, out var major)) { matches = false; break; }
                var hasMinor = int.TryParse(term.Groups[3].Value, out var minor);
                var hasPatch = int.TryParse(term.Groups[4].Value, out var patch);
                if ((!hasMinor && term.Groups[3].Value.Any(char.IsDigit)) ||
                    (!hasPatch && term.Groups[4].Value.Any(char.IsDigit)) ||
                    (!hasMinor && hasPatch))
                {
                    matches = false;
                    break;
                }
                var floor = new Version(major, hasMinor ? minor : 0, hasPatch ? patch : 0);
                var comparison = node.CompareTo(floor);
                matches &= term.Groups[1].Value switch
                {
                    ">=" => comparison >= 0,
                    ">" => hasPatch ? comparison > 0 : hasMinor
                        ? node.Major > major || node.Major == major && node.Minor > minor : node.Major > major,
                    "<=" => hasPatch ? comparison <= 0 : hasMinor
                        ? node.Major < major || node.Major == major && node.Minor <= minor : node.Major <= major,
                    "<" => comparison < 0,
                    "^" => comparison >= 0 && node.Major == major &&
                        (major > 0 || !hasMinor || node.Minor == minor && (minor > 0 || !hasPatch || node.Build == patch)),
                    "~" => comparison >= 0 && node.Major == major && (!hasMinor || node.Minor == minor),
                    _ => node.Major == major && (!hasMinor || node.Minor == minor) && (!hasPatch || node.Build == patch)
                };
            }
            if (matches) return true;
        }
        return false;
    }
}
