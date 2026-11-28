using System.Text.Json;

namespace SquadDash;

internal static class SquadAcquisitionPolicy
{
    private static readonly JsonElement Evidence = LoadEvidence();
    public static string NpmVersion => Evidence.GetProperty("npm").GetProperty("approvedVersion").GetString()!;
    public static string NpmRegistry => Evidence.GetProperty("npm").GetProperty("registry").GetString()!;
    public static string NpmRegistryArguments => $"--registry={NpmRegistry} --@bradygaster:registry={NpmRegistry}";
    public static string NativeBlocker => Evidence.GetProperty("winget").GetProperty("blocker").GetString()!;

    private static JsonElement LoadEvidence()
    {
        using var stream = typeof(SquadAcquisitionPolicy).Assembly.GetManifestResourceStream(
            "SquadDash.Assets.squad-acquisition-evidence.v1.json")
            ?? throw new InvalidOperationException("Acquisition blocked: pin evidence is missing.");
        using var document = JsonDocument.Parse(stream);
        var evidence = document.RootElement;
        var npm = evidence.GetProperty("npm");
        var version = npm.GetProperty("approvedVersion").GetString();
        if (evidence.GetProperty("schemaVersion").GetInt32() != 1 ||
            version != SquadRuntimeCompatibility.BaselineCliVersion ||
            npm.GetProperty("registry").GetString() != "https://registry.npmjs.org" ||
            !npm.GetProperty("packages").EnumerateArray().Any(package =>
                package.GetProperty("name").GetString() == "@bradygaster/squad-cli" &&
                package.GetProperty("version").GetString() == version &&
                package.GetProperty("integrity").GetString()?.StartsWith("sha512-", StringComparison.Ordinal) == true) ||
            evidence.GetProperty("winget").GetProperty("approvedVersion").ValueKind != JsonValueKind.Null ||
            string.IsNullOrWhiteSpace(evidence.GetProperty("winget").GetProperty("blocker").GetString()))
            throw new InvalidOperationException("Acquisition blocked: pin evidence does not match the approved policy.");
        return evidence.Clone();
    }
}
