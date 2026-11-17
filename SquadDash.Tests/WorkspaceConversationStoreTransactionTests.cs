using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceConversationStoreTransactionTests {
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-01T12:00:00Z");
    private TestWorkspace _workspace = null!;
    private string _root = null!;
    private string _repo = null!;
    private WorkspaceConversationStore _store = null!;
    private WorkspaceConversationState _original = null!;
    private WorkstreamIndexState _index = null!;
    private string Id => _original.WorkstreamStableId!;
    private string Primary => Path.Combine(_store.GetWorkstreamStateDirectory(_repo, Id), "conversation.json");
    private string IndexPath => Path.Combine(_store.GetWorkspaceStateDirectory(_repo), "workstreams", "index.json");
    private string Journal => Path.Combine(Path.GetDirectoryName(IndexPath)!, "save-transaction.json");
    private string ClearCheckpoint => Path.Combine(Path.GetDirectoryName(Primary)!, "clear.json");

    [SetUp]
    public void SetUp() {
        _workspace = new TestWorkspace();
        _root = _workspace.GetPath("state");
        _repo = _workspace.GetPath("repo");
        Directory.CreateDirectory(_repo);
        _store = new WorkspaceConversationStore(_root);
        var turn = new TranscriptTurnRecord(Now.AddMinutes(-2), Now.AddMinutes(-1),
            "original prompt", "original thinking", "original answer", false, []);
        var initial = _store.Save(_repo, new WorkspaceConversationState(
            "original-session", Now, "original draft", ["first prompt", "original prompt"], [turn]) {
            ContextBoundaryId = "original-boundary",
            ContextBoundaryOriginAt = Now.AddDays(-1),
            CoordinatorSessionIdentity = "original-session",
            ProviderSessionIdentity = "original-session",
            CompletedCoordinatorTurnCount = 17,
            CompletedCoordinatorTurnIds = [Guid.NewGuid()],
            HistoryDraft = "original history draft",
            RecentSessionIds = ["original-session", "earlier-session"],
            PromptDraftCaretIndex = 3,
            PromptDraftSelectionStart = 1,
            PromptDraftSelectionLength = 2
        });
        var other = _store.CreateWorkstream(_repo, "Other");
        _store.SaveWorkspaceQueue(_repo, new WorkspaceQueueState([
            new("selected queue", true, IsLocked: true, QueueNumber: 8) { TargetWorkstreamStableId = initial.WorkstreamStableId },
            new("other queue", false, QueueNumber: 9) { TargetWorkstreamStableId = other.StableId }
        ], RightmostHeld: true, LastChangedAt: Now, ActiveTabIndex: 1,
            StopPauseAwaitingResponse: true, DayCounter: 9, CounterDate: "2026-06-01"));
        _original = _store.LoadWorkstream(_repo, initial.WorkstreamStableId!, markViewed: false);
        _index = _store.LoadWorkstreams(_repo);
        File.WriteAllText(Primary + ".bak", JsonSerializer.Serialize(_original));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Primary)!, "conversation.rescue.json"),
            JsonSerializer.Serialize(_original));
    }

    [TearDown]
    public void TearDown() => _workspace.Dispose();

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void LockedBackupOrIndex_FailureRetainsOriginalWhileLockedAndAfterReopen(bool clear, bool index) {
        var path = index ? IndexPath : Primary + ".bak";
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            AssertIoFailure(() => Mutate(_store, clear));
            AssertOriginal(new WorkspaceConversationStore(_root));
        }
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.That(File.Exists(Journal), Is.False);
        Assert.That(File.Exists(ClearCheckpoint), Is.False);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ExclusivelyLockedBackupOrIndex_FailureLeavesOriginalAfterRelease(bool clear, bool index) {
        using (var locked = new FileStream(index ? IndexPath : Primary + ".bak",
                   FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            AssertIoFailure(() => Mutate(_store, clear));
        }
        AssertOriginal(new WorkspaceConversationStore(_root));
    }

    private static IEnumerable<TestCaseData> DurableSteps() {
        foreach (var clear in new[] { false, true }) {
            foreach (var step in new[] { "prepared", "primary-written", "index-written", "ready-to-commit" })
                yield return new TestCaseData(clear, step);
        }
        yield return new TestCaseData(false, "backup-written");
        foreach (var step in new[] { "clear-checkpoint-written", "clear-index-written", "recovery-purged", "migration-purged" })
            yield return new TestCaseData(true, step);
    }

    [TestCaseSource(nameof(DurableSteps))]
    public void FailureAfterDurableStep_WithInterruptedRollback_ReopenRestoresOriginal(bool clear, string step) {
        InterruptSaveAndRollback(clear, step);
        Assert.That(File.Exists(Journal), Is.True);
        if (step is "primary-written" or "index-written" or "ready-to-commit") {
            var partial = JsonSerializer.Deserialize<WorkspaceConversationState>(File.ReadAllText(Primary))!;
            Assert.That(partial.SessionId, Is.EqualTo("prepared-session"),
                "Exercise a real durable partial write, not just a preflight failure.");
        }
        AssertOriginal(new WorkspaceConversationStore(_root));
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.That(File.Exists(Journal), Is.False);
        Assert.That(File.Exists(ClearCheckpoint), Is.False);
    }

    [TestCase(false, "rollback-started")]
    [TestCase(false, "rollback-primary-restored")]
    [TestCase(false, "rollback-index-restored")]
    [TestCase(false, "rollback-recovery-restored")]
    [TestCase(false, "rollback-ready")]
    [TestCase(true, "rollback-started")]
    [TestCase(true, "rollback-primary-restored")]
    [TestCase(true, "rollback-index-restored")]
    [TestCase(true, "rollback-recovery-restored")]
    [TestCase(true, "rollback-ready")]
    public void RecoveryInterruptedAgain_JournalRemainsAuthoritativeAndReplayIsIdempotent(bool clear, string step) {
        InterruptSaveAndRollback(clear, "ready-to-commit");
        var reopened = new WorkspaceConversationStore(_root) {
            SaveTransactionCheckpoint = checkpoint => {
                if (checkpoint == step)
                    throw new IOException("Interrupted recovery");
            }
        };
        AssertOriginal(reopened);
        Assert.That(File.Exists(Journal), Is.True);
        AssertIoFailure(() => reopened.SaveWorkspaceQueue(_repo, WorkspaceQueueState.Empty));
        AssertIoFailure(() => reopened.ClearWorkstream(_repo, Id));
        AssertIoFailure(() => reopened.RenameWorkstream(_repo, Id, "Must not publish"));
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.That(File.Exists(Journal), Is.False);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void LockAcquiredAfterIndexWrite_BlocksRollbackButOriginalRemainsReadable(bool clear, bool lockPrimary) {
        FileStream? locked = null;
        try {
            _store.SaveTransactionCheckpoint = step => {
                if (step == "index-written") {
                    locked = new FileStream(lockPrimary ? Primary : IndexPath,
                        FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    throw new IOException("Failure after durable index write");
                }
            };
            AssertIoFailure(() => Mutate(_store, clear));
            Assert.That(File.Exists(Journal), Is.True);
            var reopened = new WorkspaceConversationStore(_root);
            AssertOriginal(reopened);
            var defaultState = reopened.Load(_repo);
            Assert.That(defaultState.SessionId, Is.EqualTo(_original.SessionId));
            Assert.That(defaultState.ContextBoundaryId, Is.EqualTo(_original.ContextBoundaryId));
            AssertIoFailure(() => reopened.SaveWorkspaceQueue(_repo, WorkspaceQueueState.Empty));
        }
        finally {
            locked?.Dispose();
        }
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.That(File.Exists(Journal), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SessionWithoutTurns_LockedRecoveryScanRetainsReadableUndo(bool clear) {
        _original = _original with { Turns = [] };
        File.WriteAllText(Primary, JsonSerializer.Serialize(_original));
        File.WriteAllText(Primary + ".bak", JsonSerializer.Serialize(_original));
        FileStream? locked = null;
        try {
            _store.SaveTransactionCheckpoint = step => {
                if (step == (clear ? "clear-checkpoint-written" : "backup-written")) {
                    locked = new FileStream(Primary + ".bak", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    throw new IOException("Failure with a locked recovery candidate");
                }
            };
            AssertIoFailure(() => Mutate(_store, clear));
            Assert.That(File.Exists(Journal), Is.True);
            AssertOriginal(new WorkspaceConversationStore(_root));
        }
        finally {
            locked?.Dispose();
        }
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.That(File.Exists(Journal), Is.False);
    }

    [Test]
    public void RollbackOfSessionWithoutTurns_DoesNotRecoverRejectedPartialWrite() {
        var rejectedTurn = _original.Turns[0];
        _original = _original with { Turns = [] };
        File.WriteAllText(Primary, JsonSerializer.Serialize(_original));
        File.WriteAllText(Primary + ".bak", JsonSerializer.Serialize(_original));
        _store.SaveTransactionCheckpoint = step => {
            if (step == "primary-written") {
                File.WriteAllText(Primary + ".tmp", JsonSerializer.Serialize(FreshState() with { Turns = [rejectedTurn] }));
                throw new IOException("Failed write left a recoverable partial snapshot");
            }
        };
        Assert.Throws<IOException>(() => Mutate(_store, clear: false));
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.That(File.Exists(Primary + ".tmp"), Is.False);
        Assert.That(File.Exists(Journal), Is.False);
    }

    [Test]
    public void Rollback_RemovesAllRejectedSnapshotsBeforeLaterPrimaryLoss(
        [Values] bool clear, [Values] bool hasTurns, [Values] bool corruptPrimary) {
        var rejectedTurn = _original.Turns[0];
        if (!hasTurns) {
            _original = _original with { Turns = [] };
            File.WriteAllText(Primary, JsonSerializer.Serialize(_original));
            File.WriteAllText(Primary + ".bak", JsonSerializer.Serialize(_original));
        }
        string[] rejectedPaths = [
            Primary + ".tmp", Primary + ".backup", Primary + ".partial.tmp",
            Path.Combine(Path.GetDirectoryName(Primary)!, "conversation.rejected.json"),
            .. Enumerable.Range(0, 5).Select(i => Primary + $"~RF{i}.TMP")
        ];
        _store.SaveTransactionCheckpoint = step => {
            if (step == "primary-written") {
                foreach (var path in rejectedPaths) {
                    File.WriteAllText(path, JsonSerializer.Serialize(FreshState() with { Turns = [rejectedTurn] }));
                    // These become eligible after primary loss, even outside today's scan limits.
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
                }
                throw new IOException("Failed write left rejected recovery snapshots");
            }
        };

        AssertIoFailure(() => Mutate(_store, clear));
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.Multiple(() => {
            Assert.That(rejectedPaths.Where(File.Exists), Is.Empty);
            Assert.That(File.Exists(Journal), Is.False);
            Assert.That(File.Exists(Primary + ".bak"), Is.True);
        });
        LosePrimary(corruptPrimary);
        AssertOriginal(new WorkspaceConversationStore(_root));
        AssertOriginal(new WorkspaceConversationStore(_root));
    }

    [Test]
    public void LockedRejectedSnapshot_RetainsUndoAndBlocksMutationsUntilReplay(
        [Values] bool clear, [Values] bool hasTurns,
        [Values(FileShare.None, FileShare.Read)] FileShare sharing) {
        var rejectedTurn = _original.Turns[0];
        if (!hasTurns) {
            _original = _original with { Turns = [] };
            File.WriteAllText(Primary, JsonSerializer.Serialize(_original));
            File.WriteAllText(Primary + ".bak", JsonSerializer.Serialize(_original));
        }
        var rejectedPath = Primary + ".tmp";
        FileStream? locked = null;
        try {
            _store.SaveTransactionCheckpoint = step => {
                if (step == "primary-written") {
                    File.WriteAllText(rejectedPath, JsonSerializer.Serialize(FreshState() with { Turns = [rejectedTurn] }));
                    locked = new FileStream(rejectedPath, FileMode.Open, FileAccess.Read, sharing);
                    throw new IOException("Failure with a locked rejected snapshot");
                }
            };
            AssertIoFailure(() => Mutate(_store, clear));
            Assert.That(File.Exists(Journal), Is.True);
            // Undo, not the locked rejected candidate, must remain authoritative without a primary.
            LosePrimary(corruptPrimary: false);
            var reopened = new WorkspaceConversationStore(_root);
            AssertOriginal(reopened);
            AssertIoFailure(() => Mutate(reopened, clear));
            AssertIoFailure(() => reopened.SaveWorkspaceQueue(_repo, WorkspaceQueueState.Empty));
            AssertIoFailure(() => reopened.RenameWorkstream(_repo, Id, "Must not publish"));
            AssertOriginal(reopened);
            Assert.That(File.Exists(Journal), Is.True);
            Assert.That(File.Exists(rejectedPath), Is.True);
        }
        finally {
            locked?.Dispose();
        }

        var interrupted = new WorkspaceConversationStore(_root) {
            SaveTransactionCheckpoint = step => {
                if (step == "rollback-recovery-restored")
                    throw new IOException("Interrupted after recovery snapshots were restored");
            }
        };
        AssertOriginal(interrupted);
        Assert.That(File.Exists(rejectedPath), Is.False);
        Assert.That(File.Exists(Journal), Is.True);
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.That(File.Exists(Journal), Is.False);
        LosePrimary(corruptPrimary: true);
        AssertOriginal(new WorkspaceConversationStore(_root));
        AssertOriginal(new WorkspaceConversationStore(_root));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void JournalDeletionFailure_IsNotReportedAsSuccessfulCommit(bool clear) {
        FileStream? locked = null;
        try {
            _store.SaveTransactionCheckpoint = step => {
                if (step == "ready-to-commit")
                    locked = new FileStream(Journal, FileMode.Open, FileAccess.Read, FileShare.Read);
            };
            AssertIoFailure(() => Mutate(_store, clear));
            Assert.That(File.Exists(Journal), Is.True);
            AssertOriginal(new WorkspaceConversationStore(_root));
        }
        finally {
            locked?.Dispose();
        }
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.That(File.Exists(Journal), Is.False);
    }

    [Test]
    public void LockedClearCheckpointCannotSupersedeUndoOnReopen() {
        FileStream? locked = null;
        try {
            _store.SaveTransactionCheckpoint = step => {
                if (step == "clear-checkpoint-written")
                    locked = new FileStream(ClearCheckpoint, FileMode.Open, FileAccess.Read, FileShare.Read);
            };
            AssertIoFailure(() => Mutate(_store, clear: true));
            Assert.That(File.Exists(Journal), Is.True);
            Assert.That(File.Exists(ClearCheckpoint), Is.True);
            AssertOriginal(new WorkspaceConversationStore(_root));
        }
        finally {
            locked?.Dispose();
        }
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.That(File.Exists(ClearCheckpoint), Is.False);
        Assert.That(File.Exists(Journal), Is.False);
    }

    [Test]
    public void LockedMigrationCopy_ClearFailureRestoresOriginalAfterRecoveryPurge() {
        var backupDirectory = Path.Combine(Path.GetDirectoryName(IndexPath)!, "migration-backups");
        Directory.CreateDirectory(backupDirectory);
        var backup = Path.Combine(backupDirectory, "conversation.json");
        File.WriteAllText(backup, JsonSerializer.Serialize(_original));
        var recoveryPurged = false;
        _store.SaveTransactionCheckpoint = step => {
            if (step == "recovery-purged")
                recoveryPurged = !File.Exists(Primary + ".bak");
        };
        using (var locked = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            AssertIoFailure(() => Mutate(_store, clear: true));
            Assert.That(recoveryPurged, Is.True, "The failure occurs after the recovery purge.");
            AssertOriginal(new WorkspaceConversationStore(_root));
            Assert.That(File.Exists(Primary + ".bak"), Is.True, "Rollback restores original backup recoverability.");
        }
        AssertOriginal(new WorkspaceConversationStore(_root));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CancellationBeforeCommit_RestoresOriginal(bool clear) {
        using var cancellation = new CancellationTokenSource();
        _store.SaveTransactionCheckpoint = step => {
            if (step == "ready-to-commit")
                cancellation.Cancel();
        };
        var incoming = clear
            ? WorkspaceConversationState.Empty with { WorkstreamStableId = Id, ClearedAt = Now.AddMinutes(1) }
            : FreshState();
        Assert.Throws<OperationCanceledException>(() => _store.Save(_repo, incoming, cancellation.Token));
        AssertOriginal(new WorkspaceConversationStore(_root));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SuccessfulMutation_ReopensNewSessionAndLeavesNoUndoOrClearCheckpoint(bool clear) {
        var saved = Mutate(_store, clear);
        var reopened = new WorkspaceConversationStore(_root);
        var loaded = reopened.LoadWorkstream(_repo, Id, markViewed: false);
        Assert.Multiple(() => {
            Assert.That(JsonSerializer.Serialize(loaded), Is.EqualTo(JsonSerializer.Serialize(saved)));
            Assert.That(loaded.SessionId, Is.EqualTo("prepared-session"));
            Assert.That(loaded.CompletedCoordinatorTurnCount, Is.Zero);
            Assert.That(loaded.ContextBoundaryId, Is.EqualTo("prepared-boundary"));
            Assert.That(loaded.Turns.Count, Is.EqualTo(clear ? 0 : _original.Turns.Count));
            Assert.That(reopened.LoadWorkstreams(_repo).Queue.Entries.Count, Is.EqualTo(clear ? 1 : 2));
            Assert.That(File.Exists(Journal), Is.False);
            Assert.That(File.Exists(ClearCheckpoint), Is.False);
        });
        if (clear)
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(Primary)!, "conversation.*"),
                Is.EquivalentTo(new[] { Primary }));
    }

    [Test]
    public void InvalidUndoJournal_IsNotSilentlyIgnored() {
        InterruptSaveAndRollback(clear: true, "primary-written");
        File.WriteAllText(Journal, "{\"SchemaVersion\":999}");
        var reopened = new WorkspaceConversationStore(_root);
        Assert.Throws<InvalidDataException>(() => reopened.LoadWorkstream(_repo, Id));
        Assert.Throws<InvalidDataException>(() => reopened.LoadWorkstreams(_repo));
        Assert.That(File.Exists(Journal), Is.True);
        Assert.That(File.Exists(ClearCheckpoint), Is.True);
    }

    [Test]
    public void InterruptedCreation_RestoresOriginalCatalogWithoutPublishingNewWorkstream() {
        _store.SaveTransactionCheckpoint = step => {
            if (step is "index-written" or "rollback-started")
                throw new IOException("Interrupted creation");
        };
        Assert.Throws<IOException>(() => _store.CreateWorkstream(_repo, "Uncommitted"));
        Assert.That(File.Exists(Journal), Is.True);
        AssertOriginal(new WorkspaceConversationStore(_root));
        Assert.That(File.Exists(Journal), Is.False);
    }

    private void InterruptSaveAndRollback(bool clear, string step) {
        _store.SaveTransactionCheckpoint = checkpoint => {
            if (checkpoint == step || checkpoint == "rollback-started")
                throw new IOException("Simulated interruption at " + checkpoint);
        };
        Assert.Throws<IOException>(() => Mutate(_store, clear));
    }

    private WorkspaceConversationState Mutate(WorkspaceConversationStore store, bool clear) =>
        clear
            ? store.ClearWorkstream(_repo, Id, "prepared-session", "prepared-boundary", Now.AddMinutes(1))
            : store.Save(_repo, FreshState());

    private WorkspaceConversationState FreshState() => _original with {
        SessionId = "prepared-session",
        SessionUpdatedAt = Now.AddMinutes(1),
        CoordinatorSessionIdentity = "prepared-session",
        ProviderSessionIdentity = "prepared-session",
        ContextBoundaryId = "prepared-boundary",
        ContextBoundaryOriginAt = Now.AddMinutes(1),
        CompletedCoordinatorTurnCount = 0,
        CompletedCoordinatorTurnIds = null,
        RecentSessionIds = ["prepared-session", .. _original.GetRecentSessionIds()]
    };

    private void LosePrimary(bool corruptPrimary) {
        if (corruptPrimary)
            File.WriteAllText(Primary, "{invalid JSON");
        else
            File.Delete(Primary);
    }

    private void AssertOriginal(WorkspaceConversationStore store) {
        var loaded = store.LoadWorkstream(_repo, Id, markViewed: false);
        Assert.Multiple(() => {
            Assert.That(JsonSerializer.Serialize(loaded), Is.EqualTo(JsonSerializer.Serialize(_original)),
                "The entire original session, transcript, pressure boundary/count, history and queue must survive.");
            Assert.That(JsonSerializer.Serialize(store.LoadWorkstreams(_repo)), Is.EqualTo(JsonSerializer.Serialize(_index)),
                "Catalog metadata, other workstreams and workspace queue must also be restored.");
        });
    }

    private static void AssertIoFailure(TestDelegate action) {
        var error = Assert.Catch(action);
        Assert.That(error, Is.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
    }
}
