using System.Text.Json;
using System.Text.Json.Nodes;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceConversationStoreMigrationTests {
    private TestWorkspace _sandbox = null!;
    private WorkspaceConversationStore _store = null!;
    private string _root = null!;
    private string _repo = null!;
    private string _legacy = null!;
    private string Streams => Path.Combine(_store.GetWorkspaceStateDirectory(_repo), "workstreams");

    [SetUp]
    public void SetUp() {
        _sandbox = new TestWorkspace();
        _root = _sandbox.GetPath("private-state");
        _repo = _sandbox.GetPath("dummy-repo");
        Directory.CreateDirectory(_repo);
        _store = new WorkspaceConversationStore(_root);
        _legacy = Path.Combine(_store.GetWorkspaceStateDirectory(_repo), "conversation.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_legacy)!);
    }

    [TearDown]
    public void TearDown() => _sandbox.Dispose();

    private static WorkspaceConversationState LegacyState() {
        var old = DateTimeOffset.Parse("2020-01-01T00:00:00Z");
        return new("synthetic-session", old, "draft", ["one", "two"], [
            new(old, old.AddMinutes(1), "one", "thinking", "answer.", false, [
                new("tool", new ToolTranscriptDescriptor("view"), "{}", old, old, null,
                    "  " + new string('x', 110_000) + "\n", "details", true, true)
            ]) {
                IsNewProjectOnboarding = true
            }
        ]) {
            PromptDraftCaretIndex = 3,
            PromptDraftSelectionStart = 1,
            PromptDraftSelectionLength = 2,
            QueuedPromptEntries = [new("queued", true, IsLocked: true, QueueNumber: 9)],
            QueueRightmostHeld = true,
            QueueDayCounter = 9,
            QueueCounterDate = "2020-01-01"
        };
    }

    private void Seed(WorkspaceConversationState? state = null) =>
        File.WriteAllText(_legacy, JsonSerializer.Serialize(state ?? LegacyState()));

    [TestCase("backed-up")]
    [TestCase("staged")]
    [TestCase("validated")]
    [TestCase("published")]
    public void InterruptedMigration_ReloadsOneDefaultWithoutLosingRecords(string checkpoint) {
        Seed();
        var original = File.ReadAllText(_legacy);
        _store.MigrationCheckpoint = stage => {
            if (stage == checkpoint)
                throw new IOException("Simulated process interruption");
        };
        Assert.Throws<IOException>(() => _store.Load(_repo));
        Assert.That(File.ReadAllText(_legacy), Is.EqualTo(original));
        var stagedMarker = JsonSerializer.Deserialize<WorkstreamMigrationMarker>(File.ReadAllText(Path.Combine(Streams, "migration.json")))!;
        var restarted = new WorkspaceConversationStore(_root);
        var loaded = restarted.Load(_repo);
        var again = restarted.Load(_repo);
        Assert.Multiple(() => {
            Assert.That(restarted.LoadWorkstreams(_repo).Workstreams, Has.Count.EqualTo(1));
            Assert.That(loaded.WorkstreamStableId, Is.EqualTo(stagedMarker.DefaultWorkstreamId));
            Assert.That(again.WorkstreamStableId, Is.EqualTo(loaded.WorkstreamStableId));
            Assert.That(loaded.Turns.Single().Tools.Single().OutputText, Is.EqualTo(LegacyState().Turns.Single().Tools.Single().OutputText));
            Assert.That(loaded.PromptDraftSelectionLength, Is.EqualTo(2));
            Assert.That(loaded.QueuedPromptEntries!.Single().TargetWorkstreamStableId, Is.EqualTo(loaded.WorkstreamStableId));
            Assert.That(loaded.QueueRightmostHeld, Is.True);
            Assert.That(loaded.QueueDayCounter, Is.EqualTo(9));
            Assert.That(File.Exists(_legacy), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(Streams, "migration-backups", "conversation.json")), Is.EqualTo(original));
            Assert.That(Directory.Exists(Path.Combine(_repo, ".squad")), Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ValidationFailure_PreservesOriginalsAndRetriesUsingProductionRecovery(bool corruptJson) {
        Seed();
        var original = File.ReadAllText(_legacy);
        _store.MigrationCheckpoint = stage => {
            if (stage != "staged")
                return;
            var path = Directory.GetFiles(Streams, "conversation.json", SearchOption.AllDirectories)
                .Single(file => !file.Contains("migration-backups"));
            File.WriteAllText(path, corruptJson ? "not JSON" : JsonSerializer.Serialize(WorkspaceConversationState.Empty));
        };
        Assert.Throws<InvalidDataException>(() => _store.Load(_repo));
        Assert.Multiple(() => {
            Assert.That(File.ReadAllText(_legacy), Is.EqualTo(original));
            Assert.That(File.Exists(Path.Combine(Streams, "index.json")), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(Streams, "migration.json")), Does.Not.Contain("\"completed\""));
            Assert.That(File.ReadAllText(Path.Combine(Streams, "migration-backups", "conversation.json")), Is.EqualTo(original));
        });
        var restarted = new WorkspaceConversationStore(_root);
        Assert.That(restarted.Load(_repo).SessionId, Is.EqualTo("synthetic-session"));
    }

    [TestCase(".backup")]
    [TestCase("~RF-review.TMP")]
    [TestCase(".tmp")]
    public void LegacyRecovery_UsesExistingRecoveryCandidatesBeforeConversion(string suffix) {
        File.WriteAllText(_legacy, "broken");
        File.WriteAllText(_legacy + suffix, JsonSerializer.Serialize(LegacyState()));
        Assert.That(_store.Load(_repo).SessionId, Is.EqualTo("synthetic-session"));
        Assert.That(File.Exists(Path.Combine(Streams, "migration-backups", "conversation.json" + suffix)), Is.True);
    }

    [Test]
    public void UnrecoverableLegacy_DoesNotPublishEmptySuccess() {
        File.WriteAllText(_legacy, "{\"Turns\":null}");
        Assert.Throws<InvalidDataException>(() => _store.Load(_repo));
        Assert.That(File.Exists(_legacy), Is.True);
        Assert.That(File.Exists(Path.Combine(Streams, "index.json")), Is.False);
    }

    [TestCase("index.json", "SchemaVersion")]
    [TestCase("migration.json", "TargetSchemaVersion")]
    public void FutureSchema_AllPublicMutationPathsRefuseWithoutOverwrite(string filename, string property) {
        Seed();
        var id = _store.Load(_repo).WorkstreamStableId!;
        var file = Path.Combine(Streams, filename);
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        json[property] = 999;
        File.WriteAllText(file, json.ToJsonString());
        var before = Snapshot();
        Assert.Multiple(() => {
            Assert.Throws<InvalidDataException>(() => _store.Load(_repo));
            Assert.Throws<InvalidDataException>(() => _store.Save(_repo, WorkspaceConversationState.Empty));
            Assert.Throws<InvalidDataException>(() => _store.LoadWorkstream(_repo, id));
            Assert.Throws<InvalidDataException>(() => _store.SaveWorkstream(_repo, id, WorkspaceConversationState.Empty));
            Assert.Throws<InvalidDataException>(() => _store.DeleteWorkstream(_repo, id));
            Assert.Throws<InvalidDataException>(() => _store.ClearWorkstream(_repo, id));
            Assert.Throws<InvalidDataException>(() => _store.SaveWorkspaceQueue(_repo, WorkspaceQueueState.Empty));
            Assert.Throws<InvalidDataException>(() => _store.GetSessionConfigDirectory(_repo));
            Assert.Throws<InvalidDataException>(() => _store.SetRunIdentities(_repo, null, null));
        });
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [Test]
    public void FutureConversationSchema_RefusesLoadSaveAndClearDespiteRecoveryBackup() {
        Seed();
        var loaded = _store.Load(_repo);
        var id = loaded.WorkstreamStableId!;
        var path = Path.Combine(_store.GetWorkstreamStateDirectory(_repo, id), "conversation.json");
        File.Copy(path, path + ".bak");
        File.WriteAllText(path, JsonSerializer.Serialize(loaded with { SchemaVersion = 999 }));
        var before = Snapshot();
        Assert.Throws<InvalidDataException>(() => _store.Load(_repo));
        Assert.Throws<InvalidDataException>(() => _store.SaveWorkstream(_repo, id, loaded));
        Assert.Throws<InvalidDataException>(() => _store.ClearWorkstream(_repo, id));
        Assert.Throws<InvalidDataException>(() => _store.DeleteWorkstream(_repo, id));
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ScopedClearOrDelete_RemovesOnlySelectedStateAndDoesNotResurrect(bool delete) {
        Seed();
        var first = _store.Load(_repo);
        var id = first.WorkstreamStableId!;
        var peerId = Guid.NewGuid().ToString("D");
        _store.SaveWorkstream(_repo, peerId, WorkspaceConversationState.Empty with { PromptDraft = "peer", WorkstreamDisplayName = "Peer" });
        var queue = new WorkspaceQueueState([
            new("selected", false, TargetWorkstreamStableId: id),
            new("peer", true, TargetWorkstreamStableId: peerId, IsHeld: true, HoldReason: "review", QueueNumber: 7)
        ], true, DayCounter: 7);
        _store.SaveWorkspaceQueue(_repo, queue);
        var peerPath = Path.Combine(_store.GetWorkstreamStateDirectory(_repo, peerId), "conversation.json");
        var peerBytes = File.ReadAllText(peerPath);
        if (delete)
            _store.DeleteWorkstream(_repo, id);
        else
            _store.ClearWorkstream(_repo, id);

        // A stale legacy writer or external restored copy must not be considered after commit.
        Seed();
        var restarted = new WorkspaceConversationStore(_root);
        if (delete) {
            Assert.Throws<InvalidOperationException>(() => restarted.LoadWorkstream(_repo, id));
            Assert.Throws<InvalidOperationException>(() => restarted.SaveWorkstream(_repo, id, first));
        } else {
            var cleared = restarted.LoadWorkstream(_repo, id);
            Assert.That(cleared.Turns, Is.Empty);
            Assert.That(cleared.PromptDraft, Is.Null);
            var path = Path.Combine(restarted.GetWorkstreamStateDirectory(_repo, id), "conversation.json");
            File.Delete(path);
            Assert.Throws<InvalidDataException>(() => restarted.LoadWorkstream(_repo, id));
        }
        Assert.Multiple(() => {
            Assert.That(File.ReadAllText(peerPath), Is.EqualTo(peerBytes));
            Assert.That(Directory.Exists(Path.Combine(Streams, "migration-backups")), Is.False);
            Assert.That(restarted.LoadWorkstreams(_repo).Queue.Entries.Single(), Is.EqualTo(queue.Entries[1]));
            Assert.That(restarted.LoadWorkstreams(_repo).Queue.RightmostHeld, Is.True);
        });
    }

    [Test]
    public void InterruptedClearCheckpoint_BlocksOldPrimaryAndAllRecoveryCopies() {
        Seed();
        var state = _store.Load(_repo);
        var id = state.WorkstreamStableId!;
        var directory = _store.GetWorkstreamStateDirectory(_repo, id);
        var cleared = WorkspaceConversationState.Empty with { SchemaVersion = 1, WorkstreamStableId = id, ClearedAt = DateTimeOffset.UtcNow };
        File.WriteAllText(Path.Combine(directory, "clear.json"), JsonSerializer.Serialize(cleared));
        File.Copy(Path.Combine(directory, "conversation.json"), Path.Combine(directory, "conversation.json.bak"));
        Assert.That(new WorkspaceConversationStore(_root).Load(_repo).Turns, Is.Empty);
        Assert.That(new WorkspaceConversationStore(_root).LoadWorkstreams(_repo).Queue.Entries, Is.Empty);
        Assert.That(File.Exists(Path.Combine(directory, "conversation.json.bak")), Is.False);
        Assert.That(Directory.Exists(Path.Combine(Streams, "migration-backups")), Is.False);
    }

    [Test]
    public void LostCommittedIndex_RefusesLegacyFallback() {
        Seed();
        _store.Load(_repo);
        File.Delete(Path.Combine(Streams, "index.json"));
        Seed();
        Assert.Throws<InvalidDataException>(() => new WorkspaceConversationStore(_root).Load(_repo));
    }

    [Test]
    public void WorkspaceQueue_IsSharedOrderedAndNotReplacedByInactiveStreamSave() {
        var first = _store.Load(_repo).WorkstreamStableId!;
        var second = Guid.NewGuid().ToString("D");
        _store.SaveWorkstream(_repo, second, WorkspaceConversationState.Empty);
        var entries = new[] {
            new QueuedPromptEntry("B", true, TargetWorkstreamStableId: second, IsHeld: true),
            new QueuedPromptEntry("A", false, TargetWorkstreamStableId: first)
        };
        var queue = new WorkspaceQueueState(entries, true, DayCounter: 2, ActiveTabIndex: 1);
        _store.SaveWorkspaceQueue(_repo, queue);
        _store.SaveWorkstream(_repo, second, WorkspaceConversationState.Empty with { PromptDraft = "inactive edit" });
        Assert.That(_store.Load(_repo).QueuedPromptEntries, Is.EqualTo(entries));
        Assert.That(_store.LoadWorkstream(_repo, second).QueuedPromptEntries, Is.EqualTo(entries));
        var json = File.ReadAllText(Path.Combine(_store.GetWorkstreamStateDirectory(_repo, second), "conversation.json"));
        Assert.That(JsonNode.Parse(json)!["QueuedPromptEntries"], Is.Null);
        _store.SetRunIdentities(_repo, second, first);
        Assert.That(_store.LoadWorkstreams(_repo).RunningWorkstreamIdentity, Is.EqualTo(second));
        _store.SetRunIdentities(_repo, null, second);
        Assert.That(_store.LoadWorkstreams(_repo).RunningWorkstreamIdentity, Is.Null);
        Assert.That(_store.LoadWorkstreams(_repo).LastRunWorkstreamIdentity, Is.EqualTo(second));
    }

    [TestCase("..\\outside")]
    [TestCase("not-a-guid")]
    [TestCase("00000000-0000-0000-0000-000000000000")]
    public void WorkstreamIdentity_CannotEscapePrivateDirectory(string id) {
        Assert.Throws<ArgumentException>(() => _store.SaveWorkstream(_repo, id, WorkspaceConversationState.Empty));
        Assert.Throws<ArgumentException>(() => _store.GetWorkstreamStateDirectory(_repo, id));
    }

    [Test]
    public void ReviewFixture_PreservesExpectedRecords() {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "docs", "workstreams", "legacy-review.json")))
            directory = directory.Parent;
        Assert.That(directory, Is.Not.Null);
        var fixtureDirectory = Path.Combine(directory!.FullName, "docs", "workstreams");
        File.Copy(Path.Combine(fixtureDirectory, "legacy-review.json"), _legacy);
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(fixtureDirectory, "expected-review.json")))!;
        var original = JsonSerializer.Deserialize<WorkspaceConversationState>(File.ReadAllText(_legacy))!;
        var loaded = _store.Load(_repo);
        Assert.Multiple(() => {
            Assert.That(loaded.WorkstreamDisplayName, Is.EqualTo(expected["workstreamName"]!.GetValue<string>()));
            Assert.That(loaded.SessionId, Is.EqualTo(expected["sessionId"]!.GetValue<string>()));
            Assert.That(loaded.Turns.Select(turn => turn.Prompt), Is.EqualTo(StringArray("turnPrompts")));
            Assert.That(loaded.GetThreads().Select(thread => thread.ThreadId), Is.EqualTo(StringArray("threadIds")));
            Assert.That(loaded.Turns[0].Tools[0].OutputText, Is.EqualTo(expected["toolOutput"]!.GetValue<string>()));
            Assert.That(loaded.PromptHistory, Is.EqualTo(StringArray("promptHistory")));
            Assert.That(loaded.QueuedPromptEntries!.Select(entry => entry.Text), Is.EqualTo(StringArray("queueTexts")));
            Assert.That(loaded.QueuedPromptEntries!.Select(entry => entry.QueueNumber), Is.EqualTo(expected["queueNumbers"]!.AsArray().Select(item => item!.GetValue<int>())));
            Assert.That(loaded.InactiveSecondaryPanes!.Select(pane => pane.PaneId), Is.EqualTo(StringArray("paneIds")));
            Assert.That(loaded.InactiveSecondaryPanes, Is.EqualTo(original.InactiveSecondaryPanes));
            Assert.That(JsonSerializer.Serialize(loaded.PromptDraftAttachments), Is.EqualTo(JsonSerializer.Serialize(original.PromptDraftAttachments)));
            Assert.That(loaded.ForceStoppedPromptAt, Is.EqualTo(original.ForceStoppedPromptAt));
            Assert.That(loaded.ForceStoppedPromptHeadCommit, Is.EqualTo(original.ForceStoppedPromptHeadCommit));
            Assert.That(loaded.PromptDraftCaretIndex, Is.EqualTo(original.PromptDraftCaretIndex));
            Assert.That(loaded.CompletedCoordinatorTurnCount, Is.EqualTo(expected["completedCoordinatorTurnCount"]!.GetValue<int>()));
            Assert.That(loaded.Turns[0].IsNewProjectOnboarding, Is.True);
            Assert.That(Guid.TryParse(loaded.ContextBoundaryId, out _), Is.True);
            Assert.That(loaded.ContextBoundaryOriginAt, Is.EqualTo(original.Turns[0].StartedAt));
        });
        IEnumerable<string> StringArray(string key) => expected[key]!.AsArray().Select(item => item!.GetValue<string>());
    }

    private string[] Snapshot() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
        .OrderBy(path => path, StringComparer.Ordinal)
        .Select(path => path + ":" + Convert.ToBase64String(File.ReadAllBytes(path))).ToArray();

    [Test]
    public void InterruptedMigration_RecoversBackupWhenLegacyOriginalIsLost() {
        Seed();
        _store.MigrationCheckpoint = stage => {
            if (stage == "backed-up")
                throw new IOException("Interrupted");
        };
        Assert.Throws<IOException>(() => _store.Load(_repo));
        File.Delete(_legacy);
        Assert.That(new WorkspaceConversationStore(_root).Load(_repo).SessionId, Is.EqualTo("synthetic-session"));
    }

    [Test]
    public void FutureLegacySchema_IsNotModifiedOrMigrated() {
        Seed(LegacyState() with { SchemaVersion = 999 });
        var before = Snapshot();
        Assert.Throws<InvalidDataException>(() => _store.Load(_repo));
        Assert.That(Snapshot(), Is.EqualTo(before));
        Assert.That(Directory.Exists(Streams), Is.False);
    }

    [Test]
    public void ConvertedQueue_IsReloadValidatedBeforeMigrationPublication() {
        Seed();
        var original = File.ReadAllText(_legacy);
        _store.MigrationCheckpoint = stage => {
            if (stage != "staged")
                return;
            var stagedPath = Path.Combine(Streams, "index.staged.json");
            var staged = JsonNode.Parse(File.ReadAllText(stagedPath))!;
            staged["Queue"]!["Entries"]![0]!["Text"] = "altered queue";
            File.WriteAllText(stagedPath, staged.ToJsonString());
        };
        Assert.Throws<InvalidDataException>(() => _store.Load(_repo));
        Assert.That(File.Exists(Path.Combine(Streams, "index.json")), Is.False);
        Assert.That(File.ReadAllText(_legacy), Is.EqualTo(original));
        Assert.That(new WorkspaceConversationStore(_root).Load(_repo).QueuedPromptEntries!.Single().Text, Is.EqualTo("queued"));
    }

    [Test]
    public void DeletingLastStream_CreatesFreshDefaultAndNeverReusesDeletedIdentity() {
        Seed();
        var first = _store.Load(_repo).WorkstreamStableId!;
        _store.DeleteWorkstream(_repo, first);
        var restarted = new WorkspaceConversationStore(_root);
        var replacement = restarted.Load(_repo);
        Assert.That(replacement.WorkstreamStableId, Is.Not.EqualTo(first));
        Assert.That(replacement.Turns, Is.Empty);
        Assert.That(restarted.LoadWorkstreams(_repo).Workstreams, Has.Count.EqualTo(1));
        Assert.Throws<InvalidOperationException>(() => restarted.SaveWorkstream(_repo, first, LegacyState()));
    }

    [Test]
    public void BackgroundSave_DoesNotChangeViewedRecencyOrActiveStream() {
        var first = _store.Load(_repo).WorkstreamStableId!;
        var second = Guid.NewGuid().ToString("D");
        _store.SaveWorkstream(_repo, second, WorkspaceConversationState.Empty with { PromptDraft = "peer" });
        var viewed = _store.LoadWorkstreams(_repo);
        _store.SaveWorkstream(_repo, second, WorkspaceConversationState.Empty with { PromptDraft = "edited peer" });
        var afterSave = _store.LoadWorkstreams(_repo);
        Assert.That(afterSave.ActiveWorkstreamId, Is.EqualTo(first));
        Assert.That(afterSave.Workstreams.Select(stream => stream.LastViewedAt), Is.EqualTo(viewed.Workstreams.Select(stream => stream.LastViewedAt)));
        var loaded = _store.LoadWorkstream(_repo, second);
        var afterView = _store.LoadWorkstreams(_repo);
        Assert.That(afterView.ActiveWorkstreamId, Is.EqualTo(second));
        Assert.That(afterView.Workstreams.Single(stream => stream.StableId == second).LastViewedAt, Is.EqualTo(loaded.LastViewedAt));
    }

    [Test]
    public void CompletionCount_AdvancesOnceAndDoesNotResetAtApplicationSessionGap() {
        Seed();
        var initial = _store.Load(_repo);
        var now = DateTimeOffset.UtcNow;
        var turn = new TranscriptTurnRecord(now, null, "next", "", "", false, []);
        var gap = turn with { IsSessionBoundary = true };
        var pending = _store.Save(_repo, initial with { Turns = initial.Turns.Concat([gap, turn]).ToArray() });
        Assert.That(pending.CompletedCoordinatorTurnCount, Is.EqualTo(1));
        var completed = _store.Save(_repo, pending with { Turns = initial.Turns.Concat([gap, turn with { CompletedAt = now.AddMinutes(1) }]).ToArray() });
        Assert.That(completed.CompletedCoordinatorTurnCount, Is.EqualTo(2));
        Assert.That(_store.Save(_repo, completed).CompletedCoordinatorTurnCount, Is.EqualTo(2));
        Assert.That(_store.Load(_repo).ContextBoundaryId, Is.EqualTo(initial.ContextBoundaryId));
        _store.ClearWorkstream(_repo, initial.WorkstreamStableId!);
        Assert.That(_store.Load(_repo).CompletedCoordinatorTurnCount, Is.Zero);
    }

    [Test]
    public void MigrationAndClear_PreserveThenPurgeAllAgedRecoveryCopies() {
        Seed();
        var root = Path.GetDirectoryName(_legacy)!;
        var names = new[] {
            "conversation.json.backup", "conversation.json~RF-old.TMP",
            "conversation.empty-overwrite.old.json", "conversation.json.abandoned.tmp"
        };
        foreach (var name in names) {
            var path = Path.Combine(root, name);
            File.Copy(_legacy, path);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddYears(-5));
        }
        var id = _store.Load(_repo).WorkstreamStableId!;
        foreach (var name in names) {
            Assert.That(File.Exists(Path.Combine(Streams, "migration-backups", name)), Is.True, name);
            Assert.That(File.Exists(Path.Combine(root, name)), Is.False, name);
            File.Copy(Path.Combine(Streams, "migration-backups", name), Path.Combine(_store.GetWorkstreamStateDirectory(_repo, id), name));
        }
        _store.ClearWorkstream(_repo, id);
        Assert.That(Directory.GetFiles(_store.GetWorkstreamStateDirectory(_repo, id)).Select(Path.GetFileName), Is.EqualTo(new[] { "conversation.json" }));
        Assert.That(Directory.Exists(Path.Combine(Streams, "migration-backups")), Is.False);
    }

    [Test]
    public void ProviderConfiguration_PreservesLegacySessionLocationAndIsolatesPeers() {
        var legacyConfig = Path.Combine(_store.GetWorkspaceStateDirectory(_repo), "sdk-config");
        Directory.CreateDirectory(legacyConfig);
        File.WriteAllText(Path.Combine(legacyConfig, "synthetic-session.txt"), "retained");
        var first = _store.Load(_repo).WorkstreamStableId!;
        var second = Guid.NewGuid().ToString("D");
        _store.SaveWorkstream(_repo, second, WorkspaceConversationState.Empty);
        Assert.That(_store.GetSessionConfigDirectory(_repo, first), Is.EqualTo(legacyConfig));
        Assert.That(_store.GetSessionConfigDirectory(_repo, second), Is.EqualTo(Path.Combine(Streams, second, "sdk-config")));
        Assert.That(File.ReadAllText(Path.Combine(legacyConfig, "synthetic-session.txt")), Is.EqualTo("retained"));
    }
}
