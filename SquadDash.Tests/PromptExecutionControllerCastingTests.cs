using System.Reflection;

namespace SquadDash.Tests;

[TestFixture, Apartment(System.Threading.ApartmentState.STA)]
internal sealed class PromptExecutionControllerCastingTests {
    private TestWorkspace _workspace = null!;
    private SquadCliAdapter _adapter = null!;
    private readonly List<string> _lines = [];
    private readonly List<string> _prompts = [];
    private readonly List<SquadCastingRequest> _requests = [];
    private int _refreshes;
    private int _confirmations;

    [SetUp]
    public void SetUp() {
        _workspace = new TestWorkspace();
        _workspace.CreateFile(@".squad\team.md", "# Team");
        _workspace.CreateFile(@".squad\casting\registry.json",
            """{"schema":"squad-agent-provenance/v1","agents":{"alice":{"display_name":"Alice Smith","persistent_name":"Alice","status":"inactive"}}}""");
        _workspace.CreateFile(@".squad\casting\policy.json", """{"casting_policy_version":"1.1"}""");
        _workspace.CreateFile(@".squad\casting\history.json", """{"entries":[]}""");
        _adapter = new SquadCliAdapter(new WorkspacePathsProvider(_workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0")));
        Bind("2.0.0");
        _lines.Clear();
        _prompts.Clear();
        _requests.Clear();
        _refreshes = _confirmations = 0;
    }

    [TearDown]
    public void TearDown() => _workspace.Dispose();

    private void Bind(string? version) =>
        SquadRuntimeCapabilityConsistencyTests.Publish(_adapter, _workspace.RootPath,
            SquadRuntimeCapabilityConsistencyTests.Candidate(version));

    private Dictionary<string, string> Snapshot() =>
        Directory.GetFiles(_workspace.RootPath, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllText);

    private PromptExecutionController Controller(
        CastAgentWindow.CastAgentSubmission? submission = null, bool confirm = true, bool succeed = true,
        bool throwCommand = false) =>
        PromptExecutionControllerTests.BuildPromptExecutionControllerForLocalCommandTests(
            () => submission, _lines, workspace: new SessionWorkspace(_workspace.RootPath, null, null),
            squadCliAdapter: _adapter, enqueuePrompt: (prompt, _) => _prompts.Add(prompt),
            runBoundProvider: (prompt, _) => { _prompts.Add(prompt); return Task.CompletedTask; },
            executeCastingAsync: (_, request) => {
                _requests.Add(request);
                if (throwCommand) throw new IOException("CLI interrupted");
                return Task.FromResult(new SquadCommandResult(succeed, succeed ? 0 : 1, "", "", "CLI result"));
            },
            confirmCasting: disclosure => {
                _confirmations++;
                Assert.That(disclosure, Does.Contain(SquadCastingService.MutationDisclosure));
                return confirm;
            },
            refreshCastingAsync: _ => { _refreshes++; return Task.CompletedTask; });

    [Test, Combinatorial]
    public void RestoreIsNotForce_AllLifecycleAliasesFailClosed(
        [Values("/activate", "/restore", "/deactivate", "/retire")] string command,
        [Values("2.0.0", "0.12.0", "0.13.0", "1.0.0", "unknown", null)] string? version) {
        Bind(version);
        var before = Snapshot();
        Assert.That(Controller().TryHandleLocalCommand(command + " Alice", false, false), Is.True);
        Assert.Multiple(() => {
            Assert.That(_prompts, Is.Empty);
            Assert.That(_requests, Is.Empty);
            Assert.That(_lines.Any(line => line.Contains("has not been established")), Is.True);
            Assert.That(Snapshot(), Is.EquivalentTo(before));
        });
    }

    [TestCase("/cast --name Alice --force")]
    [TestCase("/hire Alice")]
    [TestCase("/hire --name Bob --role Engineer --dry-run")]
    [TestCase("/roster add scribe")]
    [TestCase("/roster add rai --force")]
    public void UnsupportedArgumentsNeverFallThroughToGeneratedPrompt(string command) {
        var before = Snapshot();
        Assert.That(Controller().TryHandleLocalCommand(command, false, false), Is.True);
        Assert.That(_prompts, Is.Empty);
        Assert.That(_requests, Is.Empty);
        Assert.That(_lines, Is.Not.Empty);
        Assert.That(Snapshot(), Is.EquivalentTo(before));
    }

    [TestCase("/cast")]
    [TestCase("/hire")]
    public void LegacyDialogSubmissionCannotBypassProtectedController(string command) {
        var before = Snapshot();
        var legacy = new CastAgentWindow.CastAgentSubmission("Test", "Bob", "Engineer", [], [], [],
            null, null, null, "Hand-edit casting registry, policy and history");
        Assert.That(Controller(legacy).TryHandleLocalCommand(command, false, false), Is.True);
        Assert.That(_prompts, Is.Empty);
        Assert.That(_requests, Is.Empty);
        Assert.That(_lines.Any(line => line.Contains("Legacy casting is blocked")), Is.True);
        Assert.That(Snapshot(), Is.EquivalentTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void UniverseAndAppTypeHiringCannotGenerateProtectedEdits(bool withAppType) {
        var before = Snapshot();
        var controller = Controller();
        var method = typeof(PromptExecutionController).GetMethod(
            withAppType ? "FireHirePromptForUniverseWithAppType" : "FireHirePromptForUniverse",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(controller, withAppType ? ["Test", "Web app"] : ["Test"]);
        Assert.That(_prompts, Is.Empty);
        Assert.That(_requests, Is.Empty);
        Assert.That(_lines.Single(), Does.Contain("Automatic universe hiring is blocked"));
        Assert.That(Snapshot(), Is.EquivalentTo(before));
    }

    [TestCase("/cast list", SquadCastingAction.List, null, false)]
    [TestCase("/roster add rai", SquadCastingAction.AddBuiltIn, "rai", false)]
    [TestCase("/roster remove fact-checker", SquadCastingAction.RemoveBuiltIn, "fact-checker", false)]
    [TestCase("/roster add all --dry-run", SquadCastingAction.AddBuiltIn, "all", true)]
    public void VerifiedCommandsUseTypedRequestAndOnlyMutationsConfirm(
        string command, SquadCastingAction action, string? name, bool dryRun) {
        var before = Snapshot();
        Assert.That(Controller().TryHandleLocalCommand(command, false, false), Is.True);
        var mutates = action != SquadCastingAction.List && !dryRun;
        Assert.That(_requests.Single(), Is.EqualTo(new SquadCastingRequest(action, name, Confirmed: mutates, DryRun: dryRun)));
        Assert.That(_confirmations, Is.EqualTo(mutates ? 1 : 0));
        Assert.That(_refreshes, Is.EqualTo(mutates ? 1 : 0));
        Assert.That(_prompts, Is.Empty);
        Assert.That(Snapshot(), Is.EquivalentTo(before));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task AddConfirmationAndFailuresNeverFallBack(bool confirm, bool throwCommand) {
        var before = Snapshot();
        var submission = CastAgentWindow.CreateVerifiedSubmission("Test", "Bob", "Engineer", null, _adapter.RuntimeBinding!);
        Assert.That(submission.PromptText, Is.Empty);
        await Controller(confirm: confirm, succeed: false, throwCommand: throwCommand).SubmitCastAgentAsync(submission);
        Assert.That(_requests.Count, Is.EqualTo(confirm ? 1 : 0));
        Assert.That(_refreshes, Is.EqualTo(confirm ? 1 : 0));
        Assert.That(_prompts, Is.Empty);
        Assert.That(Snapshot(), Is.EquivalentTo(before));
    }

    [Test]
    public async Task StaleDialogAndUnboundRuntimeCannotDispatch() {
        var submission = CastAgentWindow.CreateVerifiedSubmission("Test", "Bob", "Engineer", null, _adapter.RuntimeBinding!);
        Bind("2.0.0");
        await Controller().SubmitCastAgentAsync(submission);
        _adapter.BeginRuntimeRefresh(_workspace.RootPath);
        await Controller().ExecuteCastingRequestAsync(new(SquadCastingAction.Add, "Bob", "Engineer", true));
        Assert.That(_requests, Is.Empty);
        Assert.That(_prompts, Is.Empty);
        Assert.That(_lines.All(line => line == SquadRuntimeBinding.StaleMessage), Is.True);
    }

    [TestCase("0.12.0")]
    [TestCase("0.13.0")]
    [TestCase("1.0.0")]
    public async Task ExplicitLegacySubmissionPreserved_AndFreshManagedEvidenceRevokesIt(string version) {
        Directory.Delete(_workspace.GetPath(".squad", "casting"), true);
        Bind(version);
        var legacy = new CastAgentWindow.CastAgentSubmission("Test", "Bob", "Engineer", [], [], [],
            null, null, null, "Legacy explicit cast");
        await Controller().SubmitCastAgentAsync(legacy);
        Assert.That(_prompts, Is.EqualTo(new[] { "Legacy explicit cast" }));
        _prompts.Clear();
        _workspace.CreateFile(@".squad\casting\registry.json", """{"schema":"squad-agent-provenance/v1","agents":{}}""");
        await Controller().SubmitCastAgentAsync(legacy);
        Assert.That(_prompts, Is.Empty);
        Assert.That(_lines.Last(), Does.Contain("Legacy casting is blocked"));
    }

    [TestCase("Alice")]
    [TestCase("Alice Smith")]
    [TestCase("alice-smith")]
    public void CastAgentReservesManagedInactiveAliases(string name) =>
        Assert.That(CastAgentWindow.GetExistingIdentityBlockReason(_workspace.RootPath, name), Is.Not.Null);

    [Test]
    public void LegacyLifecyclePromptUsesResolvedLayout() {
        Directory.Move(_workspace.GetPath(".squad"), _workspace.GetPath(".ai-team"));
        var prompt = PromptExecutionController.BuildLifecyclePrompt("Alice", "Restore",
            ["Update `.squad/casting/registry.json` and `.squad/agents/_alumni/`."], _workspace.RootPath);
        Assert.That(prompt, Does.Contain(_workspace.GetPath(".ai-team", "casting", "registry.json")));
        Assert.That(prompt, Does.Contain(_workspace.GetPath(".ai-team", "agents", "_alumni")));
        Assert.That(prompt, Does.Not.Contain(".squad/"));
    }

    [TestCase("/activate", "active")]
    [TestCase("/restore", "active")]
    [TestCase("/deactivate", "inactive")]
    [TestCase("/retire", "retired")]
    public async Task ExplicitLegacyLifecycleStillConstructsStatusPrompt(string command, string status) {
        Directory.Delete(_workspace.GetPath(".squad", "casting"), true);
        Bind("0.13.0");
        await Controller().ExecutePromptAsync(command + " Alice", false, false);
        Assert.That(_requests, Is.Empty);
        Assert.That(_prompts, Has.Count.EqualTo(1));
        Assert.That(_prompts.Single(), Does.Contain($"`{status}`"));
        Assert.That(_prompts.Single(), Does.Contain(_workspace.GetPath(".squad", "casting", "registry.json")));
    }
}
