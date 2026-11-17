using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceConversationStoreSafetyTests {
    [Test]
    public void Save_DoesNotOverwriteNonEmptyConversationWithEmptyState() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("state"));
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var populated = new WorkspaceConversationState(
            "session-1",
            DateTimeOffset.UtcNow,
            "draft",
            new[] { "prompt" },
            new[] {
                new TranscriptTurnRecord(
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow,
                    "prompt",
                    "thinking",
                    "response",
                    false,
                    Array.Empty<TranscriptToolRecord>())
            });

        store.Save(repo, populated);
        var preserved = store.Save(repo, WorkspaceConversationState.Empty);

        Assert.That(preserved.Turns, Has.Count.EqualTo(1));
        Assert.That(preserved.PromptDraft, Is.EqualTo("draft"));
    }

    [Test]
    public void Save_CreatesBackupWhenMeaningfulConversationExists() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var state = new WorkspaceConversationState(
            "session-1",
            DateTimeOffset.UtcNow,
            "draft",
            new[] { "prompt" },
            new[] {
                new TranscriptTurnRecord(
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow,
                    "prompt",
                    "thinking",
                    "response",
                    false,
                    Array.Empty<TranscriptToolRecord>())
            });

        store.Save(repo, state);
        store.Save(repo, state with { PromptDraft = "updated draft" });

        var workspaceDirectory = GetDefaultWorkstreamDirectory(store, repo);
        var backupPath = Path.Combine(workspaceDirectory, "conversation.json.bak");

        Assert.That(File.Exists(backupPath), Is.True);

        var backup = JsonSerializer.Deserialize<WorkspaceConversationState>(File.ReadAllText(backupPath));
        Assert.That(backup, Is.Not.Null);
        Assert.That(backup!.Turns, Has.Count.EqualTo(1));
    }

    [Test]
    public void Save_ExplicitClearRemovesTranscriptRecoveryFiles() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var state = new WorkspaceConversationState(
            "session-1",
            DateTimeOffset.UtcNow,
            null,
            Array.Empty<string>(),
            new[] {
                new TranscriptTurnRecord(
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow,
                    "prompt",
                    "thinking",
                    "response",
                    false,
                    Array.Empty<TranscriptToolRecord>())
            });

        store.Save(repo, state);
        var cleared = store.Save(
            repo,
            WorkspaceConversationState.Empty with {
                ClearedAt = DateTimeOffset.UtcNow
            });

        var workspaceDirectory = GetDefaultWorkstreamDirectory(store, repo);
        var rescueFiles = Directory.GetFiles(workspaceDirectory, "conversation.explicit-clear.*.json");
        var backupFiles = Directory.GetFiles(workspaceDirectory, "conversation.json.*")
            .Where(path => !string.Equals(Path.GetFileName(path), "conversation.json", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Multiple(() => {
            Assert.That(cleared.Turns, Is.Empty);
            Assert.That(cleared.ClearedAt, Is.Not.Null);
            Assert.That(rescueFiles, Is.Empty);
            Assert.That(backupFiles, Is.Empty,
                "An explicit transcript clear must not leave durable transcript or edit-history recovery copies.");
        });
    }

    [Test]
    public void Save_DoesNotOverwriteRealTranscriptWithOnlySessionBoundary() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var populated = new WorkspaceConversationState(
            "session-1",
            DateTimeOffset.UtcNow,
            null,
            Array.Empty<string>(),
            new[] {
                new TranscriptTurnRecord(
                    DateTimeOffset.UtcNow.AddMinutes(-2),
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    "prompt",
                    "thinking",
                    "response",
                    false,
                    Array.Empty<TranscriptToolRecord>())
            });
        var boundaryOnly = new WorkspaceConversationState(
            null,
            null,
            null,
            Array.Empty<string>(),
            new[] {
                new TranscriptTurnRecord(
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    true,
                    Array.Empty<TranscriptToolRecord>()) {
                    IsSessionBoundary = true
                }
            });

        store.Save(repo, populated);
        var preserved = store.Save(repo, boundaryOnly);

        var workspaceDirectory = GetDefaultWorkstreamDirectory(store, repo);
        var rescueFiles = Directory.GetFiles(workspaceDirectory, "conversation.durable-drop.*.json");

        Assert.Multiple(() => {
            Assert.That(preserved.Turns, Has.Count.EqualTo(1));
            Assert.That(preserved.Turns[0].IsSessionBoundary, Is.False);
            Assert.That(rescueFiles, Has.Length.EqualTo(1));
        });
    }

    [Test]
    public void Load_RestoresAtomicReplaceTempWhenPrimaryConversationStateIsAccidentallyEmpty() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var workspaceDirectory = GetDefaultWorkstreamDirectory(store, repo);
        Directory.CreateDirectory(workspaceDirectory);
        var primaryPath = Path.Combine(workspaceDirectory, "conversation.json");
        var backupPath = primaryPath + ".bak";
        var replaceTempPath = Path.Combine(workspaceDirectory, "conversation.json~RF3b379b.TMP");

        var empty = WorkspaceConversationState.Empty;
        var lessCompleteBackup = new WorkspaceConversationState(
            null,
            null,
            null,
            new[] { "old prompt" },
            Array.Empty<TranscriptTurnRecord>());
        var recovered = CreateCrashRecoveryState("session-recovered", turnCount: 2, threadCount: 1);

        File.WriteAllText(primaryPath, JsonSerializer.Serialize(empty));
        File.WriteAllText(backupPath, JsonSerializer.Serialize(lessCompleteBackup));
        File.WriteAllText(replaceTempPath, JsonSerializer.Serialize(recovered));
        File.SetLastWriteTimeUtc(primaryPath, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(backupPath, DateTime.UtcNow.AddSeconds(-5));
        File.SetLastWriteTimeUtc(replaceTempPath, DateTime.UtcNow.AddSeconds(-10));

        var loaded = store.Load(repo);

        Assert.Multiple(() => {
            Assert.That(loaded.SessionId, Is.EqualTo("session-recovered"));
            Assert.That(loaded.Turns, Has.Count.EqualTo(2));
            Assert.That(loaded.GetThreads(), Has.Count.EqualTo(1));
            Assert.That(new FileInfo(primaryPath).Length, Is.GreaterThan(500));
        });
    }

    [Test]
    public void Load_PrefersNewerSmallerSnapshotOverOlderLargerSnapshot() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var workspaceDirectory = store.GetWorkspaceStateDirectory(repo);
        Directory.CreateDirectory(workspaceDirectory);
        var oldReplaceTempPath = Path.Combine(workspaceDirectory, "conversation.json~RF-old.TMP");
        var newReplaceTempPath = Path.Combine(workspaceDirectory, "conversation.json~RF-new.TMP");
        var now = DateTimeOffset.UtcNow;

        var olderLarger = CreateCrashRecoveryState(
            "session-old",
            turnCount: 8,
            threadCount: 3,
            activityAt: now.AddDays(-1));
        var newerSmaller = CreateCrashRecoveryState(
            "session-new",
            turnCount: 2,
            threadCount: 1,
            activityAt: now) with {
                QueuedPromptEntries = [new QueuedPromptEntry("recover this queued prompt", true)],
                QueueLastChangedAt = now
            };

        File.WriteAllText(oldReplaceTempPath, JsonSerializer.Serialize(olderLarger));
        File.WriteAllText(newReplaceTempPath, JsonSerializer.Serialize(newerSmaller));
        File.SetLastWriteTimeUtc(oldReplaceTempPath, now.AddMinutes(-1).UtcDateTime);
        File.SetLastWriteTimeUtc(newReplaceTempPath, now.UtcDateTime);

        var loaded = store.Load(repo);

        Assert.Multiple(() => {
            Assert.That(loaded.SessionId, Is.EqualTo("session-new"));
            Assert.That(loaded.Turns, Has.Count.EqualTo(2));
            Assert.That(loaded.GetThreads(), Has.Count.EqualTo(1));
            Assert.That(loaded.QueuedPromptEntries, Has.Count.EqualTo(1));
            Assert.That(loaded.QueuedPromptEntries![0].Text, Is.EqualTo("recover this queued prompt"));
        });
    }

    [Test]
    public void Save_BlocksEmptyOverwriteUsingAtomicReplaceTempRecoveryCandidate() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var workspaceDirectory = GetDefaultWorkstreamDirectory(store, repo);
        Directory.CreateDirectory(workspaceDirectory);
        var primaryPath = Path.Combine(workspaceDirectory, "conversation.json");
        var replaceTempPath = Path.Combine(workspaceDirectory, "conversation.json~RF3b379b.TMP");

        var recovered = CreateCrashRecoveryState("session-recovered", turnCount: 1, threadCount: 1);

        File.WriteAllText(primaryPath, JsonSerializer.Serialize(WorkspaceConversationState.Empty));
        File.WriteAllText(replaceTempPath, JsonSerializer.Serialize(recovered));
        File.SetLastWriteTimeUtc(primaryPath, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(replaceTempPath, DateTime.UtcNow.AddSeconds(-5));

        var preserved = store.Save(repo, WorkspaceConversationState.Empty);

        var primary = JsonSerializer.Deserialize<WorkspaceConversationState>(File.ReadAllText(primaryPath));
        Assert.Multiple(() => {
            Assert.That(preserved.SessionId, Is.EqualTo("session-recovered"));
            Assert.That(preserved.Turns, Has.Count.EqualTo(1));
            Assert.That(primary, Is.Not.Null);
            Assert.That(primary!.SessionId, Is.EqualTo("session-recovered"));
            Assert.That(Directory.GetFiles(workspaceDirectory, "conversation.empty-overwrite.*.json"), Has.Length.EqualTo(1));
        });
    }

    // ── Corrupt-JSON fallback (TryLoadState silent catch) ─────────────────────

    [Test]
    public void Load_WhenPrimaryJsonCorrupt_FallsBackToBakFile() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var turn = new TranscriptTurnRecord(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow,
            "prompt",
            "thinking",
            "response",
            false,
            Array.Empty<TranscriptToolRecord>());

        var stateA = new WorkspaceConversationState(
            "session-1",
            DateTimeOffset.UtcNow,
            "original draft",
            new[] { "prompt" },
            new[] { turn });

        // First save creates conversation.json with stateA.
        store.Save(repo, stateA);
        // Second save promotes stateA to .bak and writes stateB to conversation.json.
        store.Save(repo, stateA with { PromptDraft = "updated draft" });

        // Corrupt the primary file.
        var workspaceDirectory = GetDefaultWorkstreamDirectory(store, repo);
        var primaryPath = Path.Combine(workspaceDirectory, "conversation.json");
        File.WriteAllText(primaryPath, "!! not valid json !!");

        var result = store.Load(repo);

        Assert.Multiple(() => {
            Assert.That(result.Turns, Has.Count.EqualTo(1));
            Assert.That(result.PromptDraft, Is.EqualTo("original draft"));
        });
    }

    [Test]
    public void Load_WhenPrimaryJsonCorrupt_AndNoBak_ThrowsInvalidData() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var stateA = new WorkspaceConversationState(
            "session-1",
            DateTimeOffset.UtcNow,
            "draft",
            new[] { "prompt" },
            new[] {
                new TranscriptTurnRecord(
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow,
                    "prompt",
                    "thinking",
                    "response",
                    false,
                    Array.Empty<TranscriptToolRecord>())
            });

        // Single save: produces conversation.json but no .bak.
        store.Save(repo, stateA);

        var workspaceDirectory = GetDefaultWorkstreamDirectory(store, repo);
        var primaryPath = Path.Combine(workspaceDirectory, "conversation.json");
        File.WriteAllText(primaryPath, "!! not valid json !!");

        Assert.That(
            () => store.Load(repo),
            Throws.TypeOf<InvalidDataException>()
                .With.Message.Contains("unreadable and unrecoverable"));
    }

    [Test]
    public void Load_MigratesLegacyConversationIntoDefaultWorkstream() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var workspaceDirectory = store.GetWorkspaceStateDirectory(repo);
        Directory.CreateDirectory(workspaceDirectory);
        var legacyConversationPath = Path.Combine(workspaceDirectory, "conversation.json");
        var legacy = new WorkspaceConversationState(
            "legacy-session",
            DateTimeOffset.UtcNow,
            "legacy draft",
            ["legacy prompt"],
            [new TranscriptTurnRecord(
                DateTimeOffset.UtcNow.AddMinutes(-1),
                DateTimeOffset.UtcNow,
                "legacy prompt",
                string.Empty,
                "legacy response",
                false,
                [])]);
        File.WriteAllText(legacyConversationPath, JsonSerializer.Serialize(legacy));

        var loaded = store.Load(repo);
        var defaultId = store.GetDefaultWorkstreamStableId(repo);
        var workstreamsRoot = Path.Combine(workspaceDirectory, "workstreams");
        var markerPath = Path.Combine(workstreamsRoot, "migration.json");
        var marker = JsonSerializer.Deserialize<WorkstreamMigrationMarker>(File.ReadAllText(markerPath));

        Assert.Multiple(() => {
            Assert.That(loaded.SessionId, Is.EqualTo("legacy-session"));
            Assert.That(loaded.Turns, Has.Count.EqualTo(1));
            Assert.That(loaded.WorkstreamStableId, Is.EqualTo(defaultId));
            Assert.That(loaded.WorkstreamDisplayName, Is.EqualTo("Default"));
            Assert.That(File.Exists(legacyConversationPath), Is.False);
            Assert.That(marker, Is.Not.Null);
            Assert.That(marker!.Stage, Is.EqualTo("completed"));
            Assert.That(marker.DefaultWorkstreamId, Is.EqualTo(defaultId));
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void DeleteWorkstream_CreatesTombstoneAndPreventsReload(bool prefixed, bool longPath) {
        using var workspace = new TestWorkspace();
        var root = GetStoreRoot(workspace, prefixed, longPath);
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        store.Save(repo, WorkspaceConversationState.Empty with { PromptDraft = "default" });
        const string deletedStreamId = "8d4b8f53-9c68-4022-804e-57fd4d221e61";
        store.SaveWorkstream(repo, deletedStreamId, WorkspaceConversationState.Empty with {
            WorkstreamDisplayName = "Review",
            PromptDraft = "secondary draft"
        });

        var deletedDirectory = store.GetWorkstreamStateDirectory(repo, deletedStreamId);
        Assert.That(deletedDirectory, Does.Not.StartWith(@"\\?\"));
        if (longPath)
            Assert.That(deletedDirectory.Length, Is.GreaterThan(260));
        var beforeDeletion = DateTimeOffset.UtcNow;
        store.DeleteWorkstream(repo, deletedStreamId);
        var reopened = new WorkspaceConversationStore(root);
        var tombstone = reopened.LoadWorkstreams(repo).Tombstones.Single(entry => entry.StableId == deletedStreamId);

        Assert.Multiple(() => {
            Assert.That(
                () => reopened.LoadWorkstream(repo, deletedStreamId),
                Throws.TypeOf<InvalidOperationException>().With.Message.Contains("was deleted"));
            Assert.That(Directory.Exists(deletedDirectory), Is.False);
            Assert.That(File.Exists(Path.Combine(deletedDirectory, "conversation.json")), Is.False);
            Assert.That(reopened.Load(repo).PromptDraft, Is.EqualTo("default"));
            Assert.That(tombstone.DeletedAt, Is.GreaterThanOrEqualTo(beforeDeletion));
            Assert.That(() => reopened.SaveWorkstream(repo, deletedStreamId, WorkspaceConversationState.Empty),
                Throws.TypeOf<InvalidOperationException>().With.Message.Contains("was deleted"));
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void DeleteWorkstream_RemovesReadOnlyTreeAndMigrationBackups(bool prefixed, bool longPath) {
        using var workspace = new TestWorkspace();
        var root = GetStoreRoot(workspace, prefixed, longPath);
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        var stateDirectory = store.GetWorkspaceStateDirectory(repo);
        Directory.CreateDirectory(stateDirectory);
        var legacy = Path.Combine(stateDirectory, "conversation.json");
        File.WriteAllText(legacy, JsonSerializer.Serialize(CreateCrashRecoveryState("legacy", 1, 0)));
        var id = store.Load(repo).WorkstreamStableId!;
        var directory = store.GetWorkstreamStateDirectory(repo, id);
        var backups = Path.Combine(stateDirectory, "workstreams", "migration-backups");
        var backup = Path.Combine(backups, "conversation.json");
        Assert.That(File.Exists(backup), Is.True, "Migration must create a real backup before deletion.");
        var nested = Path.Combine(directory, "sdk-config", "nested");
        Directory.CreateDirectory(nested);
        var nestedFile = Path.Combine(nested, "state.json");
        File.WriteAllText(nestedFile, "{}");
        File.WriteAllText(legacy, "stale legacy copy");
        using var readOnly = new ReadOnlyPaths(directory, nested, nestedFile, backups, backup, legacy);

        store.DeleteWorkstream(repo, id);
        var reopened = new WorkspaceConversationStore(root);
        var index = reopened.LoadWorkstreams(repo);

        Assert.Multiple(() => {
            Assert.That(Directory.Exists(directory), Is.False);
            Assert.That(Directory.Exists(backups), Is.False);
            Assert.That(File.Exists(legacy), Is.False);
            Assert.That(index.Tombstones.Select(entry => entry.StableId), Does.Contain(id));
            Assert.That(index.DefaultWorkstreamId, Is.Not.EqualTo(id));
            Assert.That(reopened.Load(repo).Turns, Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LoadWorkstreams_CompletesPendingReadOnlyRemovals(bool prefixed) {
        using var workspace = new TestWorkspace();
        var root = GetStoreRoot(workspace, prefixed, longPath: true);
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        var id = store.Load(repo).WorkstreamStableId!;
        var directory = store.GetWorkstreamStateDirectory(repo, id);
        var stateDirectory = store.GetWorkspaceStateDirectory(repo);
        store.DeleteWorkstream(repo, id);
        var tombstone = store.LoadWorkstreams(repo).Tombstones.Single(entry => entry.StableId == id);

        // A committed tombstone may outlive an interrupted physical deletion.
        Directory.CreateDirectory(directory);
        var stale = Path.Combine(directory, "conversation.json");
        File.WriteAllText(stale, "must not be loaded");
        var backups = Path.Combine(stateDirectory, "workstreams", "migration-backups");
        Directory.CreateDirectory(backups);
        var backup = Path.Combine(backups, "conversation.json");
        File.WriteAllText(backup, "must not be recovered");
        var legacy = Path.Combine(stateDirectory, "conversation.json");
        File.WriteAllText(legacy, "must not be migrated");
        using var readOnly = new ReadOnlyPaths(directory, stale, backups, backup, legacy);

        var reopened = new WorkspaceConversationStore(root);
        var index = reopened.LoadWorkstreams(repo);

        Assert.Multiple(() => {
            Assert.That(Directory.Exists(directory), Is.False);
            Assert.That(Directory.Exists(backups), Is.False);
            Assert.That(File.Exists(legacy), Is.False);
            Assert.That(index.Tombstones.Single(entry => entry.StableId == id), Is.EqualTo(tombstone));
            Assert.That(reopened.LoadWorkstreams(repo).Tombstones, Has.Count.EqualTo(1));
            Assert.That(reopened.Load(repo).Turns, Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Load_CompletesClearCheckpointAndRemovesReadOnlyRecoveryFiles(bool prefixed) {
        using var workspace = new TestWorkspace();
        var root = GetStoreRoot(workspace, prefixed, longPath: true);
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        var saved = store.Save(repo, CreateCrashRecoveryState("session", 1, 0));
        var id = saved.WorkstreamStableId!;
        var directory = store.GetWorkstreamStateDirectory(repo, id);
        var primary = Path.Combine(directory, "conversation.json");
        var recoveryFiles = new[] {
            primary + ".bak", primary + ".backup", primary + ".tmp",
            primary + "~RF123.TMP", primary + ".write.tmp",
            Path.Combine(directory, "conversation.rescue.json")
        };
        foreach (var file in recoveryFiles)
            File.Copy(primary, file);
        var checkpoint = Path.Combine(directory, "clear.json");
        var cleared = WorkspaceConversationState.Empty with {
            SchemaVersion = saved.SchemaVersion,
            WorkstreamStableId = id,
            ClearedAt = DateTimeOffset.UtcNow
        };
        File.WriteAllText(checkpoint, JsonSerializer.Serialize(cleared));
        var stagedIndex = Path.Combine(store.GetWorkspaceStateDirectory(repo), "workstreams", "index.staged.json");
        File.WriteAllText(stagedIndex, "abandoned index");
        using var readOnly = new ReadOnlyPaths([.. recoveryFiles, checkpoint, stagedIndex]);

        var loaded = new WorkspaceConversationStore(root).Load(repo);

        Assert.Multiple(() => {
            Assert.That(loaded.Turns, Is.Empty);
            Assert.That(loaded.ClearedAt, Is.EqualTo(cleared.ClearedAt));
            Assert.That(recoveryFiles.Where(File.Exists), Is.Empty);
            Assert.That(File.Exists(checkpoint), Is.False);
            Assert.That(File.Exists(stagedIndex), Is.False);
            Assert.That(File.Exists(primary), Is.True);
        });
    }

    [TestCase("state.")]
    [TestCase("state ")]
    public void DeleteWorkstream_ExtendedOnlyRootDoesNotTouchOrdinarySibling(string directoryName) {
        using var workspace = new TestWorkspace();
        var repo = workspace.GetPath("repo");
        var ordinary = new WorkspaceConversationStore(workspace.GetPath("state"));
        var ordinaryState = ordinary.Save(repo, WorkspaceConversationState.Empty with { PromptDraft = "keep" });
        var literalRoot = @"\\?\" + workspace.GetPath(directoryName);
        var literal = new WorkspaceConversationStore(literalRoot);
        var literalState = literal.Save(repo, WorkspaceConversationState.Empty with { PromptDraft = "delete" });
        var literalDirectory = literal.GetWorkstreamStateDirectory(repo, literalState.WorkstreamStableId!);

        Assert.That(literalDirectory, Does.StartWith(literalRoot + @"\"));
        literal.DeleteWorkstream(repo, literalState.WorkstreamStableId!);

        Assert.Multiple(() => {
            Assert.That(Directory.Exists(literalDirectory), Is.False);
            Assert.That(ordinary.Load(repo).PromptDraft, Is.EqualTo("keep"));
            Assert.That(ordinary.LoadWorkstreams(repo).DefaultWorkstreamId, Is.EqualTo(ordinaryState.WorkstreamStableId));
            Assert.That(ordinary.LoadWorkstreams(repo).Tombstones, Is.Empty);
        });
    }

    [TestCase("state.", false)]
    [TestCase("state.", true)]
    [TestCase("state ", false)]
    [TestCase("state ", true)]
    public void DeleteWorkstream_RemovesLiteralChildrenUnderOrdinaryRoot(string name, bool ordinarySibling) {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(workspace.GetPath("store"));
        var repo = workspace.GetPath("repo");
        var id = store.Load(repo).WorkstreamStableId!;
        var directory = store.GetWorkstreamStateDirectory(repo, id);
        var literalChild = @"\\?\" + Path.Combine(directory, name);
        Directory.CreateDirectory(literalChild);
        var literalFile = literalChild + @"\file. ";
        File.WriteAllText(literalFile, "delete");
        if (ordinarySibling)
            Directory.CreateDirectory(Path.Combine(directory, "state"));
        using var readOnly = new ReadOnlyPaths(literalChild, literalFile);

        store.DeleteWorkstream(repo, id);

        Assert.That(Directory.Exists(directory), Is.False);
        Assert.That(store.LoadWorkstreams(repo).Tombstones.Select(entry => entry.StableId), Does.Contain(id));
    }

    [Test]
    public void DeleteWorkstream_LockedFileSurfacesFailureAndLeavesResumableTombstone() {
        using var workspace = new TestWorkspace();
        var root = GetStoreRoot(workspace, prefixed: true, longPath: false);
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        var id = store.Load(repo).WorkstreamStableId!;
        var directory = store.GetWorkstreamStateDirectory(repo, id);
        var lockPath = Path.Combine(directory, "locked");
        using (var locked = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) {
            Assert.That(() => store.DeleteWorkstream(repo, id), Throws.InstanceOf<IOException>());
            var indexPath = Path.Combine(store.GetWorkspaceStateDirectory(repo), "workstreams", "index.json");
            var index = JsonSerializer.Deserialize<WorkstreamIndexState>(File.ReadAllText(indexPath))!;
            Assert.That(index.Tombstones.Select(entry => entry.StableId), Does.Contain(id));
        }

        var reopened = new WorkspaceConversationStore(root);
        Assert.Multiple(() => {
            Assert.That(reopened.LoadWorkstreams(repo).Tombstones.Select(entry => entry.StableId), Does.Contain(id));
            Assert.That(Directory.Exists(directory), Is.False);
        });
    }

    [Test]
    public void DeleteWorkstream_DoesNotChangeReadOnlyJunctionTarget() {
        using var workspace = new TestWorkspace();
        var store = new WorkspaceConversationStore(GetStoreRoot(workspace, prefixed: true, longPath: false));
        var repo = workspace.GetPath("repo");
        var id = store.Load(repo).WorkstreamStableId!;
        var target = workspace.GetPath("outside-store");
        Directory.CreateDirectory(target);
        var sentinel = Path.Combine(target, "keep.txt");
        File.WriteAllText(sentinel, "keep");
        using var readOnly = new ReadOnlyPaths(target, sentinel);
        var link = Path.Combine(store.GetWorkstreamStateDirectory(repo, id), "external-link");
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
            $"$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path '{link.Replace("'", "''")}' -Target '{target.Replace("'", "''")}' | Out-Null" })
            start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        Assert.That(process.WaitForExit(15000), Is.True, "Junction creation timed out.");
        Assert.That(process.ExitCode, Is.Zero);
        Assert.That(File.GetAttributes(link) & FileAttributes.ReparsePoint, Is.EqualTo(FileAttributes.ReparsePoint));

        store.DeleteWorkstream(repo, id);

        Assert.Multiple(() => {
            Assert.That(Directory.Exists(link), Is.False);
            Assert.That(File.ReadAllText(sentinel), Is.EqualTo("keep"));
            Assert.That(File.GetAttributes(target) & FileAttributes.ReadOnly, Is.EqualTo(FileAttributes.ReadOnly));
            Assert.That(File.GetAttributes(sentinel) & FileAttributes.ReadOnly, Is.EqualTo(FileAttributes.ReadOnly));
        });
    }

    private static string GetStoreRoot(TestWorkspace workspace, bool prefixed, bool longPath) {
        var root = longPath
            ? workspace.GetPath(new string('a', 80), new string('b', 80), new string('c', 80), "state")
            : workspace.GetPath("state");
        root = Path.GetFullPath(root);
        // GetFullPath alone need not add the prefix, even for paths longer than MAX_PATH.
        return Path.GetFullPath(prefixed ? @"\\?\" + root + @"\" : root);
    }

    private sealed class ReadOnlyPaths : IDisposable {
        private readonly string[] _paths;

        public ReadOnlyPaths(params string[] paths) {
            _paths = paths;
            foreach (var path in paths)
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        }

        public void Dispose() {
            foreach (var path in _paths) {
                if (File.Exists(path) || Directory.Exists(path))
                    File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            }
        }
    }

    [Test]
    public void FutureSchema_RefusesLoadAndSaveWithoutOverwrite() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        var workspaceDirectory = store.GetWorkspaceStateDirectory(repo);
        var workstreamsRoot = Path.Combine(workspaceDirectory, "workstreams");
        Directory.CreateDirectory(workstreamsRoot);
        var futureIndex = """
            {
              "SchemaVersion": 999,
              "DefaultWorkstreamId": "future-default",
              "Workstreams": [],
              "MigrationCompletedAt": "2026-01-01T00:00:00Z",
              "ActiveWorkstreamId": null,
              "RunningWorkstreamIdentity": null,
              "LastRunWorkstreamIdentity": null,
              "DeletedWorkstreams": []
            }
            """;
        File.WriteAllText(Path.Combine(workstreamsRoot, "index.json"), futureIndex);

        Assert.That(
            () => store.Load(repo),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("newer than supported"));

        Assert.That(() => store.SaveWorkstream(
            repo, "53e5f02f-c309-4ef6-b63e-b8bfbe8ec30f",
            WorkspaceConversationState.Empty with { PromptDraft = "must not overwrite" }),
            Throws.TypeOf<InvalidDataException>());
        Assert.That(File.ReadAllText(Path.Combine(workstreamsRoot, "index.json")), Is.EqualTo(futureIndex));
    }

    private static WorkspaceConversationState CreateCrashRecoveryState(
        string sessionId,
        int turnCount,
        int threadCount,
        DateTimeOffset? activityAt = null) {
        var now = activityAt ?? DateTimeOffset.UtcNow;
        var turns = Enumerable.Range(0, turnCount)
            .Select(index => new TranscriptTurnRecord(
                now.AddMinutes(-10 + index),
                now.AddMinutes(-9 + index),
                $"prompt {index}",
                string.Empty,
                $"response {index}",
                false,
                Array.Empty<TranscriptToolRecord>()))
            .ToArray();

        var threads = Enumerable.Range(0, threadCount)
            .Select(index => new TranscriptThreadRecord(
                $"thread-{index}",
                $"Agent {index}",
                null,
                $"tool-{index}",
                "agent",
                $"Agent {index}",
                null,
                "general-purpose",
                $"agent-{index}",
                $"agent prompt {index}",
                null,
                null,
                null,
                Array.Empty<string>(),
                null,
                "Running",
                string.Empty,
                now.AddMinutes(-8 + index),
                null,
                new[] {
                    new TranscriptTurnRecord(
                        now.AddMinutes(-8 + index),
                        null,
                        $"agent prompt {index}",
                        string.Empty,
                        string.Empty,
                        false,
                        Array.Empty<TranscriptToolRecord>())
                }))
            .ToArray();

        return new WorkspaceConversationState(
            sessionId,
            now,
            null,
            new[] { "recent prompt" },
            turns,
            threads,
            new[] { sessionId });
    }

    private static string GetDefaultWorkstreamDirectory(WorkspaceConversationStore store, string workspacePath) {
        var defaultId = store.GetDefaultWorkstreamStableId(workspacePath);
        return store.GetWorkstreamStateDirectory(workspacePath, defaultId);
    }
}
