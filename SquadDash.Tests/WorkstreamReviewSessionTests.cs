using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Net.Http;
using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
[NonParallelizable]
internal sealed partial class WorkstreamReviewSessionTests {
    private static readonly string[] ScenarioNames = [
        "Panes", "Selection", "DeletionRecency", "Migration",
        "QueuedTargets", "DraftRouting", "Navigation", "PanelLifecycle",
        "ContextPressure", "ContextMenus", "ContextBoundary", "ContextRestartFailure"
    ];
    private static readonly string[] EnvironmentNames = [
        WorkstreamReviewSession.ProfileEnvironmentVariable,
        WorkstreamReviewSession.ScenarioEnvironmentVariable,
        WorkstreamReviewSession.RootEnvironmentVariable
    ];
    private readonly List<(string Root, string Scenario)> _ownedProfiles = [];
    private readonly Dictionary<string, string?> _environment = [];
    private string _repo = null!;
    private string? _previousLogDirectory;
    private string LegacyPath => Path.Combine(_repo, "docs", "workstreams", "legacy-review.json");

    [SetUp]
    public void SetUp() {
        _ownedProfiles.Clear();
        _environment.Clear();
        _previousLogDirectory = null;
        foreach (var name in EnvironmentNames)
            _environment[name] = Environment.GetEnvironmentVariable(name);
        WorkstreamReviewSession.ResetProcessForTests();
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "docs", "workstreams", "legacy-review.json")))
            directory = directory.Parent;
        Assert.That(directory, Is.Not.Null, "Tests must run beneath the repository containing the legacy review fixture.");
        _repo = directory!.FullName;
        IsolateTraceOutput();
    }

    private void IsolateTraceOutput() {
        // Activate an owned profile before touching the trace type's AppData static initializer.
        var root = NewRoot();
        Directory.CreateDirectory(root);
        _ownedProfiles.Add((root, "Panes"));
        File.WriteAllText(Path.Combine(root, "review-owner.json"), Json(new {
            Owner = "SquadDash.WorkstreamReview.v1", Version = 1, Root = root,
            ApplicationRoot = _repo, Scenario = "Panes", OwnershipId = Guid.NewGuid(), Seeded = true
        }));
        var logging = WorkstreamReviewSession.Open(root, "Panes", _repo);
        _previousLogDirectory = Path.GetDirectoryName(SquadDashTrace.CurrentLogPath)!;
        if (string.Equals(_previousLogDirectory, logging.AppDataPath, StringComparison.OrdinalIgnoreCase))
            _previousLogDirectory = SquadDashPaths.DefaultAppData;
        Directory.CreateDirectory(logging.AppDataPath);
        SquadDashTrace.SetWorkspace(logging.AppDataPath);
        WorkstreamReviewSession.ResetProcessForTests();
    }

    [TearDown]
    public void TearDown() {
        WorkstreamReviewSession.ResetProcessForTests();
        var failures = new List<Exception>();
        try {
            if (_previousLogDirectory is not null)
                SquadDashTrace.SetWorkspace(_previousLogDirectory);
            foreach (var (root, scenario) in _ownedProfiles) {
                try {
                    if (Directory.Exists(root))
                        WorkstreamReviewSession.Cleanup(root, scenario, _repo);
                    // Cleanup deliberately retains its sibling lock; our lease has now been released.
                    File.Delete(root + ".lock");
                }
                catch (Exception exception) {
                    failures.Add(exception);
                }
            }
        }
        finally {
            foreach (var (name, value) in _environment)
                Environment.SetEnvironmentVariable(name, value);
        }
        Assert.That(failures, Is.Empty, "Only this fixture's uniquely owned profiles should require cleanup.");
    }

    private string NewRoot() =>
        Path.Combine(WorkstreamReviewSession.ProfilesDirectory(_repo), "nunit-" + Guid.NewGuid().ToString("N"));

    private WorkstreamReviewSession Open(string scenario = "Panes") {
        var root = NewRoot();
        _ownedProfiles.Add((root, scenario));
        return WorkstreamReviewSession.Open(root, scenario, _repo);
    }

    private WorkstreamReviewSession Reopen(WorkstreamReviewSession session, bool reset = false) {
        WorkstreamReviewSession.ResetProcessForTests();
        return WorkstreamReviewSession.Open(session.ProfileRoot, session.Scenario, _repo, reset);
    }

    private static WorkspaceConversationState Load(WorkstreamReviewSession session, string id) =>
        session.Store.LoadWorkstream(session.WorkspacePath, id, markViewed: false);

    private static string Json<T>(T value) => JsonSerializer.Serialize(value);

    private static string Snapshot(string root) => Json(
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !Path.GetFileName(path).Equals("trace.log", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToDictionary(path => Path.GetRelativePath(root, path),
                path => Convert.ToBase64String(File.ReadAllBytes(path))));

    [Test]
    public void Scenarios_AreExactlyTheRegisteredFixtures_AndNormalizeCase() {
        Assert.That(WorkstreamReviewSession.Scenarios, Is.EqualTo(ScenarioNames));
        foreach (var scenario in ScenarioNames)
            Assert.That(WorkstreamReviewSession.NormalizeScenario(scenario.ToLowerInvariant()), Is.EqualTo(scenario));
        Assert.Throws<ArgumentException>(() => WorkstreamReviewSession.NormalizeScenario("NotAReview"));
    }

    [TestCaseSource(nameof(ScenarioNames))]
    public void Open_SeedsRealStoreWithDistinctIdentitiesPanesAndQueue(string scenario) {
        var session = Open(scenario);
        var index = session.Store.LoadWorkstreams(session.WorkspacePath);
        Assert.Multiple(() => {
            Assert.That(session.Scenario, Is.EqualTo(scenario));
            Assert.That(session.ApplicationRoot, Is.EqualTo(_repo));
            Assert.That(Path.GetDirectoryName(session.ProfileRoot),
                Is.EqualTo(WorkstreamReviewSession.ProfilesDirectory(_repo)));
            Assert.That(index.Workstreams.Select(stream => stream.DisplayName),
                Is.EquivalentTo(new[] { "Default", "A", "B", "C" }));
            Assert.That(index.Workstreams.Single(stream => stream.StableId == index.DefaultWorkstreamId).DisplayName,
                Is.EqualTo("Default"));
            Assert.That(index.Workstreams.Select(stream => stream.StableId).Distinct().Count(), Is.EqualTo(4));
            Assert.That(index.ActiveWorkstreamId,
                Is.EqualTo(scenario == "Migration" ? index.DefaultWorkstreamId : WorkstreamReviewSession.WorkstreamId("A")));
            Assert.That(index.LastRunWorkstreamIdentity, Is.EqualTo(WorkstreamReviewSession.WorkstreamId("A")));
            Assert.That(index.RunningWorkstreamIdentity,
                Is.EqualTo(scenario == "QueuedTargets" ? WorkstreamReviewSession.WorkstreamId("A") : null));
            Assert.That(session.RunningWorkstreamId, Is.EqualTo(index.RunningWorkstreamIdentity));
            Assert.That(File.ReadAllText(Path.Combine(session.WorkspacePath, ".git", "HEAD")),
                Is.EqualTo("ref: refs/heads/review\n"));
            Assert.That(Directory.Exists(Path.Combine(session.WorkspacePath, ".squad")), Is.True);
        });

        foreach (var descriptor in index.Workstreams) {
            var state = Load(session, descriptor.StableId);
            Assert.That(state.WorkstreamStableId, Is.EqualTo(descriptor.StableId));
            Assert.That(state.WorkstreamDisplayName, Is.EqualTo(descriptor.DisplayName));
            Assert.That(state.QueuedPromptEntries ?? [], Is.EqualTo(index.Queue.Entries));
            if (scenario == "Migration" && descriptor.StableId == index.DefaultWorkstreamId)
                continue;

            var name = descriptor.DisplayName;
            if (name != "Default")
                Assert.That(descriptor.StableId, Is.EqualTo(WorkstreamReviewSession.WorkstreamId(name)));
            if (scenario.StartsWith("Context", StringComparison.Ordinal)) {
                var count = name switch { "A" => 30, "B" => 125, "C" => 150, _ => 0 };
                Assert.That(state.CompletedCoordinatorTurnCount, Is.EqualTo(count));
                Assert.That(state.Turns, Has.Count.EqualTo(count));
                Assert.That(state.SessionId, Is.Null);
                continue;
            }
            Assert.Multiple(() => {
                Assert.That(state.ContextBoundaryId, Is.EqualTo(WorkstreamReviewSession.WorkstreamId(name + "-boundary")));
                Assert.That(state.CompletedCoordinatorTurnCount, Is.EqualTo(1));
                Assert.That(state.Turns.Single().Prompt, Is.EqualTo($"{scenario} / {name}: coordinator prompt"));
                Assert.That(state.Turns.Single().ResponseText, Is.EqualTo($"{scenario} / {name}: distinct coordinator response."));
                Assert.That(state.PromptHistory, Is.EqualTo(new[] { $"{name} previous prompt" }));
                Assert.That(state.PromptDraft,
                    Is.EqualTo(scenario is "PanelLifecycle" or "DeletionRecency" ? "" : $"{scenario}: unsent {name} draft"));
                Assert.That(state.GetThreads(), Has.Count.EqualTo(2));
                Assert.That(state.InactiveSecondaryPanes, Has.Count.EqualTo(2));
            });
            for (var i = 0; i < 2; i++) {
                var thread = state.GetThreads()[i];
                var threadId = $"review-{name}-agent-{i + 1}";
                Assert.Multiple(() => {
                    Assert.That(thread.ThreadId, Is.EqualTo(threadId));
                    Assert.That(thread.AgentId, Is.EqualTo(threadId));
                    Assert.That(thread.ToolCallId, Is.EqualTo(threadId + "-launch"));
                    Assert.That(thread.AgentCardKey, Is.EqualTo(threadId + "-card"));
                    Assert.That(thread.StatusText, Is.EqualTo("Completed"));
                    Assert.That(thread.CompletedAt, Is.Not.Null);
                    Assert.That(thread.Turns.Single().Prompt, Is.EqualTo(state.Turns.Single().Prompt));
                    Assert.That(state.InactiveSecondaryPanes![i],
                        Is.EqualTo(new InactiveSecondaryPaneState($"review-{name}-pane-{i}", i, "right",
                            20 + i * 20, 2, 4, threadId, 3, i == 0)));
                });
            }
        }

        if (scenario == "Migration") {
            var original = JsonSerializer.Deserialize<WorkspaceConversationState>(File.ReadAllBytes(LegacyPath))!;
            Assert.That(Json(index.Queue.Entries), Is.EqualTo(Json(original.QueuedPromptEntries!
                .Select(entry => entry with { TargetWorkstreamStableId = index.DefaultWorkstreamId }).ToArray())));
        }
        else if (scenario.StartsWith("Context", StringComparison.Ordinal) || scenario is "PanelLifecycle" or "DeletionRecency") {
            Assert.That(index.Queue.Entries, Is.Empty);
        }
        else {
            Assert.Multiple(() => {
                Assert.That(index.Queue.Entries.Select(entry => entry.TargetWorkstreamStableId),
                    Is.EqualTo(new[] { WorkstreamReviewSession.WorkstreamId("B"), WorkstreamReviewSession.WorkstreamId("C") }));
                Assert.That(index.Queue.Entries.Select(entry => entry.QueueNumber), Is.EqualTo(new[] { 11, 12 }));
                Assert.That(index.Queue.RightmostHeld, Is.True);
                Assert.That(index.Queue.DayCounter, Is.EqualTo(12));
                Assert.That(index.Queue.CounterDate, Is.EqualTo("2020-01-02"));
            });
            foreach (var entry in index.Queue.Entries) {
                Assert.Multiple(() => {
                    Assert.That(entry.IsSimEntry, Is.True);
                    Assert.That(entry.SimResponse, Is.Not.Empty);
                    Assert.That(entry.IsHeld, Is.True);
                    Assert.That(entry.HoldReason, Is.EqualTo("review-only"));
                    Assert.That(entry.SourceQueueItemId,
                        Is.EqualTo(WorkstreamReviewSession.WorkstreamId("queue-" + entry.QueueNumber)));
                });
            }
        }
    }

    [Test]
    public void Reopen_PreservesEditsRenamesPanesViewedIdentityAndExactQueueOrder() {
        var session = Open("DraftRouting");
        var id = WorkstreamReviewSession.WorkstreamId("B");
        var original = Load(session, id);
        var edited = original with {
            PromptDraft = "User-edited draft\n  retain indentation",
            PromptDraftCaretIndex = 9,
            PromptDraftSelectionStart = 3,
            PromptDraftSelectionLength = 6,
            PromptHistory = ["new history entry", "older entry"],
            InactiveSecondaryPanes = original.InactiveSecondaryPanes!.Reverse()
                .Select((pane, order) => pane with { Order = order, ScrollOffset = 123.5 + order }).ToArray(),
            Turns = original.Turns.Select(turn => turn with { ResponseText = "User-edited coordinator response." }).ToArray()
        };
        session.Store.SaveWorkstream(session.WorkspacePath, id, edited);
        session.Store.RenameWorkstream(session.WorkspacePath, id, "B renamed by reviewer");
        var queue = session.Store.LoadWorkstreams(session.WorkspacePath).Queue;
        var changedQueue = queue with {
            Entries = queue.Entries.Reverse().Select((entry, i) => entry with {
                Text = "Edited queue " + i,
                TargetWorkstreamStableId = i == 0 ? id : WorkstreamReviewSession.WorkstreamId("A"),
                IsHeld = i == 0,
                CaretIndex = 5,
                SelectionStart = 1,
                SelectionLength = 4
            }).ToArray(),
            ActiveTabIndex = 1,
            DayCounter = 41
        };
        session.Store.SaveWorkspaceQueue(session.WorkspacePath, changedQueue);
        session.Store.SetViewedWorkstream(session.WorkspacePath, id);
        var expectedState = Json(Load(session, id));
        var expectedIndex = Json(session.Store.LoadWorkstreams(session.WorkspacePath));
        var before = Snapshot(session.ProfileRoot);

        for (var attempt = 0; attempt < 2; attempt++) {
            session = Reopen(session);
            Assert.Multiple(() => {
                Assert.That(Snapshot(session.ProfileRoot), Is.EqualTo(before), "Reopen must not reseed or touch persisted state.");
                Assert.That(Json(Load(session, id)), Is.EqualTo(expectedState));
                Assert.That(Json(session.Store.LoadWorkstreams(session.WorkspacePath)), Is.EqualTo(expectedIndex));
                Assert.That(Json(session.Store.LoadWorkstreams(session.WorkspacePath).Queue), Is.EqualTo(Json(changedQueue)));
                Assert.That(Load(session, id).PromptDraft, Is.EqualTo(edited.PromptDraft));
                Assert.That(Load(session, id).PromptHistory, Is.EqualTo(edited.PromptHistory));
                Assert.That(Load(session, id).InactiveSecondaryPanes, Is.EqualTo(edited.InactiveSecondaryPanes));
                Assert.That(Load(session, id).Turns.Single().ResponseText, Is.EqualTo("User-edited coordinator response."));
                Assert.That(Load(session, id).WorkstreamDisplayName, Is.EqualTo("B renamed by reviewer"));
            });
        }
    }

    [Test]
    public void DeletionScenarioAndNoRecencyPresetExerciseProductionFallbackAndFinalGuard() {
        var session = Open("DeletionRecency");
        var store = session.Store;
        var workspace = session.WorkspacePath;
        var a = WorkstreamReviewSession.WorkstreamId("A");
        var b = WorkstreamReviewSession.WorkstreamId("B");
        var c = WorkstreamReviewSession.WorkstreamId("C");
        Assert.That(store.LoadWorkstreams(workspace).Queue.Entries, Is.Empty);
        Assert.That(Load(session, a).PromptDraft, Is.Empty);
        var queue = new PromptQueueCoordinator(new PromptQueue());
        queue.ConfigureWorkstreams(store, workspace, () => true);
        queue.SelectViewedWorkstream(c);
        queue.DeleteWorkstream(c, "");
        Assert.That(queue.ViewedWorkstreamId, Is.EqualTo(a));
        queue.DeleteWorkstream(b, "");
        store.ClearViewedRecencyForReview(workspace);
        queue.DeleteWorkstream(a, "");
        Assert.That(queue.ViewedWorkstreamId, Is.EqualTo(store.LoadWorkstreams(workspace).DefaultWorkstreamId));
        Assert.That(() => queue.DeleteWorkstream(queue.ViewedWorkstreamId!, ""), Throws.InvalidOperationException);
    }

    [Test]
    public void NoRecencyPresetCannotModifyAnOrdinaryWorkspace() {
        var session = Open("DeletionRecency");
        Assert.That(() => session.Store.ClearViewedRecencyForReview(_repo), Throws.InvalidOperationException);
        WorkstreamReviewSession.ResetProcessForTests();
        Assert.That(() => session.Store.ClearViewedRecencyForReview(session.WorkspacePath), Throws.InvalidOperationException);
    }

    [TestCaseSource(nameof(ScenarioNames))]
    public void Reset_RecreatesFreshFixturesWithStableIdsAndRemovesReviewEdits(string scenario) {
        var session = Open(scenario);
        var index = session.Store.LoadWorkstreams(session.WorkspacePath);
        var identities = index.Workstreams.Select(stream => (stream.DisplayName, stream.StableId)).ToArray();
        var id = WorkstreamReviewSession.WorkstreamId("A");
        var baseline = Load(session, id);
        var sentinel = Path.Combine(session.StateRoot, "only-before-reset.txt");
        File.WriteAllText(sentinel, "discard on explicit reset");
        session.Store.SaveWorkstream(session.WorkspacePath, id, baseline with { PromptDraft = "discard edited draft" });
        session.Store.RenameWorkstream(session.WorkspacePath, id, "Renamed A");
        session.Store.SaveWorkspaceQueue(session.WorkspacePath, WorkspaceQueueState.Empty);
        session.Store.DeleteWorkstream(session.WorkspacePath, WorkstreamReviewSession.WorkstreamId("C"));

        session = Reopen(session, reset: true);
        var resetIndex = session.Store.LoadWorkstreams(session.WorkspacePath);
        var resetState = Load(session, id);
        Assert.Multiple(() => {
            Assert.That(resetIndex.Workstreams.Select(stream => (stream.DisplayName, stream.StableId)), Is.EqualTo(identities));
            Assert.That(resetIndex.Tombstones, Is.Empty);
            Assert.That(Json(resetIndex.Queue), Is.EqualTo(Json(index.Queue)));
            Assert.That(resetIndex.ActiveWorkstreamId, Is.EqualTo(index.ActiveWorkstreamId));
            Assert.That(resetIndex.LastRunWorkstreamIdentity, Is.EqualTo(id));
            Assert.That(File.Exists(sentinel), Is.False);
            Assert.That(Json(resetState with { LastViewedAt = baseline.LastViewedAt }), Is.EqualTo(Json(baseline)));
        });
    }

    [Test]
    public void SeparateProfiles_HaveIndependentStateButDeterministicSyntheticIds() {
        var first = Open();
        var id = WorkstreamReviewSession.WorkstreamId("A");
        first.Store.SaveWorkstream(first.WorkspacePath, id, Load(first, id) with { PromptDraft = "first profile only" });
        WorkstreamReviewSession.ResetProcessForTests();
        var second = Open();
        Assert.That(second.ProfileRoot, Is.Not.EqualTo(first.ProfileRoot));
        Assert.That(Load(second, id).PromptDraft, Is.EqualTo("Panes: unsent A draft"));
        first = Reopen(first);
        Assert.That(Load(first, id).PromptDraft, Is.EqualTo("first profile only"));
    }

    [Test]
    public void DeletionRecency_DeletingViewedAChoosesBThenC_NotCatalogDefault() {
        var session = Open("DeletionRecency");
        var a = WorkstreamReviewSession.WorkstreamId("A");
        var b = WorkstreamReviewSession.WorkstreamId("B");
        var c = WorkstreamReviewSession.WorkstreamId("C");
        session.Store.DeleteWorkstream(session.WorkspacePath, a);
        var afterA = session.Store.LoadWorkstreams(session.WorkspacePath);
        Assert.That(afterA.ActiveWorkstreamId, Is.EqualTo(b));
        Assert.That(afterA.LastRunWorkstreamIdentity, Is.EqualTo(b));
        session.Store.DeleteWorkstream(session.WorkspacePath, b);
        session = Reopen(session);
        var afterB = session.Store.LoadWorkstreams(session.WorkspacePath);
        Assert.That(afterB.ActiveWorkstreamId, Is.EqualTo(c));
        Assert.That(afterB.LastRunWorkstreamIdentity, Is.EqualTo(c));
        Assert.That(afterB.Queue.Entries, Is.Empty);
    }

    [Test]
    public void Migration_PreservesEveryOriginalFieldAndBackup_WithOnlyQueueTargetsAdded() {
        var source = File.ReadAllBytes(LegacyPath);
        var original = JsonSerializer.Deserialize<WorkspaceConversationState>(source)!;
        using var originalJson = JsonDocument.Parse(source);
        var session = Open("Migration");
        for (var attempt = 0; attempt < 2; attempt++) {
            var index = session.Store.LoadWorkstreams(session.WorkspacePath);
            var loaded = Load(session, index.DefaultWorkstreamId);
            var stateDirectory = session.Store.GetWorkspaceStateDirectory(session.WorkspacePath);
            var backup = Path.Combine(stateDirectory, "workstreams", "migration-backups", "conversation.json");
            AssertOriginalFieldsPreserved(originalJson.RootElement, JsonSerializer.SerializeToElement(loaded));
            Assert.Multiple(() => {
                Assert.That(loaded.WorkstreamDisplayName, Is.EqualTo("Default"));
                Assert.That(loaded.CoordinatorSessionIdentity, Is.EqualTo(original.SessionId));
                Assert.That(loaded.ProviderSessionIdentity, Is.EqualTo(original.SessionId));
                Assert.That(loaded.Turns.Single().Tools.Single().OutputText,
                    Is.EqualTo(original.Turns.Single().Tools.Single().OutputText));
                Assert.That(loaded.Turns.Single().Tools.Single().OutputText, Is.EqualTo("  preserved tool output\n"));
                Assert.That(Json(loaded.PromptDraftAttachments), Is.EqualTo(Json(original.PromptDraftAttachments)));
                Assert.That(Json(loaded.InactiveSecondaryPanes), Is.EqualTo(Json(original.InactiveSecondaryPanes)));
                Assert.That(loaded.PromptHistory, Is.EqualTo(original.PromptHistory));
                Assert.That(Json(index.Queue.Entries), Is.EqualTo(Json(original.QueuedPromptEntries!
                    .Select(entry => entry with { TargetWorkstreamStableId = index.DefaultWorkstreamId }).ToArray())));
                Assert.That(File.Exists(Path.Combine(stateDirectory, "conversation.json")), Is.False);
                Assert.That(File.ReadAllBytes(backup), Is.EqualTo(source));
                Assert.That(File.ReadAllBytes(LegacyPath), Is.EqualTo(source), "The repository migration input must remain byte-for-byte unchanged.");
            });
            if (attempt == 0)
                session = Reopen(session);
        }
    }

    // Compare the original JSON shape, allowing new schema fields but never losing legacy fields or array order.
    private static void AssertOriginalFieldsPreserved(JsonElement expected, JsonElement actual, string path = "$") {
        Assert.That(actual.ValueKind, Is.EqualTo(expected.ValueKind), path);
        if (expected.ValueKind == JsonValueKind.Object) {
            foreach (var property in expected.EnumerateObject()) {
                Assert.That(actual.TryGetProperty(property.Name, out var value), Is.True, path + "." + property.Name);
                AssertOriginalFieldsPreserved(property.Value, value, path + "." + property.Name);
            }
        }
        else if (expected.ValueKind == JsonValueKind.Array) {
            Assert.That(actual.GetArrayLength(), Is.EqualTo(expected.GetArrayLength()), path);
            for (var i = 0; i < expected.GetArrayLength(); i++)
                AssertOriginalFieldsPreserved(expected[i], actual[i], $"{path}[{i}]");
        }
        else {
            Assert.That(actual.ToString(), Is.EqualTo(expected.ToString()), path);
        }
    }

    [Test]
    public void Cleanup_RejectsActiveLease_ThenDeletesOnlyOwnedProfileAfterReset() {
        var session = Open();
        var before = Snapshot(session.ProfileRoot);
        Assert.Throws<InvalidOperationException>(() =>
            WorkstreamReviewSession.Cleanup(session.ProfileRoot, session.Scenario, _repo));
        Assert.That(Snapshot(session.ProfileRoot), Is.EqualTo(before));
        WorkstreamReviewSession.ResetProcessForTests();
        using (var lease = new FileStream(session.ProfileRoot + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            Assert.Throws<InvalidOperationException>(() =>
                WorkstreamReviewSession.Open(session.ProfileRoot, session.Scenario, _repo, reset: true));
            WorkstreamReviewSession.ResetProcessForTests();
            Assert.Throws<InvalidOperationException>(() =>
                WorkstreamReviewSession.Cleanup(session.ProfileRoot, session.Scenario, _repo));
            Assert.That(Snapshot(session.ProfileRoot), Is.EqualTo(before));
        }
        WorkstreamReviewSession.Cleanup(session.ProfileRoot, session.Scenario, _repo);
        Assert.That(Directory.Exists(session.ProfileRoot), Is.False);
        Assert.That(File.Exists(session.ProfileRoot + ".lock"), Is.True);
    }

    [Test]
    public void NonOwnedDirectory_IsNeverAdoptedResetOrCleaned() {
        var root = NewRoot();
        var sentinel = Path.Combine(root, "user-data.txt");
        Directory.CreateDirectory(root);
        File.WriteAllText(sentinel, "not review-owned");
        try {
            var before = Snapshot(root);
            Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Open(root, "Panes", _repo));
            WorkstreamReviewSession.ResetProcessForTests();
            Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Open(root, "Panes", _repo, reset: true));
            WorkstreamReviewSession.ResetProcessForTests();
            Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Cleanup(root, "Panes", _repo));
            Assert.That(Snapshot(root), Is.EqualTo(before));
            Assert.That(File.Exists(root + ".lock"), Is.False);
        }
        finally {
            File.Delete(sentinel);
            Directory.Delete(root);
        }
    }

    [TestCase("Owner")]
    [TestCase("Version")]
    [TestCase("Root")]
    [TestCase("ApplicationRoot")]
    [TestCase("Scenario")]
    [TestCase("OwnershipId")]
    public void InvalidOwnershipManifest_RejectsOpenResetAndCleanupWithoutMutation(string property) {
        var session = Open();
        WorkstreamReviewSession.ResetProcessForTests();
        var manifest = Path.Combine(session.ProfileRoot, "review-owner.json");
        var original = File.ReadAllBytes(manifest);
        var invalid = JsonNode.Parse(original)!;
        invalid[property] = property switch {
            "Version" => JsonValue.Create(999),
            "Root" => JsonValue.Create(NewRoot()),
            "ApplicationRoot" => JsonValue.Create(session.ProfileRoot),
            "Scenario" => JsonValue.Create("Navigation"),
            "OwnershipId" => JsonValue.Create(Guid.Empty),
            _ => JsonValue.Create("Not.SquadDash")
        };
        File.WriteAllText(manifest, invalid.ToJsonString());
        try {
            var before = Snapshot(session.ProfileRoot);
            Assert.Throws<InvalidDataException>(() => WorkstreamReviewSession.Open(session.ProfileRoot, "Panes", _repo));
            WorkstreamReviewSession.ResetProcessForTests();
            Assert.Throws<InvalidDataException>(() => WorkstreamReviewSession.Open(session.ProfileRoot, "Panes", _repo, reset: true));
            WorkstreamReviewSession.ResetProcessForTests();
            Assert.Throws<InvalidDataException>(() => WorkstreamReviewSession.Cleanup(session.ProfileRoot, "Panes", _repo));
            Assert.That(Snapshot(session.ProfileRoot), Is.EqualTo(before));
        }
        finally {
            File.WriteAllBytes(manifest, original);
        }
    }

    [Test]
    public void InterruptedSeed_RequiresExplicitResetInsteadOfSilentlyReplacingState() {
        var session = Open();
        WorkstreamReviewSession.ResetProcessForTests();
        var path = Path.Combine(session.ProfileRoot, "review-owner.json");
        var manifest = JsonNode.Parse(File.ReadAllBytes(path))!;
        manifest["Seeded"] = false;
        File.WriteAllText(path, manifest.ToJsonString());
        var before = Snapshot(session.ProfileRoot);
        Assert.Throws<InvalidDataException>(() => WorkstreamReviewSession.Open(session.ProfileRoot, "Panes", _repo));
        Assert.That(Snapshot(session.ProfileRoot), Is.EqualTo(before));
        session = Reopen(session, reset: true);
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).Workstreams, Has.Count.EqualTo(4));
        Assert.That(JsonNode.Parse(File.ReadAllBytes(path))!["Seeded"]!.GetValue<bool>(), Is.True);
    }

    [Test]
    public void ResetAndCleanupHandleReadOnlyOwnedDirectoriesAndFiles() {
        var session = Open();
        var root = session.ProfileRoot;
        File.SetAttributes(Path.Combine(session.WorkspacePath, "review.txt"), FileAttributes.ReadOnly);
        File.SetAttributes(session.StateRoot, File.GetAttributes(session.StateRoot) | FileAttributes.ReadOnly);
        session = Reopen(session, reset: true);
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).Workstreams, Has.Count.EqualTo(4));
        WorkstreamReviewSession.ResetProcessForTests();
        File.SetAttributes(root, File.GetAttributes(root) | FileAttributes.ReadOnly);
        WorkstreamReviewSession.Cleanup(root, "Panes", _repo);
        Assert.That(Directory.Exists(root), Is.False);
    }

    [TestCase("profiles-directory")]
    [TestCase("application-root")]
    [TestCase("nested")]
    [TestCase("parent-escape")]
    [TestCase("prefix-sibling")]
    [TestCase("invalid-name")]
    [TestCase("too-long")]
    public void InvalidRoot_IsRejectedBeforeAnyFilesAreCreatedOrDeleted(string kind) {
        var profiles = WorkstreamReviewSession.ProfilesDirectory(_repo);
        var unique = "nunit-" + Guid.NewGuid().ToString("N");
        var root = kind switch {
            "profiles-directory" => profiles,
            "application-root" => _repo,
            "nested" => Path.Combine(profiles, unique, "nested"),
            "parent-escape" => Path.Combine(profiles, unique, "..", "..", unique),
            "prefix-sibling" => Path.Combine(profiles + "-other", unique),
            "invalid-name" => Path.Combine(profiles, unique + ".invalid"),
            _ => Path.Combine(profiles, unique + new string('x', 81))
        };
        var existed = Directory.Exists(root);
        Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Open(root, "Panes", _repo, reset: true));
        WorkstreamReviewSession.ResetProcessForTests();
        Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Cleanup(root, "Panes", _repo));
        Assert.That(Directory.Exists(root), Is.EqualTo(existed));
        Assert.That(WorkstreamReviewSession.Current, Is.Null);
        Assert.That(File.Exists(Path.Combine(profiles, unique, "review-owner.json")), Is.False);
    }

    [Test]
    public void RootThatIsAFile_IsRejectedAndPreserved() {
        var root = NewRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        File.WriteAllText(root, "self-created file, not a profile");
        try {
            Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Open(root, "Panes", _repo, reset: true));
            WorkstreamReviewSession.ResetProcessForTests();
            Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Cleanup(root, "Panes", _repo));
            Assert.That(File.ReadAllText(root), Is.EqualTo("self-created file, not a profile"));
        }
        finally {
            File.Delete(root);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReparsePoint_RootOrDescendantCannotEscapeIntoAnotherDirectory(bool descendant) {
        var session = Open();
        WorkstreamReviewSession.ResetProcessForTests();
        var target = NewRoot();
        var sentinel = Path.Combine(target, "do-not-delete.txt");
        var link = descendant ? Path.Combine(session.WorkspacePath, "external-link") : NewRoot();
        var candidate = descendant ? session.ProfileRoot : link;
        Directory.CreateDirectory(target);
        File.WriteAllText(sentinel, "outside the owned tree");
        var linked = false;
        try {
            if (descendant)
                session = Reopen(session);
            try {
                Directory.CreateSymbolicLink(link, target);
                linked = true;
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or PlatformNotSupportedException ||
                                             exception is IOException && (exception.HResult & 0xffff) is 5 or 50 or 1314) {
                var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                    $"$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path '{link.Replace("'", "''")}' -Target '{target.Replace("'", "''")}' | Out-Null" })
                    start.ArgumentList.Add(arg);
                using var process = Process.Start(start)!;
                Assert.That(process.WaitForExit(15000), Is.True, "Junction creation timed out.");
                Assert.That(process.ExitCode, Is.Zero, exception.Message);
                linked = true;
            }
            Assert.That(File.GetAttributes(link) & FileAttributes.ReparsePoint, Is.EqualTo(FileAttributes.ReparsePoint));
            if (descendant)
                Assert.Throws<InvalidOperationException>(() =>
                    WorkstreamReviewSession.ThrowIfWorkspaceForbidden(session.WorkspacePath));
            WorkstreamReviewSession.ResetProcessForTests();
            Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Open(candidate, "Panes", _repo));
            WorkstreamReviewSession.ResetProcessForTests();
            Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Open(candidate, "Panes", _repo, reset: true));
            WorkstreamReviewSession.ResetProcessForTests();
            Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Cleanup(candidate, "Panes", _repo));
            Assert.That(File.ReadAllText(sentinel), Is.EqualTo("outside the owned tree"));
            Assert.That(Directory.Exists(link), Is.True);
        }
        finally {
            if (linked)
                Directory.Delete(link, recursive: false);
            File.Delete(sentinel);
            Directory.Delete(target);
        }
    }

    [Test]
    public void ActivationAndDispose_KeepDefaultAppDataUntouchedAndShutdownSavesPrivateUntilReset() {
        var normalAppData = SquadDashPaths.AppData;
        Assert.That(normalAppData, Is.EqualTo(SquadDashPaths.DefaultAppData));
        var root = NewRoot();
        Environment.SetEnvironmentVariable(WorkstreamReviewSession.ProfileEnvironmentVariable, root);
        Environment.SetEnvironmentVariable(WorkstreamReviewSession.ScenarioEnvironmentVariable, "Panes");
        Environment.SetEnvironmentVariable(WorkstreamReviewSession.RootEnvironmentVariable, _repo);
        var resolved = WorkstreamReviewSession.ResolveStartupArguments(new StartupArguments(null, null));
        Assert.That(resolved.ReviewProfileRoot, Is.EqualTo(root));
        Assert.That(SquadDashPaths.AppData, Is.EqualTo(normalAppData), "Inherited arguments alone must not activate private paths.");
        WorkstreamReviewSession.ResetProcessForTests();

        var session = Open();
        Assert.Multiple(() => {
            Assert.That(WorkstreamReviewSession.Current, Is.SameAs(session));
            Assert.That(WorkstreamReviewSession.IsActive, Is.True);
            Assert.That(SquadDashPaths.AppData, Is.EqualTo(session.AppDataPath));
            Assert.That(SquadDashPaths.DefaultAppData, Is.EqualTo(normalAppData));
            Assert.That(Environment.GetEnvironmentVariable(EnvironmentNames[0]), Is.EqualTo(session.ProfileRoot));
            Assert.That(Environment.GetEnvironmentVariable(EnvironmentNames[1]), Is.EqualTo(session.Scenario));
            Assert.That(Environment.GetEnvironmentVariable(EnvironmentNames[2]), Is.EqualTo(_repo));
        });
        session.Dispose();
        Assert.That(WorkstreamReviewSession.IsActive, Is.True);
        Assert.That(SquadDashPaths.AppData, Is.EqualTo(session.AppDataPath));
        var shutdownStore = new WorkspaceConversationStore();
        Assert.That(shutdownStore.GetWorkspaceStateDirectory(session.WorkspacePath),
            Is.EqualTo(session.Store.GetWorkspaceStateDirectory(session.WorkspacePath)));
        var id = WorkstreamReviewSession.WorkstreamId("A");
        shutdownStore.SaveWorkstream(session.WorkspacePath, id, Load(session, id) with { PromptDraft = "late shutdown save" });
        Assert.Throws<InvalidOperationException>(WorkstreamReviewSession.ThrowIfProviderExecutionForbidden);
        Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.Open(session.ProfileRoot, session.Scenario, _repo));
        WorkstreamReviewSession.ResetProcessForTests();
        Assert.Multiple(() => {
            Assert.That(WorkstreamReviewSession.Current, Is.Null);
            Assert.That(WorkstreamReviewSession.IsActive, Is.False);
            Assert.That(SquadDashPaths.AppData, Is.EqualTo(normalAppData));
            Assert.That(EnvironmentNames.Select(Environment.GetEnvironmentVariable), Is.All.Null);
        });
        Assert.DoesNotThrow(WorkstreamReviewSession.ThrowIfProviderExecutionForbidden);
        session = Reopen(session);
        Assert.That(Load(session, id).PromptDraft, Is.EqualTo("late shutdown save"));
    }

    [Test]
    public async Task LegacyFixtureStartComplete_EmitOrderedHooksPersistRunIdentitiesWithoutDispatchingQueue() {
        var session = Open("QueuedTargets");
        Assert.That(session.RunningWorkstreamId, Is.EqualTo(WorkstreamReviewSession.WorkstreamId("A")));
        Assert.That(session.ExecutionTask!.IsCompleted, Is.False);
        session = Reopen(session);
        Assert.That(session.RunningWorkstreamId, Is.EqualTo(WorkstreamReviewSession.WorkstreamId("A")));
        var initialExecution = session.ExecutionTask!;
        session.Complete();
        Assert.That(initialExecution.IsCompletedSuccessfully, Is.True);
        var id = WorkstreamReviewSession.WorkstreamId("B");
        var before = session.Store.LoadWorkstreams(session.WorkspacePath);
        var events = new List<(string Event, string Id, string? Running, string? LastRun)>();
        void Capture(string name, string workstream) {
            var index = session.Store.LoadWorkstreams(session.WorkspacePath);
            events.Add((name, workstream, index.RunningWorkstreamIdentity, index.LastRunWorkstreamIdentity));
        }
        session.ExecutionStarted += workstream => Capture("start", workstream);
        session.ExecutionCompleted += workstream => Capture("complete", workstream);
        Assert.Throws<InvalidOperationException>(() => session.Complete());
        Assert.Throws<InvalidOperationException>(() => { session.Start(Guid.NewGuid().ToString("D")); });
        var task = session.Start(id);
        Assert.That(task.IsCompleted, Is.False);
        Assert.That(session.RunningWorkstreamId, Is.EqualTo(id));
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).ActiveWorkstreamId, Is.EqualTo(before.ActiveWorkstreamId));
        Assert.Throws<InvalidOperationException>(() => { session.Start(WorkstreamReviewSession.WorkstreamId("C")); });
        Assert.Throws<InvalidOperationException>(WorkstreamReviewSession.ThrowIfProviderExecutionForbidden);
        session.Complete("controlled synthetic result");
        Assert.That(task.IsCompletedSuccessfully, Is.True);
        Assert.That(await task, Is.EqualTo("controlled synthetic result"));
        Assert.That(session.RunningWorkstreamId, Is.Null);
        Assert.That(events, Is.EqualTo(new (string, string, string?, string?)[] {
            ("start", id, id, id), ("complete", id, null, id)
        }));
        Assert.That(Json(session.Store.LoadWorkstreams(session.WorkspacePath).Queue), Is.EqualTo(Json(before.Queue)));
        Assert.Throws<InvalidOperationException>(() => session.Complete());
        var next = session.Start(WorkstreamReviewSession.WorkstreamId("C"));
        session.Complete();
        Assert.That(next.IsCompletedSuccessfully, Is.True);
        Assert.That(await next, Is.EqualTo("Review simulation completed. No provider was contacted."));
        session = Reopen(session);
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).RunningWorkstreamIdentity, Is.Null);
        Assert.That(session.Store.LoadWorkstreams(session.WorkspacePath).LastRunWorkstreamIdentity,
            Is.EqualTo(WorkstreamReviewSession.WorkstreamId("C")));
        Assert.That(Json(session.Store.LoadWorkstreams(session.WorkspacePath).Queue), Is.EqualTo(Json(before.Queue)));
    }

    [Test]
    public void Dispose_CancelsPendingSimulationAndPreventsFurtherStartsWithoutDroppingSafetyBarrier() {
        var session = Open();
        var events = 0;
        session.ExecutionCompleted += _ => events++;
        var task = session.Start(WorkstreamReviewSession.WorkstreamId("A"));
        session.Dispose();
        Assert.That(task.IsCanceled, Is.True);
        Assert.That(events, Is.Zero);
        Assert.Throws<ObjectDisposedException>(() => { session.Start(WorkstreamReviewSession.WorkstreamId("A")); });
        Assert.Throws<InvalidOperationException>(WorkstreamReviewSession.ThrowIfProviderExecutionForbidden);
        Assert.DoesNotThrow(session.Dispose);
    }

    [Test]
    public void ReviewMode_BlocksAutomaticQueueSelectionEvenForUnheldReadyPromptsAndAfterDispose() {
        var queue = new PromptQueue();
        queue.Enqueue("ready prompt", 1);
        var first = queue.Items.Single();
        Assert.That(queue.HasReadyItems, Is.True);
        Assert.That(queue.GetAutoDispatchCandidate(null, false), Is.SameAs(first));
        var session = Open();
        for (var attempt = 0; attempt < 2; attempt++) {
            Assert.That(queue.HasReadyItems, Is.False);
            Assert.That(queue.GetAutoDispatchCandidate(null, false), Is.Null);
            Assert.That(queue.DequeueFirstReady(), Is.Null);
            Assert.That(queue.Items.Single(), Is.SameAs(first));
            session.Dispose();
        }
        WorkstreamReviewSession.ResetProcessForTests();
        Assert.That(queue.HasReadyItems, Is.True);
        Assert.That(queue.GetAutoDispatchCandidate(null, false), Is.SameAs(first));
        Assert.That(queue.DequeueFirstReady(), Is.SameAs(first));
        Assert.That(queue.Items, Is.Empty);
    }

    [Test]
    public void WorkspaceBarrier_AllowsOnlyCanonicalSyntheticWorkspace() {
        Assert.DoesNotThrow(() => WorkstreamReviewSession.ThrowIfWorkspaceForbidden(_repo));
        var session = Open();
        Assert.DoesNotThrow(() => WorkstreamReviewSession.ThrowIfWorkspaceForbidden(session.WorkspacePath));
        Assert.DoesNotThrow(() => WorkstreamReviewSession.ThrowIfWorkspaceForbidden(Path.Combine(session.WorkspacePath, ".")));
        foreach (var path in new string?[] { null, "", _repo, session.ProfileRoot,
                     Path.Combine(session.WorkspacePath, ".."), session.WorkspacePath + "-other" })
            Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.ThrowIfWorkspaceForbidden(path));
        Assert.Throws<InvalidOperationException>(() => session.Store.Load(_repo));
        Assert.Throws<InvalidOperationException>(() => WorkspaceExecutionLease.TryAcquire(_repo));
    }

    [Test]
    public async Task RealSdkAndBackgroundAgents_AreRejectedBeforeProcessFactoryOrConfigurationWrites() {
        var session = Open();
        var starts = 0;
        await using var sdk = new SquadSdkProcess(() => {
            starts++;
            throw new AssertionException("The real bridge process must not start in review.");
        });
        var config = Path.Combine(session.StateRoot, "provider-must-not-exist");
        var operations = new Func<Task>[] {
            () => sdk.RunPromptAsync("newly typed arbitrary prompt", session.WorkspacePath, configDirectory: config),
            () => sdk.PrepareSessionAsync(session.WorkspacePath, configDirectory: config),
            () => sdk.RunNamedAgentDelegationAsync("inspect", "reviewer", session.WorkspacePath, "synthetic-session", config),
            () => sdk.RunNamedAgentDirectAsync("reviewer", "inspect", null, session.WorkspacePath, null, config),
            () => sdk.SteerAsync("synthetic-session", "turn", "arbitrary steering"),
            () => sdk.RunLoopAsync("unused-review-loop", session.WorkspacePath),
            () => sdk.RunDocRevisionAsync("selection", "instructions", "document", session.WorkspacePath),
            () => sdk.ListPersonalAgentsAsync(),
            () => sdk.InitPersonalSquadAsync()
        };
        foreach (var operation in operations) {
            var error = Assert.ThrowsAsync<InvalidOperationException>(async () => await operation());
            Assert.That(error!.Message, Does.Contain("REVIEW PROFILE"));
        }
        Assert.That(starts, Is.Zero);
        Assert.That(Directory.Exists(config), Is.False);
    }

    [Test]
    public void ProviderProbesAndModelMutations_AreRejectedBeforeNetworkOrCommandExecution() {
        Open();
        using var client = new HttpClient(new RejectNetworkHandler());
        var commands = 0;
        using var probes = new ModelProviderProbeService(client, commandRunner: (_, _, _) => {
            commands++;
            throw new AssertionException("Provider commands must not run in review.");
        });
        foreach (var operation in new Func<Task>[] {
            () => probes.DiscoverModelsAsync("https://review.invalid", null),
            () => probes.RunLiveProbeAsync("https://review.invalid", null, null!),
            () => probes.LoadFoundryModelAsync("review-model"),
            () => probes.UnloadFoundryModelAsync("review-model"),
            () => probes.ListLoadedFoundryModelsAsync()
        }) {
            var error = Assert.ThrowsAsync<InvalidOperationException>(async () => await operation());
            Assert.That(error!.Message, Does.Contain("REVIEW PROFILE"));
        }
        Assert.That(commands, Is.Zero);
    }

    private sealed class RejectNetworkHandler : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new AssertionException("Review must not contact a provider.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RelaunchAndParser_RoundTripExplicitAndInheritedReviewWithoutLaunchingProcess(bool reset) {
        var session = Open("Navigation");
        var info = session.CreateRelaunchStartInfo("review-test.exe", reset);
        Assert.That(info.UseShellExecute, Is.False);
        Assert.That(info.WorkingDirectory, Is.EqualTo(_repo));
        Assert.That(info.FileName, Is.EqualTo("review-test.exe"));
        var parsed = StartupFolderParser.ParseArguments(info.ArgumentList.ToArray());
        var resolved = WorkstreamReviewSession.ResolveStartupArguments(parsed);
        Assert.Multiple(() => {
            Assert.That(resolved.ReviewProfileRoot, Is.EqualTo(session.ProfileRoot));
            Assert.That(resolved.ReviewScenario, Is.EqualTo("Navigation"));
            Assert.That(resolved.ApplicationRoot, Is.EqualTo(_repo));
            Assert.That(resolved.StartupFolder, Is.EqualTo(session.WorkspacePath));
            Assert.That(resolved.ReviewReset, Is.EqualTo(reset));
            Assert.That(resolved.ReviewCleanup, Is.False);
            Assert.That(resolved.NoWorkspaceOnStart, Is.False);
        });
        var inherited = WorkstreamReviewSession.ResolveStartupArguments(
            StartupFolderParser.ParseArguments(["--new-window", "--restart-relaunch"]));
        Assert.That(inherited.ReviewProfileRoot, Is.EqualTo(session.ProfileRoot));
        Assert.That(inherited.ReviewScenario, Is.EqualTo(session.Scenario));
        Assert.That(inherited.ApplicationRoot, Is.EqualTo(_repo));
        Assert.That(inherited.StartupFolder, Is.EqualTo(session.WorkspacePath));
        Assert.That(inherited.NoWorkspaceOnStart, Is.False);
        Assert.That(inherited.RestartRelaunch, Is.True);
        Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.ResolveStartupArguments(
            new StartupArguments(null, _repo, ReviewProfileRoot: NewRoot(), ReviewScenario: "Navigation")));
    }

    [Test]
    public void ResolveStartupArguments_RejectsUnsafeCombinationsWithoutActivatingOrCreatingProfile() {
        var root = NewRoot();
        var valid = new StartupArguments(null, _repo, ReviewProfileRoot: root, ReviewScenario: "panes");
        var ordinary = new StartupArguments(_repo, _repo);
        Assert.That(WorkstreamReviewSession.ResolveStartupArguments(ordinary), Is.EqualTo(ordinary));
        var resolved = WorkstreamReviewSession.ResolveStartupArguments(valid);
        Assert.That(resolved.ReviewScenario, Is.EqualTo("Panes"));
        Assert.That(resolved.StartupFolder, Is.EqualTo(Path.Combine(root, "state", "workspace")));
        Assert.Throws<ArgumentException>(() => WorkstreamReviewSession.ResolveStartupArguments(valid with { ApplicationRoot = null }));
        Assert.Throws<ArgumentException>(() => WorkstreamReviewSession.ResolveStartupArguments(valid with { ReviewScenario = null }));
        Assert.Throws<ArgumentException>(() => WorkstreamReviewSession.ResolveStartupArguments(valid with { ReviewScenario = "unknown" }));
        Assert.Throws<ArgumentException>(() => WorkstreamReviewSession.ResolveStartupArguments(valid with { RefreshScreenshots = true }));
        Assert.Throws<InvalidOperationException>(() => WorkstreamReviewSession.ResolveStartupArguments(valid with { StartupFolder = _repo }));
        Assert.That(Directory.Exists(root), Is.False);
        Assert.That(WorkstreamReviewSession.Current, Is.Null);
    }

    [Test]
    public void Parser_RejectsIncompleteOrConflictingReviewSwitches() {
        var root = NewRoot();
        foreach (var args in new[] {
                     new[] { "--workstream-review-profile" },
                     new[] { "--workstream-review-scenario", "--new-window" },
                     new[] { "--workstream-review-profile", root },
                     new[] { "--workstream-review-scenario", "Panes" },
                     new[] { "--workstream-review-reset" },
                      new[] { "--workstream-review-cleanup" },
                      new[] { "--workstream-review-unknown" },
                     new[] { "--workstream-review-profile", root, "--workstream-review-scenario", "Panes",
                         "--workstream-review-reset", "--workstream-review-cleanup" }
                 })
            Assert.Throws<ArgumentException>(() => StartupFolderParser.ParseArguments(args));
    }
}
