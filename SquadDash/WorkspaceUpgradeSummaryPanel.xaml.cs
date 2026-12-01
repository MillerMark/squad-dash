using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;

namespace SquadDash;

internal enum WorkspaceUpgradeSummaryPanelState
{
    Idle,
    Running,
    Succeeded,
    Failed,
    PartiallyApplied,
    RecoveryRequired,
    Recovered
}

// A session owns one preview and one approval; reopening recovery never starts a CLI command.
internal sealed class WorkspaceUpgradeSummaryController(
    WorkspaceUpgradeSummaryPanel panel,
    IWorkspaceUpgradeService service,
    IWorkspacePendingUpgradeStore pendingStore,
    string workspaceDirectory,
    ResolvedCliCandidate? candidate,
    string? targetVersion,
    Func<bool> isRuntimeCurrent,
    Func<bool> isWorkspaceCurrent)
{
    private bool _opened;
    private WorkspaceUpgradeDryRunResult? _currentPreview;
    private bool _busy;

    public bool IsBusy => _busy;

    public async Task OpenAsync()
    {
        if (_opened)
            throw new InvalidOperationException("Close and reopen this panel to request a new preview.");
        _opened = true;
        _busy = true;
        panel.PreviewRuntime = candidate is null
            ? $"Workspace: {workspaceDirectory}\nSelected CLI unavailable; no fallback is authorized."
            : $"Workspace: {workspaceDirectory}\nSelected CLI: v{candidate.Version ?? "unknown"} " +
              $"({candidate.SelectionMode}, {candidate.DetectedSource})\n{candidate.ExecutablePath}" +
              (candidate.EntryScriptPath is null ? string.Empty : $"\n{candidate.EntryScriptPath}");
        panel.CurrentState = WorkspaceUpgradeSummaryPanelState.Running;
        panel.SetApplyAvailability(false, "A complete preview from the selected runtime is required.");
        try
        {
            if (await RefreshRecoveryAsync().ConfigureAwait(true))
                return;
            var previewCandidate = RequireRuntime();
            if (!WorkspaceUpgradeVersionPolicy.MatchesActiveCandidate(targetVersion, previewCandidate.Version))
                throw new InvalidOperationException(
                    $"The pending workspace target is v{targetVersion ?? "unknown"}, but the selected CLI is " +
                    $"v{previewCandidate.Version ?? "unknown"}. Select the intended CLI and reopen for a new preview.");

            var preview = await service.DryRunAsync(previewCandidate, workspaceDirectory).ConfigureAwait(true);
            // Keep diagnostic output even if runtime selection changed while the preview was running.
            panel.DryRunResult = preview;
            RequireRuntime();
            _currentPreview = preview.Success && preview.IsComplete ? preview : null;
            panel.SetApplyAvailability(_currentPreview is not null,
                "Preview incomplete. Review stdout, stderr and warnings; resolve the reported source or scope before reopening.");
            panel.CurrentState = _currentPreview is not null
                ? WorkspaceUpgradeSummaryPanelState.Idle
                : WorkspaceUpgradeSummaryPanelState.Failed;
            panel.ErrorMessage = _currentPreview is not null ? string.Empty
                : string.IsNullOrWhiteSpace(preview.ErrorMessage)
                    ? "A complete workspace preview could not be established. No apply is authorized."
                    : preview.ErrorMessage;
        }
        catch (Exception ex)
        {
            ShowFailure(ex);
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task<WorkspaceUpgradeResult?> ApplyAsync()
    {
        if (_busy)
            throw new InvalidOperationException("A workspace operation is already running.");
        _busy = true;
        try
        {
            var approvedCandidate = RequireRuntime();
            if (_currentPreview is null || !ReferenceEquals(_currentPreview, panel.DryRunResult) || !panel.IsApplyButtonEnabled)
                throw new InvalidOperationException("Apply requires approval of a complete current preview. Close and reopen for a new preview.");
            _currentPreview = null;
            panel.SetApplyAvailability(false, "This approval has been consumed. Close and reopen for a new preview.");
            panel.CurrentState = WorkspaceUpgradeSummaryPanelState.Running;
            if (await RefreshRecoveryAsync().ConfigureAwait(true))
                return null;
            await pendingStore.SavePendingAsync(workspaceDirectory, targetVersion).ConfigureAwait(true);
            RequireRuntime();
            var result = await service.UpgradeAsync(approvedCandidate, workspaceDirectory).ConfigureAwait(true);
            if (result.Success && !result.IsPartial)
            {
                RequireRuntime();
                await pendingStore.SaveResolvedAsync(workspaceDirectory).ConfigureAwait(true);
                panel.CurrentState = WorkspaceUpgradeSummaryPanelState.Succeeded;
                panel.ErrorMessage = string.Empty;
                panel.SetApplyAvailability(false, "The workspace upgrade is complete.");
                return result;
            }

            panel.CurrentState = result.IsPartial
                ? WorkspaceUpgradeSummaryPanelState.PartiallyApplied
                : WorkspaceUpgradeSummaryPanelState.Failed;
            panel.ErrorMessage = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "Workspace upgrade was not confirmed complete. Pending state is retained."
                : result.ErrorMessage;
            panel.SetPartiallyAppliedFiles(
                result.SafeAdditionsOrRefreshes.Concat(result.TrackedLocalChangesAtRisk).Concat(result.GeneratedFilesAtRisk).Distinct());
            await RefreshRecoveryAsync().ConfigureAwait(true);
            return result;
        }
        catch (Exception ex)
        {
            ShowFailure(ex);
            await RefreshRecoveryAfterFailureAsync().ConfigureAwait(true);
            return null;
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task RecoverAsync()
    {
        if (_busy)
            throw new InvalidOperationException("A workspace operation is already running.");
        var approvedRecovery = panel.RecoveryState;
        var wasRecoveryEnabled = panel.IsRecoveryButtonEnabled;
        _busy = true;
        _currentPreview = null;
        panel.CurrentState = WorkspaceUpgradeSummaryPanelState.Running;
        panel.SetApplyAvailability(false, "Recovery does not approve an upgrade. Close and reopen for a new preview.");
        try
        {
            RequireWorkspace();
            if (!wasRecoveryEnabled || approvedRecovery is null)
                throw new InvalidOperationException(
                    "Recovery requires approval of the displayed recoverable operation. Close and reopen to inspect the current workspace.");
            var recovery = await service.GetRecoveryStateAsync(workspaceDirectory).ConfigureAwait(true);
            RequireWorkspace();
            panel.RecoveryState = recovery;
            if (!string.Equals(approvedRecovery.OperationId, recovery?.OperationId, StringComparison.Ordinal))
            {
                panel.CurrentState = recovery is null
                    ? WorkspaceUpgradeSummaryPanelState.Failed
                    : WorkspaceUpgradeSummaryPanelState.RecoveryRequired;
                panel.ErrorMessage = "The recovery operation changed. No recovery was performed. " +
                    "Review the current details and choose Recover Workspace again to approve this operation.";
                return;
            }
            if (recovery?.CanRecover != true)
                throw new InvalidOperationException(recovery?.Message ??
                    "No recoverable operation is available. Close and reopen to inspect the current workspace.");
            await pendingStore.SavePendingAsync(workspaceDirectory, targetVersion).ConfigureAwait(true);
            RequireWorkspace();
            panel.CurrentState = WorkspaceUpgradeSummaryPanelState.Running;
            var result = await service.RecoverAsync(workspaceDirectory, approvedRecovery.OperationId).ConfigureAwait(true);
            panel.DryRunResult = WorkspaceUpgradeDryRunResult.Empty;
            if (result.RecoverySucceeded)
            {
                panel.RecoveryState = result.RecoveryState;
                panel.CurrentState = WorkspaceUpgradeSummaryPanelState.Recovered;
                panel.ErrorMessage = string.Empty;
                return;
            }
            panel.CurrentState = WorkspaceUpgradeSummaryPanelState.Failed;
            panel.ErrorMessage = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "Recovery was not completed. Pending state is retained."
                : result.ErrorMessage;
            await RefreshRecoveryAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ShowFailure(ex);
            await RefreshRecoveryAfterFailureAsync().ConfigureAwait(true);
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task DeferAsync()
    {
        if (_busy || panel.IsRunning)
            throw new InvalidOperationException("Wait for the current workspace operation before deferring.");
        if (panel.IsSucceeded)
            return;
        // Deferral records the captured workspace/target, never a newly resolved CLI.
        await pendingStore.SavePendingAsync(workspaceDirectory, targetVersion).ConfigureAwait(true);
    }

    private async Task<bool> RefreshRecoveryAsync()
    {
        var recovery = await service.GetRecoveryStateAsync(workspaceDirectory).ConfigureAwait(true);
        RequireWorkspace();
        panel.RecoveryState = recovery;
        if (recovery is null)
            return false;
        _currentPreview = null;
        panel.SetApplyAvailability(false, "Review the durable recovery state. Recovery requires an explicit action; apply is not available.");
        panel.CurrentState = WorkspaceUpgradeSummaryPanelState.RecoveryRequired;
        return true;
    }

    private async Task RefreshRecoveryAfterFailureAsync()
    {
        try
        {
            await RefreshRecoveryAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            panel.ErrorMessage += Environment.NewLine + "Recovery state could not be read: " + ex.Message;
            SquadDashTrace.Write("Workspace", $"Workspace recovery state read failed: {ex.Message}");
        }
    }

    private void RequireWorkspace()
    {
        if (!isWorkspaceCurrent())
            throw new SquadRuntimeChangedException();
    }

    private ResolvedCliCandidate RequireRuntime()
    {
        RequireWorkspace();
        if (candidate is not { IsAvailable: true } selected)
            throw new InvalidOperationException(
                "The selected Squad CLI is unavailable. Select an installed CLI, refresh, and reopen this panel. No fallback CLI is authorized.");
        if (!isRuntimeCurrent())
            throw new SquadRuntimeChangedException();
        return selected;
    }

    private void ShowFailure(Exception ex)
    {
        _currentPreview = null;
        panel.SetApplyAvailability(false, ex.Message);
        panel.CurrentState = WorkspaceUpgradeSummaryPanelState.Failed;
        panel.ErrorMessage = ex.Message;
        SquadDashTrace.Write("Workspace", $"Workspace upgrade panel failed: {ex.Message}");
    }
}

internal partial class WorkspaceUpgradeSummaryPanel : UserControl, INotifyPropertyChanged
{
    private WorkspaceUpgradeDryRunResult _dryRunResult = WorkspaceUpgradeDryRunResult.Empty;
    private WorkspaceUpgradeSummaryPanelState _currentState = WorkspaceUpgradeSummaryPanelState.Idle;
    private string _errorMessage = string.Empty;
    private bool _canApplyWorkspaceUpdate;
    private string _applyUnavailableExplanation = string.Empty;
    private string _previewRuntime = string.Empty;
    private WorkspaceUpgradeRecoveryState? _recoveryState;

    public WorkspaceUpgradeSummaryPanel()
    {
        InitializeComponent();
        DataContext = this;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> SafeAdditionsOrRefreshes { get; } = new();

    public ObservableCollection<string> TrackedLocalChangesAtRisk { get; } = new();

    public ObservableCollection<string> GeneratedFilesAtRisk { get; } = new();

    public ObservableCollection<string> PartiallyAppliedFiles { get; } = new();

    public Func<string, WorkspaceUpgradeFileCategory, Task>? FilePreviewRequested { get; set; }

    public Func<Task>? ApplyWorkspaceUpdateRequested { get; set; }

    public Func<Task>? LaterRequested { get; set; }

    public Func<Task>? RecoveryRequested { get; set; }

    public WorkspaceUpgradeRecoveryState? RecoveryState
    {
        get => _recoveryState;
        set
        {
            _recoveryState = value;
            OnPropertyChanged(nameof(RecoveryOperationId));
            OnPropertyChanged(nameof(RecoveryStage));
            OnPropertyChanged(nameof(RecoveryMessage));
            OnPropertyChanged(nameof(RecoveryJournalPath));
            OnPropertyChanged(nameof(RecoveryStandardOutput));
            OnPropertyChanged(nameof(RecoveryStandardError));
            OnPropertyChanged(nameof(RecoveryWarnings));
            OnPropertyChanged(nameof(RecoveryCandidateIdentity));
            RaiseStateChanged();
        }
    }

    public string RecoveryOperationId => RecoveryState?.OperationId ?? string.Empty;
    public string RecoveryStage => RecoveryState?.Stage ?? string.Empty;
    public string RecoveryMessage => RecoveryState?.Message ?? string.Empty;
    public string RecoveryJournalPath => RecoveryState?.JournalPath ?? string.Empty;
    public string RecoveryStandardOutput => RecoveryState?.StandardOutput ?? string.Empty;
    public string RecoveryStandardError => RecoveryState?.StandardError ?? string.Empty;
    public string RecoveryWarnings => string.Join(Environment.NewLine, RecoveryState?.Warnings ?? []);
    public string RecoveryCandidateIdentity => RecoveryState?.CandidateIdentity ?? string.Empty;
    public bool IsRecoveryVisible => RecoveryState is not null;
    public bool IsRecoveryButtonEnabled => !IsRunning && RecoveryState?.CanRecover == true &&
        !string.IsNullOrWhiteSpace(RecoveryState.OperationId);
    public bool IsRecovered => CurrentState == WorkspaceUpgradeSummaryPanelState.Recovered;
    public bool IsPreviewComplete => DryRunResult.Success && DryRunResult.IsComplete;
    public bool IsPreviewDiagnosticsVisible => !IsSucceeded && !IsRecovered && !IsRecoveryVisible;
    public string PreviewCompleteness => IsPreviewComplete
        ? SafeAdditionsOrRefreshes.Count + TrackedLocalChangesAtRisk.Count + GeneratedFilesAtRisk.Count == 0
            ? "Complete preview reports no workspace file changes. Apply still requires explicit approval and validation."
            : "Complete preview. Apply approves this preview using the selected runtime."
        : "Preview incomplete or unavailable. Empty sections do not mean no changes. Apply is disabled.";
    public string PreviewStandardOutput => DryRunResult.StandardOutput;
    public string PreviewStandardError => DryRunResult.StandardError;
    public string PreviewWarnings => string.Join(Environment.NewLine, DryRunResult.Warnings);

    public string PreviewRuntime
    {
        get => _previewRuntime;
        set
        {
            _previewRuntime = value;
            OnPropertyChanged();
        }
    }

    public WorkspaceUpgradeDryRunResult DryRunResult
    {
        get => _dryRunResult;
        set
        {
            _dryRunResult = value ?? WorkspaceUpgradeDryRunResult.Empty;
            RefreshDryRunCollections();
            RaiseSectionChanged();
            RaiseStateChanged();
        }
    }

    public WorkspaceUpgradeSummaryPanelState CurrentState
    {
        get => _currentState;
        set
        {
            if (_currentState == value)
                return;

            _currentState = value;
            RaiseStateChanged();
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (string.Equals(_errorMessage, normalized, StringComparison.Ordinal))
                return;

            _errorMessage = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasErrorMessage));
        }
    }

    public bool IsRunning => CurrentState == WorkspaceUpgradeSummaryPanelState.Running;

    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool IsFailed => CurrentState is WorkspaceUpgradeSummaryPanelState.Failed
        or WorkspaceUpgradeSummaryPanelState.PartiallyApplied;

    public bool IsPartiallyApplied => CurrentState == WorkspaceUpgradeSummaryPanelState.PartiallyApplied;

    public bool IsSucceeded => CurrentState == WorkspaceUpgradeSummaryPanelState.Succeeded;

    public bool IsDryRunSummaryVisible => !IsSucceeded && !IsRecovered && !IsRecoveryVisible;

    public bool IsSafeAdditionsEmpty => SafeAdditionsOrRefreshes.Count == 0;

    public bool IsTrackedChangesEmpty => TrackedLocalChangesAtRisk.Count == 0;

    public bool IsGeneratedFilesEmpty => GeneratedFilesAtRisk.Count == 0;

    public bool IsPartiallyAppliedFilesEmpty => PartiallyAppliedFiles.Count == 0;

    public bool CanApplyWorkspaceUpdate
    {
        get => _canApplyWorkspaceUpdate;
        private set
        {
            if (_canApplyWorkspaceUpdate == value)
                return;

            _canApplyWorkspaceUpdate = value;
            RaiseActionStateChanged();
        }
    }

    public bool IsActionButtonsEnabled => !IsRunning;

    public bool IsApplyButtonEnabled => CurrentState == WorkspaceUpgradeSummaryPanelState.Idle &&
        CanApplyWorkspaceUpdate && IsPreviewComplete && !IsRecoveryVisible;

    public bool IsApplyButtonVisible => !IsSucceeded && !IsRecovered && !IsRecoveryVisible;

    public bool IsApplyUnavailable => !CanApplyWorkspaceUpdate;

    public string ApplyUnavailableExplanation => _applyUnavailableExplanation;

    public string PanelTitle => IsSucceeded
        ? "Workspace Upgrade Complete"
        : IsRecovered ? "Workspace Recovery Complete"
        : IsRecoveryVisible ? "Workspace Upgrade Recovery"
        : "Workspace Upgrade Dry-Run Summary";

    public string DismissButtonLabel => IsSucceeded || IsRecovered ? "Close" : "Later";

    public string StateMessage =>
        CurrentState switch
        {
            WorkspaceUpgradeSummaryPanelState.Idle =>
                "Review the dry-run summary and choose how to proceed.",
            WorkspaceUpgradeSummaryPanelState.Running =>
                "Running — workspace upgrade operation is in progress.",
            WorkspaceUpgradeSummaryPanelState.Succeeded =>
                "Succeeded — workspace upgrade completed successfully.",
            WorkspaceUpgradeSummaryPanelState.Failed =>
                "Failed — workspace upgrade could not be completed.",
            WorkspaceUpgradeSummaryPanelState.PartiallyApplied =>
                "Partially applied — some files were updated before completion stopped.",
            WorkspaceUpgradeSummaryPanelState.RecoveryRequired =>
                "An interrupted workspace operation needs review. Opening this panel does not retry it.",
            WorkspaceUpgradeSummaryPanelState.Recovered =>
                "Recovery completed, not an upgrade. Workspace upgrade remains pending. Close and reopen for a new preview.",
            _ =>
                "Review the dry-run summary and choose how to proceed.",
        };

    public void SetPartiallyAppliedFiles(IEnumerable<string> files)
    {
        PartiallyAppliedFiles.Clear();
        foreach (var file in files)
            PartiallyAppliedFiles.Add(file);

        OnPropertyChanged(nameof(IsPartiallyAppliedFilesEmpty));
    }

    public void SetApplyAvailability(bool isAvailable, string? unavailableExplanation = null)
    {
        var normalizedExplanation = string.IsNullOrWhiteSpace(unavailableExplanation)
            ? "Apply is disabled because Squad CLI is unavailable for this workspace."
            : unavailableExplanation.Trim();

        _applyUnavailableExplanation = isAvailable ? string.Empty : normalizedExplanation;
        OnPropertyChanged(nameof(ApplyUnavailableExplanation));
        CanApplyWorkspaceUpdate = isAvailable;
        OnPropertyChanged(nameof(IsApplyUnavailable));
    }

    private void RefreshDryRunCollections()
    {
        CopyToCollection(SafeAdditionsOrRefreshes, DryRunResult.SafeAdditionsOrRefreshes);
        CopyToCollection(TrackedLocalChangesAtRisk, DryRunResult.TrackedLocalChangesAtRisk);
        CopyToCollection(GeneratedFilesAtRisk, DryRunResult.GeneratedFilesAtRisk);
    }

    private static void CopyToCollection(ObservableCollection<string> destination, IReadOnlyList<string> source)
    {
        destination.Clear();
        foreach (var item in source)
            destination.Add(item);
    }

    private void RaiseSectionChanged()
    {
        OnPropertyChanged(nameof(IsSafeAdditionsEmpty));
        OnPropertyChanged(nameof(IsTrackedChangesEmpty));
        OnPropertyChanged(nameof(IsGeneratedFilesEmpty));
        OnPropertyChanged(nameof(IsPreviewComplete));
        OnPropertyChanged(nameof(PreviewCompleteness));
        OnPropertyChanged(nameof(PreviewStandardOutput));
        OnPropertyChanged(nameof(PreviewStandardError));
        OnPropertyChanged(nameof(PreviewWarnings));
    }

    private void RaiseStateChanged()
    {
        OnPropertyChanged(nameof(CurrentState));
        OnPropertyChanged(nameof(StateMessage));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsPartiallyApplied));
        OnPropertyChanged(nameof(IsSucceeded));
        OnPropertyChanged(nameof(IsRecovered));
        OnPropertyChanged(nameof(IsRecoveryVisible));
        OnPropertyChanged(nameof(IsPreviewDiagnosticsVisible));
        OnPropertyChanged(nameof(IsDryRunSummaryVisible));
        OnPropertyChanged(nameof(IsApplyButtonVisible));
        OnPropertyChanged(nameof(PanelTitle));
        OnPropertyChanged(nameof(DismissButtonLabel));
        RaiseActionStateChanged();

        if ((IsSucceeded || IsRecovered) && IsLoaded)
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.Input,
                new Action(() => DismissButton.Focus()));
        }
    }

    private void RaiseActionStateChanged()
    {
        OnPropertyChanged(nameof(IsActionButtonsEnabled));
        OnPropertyChanged(nameof(IsApplyButtonEnabled));
        OnPropertyChanged(nameof(IsApplyUnavailable));
        OnPropertyChanged(nameof(IsRecoveryButtonEnabled));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private void WorkspaceUpgradeSummaryPanel_Loaded(object sender, RoutedEventArgs e)
    {
        Dispatcher.BeginInvoke(
            DispatcherPriority.Input,
            new Action(() =>
            {
                if (IsSucceeded || !IsApplyButtonEnabled && !IsRecoveryButtonEnabled)
                    DismissButton.Focus();
                else if (IsRecoveryButtonEnabled)
                    RecoverWorkspaceButton.Focus();
                else
                    ApplyWorkspaceUpdateButton.Focus();
            }));
    }

    private async void SafeFileLink_Click(object sender, RoutedEventArgs e) =>
        await ExecuteFilePreviewAsync(sender, WorkspaceUpgradeFileCategory.SafeAdditionOrRefresh).ConfigureAwait(true);

    private async void TrackedFileLink_Click(object sender, RoutedEventArgs e) =>
        await ExecuteFilePreviewAsync(sender, WorkspaceUpgradeFileCategory.TrackedLocalChange).ConfigureAwait(true);

    private async void GeneratedFileLink_Click(object sender, RoutedEventArgs e) =>
        await ExecuteFilePreviewAsync(sender, WorkspaceUpgradeFileCategory.GeneratedFile).ConfigureAwait(true);

    private async void ApplyWorkspaceUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsApplyButtonEnabled)
            await ExecuteCallbackAsync(ApplyWorkspaceUpdateRequested, "Apply Workspace Update").ConfigureAwait(true);
    }

    private async void RecoverWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsRecoveryButtonEnabled)
            await ExecuteCallbackAsync(RecoveryRequested, "Recover Workspace").ConfigureAwait(true);
    }

    private async void LaterButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteCallbackAsync(LaterRequested, "Later").ConfigureAwait(true);

    private async Task ExecuteFilePreviewAsync(object sender, WorkspaceUpgradeFileCategory category)
    {
        if (sender is not Hyperlink { DataContext: string path } || string.IsNullOrWhiteSpace(path))
            return;

        if (FilePreviewRequested is null)
        {
            Debug.WriteLine($"WorkspaceUpgradeSummaryPanel preview clicked without callback wiring: {path}");
            return;
        }

        try
        {
            await FilePreviewRequested(path, category).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SquadDashTrace.Write("Workspace", $"Workspace upgrade file preview failed for '{path}': {ex.Message}");
        }
    }

    private async Task ExecuteCallbackAsync(Func<Task>? callback, string actionName)
    {
        if (callback is null)
        {
            SetApplyAvailability(false, $"{actionName} is unavailable. Close and reopen this panel.");
            CurrentState = WorkspaceUpgradeSummaryPanelState.Failed;
            ErrorMessage = $"{actionName} is unavailable because its action is not connected.";
            SquadDashTrace.Write("Workspace", ErrorMessage);
            return;
        }

        try
        {
            await callback().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SquadDashTrace.Write("Workspace", $"Workspace upgrade action '{actionName}' failed: {ex.Message}");
            CurrentState = WorkspaceUpgradeSummaryPanelState.Failed;
            ErrorMessage = ex.Message;
        }
    }
}
