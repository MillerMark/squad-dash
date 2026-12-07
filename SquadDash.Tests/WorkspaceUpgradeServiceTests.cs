namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceUpgradeServiceTests
{
    [Test]
    public void VersionPolicy_PendingTargetWinsOverOlderActiveCli()
    {
        var version = WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(
            true, "0.12.0", "0.10.0");

        Assert.That(version, Is.EqualTo("0.12.0"));
    }

    [Test]
    public void VersionPolicy_Selected2xDoesNotSupersedeRecordedWorkspaceTarget()
    {
        var version = WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(
            true, "0.12.0", "2.0.0");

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
    [TestCase("0.13.1")]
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
            Assert.That(result.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Unavailable));
            Assert.That(result.HasNoChanges, Is.False);
            Assert.That(result.Approval, Is.Null);
            Assert.That(result.ErrorMessage, Is.Not.Null.And.Not.Empty);
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    [TestCase("--migrate-directory")]
    [TestCase("--state-backend")]
    [TestCase("--self")]
    [TestCase("--help")]
    public async Task DryRunAsync_RejectsUnsafeArgumentsWithoutRunningCli(string flag)
    {
        using var workspace = CreateLocalWorkspace();
        var runner = new RecordingCommandRunner();
        var resolver = new StubCliResolutionService(CreateCandidate());
        var service = new WorkspaceUpgradeService(runner, new SquadInstallerService(runner, resolver),
            resolver, true, ["upgrade", "--dry-run", flag], "Preview unavailable");
        var result = await service.DryRunAsync(CreateCandidate(), workspace.RootPath);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Unavailable));
            Assert.That(result.ErrorMessage, Does.Contain("Only ordinary upgrade --dry-run"));
            Assert.That(result.Approval, Is.Null);
            Assert.That(runner.InvocationCount, Is.Zero);
        });
        Assert.That((await service.UpgradeAsync(CreateCandidate(), workspace.RootPath)).Success, Is.False);
        Assert.That(runner.InvocationCount, Is.Zero);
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

    [TestCase("executable")]
    [TestCase("entry")]
    [TestCase("version")]
    [TestCase("source")]
    [TestCase("selection")]
    public async Task PreviewApproval_StaleIdentityRejectsApprovalAndCannotBeReused(string change)
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var runner = new RecordingCommandRunner();
        var preview = await CreateService(runner).DryRunAsync(candidate, workspace.RootPath);
        var changed = change switch
        {
            "executable" => candidate with { ExecutablePath = @"C:\other\node.exe" },
            "entry" => candidate with { EntryScriptPath = @"C:\other\cli-entry.js" },
            "version" => candidate with { Version = "2.0.0" },
            "source" => candidate with { DetectedSource = CliInstallSource.GlobalNpm },
            _ => candidate with { SelectionMode = CliSelectionMode.GlobalNpm }
        };

        Assert.That(preview.Approval, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(preview.Approval!.Binding.CliIdentity, Is.EqualTo(SquadRuntimeCompatibility.Assess(candidate)));
            Assert.That(preview.Approval.TryApprove(changed, workspace.RootPath), Is.False);
            Assert.That(preview.Approval.TryApprove(candidate, workspace.RootPath), Is.False,
                "Returning to the original identity must not revive stale evidence.");
            Assert.That(preview.Approval.ErrorMessage, Does.Contain("fresh preview"));
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task UpgradeAsync_CliSwitchAfterApprovalInvalidatesAndRequiresFreshPreview()
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner);
        var preview = await service.DryRunAsync(candidate, workspace.RootPath);
        Assert.That(preview.Approval!.TryApprove(candidate, workspace.RootPath), Is.True);

        var result = await service.UpgradeAsync(
            candidate with { DetectedSource = CliInstallSource.GlobalNpm }, workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("fresh preview"));
            Assert.That(preview.Approval.IsApproved, Is.False);
            Assert.That(preview.Approval.TryApprove(candidate, workspace.RootPath), Is.False);
            Assert.That(runner.InvocationCount, Is.Zero);
        });
        var fresh = await service.DryRunAsync(candidate, workspace.RootPath);
        Assert.That(fresh.Approval!.TryApprove(candidate, workspace.RootPath), Is.True);
        Assert.That((await service.UpgradeAsync(candidate, workspace.RootPath)).ErrorMessage,
            Is.EqualTo(WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage));
    }

    [Test]
    public async Task PreviewApproval_RuntimeSelectionChangedEvenToSameIdentityRequiresFreshPreview()
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var isCurrent = true;
        var service = CreateService(new RecordingCommandRunner());
        service.RuntimeBindingProvider = () => new SquadRuntimeBinding(
            workspace.RootPath, 1, candidate, SquadRuntimeCompatibility.Assess(candidate),
            SquadWorkspaceMutationSafety.Observe(workspace.RootPath), () => isCurrent);
        var preview = await service.DryRunAsync(candidate, workspace.RootPath);
        Assert.That(preview.Approval!.TryApprove(candidate, workspace.RootPath), Is.True);
        isCurrent = false;

        var result = await service.UpgradeAsync(candidate, workspace.RootPath);

        Assert.That(result.ErrorMessage, Does.Contain("fresh preview"));
        Assert.That(preview.Approval.IsApproved, Is.False);
    }

    [TestCase("edit")]
    [TestCase("add")]
    [TestCase("delete")]
    [TestCase("rename")]
    [TestCase("coordinator")]
    public async Task UpgradeAsync_StateChangeInvalidatesApproval(string change)
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner);
        var preview = await service.DryRunAsync(candidate, workspace.RootPath);
        Assert.That(preview.Approval!.TryApprove(candidate, workspace.RootPath), Is.True);
        var teamPath = Path.Combine(workspace.RootPath, @".squad\team.md");
        switch (change)
        {
            case "edit":
                var timestamp = File.GetLastWriteTimeUtc(teamPath);
                File.WriteAllText(teamPath, "# Different one"); // Same length and timestamp; content hash must differ.
                File.SetLastWriteTimeUtc(teamPath, timestamp);
                break;
            case "add": workspace.CreateFile(@".squad\new-state.json", "{}"); break;
            case "delete": File.Delete(teamPath); break;
            case "rename": File.Move(teamPath, teamPath + ".old"); break;
            case "coordinator": workspace.CreateFile(@".github\agents\squad.agent.md", "# Added"); break;
        }

        var result = await service.UpgradeAsync(candidate, workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.ErrorMessage, Does.Contain("fresh preview"));
            Assert.That(preview.Approval.IsApproved, Is.False);
            Assert.That(preview.Approval.TryApprove(candidate, workspace.RootPath), Is.False);
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task PreviewApproval_UnreadableStateFailsClosed()
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var preview = await CreateService(new RecordingCommandRunner()).DryRunAsync(candidate, workspace.RootPath);
        using var locked = File.Open(Path.Combine(workspace.RootPath, @".squad\team.md"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.That(preview.Approval!.TryApprove(candidate, workspace.RootPath), Is.False);
        Assert.That(preview.Approval.ErrorMessage, Does.Contain("fresh preview"));
    }

    [Test]
    public async Task PreviewApproval_WorkspaceSwitchRequiresFreshPreview()
    {
        using var workspace = CreateLocalWorkspace();
        using var other = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var preview = await CreateService(new RecordingCommandRunner()).DryRunAsync(candidate, workspace.RootPath);
        Assert.That(preview.Approval!.TryApprove(candidate, other.RootPath), Is.False);
        Assert.That(preview.Approval.TryApprove(candidate, workspace.RootPath), Is.False);
    }

    [Test]
    public async Task PreviewApproval_UnchangedStateAndCliUpdateDiscoveryRetainBinding()
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var preview = await CreateService(new RecordingCommandRunner()).DryRunAsync(candidate, workspace.RootPath);
        workspace.CreateFile("unrelated.txt", "Not managed state");
        var withUpdate = candidate with
        {
            UpdateInstruction = new CliUpdateInstruction(null, true, null, TargetVersion: "2.0.0")
        };
        Assert.That(preview.Approval!.TryApprove(withUpdate, workspace.RootPath), Is.True);
        Assert.That(preview.Approval.Binding.StateFingerprint,
            Is.EqualTo(WorkspaceUpgradePreviewBinding.Capture(candidate, workspace.RootPath).StateFingerprint));
    }

    [Test]
    public async Task PreviewApproval_NewPreviewInvalidatesPreviousApproval()
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var service = CreateService(new RecordingCommandRunner());
        var previous = await service.DryRunAsync(candidate, workspace.RootPath);
        Assert.That(previous.Approval!.TryApprove(candidate, workspace.RootPath), Is.True);
        var current = await service.DryRunAsync(candidate, workspace.RootPath);
        Assert.That(previous.Approval.IsApproved, Is.False);
        Assert.That(previous.Approval.TryApprove(candidate, workspace.RootPath), Is.False);
        Assert.That(current.Approval!.TryApprove(candidate, workspace.RootPath), Is.True);
    }

    [Test]
    public async Task UpgradeAsync_UnapprovedPreviewCannotApply()
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var service = CreateService(new RecordingCommandRunner());
        await service.DryRunAsync(candidate, workspace.RootPath);
        var result = await service.UpgradeAsync(candidate, workspace.RootPath);
        Assert.That(result.Success, Is.False);
        Assert.That(result.ErrorMessage, Does.StartWith("Approve a fresh"));
    }

    [Test]
    public void Snapshot_ResolvedLinkedTeamStateIsIncluded()
    {
        using var workspace = CreateLocalWorkspace();
        using var team = CreateLocalWorkspace();
        workspace.CreateFile(@".squad\config.json", System.Text.Json.JsonSerializer.Serialize(new
        {
            version = 1, teamRoot = team.RootPath
        }));
        var before = WorkspaceUpgradePreviewBinding.Capture(CreateCandidate(), workspace.RootPath);
        team.CreateFile(@".squad\team.md", "# Changed external team");
        var after = WorkspaceUpgradePreviewBinding.Capture(CreateCandidate(), workspace.RootPath);
        Assert.That(after.StateFingerprint, Is.Not.EqualTo(before.StateFingerprint));
    }

    [Test]
    public async Task OldWorkspace_Selected2xNeitherUpgradesNorInfersMigration()
    {
        using var workspace = CreateLocalWorkspace();
        workspace.CreateFile(@".squad\casting-registry.json", """{"version":"0.12.0","agents":[]}""");
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner);
        var candidate = CreateCandidate() with { Version = "2.0.0" };
        var preview = await service.DryRunAsync(candidate, workspace.RootPath);
        var result = await service.UpgradeAsync(candidate, workspace.RootPath);
        Assert.Multiple(() =>
        {
            Assert.That(preview.Success, Is.False);
            Assert.That(preview.Approval, Is.Null);
            Assert.That(preview.SafeAdditionsOrRefreshes, Is.Empty);
            Assert.That(preview.TrackedLocalChangesAtRisk, Is.Empty);
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.False);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
            Assert.That(runner.InvocationCount, Is.Zero);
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
