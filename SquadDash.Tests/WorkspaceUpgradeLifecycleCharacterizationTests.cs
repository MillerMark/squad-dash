extern alias ProductionApp;

using System.Text.Json;
using App = ProductionApp::SquadDash;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class WorkspaceUpgradeLifecycleCharacterizationTests
{
    [TestCase("local")]
    [TestCase("worktree")]
    [TestCase("linked")]
    [TestCase("external")]
    public async Task LaterStoreSeam_PersistsPendingWithoutCommandsOrTreeWrites_AndReopens(
        string topology)
    {
        using var fixture = new LifecycleFixture(topology);
        var before = fixture.Snapshot();
        var store = fixture.OpenStore();

        await store.SavePendingAsync(fixture.Project, " 0.13.1 ");

        var pending = new WorkspacePendingUpgradeState(true, "0.13.1", null);
        Assert.Multiple(() =>
        {
            Assert.That(store.GetAsync(fixture.Project).Result, Is.EqualTo(pending));
            Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result, Is.EqualTo(pending));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
        });
        fixture.AssertDiskState(pending);
        var settingsBefore = fixture.SettingsSnapshot();

        for (var reopen = 0; reopen < 2; reopen++)
        {
            fixture.OpenProductionWorkspace();
            Assert.Multiple(() =>
            {
                Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result, Is.EqualTo(pending));
                Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project), Is.Null);
                Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
                Assert.That(fixture.Snapshot(), Is.EqualTo(before));
                Assert.That(fixture.SettingsSnapshot(), Is.EqualTo(settingsBefore));
                Assert.That(fixture.Runner.InvocationCount, Is.Zero);
                Assert.That(fixture.Resolver.InvocationCount, Is.Zero);
            });
        }
    }

    [TestCase("local")]
    [TestCase("worktree")]
    [TestCase("linked")]
    [TestCase("external")]
    public async Task UnapprovedApply_IsBlockedWithoutCommandsWritesOrPendingStateChanges(
        string topology)
    {
        using var fixture = new LifecycleFixture(topology);
        var store = fixture.OpenStore();
        await store.SavePendingAsync(fixture.Project, fixture.Candidate.Version!);
        var pending = await store.GetAsync(fixture.Project);
        var before = fixture.Snapshot();
        var settingsBefore = fixture.SettingsSnapshot();

        var result = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.False);
            Assert.That(result.ErrorMessage, Is.EqualTo(WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage));
            Assert.That(result.SafeAdditionsOrRefreshes, Is.Empty);
            Assert.That(result.TrackedLocalChangesAtRisk, Is.Empty);
            Assert.That(result.GeneratedFilesAtRisk, Is.Empty);
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
            Assert.That(fixture.Resolver.InvocationCount, Is.Zero);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.SettingsSnapshot(), Is.EqualTo(settingsBefore));
            Assert.That(store.GetAsync(fixture.Project).Result, Is.EqualTo(pending));
            Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result, Is.EqualTo(pending));
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project), Is.Null);
            Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
        });
        fixture.AssertDiskState(pending);
    }

    [TestCase("local")]
    [TestCase("worktree")]
    public async Task ApprovedApply_VerifiesDoctorAndPostStateBeforeResolving(string topology)
    {
        using var fixture = new LifecycleFixture(topology);
        var preview = await fixture.ApproveAsync();
        fixture.Runner.Handler = (arguments, token) =>
        {
            Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result.IsPending, Is.True);
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project)!.State, Is.EqualTo("applying"));
            if (arguments[0] == "upgrade")
                fixture.WritePreviewFiles(preview);
            return Task.FromResult(CommandResult(0));
        };

        var result = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkspaceUpgradeOutcome.VerifiedSuccess), result.Summary);
            Assert.That(result.Success, Is.True);
            Assert.That(result.DoctorSucceeded, Is.True);
            Assert.That(result.Changes.Any(change => change.Kind == WorkspaceUpgradeFileChangeKind.Added), Is.True);
            Assert.That(result.Changes.Any(change => change.Kind == WorkspaceUpgradeFileChangeKind.Unchanged), Is.True);
            Assert.That(fixture.Runner.Commands, Is.EqualTo(new[] { "upgrade", "doctor" }));
            Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result.IsPending, Is.False);
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project)!.State, Is.EqualTo("verified"));
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project)!.Outcome,
                Is.EqualTo(WorkspaceUpgradeOutcome.VerifiedSuccess));
            Assert.That(fixture.Resolver.InvocationCount, Is.Zero);
        });
        var repeat = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.That(repeat.Outcome, Is.EqualTo(WorkspaceUpgradeOutcome.Blocked));
        Assert.That(fixture.Runner.InvocationCount, Is.EqualTo(2));
    }

    [TestCase("local")]
    [TestCase("worktree")]
    public async Task FailedApply_PreservesPartialWritesAndPending_BlocksBlindRetry_ThenExplicitRestore(string topology)
    {
        using var fixture = new LifecycleFixture(topology);
        await fixture.ApproveAsync();
        var original = File.ReadAllText(Path.Combine(fixture.Team, "team.md"));
        fixture.Runner.Handler = (_, _) =>
        {
            File.WriteAllText(Path.Combine(fixture.Team, "team.md"), "partial write");
            return Task.FromResult(CommandResult(17));
        };
        var result = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        var attempt = fixture.OpenRecoveryStore().Load(fixture.Project)!.AttemptId;
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkspaceUpgradeOutcome.PartialWrites));
            Assert.That(result.FailureCause, Is.EqualTo(WorkspaceUpgradeOutcome.NonzeroExit));
            Assert.That(result.ExitCode, Is.EqualTo(17));
            Assert.That(result.IsPartial, Is.True);
            Assert.That(result.Changes.Single(change => change.AbsolutePath == Path.Combine(fixture.Team, "team.md")).Kind,
                Is.EqualTo(WorkspaceUpgradeFileChangeKind.Changed));
            Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result.IsPending, Is.True);
            Assert.That(File.ReadAllText(Path.Combine(fixture.Team, "team.md")), Is.EqualTo("partial write"));
            Assert.That(fixture.Runner.Commands, Is.EqualTo(new[] { "upgrade" }));
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project)!.Outcome, Is.EqualTo(result.Outcome));
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project)!.FailureCause, Is.EqualTo(result.FailureCause));
        });
        Assert.That((await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project)).Success, Is.False);
        await fixture.ApproveAsync();
        Assert.That((await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project)).Success, Is.False,
            "A fresh preview must not overwrite unresolved recovery.");
        Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project)!.AttemptId, Is.EqualTo(attempt));
        Assert.That(fixture.Runner.InvocationCount, Is.EqualTo(1));

        var restored = await fixture.Service.RestoreAsync(fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(restored.Success, Is.True, restored.Summary);
            Assert.That(File.ReadAllText(Path.Combine(fixture.Team, "team.md")), Is.EqualTo(original));
            Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result.IsPending, Is.True);
            Assert.That(restored.Summary, Does.Contain("downgrade").And.Contain("not"));
        });
        Assert.That((await fixture.Service.RestoreAsync(fixture.Project)).Success, Is.True);

        var fresh = await fixture.ApproveAsync();
        fixture.Runner.Handler = (arguments, _) =>
        {
            if (arguments[0] == "upgrade")
                fixture.WritePreviewFiles(fresh);
            return Task.FromResult(CommandResult(0));
        };
        Assert.That((await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project)).Outcome,
            Is.EqualTo(WorkspaceUpgradeOutcome.VerifiedSuccess));
        Assert.That(fixture.Runner.Commands, Is.EqualTo(new[] { "upgrade", "upgrade", "doctor" }),
            "Retry only follows explicit recovery and a new approval.");
    }

    [TestCase("edit")]
    [TestCase("add")]
    [TestCase("remove")]
    public async Task PreparedSnapshotDrift_BlocksBeforeAnyCommand(string drift)
    {
        using var fixture = new LifecycleFixture("worktree");
        await fixture.ApproveAsync();
        Assert.That((await fixture.Service.PrepareAsync(fixture.Candidate, fixture.Project)).Prepared, Is.True);
        var team = Path.Combine(fixture.Team, "team.md");
        if (drift == "edit") File.WriteAllText(team, "# Changed team\n");
        if (drift == "add") File.WriteAllText(Path.Combine(fixture.Team, "new.md"), "user data");
        if (drift == "remove") File.Delete(team);
        var before = fixture.Snapshot();
        var result = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkspaceUpgradeOutcome.Blocked));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project)!.State, Is.EqualTo("prepared"));
        });
    }

    [Test]
    public async Task DriftDuringFinalPendingWrite_IsCaughtImmediatelyBeforeMutation()
    {
        using var fixture = new LifecycleFixture("local");
        var pending = new CallbackPendingStore(fixture.OpenStore(), () =>
            File.AppendAllText(Path.Combine(fixture.Team, "team.md"), "Concurrent final edit"));
        var service = fixture.CreateService(pendingStore: pending);
        var preview = await service.DryRunAsync(fixture.Candidate, fixture.Project);
        Assert.That(preview.Approval!.TryApprove(fixture.Candidate, fixture.Project), Is.True);
        var result = await service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.That(result.Outcome, Is.EqualTo(WorkspaceUpgradeOutcome.Blocked));
        Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        Assert.That(File.ReadAllText(Path.Combine(fixture.Team, "team.md")), Does.EndWith("Concurrent final edit"));
    }

    [Test]
    public async Task CorruptPreparedBackup_BlocksApplyBeforeAnyCommand()
    {
        using var fixture = new LifecycleFixture("local");
        await fixture.ApproveAsync();
        await fixture.Service.PrepareAsync(fixture.Candidate, fixture.Project);
        var journal = fixture.OpenRecoveryStore().Load(fixture.Project)!;
        var entry = journal.Manifest.First(item => item.BackupRelativePath is not null);
        var directory = Path.GetDirectoryName(Directory.GetFiles(
            fixture.RecoveryRoot, "journal.json", SearchOption.AllDirectories).Single())!;
        File.WriteAllText(Path.Combine(directory, entry.BackupRelativePath!), "corrupt");
        var before = fixture.Snapshot();
        var result = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.That(result.Outcome, Is.EqualTo(WorkspaceUpgradeOutcome.Blocked), result.Summary);
        Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        Assert.That(fixture.Snapshot(), Is.EqualTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Cancellation_IsDistinctAndPreservesPendingAndRecovery(bool midRun)
    {
        using var fixture = new LifecycleFixture("local");
        await fixture.OpenStore().SavePendingAsync(fixture.Project, fixture.Candidate.Version!);
        await fixture.ApproveAsync();
        Assert.That((await fixture.Service.PrepareAsync(fixture.Candidate, fixture.Project)).Prepared, Is.True);
        using var cts = new CancellationTokenSource();
        if (!midRun) cts.Cancel();
        fixture.Runner.Handler = async (_, token) =>
        {
            Assert.That(token, Is.EqualTo(cts.Token));
            File.WriteAllText(Path.Combine(fixture.Team, "team.md"), "cancelled partial bytes");
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return CommandResult(0);
        };
        var result = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project, cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkspaceUpgradeOutcome.Cancelled));
            Assert.That(result.IsPartial, Is.EqualTo(midRun));
            Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result.IsPending, Is.True);
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project), Is.Not.Null);
            Assert.That(fixture.Runner.InvocationCount, Is.EqualTo(midRun ? 1 : 0));
        });
    }

    [TestCase("nonzero", WorkspaceUpgradeOutcome.NonzeroExit, 1)]
    [TestCase("doctor", WorkspaceUpgradeOutcome.DoctorFailure, 2)]
    [TestCase("empty-success", WorkspaceUpgradeOutcome.SuccessButUnverified, 2)]
    [TestCase("partial-success", WorkspaceUpgradeOutcome.PartialWrites, 2)]
    [TestCase("unexpected-write", WorkspaceUpgradeOutcome.PartialWrites, 2)]
    public async Task ApplyFailures_AreDistinctAndNeverResolve(
        string failure, WorkspaceUpgradeOutcome outcome, int commands)
    {
        using var fixture = new LifecycleFixture("local");
        var preview = await fixture.ApproveAsync();
        fixture.Runner.Handler = (arguments, _) =>
        {
            if (arguments[0] == "upgrade")
            {
                if (failure is "doctor" or "unexpected-write") fixture.WritePreviewFiles(preview);
                if (failure == "partial-success")
                    File.WriteAllText(Path.Combine(fixture.Team, "casting-history.json"), "{}");
                if (failure == "unexpected-write")
                    File.WriteAllText(Path.Combine(fixture.Team, "team.md"), "unexpected mutation");
                return Task.FromResult(CommandResult(failure == "nonzero" ? 2 : 0));
            }
            return Task.FromResult(CommandResult(failure == "doctor" ? 3 : 0));
        };
        var result = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(outcome), result.Summary);
            Assert.That(result.Success, Is.False);
            Assert.That(fixture.Runner.InvocationCount, Is.EqualTo(commands));
            Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result.IsPending, Is.True);
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project)!.State, Is.EqualTo("failed"));
        });
    }

    [Test]
    public async Task DoctorCancellation_RetainsCompletedApplyWithoutResolution()
    {
        using var fixture = new LifecycleFixture("local");
        var preview = await fixture.ApproveAsync();
        using var cts = new CancellationTokenSource();
        fixture.Runner.Handler = (arguments, token) =>
        {
            if (arguments[0] == "upgrade") fixture.WritePreviewFiles(preview);
            else cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(CommandResult(0));
        };
        var result = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project, cts.Token);
        Assert.That(result.Outcome, Is.EqualTo(WorkspaceUpgradeOutcome.Cancelled));
        Assert.That(result.ExitCode, Is.Zero);
        Assert.That(result.IsPartial, Is.True);
        Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result.IsPending, Is.True);
    }

    [Test]
    public async Task UnconfirmedProcessTermination_PreservesInterruptedWithoutAttributingWrites()
    {
        using var fixture = new LifecycleFixture("local");
        await fixture.ApproveAsync();
        var changed = Path.Combine(fixture.Team, "team.md");
        fixture.Runner.Handler = (_, _) =>
        {
            File.WriteAllText(changed, "possibly still being written");
            throw new SquadCommandTerminationUncertainException("Termination not confirmed.", new IOException("fake"));
        };
        var result = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        var journal = fixture.Service.GetRecovery(fixture.Project)!;
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkspaceUpgradeOutcome.Interrupted));
            Assert.That(journal.IsInterrupted, Is.True);
            Assert.That(journal.HasPostSnapshot, Is.False);
            Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result.IsPending, Is.True);
        });
        var restore = await fixture.Service.RestoreAsync(fixture.Project);
        Assert.That(restore.Conflicts, Does.Contain(changed));
        Assert.That(File.ReadAllText(changed), Is.EqualTo("possibly still being written"));
    }

    [Test]
    public async Task InterruptedApply_ReopensReadOnlyAndNeverRetries()
    {
        using var fixture = new LifecycleFixture("worktree");
        await fixture.ApproveAsync();
        await fixture.Service.PrepareAsync(fixture.Candidate, fixture.Project);
        fixture.OpenRecoveryStore().SetState(fixture.Project, "applying");
        File.WriteAllText(Path.Combine(fixture.Team, "team.md"), "unattributed interrupted bytes");
        await fixture.OpenStore().SavePendingAsync(fixture.Project, fixture.Candidate.Version!);
        var before = fixture.Snapshot();
        var recoveryBefore = CompatibilityTreeSnapshot.Capture(
            new Dictionary<string, string> { ["recovery"] = fixture.RecoveryRoot });
        var settingsBefore = fixture.SettingsSnapshot();
        for (var reopen = 0; reopen < 2; reopen++)
        {
            var candidate = new App.ResolvedCliCandidate(
                App.CliSelectionMode.Auto, App.CliInstallSource.NativeOther,
                App.CliRuntimeType.NativeExecutable, fixture.Candidate.ExecutablePath, null,
                fixture.Candidate.Version, true, App.CliCapabilityStatus.Supported, null,
                new App.CliUpdateInstruction(null, false, null, null));
            var opening = new App.SquadWorkspaceOpeningService(
                recoveryStore: new App.WorkspaceUpgradeRecoveryStore(fixture.RecoveryRoot))
                .Open(fixture.Project, candidate);
            Assert.That(opening.Diagnostics, Has.Some.Contains("interrupted").IgnoreCase);
            Assert.That(fixture.CreateService().GetRecovery(fixture.Project)!.IsInterrupted, Is.True);
        }
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(CompatibilityTreeSnapshot.Capture(
                new Dictionary<string, string> { ["recovery"] = fixture.RecoveryRoot }), Is.EqualTo(recoveryBefore));
            Assert.That(fixture.SettingsSnapshot(), Is.EqualTo(settingsBefore));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
        var restoration = await fixture.Service.RestoreAsync(fixture.Project);
        Assert.That(restoration.Conflicts, Has.Some.Contains("team.md"));
        Assert.That(File.ReadAllText(Path.Combine(fixture.Team, "team.md")), Is.EqualTo("unattributed interrupted bytes"));
    }

    [Test]
    public async Task InvalidRecoveryJournal_DoesNotPreventPassiveOpening()
    {
        using var fixture = new LifecycleFixture("local");
        await fixture.ApproveAsync();
        await fixture.Service.PrepareAsync(fixture.Candidate, fixture.Project);
        var journalPath = Directory.GetFiles(fixture.RecoveryRoot, "journal.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(journalPath, """{"SchemaVersion":999}""");
        var before = fixture.Snapshot();
        var candidate = new App.ResolvedCliCandidate(
            App.CliSelectionMode.Auto, App.CliInstallSource.NativeOther,
            App.CliRuntimeType.NativeExecutable, fixture.Candidate.ExecutablePath, null,
            fixture.Candidate.Version, true, App.CliCapabilityStatus.Supported, null,
            new App.CliUpdateInstruction(null, false, null, null));
        var opening = new App.SquadWorkspaceOpeningService(
            recoveryStore: new App.WorkspaceUpgradeRecoveryStore(fixture.RecoveryRoot))
            .Open(fixture.Project, candidate);
        Assert.That(opening.Diagnostics, Has.Some.Contains("recovery could not be read"));
        Assert.That(fixture.Snapshot(), Is.EqualTo(before));
        Assert.That(File.ReadAllText(journalPath), Is.EqualTo("""{"SchemaVersion":999}"""));
        Assert.That(fixture.Runner.InvocationCount, Is.Zero);
    }

    [Test]
    public async Task CliSwitchAfterApply_DoesNotResolveFromExitOrNewSelection()
    {
        using var fixture = new LifecycleFixture("local");
        var current = true;
        fixture.Service.RuntimeBindingProvider = () => new SquadRuntimeBinding(
            fixture.Project, 1, fixture.Candidate, SquadRuntimeCompatibility.Assess(fixture.Candidate),
            SquadWorkspaceMutationSafety.Observe(fixture.Project), () => current);
        var preview = await fixture.ApproveAsync();
        fixture.Runner.Handler = (_, _) =>
        {
            fixture.WritePreviewFiles(preview);
            current = false;
            return Task.FromResult(CommandResult(0));
        };
        var result = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.That(result.Success, Is.False);
        Assert.That(fixture.Runner.Commands, Is.EqualTo(new[] { "upgrade" }));
        Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result.IsPending, Is.True);
        Assert.That((await fixture.CreateService().UpgradeAsync(
            fixture.Candidate with { Version = "2.0.0" }, fixture.Project)).Success, Is.False);
        Assert.That(fixture.OpenStore().GetAsync(fixture.Project).Result.IsPending, Is.True);
    }

    private static SquadCommandResult CommandResult(int exitCode) =>
        new(exitCode == 0, exitCode, "", "", $"Fake command exit {exitCode}.");

    internal sealed class LifecycleFixture : IDisposable
    {
        private readonly TestWorkspace _workspace = new();
        private readonly string? _originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        private readonly Dictionary<string, string> _roots;

        internal LifecycleFixture(string topology)
        {
            Project = _workspace.GetPath("project");
            SettingsPath = _workspace.GetPath("settings", "settings.json");
            RecoveryRoot = _workspace.GetPath("upgrade-recovery");
            if (topology == "worktree")
                InitializeDetachedWorktreeAsync().GetAwaiter().GetResult();
            else if (topology == "local")
            {
                Directory.CreateDirectory(Project);
                new PlanRecoveryGitQuery(timeout: TimeSpan.FromSeconds(10))
                    .RunRequiredAsync(Project, "init --quiet").GetAwaiter().GetResult();
            }
            var profile = _workspace.GetPath("profile");
            Environment.SetEnvironmentVariable("APPDATA", profile);
            Team = topology switch
            {
                "external" => Path.Combine(profile, "squad", "projects", "fixture"),
                "linked" => _workspace.GetPath("linked", ".squad"),
                _ => Path.Combine(Project, ".squad")
            };
            _workspace.CreateFile(@"project\.squad\config.json", topology switch
            {
                "external" => """{"version":1,"teamRoot":".","stateLocation":"external","projectKey":"fixture"}""",
                "linked" => """{"version":1,"teamRoot":"..\\linked\\.squad","stateBackend":"local"}""",
                _ => """{"version":1,"stateBackend":"local"}"""
            });
            Directory.CreateDirectory(Team);
            File.WriteAllText(Path.Combine(Team, "team.md"), "# Existing team\n");
            _workspace.CreateFile(@"project\upgrade-marker.txt", "original project\n");
            File.WriteAllText(Path.Combine(Team, "upgrade-marker.txt"), "original team\n");
            _roots = new Dictionary<string, string>
            {
                ["project"] = Project,
                ["linked"] = _workspace.GetPath("linked"),
                ["profile"] = profile,
                ["main"] = _workspace.GetPath("main")
            };

            Candidate = new ResolvedCliCandidate(
                CliSelectionMode.Auto,
                CliInstallSource.NativeOther,
                CliRuntimeType.NativeExecutable,
                _workspace.GetPath("never-execute-squad.exe"),
                null,
                topology is "local" or "worktree" ? "0.12.0" : "0.13.1",
                true,
                CliCapabilityStatus.Supported,
                null,
                new CliUpdateInstruction(null, false, null, null));
            Resolver = new RecordingResolver(Candidate);
            Service = CreateService();
        }

        internal string Project { get; }
        internal string Team { get; }
        internal string SettingsPath { get; }
        internal string RecoveryRoot { get; }
        internal ResolvedCliCandidate Candidate { get; }
        internal StrictRunner Runner { get; } = new();
        internal RecordingResolver Resolver { get; }
        internal WorkspaceUpgradeService Service { get; }

        internal WorkspaceUpgradeRecoveryStore OpenRecoveryStore(Action<string, string>? copyFile = null) =>
            new(RecoveryRoot, copyFile);

        internal WorkspaceUpgradeService CreateService(
            WorkspaceUpgradeRecoveryStore? recoveryStore = null,
            IWorkspaceUpgradePreviewOutputSource? previewOutputSource = null,
            IWorkspacePendingUpgradeStore? pendingStore = null,
            ResolvedCliCandidate? candidate = null)
        {
            candidate ??= Candidate;
            var runtime = new SquadRuntimeBinding(
                Project, 1, candidate, SquadRuntimeCompatibility.Assess(candidate),
                SquadWorkspaceMutationSafety.Observe(Project), () => true);
            return new(Runner, new SquadInstallerService(Runner, Resolver), Resolver,
                true, ["upgrade", "--dry-run"], "Preview unavailable.",
                previewOutputSource, recoveryStore ?? OpenRecoveryStore(), pendingStore ?? OpenStore())
            {
                RuntimeBindingProvider = () => runtime
            };
        }

        internal async Task<WorkspaceUpgradeDryRunResult> ApproveAsync()
        {
            var preview = await Service.DryRunAsync(Candidate, Project);
            Assert.That(preview.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Complete), preview.ErrorMessage);
            Assert.That(preview.Approval!.TryApprove(Candidate, Project), Is.True);
            return preview;
        }

        internal void WritePreviewFiles(WorkspaceUpgradeDryRunResult preview)
        {
            foreach (var reported in preview.SafeAdditionsOrRefreshes.Concat(preview.TrackedLocalChangesAtRisk)
                .Concat(preview.GeneratedFilesAtRisk))
            {
                var path = WorkspaceUpgradeFilePreviewService.ResolveCurrentPath(Project, reported)!;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, $"Qualified fixture content for {reported}\n");
            }
        }

        internal void OpenProductionWorkspace()
        {
            var candidate = new App.ResolvedCliCandidate(
                App.CliSelectionMode.Auto, App.CliInstallSource.NativeOther,
                App.CliRuntimeType.NativeExecutable, Candidate.ExecutablePath, null,
                Candidate.Version, true, App.CliCapabilityStatus.Supported, null,
                new App.CliUpdateInstruction(null, false, null, null));
            var opening = new App.SquadWorkspaceOpeningService().Open(Project, candidate);
            Assert.That(opening.InstallationState.SquadFolderPath, Is.EqualTo(Team));
        }

        private async Task InitializeDetachedWorktreeAsync()
        {
            var main = _workspace.GetPath("main");
            Directory.CreateDirectory(main);
            var git = new PlanRecoveryGitQuery(timeout: TimeSpan.FromSeconds(10));
            await git.RunRequiredAsync(main, "init --quiet");
            var tree = await git.RunRequiredAsync(main, "write-tree");
            // A fixture-only object gives the detached worktree a HEAD without creating a branch.
            var head = await git.RunRequiredAsync(main,
                $"-c user.name=Test -c user.email=test@example.invalid -c commit.gpgSign=false commit-tree {tree} -m fixture");
            await git.RunRequiredAsync(main,
                $"-c core.hooksPath=NUL worktree add --quiet --detach \"{Project}\" {head}");
            Assert.That(await git.RunRequiredAsync(Project, "rev-parse --is-inside-work-tree"), Is.EqualTo("true"));
            Assert.That(await git.RunRequiredAsync(Project, "rev-parse --abbrev-ref HEAD"), Is.EqualTo("HEAD"));
        }

        internal WorkspacePendingUpgradeStore OpenStore() =>
            new(new ApplicationSettingsStore(SettingsPath));

        internal SortedDictionary<string, string> Snapshot() =>
            CompatibilityTreeSnapshot.Capture(_roots);

        internal SortedDictionary<string, string> SettingsSnapshot() =>
            CompatibilityTreeSnapshot.Capture(new Dictionary<string, string>
            {
                ["settings"] = Path.GetDirectoryName(SettingsPath)!
            });

        internal void AssertDiskState(WorkspacePendingUpgradeState expected)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            var entries = document.RootElement.GetProperty("WorkspacePendingUpgradeByWorkspace")
                .EnumerateObject().ToArray();
            Assert.That(entries, Has.Length.EqualTo(1));
            Assert.That(entries[0].Name, Is.EqualTo(Project).IgnoreCase);
            Assert.That(entries[0].Value.Deserialize<WorkspacePendingUpgradeState>(), Is.EqualTo(expected));
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("APPDATA", _originalAppData);
            foreach (var file in Directory.EnumerateFiles(_workspace.RootPath, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            _workspace.Dispose();
        }
    }

    private sealed class CallbackPendingStore(IWorkspacePendingUpgradeStore inner, Action onSave)
        : IWorkspacePendingUpgradeStore
    {
        public Task<WorkspacePendingUpgradeState> GetAsync(string workspaceDir) => inner.GetAsync(workspaceDir);
        public async Task SavePendingAsync(string workspaceDir, string recordedCliVersion)
        {
            await inner.SavePendingAsync(workspaceDir, recordedCliVersion);
            onSave();
        }
        public Task SaveResolvedAsync(string workspaceDir) => inner.SaveResolvedAsync(workspaceDir);
    }

    internal sealed class StrictRunner : ISquadCommandRunner
    {
        internal int InvocationCount { get; private set; }
        internal List<string> Commands { get; } = [];
        internal Func<IReadOnlyList<string>, CancellationToken, Task<SquadCommandResult>>? Handler { get; set; }

        public Task<SquadCommandResult> RunAsync(
            SquadCliCommandDefinition command,
            string activeDirectory)
        {
            InvocationCount++;
            throw new AssertionException("Automatic workspace Apply must not run a CLI command.");
        }

        public Task<SquadCommandResult> RunAsync(
            ResolvedCliCandidate candidate,
            string activeDirectory,
            string displayName,
            IReadOnlyList<string> commandArguments,
            CancellationToken cancellationToken)
        {
            InvocationCount++;
            Commands.Add(string.Join(" ", commandArguments));
            return Handler?.Invoke(commandArguments, cancellationToken)
                ?? throw new AssertionException("Unapproved workspace Apply must not run a CLI command.");
        }

        public Task<SquadCommandResult> RunAsync(
            ResolvedCliCandidate candidate,
            string activeDirectory,
            string displayName,
            IReadOnlyList<string> commandArguments)
        {
            InvocationCount++;
            throw new AssertionException("Automatic workspace Apply must not run a CLI command.");
        }
    }

    internal sealed class RecordingResolver(ResolvedCliCandidate candidate) : ISquadCliResolutionService
    {
        internal int InvocationCount { get; private set; }

        public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir)
        {
            InvocationCount++;
            return Task.FromResult(candidate);
        }

        public Task<ResolvedCliCandidate> ResolveWithModeAsync(
            CliSelectionMode mode,
            string workspaceDir)
        {
            InvocationCount++;
            return Task.FromResult(candidate);
        }

        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate resolvedCandidate)
        {
            InvocationCount++;
            return Task.FromResult(candidate);
        }
    }
}
