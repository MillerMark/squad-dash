using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadInstallationCompatibilityTests {
    [Test]
    public void AcquisitionEvidence_MatchesLockedAndInstalledArtifacts_WithoutNetwork() {
        var root = FindRepositoryRoot();
        using var evidence = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "SquadDash", "Assets",
            "squad-acquisition-evidence.v1.json")));
        using var locked = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "package-lock.json")));
        using var contract = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "SquadDash.Tests", "Fixtures",
            "SquadCompatibility", "compatibility-fixture-contract.v1.json")));
        var npm = evidence.RootElement.GetProperty("npm");
        Assert.That(SquadAcquisitionPolicy.NpmVersion, Is.EqualTo(npm.GetProperty("approvedVersion").GetString()));
        Assert.That(SquadAcquisitionPolicy.NpmRegistry, Is.EqualTo(npm.GetProperty("registry").GetString()));
        foreach (var package in npm.GetProperty("packages").EnumerateArray()) {
            var name = package.GetProperty("name").GetString()!;
            var entry = locked.RootElement.GetProperty("packages").GetProperty("node_modules/" + name);
            var bytes = File.ReadAllBytes(Path.Combine(root, "node_modules", name.Replace('/', Path.DirectorySeparatorChar), "package.json"));
            using var installed = JsonDocument.Parse(bytes);
            Assert.That(entry.GetProperty("version").GetString(), Is.EqualTo(package.GetProperty("version").GetString()));
            Assert.That(entry.GetProperty("integrity").GetString(), Is.EqualTo(package.GetProperty("integrity").GetString()));
            Assert.That(installed.RootElement.GetProperty("version").GetString(), Is.EqualTo(package.GetProperty("version").GetString()));
            Assert.That(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
                Is.EqualTo(package.GetProperty("installedPackageJsonSha256").GetString()));
        }
        Assert.That(npm.GetProperty("packages")[0].GetProperty("installedPackageJsonSha256").GetString(),
            Is.EqualTo(contract.RootElement.GetProperty("artifacts")[0].GetProperty("packageJsonSha256").GetString()));
        Assert.That(evidence.RootElement.GetProperty("winget").GetProperty("approvedVersion").ValueKind,
            Is.EqualTo(JsonValueKind.Null));
        Assert.That(npm.GetProperty("doesNotProve").GetString(), Does.Contain("integration qualification"));
    }

    [TestCase("v20.19.0", false)]
    [TestCase("v22.5.0", false)]
    [TestCase("v22.12.9", false)]
    [TestCase("v22.13.0", true)]
    [TestCase("v22.14.0", true)]
    [TestCase("v23.0.0", false)]
    [TestCase("v24.0.0", true)]
    [TestCase("v26.0.0", true)]
    [TestCase("v22.13.0-preview.1", false)]
    [TestCase("unknown", false)]
    public void BridgeNodeRequirement_UsesProductionEngineIntersection(string version, bool supported) {
        Assert.That(SquadBridgePrerequisites.SupportsNode(version), Is.EqualTo(supported));
    }

    [TestCase("v22.5.0", 0, false)]
    [TestCase("", -1, false)]
    [TestCase("", -1, true)]
    public async Task NativeNodeBoundary_IdentifiesBridgeExecutableAndIndependentRequirement(
        string output, int exitCode, bool timedOut) {
        var runner = new VersionRunner(new CliInvocationResult(exitCode, output, "probe detail", timedOut));
        var result = await SquadBridgePrerequisites.ValidateAsync(@"C:\bridge-node\node.exe", runner);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Does.Contain("Embedded Squad SDK bridge")
                .And.Contain(@"C:\bridge-node\node.exe").And.Contain(SquadBridgePrerequisites.NodeRequirement)
                .And.Contain("independent of the selected Squad CLI"));
            Assert.That(runner.Executable, Is.EqualTo(@"C:\bridge-node\node.exe"));
            Assert.That(runner.Arguments, Is.EqualTo(new[] { "--version" }));
        });
    }

    [Test]
    public async Task BridgeNodePrerequisite_SupportedActualExecutable_Succeeds() {
        var result = await SquadBridgePrerequisites.ValidateAsync(@"C:\bridge-node\node.exe",
            new VersionRunner(new CliInvocationResult(0, "v22.13.0\n", "", false)));
        Assert.That(result.Success, Is.True);
    }

    [Test]
    public void PrerequisiteEvidence_IsLockedProductionMetadata_NotDevelopmentTooling() {
        var root = FindRepositoryRoot();
        using var cliLock = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "package-lock.json")));
        using var bridgeLock = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Squad.SDK", "package-lock.json")));
        var cli = cliLock.RootElement.GetProperty("packages").GetProperty("node_modules/@bradygaster/squad-cli");
        var packages = bridgeLock.RootElement.GetProperty("packages");
        Assert.Multiple(() => {
            Assert.That(cli.GetProperty("version").GetString(), Is.EqualTo("0.12.0"));
            Assert.That(cli.GetProperty("engines").GetProperty("node").GetString(), Is.EqualTo(">=22.5.0"));
            Assert.That(cli.GetProperty("integrity").GetString(), Does.StartWith("sha512-"));
            var cliCopilot = cliLock.RootElement.GetProperty("packages").GetProperty("node_modules/@github/copilot-sdk");
            Assert.That(cliCopilot.GetProperty("version").GetString(), Is.EqualTo("1.0.11"));
            Assert.That(cliCopilot.GetProperty("engines").GetProperty("node").GetString(),
                Is.EqualTo("^20.19.0 || >=22.12.0"));
            Assert.That(SquadNodePrerequisites.SatisfiesEngine("22.11.9",
                cliCopilot.GetProperty("engines").GetProperty("node").GetString()), Is.False);
            Assert.That(SquadNodePrerequisites.SatisfiesEngine("22.12.0",
                cliCopilot.GetProperty("engines").GetProperty("node").GetString()), Is.True);
            Assert.That(packages.GetProperty("node_modules/@bradygaster/squad-sdk").GetProperty("version").GetString(),
                Is.EqualTo("0.9.5-insider.1"));
            Assert.That(packages.GetProperty("node_modules/@bradygaster/squad-sdk")
                .GetProperty("engines").GetProperty("node").GetString(), Is.EqualTo(">=22.5.0"));
            foreach (var name in new[] { "eslint-scope", "eslint-visitor-keys", "espree" }) {
                var package = packages.GetProperty("node_modules/" + name);
                Assert.That(package.TryGetProperty("dev", out var dev) && dev.GetBoolean(), Is.False, name);
                Assert.That(package.GetProperty("engines").GetProperty("node").GetString(),
                    Is.EqualTo("^20.19.0 || ^22.13.0 || >=24"), name);
            }
        });
    }

    private static string FindRepositoryRoot() {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "squad-dash.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class VersionRunner(CliInvocationResult result) : IProcessRunner {
        public string? Executable { get; private set; }
        public string[]? Arguments { get; private set; }

        public Task<CliInvocationResult> RunAsync(string fileName, string[] args, TimeSpan timeout) {
            Executable = fileName;
            Arguments = args;
            return Task.FromResult(result);
        }
    }
}
