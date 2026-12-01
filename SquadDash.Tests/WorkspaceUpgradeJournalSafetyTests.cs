using System.Diagnostics;
using System.Text.Json.Nodes;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceUpgradeJournalSafetyTests
{
    [TestCase("SchemaVersion")]
    [TestCase("Workspace")]
    [TestCase("Stage")]
    [TestCase("Message")]
    [TestCase("CandidateIdentity")]
    [TestCase("SourceFingerprint")]
    [TestCase("BackupDirectory")]
    [TestCase("Before")]
    [TestCase("Expected")]
    [TestCase("BeforeFingerprint")]
    [TestCase("ExpectedFingerprint")]
    [TestCase("StandardOutput")]
    [TestCase("StandardError")]
    [TestCase("Warnings")]
    public async Task MissingRequiredPropertyBlocksWithoutChangingAnyBytes(string property)
    {
        using var f = new JournalFixture();
        f.Edit(json => json.Remove(property));
        await f.AssertBlocked();
    }

    [TestCase("Before", "null")]
    [TestCase("Expected", "null")]
    [TestCase("Before", "missing-entries")]
    [TestCase("Expected", "missing-entries")]
    [TestCase("Before", "null-entries")]
    [TestCase("Expected", "null-entries")]
    [TestCase("Before", "array-entries")]
    [TestCase("Expected", "array-entries")]
    public async Task IncompleteSnapshotNeverDefaultsToEmpty(string snapshot, string corruption)
    {
        using var f = new JournalFixture();
        f.Edit(json =>
        {
            if (corruption == "null")
                json[snapshot] = null;
            else if (corruption == "missing-entries")
                json[snapshot]!.AsObject().Remove("Entries");
            else
                json[snapshot]!["Entries"] = corruption == "array-entries" ? new JsonArray() : null;
        });
        await f.AssertBlocked();
    }

    [TestCase("unknown-stage")]
    [TestCase("unknown-version")]
    [TestCase("null-metadata")]
    [TestCase("null-warning")]
    [TestCase("unknown-field")]
    [TestCase("duplicate-property")]
    [TestCase("truncated")]
    [TestCase("empty")]
    public async Task InvalidSchemaIsUnreadableNotRecoverable(string corruption)
    {
        using var f = new JournalFixture();
        switch (corruption)
        {
            case "duplicate-property":
                File.WriteAllText(f.JournalPath, File.ReadAllText(f.JournalPath)
                    .Replace("\"SchemaVersion\":1", "\"SchemaVersion\":1,\"SchemaVersion\":1"));
                break;
            case "truncated": File.WriteAllText(f.JournalPath, "{\"Before\":"); break;
            case "empty": File.WriteAllText(f.JournalPath, ""); break;
            default:
                f.Edit(json =>
                {
                    switch (corruption)
                    {
                        case "unknown-stage": json["Stage"] = "MaybeSucceeded"; break;
                        case "unknown-version": json["SchemaVersion"] = 999; break;
                        case "null-metadata": json["StandardOutput"] = null; break;
                        case "null-warning": json["Warnings"] = new JsonArray((JsonNode?)null); break;
                        case "unknown-field": json["Unexpected"] = true; break;
                    }
                });
                break;
        }
        await f.AssertBlocked();
    }

    [TestCase("dotdot")]
    [TestCase("dot")]
    [TestCase("noncanonical")]
    [TestCase("sibling")]
    [TestCase("wrong-name")]
    [TestCase("trailing-separator")]
    [TestCase("relative")]
    public async Task BackupMustBeCanonicalOwnedGuidDirectory(string corruption)
    {
        using var f = new JournalFixture();
        var path = corruption switch
        {
            "dotdot" => f.JournalDirectory + @"\..",
            "dot" => f.JournalDirectory + @"\.",
            "noncanonical" => f.JournalDirectory + @"\child\..\" + Path.GetFileName(f.BackupDirectory),
            "sibling" => Path.Combine(f.Storage.RootPath, Path.GetFileName(f.BackupDirectory)),
            "wrong-name" => Path.Combine(f.JournalDirectory, "backup-not-a-guid"),
            "trailing-separator" => f.BackupDirectory + "\\",
            _ => Path.GetFileName(f.BackupDirectory)
        };
        f.Edit(json => json["BackupDirectory"] = path);
        await f.AssertBlocked();
    }

    [TestCase(@"..\outside")]
    [TestCase(@".squad\..\outside")]
    [TestCase(@".squad\.\team.md")]
    [TestCase(@".squad\\team.md")]
    [TestCase(@".squad\team.md:stream")]
    [TestCase(@".squad\team.md.")]
    [TestCase(@".squad\team.md ")]
    [TestCase(@".squad\NUL.txt")]
    [TestCase(@".squad\bad?name")]
    [TestCase(@"C:\outside")]
    [TestCase(@"\outside")]
    [TestCase(".squad/team.md")]
    [TestCase("unrelated.txt")]
    public async Task UnsafeSnapshotPathsBlockWholeRecovery(string path)
    {
        using var f = new JournalFixture();
        f.Edit(json => json["Expected"]!["Entries"]![path] = new string('A', 64));
        await f.AssertBlocked();
    }

    [TestCase("invalid-hash")]
    [TestCase("invalid-marker")]
    [TestCase("null-hash")]
    [TestCase("case-alias")]
    [TestCase("file-parent")]
    [TestCase("missing-parent")]
    [TestCase("changed-expected")]
    [TestCase("cross-snapshot-alias")]
    [TestCase("empty-before")]
    [TestCase("omitted-before-file")]
    public async Task InvalidOrTamperedSnapshotsCannotAuthorizeRestoration(string corruption)
    {
        using var f = new JournalFixture();
        f.Edit(json =>
        {
            var entries = json["Expected"]!["Entries"]!.AsObject();
            switch (corruption)
            {
                case "invalid-hash": entries[JournalFixture.Coordinator] = "not-sha256"; break;
                case "invalid-marker": entries[".squad"] = "Directory"; break;
                case "null-hash": entries[JournalFixture.Coordinator] = null; break;
                case "case-alias": entries[JournalFixture.Coordinator.ToUpperInvariant()] = new string('A', 64); break;
                case "file-parent": entries[".squad"] = new string('A', 64); break;
                case "missing-parent": entries.Remove(@".github\agents"); break;
                case "changed-expected": entries[JournalFixture.Coordinator] = new string('A', 64); break;
                case "cross-snapshot-alias":
                    entries.Remove(JournalFixture.Coordinator);
                    entries[@".github\agents\SQUAD.AGENT.MD"] = new string('A', 64);
                    break;
                default:
                    // Even a recomputed digest must not excuse omitted original backup files.
                    var before = f.Journal.Before;
                    if (corruption == "empty-before") before.Entries.Clear();
                    else before.Entries.Remove(@".squad\team.md");
                    json["Before"] = System.Text.Json.JsonSerializer.SerializeToNode(before);
                    json["BeforeFingerprint"] = before.Fingerprint;
                    break;
            }
        });
        await f.AssertBlocked();
    }

    [TestCase("changed-file")]
    [TestCase("deleted-file")]
    [TestCase("extra-scoped-file")]
    [TestCase("extra-unscoped-file")]
    [TestCase("extra-empty-directory")]
    [TestCase("extra-git-ref")]
    public async Task IndependentBackupCaptureMustExactlyMatchOriginal(string corruption)
    {
        using var f = new JournalFixture();
        var original = Path.Combine(f.BackupDirectory, JournalFixture.Coordinator);
        switch (corruption)
        {
            case "changed-file": File.WriteAllText(original, "tampered backup"); break;
            case "deleted-file": File.Delete(original); break;
            case "extra-scoped-file": File.WriteAllText(Path.Combine(f.BackupDirectory, @".squad\extra"), "extra"); break;
            case "extra-unscoped-file": File.WriteAllText(Path.Combine(f.BackupDirectory, "extra"), "extra"); break;
            case "extra-empty-directory": Directory.CreateDirectory(Path.Combine(f.BackupDirectory, "extra")); break;
            case "extra-git-ref": File.WriteAllText(Path.Combine(f.BackupDirectory, @".git\refs\extra"), "extra"); break;
        }
        await f.AssertBlocked();
    }

    [Test]
    public async Task LockedJournalSurfacesUnreadableStateWithoutAlteringBytes()
    {
        using var f = new JournalFixture();
        var original = File.ReadAllBytes(f.JournalPath);
        var workspace = WholeTree(f.Workspace.RootPath);
        using (var locked = new FileStream(f.JournalPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var state = await f.Service.GetRecoveryStateAsync(f.Workspace.RootPath);
            Assert.That(state?.Stage, Is.EqualTo("Unreadable"));
            Assert.That(state?.CanRecover, Is.False);
            Assert.That((await f.Service.RecoverAsync(f.Workspace.RootPath, f.OperationId)).Success, Is.False);
        }
        Assert.That(File.ReadAllBytes(f.JournalPath), Is.EqualTo(original));
        Assert.That(WholeTree(f.Workspace.RootPath), Is.EqualTo(workspace));
    }

    [Test]
    public void DirectRecoveryRevalidatesInMemorySnapshotsBeforeAnyMutation()
    {
        using var f = new JournalFixture();
        var workspace = WholeTree(f.Workspace.RootPath);
        var journal = File.ReadAllBytes(f.JournalPath);
        f.Journal.Before.Entries.Clear();
        f.Journal.BeforeFingerprint = f.Journal.Before.Fingerprint;
        Assert.Throws<InvalidOperationException>(() => f.Journal.Recover(f.JournalDirectory));
        Assert.That(WholeTree(f.Workspace.RootPath), Is.EqualTo(workspace));
        Assert.That(File.ReadAllBytes(f.JournalPath), Is.EqualTo(journal));
    }

    [TestCase("edited-file")]
    [TestCase("new-file")]
    public async Task WholeRecoveryConflictPreflightStillPreservesUnrelatedOriginals(string conflict)
    {
        using var f = new JournalFixture();
        f.Workspace.CreateFile(conflict == "edited-file" ? @".squad\team.md" : @".squad\new-user-file", "concurrent");
        var workspace = WholeTree(f.Workspace.RootPath);
        var result = await f.Service.RecoverAsync(f.Workspace.RootPath, f.OperationId);
        Assert.That(result.Success, Is.False);
        Assert.That(result.RecoveryState?.Stage, Is.Not.EqualTo("Recovered"));
        Assert.That(result.ErrorMessage, Does.Contain("conflict").IgnoreCase);
        Assert.That(WholeTree(f.Workspace.RootPath), Is.EqualTo(workspace));
    }

    [Test]
    public async Task CompleteJournalRoundTripsAndRecoversWithoutRestrictingGitBranchNames()
    {
        using var f = new JournalFixture();
        var journal = WorkspaceUpgradeJournal.Read(f.JournalDirectory, f.Workspace.RootPath)!;
        Assert.That(journal.SchemaVersion, Is.EqualTo(1));
        Assert.That(journal.BeforeFingerprint, Is.EqualTo(journal.Before.Fingerprint));
        Assert.That(journal.ExpectedFingerprint, Is.EqualTo(journal.Expected.Fingerprint));
        Assert.That((await f.Service.GetRecoveryStateAsync(f.Workspace.RootPath))?.CanRecover, Is.True);
        var result = await f.Service.RecoverAsync(f.Workspace.RootPath, f.OperationId);
        Assert.That(result.Success, Is.False, "Restoration must not masquerade as successful upgrade application.");
        Assert.That(result.RecoveryState?.Stage, Is.EqualTo("Recovered"));
        Assert.That(WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath).Fingerprint, Is.EqualTo(journal.Before.Fingerprint));
        Assert.That(File.ReadAllText(f.Workspace.GetPath(@".git\HEAD")), Is.EqualTo("ref: refs/heads/review/unrelated-feature\n"));
        Assert.That(await f.Service.GetRecoveryStateAsync(f.Workspace.RootPath), Is.Null);
    }

    [TestCase(@".github\agents\squad.agent.md")]
    [TestCase("package.json")]
    public async Task ProjectExternalHardlinksBlockPreviewBeforeCommandsAndPreserveWholeTrees(string relative)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var external = new TestWorkspace();
        external.CreateFile("external", "{}");
        CreateHardlink(f.Workspace.GetPath(relative), external.GetPath("external"));
        var workspace = WholeTree(f.Workspace.RootPath);
        var outside = WholeTree(external.RootPath);
        var result = await f.Preview();
        Assert.That(result.IsComplete, Is.False);
        Assert.That(result.ErrorMessage, Does.Contain("hardlink").IgnoreCase);
        Assert.That(f.Runner.Calls, Is.Empty);
        Assert.That(WholeTree(f.Workspace.RootPath), Is.EqualTo(workspace));
        Assert.That(WholeTree(external.RootPath), Is.EqualTo(outside));
    }

    [Test]
    public async Task HardlinkIntroducedAfterPreviewBlocksApplyWithoutChangingExternalBytes()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var external = new TestWorkspace();
        await f.RequirePreview();
        var target = f.Workspace.GetPath(@".squad\templates\charter.md");
        external.CreateFile("external", File.ReadAllText(target));
        File.Delete(target);
        CreateHardlink(target, external.GetPath("external"));
        var workspace = WholeTree(f.Workspace.RootPath);
        var outside = WholeTree(external.RootPath);
        var result = await f.Apply();
        Assert.That(result.Success, Is.False);
        Assert.That(result.IsPartial, Is.False);
        Assert.That(result.ErrorMessage, Does.Contain("hardlink").IgnoreCase);
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(2));
        Assert.That(WholeTree(f.Workspace.RootPath), Is.EqualTo(workspace));
        Assert.That(WholeTree(external.RootPath), Is.EqualTo(outside));
    }

    [TestCase("source")]
    [TestCase("destination")]
    public void CopyPreflightsEveryHardlinkBeforeCreatingAnyOutput(string location)
    {
        using var source = new TestWorkspace();
        using var destination = new TestWorkspace();
        using var external = new TestWorkspace();
        source.CreateFile(@".squad\a-first", "first");
        source.CreateFile(JournalFixture.Coordinator, "original");
        var snapshot = WorkspaceUpgradeSnapshot.Capture(source.RootPath);
        external.CreateFile("external", "original");
        var targetRoot = location == "source" ? source : destination;
        var target = targetRoot.GetPath(JournalFixture.Coordinator);
        if (File.Exists(target)) File.Delete(target);
        CreateHardlink(target, external.GetPath("external"));
        var originalSource = WholeTree(source.RootPath);
        var originalDestination = WholeTree(destination.RootPath);
        var outside = WholeTree(external.RootPath);
        Assert.Throws<InvalidOperationException>(() => snapshot.CopyTo(source.RootPath, destination.RootPath));
        Assert.That(WholeTree(source.RootPath), Is.EqualTo(originalSource));
        Assert.That(WholeTree(destination.RootPath), Is.EqualTo(originalDestination));
        Assert.That(WholeTree(external.RootPath), Is.EqualTo(outside));
    }

    [TestCase("workspace")]
    [TestCase("backup")]
    [TestCase("journal")]
    public async Task RecoveryRejectsHardlinksEvenWhenBytesMatchApprovedHashes(string location)
    {
        using var f = new JournalFixture();
        using var external = new TestWorkspace();
        var target = location switch
        {
            "workspace" => f.Workspace.GetPath(JournalFixture.Coordinator),
            "backup" => Path.Combine(f.BackupDirectory, JournalFixture.Coordinator),
            _ => f.JournalPath
        };
        File.WriteAllBytes(external.GetPath("external"), File.ReadAllBytes(target));
        File.Delete(target);
        CreateHardlink(target, external.GetPath("external"));
        var outside = WholeTree(external.RootPath);
        await f.AssertBlocked();
        Assert.That(WholeTree(external.RootPath), Is.EqualTo(outside));
    }

    [Test]
    public void HandleRecheckRejectsHardlinkIntroducedAfterPathPreflight()
    {
        using var workspace = new TestWorkspace();
        using var external = new TestWorkspace();
        workspace.CreateFile("file", "original");
        WorkspaceUpgradeSnapshot.AssertSafePath(workspace.GetPath("file"));
        external.CreateFile("external", "original");
        File.Delete(workspace.GetPath("file"));
        CreateHardlink(workspace.GetPath("file"), external.GetPath("external"));
        using (var stream = new FileStream(workspace.GetPath("file"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<InvalidOperationException>(() =>
                WorkspaceUpgradeSnapshot.AssertSafeFileHandle(stream.SafeFileHandle, workspace.GetPath("file")));
        Assert.That(File.ReadAllText(external.GetPath("external")), Is.EqualTo("original"));
    }

    [Test]
    public void WorkspaceAndSourceTreeSnapshotsRejectHardlinkedFileReads()
    {
        using var workspace = new TestWorkspace();
        using var external = new TestWorkspace();
        external.CreateFile("external", "private external bytes");
        var target = workspace.GetPath(JournalFixture.Coordinator);
        CreateHardlink(target, external.GetPath("external"));
        var before = WholeTree(workspace.RootPath);
        var outside = WholeTree(external.RootPath);
        Assert.Throws<InvalidOperationException>(() => WorkspaceUpgradeSnapshot.AssertSafePath(target));
        Assert.Throws<InvalidOperationException>(() => WorkspaceUpgradeSnapshot.ReadFileBytes(target));
        Assert.Throws<InvalidOperationException>(() => WorkspaceUpgradeSnapshot.Capture(workspace.RootPath));
        Assert.Throws<InvalidOperationException>(() => WorkspaceUpgradeSnapshot.CaptureTree(workspace.RootPath));
        Assert.That(WholeTree(workspace.RootPath), Is.EqualTo(before));
        Assert.That(WholeTree(external.RootPath), Is.EqualTo(outside));
    }

    [Test]
    public void DirectoriesAndOrdinarySingleLinkFilesRemainSafe()
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\team.md", "ordinary");
        Assert.DoesNotThrow(() => WorkspaceUpgradeSnapshot.AssertSafePath(workspace.RootPath));
        Assert.DoesNotThrow(() => WorkspaceUpgradeSnapshot.Capture(workspace.RootPath));
        Assert.DoesNotThrow(() => WorkspaceUpgradeSnapshot.CaptureTree(workspace.RootPath));
    }

    private static void CreateHardlink(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/H", link, target })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero, process.StandardError.ReadToEnd());
    }

    // Deliberately independent of the guarded snapshot: assertions must also
    // include unrelated files and the external endpoint of disposable hardlinks.
    private static SortedDictionary<string, string> WholeTree(string root)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
            result.Add(Path.GetRelativePath(root, entry), Directory.Exists(entry) ? "directory" :
                Convert.ToBase64String(File.ReadAllBytes(entry)));
        return result;
    }

    private sealed class JournalFixture : IDisposable
    {
        internal const string Coordinator = @".github\agents\squad.agent.md";
        internal TestWorkspace Workspace { get; } = new();
        internal TestWorkspace Storage { get; } = new();
        internal string JournalDirectory { get; }
        internal string BackupDirectory { get; }
        internal string JournalPath => Path.Combine(JournalDirectory, "journal.json");
        internal string OperationId => Journal.State(JournalPath).OperationId;
        internal WorkspaceUpgradeJournal Journal { get; }
        internal WorkspaceUpgradeService Service { get; }

        internal JournalFixture()
        {
            Workspace.CreateFile(@".squad\team.md", "original team");
            Workspace.CreateFile(Coordinator, "original coordinator");
            Workspace.CreateFile("package.json", "{}");
            Workspace.CreateFile("unrelated.txt", "not in upgrade scope");
            Workspace.CreateFile(@".git\HEAD", "ref: refs/heads/review/unrelated-feature\n");
            Workspace.CreateFile(@".git\config", "[core]\nrepositoryformatversion = 0\n");
            Workspace.CreateFile(@"node_modules\vscode-jsonrpc\package.json", "{}");
            Directory.CreateDirectory(Workspace.GetPath(@".squad\empty"));
            JournalDirectory = WorkspaceUpgradeJournal.DirectoryFor(Storage.RootPath, Workspace.RootPath);
            BackupDirectory = Path.Combine(JournalDirectory, "backup-" + Guid.NewGuid().ToString("N"));
            var before = WorkspaceUpgradeSnapshot.Capture(Workspace.RootPath);
            before.CopyTo(Workspace.RootPath, BackupDirectory);
            Workspace.CreateFile(Coordinator, "upgraded coordinator");
            Workspace.CreateFile(@".squad\new-generated-file", "generated");
            Journal = new()
            {
                Workspace = Workspace.RootPath, BackupDirectory = BackupDirectory,
                Before = before, Expected = WorkspaceUpgradeSnapshot.Capture(Workspace.RootPath),
                CandidateIdentity = "disposable fake candidate", SourceFingerprint = "disposable source evidence",
                Stage = "Applying", Message = "Interrupted fixture"
            };
            Journal.Save(JournalDirectory);
            var runner = new WorkspaceUpgradeSafetyFixture.SafetyRunner();
            var resolver = new WorkspaceUpgradeSafetyFixture.SafetyResolver();
            Service = new(runner, new SquadInstallerService(runner, resolver), resolver) { StorageRoot = Storage.RootPath };
        }

        internal void Edit(Action<JsonObject> edit)
        {
            var json = JsonNode.Parse(File.ReadAllText(JournalPath))!.AsObject();
            edit(json);
            File.WriteAllText(JournalPath, json.ToJsonString());
        }

        internal async Task AssertBlocked()
        {
            var workspace = WholeTree(Workspace.RootPath);
            var backup = WholeTree(BackupDirectory);
            var journal = File.ReadAllBytes(JournalPath);
            var state = await Service.GetRecoveryStateAsync(Workspace.RootPath);
            Assert.That(state?.Stage, Is.EqualTo("Unreadable"));
            Assert.That(state?.CanRecover, Is.False);
            var result = await Service.RecoverAsync(Workspace.RootPath, OperationId);
            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Is.Not.Null.And.Not.Empty);
            Assert.That(result.RecoveryState?.Stage, Is.Not.EqualTo("Recovered"));
            Assert.That(WholeTree(Workspace.RootPath), Is.EqualTo(workspace));
            Assert.That(WholeTree(BackupDirectory), Is.EqualTo(backup));
            Assert.That(File.ReadAllBytes(JournalPath), Is.EqualTo(journal));
        }

        public void Dispose()
        {
            Workspace.Dispose();
            Storage.Dispose();
        }
    }
}
