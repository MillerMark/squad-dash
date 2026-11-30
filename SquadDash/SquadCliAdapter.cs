using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;

namespace SquadDash;

internal sealed class SquadCliAdapter {
    private readonly IWorkspacePaths _workspacePaths;
    private readonly ISquadCliResolutionService _cliResolutionService;
    private Action<string, Exception> _onError;
    private string? _lastObservedModel;
    private readonly object _runtimeLock = new();
    private long _runtimeGeneration;
    private long _refreshGeneration;
    private long? _invalidatedRuntimeGeneration;
    private string? _runtimeWorkspace;
    private SquadRuntimeBinding? _runtimeBinding;

    public SquadRuntimeBinding? RuntimeBinding { get { lock (_runtimeLock) return _runtimeBinding; } }
    public string? SquadVersion => RuntimeBinding?.Assessment.FullVersion;
    public SquadCliUpdateDiscoveryState UpdateDiscovery { get; } = new();
    public string? LatestSquadVersion => UpdateDiscovery.Apply(LastResolvedCandidate)?.UpdateInstruction.TargetVersion;
    public ResolvedCliCandidate? LastResolvedCandidate => RuntimeBinding?.Candidate;

    internal long BeginRuntimeRefresh(string? workspaceDirectory, bool invalidateRuntime = true) {
        lock (_runtimeLock) {
            _invalidatedRuntimeGeneration = null;
            if (invalidateRuntime || !string.Equals(workspaceDirectory, _runtimeWorkspace, StringComparison.OrdinalIgnoreCase)) {
                _runtimeBinding = null;
                ++_runtimeGeneration;
            }
            _runtimeWorkspace = workspaceDirectory;
            return ++_refreshGeneration;
        }
    }

    internal bool TryPublishRuntime(long generation, string workspaceDirectory, ResolvedCliCandidate candidate,
        SquadInstallationState state) {
        lock (_runtimeLock) {
            if (generation != _refreshGeneration ||
                !string.Equals(workspaceDirectory, _runtimeWorkspace, StringComparison.OrdinalIgnoreCase))
                return false;
            var assessment = state.RuntimeAssessment ?? SquadRuntimeCompatibility.Assess(candidate);
            var safety = state.MutationSafety ?? SquadWorkspaceMutationSafety.Observe(workspaceDirectory);
            if (_runtimeBinding is not null &&
                (_runtimeBinding.Assessment != assessment || _runtimeBinding.WorkspaceSafety.ProtectCasting != safety.ProtectCasting))
                ++_runtimeGeneration;
            var runtimeGeneration = _runtimeGeneration;
            _runtimeBinding = new SquadRuntimeBinding(workspaceDirectory, runtimeGeneration, candidate,
                assessment, safety, () => IsRuntimeCurrent(runtimeGeneration, workspaceDirectory),
                () => InvalidateRuntime(runtimeGeneration, workspaceDirectory));
            _invalidatedRuntimeGeneration = null;
            UpdateDiscovery.Apply(candidate);
            return true;
        }
    }

    private bool IsRuntimeCurrent(long generation, string workspaceDirectory) {
        lock (_runtimeLock)
            return _runtimeBinding is not null && generation == _runtimeGeneration &&
                string.Equals(workspaceDirectory, _runtimeWorkspace, StringComparison.OrdinalIgnoreCase);
    }

    private bool InvalidateRuntime(long generation, string workspaceDirectory) {
        lock (_runtimeLock) {
            if (!IsRuntimeCurrent(generation, workspaceDirectory))
                return false;
            _runtimeBinding = null;
            _invalidatedRuntimeGeneration = generation;
            ++_runtimeGeneration;
            ++_refreshGeneration;
            SquadDashTrace.Write("CliResolution", "Invalidated contradicted selected-runtime assessment.");
            return true;
        }
    }

    public string? LastObservedModel {
        get => _lastObservedModel;
        set => _lastObservedModel = value;
    }

    public SquadCliAdapter(IWorkspacePaths workspacePaths, ISquadCliResolutionService cliResolutionService)
        : this(
            workspacePaths,
            cliResolutionService,
            (_, ex) => SquadDashTrace.Write("SquadCli", $"Adapter operation failed: {ex.Message}")) {
    }

    public SquadCliAdapter(
        IWorkspacePaths workspacePaths,
        ISquadCliResolutionService cliResolutionService,
        Action<string, Exception> onError) {
        _workspacePaths = workspacePaths;
        _cliResolutionService = cliResolutionService;
        _onError = onError;
    }

    public void SetErrorHandler(Action<string, Exception> onError) {
        _onError = onError ?? throw new ArgumentNullException(nameof(onError));
    }

    public async Task ResolveSquadVersionAsync(string? workspaceDirectory = null) {
        var workingDirectory = string.IsNullOrWhiteSpace(workspaceDirectory)
            ? _workspacePaths.ApplicationRoot
            : workspaceDirectory;

        var generation = BeginRuntimeRefresh(workingDirectory, invalidateRuntime: false);
        await ResolveRuntimeAsync(workingDirectory, generation).ConfigureAwait(false);
    }

    internal bool CanRefreshCastingRuntime(SquadRuntimeBinding origin) {
        lock (_runtimeLock)
            return string.Equals(origin.WorkspaceDirectory, _runtimeWorkspace, StringComparison.OrdinalIgnoreCase) &&
                ((ReferenceEquals(origin, _runtimeBinding) && origin.IsCurrent()) ||
                 (_runtimeBinding is null && _invalidatedRuntimeGeneration == origin.Generation));
    }

    internal Task<bool> RefreshCastingRuntimeAsync(SquadRuntimeBinding origin) {
        lock (_runtimeLock) {
            // Casting cleanup may observe partial mutations, but must never select its
            // old workspace again after another operation has replaced the binding.
            // The casting service itself invalidates the binding after attempted writes.
            if (!CanRefreshCastingRuntime(origin))
                return Task.FromResult(false);
            var generation = BeginRuntimeRefresh(origin.WorkspaceDirectory, invalidateRuntime: false);
            return ResolveRuntimeAsync(origin.WorkspaceDirectory, generation);
        }
    }

    private async Task<bool> ResolveRuntimeAsync(string workingDirectory, long generation) {
        try {
            var candidate = await _cliResolutionService.ResolveAsync(workingDirectory).ConfigureAwait(false);
            var state = new SquadInstallationStateService().GetState(workingDirectory, candidate);
            if (!TryPublishRuntime(generation, workingDirectory, candidate, state))
                return false;
            SquadDashTrace.Write(
                "CliResolution",
                $"Resolved source={candidate.DetectedSource} installed={candidate.Version ?? "(unknown)"} " +
                $"target={candidate.UpdateInstruction.TargetVersion ?? "(unknown)"} canAutoUpdate={candidate.UpdateInstruction.CanAutoUpdate}.");
            return true;
        }
        catch (Exception ex) {
            SquadDashTrace.Write("SquadCli", $"Version resolve failed: {ex.Message}");
            throw;
        }
    }

    public Task CheckForSquadUpdateAsync() {
        // Retained for passive callers. Only the explicit menu action performs discovery.
        return Task.CompletedTask;
    }

    public Process? LaunchPowerShellCommandWindow(
        WorkspaceIssueAction action,
        string? workingDirectory = null,
        bool keepOpen = true) {
        var commandDirectory = string.IsNullOrWhiteSpace(workingDirectory)
            ? _workspacePaths.ApplicationRoot
            : workingDirectory;
        return Process.Start(CreatePowerShellCommandStartInfo(commandDirectory, action, keepOpen));
    }

    internal static ProcessStartInfo CreatePowerShellCommandStartInfo(
        string appRoot,
        WorkspaceIssueAction action,
        bool keepOpen = true) {
        var completionMessage = action.Label switch {
            "Run Build in PowerShell" => "Build check completed successfully.",
            "Install PowerShell 7" => "PowerShell install command completed.",
            _ => action.Label + " completed."
        };
        var failureMessage = action.Label switch {
            "Run Build in PowerShell" => "Build check failed with exit code ",
            "Install PowerShell 7" => "PowerShell install failed with exit code ",
            _ => action.Label + " failed with exit code "
        };
        var script = string.Join("; ", [
            "$machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')",
            "$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')",
            "$mergedPath = @($machinePath, $userPath) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique",
            "$env:PATH = ($mergedPath -join ';')",
            $"Set-Location -LiteralPath {ToPowerShellSingleQuotedLiteral(appRoot)}",
            action.Argument!,
            "Write-Host ''",
            $"if ($LASTEXITCODE -eq 0) {{ Write-Host {ToPowerShellSingleQuotedLiteral(completionMessage)} -ForegroundColor Green }} else {{ Write-Host ({ToPowerShellSingleQuotedLiteral(failureMessage)} + $LASTEXITCODE + '.') -ForegroundColor Red }}"
        ]);
        if (!keepOpen)
            script = "$ErrorActionPreference = 'Stop'; " + script + "; exit $LASTEXITCODE";
        var encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

        return new ProcessStartInfo {
            FileName = "powershell.exe",
            Arguments = $"{(keepOpen ? "-NoExit " : string.Empty)}-EncodedCommand {encodedScript}",
            WorkingDirectory = appRoot,
            UseShellExecute = true
        };
    }

    public void OpenFolderInExplorer(string? folderPath, string dialogTitle) {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return;

        try {
            Process.Start(new ProcessStartInfo {
                FileName = "explorer.exe",
                Arguments = $"\"{folderPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) {
            MessageBox.Show(
                $"Unable to open the folder.\n\n{ex.Message}",
                dialogTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    public void OpenExternalLink(string target) {
        try {
            if (target.StartsWith("chrome://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("edge://", StringComparison.OrdinalIgnoreCase)) {
                if (!TryOpenBrowserInternalUrl(target))
                    Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                return;
            }
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) {
            _onError("Open Link", ex);
        }
    }

    private static bool TryOpenBrowserInternalUrl(string url) {
        string[] candidates = url.StartsWith("chrome://", StringComparison.OrdinalIgnoreCase)
            ? [
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                             @"Google\Chrome\Application\chrome.exe"),
              ]
            : [
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
              ];

        var exe = Array.Find(candidates, File.Exists);
        if (exe is null) return false;

        Process.Start(new ProcessStartInfo(exe) {
            ArgumentList = { url },
            UseShellExecute = false
        });
        return true;
    }

    private static async Task<string?> TryFetchLatestSquadVersionAsync() {
        try {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            var json = await client.GetStringAsync(
                "https://registry.npmjs.org/@bradygaster/squad-cli/latest").ConfigureAwait(false);
            var match = Regex.Match(json, @"""version""\s*:\s*""([^""]+)""");
            if (match.Success)
                return match.Groups[1].Value;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) {
            SquadDashTrace.Write("SquadCli", $"Version check failed: {ex.Message}");
        }
        return null;
    }

    private static string ToPowerShellSingleQuotedLiteral(string value) {
        return $"'{value.Replace("'", "''")}'";
    }

}
