using System.IO;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadCastingServiceTests {
    private string _root = null!;
    private string _registry = null!;
    private RecordingRunner _runner = null!;
    private Resolver _resolver = null!;
    private bool _current;
    private SquadRuntimeBinding _binding = null!;

    [SetUp]
    public void SetUp() {
        _root = Path.Combine(Path.GetTempPath(), "SquadCastingTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, ".squad", "casting"));
        File.WriteAllText(Path.Combine(_root, ".squad", "team.md"), "# Team\n");
        _registry = Path.Combine(_root, ".squad", "casting", "registry.json");
        File.WriteAllText(_registry, """{"schema":"squad-agent-provenance/v1","agents":{"alice":{"display_name":"Alice","status":"inactive"}}}""");
        File.WriteAllText(Path.Combine(_root, ".squad", "casting", "policy.json"), """{"casting_policy_version":"1.1"}""");
        File.WriteAllText(Path.Combine(_root, ".squad", "casting", "history.json"), """{"entries":[]}""");
        _runner = new();
        _resolver = new();
        _current = true;
        _binding = Bind("2.0.0");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    private SquadRuntimeBinding Bind(string? version) {
        var candidate = new ResolvedCliCandidate(CliSelectionMode.GlobalNpm, CliInstallSource.GlobalNpm,
            CliRuntimeType.NodeScript, @"C:\Selected Node\node.exe", @"C:\Selected CLI\cli-entry.js",
            version, true, CliCapabilityStatus.Unknown, null, new(null, false, null, null));
        return new(_root, 1, candidate, SquadRuntimeCompatibility.Assess(candidate),
            SquadWorkspaceMutationSafety.Observe(_root), () => _current, () => { _current = false; return true; });
    }

    private Dictionary<string, string> Snapshot() =>
        Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllText);

    [TestCase(SquadCastingAction.Restore)]
    [TestCase(SquadCastingAction.Deactivate)]
    [TestCase(SquadCastingAction.Retire)]
    public async Task RestoreIsNotForce_UnsupportedLifecycleLeavesProtectedSnapshotUnchanged(SquadCastingAction action) {
        var before = Snapshot();
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding, new(action, "Alice", Confirmed: true));
        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Does.Contain("has not been established").And.Contain("will not edit"));
            Assert.That(_runner.Arguments, Is.Empty);
            Assert.That(_resolver.Probes, Is.Empty);
            Assert.That(Snapshot(), Is.EquivalentTo(before));
        });
    }

    [TestCase(null)]
    [TestCase("unknown")]
    [TestCase("0.12.0")]
    [TestCase("0.13.0")]
    [TestCase("1.4.0")]
    [TestCase("2.0.0-preview.1")]
    [TestCase("2.0.0+unqualified")]
    [TestCase("2.0.1")]
    [TestCase("2.1.0")]
    public async Task UnknownOrUnqualifiedRuntimeIncludingDowngrade_RejectsWithoutMutation(string? version) {
        var before = Snapshot();
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(Bind(version),
            new(SquadCastingAction.Add, "Bob", "Engineer", Confirmed: true));
        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(_runner.Arguments, Is.Empty);
            Assert.That(Snapshot(), Is.EquivalentTo(before));
        });
    }

    [TestCase("--force", "Engineer")]
    [TestCase(" --team-root ", "Engineer")]
    [TestCase("Bob", "--help")]
    [TestCase("Bob", "Dev's role")]
    [TestCase("Bob", @"a\b")]
    [TestCase("Bob \"Quoted\"", "Engineer")]
    [TestCase("Bob & whoami", "Engineer")]
    [TestCase("%PATH%", "Engineer")]
    [TestCase("!NAME!", "Engineer")]
    [TestCase("Bob\nInjected", "Engineer")]
    [TestCase("Bob | new row", "Engineer")]
    [TestCase("../Bob", "Engineer")]
    public async Task MaliciousOrQuotedValues_RejectBeforeProcessOrFileWrites(string name, string role) {
        var before = Snapshot();
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding,
            new(SquadCastingAction.Add, name, role, Confirmed: true));
        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(_runner.Arguments, Is.Empty);
            Assert.That(Snapshot(), Is.EquivalentTo(before));
        });
    }

    [TestCase("Alice")]
    [TestCase("alice")]
    [TestCase("Rai")]
    [TestCase("Fact Checker")]
    public async Task AddCannotBeUsedAsRestoreOrBuiltinReplacement(string name) {
        var before = Snapshot();
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding,
            new(SquadCastingAction.Add, name, "Engineer", Confirmed: true));
        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(_runner.Arguments, Is.Empty);
            Assert.That(Snapshot(), Is.EquivalentTo(before));
        });
    }

    [Test]
    public async Task CastDryRunIsRejected_NotPassedAsIgnoredFlag() {
        var before = Snapshot();
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding,
            new(SquadCastingAction.Add, "Bob", "Engineer", Confirmed: true, DryRun: true));
        Assert.Multiple(() => {
            Assert.That(result.Message, Does.Contain("does not support dry-run"));
            Assert.That(_runner.Arguments, Is.Empty);
            Assert.That(Snapshot(), Is.EquivalentTo(before));
        });
    }

    [Test]
    public async Task UnconfirmedMutationCannotRun() {
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding,
            new(SquadCastingAction.Add, "Bob", "Engineer"));
        Assert.That(result.Message, Does.Contain("explicitly confirm"));
        Assert.That(_runner.Arguments, Is.Empty);
    }

    [TestCase(SquadCastingAction.AddBuiltIn, "rai", false)]
    [TestCase(SquadCastingAction.RemoveBuiltIn, "fact-checker", false)]
    [TestCase(SquadCastingAction.AddBuiltIn, "all", true)]
    [TestCase(SquadCastingAction.RemoveBuiltIn, "all", true)]
    public async Task OptionalRosterOperationsUseOnlyVerifiedGrammar(SquadCastingAction action, string target, bool dryRun) {
        var before = Snapshot();
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding,
            new(action, target, Confirmed: !dryRun, DryRun: dryRun));
        var expected = new List<string> { "roster", action == SquadCastingAction.AddBuiltIn ? "add" : "remove", target };
        if (dryRun) expected.Add("--dry-run");
        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            Assert.That(_runner.Arguments.Single(), Is.EqualTo(expected));
            Assert.That(_current, Is.EqualTo(dryRun));
            Assert.That(Snapshot(), Is.EquivalentTo(before), "The host does not hand-edit even for authorized CLI actions.");
        });
    }

    [TestCase("ralph")]
    [TestCase("scribe")]
    [TestCase("rory")]
    [TestCase("rai --force")]
    public async Task UnverifiedBuiltinCannotRun(string target) {
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding,
            new(SquadCastingAction.AddBuiltIn, target, Confirmed: true));
        Assert.That(result.Success, Is.False);
        Assert.That(_runner.Arguments, Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SelectedCliOwnsMutation_SuccessAndFailureInvalidateWithoutHostFallback(bool success) {
        _runner.OnRun = () => {
            File.WriteAllText(_registry, """{"schema":"squad-agent-provenance/v1","agents":{"bob":{}}}""");
            return new(success, success ? 0 : 1, "CLI output", success ? "" : "CLI error", "CLI result");
        };
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding,
            new(SquadCastingAction.Add, "Bob Smith", "Backend Engineer", Confirmed: true));
        Assert.Multiple(() => {
            Assert.That(result.Success, Is.EqualTo(success));
            Assert.That(_runner.Arguments.Single(), Is.EqualTo(new[] { "cast", "--name", "Bob Smith", "--role", "Backend Engineer" }));
            Assert.That(_runner.Candidate, Is.SameAs(_binding.Candidate));
            Assert.That(_runner.Directory, Is.EqualTo(_root));
            Assert.That(_resolver.Probes.Single(), Is.SameAs(_binding.Candidate));
            Assert.That(_current, Is.False);
            Assert.That(File.ReadAllText(_registry), Does.Contain("\"bob\""), "Host must not roll back or repair CLI-owned partial writes.");
            Assert.That(result.Message, Does.Contain(success ? "completed" : "No host fallback"));
        });
    }

    [Test]
    public async Task ListUsesBareCastAndPreservesState() {
        var before = Snapshot();
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding, new(SquadCastingAction.List));
        Assert.That(result.Success, Is.True);
        Assert.That(_runner.Arguments.Single(), Is.EqualTo(new[] { "cast" }));
        Assert.That(_current, Is.True);
        Assert.That(Snapshot(), Is.EquivalentTo(before));
    }

    [Test]
    public void ChangedRuntimeFailsBeforeCommand_NoReResolution() {
        _resolver.OnProbe = c => c with { Version = "1.0.0" };
        Assert.ThrowsAsync<SquadRuntimeChangedException>(() =>
            new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding,
                new(SquadCastingAction.Add, "Bob", "Engineer", Confirmed: true)));
        Assert.That(_runner.Arguments, Is.Empty);
        Assert.That(_current, Is.False);
    }

    [Test]
    public async Task StateChangedWhileProbingIsRechecked() {
        _resolver.OnProbe = c => {
            File.WriteAllText(Path.Combine(_root, ".squad", "config.json"), "{ malformed");
            return c;
        };
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding,
            new(SquadCastingAction.Add, "Bob", "Engineer", Confirmed: true));
        Assert.That(result.Success, Is.False);
        Assert.That(_runner.Arguments, Is.Empty);
    }

    [Test]
    public void FailedLaunchInvalidatesBindingWithoutFallback() {
        var before = Snapshot();
        _runner.OnRun = () => throw new IOException("Process interrupted");
        Assert.ThrowsAsync<IOException>(() => new SquadCastingService(_runner, _resolver).ExecuteAsync(
            _binding, new(SquadCastingAction.Add, "Bob", "Engineer", Confirmed: true)));
        Assert.That(_runner.Arguments, Has.Count.EqualTo(1));
        Assert.That(_current, Is.False);
        Assert.That(Snapshot(), Is.EquivalentTo(before));
    }

    [Test]
    public async Task StaleBindingRejectsBeforeProbing() {
        _current = false;
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(
            _binding, new(SquadCastingAction.List));
        Assert.That(result.Success, Is.False);
        Assert.That(_resolver.Probes, Is.Empty);
        Assert.That(_runner.Arguments, Is.Empty);
    }

    [TestCase("v2.0.0", true)]
    [TestCase("2.0.0", true)]
    [TestCase("2.0.0-beta", false)]
    [TestCase("2.0.0+vendor", false)]
    [TestCase("2.0.1", false)]
    public void VerifiedCapabilityIsSourcePinnedNotMajorVersion(string version, bool supported) =>
        Assert.That(Bind(version).Assessment.VerifiedCastingOperations, Is.EqualTo(supported));

    [TestCase("""{"teamRoot":"../linked"}""")]
    [TestCase("""{"stateLocation":"external","projectKey":"abc"}""")]
    [TestCase("""{"stateBackend":"experimental"}""")]
    [TestCase("{ malformed")]
    public async Task AmbiguousOrLinkedTargetRejectsWithoutMutation(string config) {
        File.WriteAllText(Path.Combine(_root, ".squad", "config.json"), config);
        var before = Snapshot();
        var result = await new SquadCastingService(_runner, _resolver).ExecuteAsync(_binding,
            new(SquadCastingAction.AddBuiltIn, "rai", Confirmed: true));
        Assert.That(result.Success, Is.False);
        Assert.That(_runner.Arguments, Is.Empty);
        Assert.That(Snapshot(), Is.EquivalentTo(before));
    }

    private sealed class RecordingRunner : ISquadCommandRunner {
        public List<IReadOnlyList<string>> Arguments { get; } = [];
        public ResolvedCliCandidate? Candidate { get; private set; }
        public string? Directory { get; private set; }
        public Func<SquadCommandResult>? OnRun { get; set; }
        public Task<SquadCommandResult> RunAsync(SquadCliCommandDefinition command, string directory) =>
            throw new AssertionException("Must not use unbound legacy commands.");
        public Task<SquadCommandResult> RunAsync(ResolvedCliCandidate candidate, string directory,
            string displayName, IReadOnlyList<string> arguments) {
            Candidate = candidate;
            Directory = directory;
            Arguments.Add(arguments);
            return Task.FromResult(OnRun?.Invoke() ?? new(true, 0, "", "", "OK"));
        }
    }

    private sealed class Resolver : ISquadCliResolutionService {
        public List<ResolvedCliCandidate> Probes { get; } = [];
        public Func<ResolvedCliCandidate, ResolvedCliCandidate>? OnProbe { get; set; }
        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate candidate) {
            Probes.Add(candidate);
            return Task.FromResult(OnProbe?.Invoke(candidate) ?? candidate);
        }
        public Task<ResolvedCliCandidate> ResolveAsync(string directory) =>
            throw new AssertionException("Must not re-resolve or substitute selected CLI.");
        public Task<ResolvedCliCandidate> ResolveWithModeAsync(CliSelectionMode mode, string directory) =>
            throw new AssertionException("Must not change selected CLI.");
    }
}
