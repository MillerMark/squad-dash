extern alias ProductionApp;

using System;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Production = ProductionApp::SquadDash;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceUpgradeUiRegressionTests
{
    [Test, Apartment(System.Threading.ApartmentState.STA), NonParallelizable]
    public void RecoveryDiagnosticsBindRawReadOnlyOutputAndNotifyOnReopen()
    {
        var panel = new Production.WorkspaceUpgradeSummaryPanel();
        panel.RecoveryState = new("Applying", "Interrupted operation", true, @"C:\fixture\journal.json",
            "11111111111111111111111111111111")
        {
            CandidateIdentity = "captured candidate identity",
            StandardOutput = "raw stdout\r\npartial",
            StandardError = "raw stderr\r\n",
            Warnings = ["raw warning"]
        };
        panel.CurrentState = Production.WorkspaceUpgradeSummaryPanelState.RecoveryRequired;
        panel.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        foreach (var (name, expected) in new[]
        {
            ("RecoveryOperationIdText", "11111111111111111111111111111111"),
            ("RecoveryStdoutText", "raw stdout\r\npartial"),
            ("RecoveryStderrText", "raw stderr\r\n"),
            ("RecoveryWarningsText", "raw warning")
        })
        {
            var box = (System.Windows.Controls.TextBox)panel.FindName(name);
            box.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)!.UpdateTarget();
            Assert.That(box.Text, Is.EqualTo(expected));
            Assert.That(box.IsReadOnly, Is.True);
        }
        Assert.That(panel.RecoveryCandidateIdentity, Is.EqualTo("captured candidate identity"));
        Assert.That(panel.IsApplyButtonEnabled, Is.False);
        Assert.That(panel.IsDryRunSummaryVisible, Is.False);
        panel.RecoveryState = panel.RecoveryState with { StandardOutput = "reopened diagnostics" };
        panel.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var stdout = (System.Windows.Controls.TextBox)panel.FindName("RecoveryStdoutText");
        Assert.That(stdout.Text, Is.EqualTo("reopened diagnostics"));
    }

    [Test, Apartment(System.Threading.ApartmentState.STA), NonParallelizable]
    public void RecoveryActions_RemainReachableAtMinimumWindowSizeWithLongDiagnostics()
    {
        var longText = string.Join(Environment.NewLine, Enumerable.Repeat(
            "Long retained diagnostic and CLI identity detail that must wrap inside the recovery viewport.", 120));
        var panel = new Production.WorkspaceUpgradeSummaryPanel
        {
            RecoveryState = new("Applying", longText, true, longText, "11111111111111111111111111111111")
            {
                CandidateIdentity = longText,
                StandardOutput = longText,
                StandardError = longText,
                Warnings = [longText]
            },
            CurrentState = Production.WorkspaceUpgradeSummaryPanelState.RecoveryRequired,
            ErrorMessage = longText
        };
        panel.SetApplyAvailability(false, longText);
        var recoveryClicks = 0;
        panel.RecoveryRequested = () => { recoveryClicks++; return Task.CompletedTask; };
        var window = new System.Windows.Window
        {
            Width = 680, MinWidth = 680, Height = 500, MinHeight = 500,
            ShowActivated = false, ShowInTaskbar = false, Content = panel
        };
        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var recover = (System.Windows.Controls.Button)panel.FindName("RecoverWorkspaceButton");
            var dismiss = (System.Windows.Controls.Button)panel.FindName("DismissButton");
            var details = (System.Windows.Controls.ScrollViewer)panel.FindName("SummaryDetailsScrollViewer");
            var originalPosition = recover.TranslatePoint(new System.Windows.Point(), panel);
            Assert.Multiple(() =>
            {
                Assert.That(window.ActualWidth, Is.EqualTo(680).Within(1));
                Assert.That(window.ActualHeight, Is.EqualTo(500).Within(1));
                Assert.That(details.ViewportHeight, Is.GreaterThan(0));
                Assert.That(details.ScrollableHeight, Is.GreaterThan(0));
                Assert.That(details.IsAncestorOf(recover), Is.False);
                Assert.That(details.IsAncestorOf(dismiss), Is.False);
            });
            foreach (var scrollToEnd in new[] { false, true })
            {
                if (scrollToEnd)
                {
                    details.ScrollToEnd();
                    window.UpdateLayout();
                }
                foreach (var button in new[] { recover, dismiss })
                {
                    var bounds = button.TransformToAncestor(panel).TransformBounds(
                        new System.Windows.Rect(button.RenderSize));
                    Assert.That(button.IsVisible && button.IsEnabled, Is.True);
                    Assert.That(button.ActualHeight, Is.GreaterThan(0));
                    Assert.That(new System.Windows.Rect(panel.RenderSize).Contains(bounds), Is.True,
                        $"{button.Name} must remain entirely within the window's client content.");
                    var center = button.TranslatePoint(new System.Windows.Point(
                        button.ActualWidth / 2, button.ActualHeight / 2), panel);
                    var hit = panel.InputHitTest(center) as System.Windows.DependencyObject;
                    Assert.That(hit is not null && (ReferenceEquals(hit, button) || button.IsAncestorOf(hit)), Is.True,
                        $"{button.Name} must not be clipped or covered by overflowing details.");
                }
                Assert.That(recover.TranslatePoint(new System.Windows.Point(), panel), Is.EqualTo(originalPosition));
            }
            recover.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.That(recoveryClicks, Is.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void PersonalSquad_MenuWiresOnlyLegacyActionsThroughGuardedBridge() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var menu = ExtractMethod(source, "private void RefreshSidebar()");
        var action = ExtractMethod(source, "private async Task RunPersonalSquadActionAsync(");
        var availability = ExtractMethod(source, "private void RefreshPersonalSquadMenu()");
        Assert.Multiple(() => {
            Assert.That(menu, Does.Contain("WorkspaceMenuItem.Items.Add(_personalSquadMenuItem)"));
            Assert.That(menu, Does.Contain("Header = \"_List Agents\"").And.Contain("Header = \"_Initialize\""));
            Assert.That(menu, Does.Contain("RunPersonalSquadActionAsync(initialize: false)"));
            Assert.That(menu, Does.Contain("RunPersonalSquadActionAsync(initialize: true)"));
            Assert.That(action, Does.Contain("WorkstreamReviewSession.ThrowIfProviderExecutionForbidden()"));
            Assert.That(action, Does.Contain("PersonalSquadPresentation.UnavailableReason(_squadCliAdapter.RuntimeBinding)"));
            Assert.That(action, Does.Contain("await _bridge.ListPersonalAgentsAsync()"));
            Assert.That(action, Does.Contain("await _bridge.InitPersonalSquadAsync()"));
            Assert.That(action, Does.Contain("HandlePersonalError("));
            Assert.That(availability, Does.Contain("PersonalSquadPresentation.IsAvailable(_squadCliAdapter.RuntimeBinding)"));
            Assert.That(availability, Does.Contain("available ? Visibility.Visible : Visibility.Collapsed"));
            Assert.That(availability, Does.Contain("available && !WorkstreamReviewSession.IsActive"));
        });
    }

    [Test]
    public void PersonalSquad_RefreshesOnSelectionInvalidationAndInstallationPublication() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var selection = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.RuntimeCompatibility.cs"));
        Assert.Multiple(() => {
            Assert.That(selection.IndexOf("RefreshPersonalSquadMenu()", StringComparison.Ordinal),
                Is.GreaterThan(selection.IndexOf("BeginRuntimeRefresh(workspaceDirectory)", StringComparison.Ordinal)));
            Assert.That(selection.IndexOf("RefreshPersonalSquadMenu()", StringComparison.Ordinal),
                Is.LessThan(selection.IndexOf("RefreshInstallationState()", StringComparison.Ordinal)));
            Assert.That(ExtractMethod(source, "private void UpdateInteractiveControlState("),
                Does.Contain("RefreshPersonalSquadMenu()"));
            Assert.That(ExtractMethod(source, "private void ApplyInstallationStateRefresh("),
                Does.Contain("UpdateInteractiveControlState()"));
            Assert.That(ExtractMethod(source, "private void ClearWorkspaceMenuFileItems()"),
                Does.Contain("_personalSquadMenuItem = null"));
        });
    }

    [Test]
    public void PersonalSquad_ResponseRoutingGatesGuidanceAndRetainsFailureReason() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var start = source.IndexOf("case \"personal_agents_listed\":", StringComparison.Ordinal);
        var end = source.IndexOf("break;", start, StringComparison.Ordinal);
        var routing = source[start..end];
        Assert.Multiple(() => {
            Assert.That(routing, Does.Contain("PersonalSquadPresentation.ForCurrentRuntime(evt, _squadCliAdapter.RuntimeBinding)"));
            Assert.That(routing, Does.Contain("HandlePersonalAgentsListed(personalEvent)"));
            Assert.That(routing, Does.Contain("HandlePersonalInitDone(personalEvent)"));
            Assert.That(routing, Does.Contain("HandlePersonalError(personalEvent)"));
            Assert.That(ExtractMethod(source, "private void HandlePersonalError("),
                Does.Contain("evt.Message").And.Not.Contain("Initialize"));
            Assert.That(ExtractMethod(source, "private void HandlePersonalAgentsListed("),
                Does.Not.Contain("Initialize to add agents"));
        });
    }

    [Test]
    public void UpgradeFailure_RefreshesInvalidatedRuntimeBeforeReturning() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var block = ExtractMethod(source, "private async Task OpenWorkspaceUpgradeSummaryAsync()");
        Assert.Multiple(() => {
            Assert.That(block, Does.Contain("_squadCliAdapter.RuntimeBinding is null"));
            Assert.That(block, Does.Contain("ReferenceEquals(workspace, _currentWorkspace)"));
            Assert.That(block, Does.Contain("await RefreshInstallationStateAndHandleErrorsAsync()"));
            Assert.That(block, Does.Contain("SetApplyAvailability(false, SquadRuntimeBinding.StaleMessage)"));
            Assert.That(block, Does.Contain("await controller.ApplyAsync()"));
        });
    }

    [Test]
    public void WorkspaceNeedAndOpening_DoNotPromoteCliDiscoveryOrSubstituteCandidate()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var changed = ExtractMethod(source, "private async Task CompleteCliChangeAsync(");
        var entry = ExtractMethod(source, "private bool ShouldShowWorkspaceUpgradeEntryPoint()");
        var target = ExtractMethod(source, "private string? GetWorkspaceUpgradeVersionForMenu()");
        var open = ExtractMethod(source, "private async Task OpenWorkspaceUpgradeSummaryAsync()");
        Assert.Multiple(() =>
        {
            Assert.That(changed, Does.Not.Contain("SavePendingAsync").And.Not.Contain("SaveResolvedAsync"));
            Assert.That(entry, Does.Not.Contain("IsNewerSquadVersion").And.Not.Contain("SquadVersion"));
            Assert.That(target, Does.Not.Contain("LatestSquadVersion"));
            Assert.That(open, Does.Contain("var candidate = runtime?.Candidate"));
            Assert.That(open, Does.Not.Contain("LastResolvedCandidate").And.Not.Contain("ResolveAsync("));
            Assert.That(open, Does.Contain("await controller.OpenAsync()"));
            Assert.That(open, Does.Contain("panel.RecoveryRequested = async ()"));
            Assert.That(open, Does.Contain("await controller.RecoverAsync()"));
            Assert.That(open, Does.Contain("OpenWorkspaceUpgradeFilePreviewAsync("));
        });
    }

    [Test]
    public void WorkspaceReview_IsIndependentOfPendingVersionAndRuntimeAvailability()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var entry = ExtractMethod(source, "private bool ShouldShowWorkspaceUpgradeEntryPoint()");
        var workspaceMenu = ExtractMethod(source, "private void WorkspaceTitleText_MouseRightButtonUp(");
        var versionMenu = ExtractMethod(source, "private async Task ShowVersionContextMenuAsync(");
        var badge = ExtractMethod(source, "private void UpdateSquadUpdateBadge()");
        Assert.Multiple(() =>
        {
            Assert.That(entry, Does.Contain("_workspacePendingUpgradeState.IsPending || Directory.Exists(_currentWorkspace.SquadFolderPath)"));
            Assert.That(workspaceMenu, Does.Contain("Review workspace files / recovery..."));
            Assert.That(workspaceMenu, Does.Contain("await OpenWorkspaceUpgradeSummaryAsync()"));
            Assert.That(workspaceMenu, Does.Not.Contain("_squadCliAdapter.RuntimeBinding").And.Not.Contain("SquadVersion"));
            Assert.That(versionMenu, Does.Not.Contain("ShouldShowWorkspaceUpgradeEntryPoint() &&"));
            Assert.That(versionMenu, Does.Not.Contain("workspaceUpgradeItem.IsEnabled"));
            Assert.That(badge, Does.Contain("_workspacePendingUpgradeState.IsPending"));
            Assert.That(badge, Does.Not.Contain("ShouldShowWorkspaceUpgradeEntryPoint()"));
        });
    }

    [Test]
    public void RunningSummary_CannotCloseAndSimulationCannotResolveRealPending()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var open = ExtractMethod(source, "private async Task OpenWorkspaceUpgradeSummaryAsync()");
        var simulation = ExtractMethod(source, "private async void SimulateWorkspaceUpgradeButtonFlow_Click(");
        Assert.Multiple(() =>
        {
            Assert.That(open, Does.Contain("window.Closing +="));
            Assert.That(open, Does.Contain("if (!controller.IsBusy && !panel.IsRunning)").And.Contain("e.Cancel = true"));
            Assert.That(simulation, Does.Not.Contain("_workspaceUpgradeService"));
            Assert.That(simulation, Does.Not.Contain("SaveResolvedAsync").And.Not.Contain("SavePendingAsync"));
        });
    }

    [Test, Apartment(System.Threading.ApartmentState.STA), NonParallelizable]
    public async Task ProductionRecovery_RetainsPendingAcrossReopenAndRequiresFreshApproval()
    {
        using var fixture = new WorkspaceUpgradeSafetyFixture();
        var adapter = new ProductionSafetyAdapter(fixture);
        var service = adapter.NewService();
        var store = new Production.WorkspacePendingUpgradeStore(new Production.ApplicationSettingsStore(
            fixture.Storage.GetPath("settings.json")));
        var panel = new Production.WorkspaceUpgradeSummaryPanel();
        var controller = new Production.WorkspaceUpgradeSummaryController(panel, service, store,
            fixture.Workspace.RootPath, adapter.Candidate, "0.12.0", () => true, () => true);
        await controller.OpenAsync();
        Assert.That(panel.IsApplyButtonEnabled, Is.True, panel.ErrorMessage);
        fixture.Runner.ApplyResult = new(false, 1, "apply stopped", "test failure", "failed");
        await controller.ApplyAsync();
        Assert.That(panel.IsRecoveryButtonEnabled, Is.True, panel.ErrorMessage);
        var callsBeforeRecovery = fixture.Runner.Calls.Count;

        var recoveryPanel = new Production.WorkspaceUpgradeSummaryPanel();
        var restartedService = adapter.NewService();
        var recovery = new Production.WorkspaceUpgradeSummaryController(recoveryPanel, restartedService, store,
            fixture.Workspace.RootPath, null, null, () => false, () => true);
        await recovery.OpenAsync();
        await recovery.RecoverAsync();
        var pending = await store.GetAsync(fixture.Workspace.RootPath);
        Assert.Multiple(() =>
        {
            Assert.That(recoveryPanel.IsRecovered, Is.True, recoveryPanel.ErrorMessage);
            Assert.That(recoveryPanel.IsSucceeded, Is.False);
            Assert.That(recoveryPanel.RecoveryStage, Is.EqualTo("Recovered"));
            Assert.That(recoveryPanel.IsApplyButtonEnabled, Is.False);
            Assert.That(pending.IsPending, Is.True);
            Assert.That(pending.ResolvedAt, Is.Null);
            Assert.That(fixture.Runner.Calls.Count, Is.EqualTo(callsBeforeRecovery));
            Assert.That(File.ReadAllText(fixture.Workspace.GetPath(".squad", "templates", "charter.md")), Is.EqualTo("original"));
        });
        var staleApply = await service.UpgradeAsync(adapter.Candidate, fixture.Workspace.RootPath);
        Assert.That(staleApply.Success, Is.False, "Recovery must never revive the consumed service approval.");
        Assert.That(fixture.Runner.Calls.Count, Is.EqualTo(callsBeforeRecovery));

        var reopenedPanel = new Production.WorkspaceUpgradeSummaryPanel();
        var reopened = new Production.WorkspaceUpgradeSummaryController(reopenedPanel, adapter.NewService(), store,
            fixture.Workspace.RootPath, adapter.Candidate, "0.12.0", () => true, () => true);
        await reopened.OpenAsync();
        Assert.That(reopenedPanel.IsApplyButtonEnabled, Is.True, reopenedPanel.ErrorMessage);
        Assert.That(await store.GetAsync(fixture.Workspace.RootPath), Is.EqualTo(pending));
        Assert.That(fixture.Runner.Calls.Count(c => c.Name == "Apply Workspace Upgrade"), Is.EqualTo(1));
    }

    [TestCase("0.12.0")]
    [TestCase("0.13.1")]
    [TestCase("1.4.0")]
    [TestCase("2.0.0")]
    [Apartment(System.Threading.ApartmentState.STA), NonParallelizable]
    public async Task ProductionSourceUnavailable_ShowsFailureWithoutCommandsOrEmptySuccess(string version)
    {
        using var fixture = new WorkspaceUpgradeSafetyFixture();
        var adapter = new ProductionSafetyAdapter(fixture);
        var candidate = adapter.Candidate with
        {
            Version = version,
            EntryScriptPath = version == "0.12.0" ? fixture.Storage.GetPath("missing-cli.js") : adapter.Candidate.EntryScriptPath
        };
        var panel = new Production.WorkspaceUpgradeSummaryPanel();
        var store = new Production.WorkspacePendingUpgradeStore(new Production.ApplicationSettingsStore(
            fixture.Storage.GetPath("settings.json")));
        await store.SavePendingAsync(fixture.Workspace.RootPath, version);
        var controller = new Production.WorkspaceUpgradeSummaryController(panel, adapter.NewService(), store,
            fixture.Workspace.RootPath, candidate, version, () => true, () => true);
        await controller.OpenAsync();
        Assert.Multiple(() =>
        {
            Assert.That(panel.IsFailed, Is.True);
            Assert.That(panel.HasErrorMessage, Is.True);
            Assert.That(panel.IsApplyButtonEnabled, Is.False);
            Assert.That(panel.PreviewCompleteness, Does.Contain("do not mean no changes"));
            Assert.That(fixture.Runner.Calls, Is.Empty);
        });
        Assert.That((await store.GetAsync(fixture.Workspace.RootPath)).IsPending, Is.True);
    }

    [TestCase("0.12.0")]
    [TestCase("0.13.1")]
    [TestCase("1.4.0")]
    [TestCase("2.0.0")]
    public void VersionPolicy_EqualOrNewerCliAndUnselectedLatestDoNotResolvePending(string active)
    {
        Assert.Multiple(() =>
        {
            Assert.That(WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(true, " 0.12.0 ", active, "9.0.0"),
                Is.EqualTo("0.12.0"));
            Assert.That(WorkspaceUpgradeVersionPolicy.ResolveDisplayVersion(false, "0.12.0", active, "9.0.0"),
                Is.EqualTo(active));
            Assert.That(WorkspaceUpgradeVersionPolicy.HasWorkspaceUpgradeNeed(true, false), Is.True);
            Assert.That(WorkspaceUpgradeVersionPolicy.HasWorkspaceUpgradeNeed(false, true), Is.True);
            Assert.That(WorkspaceUpgradeVersionPolicy.HasWorkspaceUpgradeNeed(false, false), Is.False);
        });
    }

    [Test]
    public void StaleLoopErrors_RetainLocalCleanupWithoutSuccessPublication() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var cleanup = ExtractMethod(source, "private void HandleLoopError(");
        Assert.Multiple(() => {
            Assert.That(source, Does.Contain("HandleLoopError(evt)"));
            Assert.That(cleanup, Does.Contain("_pec.SetIsLoopRunning(false)"));
            Assert.That(cleanup, Does.Contain("SaveLoopActive(false)"));
            Assert.That(cleanup, Does.Contain("CleanupActiveLoopCliProjection"));
            Assert.That(cleanup, Does.Contain("_loopInterruptedByQueue = false"));
            Assert.That(cleanup, Does.Not.Contain("SoundEvent.LoopStopped"));
            Assert.That(source, Does.Contain("completedProviderTurn: !_pec.HasPendingCoordinatorFinalization"));
        });
    }

    [Test]
    public void IsolatedBridgeConsumers_RecheckCapturedRuntimeBeforeUiPublication() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var diagnostic = source.IndexOf("var result = await ProviderSessionContinuityDiagnostic.RunAsync(", StringComparison.Ordinal);
        Assert.That(diagnostic, Is.GreaterThan(0));
        Assert.That(source[diagnostic..source.IndexOf("ShowTextWindow(", diagnostic, StringComparison.Ordinal)],
            Does.Contain("runtime.EnsureCurrent()"));
        Assert.That(source, Does.Contain("RuntimeBindingProvider = () => runtime"));
        Assert.That(source, Does.Contain("runtimeBindingProvider: () => _squadCliAdapter.RuntimeBinding"));
        var graph = File.ReadAllText(FindRepoFile("SquadDash", "CommitActivityGraphWindow.cs"));
        var categorize = graph.IndexOf("_categorizationService.CategorizeAsync(", StringComparison.Ordinal);
        Assert.That(categorize, Is.GreaterThan(0));
        Assert.That(graph[categorize..graph.IndexOf("if (results.Count", categorize, StringComparison.Ordinal)],
            Does.Contain("runtime.EnsureCurrent()"));
    }

    [Test]
    public void RevisionConsumers_KeepBoundResultsUntilEditorApplication() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        Assert.That(source, Does.Not.Contain("_bridge.RunDocRevisionAsync("));
        Assert.That(source, Does.Match(@"Dispatcher\.Invoke\(\(\) => \{\s+var revised = result\.Text;"));
        var executor = File.ReadAllText(FindRepoFile("SquadDash", "MarkdownRevisionExecutor.cs"));
        var directTextBox = source[source.IndexOf("private void DirectReviseTextBox(", StringComparison.Ordinal)..
            source.IndexOf("private void DirectReviseRichTextBox(", StringComparison.Ordinal)];
        Assert.Multiple(() => {
            Assert.That(directTextBox, Does.Contain("_ = ReviseAsync();").And.Not.Contain("Task.Run("));
            Assert.That(executor, Does.Contain("_ = ReviseAsync();").And.Not.Contain("Task.Run("));
            Assert.That(source.Split("ExecuteCodeHealthTurnAndCaptureAsync(", StringSplitOptions.None), Has.Length.EqualTo(3),
                "Both code-health callbacks must use the executable capture guard.");
        });
        Assert.That(executor.IndexOf("var revised = result.Text", StringComparison.Ordinal),
            Is.GreaterThan(executor.IndexOf("owner.Dispatcher.Invoke", StringComparison.Ordinal)));
        var editor = File.ReadAllText(FindRepoFile("SquadDash", "AvalonEditMarkdownEditor.Revision.cs"));
        Assert.That(editor, Does.Contain("onRevised: revisedText => ApplyRevision"));
        Assert.That(editor, Does.Not.Contain("revisedText = await"));
    }

    [Test]
    public void RuntimeRefresh_SeparatesObservationFromSelectionInvalidation() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var selectionSource = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.RuntimeCompatibility.cs"));
        Assert.Multiple(() => {
            Assert.That(source, Does.Contain("selectionStore.SelectionChanged += OnRuntimeSelectionChanged"));
            Assert.That(source, Does.Contain("selectionStore.SelectionChanged -= OnRuntimeSelectionChanged"));
            Assert.That(selectionSource, Does.Contain("BeginRuntimeRefresh(workspaceDirectory)"));
            Assert.That(selectionSource, Does.Contain("RefreshInstallationState()"));
            Assert.That(source, Does.Contain("BeginRuntimeRefresh(targetWorkspace.FolderPath)"));
            Assert.That(ExtractMethod(source, "private async Task RefreshInstallationStateAsync()"),
                Does.Contain("invalidateRuntime: false"));
        });
    }

    [Test]
    public void StartupCliProbe_UsesActiveWorkspaceRatherThanApplicationRoot()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var loaded = ExtractMethod(source, "private async void MainWindow_Loaded(");

        Assert.Multiple(() =>
        {
            Assert.That(loaded, Does.Contain(
                "RefreshInstallationStateAndHandleErrorsAsync()"));
            var refresh = ExtractMethod(source, "private async Task RefreshInstallationStateAsync()");
            Assert.That(refresh, Does.Contain("var workspaceFolder = _currentWorkspace?.FolderPath"));
            Assert.That(refresh, Does.Contain("TryPublishRuntime(runtimeGeneration, workspaceFolder, resolvedCandidate, result.InstallationState)"));
            Assert.That(loaded, Does.Not.Contain(
                "_squadCliAdapter.ResolveSquadVersionAsync().ContinueWith"));
        });
    }

    [Test]
    public void CliUpdateCommand_RunsInsideActiveWorkspace()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var update = ExtractMethod(source, "private async void RunSquadCliUpdate(");

        Assert.Multiple(() =>
        {
            Assert.That(update, Does.Contain(
                "LaunchPowerShellCommandWindow(action, workspaceFolder, keepOpen: false)"));
            Assert.That(update, Does.Contain(
                "runtime.EnsureCurrent()"));
            Assert.That(update, Does.Contain("CompleteCliChangeAsync(workspaceFolder, previousVersion)"));
            Assert.That(update, Does.Contain("await updateProcess.WaitForExitAsync()"));
            Assert.That(update, Does.Not.Contain("updateProcess.Exited +="));
        });
    }

    [Test]
    public void CliUpdateMenu_OffersWorkspaceAndGlobalActionsWithoutSelectionManager()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var menu = ExtractMethod(source, "private async Task ShowVersionContextMenuAsync(");

        Assert.Multiple(() =>
        {
            Assert.That(menu, Does.Contain("Update this workspace's Squad CLI to v"));
            Assert.That(menu, Does.Contain("Install global Squad CLI v"));
            Assert.That(menu, Does.Contain("Update global Squad CLI to v"));
            Assert.That(menu, Does.Contain("Use global Squad CLI v"));
            Assert.That(menu, Does.Contain("InstallOrUpdateGlobalSquadCliAndUse"));
            Assert.That(menu, Does.Contain("UseGlobalSquadCliAsync"));
            Assert.That(menu, Does.Contain("GetNewGlobalInstallVersion(globalCandidate)"));
            Assert.That(menu, Does.Contain("InstallOrUpdateGlobalSquadCliAndUse(acquisitionVersion, newInstallation: true)"));
            Assert.That(menu, Does.Contain("if (discoverUpdates)"));
            Assert.That(menu, Does.Contain("UpdateDiscovery.Apply(runtime?.Candidate)"));
            Assert.That(menu, Does.Contain("UpdateDiscovery.DiscoverAsync(candidate, _cliResolutionService)"));
            Assert.That(menu, Does.Contain("UpdateSquadUpdateBadge();"));
            Assert.That(menu, Does.Not.Contain("Manage CLI selection"));
        });
    }

    [Test]
    public void CliUpdateMenu_GuardsStateApplicationAndBadgeReadsRetainedDiscovery()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var menu = ExtractMethod(source, "private async Task ShowVersionContextMenuAsync(");
        var guardedCallback = menu.IndexOf("async resolvedGlobal =>", StringComparison.Ordinal);
        Assert.That(guardedCallback, Is.GreaterThan(0));
        Assert.Multiple(() =>
        {
            Assert.That(menu, Does.Contain("discoveryIsCurrent = await SquadCliUpdateDiscoveryState.ResolveGlobalAndDiscoverIfCurrentAsync("));
            Assert.That(menu, Does.Contain("if (!discoveryIsCurrent)"));
            Assert.That(menu, Does.Contain("() => _squadCliAdapter.RuntimeBinding"));
            Assert.That(menu[..guardedCallback], Does.Not.Contain("UpdateDiscovery.Apply("));
            Assert.That(menu[..guardedCallback], Does.Not.Contain("UpdateDiscovery.DiscoverAsync("));
            var selectedDiscovery = menu.IndexOf("_squadCliAdapter.UpdateDiscovery.DiscoverAsync(", StringComparison.Ordinal);
            var globalCallback = menu.IndexOf("async () =>", selectedDiscovery, StringComparison.Ordinal);
            var globalDiscovery = menu.IndexOf("_globalCliUpdateDiscovery.DiscoverAsync(", StringComparison.Ordinal);
            Assert.That(globalCallback, Is.GreaterThan(selectedDiscovery));
            Assert.That(globalDiscovery, Is.GreaterThan(globalCallback), "Global discovery must stay in the separately guarded callback.");
            var badge = ExtractMethod(source, "private void UpdateSquadUpdateBadge()");
            Assert.That(badge, Does.Contain("_squadCliAdapter.UpdateDiscovery.Apply(selected)?.UpdateInstruction"));
            Assert.That(badge, Does.Contain("_squadCliAdapter.UpdateDiscovery.HasUpdate(selected)"));
            Assert.That(badge, Does.Contain("hasUpdate ? Visibility.Visible : Visibility.Collapsed"));
        });
    }

    [Test]
    public void GlobalCliActions_PersistSelectionOnlyAfterSuccessfulDetection()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var install = ExtractMethod(source, "private async void InstallOrUpdateGlobalSquadCliAndUse(");
        var select = ExtractMethod(source, "private async Task UseGlobalSquadCliAsync(");

        Assert.Multiple(() =>
        {
            Assert.That(install.IndexOf("ResolveWithModeAsync", StringComparison.Ordinal),
                Is.LessThan(install.IndexOf("SaveSelectionAsync", StringComparison.Ordinal)));
            Assert.That(install, Does.Contain("CliSelectionMode.GlobalNpm"));
            Assert.That(install, Does.Contain("MatchesActiveCandidate"));
            Assert.That(install.IndexOf("PrepareNewGlobalInstallAsync", StringComparison.Ordinal),
                Is.LessThan(install.IndexOf("LaunchPowerShellCommandWindow", StringComparison.Ordinal)));
            Assert.That(select, Does.Contain("SaveSelectionAsync"));
            Assert.That(select.IndexOf("runtime.EnsureCurrent()", StringComparison.Ordinal),
                Is.LessThan(select.IndexOf("SaveSelectionAsync", StringComparison.Ordinal)));
            Assert.That(select.IndexOf("ResolveWithModeAsync", StringComparison.Ordinal),
                Is.LessThan(select.IndexOf("SaveSelectionAsync", StringComparison.Ordinal)));
        });
    }

    [Test]
    public void DryRunSummary_UsesFileLinksInsteadOfReviewChangesButton()
    {
        var xaml = File.ReadAllText(FindRepoFile("SquadDash", "WorkspaceUpgradeSummaryPanel.xaml"));
        var source = File.ReadAllText(FindRepoFile("SquadDash", "WorkspaceUpgradeSummaryPanel.xaml.cs"));

        Assert.Multiple(() =>
        {
            Assert.That(xaml, Does.Not.Contain("Review Changes"));
            Assert.That(xaml, Does.Contain("Click=\"SafeFileLink_Click\""));
            Assert.That(xaml, Does.Contain("Click=\"TrackedFileLink_Click\""));
            Assert.That(xaml, Does.Contain("Click=\"GeneratedFileLink_Click\""));
            Assert.That(Regex.Matches(
                    xaml,
                    "<Run Text=\\\"\\{Binding Path=\\., Mode=OneWay\\}\\\" />",
                    RegexOptions.CultureInvariant).Count,
                Is.EqualTo(3));
            Assert.That(xaml, Does.Not.Contain("<Run Text=\"{Binding}\" />"));
            Assert.That(xaml, Does.Contain("Generated files at risk (would be replaced)"));
            Assert.That(source, Does.Contain("Review the dry-run summary and choose how to proceed."));
            Assert.That(source, Does.Not.Contain("Idle — review"));
        });
    }

    [Test]
    public void ApplyCallbacks_OpenPassiveChangesViewerWithoutDispatchingCoordinatorPrompt()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var simulation = ExtractMethod(source, "private async void SimulateWorkspaceUpgradeButtonFlow_Click(");
        var production = ExtractMethod(source, "private async Task OpenWorkspaceUpgradeSummaryAsync()");
        var passiveViewer = ExtractMethod(source, "private async Task OpenWorkspaceUpgradeChangesAsync(");

        Assert.Multiple(() =>
        {
            Assert.That(simulation, Does.Contain(
                "OpenWorkspaceUpgradeChangesAsync(appliedResult, simulated: true)"));
            Assert.That(simulation, Does.Not.Contain("HandleCheckGitDiffAsync"));
            Assert.That(production, Does.Contain(
                "OpenWorkspaceUpgradeChangesAsync(appliedResult, simulated: false)"));
            Assert.That(production, Does.Not.Contain("HandleCheckGitDiffAsync"));
            Assert.That(passiveViewer, Does.Not.Contain("ExecutePromptAsync"));
            Assert.That(passiveViewer, Does.Not.Contain("HandleCheckGitDiffAsync"));
        });
    }

    [Test]
    public void SuccessfulUpgrade_BecomesCompletedNonRepeatableState()
    {
        var xaml = File.ReadAllText(FindRepoFile("SquadDash", "WorkspaceUpgradeSummaryPanel.xaml"));
        var panel = File.ReadAllText(FindRepoFile("SquadDash", "WorkspaceUpgradeSummaryPanel.xaml.cs"));
        var mainWindow = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var production = ExtractMethod(mainWindow, "private async Task OpenWorkspaceUpgradeSummaryAsync()");
        var simulation = ExtractMethod(mainWindow, "private async void SimulateWorkspaceUpgradeButtonFlow_Click(");

        Assert.Multiple(() =>
        {
            Assert.That(xaml, Does.Contain("Text=\"{Binding PanelTitle}\""));
            Assert.That(xaml, Does.Contain("Visibility=\"{Binding IsDryRunSummaryVisible"));
            Assert.That(xaml, Does.Contain("Visibility=\"{Binding IsApplyButtonVisible"));
            Assert.That(xaml, Does.Contain("Content=\"{Binding DismissButtonLabel}\""));
            Assert.That(panel, Does.Contain("Workspace Upgrade Complete"));
            Assert.That(panel, Does.Contain("DismissButtonLabel => IsSucceeded || IsRecovered ? \"Close\" : \"Later\""));
            Assert.That(production, Does.Contain(
                "if (panel.CurrentState == WorkspaceUpgradeSummaryPanelState.Succeeded)"));
            Assert.That(simulation, Does.Contain(
                "if (panel.CurrentState == WorkspaceUpgradeSummaryPanelState.Succeeded)"));
        });
    }

    [Test]
    public void WorkspaceUpgradeBadge_FollowsWorkspaceIdentifier()
    {
        var xaml = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml"));
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var workspaceIdentifier = xaml.IndexOf("x:Name=\"WorkspaceTitleText\"", StringComparison.Ordinal);
        var workspaceBadge = xaml.IndexOf("x:Name=\"WorkspaceUpgradePendingBadge\"", StringComparison.Ordinal);
        var squadPanelEnd = xaml.IndexOf("</StackPanel>", xaml.IndexOf("x:Name=\"SquadVersionPanel\"", StringComparison.Ordinal), StringComparison.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(workspaceIdentifier, Is.GreaterThan(squadPanelEnd));
            Assert.That(workspaceBadge, Is.GreaterThan(workspaceIdentifier));
            Assert.That(source, Does.Contain("Workspace-file layout upgrade"));
        });
    }

    [Test]
    public void SimulatedChangesPresentation_LabelsRepresentativeFilesAndOmitsRepositoryDiff()
    {
        var result = new WorkspaceUpgradeDryRunResult(
            [".squad/team.md"],
            [".squad/routing.md"],
            [".squad/agents/lyra-morn/charter.md"]);

        var text = WorkspaceUpgradeChangesPresentation.Build(
            result,
            " M unrelated.txt",
            "+unrelated content",
            simulated: true);

        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Contain("SIMULATED WORKSPACE-UPGRADE FILES"));
            Assert.That(text, Does.Contain(".squad/team.md"));
            Assert.That(text, Does.Contain(".squad/routing.md"));
            Assert.That(text, Does.Contain(".squad/agents/lyra-morn/charter.md"));
            Assert.That(text, Does.Not.Contain("unrelated.txt"));
            Assert.That(text, Does.Not.Contain("unrelated content"));
        });
    }

    // Reuse the local source fixture and its fake command runner across production/test model identities.
    private sealed class ProductionSafetyAdapter : Production.ISquadCommandRunner, Production.ISquadCliResolutionService
    {
        private readonly WorkspaceUpgradeSafetyFixture _fixture;
        internal Production.ResolvedCliCandidate Candidate { get; }

        internal ProductionSafetyAdapter(WorkspaceUpgradeSafetyFixture fixture)
        {
            _fixture = fixture;
            var candidate = fixture.Candidate;
            Candidate = new((Production.CliSelectionMode)candidate.SelectionMode,
                (Production.CliInstallSource)candidate.DetectedSource, (Production.CliRuntimeType)candidate.RuntimeType,
                candidate.ExecutablePath, candidate.EntryScriptPath, candidate.Version, candidate.IsAvailable,
                Production.CliCapabilityStatus.Supported, null, new(null, false, null, null));
        }

        internal Production.WorkspaceUpgradeService NewService() =>
            new(this, new Production.SquadInstallerService(this, this), this) { StorageRoot = _fixture.Storage.RootPath };

        public Task<Production.SquadCommandResult> RunAsync(Production.SquadCliCommandDefinition command, string activeDirectory) =>
            throw new InvalidOperationException("No unbound or actual command execution is permitted.");

        public async Task<Production.SquadCommandResult> RunAsync(Production.ResolvedCliCandidate candidate,
            string activeDirectory, string displayName, IReadOnlyList<string> commandArguments)
        {
            Assert.That(candidate, Is.SameAs(Candidate));
            var result = await _fixture.Runner.RunAsync(_fixture.Candidate, activeDirectory, displayName, commandArguments);
            return new(result.Success, result.ExitCode, result.StandardOutput, result.StandardError, result.Message);
        }

        public Task<Production.ResolvedCliCandidate> ProbeVersionAsync(Production.ResolvedCliCandidate candidate) =>
            Task.FromResult(candidate);
        public Task<Production.ResolvedCliCandidate> ResolveAsync(string workspaceDir) =>
            throw new InvalidOperationException("No fallback resolution is permitted.");
        public Task<Production.ResolvedCliCandidate> ResolveWithModeAsync(Production.CliSelectionMode mode, string workspaceDir) =>
            ResolveAsync(workspaceDir);
    }

    private static string ExtractMethod(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"Missing method signature: {signature}");
        var brace = source.IndexOf('{', start);
        Assert.That(brace, Is.GreaterThan(start));
        var depth = 0;
        for (var index = brace; index < source.Length; index++)
        {
            if (source[index] == '{') depth++;
            else if (source[index] == '}' && --depth == 0) return source[start..(index + 1)];
        }

        Assert.Fail($"Could not find method end: {signature}");
        return string.Empty;
    }

    private static string FindRepoFile(params string[] pathParts)
    {
        var current = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine([current.FullName, .. pathParts]);
            if (File.Exists(candidate)) return candidate;
            current = current.Parent;
        }

        throw new FileNotFoundException($"Could not find repository file '{Path.Combine(pathParts)}'.");
    }
}
