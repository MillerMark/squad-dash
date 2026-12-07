extern alias ProductionApp;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using App = ProductionApp::SquadDash;
using LifecycleFixture = SquadDash.Tests.WorkspaceUpgradeLifecycleCharacterizationTests.LifecycleFixture;

namespace SquadDash.Tests;

// The shared fixture supplies only disposable trees. Every service under proof is
// from the production assembly; the only execution boundary is a strict fake runner.
[TestFixture, NonParallelizable, Category("upgrade-safety-contract")]
internal sealed class WorkspaceUpgradeSafetyContractTests
{
    [Test]
    public async Task Preview_DeferRecord_AndRepeatedOpen_PreserveAllTreesAcrossLanes(
        [Values("0.12.0", "0.13.1", "1.0.0", "2.0.0")] string version,
        [Values("local", "worktree", "linked", "external")] string topology)
    {
        using var fixture = new ProductionFixture(topology, version);
        var before = fixture.Trees.Snapshot();
        var preview = await fixture.Service.DryRunAsync(fixture.Candidate, fixture.Project);
        var qualified = version == "0.12.0" && topology is "local" or "worktree";
        Assert.Multiple(() =>
        {
            Assert.That(App.SquadRuntimeCompatibility.Assess(fixture.Candidate).Lane, Is.EqualTo(Lane(version)));
            Assert.That(preview.Status, Is.EqualTo(qualified
                ? App.WorkspaceUpgradePreviewStatus.Complete : App.WorkspaceUpgradePreviewStatus.Unavailable));
            Assert.That(preview.HasNoChanges, Is.False, "Unavailable evidence is never a no-op.");
            Assert.That(preview.Approval is not null, Is.EqualTo(qualified));
            Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Service.GetRecovery(fixture.Project), Is.Null);
        });
        Assert.That((await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project)).Outcome,
            Is.EqualTo(App.WorkspaceUpgradeOutcome.Blocked), "No lane permits unapproved Apply.");
        if (!qualified)
            Assert.That((await fixture.Service.PrepareAsync(fixture.Candidate, fixture.Project)).Prepared, Is.False);

        var pending = await fixture.Pending().GetAsync(fixture.Project);
        Assert.That(pending.IsPending, Is.False);
        for (var reopen = 0; reopen < 2; reopen++)
        {
            var opening = fixture.Open();
            Assert.That(opening.InstallationState.SquadFolderPath, Is.EqualTo(fixture.Trees.Team));
            Assert.That(await fixture.Pending().GetAsync(fixture.Project), Is.EqualTo(pending),
                "CLI selection/opening must neither invent upgrade need nor resolve old state.");
            Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(before));
        }

        // This is the durable Later store boundary, not a claim that an unavailable
        // preview enables Later in MainWindow. Such lanes can retain an older decision.
        await fixture.Pending().SavePendingAsync(fixture.Project, "0.12.0");
        pending = await fixture.Pending().GetAsync(fixture.Project);
        Assert.That(pending.IsPending, Is.True);
        var persisted = fixture.PersistenceSnapshot();
        for (var reopen = 0; reopen < 2; reopen++)
        {
            fixture.Open();
            Assert.That(await fixture.Pending().GetAsync(fixture.Project), Is.EqualTo(pending));
            Assert.That(App.WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(
                pending.IsPending, pending.RecordedCliVersion, version), Is.EqualTo("0.12.0"));
            Assert.That(fixture.PersistenceSnapshot(), Is.EqualTo(persisted));
            Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(before));
        }
        Assert.That(fixture.Runner.Calls, Is.Empty);
        Assert.That(Directory.Exists(fixture.Trees.RecoveryRoot), Is.False);
    }

    [TestCase("0.13.1")]
    [TestCase("1.0.0")]
    [TestCase("2.0.0")]
    [TestCase("executable")]
    [TestCase("source")]
    [TestCase("generation")]
    [TestCase("state")]
    public async Task PreparedApproval_CliOrSnapshotChange_RejectsWithoutMutation(string change)
    {
        using var fixture = new ProductionFixture("worktree");
        var preview = await fixture.ApproveAndPrepareAsync();
        var attempt = fixture.Service.GetRecovery(fixture.Project)!.AttemptId;
        if (change == "state")
            File.AppendAllText(Path.Combine(fixture.Trees.Team, "team.md"), "user change\n");
        else
            fixture.Select(change switch
            {
                "executable" => fixture.Candidate with { ExecutablePath = fixture.Candidate.ExecutablePath + ".other" },
                "source" => fixture.Candidate with { DetectedSource = App.CliInstallSource.Custom },
                "generation" => fixture.Candidate,
                _ => fixture.Candidate with { Version = change }
            });
        var before = fixture.Trees.Snapshot();
        var persisted = fixture.PersistenceSnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(preview.Approval!.TryApprove(fixture.Candidate, fixture.Project), Is.False);
            Assert.That(preview.Approval.ValidateForApply(fixture.Candidate, fixture.Project),
                Does.Contain("fresh preview"));
        });
        Assert.That((await fixture.Service.PrepareAsync(fixture.Candidate, fixture.Project)).Prepared, Is.False);
        Assert.That((await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project)).Outcome,
            Is.EqualTo(App.WorkspaceUpgradeOutcome.Blocked));
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Runner.Calls, Is.Empty);
            Assert.That(fixture.Service.GetRecovery(fixture.Project)!.AttemptId, Is.EqualTo(attempt));
            Assert.That(fixture.PersistenceSnapshot(), Is.EqualTo(persisted));
            Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task PartialApply_ConflictAwareRestoreAcrossLanes_ThenExplicitLegacyRetry(
        [Values("0.12.0", "0.13.1", "1.0.0", "2.0.0")] string recoveryVersion,
        [Values("local", "worktree")] string topology)
    {
        using var fixture = new ProductionFixture(topology);
        var before = fixture.Trees.Snapshot();
        await fixture.ApproveAndPrepareAsync();
        var appliedCandidate = fixture.Candidate;
        var path = Path.Combine(fixture.Trees.Team, "team.md");
        fixture.Runner.Handler = (_, _) =>
        {
            File.WriteAllText(path, "partial CLI bytes");
            return Task.FromResult(Result(17));
        };
        var failed = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        var journal = fixture.Service.GetRecovery(fixture.Project)!;
        Assert.Multiple(() =>
        {
            Assert.That(failed.Outcome, Is.EqualTo(App.WorkspaceUpgradeOutcome.PartialWrites));
            Assert.That(failed.FailureCause, Is.EqualTo(App.WorkspaceUpgradeOutcome.NonzeroExit));
            Assert.That(failed.ExitCode, Is.EqualTo(17));
            Assert.That(journal.State, Is.EqualTo("failed"));
            Assert.That(journal.HasPostSnapshot, Is.True);
            Assert.That(journal.CanRestore, Is.True);
            Assert.That(journal.Changes.Single(change => change.AbsolutePath == path).Kind,
                Is.EqualTo(App.WorkspaceUpgradeFileChangeKind.Changed));
        });
        fixture.Select(fixture.Candidate with { Version = recoveryVersion });
        fixture.Service = fixture.CreateService();
        var pending = await fixture.Pending().GetAsync(fixture.Project);
        Assert.That(pending.IsPending, Is.True);
        var failedTrees = fixture.Trees.Snapshot();
        var persisted = fixture.PersistenceSnapshot();
        fixture.Open();
        Assert.That(fixture.PersistenceSnapshot(), Is.EqualTo(persisted));
        Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(failedTrees));
        var nextPreview = await fixture.Service.DryRunAsync(fixture.Candidate, fixture.Project);
        if (nextPreview.Approval is not null)
            Assert.That(nextPreview.Approval.TryApprove(fixture.Candidate, fixture.Project), Is.True);
        else
            Assert.That(nextPreview.Status, Is.EqualTo(App.WorkspaceUpgradePreviewStatus.Unavailable));
        Assert.That((await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project)).Success, Is.False);
        Assert.That(fixture.Service.GetRecovery(fixture.Project)!.AttemptId, Is.EqualTo(journal.AttemptId));
        Assert.That(fixture.Runner.Calls, Has.Count.EqualTo(1));

        File.WriteAllText(path, "concurrent user bytes");
        var conflictTrees = fixture.Trees.Snapshot();
        var conflict = await fixture.Service.RestoreAsync(fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(conflict.Success, Is.False);
            Assert.That(conflict.Conflicts, Does.Contain(path));
            Assert.That(File.ReadAllText(path), Is.EqualTo("concurrent user bytes"));
            Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(conflictTrees));
            Assert.That(fixture.Service.GetRecovery(fixture.Project)!.State, Is.EqualTo("restore-conflicts"));
        });
        Assert.That(await fixture.Pending().GetAsync(fixture.Project), Is.EqualTo(pending));

        // The user explicitly resolves the conflict back to the recorded post-state.
        File.WriteAllText(path, "partial CLI bytes");
        var restored = await fixture.Service.RestoreAsync(fixture.Project);
        Assert.That(restored.Success, Is.True, restored.Summary);
        Assert.That(restored.Summary, Does.Contain("CLI package downgrade is not workspace rollback"));
        Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(before));
        Assert.That((await fixture.Pending().GetAsync(fixture.Project)).IsPending, Is.True);
        Assert.That(fixture.Runner.Calls, Has.Count.EqualTo(1), "Recovery never executes the selected CLI.");

        fixture.Select(appliedCandidate);
        var fresh = await fixture.ApproveAndPrepareAsync();
        Assert.That(fixture.Service.GetRecovery(fixture.Project)!.AttemptId, Is.Not.EqualTo(journal.AttemptId));
        fixture.Runner.Handler = (arguments, _) =>
        {
            if (arguments[0] == "upgrade") fixture.WritePreviewFiles(fresh);
            return Task.FromResult(Result(0));
        };
        var retry = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.That(retry.Outcome, Is.EqualTo(App.WorkspaceUpgradeOutcome.VerifiedSuccess), retry.Summary);
        Assert.That((await fixture.Pending().GetAsync(fixture.Project)).IsPending, Is.False);
        Assert.That(fixture.Service.GetRecovery(fixture.Project)!.State, Is.EqualTo("verified"));
        Assert.That(fixture.Runner.Calls.Select(call => call.Command), Is.EqualTo(new[] { "upgrade", "upgrade", "doctor" }));
        Assert.That(fixture.Runner.Calls.All(call => call.Candidate == appliedCandidate && call.Workspace == fixture.Project),
            Is.True, "Apply and follow-up doctor must use the originally approved identity and workspace.");
    }

    [TestCase("0.12.0")]
    [TestCase("0.13.1")]
    [TestCase("1.0.0")]
    [TestCase("2.0.0")]
    public async Task InterruptedRestart_IsPassiveAcrossLanes_AndUnknownBytesConflict(string version)
    {
        using var fixture = new ProductionFixture("worktree");
        await fixture.ApproveAndPrepareAsync();
        var journal = fixture.Recovery().SetState(fixture.Project, "applying");
        await fixture.Pending().SavePendingAsync(fixture.Project, "0.12.0");
        var path = Path.Combine(fixture.Trees.Team, "team.md");
        var original = File.ReadAllText(path);
        File.WriteAllText(path, "unattributed interrupted bytes");
        fixture.Select(fixture.Candidate with { Version = version });
        fixture.Service = fixture.CreateService();
        var before = fixture.Trees.Snapshot();
        var persisted = fixture.PersistenceSnapshot();
        for (var reopen = 0; reopen < 2; reopen++)
        {
            var opened = fixture.Open();
            Assert.That(opened.Diagnostics, Has.Some.Contains("interrupted").IgnoreCase);
            Assert.That(opened.Recovery!.AttemptId, Is.EqualTo(journal.AttemptId));
            Assert.That(opened.Recovery.IsInterrupted, Is.True);
            Assert.That(opened.Recovery.HasPostSnapshot, Is.False);
            Assert.That(fixture.PersistenceSnapshot(), Is.EqualTo(persisted));
            Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(before));
        }
        var preview = await fixture.Service.DryRunAsync(fixture.Candidate, fixture.Project);
        if (preview.Approval is not null)
            Assert.That(preview.Approval.TryApprove(fixture.Candidate, fixture.Project), Is.True);
        Assert.That((await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project)).Success, Is.False);
        var restore = await fixture.Service.RestoreAsync(fixture.Project);
        Assert.That(restore.Conflicts, Does.Contain(path));
        Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(before));
        File.WriteAllText(path, original);
        Assert.That((await fixture.Service.RestoreAsync(fixture.Project)).Success, Is.True);
        Assert.That((await fixture.Pending().GetAsync(fixture.Project)).IsPending, Is.True);
        Assert.That(fixture.Runner.Calls, Is.Empty);
    }

    [TestCase("apply")]
    [TestCase("doctor")]
    public async Task SelectionChangesDuringExecution_NeverResolveFromSuccessfulExit(string stage)
    {
        using var fixture = new ProductionFixture("local");
        var preview = await fixture.ApproveAndPrepareAsync();
        var original = fixture.Candidate;
        fixture.Runner.Handler = (arguments, _) =>
        {
            if (arguments[0] == "upgrade") fixture.WritePreviewFiles(preview);
            if (arguments[0] == (stage == "apply" ? "upgrade" : "doctor"))
                fixture.Select(original with { Version = "2.0.0" });
            return Task.FromResult(Result(0));
        };
        var result = await fixture.Service.UpgradeAsync(original, fixture.Project);
        Assert.That(result.Success, Is.False);
        Assert.That((await fixture.Pending().GetAsync(fixture.Project)).IsPending, Is.True);
        Assert.That(fixture.Service.GetRecovery(fixture.Project)!.State, Is.EqualTo("failed"));
        Assert.That(fixture.Runner.Calls, Has.Count.EqualTo(stage == "apply" ? 1 : 2));
        Assert.That(fixture.Runner.Calls.All(call => call.Candidate == original && call.Workspace == fixture.Project), Is.True);
    }

    [Test]
    public async Task FailedBackup_BlocksMutation_PreservesPending_AndAllowsFreshPreparation()
    {
        using var fixture = new ProductionFixture("local");
        await fixture.Pending().SavePendingAsync(fixture.Project, "0.12.0");
        var before = fixture.Trees.Snapshot();
        fixture.Service = fixture.CreateService(new App.WorkspaceUpgradeRecoveryStore(
            fixture.Trees.RecoveryRoot, (_, _) => throw new IOException("Injected backup failure")));
        var preview = await fixture.Service.DryRunAsync(fixture.Candidate, fixture.Project);
        Assert.That(preview.Approval!.TryApprove(fixture.Candidate, fixture.Project), Is.True);
        var preparation = await fixture.Service.PrepareAsync(fixture.Candidate, fixture.Project);
        Assert.That(preparation.Prepared, Is.False);
        Assert.That(preparation.ErrorMessage, Does.Contain("Injected backup failure").And.Contain("fresh preview"));
        Assert.That((await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project)).Outcome,
            Is.EqualTo(App.WorkspaceUpgradeOutcome.Blocked));
        Assert.That(fixture.Service.GetRecovery(fixture.Project)!.State, Is.EqualTo("blocked"));
        Assert.That((await fixture.Pending().GetAsync(fixture.Project)).IsPending, Is.True);
        Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(before));
        fixture.Service = fixture.CreateService();
        await fixture.ApproveAndPrepareAsync();
        Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(before));
        Assert.That(fixture.Runner.Calls, Is.Empty);
    }

    [TestCase("unknown")]
    [TestCase("truncated")]
    [TestCase("localized")]
    [TestCase("mixed")]
    public async Task RawOutputDrift_PreservesEvidence_AndCannotAuthorizeApply(string drift)
    {
        using var fixture = new ProductionFixture("local");
        var specimen = WorkspaceUpgradeOutputFixtureTests.ReadSpecimens().First(item => item.Version == "0.12.0");
        var stdout = drift switch
        {
            "unknown" => "unexpected output\r\n" + specimen.Stdout,
            "truncated" => specimen.Stdout.Replace("Run without --dry-run to apply.", "", StringComparison.Ordinal),
            "localized" => specimen.Stdout.Replace("Dry run", "Simulation", StringComparison.Ordinal),
            _ => specimen.Stdout + WorkspaceUpgradeOutputFixtureTests.ReadSpecimens()
                .Single(item => item.Id == "200-no-changes").Stdout
        };
        var source = new OutputSource(new(stdout, ""));
        fixture.Service = fixture.CreateService(source: source);
        var before = fixture.Trees.Snapshot();
        var preview = await fixture.Service.DryRunAsync(fixture.Candidate, fixture.Project);
        Assert.That(source.Calls, Is.EqualTo(1));
        Assert.That(preview.Status, Is.EqualTo(App.WorkspaceUpgradePreviewStatus.Incomplete));
        Assert.That(preview.HasNoChanges, Is.False);
        Assert.That(preview.StandardOutput, Is.EqualTo(stdout));
        Assert.That(preview.StandardError, Is.Empty);
        Assert.That(preview.Approval!.TryApprove(fixture.Candidate, fixture.Project), Is.False);
        Assert.That((await fixture.Service.PrepareAsync(fixture.Candidate, fixture.Project)).Prepared, Is.False);
        Assert.That((await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project)).Success, Is.False);
        Assert.That(fixture.Trees.Snapshot(), Is.EqualTo(before));
        Assert.That(fixture.Runner.Calls, Is.Empty);
    }

    [Test]
    public void ExistingPanelBindings_ExposeGuardedActions_AndPreserveRecoveryWhenPreviewUnavailable()
    {
        WpfTestContext.Run(() =>
        {
            var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            application.Dispatcher.Invoke(() =>
            {
                var previousStyle = application.Resources["ThemedButtonStyle"];
                application.Resources["ThemedButtonStyle"] = new Style(typeof(Button));
                try
                {
                    var panel = new App.WorkspaceUpgradeSummaryPanel
                    {
                        DryRunResult = App.WorkspaceUpgradeDryRunResult.Failed("Not source-qualified.")
                    };
                    var buttons = ((Grid)((Border)panel.Content).Child).Children.OfType<WrapPanel>()
                        .Single().Children.OfType<Button>().ToDictionary(AutomationProperties.GetAutomationId);
                    panel.Measure(new Size(900, 700));
                    panel.Arrange(new Rect(0, 0, 900, 700));
                    panel.SetApplyAvailability(false, App.WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage);
                    panel.SetRecoveryActions(canPrepare: false, canRestore: true);
                    AssertButton("Apply", false);
                    AssertButton("Prepare", false);
                    AssertButton("Restore", true);
                    AssertButton("Cancel", false);
                    var restored = false;
                    panel.RestoreRequested = () => { restored = true; return Task.CompletedTask; };
                    buttons["WorkspaceUpgradeRestoreButton"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.That(restored, Is.True, "The existing XAML click binding must reach the restore callback.");
                    panel.CurrentState = App.WorkspaceUpgradeSummaryPanelState.Running;
                    panel.SetRecoveryActions(canPrepare: false, canRestore: true, canCancel: true);
                    AssertButton("Restore", false);
                    AssertButton("Cancel", true);
                    var cancelled = false;
                    panel.CancelRequested = () => { cancelled = true; return Task.CompletedTask; };
                    buttons["WorkspaceUpgradeCancelButton"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.That(cancelled, Is.True);

                    void AssertButton(string action, bool enabled)
                    {
                        var button = buttons[$"WorkspaceUpgrade{action}Button"];
                        panel.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                        Assert.That(button.DataContext, Is.SameAs(panel));
                        Assert.That(button.IsEnabled, Is.EqualTo(enabled), action);
                    }
                }
                finally
                {
                    if (previousStyle is null) application.Resources.Remove("ThemedButtonStyle");
                    else application.Resources["ThemedButtonStyle"] = previousStyle;
                }
            });
        });
    }

    private static App.SquadRuntimeLane Lane(string version) => version switch
    {
        "0.12.0" => App.SquadRuntimeLane.Legacy012,
        "0.13.1" => App.SquadRuntimeLane.Legacy013,
        "1.0.0" => App.SquadRuntimeLane.One,
        _ => App.SquadRuntimeLane.Two
    };

    private static App.SquadCommandResult Result(int exit) => new(exit == 0, exit, "", "", $"Fixture exit {exit}");

    private sealed class ProductionFixture : IDisposable
    {
        private int _generation;
        private App.SquadRuntimeBinding _runtime = null!;
        internal LifecycleFixture Trees { get; }
        internal string Project => Trees.Project;
        internal App.ResolvedCliCandidate Candidate { get; private set; } = null!;
        internal Runner Runner { get; } = new();
        internal App.WorkspaceUpgradeService Service { get; set; }

        internal ProductionFixture(string topology, string version = "0.12.0")
        {
            Trees = new(topology);
            Select(new(App.CliSelectionMode.Auto, App.CliInstallSource.NativeOther,
                App.CliRuntimeType.NativeExecutable, Trees.Candidate.ExecutablePath, null, version,
                true, App.CliCapabilityStatus.Supported, null, new App.CliUpdateInstruction(null, false, null, null)));
            Service = CreateService();
        }

        internal void Select(App.ResolvedCliCandidate candidate)
        {
            Candidate = candidate;
            var generation = ++_generation;
            _runtime = new(Project, generation, candidate, App.SquadRuntimeCompatibility.Assess(candidate),
                App.SquadWorkspaceMutationSafety.Observe(Project), () => generation == _generation);
        }

        internal App.WorkspacePendingUpgradeStore Pending() => new(new App.ApplicationSettingsStore(Trees.SettingsPath));
        internal App.WorkspaceUpgradeRecoveryStore Recovery() => new(Trees.RecoveryRoot);
        internal App.SquadWorkspaceOpening Open() =>
            new App.SquadWorkspaceOpeningService(recoveryStore: Recovery()).Open(Project, Candidate);
        internal SortedDictionary<string, string> PersistenceSnapshot() => CompatibilityTreeSnapshot.Capture(
            new Dictionary<string, string>
            {
                ["settings"] = Path.GetDirectoryName(Trees.SettingsPath)!,
                ["recovery"] = Trees.RecoveryRoot
            });

        internal App.WorkspaceUpgradeService CreateService(
            App.WorkspaceUpgradeRecoveryStore? recovery = null, App.IWorkspaceUpgradePreviewOutputSource? source = null)
        {
            var resolver = new NoResolution();
            return new(Runner, new App.SquadInstallerService(Runner, resolver), resolver,
                true, ["upgrade", "--dry-run"], "Not source-qualified.", source, recovery ?? Recovery(), Pending())
            {
                RuntimeBindingProvider = () => _runtime
            };
        }

        internal async Task<App.WorkspaceUpgradeDryRunResult> ApproveAndPrepareAsync()
        {
            var preview = await Service.DryRunAsync(Candidate, Project);
            Assert.That(preview.Status, Is.EqualTo(App.WorkspaceUpgradePreviewStatus.Complete), preview.ErrorMessage);
            Assert.That(preview.Approval!.TryApprove(Candidate, Project), Is.True);
            var prepared = await Service.PrepareAsync(Candidate, Project);
            Assert.That(prepared.Prepared, Is.True, prepared.ErrorMessage);
            return preview;
        }

        internal void WritePreviewFiles(App.WorkspaceUpgradeDryRunResult preview)
        {
            foreach (var reported in preview.SafeAdditionsOrRefreshes.Concat(preview.TrackedLocalChangesAtRisk)
                         .Concat(preview.GeneratedFilesAtRisk))
            {
                var path = App.WorkspaceUpgradeFilePreviewService.ResolveCurrentPath(Project, reported)!;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, $"Fixture content for {reported}\n");
            }
        }

        public void Dispose() => Trees.Dispose();
    }

    private sealed record Call(App.ResolvedCliCandidate Candidate, string Workspace, string Command);

    private sealed class Runner : App.ISquadCommandRunner
    {
        internal List<Call> Calls { get; } = [];
        internal Func<IReadOnlyList<string>, CancellationToken, Task<App.SquadCommandResult>>? Handler { get; set; }
        public Task<App.SquadCommandResult> RunAsync(App.SquadCliCommandDefinition command, string activeDirectory) =>
            throw new AssertionException("An unbound command must never run.");
        public Task<App.SquadCommandResult> RunAsync(App.ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments) =>
            throw new AssertionException("Upgrade commands must propagate cancellation.");
        public Task<App.SquadCommandResult> RunAsync(App.ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments, CancellationToken cancellationToken)
        {
            Assert.That(commandArguments, Has.Count.EqualTo(1));
            Assert.That(commandArguments[0], Is.EqualTo("upgrade").Or.EqualTo("doctor"));
            Calls.Add(new(candidate, activeDirectory, commandArguments[0]));
            return Handler?.Invoke(commandArguments, cancellationToken)
                ?? throw new AssertionException("Unexpected mutation attempt.");
        }
    }

    private sealed class NoResolution : App.ISquadCliResolutionService
    {
        public Task<App.ResolvedCliCandidate> ResolveAsync(string workspaceDir) =>
            throw new AssertionException("Upgrade must not discover another CLI.");
        public Task<App.ResolvedCliCandidate> ResolveWithModeAsync(App.CliSelectionMode mode, string workspaceDir) =>
            throw new AssertionException("Upgrade must not reselect a CLI.");
        public Task<App.ResolvedCliCandidate> ProbeVersionAsync(App.ResolvedCliCandidate candidate) =>
            throw new AssertionException("The proof must not execute even a version probe.");
    }

    private sealed class OutputSource(App.WorkspaceUpgradePreviewOutput output) : App.IWorkspaceUpgradePreviewOutputSource
    {
        internal int Calls { get; private set; }
        public App.WorkspaceUpgradePreviewOutput Read(
            App.ResolvedCliCandidate candidate, string workspaceDirectory, IReadOnlyList<string> arguments)
        {
            Assert.That(arguments, Is.EqualTo(new[] { "upgrade", "--dry-run" }));
            Calls++;
            return output;
        }
    }
}
