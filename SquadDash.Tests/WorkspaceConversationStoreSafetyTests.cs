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

    [Test]
    public void DeleteWorkstream_CreatesTombstoneAndPreventsReload() {
        using var workspace = new TestWorkspace();
        var root = workspace.GetPath("state");
        var store = new WorkspaceConversationStore(root);
        var repo = workspace.GetPath("repo");
        Directory.CreateDirectory(repo);

        store.Save(repo, WorkspaceConversationState.Empty with { PromptDraft = "default" });
        const string deletedStreamId = "8d4b8f53-9c68-4022-804e-57fd4d221e61";
        store.SaveWorkstream(repo, deletedStreamId, WorkspaceConversationState.Empty with {
            WorkstreamDisplayName = "Review",
            PromptDraft = "secondary draft"
        });

        store.DeleteWorkstream(repo, deletedStreamId);
        var deletedDirectory = store.GetWorkstreamStateDirectory(repo, deletedStreamId);

        Assert.Multiple(() => {
            Assert.That(
                () => store.LoadWorkstream(repo, deletedStreamId),
                Throws.TypeOf<InvalidOperationException>().With.Message.Contains("was deleted"));
            Assert.That(Directory.Exists(deletedDirectory), Is.False);
            Assert.That(File.Exists(Path.Combine(deletedDirectory, "conversation.json")), Is.False);
            Assert.That(store.Load(repo).PromptDraft, Is.EqualTo("default"));
        });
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
