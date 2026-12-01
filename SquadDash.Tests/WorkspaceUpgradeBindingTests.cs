extern alias ProductionApp;

using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;

namespace SquadDash.Tests;

// The real XAML panel and its controller must use production model identities, not linked test copies.
using ApplicationSettingsStore = ProductionApp::SquadDash.ApplicationSettingsStore;
using CliCapabilityStatus = ProductionApp::SquadDash.CliCapabilityStatus;
using CliInstallSource = ProductionApp::SquadDash.CliInstallSource;
using CliRuntimeType = ProductionApp::SquadDash.CliRuntimeType;
using CliSelectionMode = ProductionApp::SquadDash.CliSelectionMode;
using CliUpdateInstruction = ProductionApp::SquadDash.CliUpdateInstruction;
using IWorkspaceUpgradeService = ProductionApp::SquadDash.IWorkspaceUpgradeService;
using ResolvedCliCandidate = ProductionApp::SquadDash.ResolvedCliCandidate;
using SquadRuntimeBinding = ProductionApp::SquadDash.SquadRuntimeBinding;
using WorkspacePendingUpgradeState = ProductionApp::SquadDash.WorkspacePendingUpgradeState;
using WorkspacePendingUpgradeStore = ProductionApp::SquadDash.WorkspacePendingUpgradeStore;
using WorkspaceUpgradeDryRunResult = ProductionApp::SquadDash.WorkspaceUpgradeDryRunResult;
using WorkspaceUpgradeRecoveryState = ProductionApp::SquadDash.WorkspaceUpgradeRecoveryState;
using WorkspaceUpgradeResult = ProductionApp::SquadDash.WorkspaceUpgradeResult;
using WorkspaceUpgradeSummaryController = ProductionApp::SquadDash.WorkspaceUpgradeSummaryController;
using WorkspaceUpgradeSummaryPanel = ProductionApp::SquadDash.WorkspaceUpgradeSummaryPanel;
using WorkspaceUpgradeSummaryPanelState = ProductionApp::SquadDash.WorkspaceUpgradeSummaryPanelState;

[TestFixture, Apartment(ApartmentState.STA), NonParallelizable]
internal sealed class WorkspaceUpgradeBindingTests
{
    private const string OperationA = "11111111111111111111111111111111";
    private const string OperationB = "22222222222222222222222222222222";

    [Test]
    [Apartment(ApartmentState.STA)]
    public void FilenameRun_ExplicitOneWayCurrentItemBinding_CreatesAtRuntime()
    {
        var template = (DataTemplate)XamlReader.Parse(
            """
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <TextBlock>
                    <Hyperlink>
                        <Run Text="{Binding Path=., Mode=OneWay}" />
                    </Hyperlink>
                </TextBlock>
            </DataTemplate>
            """);
        var presenter = new ContentPresenter
        {
            Content = @".github\agents\squad.agent.md",
            ContentTemplate = template
        };

        Assert.DoesNotThrow(() =>
        {
            presenter.ApplyTemplate();
            presenter.Measure(new Size(800, 600));
        });
    }

    [TestCase("0.12.0")]
    [TestCase("0.13.1")]
    [TestCase("1.4.0")]
    [TestCase("2.0.0")]
    public async Task RealPanel_IncompletePreviewShowsRawEvidenceAndCannotApply(string version)
    {
        using var fixture = new PanelFixture(version);
        fixture.Service.Preview = new([], [], [])
        {
            Success = true,
            IsComplete = false,
            StandardOutput = "unrecognized preview output\n",
            StandardError = "source scope could not be qualified\n",
            Warnings = ["No qualified template source."]
        };
        await fixture.Controller.OpenAsync();
        FlushBindings(fixture.Panel);

        Assert.Multiple(() =>
        {
            Assert.That(fixture.Control<Button>("ApplyWorkspaceUpdateButton").IsEnabled, Is.False);
            Assert.That(fixture.Control<TextBox>("PreviewStdoutText").Text, Is.EqualTo(fixture.Service.Preview.StandardOutput));
            Assert.That(fixture.Control<TextBox>("PreviewStderrText").Text, Is.EqualTo(fixture.Service.Preview.StandardError));
            Assert.That(fixture.Control<TextBox>("PreviewWarningsText").Text, Does.Contain("No qualified template source."));
            Assert.That(fixture.Control<TextBlock>("PreviewCompletenessText").Text, Does.Contain("do not mean no changes"));
        });
        await fixture.Controller.ApplyAsync();
        Assert.That(fixture.Service.ApplyCount, Is.Zero);
        Assert.That(fixture.Panel.CurrentState, Is.EqualTo(WorkspaceUpgradeSummaryPanelState.Failed));
    }

    [TestCase("0.12.0")]
    [TestCase("0.13.1")]
    [TestCase("1.4.0")]
    [TestCase("2.0.0")]
    public async Task RealPanel_CompletePreviewWaitsForExplicitButtonApproval_OnlySuccessResolves(string version)
    {
        using var fixture = new PanelFixture(version);
        await fixture.Store.SavePendingAsync(fixture.WorkspaceDirectory, version);
        await fixture.Controller.OpenAsync();
        FlushBindings(fixture.Panel);
        var apply = fixture.Control<Button>("ApplyWorkspaceUpdateButton");
        Assert.Multiple(() =>
        {
            Assert.That(apply.IsEnabled, Is.True);
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
            Assert.That(fixture.Service.RecoverCount, Is.Zero);
            Assert.That(fixture.Panel.PreviewRuntime, Does.Contain(version).And.Contain(fixture.Candidate.ExecutablePath));
        });
        Assert.That((await fixture.ReadPendingAsync()).IsPending, Is.True);

        // Exercise the real XAML click handler, not just the controller.
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        FlushBindings(fixture.Panel);

        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.ApplyCount, Is.EqualTo(1));
            Assert.That(fixture.Service.AppliedCandidate, Is.SameAs(fixture.Candidate));
            Assert.That(fixture.Panel.IsSucceeded, Is.True);
            Assert.That(apply.Visibility, Is.EqualTo(Visibility.Collapsed));
            Assert.That(fixture.Control<Button>("DismissButton").Content, Is.EqualTo("Close"));
        });
        Assert.That((await fixture.ReadPendingAsync()).IsPending, Is.False);
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(fixture.Service.ApplyCount, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PreviewWithoutSuccessOrCompleteness_NeverEnablesApproval(bool success)
    {
        using var fixture = new PanelFixture("1.4.0");
        fixture.Service.Preview = new([], [], []) { Success = success, IsComplete = !success };
        await fixture.Controller.OpenAsync();
        Assert.That(fixture.Panel.IsApplyButtonEnabled, Is.False);
        await fixture.Controller.ApplyAsync();
        Assert.That(fixture.Service.ApplyCount, Is.Zero);
    }

    [Test]
    public async Task ChangedRuntimeAfterPreview_DoesNotSubstituteOrApply()
    {
        using var fixture = new PanelFixture("1.4.0");
        await fixture.Store.SavePendingAsync(fixture.WorkspaceDirectory, "1.4.0");
        await fixture.Controller.OpenAsync();
        fixture.RuntimeCurrent = false;
        await fixture.Controller.ApplyAsync();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
            Assert.That(fixture.Panel.ErrorMessage, Does.Contain(SquadRuntimeBinding.StaleMessage));
            Assert.That(fixture.Panel.IsApplyButtonEnabled, Is.False);
        });
        Assert.That((await fixture.ReadPendingAsync()).IsPending, Is.True);
    }

    [Test]
    public async Task ReplacedDisplayedPreview_CannotApproveTheOriginalServicePreview()
    {
        using var fixture = new PanelFixture("1.4.0");
        await fixture.Controller.OpenAsync();
        fixture.Panel.DryRunResult = new(["other-file.txt"], [], []) { IsComplete = true };
        await fixture.Controller.ApplyAsync();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
            Assert.That(fixture.Panel.ErrorMessage, Does.Contain("complete current preview"));
        });
    }

    [Test]
    public async Task MissingSelectedCli_ShowsGuidanceWithoutPreviewOrFallback()
    {
        using var fixture = new PanelFixture("1.4.0");
        var panel = new WorkspaceUpgradeSummaryPanel();
        await fixture.CreateController(panel, candidate: null).OpenAsync();
        Assert.Multiple(() =>
        {
            Assert.That(panel.ErrorMessage, Does.Contain("No fallback CLI is authorized"));
            Assert.That(panel.IsApplyButtonEnabled, Is.False);
            Assert.That(fixture.Service.PreviewCount, Is.Zero);
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
        });
    }

    [Test]
    public async Task RecoveryWithoutKnownVersion_StillPersistsPendingAndRequiresNewPreview()
    {
        using var fixture = new PanelFixture("2.0.0");
        fixture.Service.Recovery = new("failed", "Restore requires approval.", true, "journal.json", OperationA);
        var panel = new WorkspaceUpgradeSummaryPanel();
        var controller = new WorkspaceUpgradeSummaryController(panel, fixture.Service, fixture.Store,
            fixture.WorkspaceDirectory, null, null, () => false, () => true);
        await controller.OpenAsync();
        Assert.That(fixture.Service.RecoverCount, Is.Zero);
        await controller.RecoverAsync();
        var pending = await fixture.ReadPendingAsync();
        Assert.Multiple(() =>
        {
            Assert.That(pending.IsPending, Is.True);
            Assert.That(pending.RecordedCliVersion, Is.Null);
            Assert.That(pending.ResolvedAt, Is.Null);
            Assert.That(panel.IsRecovered, Is.True);
            Assert.That(panel.IsApplyButtonEnabled, Is.False);
            Assert.That(fixture.Service.PreviewCount, Is.Zero);
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FailedApplyWithoutJournal_ConsumesApprovalAndRetainsPending(bool throws)
    {
        using var fixture = new PanelFixture("1.4.0");
        fixture.Service.ThrowOnApply = throws;
        fixture.Service.ApplyResult = new(false, false, "preflight failed", [], [], []);
        await fixture.Controller.OpenAsync();
        await fixture.Controller.ApplyAsync();
        Assert.That((await fixture.ReadPendingAsync()).IsPending, Is.True);
        Assert.That(fixture.Panel.IsApplyButtonEnabled, Is.False);
        await fixture.Controller.ApplyAsync();
        Assert.That(fixture.Service.ApplyCount, Is.EqualTo(1));
    }

    [Test]
    public async Task PendingTargetMismatch_DoesNotPreviewApplyOrResolve()
    {
        using var fixture = new PanelFixture("2.0.0", targetVersion: "0.12.0");
        await fixture.Store.SavePendingAsync(fixture.WorkspaceDirectory, "0.12.0");
        await fixture.Controller.OpenAsync();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.PreviewCount, Is.Zero);
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
            Assert.That(fixture.Panel.ErrorMessage, Does.Contain("Select the intended CLI"));
        });
        Assert.That((await fixture.ReadPendingAsync()).RecordedCliVersion, Is.EqualTo("0.12.0"));
    }

    [TestCase("0.12.0")]
    [TestCase("1.4.0")]
    [TestCase("2.0.0")]
    public async Task FailureAndReopen_ShowDurableStageWithoutRetry_RecoveryRetainsPending(string version)
    {
        using var fixture = new PanelFixture(version);
        fixture.Service.ApplyResult = new(false, true, "interrupted", ["partial.txt"], [], []);
        fixture.Service.RecoveryAfterApply = new("failed", "Explicit recovery is required.", true, "journal.json", OperationA);
        await fixture.Controller.OpenAsync();
        await fixture.Controller.ApplyAsync();
        var pending = await fixture.ReadPendingAsync();
        Assert.That(pending.IsPending, Is.True);
        Assert.That(fixture.Panel.CurrentState, Is.EqualTo(WorkspaceUpgradeSummaryPanelState.RecoveryRequired));

        var reopened = new WorkspaceUpgradeSummaryPanel();
        // Recovery must remain accessible even when the original CLI is no longer available.
        var controller = fixture.CreateController(reopened, candidate: null);
        reopened.RecoveryRequested = controller.RecoverAsync;
        await controller.OpenAsync();
        FlushBindings(reopened);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.PreviewCount, Is.EqualTo(1));
            Assert.That(fixture.Service.ApplyCount, Is.EqualTo(1));
            Assert.That(fixture.Service.RecoverCount, Is.Zero);
            Assert.That(((TextBlock)reopened.FindName("RecoveryStageText")).Text, Is.EqualTo("failed"));
            Assert.That(((Button)reopened.FindName("ApplyWorkspaceUpdateButton")).Visibility, Is.EqualTo(Visibility.Collapsed));
            Assert.That(((Button)reopened.FindName("RecoverWorkspaceButton")).IsEnabled, Is.True);
        });
        Assert.That(await fixture.ReadPendingAsync(), Is.EqualTo(pending), "Read-only reopening must preserve the durable record.");
        ((Button)reopened.FindName("RecoverWorkspaceButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        FlushBindings(reopened);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.RecoverCount, Is.EqualTo(1));
            Assert.That(fixture.Service.ApplyCount, Is.EqualTo(1));
            Assert.That(fixture.Service.PreviewCount, Is.EqualTo(1));
            Assert.That(reopened.IsSucceeded, Is.False);
            Assert.That(reopened.IsRecovered, Is.True);
            Assert.That(reopened.RecoveryStage, Is.EqualTo("Recovered"));
            Assert.That(reopened.PanelTitle, Is.EqualTo("Workspace Recovery Complete"));
            Assert.That(reopened.StateMessage, Does.Contain("not an upgrade"));
            Assert.That(reopened.IsApplyButtonEnabled, Is.False);
        });
        Assert.That((await fixture.ReadPendingAsync()).IsPending, Is.True);
        ((Button)reopened.FindName("ApplyWorkspaceUpdateButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ((Button)reopened.FindName("RecoverWorkspaceButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(fixture.Service.RecoverCount, Is.EqualTo(1));
        Assert.That(fixture.Service.ApplyCount, Is.EqualTo(1));
        var newPanel = new WorkspaceUpgradeSummaryPanel();
        await fixture.CreateController(newPanel, fixture.Candidate).OpenAsync();
        Assert.That(fixture.Service.PreviewCount, Is.EqualTo(2), "Only a new panel session may request a new preview after recovery.");
        Assert.That(fixture.Service.ApplyCount, Is.EqualTo(1));
        Assert.That((await fixture.ReadPendingAsync()).IsPending, Is.True);
        Assert.That((await fixture.ReadPendingAsync()).ResolvedAt, Is.Null);
    }

    [Test]
    public async Task UnrecoverableJournalOrReadFailure_NeverFallsThroughToPreview()
    {
        using var fixture = new PanelFixture("2.0.0");
        fixture.Service.Recovery = new("unknown", "Inspect the journal manually.", false, "journal.json", OperationA);
        await fixture.Controller.OpenAsync();
        FlushBindings(fixture.Panel);
        Assert.That(fixture.Control<Button>("RecoverWorkspaceButton").IsEnabled, Is.False);
        Assert.That(fixture.Service.PreviewCount, Is.Zero);
        fixture.Service.ThrowOnRecoveryRead = true;
        var panel = new WorkspaceUpgradeSummaryPanel();
        await fixture.CreateController(panel, fixture.Candidate).OpenAsync();
        Assert.Multiple(() =>
        {
            Assert.That(panel.ErrorMessage, Does.Contain("journal unreadable"));
            Assert.That(panel.IsApplyButtonEnabled, Is.False);
            Assert.That(fixture.Service.PreviewCount, Is.Zero);
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
        });
    }

    [Test]
    public async Task FailedRecovery_PreservesPendingAndDoesNotRetryAnyCommand()
    {
        using var fixture = new PanelFixture("2.0.0");
        fixture.Service.Recovery = new("failed", "Restore requires approval.", true, "journal.json", OperationA);
        fixture.Service.RecoverResult = new(false, true, "restore failed", [], [], []);
        await fixture.Controller.OpenAsync();
        await fixture.Controller.RecoverAsync();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Panel.ErrorMessage, Does.Contain("restore failed"));
            Assert.That(fixture.Panel.IsSucceeded, Is.False);
            Assert.That(fixture.Panel.RecoveryStage, Is.EqualTo("failed"));
            Assert.That(fixture.Service.RecoverCount, Is.EqualTo(1));
            Assert.That(fixture.Service.PreviewCount, Is.Zero);
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
        });
        Assert.That((await fixture.ReadPendingAsync()).IsPending, Is.True);
    }

    [Test]
    public async Task ApplySuccessFlagAlone_DoesNotClaimRecoverySucceeded()
    {
        using var fixture = new PanelFixture("2.0.0");
        fixture.Service.Recovery = new("failed", "Restore requires approval.", true, "journal.json", OperationA);
        fixture.Service.RecoverResult = new(true, false, "", [], [], []);
        await fixture.Controller.OpenAsync();
        await fixture.Controller.RecoverAsync();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Panel.IsRecovered, Is.False);
            Assert.That(fixture.Panel.IsSucceeded, Is.False);
            Assert.That(fixture.Panel.ErrorMessage, Does.Contain("Recovery was not completed"));
            Assert.That(fixture.Panel.IsApplyButtonEnabled, Is.False);
        });
        Assert.That((await fixture.ReadPendingAsync()).IsPending, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task EmptyPreview_IsExplicitAboutCompleteness(bool complete)
    {
        using var fixture = new PanelFixture("0.12.0");
        fixture.Service.Preview = new([], [], []) { IsComplete = complete, ErrorMessage = " " };
        await fixture.Controller.OpenAsync();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Panel.IsApplyButtonEnabled, Is.EqualTo(complete));
            Assert.That(fixture.Panel.PreviewCompleteness, Does.Contain(
                complete ? "no workspace file changes" : "do not mean no changes"));
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
            if (!complete)
                Assert.That(fixture.Panel.ErrorMessage, Does.Contain("No apply is authorized"));
        });
    }

    [Test]
    public async Task StaleRecoveryApproval_RefreshesNewOperationWithoutMutation_RequiresAnotherClick()
    {
        using var fixture = new PanelFixture("2.0.0");
        fixture.Service.Recovery = new("Applying", "Interrupted operation A.", true, "journal.json", OperationA);
        await fixture.Controller.OpenAsync();
        var pending = await fixture.ReadPendingAsync();
        fixture.Service.Recovery = new("Applying", "Interrupted operation B.", true, "journal.json", OperationB);
        FlushBindings(fixture.Panel);
        var recover = fixture.Control<Button>("RecoverWorkspaceButton");

        recover.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        FlushBindings(fixture.Panel);

        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.RecoverCount, Is.Zero);
            Assert.That(fixture.Service.PreviewCount, Is.Zero);
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
            Assert.That(fixture.Panel.RecoveryState?.OperationId, Is.EqualTo(OperationB));
            Assert.That(fixture.Control<TextBox>("RecoveryOperationIdText").Text, Is.EqualTo(OperationB));
            Assert.That(fixture.Panel.RecoveryMessage, Does.Contain("operation B"));
            Assert.That(fixture.Panel.ErrorMessage, Does.Contain("operation changed"));
            Assert.That(fixture.Panel.IsRecoveryButtonEnabled, Is.True);
            Assert.That(fixture.Panel.IsApplyButtonEnabled, Is.False);
            Assert.That(fixture.Controller.IsBusy, Is.False);
        });
        Assert.That(await fixture.ReadPendingAsync(), Is.EqualTo(pending),
            "A stale approval must not even write pending state for the replacement operation.");

        recover.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        FlushBindings(fixture.Panel);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.RecoverCount, Is.EqualTo(1));
            Assert.That(fixture.Service.RecoveredOperationId, Is.EqualTo(OperationB));
            Assert.That(fixture.Panel.IsRecovered, Is.True);
        });
        Assert.That((await fixture.ReadPendingAsync()).IsPending, Is.True);
    }

    [Test]
    public async Task DisappearedRecoveryOperation_DoesNotMutateOrAuthorizePreview()
    {
        using var fixture = new PanelFixture("2.0.0");
        fixture.Service.Recovery = new("Applying", "Interrupted operation A.", true, "journal.json", OperationA);
        await fixture.Controller.OpenAsync();
        var pending = await fixture.ReadPendingAsync();
        fixture.Service.Recovery = null;
        await fixture.Controller.RecoverAsync();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.RecoverCount, Is.Zero);
            Assert.That(fixture.Service.PreviewCount, Is.Zero);
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
            Assert.That(fixture.Panel.RecoveryState, Is.Null);
            Assert.That(fixture.Panel.ErrorMessage, Does.Contain("operation changed"));
            Assert.That(fixture.Panel.IsRecoveryButtonEnabled, Is.False);
            Assert.That(fixture.Panel.IsApplyButtonEnabled, Is.False);
        });
        Assert.That(await fixture.ReadPendingAsync(), Is.EqualTo(pending));
    }

    [TestCase("")]
    [TestCase(" ")]
    public async Task MissingRecoveryIdentity_CannotAuthorizeRestoration(string operationId)
    {
        using var fixture = new PanelFixture("2.0.0");
        fixture.Service.Recovery = new("Applying", "Missing identity.", true, "journal.json", operationId);
        await fixture.Controller.OpenAsync();
        Assert.That(fixture.Panel.IsRecoveryButtonEnabled, Is.False);
        await fixture.Controller.RecoverAsync();
        Assert.That(fixture.Service.RecoverCount, Is.Zero);
        Assert.That(fixture.Panel.ErrorMessage, Does.Contain("approval of the displayed"));
        Assert.That((await fixture.ReadPendingAsync()).IsPending, Is.False);
    }

    [Test]
    public async Task PreviewInFlight_RemainsBusyEvenIfPresentationChanges()
    {
        using var fixture = new PanelFixture("0.12.0");
        var preview = new TaskCompletionSource<WorkspaceUpgradeDryRunResult>();
        fixture.Service.PreviewTask = preview.Task;
        var opening = fixture.Controller.OpenAsync();
        Assert.That(fixture.Controller.IsBusy, Is.True);
        fixture.Panel.CurrentState = WorkspaceUpgradeSummaryPanelState.Failed;
        Assert.That(fixture.Controller.IsBusy, Is.True, "Window closing must observe operation state, not just presentation.");
        Assert.ThrowsAsync<InvalidOperationException>(async () => { await fixture.Controller.ApplyAsync(); });
        Assert.ThrowsAsync<InvalidOperationException>(async () => await fixture.Controller.RecoverAsync());
        Assert.ThrowsAsync<InvalidOperationException>(async () => await fixture.Controller.DeferAsync());
        preview.SetResult(fixture.Service.Preview);
        await opening;
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Controller.IsBusy, Is.False);
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
            Assert.That(fixture.Service.RecoverCount, Is.Zero);
        });
    }

    [Test]
    public async Task DeveloperButtonSimulation_ExplicitlyCompleteAndUsesOnlyFakeService()
    {
        var serviceType = typeof(ProductionApp::SquadDash.MainWindow).GetNestedType(
            "SimulatedButtonFlowUpgradeService", System.Reflection.BindingFlags.NonPublic)!;
        var service = (IWorkspaceUpgradeService)Activator.CreateInstance(serviceType, nonPublic: true)!;
        using var fixture = new PanelFixture("0.12.0");
        var panel = new WorkspaceUpgradeSummaryPanel
        {
            DryRunResult = await service.DryRunAsync(fixture.Candidate, fixture.WorkspaceDirectory)
        };
        panel.SetApplyAvailability(true);
        panel.ApplyWorkspaceUpdateRequested = async () =>
        {
            var result = await service.UpgradeAsync(fixture.Candidate, fixture.WorkspaceDirectory);
            Assert.That(result.Success, Is.True);
            panel.CurrentState = WorkspaceUpgradeSummaryPanelState.Succeeded;
        };
        FlushBindings(panel);
        var apply = (Button)panel.FindName("ApplyWorkspaceUpdateButton");
        Assert.That(apply.IsEnabled, Is.True);
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(panel.IsSucceeded, Is.True);
        Assert.That(Directory.EnumerateFileSystemEntries(fixture.WorkspaceDirectory), Is.Empty);
        Assert.That(fixture.Service.ApplyCount, Is.Zero);
    }

    [Test]
    public async Task LaterAfterRuntimeChange_PreservesOriginalPendingTargetWithoutCommands()
    {
        using var fixture = new PanelFixture("0.12.0");
        await fixture.Store.SavePendingAsync(fixture.WorkspaceDirectory, "0.12.0");
        var pending = await fixture.ReadPendingAsync();
        await fixture.Controller.OpenAsync();
        fixture.RuntimeCurrent = false;
        await fixture.Controller.DeferAsync();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.ApplyCount, Is.Zero);
            Assert.That(fixture.Service.RecoverCount, Is.Zero);
            Assert.That(fixture.Service.PreviewCount, Is.EqualTo(1));
        });
        Assert.That(await fixture.ReadPendingAsync(), Is.EqualTo(pending));
    }

    private static void FlushBindings(WorkspaceUpgradeSummaryPanel panel) =>
        panel.Dispatcher.Invoke(DispatcherPriority.DataBind, new Action(() => { }));

    private sealed class PanelFixture : IDisposable
    {
        private readonly TestWorkspace _workspace = new();
        private readonly string _settingsPath;
        private readonly string _targetVersion;

        public PanelFixture(string version, string? targetVersion = null)
        {
            _targetVersion = targetVersion ?? version;
            WorkspaceDirectory = _workspace.GetPath("repo");
            Directory.CreateDirectory(WorkspaceDirectory);
            _settingsPath = _workspace.GetPath("settings", "settings.json");
            Store = new WorkspacePendingUpgradeStore(new ApplicationSettingsStore(_settingsPath));
            Candidate = new(CliSelectionMode.CustomPath, CliInstallSource.NativeOther, CliRuntimeType.NativeExecutable,
                _workspace.GetPath("never-run-squad.exe"), null, version, true, CliCapabilityStatus.Supported,
                null, new CliUpdateInstruction(null, false, null, null));
            Controller = CreateController(Panel, Candidate);
            Panel.ApplyWorkspaceUpdateRequested = async () => { await Controller.ApplyAsync(); };
            Panel.RecoveryRequested = Controller.RecoverAsync;
            Panel.LaterRequested = Controller.DeferAsync;
        }

        public string WorkspaceDirectory { get; }
        public bool RuntimeCurrent { get; set; } = true;
        public WorkspaceUpgradeSummaryPanel Panel { get; } = new();
        public WorkspacePendingUpgradeStore Store { get; }
        public RecordingUpgradeService Service { get; } = new();
        public ResolvedCliCandidate Candidate { get; }
        public WorkspaceUpgradeSummaryController Controller { get; }
        public T Control<T>(string name) where T : FrameworkElement => (T)Panel.FindName(name);
        public Task<WorkspacePendingUpgradeState> ReadPendingAsync() =>
            new WorkspacePendingUpgradeStore(new ApplicationSettingsStore(_settingsPath)).GetAsync(WorkspaceDirectory);
        public WorkspaceUpgradeSummaryController CreateController(WorkspaceUpgradeSummaryPanel panel, ResolvedCliCandidate? candidate) =>
            new(panel, Service, Store, WorkspaceDirectory, candidate, _targetVersion, () => RuntimeCurrent, () => true);
        public void Dispose() => _workspace.Dispose();
    }

    private sealed class RecordingUpgradeService : IWorkspaceUpgradeService
    {
        public WorkspaceUpgradeDryRunResult Preview { get; set; } = new(["template.txt"], [], []) { IsComplete = true };
        public Task<WorkspaceUpgradeDryRunResult>? PreviewTask { get; set; }
        public WorkspaceUpgradeResult ApplyResult { get; set; } = new(true, false, null, ["template.txt"], [], []);
        public WorkspaceUpgradeResult RecoverResult { get; set; } = new(false, false, null, [], [], [])
        {
            RecoveryState = new("Recovered", "Original workspace files restored.", false, "journal.json", OperationA)
        };
        public WorkspaceUpgradeRecoveryState? Recovery { get; set; }
        public WorkspaceUpgradeRecoveryState? RecoveryAfterApply { get; set; }
        public bool ThrowOnRecoveryRead { get; set; }
        public bool ThrowOnApply { get; set; }
        public int PreviewCount { get; private set; }
        public int ApplyCount { get; private set; }
        public int RecoverCount { get; private set; }
        public string? RecoveredOperationId { get; private set; }
        public ResolvedCliCandidate? AppliedCandidate { get; private set; }
        public Task<WorkspaceUpgradeDryRunResult> DryRunAsync(ResolvedCliCandidate candidate, string workspaceDir)
        {
            PreviewCount++;
            return PreviewTask ?? Task.FromResult(Preview);
        }
        public Task<WorkspaceUpgradeResult> UpgradeAsync(ResolvedCliCandidate candidate, string workspaceDir)
        {
            ApplyCount++;
            AppliedCandidate = candidate;
            Recovery = RecoveryAfterApply;
            if (ThrowOnApply)
                throw new IOException("apply failed");
            return Task.FromResult(ApplyResult);
        }
        public Task<WorkspaceUpgradeRecoveryState?> GetRecoveryStateAsync(string workspaceDir) =>
            ThrowOnRecoveryRead ? throw new IOException("journal unreadable") : Task.FromResult(Recovery);
        public Task<WorkspaceUpgradeResult> RecoverAsync(string workspaceDir, string expectedOperationId)
        {
            RecoverCount++;
            RecoveredOperationId = expectedOperationId;
            Assert.That(expectedOperationId, Is.EqualTo(Recovery?.OperationId));
            if (RecoverResult.RecoverySucceeded)
            {
                Recovery = null;
                return Task.FromResult(RecoverResult with
                {
                    RecoveryState = RecoverResult.RecoveryState! with { OperationId = expectedOperationId }
                });
            }
            return Task.FromResult(RecoverResult);
        }
    }
}
