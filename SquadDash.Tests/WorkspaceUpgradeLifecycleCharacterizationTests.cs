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
    public async Task AutomaticApply_IsDisabledWithoutCommandsWritesOrPendingStateChanges(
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
            IWorkspaceUpgradePreviewOutputSource? previewOutputSource = null) =>
            new(Runner, new SquadInstallerService(Runner, Resolver), Resolver,
                true, ["upgrade", "--dry-run"], "Preview unavailable.",
                previewOutputSource, recoveryStore ?? OpenRecoveryStore());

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

    internal sealed class StrictRunner : ISquadCommandRunner
    {
        internal int InvocationCount { get; private set; }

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
