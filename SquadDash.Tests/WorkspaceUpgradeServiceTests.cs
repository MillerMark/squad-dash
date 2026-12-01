namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceUpgradeServiceTests
{
    [Test]
    public void VersionPolicy_PendingTargetWinsOverOlderActiveCli() =>
        Assert.That(WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(true, "0.12.0", "0.10.0", null), Is.EqualTo("0.12.0"));

    [Test]
    public void VersionPolicy_NewerAvailableVersionDoesNotSubstituteRecordedTarget() =>
        Assert.That(WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(true, "0.10.0", "0.10.0", "0.12.0"), Is.EqualTo("0.10.0"));

    [Test]
    public void VersionPolicy_SimulationUsesLatestAvailableVersion() =>
        Assert.That(WorkspaceUpgradeVersionPolicy.ResolveSimulationVersion("0.12.0", "0.10.0"), Is.EqualTo("0.12.0"));

    [TestCase("0.12.0", "0.12.0", true)]
    [TestCase("v0.12.0", "0.12.0", true)]
    [TestCase("0.12.0", "0.10.0", false)]
    public void VersionPolicy_RequiresActiveCliToMatchWorkspaceTarget(string target, string active, bool expected) =>
        Assert.That(WorkspaceUpgradeVersionPolicy.MatchesActiveCandidate(target, active), Is.EqualTo(expected));

    [TestCase("0.10.0", false)]
    [TestCase("0.11.0", false)]
    [TestCase("0.12.0", true)]
    [TestCase("v0.12.0", true)]
    [TestCase("0.13.0-insider.1", true)]
    [TestCase(null, false)]
    [TestCase("unknown", false)]
    public void SupportsWorkspaceUpgradeDryRun_UsesSafeCliVersionBoundary(string? version, bool expected) =>
        Assert.That(SquadCliCommands.SupportsWorkspaceUpgradeDryRun(version), Is.EqualTo(expected));

    [Test]
    public async Task DryRunAsync_WhenCandidateUnavailable_FailsWithoutSpawningCommand()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        var result = await f.Service.DryRunAsync(f.Candidate with { IsAvailable = false }, f.Workspace.RootPath);
        Assert.That(result.Success, Is.False);
        Assert.That(f.Runner.Calls, Is.Empty);
    }

    [Test]
    public async Task DryRunAsync_WhenDryRunFeatureDisabled_FailsWithoutSpawningCommand()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        var service = new WorkspaceUpgradeService(f.Runner, new SquadInstallerService(f.Runner, f.Resolver),
            f.Resolver, false, [], "Disabled by host.");
        var result = await service.DryRunAsync(f.Candidate, f.Workspace.RootPath);
        Assert.That(result.ErrorMessage, Is.EqualTo("Disabled by host."));
        Assert.That(f.Runner.Calls, Is.Empty);
    }

    [Test]
    public async Task DryRunAsync_WhenCliPredatesSafeDryRun_FailsWithoutSpawningCommand()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        var result = await f.Service.DryRunAsync(f.Candidate with { Version = "0.10.0" }, f.Workspace.RootPath);
        Assert.That(result.Success, Is.False);
        Assert.That(f.Runner.Calls, Is.Empty);
    }

    [Test]
    public async Task DryRunAsync_WhenDryRunSupported_UsesDisposableScopeAndRehearsesOrdinaryUpgrade()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        var result = await f.Preview();
        Assert.Multiple(() =>
        {
            Assert.That(result.Success && result.IsComplete, Is.True, result.ErrorMessage);
            Assert.That(f.Runner.Calls.Select(c => c.Arguments), Is.EqualTo(new[]
                { new[] { "upgrade", "--dry-run" }, new[] { "upgrade" } }));
            Assert.That(f.Runner.Calls.All(c => c.Directory != f.Workspace.RootPath), Is.True);
            Assert.That(f.Runner.Calls.All(c => !Directory.Exists(c.Directory)), Is.True);
            Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
            Assert.That(result.TrackedLocalChangesAtRisk, Does.Contain(@".squad\templates\charter.md"));
            Assert.That(result.SafeAdditionsOrRefreshes, Does.Contain(@".github\agents\squad.agent.md"));
        });
    }

    [Test]
    public async Task UpgradeAsync_WhenCandidateUnavailable_FailsWithoutSpawningCommand()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        var result = await f.Service.UpgradeAsync(f.Candidate with { IsAvailable = false }, f.Workspace.RootPath);
        Assert.That(result.Success, Is.False);
        Assert.That(result.IsPartial, Is.False);
        Assert.That(f.Runner.Calls, Is.Empty);
    }

    [TestCase("2.0.0", """{"agents":{}}""")]
    [TestCase(null, """{"agents":{}}""")]
    [TestCase("unknown", """{"agents":{}}""")]
    [TestCase("0.12.0", """{"agents":{},"owner":"runtime"}""")]
    [TestCase("0.12.0", """{"version":2,"agents":{}}""")]
    public async Task UpgradeAsync_UnsupportedRuntimeOrManagedState_PreservesEveryFile(string? version, string registry)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Workspace.CreateFile(@".squad\casting\registry.json", registry);
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        var preview = await f.Service.DryRunAsync(f.Candidate with { Version = version }, f.Workspace.RootPath);
        var result = await f.Service.UpgradeAsync(f.Candidate with { Version = version }, f.Workspace.RootPath);
        Assert.That(preview.IsComplete, Is.False);
        Assert.That(result.Success, Is.False);
        Assert.That(f.Runner.Calls, Is.Empty);
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
    }

    [TestCase("2.0.0")]
    [TestCase(null)]
    public async Task UpgradeAsync_PostApplyUnqualifiedRuntime_DoesNotBootstrapHostFiles(string? version)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        f.Runner.AfterApply = () => f.Resolver.Probe = c => Task.FromResult(c with { Version = version });
        var result = await f.Apply();
        Assert.That(result.Success, Is.False);
        Assert.That(result.IsPartial, Is.False);
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
        Assert.That(f.Runner.Calls.Any(c => c.Name == "Run Squad Doctor"), Is.False);
        Assert.That(File.Exists(f.Workspace.GetPath(@".squad\universes\squaddash.md")), Is.False);
        Assert.That(f.Resolver.ResolveCalls, Is.Zero);
    }

    [Test]
    public async Task UpgradeAsync_WhenIsolatedCommandFails_PreservesLiveWorkspaceRawOutputAndJournal()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        f.Runner.ApplyResult = new(false, 1, WorkspaceUpgradeSafetyFixture.RehearsalOutput, "simulated stderr", "partial failure");
        var result = await f.Apply();
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.False);
            Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
            Assert.That(result.StandardOutput, Is.EqualTo(WorkspaceUpgradeSafetyFixture.RehearsalOutput));
            Assert.That(result.StandardError, Is.EqualTo("simulated stderr"));
            Assert.That(result.RecoveryState?.Stage, Is.EqualTo("ApplyFailed"));
            Assert.That(result.TrackedLocalChangesAtRisk, Does.Contain(@".squad\templates\charter.md"));
        });
    }

    [TestCase("0.12.1")]
    [TestCase("0.13.0-rc.1")]
    [TestCase("0.13.0+build.2")]
    [TestCase("1.0.0")]
    [TestCase("2.0.0")]
    public async Task UpgradeAsync_BoundRuntimeRejectsInPlaceVersionChange(string version) =>
        await AssertProbeRejected(c => c with { Version = version });

    [TestCase("selection")]
    [TestCase("source")]
    [TestCase("runtime")]
    [TestCase("executable")]
    [TestCase("entry")]
    public async Task UpgradeAsync_BoundRuntimeRejectsChangedIdentity(string field) =>
        await AssertProbeRejected(c => field switch
        {
            "selection" => c with { SelectionMode = CliSelectionMode.CustomPath },
            "source" => c with { DetectedSource = CliInstallSource.WorkspaceNpm },
            "runtime" => c with { RuntimeType = CliRuntimeType.NpmShim },
            "executable" => c with { ExecutablePath = @"C:\other\node.exe" },
            _ => c with { EntryScriptPath = @"C:\other\cli-entry.js" }
        });

    [TestCase("Timed out while probing CLI version.")]
    [TestCase("Unable to parse CLI version output.")]
    [TestCase("CLI exited with code 1.")]
    public async Task UpgradeAsync_BoundRuntimeRejectsFailedProbeWithRetainedVersion(string error) =>
        await AssertProbeRejected(c => c with { ProbeError = error, AgentCmdSupport = CliCapabilityStatus.Unknown });

    [Test]
    public async Task UpgradeAsync_BoundRuntimeRejectsUnavailableProbe() =>
        await AssertProbeRejected(c => c with { IsAvailable = false });

    private static async Task AssertProbeRejected(Func<ResolvedCliCandidate, ResolvedCliCandidate> change)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Bind();
        await f.RequirePreview();
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        f.Resolver.Probe = c => Task.FromResult(change(c));
        var result = await f.Apply();
        Assert.That(result.Success, Is.False);
        Assert.That(result.ErrorMessage, Does.Contain("new workspace upgrade preview"));
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(2));
        Assert.That(f.Resolver.ResolveCalls, Is.Zero);
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
    }

    [Test]
    public async Task UpgradeAsync_BoundRuntimeRejectsStaleGenerationDuringProbe()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        var current = true;
        f.Bind(() => current);
        await f.RequirePreview();
        var completion = new TaskCompletionSource<ResolvedCliCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Resolver.Probe = _ => completion.Task;
        var pending = f.Apply();
        Assert.That(pending.IsCompleted, Is.False);
        current = false;
        completion.SetResult(f.Candidate);
        Assert.That((await pending).Success, Is.False);
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task UpgradeAsync_BoundRuntimeProbeExceptionDoesNotMutateOrResolve()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Bind();
        await f.RequirePreview();
        f.Resolver.Probe = _ => Task.FromException<ResolvedCliCandidate>(new IOException("probe failed"));
        var result = await f.Apply();
        Assert.That(result.ErrorMessage, Is.EqualTo("probe failed"));
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(2));
        Assert.That(f.Resolver.ResolveCalls, Is.Zero);
    }

    [Test]
    public async Task UpgradeAsync_BoundRuntimeKeepsCapturedCandidateWithoutResolving()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Bind();
        await f.RequirePreview();
        f.Resolver.Probe = c => Task.FromResult(c with { UpdateInstruction = new(null, false, "Update available", "2.0.0") });
        var result = await f.Service.UpgradeAsync(f.Candidate with { }, f.Workspace.RootPath);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(f.Runner.Calls.All(c => ReferenceEquals(c.Candidate, f.Candidate)), Is.True);
        Assert.That(f.Resolver.ResolveCalls, Is.Zero);
    }

    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task UpgradeAsync_FakeApplyAndDoctor_CharacterizesResultAndReadOnlyReopen(bool doctorSucceeds, bool cliStillAvailable)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        f.Runner.DoctorResult = WorkspaceUpgradeSafetyFixture.Ok(WorkspaceUpgradeSafetyFixture.DoctorOutput) with
        { Success = doctorSucceeds, ExitCode = doctorSucceeds ? 0 : 1 };
        f.Runner.AfterDoctor = () => f.Resolver.Probe = c => Task.FromResult(c with { IsAvailable = cliStillAvailable });
        var result = await f.Apply();
        var directory = WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath);
        var journal = WorkspaceUpgradeJournal.Read(directory, f.Workspace.RootPath)!;
        var apply = f.Runner.Calls.Single(c => c.Name == "Apply Workspace Upgrade");
        var doctor = f.Runner.Calls.Single(c => c.Name == "Run Squad Doctor");
        var after = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        _ = new SquadInstallationStateService().GetState(f.Workspace.RootPath, f.Candidate);
        _ = new SquadTeamRosterLoader().Load(f.Workspace.RootPath);
        Assert.That(result.Success, Is.EqualTo(doctorSucceeds && cliStillAvailable), result.ErrorMessage);
        Assert.That(result.IsPartial, Is.EqualTo(!doctorSucceeds || !cliStillAvailable));
        Assert.That(apply.Directory, Is.EqualTo(journal.BackupDirectory + "-apply"));
        Assert.That(apply.Directory, Is.Not.EqualTo(f.Workspace.RootPath));
        Assert.That(apply.Arguments, Is.EqualTo(new[] { "upgrade" }));
        Assert.That(doctor.Directory, Is.EqualTo(f.Workspace.RootPath));
        Assert.That(doctor.Arguments, Is.EqualTo(new[] { "doctor" }));
        Assert.That(f.Runner.Calls.All(c => ReferenceEquals(c.Candidate, f.Candidate)), Is.True);
        Assert.That(after, Is.EqualTo(journal.Expected.Fingerprint));
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(after));
        Assert.That(f.Resolver.ResolveCalls, Is.Zero);
    }

    [Test]
    public void ParseDryRunOutput_ClassifiesRepresentativeLinesWithoutApprovingInventedGrammar()
    {
        var output = WorkspaceUpgradeSafetyFixture.PreviewOutput.Replace(
            "Run without --dry-run to apply.", "generated .squad/casting/registry.json\nRun without --dry-run to apply.");
        var result = WorkspaceUpgradeService.ParseDryRunOutput(output);
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.SafeAdditionsOrRefreshes, Does.Contain(@".squad\templates\charter.md"));
        Assert.That(result.GeneratedFilesAtRisk, Does.Contain(@".squad\casting\registry.json"));
        Assert.That(result.StandardOutput, Is.EqualTo(output));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \r\n\t")]
    [TestCase("Unrelated output")]
    public void ParseDryRunOutput_MalformedOrEmptyOutput_DoesNotThrowAndIsIncomplete(string? output)
    {
        var result = WorkspaceUpgradeService.ParseDryRunOutput(output);
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.SafeAdditionsOrRefreshes, Is.Empty);
    }

    [Test]
    public void ParseDryRunOutput_CleanWorkspaceDryRun_HasEmptyRiskLists()
    {
        var result = WorkspaceUpgradeService.ParseDryRunOutput(WorkspaceUpgradeSafetyFixture.PreviewOutput);
        Assert.That(result.IsComplete, Is.True);
        Assert.That(result.SafeAdditionsOrRefreshes, Does.Contain(@".github\agents\squad.agent.md"));
        Assert.That(result.TrackedLocalChangesAtRisk, Is.Empty);
        Assert.That(result.GeneratedFilesAtRisk, Is.Empty);
    }

    [Test]
    public void ParseDryRunOutput_AuthoredFromEntirePinnedManifest_IsCompleteAndWorkspaceRelative()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        _ = WorkspaceUpgradeSourceEvidence.Qualify(f.Candidate);
        var cliRoot = Path.GetDirectoryName(Path.GetDirectoryName(f.Candidate.EntryScriptPath)!)!;
        var source = File.ReadAllText(Path.Combine(cliRoot, @"dist\cli\core\templates.js"));
        var destinations = System.Text.RegularExpressions.Regex.Matches(source,
                @"source: '([^']+)',\s+destination: '([^']+)',\s+overwriteOnUpgrade: true")
            .Where(m => m.Groups[1].Value != "squad.agent.md.template")
            .Select(m => m.Groups[2].Value).ToArray();
        Assert.That(destinations, Has.Length.EqualTo(52), "The source-derived evidence must be reviewed when the pinned manifest changes.");
        Assert.That(destinations.Count(p => p.StartsWith("../", StringComparison.Ordinal)), Is.EqualTo(30));

        // Authored from source, not a captured CLI invocation. Exercise both
        // existsSync branches without importing/executing the source fixture.
        var output = "Dry run \u2014 previewing upgrade from 0.11.0 \u2192 0.12.0\n" +
            "squad.agent.md is unmodified \u2014 would refresh with latest template\n" +
            $"Would overwrite {destinations.Length} squad-owned file(s):\n" +
            string.Join("\n", destinations.Select((p, i) => $"  {(i % 2 == 0 ? "create" : "overwrite")}  {p}")) +
            "\nRun without --dry-run to apply.\n";
        var parsed = WorkspaceUpgradeService.ParseDryRunOutput(output);
        var expected = destinations.Select(p => Path.GetFullPath(Path.Combine(f.Workspace.RootPath, ".squad", p))).ToArray();
        Assert.That(expected.All(p => p.StartsWith(f.Workspace.RootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(parsed.IsComplete, Is.True, parsed.ErrorMessage);
            Assert.That(parsed.StandardOutput, Is.EqualTo(output));
            Assert.That(parsed.SafeAdditionsOrRefreshes, Is.EquivalentTo(
                expected.Select(p => Path.GetRelativePath(f.Workspace.RootPath, p)).Append(@".github\agents\squad.agent.md")));
        });
    }

    [TestCase("../external")]
    [TestCase("../../external")]
    [TestCase("../.github/skills/unqualified/SKILL.md")]
    [TestCase("../.github/skills/squad/../../../external")]
    [TestCase("../.github/skills/squad/SKILL.md:stream")]
    [TestCase(@"..\.github\skills\squad\SKILL.md")]
    [TestCase("templates/unqualified.md")]
    [TestCase("templates/../templates/charter.md")]
    [TestCase(".squad/templates/charter.md")]
    [TestCase("C:/external")]
    public void ParseDryRunOutput_RejectsAnythingOutsideExactProducerManifest(string destination)
    {
        var output = WorkspaceUpgradeSafetyFixture.PreviewOutput.Replace("templates/charter.md", destination);
        var parsed = WorkspaceUpgradeService.ParseDryRunOutput(output);
        Assert.That(parsed.IsComplete, Is.False);
        Assert.That(parsed.StandardOutput, Is.EqualTo(output));
        Assert.That(parsed.SafeAdditionsOrRefreshes, Is.EquivalentTo(new[] { @".github\agents\squad.agent.md" }));
    }
}
