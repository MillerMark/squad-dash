using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace SquadDash;

internal sealed class WorkspaceConversationStore {
    private const int CurrentWorkstreamSchemaVersion = 1;
    private const long SlowConversationSaveTraceMilliseconds = 2_000;
    private const string DefaultWorkstreamName = "Default";
    private static readonly TimeSpan RecoveryCandidateStalenessTolerance = TimeSpan.FromHours(24);
    private readonly string _rootDirectory;
    internal Action<string>? MigrationCheckpoint { get; set; }
    internal Action<string>? SaveTransactionCheckpoint { get; set; }

    public WorkspaceConversationStore()
        : this(Path.Combine(SquadDashPaths.AppData, "workspaces")) {
    }

    internal WorkspaceConversationStore(string rootDirectory) {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            throw new ArgumentException("Root directory cannot be empty.", nameof(rootDirectory));

        // All persisted and enumerated paths originate here, including recovery and migration copies.
        _rootDirectory = FileSystemPaths.Normalize(rootDirectory);
        Directory.CreateDirectory(_rootDirectory);
    }

    public WorkspaceConversationState Load(string workspaceFolder) {
        var normalizedWorkspace = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalizedWorkspace);

        var index = EnsureWorkstreamIndex(normalizedWorkspace, allowPendingTransactionRead: true);
        var loaded = LoadStateWithRecovery(normalizedWorkspace, index.DefaultWorkstreamId, repairPrimary: true)
            with {
                WorkstreamDisplayName = index.Workstreams.Single(stream => stream.StableId == index.DefaultWorkstreamId).DisplayName,
                LastViewedAt = DateTimeOffset.UtcNow
            };
        if (!File.Exists(GetSaveTransactionPath(normalizedWorkspace)))
            TouchWorkstreamIndex(
                normalizedWorkspace,
                index,
                index.DefaultWorkstreamId,
                loaded.WorkstreamDisplayName ?? DefaultWorkstreamName,
                loaded, viewed: true);
        return ApplyQueue(loaded, index.Queue);
    }

    public WorkspaceConversationState Save(
        string workspaceFolder,
        WorkspaceConversationState state,
        CancellationToken ct = default,
        string reason = "unspecified") {
        var normalizedWorkspace = NormalizeWorkspaceFolder(workspaceFolder);
        var mutexSw = Stopwatch.StartNew();
        using var mutex = AcquireMutex(normalizedWorkspace);
        mutexSw.Stop();
        SquadDashTrace.Write(TraceCategory.Shutdown, $"ConversationStore.Save: mutex acquired in {mutexSw.ElapsedMilliseconds}ms turns={state.Turns.Count}.");

        // Yield point 1: after acquiring the mutex but before any file I/O.
        // Lets EmergencySave interrupt an in-flight background save cleanly.
        ct.ThrowIfCancellationRequested();

        var index = EnsureWorkstreamIndex(normalizedWorkspace);
        return SaveWorkstreamCore(
            normalizedWorkspace,
            index,
            state.WorkstreamStableId ?? index.DefaultWorkstreamId,
            state,
            ct,
            reason);
    }

    private WorkspaceConversationState SaveWorkstreamCore(
        string normalizedWorkspace, WorkstreamIndexState index, string workstreamId,
        WorkspaceConversationState state, CancellationToken ct, string reason = "unspecified") {
        ValidateWorkstreamId(workstreamId);
        if (state.SchemaVersion != 0)
            ValidateSchema(state.SchemaVersion);
        if (index.Tombstones.Any(entry => entry.StableId == workstreamId))
            throw new InvalidOperationException($"Workstream '{workstreamId}' was deleted.");
        var descriptor = index.Workstreams.FirstOrDefault(stream => stream.StableId == workstreamId);
        var normalized = NormalizeState(state) with {
            SchemaVersion = CurrentWorkstreamSchemaVersion,
            WorkstreamStableId = workstreamId,
            // Names are catalog metadata: a delayed conversation save must not undo a rename.
            WorkstreamDisplayName = descriptor?.DisplayName ??
                (string.IsNullOrWhiteSpace(state.WorkstreamDisplayName)
                    ? DefaultWorkstreamName : state.WorkstreamDisplayName.Trim())
        };
        if (TryAppendLiveAmendment(
                normalizedWorkspace,
                index,
                descriptor,
                workstreamId,
                normalized,
                reason,
                ct,
                out var amended))
            return amended;
        var existing = descriptor is null ? WorkspaceConversationState.Empty
            : LoadCore(normalizedWorkspace, workstreamId) with { WorkstreamDisplayName = descriptor.DisplayName };
        var normalizedSessionIdentity = NormalizeSingleLine(normalized.SessionId);
        normalized = normalized with {
            SessionId = normalizedSessionIdentity,
            ContextBoundaryId = normalized.ContextBoundaryId ?? existing.ContextBoundaryId ?? Guid.NewGuid().ToString("D"),
            ContextBoundaryOriginAt = normalized.ContextBoundaryOriginAt ?? existing.ContextBoundaryOriginAt ?? DateTimeOffset.UtcNow,
            CoordinatorSessionIdentity = normalized.CoordinatorSessionIdentity ?? normalizedSessionIdentity,
            ProviderSessionIdentity = normalized.ProviderSessionIdentity ?? normalizedSessionIdentity,
            CompletedCoordinatorTurnCount = CompletedCoordinatorTurnCount(existing, normalized),
            CompletedCoordinatorTurnIds = MergeCompletedCoordinatorTurnIds(existing, normalized)
        };
        var queue = RecoverQueueTargets(ExtractQueue(normalized, workstreamId, state.WorkstreamStableId is null),
            index.Workstreams.Select(stream => stream.StableId).Append(workstreamId));
        normalized = ApplyQueue(normalized, WorkspaceQueueState.Empty);

        // Yield point 2: after reading the existing state but before writing.
        ct.ThrowIfCancellationRequested();

        if (WouldOverwriteNonEmptyState(existing, normalized)) {
            CreateBackup(normalizedWorkspace, workstreamId, existing);
            CreateRescueBackup(normalizedWorkspace, workstreamId, existing, "empty-overwrite");
            SaveCore(normalizedWorkspace, workstreamId, existing);
            return ApplyQueue(existing, index.Queue);
        }

        if (WouldDropDurableTranscriptContent(existing, normalized)) {
            var existingDurable = CountDurableTranscriptTurns(existing);
            var incomingDurable = CountDurableTranscriptTurns(normalized);
            SquadDashTrace.Write(
                "Persistence",
                $"ConversationStore.Save: blocked destructive transcript overwrite existingDurableTurns={existingDurable} incomingDurableTurns={incomingDurable} " +
                $"existingTurns={existing.Turns.Count} incomingTurns={normalized.Turns.Count} existingThreads={existing.GetThreads().Count} incomingThreads={normalized.GetThreads().Count}");
            CreateBackup(normalizedWorkspace, workstreamId, existing);
            CreateRescueBackup(normalizedWorkspace, workstreamId, existing, "durable-drop");
            SaveCore(normalizedWorkspace, workstreamId, existing);
            return ApplyQueue(existing, index.Queue);
        }

        if (IsExplicitClear(existing) && !HasMeaningfulContent(normalized) && !IsExplicitClear(normalized)) {
            SquadDashTrace.Write(
                "Persistence",
                $"ConversationStore.Save: blocked plain-empty overwrite of explicit clear existingClearedAt={existing.ClearedAt}");
            return ApplyQueue(existing, index.Queue);
        }

        var isExplicitClear = HasClearedTranscriptMarker(normalized);
        if (isExplicitClear && normalized.ClearedAt != existing.ClearedAt)
            queue = queue with { Entries = queue.Entries.Where(entry => entry.TargetWorkstreamStableId != workstreamId).ToArray() };
        var writeSw = Stopwatch.StartNew();
        var phaseSw = Stopwatch.StartNew();
        var gc0Before = GC.CollectionCount(0);
        var gc1Before = GC.CollectionCount(1);
        var gc2Before = GC.CollectionCount(2);
        long transactionMs;
        long backupMs = 0;
        long clearPreparationMs = 0;
        long primaryMs;
        long indexMs;
        long cleanupMs;
        var result = ApplyQueue(normalized, queue);
        var transaction = new WorkstreamSaveTransaction(
            CurrentWorkstreamSchemaVersion, workstreamId, descriptor is null ? null : existing, index);
        var transactionPath = GetSaveTransactionPath(normalizedWorkspace);
        // The undo record is authoritative until its deletion commits ALL durable steps.
        // In particular, clear.json cannot supersede it and a locked rollback destination
        // cannot make the partially saved session visible on this or a subsequent process.
        JsonFileStorage.AtomicWritePreservingPrevious(transactionPath, transaction);
        transactionMs = phaseSw.ElapsedMilliseconds;
        try {
            SaveTransactionCheckpoint?.Invoke("prepared");
            if (!isExplicitClear && HasMeaningfulContent(existing)) {
                phaseSw.Restart();
                CreateBackup(normalizedWorkspace, workstreamId, existing);
                backupMs = phaseSw.ElapsedMilliseconds;
                SaveTransactionCheckpoint?.Invoke("backup-written");
            }
            phaseSw.Restart();
            if (isExplicitClear) {
                WriteClearCheckpoint(normalizedWorkspace, workstreamId, normalized);
                SaveTransactionCheckpoint?.Invoke("clear-checkpoint-written");
                SaveWorkstreamIndex(normalizedWorkspace, index with { Queue = queue });
                SaveTransactionCheckpoint?.Invoke("clear-index-written");
                PurgeConversationRecoveryFiles(normalizedWorkspace, workstreamId);
                SaveTransactionCheckpoint?.Invoke("recovery-purged");
                PurgeMigrationCopies(normalizedWorkspace, workstreamId);
                SaveTransactionCheckpoint?.Invoke("migration-purged");
            }
            clearPreparationMs = phaseSw.ElapsedMilliseconds;
            phaseSw.Restart();
            SaveCore(normalizedWorkspace, workstreamId, normalized);
            DeleteOwnedFile(GetConversationChangesPath(normalizedWorkspace, workstreamId));
            primaryMs = phaseSw.ElapsedMilliseconds;
            SaveTransactionCheckpoint?.Invoke("primary-written");
            phaseSw.Restart();
            TouchWorkstreamIndex(
                normalizedWorkspace,
                index with { Queue = queue },
                workstreamId,
                normalized.WorkstreamDisplayName ?? DefaultWorkstreamName,
                normalized);
            indexMs = phaseSw.ElapsedMilliseconds;
            SaveTransactionCheckpoint?.Invoke("index-written");
            phaseSw.Restart();
            if (isExplicitClear)
                PurgeConversationRecoveryFiles(normalizedWorkspace, workstreamId);
            DeleteOwnedFile(GetClearCheckpointPath(normalizedWorkspace, workstreamId));
            SaveTransactionCheckpoint?.Invoke("ready-to-commit");
            ct.ThrowIfCancellationRequested();
            cleanupMs = phaseSw.ElapsedMilliseconds;
            writeSw.Stop();
            SquadDashTrace.Write(TraceCategory.Shutdown, $"ConversationStore.Save: written in {writeSw.ElapsedMilliseconds}ms.");
            if (writeSw.ElapsedMilliseconds >= SlowConversationSaveTraceMilliseconds) {
                try {
                    var conversationPath = GetConversationPath(normalizedWorkspace, workstreamId);
                    var persistedBytes = File.Exists(conversationPath) ? new FileInfo(conversationPath).Length : -1;
                    SquadDashTrace.Write(
                        TraceCategory.Performance,
                        $"CONVERSATION_SAVE_SLOW totalMs={writeSw.ElapsedMilliseconds} transactionMs={transactionMs} " +
                        $"backupMs={backupMs} clearPreparationMs={clearPreparationMs} primaryMs={primaryMs} " +
                        $"indexMs={indexMs} cleanupMs={cleanupMs} bytes={persistedBytes} turns={normalized.Turns.Count} " +
                        $"threads={normalized.GetThreads().Count} gc0Delta={GC.CollectionCount(0) - gc0Before} " +
                        $"gc1Delta={GC.CollectionCount(1) - gc1Before} gc2Delta={GC.CollectionCount(2) - gc2Before} " +
                        $"managedThreadId={Environment.CurrentManagedThreadId} workstream={workstreamId}");
                }
                catch {
                    // Diagnostics must never make a completed transaction roll back.
                }
            }
            // No fallible work (including test callbacks) is permitted after this commit point.
            DeleteOwnedFile(transactionPath);
        }
        catch {
            try {
                RecoverSaveTransaction(normalizedWorkspace, transaction);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                SquadDashTrace.Write("Persistence",
                    $"ConversationStore.Save: undo recovery deferred; original state retained in '{transactionPath}': {ex.Message}");
            }
            throw;
        }
        return result;
    }

    public WorkspaceConversationState LoadWorkstream(
        string workspaceFolder,
        string stableWorkstreamId,
        bool markViewed = true) {
        var normalizedWorkspace = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalizedWorkspace);
        var index = EnsureWorkstreamIndex(normalizedWorkspace, allowPendingTransactionRead: true);
        EnsureWorkstreamExists(index, stableWorkstreamId);
        var loaded = LoadStateWithRecovery(normalizedWorkspace, stableWorkstreamId, repairPrimary: true) with {
            WorkstreamDisplayName = index.Workstreams.Single(stream => stream.StableId == stableWorkstreamId).DisplayName
        };
        if (!markViewed || File.Exists(GetSaveTransactionPath(normalizedWorkspace)))
            return ApplyQueue(loaded, index.Queue);
        loaded = loaded with { LastViewedAt = DateTimeOffset.UtcNow };
        TouchWorkstreamIndex(
            normalizedWorkspace,
            index,
            stableWorkstreamId,
            loaded.WorkstreamDisplayName ?? index.Workstreams
                .FirstOrDefault(stream => string.Equals(stream.StableId, stableWorkstreamId, StringComparison.OrdinalIgnoreCase))
                ?.DisplayName ?? DefaultWorkstreamName,
            loaded, viewed: true);
        return ApplyQueue(loaded, index.Queue);
    }

    public WorkspaceConversationState SaveWorkstream(
        string workspaceFolder,
        string stableWorkstreamId,
        WorkspaceConversationState state,
        CancellationToken ct = default) {
        var normalizedWorkspace = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalizedWorkspace);
        var index = EnsureWorkstreamIndex(normalizedWorkspace);
        ct.ThrowIfCancellationRequested();
        // Stream-only saves do not replace the workspace queue. Queue mutation has its own API.
        return SaveWorkstreamCore(normalizedWorkspace, index, stableWorkstreamId,
            ApplyQueue(state with { WorkstreamStableId = stableWorkstreamId }, index.Queue), ct);
    }

    public void DeleteWorkstream(
        string workspaceFolder,
        string stableWorkstreamId,
        bool requireIdle = false) {
        var normalizedWorkspace = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalizedWorkspace);
        var index = EnsureWorkstreamIndex(normalizedWorkspace);
        EnsureWorkstreamExists(index, stableWorkstreamId);
        if (requireIdle && (index.RunningWorkstreamIdentity == stableWorkstreamId ||
            index.Queue.Entries.Any(entry => entry.TargetWorkstreamStableId == stableWorkstreamId) ||
            index.Workstreams.Count <= 1))
            throw new InvalidOperationException("The workstream is running, queued, or the last remaining workstream.");
        // Validate before mutating, including future conversation schemas.
        LoadCore(normalizedWorkspace, stableWorkstreamId);

        var now = DateTimeOffset.UtcNow;
        var remaining = index.Workstreams.Where(stream => stream.StableId != stableWorkstreamId).ToArray();
        if (remaining.Length == 0) {
            var replacementId = Guid.NewGuid().ToString("D");
            SaveCore(normalizedWorkspace, replacementId, NewWorkstreamState(replacementId, WorkspaceConversationState.Empty, now));
            remaining = [new WorkstreamDescriptor(replacementId, DefaultWorkstreamName, now, now, now, null)];
        }
        var fallback = remaining.Where(stream => stream.LastViewedAt > DateTimeOffset.MinValue)
            .OrderByDescending(stream => stream.LastViewedAt).FirstOrDefault()?.StableId
            ?? remaining.FirstOrDefault(stream => stream.StableId == index.DefaultWorkstreamId)?.StableId
            ?? remaining[0].StableId;
        var updated = index with {
            Workstreams = remaining,
            DefaultWorkstreamId = index.DefaultWorkstreamId == stableWorkstreamId ? remaining[0].StableId : index.DefaultWorkstreamId,
            ActiveWorkstreamId = index.ActiveWorkstreamId == stableWorkstreamId ? fallback : index.ActiveWorkstreamId,
            RunningWorkstreamIdentity = index.RunningWorkstreamIdentity == stableWorkstreamId ? null : index.RunningWorkstreamIdentity,
            LastRunWorkstreamIdentity = index.LastRunWorkstreamIdentity == stableWorkstreamId ? fallback : index.LastRunWorkstreamIdentity,
            Queue = index.Queue with { Entries = index.Queue.Entries.Where(entry => entry.TargetWorkstreamStableId != stableWorkstreamId).ToArray() },
            DeletedWorkstreams = MergeTombstones(index.Tombstones, stableWorkstreamId, now)
        };
        SaveWorkstreamIndex(normalizedWorkspace, updated);

        var directory = GetWorkstreamDirectory(normalizedWorkspace, stableWorkstreamId);
        PurgeMigrationCopies(normalizedWorkspace, stableWorkstreamId);
        DeleteOwnedDirectory(directory);
    }

    internal string GetDefaultWorkstreamStableId(string workspaceFolder) {
        var normalizedWorkspace = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalizedWorkspace);
        return EnsureWorkstreamIndex(normalizedWorkspace, allowPendingTransactionRead: true).DefaultWorkstreamId;
    }

    private WorkspaceConversationState LoadCore(string normalizedWorkspace, string stableWorkstreamId) {
        return LoadStateWithRecovery(normalizedWorkspace, stableWorkstreamId, repairPrimary: false);
    }

    private sealed record ConversationRecoveryCandidate(
        string Path,
        WorkspaceConversationState State,
        int Score,
        DateTimeOffset? StateActivityAt,
        DateTime LastWriteUtc);

    private WorkstreamIndexState EnsureWorkstreamIndex(string normalizedWorkspace, bool allowPendingTransactionRead = false) {
        var transaction = ReadSaveTransaction(normalizedWorkspace);
        if (transaction is not null) {
            try {
                RecoverSaveTransaction(normalizedWorkspace, transaction);
            }
            catch (Exception ex) when (allowPendingTransactionRead && (ex is IOException or UnauthorizedAccessException)) {
                SquadDashTrace.Write("Persistence",
                    $"ConversationStore.Load: undo recovery blocked; reading durable original state: {ex.Message}");
                return transaction.Index;
            }
        }
        var path = GetWorkstreamIndexPath(normalizedWorkspace);
        var markerPath = GetMigrationMarkerPath(normalizedWorkspace);
        var marker = File.Exists(markerPath) ? ReadRequired<WorkstreamMigrationMarker>(markerPath) : null;
        if (marker is not null) {
            ValidateSchema(marker.TargetSchemaVersion);
            ValidateWorkstreamId(marker.DefaultWorkstreamId);
            if (marker.Stage is not ("in-progress" or "completed"))
                throw new InvalidDataException("Unknown workstream migration stage; originals retained.");
        }
        if (File.Exists(path)) {
            var existing = ReadWorkstreamIndex(path);
            if (marker is not null && marker.Stage != "completed") {
                // The index is the commit point. Never re-import legacy content after it was published.
                LoadStateWithRecovery(normalizedWorkspace, existing.DefaultWorkstreamId, repairPrimary: false);
                JsonFileStorage.AtomicWritePreservingPrevious(markerPath, marker with { Stage = "completed", CompletedAt = existing.MigrationCompletedAt });
                PurgeLegacyConversationFiles(normalizedWorkspace);
            }
            DeleteOwnedFile(GetStagedIndexPath(normalizedWorkspace));
            return CompletePendingRemovals(normalizedWorkspace, existing);
        }
        if (marker?.Stage == "completed" ||
            (marker is null && Directory.Exists(GetWorkstreamsRootDirectory(normalizedWorkspace)) &&
             Directory.EnumerateDirectories(GetWorkstreamsRootDirectory(normalizedWorkspace)).Any(directory => Guid.TryParse(Path.GetFileName(directory), out _))))
            throw new InvalidDataException("Committed workstream index is missing. Legacy fallback is disabled to prevent resurrection.");
        return MigrateLegacyConversation(normalizedWorkspace, marker);
    }

    private static WorkstreamIndexState ReadWorkstreamIndex(string path) {
        return ValidateWorkstreamIndex(ReadRequired<WorkstreamIndexState>(path));
    }

    private static WorkstreamIndexState ValidateWorkstreamIndex(WorkstreamIndexState index) {
        ValidateSchema(index.SchemaVersion);
        if (index.Workstreams is not { Count: > 0 } || index.Queue is null || index.MigrationCompletedAt == default)
            throw new InvalidDataException("Workstream index is incomplete; originals have been retained.");
        foreach (var descriptor in index.Workstreams)
            ValidateWorkstreamId(descriptor.StableId);
        if (index.Workstreams.Select(stream => stream.StableId).Distinct().Count() != index.Workstreams.Count)
            throw new InvalidDataException("Workstream index contains duplicate identities.");
        EnsureWorkstreamExists(index, index.DefaultWorkstreamId);
        foreach (var tombstone in index.Tombstones)
            ValidateWorkstreamId(tombstone.StableId);
        if (index.Workstreams.Any(stream => index.Tombstones.Any(deleted => deleted.StableId == stream.StableId)))
            throw new InvalidDataException("Workstream index contains a deleted live identity.");
        return index with { Queue = RecoverQueueTargets(index.Queue, index.Workstreams.Select(stream => stream.StableId)) };
    }

    private WorkstreamIndexState MigrateLegacyConversation(string normalizedWorkspace, WorkstreamMigrationMarker? previous) {
        // Refuse future representations before writing even a migration marker or backup.
        var legacyPath = GetLegacyConversationPath(normalizedWorkspace);
        foreach (var candidate in EnumerateConversationFiles(legacyPath))
            TryLoadState(candidate, out _);
        var workstreamsRoot = GetWorkstreamsRootDirectory(normalizedWorkspace);
        Directory.CreateDirectory(workstreamsRoot);
        var markerPath = GetMigrationMarkerPath(normalizedWorkspace);
        var defaultWorkstreamId = previous?.DefaultWorkstreamId ?? BuildDeterministicWorkstreamId(normalizedWorkspace, "default");
        ValidateWorkstreamId(defaultWorkstreamId);
        var now = previous?.StartedAt ?? DateTimeOffset.UtcNow;

        var marker = new WorkstreamMigrationMarker(
            CurrentWorkstreamSchemaVersion,
            "in-progress",
            defaultWorkstreamId,
            now,
            null);
        BackupLegacyConversationFiles(normalizedWorkspace);
        JsonFileStorage.AtomicWritePreservingPrevious(markerPath, marker);
        MigrationCheckpoint?.Invoke("backed-up");
        var legacy = LoadLegacyStateWithRecovery(normalizedWorkspace);
        var queue = RecoverQueueTargets(ExtractQueue(legacy, defaultWorkstreamId, migrateLegacy: true), [defaultWorkstreamId]);
        var migratedState = NewWorkstreamState(defaultWorkstreamId, ApplyQueue(legacy, WorkspaceQueueState.Empty), now);

        var index = new WorkstreamIndexState(
            CurrentWorkstreamSchemaVersion,
            defaultWorkstreamId,
            [
                new WorkstreamDescriptor(
                    defaultWorkstreamId,
                    DefaultWorkstreamName,
                    now,
                    now,
                    now,
                    null)
            ],
            now,
            defaultWorkstreamId,
            null,
            defaultWorkstreamId,
            Array.Empty<WorkstreamDeletionTombstone>()) { Queue = queue };
        SaveCore(normalizedWorkspace, defaultWorkstreamId, migratedState);
        var stagedIndexPath = GetStagedIndexPath(normalizedWorkspace);
        JsonFileStorage.AtomicWritePreservingPrevious(stagedIndexPath, index);
        MigrationCheckpoint?.Invoke("staged");
        var loadedForValidation = LoadStateWithRecovery(normalizedWorkspace, defaultWorkstreamId, repairPrimary: false);
        var reloadedIndex = ReadWorkstreamIndex(stagedIndexPath);
        if (!StatesEquivalent(migratedState, loadedForValidation) ||
            JsonSerializer.Serialize(index) != JsonSerializer.Serialize(reloadedIndex)) {
            SquadDashTrace.Write("Persistence", "Workstream migration validation failed; original conversation and backup retained.");
            throw new InvalidDataException("Workstream migration validation failed. Legacy conversation files were preserved.");
        }
        MigrationCheckpoint?.Invoke("validated");
        SaveWorkstreamIndex(normalizedWorkspace, reloadedIndex);
        MigrationCheckpoint?.Invoke("published");

        JsonFileStorage.AtomicWritePreservingPrevious(markerPath, marker with {
            Stage = "completed",
            CompletedAt = DateTimeOffset.UtcNow
        });

        PurgeLegacyConversationFiles(normalizedWorkspace);
        DeleteOwnedFile(stagedIndexPath);
        return index;
    }

    private WorkspaceConversationState NewWorkstreamState(string id, WorkspaceConversationState state, DateTimeOffset origin) =>
        NormalizeState(state) with {
            SchemaVersion = CurrentWorkstreamSchemaVersion,
            WorkstreamStableId = id,
            WorkstreamDisplayName = DefaultWorkstreamName,
            CoordinatorSessionIdentity = state.CoordinatorSessionIdentity ?? state.SessionId,
            ProviderSessionIdentity = state.ProviderSessionIdentity ?? state.SessionId,
            ContextBoundaryId = state.ContextBoundaryId ?? BuildDeterministicWorkstreamId(id, "context"),
            ContextBoundaryOriginAt = state.ContextBoundaryOriginAt ?? state.Turns.FirstOrDefault(turn => !turn.IsSessionBoundary)?.StartedAt ?? state.SessionUpdatedAt ?? origin,
            CompletedCoordinatorTurnCount = state.CompletedCoordinatorTurnCount ?? CountCompletedCoordinatorTurns(state)
        };

    private static int CountCompletedCoordinatorTurns(WorkspaceConversationState state) =>
        state.Turns.Count(turn => !turn.IsSessionBoundary && !turn.IsTourInjected &&
            (turn.CountsTowardsContextPressure ?? !turn.IsSystemInjected) &&
            turn.CompletedAt is not null &&
            (!string.IsNullOrWhiteSpace(turn.Prompt) || !string.IsNullOrWhiteSpace(turn.ResponseText)) &&
            (state.ContextBoundaryOriginAt is null || turn.StartedAt >= state.ContextBoundaryOriginAt));

    private static int CompletedCoordinatorTurnCount(WorkspaceConversationState existing, WorkspaceConversationState incoming) {
        if (HasClearedTranscriptMarker(incoming) && incoming.CompletedCoordinatorTurnIds is not { Count: > 0 })
            return 0;
        if (incoming.ContextBoundaryId is not null && incoming.ContextBoundaryId != existing.ContextBoundaryId)
            return incoming.CompletedCoordinatorTurnCount ?? CountCompletedCoordinatorTurns(incoming);
        var newlyCompleted = incoming.CompletedCoordinatorTurnIds is { } completionIds
            ? completionIds.Except(existing.CompletedCoordinatorTurnIds ?? []).Count()
            : Math.Max(0, CountCompletedCoordinatorTurns(incoming) - CountCompletedCoordinatorTurns(existing));
        return Math.Max(incoming.CompletedCoordinatorTurnCount ?? 0, (existing.CompletedCoordinatorTurnCount ?? 0) + newlyCompleted);
    }

    private static IReadOnlyList<Guid>? MergeCompletedCoordinatorTurnIds(
        WorkspaceConversationState existing, WorkspaceConversationState incoming) {
        if (HasClearedTranscriptMarker(incoming) && incoming.CompletedCoordinatorTurnIds is not { Count: > 0 })
            return null;
        if (incoming.ContextBoundaryId is not null && incoming.ContextBoundaryId != existing.ContextBoundaryId)
            return incoming.CompletedCoordinatorTurnIds;
        if (incoming.CompletedCoordinatorTurnIds is null && existing.CompletedCoordinatorTurnIds is null)
            return null;
        return (existing.CompletedCoordinatorTurnIds ?? []).Union(incoming.CompletedCoordinatorTurnIds ?? []).ToArray();
    }

    private void TouchWorkstreamIndex(
        string normalizedWorkspace,
        WorkstreamIndexState index,
        string stableWorkstreamId,
        string displayName,
        WorkspaceConversationState? state = null,
        bool viewed = false) {
        var now = DateTimeOffset.UtcNow;
        var entries = index.Workstreams.ToList();
        var existing = entries.FindIndex(stream =>
            string.Equals(stream.StableId, stableWorkstreamId, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) {
            entries[existing] = entries[existing] with {
                DisplayName = displayName,
                LastViewedAt = viewed ? state?.LastViewedAt ?? now : entries[existing].LastViewedAt,
                UpdatedAt = now,
                LastKnownCoordinatorSessionId = NormalizeSingleLine(state?.CoordinatorSessionIdentity)
            };
        } else {
            entries.Add(new WorkstreamDescriptor(
                stableWorkstreamId,
                string.IsNullOrWhiteSpace(displayName) ? DefaultWorkstreamName : displayName,
                now,
                now,
                state?.LastViewedAt ?? DateTimeOffset.MinValue,
                NormalizeSingleLine(state?.CoordinatorSessionIdentity)));
        }

        SaveWorkstreamIndex(normalizedWorkspace, index with {
            Workstreams = entries,
            ActiveWorkstreamId = viewed ? stableWorkstreamId : index.ActiveWorkstreamId
        });
    }

    private static IReadOnlyList<WorkstreamDeletionTombstone> MergeTombstones(
        IReadOnlyList<WorkstreamDeletionTombstone>? existing,
        string stableWorkstreamId,
        DateTimeOffset deletedAt) {
        var tombstones = (existing ?? Array.Empty<WorkstreamDeletionTombstone>())
            .Where(entry => !string.Equals(entry.StableId, stableWorkstreamId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        tombstones.Add(new WorkstreamDeletionTombstone(stableWorkstreamId, deletedAt.ToUniversalTime()));
        return tombstones;
    }

    private static void EnsureWorkstreamExists(WorkstreamIndexState index, string stableWorkstreamId) {
        ValidateWorkstreamId(stableWorkstreamId);
        if (index.Tombstones.Any(entry => string.Equals(entry.StableId, stableWorkstreamId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Workstream '{stableWorkstreamId}' was deleted.");
        if (!index.Workstreams.Any(stream => string.Equals(stream.StableId, stableWorkstreamId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Unknown workstream '{stableWorkstreamId}'.");
    }

    private void SaveWorkstreamIndex(string normalizedWorkspace, WorkstreamIndexState index) {
        var path = GetWorkstreamIndexPath(normalizedWorkspace);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFileStorage.AtomicWritePreservingPrevious(path, index);
    }

    private static string BuildDeterministicWorkstreamId(string normalizedWorkspace, string seed) {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{normalizedWorkspace}|{seed}"));
        return new Guid(bytes.Take(16).ToArray()).ToString("D");
    }

    private static T ReadRequired<T>(string path) {
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException($"Null persisted state: {path}");
        }
        catch (JsonException ex) {
            throw new InvalidDataException($"Unreadable persisted state: {path}", ex);
        }
    }

    private static void ValidateSchema(int version) {
        if (version > CurrentWorkstreamSchemaVersion)
            throw new InvalidDataException($"Workstream schema v{version} is newer than supported v{CurrentWorkstreamSchemaVersion}.");
        if (version != CurrentWorkstreamSchemaVersion)
            throw new InvalidDataException($"Unsupported workstream schema v{version}.");
    }

    private static void ValidateWorkstreamId(string id) {
        if (!Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty || guid.ToString("D") != id)
            throw new ArgumentException("Workstream identity must be a canonical non-empty GUID.", nameof(id));
    }

    private static bool StatesEquivalent(WorkspaceConversationState left, WorkspaceConversationState right) {
        return string.Equals(
            JsonSerializer.Serialize(left),
            JsonSerializer.Serialize(right),
            StringComparison.Ordinal);
    }

    private void BackupLegacyConversationFiles(string normalizedWorkspace) {
        var legacy = GetLegacyConversationPath(normalizedWorkspace);
        var backupRoot = Path.Combine(GetWorkspaceStateDirectoryCore(normalizedWorkspace), "workstreams", "migration-backups");
        Directory.CreateDirectory(backupRoot);
        foreach (var path in EnumerateConversationFiles(legacy)) {
            var backup = Path.Combine(backupRoot, Path.GetFileName(path));
            if (!File.Exists(backup))
                File.Copy(path, backup, overwrite: false);
        }
    }

    private WorkspaceConversationState LoadLegacyStateWithRecovery(string normalizedWorkspace) {
        var legacyPrimary = GetLegacyConversationPath(normalizedWorkspace);
        var backupPrimary = Path.Combine(GetWorkstreamsRootDirectory(normalizedWorkspace), "migration-backups", "conversation.json");
        var hadFiles = false;
        foreach (var path in new[] { legacyPrimary, backupPrimary }) {
            hadFiles |= EnumerateRecoveryCandidatePaths(path).Prepend(path).Any(File.Exists);
            var hasPrimary = TryLoadState(path, out var primary);
            var normalized = hasPrimary && primary is not null ? NormalizeState(primary) : null;
            if (TryFindRecoveryCandidate(path, normalized, out var recovered) && recovered is not null) {
                SquadDashTrace.Write("Persistence", $"Workstream migration recovered legacy state from {recovered.Path}.");
                return recovered.State;
            }
            if (normalized is not null)
                return normalized;
        }
        if (hadFiles)
            throw new InvalidDataException("Legacy conversation is unreadable and unrecoverable. Originals and migration backups retained.");
        return WorkspaceConversationState.Empty;
    }

    private void PurgeLegacyConversationFiles(string normalizedWorkspace) {
        var legacyPrimary = GetLegacyConversationPath(normalizedWorkspace);
        var paths = EnumerateConversationFiles(legacyPrimary).ToArray();
        foreach (var path in paths) {
            if (File.Exists(path))
                DeleteOwnedFile(path);
        }
    }

    public string GetSessionConfigDirectory(string workspaceFolder) {
        var normalizedWorkspace = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalizedWorkspace);
        var index = EnsureWorkstreamIndex(normalizedWorkspace, allowPendingTransactionRead: true);
        return GetSessionConfigDirectoryCore(normalizedWorkspace, index.DefaultWorkstreamId);
    }

    public string GetSessionConfigDirectory(string workspaceFolder, string stableWorkstreamId) {
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalized);
        var index = EnsureWorkstreamIndex(normalized, allowPendingTransactionRead: true);
        EnsureWorkstreamExists(index, stableWorkstreamId);
        return GetSessionConfigDirectoryCore(normalized, stableWorkstreamId);
    }

    private string GetSessionConfigDirectoryCore(string normalized, string stableWorkstreamId) {
        // Only the migrated Default shares the old provider session location.
        var directory = stableWorkstreamId == BuildDeterministicWorkstreamId(normalized, "default")
            ? Path.Combine(GetWorkspaceStateDirectoryCore(normalized), "sdk-config")
            : Path.Combine(GetWorkstreamDirectory(normalized, stableWorkstreamId), "sdk-config");
        Directory.CreateDirectory(directory);
        return directory;
    }

    public WorkstreamIndexState LoadWorkstreams(string workspaceFolder) {
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalized);
        return EnsureWorkstreamIndex(normalized, allowPendingTransactionRead: true);
    }

    public WorkstreamDescriptor CreateWorkstream(string workspaceFolder, string name) {
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalized);
        var index = EnsureWorkstreamIndex(normalized);
        name = ValidateWorkstreamName(index, name);
        var id = Guid.NewGuid().ToString("D");
        var state = SaveWorkstreamCore(normalized, index, id,
            ApplyQueue(WorkspaceConversationState.Empty with { WorkstreamStableId = id, WorkstreamDisplayName = name }, index.Queue),
            CancellationToken.None);
        return EnsureWorkstreamIndex(normalized).Workstreams.Single(stream => stream.StableId == state.WorkstreamStableId);
    }

    public void RenameWorkstream(string workspaceFolder, string stableWorkstreamId, string name) {
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalized);
        var index = EnsureWorkstreamIndex(normalized);
        EnsureWorkstreamExists(index, stableWorkstreamId);
        name = ValidateWorkstreamName(index, name, stableWorkstreamId);
        // Publish in one catalog write; readers project this authoritative name over older snapshots.
        SaveWorkstreamIndex(normalized, index with {
            Workstreams = index.Workstreams.Select(stream => stream.StableId == stableWorkstreamId
                ? stream with { DisplayName = name, UpdatedAt = DateTimeOffset.UtcNow } : stream).ToArray()
        });
    }

    private static string ValidateWorkstreamName(WorkstreamIndexState index, string name, string? exceptId = null) {
        ArgumentNullException.ThrowIfNull(name);
        name = name.Trim();
        if (name.Length == 0)
            throw new ArgumentException("Enter a workstream name.", nameof(name));
        if (index.Workstreams.Any(stream => stream.StableId != exceptId &&
            string.Equals(stream.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"A workstream named \"{name}\" already exists.", nameof(name));
        return name;
    }

    public void SetViewedWorkstream(string workspaceFolder, string stableWorkstreamId) {
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalized);
        var index = EnsureWorkstreamIndex(normalized);
        EnsureWorkstreamExists(index, stableWorkstreamId);
        var now = DateTimeOffset.UtcNow;
        SaveWorkstreamIndex(normalized, index with {
            ActiveWorkstreamId = stableWorkstreamId,
            Workstreams = index.Workstreams.Select(stream => stream.StableId == stableWorkstreamId
                ? stream with { LastViewedAt = now } : stream).ToArray()
        });
    }

    internal void ClearViewedRecencyForReview(string workspaceFolder) {
        if (!WorkstreamReviewSession.IsActive)
            throw new InvalidOperationException("Clearing viewed recency requires an isolated review profile.");
        WorkstreamReviewSession.ThrowIfWorkspaceForbidden(workspaceFolder);
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalized);
        var index = EnsureWorkstreamIndex(normalized);
        if (index.RunningWorkstreamIdentity is not null)
            throw new InvalidOperationException("Complete review activity before clearing recency.");
        SaveWorkstreamIndex(normalized, index with {
            Workstreams = index.Workstreams.Select(stream => stream with { LastViewedAt = DateTimeOffset.MinValue }).ToArray()
        });
    }

    public void SaveWorkspaceQueue(string workspaceFolder, WorkspaceQueueState queue) {
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalized);
        var index = EnsureWorkstreamIndex(normalized);
        queue = RecoverQueueTargets(queue, index.Workstreams.Select(stream => stream.StableId));
        SaveWorkstreamIndex(normalized, index with { Queue = queue });
    }

    public void SetRunIdentities(string workspaceFolder, string? runningWorkstreamId, string? lastRunWorkstreamId) {
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalized);
        var index = EnsureWorkstreamIndex(normalized);
        if (runningWorkstreamId is not null)
            EnsureWorkstreamExists(index, runningWorkstreamId);
        if (lastRunWorkstreamId is not null)
            EnsureWorkstreamExists(index, lastRunWorkstreamId);
        SaveWorkstreamIndex(normalized, index with {
            RunningWorkstreamIdentity = runningWorkstreamId,
            LastRunWorkstreamIdentity = lastRunWorkstreamId
        });
    }

    public WorkspaceConversationState ClearWorkstream(
        string workspaceFolder,
        string stableWorkstreamId,
        string? sessionId = null,
        string? contextBoundaryId = null,
        DateTimeOffset? contextBoundaryOriginAt = null) {
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        using var mutex = AcquireMutex(normalized);
        var index = EnsureWorkstreamIndex(normalized);
        EnsureWorkstreamExists(index, stableWorkstreamId);
        var old = LoadCore(normalized, stableWorkstreamId);
        var normalizedSessionId = NormalizeSingleLine(sessionId);
        var now = DateTimeOffset.UtcNow;
        var queue = index.Queue with { Entries = index.Queue.Entries.Where(entry => entry.TargetWorkstreamStableId != stableWorkstreamId).ToArray() };
        var cleared = WorkspaceConversationState.Empty with {
            WorkstreamDisplayName = old.WorkstreamDisplayName,
            ClearedAt = now,
            SessionId = normalizedSessionId,
            SessionUpdatedAt = normalizedSessionId is null ? null : now,
            ContextBoundaryId = NormalizeSingleLine(contextBoundaryId) ?? old.ContextBoundaryId ?? Guid.NewGuid().ToString("D"),
            ContextBoundaryOriginAt = contextBoundaryOriginAt?.ToUniversalTime() ?? old.ContextBoundaryOriginAt ?? now,
            CoordinatorSessionIdentity = normalizedSessionId,
            ProviderSessionIdentity = normalizedSessionId,
            CompletedCoordinatorTurnCount = 0,
            RecentSessionIds = normalizedSessionId is null
                ? old.GetRecentSessionIds()
                : old.GetRecentSessionIds().Prepend(normalizedSessionId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
        return SaveWorkstreamCore(normalized, index, stableWorkstreamId, ApplyQueue(cleared, queue), default);
    }

    private static WorkspaceQueueState ExtractQueue(WorkspaceConversationState state, string defaultId, bool migrateLegacy = false) =>
        new((state.QueuedPromptEntries ?? state.QueuedPrompts?.Select(text => new QueuedPromptEntry(text, false)).ToArray() ?? [])
            .Select(entry => entry with { TargetWorkstreamStableId = entry.TargetWorkstreamStableId ?? (migrateLegacy ? defaultId : null) }).ToArray(),
            state.QueueRightmostHeld, state.QueueRecoveryHold, state.QueueLastChangedAt, state.QueueActiveTabIndex,
            state.QueueStopPauseAwaitingResponse,
            state.QueueDayCounter, state.QueueCounterDate);

    private static WorkspaceConversationState ApplyQueue(WorkspaceConversationState state, WorkspaceQueueState queue) =>
        state with {
            QueuedPrompts = null,
            QueuedPromptEntries = queue.Entries.Count == 0 ? null : queue.Entries,
            QueueRightmostHeld = queue.RightmostHeld,
            QueueRecoveryHold = queue.RecoveryHold,
            QueueStopPauseAwaitingResponse = queue.StopPauseAwaitingResponse,
            QueueLastChangedAt = queue.LastChangedAt,
            QueueActiveTabIndex = queue.ActiveTabIndex,
            QueueDayCounter = queue.DayCounter,
            QueueCounterDate = queue.CounterDate
        };

    private static WorkspaceQueueState RecoverQueueTargets(WorkspaceQueueState queue, IEnumerable<string> workstreams) {
        ArgumentNullException.ThrowIfNull(queue);
        var ids = workstreams.ToHashSet(StringComparer.Ordinal);
        if (queue.Entries is null || queue.Entries.Any(entry => entry is null))
            throw new InvalidDataException("Workspace queue contains an invalid entry.");
        return queue with {
            Entries = queue.Entries.Select(entry =>
                entry.TargetWorkstreamStableId is null || !ids.Contains(entry.TargetWorkstreamStableId)
                    ? entry with { DispatchError = "The workstream target is missing. Restore or explicitly retarget this prompt." }
                    : entry).ToArray()
        };
    }

    private string GetClearCheckpointPath(string workspace, string id) =>
        Path.Combine(GetWorkstreamDirectory(workspace, id), "clear.json");

    private sealed record WorkstreamSaveTransaction(
        int SchemaVersion,
        string WorkstreamId,
        WorkspaceConversationState? Original,
        WorkstreamIndexState Index);

    private string GetSaveTransactionPath(string workspace) =>
        Path.Combine(GetWorkstreamsRootDirectory(workspace), "save-transaction.json");

    private WorkstreamSaveTransaction? ReadSaveTransaction(string workspace) {
        var path = GetSaveTransactionPath(workspace);
        if (!File.Exists(path))
            return null;
        var transaction = ReadRequired<WorkstreamSaveTransaction>(path);
        ValidateSchema(transaction.SchemaVersion);
        ValidateWorkstreamId(transaction.WorkstreamId);
        if (transaction.Index is null)
            throw new InvalidDataException("Save transaction has no original index.");
        ValidateWorkstreamIndex(transaction.Index);
        var wasExisting = transaction.Index.Workstreams.Any(stream => stream.StableId == transaction.WorkstreamId);
        if (wasExisting != (transaction.Original is not null))
            throw new InvalidDataException("Save transaction does not match its original index.");
        if (transaction.Original is { } original) {
            if (original.SchemaVersion != 0)
                ValidateSchema(original.SchemaVersion);
            if ((original.SchemaVersion != 0 && original.WorkstreamStableId != transaction.WorkstreamId) ||
                original.Turns is null || original.PromptHistory is null)
                throw new InvalidDataException("Invalid original conversation in save transaction.");
        }
        return transaction;
    }

    private void RecoverSaveTransaction(string workspace, WorkstreamSaveTransaction transaction) {
        SaveTransactionCheckpoint?.Invoke("rollback-started");
        if (transaction.Original is { } original)
            SaveCore(workspace, transaction.WorkstreamId, original);
        else
            DeleteOwnedFile(GetConversationPath(workspace, transaction.WorkstreamId));
        SaveTransactionCheckpoint?.Invoke("rollback-primary-restored");
        SaveWorkstreamIndex(workspace, transaction.Index);
        SaveTransactionCheckpoint?.Invoke("rollback-index-restored");
        DeleteOwnedFile(GetClearCheckpointPath(workspace, transaction.WorkstreamId));
        // A later missing/corrupt primary can revive candidates that are not preferred now.
        // Scan every snapshot, without ranking, age or count limits, before releasing the undo.
        var primaryPath = GetConversationPath(workspace, transaction.WorkstreamId);
        var restored = transaction.Original is null ? null
            : NormalizeState(ApplyQueue(transaction.Original, WorkspaceQueueState.Empty));
        foreach (var path in EnumerateConversationFiles(primaryPath)
                     .Where(path => !string.Equals(path, primaryPath, StringComparison.OrdinalIgnoreCase)).ToArray()) {
            if (restored is null || !TryLoadState(path, out var candidate) ||
                !StatesEquivalent(restored, NormalizeState(ApplyQueue(candidate!, WorkspaceQueueState.Empty))))
                DeleteOwnedFile(path);
        }
        // Clear may already have purged every backup. Keep an exact original recovery source;
        // queue metadata is restored separately by the index. Locked scans/deletes retain undo.
        if (transaction.Original is not null && !File.Exists(primaryPath + ".bak"))
            JsonFileStorage.AtomicWritePreservingPrevious(primaryPath + ".bak", transaction.Original);
        SaveTransactionCheckpoint?.Invoke("rollback-recovery-restored");
        SaveTransactionCheckpoint?.Invoke("rollback-ready");
        // Idempotent replay retains the journal through every interrupted restoration.
        DeleteOwnedFile(GetSaveTransactionPath(workspace));
    }

    private void WriteClearCheckpoint(string workspace, string id, WorkspaceConversationState state) {
        var path = GetClearCheckpointPath(workspace, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFileStorage.AtomicWritePreservingPrevious(path, state);
    }

    private WorkstreamIndexState CompletePendingRemovals(string workspace, WorkstreamIndexState index) {
        foreach (var descriptor in index.Workstreams) {
            var path = GetClearCheckpointPath(workspace, descriptor.StableId);
            if (!File.Exists(path))
                continue;
            ValidateClearCheckpoint(ReadRequired<WorkspaceConversationState>(path), descriptor.StableId);
            var primary = GetConversationPath(workspace, descriptor.StableId);
            if (File.Exists(primary))
                TryLoadState(primary, out _);
            index = index with {
                Queue = index.Queue with { Entries = index.Queue.Entries.Where(entry => entry.TargetWorkstreamStableId != descriptor.StableId).ToArray() }
            };
            SaveWorkstreamIndex(workspace, index);
            LoadStateWithRecovery(workspace, descriptor.StableId, repairPrimary: true);
        }
        foreach (var deleted in index.Tombstones) {
            PurgeMigrationCopies(workspace, deleted.StableId);
            var directory = GetWorkstreamDirectory(workspace, deleted.StableId);
            DeleteOwnedDirectory(directory);
        }
        return index;
    }

    private static void ValidateClearCheckpoint(WorkspaceConversationState state, string id) {
        ValidateSchema(state.SchemaVersion);
        if (state.WorkstreamStableId != id || state.Turns is null || state.PromptHistory is null || !HasClearedTranscriptMarker(state))
            throw new InvalidDataException("Invalid workstream clear checkpoint; existing content retained.");
    }

    private void PurgeMigrationCopies(string workspace, string id) {
        if (id != BuildDeterministicWorkstreamId(workspace, "default"))
            return;
        PurgeLegacyConversationFiles(workspace);
        var backup = Path.Combine(GetWorkstreamsRootDirectory(workspace), "migration-backups");
        DeleteOwnedDirectory(backup);
    }

    private static void DeleteOwnedDirectory(string path) {
        path = FileSystemPaths.Normalize(path);
        if (!Directory.Exists(path))
            return;
        // Keep literal names while walking: an unprefixed child named "state." would resolve to "state".
        DeleteOwnedTree(FileSystemPaths.ToExtendedPath(path));
    }

    private static void DeleteOwnedFile(string path) {
        path = FileSystemPaths.Normalize(path);
        if (File.Exists(path))
            ClearOwnedReadOnlyAttribute(path, File.GetAttributes(path));
        File.Delete(path);
    }

    private static void DeleteOwnedTree(string path) {
        var attributes = File.GetAttributes(path);
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        if (isDirectory && (attributes & FileAttributes.ReparsePoint) == 0) {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                DeleteOwnedTree(entry);
        }
        ClearOwnedReadOnlyAttribute(path, attributes);
        // Non-recursive removal unlinks junctions without touching their targets.
        if (isDirectory)
            Directory.Delete(path);
        else
            File.Delete(path);
    }

    private static void ClearOwnedReadOnlyAttribute(string path, FileAttributes attributes) {
        if ((attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }

    private sealed record ConversationAmendment(
        int Version,
        DateTimeOffset RecordedAt,
        WorkspaceConversationState Metadata,
        IReadOnlyList<TranscriptTurnRecord> CoordinatorTurns,
        IReadOnlyList<TranscriptThreadRecord> Threads);

    private bool TryAppendLiveAmendment(
        string normalizedWorkspace,
        WorkstreamIndexState index,
        WorkstreamDescriptor? descriptor,
        string workstreamId,
        WorkspaceConversationState normalized,
        string reason,
        CancellationToken ct,
        out WorkspaceConversationState result) {
        result = normalized;
        if (descriptor is null ||
            !File.Exists(GetConversationPath(normalizedWorkspace, workstreamId)) ||
            !TryGetLiveAmendmentTargets(
                reason,
                out var coordinatorTurnIds,
                out var coordinatorTurnStarts,
                out var threadIds))
            return false;

        ct.ThrowIfCancellationRequested();
        var queue = RecoverQueueTargets(
            ExtractQueue(normalized, workstreamId, migrateLegacy: false),
            index.Workstreams.Select(stream => stream.StableId));
        var persisted = ApplyQueue(normalized, WorkspaceQueueState.Empty);
        var coordinatorTurns = persisted.Turns
            .Where(turn =>
                turn.MaterializationId is { } materializationId && coordinatorTurnIds.Contains(materializationId) ||
                turn.MaterializationId is null && coordinatorTurnStarts.Contains(turn.StartedAt.UtcTicks))
            .ToArray();
        var threads = persisted.GetThreads()
            .Where(thread => threadIds.Contains(thread.ThreadId))
            .ToArray();
        var amendment = new ConversationAmendment(
            Version: 1,
            RecordedAt: DateTimeOffset.UtcNow,
            Metadata: persisted with {
                Turns = Array.Empty<TranscriptTurnRecord>(),
                Threads = Array.Empty<TranscriptThreadRecord>()
            },
            CoordinatorTurns: coordinatorTurns,
            Threads: threads);

        AppendConversationAmendment(normalizedWorkspace, workstreamId, amendment, ct);
        TouchWorkstreamIndex(
            normalizedWorkspace,
            index with { Queue = queue },
            workstreamId,
            persisted.WorkstreamDisplayName ?? descriptor.DisplayName,
            persisted);
        result = ApplyQueue(persisted, queue);
        SquadDashTrace.Write(
            "Persistence",
            $"ConversationStore.Save: appended live amendment reason={reason} coordinatorTurns={coordinatorTurns.Length} threads={threads.Length} workstream={workstreamId}");
        return true;
    }

    private static bool TryGetLiveAmendmentTargets(
        string reason,
        out HashSet<Guid> coordinatorTurnIds,
        out HashSet<long> coordinatorTurnStarts,
        out HashSet<string> threadIds) {
        coordinatorTurnIds = [];
        coordinatorTurnStarts = [];
        threadIds = new HashSet<string>(StringComparer.Ordinal);
        var parts = reason.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        foreach (var part in parts) {
            const string agentPrefix = "PersistAgentThreadSnapshot:";
            const string timerPrefix = "AgentThreadSnapshotTimer:";
            const string turnPrefix = "PersistTranscriptTurnSnapshot:";
            if (part.StartsWith(agentPrefix, StringComparison.Ordinal)) {
                var threadId = part[agentPrefix.Length..].Trim();
                if (threadId.Length > 0)
                    threadIds.Add(threadId);
                continue;
            }
            if (part.StartsWith(timerPrefix, StringComparison.Ordinal)) {
                foreach (var threadId in part[timerPrefix.Length..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    threadIds.Add(threadId);
                continue;
            }
            if (part.StartsWith(turnPrefix, StringComparison.Ordinal)) {
                var fields = part[turnPrefix.Length..].Split(':', 5);
                if (fields.Length < 4)
                    return false;
                if (string.Equals(fields[0], "Coordinator", StringComparison.Ordinal)) {
                    if (Guid.TryParse(fields[2], out var materializationId)) {
                        coordinatorTurnIds.Add(materializationId);
                    }
                    else if (long.TryParse(fields[3], out var startedAtTicks)) {
                        coordinatorTurnStarts.Add(startedAtTicks);
                    }
                    if (coordinatorTurnIds.Count == 0 && coordinatorTurnStarts.Count == 0)
                        return false;
                }
                else if (string.Equals(fields[0], "Agent", StringComparison.Ordinal) &&
                         !string.IsNullOrWhiteSpace(fields[1])) {
                    threadIds.Add(fields[1].Trim());
                }
                else
                    return false;
                continue;
            }
            return false;
        }

        return coordinatorTurnIds.Count > 0 || coordinatorTurnStarts.Count > 0 || threadIds.Count > 0;
    }

    private void AppendConversationAmendment(
        string normalizedWorkspace,
        string stableWorkstreamId,
        ConversationAmendment amendment,
        CancellationToken ct) {
        var path = GetConversationChangesPath(normalizedWorkspace, stableWorkstreamId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(amendment);
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        TruncateIncompleteAmendmentTail(stream);
        stream.Position = stream.Length;
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);
        writer.WriteLine(json);
        writer.Flush();
        ct.ThrowIfCancellationRequested();
        stream.Flush(flushToDisk: true);
    }

    private static void TruncateIncompleteAmendmentTail(FileStream stream) {
        if (stream.Length == 0)
            return;
        stream.Position = stream.Length - 1;
        if (stream.ReadByte() == (byte)'\n')
            return;

        var buffer = new byte[4096];
        var cursor = stream.Length;
        long tailStart = 0;
        while (cursor > 0) {
            var start = Math.Max(0, cursor - buffer.Length);
            var count = checked((int)(cursor - start));
            stream.Position = start;
            stream.ReadExactly(buffer.AsSpan(0, count));
            for (var index = count - 1; index >= 0; index--) {
                if (buffer[index] != (byte)'\n')
                    continue;
                tailStart = start + index + 1;
                cursor = 0;
                break;
            }
            if (cursor > 0)
                cursor = start;
        }

        stream.Position = tailStart;
        using var reader = new StreamReader(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);
        var tail = reader.ReadToEnd();
        try {
            var complete = JsonSerializer.Deserialize<ConversationAmendment>(tail);
            if (complete?.Version == 1) {
                stream.Position = stream.Length;
                stream.WriteByte((byte)'\n');
                return;
            }
        }
        catch (JsonException) {
            // The final record was interrupted; retain every earlier complete line.
        }
        catch (DecoderFallbackException) {
            // A torn UTF-8 code point is another form of interrupted final record.
        }

        stream.SetLength(tailStart);
    }

    private WorkspaceConversationState ApplyConversationAmendments(
        string normalizedWorkspace,
        string stableWorkstreamId,
        WorkspaceConversationState state) {
        var path = GetConversationChangesPath(normalizedWorkspace, stableWorkstreamId);
        if (!File.Exists(path))
            return state;

        var text = File.ReadAllText(path, Encoding.UTF8);
        var hasTerminatingNewline = text.EndsWith('\n');
        var lines = text.Split('\n');
        var lastContentLine = Array.FindLastIndex(lines, line => !string.IsNullOrWhiteSpace(line));
        var current = state;
        for (var index = 0; index <= lastContentLine; index++) {
            var line = lines[index].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
                continue;
            ConversationAmendment? amendment;
            try {
                amendment = JsonSerializer.Deserialize<ConversationAmendment>(line);
            }
            catch (JsonException ex) when (index == lastContentLine && !hasTerminatingNewline) {
                SquadDashTrace.Write(
                    "Persistence",
                    $"ConversationStore.Load: ignored incomplete final amendment for workstream={stableWorkstreamId}: {ex.Message}");
                break;
            }
            catch (JsonException ex) {
                throw new InvalidDataException(
                    $"Conversation amendment {index + 1} is unreadable: {path}", ex);
            }
            if (amendment is null || amendment.Version != 1)
                throw new InvalidDataException($"Conversation amendment {index + 1} has an unsupported format: {path}");

            var turns = current.Turns.ToList();
            foreach (var turn in amendment.CoordinatorTurns ?? Array.Empty<TranscriptTurnRecord>())
                UpsertTurn(turns, turn);
            var threads = current.GetThreads().ToList();
            foreach (var thread in amendment.Threads ?? Array.Empty<TranscriptThreadRecord>()) {
                var existing = threads.FindIndex(candidate =>
                    string.Equals(candidate.ThreadId, thread.ThreadId, StringComparison.Ordinal));
                if (existing >= 0)
                    threads[existing] = thread;
                else
                    threads.Add(thread);
            }
            current = amendment.Metadata with { Turns = turns, Threads = threads };
        }

        return NormalizeState(current);
    }

    private static void UpsertTurn(List<TranscriptTurnRecord> turns, TranscriptTurnRecord turn) {
        var existing = turns.FindIndex(candidate =>
            turn.MaterializationId is { } materializationId && candidate.MaterializationId == materializationId ||
            turn.MaterializationId is null && candidate.MaterializationId is null &&
            candidate.StartedAt == turn.StartedAt &&
            candidate.IsSessionBoundary == turn.IsSessionBoundary &&
            string.Equals(candidate.Prompt, turn.Prompt, StringComparison.Ordinal));
        if (existing >= 0)
            turns[existing] = turn;
        else
            turns.Add(turn);
    }

    private void SaveCore(string normalizedWorkspace, string stableWorkstreamId, WorkspaceConversationState state) {
        var path = GetConversationPath(normalizedWorkspace, stableWorkstreamId);
        if (File.Exists(path))
            TryLoadState(path, out _);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFileStorage.AtomicWritePreservingPrevious(path, state);
    }

    private void PurgeConversationRecoveryFiles(string normalizedWorkspace, string stableWorkstreamId) {
        var primaryPath = GetConversationPath(normalizedWorkspace, stableWorkstreamId);
        var candidates = EnumerateConversationFiles(primaryPath)
            .Where(path => !string.Equals(path, primaryPath, StringComparison.OrdinalIgnoreCase)).ToArray();

        foreach (var path in candidates) {
            try {
                if (File.Exists(path))
                    DeleteOwnedFile(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                SquadDashTrace.Write("Persistence",
                    $"ConversationStore.Clear: could not remove stale transcript recovery file {Path.GetFileName(path)}: {ex.Message}");
                throw;
            }
        }
        DeleteOwnedFile(GetConversationChangesPath(normalizedWorkspace, stableWorkstreamId));
    }

    private WorkspaceConversationState LoadStateWithRecovery(string normalizedWorkspace, string stableWorkstreamId, bool repairPrimary) {
        var state = LoadBaseStateWithRecovery(normalizedWorkspace, stableWorkstreamId, repairPrimary);
        return ApplyConversationAmendments(normalizedWorkspace, stableWorkstreamId, state);
    }

    private WorkspaceConversationState LoadBaseStateWithRecovery(string normalizedWorkspace, string stableWorkstreamId, bool repairPrimary) {
        var transaction = ReadSaveTransaction(normalizedWorkspace);
        if (transaction is not null) {
            if (transaction.WorkstreamId == stableWorkstreamId)
                return transaction.Original ?? throw new InvalidOperationException("Workstream creation was not committed.");
            repairPrimary = false;
        }
        var path = GetConversationPath(normalizedWorkspace, stableWorkstreamId);
        var clearPath = GetClearCheckpointPath(normalizedWorkspace, stableWorkstreamId);
        if (File.Exists(clearPath)) {
            var cleared = ReadRequired<WorkspaceConversationState>(clearPath);
            ValidateClearCheckpoint(cleared, stableWorkstreamId);
            if (repairPrimary) {
                PurgeConversationRecoveryFiles(normalizedWorkspace, stableWorkstreamId);
                PurgeMigrationCopies(normalizedWorkspace, stableWorkstreamId);
                SaveCore(normalizedWorkspace, stableWorkstreamId, cleared);
                DeleteOwnedFile(clearPath);
            }
            return cleared;
        }
        var phaseSw = Stopwatch.StartNew();
        if (TryLoadState(path, out var state)) {
            if (state!.SchemaVersion != 0 && state.WorkstreamStableId != stableWorkstreamId)
                throw new InvalidDataException("Conversation identity does not match its workstream directory.");
            var jsonMs = phaseSw.ElapsedMilliseconds;
            var normalized = NormalizeState(state ?? WorkspaceConversationState.Empty);
            var normalizeMs = phaseSw.ElapsedMilliseconds - jsonMs;

            if (TryFindRecoveryCandidate(path, normalized, out var recoveryCandidate) &&
                recoveryCandidate is not null) {
                SquadDashTrace.Write(
                    "Persistence",
                    $"ConversationStore.Load: recovered transcript from {Path.GetFileName(recoveryCandidate.Path)} " +
                    $"turns={recoveryCandidate.State.Turns.Count} threads={recoveryCandidate.State.GetThreads().Count}");

                if (repairPrimary)
                    SaveCore(normalizedWorkspace, stableWorkstreamId, recoveryCandidate.State);

                return recoveryCandidate.State;
            }
            var recoveryMs = phaseSw.ElapsedMilliseconds - jsonMs - normalizeMs;
            SquadDashTrace.Write(TraceCategory.Performance,
                $"DESER_PHASES: json={jsonMs}ms normalize={normalizeMs}ms recovery={recoveryMs}ms turns={normalized.Turns.Count}");

            if (repairPrimary && !Equals(state, normalized))
                SaveCore(normalizedWorkspace, stableWorkstreamId, normalized);

            return normalized;
        }

        var backupPath = path + ".bak";
        if (TryFindRecoveryCandidate(path, null, out var missingPrimaryRecovery) &&
            missingPrimaryRecovery is not null) {
            SquadDashTrace.Write(
                "Persistence",
                $"ConversationStore.Load: recovered missing/corrupt transcript from {Path.GetFileName(missingPrimaryRecovery.Path)} " +
                $"turns={missingPrimaryRecovery.State.Turns.Count} threads={missingPrimaryRecovery.State.GetThreads().Count}");

            if (repairPrimary && HasMeaningfulContent(missingPrimaryRecovery.State))
                SaveCore(normalizedWorkspace, stableWorkstreamId, missingPrimaryRecovery.State);

            return missingPrimaryRecovery.State;
        }

        if (!TryLoadState(backupPath, out var backupState)) {
            throw new InvalidDataException($"Conversation state is unreadable and unrecoverable: {path}");
        }

        var normalizedBackup = NormalizeState(backupState ?? WorkspaceConversationState.Empty);
        if (repairPrimary && HasMeaningfulContent(normalizedBackup))
            SaveCore(normalizedWorkspace, stableWorkstreamId, normalizedBackup);

        return normalizedBackup;
    }

    private bool TryFindRecoveryCandidate(
        string primaryPath,
        WorkspaceConversationState? current,
        out ConversationRecoveryCandidate? candidate) {
        candidate = null;

        if (current is not null && HasClearedTranscriptMarker(current))
            return false;

        // If the primary state has meaningful content with durable transcript turns,
        // no recovery candidate can ever be preferred — skip the backup file scan.
        if (current is not null && HasMeaningfulContent(current) && CountDurableTranscriptTurns(current) > 0)
            return false;

        foreach (var candidatePath in EnumerateRecoveryCandidatePaths(primaryPath)) {
            if (!TryLoadState(candidatePath, out var candidateState))
                continue;

            var normalized = NormalizeState(candidateState ?? WorkspaceConversationState.Empty);
            if (!HasMeaningfulContent(normalized) || IsExplicitClear(normalized))
                continue;

            if (current is not null && !ShouldPreferRecoveryCandidate(current, normalized))
                continue;

            var next = new ConversationRecoveryCandidate(
                candidatePath,
                normalized,
                RecoveryContentScore(normalized),
                GetRecoveryStateActivityAt(normalized),
                File.GetLastWriteTimeUtc(candidatePath));

            if (candidate is null || IsPreferredRecoveryCandidate(next, candidate))
                candidate = next;
        }

        return candidate is not null;
    }

    private static bool IsPreferredRecoveryCandidate(
        ConversationRecoveryCandidate candidate,
        ConversationRecoveryCandidate current) {
        if (candidate.StateActivityAt is not null || current.StateActivityAt is not null) {
            if (candidate.StateActivityAt is null)
                return false;
            if (current.StateActivityAt is null)
                return true;
            if (candidate.StateActivityAt != current.StateActivityAt)
                return candidate.StateActivityAt > current.StateActivityAt;
        }

        if (candidate.LastWriteUtc != current.LastWriteUtc)
            return candidate.LastWriteUtc > current.LastWriteUtc;

        return candidate.Score > current.Score;
    }

    private static DateTimeOffset? GetRecoveryStateActivityAt(WorkspaceConversationState state) {
        DateTimeOffset? latest = null;

        Consider(state.SessionUpdatedAt);
        Consider(state.QueueLastChangedAt);
        Consider(state.ClearedAt);

        foreach (var turn in state.Turns) {
            Consider(turn.Timestamp);
            Consider(turn.SessionBoundaryStartupTime);
            Consider(turn.SessionBoundaryShutdownTime);
        }

        foreach (var thread in state.GetThreads()) {
            Consider(thread.CompletedAt ?? thread.StartedAt);
            foreach (var turn in thread.Turns)
                Consider(turn.Timestamp);
        }

        return latest;

        void Consider(DateTimeOffset? value) {
            if (value is not null && (latest is null || value > latest))
                latest = value.Value.ToUniversalTime();
        }
    }

    private static IEnumerable<string> EnumerateRecoveryCandidatePaths(string primaryPath) {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in new[] { primaryPath + ".bak", primaryPath + ".backup", primaryPath + ".tmp" }) {
            if (seen.Add(path) && IsPlausibleRecoveryCandidate(primaryPath, path))
                yield return path;
        }

        var directory = Path.GetDirectoryName(primaryPath);
        var fileName = Path.GetFileName(primaryPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            yield break;

        foreach (var path in Directory.EnumerateFiles(directory, fileName + "~RF*.TMP")
                     .Where(candidate => IsPlausibleRecoveryCandidate(primaryPath, candidate))
                     .OrderByDescending(File.GetLastWriteTimeUtc)
                     .Take(3)) {
            if (seen.Add(path))
                yield return path;
        }
    }

    private static IEnumerable<string> EnumerateConversationFiles(string primaryPath) {
        var directory = Path.GetDirectoryName(primaryPath)!;
        if (!Directory.Exists(directory))
            return [];
        var filename = Path.GetFileName(primaryPath);
        return new[] { primaryPath, primaryPath + ".bak", primaryPath + ".backup", primaryPath + ".tmp" }
            .Where(File.Exists)
            .Concat(Directory.EnumerateFiles(directory, filename + "~RF*.TMP"))
            .Concat(Directory.EnumerateFiles(directory, filename + ".*.tmp"))
            .Concat(Directory.EnumerateFiles(directory, "conversation.*.json"))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsPlausibleRecoveryCandidate(string primaryPath, string candidatePath) {
        if (!File.Exists(candidatePath))
            return false;

        if (!File.Exists(primaryPath))
            return true;

        var primaryLastWrite = File.GetLastWriteTimeUtc(primaryPath);
        var candidateLastWrite = File.GetLastWriteTimeUtc(candidatePath);
        return candidateLastWrite >= primaryLastWrite - RecoveryCandidateStalenessTolerance;
    }

    private static bool ShouldPreferRecoveryCandidate(
        WorkspaceConversationState current,
        WorkspaceConversationState candidate) {
        if (!HasMeaningfulContent(current))
            return true;

        return CountDurableTranscriptTurns(current) == 0 &&
               CountDurableTranscriptTurns(candidate) > 0;
    }

    private static int RecoveryContentScore(WorkspaceConversationState state) =>
        CountDurableTranscriptTurns(state) * 1000 +
        state.Turns.Count * 10 +
        state.GetThreads().Count * 10 +
        state.PromptHistory.Count +
        state.GetRecentSessionIds().Count;

    private static bool TryLoadState(string path, out WorkspaceConversationState? state) {
        state = null;
        if (!File.Exists(path))
            return false;

        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            if (stream.Length == 0)
                return false;

            state = JsonSerializer.Deserialize<WorkspaceConversationState>(stream);
            if (state is not null && state.SchemaVersion != 0)
                ValidateSchema(state.SchemaVersion);
            return state?.Turns is not null && state.PromptHistory is not null;
        }
        catch (JsonException ex) {
            SquadDashTrace.Write("Persistence", $"ConversationStore.Load: invalid JSON at {path}: {ex.Message}");
            state = null;
            return false;
        }
    }

    private void CreateBackup(string normalizedWorkspace, string stableWorkstreamId, WorkspaceConversationState state) {
        if (!HasMeaningfulContent(state))
            return;

        var backupPath = GetConversationPath(normalizedWorkspace, stableWorkstreamId) + ".bak";
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        JsonFileStorage.AtomicWritePreservingPrevious(backupPath, state);
    }

    private void CreateRescueBackup(string normalizedWorkspace, string stableWorkstreamId, WorkspaceConversationState state, string reason) {
        if (!HasMeaningfulContent(state))
            return;

        var conversationPath = GetConversationPath(normalizedWorkspace, stableWorkstreamId);
        var directory = Path.GetDirectoryName(conversationPath)!;
        Directory.CreateDirectory(directory);
        var safeReason = new string(reason
            .Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_')
            .ToArray());
        if (string.IsNullOrWhiteSpace(safeReason))
            safeReason = "rescue";

        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff");
        var rescuePath = Path.Combine(directory, $"conversation.{safeReason}.{timestamp}.json");
        var json = JsonSerializer.Serialize(state, JsonFileStorage.PrettyPrint);
        File.WriteAllText(rescuePath, json);
        SquadDashTrace.Write("Persistence", $"ConversationStore.Save: rescue backup written path={rescuePath}");
    }

    private static bool WouldOverwriteNonEmptyState(
        WorkspaceConversationState existing,
        WorkspaceConversationState incoming) {
        return HasMeaningfulContent(existing) &&
               !HasMeaningfulContent(incoming) &&
               !IsExplicitClear(incoming);
    }

    private static bool WouldDropDurableTranscriptContent(
        WorkspaceConversationState existing,
        WorkspaceConversationState incoming) {
        if (HasClearedTranscriptMarker(incoming))
            return false;

        return CountDurableTranscriptTurns(existing) > 0 &&
               CountDurableTranscriptTurns(incoming) == 0;
    }

    private static int CountDurableTranscriptTurns(WorkspaceConversationState state) =>
        state.Turns.Count(turn => !turn.IsSessionBoundary) +
        state.GetThreads().Sum(thread => thread.Turns.Count);

    private static bool HasMeaningfulContent(WorkspaceConversationState state) {
        return state.CompletedCoordinatorTurnCount > 0 ||
               state.CompletedCoordinatorTurnIds is { Count: > 0 } ||
               !string.IsNullOrWhiteSpace(state.SessionId) ||
               state.GetRecentSessionIds().Count > 0 ||
               !string.IsNullOrWhiteSpace(state.PromptDraft) ||
               state.PromptHistory.Count > 0 ||
               state.Turns.Count > 0 ||
               state.GetThreads().Count > 0 ||
               state.QueuedPromptEntries is { Count: > 0 } ||
               state.QueuedPrompts is { Count: > 0 } ||
               state.QueueLastChangedAt is not null ||
               !string.IsNullOrWhiteSpace(state.ActiveExecutingPlanGroupId) ||
               state.ActiveLoopExecution is not null ||
               state.PendingManualLoopResume is not null ||
               state.PendingPlanContinuation is not null ||
               state.PendingPlanRevisionWorkflows is { Count: > 0 } ||
               state.RejectedPlanRevisionRecoveries is { Count: > 0 } ||
               state.RejectedPlanRevisionRecovery is not null ||
               state.PromptDraftAttachments is { Count: > 0 } ||
               state.InactiveSecondaryPanes is { Count: > 0 } ||
               state.HistoryDraft is not null;
    }

    private static bool IsExplicitClear(WorkspaceConversationState state) {
        return state.ClearedAt is not null && !HasMeaningfulContent(state);
    }

    private static bool HasClearedTranscriptMarker(WorkspaceConversationState state) {
        return state.ClearedAt is not null &&
               CountDurableTranscriptTurns(state) == 0;
    }

    private WorkspaceConversationState NormalizeState(WorkspaceConversationState state) {
        var now = DateTimeOffset.UtcNow;

        var normalizedTurns = state.Turns
            .Where(turn => !turn.IsTourInjected)
            .Select(turn => NormalizeTurn(turn, now))
            .ToArray();
        var turns = CollapseDuplicateTurns(normalizedTurns, "coordinator")
            .OrderBy(turn => turn.StartedAt)
            .ThenBy(turn => turn.Timestamp)
            .ThenBy(turn => turn.Prompt, StringComparer.Ordinal)
            .ToArray();

        var sessionId = string.IsNullOrWhiteSpace(state.SessionId)
            ? null
            : state.SessionId.Trim();
        var sessionUpdatedAt = state.SessionUpdatedAt?.ToUniversalTime();
        var recentSessionIds = NormalizeRecentSessionIds(state.GetRecentSessionIds(), sessionId);

        var threads = state.GetThreads()
            .Select(thread => NormalizeThread(thread, now))
            .OrderBy(thread => thread.StartedAt)
            .ToArray();

        var hasDurableTranscriptContent =
            turns.Any(turn => !turn.IsSessionBoundary) ||
            threads.Any(thread => thread.Turns.Count > 0);
        if (state.ClearedAt is not null && !hasDurableTranscriptContent) {
            turns = Array.Empty<TranscriptTurnRecord>();
            threads = Array.Empty<TranscriptThreadRecord>();
        }

        return state with {
            SessionId = sessionId,
            SessionUpdatedAt = sessionUpdatedAt,
            PromptDraft = NormalizePromptDraft(state.PromptDraft),
            PromptHistory = NormalizePromptHistory(state.PromptHistory),
            Turns = turns,
            Threads = threads,
            RecentSessionIds = recentSessionIds,
            ClearedAt = state.ClearedAt is not null && !hasDurableTranscriptContent
                ? state.ClearedAt.Value.ToUniversalTime()
                : null,
            PromptDraftCaretIndex    = state.PromptDraftCaretIndex,
            PromptDraftSelectionStart  = state.PromptDraftSelectionStart,
            PromptDraftSelectionLength = state.PromptDraftSelectionLength,
            ForceStoppedPromptAt       = state.ForceStoppedPromptAt?.ToUniversalTime(),
            ForceStoppedPromptHeadCommit = string.IsNullOrWhiteSpace(state.ForceStoppedPromptHeadCommit)
                ? null
                : state.ForceStoppedPromptHeadCommit.Trim(),
            SchemaVersion            = state.SchemaVersion,
            QueuedPrompts            = state.QueuedPrompts,
            QueuedPromptEntries      = state.QueuedPromptEntries,
            QueueRightmostHeld       = state.QueueRightmostHeld == true ? true : null,
            QueueRecoveryHold        = QueueRecoveryHoldState.Normalize(state.QueueRecoveryHold),
            QueueStopPauseAwaitingResponse = state.QueueStopPauseAwaitingResponse == true ? true : null,
            QueueLastChangedAt       = state.QueueLastChangedAt?.ToUniversalTime(),
            QueueActiveTabIndex      = state.QueueActiveTabIndex,
            QueueDayCounter          = state.QueueDayCounter,
            QueueCounterDate         = NormalizeSingleLine(state.QueueCounterDate),
            LoopQueuedToDequeue      = state.LoopQueuedToDequeue == true ? true : null,
            LoopMode                 = state.LoopMode,
            LoopContinuousContext    = state.LoopContinuousContext,
            ActiveExecutingPlanGroupId = string.IsNullOrWhiteSpace(state.ActiveExecutingPlanGroupId)
                ? null
                : state.ActiveExecutingPlanGroupId.Trim(),
            ActiveLoopExecution       = ActiveLoopExecutionState.Normalize(state.ActiveLoopExecution),
            PendingManualLoopResume   = ActiveLoopExecutionState.Normalize(state.PendingManualLoopResume),
            PendingPlanContinuation   = PendingPlanContinuationState.Normalize(state.PendingPlanContinuation),
            PendingPlanRevisionWorkflows =
                PendingPlanRevisionWorkflowState.NormalizeAll(state.PendingPlanRevisionWorkflows),
            RejectedPlanRevisionRecoveries = RejectedPlanRevisionRecoveryCatalog.NormalizeAll(
                state.RejectedPlanRevisionRecoveries,
                state.RejectedPlanRevisionRecovery),
            RejectedPlanRevisionRecovery = null,
            ActiveDraftSimResponse   = state.ActiveDraftSimResponse,
            ActiveDraftSimDelaySeconds = state.ActiveDraftSimDelaySeconds,
            WorkstreamStableId = NormalizeSingleLine(state.WorkstreamStableId),
            WorkstreamDisplayName = NormalizeSingleLine(state.WorkstreamDisplayName),
            CoordinatorSessionIdentity = NormalizeSingleLine(state.CoordinatorSessionIdentity),
            ProviderSessionIdentity = NormalizeSingleLine(state.ProviderSessionIdentity),
            ContextBoundaryId = NormalizeSingleLine(state.ContextBoundaryId),
            ContextBoundaryOriginAt = state.ContextBoundaryOriginAt?.ToUniversalTime(),
            CompletedCoordinatorTurnCount = state.CompletedCoordinatorTurnCount,
            CompletedCoordinatorTurnIds = state.CompletedCoordinatorTurnIds?.Distinct().ToArray(),
            InactiveSecondaryPanes = state.InactiveSecondaryPanes,
            PromptDraftAttachments = state.PromptDraftAttachments,
            HistoryDraft = NormalizePromptDraft(state.HistoryDraft),
            HistoryDraftAttachments = state.HistoryDraftAttachments,
            LastViewedAt = state.LastViewedAt?.ToUniversalTime(),
            RunningWorkstreamIdentity = NormalizeSingleLine(state.RunningWorkstreamIdentity),
            LastRunWorkstreamIdentity = NormalizeSingleLine(state.LastRunWorkstreamIdentity),
        };
    }

    private static TranscriptTurnRecord NormalizeTurn(
        TranscriptTurnRecord turn,
        DateTimeOffset now,
        string? owningThreadStatus = null,
        DateTimeOffset? owningThreadCompletedAt = null) {
        // Session boundary markers carry no AI content — pass through as-is (UTC-normalise StartedAt).
        if (turn.IsSessionBoundary)
            return turn with { StartedAt = turn.StartedAt.ToUniversalTime() };

        var thoughts = turn.GetThoughts()
            .Select(NormalizeThought)
            .ToArray();
        var responseSegments = turn.GetResponseSegments()
            .Select(segment => new TranscriptResponseSegmentRecord(
                TranscriptTextUtilities.RepairFusedProseBoundaries(segment.Text).TrimEnd()) {
                Sequence = NormalizeSequence(segment.Sequence),
                ProtocolJsonBlocks = segment.ProtocolJsonBlocks
            })
            .ToArray();
        var commentarySegments = turn.GetCommentarySegments()
            .Select(segment => new TranscriptCommentaryRecord(
                segment.Text.TrimEnd(),
                NormalizeSequence(segment.Sequence),
                NormalizeSingleLine(segment.MessageId),
                NormalizeSingleLine(segment.Speaker)))
            .Where(segment => !string.IsNullOrWhiteSpace(segment.Text))
            .ToArray();
        var hostNotices = turn.GetHostNotices()
            .Select(notice => new TranscriptHostNoticeRecord(
                notice.Text.Trim(),
                NormalizeSequence(notice.Sequence),
                notice.OccurredAt.ToUniversalTime()))
            .Where(notice => !string.IsNullOrWhiteSpace(notice.Text))
            .ToArray();

        var durableTools = turn.Tools
            .Select(tool => {
                var captured = tool.CapturedEdits ?? ToolTranscriptFormatter.TryExtractCapturedEdits(
                    tool.Descriptor, tool.OutputText, tool.ArgsJson);
                return tool with {
                    CapturedEdits = captured.Count > 0 ? captured : null
                };
            })
            .ToArray();
        var inferredTerminalToolSuccess = owningThreadStatus?.Trim() switch {
            "Completed" => true,
            "Failed" => false,
            "Cancelled" => false,
            _ => (bool?)null
        };
        var tools = durableTools
            .Select(tool => {
                var isCompleted = tool.IsCompleted;
                var success = tool.Success;
                var finishedAt = tool.FinishedAt?.ToUniversalTime();
                var outputText = tool.OutputText;
                var detailContent = tool.DetailContent;
                var progressText = tool.ProgressText?.Trim();
                var inferredCompletion = false;

                if (!isCompleted && inferredTerminalToolSuccess is { } terminalSuccess) {
                    isCompleted = true;
                    success = terminalSuccess;
                    finishedAt ??= owningThreadCompletedAt?.ToUniversalTime();
                    inferredCompletion = true;
                }

                // Incomplete tools on a completed turn were abandoned without a
                // tool_complete event. An in-progress turn intentionally has CompletedAt
                // unset and must remain pending while its background worker is still alive.
                if (!isCompleted && turn.CompletedAt is not null) {
                    isCompleted = true;
                    success = false;
                    inferredCompletion = true;
                }

                if (inferredCompletion && string.IsNullOrWhiteSpace(detailContent)) {
                    // Build the persisted detail-content string via the data-layer helper,
                    // not via ToolTranscriptFormatter, so the persistence layer stays free
                    // of display-layer dependencies. The formatter's BuildDetailContent
                    // method delegates here for parity.
                    detailContent = ToolTranscriptDetailContent.Build(new ToolTranscriptDetail(
                        NormalizeDescriptor(tool.Descriptor),
                        tool.ArgsJson?.Trim(),
                        outputText,
                        tool.StartedAt.ToUniversalTime(),
                        finishedAt,
                        progressText,
                        isCompleted,
                        success));
                }

                return new TranscriptToolRecord(
                    tool.ToolCallId?.Trim(),
                    NormalizeDescriptor(tool.Descriptor),
                    tool.ArgsJson?.Trim(),
                    tool.StartedAt.ToUniversalTime(),
                    finishedAt,
                    progressText,
                    outputText,
                    detailContent,
                    isCompleted,
                    success) {
                    ThinkingBlockSequence = NormalizeSequence(tool.ThinkingBlockSequence),
                    CapturedEdits = NormalizeCapturedEdits(tool.CapturedEdits)
                };
            })
            .ToArray();

        return turn with {
            StartedAt = turn.StartedAt.ToUniversalTime(),
            CompletedAt = turn.CompletedAt?.ToUniversalTime(),
            Prompt = turn.Prompt.Trim(),
            ThinkingText = turn.ThinkingText.Trim(),
            ResponseText = TranscriptTextUtilities.RepairFusedProseBoundaries(turn.ResponseText).TrimEnd(),
            Tools = tools,
            Thoughts = thoughts,
            ResponseSegments = responseSegments,
            CommentarySegments = commentarySegments,
            HostNotices = hostNotices,
            ToolsSuppressedCount = turn.ToolsSuppressedCount is > 0 ? turn.ToolsSuppressedCount : null,
            AgentReports        = turn.AgentReports is { Count: > 0 }
                ? turn.AgentReports.Select(report => report with
                {
                    AgentLabel = report.AgentLabel.Trim(),
                    ReportPath = report.ReportPath.Trim(),
                    Sequence = NormalizeSequence(report.Sequence),
                    OccurredAt = report.OccurredAt?.ToUniversalTime(),
                     ThreadId = NormalizeSingleLine(report.ThreadId),
                     ToolCallId = NormalizeSingleLine(report.ToolCallId),
                }).ToArray()
                : null,
            IsSystemInjected    = turn.IsSystemInjected,
            PlanId              = NormalizeSingleLine(turn.PlanId),
            PlanWorkItemKind    = NormalizeSingleLine(turn.PlanWorkItemKind),
            PlanWorkItemId      = NormalizeSingleLine(turn.PlanWorkItemId),
        };
    }

    private static IReadOnlyList<TranscriptTurnRecord> CollapseDuplicateTurns(
        IReadOnlyList<TranscriptTurnRecord> turns,
        string owner) {
        if (turns.Count < 2)
            return turns;

        var groups = new List<List<TranscriptTurnRecord>>();
        foreach (var turn in turns) {
            if (turn.IsSessionBoundary) {
                groups.Add([turn]);
                continue;
            }

            // Require pairwise agreement so a legacy record without a materialization ID
            // can never bridge two records that carry different durable IDs.
            var group = groups.FirstOrDefault(candidate =>
                !candidate[0].IsSessionBoundary &&
                candidate.All(existing => TranscriptTurnIdentity.AreSame(existing, turn)));
            if (group is null)
                groups.Add([turn]);
            else
                group.Add(turn);
        }

        var result = new List<TranscriptTurnRecord>(turns.Count);
        var collapsed = 0;
        var conflicts = 0;
        foreach (var group in groups) {
            if (group.Count == 1) {
                result.Add(group[0]);
                continue;
            }

            var variants = CollapseEquivalentTurnVariants(group);
            var authoritative = variants
                .Where(candidate => variants.All(other =>
                    ReferenceEquals(candidate, other) || TurnSnapshotDominates(candidate, other)))
                .OrderByDescending(turn => turn.CompletedAt is not null)
                .ThenByDescending(turn => turn.Timestamp)
                .FirstOrDefault();

            if (authoritative is not null) {
                result.Add(MergeDominatedTurnGroup(variants, authoritative));
                collapsed += group.Count - 1;
                continue;
            }

            // Exact copies are still safe to remove even when another variant has
            // genuinely conflicting durable content. Keep one representative of
            // every variant rather than allowing one conflict to retain dozens of
            // otherwise identical snapshots.
            result.AddRange(variants);
            collapsed += group.Count - variants.Count;
            conflicts++;
        }

        if (collapsed > 0 || conflicts > 0) {
            SquadDashTrace.Write(
                "Persistence",
                $"Conversation normalization owner={owner} collapsedDuplicateTurns={collapsed} conflictingGroups={conflicts}");
        }

        return result;
    }

    private static IReadOnlyList<TranscriptTurnRecord> CollapseEquivalentTurnVariants(
        IReadOnlyList<TranscriptTurnRecord> group) {
        var variants = new List<List<TranscriptTurnRecord>>();
        foreach (var turn in group) {
            var equivalent = variants.FirstOrDefault(candidate =>
                TurnSnapshotDominates(candidate[0], turn) &&
                TurnSnapshotDominates(turn, candidate[0]));
            if (equivalent is null)
                variants.Add([turn]);
            else
                equivalent.Add(turn);
        }

        return variants
            .Select(equivalent => {
                var authoritative = equivalent
                    .OrderByDescending(turn => turn.CompletedAt is not null)
                    .ThenByDescending(turn => turn.Timestamp)
                    .First();
                return MergeDominatedTurnGroup(equivalent, authoritative);
            })
            .ToArray();
    }

    private static TranscriptTurnRecord MergeDominatedTurnGroup(
        IReadOnlyList<TranscriptTurnRecord> group,
        TranscriptTurnRecord authoritative) {
        var reports = MergeDuplicateAgentReports(group);
        var pressureValues = group
            .Select(turn => turn.CountsTowardsContextPressure)
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .ToArray();

        return authoritative with {
            // The first finalized snapshot is closest to the actual completion;
            // later duplicate saves merely acquire progressively later timestamps.
            CompletedAt = group.Select(turn => turn.CompletedAt).Min(),
            MaterializationId = authoritative.MaterializationId ??
                                group.Select(turn => turn.MaterializationId).FirstOrDefault(id => id.HasValue),
            ToolsSuppressedCount = group.Max(turn => turn.ToolsSuppressedCount),
            PlanId = authoritative.PlanId ?? group.Select(turn => turn.PlanId).FirstOrDefault(value => value is not null),
            PlanWorkItemKind = authoritative.PlanWorkItemKind ??
                               group.Select(turn => turn.PlanWorkItemKind).FirstOrDefault(value => value is not null),
            PlanWorkItemId = authoritative.PlanWorkItemId ??
                             group.Select(turn => turn.PlanWorkItemId).FirstOrDefault(value => value is not null),
            AgentReports = reports.Count > 0 ? reports : null,
            IsSystemInjected = group.Any(turn => turn.IsSystemInjected),
            IsNewProjectOnboarding = group.Any(turn => turn.IsNewProjectOnboarding),
            CountsTowardsContextPressure = pressureValues.Length == 0
                ? null
                : pressureValues.Any(value => value),
        };
    }

    /// <summary>
    /// Returns true only when <paramref name="candidate"/> demonstrably contains
    /// every durable part of <paramref name="older"/>. This deliberately prefers
    /// retaining an ambiguous legacy variant over silently discarding content.
    /// </summary>
    private static bool TurnSnapshotDominates(
        TranscriptTurnRecord candidate,
        TranscriptTurnRecord older) {
        if (older.CompletedAt is not null && candidate.CompletedAt is null)
            return false;
        var bothCompleted = older.CompletedAt is not null && candidate.CompletedAt is not null;
        if (!(bothCompleted
                ? TextSnapshotEquals(candidate.ThinkingText, older.ThinkingText)
                : TextSnapshotDominates(candidate.ThinkingText, older.ThinkingText)) ||
            !(bothCompleted
                ? TextSnapshotEquals(candidate.ResponseText, older.ResponseText)
                : TextSnapshotDominates(candidate.ResponseText, older.ResponseText)) ||
            !OrderedSnapshotDominates(candidate.Tools, older.Tools, ToolSnapshotDominates) ||
            !OrderedSnapshotDominates(candidate.GetThoughts(), older.GetThoughts(), ThoughtSnapshotDominates) ||
            !OrderedSnapshotDominates(candidate.GetResponseSegments(), older.GetResponseSegments(), ResponseSegmentSnapshotDominates) ||
            !OrderedSnapshotDominates(candidate.GetCommentarySegments(), older.GetCommentarySegments(), CommentarySnapshotDominates) ||
            !OrderedSnapshotDominates(candidate.GetHostNotices(), older.GetHostNotices(), HostNoticeSnapshotDominates))
            return false;

        if (!OptionalValueDominates(candidate.PlanId, older.PlanId) ||
            !OptionalValueDominates(candidate.PlanWorkItemKind, older.PlanWorkItemKind) ||
            !OptionalValueDominates(candidate.PlanWorkItemId, older.PlanWorkItemId) ||
            (older.ToolsSuppressedCount ?? 0) > (candidate.ToolsSuppressedCount ?? 0) ||
            (older.IsSystemInjected && !candidate.IsSystemInjected) ||
            (older.IsNewProjectOnboarding && !candidate.IsNewProjectOnboarding) ||
            (older.CountsTowardsContextPressure == true && candidate.CountsTowardsContextPressure != true))
            return false;

        return true;
    }

    private static bool ToolSnapshotDominates(
        TranscriptToolRecord candidate,
        TranscriptToolRecord older) {
        if (!SameToolSnapshotIdentity(candidate, older) ||
            candidate.Descriptor != older.Descriptor ||
            !OptionalValueDominates(candidate.ArgsJson, older.ArgsJson) ||
            !OptionalValueDominates(candidate.ThinkingBlockSequence, older.ThinkingBlockSequence) ||
            (older.IsCompleted && !candidate.IsCompleted) ||
            (older.IsCompleted && candidate.Success != older.Success) ||
            (older.FinishedAt is not null && candidate.FinishedAt != older.FinishedAt) ||
            !TextSnapshotDominates(candidate.OutputText, older.OutputText) ||
            !ContainsAll(candidate.CapturedEdits, older.CapturedEdits) ||
            !TextSnapshotDominates(candidate.ProgressText, older.ProgressText))
            return false;

        // Completion rewrites the generated detail presentation. It is safe to
        // replace only the old generated representation; a custom detail may
        // contain durable information that is absent from the completed view.
        if (!older.IsCompleted && candidate.IsCompleted) {
            return TextSnapshotDominates(candidate.DetailContent, older.DetailContent) ||
                   IsCanonicalGeneratedToolDetail(older);
        }

        return TextSnapshotDominates(candidate.DetailContent, older.DetailContent);
    }

    private static bool IsCanonicalGeneratedToolDetail(TranscriptToolRecord tool) {
        if (string.IsNullOrEmpty(tool.DetailContent))
            return true;

        var generated = ToolTranscriptDetailContent.Build(new ToolTranscriptDetail(
            tool.Descriptor,
            tool.ArgsJson,
            tool.OutputText,
            tool.StartedAt,
            tool.FinishedAt,
            tool.ProgressText,
            tool.IsCompleted,
            tool.Success));
        return string.Equals(tool.DetailContent, generated, StringComparison.Ordinal);
    }

    private static bool SameToolSnapshotIdentity(
        TranscriptToolRecord left,
        TranscriptToolRecord right) {
        if (!string.IsNullOrWhiteSpace(left.ToolCallId) || !string.IsNullOrWhiteSpace(right.ToolCallId))
            return string.Equals(left.ToolCallId, right.ToolCallId, StringComparison.OrdinalIgnoreCase);
        return left.StartedAt.ToUniversalTime() == right.StartedAt.ToUniversalTime();
    }

    private static bool ThoughtSnapshotDominates(
        TranscriptThoughtRecord candidate,
        TranscriptThoughtRecord older) =>
        OptionalValueDominates(candidate.Sequence, older.Sequence) &&
        string.Equals(candidate.Speaker, older.Speaker, StringComparison.Ordinal) &&
        candidate.Placement == older.Placement &&
        TextSnapshotDominates(candidate.Text, older.Text);

    private static bool ResponseSegmentSnapshotDominates(
        TranscriptResponseSegmentRecord candidate,
        TranscriptResponseSegmentRecord older) =>
        OptionalValueDominates(candidate.Sequence, older.Sequence) &&
        TextSnapshotDominates(candidate.Text, older.Text) &&
        ContainsAll(candidate.ProtocolJsonBlocks, older.ProtocolJsonBlocks);

    private static bool CommentarySnapshotDominates(
        TranscriptCommentaryRecord candidate,
        TranscriptCommentaryRecord older) =>
        OptionalValueDominates(candidate.Sequence, older.Sequence) &&
        OptionalValueDominates(candidate.MessageId, older.MessageId) &&
        OptionalValueDominates(candidate.Speaker, older.Speaker) &&
        TextSnapshotDominates(candidate.Text, older.Text);

    private static bool HostNoticeSnapshotDominates(
        TranscriptHostNoticeRecord candidate,
        TranscriptHostNoticeRecord older) =>
        candidate.Sequence == older.Sequence &&
        candidate.OccurredAt.ToUniversalTime() == older.OccurredAt.ToUniversalTime() &&
        string.Equals(candidate.Text, older.Text, StringComparison.Ordinal);

    private static bool OrderedSnapshotDominates<T>(
        IReadOnlyList<T> candidate,
        IReadOnlyList<T> older,
        Func<T, T, bool> itemDominates) {
        if (candidate.Count < older.Count)
            return false;
        for (var index = 0; index < older.Count; index++)
            if (!itemDominates(candidate[index], older[index]))
                return false;
        return true;
    }

    private static bool ContainsAll<T>(IReadOnlyList<T>? candidate, IReadOnlyList<T>? older) {
        if (older is not { Count: > 0 })
            return true;
        if (candidate is not { Count: > 0 })
            return false;
        return older.All(candidate.Contains);
    }

    private static bool TextSnapshotDominates(string? candidate, string? older) {
        if (string.IsNullOrEmpty(older))
            return true;
        if (string.IsNullOrEmpty(candidate))
            return false;
        return string.Equals(candidate, older, StringComparison.Ordinal) ||
               candidate.StartsWith(older, StringComparison.Ordinal);
    }

    private static bool TextSnapshotEquals(string? candidate, string? older) =>
        string.Equals(candidate ?? string.Empty, older ?? string.Empty, StringComparison.Ordinal);

    private static bool OptionalValueDominates<T>(T? candidate, T? older) where T : struct =>
        !older.HasValue || (candidate.HasValue && EqualityComparer<T>.Default.Equals(candidate.Value, older.Value));

    private static bool OptionalValueDominates(string? candidate, string? older) =>
        string.IsNullOrEmpty(older) || string.Equals(candidate, older, StringComparison.Ordinal);

    private static IReadOnlyList<AgentReportInfo> MergeDuplicateAgentReports(
        IReadOnlyList<TranscriptTurnRecord> group) {
        var reports = new List<AgentReportInfo>();
        foreach (var report in group.SelectMany(turn => turn.AgentReports ?? [])) {
            var canonicalPath = CanonicalReportPath(report.ReportPath);
            var existingIndex = reports.FindIndex(existing =>
                string.Equals(
                    CanonicalReportPath(existing.ReportPath),
                    canonicalPath,
                    StringComparison.OrdinalIgnoreCase) &&
                CompatibleReportOwnership(existing, report));
            if (existingIndex < 0) {
                reports.Add(report);
                continue;
            }

            var existing = reports[existingIndex];
            reports[existingIndex] = existing with {
                AgentLabel = string.IsNullOrWhiteSpace(existing.AgentLabel)
                    ? report.AgentLabel
                    : existing.AgentLabel,
                Sequence = MinNullable(existing.Sequence, report.Sequence),
                OccurredAt = MinNullable(existing.OccurredAt, report.OccurredAt),
                ThreadId = existing.ThreadId ?? report.ThreadId,
                ToolCallId = existing.ToolCallId ?? report.ToolCallId,
            };
        }

        return reports
            .OrderBy(report => report.Sequence ?? int.MaxValue)
            .ThenBy(report => report.OccurredAt ?? DateTimeOffset.MaxValue)
            .ThenBy(report => report.ReportPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool CompatibleReportOwnership(AgentReportInfo left, AgentReportInfo right) {
        var leftHasThread = !string.IsNullOrWhiteSpace(left.ThreadId);
        var leftHasTool = !string.IsNullOrWhiteSpace(left.ToolCallId);
        var rightHasThread = !string.IsNullOrWhiteSpace(right.ThreadId);
        var rightHasTool = !string.IsNullOrWhiteSpace(right.ToolCallId);

        if (!CompatibleOptionalIdentity(left.ThreadId, right.ThreadId) ||
            !CompatibleOptionalIdentity(left.ToolCallId, right.ToolCallId))
            return false;

        // Never combine complementary partial ownership such as (thread A, no tool)
        // and (no thread, tool B): neither record proves that A owns B.
        if (leftHasThread != leftHasTool && rightHasThread != rightHasTool &&
            leftHasThread != rightHasThread)
            return false;

        // An ownerless legacy report may be enriched, and a full tuple may enrich a
        // matching partial tuple without inventing a relationship between two IDs.
        return true;
    }

    private static bool CompatibleOptionalIdentity(string? left, string? right) =>
        string.IsNullOrWhiteSpace(left) ||
        string.IsNullOrWhiteSpace(right) ||
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string CanonicalReportPath(string path) =>
        path.Trim().Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    private static T? MinNullable<T>(T? left, T? right) where T : struct, IComparable<T> {
        if (!left.HasValue)
            return right;
        if (!right.HasValue)
            return left;
        return left.Value.CompareTo(right.Value) <= 0 ? left : right;
    }

    private static IReadOnlyList<CapturedFileEdit>? NormalizeCapturedEdits(
        IReadOnlyList<CapturedFileEdit>? edits) {
        if (edits is not { Count: > 0 })
            return null;

        var normalized = edits
            .Where(edit => !string.IsNullOrWhiteSpace(edit.Path) &&
                           !string.IsNullOrWhiteSpace(edit.UnifiedDiff))
            .Select(edit => edit with {
                Path = edit.Path.Trim(),
                UnifiedDiff = edit.UnifiedDiff.ReplaceLineEndings("\n").TrimEnd()
            })
            .ToArray();
        return normalized.Length > 0 ? normalized : null;
    }

    private static TranscriptThoughtRecord NormalizeThought(TranscriptThoughtRecord thought) {
        return new TranscriptThoughtRecord(
            string.IsNullOrWhiteSpace(thought.Speaker)
                ? "Coordinator"
                : thought.Speaker.Trim(),
            thought.Text.Trim(),
            thought.Placement) {
            Sequence = NormalizeSequence(thought.Sequence)
        };
    }

    private TranscriptThreadRecord NormalizeThread(TranscriptThreadRecord thread, DateTimeOffset now) {
        var turns = CollapseDuplicateTurns(thread.Turns
            .Select(turn => NormalizeTurn(turn, now, thread.StatusText, thread.CompletedAt))
            .ToArray(), $"agent:{thread.ThreadId}")
            .OrderBy(turn => turn.StartedAt)
            .ThenBy(turn => turn.Timestamp)
            .ToArray();

        var startedAt = thread.StartedAt.ToUniversalTime();
        var completedAt = thread.CompletedAt?.ToUniversalTime();

        return new TranscriptThreadRecord(
            string.IsNullOrWhiteSpace(thread.ThreadId)
                ? Guid.NewGuid().ToString("N")
                : thread.ThreadId.Trim(),
            string.IsNullOrWhiteSpace(thread.Title)
                ? "Background Agent"
                : thread.Title.Trim(),
            NormalizeSingleLine(thread.AgentId),
            NormalizeSingleLine(thread.ToolCallId),
            NormalizeSingleLine(thread.AgentName),
            NormalizeSingleLine(thread.AgentDisplayName),
            NormalizeMultiline(thread.AgentDescription),
            NormalizeSingleLine(thread.AgentType),
            NormalizeSingleLine(thread.AgentCardKey),
            NormalizeMultiline(thread.Prompt),
            NormalizeMultilineTrimEnd(thread.LatestResponse),
            NormalizeMultilineTrimEnd(thread.LastCoordinatorAnnouncedResponse),
            NormalizeSingleLine(thread.LatestIntent),
            NormalizeRecentActivity(thread.RecentActivity),
            NormalizeMultiline(thread.ErrorText),
            string.IsNullOrWhiteSpace(thread.StatusText) ? string.Empty : thread.StatusText.Trim(),
            string.IsNullOrWhiteSpace(thread.DetailText) ? string.Empty : thread.DetailText.Trim(),
            startedAt,
            completedAt,
            turns,
            NormalizeSingleLine(thread.OriginAgentDisplayName),
            NormalizeSingleLine(thread.OriginParentToolCallId),
            thread.WasObservedAsBackgroundTask == true ? true : null,
            thread.RosterIdentityVerified,
            NormalizeSingleLine(thread.AssignedPlanTaskId),
            NormalizeSingleLine(thread.CompletionFooterProfileAlias),
            NormalizeSingleLine(thread.PlanId),
            NormalizeSingleLine(thread.PlanWorkItemKind),
            NormalizeSingleLine(thread.PlanWorkItemId),
            thread.SuppressCoordinatorPromotion == true ? true : null,
            NormalizeSingleLine(thread.InternalPlanProtocolSourceTag));
    }

    private static int? NormalizeSequence(int? sequence) {
        return sequence is > 0 ? sequence : null;
    }

    private static ToolTranscriptDescriptor NormalizeDescriptor(ToolTranscriptDescriptor descriptor) {
        return new ToolTranscriptDescriptor(
            descriptor.ToolName.Trim(),
            descriptor.Description?.Trim(),
            descriptor.Command?.Trim(),
            descriptor.Path?.Trim(),
            descriptor.Intent?.Trim(),
            descriptor.Skill?.Trim(),
            descriptor.DisplayText?.Trim());
    }

    private static string? NormalizePromptDraft(string? promptDraft) {
        return promptDraft is null
            ? null
            : promptDraft.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static string? NormalizeMultiline(string? value) {
        return string.IsNullOrWhiteSpace(value)
            ? null
            : value.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
    }

    private static string? NormalizeMultilineTrimEnd(string? value) {
        return string.IsNullOrWhiteSpace(value)
            ? null
            : value.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
    }

    private static string? NormalizeSingleLine(string? value) {
        return string.IsNullOrWhiteSpace(value)
            ? null
            : value.Trim();
    }

    private static IReadOnlyList<string> NormalizePromptHistory(IReadOnlyList<string>? promptHistory) {
        if (promptHistory is null)
            return Array.Empty<string>();

        return promptHistory
            .Where(entry => !string.IsNullOrWhiteSpace(entry))
            .Select(entry => entry.Replace("\r\n", "\n").Replace('\r', '\n').Trim())
            .ToArray();
    }

    private static IReadOnlyList<string> NormalizeRecentSessionIds(
        IReadOnlyList<string>? recentSessionIds,
        string? currentSessionId) {
        var deduped = new LinkedList<string>();

        if (!string.IsNullOrWhiteSpace(currentSessionId))
            deduped.AddLast(currentSessionId.Trim());

        if (recentSessionIds is not null) {
            foreach (var entry in recentSessionIds) {
                if (string.IsNullOrWhiteSpace(entry))
                    continue;

                var normalized = entry.Trim();
                if (deduped.Contains(normalized))
                    continue;

                deduped.AddLast(normalized);
            }
        }

        return deduped.ToArray();
    }

    private static IReadOnlyList<string> NormalizeRecentActivity(IReadOnlyList<string>? recentActivity) {
        if (recentActivity is null)
            return Array.Empty<string>();

        return recentActivity
            .Where(entry => !string.IsNullOrWhiteSpace(entry))
            .Select(entry => entry.Trim())
            .ToArray();
    }

    private string GetConversationPath(string normalizedWorkspace, string stableWorkstreamId) {
        return Path.Combine(GetWorkstreamDirectory(normalizedWorkspace, stableWorkstreamId), "conversation.json");
    }

    private string GetConversationChangesPath(string normalizedWorkspace, string stableWorkstreamId) {
        return Path.Combine(GetWorkstreamDirectory(normalizedWorkspace, stableWorkstreamId), "conversation.changes.jsonl");
    }

    private string GetLegacyConversationPath(string normalizedWorkspace) {
        return Path.Combine(GetWorkspaceStateDirectoryCore(normalizedWorkspace), "conversation.json");
    }

    private string GetWorkstreamDirectory(string normalizedWorkspace, string stableWorkstreamId) {
        ValidateWorkstreamId(stableWorkstreamId);
        return Path.Combine(GetWorkstreamsRootDirectory(normalizedWorkspace), stableWorkstreamId);
    }

    private string GetWorkstreamsRootDirectory(string normalizedWorkspace) {
        return Path.Combine(GetWorkspaceStateDirectoryCore(normalizedWorkspace), "workstreams");
    }

    private string GetWorkstreamIndexPath(string normalizedWorkspace) {
        return Path.Combine(GetWorkstreamsRootDirectory(normalizedWorkspace), "index.json");
    }

    private string GetMigrationMarkerPath(string normalizedWorkspace) {
        return Path.Combine(GetWorkstreamsRootDirectory(normalizedWorkspace), "migration.json");
    }

    private string GetStagedIndexPath(string normalizedWorkspace) =>
        Path.Combine(GetWorkstreamsRootDirectory(normalizedWorkspace), "index.staged.json");

    /// <summary>
    /// Returns the per-workspace state directory for the given workspace folder path.
    /// The directory is the same one used by <see cref="Load"/> and <see cref="Save"/>.
    /// </summary>
    internal string GetWorkspaceStateDirectory(string workspaceFolder) {
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        return GetWorkspaceStateDirectoryCore(normalized);
    }

    internal string GetWorkstreamStateDirectory(string workspaceFolder, string stableWorkstreamId) {
        var normalized = NormalizeWorkspaceFolder(workspaceFolder);
        return GetWorkstreamDirectory(normalized, stableWorkstreamId);
    }

    private string GetWorkspaceStateDirectoryCore(string normalizedWorkspace) {
        var directoryName = BuildWorkspaceDirectoryName(normalizedWorkspace);
        return Path.Combine(_rootDirectory, directoryName);
    }

    private static string BuildWorkspaceDirectoryName(string normalizedWorkspace) {
        var name = Path.GetFileName(normalizedWorkspace);
        if (string.IsNullOrWhiteSpace(name))
            name = "workspace";

        var sanitized = new string(
            name.Select(character => char.IsLetterOrDigit(character) ? character : '-')
                .ToArray())
            .Trim('-');

        if (string.IsNullOrWhiteSpace(sanitized))
            sanitized = "workspace";

        var hash = ComputeHash(normalizedWorkspace);
        return $"{sanitized}-{hash[..12]}";
    }

    private static string ComputeHash(string value) {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var builder = new StringBuilder(bytes.Length * 2);

        foreach (var valueByte in bytes)
            builder.Append(valueByte.ToString("x2"));

        return builder.ToString();
    }

    private static string NormalizeWorkspaceFolder(string workspaceFolder) {
        WorkstreamReviewSession.ThrowIfWorkspaceForbidden(workspaceFolder);
        var result = WorkspacePaths.NormalizeFolder(workspaceFolder);
        if (result == string.Empty)
            throw new ArgumentException("Workspace folder cannot be empty.", nameof(workspaceFolder));
        return result;
    }

    private static MutexLease AcquireMutex(string normalizedWorkspace) {
        var hash = ComputeHash(normalizedWorkspace);
        return MutexLease.Acquire($@"Local\SquadDash.WorkspaceConversation.{hash[..24]}");
    }
}

internal sealed record WorkstreamDescriptor(
    string StableId,
    string DisplayName,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset LastViewedAt,
    string? LastKnownCoordinatorSessionId);

internal sealed record WorkstreamDeletionTombstone(
    string StableId,
    DateTimeOffset DeletedAt);

internal sealed record WorkstreamIndexState(
    int SchemaVersion,
    string DefaultWorkstreamId,
    IReadOnlyList<WorkstreamDescriptor> Workstreams,
    DateTimeOffset MigrationCompletedAt,
    string? ActiveWorkstreamId,
    string? RunningWorkstreamIdentity,
    string? LastRunWorkstreamIdentity,
    IReadOnlyList<WorkstreamDeletionTombstone>? DeletedWorkstreams = null) {
    [JsonIgnore]
    public IReadOnlyList<WorkstreamDeletionTombstone> Tombstones => DeletedWorkstreams ?? [];
    public WorkspaceQueueState Queue { get; init; } = WorkspaceQueueState.Empty;
}

internal sealed record WorkspaceQueueState(
    IReadOnlyList<QueuedPromptEntry> Entries,
    bool? RightmostHeld = null,
    QueueRecoveryHoldState? RecoveryHold = null,
    DateTimeOffset? LastChangedAt = null,
    int? ActiveTabIndex = null,
    bool? StopPauseAwaitingResponse = null,
    int? DayCounter = null,
    string? CounterDate = null) {
    public static WorkspaceQueueState Empty { get; } = new([]);
}

internal sealed record WorkstreamMigrationMarker(
    int TargetSchemaVersion,
    string Stage,
    string DefaultWorkstreamId,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt);

internal sealed record WorkspaceConversationState(
    string? SessionId,
    DateTimeOffset? SessionUpdatedAt,
    string? PromptDraft,
    IReadOnlyList<string> PromptHistory,
    IReadOnlyList<TranscriptTurnRecord> Turns,
    IReadOnlyList<TranscriptThreadRecord>? Threads = null,
    IReadOnlyList<string>? RecentSessionIds = null,
    DateTimeOffset? ClearedAt = null) {
    public int SchemaVersion { get; init; }
    public string? WorkstreamStableId { get; init; }
    public string? WorkstreamDisplayName { get; init; }
    public string? CoordinatorSessionIdentity { get; init; }
    public string? ProviderSessionIdentity { get; init; }
    public string? ContextBoundaryId { get; init; }
    public DateTimeOffset? ContextBoundaryOriginAt { get; init; }
    public int? CompletedCoordinatorTurnCount { get; init; }
    public IReadOnlyList<Guid>? CompletedCoordinatorTurnIds { get; init; }
    public IReadOnlyList<InactiveSecondaryPaneState>? InactiveSecondaryPanes { get; init; }
    public IReadOnlyList<FollowUpAttachmentDto>? PromptDraftAttachments { get; init; }
    public string? HistoryDraft { get; init; }
    public IReadOnlyList<FollowUpAttachmentDto>? HistoryDraftAttachments { get; init; }
    public DateTimeOffset? LastViewedAt { get; init; }
    public string? RunningWorkstreamIdentity { get; init; }
    public string? LastRunWorkstreamIdentity { get; init; }

    public int? PromptDraftCaretIndex { get; init; }
    public int? PromptDraftSelectionStart { get; init; }
    public int? PromptDraftSelectionLength { get; init; }
    /// <summary>UTC time at which the most recent coordinator prompt was force-stopped by the user.</summary>
    public DateTimeOffset? ForceStoppedPromptAt { get; init; }
    /// <summary>Repository HEAD captured when <see cref="ForceStoppedPromptAt"/> was recorded.</summary>
    public string? ForceStoppedPromptHeadCommit { get; init; }
    /// <summary>Legacy: plain-text list (no dictation flag). Kept for backward-compatible deserialization only.</summary>
    public IReadOnlyList<string>? QueuedPrompts { get; init; }
    /// <summary>Current format: preserves dictation flag per item. Takes precedence over <see cref="QueuedPrompts"/>.</summary>
    public IReadOnlyList<QueuedPromptEntry>? QueuedPromptEntries { get; init; }
    /// <summary>When true, the queue was shut down with the rightmost (first-to-dispatch) tab held for editing. Restore that hold on next launch.</summary>
    public bool? QueueRightmostHeld { get; init; }
    /// <summary>
    /// Host-owned plan-recovery hold. Unlike the user's queue pause preference, this hold is
    /// scoped to a plan/task and is released only by a matching successful recovery action.
    /// </summary>
    public QueueRecoveryHoldState? QueueRecoveryHold { get; init; }
    /// <summary>
    /// Host-owned queue pause introduced by Stop. Kept separate from the user's manual
    /// pause preference so it can survive a restart and end after the corrective response.
    /// </summary>
    public bool? QueueStopPauseAwaitingResponse { get; init; }
    /// <summary>UTC timestamp for the last persisted queue-state change, including enqueue, dequeue, hold, and restored-tab state changes.</summary>
    public DateTimeOffset? QueueLastChangedAt { get; init; }
    /// <summary>Zero-based index of the active queued-tab at last shutdown. Null when the main draft tab was active.</summary>
    public int? QueueActiveTabIndex { get; init; }
    /// <summary>The last queue number assigned for <see cref="QueueCounterDate"/>. Persisted so numbering continues across sessions within the same day.</summary>
    public int? QueueDayCounter { get; init; }
    /// <summary>Local date (yyyy-MM-dd) for which <see cref="QueueDayCounter"/> was last incremented. Null means counter is stale.</summary>
    public string? QueueCounterDate { get; init; }
    /// <summary>When true, the loop was paused waiting to dequeue prompts at last shutdown. Auto-resumes after queue drains on next launch.</summary>
    public bool? LoopQueuedToDequeue { get; init; }
    public LoopMode? LoopMode { get; init; }
    public bool? LoopContinuousContext { get; init; }
    /// <summary>
    /// Group ID for a plan currently owned by the dedicated Executing Plan loop.
    /// Persisted so queue pauses and process restarts cannot resume through the selected
    /// general-purpose loop with an empty task filter.
    /// </summary>
    public string? ActiveExecutingPlanGroupId { get; init; }
    /// <summary>
    /// Immutable identity of the loop that may resume after a queue pause or process restart.
    /// This is deliberately separate from the mutable Tasks-panel filter and selected loop UI.
    /// </summary>
    public ActiveLoopExecutionState? ActiveLoopExecution { get; init; }
    /// <summary>
    /// A non-plan loop deliberately held after a normal close. It is never an automatic
    /// startup claim; the transcript must offer the user an explicit Resume Loop action.
    /// </summary>
    public ActiveLoopExecutionState? PendingManualLoopResume { get; init; }
    /// <summary>
    /// Structured plan continuation awaiting a confirmed runner start. This survives process
    /// restarts and is cleared only after the matching plan publishes a new start boundary.
    /// </summary>
    public PendingPlanContinuationState? PendingPlanContinuation { get; init; }
    /// <summary>
    /// Queue-scoped correlation for an accepted-plan revision prompt. This preserves bounded
    /// repair attempts and host-captured approval origin across restart without allowing another
    /// queue item to inherit them.
    /// </summary>
    public IReadOnlyList<PendingPlanRevisionWorkflowState>? PendingPlanRevisionWorkflows { get; init; }
    /// <summary>
    /// The most recent accepted-plan revision candidate that exhausted automatic schema repair.
    /// Retained so the UI can explain the distinct failure and offer deterministic resubmission
    /// while the durable plan is still at the candidate's base revision.
    /// </summary>
    public RejectedPlanRevisionRecoveryState? RejectedPlanRevisionRecovery { get; init; }
    /// <summary>
    /// Rejected accepted-plan revisions keyed by plan. Multiple plans may independently exhaust
    /// bounded repair without one recovery card overwriting another.
    /// </summary>
    public IReadOnlyList<RejectedPlanRevisionRecoveryState>? RejectedPlanRevisionRecoveries { get; init; }
    /// <summary>Sim response for the active-draft tab set by /test-queue $ActiveDraft$. Null when not in sim mode.</summary>
    public string? ActiveDraftSimResponse { get; init; }
    /// <summary>Delay in seconds for the active-draft sim entry. Only meaningful when ActiveDraftSimResponse is non-null.</summary>
    public int? ActiveDraftSimDelaySeconds { get; init; }

    public static WorkspaceConversationState Empty { get; } =
        new(
            null,
            null,
            null,
            Array.Empty<string>(),
            Array.Empty<TranscriptTurnRecord>(),
            Array.Empty<TranscriptThreadRecord>(),
            Array.Empty<string>());

    public IReadOnlyList<TranscriptThreadRecord> GetThreads() => Threads ?? Array.Empty<TranscriptThreadRecord>();

    public IReadOnlyList<string> GetRecentSessionIds() => RecentSessionIds ?? Array.Empty<string>();
}

/// <summary>
/// Persisted repair result that survives process restart. Scoped to a specific
/// workspace, plan group, revision, and execution attempt.
/// </summary>
internal sealed record PendingRepairResult(
    string GroupId,
    string Revision,
    string TaskId,
    string? AttemptId,
    string? ResultJson,
    string? ErrorText,
    IReadOnlyList<DecomposeStepResultViolation>? Violations = null)
{
    internal bool Matches(string groupId, string revision, string? attemptId)
    {
        return string.Equals(GroupId, groupId, StringComparison.Ordinal) &&
               string.Equals(Revision, revision, StringComparison.Ordinal) &&
               (AttemptId is null || string.Equals(AttemptId, attemptId, StringComparison.Ordinal));
    }
}

internal sealed record AssessedRecoveryContinuationState(
    string PlanId,
    string TaskId,
    string Summary,
    IReadOnlyList<string> RemainingWork);

/// <summary>
/// Durable, workspace-scoped lease for dispatching recovery against an exact repository
/// snapshot. It can carry task-owned uncommitted paths or a baseline-only assertion that all
/// dirty paths predate the task. The lease remains until its focused task context is journaled,
/// so application restarts cannot silently discard or reinterpret it.
/// </summary>
internal sealed record PlanRecoveryContinuationState(
    string PlanId,
    string Revision,
    string TaskId,
    PlanRecoveryRepositorySnapshot RepositorySnapshot,
    IReadOnlyList<string> PreservedPaths,
    bool BaselineOnly = false)
{
    internal static PlanRecoveryContinuationState? Normalize(
        PlanRecoveryContinuationState? state,
        string? activePlanId,
        string? activeRevision)
    {
        if (state is null ||
            !string.Equals(state.PlanId, activePlanId, StringComparison.Ordinal) ||
            !string.Equals(state.Revision, activeRevision, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(state.TaskId) ||
            string.IsNullOrWhiteSpace(state.RepositorySnapshot?.HeadCommit) ||
            string.IsNullOrWhiteSpace(state.RepositorySnapshot.Fingerprint))
            return null;

        var paths = (state.PreservedPaths ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim().Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (paths.Length == 0 && !state.BaselineOnly)
            return null;

        return state with
        {
            PlanId = state.PlanId.Trim(),
            Revision = state.Revision.Trim(),
            TaskId = state.TaskId.Trim(),
            RepositorySnapshot = state.RepositorySnapshot with
            {
                HeadCommit = state.RepositorySnapshot.HeadCommit.Trim(),
                Fingerprint = state.RepositorySnapshot.Fingerprint.Trim(),
            },
            PreservedPaths = paths,
            BaselineOnly = paths.Length == 0,
        };
    }
}

internal sealed record ActiveLoopExecutionState(
    string LoopPath,
    string FilterText,
    string? DecomposeGroupId = null,
    string? DecomposeRevision = null,
    PlanExecutionAttemptState? PlanExecutionAttempt = null,
    IReadOnlyList<PlanExecutionAttemptState>? PreviousPlanExecutionAttempts = null,
    int LastCompletedIteration = 0,
    string? RecoveryTaskId = null,
    string? RecoveryAttemptId = null,
    int RepairRequestCount = 0,
    int FreshAttemptCount = 0,
    string? TaskBaselineCommit = null,
    PendingRepairResult? PendingRepairResult = null,
    string? ActiveValidationId = null,
    int ValidationRepairCount = 0,
    string? ValidationRepairReason = null,
    int ValidationProviderRetryCount = 0,
    string? ValidationProviderFailureReason = null,
    [property: JsonPropertyName("pendingTaskScrutiny")] PendingTaskVerification? PendingTaskVerification = null,
    [property: JsonPropertyName("activeScrutinyTaskId")] string? ActiveVerificationTaskId = null,
    [property: JsonPropertyName("scrutinyReworkCount")] int VerificationReworkCount = 0,
    [property: JsonPropertyName("scrutinyReworkInstructions")] string? VerificationReworkInstructions = null,
    [property: JsonPropertyName("scrutinyEnvelopeRepairCount")] int VerificationEnvelopeRepairCount = 0,
    AssessedRecoveryContinuationState? AssessedRecoveryContinuation = null,
    PlanRecoveryContinuationState? RecoveryContinuation = null,
    string? PendingDecomposeRevision = null,
    PlanBranchLease? BranchLease = null,
    string? PendingInboxLinkRepairError = null,
    string? PendingInboxDeliveryRawResponse = null,
    DateTimeOffset? RestartCheckpointRequestedAt = null,
    string? WorkstreamStableId = null,
    [property: JsonPropertyName("scrutinyRepairKind")] string? VerificationRepairKind = null)
{
    internal bool IsExecutingPlan => !string.IsNullOrWhiteSpace(DecomposeGroupId);

    internal static ActiveLoopExecutionState? Normalize(ActiveLoopExecutionState? state)
    {
        if (state is null)
            return null;

        var loopPath = state.LoopPath?.Trim() ?? string.Empty;
        var filter = state.FilterText?.Trim() ?? string.Empty;
        var groupId = string.IsNullOrWhiteSpace(state.DecomposeGroupId)
            ? null
            : state.DecomposeGroupId.Trim();
        var revision = string.IsNullOrWhiteSpace(state.DecomposeRevision)
            ? null
            : state.DecomposeRevision.Trim();
        var pendingRevision = string.IsNullOrWhiteSpace(state.PendingDecomposeRevision)
            ? null
            : state.PendingDecomposeRevision.Trim();
        if (string.Equals(pendingRevision, revision, StringComparison.Ordinal))
            pendingRevision = null;
        var attempt = state.PlanExecutionAttempt;
        if (attempt is not null &&
            (!string.Equals(attempt.PlanId, groupId, StringComparison.Ordinal) ||
             !string.Equals(attempt.Revision, revision, StringComparison.Ordinal) ||
             string.IsNullOrWhiteSpace(attempt.AttemptId) ||
             (attempt.Assignments is not { Count: > 0 } && !attempt.AllowsGenericPrimary)))
            attempt = null;
        if (loopPath.Length == 0 && groupId is null)
            return null;

        var previousAttempts = (state.PreviousPlanExecutionAttempts ?? [])
            .Where(previous =>
                string.Equals(previous.PlanId, groupId, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(previous.AttemptId))
            .GroupBy(previous => previous.AttemptId, StringComparer.Ordinal)
            .Select(group => group.Last())
            .TakeLast(20)
            .ToArray();
        var recoveryTaskId = string.IsNullOrWhiteSpace(state.RecoveryTaskId)
            ? null
            : state.RecoveryTaskId.Trim();
        var recoveryAttemptId = string.IsNullOrWhiteSpace(state.RecoveryAttemptId)
            ? null
            : state.RecoveryAttemptId.Trim();
        var taskBaselineCommit = string.IsNullOrWhiteSpace(state.TaskBaselineCommit)
            ? null
            : state.TaskBaselineCommit.Trim();
        var branchLease = state.BranchLease;
        if (branchLease is not null)
        {
            branchLease = !string.Equals(branchLease.PlanId, groupId, StringComparison.Ordinal) ||
                          !string.Equals(branchLease.Revision, revision, StringComparison.Ordinal) ||
                          string.IsNullOrWhiteSpace(branchLease.CanonicalBranch) ||
                          string.IsNullOrWhiteSpace(branchLease.BaselineCommit)
                ? null
                : branchLease with
                {
                    CanonicalBranch = branchLease.CanonicalBranch.Trim(),
                    BaselineCommit = branchLease.BaselineCommit.Trim(),
                };
        }

        // Validate PendingRepairResult scope — discard if group/revision mismatch
        var pendingResult = state.PendingRepairResult;
        if (pendingResult is not null &&
            (!string.Equals(pendingResult.GroupId, groupId, StringComparison.Ordinal) ||
             !string.Equals(pendingResult.Revision, revision, StringComparison.Ordinal)))
            pendingResult = null;

        var activeValidationId = string.IsNullOrWhiteSpace(state.ActiveValidationId)
            ? null
            : state.ActiveValidationId.Trim();
        var validationRepairReason = string.IsNullOrWhiteSpace(state.ValidationRepairReason)
            ? null
            : state.ValidationRepairReason.Trim();
        var validationProviderFailureReason = string.IsNullOrWhiteSpace(state.ValidationProviderFailureReason)
            ? null
            : state.ValidationProviderFailureReason.Trim();
        var activeVerificationTaskId = string.IsNullOrWhiteSpace(state.ActiveVerificationTaskId)
            ? null
            : state.ActiveVerificationTaskId.Trim();
        var pendingVerification = state.PendingTaskVerification;
        if (pendingVerification is not null &&
            (!string.Equals(pendingVerification.PlanId, groupId, StringComparison.Ordinal) ||
             !string.Equals(pendingVerification.Revision, revision, StringComparison.Ordinal)))
            pendingVerification = null;
        if (activeVerificationTaskId is null ||
            pendingVerification is null ||
            !string.Equals(
                activeVerificationTaskId,
                pendingVerification.TaskId,
                StringComparison.Ordinal))
            activeVerificationTaskId = null;
        var assessedRecovery = state.AssessedRecoveryContinuation;
        if (assessedRecovery is not null)
        {
            var remainingWork = (assessedRecovery.RemainingWork ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            assessedRecovery = !string.Equals(assessedRecovery.PlanId, groupId, StringComparison.Ordinal) ||
                               string.IsNullOrWhiteSpace(assessedRecovery.TaskId) ||
                               string.IsNullOrWhiteSpace(assessedRecovery.Summary) ||
                               remainingWork.Length == 0
                ? null
                : assessedRecovery with
                {
                    TaskId = assessedRecovery.TaskId.Trim(),
                    Summary = assessedRecovery.Summary.Trim(),
                    RemainingWork = remainingWork,
                };
        }
        var recoveryContinuation = PlanRecoveryContinuationState.Normalize(
            state.RecoveryContinuation,
            groupId,
            revision);
        var verificationRepairCount = activeVerificationTaskId is null
            ? 0
            : Math.Max(0, state.VerificationEnvelopeRepairCount);
        var verificationRepairKind = verificationRepairCount > 0
            ? PlanTaskVerificationRepairState.NormalizeKind(state.VerificationRepairKind)
            : null;

        return new ActiveLoopExecutionState(
            loopPath,
            filter,
            groupId,
            revision,
            attempt,
            previousAttempts,
            Math.Max(0, state.LastCompletedIteration),
            recoveryTaskId,
            recoveryAttemptId,
            Math.Max(0, state.RepairRequestCount),
            Math.Max(0, state.FreshAttemptCount),
            taskBaselineCommit,
            pendingResult,
            activeValidationId,
            Math.Max(0, state.ValidationRepairCount),
            validationRepairReason,
            Math.Max(0, state.ValidationProviderRetryCount),
            validationProviderFailureReason,
            pendingVerification,
            activeVerificationTaskId,
            Math.Max(0, state.VerificationReworkCount),
            string.IsNullOrWhiteSpace(state.VerificationReworkInstructions)
                ? null
                : state.VerificationReworkInstructions.Trim(),
            verificationRepairCount,
            assessedRecovery,
            recoveryContinuation,
            pendingRevision,
            branchLease,
            string.IsNullOrWhiteSpace(state.PendingInboxLinkRepairError)
                ? null
                : state.PendingInboxLinkRepairError.Trim(),
            string.IsNullOrWhiteSpace(state.PendingInboxDeliveryRawResponse)
                ? null
                : state.PendingInboxDeliveryRawResponse,
            state.RestartCheckpointRequestedAt?.ToUniversalTime(),
            VerificationRepairKind: verificationRepairKind);
    }
}

internal sealed record PendingTaskVerification(
    string PlanId,
    string TaskId,
    string Revision,
    string CandidateResultJson,
    string BaselineCommit,
    IReadOnlyList<string> ChangedFiles,
    DateTimeOffset SubmittedAt);

internal sealed record QueuedPromptEntry(
    string Text,
    bool IsDictated,
    bool IsSystemInjected = false,
    IReadOnlyList<FollowUpAttachmentDto>? Attachments = null,
    bool IsSimEntry = false,
    string? SimResponse = null,
    int SimDelaySeconds = 0,
    int QueueNumber = 0,
    string? SourceTag = null,
    bool IsLocked = false,
    string? DisplayLabel = null,
    string? ReadOnlyDisplayText = null,
    int CaretIndex = 0,
    int SelectionStart = 0,
    int SelectionLength = 0,
    bool IsEditing = false,
    string? TargetWorkstreamStableId = null,
    string? HoldReason = null,
    bool IsHeld = false,
    string? SourceQueueItemId = null,
    string? TargetPlanId = null,
    string? DispatchError = null);

internal sealed record InactiveSecondaryPaneState(
    string PaneId,
    int Order,
    string? Layout = null,
    double? ScrollOffset = null,
    int? SelectionStart = null,
    int? SelectionLength = null,
    string? ThreadId = null,
    double? HorizontalScrollOffset = null,
    bool IsSelected = false);

internal enum TranscriptThoughtPlacement {
    BeforeTools,
    AfterTools
}

/// <summary>References a saved agent report file that should be rendered as a link
/// immediately after the coordinator turn it is attached to.</summary>
internal sealed record AgentReportInfo(
    string AgentLabel,
    string ReportPath,
    int? Sequence = null,
    DateTimeOffset? OccurredAt = null,
    string? ThreadId = null,
    string? ToolCallId = null);

internal sealed record TranscriptTurnRecord(
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string Prompt,
    string ThinkingText,
    string ResponseText,
    bool ThinkingCollapsed,
    IReadOnlyList<TranscriptToolRecord> Tools,
    IReadOnlyList<TranscriptThoughtRecord>? Thoughts = null,
    IReadOnlyList<TranscriptResponseSegmentRecord>? ResponseSegments = null,
    IReadOnlyList<TranscriptHostNoticeRecord>? HostNotices = null) {

    /// <summary>Stable identity used by transcript materialization. Legacy records may
    /// omit it and are assigned a deterministic per-load key.</summary>
    public Guid? MaterializationId { get; init; }

    public DateTimeOffset Timestamp => CompletedAt ?? StartedAt;
    public int? ToolsSuppressedCount { get; init; }
    public string? PlanId { get; init; }
    public string? PlanWorkItemKind { get; init; }
    public string? PlanWorkItemId { get; init; }
    /// <summary>Agent report links to render immediately after this turn.</summary>
    public IReadOnlyList<AgentReportInfo>? AgentReports { get; init; }
    public IReadOnlyList<TranscriptCommentaryRecord>? CommentarySegments { get; init; }

    // ── Session boundary marker ────────────────────────────────────────────────
    /// <summary>
    /// When <c>true</c> this record is a session-gap marker, not a real AI turn.
    /// It is rendered as a diagonal-stripe separator in the coordinator transcript.
    /// All other turn fields are unused/empty when this is <c>true</c>.
    /// </summary>
    public bool IsSessionBoundary { get; init; }
    /// <summary>UTC time of the previous session's shutdown that this boundary marks.</summary>
    public DateTimeOffset? SessionBoundaryShutdownTime { get; init; }
    /// <summary>How long the application was offline before this session started.</summary>
    public TimeSpan? SessionBoundaryOfflineDuration { get; init; }
    /// <summary>UTC time when this session started (i.e. when the boundary was created).</summary>
    public DateTimeOffset? SessionBoundaryStartupTime { get; init; }
    /// <summary>SquadDash version string (e.g. "1.0.0.1105") recorded at startup time.</summary>
    public string? SessionBoundaryAppVersion { get; init; }

    /// <summary>
    /// When <c>true</c>, this turn was auto-injected by the system (e.g. silent-completion
    /// watchdog follow-up) and was not typed by the user.  The transcript renders a compact
    /// "↩ Following up…" notice instead of the user name and full prompt text.
    /// </summary>
    public bool IsSystemInjected { get; init; }
    public bool? CountsTowardsContextPressure { get; init; }

    /// <summary>
    /// When <c>true</c>, this turn was injected by a guided tour step and is not a real
    /// AI response. It must never be persisted or included in AI conversation context.
    /// </summary>
    public bool IsTourInjected { get; init; }

    /// <summary>
    /// When <c>true</c>, this turn was injected by SquadDash to ask the user what they want
    /// to build (new-project onboarding flow). It is a system-injected display-only turn;
    /// the scanner uses this tag — not the text — to detect the "waiting for answer" state.
    /// </summary>
    public bool IsNewProjectOnboarding { get; init; }

    public IReadOnlyList<TranscriptThoughtRecord> GetThoughts() {
        if (Thoughts is { Count: > 0 })
            return Thoughts;

        if (string.IsNullOrWhiteSpace(ThinkingText))
            return Array.Empty<TranscriptThoughtRecord>();

        return [
            new TranscriptThoughtRecord(
                "Coordinator",
                ThinkingText.Trim(),
                TranscriptThoughtPlacement.BeforeTools)
        ];
    }

    public IReadOnlyList<TranscriptResponseSegmentRecord> GetResponseSegments() {
        if (ResponseSegments is { Count: > 0 })
            return ResponseSegments;

        if (string.IsNullOrWhiteSpace(ResponseText))
            return Array.Empty<TranscriptResponseSegmentRecord>();

        return [new TranscriptResponseSegmentRecord(ResponseText.TrimEnd())];
    }

    public IReadOnlyList<TranscriptHostNoticeRecord> GetHostNotices() =>
        HostNotices is { Count: > 0 }
            ? HostNotices
            : Array.Empty<TranscriptHostNoticeRecord>();

    public IReadOnlyList<TranscriptCommentaryRecord> GetCommentarySegments() =>
        CommentarySegments is { Count: > 0 }
            ? CommentarySegments
            : Array.Empty<TranscriptCommentaryRecord>();
}

internal static class TranscriptTurnIdentity {
    internal static bool AreSame(TranscriptTurnRecord left, TranscriptTurnRecord right) {
        if (left.IsSessionBoundary || right.IsSessionBoundary)
            return false;
        if (left.MaterializationId is { } leftId && right.MaterializationId is { } rightId)
            return leftId == rightId;
        return SameLegacyIdentity(left.StartedAt, left.Prompt, right.StartedAt, right.Prompt);
    }

    internal static bool AreSame(
        TranscriptTurnRecord record,
        Guid materializationId,
        DateTimeOffset startedAt,
        string prompt) {
        if (record.IsSessionBoundary)
            return false;
        if (record.MaterializationId is { } recordId)
            return recordId == materializationId;
        return SameLegacyIdentity(record.StartedAt, record.Prompt, startedAt, prompt);
    }

    internal static bool AreSameLegacy(TranscriptTurnRecord left, TranscriptTurnRecord right) =>
        !left.IsSessionBoundary &&
        !right.IsSessionBoundary &&
        SameLegacyIdentity(left.StartedAt, left.Prompt, right.StartedAt, right.Prompt);

    private static bool SameLegacyIdentity(
        DateTimeOffset leftStartedAt,
        string? leftPrompt,
        DateTimeOffset rightStartedAt,
        string? rightPrompt) =>
        leftStartedAt.ToUniversalTime() == rightStartedAt.ToUniversalTime() &&
        string.Equals(
            NormalizePrompt(leftPrompt),
            NormalizePrompt(rightPrompt),
            StringComparison.Ordinal);

    private static string NormalizePrompt(string? prompt) => prompt?.Trim() ?? string.Empty;
}

internal sealed record TranscriptThoughtRecord(
    string Speaker,
    string Text,
    TranscriptThoughtPlacement Placement) {
    public int? Sequence { get; init; }
}

internal sealed record TranscriptToolRecord(
    string? ToolCallId,
    ToolTranscriptDescriptor Descriptor,
    string? ArgsJson,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    string? ProgressText,
    string? OutputText,
    string? DetailContent,
    bool IsCompleted,
    bool Success) {
    public int? ThinkingBlockSequence { get; init; }
    public IReadOnlyList<CapturedFileEdit>? CapturedEdits { get; init; }
}

internal sealed record TranscriptResponseSegmentRecord(
    string Text) {
    public int? Sequence { get; init; }
    public IReadOnlyList<TranscriptProtocolJsonBlock>? ProtocolJsonBlocks { get; init; }
}

internal sealed record TranscriptCommentaryRecord(
    string Text,
    int? Sequence,
    string? MessageId = null,
    string? Speaker = null);

internal sealed record TranscriptHostNoticeRecord(
    string Text,
    int? Sequence,
    DateTimeOffset OccurredAt);

internal sealed record TranscriptProtocolJsonBlock(
    string Marker,
    string Json);

internal sealed record TranscriptThreadRecord(
    string ThreadId,
    string Title,
    string? AgentId,
    string? ToolCallId,
    string? AgentName,
    string? AgentDisplayName,
    string? AgentDescription,
    string? AgentType,
    string? AgentCardKey,
    string? Prompt,
    string? LatestResponse,
    string? LastCoordinatorAnnouncedResponse,
    string? LatestIntent,
    IReadOnlyList<string> RecentActivity,
    string? ErrorText,
    string StatusText,
    string DetailText,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<TranscriptTurnRecord> Turns,
    string? OriginAgentDisplayName = null,
    string? OriginParentToolCallId = null,
    bool? WasObservedAsBackgroundTask = null,
    bool? RosterIdentityVerified = null,
    string? AssignedPlanTaskId = null,
    string? CompletionFooterProfileAlias = null,
    string? PlanId = null,
    string? PlanWorkItemKind = null,
    string? PlanWorkItemId = null,
    bool? SuppressCoordinatorPromotion = null,
    string? InternalPlanProtocolSourceTag = null);
