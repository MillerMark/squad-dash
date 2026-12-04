namespace SquadDash;

public partial class MainWindow {
    private void OnRuntimeSelectionChanged(string workspaceDirectory) {
        if (!Dispatcher.CheckAccess()) {
            Dispatcher.Invoke(() => OnRuntimeSelectionChanged(workspaceDirectory));
            return;
        }
        if (!string.Equals(workspaceDirectory, _currentWorkspace?.FolderPath, StringComparison.OrdinalIgnoreCase))
            return;
        _squadCliAdapter.BeginRuntimeRefresh(workspaceDirectory);
        _invalidateWorkspaceUpgradePreview?.Invoke();
        RefreshPersonalSquadMenu();
        RefreshInstallationState();
    }

    private SquadRuntimeBinding CaptureWorkspaceRuntime() {
        var binding = _squadCliAdapter.RuntimeBinding ??
            throw new InvalidOperationException(SquadRuntimeBinding.StaleMessage);
        binding.EnsureMatches(binding.Candidate, _currentWorkspace?.FolderPath ?? string.Empty);
        return binding;
    }
}
