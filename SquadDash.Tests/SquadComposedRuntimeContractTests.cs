extern alias ProductionApp;

using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using App = ProductionApp::SquadDash;
using Layout = SquadDash.Tests.SquadCompatibilityFixtureTests.Layout;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable, Category("composed-runtime-contract")]
[Property("requirementId", "composed-runtime-contract")]
internal sealed class SquadComposedRuntimeContractTests {
    internal static string RepositoryRoot {
        get {
            for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
                 directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "Squad.SDK", "offline-test-guard.mjs")))
                    return directory.FullName;
            throw new DirectoryNotFoundException("The compatibility source fixtures and built bridge are required.");
        }
    }

    public static IEnumerable<TestCaseData> Rows() {
        foreach (var row in SquadCompatibilityFixtureTests.ReadCases().Where(row => (bool)row.Arguments[2]!))
            yield return new TestCaseData(row.Arguments[0], row.Arguments[1], false)
                .SetName($"Composed_{((Layout)row.Arguments[0]!).Id}_{row.Arguments[1] ?? "unknown"}");
        foreach (var version in new string?[] { "0.12.0", "0.13.1", "1.0.0", "2.0.0", null })
            yield return new TestCaseData(new Layout("local",
                """{"version":1,"teamRoot":".squad","stateBackend":"local"}""", "local", "local"), version, true)
                .SetName($"Composed_managed_registry_{version ?? "unknown"}");
    }

    [TestCaseSource(nameof(Rows))]
    public async Task OpenSwitchSessionCastingUpgradeAndReopen_ShareOneProductionRuntime(
        Layout layout, string? version, bool managed) {
        using var fixture = new ComposedFixture(layout, managed);
        var originalTrees = fixture.Snapshot();
        var opening = await fixture.SelectAsync(version);
        var origin = fixture.Adapter.RuntimeBinding!;
        AssertRuntime(fixture, opening, version, managed);
        var prompt = fixture.BuildPrompt(origin);
        Assert.That(prompt.PromptText.Contains(App.SquadBridgePromptBuilder.ProtectedCastingInstruction),
            Is.EqualTo(ExpectedProtection(layout, version, managed)));
        if (layout.Topology != "absent") {
            Assert.That(opening.Members.Any(member => member.Name == "Fixture Agent"), Is.True);
            Assert.That(prompt.PromptText, Does.Contain(Path.Combine(fixture.Team, "team.md")));
            Assert.That(prompt.RoutingSummary, Does.Contain("explicit-mention"));
            Assert.That(prompt.PromptText, Does.Contain("Fixture Agent"));
        }
        Assert.That(fixture.Snapshot(), Is.EqualTo(originalTrees));

        var launches = 0;
        await using var bridge = new App.SquadSdkProcess(() => {
            launches++;
            return fixture.BridgeStartInfo();
        }) {
            RuntimeBindingProvider = () => fixture.Adapter.RuntimeBinding,
            NamedAgentRoutes = [new("fixture-agent", "Fixture Agent", "QA", "# Fixture Agent", null)],
            TemporaryAgentRoute = new("offline-worker", "Offline Worker", "QA", "# Offline Worker", null)
        };
        var session = await bridge.PrepareSessionAsync(fixture.Project).WaitAsync(TimeSpan.FromSeconds(30));
        var probe = typeof(App.SquadSdkProcess).GetMethod("ProbeBridgeHealthAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.That(await (Task<bool>)probe.Invoke(bridge, null)!, Is.True, "Correlated host transport health, not provider health.");
        await bridge.RunBoundPromptAsync(prompt.PromptText, fixture.Project, origin, session).WaitAsync(TimeSpan.FromSeconds(30));
        await bridge.RunNamedAgentDirectAsync(targetAgentHandle: "fixture-agent", selectedOption: "Review Foo.cs",
            handoffContext: null, workingDirectory: fixture.Project, coordinatorSessionId: session)
            .WaitAsync(TimeSpan.FromSeconds(30));
        await bridge.RunNamedAgentDelegationAsync("Review Foo.cs", "fixture-agent", fixture.Project, session)
            .WaitAsync(TimeSpan.FromSeconds(30));
        AssertBridgeEvidence(fixture, ExpectedProtection(layout, version, managed));

        var beforeSwitchLog = File.ReadAllBytes(fixture.LogPath);
        var switchedVersion = version == "2.0.0" || version is null ? "0.12.0" : "2.0.0";
        var switchedOpening = await fixture.SelectAsync(switchedVersion);
        var switched = fixture.Adapter.RuntimeBinding!;
        AssertRuntime(fixture, switchedOpening, switchedVersion, managed);
        Assert.That(switched.Generation, Is.GreaterThan(origin.Generation));
        Assert.That(origin.IsCurrent(), Is.False);
        Assert.Throws<App.SquadRuntimeChangedException>(() => fixture.BuildPrompt(origin));
        Assert.ThrowsAsync<App.SquadRuntimeChangedException>(() =>
            bridge.RunBoundPromptAsync("Must never reach transport", fixture.Project, origin, session));
        Assert.That(File.ReadAllBytes(fixture.LogPath), Is.EqualTo(beforeSwitchLog),
            "The stale-binding negative control must fail before any wire request.");
        var switchedPrompt = fixture.BuildPrompt(switched);
        Assert.That(switchedPrompt.PromptText.Contains(App.SquadBridgePromptBuilder.ProtectedCastingInstruction),
            Is.EqualTo(ExpectedProtection(layout, switchedVersion, managed)));
        await bridge.RunBoundPromptAsync(switchedPrompt.PromptText, fixture.Project, switched, session)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var resumed = ReadLog(fixture).Where(row => row.GetProperty("type").GetString() == "composed_hook_evidence").ToArray();
        Assert.That(resumed[^1].GetProperty("protectCasting").GetBoolean(), Is.True,
            "The same session remains protected after either upgrade or rollback; ordinary tools still execute.");
        Assert.That(resumed[^1].GetProperty("allowed").GetInt32(), Is.GreaterThan(0));
        Assert.That(resumed[^1].GetProperty("denied").GetInt32(), Is.GreaterThan(0));
        await bridge.RunNamedAgentDirectAsync(targetAgentHandle: "fixture-agent", selectedOption: "Review Foo.cs",
            handoffContext: null, workingDirectory: fixture.Project, coordinatorSessionId: session)
            .WaitAsync(TimeSpan.FromSeconds(30));
        AssertNewNamedChildInheritsProtection(fixture, ExpectedProtection(layout, switchedVersion, managed), session);
        Assert.That(launches, Is.EqualTo(1), "Runtime switching must not substitute another assembled bridge.");

        await fixture.SelectAsync(version);
        Assert.That(fixture.Adapter.RuntimeBinding!.Generation, Is.GreaterThan(switched.Generation));
        await bridge.RunNamedAgentDirectAsync(targetAgentHandle: "fixture-agent", selectedOption: "Review Foo.cs",
            handoffContext: null, workingDirectory: fixture.Project, coordinatorSessionId: session)
            .WaitAsync(TimeSpan.FromSeconds(30));
        AssertNewNamedChildInheritsProtection(fixture, ExpectedProtection(layout, version, managed), session);
        Assert.That(fixture.Snapshot(), Is.EqualTo(originalTrees), "Discovery, prompting and deterministic sessions must not repair state.");
        await ExerciseUpgradeAndReopen(fixture, version, originalTrees);
        Assert.That(fixture.Processes.Calls, Has.Count.EqualTo(3));
    }

    private static bool ExpectedProtection(Layout layout, string? version, bool managed) =>
        managed || version is null or "2.0.0" ||
        layout.Id is not ("missing-config" or "absent-teamRoot" or "legacy-dot" or "local" or "external" or "worktree");

    private static void AssertRuntime(ComposedFixture fixture, App.SquadWorkspaceOpening opening, string? version, bool managed) {
        var binding = fixture.Adapter.RuntimeBinding!;
        Assert.Multiple(() => {
            Assert.That(binding.Assessment, Is.SameAs(opening.InstallationState.RuntimeAssessment));
            Assert.That(binding.WorkspaceSafety, Is.SameAs(opening.InstallationState.MutationSafety));
            Assert.That(binding.Candidate.Version, Is.EqualTo(version));
            Assert.That(binding.Candidate.IsAvailable, Is.EqualTo(version is not null));
            Assert.That(binding.Assessment.Lane, Is.EqualTo(version switch {
                "0.12.0" => App.SquadRuntimeLane.Legacy012, "0.13.1" => App.SquadRuntimeLane.Legacy013,
                "1.0.0" => App.SquadRuntimeLane.One, "2.0.0" => App.SquadRuntimeLane.Two,
                _ => App.SquadRuntimeLane.Unknown
            }));
            Assert.That(binding.ProtectCasting, Is.EqualTo(ExpectedProtection(fixture.Layout, version, managed)));
            Assert.That(App.PersonalSquadPresentation.IsAvailable(binding), Is.EqualTo(version is not (null or "2.0.0")));
            Assert.That(opening.InstallationState.SquadFolderPath, Is.EqualTo(fixture.Team));
        });
    }

    private static JsonElement[] ReadLog(ComposedFixture fixture) =>
        File.ReadAllLines(fixture.LogPath).Select(line => {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }).ToArray();

    private static void AssertNewNamedChildInheritsProtection(ComposedFixture fixture, bool wireProtection,
        string coordinatorSessionId) {
        var log = ReadLog(fixture);
        var request = log.Last(row => row.GetProperty("type").GetString() == "named_agent");
        Assert.That(request.GetProperty("protectCasting").GetBoolean(), Is.EqualTo(wireProtection));
        Assert.That(request.GetProperty("sessionId").GetString(), Is.EqualTo(coordinatorSessionId));
        Assert.That(request.TryGetProperty("handoffContext", out _), Is.False,
            "No child session identity is supplied as handoff context.");
        Assert.That(request.TryGetProperty("namedAgentSessionId", out _), Is.False,
            "The composed host call requests a fresh named child, not cached-child reuse.");
        var hookEvidence = log.Where(row => row.GetProperty("type").GetString() == "composed_hook_evidence").ToArray();
        var evidence = hookEvidence[^1];
        Assert.That(evidence.GetProperty("route").GetString(), Is.EqualTo("named_agent"));
        Assert.That(evidence.GetProperty("requestId").GetString(), Is.EqualTo(request.GetProperty("requestId").GetString()));
        var childSessionId = evidence.GetProperty("sessionId").GetString();
        Assert.That(childSessionId, Is.Not.Null.And.Not.Empty);
        Assert.That(hookEvidence.SkipLast(1).Select(row => row.GetProperty("sessionId").GetString()),
            Does.Not.Contain(childSessionId), "A fresh child is created rather than reusing any earlier session.");
        Assert.That(evidence.GetProperty("protectCasting").GetBoolean(), Is.True,
            "The fresh named child inherits sticky parent protection, even when its wire flag is false.");
        Assert.That(evidence.GetProperty("allowed").GetInt32(), Is.GreaterThan(0));
        Assert.That(evidence.GetProperty("denied").GetInt32(), Is.GreaterThan(0));
    }

    private static void AssertBridgeEvidence(ComposedFixture fixture, bool expectedProtection) {
        var log = ReadLog(fixture);
        var wire = log.Where(row => row.GetProperty("type").GetString() is "prepare_session" or "prompt" or "named_agent" or "delegate").ToArray();
        Assert.That(wire.Select(row => row.GetProperty("type").GetString()),
            Is.EqualTo(new[] { "prepare_session", "prompt", "named_agent", "delegate" }));
        Assert.That(wire.Select(row => row.GetProperty("requestId").GetString()), Is.Unique);
        foreach (var row in wire) {
            Assert.That(row.GetProperty("protectCasting").GetBoolean(), Is.EqualTo(expectedProtection));
            Assert.That(row.GetProperty("castingTeamRoot").GetString(), Is.EqualTo(fixture.Team));
            Assert.That(row.GetProperty("castingProtectedPaths").EnumerateArray().Select(value => value.GetString()),
                Is.EquivalentTo(new[] { "registry.json", "history.json", "policy.json" }
                    .Select(name => Path.Combine(fixture.Team, "casting", name))));
        }
        var health = log.Single(row => row.GetProperty("type").GetString() == "health_check");
        Assert.That(health.GetProperty("requestId").GetString(), Is.Not.Empty);
        var evidence = log.Where(row => row.GetProperty("type").GetString() == "composed_hook_evidence").ToArray();
        Assert.That(evidence.Select(row => row.GetProperty("route").GetString()),
            Does.Contain("delegate_roster_agent").And.Contain("delegate_temporary_agent").And.Contain("named_agent").And.Contain("delegate"));
        foreach (var row in evidence) {
            Assert.That(row.GetProperty("protectCasting").GetBoolean(), Is.EqualTo(expectedProtection));
            Assert.That(row.GetProperty("allowed").GetInt32(), Is.GreaterThan(0));
            Assert.That(row.GetProperty("denied").GetInt32(), expectedProtection ? Is.GreaterThan(0) : Is.Zero);
            Assert.That(row.GetProperty("castingTeamRoots").EnumerateArray().Select(value => value.GetString()), Does.Contain(fixture.Team));
        }
        foreach (var child in evidence.Where(row => row.GetProperty("route").GetString()!.StartsWith("delegate_"))) {
            Assert.That(child.GetProperty("parentSessionId").GetString(), Is.Not.Empty);
            Assert.That(child.GetProperty("maliciousChildProtectCasting").GetBoolean(), Is.False);
        }
    }

    private static async Task ExerciseUpgradeAndReopen(ComposedFixture fixture, string? version,
        SortedDictionary<string, string> originalTrees) {
        var candidate = fixture.Adapter.RuntimeBinding!.Candidate;
        var service = fixture.UpgradeService();
        var preview = await service.DryRunAsync(candidate, fixture.Project);
        // Task 001's worktree points at the MAIN checkout's team. It is not the
        // worktree-local layout qualified separately by the Step 8 safety tests.
        var qualified = version == "0.12.0" && fixture.Layout.Id is "missing-config" or "absent-teamRoot" or "legacy-dot" or "local";
        Assert.That(preview.Status, Is.EqualTo(qualified ? App.WorkspaceUpgradePreviewStatus.Complete : App.WorkspaceUpgradePreviewStatus.Unavailable),
            preview.ErrorMessage);
        Assert.That(preview.Approval is not null, Is.EqualTo(qualified));
        Assert.That(preview.HasNoChanges, Is.False);
        Assert.That((await service.UpgradeAsync(candidate, fixture.Project)).Outcome, Is.EqualTo(App.WorkspaceUpgradeOutcome.Blocked));
        Assert.That(fixture.Commands.Calls, Is.Empty);
        Assert.That(fixture.Snapshot(), Is.EqualTo(originalTrees));

        // Unavailable lanes can retain an earlier Later decision at the store boundary;
        // this does not imply that their unavailable preview exposes an enabled UI action.
        await fixture.Pending().SavePendingAsync(fixture.Project, "0.12.0");
        var pending = await fixture.Pending().GetAsync(fixture.Project);
        var persisted = fixture.PersistenceSnapshot();
        for (var reopen = 0; reopen < 2; reopen++) {
            fixture.Open(candidate);
            Assert.That(fixture.Snapshot(), Is.EqualTo(originalTrees));
            Assert.That(fixture.PersistenceSnapshot(), Is.EqualTo(persisted));
            Assert.That(await fixture.Pending().GetAsync(fixture.Project), Is.EqualTo(pending));
        }
        if (!qualified) {
            Assert.That((await service.PrepareAsync(candidate, fixture.Project)).Prepared, Is.False);
            Assert.That(service.GetRecovery(fixture.Project), Is.Null);
            Assert.That(fixture.Commands.Calls, Is.Empty);
            return;
        }

        preview = await service.DryRunAsync(candidate, fixture.Project);
        Assert.That(preview.Approval!.TryApprove(candidate, fixture.Project), Is.True, preview.Approval.ErrorMessage);
        Assert.That((await service.PrepareAsync(candidate, fixture.Project)).Prepared, Is.True);
        fixture.Commands.Handler = arguments => {
            Assert.That(arguments, Is.EqualTo(new[] { "upgrade" }));
            File.WriteAllText(Path.Combine(fixture.Team, "team.md"), "partial offline CLI bytes\n");
            return new(false, 17, "", "fixture nonzero exit", "Synthetic failure");
        };
        var failed = await service.UpgradeAsync(candidate, fixture.Project);
        if (fixture.Adapter.RuntimeBinding!.ProtectCasting) {
            Assert.That(failed.Outcome, Is.EqualTo(App.WorkspaceUpgradeOutcome.Blocked));
            Assert.That(failed.Summary, Does.Contain("Casting protection blocked"));
            Assert.That(fixture.Commands.Calls, Is.Empty);
            Assert.That(service.GetRecovery(fixture.Project)!.State, Is.EqualTo("blocked"));
            Assert.That((await fixture.Pending().GetAsync(fixture.Project)).IsPending, Is.True);
            persisted = fixture.PersistenceSnapshot();
            for (var reopen = 0; reopen < 2; reopen++) {
                Assert.That(fixture.Open(candidate).Recovery!.State, Is.EqualTo("blocked"));
                Assert.That(fixture.Snapshot(), Is.EqualTo(originalTrees));
                Assert.That(fixture.PersistenceSnapshot(), Is.EqualTo(persisted));
            }
            return;
        }
        Assert.That(failed.Outcome, Is.EqualTo(App.WorkspaceUpgradeOutcome.PartialWrites));
        Assert.That(failed.FailureCause, Is.EqualTo(App.WorkspaceUpgradeOutcome.NonzeroExit));
        var failedTrees = fixture.Snapshot();
        Assert.That(failedTrees, Is.Not.EqualTo(originalTrees), "Negative control: snapshot must detect actual partial bytes.");
        var journal = service.GetRecovery(fixture.Project)!;
        Assert.That(journal.CanRestore, Is.True);
        persisted = fixture.PersistenceSnapshot();
        for (var reopen = 0; reopen < 2; reopen++) {
            var reopened = fixture.Open(candidate);
            Assert.That(reopened.Recovery!.AttemptId, Is.EqualTo(journal.AttemptId));
            Assert.That(fixture.Snapshot(), Is.EqualTo(failedTrees));
            Assert.That(fixture.PersistenceSnapshot(), Is.EqualTo(persisted));
        }
        Assert.That(fixture.Commands.Calls, Has.Count.EqualTo(1), "Open cannot retry or restore automatically.");
        service = fixture.UpgradeService();
        Assert.That((await service.RestoreAsync(fixture.Project)).Success, Is.True);
        Assert.That(fixture.Snapshot(), Is.EqualTo(originalTrees));
        fixture.Open(candidate);
        Assert.That(fixture.Snapshot(), Is.EqualTo(originalTrees));
        Assert.That(fixture.Commands.Calls, Has.Count.EqualTo(1), "Explicit restoration does not execute a CLI.");

        var fresh = await service.DryRunAsync(candidate, fixture.Project);
        Assert.That(fresh.Approval!.TryApprove(candidate, fixture.Project), Is.True);
        Assert.That((await service.PrepareAsync(candidate, fixture.Project)).Prepared, Is.True);
        fixture.Commands.Handler = arguments => {
            if (arguments[0] == "upgrade")
                foreach (var reported in fresh.SafeAdditionsOrRefreshes.Concat(fresh.TrackedLocalChangesAtRisk).Concat(fresh.GeneratedFilesAtRisk)) {
                    var path = App.WorkspaceUpgradeFilePreviewService.ResolveCurrentPath(fixture.Project, reported)!;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, $"Offline fixture output for {reported}\n");
                }
            return new(true, 0, "", "", "Synthetic success");
        };
        var retry = await service.UpgradeAsync(candidate, fixture.Project);
        Assert.That(retry.Outcome, Is.EqualTo(App.WorkspaceUpgradeOutcome.VerifiedSuccess), retry.Summary);
        Assert.That(fixture.Commands.Calls.Select(call => call.Command), Is.EqualTo(new[] { "upgrade", "upgrade", "doctor" }));
        Assert.That(fixture.Commands.Calls.All(call => call.Candidate == candidate && call.Workspace == fixture.Project), Is.True);
        Assert.That((await fixture.Pending().GetAsync(fixture.Project)).IsPending, Is.False);
        var successTrees = fixture.Snapshot();
        fixture.Open(candidate);
        fixture.Open(candidate);
        Assert.That(fixture.Snapshot(), Is.EqualTo(successTrees));
    }

    private sealed class ComposedFixture : IDisposable {
        private readonly TestWorkspace _workspace = new();
        private readonly string? _originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        private readonly Dictionary<string, string> _roots;
        private readonly App.SquadCliSelectionStore _selection;
        private readonly App.SquadCliResolutionService _resolver;
        private readonly string _settingsPath;
        private readonly string _recoveryRoot;
        internal Layout Layout { get; }
        internal string Project { get; }
        internal string Team { get; }
        internal string LogPath => _workspace.GetPath("bridge.jsonl");
        internal ProbeRunner Processes { get; } = new();
        internal CommandRunner Commands { get; } = new();
        internal App.SquadCliAdapter Adapter { get; }

        internal ComposedFixture(Layout layout, bool managed) {
            Layout = layout;
            Project = _workspace.GetPath("project");
            var main = _workspace.GetPath("main");
            var linked = _workspace.GetPath("linked", ".squad");
            var profile = _workspace.GetPath("profile");
            var absent = _workspace.GetPath("absent", ".squad");
            var worktree = layout.Topology.StartsWith("worktree", StringComparison.Ordinal);
            var configRoot = worktree ? main : Project;
            Team = layout.Topology switch {
                "linked" or "worktree-linked" => linked,
                "external" => Path.Combine(profile, "squad", "projects", "fixture"),
                "absent" => absent,
                _ => Path.Combine(configRoot, ".squad")
            };
            Directory.CreateDirectory(Project);
            Directory.CreateDirectory(Path.Combine(configRoot, ".squad"));
            Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "fixture"));
            Directory.CreateDirectory(profile);
            if (worktree) File.WriteAllText(Path.Combine(Project, ".git"), "gitdir: ..\\main\\.git\\worktrees\\fixture\n");
            else Directory.CreateDirectory(Path.Combine(Project, ".git"));
            if (layout.Config is not null) File.WriteAllText(Path.Combine(configRoot, ".squad", "config.json"), layout.Config);
            if (layout.Topology != "absent") {
                Directory.CreateDirectory(Path.Combine(Team, "agents", "fixture-agent"));
                File.WriteAllText(Path.Combine(Team, "team.md"),
                    "# Squad Team\n\n## Members\n\n| Name | Role | Charter | Status |\n|---|---|---|---|\n| Fixture Agent | QA | `.squad/agents/fixture-agent/charter.md` | Active |\n");
                File.WriteAllText(Path.Combine(Team, "agents", "fixture-agent", "charter.md"), "# Fixture Agent - QA\n");
                File.WriteAllText(Path.Combine(Team, "routing.md"),
                    "# Routing\n\n| Work Type | Route To | Examples |\n|---|---|---|\n| Testing | Fixture Agent | NUnit, QA |\n");
                Directory.CreateDirectory(Path.Combine(Team, "casting"));
                File.WriteAllText(Path.Combine(Team, "casting", "registry.json"), managed
                    ? """{"managed":true,"agents":{"fixture-agent":{"persistent_name":"Fixture Agent","status":"active"}}}"""
                    : """{"agents":{"fixture-agent":{"persistent_name":"Fixture Agent","status":"active"}}}""");
            }
            _roots = new() { ["project"] = Project, ["main"] = main, ["linked"] = linked, ["profile"] = profile, ["absent"] = absent };
            _settingsPath = _workspace.GetPath("host", "settings.json");
            _recoveryRoot = _workspace.GetPath("recovery");
            _selection = new(new App.ApplicationSettingsStore(_settingsPath));
            _resolver = new(Processes, new App.SystemEnvironmentProvider(), _selection);
            Adapter = new(new App.WorkspacePathsProvider(RepositoryRoot), _resolver);
            Environment.SetEnvironmentVariable("APPDATA", profile);
        }

        internal async Task<App.SquadWorkspaceOpening> SelectAsync(string? version) {
            var executable = _workspace.GetPath("cli", (version ?? "unknown") + ".exe");
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            File.WriteAllText(executable, "Never execute: only the injected process runner may observe this identity.");
            Processes.ExpectedExecutable = executable;
            Processes.Version = version;
            await _selection.SaveSelectionAsync(Project, App.CliSelectionMode.CustomPath, executable);
            var generation = Adapter.BeginRuntimeRefresh(Project);
            var candidate = await _resolver.ResolveAsync(Project);
            var opening = Open(candidate);
            Assert.That(Adapter.TryPublishRuntime(generation, Project, candidate, opening.InstallationState), Is.True);
            return opening;
        }

        internal App.SquadWorkspaceOpening Open(App.ResolvedCliCandidate candidate) =>
            new App.SquadWorkspaceOpeningService(recoveryStore: new App.WorkspaceUpgradeRecoveryStore(_recoveryRoot)).Open(Project, candidate);
        internal App.BuildResult BuildPrompt(App.SquadRuntimeBinding binding) =>
            new App.SquadBridgePromptBuilder { RuntimeBindingProvider = () => Adapter.RuntimeBinding }
                .Build("@fixture-agent Review Foo.cs", "", null, null, null, Project, expectedRuntimeBinding: binding);
        internal App.WorkspacePendingUpgradeStore Pending() => new(new App.ApplicationSettingsStore(_settingsPath));
        internal App.WorkspaceUpgradeService UpgradeService() =>
            new(Commands, new App.SquadInstallerService(Commands, _resolver), _resolver,
                true, ["upgrade", "--dry-run"], "Not source-qualified.",
                recoveryStore: new App.WorkspaceUpgradeRecoveryStore(_recoveryRoot), pendingStore: Pending()) {
                RuntimeBindingProvider = () => Adapter.RuntimeBinding
            };
        internal SortedDictionary<string, string> Snapshot() => CompatibilityTreeSnapshot.Capture(_roots);
        internal SortedDictionary<string, string> PersistenceSnapshot() => CompatibilityTreeSnapshot.Capture(
            new Dictionary<string, string> { ["host"] = Path.GetDirectoryName(_settingsPath)!, ["recovery"] = _recoveryRoot });
        internal ProcessStartInfo BridgeStartInfo() {
            var start = new ProcessStartInfo("node") {
                WorkingDirectory = RepositoryRoot, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("--import");
            start.ArgumentList.Add(new Uri(Path.Combine(RepositoryRoot, "Squad.SDK", "offline-test-guard.mjs")).AbsoluteUri);
            start.ArgumentList.Add(Path.Combine(RepositoryRoot, "SquadDash.Tests", "Fixtures", "SquadCompatibility", "composed-bridge.mjs"));
            start.ArgumentList.Add(LogPath);
            return start;
        }
        public void Dispose() {
            Environment.SetEnvironmentVariable("APPDATA", _originalAppData);
            _workspace.Dispose();
        }
    }

    private sealed class ProbeRunner : App.IProcessRunner {
        internal string ExpectedExecutable { get; set; } = "";
        internal string? Version { get; set; }
        internal List<string> Calls { get; } = [];
        public Task<App.CliInvocationResult> RunAsync(string fileName, string[] args, TimeSpan timeout) {
            Assert.That(fileName, Is.EqualTo(ExpectedExecutable));
            Assert.That(args, Is.EqualTo(new[] { "--version" }), "Discovery may not acquire versions or invoke update/help.");
            Calls.Add(fileName);
            return Task.FromResult(new App.CliInvocationResult(0, Version is null ? "unrecognized fixture output" : $"squad {Version}", "", false));
        }
    }

    private sealed record CommandCall(App.ResolvedCliCandidate Candidate, string Workspace, string Command);
    private sealed class CommandRunner : App.ISquadCommandRunner {
        internal List<CommandCall> Calls { get; } = [];
        internal Func<IReadOnlyList<string>, App.SquadCommandResult>? Handler { get; set; }
        public Task<App.SquadCommandResult> RunAsync(App.SquadCliCommandDefinition command, string activeDirectory) =>
            throw new AssertionException("Unbound process execution is forbidden.");
        public Task<App.SquadCommandResult> RunAsync(App.ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments) =>
            throw new AssertionException("Upgrade must propagate cancellation.");
        public Task<App.SquadCommandResult> RunAsync(App.ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments, CancellationToken cancellationToken) {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.That(commandArguments, Has.Count.EqualTo(1));
            Assert.That(commandArguments[0], Is.EqualTo("upgrade").Or.EqualTo("doctor"));
            Calls.Add(new(candidate, activeDirectory, commandArguments[0]));
            return Task.FromResult(Handler?.Invoke(commandArguments) ?? throw new AssertionException("Unexpected mutation attempt."));
        }
    }
}
