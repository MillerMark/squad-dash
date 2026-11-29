using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class WorkspaceUpgradeLifecycleCharacterizationTests
{
    // MainWindow.OpenWorkspaceUpgradeSummaryAsync owns the private Later/apply callbacks.
    // These tests execute their durable service/store seams, not WPF window creation,
    // candidate fallback, badge refresh, window closing or the passive diff viewer.
    [TestCase("linked")]
    [TestCase("external")]
    public async Task LaterStoreSeam_PersistsPendingWithoutCommandsOrTreeWrites_AndReopens(string topology)
    {
        using var fixture = new LifecycleFixture(topology);
        var before = fixture.Snapshot();
        var store = fixture.OpenStore();
        Assert.That(await store.GetAsync(fixture.Project), Is.EqualTo(WorkspacePendingUpgradeState.None));

        await store.SavePendingAsync(fixture.Project, " 0.13.1 ");

        var pending = new WorkspacePendingUpgradeState(true, "0.13.1", null);
        Assert.That(await store.GetAsync(fixture.Project), Is.EqualTo(pending));
        Assert.That(await fixture.OpenStore().GetAsync(fixture.Project), Is.EqualTo(pending));
        fixture.AssertDiskState(pending);
        fixture.AssertReaderReopenDoesNotWrite(before);
        Assert.That(fixture.Runner.Invocations, Is.Empty,
            "The Later store seam must not invoke upgrade, doctor or discovery commands.");
    }

    [TestCase("linked", false)]
    [TestCase("external", false)]
    [TestCase("linked", true)]
    [TestCase("external", true)]
    [Category("CharacterizedDefect")]
    public async Task FailedApply_RetryAndReopen_NoRollbackOrJournal_IsCharacterizedDefect(
        string topology, bool partialWrites)
    {
        using var fixture = new LifecycleFixture(topology);
        var store = fixture.OpenStore();
        await store.SavePendingAsync(fixture.Project, fixture.Candidate.Version!);
        var pending = new WorkspacePendingUpgradeState(true, "0.13.1", null);
        var pendingBytes = File.ReadAllBytes(fixture.SettingsPath);
        var settingsBefore = fixture.SettingsSnapshot();
        var before = fixture.Snapshot();
        var projectFile = Path.Combine(fixture.Project, "upgrade-marker.txt");
        var teamFile = Path.Combine(fixture.Team, "upgrade-marker.txt");

        fixture.Runner.Enqueue(() =>
        {
            if (partialWrites)
            {
                File.WriteAllText(projectFile, "partial project\n");
                File.WriteAllText(teamFile, "partial team\n");
            }
            return new SquadCommandResult(false, 23,
                partialWrites ? "overwrite upgrade-marker.txt" : "",
                "fixture apply failure", "fixture apply failure");
        });

        var failed = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);

        Assert.Multiple(() =>
        {
            Assert.That(failed.Success, Is.False);
            Assert.That(failed.IsPartial, Is.EqualTo(partialWrites));
            Assert.That(failed.ErrorMessage, Is.EqualTo("fixture apply failure"));
            Assert.That(failed.SafeAdditionsOrRefreshes,
                Is.EqualTo(partialWrites ? new[] { "upgrade-marker.txt" } : Array.Empty<string>()));
            Assert.That(failed.TrackedLocalChangesAtRisk, Is.Empty);
            Assert.That(failed.GeneratedFilesAtRisk, Is.Empty);
            Assert.That(fixture.Runner.Invocations, Has.Count.EqualTo(1));
            Assert.That(fixture.Resolver.Calls, Is.Empty, "Failed apply must not run doctor/re-resolution.");
            Assert.That(fixture.Resolver.ProbeCalls, Is.Empty,
                "Failed apply must not probe the selected CLI after the failed mutation.");
            Assert.That(File.ReadAllBytes(fixture.SettingsPath), Is.EqualTo(pendingBytes));
            Assert.That(fixture.SettingsSnapshot(), Is.EqualTo(settingsBefore));
        });
        fixture.AssertInvocation(0, "Apply Workspace Upgrade", "upgrade");
        Assert.That(await store.GetAsync(fixture.Project), Is.EqualTo(pending));
        Assert.That(await fixture.OpenStore().GetAsync(fixture.Project), Is.EqualTo(pending));
        fixture.AssertDiskState(pending);

        // Defect SQUADCOMPAT-20261124-009 (arjun-sen), not an approved safety contract:
        // failed apply leaves bytes in place, writes no recovery journal, and persists
        // no failure/partial status beyond the already-pending record.
        var afterFailure = new SortedDictionary<string, string>(before, StringComparer.Ordinal);
        if (partialWrites)
        {
            afterFailure[@"project\upgrade-marker.txt"] = Hash("partial project\n");
            afterFailure[fixture.TeamSnapshotKey + @"\upgrade-marker.txt"] = Hash("partial team\n");
        }
        Assert.That(fixture.Snapshot(), Is.EqualTo(afterFailure),
            "Exact whole-tree diff: only the fake runner's two partial writes may survive.");
        fixture.AssertReaderReopenDoesNotWrite(afterFailure);

        fixture.Runner.Enqueue(() =>
        {
            Assert.That(File.ReadAllText(projectFile),
                Is.EqualTo(partialWrites ? "partial project\n" : "original project\n"));
            Assert.That(File.ReadAllText(teamFile),
                Is.EqualTo(partialWrites ? "partial team\n" : "original team\n"));
            File.WriteAllText(projectFile, "recovered project\n");
            File.WriteAllText(teamFile, "recovered team\n");
            return new SquadCommandResult(true, 0, "overwrite upgrade-marker.txt", "", "fixture retry");
        });
        fixture.Runner.Enqueue(() => new SquadCommandResult(true, 0, "", "", "fixture doctor"));

        // Recovery is a second full apply, not a journal-based resume or rollback.
        var recovered = await fixture.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(recovered.Success, Is.True);
            Assert.That(recovered.IsPartial, Is.False);
            Assert.That(recovered.ErrorMessage, Is.Null);
            Assert.That(fixture.Runner.Invocations, Has.Count.EqualTo(3));
            Assert.That(fixture.Runner.RemainingResults, Is.Zero);
            Assert.That(fixture.Resolver.Calls, Is.EqualTo(new[] { fixture.Project }));
            Assert.That(fixture.Resolver.ProbeCalls, Is.EqualTo(new[] { fixture.Candidate }),
                "Successful apply revalidates the selected CLI before Doctor uses it.");
            Assert.That(File.ReadAllBytes(fixture.SettingsPath), Is.EqualTo(pendingBytes),
                "The service itself never resolves pending state; MainWindow owns that callback.");
            Assert.That(fixture.SettingsSnapshot(), Is.EqualTo(settingsBefore));
        });
        fixture.AssertInvocation(1, "Apply Workspace Upgrade", "upgrade");
        fixture.AssertInvocation(2, "Run Squad Doctor", "doctor");
        Assert.That(await fixture.OpenStore().GetAsync(fixture.Project), Is.EqualTo(pending));

        // Execute the success callback's persistence seam explicitly, not a fake coordinator.
        var resolvingStarted = DateTimeOffset.UtcNow;
        await store.SaveResolvedAsync(fixture.Project);
        var resolvingFinished = DateTimeOffset.UtcNow;
        var resolved = await store.GetAsync(fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(resolved.IsPending, Is.False);
            Assert.That(resolved.RecordedCliVersion, Is.EqualTo("0.13.1"));
            Assert.That(resolved.ResolvedAt, Is.Not.Null);
            Assert.That(resolved.ResolvedAt, Is.InRange(resolvingStarted, resolvingFinished));
        });
        Assert.That(await fixture.OpenStore().GetAsync(fixture.Project), Is.EqualTo(resolved));
        fixture.AssertDiskState(resolved);

        var afterRetry = new SortedDictionary<string, string>(before, StringComparer.Ordinal)
        {
            [@"project\upgrade-marker.txt"] = Hash("recovered project\n"),
            [fixture.TeamSnapshotKey + @"\upgrade-marker.txt"] = Hash("recovered team\n")
        };
        Assert.That(fixture.Snapshot(), Is.EqualTo(afterRetry),
            "Pre-seeded host files must remain stable; retry changes exactly the two declared files.");
        var resolvedSettings = fixture.SettingsSnapshot();
        fixture.AssertReaderReopenDoesNotWrite(afterRetry);
        Assert.That(await fixture.OpenStore().GetAsync(fixture.Project), Is.EqualTo(resolved));
        Assert.That(fixture.SettingsSnapshot(), Is.EqualTo(resolvedSettings));
        Assert.That(fixture.Runner.Invocations, Has.Count.EqualTo(3));
    }

    private static string Hash(string text) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private sealed class LifecycleFixture : IDisposable
    {
        private readonly TestWorkspace _workspace = new();
        private readonly string? _originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        private readonly Dictionary<string, string> _roots;

        public LifecycleFixture(string topology)
        {
            Project = _workspace.GetPath("project");
            SettingsPath = _workspace.GetPath("settings", "settings.json");
            var profile = _workspace.GetPath("profile");
            Environment.SetEnvironmentVariable("APPDATA", profile);
            var external = topology == "external";
            Team = external
                ? Path.Combine(profile, "squad", "projects", "fixture")
                : _workspace.GetPath("linked", ".squad");
            TeamSnapshotKey = external ? @"profile\squad\projects\fixture" : @"linked\.squad";
            _workspace.CreateFile(@"project\.squad\config.json", external
                ? """{"version":1,"teamRoot":".","stateLocation":"external","projectKey":"fixture"}"""
                : """{"version":1,"teamRoot":"..\\linked\\.squad","stateBackend":"local"}""");
            Directory.CreateDirectory(Team);
            File.WriteAllText(Path.Combine(Team, "team.md"), "# Existing team\n");
            _workspace.CreateFile(@"project\upgrade-marker.txt", "original project\n");
            File.WriteAllText(Path.Combine(Team, "upgrade-marker.txt"), "original team\n");
            _roots = new Dictionary<string, string>
            {
                ["project"] = Project,
                ["linked"] = _workspace.GetPath("linked"),
                ["profile"] = profile,
                ["absent"] = _workspace.GetPath("absent")
            };

            Candidate = new ResolvedCliCandidate(
                CliSelectionMode.Auto, CliInstallSource.NativeOther, CliRuntimeType.NativeExecutable,
                _workspace.GetPath("never-execute-squad.exe"), null, "0.13.1", true,
                CliCapabilityStatus.Supported, null, new CliUpdateInstruction(null, false, null, null));
            // Explicitly seed host-owned files using the selected legacy runtime before measuring deltas.
            var repair = SquadInstallerService.EnsureSquadDashUniverseFiles(Project, Candidate);
            Assert.That(repair.Success, Is.True, repair.Message);
            Resolver = new RecordingResolver(Candidate);
            Service = new WorkspaceUpgradeService(Runner, new SquadInstallerService(Runner, Resolver), Resolver);
        }

        public string Project { get; }
        public string Team { get; }
        public string TeamSnapshotKey { get; }
        public string SettingsPath { get; }
        public ResolvedCliCandidate Candidate { get; }
        public StrictRunner Runner { get; } = new();
        public RecordingResolver Resolver { get; }
        public WorkspaceUpgradeService Service { get; }

        public WorkspacePendingUpgradeStore OpenStore() =>
            new(new ApplicationSettingsStore(SettingsPath));

        public SortedDictionary<string, string> Snapshot() => CompatibilityTreeSnapshot.Capture(_roots);

        public SortedDictionary<string, string> SettingsSnapshot() =>
            CompatibilityTreeSnapshot.Capture(new Dictionary<string, string>
            {
                ["settings"] = Path.GetDirectoryName(SettingsPath)!
            });

        public void AssertDiskState(WorkspacePendingUpgradeState expected)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            var entries = document.RootElement.GetProperty("WorkspacePendingUpgradeByWorkspace")
                .EnumerateObject().ToArray();
            Assert.That(entries, Has.Length.EqualTo(1));
            Assert.That(entries[0].Name, Is.EqualTo(Project).IgnoreCase);
            Assert.That(entries[0].Value.EnumerateObject().Select(property => property.Name),
                Is.EquivalentTo(new[] { "IsPending", "RecordedCliVersion", "ResolvedAt" }),
                "No journal, partial-progress or deferred-reason field is persisted today.");
            Assert.That(entries[0].Value.Deserialize<WorkspacePendingUpgradeState>(), Is.EqualTo(expected));
        }

        public void AssertReaderReopenDoesNotWrite(SortedDictionary<string, string> expected)
        {
            Assert.That(SquadWorkspaceLayoutResolver.Resolve(Project)!.TeamSquadFolderPath, Is.EqualTo(Team));
            Assert.That(new SquadInstallationStateService().GetState(Project, Candidate).IsWorkspaceInitialized,
                Is.True);
            _ = new SquadTeamRosterLoader().Load(Project);
            Assert.That(Snapshot(), Is.EqualTo(expected));
        }

        public void AssertInvocation(int index, string displayName, params string[] arguments)
        {
            var invocation = Runner.Invocations[index];
            Assert.Multiple(() =>
            {
                Assert.That(invocation.Candidate, Is.EqualTo(Candidate));
                Assert.That(invocation.Directory, Is.EqualTo(Project));
                Assert.That(invocation.DisplayName, Is.EqualTo(displayName));
                Assert.That(invocation.Arguments, Is.EqualTo(arguments));
            });
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("APPDATA", _originalAppData);
            _workspace.Dispose();
        }
    }

    private sealed record Invocation(
        ResolvedCliCandidate Candidate, string Directory, string DisplayName, string[] Arguments);

    private sealed class StrictRunner : ISquadCommandRunner
    {
        private readonly Queue<Func<SquadCommandResult>> _results = new();
        public List<Invocation> Invocations { get; } = new();
        public int RemainingResults => _results.Count;
        public void Enqueue(Func<SquadCommandResult> result) => _results.Enqueue(result);

        public Task<SquadCommandResult> RunAsync(SquadCliCommandDefinition command, string activeDirectory) =>
            throw new AssertionException("Unexpected unresolved command: " + command.DisplayName);

        public Task<SquadCommandResult> RunAsync(
            ResolvedCliCandidate candidate, string activeDirectory, string displayName,
            IReadOnlyList<string> commandArguments)
        {
            Invocations.Add(new Invocation(candidate, activeDirectory, displayName, commandArguments.ToArray()));
            Assert.That(_results, Is.Not.Empty, "Unexpected command: " + displayName);
            return Task.FromResult(_results.Dequeue()());
        }
    }

    private sealed class RecordingResolver(ResolvedCliCandidate candidate) : ISquadCliResolutionService
    {
        public List<string> Calls { get; } = new();
        public List<ResolvedCliCandidate> ProbeCalls { get; } = new();
        public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir)
        {
            Calls.Add(workspaceDir);
            return Task.FromResult(candidate);
        }

        public Task<ResolvedCliCandidate> ResolveWithModeAsync(CliSelectionMode mode, string workspaceDir) =>
            throw new AssertionException("Unexpected CLI selection.");

        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate resolvedCandidate)
        {
            ProbeCalls.Add(resolvedCandidate);
            return Task.FromResult(candidate);
        }
    }
}
