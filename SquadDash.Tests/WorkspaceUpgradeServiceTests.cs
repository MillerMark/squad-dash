namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceUpgradeServiceTests
{
    private TestWorkspace _recoveryWorkspace = null!;

    [SetUp]
    public void SetUpRecoveryStorage() => _recoveryWorkspace = new TestWorkspace();

    [TearDown]
    public void TearDownRecoveryStorage() => _recoveryWorkspace.Dispose();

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
            Assert.That(result.StandardOutput, Is.Empty, "Reference evidence must not manufacture CLI text.");
            Assert.That(result.StandardError, Is.Empty);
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
        var source = new RecordingPreviewOutputSource();
        var service = CreateService(runner, previewOutputSource: source);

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
            Assert.That(source.InvocationCount, Is.Zero);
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
        var source = new RecordingPreviewOutputSource();
        var resolver = new StubCliResolutionService(CreateCandidate());
        var service = new WorkspaceUpgradeService(runner, new SquadInstallerService(runner, resolver),
            resolver, true, ["upgrade", "--dry-run", flag], "Preview unavailable", source);
        var result = await service.DryRunAsync(CreateCandidate(), workspace.RootPath);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Unavailable));
            Assert.That(result.ErrorMessage, Does.Contain("Only ordinary upgrade --dry-run"));
            Assert.That(result.Approval, Is.Null);
            Assert.That(source.InvocationCount, Is.Zero);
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
    public void ParseVersionedDryRunOutput_ExactQualified012Output_IsComplete()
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

        var result = WorkspaceUpgradeService.ParseVersionedDryRunOutput("0.12.0", output, string.Empty);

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
    public void ParseVersionedDryRunOutput_UnknownTruncatedOrStderr_FailsClosed(string stdout, string stderr)
    {
        var result = WorkspaceUpgradeService.ParseVersionedDryRunOutput("0.12.0", stdout, stderr);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsComplete, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("Unknown, mixed, localized, or truncated"));
        });
    }

    [Test]
    public void ParseVersionedDryRunOutput_ParentTraversalInsideGithubPath_FailsClosed()
    {
        var output = """
            Dry run
            undefined — previewing upgrade from 0.11.0 → 0.12.0
            squad.agent.md is unmodified — would refresh with latest template
            Would overwrite 1 squad-owned file(s):
              overwrite  ../.github/../outside.md
            Run without --dry-run to apply.
            """;

        var result = WorkspaceUpgradeService.ParseVersionedDryRunOutput("0.12.0", output, string.Empty);

        Assert.That(result.Success, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DryRunAsync_PreviewSource_UsesParsedPathsAndBindsApprovalWithoutEnablingApply(bool coordinatorWarning)
    {
        using var workspace = CreateLocalWorkspace();
        var specimen = OutputSpecimen();
        if (coordinatorWarning)
        {
            var warning = WorkspaceUpgradeOutputFixtureTests.ReadSpecimens()
                .Single(item => item.Id == "013-coordinator-warning").Warnings.Single();
            specimen = specimen with
            {
                Stdout = specimen.Stdout.Replace(
                    "squad.agent.md is unmodified — would refresh with latest template",
                    warning, StringComparison.Ordinal),
                Safe = specimen.Safe.Where(path => path != @".github\agents\squad.agent.md").ToArray(),
                Tracked = [@".github\agents\squad.agent.md"],
                Warnings = [warning]
            };
        }
        var candidate = CreateCandidate();
        var source = new RecordingPreviewOutputSource
        {
            Output = new(specimen.Stdout, specimen.Stderr)
        };
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner, previewOutputSource: source);

        var result = await service.DryRunAsync(candidate, workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(source.InvocationCount, Is.EqualTo(1));
            Assert.That(source.Candidate, Is.EqualTo(candidate));
            Assert.That(source.WorkspaceDirectory, Is.EqualTo(workspace.RootPath));
            Assert.That(source.Arguments, Is.EqualTo(new[] { "upgrade", "--dry-run" }));
            Assert.That(result.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Complete));
            Assert.That(result.HasNoChanges, Is.False);
            Assert.That(result.StandardOutput, Is.EqualTo(specimen.Stdout));
            Assert.That(result.StandardError, Is.EqualTo(specimen.Stderr));
            Assert.That(result.Warnings, Is.EqualTo(specimen.Warnings));
            Assert.That(result.SafeAdditionsOrRefreshes, Is.EquivalentTo(specimen.Safe),
                "File-preview consumers must receive parsed paths, not the 53-path reference manifest.");
            Assert.That(result.TrackedLocalChangesAtRisk, Is.EquivalentTo(specimen.Tracked));
            Assert.That(result.GeneratedFilesAtRisk, Is.Empty);
            Assert.That(result.PreviewNotice, Is.Empty, "Output evidence must not be labelled reference-only.");
            Assert.That(result.Approval, Is.Not.Null);
        });
        Assert.That(result.Approval!.Binding,
            Is.EqualTo(WorkspaceUpgradePreviewBinding.Capture(candidate, workspace.RootPath)));
        Assert.That(result.Approval.TryApprove(candidate, workspace.RootPath), Is.True);
        Assert.That(result.Approval.ValidateForApply(candidate, workspace.RootPath), Is.Null);
        var apply = await service.UpgradeAsync(candidate, workspace.RootPath);
        Assert.That(apply.Success, Is.False);
        Assert.That(apply.ErrorMessage, Is.EqualTo(WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage));
        Assert.That(runner.InvocationCount, Is.Zero);
    }

    [Test]
    public async Task DryRunAsync_PreviewSource_NoOutputRetainsNonExecutingReferenceEvidence()
    {
        using var workspace = CreateLocalWorkspace();
        var source = new RecordingPreviewOutputSource();
        var runner = new RecordingCommandRunner();
        var result = await CreateService(runner, previewOutputSource: source)
            .DryRunAsync(CreateCandidate(), workspace.RootPath);
        Assert.Multiple(() =>
        {
            Assert.That(source.InvocationCount, Is.EqualTo(1));
            Assert.That(result.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Complete));
            Assert.That(result.SafeAdditionsOrRefreshes.Count + result.TrackedLocalChangesAtRisk.Count,
                Is.EqualTo(53));
            Assert.That(result.PreviewNotice, Is.EqualTo(WorkspaceUpgradePolicy.ReferencePreviewNotice));
            Assert.That(result.StandardOutput, Is.Empty);
            Assert.That(result.StandardError, Is.Empty);
            Assert.That(result.Warnings, Is.Empty);
            Assert.That(result.Approval!.TryApprove(CreateCandidate(), workspace.RootPath), Is.True);
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    [TestCase("unknown")]
    [TestCase("truncated")]
    [TestCase("localized")]
    [TestCase("mixed")]
    public async Task DryRunAsync_PreviewSource_DriftRejectsApprovalAndApply(string drift)
    {
        var stdout = OutputSpecimen().Stdout;
        stdout = drift switch
        {
            "unknown" => "Unexpected bootstrap output\r\n" + stdout,
            "truncated" => stdout.Replace("Run without --dry-run to apply.", "", StringComparison.Ordinal),
            "localized" => stdout.Replace("Dry run", "Simulation", StringComparison.Ordinal),
            _ => stdout + WorkspaceUpgradeOutputFixtureTests.ReadSpecimens()
                .Single(item => item.Id == "200-no-changes").Stdout
        };
        await AssertIncompleteSourceAsync(stdout, "", []);
    }

    [Test]
    public async Task DryRunAsync_PreviewSource_PreservesExactDiagnosticsIncludingAnsiAndWhitespace()
    {
        const string warning = "  \x1b[33m\u26a0\ufe0f\x1b[0m Could not plan client files: fixture warning  ";
        const string stderr = "  warning: source drift\r\nsecond diagnostic  \r\n";
        var stdout = OutputSpecimen().Stdout + warning + "\r\n";
        await AssertIncompleteSourceAsync(stdout, stderr,
            [warning, "  warning: source drift", "second diagnostic  "]);
    }

    [TestCase("identity")]
    [TestCase("workspace")]
    [TestCase("runtime")]
    public async Task DryRunAsync_PreviewSource_ApprovalRetainsStep7aBinding(string change)
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var source = new RecordingPreviewOutputSource { Output = new(OutputSpecimen().Stdout, "") };
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner, previewOutputSource: source);
        var isCurrent = true;
        service.RuntimeBindingProvider = () => new SquadRuntimeBinding(
            workspace.RootPath, 1, candidate, SquadRuntimeCompatibility.Assess(candidate),
            SquadWorkspaceMutationSafety.Observe(workspace.RootPath), () => isCurrent);
        var result = await service.DryRunAsync(candidate, workspace.RootPath);
        Assert.That(result.Approval!.TryApprove(candidate, workspace.RootPath), Is.True);
        if (change == "workspace")
            workspace.CreateFile(@".squad\team.md", "# Changed team");
        else if (change == "runtime")
            isCurrent = false;
        var currentCandidate = change == "identity"
            ? candidate with { ExecutablePath = @"C:\other\node.exe" }
            : candidate;
        Assert.Multiple(() =>
        {
            Assert.That(result.Approval.TryApprove(currentCandidate, workspace.RootPath), Is.False);
            Assert.That(result.Approval.ValidateForApply(currentCandidate, workspace.RootPath),
                Does.Contain("fresh preview"));
            Assert.That(result.Approval.IsApproved, Is.False);
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task DryRunAsync_PreviewSource_StateChangeDuringReadRetainsRawEvidenceButRejectsApproval()
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var stdout = OutputSpecimen().Stdout;
        var source = new RecordingPreviewOutputSource
        {
            Output = new(stdout, ""),
            OnRead = () => workspace.CreateFile(@".squad\team.md", "# Changed during evidence read")
        };
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner, previewOutputSource: source);
        var result = await service.DryRunAsync(candidate, workspace.RootPath);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Incomplete));
            Assert.That(result.StandardOutput, Is.EqualTo(stdout));
            Assert.That(result.ErrorMessage, Does.Contain("fresh preview"));
            Assert.That(result.Approval!.TryApprove(candidate, workspace.RootPath), Is.False);
            Assert.That(runner.InvocationCount, Is.Zero);
        });
    }

    private async Task AssertIncompleteSourceAsync(string stdout, string stderr, string[] warnings)
    {
        using var workspace = CreateLocalWorkspace();
        var candidate = CreateCandidate();
        var source = new RecordingPreviewOutputSource { Output = new(stdout, stderr) };
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner, previewOutputSource: source);
        var result = await service.DryRunAsync(candidate, workspace.RootPath);
        Assert.Multiple(() =>
        {
            Assert.That(source.InvocationCount, Is.EqualTo(1));
            Assert.That(result.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Incomplete));
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsComplete, Is.False);
            Assert.That(result.HasNoChanges, Is.False);
            Assert.That(result.StandardOutput, Is.EqualTo(stdout));
            Assert.That(result.StandardError, Is.EqualTo(stderr));
            Assert.That(result.Warnings, Is.EqualTo(warnings));
            Assert.That(result.ErrorMessage, Does.Contain("Unknown, mixed, localized, or truncated"));
            Assert.That(result.Approval, Is.Not.Null);
        });
        Assert.Multiple(() =>
        {
            Assert.That(result.Approval!.TryApprove(candidate, workspace.RootPath), Is.False);
            Assert.That(result.Approval.IsApproved, Is.False);
            Assert.That(result.Approval.ValidateForApply(candidate, workspace.RootPath),
                Does.Contain("incomplete or unavailable"));
        });
        var apply = await service.UpgradeAsync(candidate, workspace.RootPath);
        Assert.That(apply.Success, Is.False);
        Assert.That(apply.ErrorMessage, Does.Contain("incomplete or unavailable"));
        Assert.That(runner.InvocationCount, Is.Zero);
    }

    private static WorkspaceUpgradeOutputFixtureTests.Specimen OutputSpecimen() =>
        WorkspaceUpgradeOutputFixtureTests.ReadSpecimens().Single(item => item.Id == "012-create-overwrite");

    private sealed class RecordingPreviewOutputSource : IWorkspaceUpgradePreviewOutputSource
    {
        internal WorkspaceUpgradePreviewOutput? Output { get; init; }
        internal Action? OnRead { get; init; }
        internal int InvocationCount { get; private set; }
        internal ResolvedCliCandidate? Candidate { get; private set; }
        internal string? WorkspaceDirectory { get; private set; }
        internal IReadOnlyList<string>? Arguments { get; private set; }

        public WorkspaceUpgradePreviewOutput? Read(
            ResolvedCliCandidate candidate, string workspaceDirectory, IReadOnlyList<string> arguments)
        {
            InvocationCount++;
            Candidate = candidate;
            WorkspaceDirectory = workspaceDirectory;
            Arguments = arguments.ToArray();
            OnRead?.Invoke();
            return Output;
        }
    }

    private static TestWorkspace CreateLocalWorkspace()
    {
        var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\config.json", """{"version":1,"stateBackend":"local"}""");
        workspace.CreateFile(@".squad\team.md", "# Existing team");
        return workspace;
    }

    private WorkspaceUpgradeService CreateService(
        RecordingCommandRunner runner,
        bool previewSupported = true,
        IWorkspaceUpgradePreviewOutputSource? previewOutputSource = null)
    {
        var resolver = new StubCliResolutionService(CreateCandidate());
        return new WorkspaceUpgradeService(
            runner,
            new SquadInstallerService(runner, resolver),
            resolver,
            previewSupported,
            previewSupported ? new[] { "upgrade", "--dry-run" } : Array.Empty<string>(),
            "Preview disabled for test.",
            previewOutputSource,
            new WorkspaceUpgradeRecoveryStore(_recoveryWorkspace.RootPath));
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
