using System.Text.Json;

namespace SquadDash;

internal static class SquadAcquisitionPolicy
{
    public const string DefaultNpmVersion = "2.0.0";
    public const string DefaultNpmNodeEngine = ">=22.12.0";
    private const string CliIntegrity = "sha512-0P2i1QTGeLl4VRCtqGFBZQPwKOba5cxT6B+sK+zTb7iSHSOtv6XKa8hAbhshgGN+Xt0i0y5J8XBTQqJ8EFmMEA==";
    private const string SdkIntegrity = "sha512-xdglMuJldvW5iIKmT06WMOSUvcMe5JCXg8IL3ncCP2bsMbyv/fDc8A25d0STJQOKvhskMBCA5032vJ+PvNJg+g==";
    private const string CliPackageJsonSha256 = "b1d45a7e12673f52ddd05fc2c89051d41f99e001c6da49b2588cdc012587ff9e";
    private const string ClosureSha256 = "99d61de824cd91788a5eadb5aa210f1585375a5160969b488d3d38126e4a1ff4";
    private static readonly JsonElement Evidence = LoadEvidence();
    public static string NpmVersion => Evidence.GetProperty("npm").GetProperty("approvedVersion").GetString()!;
    public static string NpmRegistry => Evidence.GetProperty("npm").GetProperty("registry").GetString()!;
    public static string NpmRegistryArguments => $"--registry={NpmRegistry} --@bradygaster:registry={NpmRegistry}";
    public static string NativeBlocker => Evidence.GetProperty("winget").GetProperty("blocker").GetString()!;

    private static JsonElement LoadEvidence()
    {
        using var stream = typeof(SquadAcquisitionPolicy).Assembly.GetManifestResourceStream(
            "SquadDash.Assets.squad-acquisition-evidence.v1.json");
        return ReadEvidence(stream);
    }

    internal static JsonElement ReadEvidence(System.IO.Stream? stream)
    {
        if (stream is null)
            throw new InvalidOperationException("Acquisition blocked: pin evidence is missing.");
        try
        {
            using var document = JsonDocument.Parse(stream);
            var evidence = document.RootElement;
            var npm = evidence.GetProperty("npm");
            var packages = npm.GetProperty("packages");
            bool MatchesPackage(string name, string integrity) => packages.EnumerateArray().Any(package =>
                package.GetProperty("name").GetString() == name &&
                package.GetProperty("version").GetString() == DefaultNpmVersion &&
                package.GetProperty("integrity").GetString() == integrity &&
                (name != "@bradygaster/squad-cli" ||
                    package.GetProperty("installedPackageJsonSha256").GetString() == CliPackageJsonSha256));
            if (evidence.GetProperty("schemaVersion").GetInt32() != 1 ||
                npm.GetProperty("approvedVersion").GetString() != DefaultNpmVersion ||
                npm.GetProperty("registry").GetString() != "https://registry.npmjs.org" ||
                npm.GetProperty("nodeEngine").GetString() != DefaultNpmNodeEngine ||
                npm.GetProperty("closure").GetProperty("sha256").GetString() != ClosureSha256 ||
                packages.GetArrayLength() != 2 ||
                !MatchesPackage("@bradygaster/squad-cli", CliIntegrity) ||
                !MatchesPackage("@bradygaster/squad-sdk", SdkIntegrity) ||
                evidence.GetProperty("winget").GetProperty("approvedVersion").ValueKind != JsonValueKind.Null ||
                string.IsNullOrWhiteSpace(evidence.GetProperty("winget").GetProperty("blocker").GetString()))
                throw new InvalidOperationException("Pin evidence does not match the approved policy.");
            return evidence.Clone();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidOperationException("Acquisition blocked: pin evidence does not match the approved policy.", ex);
        }
    }
}
