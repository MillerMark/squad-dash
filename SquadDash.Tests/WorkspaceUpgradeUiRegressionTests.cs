using System;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture, Category("upgrade-safety-contract")]
internal sealed class WorkspaceUpgradeUiRegressionTests
{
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
    public void ProductionUpgradePanel_RequiresExplicitApprovalAndPreparationAndPresentsRecovery() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var production = ExtractMethod(source, "private async Task OpenWorkspaceUpgradeSummaryAsync()");
        var policy = File.ReadAllText(FindRepoFile("SquadDash", "IWorkspaceUpgradeService.cs"));
        Assert.Multiple(() => {
            Assert.That(production, Does.Contain(
                "panel.SetApplyAvailability(false, WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage)"));
            Assert.That(production, Does.Contain("panel.ApproveAndPrepareRequested ="));
            Assert.That(production, Does.Contain("TryApprove(candidate!, previewWorkspace)"));
            Assert.That(production, Does.Contain("PrepareAsync(candidate!, previewWorkspace, token)"));
            Assert.That(production, Does.Contain("prepared = preparation.Prepared && validationError is null"));
            Assert.That(production, Does.Contain("panel.SetApplyAvailability(prepared,"));
            Assert.That(production, Does.Contain("panel.ApplyWorkspaceUpdateRequested ="));
            Assert.That(production, Does.Contain("UpgradeAsync(candidate!, previewWorkspace, token)"));
            Assert.That(production, Does.Contain("panel.OperationSummary = result.Summary"));
            Assert.That(production, Does.Contain("WorkspaceUpgradeOutcome.VerifiedSuccess"));
            Assert.That(production, Does.Contain("panel.RestoreRequested ="));
            Assert.That(production, Does.Contain("RestoreAsync(previewWorkspace, token)"));
            Assert.That(production, Does.Contain("panel.CancelRequested ="));
            Assert.That(production, Does.Contain("CLI package downgrade is not workspace rollback"));
            Assert.That(policy, Does.Contain("prepare verified backups before applying"));
        });
    }

    [Test]
    public void RecoveryEntry_IsAvailableBeforeCliDiscoveryAndWithoutCompatiblePreview() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var menu = ExtractMethod(source, "private async Task ShowVersionContextMenuAsync(");
        Assert.That(menu.IndexOf("Workspace upgrade recovery / backups", StringComparison.Ordinal),
            Is.LessThan(menu.IndexOf("bool discoveryIsCurrent", StringComparison.Ordinal)));
        var panel = ExtractMethod(source, "private async Task OpenWorkspaceUpgradeSummaryAsync()");
        Assert.That(panel.IndexOf("panel.RestoreRequested =", StringComparison.Ordinal),
            Is.LessThan(panel.IndexOf("if (!canPreview)", StringComparison.Ordinal)));
        var markup = File.ReadAllText(FindRepoFile("SquadDash", "WorkspaceUpgradeSummaryPanel.xaml"));
        Assert.That(markup, Does.Contain("IsPrepareButtonEnabled").And.Contain("IsRestoreButtonEnabled")
            .And.Contain("IsCancelButtonEnabled").And.Contain("OperationSummary"));
    }

    [Test]
    public void CompleteCliChange_ObservesWorkspaceStateWithoutInferringMigrationOrCompletion() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var changed = ExtractMethod(source, "private async Task CompleteCliChangeAsync(");
        var entry = ExtractMethod(source, "private bool ShouldShowWorkspaceUpgradeEntryPoint()");
        Assert.Multiple(() => {
            Assert.That(changed, Does.Contain("_invalidateWorkspaceUpgradePreview?.Invoke()"));
            Assert.That(changed, Does.Contain("RefreshInstallationStateAsync()"));
            Assert.That(changed, Does.Contain("RefreshWorkspaceUpgradeStateAsync()"));
            Assert.That(changed, Does.Not.Contain("SavePendingAsync").And.Not.Contain("SaveResolvedAsync"));
            Assert.That(changed, Does.Not.Contain("IsNewerSquadVersion").And.Not.Contain("currentVersion"));
            Assert.That(entry, Does.Contain("return _workspacePendingUpgradeState.IsPending;"));
            Assert.That(entry, Does.Not.Contain("SquadVersion").And.Not.Contain("IsNewerSquadVersion"));
            var target = ExtractMethod(source, "private string? GetWorkspaceUpgradeVersionForMenu()");
            Assert.That(target, Does.Not.Contain("LatestSquadVersion").And.Not.Contain("UpdateDiscovery"));
        });
    }

    [Test]
    public void ReferencePreview_RemainsReachableWithoutPendingWorkspaceUpgrade() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var menu = ExtractMethod(source, "private async Task ShowVersionContextMenuAsync(");
        Assert.That(menu, Does.Contain(
            "ShouldShowWorkspaceUpgradeEntryPoint() || runtime?.Assessment.WorkspaceUpgradeDryRun == true"));
        Assert.That(menu, Does.Contain("Preview workspace files for Squad v"));
    }

    [Test]
    public void ProductionPreview_InvalidatesOnSelectionAndStateChangesAndGuardsDefer() {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var selection = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.RuntimeCompatibility.cs"));
        var preview = ExtractMethod(source, "private async Task OpenWorkspaceUpgradeSummaryAsync()");
        Assert.Multiple(() => {
            Assert.That(selection, Does.Contain("_invalidateWorkspaceUpgradePreview?.Invoke()"));
            Assert.That(preview, Does.Contain("panel.DryRunResult.Approval.Validate(candidate, previewWorkspace)"));
            Assert.That(preview, Does.Contain("panel.DryRunResult.Approval?.Invalidate()"));
            Assert.That(preview, Does.Contain("stateWatcher.Changed +=").And.Contain("stateWatcher.Created +=")
                .And.Contain("stateWatcher.Deleted +=").And.Contain("stateWatcher.Renamed +=")
                .And.Contain("stateWatcher.Error +="));
            Assert.That(preview, Does.Contain("stateWatcher.Dispose()"));
            Assert.That(preview, Does.Contain("window.Activated +="));
            Assert.That(preview, Does.Contain("!panel.DryRunResult.Success || !panel.DryRunResult.IsComplete"));
            Assert.That(preview, Does.Contain("SavePendingAsync(workspacePath, recordedVersion)"));
            Assert.That(preview, Does.Not.Contain("SaveResolvedAsync"));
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
            Assert.That(xaml, Does.Contain("Text=\"{Binding PreviewNotice}\""));
            Assert.That(source, Does.Contain(
                "Review the preview, then explicitly approve and prepare backups before applying."));
            Assert.That(source, Does.Not.Contain("Idle — review"));
        });
    }

    [Test]
    public void ProductionApplyIsExplicit_WhileSimulationRemainsIsolated()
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
            Assert.That(production, Does.Contain("ApplyWorkspaceUpdateRequested"));
            Assert.That(production, Does.Not.Contain("SimulatedButtonFlowUpgradeService"));
            Assert.That(production, Does.Not.Contain("OpenWorkspaceUpgradeChangesAsync"));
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
            Assert.That(panel, Does.Contain("DismissButtonLabel => IsSucceeded ? \"Close\" : \"Later\""));
            Assert.That(production, Does.Contain(
                "previewConsumed || previewInvalidated != 0 || panel.CurrentState == WorkspaceUpgradeSummaryPanelState.Succeeded"));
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
