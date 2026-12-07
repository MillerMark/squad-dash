using System.Security.Cryptography;
using System.Text.Json;
using LifecycleFixture = SquadDash.Tests.WorkspaceUpgradeLifecycleCharacterizationTests.LifecycleFixture;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class WorkspaceUpgradeRecoveryTests
{
    [TestCase("local")]
    [TestCase("worktree")]
    public async Task ApprovedServicePreview_ExplicitPreparationDoesNotApply(string topology)
    {
        using var fixture = new LifecycleFixture(topology);
        SeedRecoveryFiles(fixture);
        if (topology == "worktree")
            File.WriteAllText(Path.Combine(fixture.Project, ".github", "agents", "squad.agent.md.local-backup"),
                "Existing coordinator backup\n");
        var before = fixture.Snapshot();
        var store = fixture.OpenRecoveryStore();
        Assert.That(store.Load(fixture.Project), Is.Null);
        Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
        var service = fixture.CreateService(previewOutputSource: new AdditionalPathOutputSource());
        var approval = await ApproveAsync(fixture, service);
        var started = DateTimeOffset.UtcNow;

        var result = await service.PrepareAsync(fixture.Candidate, fixture.Project);

        Assert.That(result.Prepared, Is.True, result.ErrorMessage);
        var journal = fixture.OpenRecoveryStore().Load(fixture.Project);
        Assert.That(journal, Is.Not.Null, "Explicit preparation must invoke recovery storage without running Apply.");
        Assert.Multiple(() =>
        {
            Assert.That(journal!.SchemaVersion, Is.EqualTo(1));
            Assert.That(Guid.TryParseExact(journal.AttemptId, "N", out _), Is.True);
            Assert.That(journal.State, Is.EqualTo("prepared"));
            Assert.That(journal.ErrorMessage, Is.Null);
            Assert.That(journal.RecordedAt, Is.InRange(started, DateTimeOffset.UtcNow));
            Assert.That(journal.Binding, Is.EqualTo(approval.Binding));
            Assert.That(journal.Binding, Is.EqualTo(
                WorkspaceUpgradePreviewBinding.Capture(fixture.Candidate, fixture.Project, approval.Preview)));
            Assert.That(journal.Binding.CliIdentity, Is.EqualTo(SquadRuntimeCompatibility.Assess(fixture.Candidate)));
            Assert.That(journal.Binding.WorkspaceDirectory, Is.EqualTo(fixture.Project));
            Assert.That(journal.Binding.StateFingerprint, Does.Match("^[0-9A-F]{64}$"));
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
            Assert.That(fixture.Resolver.InvocationCount, Is.Zero);
        });
        AssertManifest(fixture, journal!, approval.Preview);
        Assert.That(journal!.Manifest.Single(entry => entry.AbsolutePath ==
            Path.Combine(fixture.Project, ".github", "agents", "custom.md")).Target, Is.EqualTo("workspace"));

        var recoveryBefore = RecoverySnapshot(fixture);
        var serialized = JsonSerializer.Serialize(journal);
        for (var reopen = 0; reopen < 2; reopen++)
        {
            var freshStore = fixture.OpenRecoveryStore((_, _) =>
                throw new AssertionException("Passive reload must not copy or retry preparation."));
            Assert.That(JsonSerializer.Serialize(freshStore.Load(fixture.Project)), Is.EqualTo(serialized));
            fixture.OpenProductionWorkspace();
            AssertDisabled(await fixture.CreateService(freshStore).UpgradeAsync(fixture.Candidate, fixture.Project));
        }
        Assert.Multiple(() =>
        {
            Assert.That(RecoverySnapshot(fixture), Is.EqualTo(recoveryBefore));
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [TestCase("io")]
    [TestCase("wrong-bytes")]
    public async Task ServiceBackupFailure_BlocksInvalidatesApproval_WithoutMutationOrRetry(string failure)
    {
        using var fixture = new LifecycleFixture("worktree");
        SeedRecoveryFiles(fixture);
        var before = fixture.Snapshot();
        var copies = 0;
        var store = fixture.OpenRecoveryStore((source, destination) =>
        {
            copies++;
            // Inspect the durable marker without re-entering the store's preparation lease.
            var preparing = JsonSerializer.Deserialize<WorkspaceUpgradeRecoveryJournal>(
                File.ReadAllText(JournalPath(fixture)));
            Assert.That(preparing, Is.Not.Null);
            Assert.That(preparing!.State, Is.EqualTo("preparing"));
            Assert.That(preparing.Manifest, Is.Empty);
            if (failure == "io")
                throw new IOException("Injected offline copy failure.");
            var bytes = File.ReadAllBytes(source);
            Assert.That(bytes, Is.Not.Empty);
            bytes[0] ^= 0xff;
            File.WriteAllBytes(destination, bytes);
        });
        var service = fixture.CreateService(store);
        var approval = await ApproveAsync(fixture, service);

        var result = await service.UpgradeAsync(fixture.Candidate, fixture.Project);

        AssertBlocked(result);
        Assert.Multiple(() =>
        {
            Assert.That(copies, Is.EqualTo(1));
            Assert.That(result.ErrorMessage, Does.Contain(failure == "io"
                ? "Injected offline copy failure." : "Backup verification failed"));
            Assert.That(approval.IsApproved, Is.False);
            Assert.That(approval.TryApprove(fixture.Candidate, fixture.Project), Is.False);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
            Assert.That(fixture.Resolver.InvocationCount, Is.Zero);
        });
        var journal = fixture.OpenRecoveryStore().Load(fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(journal, Is.Not.Null);
            Assert.That(journal!.State, Is.EqualTo("blocked"));
            Assert.That(journal.Manifest, Is.Empty, "Partial backups must not be published as recoverable.");
            Assert.That(journal.Binding, Is.EqualTo(approval.Binding));
            Assert.That(journal.ErrorMessage, Is.EqualTo(result.ErrorMessage));
        });
        var recoveryBefore = RecoverySnapshot(fixture);
        var retry = await service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.That(retry.Success, Is.False);
        Assert.That(retry.ErrorMessage, Does.Contain("fresh preview"));
        fixture.OpenProductionWorkspace();
        AssertDisabled(await fixture.CreateService(store).UpgradeAsync(fixture.Candidate, fixture.Project));
        Assert.Multiple(() =>
        {
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project)!.AttemptId, Is.EqualTo(journal!.AttemptId));
            Assert.That(copies, Is.EqualTo(1), "Neither invalidated approval nor reopening may retry a backup.");
            Assert.That(RecoverySnapshot(fixture), Is.EqualTo(recoveryBefore));
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task InterruptedPreparingJournal_FreshLoadAndReopen_ArePassiveAndDoNotRetry()
    {
        using var fixture = new LifecycleFixture("local");
        var service = fixture.CreateService();
        await ApproveAsync(fixture, service);
        Assert.That((await service.PrepareAsync(fixture.Candidate, fixture.Project)).Prepared, Is.True);
        var prepared = fixture.OpenRecoveryStore().Load(fixture.Project)!;
        var interrupted = prepared with { State = "preparing", Manifest = [] };
        File.WriteAllText(JournalPath(fixture), JsonSerializer.Serialize(interrupted));
        var before = fixture.Snapshot();
        var recoveryBefore = RecoverySnapshot(fixture);
        var freshStore = fixture.OpenRecoveryStore((_, _) =>
            throw new AssertionException("Loading an interrupted journal must not retry a copy."));

        for (var reopen = 0; reopen < 2; reopen++)
        {
            var loaded = freshStore.Load(fixture.Project);
            Assert.Multiple(() =>
            {
                Assert.That(loaded!.State, Is.EqualTo("preparing"));
                Assert.That(loaded.Manifest, Is.Empty);
                Assert.That(JsonSerializer.Serialize(loaded), Is.EqualTo(JsonSerializer.Serialize(interrupted)));
            });
            fixture.OpenProductionWorkspace();
            AssertDisabled(await fixture.CreateService(freshStore).UpgradeAsync(fixture.Candidate, fixture.Project));
        }
        Assert.Multiple(() =>
        {
            Assert.That(RecoverySnapshot(fixture), Is.EqualTo(recoveryBefore));
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ServiceOverlappingRecoveryRoot_BlocksBeforeAnyWorkspaceWrite(bool insideState)
    {
        using var fixture = new LifecycleFixture("local");
        var overlap = Path.Combine(insideState ? fixture.Team : fixture.Project, "recovery");
        var copies = 0;
        var service = fixture.CreateService(new WorkspaceUpgradeRecoveryStore(overlap, (_, _) => copies++));
        var approval = await ApproveAsync(fixture, service);
        var before = fixture.Snapshot();

        var result = await service.UpgradeAsync(fixture.Candidate, fixture.Project);

        AssertBlocked(result);
        Assert.Multiple(() =>
        {
            Assert.That(result.ErrorMessage, Does.Contain("separate from the workspace"));
            Assert.That(approval.IsApproved, Is.False);
            Assert.That(copies, Is.Zero);
            Assert.That(Directory.Exists(overlap), Is.False);
            Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [TestCase("identity")]
    [TestCase("workspace")]
    [TestCase("unapproved")]
    public async Task ServiceWithoutCurrentApproval_DoesNotCreateRecoveryStorage(string change)
    {
        using var fixture = new LifecycleFixture("local");
        var copies = 0;
        var service = fixture.CreateService(fixture.OpenRecoveryStore((_, _) => copies++));
        var preview = await service.DryRunAsync(fixture.Candidate, fixture.Project);
        Assert.That(preview.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Complete));
        Assert.That(preview.Approval, Is.Not.Null);
        if (change != "unapproved")
            Assert.That(preview.Approval!.TryApprove(fixture.Candidate, fixture.Project), Is.True);
        if (change == "workspace")
            File.AppendAllText(Path.Combine(fixture.Team, "team.md"), "Changed after approval.\n");
        var candidate = change == "identity"
            ? fixture.Candidate with { Version = "0.13.1" }
            : fixture.Candidate;
        var before = fixture.Snapshot();

        var result = await service.UpgradeAsync(candidate, fixture.Project);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("fresh"));
            Assert.That(copies, Is.Zero);
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project), Is.Null);
            Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task ServiceDriveRootBackupStorage_IsRejectedAsWorkspaceAncestor()
    {
        using var fixture = new LifecycleFixture("local");
        var copies = 0;
        var store = new WorkspaceUpgradeRecoveryStore(Path.GetPathRoot(fixture.Project), (_, _) => copies++);
        var service = fixture.CreateService(store);
        await ApproveAsync(fixture, service);
        var before = fixture.Snapshot();

        var result = await service.UpgradeAsync(fixture.Candidate, fixture.Project);

        AssertBlocked(result);
        Assert.Multiple(() =>
        {
            Assert.That(result.ErrorMessage, Does.Contain("separate from the workspace"));
            Assert.That(copies, Is.Zero);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task ServiceUnwritableBackupRoot_ReturnsGuidanceWithoutCommittedManifest()
    {
        using var fixture = new LifecycleFixture("local");
        File.WriteAllText(fixture.RecoveryRoot, "A file prevents creating backup storage.");
        var service = fixture.CreateService();
        await ApproveAsync(fixture, service);
        var before = fixture.Snapshot();

        var result = await service.UpgradeAsync(fixture.Candidate, fixture.Project);

        AssertBlocked(result);
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(fixture.RecoveryRoot), Is.EqualTo("A file prevents creating backup storage."));
            Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public void DirectStoreSeam_GitMetadataScope_BlocksWithoutBackupOrWorkspaceWrites()
    {
        using var fixture = new LifecycleFixture("local");
        var preview = new WorkspaceUpgradeDryRunResult([@"..\.git\config"], [], []) { IsComplete = true };
        var approval = new WorkspaceUpgradePreviewApproval(
            WorkspaceUpgradePreviewBinding.Capture(fixture.Candidate, fixture.Project, preview), preview);
        Assert.That(approval.TryApprove(fixture.Candidate, fixture.Project), Is.True);
        var before = fixture.Snapshot();

        var result = fixture.OpenRecoveryStore().Prepare(fixture.Candidate, fixture.Project, approval);

        Assert.Multiple(() =>
        {
            Assert.That(result.Prepared, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("escapes the allowed managed roots"));
            Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [TestCase(@"..\..\outside.txt")]
    [TestCase(@"..\.git\config")]
    public async Task ServiceEscapingPreview_BlocksBeforeApprovalAndBackup(string reportedPath)
    {
        using var fixture = new LifecycleFixture("local");
        var service = fixture.CreateService(previewOutputSource: new AdditionalPathOutputSource(reportedPath));
        var before = fixture.Snapshot();
        var preview = await service.DryRunAsync(fixture.Candidate, fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(preview.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Incomplete));
            Assert.That(preview.Approval!.TryApprove(fixture.Candidate, fixture.Project), Is.False);
            Assert.That(preview.ErrorMessage, Does.Contain("Unknown, mixed, localized, or truncated"));
        });
        var apply = await service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(apply.Success, Is.False);
            Assert.That(apply.ErrorMessage, Does.Contain("incomplete or unavailable"));
            Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [TestCase("edit")]
    [TestCase("add")]
    [TestCase("delete")]
    public async Task ServicePreviewOnlyFileChange_InvalidatesApprovalBeforeBackup(string change)
    {
        using var fixture = new LifecycleFixture("local");
        SeedRecoveryFiles(fixture);
        var extra = Path.Combine(fixture.Project, ".github", "agents", "custom.md");
        if (change == "add")
            File.Delete(extra);
        var service = fixture.CreateService(previewOutputSource: new AdditionalPathOutputSource());
        var approval = await ApproveAsync(fixture, service);
        if (change == "delete")
            File.Delete(extra);
        else
            File.WriteAllText(extra, "Changed after approval.");
        var before = fixture.Snapshot();

        var result = await service.UpgradeAsync(fixture.Candidate, fixture.Project);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("fresh preview"));
            Assert.That(approval.IsApproved, Is.False);
            Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task ServicePreparedApproval_WhenInvalidated_CannotOverwriteJournalOnApply()
    {
        using var fixture = new LifecycleFixture("local");
        var failCopy = false;
        var copies = 0;
        var store = fixture.OpenRecoveryStore((source, destination) =>
        {
            copies++;
            if (failCopy)
                throw new IOException("Second preparation must not happen.");
            File.Copy(source, destination);
        });
        var service = fixture.CreateService(store);
        var approval = await ApproveAsync(fixture, service);
        Assert.That((await service.PrepareAsync(fixture.Candidate, fixture.Project)).Prepared, Is.True);
        var before = RecoverySnapshot(fixture);
        var copiesBefore = copies;
        failCopy = true;
        approval.Invalidate();

        var second = await service.UpgradeAsync(fixture.Candidate, fixture.Project);

        Assert.Multiple(() =>
        {
            Assert.That(second.Success, Is.False);
            Assert.That(second.ErrorMessage, Does.Contain("fresh preview"));
            Assert.That(approval.TryApprove(fixture.Candidate, fixture.Project), Is.False);
            Assert.That(copies, Is.EqualTo(copiesBefore));
            Assert.That(RecoverySnapshot(fixture), Is.EqualTo(before));
            Assert.That(fixture.OpenRecoveryStore().Load(fixture.Project)!.State, Is.EqualTo("prepared"));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public void DirectStoreSeam_UnresolvedExternalTarget_CannotPrepare()
    {
        using var fixture = new LifecycleFixture("external");
        File.Delete(Path.Combine(fixture.Team, "team.md"));
        var preview = new WorkspaceUpgradeDryRunResult([], [], []) { IsComplete = true };
        var approval = new WorkspaceUpgradePreviewApproval(
            WorkspaceUpgradePreviewBinding.Capture(fixture.Candidate, fixture.Project), preview);
        Assert.That(approval.TryApprove(fixture.Candidate, fixture.Project), Is.True);
        var before = fixture.Snapshot();

        var result = fixture.OpenRecoveryStore().Prepare(fixture.Candidate, fixture.Project, approval);

        Assert.Multiple(() =>
        {
            Assert.That(result.Prepared, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("target cannot be resolved"));
            Assert.That(result.ErrorMessage, Does.Contain("fresh preview"));
            Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [Test]
    public async Task ServiceSourceChangesDuringCopy_NeverPublishesPreparedManifest()
    {
        using var fixture = new LifecycleFixture("local");
        var changed = false;
        SortedDictionary<string, string>? afterExternalEdit = null;
        var store = fixture.OpenRecoveryStore((source, destination) =>
        {
            File.Copy(source, destination);
            if (changed)
                return;
            changed = true;
            File.AppendAllText(Path.Combine(fixture.Team, "team.md"), "Concurrent external edit.\n");
            afterExternalEdit = fixture.Snapshot();
        });
        var service = fixture.CreateService(store);
        var approval = await ApproveAsync(fixture, service);

        var result = await service.UpgradeAsync(fixture.Candidate, fixture.Project);

        AssertBlocked(result);
        var journal = fixture.OpenRecoveryStore().Load(fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(approval.IsApproved, Is.False);
            Assert.That(journal!.State, Is.EqualTo("blocked"));
            Assert.That(journal.Manifest, Is.Empty);
            Assert.That(fixture.Snapshot(), Is.EqualTo(afterExternalEdit),
                "Preparation must not add any mutations beyond the deliberately injected external edit.");
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
        });
    }

    [TestCase("linked")]
    [TestCase("external")]
    public async Task DirectStoreSeam_BacksUpResolvedTeam_WhileServicePreviewRemainsBlocked(string topology)
    {
        using var fixture = new LifecycleFixture(topology);
        SeedRecoveryFiles(fixture);
        var candidate = fixture.Candidate with { Version = "0.12.0" };
        var before = fixture.Snapshot();
        var source = new AdditionalPathOutputSource();
        var service = fixture.CreateService(previewOutputSource: source, candidate: candidate);

        var blockedPreview = await service.DryRunAsync(candidate, fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(blockedPreview.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Unavailable));
            Assert.That(blockedPreview.Approval, Is.Null);
            Assert.That(blockedPreview.ErrorMessage, Does.Contain("project-local"));
            Assert.That(source.ReadCount, Is.Zero);
        });
        AssertDisabled(await service.UpgradeAsync(candidate, fixture.Project));
        Assert.That(Directory.Exists(fixture.RecoveryRoot), Is.False);

        // This constructed approval exercises only storage scope, not qualification of this layout for Apply.
        var preview = new WorkspaceUpgradeDryRunResult([], [], []) { IsComplete = true };
        var approval = new WorkspaceUpgradePreviewApproval(
            WorkspaceUpgradePreviewBinding.Capture(candidate, fixture.Project), preview);
        Assert.That(approval.TryApprove(candidate, fixture.Project), Is.True);
        var prepared = fixture.OpenRecoveryStore().Prepare(candidate, fixture.Project, approval);
        Assert.Multiple(() =>
        {
            Assert.That(prepared.Prepared, Is.True, prepared.ErrorMessage);
            Assert.That(prepared.ErrorMessage, Is.Null);
        });
        var journal = fixture.OpenRecoveryStore().Load(fixture.Project);
        Assert.That(journal!.State, Is.EqualTo("prepared"));
        AssertManifest(fixture, journal, preview);
        Assert.Multiple(() =>
        {
            Assert.That(journal.Binding, Is.EqualTo(approval.Binding));
            Assert.That(journal.Manifest.Single(entry => entry.AbsolutePath ==
                Path.Combine(fixture.Team, "nested", "custom.bin")).Target, Is.EqualTo("team-state"));
            Assert.That(journal.Manifest.Single(entry => entry.AbsolutePath ==
                Path.Combine(fixture.Project, ".squad", "config.json")).Target, Is.EqualTo("project-state"));
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Runner.InvocationCount, Is.Zero);
            Assert.That(fixture.Resolver.InvocationCount, Is.Zero);
        });
    }

    private static async Task<WorkspaceUpgradePreviewApproval> ApproveAsync(
        LifecycleFixture fixture, WorkspaceUpgradeService service)
    {
        var preview = await service.DryRunAsync(fixture.Candidate, fixture.Project);
        Assert.That(preview.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Complete), preview.ErrorMessage);
        Assert.That(preview.Approval, Is.Not.Null);
        Assert.That(preview.Approval!.TryApprove(fixture.Candidate, fixture.Project), Is.True);
        return preview.Approval;
    }

    private static void SeedRecoveryFiles(LifecycleFixture fixture)
    {
        Directory.CreateDirectory(Path.Combine(fixture.Team, "nested", "empty"));
        File.WriteAllBytes(Path.Combine(fixture.Team, "nested", "custom.bin"), [0, 1, 127, 255]);
        File.WriteAllBytes(Path.Combine(fixture.Team, "nested", "zero.bin"), []);
        Directory.CreateDirectory(Path.Combine(fixture.Project, ".squad", "templates"));
        File.WriteAllText(Path.Combine(fixture.Project, ".squad", "templates", "charter.md"), "Local charter\n");
        var agents = Path.Combine(fixture.Project, ".github", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "squad.agent.md"), "Local coordinator\n");
        File.WriteAllText(Path.Combine(agents, "custom.md"), "Additional preview-only target\n");
    }

    private static void AssertManifest(
        LifecycleFixture fixture, WorkspaceUpgradeRecoveryJournal journal, WorkspaceUpgradeDryRunResult preview)
    {
        Assert.That(journal.Targets, Is.EqualTo(new[]
        {
            new WorkspaceUpgradeBackupTarget("workspace", fixture.Project),
            new WorkspaceUpgradeBackupTarget("project-state", Path.Combine(fixture.Project, ".squad")),
            new WorkspaceUpgradeBackupTarget("team-state", fixture.Team)
        }));
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { Path.Combine(fixture.Project, ".squad"), fixture.Team })
        {
            expected.Add(root);
            expected.UnionWith(Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories));
        }
        foreach (var path in WorkspaceUpgradeReferencePreview.Load().Paths
                     .Concat(preview.SafeAdditionsOrRefreshes)
                     .Concat(preview.TrackedLocalChangesAtRisk)
                     .Concat(preview.GeneratedFilesAtRisk))
        {
            var absolutePath = WorkspaceUpgradeFilePreviewService.ResolveCurrentPath(fixture.Project, path);
            Assert.That(absolutePath, Is.Not.Null);
            expected.Add(absolutePath!);
        }
        var sidecar = Path.Combine(fixture.Project, ".github", "agents", "squad.agent.md.local-backup");
        expected.Add(sidecar);
        Assert.That(journal.Manifest.Select(entry => entry.AbsolutePath), Is.Unique.IgnoreCase);
        Assert.That(journal.Manifest.Select(entry => entry.AbsolutePath), Is.EquivalentTo(expected));
        Assert.That(journal.Manifest.Single(entry => entry.AbsolutePath == sidecar).Exists,
            Is.EqualTo(File.Exists(sidecar)));
        Assert.That(journal.Manifest.Single(entry => entry.AbsolutePath ==
            Path.Combine(fixture.Project, ".squad", "templates", "history.md")).Exists, Is.False);
        Assert.That(journal.Manifest.Single(entry => entry.AbsolutePath ==
            Path.Combine(fixture.Team, "nested", "empty")).IsDirectory, Is.True);

        var journalDirectory = Path.GetDirectoryName(JournalPath(fixture))!;
        foreach (var entry in journal.Manifest)
        {
            var target = journal.Targets.Single(target => target.Name == entry.Target);
            var exists = File.Exists(entry.AbsolutePath) || Directory.Exists(entry.AbsolutePath);
            Assert.Multiple(() =>
            {
                Assert.That(entry.Exists, Is.EqualTo(exists), entry.AbsolutePath);
                Assert.That(entry.IsDirectory, Is.EqualTo(Directory.Exists(entry.AbsolutePath)), entry.AbsolutePath);
                Assert.That(entry.RelativePath, Is.EqualTo(Path.GetRelativePath(target.RootPath, entry.AbsolutePath)));
                Assert.That(Path.GetFullPath(Path.Combine(target.RootPath, entry.RelativePath)),
                    Is.EqualTo(entry.AbsolutePath));
            });
            if (!exists || entry.IsDirectory)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(entry.Size, Is.Null);
                    Assert.That(entry.Sha256, Is.Null);
                    Assert.That(entry.BackupRelativePath, Is.Null);
                });
                continue;
            }
            var bytes = File.ReadAllBytes(entry.AbsolutePath);
            Assert.Multiple(() =>
            {
                Assert.That(entry.Size, Is.EqualTo(bytes.LongLength), entry.AbsolutePath);
                Assert.That(entry.Sha256, Is.EqualTo(Convert.ToHexString(SHA256.HashData(bytes))), entry.AbsolutePath);
                Assert.That(entry.BackupRelativePath, Is.Not.Null.And.Not.Empty);
                Assert.That(Path.IsPathRooted(entry.BackupRelativePath!), Is.False);
            });
            var backup = Path.GetFullPath(Path.Combine(journalDirectory, entry.BackupRelativePath!));
            Assert.That(backup, Does.StartWith(Path.Combine(journalDirectory, journal.AttemptId) + Path.DirectorySeparatorChar));
            Assert.That(File.ReadAllBytes(backup), Is.EqualTo(bytes), entry.AbsolutePath);
        }
    }

    private static SortedDictionary<string, string> RecoverySnapshot(LifecycleFixture fixture) =>
        CompatibilityTreeSnapshot.Capture(new Dictionary<string, string> { ["recovery"] = fixture.RecoveryRoot });

    private static string JournalPath(LifecycleFixture fixture) =>
        Directory.GetFiles(fixture.RecoveryRoot, "journal.json", SearchOption.AllDirectories).Single();

    private static void AssertDisabled(WorkspaceUpgradeResult result)
    {
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.False);
            Assert.That(result.ErrorMessage, Is.EqualTo(WorkspaceUpgradePolicy.AutomaticApplyUnavailableMessage));
            Assert.That(result.SafeAdditionsOrRefreshes, Is.Empty);
            Assert.That(result.TrackedLocalChangesAtRisk, Is.Empty);
            Assert.That(result.GeneratedFilesAtRisk, Is.Empty);
        });
    }

    private static void AssertBlocked(WorkspaceUpgradeResult result)
    {
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.IsPartial, Is.False);
            Assert.That(result.ErrorMessage, Does.StartWith("Upgrade backup preparation is blocked:"));
            Assert.That(result.ErrorMessage, Does.Contain("generate and approve a fresh preview"));
            Assert.That(result.ErrorMessage, Does.Contain("No upgrade command was run."));
            Assert.That(result.SafeAdditionsOrRefreshes, Is.Empty);
            Assert.That(result.TrackedLocalChangesAtRisk, Is.Empty);
            Assert.That(result.GeneratedFilesAtRisk, Is.Empty);
        });
    }

    private sealed class AdditionalPathOutputSource(
        string reportedPath = @"..\.github\agents\custom.md") : IWorkspaceUpgradePreviewOutputSource
    {
        internal int ReadCount { get; private set; }

        public WorkspaceUpgradePreviewOutput Read(
            ResolvedCliCandidate candidate, string workspaceDirectory, IReadOnlyList<string> arguments)
        {
            ReadCount++;
            return new(
                "Dry run\nundefined \u2014 previewing upgrade from 0.11.0 \u2192 0.12.0\n" +
                "squad.agent.md is unmodified \u2014 would refresh with latest template\n" +
                $"Would overwrite 1 squad-owned file(s):\noverwrite {reportedPath}\n" +
                "Run without --dry-run to apply.\n", "");
        }
    }
}
