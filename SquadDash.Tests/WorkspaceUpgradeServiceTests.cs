namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceUpgradeServiceTests
{
    [Test]
    public void VersionPolicy_PendingTargetWinsOverOlderActiveCli()
    {
        var version = WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(
            true, "0.12.0", "0.10.0", null);

        Assert.That(version, Is.EqualTo("0.12.0"));
    }

    [Test]
    public void VersionPolicy_NewerAvailableVersionSupersedesStalePendingTarget()
    {
        var version = WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(
            true, "0.10.0", "0.10.0", "0.12.0");

        Assert.That(version, Is.EqualTo("0.12.0"));
    }

    [Test]
    public void VersionPolicy_SimulationUsesLatestAvailableVersion()
    {
        var version = WorkspaceUpgradeVersionPolicy.ResolveSimulationVersion("0.12.0", "0.10.0");

        Assert.That(version, Is.EqualTo("0.12.0"));
    }

    [TestCase("0.12.0", "0.12.0", true)]
    [TestCase("v0.12.0", "0.12.0", true)]
    [TestCase("0.12.0", "0.10.0", false)]
    public void VersionPolicy_RequiresActiveCliToMatchWorkspaceTarget(
        string target,
        string active,
        bool expected)
    {
        Assert.That(
            WorkspaceUpgradeVersionPolicy.MatchesActiveCandidate(target, active),
            Is.EqualTo(expected));
    }

    [Test]
    public async Task DryRunAsync_WhenCandidateUnavailable_FailsWithoutRunningCli()
    {
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner);

        var result = await service.DryRunAsync(
            CreateCandidate() with { IsAvailable = false, ProbeError = "CLI missing" },
            @"C:\workspace");

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("CLI missing"));
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task DryRunAsync_WhenPreviewFeatureDisabled_FailsWithoutRunningCli()
    {
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner, previewSupported: false);

        var result = await service.DryRunAsync(CreateCandidate(), @"C:\workspace");

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Does.StartWith("Preview disabled for test."));
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task DryRunAsync_Qualified012LocalWorkspace_ReturnsReferencePreviewWithoutRunningCli()
    {
        using var workspace = CreateLocalWorkspace();
        workspace.CreateFile(@".squad\templates\charter.md", "# Customized charter");
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner);

        var result = await service.DryRunAsync(CreateCandidate(), workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True);
            Assert.That(result.IsComplete, Is.True);
            Assert.That(result.PreviewNotice, Is.EqualTo(WorkspaceUpgradePolicy.ReferencePreviewNotice));
            Assert.That(result.TrackedLocalChangesAtRisk, Contains.Item(@"templates\charter.md"));
            Assert.That(result.SafeAdditionsOrRefreshes, Contains.Item(@"templates\history.md"));
            Assert.That(result.SafeAdditionsOrRefreshes.Count + result.TrackedLocalChangesAtRisk.Count,
                Is.EqualTo(53));
            Assert.That(result.GeneratedFilesAtRisk, Is.Empty);
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    [TestCase("0.13.0")]
    [TestCase("1.0.0")]
    [TestCase("2.0.0")]
    [TestCase(null)]
    public async Task DryRunAsync_UnqualifiedVersion_FailsClosedWithoutRunningCli(string? version)
    {
        using var workspace = CreateLocalWorkspace();
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner);

        var result = await service.DryRunAsync(
            CreateCandidate() with { Version = version },
            workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Is.Not.Null.And.Not.Empty);
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public void DryRunAsync_StaleRuntimeBinding_RejectsPreviewWithoutRunningCli()
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner);
        var binding = new SquadRuntimeBinding(
            workspace.RootPath,
            1,
            candidate,
            SquadRuntimeCompatibility.Assess(candidate),
            SquadWorkspaceMutationSafety.Observe(workspace.RootPath),
            () => false);
        service.RuntimeBindingProvider = () => binding;

        var error = Assert.ThrowsAsync<SquadRuntimeChangedException>(
            () => service.DryRunAsync(candidate, workspace.RootPath));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.StartWith(SquadRuntimeBinding.StaleMessage));
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task UpgradeAsync_IsAlwaysDisabledAndPreservesWorkspace()
    {
        using var workspace = CreateLocalWorkspace();
        workspace.CreateFile(@".squad\templates\charter.md", "# Do not change");
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner);

        var result = await service.UpgradeAsync(CreateCandidate(), workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.False);
            Assert.That(result.ErrorMessage, Is.EqualTo(WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage));
            Assert.That(result.SafeAdditionsOrRefreshes, Is.Empty);
            Assert.That(result.TrackedLocalChangesAtRisk, Is.Empty);
            Assert.That(result.GeneratedFilesAtRisk, Is.Empty);
            Assert.That(runner.InvocationCount, Is.Zero);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [Test]
    public void ReferenceContract_IsSmallNormalizedAndMachineIndependent()
    {
        var contract = WorkspaceUpgradeReferencePreview.Load();

        Assert.Multiple(() =>
        {
            Assert.That(contract.SchemaVersion, Is.EqualTo(1));
            Assert.That(contract.CliVersion, Is.EqualTo("0.12.0"));
            Assert.That(contract.Paths, Has.Count.EqualTo(53));
            Assert.That(contract.Paths, Is.Unique.IgnoreCase);
            Assert.That(contract.Paths, Has.None.Matches<string>(path => Path.IsPathRooted(path)));
            Assert.That(contract.Paths, Has.None.Contains(@"C:\"));
            Assert.That(contract.Paths, Has.None.Contains("node_modules"));
        });
    }

    [Test]
    public void ParseDryRunOutput_ExactQualified012Output_IsComplete()
    {
        var output = """
            Dry run
            undefined — previewing upgrade from 0.11.0 → 0.12.0
            squad.agent.md is unmodified — would refresh with latest template
            Would overwrite 2 squad-owned file(s):
              create  templates/session-init-reference.md
              overwrite  templates/charter.md
            Run without --dry-run to apply.
            """;

        var result = WorkspaceUpgradeService.ParseDryRunOutput(output, string.Empty);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True);
            Assert.That(result.IsComplete, Is.True);
            Assert.That(result.SafeAdditionsOrRefreshes, Is.EquivalentTo(new[]
            {
                @".github\agents\squad.agent.md",
                @"templates\session-init-reference.md",
                @"templates\charter.md"
            }));
            Assert.That(result.TrackedLocalChangesAtRisk, Is.Empty);
        });
    }

    [TestCase("unrecognized output", "")]
    [TestCase("Dry run", "")]
    [TestCase("", "warning on stderr")]
    public void ParseDryRunOutput_UnknownTruncatedOrStderr_FailsClosed(string stdout, string stderr)
    {
        var result = WorkspaceUpgradeService.ParseDryRunOutput(stdout, stderr);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsComplete, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("Unknown, mixed, localized, or truncated"));
        });
    }

    [Test]
    public void ParseDryRunOutput_ParentTraversalInsideGithubPath_FailsClosed()
    {
        var output = """
            Dry run
            undefined — previewing upgrade from 0.11.0 → 0.12.0
            squad.agent.md is unmodified — would refresh with latest template
            Would overwrite 1 squad-owned file(s):
              overwrite  ../.github/../outside.md
            Run without --dry-run to apply.
            """;

        var result = WorkspaceUpgradeService.ParseDryRunOutput(output, string.Empty);

        Assert.That(result.Success, Is.False);
    }

    private static TestWorkspace CreateLocalWorkspace()
    {
        var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\config.json", """{"version":1,"stateBackend":"local"}""");
        workspace.CreateFile(@".squad\team.md", "# Existing team");
        return workspace;
    }

    private static WorkspaceUpgradeService CreateService(
        RecordingCommandRunner runner,
        bool previewSupported = true)
    {
        var resolver = new StubCliResolutionService(CreateCandidate());
        return new WorkspaceUpgradeService(
            runner,
            new SquadInstallerService(runner, resolver),
            resolver,
            previewSupported,
            previewSupported ? new[] { "upgrade", "--dry-run" } : Array.Empty<string>(),
            "Preview disabled for test.");
    }

    private static ResolvedCliCandidate CreateCandidate() =>
        new(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.WorkspaceNpm,
            RuntimeType: CliRuntimeType.NodeScript,
            ExecutablePath: "node",
            EntryScriptPath: @"C:\workspace\node_modules\@bradygaster\squad-cli\dist\cli-entry.js",
            Version: "0.12.0",
            IsAvailable: true,
            AgentCmdSupport: CliCapabilityStatus.Supported,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));

    private sealed class StubCliResolutionService : ISquadCliResolutionService
    {
        private readonly ResolvedCliCandidate _candidate;

        internal StubCliResolutionService(ResolvedCliCandidate candidate) => _candidate = candidate;

        public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir) => Task.FromResult(_candidate);

        public Task<ResolvedCliCandidate> ResolveWithModeAsync(
            CliSelectionMode mode,
            string workspaceDir) => Task.FromResult(_candidate);

        public Task<ResolvedCliCandidate> ProbeVersionAsync(
            ResolvedCliCandidate candidate) => Task.FromResult(candidate);
    }

    private sealed class RecordingCommandRunner : ISquadCommandRunner
    {
        internal int InvocationCount { get; private set; }

        public Task<SquadCommandResult> RunAsync(
            SquadCliCommandDefinition command,
            string activeDirectory)
        {
            InvocationCount++;
            return Task.FromResult(new SquadCommandResult(true, 0, "", "", "unexpected"));
        }

        public Task<SquadCommandResult> RunAsync(
            ResolvedCliCandidate candidate,
            string activeDirectory,
            string displayName,
            IReadOnlyList<string> commandArguments)
        {
            InvocationCount++;
            return Task.FromResult(new SquadCommandResult(true, 0, "", "", "unexpected"));
        }
    }
}
