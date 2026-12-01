using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class WorkspaceUpgradeLifecycleCharacterizationTests
{
    private static string RepositoryRoot
    {
        get
        {
            var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "SquadDash.Tests", "Fixtures",
                        "SquadCompatibility", "upgrade-output.v1.json")))
                    return directory.FullName;
                directory = directory.Parent;
            }
            throw new DirectoryNotFoundException("Compatibility fixture source checkout is required.");
        }
    }

    private static JsonElement OutputFixture()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot,
            "SquadDash.Tests", "Fixtures", "SquadCompatibility", "upgrade-output.v1.json")));
        return document.RootElement.Clone();
    }

    private static SquadCommandResult Output(string id)
    {
        var sample = OutputFixture().GetProperty("samples").EnumerateArray()
            .Single(value => value.GetProperty("id").GetString() == id);
        return new(sample.GetProperty("exitCode").GetInt32() == 0,
            sample.GetProperty("exitCode").GetInt32(), sample.GetProperty("stdout").GetString()!,
            sample.GetProperty("stderr").GetString()!, "synthetic fixture: " + id);
    }

    public static IEnumerable<TestCaseData> BlockedScopes()
    {
        foreach (var topology in new[] { "linked", "external", "worktree", "git-include" })
            foreach (var version in new[] { "0.12.0", "0.13.1", "1.0.0", "2.0.0" })
                yield return new TestCaseData(topology, version);
    }

    [TestCaseSource(nameof(BlockedScopes))]
    public async Task UnqualifiedScope_DeferBlockedApplyAndReadOnlyReopen_PreserveWholeTrees(
        string topology, string version)
    {
        using var fixture = new BlockedScopeFixture(topology, version);
        var before = fixture.Snapshot();
        var store = fixture.OpenStore();
        Assert.That(await store.GetAsync(fixture.Project), Is.EqualTo(WorkspacePendingUpgradeState.None));
        await store.SavePendingAsync(fixture.Project, " " + version + " ");
        var pending = new WorkspacePendingUpgradeState(true, version, null);
        await AssertPending(fixture.SettingsPath, fixture.Project, pending);
        var settings = File.ReadAllBytes(fixture.SettingsPath);
        Assert.That(fixture.Snapshot(), Is.EqualTo(before));
        Assert.That(fixture.Safety.Runner.Calls, Is.Empty, "Defer never runs a command.");

        var preview = await fixture.Safety.Service.DryRunAsync(fixture.Candidate, fixture.Project);
        var apply = await fixture.Safety.Service.UpgradeAsync(fixture.Candidate, fixture.Project);
        Assert.Multiple(() =>
        {
            Assert.That(preview.Success && preview.IsComplete, Is.False);
            Assert.That(preview.ErrorMessage, Is.Not.Empty);
            Assert.That(preview.ErrorMessage, version == "0.12.0"
                ? Does.Contain(topology switch
                {
                    "worktree" => "Worktree",
                    "git-include" => "Git configuration",
                    _ => "External/linked"
                })
                : Does.Contain("qualif"));
            Assert.That(apply.Success, Is.False);
            Assert.That(apply.IsPartial, Is.False);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(fixture.Safety.Runner.Calls, Is.Empty);
            Assert.That(fixture.Safety.Resolver.ResolveCalls, Is.Zero);
        });

        var storage = Capture(fixture.Safety.Storage.RootPath);
        for (var reopen = 0; reopen < 2; reopen++)
        {
            var service = fixture.Safety.NewService();
            Assert.That(await service.GetRecoveryStateAsync(fixture.Project), Is.Null);
            _ = new SquadWorkspaceOpeningService().Open(fixture.Project, fixture.Candidate);
            _ = SquadWorkspaceLayoutResolver.Resolve(fixture.Project);
            _ = new SquadTeamRosterLoader().Load(fixture.Project);
            await AssertPending(fixture.SettingsPath, fixture.Project, pending);
            Assert.That((await service.UpgradeAsync(fixture.Candidate, fixture.Project)).Success, Is.False);
            Assert.That(fixture.Snapshot(), Is.EqualTo(before));
            Assert.That(Capture(fixture.Safety.Storage.RootPath), Is.EqualTo(storage));
            Assert.That(File.ReadAllBytes(fixture.SettingsPath), Is.EqualTo(settings));
        }
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Safety.Runner.Calls, Is.Empty, "Reopen never retries.");
            Assert.That(Directory.EnumerateFiles(fixture.Safety.Storage.RootPath, "journal.json",
                SearchOption.AllDirectories), Is.Empty);
            Assert.That(Directory.EnumerateDirectories(fixture.Safety.Storage.RootPath, "backup-*",
                SearchOption.AllDirectories), Is.Empty,
                "Blocked external scopes require no backup: mutation was never authorized.");
        });
    }

    [TestCase("nonzero", "ApplyFailed")]
    [TestCase("partial", "ApplyFailed")]
    [TestCase("doctor", "DoctorFailed")]
    [TestCase("cancel", "Cancelled")]
    [TestCase("restart", "Applying")]
    public async Task QualifiedLocal_FailureJournalDeferReopenAndExplicitRecovery_PreservePending(
        string failure, string stage)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var settings = new TestWorkspace();
        ConfigureOutputs(f);
        SeedDeclaredScope(f);
        var path = settings.GetPath("settings.json");
        var store = new WorkspacePendingUpgradeStore(new ApplicationSettingsStore(path));
        await store.SavePendingAsync(f.Workspace.RootPath, f.Candidate.Version);
        var pending = new WorkspacePendingUpgradeState(true, "0.12.0", null);
        var pendingBytes = File.ReadAllBytes(path);
        var before = Capture(f.Workspace.RootPath);
        var scopeBefore = WorkspaceUpgradeSnapshot.Capture(f.Workspace.RootPath);
        await f.RequirePreview();
        Assert.That(Capture(f.Workspace.RootPath), Is.EqualTo(before),
            "Both preview and ordinary-upgrade rehearsal are isolated.");

        f.Runner.BeforeApply = () =>
        {
            var journal = ReadJournal(f);
            Assert.That(journal.Stage, Is.EqualTo("Applying"));
            Assert.That(journal.Before.Entries, Is.EqualTo(scopeBefore.Entries));
            Assert.That(WorkspaceUpgradeSnapshot.Capture(journal.BackupDirectory).Entries,
                Is.EqualTo(scopeBefore.Entries), "Every declared scope and existing managed file is backed up.");
            Assert.That(journal.CandidateIdentity, Is.EqualTo(WorkspaceUpgradeSourceEvidence.Identity(f.Candidate)));
            Assert.That(journal.SourceFingerprint, Is.EqualTo(WorkspaceUpgradeSourceEvidence.Qualify(f.Candidate).Fingerprint));
        };
        SetFailure(f, failure);
        var failed = await f.Apply();
        Assert.That(failed.Success, Is.False);
        Assert.That(failed.IsPartial, Is.EqualTo(failure == "doctor"));
        Assert.That(failed.RecoveryState?.Stage, Is.EqualTo(failure == "restart" ? "Interrupted" : stage));
        Assert.That(failed.StandardOutput, Is.EqualTo(ReadJournal(f).StandardOutput));
        Assert.That(failed.StandardError, Is.EqualTo(ReadJournal(f).StandardError));
        if (failure is "nonzero" or "partial")
        {
            Assert.That(failed.StandardError, Is.EqualTo("synthetic apply failure"));
            Assert.That(failed.ErrorMessage, Is.EqualTo("synthetic apply failure"));
        }
        if (failure == "doctor")
            Assert.That(failed.StandardOutput, Does.Contain(Output("doctor-failed-012").StandardOutput));
        if (failure == "restart")
        {
            // Model the last durable state at process loss, not an actual process-kill test.
            var journal = ReadJournal(f);
            journal.Stage = "Applying";
            journal.Save(WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath));
        }
        var afterFailure = failure == "doctor" ? ExpectedApplied(before) : before;
        Assert.That(Capture(f.Workspace.RootPath), Is.EqualTo(afterFailure));
        Assert.That(ReadJournal(f).Stage, Is.EqualTo(stage));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(pendingBytes));
        await AssertPending(path, f.Workspace.RootPath, pending);
        AssertCalls(f, failure == "doctor");

        // Later preserves the original pending version even if the selected CLI changed.
        await store.SavePendingAsync(f.Workspace.RootPath, "2.0.0");
        await AssertPending(path, f.Workspace.RootPath, pending);
        var deferredSettings = Capture(settings.RootPath);
        var storage = Capture(f.Storage.RootPath);
        for (var reopen = 0; reopen < 2; reopen++)
        {
            var reopened = f.NewService();
            Assert.That((await reopened.GetRecoveryStateAsync(f.Workspace.RootPath))?.Stage, Is.EqualTo(stage));
            _ = new SquadWorkspaceOpeningService().Open(f.Workspace.RootPath, f.Candidate);
            await AssertPending(path, f.Workspace.RootPath, pending);
            Assert.That((await reopened.DryRunAsync(f.Candidate, f.Workspace.RootPath)).IsComplete, Is.False);
            Assert.That((await reopened.UpgradeAsync(f.Candidate, f.Workspace.RootPath)).Success, Is.False);
            Assert.That(Capture(f.Workspace.RootPath), Is.EqualTo(afterFailure));
            Assert.That(Capture(f.Storage.RootPath), Is.EqualTo(storage));
            Assert.That(Capture(settings.RootPath), Is.EqualTo(deferredSettings));
            AssertCalls(f, failure == "doctor");
        }

        var recoveryService = f.NewService();
        var recoveryState = await recoveryService.GetRecoveryStateAsync(f.Workspace.RootPath);
        var recovered = await recoveryService.RecoverAsync(f.Workspace.RootPath, recoveryState!.OperationId);
        Assert.Multiple(() =>
        {
            Assert.That(recovered.Success, Is.False, "Recovery is not successful upgrade application.");
            Assert.That(recovered.IsPartial, Is.False);
            Assert.That(recovered.RecoveryState?.Stage, Is.EqualTo("Recovered"));
            Assert.That(Capture(f.Workspace.RootPath), Is.EqualTo(before));
            Assert.That(Directory.Exists(ReadJournal(f).BackupDirectory), Is.True);
        });
        await AssertPending(path, f.Workspace.RootPath, pending);
        var recoveredStorage = Capture(f.Storage.RootPath);
        var restarted = f.NewService();
        Assert.That(await restarted.GetRecoveryStateAsync(f.Workspace.RootPath), Is.Null);
        Assert.That((await restarted.UpgradeAsync(f.Candidate, f.Workspace.RootPath)).Success, Is.False);
        _ = new SquadWorkspaceOpeningService().Open(f.Workspace.RootPath, f.Candidate);
        Assert.That(Capture(f.Workspace.RootPath), Is.EqualTo(before));
        Assert.That(Capture(f.Storage.RootPath), Is.EqualTo(recoveredStorage));
        Assert.That(Capture(settings.RootPath), Is.EqualTo(deferredSettings));
        AssertCalls(f, failure == "doctor");
    }

    [TestCase("concurrent")]
    [TestCase("new-file")]
    [TestCase("intermediate-partial")]
    [TestCase("corrupt-backup")]
    public async Task QualifiedLocal_RecoveryConflictPreservesWholeTreeAndPending(string conflict)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var settings = new TestWorkspace();
        ConfigureOutputs(f);
        SeedDeclaredScope(f);
        var path = settings.GetPath("settings.json");
        await new WorkspacePendingUpgradeStore(new ApplicationSettingsStore(path))
            .SavePendingAsync(f.Workspace.RootPath, f.Candidate.Version);
        var pending = new WorkspacePendingUpgradeState(true, "0.12.0", null);
        var settingsBefore = Capture(settings.RootPath);
        await f.RequirePreview();
        SetFailure(f, "cancel");
        if (conflict == "intermediate-partial")
            f.Runner.AfterApply = () => f.Workspace.CreateFile(@".squad\templates\charter.md", "unrecognized intermediate bytes");
        Assert.That((await f.Apply()).Success, Is.False);
        var journal = ReadJournal(f);
        if (conflict == "corrupt-backup")
            File.WriteAllText(Path.Combine(journal.BackupDirectory, @".squad\team.md"), "corrupt backup");
        else if (conflict == "new-file")
            f.Workspace.CreateFile(@".github\new-user-file.txt", "concurrent new file");
        else if (conflict == "concurrent")
            f.Workspace.CreateFile(@".squad\templates\charter.md", "concurrent user edit");
        var beforeRecovery = Capture(f.Workspace.RootPath);
        var backupBefore = Capture(journal.BackupDirectory);
        var service = f.NewService();
        var recovered = await service.RecoverAsync(f.Workspace.RootPath,
            journal.State(Path.Combine(WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath),
                "journal.json")).OperationId);
        Assert.Multiple(() =>
        {
            Assert.That(recovered.Success, Is.False);
            Assert.That(recovered.RecoveryState?.Stage, Is.Not.EqualTo("Recovered"));
            Assert.That(recovered.ErrorMessage, Does.Contain(conflict == "corrupt-backup" ? "backup" : "conflict"));
            Assert.That(Capture(f.Workspace.RootPath), Is.EqualTo(beforeRecovery),
                "Conflict preflight must precede every restore write.");
            Assert.That(Capture(journal.BackupDirectory), Is.EqualTo(backupBefore));
            Assert.That(Capture(settings.RootPath), Is.EqualTo(settingsBefore));
        });
        await AssertPending(path, f.Workspace.RootPath, pending);
        var recoveryStorage = Capture(f.Storage.RootPath);
        Assert.That(await f.NewService().GetRecoveryStateAsync(f.Workspace.RootPath), Is.Not.Null);
        _ = new SquadWorkspaceOpeningService().Open(f.Workspace.RootPath, f.Candidate);
        Assert.That((await f.NewService().UpgradeAsync(f.Candidate, f.Workspace.RootPath)).Success, Is.False);
        Assert.That(Capture(f.Workspace.RootPath), Is.EqualTo(beforeRecovery));
        Assert.That(Capture(f.Storage.RootPath), Is.EqualTo(recoveryStorage));
        AssertCalls(f, false);
    }

    [Test]
    public async Task QualifiedLocal_ConfirmedApplyAndDoctor_ResolveOnlyThroughExplicitStoreSeam()
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        using var settings = new TestWorkspace();
        ConfigureOutputs(f);
        SeedDeclaredScope(f);
        var path = settings.GetPath("settings.json");
        var store = new WorkspacePendingUpgradeStore(new ApplicationSettingsStore(path));
        await store.SavePendingAsync(f.Workspace.RootPath, f.Candidate.Version);
        var pending = new WorkspacePendingUpgradeState(true, "0.12.0", null);
        var before = Capture(f.Workspace.RootPath);
        await f.RequirePreview();
        var result = await f.Apply();
        Assert.That(result.Success, Is.True);
        Assert.That(result.RecoveryState?.Stage, Is.EqualTo("Succeeded"));
        await AssertPending(path, f.Workspace.RootPath, pending);
        var start = DateTimeOffset.UtcNow;
        await store.SaveResolvedAsync(f.Workspace.RootPath);
        var end = DateTimeOffset.UtcNow;
        var resolved = await new WorkspacePendingUpgradeStore(new ApplicationSettingsStore(path)).GetAsync(f.Workspace.RootPath);
        Assert.That(resolved.IsPending, Is.False);
        Assert.That(resolved.RecordedCliVersion, Is.EqualTo("0.12.0"));
        Assert.That(resolved.ResolvedAt, Is.InRange(start, end));
        Assert.That(Capture(f.Workspace.RootPath), Is.EqualTo(ExpectedApplied(before)));
        var storage = Capture(f.Storage.RootPath);
        var savedSettings = Capture(settings.RootPath);
        _ = new SquadWorkspaceOpeningService().Open(f.Workspace.RootPath, f.Candidate);
        Assert.That(await f.NewService().GetRecoveryStateAsync(f.Workspace.RootPath), Is.Null);
        Assert.That((await f.NewService().UpgradeAsync(f.Candidate, f.Workspace.RootPath)).Success, Is.False);
        Assert.That(Capture(f.Workspace.RootPath), Is.EqualTo(ExpectedApplied(before)));
        Assert.That(Capture(f.Storage.RootPath), Is.EqualTo(storage));
        Assert.That(Capture(settings.RootPath), Is.EqualTo(savedSettings));
        AssertCalls(f, true);
    }

    public static IEnumerable<TestCaseData> OutputSamples() =>
        OutputFixture().GetProperty("samples").EnumerateArray()
            .Select(sample => new TestCaseData(sample.GetProperty("id").GetString()!));

    [TestCaseSource(nameof(OutputSamples))]
    public void VersionedOutputFixtures_AreSyntheticAndFailClosedOutsidePinnedGrammar(string id)
    {
        var sample = OutputFixture().GetProperty("samples").EnumerateArray()
            .Single(value => value.GetProperty("id").GetString() == id);
        var output = Output(id);
        var accepted = sample.GetProperty("kind").GetString() switch
        {
            "preview" => WorkspaceUpgradeService.ParseDryRunOutput(output.StandardOutput, output.StandardError).IsComplete,
            "rehearsal" => WorkspaceUpgradeSourceEvidence.IsKnownRehearsal(output.StandardOutput, output.StandardError),
            "doctor" => WorkspaceUpgradeSourceEvidence.DoctorPassed(output.StandardOutput, output.StandardError),
            _ => throw new AssertionException("Unknown output fixture kind.")
        };
        Assert.That(accepted, Is.EqualTo(sample.GetProperty("expectedGrammarAccepted").GetBoolean()));
        Assert.That(sample.GetProperty("producerCapture").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(sample.GetProperty("provenance").GetString(), Does.StartWith("synthetic"));
        if (sample.GetProperty("selectedVersion").GetString() != "0.12.0")
        {
            Assert.That(sample.GetProperty("sourceQualified").GetBoolean(), Is.False);
            Assert.That(accepted, Is.False);
        }
    }

    [TestCase("preview-012", true)]
    [TestCase("preview-013-unqualified", false)]
    [TestCase("preview-1x-unqualified", false)]
    [TestCase("preview-2x-unqualified", false)]
    [TestCase("preview-mixed", false)]
    public async Task VersionedPreviewFixtures_ExerciseProductionAuthorization(string id, bool expected)
    {
        using var f = new WorkspaceUpgradeSafetyFixture();
        ConfigureOutputs(f);
        var sample = OutputFixture().GetProperty("samples").EnumerateArray()
            .Single(value => value.GetProperty("id").GetString() == id);
        var candidate = f.Candidate with { Version = sample.GetProperty("selectedVersion").GetString() };
        f.Runner.PreviewResult = Output(id);
        var before = Capture(f.Workspace.RootPath);
        var result = await f.Service.DryRunAsync(candidate, f.Workspace.RootPath);
        Assert.That(result.Success && result.IsComplete, Is.EqualTo(expected), result.ErrorMessage);
        Assert.That(Capture(f.Workspace.RootPath), Is.EqualTo(before));
        Assert.That(f.Runner.Calls, Has.Count.EqualTo(expected ? 2 : id == "preview-mixed" ? 1 : 0));
        if (!expected)
        {
            Assert.That(result.ErrorMessage, Is.Not.Empty);
            Assert.That((await f.Service.UpgradeAsync(candidate, f.Workspace.RootPath)).Success, Is.False);
            Assert.That(f.Runner.Calls.Any(call => call.Name == "Apply Workspace Upgrade"), Is.False);
        }
    }

    [Test]
    public void VersionedOutputProvenance_MatchesExactInstalledSourceNotProducerCapture()
    {
        var fixture = OutputFixture();
        Assert.That(fixture.GetProperty("schemaVersion").GetInt32(), Is.EqualTo(1));
        Assert.That(fixture.GetProperty("producerCapture").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(fixture.GetProperty("sourceEvidence").GetProperty("cliTreeSha256").GetString(),
            Is.EqualTo(WorkspaceUpgradeSourceEvidence.CliTreeHash));
        Assert.That(fixture.GetProperty("sourceEvidence").GetProperty("sdkTreeSha256").GetString(),
            Is.EqualTo(WorkspaceUpgradeSourceEvidence.SdkTreeHash));
        foreach (var dependency in fixture.GetProperty("sourceEvidence").GetProperty("executedDependencyTrees").EnumerateArray())
            Assert.That(WorkspaceUpgradeSourceEvidence.TreeHash(Path.Combine(RepositoryRoot, dependency.GetProperty("path").GetString()!)),
                Is.EqualTo(dependency.GetProperty("sha256").GetString()));
        foreach (var source in fixture.GetProperty("sourceFiles").EnumerateArray())
        {
            var path = Path.Combine(RepositoryRoot, source.GetProperty("path").GetString()!);
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            Assert.That(hash, Is.EqualTo(source.GetProperty("sha256").GetString()), path);
        }
        Assert.That(WorkspaceUpgradeSourceEvidence.TreeHash(Path.Combine(RepositoryRoot,
            @"node_modules\@bradygaster\squad-cli")), Is.EqualTo(WorkspaceUpgradeSourceEvidence.CliTreeHash));
        Assert.That(WorkspaceUpgradeSourceEvidence.TreeHash(Path.Combine(RepositoryRoot,
            @"node_modules\@bradygaster\squad-sdk")), Is.EqualTo(WorkspaceUpgradeSourceEvidence.SdkTreeHash));
    }

    private static void ConfigureOutputs(WorkspaceUpgradeSafetyFixture f)
    {
        f.Runner.PreviewResult = Output("preview-012");
        f.Runner.ApplyResult = Output("rehearsal-012");
        f.Runner.DoctorResult = Output("doctor-012");
        Assert.That(f.Runner.ApplyResult.StandardOutput, Is.EqualTo(WorkspaceUpgradeSafetyFixture.RehearsalOutput),
            "The shared fake's rehearsal and the versioned source-derived output must agree.");
    }

    private static void SetFailure(WorkspaceUpgradeSafetyFixture f, string failure)
    {
        if (failure is "nonzero" or "partial")
            f.Runner.ApplyResult = f.Runner.ApplyResult with
            { Success = false, ExitCode = 23, StandardError = "synthetic apply failure", Message = "synthetic apply failure" };
        if (failure == "partial")
            f.Runner.ApplyMutation = dir => File.Delete(Path.Combine(dir, @".github\agents\squad.agent.md"));
        if (failure == "doctor")
            f.Runner.DoctorResult = Output("doctor-failed-012");
        if (failure == "cancel")
            f.Runner.ApplyException = new OperationCanceledException("synthetic cancellation after writes");
        if (failure == "restart")
            f.Runner.ApplyException = new IOException("synthetic interrupted command");
    }

    private static void SeedDeclaredScope(WorkspaceUpgradeSafetyFixture f)
    {
        foreach (var file in new[]
        {
            @".squad\casting\policy.json", @".squad\casting\history.json",
            @".squad\agents\fixture\charter.md", @".squad\agents\fixture\history.md",
            @".squad\routing.md", @".squad\decisions\existing.md", @".squad\casting-registry.json",
            @".squad\casting-policy.json", @".squad\casting-history.json",
            @".github\workflows\existing.yml", @".copilot\skills\existing.txt",
            ".gitignore", ".gitattributes", ".mcp.json",
            @"node_modules\vscode-jsonrpc\package.json", @"node_modules\@github\copilot-sdk\dist\session.js",
            @"node_modules\@bradygaster\squad-cli\package.json", @"node_modules\@bradygaster\squad-sdk\package.json",
            @"node_modules\@bradygaster\squad-cli\node_modules\fixture\package.json",
            @"node_modules\@bradygaster\squad-sdk\node_modules\fixture\package.json",
            "package.json", "go.mod", "requirements.txt", "pyproject.toml", "pom.xml", "build.gradle",
            "build.gradle.kts", "fixture.csproj", "fixture.sln", "fixture.slnx", "fixture.fsproj", "fixture.vbproj"
        })
            f.Workspace.CreateFile(file, file.EndsWith(".json", StringComparison.Ordinal) ? "{}" : "preserve " + file);
        f.Workspace.CreateFile(@".git\config",
            "[core]\nrepositoryformatversion = 0\n[remote \"origin\"]\nurl = https://github.com/fixture/disposable.git\n");
        f.Workspace.CreateFile(@".git\HEAD", "ref: refs/heads/fixture\n");
        f.Workspace.CreateFile(@".git\refs\heads\fixture", "synthetic ref\n");
        f.Workspace.CreateFile(@".git\objects\fixture", "synthetic object\n");
        f.Workspace.CreateFile("unrelated.txt", "outside declared scope, still preserved");
        Directory.CreateDirectory(f.Workspace.GetPath(@".github\agents"));
        Directory.CreateDirectory(f.Workspace.GetPath(@".squad\empty"));
    }

    private static SortedDictionary<string, string> Capture(string root) =>
        CompatibilityTreeSnapshot.Capture(new Dictionary<string, string> { ["root"] = root });

    private static SortedDictionary<string, string> ExpectedApplied(SortedDictionary<string, string> before) =>
        new(before, StringComparer.Ordinal)
        {
            [@"root\.squad\templates\charter.md"] = Hash("upgraded"),
            [@"root\.github\agents\squad.agent.md"] = Hash("upgraded coordinator")
        };

    private static string Hash(string text) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static WorkspaceUpgradeJournal ReadJournal(WorkspaceUpgradeSafetyFixture f) =>
        WorkspaceUpgradeJournal.Read(WorkspaceUpgradeJournal.DirectoryFor(f.Storage.RootPath, f.Workspace.RootPath),
            f.Workspace.RootPath) ?? throw new AssertionException("Production service did not persist its journal.");

    private static async Task AssertPending(string path, string workspace, WorkspacePendingUpgradeState expected)
    {
        Assert.That(await new WorkspacePendingUpgradeStore(new ApplicationSettingsStore(path)).GetAsync(workspace),
            Is.EqualTo(expected));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var entry = document.RootElement.GetProperty("WorkspacePendingUpgradeByWorkspace").EnumerateObject().Single();
        Assert.That(entry.Name, Is.EqualTo(workspace).IgnoreCase);
        Assert.That(entry.Value.Deserialize<WorkspacePendingUpgradeState>(), Is.EqualTo(expected));
    }

    private static void AssertCalls(WorkspaceUpgradeSafetyFixture f, bool doctor)
    {
        Assert.That(f.Runner.Calls.Select(call => call.Name), Is.EqualTo(doctor
            ? new[] { "Dry Run Workspace Upgrade", "Rehearse Workspace Upgrade", "Apply Workspace Upgrade", "Run Squad Doctor" }
            : new[] { "Dry Run Workspace Upgrade", "Rehearse Workspace Upgrade", "Apply Workspace Upgrade" }));
        for (var index = 0; index < f.Runner.Calls.Count; index++)
        {
            var call = f.Runner.Calls[index];
            Assert.That(call.Candidate, Is.EqualTo(f.Candidate));
            Assert.That(call.Arguments, Is.EqualTo(index switch
            {
                0 => new[] { "upgrade", "--dry-run" },
                3 => new[] { "doctor" },
                _ => new[] { "upgrade" }
            }));
            Assert.That(call.Directory, index < 3 ? Is.Not.EqualTo(f.Workspace.RootPath) : Is.EqualTo(f.Workspace.RootPath));
        }
        Assert.That(f.Runner.Calls[0].Directory, Is.EqualTo(f.Runner.Calls[1].Directory));
        Assert.That(Directory.Exists(f.Runner.Calls[0].Directory), Is.False, "Disposable rehearsal tree is removed.");
        Assert.That(f.Resolver.ResolveCalls, Is.Zero, "No replacement CLI resolution is authorized.");
    }

    private sealed class BlockedScopeFixture : IDisposable
    {
        private readonly TestWorkspace _workspace = new();
        private readonly string? _originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        private readonly Dictionary<string, string> _roots;
        internal WorkspaceUpgradeSafetyFixture Safety { get; } = new();
        internal string Project => Safety.Workspace.RootPath;
        internal string SettingsPath => _workspace.GetPath("settings", "settings.json");
        internal ResolvedCliCandidate Candidate { get; }

        internal BlockedScopeFixture(string topology, string version)
        {
            Candidate = Safety.Candidate with { Version = version };
            var profile = _workspace.GetPath("profile");
            var main = _workspace.GetPath("main");
            var linked = _workspace.GetPath("linked", ".squad");
            Environment.SetEnvironmentVariable("APPDATA", profile);
            _workspace.CreateFile(@"main\.git\config", "[core]\nrepositoryformatversion = 0\n");
            _workspace.CreateFile(@"main\.git\HEAD", "ref: refs/heads/fixture\n");
            _workspace.CreateFile(@"main\.git\worktrees\fixture\commondir", "..\\..\n");
            _workspace.CreateFile(@"main\.squad\team.md", "# Old Team\n## Members\n");
            _workspace.CreateFile(@"main\.squad\casting\registry.json", """{"agents":{}}""");
            _workspace.CreateFile(@"linked\.squad\team.md", "# Old Team\n## Members\n");
            _workspace.CreateFile(@"linked\.squad\casting\registry.json", """{"agents":{}}""");
            _workspace.CreateFile(@"profile\squad\projects\fixture\team.md", "# Old Team\n## Members\n");
            _workspace.CreateFile(@"profile\squad\projects\fixture\casting\registry.json", """{"agents":{}}""");
            _workspace.CreateFile(@"external-git\config", "[user]\nname = Fixture\n");
            Safety.Workspace.CreateFile(@".squad\producer-marker.txt", "synthetic old 0.11 state; not a producer capture");
            Safety.Workspace.CreateFile(@".squad\casting-registry.json", """{"agents":{}}""");
            Safety.Workspace.CreateFile(@".git\config", "[core]\nrepositoryformatversion = 0\n");
            Safety.Workspace.CreateFile(@".git\HEAD", "ref: refs/heads/fixture\n");
            Safety.Workspace.CreateFile(@".git\objects\fixture", "preserve git object");
            if (topology == "linked")
                Safety.Workspace.CreateFile(@".squad\config.json",
                    JsonSerializer.Serialize(new { version = 1, teamRoot = linked, stateBackend = "local" }));
            else if (topology == "external")
                Safety.Workspace.CreateFile(@".squad\config.json",
                    """{"version":1,"teamRoot":".","stateLocation":"external","projectKey":"fixture"}""");
            else if (topology == "worktree")
            {
                Directory.Delete(Safety.Workspace.GetPath(".git"), true);
                Safety.Workspace.CreateFile(".git", "gitdir: " + Path.Combine(main, @".git\worktrees\fixture") + "\n");
            }
            else
                Safety.Workspace.CreateFile(@".git\config",
                    "[include]\npath = " + _workspace.GetPath(@"external-git\config").Replace("\\", "/") + "\n");
            _roots = new()
            {
                ["project"] = Project, ["main"] = main, ["linked"] = linked, ["profile"] = profile,
                ["external-git"] = _workspace.GetPath("external-git"), ["absent"] = _workspace.GetPath("absent")
            };
        }

        internal WorkspacePendingUpgradeStore OpenStore() => new(new ApplicationSettingsStore(SettingsPath));
        internal SortedDictionary<string, string> Snapshot() => CompatibilityTreeSnapshot.Capture(_roots);
        public void Dispose()
        {
            Environment.SetEnvironmentVariable("APPDATA", _originalAppData);
            Safety.Dispose();
            _workspace.Dispose();
        }
    }
}
