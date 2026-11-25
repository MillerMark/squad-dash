using System.Security.Cryptography;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class SquadCompatibilityFixtureTests {
    internal sealed record Layout(string Id, string? Config, string Topology, string? ExpectedBackend);

    private static string FixtureDirectory {
        get {
            var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (directory is not null) {
                var path = Path.Combine(directory.FullName, "SquadDash.Tests", "Fixtures", "SquadCompatibility");
                if (Directory.Exists(path)) return path;
                directory = directory.Parent;
            }
            throw new DirectoryNotFoundException("Compatibility fixture source checkout is required.");
        }
    }

    private static Layout[] Layouts() {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureDirectory, "layouts.v1.json")));
        return document.RootElement.GetProperty("layouts").Deserialize<Layout[]>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    public static IEnumerable<TestCaseData> ReadCases() {
        foreach (var layout in Layouts())
            foreach (var version in new string?[] { "0.12.0", "0.13.1", "1.0.0", "2.0.0", null })
                yield return new TestCaseData(layout, version)
                    .SetName($"OfflineRead_{layout.Id}_CLI_{version ?? "unknown"}");
    }

    [TestCaseSource(nameof(ReadCases))]
    public void ReadsAndReopen_PreserveAllResolvedTrees(Layout layout, string? cliVersion) {
        using var workspace = new TestWorkspace();
        var project = workspace.GetPath("project");
        var main = workspace.GetPath("main");
        var linked = workspace.GetPath("linked", ".squad");
        var appData = workspace.GetPath("profile");
        var absent = workspace.GetPath("absent", ".squad");
        var isWorktree = layout.Topology.StartsWith("worktree", StringComparison.Ordinal);
        var configRoot = isWorktree ? main : project;
        var team = layout.Topology switch {
            "linked" or "worktree-linked" => linked,
            "external" => Path.Combine(appData, "squad", "projects", "fixture"),
            "absent" => absent,
            _ => Path.Combine(configRoot, ".squad")
        };
        Directory.CreateDirectory(Path.Combine(project, ".squad"));
        Directory.CreateDirectory(Path.Combine(configRoot, ".squad"));
        Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "fixture"));
        Directory.CreateDirectory(appData);
        if (isWorktree) {
            Directory.Delete(Path.Combine(project, ".squad"));
            File.WriteAllText(Path.Combine(project, ".git"), "gitdir: ..\\main\\.git\\worktrees\\fixture\n");
        }
        else Directory.CreateDirectory(Path.Combine(project, ".git"));
        if (layout.Config is not null)
            File.WriteAllText(Path.Combine(configRoot, ".squad", "config.json"), layout.Config);
        if (layout.Topology != "absent") {
            Directory.CreateDirectory(Path.Combine(team, "agents", "fixture-agent"));
            Directory.CreateDirectory(Path.Combine(team, "casting"));
            File.WriteAllText(Path.Combine(team, "team.md"),
                "# Squad Team\n\n## Members\n\n| Name | Role | Charter | Status |\n|---|---|---|---|\n| Fixture Agent | QA | `.squad/agents/fixture-agent/charter.md` | Active |\n");
            File.WriteAllText(Path.Combine(team, "agents", "fixture-agent", "charter.md"), "# Fixture Agent - QA\n");
            File.WriteAllText(Path.Combine(team, "casting", "registry.json"),
                """{"agents":{"fixture-agent":{"persistent_name":"Fixture Agent","status":"active"}}}""");
        }

        var roots = new Dictionary<string, string> {
            ["project"] = project, ["main"] = main, ["linked"] = linked,
            ["profile"] = appData, ["absent"] = absent
        };
        var watched = new[] { Path.Combine(team, "casting", "history.json"),
            Path.Combine(configRoot, ".squad", "config.json"), Path.Combine(project, ".squad") };
        var before = CompatibilityTreeSnapshot.Capture(roots, watched);
        var originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        Environment.SetEnvironmentVariable("APPDATA", appData);
        try {
            var candidate = new ResolvedCliCandidate(
                CliSelectionMode.Auto, CliInstallSource.Custom, CliRuntimeType.NativeExecutable,
                Path.Combine(project, "never-execute-squad.exe"), null, cliVersion, true,
                CliCapabilityStatus.Unknown, null, new CliUpdateInstruction(null, false, null, null));
            for (var reopen = 0; reopen < 2; reopen++) {
                var resolved = SquadWorkspaceLayoutResolver.Resolve(project);
                var state = new SquadInstallationStateService().GetState(project, candidate);
                var members = new SquadTeamRosterLoader().Load(project);
                Assert.Multiple(() => {
                    Assert.That(resolved, Is.Not.Null);
                    Assert.That(resolved!.TeamSquadFolderPath, Is.EqualTo(team));
                    Assert.That(resolved.StateBackend, Is.EqualTo(layout.ExpectedBackend));
                    Assert.That(state.IsWorkspaceInitialized, Is.EqualTo(layout.Topology != "absent"));
                    Assert.That(members.Any(member => member.Name == "Fixture Agent"),
                        Is.EqualTo(layout.Topology != "absent"));
                    Assert.That(CompatibilityTreeSnapshot.Capture(roots, watched), Is.EqualTo(before));
                });
            }
        }
        finally {
            Environment.SetEnvironmentVariable("APPDATA", originalAppData);
        }
    }

    [Test]
    public void FixturePayload_MatchesImmutableContractHash() {
        using var contract = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(FixtureDirectory, "compatibility-fixture-contract.v1.json")));
        var payload = File.ReadAllText(Path.Combine(FixtureDirectory, "layouts.v1.json")).Replace("\r\n", "\n");
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        Assert.That(hash, Is.EqualTo(contract.RootElement.GetProperty("layoutPayloadSha256").GetString()));
        Assert.That(Layouts().Select(layout => layout.Id), Is.Unique);
        Assert.That(contract.RootElement.GetProperty("embeddedSdk").GetString(), Is.EqualTo("0.9.5-insider.1"));
    }

    [Test]
    public void Contract_KeepsProducerEvidenceSeparateFromPolicyInputsAndSdk() {
        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(FixtureDirectory, "compatibility-fixture-contract.v1.json")));
        var contract = document.RootElement;
        var rows = contract.GetProperty("qualificationRows").EnumerateArray().ToArray();
        Assert.That(rows.Select(row => row.GetProperty("id").GetString()), Is.EquivalentTo(new[] {
            "legacy-012", "legacy-013", "one-x", "two-managed", "two-reading-legacy",
            "unsafe-state", "not-a-downgrade", "unknown-cli"
        }));
        foreach (var row in rows) {
            Assert.That(row.GetProperty("embeddedSdk").GetString(), Is.EqualTo("0.9.5-insider.1"));
            Assert.That(row.GetProperty("target").GetString(), Is.Not.Empty);
            Assert.That(row.GetProperty("status").GetString(), Does.Not.Contain("certified"));
        }
        Assert.That(contract.GetProperty("deterministicRows").GetProperty("workspaceProducer").ValueKind,
            Is.EqualTo(JsonValueKind.Null));
        foreach (var artifact in contract.GetProperty("artifacts").EnumerateArray()) {
            if (artifact.TryGetProperty("status", out var status) &&
                status.GetString()!.StartsWith("blocked", StringComparison.Ordinal)) {
                Assert.That(artifact.GetProperty("artifactSha256").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(artifact.GetProperty("workspaceProvenance").ValueKind, Is.EqualTo(JsonValueKind.Null));
            }
        }
        Assert.That(contract.GetProperty("localIntegration").GetProperty("defaultEnabled").GetBoolean(), Is.False);
        Assert.That(contract.GetProperty("authenticatedManual").GetProperty("defaultEnabled").GetBoolean(), Is.False);
    }

    [TestCase("file")]
    [TestCase("directory")]
    [TestCase("deleted")]
    [TestCase("changed")]
    public void Snapshot_DetectsMissingMembershipAndByteChanges(string change) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile("existing", "before");
        var roots = new Dictionary<string, string> { ["root"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots, [workspace.GetPath("absent")]);
        switch (change) {
            case "file": workspace.CreateFile("absent"); break;
            case "directory": Directory.CreateDirectory(workspace.GetPath("empty")); break;
            case "deleted": File.Delete(workspace.GetPath("existing")); break;
            case "changed": workspace.CreateFile("existing", "after"); break;
        }
        Assert.That(CompatibilityTreeSnapshot.Capture(roots, [workspace.GetPath("absent")]), Is.Not.EqualTo(before));
    }

    [Test, Category("CharacterizedDefect")]
    public void OpeningHelpers_CurrentlyWriteLinkedState_NotAnApprovedOpeningContract() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile("project\\.squad\\config.json",
            """{"version":1,"teamRoot":"..\\linked\\.squad","stateBackend":"orphan"}""");
        workspace.CreateFile("linked\\.squad\\team.md", "# Existing team");
        var roots = new Dictionary<string, string> {
            ["project"] = workspace.GetPath("project"), ["linked"] = workspace.GetPath("linked")
        };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        SquadScribeWorkspaceRepairService.Repair(workspace.GetPath("project"));
        SquadPlanningWorkspaceRepairService.Repair(workspace.GetPath("project"));
        SquadFactCheckerWorkspaceRepairService.Repair(workspace.GetPath("project"));
        SquadInstallerService.EnsureSquadDashUniverseFiles(workspace.GetPath("project"));
        var after = CompatibilityTreeSnapshot.Capture(roots);
        var changes = after.Where(entry => !before.TryGetValue(entry.Key, out var value) || value != entry.Value);
        TestContext.Out.WriteLine("DEFECT OPEN-WRITES (Step 3 must replace with no-write opening assertion):");
        foreach (var change in changes) TestContext.Out.WriteLine(change.Key);
        Assert.That(after, Is.Not.EqualTo(before),
            "Characterization changed: update evidence, never require unsafe opening to stay unsafe.");
        Assert.That(after.Keys.Except(before.Keys).Any(key => key.StartsWith("linked\\", StringComparison.Ordinal)), Is.True);
    }
}
