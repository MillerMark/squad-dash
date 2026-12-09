extern alias ProductionApp;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using App = ProductionApp::SquadDash;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class SquadAcquisitionQualificationTests {
    private static string EvidencePath => Path.Combine(SquadComposedRuntimeContractTests.RepositoryRoot,
        "SquadDash.Tests", "Fixtures", "SquadCompatibility", "focused-default-qualification.v1.json");

    [Test]
    public void AcquisitionDefault_IsNotLegacyBaselineOrEmbeddedSdk() {
        using var document = JsonDocument.Parse(File.ReadAllText(EvidencePath));
        var evidence = document.RootElement;
        Assert.Multiple(() => {
            Assert.That(evidence.GetProperty("taskId").GetString(), Is.EqualTo("SQUADCOMPAT-20261124-011"));
            Assert.That(evidence.GetProperty("selectedCandidate").GetProperty("version").GetString(), Is.EqualTo("2.0.0"));
            Assert.That(App.SquadAcquisitionPolicy.DefaultNpmVersion, Is.EqualTo("2.0.0"));
            Assert.That(App.SquadAcquisitionPolicy.NpmVersion,
                Is.EqualTo(evidence.GetProperty("selectedCandidate").GetProperty("version").GetString()));
            Assert.That(App.SquadAcquisitionPolicy.NpmVersion, Is.Not.EqualTo(App.SquadRuntimeCompatibility.BaselineCliVersion));
            Assert.That(App.SquadRuntimeCompatibility.BaselineCliVersion, Is.EqualTo("0.12.0"));
        });
        using var sdk = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            SquadComposedRuntimeContractTests.RepositoryRoot, "Squad.SDK", "package.json")));
        Assert.That(sdk.RootElement.GetProperty("dependencies").GetProperty("@bradygaster/squad-sdk").GetString(),
            Is.EqualTo("0.9.5-insider.1"));
    }

    [Test]
    public void ProductionResource_MatchesSourceAndRecordedQualifiedClosure() {
        var resourcePath = Path.Combine(SquadComposedRuntimeContractTests.RepositoryRoot,
            "SquadDash", "Assets", "squad-acquisition-evidence.v1.json");
        using var stream = typeof(App.SquadAcquisitionPolicy).Assembly.GetManifestResourceStream(
            "SquadDash.Assets.squad-acquisition-evidence.v1.json");
        Assert.That(stream, Is.Not.Null);
        using var embedded = new MemoryStream();
        stream!.CopyTo(embedded);
        Assert.That(embedded.ToArray(), Is.EqualTo(File.ReadAllBytes(resourcePath)),
            "A stale or mismatched packaged acquisition resource must not qualify.");
        embedded.Position = 0;
        var npm = App.SquadAcquisitionPolicy.ReadEvidence(embedded).GetProperty("npm");
        var closurePath = Path.Combine(SquadComposedRuntimeContractTests.RepositoryRoot,
            npm.GetProperty("closure").GetProperty("path").GetString()!);
        Assert.That(Hash(closurePath), Is.EqualTo(npm.GetProperty("closure").GetProperty("sha256").GetString()));
        using var closure = JsonDocument.Parse(File.ReadAllText(closurePath));
        using var evidence = JsonDocument.Parse(File.ReadAllText(EvidencePath));
        foreach (var package in npm.GetProperty("packages").EnumerateArray()) {
            var locked = closure.RootElement.GetProperty("packages")
                .GetProperty("node_modules/" + package.GetProperty("name").GetString());
            Assert.That(package.GetProperty("version").GetString(), Is.EqualTo(locked.GetProperty("version").GetString()));
            Assert.That(package.GetProperty("integrity").GetString(), Is.EqualTo(locked.GetProperty("integrity").GetString()));
        }
        Assert.That(npm.GetProperty("packages")[0].GetProperty("integrity").GetString(),
            Is.EqualTo(evidence.RootElement.GetProperty("selectedCandidate").GetProperty("integrity").GetString()));
        Assert.That(npm.GetProperty("packages")[0].GetProperty("installedPackageJsonSha256").GetString(),
            Is.EqualTo(evidence.RootElement.GetProperty("installation").GetProperty("executableIdentity")
                .GetProperty("packageJsonSha256").GetString()));
    }

    [TestCase("approvedVersion")]
    [TestCase("cliVersion")]
    [TestCase("cliIntegrity")]
    [TestCase("cliPackageIdentity")]
    [TestCase("sdkVersion")]
    [TestCase("sdkIntegrity")]
    [TestCase("closure")]
    [TestCase("registry")]
    [TestCase("nodeEngine")]
    [TestCase("native")]
    [TestCase("missingPackage")]
    [TestCase("missingProperty")]
    [TestCase("malformed")]
    [TestCase("missingResource")]
    public void PackageMismatch_BlocksPromotionThroughProductionResourceReader(string mismatch) {
        var resource = JsonNode.Parse(File.ReadAllText(Path.Combine(SquadComposedRuntimeContractTests.RepositoryRoot,
            "SquadDash", "Assets", "squad-acquisition-evidence.v1.json")))!;
        var npm = resource["npm"]!;
        switch (mismatch) {
            case "approvedVersion": npm["approvedVersion"] = "0.12.0"; break;
            case "cliVersion": npm["packages"]![0]!["version"] = "0.12.0"; break;
            case "cliIntegrity": npm["packages"]![0]!["integrity"] = "sha512-wrong"; break;
            case "cliPackageIdentity": npm["packages"]![0]!["installedPackageJsonSha256"] = new string('0', 64); break;
            case "sdkVersion": npm["packages"]![1]!["version"] = "0.9.5-insider.1"; break;
            case "sdkIntegrity": npm["packages"]![1]!["integrity"] = "sha512-wrong"; break;
            case "closure": npm["closure"]!["sha256"] = new string('0', 64); break;
            case "registry": npm["registry"] = "https://unqualified.invalid"; break;
            case "nodeEngine": npm["nodeEngine"] = ">=22.5.0"; break;
            case "native": resource["winget"]!["approvedVersion"] = "2.0.0"; break;
            case "missingPackage": npm["packages"]!.AsArray().RemoveAt(1); break;
            case "missingProperty": npm.AsObject().Remove("approvedVersion"); break;
        }
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(mismatch == "malformed" ? "{" : resource.ToJsonString()));
        var error = Assert.Throws<InvalidOperationException>(() =>
            App.SquadAcquisitionPolicy.ReadEvidence(mismatch == "missingResource" ? null : stream));
        Assert.That(error!.Message, Does.Contain("Acquisition blocked"));
    }

    [Test]
    public async Task PromotedDefault_ProductionSessionStartupIsNotHostRepairOrInit() {
        using var workspace = new TestWorkspace();
        var candidate = new App.ResolvedCliCandidate(
            App.CliSelectionMode.WorkspaceLocal, App.CliInstallSource.WorkspaceNpm, App.CliRuntimeType.NodeScript,
            @"C:\qualification\node.exe", @"C:\qualification\cli-entry.js", App.SquadAcquisitionPolicy.NpmVersion, true,
            App.CliCapabilityStatus.Supported, null, new App.CliUpdateInstruction(null, false, null, null));
        var binding = new App.SquadRuntimeBinding(workspace.RootPath, 1, candidate,
            App.SquadRuntimeCompatibility.Assess(candidate), App.SquadWorkspaceMutationSafety.Observe(workspace.RootPath),
            () => true);
        const string script = """
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            $session = if ($request.type -eq 'prepare_session' -and $request.protectCasting) { 'protected-session' } else { 'unprotected-session' }
            Write-Output ('{"type":"session_ready","sessionId":"' + $session + '","requestId":"' + $request.requestId + '"}')
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """;
        var launches = 0;
        await using var bridge = new App.SquadSdkProcess(() => {
            launches++;
            var start = new ProcessStartInfo("powershell.exe") {
                WorkingDirectory = workspace.RootPath, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
                start.ArgumentList.Add(argument);
            return start;
        }) { RuntimeBindingProvider = () => binding };
        Assert.That(App.SquadCliCommands.InstallLocalCli.Arguments, Does.EndWith("@bradygaster/squad-cli@2.0.0"));
        Assert.That(App.SquadInstallerService.GetHostMutationBlockReason(workspace.RootPath, binding.Assessment),
            Is.Not.Null);
        var session = await bridge.PrepareSessionAsync(workspace.RootPath).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.That(session, Is.EqualTo("protected-session"));
        Assert.That(launches, Is.EqualTo(1));
        Assert.That(Directory.Exists(workspace.GetPath(".squad")), Is.False);
    }

    [Test]
    public void AcquisitionOnlyUi_DoesNotAnnounceWorkspaceInstalledOrStartFirstTurn() {
        var source = File.ReadAllText(Path.Combine(SquadComposedRuntimeContractTests.RepositoryRoot,
            "SquadDash", "MainWindow.xaml.cs"));
        var acquisition = source.IndexOf("if (result.Success && result.AcquisitionOnly)", StringComparison.Ordinal);
        var initialized = source.IndexOf(
            "if (result.Success && _currentInstallationState?.IsSquadInstalledForActiveDirectory == true)",
            StringComparison.Ordinal);
        Assert.That(acquisition, Is.GreaterThanOrEqualTo(0).And.LessThan(initialized));
        var acquisitionUi = source[acquisition..initialized];
        Assert.That(acquisitionUi, Does.Contain("workspace initialization remains unavailable")
            .And.Contain("result.Message").And.Contain("return;")
            .And.Not.Contain("Starting the first Squad turn"));
    }

    [Test]
    public async Task PromotedDefault_DoesNotEnableUnsupportedUpgradeDoctorOrHostRepair() {
        using var workspace = new TestWorkspace();
        var candidate = new App.ResolvedCliCandidate(
            App.CliSelectionMode.WorkspaceLocal, App.CliInstallSource.WorkspaceNpm, App.CliRuntimeType.NodeScript,
            @"C:\qualification\node.exe", @"C:\qualification\cli-entry.js", App.SquadAcquisitionPolicy.NpmVersion, true,
            App.CliCapabilityStatus.Supported, null, new App.CliUpdateInstruction(null, false, null, null));
        var resolver = new SelectedResolution(candidate);
        var runner = new NoMutationRunner();
        var installer = new App.SquadInstallerService(runner, resolver);
        var recovery = new App.WorkspaceUpgradeRecoveryStore(workspace.GetPath("recovery"));
        var upgrade = new App.WorkspaceUpgradeService(runner, installer, resolver, true,
            ["upgrade", "--dry-run"], "Not source-qualified.", recoveryStore: recovery);
        var roots = new Dictionary<string, string> { ["project"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var preview = await upgrade.DryRunAsync(candidate, workspace.RootPath);
        Assert.That(preview.Status, Is.EqualTo(App.WorkspaceUpgradePreviewStatus.Unavailable));
        Assert.That(preview.Approval, Is.Null);
        Assert.That((await upgrade.PrepareAsync(candidate, workspace.RootPath)).Prepared, Is.False);
        Assert.That((await upgrade.UpgradeAsync(candidate, workspace.RootPath)).Outcome,
            Is.EqualTo(App.WorkspaceUpgradeOutcome.Blocked));
        Assert.That((await installer.RunDoctorAsync(workspace.RootPath, candidate)).Success, Is.False);
        Assert.That(App.SquadInstallerService.EnsureSquadDashUniverseFiles(workspace.RootPath, candidate).Success, Is.False);
        Assert.That(App.SquadInstallerService.GetHostMutationBlockReason(workspace.RootPath,
            App.SquadRuntimeCompatibility.Assess(candidate)), Does.Contain("qualified legacy runtime"));
        Assert.That(runner.Calls, Is.Zero);
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
    }

    [Test]
    public void PromotionDisposition_RequiresFinalReleaseEvidenceAndOwnedHandoff() {
        using var document = JsonDocument.Parse(File.ReadAllText(EvidencePath));
        var evidence = document.RootElement;
        var directory = Path.GetDirectoryName(EvidencePath)!;
        Assert.Multiple(() => {
            Assert.That(evidence.GetProperty("qualificationProducer").GetString(), Is.EqualTo("SQUADCOMPAT-20261124-011"));
            Assert.That(evidence.GetProperty("promotion").GetBoolean(), Is.True);
            Assert.That(evidence.GetProperty("previousDefault").GetString(), Is.EqualTo("0.12.0"));
            Assert.That(evidence.GetProperty("effectiveDefault").GetString(), Is.EqualTo(App.SquadAcquisitionPolicy.NpmVersion));
            Assert.That(evidence.GetProperty("promotedDefault").GetString(), Is.EqualTo("2.0.0"));
            Assert.That(evidence.GetProperty("remainingWork").GetArrayLength(), Is.Zero);
        });
        var package = evidence.GetProperty("finalPackage");
        using var inspection = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,
            package.GetProperty("inspectionReport").GetString()!)));
        var report = inspection.RootElement;
        Assert.Multiple(() => {
            Assert.That(package.GetProperty("qualified").GetBoolean(), Is.True);
            Assert.That(report.GetProperty("configuration").GetString(), Is.EqualTo("Release"));
            Assert.That(report.GetProperty("acquisitionVersion").GetString(), Is.EqualTo("2.0.0"));
            Assert.That(report.GetProperty("embeddedSdkVersion").GetString(), Is.EqualTo("0.9.5-insider.1"));
            Assert.That(package.GetProperty("sha256").GetString(),
                Is.EqualTo(report.GetProperty("artifacts")[1].GetProperty("sha256").GetString()));
        });
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,
            evidence.GetProperty("continuation").GetProperty("artifactManifest").GetString()!)));
        foreach (var artifact in manifest.RootElement.EnumerateArray()) {
            var relative = artifact.GetProperty("path").GetString()!;
            Assert.That(Path.IsPathRooted(relative), Is.False);
            Assert.That(relative, Does.Not.Contain(".."));
            Assert.That(Hash(Path.Combine(directory, relative)), Is.EqualTo(artifact.GetProperty("sha256").GetString()), relative);
        }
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
            Assert.That(result.AcquisitionOnly, Is.False);
            Assert.That(result.Message, Does.Contain("initialization is unavailable for Squad 2.x")
                .And.Contain("external-host state").And.Contain("No init command was run"));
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
