namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceUpgradeSafetyTests
{
    [TestCase(FileShare.None)]
    [TestCase(FileShare.Read)]
    public void RecoveryDeletionValidatesBytesUnderExclusiveHandleBeforeDeleting(FileShare sharing)
    {
        using var workspace = new TestWorkspace();
        var path = workspace.GetPath("created-by-upgrade.txt");
        workspace.CreateFile("created-by-upgrade.txt", "concurrent edit");
        var expected = WorkspaceUpgradeSnapshot.Hash(System.Text.Encoding.UTF8.GetBytes("approved bytes"));
        Assert.Throws<InvalidOperationException>(() => WorkspaceUpgradeSnapshot.DeleteExpectedFile(path, expected));
        Assert.That(File.ReadAllText(path), Is.EqualTo("concurrent edit"));
        var current = WorkspaceUpgradeSnapshot.Hash(File.ReadAllBytes(path));
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, sharing))
            Assert.Throws<IOException>(() => WorkspaceUpgradeSnapshot.DeleteExpectedFile(path, current));
        Assert.That(File.ReadAllText(path), Is.EqualTo("concurrent edit"));
        WorkspaceUpgradeSnapshot.DeleteExpectedFile(path, current);
        Assert.That(File.Exists(path), Is.False);
    }

    [TestCase(FileShare.None)]
    [TestCase(FileShare.Read)]
    public void MaterializationWritePreservesOpenWriterAndComparesBeforeTruncating(FileShare sharing)
    {
        using var workspace = new TestWorkspace();
        const string relative = "existing.txt";
        workspace.CreateFile(relative, "original longer content");
        var path = workspace.GetPath(relative);
        var original = File.ReadAllBytes(path);
        var hash = WorkspaceUpgradeSnapshot.Hash(original);
        var proposed = System.Text.Encoding.UTF8.GetBytes("short");
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, sharing))
            Assert.Throws<IOException>(() => WorkspaceUpgradeSnapshot.WriteExpectedFile(path, hash, proposed));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));

        workspace.CreateFile(relative, "concurrent longer content");
        Assert.Throws<InvalidOperationException>(() => WorkspaceUpgradeSnapshot.WriteExpectedFile(path, hash, proposed));
        Assert.That(File.ReadAllText(path), Is.EqualTo("concurrent longer content"));
        Assert.Throws<IOException>(() => WorkspaceUpgradeSnapshot.WriteExpectedFile(path, null, proposed));
        Assert.That(File.ReadAllText(path), Is.EqualTo("concurrent longer content"));

        WorkspaceUpgradeSnapshot.WriteExpectedFile(path, WorkspaceUpgradeSnapshot.Hash(File.ReadAllBytes(path)), proposed);
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(proposed), "Replacing a longer file must truncate its old tail.");
        var created = workspace.GetPath("created.txt");
        Assert.Throws<FileNotFoundException>(() => WorkspaceUpgradeSnapshot.WriteExpectedFile(created, hash, proposed));
        Assert.That(File.Exists(created), Is.False);
        WorkspaceUpgradeSnapshot.WriteExpectedFile(created, null, proposed);
        Assert.That(File.ReadAllBytes(created), Is.EqualTo(proposed));
    }

    [Test]
    public void MaterializationDirectoryHelpersRefuseExistingAndNonemptyDirectories()
    {
        using var workspace = new TestWorkspace();
        var directory = workspace.GetPath("created");
        WorkspaceUpgradeSnapshot.CreateNewDirectory(directory);
        Assert.That(Directory.Exists(directory), Is.True);
        Assert.Throws<IOException>(() => WorkspaceUpgradeSnapshot.CreateNewDirectory(directory));
        workspace.CreateFile(@"created\concurrent.txt", "keep");
        Assert.Throws<IOException>(() => WorkspaceUpgradeSnapshot.DeleteExpectedDirectory(directory));
        Assert.That(File.ReadAllText(Path.Combine(directory, "concurrent.txt")), Is.EqualTo("keep"));
        WorkspaceUpgradeSnapshot.DeleteExpectedFile(Path.Combine(directory, "concurrent.txt"),
            WorkspaceUpgradeSnapshot.Hash(System.Text.Encoding.UTF8.GetBytes("keep")));
        WorkspaceUpgradeSnapshot.DeleteExpectedDirectory(directory);
        Assert.That(Directory.Exists(directory), Is.False);
    }

    [Test]
    public async Task FilePreviewUsesApprovedRehearsalBytesAfterDisposalAndRejectsStaleState()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        Assert.That(f.Runner.Calls.Take(2).All(call => !Directory.Exists(call.Directory)), Is.True);
        var preview = await f.Service.GetFilePreviewAsync(f.Candidate, f.Workspace.RootPath,
            @".squad\templates\charter.md", WorkspaceUpgradeFileCategory.TrackedLocalChange);
        Assert.That(preview.IsAvailable, Is.True, preview.UnavailableReason);
        Assert.That(preview.IsApprovedRehearsal, Is.True);
        Assert.That(preview.DiffText, Does.Contain("-original").And.Contain("+upgraded"));
        f.Workspace.CreateFile(@".squad\templates\charter.md", "concurrent edit");
        var stale = await f.Service.GetFilePreviewAsync(f.Candidate, f.Workspace.RootPath,
            @".squad\templates\charter.md", WorkspaceUpgradeFileCategory.TrackedLocalChange);
        Assert.That(stale.IsAvailable, Is.False);
        Assert.That((await f.Apply()).Success, Is.False);
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ReopenedJournalRetainsStreamedPartialDiagnosticsWithoutRetry()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        f.Runner.ApplyException = new IOException("host interruption");
        await f.Apply();
        var directory = WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath);
        var logs = WorkspaceUpgradeJournal.Read(directory, f.Workspace.RootPath)!.CommandDirectory;
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "command-" + Guid.NewGuid().ToString("N") + ".stdout.log"),
            "partial stdout without newline");
        File.WriteAllText(Path.Combine(logs, "command-" + Guid.NewGuid().ToString("N") + ".stderr.log"),
            "partial stderr without newline");
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        var state = await f.NewService().GetRecoveryStateAsync(f.Workspace.RootPath);
        Assert.That(state?.Stage, Is.EqualTo("Interrupted"));
        Assert.That(state?.StandardOutput, Does.Contain("partial stdout without newline"));
        Assert.That(state?.StandardError, Does.Contain("partial stderr without newline"));
        Assert.That(state?.CandidateIdentity, Is.EqualTo(WorkspaceUpgradeSourceEvidence.Identity(f.Candidate)));
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task UnboundApplyAlsoRequiresLatestCompletePreviewAndConsumesIt()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        Assert.That((await f.Apply()).Success, Is.False);
        Assert.That(f.Runner.Calls, Is.Empty);
        await f.RequirePreview();
        Assert.That((await f.Apply()).Success, Is.True);
        Assert.That((await f.Apply()).Success, Is.False);
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(4));
        Assert.That(await f.Service.GetRecoveryStateAsync(f.Workspace.RootPath), Is.Null);
    }

    [TestCase("0.13.0")]
    [TestCase("0.13.1")]
    [TestCase("1.0.0")]
    [TestCase("1.9.0")]
    [TestCase("2.0.0")]
    public async Task VersionPolicyIsNotSourceEvidence(string version)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        var result = await f.Service.DryRunAsync(f.Candidate with { Version = version }, f.Workspace.RootPath);
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.ErrorMessage, Does.Contain("qualif").IgnoreCase);
        Assert.That(f.Runner.Calls, Is.Empty);
    }

    [TestCase("unknown")]
    [TestCase("truncated")]
    [TestCase("localized")]
    [TestCase("mixed")]
    [TestCase("stderr")]
    public async Task IncompleteOutputRetainsRawAndInvalidatesOlderApproval(string kind)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        var output = kind switch
        {
            "truncated" => WorkspaceUpgradeSafetyFixture.PreviewOutput.Replace("Run without --dry-run to apply.", ""),
            "localized" => WorkspaceUpgradeSafetyFixture.PreviewOutput.Replace("Would overwrite", "Remplacer"),
            "mixed" => WorkspaceUpgradeSafetyFixture.PreviewOutput + "\nunknown diagnostic",
            "stderr" => WorkspaceUpgradeSafetyFixture.PreviewOutput,
            _ => "unknown"
        };
        f.Runner.PreviewResult = WorkspaceUpgradeSafetyFixture.Ok(output) with { StandardError = kind == "stderr" ? "raw warning" : "" };
        var result = await f.Preview();
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.StandardOutput, Is.EqualTo(output));
        Assert.That(result.StandardError, Is.EqualTo(f.Runner.PreviewResult.StandardError));
        Assert.That((await f.Apply()).Success, Is.False);
        Assert.That(f.Runner.Calls.Any(c => c.Name == "Apply Workspace Upgrade"), Is.False);
    }

    [Test]
    public async Task PreviewMutationStaysInDisposableCopyAndBlocksApply()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Runner.MutateDryRun = true;
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        var result = await f.Preview();
        Assert.That(result.IsComplete, Is.False);
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(1));
    }

    [TestCase("content")]
    [TestCase("new-file")]
    [TestCase("casting")]
    [TestCase("candidate")]
    [TestCase("workspace")]
    public async Task StaleUnboundPreviewCannotApply(string change)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        var candidate = f.Candidate;
        var workspace = f.Workspace.RootPath;
        switch (change)
        {
            case "content": f.Workspace.CreateFile(@".squad\templates\charter.md", "same length drift"); break;
            case "new-file": f.Workspace.CreateFile(@".github\concurrent.txt", "concurrent"); break;
            case "casting": f.Workspace.CreateFile(@".squad\casting\registry.json", """{"agents":{},"owner":"managed"}"""); break;
            case "candidate": candidate = candidate with { DetectedSource = CliInstallSource.WorkspaceNpm }; break;
            case "workspace": workspace = f.Storage.RootPath; break;
        }
        var result = await f.Service.UpgradeAsync(candidate, workspace);
        Assert.That(result.Success, Is.False);
        Assert.That(result.IsPartial, Is.False);
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task BackupFailureBlocksBeforeApplying()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        var directory = WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath);
        Directory.Delete(directory, true);
        File.WriteAllText(directory, "blocks durable backup storage");
        var result = await f.Apply();
        Assert.That(result.Success, Is.False);
        Assert.That(result.IsPartial, Is.False);
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ManifestAndBackupAreDurableBeforeApplyStarts()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        f.Runner.BeforeApply = () =>
        {
            var directory = WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath);
            var journal = WorkspaceUpgradeJournal.Read(directory, f.Workspace.RootPath)!;
            Assert.That(journal.Stage, Is.EqualTo("Applying"));
            Assert.That(WorkspaceUpgradeSnapshot.Capture(journal.BackupDirectory).Fingerprint, Is.EqualTo(journal.Before.Fingerprint));
            Assert.That(journal.Before.Entries, Contains.Key(@".squad\casting\registry.json"));
            Assert.That(journal.Expected.Entries, Contains.Key(@".github\agents\squad.agent.md"));
        };
        Assert.That((await f.Apply()).Success, Is.True);
    }

    [Test]
    public async Task VerifiedJournalBackupAndIsolatedOutputAreDurableBeforeFirstMaterialization()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        var visited = new List<string>();
        f.Service.BeforeMaterializeFile = path =>
        {
            if (visited.Count == 0)
            {
                var directory = WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath);
                var journal = WorkspaceUpgradeJournal.Read(directory, f.Workspace.RootPath)!;
                Assert.That(journal.Stage, Is.EqualTo("Applying"));
                Assert.That(journal.Message, Does.Contain("Materializing verified results"));
                Assert.That(journal.OperationId, Is.EqualTo(Path.GetFileName(journal.BackupDirectory)["backup-".Length..]));
                Assert.That(Guid.TryParseExact(journal.OperationId, "N", out _), Is.True);
                Assert.That(WorkspaceUpgradeSnapshot.Capture(journal.BackupDirectory).Fingerprint, Is.EqualTo(before));
                Assert.That(journal.Before.Fingerprint, Is.EqualTo(before));
                Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
                Assert.That(journal.StandardOutput, Is.EqualTo(WorkspaceUpgradeSafetyFixture.RehearsalOutput));
                Assert.That(WorkspaceUpgradeSnapshot.Capture(journal.BackupDirectory + "-apply").Fingerprint,
                    Is.EqualTo(journal.Expected.Fingerprint));
                Assert.That(f.Runner.Calls.Single(c => c.Name == "Apply Workspace Upgrade").Directory,
                    Is.EqualTo(journal.BackupDirectory + "-apply"));
                Assert.That(f.Runner.Calls.Any(c => c.Name == "Run Squad Doctor"), Is.False);
            }
            visited.Add(path);
        };
        var result = await f.Apply();
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(visited, Is.EquivalentTo(new[]
            { ".github", @".github\agents", @".github\agents\squad.agent.md", @".squad\templates\charter.md" }));
    }

    [Test]
    public async Task ConcurrentLiveSaveDuringIsolatedCliApplyIsNotOverwritten()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        f.Runner.BeforeApply = () => f.Workspace.CreateFile(@".squad\templates\charter.md", "concurrent live save");
        var result = await f.Apply();
        Assert.That(result.Success, Is.False);
        Assert.That(result.IsPartial, Is.True);
        Assert.That(result.RecoveryState?.Stage, Is.EqualTo("Interrupted"));
        Assert.That(result.ErrorMessage, Does.Contain("changed before write"));
        Assert.That(File.ReadAllText(f.Workspace.GetPath(@".squad\templates\charter.md")), Is.EqualTo("concurrent live save"));
        var apply = f.Runner.Calls.Single(c => c.Name == "Apply Workspace Upgrade");
        Assert.That(apply.Directory, Is.Not.EqualTo(f.Workspace.RootPath));
        Assert.That(File.ReadAllText(Path.Combine(apply.Directory, @".squad\templates\charter.md")), Is.EqualTo("upgraded"));
        Assert.That(f.Runner.Calls.Any(c => c.Name == "Run Squad Doctor"), Is.False);
    }

    [TestCase("existing-file")]
    [TestCase("new-file")]
    [TestCase("deleted-file")]
    [TestCase("new-directory")]
    [TestCase("deleted-directory")]
    public async Task ExactMaterializationBoundaryPreservesConcurrentConflicts(string kind)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        const string deleted = @".squad\obsolete\old.md";
        const string removedDirectory = @".squad\empty";
        f.Workspace.CreateFile(deleted, "obsolete");
        Directory.CreateDirectory(f.Workspace.GetPath(removedDirectory));
        Action<string> mutation = dir =>
        {
            File.Delete(Path.Combine(dir, deleted));
            Directory.Delete(Path.Combine(dir, removedDirectory));
        };
        f.Runner.RehearsalMutation = mutation;
        f.Runner.ApplyMutation = mutation;
        await f.RequirePreview();
        var target = kind switch
        {
            "existing-file" => @".squad\templates\charter.md",
            "new-file" => @".github\agents\squad.agent.md",
            "deleted-file" => deleted,
            "new-directory" => ".github",
            _ => removedDirectory
        };
        var conflict = kind is "new-directory" or "deleted-directory"
            ? Path.Combine(target, "concurrent.txt") : target;
        var reached = false;
        f.Service.BeforeMaterializeFile = path =>
        {
            if (path != target) return;
            reached = true;
            f.Workspace.CreateFile(conflict, "concurrent boundary bytes");
        };
        var result = await f.Apply();
        Assert.That(reached, Is.True);
        Assert.That(result.Success, Is.False);
        Assert.That(result.IsPartial, Is.True);
        Assert.That(result.RecoveryState?.Stage, Is.EqualTo("Interrupted"));
        Assert.That(File.ReadAllText(f.Workspace.GetPath(conflict)), Is.EqualTo("concurrent boundary bytes"));
        Assert.That(f.Runner.Calls.Any(c => c.Name == "Run Squad Doctor"), Is.False);
    }

    [TestCase("nonzero", "ApplyFailed")]
    [TestCase("cancel", "Cancelled")]
    [TestCase("exception", "Interrupted")]
    [TestCase("doctor", "DoctorFailed")]
    [TestCase("raw-drift", "ApplyDrift")]
    [TestCase("content-drift", "ApplyDrift")]
    public async Task FailedApplyHasDurableTruthfulJournalAndNoAutomaticRetry(string failure, string stage)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        switch (failure)
        {
            case "nonzero": f.Runner.ApplyResult = WorkspaceUpgradeSafetyFixture.Ok(WorkspaceUpgradeSafetyFixture.RehearsalOutput) with { Success = false, ExitCode = 1 }; break;
            case "cancel": f.Runner.ApplyException = new OperationCanceledException("cancelled after first write"); break;
            case "exception": f.Runner.ApplyException = new IOException("process interrupted"); break;
            case "doctor": f.Runner.DoctorResult = WorkspaceUpgradeSafetyFixture.Ok(WorkspaceUpgradeSafetyFixture.DoctorOutput.Replace("0 failed", "1 failed")); break;
            case "raw-drift": f.Runner.ApplyResult = WorkspaceUpgradeSafetyFixture.Ok(WorkspaceUpgradeSafetyFixture.RehearsalOutput + "\nunknown"); break;
            case "content-drift": f.Runner.ApplyMutation = dir => File.WriteAllText(Path.Combine(dir, @".squad\templates\charter.md"), "unexpected partial bytes"); break;
        }
        var result = await f.Apply();
        var reopened = f.NewService();
        var state = await reopened.GetRecoveryStateAsync(f.Workspace.RootPath);
        Assert.That(result.Success, Is.False);
        Assert.That(result.IsPartial, Is.EqualTo(failure == "doctor"));
        Assert.That(result.RecoveryState?.Stage, Is.EqualTo(stage));
        if (failure != "doctor")
        {
            Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
            Assert.That(f.Runner.Calls.Any(c => c.Name == "Run Squad Doctor"), Is.False);
        }
        else
            Assert.That(File.ReadAllText(f.Workspace.GetPath(@".squad\templates\charter.md")), Is.EqualTo("upgraded"));
        Assert.That(state?.Stage, Is.EqualTo(stage));
        Assert.That(state?.OperationId, Is.EqualTo(result.RecoveryState?.OperationId));
        Assert.That((await reopened.DryRunAsync(f.Candidate, f.Workspace.RootPath)).IsComplete, Is.False);
        Assert.That((await reopened.UpgradeAsync(f.Candidate, f.Workspace.RootPath)).Success, Is.False);
        Assert.That(f.Runner.Calls.Count(c => c.Name == "Apply Workspace Upgrade"), Is.EqualTo(1));
    }

    [Test]
    public async Task RestartReadsApplyingWithoutRetryAndExplicitRecoveryPreservesPending()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        f.Runner.ApplyException = new IOException("interrupted");
        await f.Apply();
        var directory = WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath);
        var journal = WorkspaceUpgradeJournal.Read(directory, f.Workspace.RootPath)!;
        journal.Stage = "Applying"; // persisted state a process kill leaves behind
        journal.Save(directory);
        var restarted = f.NewService();
        Assert.That((await restarted.GetRecoveryStateAsync(f.Workspace.RootPath))?.Stage, Is.EqualTo("Applying"));
        var result = await restarted.RecoverAsync(f.Workspace.RootPath, journal.OperationId);
        Assert.That(result.Success, Is.False, "Recovery is not successful application and must not resolve pending.");
        Assert.That(result.RecoveryState?.Stage, Is.EqualTo("Recovered"));
        Assert.That(await restarted.GetRecoveryStateAsync(f.Workspace.RootPath), Is.Null);
        Assert.That(File.ReadAllText(f.Workspace.GetPath(@".squad\templates\charter.md")), Is.EqualTo("original"));
        Assert.That(File.Exists(f.Workspace.GetPath(@".github\agents\squad.agent.md")), Is.False);
        Assert.That((await restarted.UpgradeAsync(f.Candidate, f.Workspace.RootPath)).Success, Is.False);
    }

    [TestCase("none")]
    [TestCase("interrupted")]
    [TestCase("cancelled")]
    public async Task MaterializationCreatesUpdatesAndDeletesAndPartialRecoveryRestoresOriginal(string interruption)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        const string obsolete = @".squad\obsolete\old.md";
        const string empty = @".squad\empty";
        const string lastDelete = @".squad\z";
        const string created = @".github\skills\new-skill\SKILL.md";
        f.Workspace.CreateFile(obsolete, "original obsolete bytes");
        f.Workspace.CreateFile(lastDelete, "last original");
        Directory.CreateDirectory(f.Workspace.GetPath(empty));
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        Action<string> mutation = dir =>
        {
            File.Delete(Path.Combine(dir, obsolete));
            Directory.Delete(Path.Combine(dir, @".squad\obsolete"));
            Directory.Delete(Path.Combine(dir, empty));
            File.Delete(Path.Combine(dir, lastDelete));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, created))!);
            File.WriteAllText(Path.Combine(dir, created), "new skill");
        };
        f.Runner.RehearsalMutation = mutation;
        f.Runner.ApplyMutation = mutation;
        await f.RequirePreview();
        if (interruption != "none")
            f.Service.BeforeMaterializeFile = path =>
            {
                if (path != lastDelete) return;
                if (interruption == "cancelled")
                    throw new OperationCanceledException("cancelled after materializing files");
                throw new IOException("interrupted after materializing files");
            };
        var result = await f.Apply();
        Assert.That(result.Success, Is.EqualTo(interruption == "none"), result.ErrorMessage);
        Assert.That(result.IsPartial, Is.EqualTo(interruption != "none"));
        Assert.That(File.ReadAllText(f.Workspace.GetPath(@".squad\templates\charter.md")), Is.EqualTo("upgraded"));
        Assert.That(File.ReadAllText(f.Workspace.GetPath(@".github\agents\squad.agent.md")), Is.EqualTo("upgraded coordinator"));
        Assert.That(File.ReadAllText(f.Workspace.GetPath(created)), Is.EqualTo("new skill"));
        Assert.That(File.Exists(f.Workspace.GetPath(obsolete)), Is.False);
        Assert.That(Directory.Exists(f.Workspace.GetPath(@".squad\obsolete")), Is.False);
        Assert.That(Directory.Exists(f.Workspace.GetPath(empty)), Is.False);
        Assert.That(File.Exists(f.Workspace.GetPath(lastDelete)), Is.EqualTo(interruption != "none"));
        var directory = WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath);
        var journal = WorkspaceUpgradeJournal.Read(directory, f.Workspace.RootPath)!;
        Assert.That(WorkspaceUpgradeSnapshot.Capture(journal.BackupDirectory).Fingerprint, Is.EqualTo(before));
        if (interruption == "none")
        {
            Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(journal.Expected.Fingerprint));
            Assert.That(journal.Stage, Is.EqualTo("Succeeded"));
            Assert.That(f.Runner.Calls.Single(c => c.Name == "Run Squad Doctor").Directory, Is.EqualTo(f.Workspace.RootPath));
        }
        else
        {
            var restarted = f.NewService();
            var state = await restarted.GetRecoveryStateAsync(f.Workspace.RootPath);
            Assert.That(state?.Stage, Is.EqualTo(interruption == "cancelled" ? "Cancelled" : "Interrupted"));
            Assert.That(state?.OperationId, Is.EqualTo(journal.OperationId));
            Assert.That(f.Runner.Calls.Any(c => c.Name == "Run Squad Doctor"), Is.False);
            var calls = f.Runner.Calls.Count;
            var recovered = await restarted.RecoverAsync(f.Workspace.RootPath, state!.OperationId);
            Assert.That(recovered.Success, Is.False, "Restoration must not resolve the pending upgrade.");
            Assert.That(recovered.IsPartial, Is.False);
            Assert.That(recovered.RecoveryState?.Stage, Is.EqualTo("Recovered"));
            Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
            Assert.That(File.ReadAllText(f.Workspace.GetPath(obsolete)), Is.EqualTo("original obsolete bytes"));
            Assert.That(Directory.Exists(f.Workspace.GetPath(empty)), Is.True);
            Assert.That(Directory.Exists(f.Workspace.GetPath(".github")), Is.False);
            Assert.That(WorkspaceUpgradeJournal.Read(directory, f.Workspace.RootPath)!.Stage, Is.EqualTo("Recovered"));
            Assert.That(await restarted.GetRecoveryStateAsync(f.Workspace.RootPath), Is.Null);
            Assert.That(f.Runner.Calls, Has.Count.EqualTo(calls));
            Assert.That((await restarted.UpgradeAsync(f.Candidate, f.Workspace.RootPath)).Success, Is.False);
            Assert.That(f.Runner.Calls, Has.Count.EqualTo(calls));
        }
    }

    [Test]
    public async Task FailurePersistenceRetainsOperationLockUntilJournalIsSaved()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        var directory = WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath);
        var failure = new LockObservingException(directory);
        f.Service.BeforeMaterializeFile = _ => throw failure;
        var result = await f.Apply();
        Assert.That(failure.Observed, Is.True);
        Assert.That(result.RecoveryState?.Stage, Is.EqualTo("Interrupted"));
        Assert.That(WorkspaceUpgradeJournal.Read(directory, f.Workspace.RootPath)!.Message,
            Is.EqualTo("fixture failure while lock retained"));
        using var released = WorkspaceUpgradeJournal.Lock(directory);
    }

    private sealed class LockObservingException(string directory) : IOException
    {
        internal bool Observed { get; private set; }
        public override string Message
        {
            get
            {
                Observed = true;
                Assert.Throws<IOException>(() =>
                {
                    using var competing = WorkspaceUpgradeJournal.Lock(directory);
                });
                return "fixture failure while lock retained";
            }
        }
    }

    [Test]
    public async Task StaleRecoveryConfirmationCannotRestoreOrRewriteNewerOperation()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        f.Runner.ApplyException = new IOException("isolated operation A interrupted");
        var first = await f.Apply();
        var reopened = f.NewService();
        var staleState = (await reopened.GetRecoveryStateAsync(f.Workspace.RootPath))!;
        Assert.That(staleState.OperationId, Is.EqualTo(first.RecoveryState?.OperationId));
        Assert.That(staleState.CanRecover, Is.True);
        var recoveredA = await f.Service.RecoverAsync(f.Workspace.RootPath, staleState.OperationId);
        Assert.That(recoveredA.RecoveryState?.Stage, Is.EqualTo("Recovered"));

        f.Runner.ApplyException = null;
        await f.RequirePreview();
        f.Service.BeforeMaterializeFile = path =>
        {
            if (path == @".github\agents\squad.agent.md")
                throw new IOException("operation B interrupted after charter write");
        };
        var second = await f.Apply();
        Assert.That(second.IsPartial, Is.True);
        var currentState = second.RecoveryState!;
        Assert.That(currentState.Stage, Is.EqualTo("Interrupted"));
        Assert.That(currentState.OperationId, Is.Not.EqualTo(staleState.OperationId));
        Assert.That(File.ReadAllText(f.Workspace.GetPath(@".squad\templates\charter.md")), Is.EqualTo("upgraded"));
        var workspaceBefore = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        var journalBefore = File.ReadAllBytes(currentState.JournalPath);
        var directory = WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath);
        var journalB = WorkspaceUpgradeJournal.Read(directory, f.Workspace.RootPath)!;
        var backupBefore = WorkspaceUpgradeSnapshot.Capture(journalB.BackupDirectory).Fingerprint;
        var calls = f.Runner.Calls.Count;

        var rejected = await reopened.RecoverAsync(f.Workspace.RootPath, staleState.OperationId);
        Assert.That(rejected.Success, Is.False);
        Assert.That(rejected.IsPartial, Is.False);
        Assert.That(rejected.ErrorMessage, Does.Contain("confirm recovery again"));
        Assert.That(rejected.RecoveryState?.OperationId, Is.EqualTo(currentState.OperationId));
        Assert.That(rejected.RecoveryState?.Stage, Is.EqualTo(currentState.Stage));
        Assert.That(rejected.RecoveryState?.Message, Is.EqualTo(currentState.Message));
        Assert.That(rejected.RecoveryState?.JournalPath, Is.EqualTo(currentState.JournalPath));
        Assert.That(rejected.RecoveryState?.CanRecover, Is.True);
        Assert.That(rejected.RecoveryState?.CandidateIdentity, Is.EqualTo(currentState.CandidateIdentity));
        Assert.That(rejected.RecoveryState?.StandardOutput, Is.EqualTo(currentState.StandardOutput));
        Assert.That(rejected.RecoveryState?.StandardError, Is.EqualTo(currentState.StandardError));
        Assert.That(rejected.RecoveryState?.Warnings, Is.EqualTo(currentState.Warnings));
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(workspaceBefore));
        Assert.That(File.ReadAllBytes(currentState.JournalPath), Is.EqualTo(journalBefore));
        Assert.That(WorkspaceUpgradeSnapshot.Capture(journalB.BackupDirectory).Fingerprint, Is.EqualTo(backupBefore));
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(calls));

        var recoveredB = await reopened.RecoverAsync(f.Workspace.RootPath, rejected.RecoveryState!.OperationId);
        Assert.That(recoveredB.Success, Is.False);
        Assert.That(recoveredB.RecoveryState?.Stage, Is.EqualTo("Recovered"));
        Assert.That(recoveredB.RecoveryState?.OperationId, Is.EqualTo(currentState.OperationId));
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(journalB.Before.Fingerprint));
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(calls));
    }

    [TestCase("concurrent")]
    [TestCase("new-file")]
    [TestCase("corrupt-backup")]
    public async Task RecoveryPreflightsEverythingAndDoesNotOverwriteConcurrentEdits(string conflict)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        f.Service.BeforeMaterializeFile = path =>
        {
            if (path == @".github\agents\squad.agent.md")
                throw new IOException("interrupted after charter write");
        };
        Assert.That((await f.Apply()).IsPartial, Is.True);
        Assert.That(File.ReadAllText(f.Workspace.GetPath(@".squad\templates\charter.md")), Is.EqualTo("upgraded"));
        var directory = WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath);
        var journal = WorkspaceUpgradeJournal.Read(directory, f.Workspace.RootPath)!;
        if (conflict == "corrupt-backup")
            File.WriteAllText(Path.Combine(journal.BackupDirectory, @".squad\team.md"), "corrupt");
        else if (conflict == "new-file")
            f.Workspace.CreateFile(@".github\new-user-file", "concurrent");
        else
            f.Workspace.CreateFile(@".squad\templates\charter.md", "concurrent");
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        var result = await f.Service.RecoverAsync(f.Workspace.RootPath, journal.OperationId);
        Assert.That(result.Success, Is.False);
        Assert.That(result.RecoveryState?.Stage, Is.Not.EqualTo("Recovered"));
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
        Assert.That(Directory.Exists(journal.BackupDirectory), Is.True);
    }

    [TestCase("""{"version":1,"stateBackend":"local","teamRoot":"..\\external"}""")]
    [TestCase("""{"version":1,"stateBackend":"two-layer"}""")]
    public async Task UnknownExternalOrBackendScopeIsExplicitlyBlocked(string config)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Workspace.CreateFile(@".squad\config.json", config);
        var result = await f.Preview();
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.ErrorMessage, Is.Not.Empty);
        Assert.That(f.Runner.Calls, Is.Empty);
    }

    [Test]
    public void SnapshotRejectsTraversalAndSymlinkEscapesBeforeReading()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        Assert.Throws<InvalidOperationException>(() => WorkspaceUpgradeSnapshot.Resolve(f.Workspace.RootPath, @"..\escape"));
        var link = f.Workspace.GetPath(@".squad\linked");
        // Junction creation requires no developer-mode or symlink privilege.
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("/d"); start.ArgumentList.Add("/c"); start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J"); start.ArgumentList.Add(link); start.ArgumentList.Add(f.Storage.RootPath);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero, process.StandardError.ReadToEnd());
        try
        {
            Assert.Throws<InvalidOperationException>(() => WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath));
        }
        finally { Directory.Delete(link); }
    }

    [Test]
    public async Task ExactSourceBytesAreRequiredNotVersionOrEmbeddedSdk()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var source = new TestWorkspace();
        var cli = Path.GetDirectoryName(Path.GetDirectoryName(f.Candidate.EntryScriptPath)!)!;
        var copiedCli = source.GetPath("squad-cli");
        WorkspaceUpgradeSnapshot.CaptureTree(cli).CopyTo(cli, copiedCli);
        var sdk = Path.Combine(Path.GetDirectoryName(cli)!, "squad-sdk");
        WorkspaceUpgradeSnapshot.CaptureTree(sdk).CopyTo(sdk, source.GetPath("squad-sdk"));
        source.CreateFile(@"squad-cli\dist\cli\core\upgrade.js", "// different implementation, same version");
        var candidate = f.Candidate with { EntryScriptPath = Path.Combine(copiedCli, "dist", "cli-entry.js") };
        var result = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.ErrorMessage, Does.Contain("source bytes differ"));
        Assert.That(f.Runner.Calls, Is.Empty);
    }

    [Test]
    public async Task ExecutableContentDriftWithoutBindingProviderInvalidatesApproval()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Storage.CreateFile("fixture-node.exe", "fake runner executable bytes before");
        var candidate = f.Candidate with { ExecutablePath = f.Storage.GetPath("fixture-node.exe") };
        var preview = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(preview.IsComplete, Is.True, preview.ErrorMessage);
        var probes = f.Resolver.ProbeCalls;
        f.Storage.CreateFile("fixture-node.exe", "fake runner executable bytes after");
        var result = await f.Service.UpgradeAsync(candidate, f.Workspace.RootPath);
        Assert.That(result.Success, Is.False);
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(2));
        Assert.That(f.Resolver.ProbeCalls, Is.EqualTo(probes));
    }

    [Test]
    public async Task RehearsalCannotAuthorizeOverwritingExistingLegacyCasting()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Workspace.CreateFile(@".squad\casting-registry.json", """{"agents":{"Legacy":{"name":"Legacy"}}}""");
        f.Runner.RehearsalMutation = dir => File.WriteAllText(Path.Combine(dir, @".squad\casting-registry.json"), """{"agents":{}}""");
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        var preview = await f.Preview();
        Assert.That(preview.IsComplete, Is.False);
        Assert.That(preview.ErrorMessage, Does.Contain("casting/team state"));
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
        Assert.That((await f.Apply()).Success, Is.False);
    }

    [Test]
    public async Task PristinePinnedPolicyAllowsOnlyPreservingUpgradeAndReopenedPreview()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        var policy = ReadPinnedPolicy(f);
        Assert.That(WorkspaceUpgradeSnapshot.Hash(System.Text.Encoding.UTF8.GetBytes(policy)),
            Is.EqualTo(WorkspaceUpgradeSourceEvidence.PristineCastingPolicyHash));
        foreach (var path in new[] { @".squad\casting\policy.json", @".squad\casting-policy.json" })
        {
            f.Workspace.CreateFile(path, policy);
            Assert.That(SquadWorkspaceMutationSafety.ObserveCastingFile(f.Workspace.GetPath(path), "policy.json")
                .ProtectCasting, Is.True, "The upgrade exception must not authorize ordinary casting writes.");
        }
        Assert.That(SquadWorkspaceMutationSafety.Observe(f.Workspace.RootPath).ProtectCasting, Is.True);
        Assert.DoesNotThrow(() => WorkspaceUpgradeSourceEvidence.ValidateWorkspace(f.Workspace.RootPath));
        f.Bind();
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath);
        await f.RequirePreview();
        Assert.That((await f.Apply()).Success, Is.True);
        WorkspaceUpgradeSourceEvidence.EnsureCastingPreserved(before, WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath));
        var reopened = f.NewService();
        var preview = await reopened.DryRunAsync(f.Candidate, f.Workspace.RootPath);
        Assert.That(preview.Success && preview.IsComplete, Is.True, preview.ErrorMessage);
        Assert.That(SquadWorkspaceMutationSafety.Observe(f.Workspace.RootPath).ProtectCasting, Is.True);
    }

    [TestCase(@".squad\casting\policy.json")]
    [TestCase(@".squad\casting-policy.json")]
    public async Task PristinePolicyExceptionNeverAuthorizesChangingExistingPolicy(string path)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Workspace.CreateFile(path, ReadPinnedPolicy(f));
        f.Runner.RehearsalMutation = dir => File.WriteAllText(Path.Combine(dir, path), "{}");
        var before = WorkspaceUpgradeSnapshot.CaptureTree(f.Workspace.RootPath).Fingerprint;
        var preview = await f.Preview();
        Assert.That(preview.IsComplete, Is.False);
        Assert.That(preview.ErrorMessage, Does.Contain("casting/team state"));
        Assert.That((await f.Apply()).Success, Is.False);
        Assert.That(WorkspaceUpgradeSnapshot.CaptureTree(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
    }

    [TestCase("metadata")]
    [TestCase("version")]
    [TestCase("custom-universes")]
    [TestCase("naming")]
    [TestCase("allowlist")]
    [TestCase("capacity")]
    [TestCase("duplicate")]
    [TestCase("whitespace")]
    [TestCase("truncated")]
    public void UpgradePolicyExceptionRejectsAnythingExceptExactProducerBytes(string kind)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        var policy = ReadPinnedPolicy(f);
        policy = kind switch
        {
            "metadata" => policy.Replace("\"casting_policy_version\"", "\"owner\":\"managed\",\n  \"casting_policy_version\""),
            "version" => policy.Replace("\"1.2\"", "\"2.0\""),
            "custom-universes" => policy.Replace("true", "false"),
            "naming" => policy.Replace("\"descriptive\"", "\"custom\""),
            "allowlist" => policy.Replace("The Usual Suspects", "Unqualified Universe"),
            "capacity" => policy.Replace(": 6,", ": 7,"),
            "duplicate" => policy.Replace("\"casting_policy_version\"", "\"casting_policy_version\":\"1.2\",\n  \"casting_policy_version\""),
            "whitespace" => policy + "\n",
            _ => policy[..^3]
        };
        foreach (var path in new[] { @".squad\casting\policy.json", @".squad\casting-policy.json" })
        {
            f.Workspace.CreateFile(path, policy);
            Assert.That(SquadWorkspaceMutationSafety.ObserveCastingFile(f.Workspace.GetPath(path), "policy.json")
                .ProtectCasting, Is.True);
            Assert.Throws<InvalidOperationException>(() => WorkspaceUpgradeSourceEvidence.ValidateWorkspace(f.Workspace.RootPath), path);
            File.Delete(f.Workspace.GetPath(path));
        }
    }

    [TestCase(@".squad\casting\registry.json", """{"agents":{},"owner":"managed"}""")]
    [TestCase(@".squad\casting\history.json", """{"version":2}""")]
    [TestCase(@".squad\casting-registry.json", """{"agents":{},"unknown":true}""")]
    [TestCase(@".squad\casting-history.json", """{"version":2}""")]
    [TestCase(@".squad\config.json", """{"schemaVersion":"unknown"}""")]
    [TestCase(@".squad\config.json", """{"teamRoot":"elsewhere"}""")]
    public void PristinePolicyDoesNotBypassOtherWorkspaceProtections(string path, string content)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Workspace.CreateFile(@".squad\casting\policy.json", ReadPinnedPolicy(f));
        f.Workspace.CreateFile(@".squad\casting-policy.json", ReadPinnedPolicy(f));
        f.Workspace.CreateFile(path, content);
        Assert.Throws<InvalidOperationException>(() => WorkspaceUpgradeSourceEvidence.ValidateWorkspace(f.Workspace.RootPath));
    }

    [Test]
    public async Task RehearsalCannotIntroduceUnqualifiedPolicyEvenWhenNoneExisted()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Runner.RehearsalMutation = dir =>
            File.WriteAllText(Path.Combine(dir, @".squad\casting\policy.json"), """{"owner":"managed"}""");
        var preview = await f.Preview();
        Assert.That(preview.IsComplete, Is.False);
        Assert.That(preview.ErrorMessage, Does.Contain("unqualified metadata"));
        Assert.That((await f.Apply()).Success, Is.False);
    }

    private static string ReadPinnedPolicy(WorkspaceUpgradeSafetyFixture f) =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(f.Candidate.EntryScriptPath)!)!,
            "templates", "casting-policy.json"));

    [Test]
    public async Task ConcurrentServiceCannotConsumeAnotherServicesPreview()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        await f.RequirePreview();
        Assert.That((await f.NewService().UpgradeAsync(f.Candidate, f.Workspace.RootPath)).Success, Is.False);
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public void DoctorZeroExitCannotMaskFailedOrTruncatedDiagnostics()
    {
        Assert.That(WorkspaceUpgradeSourceEvidence.DoctorPassed(WorkspaceUpgradeSafetyFixture.DoctorOutput, ""), Is.True);
        Assert.That(WorkspaceUpgradeSourceEvidence.DoctorPassed(WorkspaceUpgradeSafetyFixture.DoctorOutput.Replace("0 failed", "1 failed"), ""), Is.False);
        Assert.That(WorkspaceUpgradeSourceEvidence.DoctorPassed("ok", ""), Is.False);
        Assert.That(WorkspaceUpgradeSourceEvidence.DoctorPassed(WorkspaceUpgradeSafetyFixture.DoctorOutput + "\nunknown", ""), Is.False);
        Assert.That(WorkspaceUpgradeSourceEvidence.DoctorPassed(WorkspaceUpgradeSafetyFixture.DoctorOutput.Replace("1 passed", "999999999999999999999 passed"), ""), Is.False);
        var output = WorkspaceUpgradeSafetyFixture.DoctorOutput;
        var check = "\u2705  routing.md found \u2014 file present\n";
        Assert.That(WorkspaceUpgradeSourceEvidence.DoctorPassed(
            output.Replace(check, "").Replace("11 passed", "10 passed"), ""), Is.False,
            "A self-consistent summary must not authorize an omitted required check.");
        Assert.That(WorkspaceUpgradeSourceEvidence.DoctorPassed(
            output.Replace("routing.md found", "unknown check"), ""), Is.False);
        Assert.That(WorkspaceUpgradeSourceEvidence.DoctorPassed(
            output.Replace(check, check + check).Replace("11 passed", "12 passed"), ""), Is.False);
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\config.json", "{}");
        Assert.That(WorkspaceUpgradeSourceEvidence.DoctorPassed(output, "",
            WorkspaceUpgradeSnapshot.Capture(workspace.RootPath)), Is.False,
            "A present optional config file requires its source-defined check.");
        Assert.That(WorkspaceUpgradeSourceEvidence.DoctorPassed(
            output.Replace("Summary:", "\u2705  config.json valid \u2014 parses as JSON, schema OK\nSummary:")
                .Replace("11 passed", "12 passed"), ""), Is.False, "Misordered optional checks are mixed output.");
    }

    [TestCase("overflow")]
    [TestCase("duplicate")]
    [TestCase("missing-coordinator")]
    [TestCase("traversal")]
    public void PreviewGrammarRejectsAmbiguousOrUnsafeStatements(string kind)
    {
        var output = WorkspaceUpgradeSafetyFixture.PreviewOutput;
        output = kind switch
        {
            "overflow" => output.Replace("overwrite 1 squad", "overwrite 99999999999999999999 squad"),
            "duplicate" => output.Replace("overwrite 1 squad", "overwrite 2 squad")
                .Replace("  overwrite  templates/charter.md", "  overwrite  templates/charter.md\n  overwrite  templates/charter.md"),
            "missing-coordinator" => output.Replace("squad.agent.md does not exist \u2014 would create from template\n", ""),
            _ => output.Replace("templates/charter.md", "../outside")
        };
        Assert.That(WorkspaceUpgradeService.ParseDryRunOutput(output).IsComplete, Is.False);
    }

    [TestCase("0.0.0")]
    [TestCase("0.11.0")]
    [TestCase("0.12.0")]
    public void PreviewRecognizesPinnedBoldSideEffectAndUndefinedInterpolation(string oldVersion)
    {
        var output = WorkspaceUpgradeSafetyFixture.PreviewOutput.Replace("0.11.0", oldVersion)
            .Replace("Dry run\n", "\u001b[1mDry run\u001b[0m\r\n\r\n");
        var result = WorkspaceUpgradeService.ParseDryRunOutput(output, "");
        Assert.That(result.IsComplete, Is.True, result.ErrorMessage);
        Assert.That(result.StandardOutput, Is.EqualTo(output));
    }

    [TestCase("missing-title")]
    [TestCase("missing-interpolation")]
    [TestCase("wrong-interpolation")]
    [TestCase("mixed-combined")]
    [TestCase("duplicate-title")]
    [TestCase("reordered")]
    [TestCase("wrong-version")]
    [TestCase("missing-version")]
    [TestCase("unknown")]
    [TestCase("truncated")]
    [TestCase("stderr")]
    public void PreviewRejectsMalformedMixedOrTruncatedSplitHeader(string kind)
    {
        var output = WorkspaceUpgradeSafetyFixture.PreviewOutput;
        const string header = "Dry run\nundefined \u2014 previewing upgrade from 0.11.0 \u2192 0.12.0\n";
        output = kind switch
        {
            "missing-title" => output.Replace("Dry run\n", ""),
            "missing-interpolation" => output.Replace(header, "Dry run\n"),
            "wrong-interpolation" => output.Replace("undefined", "null"),
            "mixed-combined" => output.Replace("undefined", "Dry run"),
            "duplicate-title" => "Dry run\n" + output,
            "reordered" => output.Replace(header, "undefined \u2014 previewing upgrade from 0.11.0 \u2192 0.12.0\nDry run\n"),
            "wrong-version" => output.Replace("0.12.0", "0.13.0"),
            "missing-version" => output.Replace("0.11.0", ""),
            "unknown" => output.Replace("Dry run\n", "Dry run\nunknown\n"),
            "truncated" => output.Replace("Run without --dry-run to apply.", ""),
            _ => output
        };
        var result = WorkspaceUpgradeService.ParseDryRunOutput(output, kind == "stderr" ? "unexpected" : "");
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.StandardOutput, Is.EqualTo(output));
    }

    [Test]
    public void RehearsalRequiresMandatorySourceStatementsAndTerminalOutput()
    {
        var output = WorkspaceUpgradeSafetyFixture.RehearsalOutput;
        Assert.That(WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(output, ""), Is.True);
        Assert.That(WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(
            output.Replace("\u2713 upgraded squad workflows (1 files)\n", ""), ""), Is.False);
        Assert.That(WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(
            output.Replace("Preserves user state: team.md, decisions/, agents/*/history.md\n", ""), ""), Is.False);
    }

    [Test]
    public void AlreadyCurrentRehearsalHasNoInventedUpgradeTerminal()
    {
        // Source-derived upgrade.js:1038-1073 and runEnsureChecks; not a capture.
        const string current = "Already up to date (v0.12.0)\n" +
            "\u2713 upgraded squad workflows (11 files)\n\u2713 upgraded squad.agent.md\n" +
            "\u2713 synced 19 skills to .github/skills/\n\u2713 refreshed .squad/templates/\n";
        Assert.That(WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(current, ""), Is.True);
        Assert.That(WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(current +
            "Upgrade complete: v0.12.0 \u2192 v0.12.0\nPreserves user state: team.md, decisions/, agents/*/history.md\n", ""), Is.False);
        Assert.That(WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(
            current.Replace("\u2713 upgraded squad.agent.md\n", ""), ""), Is.False);
        Assert.That(WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(
            current.Replace("\u2713 refreshed .squad/templates/\n", ""), ""), Is.False);
        Assert.That(WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(
            current.Replace("Already up to date", "Deja a jour"), ""), Is.False);
        Assert.That(WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(current, "warning"), Is.False);
        Assert.That(WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(current + "unknown\n", ""), Is.False);
    }

    [Test]
    public async Task DisposableExactDependencyClosureRemainsUsableAndIsLocationBound()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var source = new TestWorkspace();
        var candidate = f.CopyQualifiedSource(source);
        var original = WorkspaceUpgradeSourceEvidence.Qualify(f.Candidate);
        var copy = WorkspaceUpgradeSourceEvidence.Qualify(candidate);
        Assert.That(copy.Fingerprint, Is.Not.EqualTo(original.Fingerprint));
        var preview = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(preview.IsComplete, Is.True, preview.ErrorMessage);
        Assert.That((await f.Service.UpgradeAsync(candidate, f.Workspace.RootPath)).Success, Is.True);
    }

    [TestCase(@"jsonc-parser\lib\umd\main.js")]
    [TestCase(@"jsonc-parser\package.json")]
    [TestCase(@"ws\lib\buffer-util.js")]
    [TestCase(@"ws\package.json")]
    [TestCase(@"@opentelemetry\api\build\src\index.js")]
    [TestCase(@"@opentelemetry\api\package.json")]
    public async Task AlteredHoistedDependencyBlocksBeforeAnyVersionProbe(string relative)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var source = new TestWorkspace();
        var candidate = f.CopyQualifiedSource(source);
        File.AppendAllText(source.GetPath(Path.Combine("node_modules", relative)), "\n ");
        var result = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.ErrorMessage, Does.Contain("dependency"));
        Assert.That(f.Resolver.ProbeCalls, Is.Zero);
        Assert.That(f.Runner.Calls, Is.Empty);
    }

    [TestCase(@"@bradygaster\node_modules\jsonc-parser\package.json")]
    [TestCase(@"@bradygaster\node_modules\ws\package.json")]
    [TestCase(@"@bradygaster\node_modules\@opentelemetry\api\package.json")]
    [TestCase(@"@bradygaster\node_modules\@bradygaster\squad-sdk\package.json")]
    [TestCase(@"bufferutil\package.json")]
    [TestCase(@"bufferutil.js")]
    [TestCase(@"utf-8-validate\package.json")]
    public async Task NearerOrOptionalResolutionCandidatesBlockBeforeAnyVersionProbe(string relative)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var source = new TestWorkspace();
        var candidate = f.CopyQualifiedSource(source);
        source.CreateFile(Path.Combine("node_modules", relative), "{}");
        var result = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.ErrorMessage, Does.Contain("dependency"));
        Assert.That(f.Resolver.ProbeCalls, Is.Zero);
        Assert.That(f.Runner.Calls, Is.Empty);
    }

    [Test]
    public async Task DependencyDriftAfterPreviewBlocksApplyBeforeProbingChangedCode()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var source = new TestWorkspace();
        var candidate = f.CopyQualifiedSource(source);
        var preview = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(preview.IsComplete, Is.True, preview.ErrorMessage);
        var probes = f.Resolver.ProbeCalls;
        File.AppendAllText(source.GetPath(@"node_modules\ws\index.js"), "\n// changed");
        var result = await f.Service.UpgradeAsync(candidate, f.Workspace.RootPath);
        Assert.That(result.Success, Is.False);
        Assert.That(f.Resolver.ProbeCalls, Is.EqualTo(probes));
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task DependencyDriftDuringProbeBlocksCommand()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var source = new TestWorkspace();
        var candidate = f.CopyQualifiedSource(source);
        f.Resolver.Probe = c =>
        {
            File.AppendAllText(source.GetPath(@"node_modules\jsonc-parser\lib\umd\main.js"), "\n// changed");
            return Task.FromResult(c);
        };
        var result = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(result.IsComplete, Is.False);
        Assert.That(f.Resolver.ProbeCalls, Is.EqualTo(1));
        Assert.That(f.Runner.Calls, Is.Empty);
    }

    [Test]
    public async Task DependencyDriftDuringDryRunBlocksRehearsal()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var source = new TestWorkspace();
        var candidate = f.CopyQualifiedSource(source);
        f.Runner.AfterPreview = () => File.AppendAllText(source.GetPath(@"node_modules\ws\index.js"), "\n// changed");
        var result = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(result.IsComplete, Is.False);
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task DependencyDriftDuringApplyBlocksPostApplyProbeAndDoctor()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var source = new TestWorkspace();
        var candidate = f.CopyQualifiedSource(source);
        var preview = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(preview.IsComplete, Is.True, preview.ErrorMessage);
        var probes = -1;
        var before = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint;
        f.Runner.AfterApply = () =>
        {
            probes = f.Resolver.ProbeCalls;
            File.AppendAllText(source.GetPath(@"node_modules\@opentelemetry\api\build\src\index.js"), "\n// changed");
        };
        var result = await f.Service.UpgradeAsync(candidate, f.Workspace.RootPath);
        Assert.That(result.Success, Is.False);
        Assert.That(result.IsPartial, Is.False);
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(before));
        Assert.That(probes, Is.GreaterThan(0));
        Assert.That(f.Resolver.ProbeCalls, Is.EqualTo(probes));
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task LinkedDependencyPackageBlocksBeforeProbe()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var source = new TestWorkspace();
        var candidate = f.CopyQualifiedSource(source);
        var link = source.GetPath(@"node_modules\ws");
        var target = source.GetPath("linked-ws");
        Directory.Move(link, target);
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("/d"); start.ArgumentList.Add("/c"); start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J"); start.ArgumentList.Add(link); start.ArgumentList.Add(target);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero, process.StandardError.ReadToEnd());
        try
        {
            var result = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
            Assert.That(result.IsComplete, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("linked").IgnoreCase);
            Assert.That(f.Resolver.ProbeCalls, Is.Zero);
            Assert.That(f.Runner.Calls, Is.Empty);
        }
        finally { Directory.Delete(link); }
    }

    [TestCase("NODE_OPTIONS", "--require unsafe.js")]
    [TestCase("NODE_PATH", @"C:\unqualified")]
    [NonParallelizable]
    public async Task NodeResolutionOverridesBlockBeforeProbe(string name, string value)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        var prior = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, value);
            var result = await f.Preview();
            Assert.That(result.IsComplete, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain(name));
            Assert.That(f.Resolver.ProbeCalls, Is.Zero);
            Assert.That(f.Runner.Calls, Is.Empty);
        }
        finally { Environment.SetEnvironmentVariable(name, prior); }
    }

    [TestCase(@".node_modules\bufferutil.js")]
    [TestCase(@".node_libraries\utf-8-validate\package.json")]
    [NonParallelizable]
    public async Task OptionalNativeGlobalFallbackCannotEscapeQualification(string relative)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var home = new TestWorkspace();
        home.CreateFile(relative, "{}");
        var prior = Environment.GetEnvironmentVariable("USERPROFILE");
        try
        {
            Environment.SetEnvironmentVariable("USERPROFILE", home.RootPath);
            var result = await f.Preview();
            Assert.That(result.IsComplete, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("dependency"));
            Assert.That(f.Resolver.ProbeCalls, Is.Zero);
            Assert.That(f.Runner.Calls, Is.Empty);
        }
        finally { Environment.SetEnvironmentVariable("USERPROFILE", prior); }
    }

    [Test]
    public async Task OptionalNativeNodePrefixFallbackCannotEscapeQualification()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        f.Storage.CreateFile("node.exe", "fake command runner executable");
        f.Storage.CreateFile(@"lib\node\bufferutil\package.json", "{}");
        var candidate = f.Candidate with { ExecutablePath = f.Storage.GetPath("node.exe") };
        var result = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.ErrorMessage, Does.Contain("dependency"));
        Assert.That(f.Resolver.ProbeCalls, Is.Zero);
        Assert.That(f.Runner.Calls, Is.Empty);
    }
}

// All workspace writes and journals are disposable. Commands and probes are
// fakes; qualification reads the actual locally available pinned source artifact.
// Output below uses statements in that artifact, not a claimed producer capture.
internal sealed class WorkspaceUpgradeSafetyFixture : IDisposable
{
    internal const string PreviewOutput =
        "Dry run\nundefined \u2014 previewing upgrade from 0.11.0 \u2192 0.12.0\n" +
        "squad.agent.md does not exist \u2014 would create from template\n" +
        "Would overwrite 1 squad-owned file(s):\n  overwrite  templates/charter.md\nRun without --dry-run to apply.\n";
    internal const string RehearsalOutput =
        "\u2713 upgraded coordinator from 0.11.0 to 0.12.0\n" +
        "\u2713 upgraded 1 squad-owned files\n\u2713 upgraded squad workflows (1 files)\n" +
        "\u2713 refreshed .squad/templates/\nUpgrade complete: v0.11.0 \u2192 v0.12.0\n" +
        "Preserves user state: team.md, decisions/, agents/*/history.md\n";
    internal const string DoctorOutput =
        "\U0001FA7A Squad Doctor\n\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\nMode: local\n" +
        "\u2705  .squad/ directory exists \u2014 directory present\n" +
        "\u2705  team.md found with ## Members header \u2014 file present, header found\n" +
        "\u2705  routing.md found \u2014 file present\n" +
        "\u2705  agents/ directory exists \u2014 directory present (0 agents)\n" +
        "\u2705  casting/registry.json exists \u2014 file present, valid JSON\n" +
        "\u2705  decisions.md exists \u2014 file present\n" +
        "\u2705  .github/agents/squad.agent.md \u2014 file present (Copilot agent discovery file)\n" +
        "\u2705  Node.js \u226522.5.0 (node:sqlite) \u2014 v22.5.0 \u2014 node:sqlite available\n" +
        "\u2705  vscode-jsonrpc exports field \u2014 exports field present with ./node subpath\n" +
        "\u2705  copilot-sdk session.js ESM patch \u2014 session.js imports use .js extension\n" +
        "\u2705  Copilot CLI available \u2014 copilot CLI reachable\n" +
        "Summary: 11 passed, 0 failed, 0 warnings, 0 info\n";
    internal TestWorkspace Workspace { get; } = new();
    internal TestWorkspace Storage { get; } = new();
    internal SafetyRunner Runner { get; } = new();
    internal SafetyResolver Resolver { get; } = new();
    internal ResolvedCliCandidate Candidate { get; }
    internal WorkspaceUpgradeService Service { get; }

    internal WorkspaceUpgradeSafetyFixture()
    {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, SquadCliCommands.LocalCliEntryPath)))
            root = root.Parent;
        if (root is null)
            throw new InvalidOperationException("Safety tests require the repository's locally available 0.12.0 CLI artifact. No packages are fetched.");
        var node = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(p => Path.Combine(p.Trim('"'), "node.exe")).First(File.Exists);
        Candidate = new(CliSelectionMode.Auto, CliInstallSource.GlobalNpm, CliRuntimeType.NodeScript,
            Path.GetFullPath(node), Path.Combine(root.FullName, SquadCliCommands.LocalCliEntryPath), "0.12.0", true,
            CliCapabilityStatus.Supported, null, new(null, false, null, null));
        Workspace.CreateFile(@".squad\team.md", "# Team\n## Members\n");
        Workspace.CreateFile(@".squad\casting\registry.json", """{"agents":{}}""");
        Workspace.CreateFile(@".squad\templates\charter.md", "original");
        Service = NewService();
    }

    internal WorkspaceUpgradeService NewService() => new(Runner, new SquadInstallerService(Runner, Resolver), Resolver)
    { StorageRoot = Storage.RootPath };
    internal ResolvedCliCandidate CopyQualifiedSource(TestWorkspace destination)
    {
        var cli = Path.GetDirectoryName(Path.GetDirectoryName(Candidate.EntryScriptPath)!)!;
        var modules = Path.GetDirectoryName(Path.GetDirectoryName(cli)!)!;
        foreach (var package in new[] { @"@bradygaster\squad-cli", @"@bradygaster\squad-sdk",
                     "jsonc-parser", "ws", @"@opentelemetry\api" })
        {
            var from = Path.Combine(modules, package);
            WorkspaceUpgradeSnapshot.CaptureTree(from).CopyTo(from, destination.GetPath(Path.Combine("node_modules", package)));
        }
        return Candidate with
        {
            EntryScriptPath = destination.GetPath(@"node_modules\@bradygaster\squad-cli\dist\cli-entry.js")
        };
    }
    internal void Bind(Func<bool>? current = null)
    {
        var binding = new SquadRuntimeBinding(Workspace.RootPath, 1, Candidate, SquadRuntimeCompatibility.Assess(Candidate),
            SquadWorkspaceMutationSafety.Observe(Workspace.RootPath), current ?? (() => true));
        Service.RuntimeBindingProvider = () => binding;
    }
    internal Task<WorkspaceUpgradeDryRunResult> Preview() => Service.DryRunAsync(Candidate, Workspace.RootPath);
    internal async Task RequirePreview()
    {
        var preview = await Preview();
        Assert.That(preview.Success && preview.IsComplete, Is.True, preview.ErrorMessage);
    }
    internal Task<WorkspaceUpgradeResult> Apply() => Service.UpgradeAsync(Candidate, Workspace.RootPath);
    internal static SquadCommandResult Ok(string output) => new(true, 0, output, "", "ok");
    public void Dispose() { Workspace.Dispose(); Storage.Dispose(); }

    internal sealed record Call(ResolvedCliCandidate Candidate, string Directory, string Name, IReadOnlyList<string> Arguments);
    internal sealed class SafetyRunner : ISquadCommandRunner
    {
        internal List<Call> Calls { get; } = [];
        internal SquadCommandResult PreviewResult { get; set; } = Ok(PreviewOutput);
        internal SquadCommandResult ApplyResult { get; set; } = Ok(RehearsalOutput);
        internal SquadCommandResult DoctorResult { get; set; } = Ok(DoctorOutput);
        internal Exception? ApplyException { get; set; }
        internal Action? BeforeApply { get; set; }
        internal Action? AfterPreview { get; set; }
        internal Action? AfterApply { get; set; }
        internal Action? AfterDoctor { get; set; }
        internal Action<string>? RehearsalMutation { get; set; }
        internal Action<string>? ApplyMutation { get; set; }
        internal bool MutateDryRun { get; set; }
        public Task<SquadCommandResult> RunAsync(SquadCliCommandDefinition command, string activeDirectory) =>
            throw new InvalidOperationException("Upgrade must use the exact selected candidate.");
        public Task<SquadCommandResult> RunAsync(ResolvedCliCandidate candidate, string activeDirectory, string displayName,
            IReadOnlyList<string> commandArguments)
        {
            Calls.Add(new(candidate, activeDirectory, displayName, commandArguments.ToArray()));
            if (displayName == "Dry Run Workspace Upgrade")
            {
                if (MutateDryRun) File.WriteAllText(Path.Combine(activeDirectory, @".squad\team.md"), "oops");
                AfterPreview?.Invoke();
                return Task.FromResult(PreviewResult);
            }
            if (displayName == "Run Squad Doctor")
            {
                AfterDoctor?.Invoke();
                return Task.FromResult(DoctorResult);
            }
            if (displayName == "Apply Workspace Upgrade") BeforeApply?.Invoke();
            File.WriteAllText(Path.Combine(activeDirectory, @".squad\templates\charter.md"), "upgraded");
            Directory.CreateDirectory(Path.Combine(activeDirectory, ".github", "agents"));
            File.WriteAllText(Path.Combine(activeDirectory, @".github\agents\squad.agent.md"), "upgraded coordinator");
            if (displayName == "Apply Workspace Upgrade")
            {
                ApplyMutation?.Invoke(activeDirectory);
                AfterApply?.Invoke();
                if (ApplyException is not null) return Task.FromException<SquadCommandResult>(ApplyException);
                return Task.FromResult(ApplyResult);
            }
            RehearsalMutation?.Invoke(activeDirectory);
            return Task.FromResult(Ok(RehearsalOutput));
        }
    }

    internal sealed class SafetyResolver : ISquadCliResolutionService
    {
        internal Func<ResolvedCliCandidate, Task<ResolvedCliCandidate>> Probe { get; set; } = Task.FromResult;
        internal int ResolveCalls { get; private set; }
        internal int ProbeCalls { get; private set; }
        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate candidate)
        {
            ProbeCalls++;
            return Probe(candidate);
        }
        public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir)
        {
            ResolveCalls++;
            throw new InvalidOperationException("Upgrade must never resolve a replacement CLI.");
        }
        public Task<ResolvedCliCandidate> ResolveWithModeAsync(CliSelectionMode mode, string workspaceDir) => ResolveAsync(workspaceDir);
    }
}
