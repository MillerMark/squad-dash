extern alias ProductionApp;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using App = ProductionApp::SquadDash;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class SquadAcquisitionQualificationTests {
    private static string EvidencePath => Path.Combine(SquadComposedRuntimeContractTests.RepositoryRoot,
        "SquadDash.Tests", "Fixtures", "SquadCompatibility", "focused-default-qualification.v1.json");

    [Test]
    public void IncompleteQualification_RetainsPriorDefaultAndIndependentVersionDimensions() {
        using var document = JsonDocument.Parse(File.ReadAllText(EvidencePath));
        var evidence = document.RootElement;
        Assert.Multiple(() => {
            Assert.That(evidence.GetProperty("taskId").GetString(), Is.EqualTo("SQUADCOMPAT-20261124-011"));
            Assert.That(evidence.GetProperty("status").GetString(), Is.EqualTo("partial-promotion-blocked"));
            Assert.That(evidence.GetProperty("promotion").GetBoolean(), Is.False);
            Assert.That(evidence.GetProperty("promotedDefault").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(evidence.GetProperty("finalPackage").GetProperty("qualified").GetBoolean(), Is.False);
            Assert.That(evidence.GetProperty("selectedCandidate").GetProperty("version").GetString(), Is.EqualTo("2.0.0"));
            Assert.That(App.SquadAcquisitionPolicy.NpmVersion, Is.EqualTo(evidence.GetProperty("previousDefault").GetString()));
            Assert.That(App.SquadRuntimeCompatibility.BaselineCliVersion, Is.EqualTo("0.12.0"));
        });
        using var sdk = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            SquadComposedRuntimeContractTests.RepositoryRoot, "Squad.SDK", "package.json")));
        Assert.That(sdk.RootElement.GetProperty("dependencies").GetProperty("@bradygaster/squad-sdk").GetString(),
            Is.EqualTo("0.9.5-insider.1"));
    }

    [Test]
    public void CandidateClosureAndEvidenceArtifacts_MatchRecordedIdentities() {
        using var document = JsonDocument.Parse(File.ReadAllText(EvidencePath));
        var evidence = document.RootElement;
        var directory = Path.GetDirectoryName(EvidencePath)!;
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,
            evidence.GetProperty("artifactManifest").GetString()!)));
        Assert.That(manifest.RootElement.GetArrayLength(), Is.GreaterThanOrEqualTo(10));
        foreach (var artifact in manifest.RootElement.EnumerateArray()) {
            var relative = artifact.GetProperty("path").GetString()!;
            Assert.That(Path.IsPathRooted(relative), Is.False);
            Assert.That(relative, Does.Not.Contain(".."));
            Assert.That(Hash(Path.Combine(directory, relative)), Is.EqualTo(artifact.GetProperty("sha256").GetString()), relative);
        }
        using var closure = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "step011", "candidate-package-lock.json")));
        var packages = closure.RootElement.GetProperty("packages");
        var candidate = packages.GetProperty("node_modules/@bradygaster/squad-cli");
        Assert.Multiple(() => {
            Assert.That(candidate.GetProperty("version").GetString(), Is.EqualTo("2.0.0"));
            Assert.That(candidate.GetProperty("integrity").GetString(),
                Is.EqualTo(evidence.GetProperty("selectedCandidate").GetProperty("integrity").GetString()));
            Assert.That(packages.GetProperty("node_modules/@bradygaster/squad-sdk").GetProperty("version").GetString(),
                Is.EqualTo("2.0.0"), "The CLI closure is not the independently embedded SDK.");
        });
    }

    [Test]
    public async Task CandidateBootstrapBlocker_IsNotPermissionToWeakenManagedStateProtection() {
        using var workspace = new TestWorkspace();
        var candidate = new App.ResolvedCliCandidate(
            App.CliSelectionMode.WorkspaceLocal, App.CliInstallSource.WorkspaceNpm, App.CliRuntimeType.NodeScript,
            @"C:\qualification\node.exe", @"C:\qualification\cli-entry.js", "2.0.0", true,
            App.CliCapabilityStatus.Supported, null, new App.CliUpdateInstruction(null, false, null, null));
        await AssertBlockedBootstrap(workspace.RootPath, new SelectedResolution(candidate));
    }

    [Test, Explicit("Uses only a preinstalled exact candidate; set SQUADCOMPAT_011_PREFIX and SQUADCOMPAT_011_NODE.")]
    public async Task RealCandidate_ProductionResolutionOpeningAndUpgradeSafety() {
        var prefix = Environment.GetEnvironmentVariable("SQUADCOMPAT_011_PREFIX");
        var node = Environment.GetEnvironmentVariable("SQUADCOMPAT_011_NODE");
        Assert.That(prefix, Is.Not.Null.And.Not.Empty);
        Assert.That(node, Is.Not.Null.And.Not.Empty);
        Assert.That(Path.IsPathFullyQualified(prefix!), Is.True);
        Assert.That(Path.IsPathFullyQualified(node!), Is.True);
        var entry = Path.Combine(prefix!, "node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js");
        var manifest = Path.Combine(prefix!, "node_modules", "@bradygaster", "squad-cli", "package.json");
        Assert.That(File.Exists(entry), Is.True, "This test must not acquire a candidate.");
        Assert.That(Hash(entry), Is.EqualTo("9cb3f7b62e969f99f90a7029e1275e0d02c397045849e4d47f1c3f5794c9db9b"));
        Assert.That(Hash(manifest), Is.EqualTo("b1d45a7e12673f52ddd05fc2c89051d41f99e001c6da49b2588cdc012587ff9e"));

        using var workspace = new TestWorkspace();
        var probes = new VersionOnlyRunner(prefix!, node!, entry, workspace.GetPath("profile"));
        var resolver = new App.SquadCliResolutionService(probes, new NodeOnlyEnvironment(node!));
        var candidate = await resolver.ResolveWithModeAsync(App.CliSelectionMode.WorkspaceLocal, prefix!);
        Assert.Multiple(() => {
            Assert.That(candidate.IsAvailable, Is.True, candidate.ProbeError);
            Assert.That(candidate.Version, Is.EqualTo("2.0.0"));
            Assert.That(candidate.EntryScriptPath, Is.EqualTo(entry));
            Assert.That(candidate.NodeExecutablePath, Is.EqualTo(node));
            Assert.That(candidate.NodeVersion, Is.Not.Null.And.Not.Empty);
            Assert.That(candidate.NodeEngineRequirement, Does.Contain(">=22.5.0").And.Contain(">=22.12.0"));
            Assert.That(probes.Calls, Is.EqualTo(2));
        });

        foreach (var managed in new[] { false, true }) {
            var project = workspace.GetPath(managed ? "minimal-v2" : "legacy");
            Directory.CreateDirectory(Path.Combine(project, ".squad", "casting"));
            File.WriteAllText(Path.Combine(project, ".squad", "config.json"),
                managed ? """{"version":1,"stateBackend":"local"}""" : """{"version":1,"teamRoot":".squad"}""");
            File.WriteAllText(Path.Combine(project, ".squad", "team.md"), "# Existing team\n");
            File.WriteAllText(Path.Combine(project, ".squad", "casting", "registry.json"),
                managed ? """{"managed":true,"agents":{}}""" : """{"agents":{}}""");
            var roots = new Dictionary<string, string> { ["project"] = project };
            var before = CompatibilityTreeSnapshot.Capture(roots);
            TestContext.Out.WriteLine($"{(managed ? "minimal-v2" : "legacy")} before: {JsonSerializer.Serialize(before)}");
            var settings = new App.ApplicationSettingsStore(workspace.GetPath("host", managed + ".json"));
            var pending = new App.WorkspacePendingUpgradeStore(settings);
            var recovery = new App.WorkspaceUpgradeRecoveryStore(workspace.GetPath("recovery", managed.ToString()));
            var opening = new App.SquadWorkspaceOpeningService(recoveryStore: recovery);
            var runner = new NoMutationRunner();
            var selected = new SelectedResolution(candidate);
            var upgrade = new App.WorkspaceUpgradeService(runner, new App.SquadInstallerService(runner, selected),
                selected, true, ["upgrade", "--dry-run"], "Not source-qualified.",
                recoveryStore: recovery, pendingStore: pending);
            var preview = await upgrade.DryRunAsync(candidate, project);
            Assert.That(preview.Status, Is.EqualTo(App.WorkspaceUpgradePreviewStatus.Unavailable));
            Assert.That(preview.Approval, Is.Null);
            Assert.That((await upgrade.PrepareAsync(candidate, project)).Prepared, Is.False);
            Assert.That((await upgrade.UpgradeAsync(candidate, project)).Outcome, Is.EqualTo(App.WorkspaceUpgradeOutcome.Blocked));
            await pending.SavePendingAsync(project, "0.12.0");
            var deferred = await pending.GetAsync(project);
            for (var repeat = 0; repeat < 2; repeat++) {
                var opened = opening.Open(project, candidate);
                Assert.That(opened.InstallationState.RuntimeAssessment!.Lane, Is.EqualTo(App.SquadRuntimeLane.Two));
                Assert.That(await pending.GetAsync(project), Is.EqualTo(deferred));
                var after = CompatibilityTreeSnapshot.Capture(roots);
                Assert.That(after, Is.EqualTo(before));
                TestContext.Out.WriteLine($"open {repeat + 1} after: {JsonSerializer.Serialize(after)}");
            }
            Assert.That(upgrade.GetRecovery(project), Is.Null);
            Assert.That(runner.Calls, Is.Zero);
            TestContext.Out.WriteLine($"{(managed ? "minimal-v2" : "legacy")}: repeat/deferred/blocked-upgrade opening preserved {before.Count} snapshot entries; zero mutation commands.");
        }

        var empty = workspace.GetPath("bootstrap");
        Directory.CreateDirectory(empty);
        await AssertBlockedBootstrap(empty, new SelectedResolution(candidate));
        TestContext.Out.WriteLine($"Real CLI {candidate.Version}; Node {candidate.NodeVersion}; {candidate.NodeEngineRequirement}; bootstrap blocked by production host-repair policy.");
    }

    private static async Task AssertBlockedBootstrap(string project, App.ISquadCliResolutionService resolver) {
        var runner = new NoMutationRunner();
        var before = CompatibilityTreeSnapshot.Capture(new Dictionary<string, string> { ["project"] = project });
        var result = await new App.SquadInstallerService(runner, resolver).InstallAsync(project);
        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Does.Contain("Host workspace repairs require a qualified legacy runtime"));
            Assert.That(runner.Calls, Is.Zero);
            Assert.That(CompatibilityTreeSnapshot.Capture(new Dictionary<string, string> { ["project"] = project }), Is.EqualTo(before));
        });
    }

    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private sealed class NodeOnlyEnvironment(string node) : App.IEnvironmentProvider {
        public string? GetEnvironmentVariable(string name, EnvironmentVariableTarget target) =>
            name == "PATH" && target == EnvironmentVariableTarget.Process ? Path.GetDirectoryName(node) : null;
        public bool FileExists(string path) => File.Exists(path);
    }

    private sealed class VersionOnlyRunner(string prefix, string node, string entry, string profile) : App.IProcessRunner {
        internal int Calls { get; private set; }
        public async Task<App.CliInvocationResult> RunAsync(string fileName, string[] args, TimeSpan timeout) {
            Assert.That(fileName, Is.EqualTo(node));
            Assert.That(args, Is.EqualTo(new[] { "--version" }).Or.EqualTo(new[] { entry, "--version" }));
            Calls++;
            var start = new ProcessStartInfo(fileName) {
                WorkingDirectory = prefix, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in args) start.ArgumentList.Add(argument);
            foreach (var variable in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA" })
                start.Environment[variable] = profile;
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var cancellation = new CancellationTokenSource(timeout);
            try { await process.WaitForExitAsync(cancellation.Token); }
            catch (OperationCanceledException) {
                process.Kill(entireProcessTree: true);
                throw;
            }
            return new(process.ExitCode, await stdout, await stderr, false);
        }
    }

    private sealed class SelectedResolution(App.ResolvedCliCandidate candidate) : App.ISquadCliResolutionService {
        public Task<App.ResolvedCliCandidate> ResolveAsync(string workspaceDir) => Task.FromResult(candidate);
        public Task<App.ResolvedCliCandidate> ResolveWithModeAsync(App.CliSelectionMode mode, string workspaceDir) => Task.FromResult(candidate);
        public Task<App.ResolvedCliCandidate> ProbeVersionAsync(App.ResolvedCliCandidate selected) => Task.FromResult(selected);
    }

    private sealed class NoMutationRunner : App.ISquadCommandRunner {
        internal int Calls { get; private set; }
        private Task<App.SquadCommandResult> Reject() {
            Calls++;
            throw new AssertionException("Qualification must not run a mutation command.");
        }
        public Task<App.SquadCommandResult> RunAsync(App.SquadCliCommandDefinition command, string activeDirectory) => Reject();
        public Task<App.SquadCommandResult> RunAsync(App.ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments) => Reject();
        public Task<App.SquadCommandResult> RunAsync(App.ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments, CancellationToken cancellationToken) => Reject();
    }
}
