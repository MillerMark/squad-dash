using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadCliResolutionServiceTests
{
    [TestCase("Squad v0.13.1-preview.2+vendor.07", "0.13.1-preview.2+vendor.07", "preview")]
    [TestCase("2.0.0-insider.20261128+sha.abc", "2.0.0-insider.20261128+sha.abc", "insider")]
    [TestCase("2.0.0+build.8", "2.0.0+build.8", "stable")]
    [TestCase("3.0.0", "3.0.0", "stable")]
    [TestCase("0.13.0.1", null, null)]
    [TestCase("0.13.0-01", null, null)]
    [TestCase("version unknown", null, null)]
    public async Task ProbeVersion_IsOffline_AndPreservesFullIdentity(string output, string? version, string? channel)
    {
        using var fixture = new Fixture();
        var path = fixture.Native("native", output);
        var candidate = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.CustomPath, path);
        Assert.Multiple(() =>
        {
            Assert.That(candidate.Version, Is.EqualTo(version));
            Assert.That(candidate.ReleaseChannel, Is.EqualTo(channel));
            Assert.That(candidate.IsAvailable, Is.EqualTo(version is not null));
            Assert.That(candidate.IsPresent, Is.True);
            Assert.That(candidate.ExecutablePath, Is.EqualTo(path));
            Assert.That(candidate.UpdateInstruction.TargetVersion, Is.Null);
            Assert.That(fixture.Calls.Count, Is.EqualTo(1));
        });
    }

    [TestCase(true, 0)]
    [TestCase(false, 1)]
    [TestCase(false, -1)]
    public async Task FailedProbe_ClearsPrivileges_AndCanRetrySameInstallation(bool timedOut, int exitCode)
    {
        using var fixture = new Fixture();
        var path = fixture.Native("native");
        var good = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.NativeSystem, fixture.Root);
        fixture.Versions[path] = new(exitCode, "", "broken", timedOut);
        var failed = await fixture.Service.ProbeVersionAsync(good);
        Assert.Multiple(() =>
        {
            Assert.That(failed.IsAvailable, Is.False);
            Assert.That(failed.IsPresent, Is.True);
            Assert.That(failed.Version, Is.Null);
            Assert.That(failed.ProbeError, Is.Not.Empty);
            Assert.That(failed.AgentCmdSupport, Is.EqualTo(CliCapabilityStatus.Unknown));
            Assert.That(failed.UpdateInstruction.CanAutoUpdate, Is.False);
            Assert.That(SquadRuntimeCompatibility.Assess(failed).PersonalSquadEligible, Is.False);
        });
        fixture.Versions[path] = Success("0.12.0");
        Assert.That((await fixture.Service.ProbeVersionAsync(failed)).IsAvailable, Is.True);
    }

    [Test]
    public async Task LaunchFailure_IsDiagnostic_NotAnException()
    {
        using var fixture = new Fixture();
        var path = fixture.Native("native");
        fixture.ThrowOnPath = path;
        var candidate = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.NativeSystem, fixture.Root);
        Assert.That(candidate.IsAvailable, Is.False);
        Assert.That(candidate.ProbeError, Does.Contain("cannot launch"));
    }

    [TestCase("broken")]
    [TestCase("timeout")]
    [TestCase("unparseable")]
    public async Task Auto_BrokenNativeCannotMaskUsableWorkspace(string failure)
    {
        using var fixture = new Fixture();
        var native = fixture.Native("native");
        fixture.Versions[native] = failure switch
        {
            "timeout" => new(0, "", "", true),
            "unparseable" => Success("unknown"),
            _ => new(1, "", "broken", false)
        };
        var entry = fixture.Workspace("0.12.0");
        var result = await fixture.Service.ResolveAsync(fixture.Root);
        Assert.That(result.IsAvailable, Is.True);
        Assert.That(result.DetectedSource, Is.EqualTo(CliInstallSource.WorkspaceNpm));
        Assert.That(result.EntryScriptPath, Is.EqualTo(entry));
        Assert.That(result.SelectionMode, Is.EqualTo(CliSelectionMode.Auto));
        Assert.That(fixture.Calls.Count(c => c.FileName == native), Is.EqualTo(1));
    }

    [Test]
    public async Task Auto_PrefersUsableNative_WithoutNodeOrNpm()
    {
        using var fixture = new Fixture();
        var native = fixture.Native("native", "2.0.0");
        fixture.Workspace("0.12.0");
        var result = await fixture.Service.ResolveAsync(fixture.Root);
        Assert.That(result.ExecutablePath, Is.EqualTo(native));
        Assert.That(result.IsAvailable, Is.True);
        Assert.That(result.NodeVersion, Is.Null);
        Assert.That(fixture.Calls.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task Auto_PrefersWorkspaceBeforeGlobal_ThenSkipsUnusableWorkspace()
    {
        using var fixture = new Fixture();
        var workspaceEntry = fixture.Workspace("2.0.0");
        var globalEntry = fixture.Global("0.12.0", ">=20.0.0");
        var good = await fixture.Service.ResolveAsync(fixture.Root);
        Assert.That(good.DetectedSource, Is.EqualTo(CliInstallSource.WorkspaceNpm));
        fixture.Node("v20.9.0");
        var fallback = await fixture.Service.ResolveAsync(fixture.Root);
        Assert.That(fallback.DetectedSource, Is.EqualTo(CliInstallSource.GlobalNpm));
        Assert.That(fallback.EntryScriptPath, Is.EqualTo(globalEntry));
        Assert.That(fallback.EntryScriptPath, Is.Not.EqualTo(workspaceEntry));
        Assert.That(fallback.IsAvailable, Is.True);
    }

    [TestCase(CliSelectionMode.NativeSystem)]
    [TestCase(CliSelectionMode.WorkspaceLocal)]
    [TestCase(CliSelectionMode.GlobalNpm)]
    [TestCase(CliSelectionMode.CustomPath)]
    public async Task ExplicitBrokenSelection_NeverSwitchesToAnotherSource(CliSelectionMode mode)
    {
        using var fixture = new Fixture();
        var native = fixture.Native("native");
        var local = fixture.Workspace("0.12.0");
        var global = fixture.Global("0.12.0");
        var path = mode switch
        {
            CliSelectionMode.WorkspaceLocal => local,
            CliSelectionMode.GlobalNpm => global,
            _ => native
        };
        fixture.Versions[path] = new(1, "", "selected source broken", false);
        var result = await fixture.Service.ResolveWithModeAsync(mode, mode == CliSelectionMode.CustomPath ? path : fixture.Root);
        Assert.That(result.IsAvailable, Is.False);
        Assert.That(result.SelectionMode, Is.EqualTo(mode));
        Assert.That(result.EntryScriptPath ?? result.ExecutablePath, Is.EqualTo(path));
    }

    [TestCase(".js")]
    [TestCase(".mjs")]
    public async Task CustomScript_UsesActualNodeAndEntry(string extension)
    {
        using var fixture = new Fixture();
        var node = fixture.Node();
        var entry = fixture.File("custom" + extension);
        fixture.Versions[entry] = Success("2.1.0-preview.3+sha.abc");
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.CustomPath, entry);
        Assert.Multiple(() =>
        {
            Assert.That(result.RuntimeType, Is.EqualTo(CliRuntimeType.NodeScript));
            Assert.That(result.ExecutablePath, Is.EqualTo(node));
            Assert.That(result.NodeExecutablePath, Is.EqualTo(node));
            Assert.That(result.EntryScriptPath, Is.EqualTo(entry));
            Assert.That(result.IsAvailable, Is.True);
            Assert.That(result.DetectedSource, Is.EqualTo(CliInstallSource.Custom));
            Assert.That(fixture.Calls.Any(c => c.FileName == node && c.Args.SequenceEqual([entry, "--version"])), Is.True);
            Assert.That(fixture.Calls.Any(c => c.FileName == entry), Is.False);
        });
    }

    [Test]
    public async Task PersistedCustomSelection_UsesSavedScriptNotWorkspace()
    {
        using var fixture = new Fixture();
        fixture.Node();
        var entry = fixture.File("custom.mjs");
        fixture.Versions[entry] = Success("2.0.0");
        var service = new SquadCliResolutionService(fixture, fixture, new Selection(CliSelectionMode.CustomPath, entry));
        var result = await service.ResolveAsync(fixture.Root);
        Assert.That(result.EntryScriptPath, Is.EqualTo(entry));
    }

    [Test]
    public async Task PersistedGlobalSelection_OverridesUsableNativeAndWorkspace()
    {
        using var fixture = new Fixture();
        fixture.Native("native");
        fixture.Workspace("0.12.0");
        var global = fixture.Global("2.0.0");
        var service = new SquadCliResolutionService(fixture, fixture, new Selection(CliSelectionMode.GlobalNpm));
        var result = await service.ResolveAsync(fixture.Root);
        Assert.That(result.EntryScriptPath, Is.EqualTo(global));
    }

    [Test]
    public async Task CustomScriptWithoutNode_IsPresentButUnavailable()
    {
        using var fixture = new Fixture();
        var script = fixture.File("standalone.mjs");
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.CustomPath, script);
        Assert.That(result.IsAvailable, Is.False);
        Assert.That(result.IsPresent, Is.True);
        Assert.That(result.ProbeError, Does.Contain("Node executable"));
        Assert.That(fixture.Calls, Is.Empty);
    }

    [TestCase("2.0.0", null, "22.4.9", false)]
    [TestCase("2.0.0", null, "22.5.0", true)]
    [TestCase("2.0.0", null, "24.0.0", true)]
    [TestCase("2.0.0", ">=20.0.0", "22.4.9", false)]
    [TestCase("2.0.0", ">=24.0.0", "22.5.0", false)]
    [TestCase("0.12.0", ">=22.5.0", "22.4.9", false)]
    [TestCase("0.12.0", ">=22.5.0", "22.5.0", true)]
    [TestCase("0.12.0", ">=22.5.0", "24.0.0", true)]
    [TestCase("0.9.5", ">=18.0.0", "18.0.0", true)]
    [TestCase("0.9.5", ">=18.0.0", "17.9.0", false)]
    [TestCase("0.9.5", null, "18.0.0", true)]
    [TestCase("0.12.0", "not an engine", "24.0.0", false)]
    public async Task NodeRequirements_AreSourceSpecific(string cli, string? engine, string node, bool available)
    {
        using var fixture = new Fixture();
        fixture.Workspace(cli, engine);
        fixture.Node("v" + node);
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.WorkspaceLocal, fixture.Root);
        Assert.That(result.IsAvailable, Is.EqualTo(available));
        Assert.That(result.NodeVersion, Is.EqualTo(node));
        Assert.That(result.PackageJsonPath, Does.EndWith("package.json"));
        Assert.That(result.NodeEngineRequirement, Is.EqualTo(engine ?? (cli.StartsWith("2.") ? ">=22.5.0" : null)));
        if (!available) Assert.That(result.ProbeError, Does.Contain("Node"));
    }

    [TestCase("v22.5.0", false)]
    [TestCase("v22.11.9", false)]
    [TestCase("v22.12.0", true)]
    [TestCase("v24.0.0", true)]
    public async Task LegacyCli_EnforcesItsActualBundledCopilotEngine(string nodeVersion, bool available)
    {
        using var fixture = new Fixture();
        fixture.Workspace("0.12.0");
        fixture.Node(nodeVersion);
        fixture.File(Path.Combine("node_modules", "@bradygaster", "squad-cli", "package.json"),
            """{"bin":{"squad":"dist/custom-entry.js"},"engines":{"node":">=22.5.0"},"dependencies":{"@bradygaster/squad-sdk":"0.12.0"}}""");
        fixture.File(Path.Combine("node_modules", "@bradygaster", "squad-sdk", "package.json"),
            """{"engines":{"node":">=22.5.0"},"dependencies":{"@github/copilot-sdk":"^1.0.9"}}""");
        var dependency = fixture.File(Path.Combine("node_modules", "@github", "copilot-sdk", "package.json"),
            """{"version":"1.0.11","engines":{"node":">=22.12.0"}}""");
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.WorkspaceLocal, fixture.Root);
        Assert.That(result.IsAvailable, Is.EqualTo(available));
        Assert.That(result.NodeEngineRequirement, Does.Contain(">=22.12.0"));
        if (!available) Assert.That(result.ProbeError, Does.Contain(dependency).And.Contain(">=22.12.0"));
    }

    [TestCase("22.4.9", false)]
    [TestCase("22.5.0", true)]
    [TestCase("24.0.0", true)]
    public async Task Shim_ProbesAdjacentNode_NotDifferentPathNode(string adjacentVersion, bool available)
    {
        using var fixture = new Fixture();
        fixture.Node("v24.0.0");
        var shim = fixture.File(Path.Combine("custom shim", "squad&shim.cmd"));
        var adjacent = fixture.File(Path.Combine("custom shim", "node.exe"));
        fixture.Versions[shim] = Success("2.0.0");
        fixture.Versions[adjacent] = Success("v" + adjacentVersion);
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.CustomPath, shim);
        Assert.That(result.NodeExecutablePath, Is.EqualTo(adjacent));
        Assert.That(result.IsAvailable, Is.EqualTo(available));
        Assert.That(fixture.Calls.Any(c => c.FileName == "cmd.exe" &&
            c.Args.SequenceEqual(["/d", "/s", "/c", $"{CliCmdEscaping.CmdQuoteToken(shim)} --version"])), Is.True);
    }

    [Test]
    public async Task NodeScriptAlsoUsesAdjacentShimNode()
    {
        using var fixture = new Fixture();
        fixture.Workspace("2.0.0");
        var adjacent = fixture.File(Path.Combine("node_modules", ".bin", "node.exe"));
        fixture.Versions[adjacent] = Success("v22.4.0");
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.WorkspaceLocal, fixture.Root);
        Assert.That(result.ExecutablePath, Is.EqualTo(adjacent));
        Assert.That(result.IsAvailable, Is.False);
    }

    [Test]
    public async Task CustomNpmShim_ReadsItsInstalledPackageEngine()
    {
        using var fixture = new Fixture();
        fixture.Global("0.12.0", ">=22.5.0");
        var shim = Path.Combine(fixture.Root, "global", "squad.cmd");
        var adjacent = fixture.File(Path.Combine("global", "node.exe"));
        fixture.Versions[shim] = Success("0.12.0");
        fixture.Versions[adjacent] = Success("v22.4.0");
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.CustomPath, shim);
        Assert.That(result.NodeEngineRequirement, Is.EqualTo(">=22.5.0"));
        Assert.That(result.IsAvailable, Is.False);
        Assert.That(result.NodeExecutablePath, Is.EqualTo(adjacent));
        Assert.That(result.DetectedSource, Is.EqualTo(CliInstallSource.Custom));
    }

    [Test]
    public async Task ShimCannotUseNodeOnlyInUserPath_WhenProcessWillNotExecuteIt()
    {
        using var fixture = new Fixture();
        fixture.UserPath = Path.GetDirectoryName(fixture.Node())!;
        fixture.Paths.Clear();
        var shim = fixture.File("custom.cmd");
        fixture.Versions[shim] = Success("2.0.0");
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.CustomPath, shim);
        Assert.That(result.IsAvailable, Is.False);
        Assert.That(result.NodeExecutablePath, Is.Null);
    }

    [TestCase("not node", 0, false)]
    [TestCase("v24.0.0", 1, false)]
    [TestCase("v24.0.0", 0, true)]
    public async Task NodeProbeFailure_IsNotUsable(string output, int exitCode, bool timeout)
    {
        using var fixture = new Fixture();
        fixture.Workspace("2.0.0");
        var node = fixture.Node();
        fixture.Versions[node] = new(exitCode, output, "", timeout);
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.WorkspaceLocal, fixture.Root);
        Assert.That(result.IsAvailable, Is.False);
        Assert.That(result.AgentCmdSupport, Is.EqualTo(CliCapabilityStatus.Unknown));
    }

    [TestCase("bradygaster.Squad", "bradygaster.Squad")]
    [TestCase("BradyGaster.SquadCLI", "BradyGaster.SquadCLI")]
    [TestCase("Unrelated.Squad", null)]
    public async Task Winget_RetainsExactPackageProvenance_WithoutInventingPublishedTarget(string package, string? expectedId)
    {
        using var fixture = new Fixture();
        var path = fixture.Native(Path.Combine("Microsoft", "WinGet", "Packages", package + "_hash"), "0.12.0");
        var result = await fixture.Service.ResolveAsync(fixture.Root);
        result = await fixture.Service.DiscoverUpdateAsync(result);
        Assert.Multiple(() =>
        {
            Assert.That(result.DetectedSource, Is.EqualTo(CliInstallSource.NativeWinget));
            Assert.That(result.PackageId, Is.EqualTo(expectedId));
            Assert.That(result.ProvenancePath, Is.EqualTo(path));
            Assert.That(result.UpdateInstruction.TargetVersion, Is.Null);
            Assert.That(result.UpdateInstruction.CanAutoUpdate, Is.False);
            Assert.That(result.UpdateInstruction.UpdateCommand, Is.Null);
            Assert.That(result.UpdateInstruction.DisplayMessage, Does.Contain(expectedId ?? "ambiguous"));
            Assert.That(fixture.Calls.Count, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task WingetLinkWithoutResolvedIdentity_IsConservative()
    {
        using var fixture = new Fixture();
        fixture.Native(Path.Combine("Microsoft", "WinGet", "Links"));
        var result = await fixture.Service.ResolveAsync(fixture.Root);
        Assert.That(result.PackageId, Is.Null);
        Assert.That(result.UpdateInstruction.DisplayMessage, Does.Contain("ambiguous"));
    }

    [TestCase("bradygaster.Squad")]
    [TestCase("BradyGaster.SquadCLI")]
    public async Task CustomNative_RetainsPackageProvenanceWithoutChangingSelection(string package)
    {
        using var fixture = new Fixture();
        var path = fixture.Native(Path.Combine("Microsoft", "WinGet", "Packages", package + "_hash"));
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.CustomPath, path);
        Assert.That(result.DetectedSource, Is.EqualTo(CliInstallSource.Custom));
        Assert.That(result.PackageId, Is.EqualTo(package));
        Assert.That(result.ProvenancePath, Is.EqualTo(path));
        Assert.That(result.UpdateInstruction.CanAutoUpdate, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExplicitGlobal_DoesNotReturnUnverifiedNativeShim(bool prefixTimeout)
    {
        using var fixture = new Fixture();
        var shim = fixture.File(Path.Combine("unrelated", "squad.cmd"));
        fixture.Paths.Add(Path.GetDirectoryName(shim)!);
        fixture.PrefixResult = prefixTimeout ? new(-1, "", "", true) : Success(fixture.Root);
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.GlobalNpm, fixture.Root);
        Assert.That(result.DetectedSource, Is.EqualTo(CliInstallSource.GlobalNpm));
        Assert.That(result.IsAvailable, Is.False);
        Assert.That(result.ExecutablePath, Is.Empty);
    }

    [Test]
    public async Task Global_SkipsUnrelatedShimBeforeVerifiedPrefix()
    {
        using var fixture = new Fixture();
        var shim = fixture.File(Path.Combine("unrelated", "squad.cmd"));
        fixture.Paths.Add(Path.GetDirectoryName(shim)!);
        var global = fixture.Global("2.0.0");
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.GlobalNpm, fixture.Root);
        Assert.That(result.EntryScriptPath, Is.EqualTo(global));
        Assert.That(result.PackageId, Is.EqualTo("@bradygaster/squad-cli"));
    }

    [Test]
    public async Task Global_ResolvesInstalledPackageOutsidePath()
    {
        using var fixture = new Fixture();
        var entry = fixture.Global("2.0.0-preview.1");
        fixture.Paths.Remove(Path.Combine(fixture.Root, "global"));
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.GlobalNpm, fixture.Root);
        Assert.That(result.EntryScriptPath, Is.EqualTo(entry));
        Assert.That(result.IsAvailable, Is.True);
        Assert.That(SquadCliCommands.GetNewGlobalInstallVersion(result), Is.Null);
    }

    [TestCase(CliSelectionMode.WorkspaceLocal)]
    [TestCase(CliSelectionMode.GlobalNpm)]
    public async Task IncompleteInstalledPackage_IsNotConsideredAbsent(CliSelectionMode mode)
    {
        using var fixture = new Fixture();
        var entry = mode == CliSelectionMode.GlobalNpm ? fixture.Global("2.0.0") : fixture.Workspace("2.0.0");
        System.IO.File.Delete(entry);
        if (mode == CliSelectionMode.GlobalNpm) System.IO.File.Delete(Path.Combine(fixture.Root, "global", "squad.cmd"));
        var result = await fixture.Service.ResolveWithModeAsync(mode, fixture.Root);
        Assert.That(result.IsPresent, Is.True);
        Assert.That(result.IsAvailable, Is.False);
        Assert.That(SquadCliCommands.GetNewGlobalInstallVersion(result), Is.Null);
        Assert.That(result.ProbeError, Does.Contain("has no usable entry point").And.Not.Contain("Node executable"));
        Assert.That(result.UpdateInstruction.DisplayMessage, Is.EqualTo(result.ProbeError),
            "Preferences displays this failure reason.");
        Assert.That(fixture.Calls.Any(c => c.Args.Contains("--version")), Is.False,
            "A structurally incomplete package must not be version/Node-probed even with Node present.");
    }

    [Test]
    public async Task Global_UnknownPrefixNeverAuthorizesAcquisition()
    {
        using var fixture = new Fixture();
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.GlobalNpm, fixture.Root);
        Assert.That(result.PresenceVerified, Is.False);
        Assert.That(SquadCliCommands.GetNewGlobalInstallVersion(result), Is.Null);
        Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.PrepareNewGlobalInstallAsync());
    }

    [TestCase("v22.4.9", false)]
    [TestCase("v22.5.0", false)]
    [TestCase("v22.11.9", false)]
    [TestCase("v22.12.0", true)]
    [TestCase("v24.0.0", true)]
    public async Task NewGlobalAcquisition_BindsVerifiedNodeNpmPrefixAndExactPin(string nodeVersion, bool allowed)
    {
        using var fixture = new Fixture();
        var node = fixture.Node(nodeVersion);
        var script = fixture.File(Path.Combine("node", "node_modules", "npm", "bin", "npm-cli.js"));
        var prefix = Path.Combine(fixture.Root, "new global's prefix");
        fixture.PrefixResult = Success(prefix);
        if (!allowed)
        {
            var exception = Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.PrepareNewGlobalInstallAsync());
            Assert.That(exception!.Message, Does.Contain(node).And.Contain(">=22.12.0"));
            return;
        }
        var command = await fixture.Service.PrepareNewGlobalInstallAsync();
        Assert.That(command, Does.StartWith($"& '{node}' '{script}'"));
        Assert.That(command, Does.Contain("--prefix '" + prefix.Replace("'", "''") + "'"));
        Assert.That(command, Does.EndWith("@bradygaster/squad-cli@2.0.0"));
        Assert.That(command, Does.Contain("--registry=https://registry.npmjs.org"));
        Assert.That(command, Does.Contain("--@bradygaster:registry=https://registry.npmjs.org"));
        Assert.That(fixture.Calls.Any(call => call.Args.Contains("install")), Is.False);
    }

    [Test]
    public void NewGlobalAcquisition_RechecksPresenceBeforePreparingCommand()
    {
        using var fixture = new Fixture();
        fixture.Global("2.0.0-insider.1");
        Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.PrepareNewGlobalInstallAsync());
    }

    [Test]
    public async Task Native_MergesPathsWithDedup_AndIgnoresNodeModules()
    {
        using var fixture = new Fixture();
        fixture.Native(Path.Combine("node_modules", ".bin"));
        var first = fixture.Native("first");
        fixture.Native("last");
        fixture.UserPath = string.Join(";", fixture.Paths);
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.NativeSystem, fixture.Root);
        Assert.That(result.ExecutablePath, Is.EqualTo(first));
        Assert.That(fixture.Calls.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task MissingWorkspace_GuidanceUsesExactAcquisitionDefault_WithoutRegistryProbe()
    {
        using var fixture = new Fixture();
        var result = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.WorkspaceLocal, fixture.Root);
        Assert.That(result.IsAvailable, Is.False);
        Assert.That(result.UpdateInstruction.DisplayMessage, Does.Contain("@2.0.0")
            .And.Contain(SquadAcquisitionPolicy.NpmRegistryArguments).And.Not.Contain("@0.12.0"));
        Assert.That(fixture.Calls, Is.Empty);
    }

    [Test]
    public async Task ExplicitDiscovery_UsesQualifiedUpdateCheck_AndReturnsNewSnapshot()
    {
        using var fixture = new Fixture();
        fixture.Global("0.12.0");
        var candidate = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.GlobalNpm, fixture.Root);
        fixture.AllowNetwork = true;
        fixture.UpdateResult = new(1, """{"latest":"0.13.0+vendor.8","channel":"stable"}""", "", false);
        var updated = await fixture.Service.DiscoverUpdateAsync(candidate);
        Assert.That(candidate.UpdateInstruction.TargetVersion, Is.Null);
        Assert.That(updated.UpdateInstruction.UpdateCommand, Is.EqualTo("npm install -g @bradygaster/squad-cli@0.13.0+vendor.8"));
        Assert.That(updated.UpdateInstruction.CanAutoUpdate, Is.True);
        Assert.That(updated.PackageJsonPath, Is.EqualTo(candidate.PackageJsonPath));
        Assert.That(fixture.Calls.Any(c => c.Args.Contains("view")), Is.False);
        Assert.That(fixture.Calls.Any(c => c.Args.Contains("--refresh")), Is.True);
        var retained = new SquadCliUpdateDiscoveryState();
        await retained.DiscoverAsync(candidate, fixture.Service);
        fixture.AllowNetwork = false;
        var refreshed = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.GlobalNpm, fixture.Root);
        Assert.That(refreshed.UpdateInstruction.TargetVersion, Is.Null);
        Assert.That(retained.Apply(refreshed)!.UpdateInstruction.TargetVersion, Is.EqualTo("0.13.0+vendor.8"));
        Assert.That(retained.HasUpdate(refreshed), Is.True);
    }

    [TestCase("2.0.0-preview.2+old.1", "2.0.0-preview.10+new.2", "preview", true)]
    [TestCase("2.0.0-insider.9+old", "2.0.0-insider.10+new", "insider", true)]
    [TestCase("2.0.0+old", "2.0.1+new", "stable", true)]
    [TestCase("2.0.0+old", "2.0.0+new", "stable", false)]
    [TestCase("2.0.0-preview.10", "2.0.0-preview.2", "preview", false)]
    [TestCase("2.0.0-preview.2", "3.0.0", "preview", false)]
    [TestCase("2.0.0-insider.2", "3.0.0-preview.1", "insider", false)]
    [TestCase("2.0.0", "3.0.0-insider.2", "stable", false)]
    public async Task ExplicitDiscovery_UsesFullSemver_AndNeverCrossesChannels(string installed, string target, string channel, bool update)
    {
        using var fixture = new Fixture();
        fixture.Workspace(installed);
        var candidate = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.WorkspaceLocal, fixture.Root);
        fixture.AllowNetwork = true;
        fixture.Target = target;
        var result = await fixture.Service.DiscoverUpdateAsync(candidate);
        Assert.That(result.ReleaseChannel, Is.EqualTo(channel));
        Assert.That(result.UpdateInstruction.CanAutoUpdate, Is.EqualTo(update));
        var package = "@bradygaster/squad-cli" + (channel == "stable" ? "" : "@" + channel);
        Assert.That(fixture.Calls.Any(c => c.Args.SequenceEqual(["view", package, "version"])), Is.True);
        if (update) Assert.That(result.UpdateInstruction.UpdateCommand, Is.EqualTo($"npm install --save-dev --save-exact @bradygaster/squad-cli@{target}"));
        else Assert.That(result.UpdateInstruction.UpdateCommand, Is.Null);
    }

    [Test]
    public async Task UnknownPrerelease_IsNotTreatedAsStable()
    {
        using var fixture = new Fixture();
        fixture.Workspace("2.0.0-rc.1+vendor");
        var candidate = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.WorkspaceLocal, fixture.Root);
        var result = await fixture.Service.DiscoverUpdateAsync(candidate);
        Assert.That(result.ReleaseChannel, Is.EqualTo("unknown"));
        Assert.That(result.UpdateInstruction.CanAutoUpdate, Is.False);
    }

    [TestCase("{}")]
    [TestCase("""{"latest":null}""")]
    public async Task ExplicitDiscovery_RespectsEmptyUpdateCheckWithoutFallback(string json)
    {
        using var fixture = new Fixture();
        fixture.Global("0.12.0");
        var candidate = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.GlobalNpm, fixture.Root);
        fixture.AllowNetwork = true;
        fixture.UpdateResult = Success(json);
        var result = await fixture.Service.DiscoverUpdateAsync(candidate);
        Assert.That(result.UpdateInstruction.TargetVersion, Is.Null);
        Assert.That(fixture.Calls.Any(c => c.Args.Contains("view")), Is.False);
    }

    [Test]
    public async Task ExplicitDiscovery_FallsBackToNpmOnInvalidUpdateCheck()
    {
        using var fixture = new Fixture();
        fixture.Global("0.12.0");
        var candidate = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.GlobalNpm, fixture.Root);
        fixture.AllowNetwork = true;
        fixture.UpdateResult = Success("not JSON");
        fixture.Target = "0.13.0";
        var result = await fixture.Service.DiscoverUpdateAsync(candidate);
        Assert.That(result.UpdateInstruction.TargetVersion, Is.EqualTo("0.13.0"));
        Assert.That(result.UpdateInstruction.CanAutoUpdate, Is.True);
    }

    [Test]
    public async Task ExplicitDiscovery_UsesNpmCliScriptOnWindows()
    {
        using var fixture = new Fixture();
        fixture.Workspace("2.0.0");
        var npmScript = fixture.File(Path.Combine("node", "node_modules", "npm", "bin", "npm-cli.js"));
        var candidate = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.WorkspaceLocal, fixture.Root);
        fixture.AllowNetwork = true;
        var result = await fixture.Service.DiscoverUpdateAsync(candidate);
        Assert.That(result.UpdateInstruction.TargetVersion, Is.EqualTo("2.1.0"));
        Assert.That(fixture.Calls.Any(c => c.Args.SequenceEqual([npmScript, "view", "@bradygaster/squad-cli", "version"])), Is.True);
    }

    [Test]
    public async Task ExplicitDiscovery_ShimUsesQualifiedQuotedUpdateCheck()
    {
        using var fixture = new Fixture();
        var shim = fixture.File(Path.Combine("global", "squad.cmd"));
        var adjacent = fixture.File(Path.Combine("global", "node.exe"));
        fixture.Paths.Add(Path.GetDirectoryName(shim)!);
        fixture.PrefixResult = Success(Path.GetDirectoryName(shim)!);
        fixture.Versions[shim] = Success("0.12.0");
        fixture.Versions[adjacent] = Success("v24.0.0");
        var candidate = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.GlobalNpm, fixture.Root);
        fixture.AllowNetwork = true;
        fixture.UpdateResult = Success("""{"latest":"0.13.0"}""");
        var result = await fixture.Service.DiscoverUpdateAsync(candidate);
        Assert.That(result.UpdateInstruction.CanAutoUpdate, Is.True);
        Assert.That(fixture.Calls.Any(c => c.FileName == "cmd.exe" &&
            c.Args.SequenceEqual(["/d", "/s", "/c", $"{CliCmdEscaping.CmdQuoteToken(shim)} update-check --json --refresh"])), Is.True);
    }

    [Test]
    public async Task ExplicitDiscovery_UpdateCheckCannotMovePreviewToStable()
    {
        using var fixture = new Fixture();
        fixture.Workspace("0.13.0-preview.2+vendor");
        var candidate = await fixture.Service.ResolveWithModeAsync(CliSelectionMode.WorkspaceLocal, fixture.Root);
        fixture.AllowNetwork = true;
        fixture.UpdateResult = Success("""{"latest":"2.0.0","channel":"stable"}""");
        var result = await fixture.Service.DiscoverUpdateAsync(candidate);
        Assert.That(result.UpdateInstruction.TargetVersion, Is.Null);
        Assert.That(result.UpdateInstruction.CanAutoUpdate, Is.False);
        Assert.That(fixture.Calls.Any(c => c.Args.Contains("view")), Is.False);
    }

    private static CliInvocationResult Success(string output) => new(0, output, "", false);

    private sealed record Call(string FileName, string[] Args);
    private sealed class Selection(CliSelectionMode mode, string? path = null) : ISquadCliSelectionStore
    {
        public CliSelectionMode GetSelectionMode(string workspaceDir) => mode;
        public string? GetCustomPath(string workspaceDir) => path;
        public Task SaveSelectionAsync(string workspaceDir, CliSelectionMode selectedMode, string? customPath) => Task.CompletedTask;
    }

    private sealed class Fixture : IProcessRunner, IEnvironmentProvider, IDisposable
    {
        public string Root { get; } = Path.GetFullPath(Path.Combine("artifacts", "resolution-tests", Guid.NewGuid().ToString("N")));
        public List<string> Paths { get; } = [];
        public string? UserPath { get; set; }
        public Dictionary<string, CliInvocationResult> Versions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<Call> Calls { get; } = [];
        public CliInvocationResult PrefixResult { get; set; } = new(1, "", "npm not installed", false);
        public CliInvocationResult UpdateResult { get; set; } = Success("{}");
        public string Target { get; set; } = "2.1.0";
        public bool AllowNetwork { get; set; }
        public string? ThrowOnPath { get; set; }
        public SquadCliResolutionService Service { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            File("package.json", "{}");
            Service = new(this, this);
        }

        public string File(string relativePath, string content = "")
        {
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, content);
            return path;
        }

        public string Native(string directory, string version = "0.12.0")
        {
            var path = File(Path.Combine(directory, "squad.exe"));
            Paths.Add(Path.GetDirectoryName(path)!);
            Versions[path] = Success(version);
            return path;
        }

        public string Node(string version = "v24.0.0")
        {
            var node = File(Path.Combine("node", "node.exe"));
            if (!Paths.Contains(Path.GetDirectoryName(node)!)) Paths.Add(Path.GetDirectoryName(node)!);
            Versions[node] = Success(version);
            return node;
        }

        public string Workspace(string version, string? engine = ">=22.5.0") => Package("", version, engine);

        public string Global(string version, string? engine = ">=22.5.0")
        {
            var prefix = Path.Combine(Root, "global");
            Paths.Add(prefix);
            PrefixResult = Success(prefix);
            File(Path.Combine("global", "squad.cmd"));
            return Package("global", version, engine);
        }

        private string Package(string prefix, string version, string? engine)
        {
            Node();
            var root = Path.Combine(prefix, "node_modules", "@bradygaster", "squad-cli");
            File(Path.Combine(root, "package.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                name = "@bradygaster/squad-cli", version, bin = new { squad = "dist/custom-entry.js" },
                engines = engine is null ? null : new { node = engine }
            }));
            var entry = File(Path.Combine(root, "dist", "custom-entry.js"));
            Versions[entry] = Success(version);
            return entry;
        }

        public string? GetEnvironmentVariable(string name, EnvironmentVariableTarget target) =>
            name != "PATH" ? null : target switch
            {
                EnvironmentVariableTarget.Process => string.Join(";", Paths),
                EnvironmentVariableTarget.User => UserPath,
                _ => null
            };
        public bool FileExists(string path) => System.IO.File.Exists(path);

        public Task<CliInvocationResult> RunAsync(string fileName, string[] args, TimeSpan timeout)
        {
            Calls.Add(new(fileName, args));
            if (fileName == ThrowOnPath) throw new System.ComponentModel.Win32Exception("cannot launch");
            if (args.Length > 0 && args[0].EndsWith("npm-cli.js", StringComparison.Ordinal)) args = args[1..];
            if (args.SequenceEqual(["config", "get", "prefix"])) return Task.FromResult(PrefixResult);
            if (args.Contains("view") || args.Contains("update-check") ||
                args.Length == 4 && args[3].EndsWith(" update-check --json --refresh", StringComparison.Ordinal))
            {
                Assert.That(AllowNetwork, Is.True, "Resolution/version probing must remain OFFLINE");
                return Task.FromResult(args.Contains("view") ? Success(Target) : UpdateResult);
            }
            if (args.SequenceEqual(["--version"]) && Versions.TryGetValue(fileName, out var native))
                return Task.FromResult(native);
            if (args.Length == 2 && args[1] == "--version" && Versions.TryGetValue(args[0], out var script))
                return Task.FromResult(script);
            if (fileName == "cmd.exe" && args.Length == 4)
                foreach (var pair in Versions)
                    if (args[3] == $"{CliCmdEscaping.CmdQuoteToken(pair.Key)} --version")
                        return Task.FromResult(pair.Value);
            throw new AssertionException($"Unexpected invocation: {fileName} {string.Join(" ", args)}");
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
