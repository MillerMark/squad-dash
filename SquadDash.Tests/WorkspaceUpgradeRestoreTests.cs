using System.Text.Json;
using LifecycleFixture = SquadDash.Tests.WorkspaceUpgradeLifecycleCharacterizationTests.LifecycleFixture;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class WorkspaceUpgradeRestoreTests
{
    private static async Task<WorkspaceUpgradePreviewApproval> Prepare(LifecycleFixture fixture)
    {
        var preview = await fixture.Service.DryRunAsync(fixture.Candidate, fixture.Project);
        Assert.That(preview.Approval, Is.Not.Null);
        Assert.That(preview.Approval!.TryApprove(fixture.Candidate, fixture.Project), Is.True);
        var result = fixture.OpenRecoveryStore().Prepare(fixture.Candidate, fixture.Project, preview.Approval);
        Assert.That(result.Prepared, Is.True, result.ErrorMessage);
        return preview.Approval;
    }

    private static string JournalPath(LifecycleFixture fixture) =>
        Directory.GetFiles(fixture.RecoveryRoot, "journal.json", SearchOption.AllDirectories).Single();

    [Test]
    public async Task PostDiff_PreservesBeforeAndAbsence_AndRepeatedRestoreIsIdempotent()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        using var operation = store.AcquireOperation(fixture.Project);
        await Prepare(fixture);
        var changed = Path.Combine(fixture.Team, "team.md");
        var removed = Path.Combine(fixture.Team, "upgrade-marker.txt");
        var added = Path.Combine(fixture.Team, "new", "created.txt");
        var sidecar = Path.Combine(fixture.Project, ".github", "agents", "squad.agent.md.local-backup");
        store.SetState(fixture.Project, "applying");
        File.WriteAllText(changed, "upgraded");
        File.Delete(removed);
        Directory.CreateDirectory(Path.GetDirectoryName(added)!);
        File.WriteAllText(added, "added");
        Directory.CreateDirectory(Path.GetDirectoryName(sidecar)!);
        File.WriteAllText(sidecar, "sidecar");
        var journal = store.CapturePostState(fixture.Project, "failed", "CLI failed");
        Assert.Multiple(() =>
        {
            Assert.That(journal.HasPostSnapshot, Is.True);
            Assert.That(journal.Preview, Is.Not.Null);
            Assert.That(journal.Preview!.Approval, Is.Null);
            Assert.That(journal.Changes.Single(c => c.AbsolutePath == changed).Kind,
                Is.EqualTo(WorkspaceUpgradeFileChangeKind.Changed));
            Assert.That(journal.Changes.Single(c => c.AbsolutePath == removed).Kind,
                Is.EqualTo(WorkspaceUpgradeFileChangeKind.Removed));
            Assert.That(journal.Changes.Single(c => c.AbsolutePath == added).Kind,
                Is.EqualTo(WorkspaceUpgradeFileChangeKind.Added));
            Assert.That(journal.Changes.Single(c => c.AbsolutePath == sidecar).Kind,
                Is.EqualTo(WorkspaceUpgradeFileChangeKind.Added));
            Assert.That(journal.Changes.Any(c => c.Kind == WorkspaceUpgradeFileChangeKind.Unchanged), Is.True);
            Assert.That(journal.Changes.Single(c => c.AbsolutePath == changed).Before.BackupRelativePath, Is.Not.Null);
        });
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = fixture.OpenRecoveryStore().Restore(fixture.Project);
            Assert.That(result.Success, Is.True, string.Join("\n", result.Errors.Concat(result.Conflicts)));
            Assert.That(result.Summary, Does.Contain("CLI package downgrade is not workspace rollback"));
            Assert.That(File.ReadAllText(changed), Is.EqualTo("# Existing team\n"));
            Assert.That(File.ReadAllText(removed), Is.EqualTo("original team\n"));
            Assert.That(File.Exists(added), Is.False);
            Assert.That(File.Exists(sidecar), Is.False);
            var restored = store.Load(fixture.Project)!;
            Assert.That(restored.State, Is.EqualTo("restored"));
            Assert.That(restored.Changes, Is.EqualTo(journal.Changes));
            Assert.That(restored.ErrorMessage, Does.Contain("CLI failed"));
        }
        Assert.That(fixture.Runner.InvocationCount, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UserEdits_AreConflicts_NotOverwritten(bool addedFile)
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        using var operation = store.AcquireOperation(fixture.Project);
        await Prepare(fixture);
        var path = Path.Combine(fixture.Team, addedFile ? "new.txt" : "team.md");
        File.WriteAllText(path, "CLI bytes");
        store.CapturePostState(fixture.Project, "failed");
        File.WriteAllText(path, "user bytes");
        var result = store.Restore(fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Conflicts, Does.Contain(path));
            Assert.That(File.ReadAllText(path), Is.EqualTo("user bytes"));
            Assert.That(store.Load(fixture.Project)!.State, Is.EqualTo("restore-conflicts"));
        });
        File.WriteAllText(path, "CLI bytes");
        Assert.That(store.Restore(fixture.Project).Success, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CorruptOrMissingBackup_BlocksAllRestoreWrites(bool missing)
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        await Prepare(fixture);
        var journal = store.Load(fixture.Project)!;
        File.WriteAllText(Path.Combine(fixture.Team, "team.md"), "CLI bytes");
        store.CapturePostState(fixture.Project, "failed");
        var backup = Path.Combine(Path.GetDirectoryName(JournalPath(fixture))!,
            journal.Manifest.First(e => e.BackupRelativePath is not null).BackupRelativePath!);
        if (missing) File.Delete(backup);
        else File.WriteAllText(backup, "corrupt");
        var before = fixture.Snapshot();
        var result = store.Restore(fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Errors, Is.Not.Empty);
            Assert.That(result.Restored, Is.Empty);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task InterruptedWithoutPostEvidence_LoadIsPassive_AndUnknownBytesConflict()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        Assert.That(store.Load(fixture.Project), Is.Null);
        Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
        await Prepare(fixture);
        var journal = store.SetState(fixture.Project, "applying");
        var path = Path.Combine(fixture.Team, "team.md");
        var added = Path.Combine(fixture.Team, "unknown-new.txt");
        File.WriteAllText(path, "unknown interrupted bytes");
        File.WriteAllText(added, "unknown added bytes");
        var serialized = File.ReadAllText(JournalPath(fixture));
        var before = fixture.Snapshot();
        var loaded = fixture.OpenRecoveryStore().Load(fixture.Project)!;
        Assert.Multiple(() =>
        {
            Assert.That(loaded.IsInterrupted, Is.True);
            Assert.That(loaded.CanRestore, Is.True);
            Assert.That(loaded.HasPostSnapshot, Is.False);
            Assert.That(loaded.AttemptId, Is.EqualTo(journal.AttemptId));
            Assert.That(File.ReadAllText(JournalPath(fixture)), Is.EqualTo(serialized));
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
        });
        var result = store.Restore(fixture.Project);
        Assert.That(result.Conflicts, Does.Contain(path));
        Assert.That(result.Conflicts, Does.Contain(added));
        Assert.That(File.ReadAllText(path), Is.EqualTo("unknown interrupted bytes"));
    }

    [Test]
    public async Task PreparedValidation_ChecksWholeTreeAndBackup()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        var approval = await Prepare(fixture);
        Assert.That(store.ValidatePrepared(fixture.Candidate, fixture.Project, approval), Is.Null);
        Assert.That(store.Prepare(fixture.Candidate, fixture.Project, approval).Prepared, Is.True);
        var journal = store.Load(fixture.Project)!;
        var backup = Path.Combine(Path.GetDirectoryName(JournalPath(fixture))!,
            journal.Manifest.First(e => e.BackupRelativePath is not null).BackupRelativePath!);
        var bytes = File.ReadAllBytes(backup);
        File.WriteAllText(backup, "bad backup");
        Assert.That(store.ValidatePrepared(fixture.Candidate, fixture.Project, approval), Is.Not.Null);
        File.WriteAllBytes(backup, bytes);
        File.WriteAllText(Path.Combine(fixture.Team, "new-unpreviewed.txt"), "drift");
        Assert.That(store.ValidatePrepared(fixture.Candidate, fixture.Project, approval), Is.Not.Null);
    }

    [TestCase("applying")]
    [TestCase("failed")]
    [TestCase("interrupted")]
    [TestCase("restoring")]
    [TestCase("restore-conflicts")]
    public async Task Prepare_NeverReplacesUnresolvedAttempt(string state)
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        var approval = await Prepare(fixture);
        var journal = store.SetState(fixture.Project, state);
        Assert.That(store.Prepare(fixture.Candidate, fixture.Project, approval).Prepared, Is.False);
        Assert.That(store.Load(fixture.Project)!.AttemptId, Is.EqualTo(journal.AttemptId));
        Assert.That(store.Load(fixture.Project)!.State, Is.EqualTo(state));
    }

    [TestCase("backup")]
    [TestCase("workspace")]
    public async Task ApplyingMarker_StillRequiresFullPreparedSnapshot(string drift)
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        var approval = await Prepare(fixture);
        var journal = store.SetState(fixture.Project, "applying");
        Assert.That(store.ValidatePrepared(fixture.Candidate, fixture.Project, approval,
            applyingMarkerWritten: true), Is.Null);
        var path = drift == "backup"
            ? Path.Combine(Path.GetDirectoryName(JournalPath(fixture))!,
                journal.Manifest.First(entry => entry.BackupRelativePath is not null).BackupRelativePath!)
            : Path.Combine(fixture.Team, "unpreviewed.txt");
        File.WriteAllText(path, "drift after applying marker");
        Assert.That(store.ValidatePrepared(fixture.Candidate, fixture.Project, approval,
            applyingMarkerWritten: true), Is.Not.Null);
        Assert.That(fixture.Runner.InvocationCount, Is.Zero);
    }

    [Test]
    public async Task BlockedJournal_WithWorkspaceDrift_CannotBeReplacedByFreshApproval()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        await Prepare(fixture);
        var journal = store.SetState(fixture.Project, "blocked");
        File.WriteAllText(Path.Combine(fixture.Team, "team.md"), "unknown bytes");
        var preview = await fixture.Service.DryRunAsync(fixture.Candidate, fixture.Project);
        Assert.That(preview.Approval!.TryApprove(fixture.Candidate, fixture.Project), Is.True);
        Assert.That(store.Prepare(fixture.Candidate, fixture.Project, preview.Approval).Prepared, Is.False);
        Assert.That(store.Load(fixture.Project)!.AttemptId, Is.EqualTo(journal.AttemptId));
    }

    [Test]
    public async Task OperationLease_ExcludesAnotherInstance_AndCanDisposeAfterAwait()
    {
        using var fixture = new LifecycleFixture("local");
        var lease = fixture.OpenRecoveryStore().AcquireOperation(fixture.Project);
        try
        {
            await Task.Run(() => Assert.Throws<IOException>(() =>
                fixture.OpenRecoveryStore().AcquireOperation(fixture.Project)));
        }
        finally { await Task.Run(lease.Dispose); }
        using var next = fixture.OpenRecoveryStore().AcquireOperation(fixture.Project);
    }

    [TestCase("entry")]
    [TestCase("backup")]
    [TestCase("target")]
    public async Task TamperedJournal_IsRejectedBeforeWrites(string tamper)
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        await Prepare(fixture);
        var journal = store.Load(fixture.Project)!;
        var entry = journal.Manifest.First(e => e.BackupRelativePath is not null);
        journal = tamper switch
        {
            "entry" => journal with { Manifest = journal.Manifest.Select(e => e == entry
                ? e with { AbsolutePath = Path.Combine(fixture.Project, "upgrade-marker.txt") } : e).ToArray() },
            "backup" => journal with { Manifest = journal.Manifest.Select(e => e == entry
                ? e with { BackupRelativePath = @"..\outside.bin" } : e).ToArray() },
            _ => journal with { Targets = journal.Targets.Select(t => t.Name == "team-state"
                ? t with { RootPath = fixture.Project } : t).ToArray() }
        };
        File.WriteAllText(JournalPath(fixture), JsonSerializer.Serialize(journal));
        var before = fixture.Snapshot();
        var result = store.Restore(fixture.Project);
        Assert.That(result.Success, Is.False);
        Assert.That(result.Errors, Is.Not.Empty);
        Assert.That(fixture.Snapshot(), Is.EqualTo(before));
    }

    [Test]
    public async Task Cancellation_LeavesDurableEvidenceAndAllowsRetry()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        await Prepare(fixture);
        File.WriteAllText(Path.Combine(fixture.Team, "team.md"), "CLI bytes");
        var journal = store.CapturePostState(fixture.Project, "failed");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => store.Restore(fixture.Project, cancellation.Token));
        Assert.That(store.Load(fixture.Project)!.Changes, Is.EqualTo(journal.Changes));
        Assert.That(store.Restore(fixture.Project).Success, Is.True);
    }

    [Test]
    public async Task RepeatedCapture_AllowsStateUpdateButNeverBlessesLaterUserBytes()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        await Prepare(fixture);
        var path = Path.Combine(fixture.Team, "team.md");
        File.WriteAllText(path, "CLI bytes");
        var journal = store.CapturePostState(fixture.Project, "applying");
        Assert.That(store.CapturePostState(fixture.Project, "failed").Changes, Is.EqualTo(journal.Changes));
        File.WriteAllText(path, "user bytes");
        Assert.Throws<InvalidDataException>(() => store.CapturePostState(fixture.Project, "failed"));
        Assert.That(store.Load(fixture.Project)!.Changes, Is.EqualTo(journal.Changes));
        Assert.That(store.Restore(fixture.Project).Conflicts, Does.Contain(path));
    }

    [Test]
    public async Task AddedDirectory_WithNewUserFile_IsNeverRecursivelyDeleted()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        await Prepare(fixture);
        var directory = Path.Combine(fixture.Team, "added");
        Directory.CreateDirectory(directory);
        var generated = Path.Combine(directory, "generated.txt");
        File.WriteAllText(generated, "CLI bytes");
        store.CapturePostState(fixture.Project, "failed");
        var user = Path.Combine(directory, "user.txt");
        File.WriteAllText(user, "user bytes");
        var result = store.Restore(fixture.Project);
        Assert.That(result.Success, Is.False);
        Assert.That(result.Conflicts, Does.Contain(directory));
        Assert.That(File.Exists(generated), Is.False);
        Assert.That(File.ReadAllText(user), Is.EqualTo("user bytes"));
    }

    [Test]
    public async Task RemovedDirectoryAndChildren_AreRecreatedWithoutOverwriting()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        var directory = Path.Combine(fixture.Team, "removed");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "original.txt");
        File.WriteAllText(path, "original bytes");
        await Prepare(fixture);
        File.Delete(path);
        Directory.Delete(directory);
        store.CapturePostState(fixture.Project, "failed");
        var result = store.Restore(fixture.Project);
        Assert.That(result.Success, Is.True, string.Join("\n", result.Errors.Concat(result.Conflicts)));
        Assert.That(File.ReadAllText(path), Is.EqualTo("original bytes"));
    }

    [Test]
    public async Task FileToDirectoryTypeChange_IsAConflict()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        await Prepare(fixture);
        var path = Path.Combine(fixture.Team, "team.md");
        File.Delete(path);
        Directory.CreateDirectory(path);
        store.CapturePostState(fixture.Project, "failed");
        var result = store.Restore(fixture.Project);
        Assert.That(result.Conflicts, Does.Contain(path));
        Assert.That(Directory.Exists(path), Is.True);
    }

    [Test]
    public async Task RedirectedTeamRoot_BlocksCaptureAndRestore()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        await Prepare(fixture);
        store.SetState(fixture.Project, "applying");
        var other = Path.Combine(fixture.Project, "other", ".squad");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "team.md"), "unrelated team");
        File.WriteAllText(Path.Combine(fixture.Team, "config.json"),
            """{"version":1,"teamRoot":"other\\.squad","stateBackend":"local"}""");
        var before = fixture.Snapshot();
        Assert.Throws<InvalidDataException>(() => store.CapturePostState(fixture.Project, "failed"));
        Assert.That(store.Restore(fixture.Project).Success, Is.False);
        Assert.That(fixture.Snapshot(), Is.EqualTo(before));
    }

    [Test]
    public async Task SchemaOneWithoutNewProperties_RemainsPassiveAndRestorableWhenUnchanged()
    {
        using var fixture = new LifecycleFixture("local");
        var store = fixture.OpenRecoveryStore();
        await Prepare(fixture);
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(JournalPath(fixture)))!.AsObject();
        foreach (var property in new[] { "Preview", "Changes", "HasPostSnapshot", "RestoredPaths", "IsInterrupted", "CanRestore" })
            node.Remove(property);
        File.WriteAllText(JournalPath(fixture), node.ToJsonString());
        var before = File.ReadAllText(JournalPath(fixture));
        Assert.That(store.Load(fixture.Project)!.HasPostSnapshot, Is.False);
        Assert.That(File.ReadAllText(JournalPath(fixture)), Is.EqualTo(before));
        Assert.That(store.Restore(fixture.Project).Success, Is.True);
    }
}
