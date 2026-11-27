namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceUpgradeServiceTests
{
    [Test]
    public void VersionPolicy_PendingTargetWinsOverOlderActiveCli()
    {
        var version = WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(
            isPending: true,
            recordedPendingVersion: "0.12.0",
            activeCliVersion: "0.10.0",
            latestAvailableVersion: null);

        Assert.That(version, Is.EqualTo("0.12.0"));
    }

    [Test]
    public void VersionPolicy_NewerAvailableVersionSupersedesStalePendingTarget()
    {
        var version = WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(
            isPending: true,
            recordedPendingVersion: "0.10.0",
            activeCliVersion: "0.10.0",
            latestAvailableVersion: "0.12.0");

        Assert.That(version, Is.EqualTo("0.12.0"));
    }

    [Test]
    public void VersionPolicy_SimulationUsesLatestAvailableVersion()
    {
        var version = WorkspaceUpgradeVersionPolicy.ResolveSimulationVersion(
            latestAvailableVersion: "0.12.0",
            activeCliVersion: "0.10.0");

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
    public async Task DryRunAsync_WhenCandidateUnavailable_FailsWithoutSpawningCommand()
    {
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner, dryRunSupported: true, dryRunArguments: ["upgrade", "--preview"]);

        var result = await service.DryRunAsync(CreateUnavailableCandidate(), @"C:\workspace");

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(runner.Invocations, Is.Empty);
        });
    }

    [Test]
    public async Task DryRunAsync_WhenDryRunFeatureDisabled_FailsWithoutSpawningCommand()
    {
        var runner = new RecordingCommandRunner();
        var service = CreateService(
            runner,
            dryRunSupported: false,
            dryRunArguments: [],
            dryRunUnsupportedMessage: SquadCliCommands.WorkspaceUpgradeDryRunUnsupportedMessage);

        var result = await service.DryRunAsync(CreateAvailableCandidate(), @"C:\workspace");

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Does.StartWith(SquadCliCommands.WorkspaceUpgradeDryRunUnsupportedMessage));
            Assert.That(runner.Invocations, Is.Empty);
        });
    }

    [Test]
    public async Task DryRunAsync_WhenCliPredatesSafeDryRun_FailsWithoutSpawningCommand()
    {
        var runner = new RecordingCommandRunner();
        var service = CreateService(
            runner,
            dryRunSupported: SquadCliCommands.WorkspaceUpgradeDryRunSupported,
            dryRunArguments: SquadCliCommands.WorkspaceUpgradeDryRunArguments,
            dryRunUnsupportedMessage: SquadCliCommands.WorkspaceUpgradeDryRunUnsupportedMessage);

        var result = await service.DryRunAsync(
            CreateAvailableCandidate() with { Version = "0.10.0" },
            @"C:\workspace");

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Does.StartWith(SquadCliCommands.WorkspaceUpgradeDryRunUnsupportedMessage));
            Assert.That(runner.Invocations, Is.Empty);
        });
    }

    [Test]
    public async Task DryRunAsync_WhenDryRunSupported_InvokesRunnerWithExpectedArguments()
    {
        var expectedArguments = SquadCliCommands.WorkspaceUpgradeDryRunArguments;
        var runner = new RecordingCommandRunner();
        var service = CreateService(
            runner,
            dryRunSupported: SquadCliCommands.WorkspaceUpgradeDryRunSupported,
            dryRunArguments: expectedArguments);

        var result = await service.DryRunAsync(CreateAvailableCandidate(), @"C:\workspace");

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True);
            Assert.That(runner.Invocations, Has.Count.EqualTo(1));
            Assert.That(runner.Invocations[0].DisplayName, Is.EqualTo("Dry Run Workspace Upgrade"));
            Assert.That(runner.Invocations[0].Arguments, Is.EqualTo(expectedArguments));
        });
    }

    [TestCase("0.10.0", false)]
    [TestCase("0.11.0", false)]
    [TestCase("0.12.0", true)]
    [TestCase("v0.12.0", true)]
    [TestCase("0.13.0-insider.1", true)]
    [TestCase(null, false)]
    [TestCase("unknown", false)]
    public void SupportsWorkspaceUpgradeDryRun_UsesSafeCliVersionBoundary(string? version, bool expected)
    {
        Assert.That(SquadCliCommands.SupportsWorkspaceUpgradeDryRun(version), Is.EqualTo(expected));
    }

    [Test]
    public async Task UpgradeAsync_WhenCandidateUnavailable_FailsWithoutSpawningCommand()
    {
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner, dryRunSupported: true, dryRunArguments: ["upgrade", "--preview"]);

        var result = await service.UpgradeAsync(CreateUnavailableCandidate(), @"C:\workspace");

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.False);
            Assert.That(runner.Invocations, Is.Empty);
        });
    }

    [TestCase("2.0.0", """{"agents":{}}""")]
    [TestCase(null, """{"agents":{}}""")]
    [TestCase("unknown", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"agents":{},"owner":"runtime"}""")]
    [TestCase("0.13.0", """{"version":2,"agents":{}}""")]
    public async Task UpgradeAsync_UnsupportedRuntimeOrManagedState_PreservesEveryFile(string? version, string registry)
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\config.json", """{"version":1,"stateBackend":"local"}""");
        workspace.CreateFile(@".squad\team.md", "# Existing team");
        workspace.CreateFile(@".squad\casting\registry.json", registry);
        workspace.CreateFile(@".squad\universes\squaddash.md", "# Existing custom universe");
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var runner = new RecordingCommandRunner();
        var service = CreateService(runner, dryRunSupported: true, dryRunArguments: ["upgrade", "--dry-run"]);

        var result = await service.UpgradeAsync(CreateAvailableCandidate() with { Version = version }, workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.False);
            Assert.That(result.ErrorMessage, Is.Not.Empty);
            Assert.That(runner.Invocations, Is.Empty);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [TestCase("2.0.0")]
    [TestCase(null)]
    public async Task UpgradeAsync_PostApplyUnqualifiedRuntime_DoesNotBootstrapHostFiles(string? version)
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\config.json", """{"version":1,"stateBackend":"local"}""");
        workspace.CreateFile(@".squad\team.md", "# Existing team");
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var candidate = CreateAvailableCandidate() with
        {
            DetectedSource = CliInstallSource.NativeOther,
            RuntimeType = CliRuntimeType.NativeExecutable
        };
        var runner = new RecordingCommandRunner();
        var resolver = new StubCliResolutionService(candidate with { Version = version });
        var service = new WorkspaceUpgradeService(runner, new SquadInstallerService(runner, resolver), resolver);

        var result = await service.UpgradeAsync(candidate, workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.True);
            Assert.That(result.ErrorMessage, Is.Not.Empty);
            Assert.That(runner.Invocations.Select(call => call.DisplayName),
                Is.EqualTo(new[] { "Apply Workspace Upgrade", "Run Squad Doctor" }));
            Assert.That(runner.Candidates.All(input => ReferenceEquals(input, candidate)), Is.True);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task UpgradeAsync_WhenCommandFailsAfterPartialApply_PreservesParsedPartialLists()
    {
        var runner = new RecordingCommandRunner(
            new SquadCommandResult(
                Success: false,
                ExitCode: 1,
                StandardOutput: """
                    create templates/session-init-reference.md
                    generated .squad/casting/registry.json
                    squad.agent.md has local customizations — would back up to squad.agent.md.local-backup
                    """,
                StandardError: "simulated stderr",
                Message: "Upgrade command failed after partially applying files."));
        var service = CreateService(runner, dryRunSupported: true, dryRunArguments: ["upgrade", "--preview"]);

        var result = await service.UpgradeAsync(CreateAvailableCandidate(), @"C:\workspace");

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.True);
            Assert.That(result.ErrorMessage, Is.EqualTo("Upgrade command failed after partially applying files."));
            Assert.That(result.SafeAdditionsOrRefreshes, Contains.Item("templates\\session-init-reference.md"));
            Assert.That(result.TrackedLocalChangesAtRisk, Contains.Item(".github\\agents\\squad.agent.md"));
            Assert.That(result.GeneratedFilesAtRisk, Contains.Item(".squad\\casting\\registry.json"));
            Assert.That(runner.Invocations, Has.Count.EqualTo(1));
            Assert.That(runner.Invocations[0].DisplayName, Is.EqualTo("Apply Workspace Upgrade"));
            Assert.That(runner.Invocations[0].Arguments, Is.EqualTo(SquadCliCommands.WorkspaceUpgradeApplyArguments));
        });
    }

    [TestCase("0.13.1")]
    [TestCase("0.13.0-rc.1")]
    [TestCase("0.13.0+build.2")]
    [TestCase("1.0.0")]
    [TestCase("2.0.0")]
    public void UpgradeAsync_BoundRuntimeRejectsInPlaceVersionChange(string version)
    {
        AssertBoundProbeRejected(candidate => candidate with { Version = version });
    }

    [TestCase("selection")]
    [TestCase("source")]
    [TestCase("runtime")]
    [TestCase("executable")]
    [TestCase("entry")]
    public void UpgradeAsync_BoundRuntimeRejectsChangedIdentity(string field)
    {
        AssertBoundProbeRejected(candidate => field switch
        {
            "selection" => candidate with { SelectionMode = CliSelectionMode.CustomPath },
            "source" => candidate with { DetectedSource = CliInstallSource.GlobalNpm },
            "runtime" => candidate with { RuntimeType = CliRuntimeType.NpmShim },
            "executable" => candidate with { ExecutablePath = @"C:\other\node.exe" },
            "entry" => candidate with { EntryScriptPath = @"C:\other\cli-entry.js" },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        });
    }

    [TestCase("Timed out while probing CLI version.")]
    [TestCase("Unable to parse CLI version output.")]
    [TestCase("CLI exited with code 1.")]
    public void UpgradeAsync_BoundRuntimeRejectsFailedProbeWithRetainedVersion(string error)
    {
        AssertBoundProbeRejected(candidate => candidate with
        {
            ProbeError = error,
            AgentCmdSupport = CliCapabilityStatus.Unknown
        });
    }

    [Test]
    public void UpgradeAsync_BoundRuntimeRejectsUnavailableProbe()
    {
        AssertBoundProbeRejected(candidate => candidate with { IsAvailable = false });
    }

    [Test]
    public void UpgradeAsync_BoundRuntimeRejectsStaleGenerationDuringProbe()
    {
        using var workspace = new TestWorkspace();
        var candidate = CreateAvailableCandidate();
        var completion = new TaskCompletionSource<ResolvedCliCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new StubCliResolutionService(candidate) { Probe = _ => completion.Task };
        var runner = new RecordingCommandRunner();
        var current = true;
        var service = CreateBoundService(runner, resolver, candidate, workspace.RootPath, () => current);

        var pending = service.UpgradeAsync(candidate, workspace.RootPath);
        Assert.That(resolver.ProbedCandidates, Has.Count.EqualTo(1));
        Assert.That(pending.IsCompleted, Is.False);
        Assert.That(runner.Invocations, Is.Empty);
        current = false;
        completion.SetResult(candidate);

        Assert.ThrowsAsync<SquadRuntimeChangedException>(async () => await pending);
        Assert.Multiple(() =>
        {
            Assert.That(runner.Invocations, Is.Empty);
            Assert.That(resolver.ResolveCalls, Is.Zero);
            Assert.That(Directory.EnumerateFileSystemEntries(workspace.RootPath), Is.Empty);
        });
    }

    [Test]
    public void UpgradeAsync_BoundRuntimeProbeExceptionDoesNotMutateOrResolve()
    {
        using var workspace = new TestWorkspace();
        var candidate = CreateAvailableCandidate();
        var resolver = new StubCliResolutionService(candidate)
        {
            Probe = _ => Task.FromException<ResolvedCliCandidate>(new IOException("probe failed"))
        };
        var runner = new RecordingCommandRunner();
        var service = CreateBoundService(runner, resolver, candidate, workspace.RootPath);

        Assert.ThrowsAsync<IOException>(() => service.UpgradeAsync(candidate, workspace.RootPath));
        Assert.Multiple(() =>
        {
            Assert.That(resolver.ProbedCandidates, Has.Count.EqualTo(1));
            Assert.That(runner.Invocations, Is.Empty);
            Assert.That(resolver.ResolveCalls, Is.Zero);
            Assert.That(Directory.EnumerateFileSystemEntries(workspace.RootPath), Is.Empty);
        });
    }

    [Test]
    public async Task UpgradeAsync_BoundRuntimeKeepsCapturedCandidateWithoutResolving()
    {
        using var workspace = new TestWorkspace();
        var candidate = CreateAvailableCandidate();
        var resolver = new StubCliResolutionService(CreateUnavailableCandidate())
        {
            Probe = input => Task.FromResult(input with
            {
                UpdateInstruction = new CliUpdateInstruction(null, false, "New update available", "2.0.0")
            })
        };
        var runner = new RecordingCommandRunner();
        var service = CreateBoundService(runner, resolver, candidate, workspace.RootPath);

        var result = await service.UpgradeAsync(candidate with { }, workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True);
            Assert.That(resolver.ResolveCalls, Is.Zero);
            Assert.That(resolver.ProbedCandidates, Has.Count.EqualTo(2));
            Assert.That(resolver.ProbedCandidates.All(input => ReferenceEquals(input, candidate)), Is.True);
            Assert.That(runner.Invocations.Select(call => call.DisplayName),
                Is.EqualTo(new[] { "Apply Workspace Upgrade", "Run Squad Doctor" }));
            Assert.That(runner.Candidates, Has.Count.EqualTo(2));
            Assert.That(runner.Candidates.All(input => ReferenceEquals(input, candidate)), Is.True);
        });
    }

    private static void AssertBoundProbeRejected(Func<ResolvedCliCandidate, ResolvedCliCandidate> probe)
    {
        using var workspace = new TestWorkspace();
        var candidate = CreateAvailableCandidate();
        var resolver = new StubCliResolutionService(candidate) { Probe = input => Task.FromResult(probe(input)) };
        var runner = new RecordingCommandRunner();
        var service = CreateBoundService(runner, resolver, candidate, workspace.RootPath);

        var error = Assert.ThrowsAsync<SquadRuntimeChangedException>(
            () => service.UpgradeAsync(candidate, workspace.RootPath));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.StartWith(SquadRuntimeBinding.StaleMessage));
            Assert.That(error.Message, Does.Contain("Generate a new workspace upgrade preview"));
            Assert.That(resolver.ProbedCandidates, Has.Count.EqualTo(1));
            Assert.That(resolver.ProbedCandidates[0], Is.SameAs(candidate));
            Assert.That(resolver.ResolveCalls, Is.Zero);
            Assert.That(runner.Invocations, Is.Empty);
            Assert.That(Directory.EnumerateFileSystemEntries(workspace.RootPath), Is.Empty);
        });
    }

    private static WorkspaceUpgradeService CreateBoundService(
        RecordingCommandRunner runner,
        StubCliResolutionService resolver,
        ResolvedCliCandidate candidate,
        string workspaceDir,
        Func<bool>? isCurrent = null)
    {
        var binding = new SquadRuntimeBinding(workspaceDir, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), SquadWorkspaceMutationSafety.Observe(workspaceDir),
            isCurrent ?? (() => true));
        return new WorkspaceUpgradeService(runner, new SquadInstallerService(runner, resolver), resolver)
        {
            RuntimeBindingProvider = () => binding
        };
    }

    [Test]
    public void ParseDryRunOutput_ClassifiesRepresentativeLinesIntoAllThreeCategories()
    {
        var output = """
            Dry run — previewing upgrade from 0.11.0 → 0.12.0
            ⚠️ squad.agent.md has local customizations — would back up to squad.agent.md.local-backup
            Would overwrite 3 squad-owned file(s):
              create  templates/session-init-reference.md
              overwrite  templates/charter.md
            generated  .squad/casting/registry.json
            """;

        var result = WorkspaceUpgradeService.ParseDryRunOutput(output);

        Assert.Multiple(() =>
        {
            Assert.That(result.SafeAdditionsOrRefreshes, Is.EquivalentTo(new[]
            {
                "templates\\session-init-reference.md",
                "templates\\charter.md"
            }));
            Assert.That(result.TrackedLocalChangesAtRisk, Is.EquivalentTo(new[]
            {
                ".github\\agents\\squad.agent.md"
            }));
            Assert.That(result.GeneratedFilesAtRisk, Is.EquivalentTo(new[]
            {
                ".squad\\casting\\registry.json"
            }));
        });
    }

    [Test]
    public void ParseDryRunOutput_MalformedOrEmptyOutput_DoesNotThrowAndReturnsEmpty()
    {
        Assert.DoesNotThrow(() =>
        {
            var result = WorkspaceUpgradeService.ParseDryRunOutput(
                null,
                string.Empty,
                " \r\n\t",
                "This line is unrelated output with no parseable file markers.");

            Assert.Multiple(() =>
            {
                Assert.That(result.SafeAdditionsOrRefreshes, Is.Empty);
                Assert.That(result.TrackedLocalChangesAtRisk, Is.Empty);
                Assert.That(result.GeneratedFilesAtRisk, Is.Empty);
            });
        });
    }

    [Test]
    public void ParseDryRunOutput_CleanWorkspaceDryRun_HasEmptyRiskLists()
    {
        var output = """
            Dry run — previewing upgrade from 0.11.0 → 0.12.0
            squad.agent.md is unmodified — would refresh with latest template
            Would overwrite 2 squad-owned file(s):
              overwrite  templates/history.md
              create  templates/skill.md
            Run without --dry-run to apply.
            """;

        var result = WorkspaceUpgradeService.ParseDryRunOutput(output);

        Assert.Multiple(() =>
        {
            Assert.That(result.SafeAdditionsOrRefreshes, Contains.Item(".github\\agents\\squad.agent.md"));
            Assert.That(result.SafeAdditionsOrRefreshes, Contains.Item("templates\\history.md"));
            Assert.That(result.SafeAdditionsOrRefreshes, Contains.Item("templates\\skill.md"));
            Assert.That(result.TrackedLocalChangesAtRisk, Is.Empty);
            Assert.That(result.GeneratedFilesAtRisk, Is.Empty);
        });
    }

    private static WorkspaceUpgradeService CreateService(
        RecordingCommandRunner runner,
        bool dryRunSupported,
        IReadOnlyList<string> dryRunArguments,
        string dryRunUnsupportedMessage = "Workspace dry-run unsupported.")
    {
        var resolver = new StubCliResolutionService(CreateAvailableCandidate());
        return new WorkspaceUpgradeService(
            runner,
            new SquadInstallerService(runner, resolver),
            resolver,
            dryRunSupported,
            dryRunArguments,
            dryRunUnsupportedMessage);
    }

    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task UpgradeAsync_FakeApplyAndDoctor_CharacterizesResultAndReadOnlyReopen(
        bool doctorSucceeds, bool cliStillAvailable)
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\team.md", "# Existing team");
        var candidate = CreateAvailableCandidate() with {
            DetectedSource = CliInstallSource.NativeOther,
            RuntimeType = CliRuntimeType.NativeExecutable,
            ExecutablePath = workspace.GetPath("never-execute-squad.exe"),
            EntryScriptPath = null
        };
        var installerResolver = new StubCliResolutionService(candidate);
        var finalResolver = new StubCliResolutionService(candidate with { IsAvailable = cliStillAvailable });
        var runner = new RecordingCommandRunner(
            new SquadCommandResult(true, 0, "create templates/charter.md", "", "fake apply"),
            new SquadCommandResult(doctorSucceeds, doctorSucceeds ? 0 : 1, "", "",
                doctorSucceeds ? "fake doctor" : "fake doctor failed"));
        var service = new WorkspaceUpgradeService(
            runner, new SquadInstallerService(runner, installerResolver), finalResolver);

        var result = await service.UpgradeAsync(candidate, workspace.RootPath);
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var afterApply = CompatibilityTreeSnapshot.Capture(roots);
        _ = new SquadInstallationStateService().GetState(workspace.RootPath, candidate);
        _ = new SquadTeamRosterLoader().Load(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.EqualTo(doctorSucceeds && cliStillAvailable));
            Assert.That(result.IsPartial, Is.EqualTo(!doctorSucceeds || !cliStillAvailable));
            Assert.That(runner.Invocations.Select(call => call.DisplayName),
                Is.EqualTo(new[] { "Apply Workspace Upgrade", "Run Squad Doctor" }));
            Assert.That(runner.Invocations[1].Arguments, Is.EqualTo(new[] { "doctor" }));
            Assert.That(result.SafeAdditionsOrRefreshes, Contains.Item("templates\\charter.md"));
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(afterApply));
            Assert.That(finalResolver.ResolveCalls, Is.EqualTo(1));
            Assert.That(finalResolver.ProbedCandidates, Is.Empty);
        });
    }

    private static ResolvedCliCandidate CreateAvailableCandidate() =>
        new(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.WorkspaceNpm,
            RuntimeType: CliRuntimeType.NodeScript,
            ExecutablePath: "node",
            EntryScriptPath: @"C:\workspace\node_modules\@bradygaster\squad-cli\dist\cli-entry.js",
            Version: "0.13.0",
            IsAvailable: true,
            AgentCmdSupport: CliCapabilityStatus.Supported,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));

    private static ResolvedCliCandidate CreateUnavailableCandidate() =>
        CreateAvailableCandidate() with
        {
            IsAvailable = false,
            ProbeError = "CLI missing"
        };

    private sealed class StubCliResolutionService : ISquadCliResolutionService
    {
        private readonly ResolvedCliCandidate _candidate;

        public StubCliResolutionService(ResolvedCliCandidate candidate) => _candidate = candidate;

        public Func<ResolvedCliCandidate, Task<ResolvedCliCandidate>> Probe { get; init; } = Task.FromResult;
        public List<ResolvedCliCandidate> ProbedCandidates { get; } = new();
        public int ResolveCalls { get; private set; }

        public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir)
        {
            ResolveCalls++;
            return Task.FromResult(_candidate);
        }

        public Task<ResolvedCliCandidate> ResolveWithModeAsync(CliSelectionMode mode, string workspaceDir) => ResolveAsync(workspaceDir);

        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate candidate)
        {
            ProbedCandidates.Add(candidate);
            return Probe(candidate);
        }
    }

    private sealed record CommandInvocation(string DisplayName, IReadOnlyList<string> Arguments);

    private sealed class RecordingCommandRunner : ISquadCommandRunner
    {
        private readonly Queue<SquadCommandResult> _results = new();

        public RecordingCommandRunner(params SquadCommandResult[] results)
        {
            foreach (var result in results)
            {
                _results.Enqueue(result);
            }
        }

        public List<CommandInvocation> Invocations { get; } = new();
        public List<ResolvedCliCandidate> Candidates { get; } = new();

        public Task<SquadCommandResult> RunAsync(SquadCliCommandDefinition command, string activeDirectory)
        {
            Invocations.Add(new CommandInvocation(command.DisplayName, command.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
            return Task.FromResult(NextResult());
        }

        public Task<SquadCommandResult> RunAsync(
            ResolvedCliCandidate candidate,
            string activeDirectory,
            string displayName,
            IReadOnlyList<string> commandArguments)
        {
            Candidates.Add(candidate);
            Invocations.Add(new CommandInvocation(displayName, commandArguments.ToArray()));
            return Task.FromResult(NextResult());
        }

        private SquadCommandResult NextResult()
        {
            if (_results.Count > 0)
            {
                return _results.Dequeue();
            }

            return new SquadCommandResult(true, 0, string.Empty, string.Empty, "ok");
        }
    }
}
