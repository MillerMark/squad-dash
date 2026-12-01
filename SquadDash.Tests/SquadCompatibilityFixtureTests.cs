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
                foreach (var castingPresent in new[] { false, true })
                    yield return new TestCaseData(layout, version, castingPresent)
                        .SetName($"ProductionOpen_{layout.Id}_CLI_{version ?? "unknown"}_casting_{castingPresent}");
    }

    [TestCaseSource(nameof(ReadCases))]
    [Property("requirementId", "workspace-open-preservation")]
    public async Task ReadsAndReopen_PreserveAllResolvedTrees(Layout layout, string? cliVersion, bool castingPresent) {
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
            File.WriteAllText(Path.Combine(team, "team.md"),
                "# Squad Team\n\n## Members\n\n| Name | Role | Charter | Status |\n|---|---|---|---|\n| Fixture Agent | QA | `.squad/agents/fixture-agent/charter.md` | Active |\n");
            File.WriteAllText(Path.Combine(team, "agents", "fixture-agent", "charter.md"), "# Fixture Agent - QA\n");
            if (castingPresent) {
                Directory.CreateDirectory(Path.Combine(team, "casting"));
                File.WriteAllText(Path.Combine(team, "casting", "registry.json"),
                    """{"agents":{"fixture-agent":{"persistent_name":"Fixture Agent","status":"active"}}}""");
            }
        }

        var roots = new Dictionary<string, string> {
            ["project"] = project, ["main"] = main, ["linked"] = linked,
            ["profile"] = appData, ["absent"] = absent
        };
        var watched = new[] { Path.Combine(team, "casting", "history.json"),
            Path.Combine(team, "casting", "policy.json"), Path.Combine(team, "agents", "scribe"),
            Path.Combine(team, "agents", "rory"), Path.Combine(team, "agents", "fact-checker"),
            Path.Combine(team, "tmp", "host-instructions"), Path.Combine(team, "universes"),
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
                var opening = new SquadWorkspaceOpeningService().Open(project, candidate);
                var resolved = SquadWorkspaceLayoutResolver.Resolve(project);
                var state = opening.InstallationState;
                var members = opening.Members;
                await SquadWorkspaceOpeningService.RestoreHostStateAsync(
                    state.SquadFolderPath,
                    new PlanApprovalRuntime(new DurableApprovalRequestManager(new InboxStore(state.SquadFolderPath)),
                        new ApprovalActionCoordinator(), (_, _, _) =>
                            throw new AssertionException("Opening must not regenerate durable approval evidence.")));
                var expectedBackend = layout.Id == "absent-teamRoot" ? "local" : layout.ExpectedBackend;
                Assert.Multiple(() => {
                    Assert.That(resolved, Is.Not.Null);
                    Assert.That(resolved!.TeamSquadFolderPath, Is.EqualTo(team));
                    Assert.That(resolved.StateBackend, Is.EqualTo(expectedBackend));
                    Assert.That(state.IsWorkspaceInitialized,
                        Is.EqualTo(layout.Topology != "absent" &&
                            layout.Id is not ("external-missing-key" or "minimal-config" or "malformed-json" or "wrong-types" or "missing-version")));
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

    [TestCase("""{"version":1}""", null, false, TestName = "minimal-project-config")]
    [TestCase("""{"version":1,"stateBackend":"future-backend","unknownProperty":{"keep":true}}""",
        "future-backend", true, TestName = "unknown-backend")]
    [Property("requirementId", "workspace-open-preservation")]
    public void ContractExamples_UseProductionOpeningWithoutInitialization(string config, string? backend, bool readOnly) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", config);
        var roots = new Dictionary<string, string> { ["project"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        for (var reopen = 0; reopen < 2; reopen++) {
            var result = new SquadWorkspaceOpeningService().Open(workspace.RootPath, Candidate(workspace, "2.0.0"));
            Assert.Multiple(() => {
                Assert.That(result.InstallationState.WorkspaceLayout!.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Valid));
                Assert.That(result.InstallationState.StateBackend, Is.EqualTo(backend));
                Assert.That(result.InstallationState.RequiresReadOnly, Is.EqualTo(readOnly));
                Assert.That(result.InstallationState.IsWorkspaceInitialized, Is.False);
                Assert.That(result.InstallationState.WorkspaceLayout.Config.SchemaVersion, Is.EqualTo("1"));
                Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
            });
            if (readOnly) {
                Assert.That(string.Join(" ", result.Diagnostics), Does.Contain("unsupported"));
                var issue = WorkspaceIssueFactory.CreateStartupIssue(result.InstallationState);
                Assert.That(issue!.ShowInstallButton, Is.False);
                Assert.That(issue.Title, Does.Contain("read-only"));
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    [Property("requirementId", "workspace-open-preservation")]
    public void ProductionOpening_PreservesAbsentStateAndLegacyAiTeam(bool legacyAiTeam) {
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.GetPath(".git"));
        if (legacyAiTeam)
            workspace.CreateFile(".ai-team\\team.md", "# Existing legacy team");
        var roots = new Dictionary<string, string> { ["project"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots, [workspace.GetPath(".squad")]);
        for (var reopen = 0; reopen < 2; reopen++) {
            var result = new SquadWorkspaceOpeningService().Open(workspace.RootPath, Candidate(workspace, "2.0.0"));
            Assert.That(result.InstallationState.IsWorkspaceInitialized, Is.EqualTo(legacyAiTeam));
            Assert.That(CompatibilityTreeSnapshot.Capture(roots, [workspace.GetPath(".squad")]), Is.EqualTo(before));
        }
    }

    [Test]
    [Property("requirementId", "workspace-open-preservation")]
    public void ProductionOpening_ReportsReadFailureWithoutRepairOrFallbackInitialization() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1}""");
        workspace.CreateFile(".squad\\team.md", "# Existing");
        var roots = new Dictionary<string, string> { ["project"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        using (var locked = File.Open(workspace.GetPath(".squad", "config.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            for (var reopen = 0; reopen < 2; reopen++) {
                var result = new SquadWorkspaceOpeningService().Open(workspace.RootPath, Candidate(workspace, "0.13.1"));
                Assert.That(result.InstallationState.WorkspaceLayout!.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Unreadable));
                Assert.That(result.InstallationState.RequiresReadOnly, Is.True);
                Assert.That(result.InstallationState.IsSquadInstalledForActiveDirectory, Is.False);
                Assert.That(string.Join(" ", result.Diagnostics), Does.Contain("could not be read"));
            }
        }
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
    }

    private static ResolvedCliCandidate Candidate(TestWorkspace workspace, string version) =>
        new(CliSelectionMode.Auto, CliInstallSource.Custom, CliRuntimeType.NativeExecutable,
            workspace.GetPath("never-execute.exe"), null, version, true,
            CliCapabilityStatus.Unknown, null, new CliUpdateInstruction(null, false, null, null));

    [TestCase(false)]
    [TestCase(true)]
    [Property("requirementId", "workspace-open-preservation")]
    public async Task ProductionHostRestore_PreservesPlansInboxAndExpiredArtifacts(bool requestExists) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1}""");
        workspace.CreateFile(".squad\\archive\\agent-artifacts\\old\\report.txt", "Retain on opening");
        workspace.CreateFile(".squad\\codehealth-stub-state.json", """{"LastRenderedSidecarPath":"old"}""");
        var squad = workspace.GetPath(".squad");
        var now = DateTimeOffset.UtcNow;
        var plan = new Plan("OPEN-PLAN", "revision", PlanSource.DecomposeDecision,
            PlanLifecycleStatus.AwaitingApproval, "Opening", "main", "Preserve state",
            [new PlanTask("A", "Done", "Done", [], "high", PlanTaskStatus.Complete),
             new PlanTask("B", "Next", "Next", ["A"], "high", PlanTaskStatus.Pending)],
            [new PlanApprovalGate("GATE", "Review", ["A"], ["B"], PlanGateStatus.AwaitingApproval)],
            new PlanProgress(1, 2), new PlanTimestamps(now));
        new PlanStore(squad).Save(plan);
        var requests = new DurableApprovalRequestManager(new InboxStore(squad));
        if (requestExists)
            await requests.AppendCheckpointAsync(plan, plan.ApprovalGates[0],
                new ApprovalReviewSnapshot(plan.PlanId, plan.Title, 1, 2, plan.LifecycleStatus,
                    "GATE", "Review", ["A"], ["B"], [], [], [], [], now));
        var roots = new Dictionary<string, string> { ["project"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        for (var reopen = 0; reopen < 2; reopen++) {
            var opening = new SquadWorkspaceOpeningService().Open(workspace.RootPath, Candidate(workspace, "2.0.0"));
            var actions = new ApprovalActionCoordinator();
            var state = await SquadWorkspaceOpeningService.RestoreHostStateAsync(opening.InstallationState.SquadFolderPath,
                new PlanApprovalRuntime(requests, actions, (_, _, _) =>
                    throw new AssertionException("No approval evidence writes during opening.")));
            Assert.That(state.Plans, Has.Count.EqualTo(1));
            Assert.That(actions.GetCurrentToken(plan.PlanId) is not null, Is.EqualTo(requestExists));
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        }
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

    [Test]
    public void UpgradeContract_SupersedesHistoricalDefectWithoutPromotingSyntheticEvidence() {
        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(FixtureDirectory, "compatibility-fixture-contract.v1.json")));
        using var evidence = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(FixtureDirectory, "offline-characterization.v1.json")));
        var contract = document.RootElement;
        var payloadPath = Path.Combine(FixtureDirectory, contract.GetProperty("upgradeOutputPayload").GetString()!);
        var payload = File.ReadAllText(payloadPath).Replace("\r\n", "\n");
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        Assert.That(hash, Is.EqualTo(contract.GetProperty("upgradeOutputPayloadSha256").GetString()));
        using var output = JsonDocument.Parse(payload);
        Assert.That(output.RootElement.GetProperty("producerCapture").ValueKind, Is.EqualTo(JsonValueKind.Null));
        var capturedBytes = File.ReadAllBytes(Path.Combine(FixtureDirectory,
            contract.GetProperty("capturedUpgradeOutput").GetString()!));
        Assert.That(Convert.ToHexString(SHA256.HashData(capturedBytes)),
            Is.EqualTo(contract.GetProperty("capturedUpgradeOutputSha256").GetString()));
        Assert.That(output.RootElement.GetProperty("samples").EnumerateArray()
            .Select(sample => sample.GetProperty("id").GetString()), Is.Unique);
        var historical = contract.GetProperty("characterizedDefects").EnumerateArray()
            .Single(defect => defect.GetProperty("id").GetString() == "UPGRADE-NO-ROLLBACK-OR-JOURNAL");
        Assert.That(historical.GetProperty("supersededBy").GetString(), Is.EqualTo("step8UpgradeSafety"));
        Assert.That(historical.GetProperty("status").GetString(), Does.StartWith("historical-superseded"));
        Assert.That(contract.GetProperty("existingCoverage").GetProperty("upgradeRecovery").GetString(),
            Does.Contain("QualifiedLocal_FailureJournalDeferReopenAndExplicitRecovery_PreservePending")
                .And.Not.Contain("IsCharacterizedDefect"));
        Assert.That(evidence.RootElement.GetProperty("upgradeLifecycleRework").GetProperty("status").GetString(),
            Does.StartWith("historical-superseded"));
        Assert.That(evidence.RootElement.GetProperty("final").GetProperty("evidenceScope").GetString(),
            Does.StartWith("Historical"));
        var current = evidence.RootElement.GetProperty("step8UpgradeSafety");
        var safety = contract.GetProperty("step8UpgradeSafety");
        Assert.That(safety.GetProperty("status").GetString(), Is.EqualTo(current.GetProperty("status").GetString()));
        if (current.GetProperty("status").GetString() == "awaiting-parent-run") {
            foreach (var section in new[] { "build", "focused", "full" })
                foreach (var value in current.GetProperty(section).EnumerateObject())
                    Assert.That(value.Value.ValueKind, Is.EqualTo(JsonValueKind.Null), section + "." + value.Name);
            foreach (var section in new[] { "build", "tests" })
                foreach (var value in safety.GetProperty(section).EnumerateObject())
                    Assert.That(value.Value.ValueKind, Is.EqualTo(JsonValueKind.Null), section + "." + value.Name);
        }
        else {
            Assert.That(current.GetProperty("status").GetString(), Is.EqualTo("focused-passed"));
            foreach (var property in new[] { "exitCode", "warnings", "errors" })
                Assert.That(safety.GetProperty("build").GetProperty(property).GetInt32(),
                    Is.EqualTo(current.GetProperty("build").GetProperty(property).GetInt32()));
            var focused = current.GetProperty("focused");
            foreach (var property in new[] { "passed", "failed", "skipped", "total" })
                Assert.That(safety.GetProperty("tests").GetProperty(property).GetInt32(),
                    Is.EqualTo(focused.GetProperty(property).GetInt32()));
            Assert.That(focused.GetProperty("exitCode").GetInt32(), Is.Zero);
            Assert.That(focused.GetProperty("failed").GetInt32(), Is.Zero);
            Assert.That(focused.GetProperty("total").GetInt32(),
                Is.EqualTo(focused.GetProperty("passed").GetInt32() + focused.GetProperty("skipped").GetInt32()));
            Assert.That(focused.GetProperty("trxSha256").GetString(), Does.Match("^[A-F0-9]{64}$"));
            Assert.That(current.GetProperty("full").GetProperty("total").ValueKind, Is.EqualTo(JsonValueKind.Null),
                "The focused Step8 suite must not claim a full repository run.");
        }
    }

    [TestCase("local", false)]
    [TestCase("local", true)]
    [TestCase("linked", false)]
    [TestCase("linked", true)]
    [TestCase("external", false)]
    [TestCase("external", true)]
    [Property("requirementId", "workspace-open-preservation")]
    public async Task ProductionHistoricalRestore_PreservesArtifactsIncludingDeferredExpansion(
        string topology, bool oldArchiveExists) {
        using var workspace = new TestWorkspace();
        var project = workspace.GetPath("project");
        var linked = workspace.GetPath("linked", ".squad");
        var profile = workspace.GetPath("profile");
        var team = topology switch {
            "linked" => linked,
            "external" => Path.Combine(profile, "squad", "projects", "fixture"),
            _ => Path.Combine(project, ".squad")
        };
        var config = topology switch {
            "linked" => """{"version":1,"teamRoot":"..\\linked\\.squad","stateBackend":"orphan"}""",
            "external" => """{"version":1,"teamRoot":".","stateLocation":"external","projectKey":"fixture"}""",
            _ => """{"version":1,"teamRoot":".squad","stateBackend":"local"}"""
        };
        workspace.CreateFile("project\\.squad\\config.json", config);
        Directory.CreateDirectory(team);
        File.WriteAllText(Path.Combine(team, "team.md"), "# Existing team\n");
        var temp = Path.Combine(".squad", "tmp", "agent-artifacts");
        var archive = Path.Combine(".squad", "archive", "agent-artifacts");
        const string planJson = """{"groupId":"HISTORY-20260806","title":"Historical plan","branch":"main","tasks":[{"id":"HISTORY-20260806-001","title":"Task","description":"Task","dependsOn":[],"priority":"high"}]}""";
        workspace.CreateFile(Path.Combine("project", temp, "plan.json"), planJson);
        workspace.CreateFile(Path.Combine("project", temp, "report.txt"), "Current report\r\nKeep exact bytes");
        var yesterday = DateTimeOffset.Now.AddDays(-1).ToString("yyyy-MM-dd");
        if (oldArchiveExists)
            workspace.CreateFile(Path.Combine("project", archive, yesterday, "report.txt"), "Older report: do not replace");
        if (topology != "local") {
            Directory.CreateDirectory(Path.Combine(team, "tmp", "agent-artifacts"));
            File.WriteAllText(Path.Combine(team, "tmp", "agent-artifacts", "report.txt"), "External team bytes");
            Directory.CreateDirectory(Path.Combine(team, "archive", "agent-artifacts", yesterday));
            File.WriteAllText(Path.Combine(team, "archive", "agent-artifacts", yesterday, "plan.json"), "External archive bytes");
        }
        static string Manifest(string marker, string path) =>
            marker + "\n" + JsonSerializer.Serialize(new { path });
        var planReference = Manifest(TaskPlanResponseResolver.FileMarker, Path.Combine(temp, "plan.json"));
        var displayReference = Manifest(AgentArtifactStore.DisplayArtifactMarker, Path.Combine(temp, "report.txt"));
        var legacyPlanReference = Manifest(AgentArtifactStore.DisplayArtifactMarker, Path.Combine(temp, "plan.json"));
        var missingReference = Manifest(AgentArtifactStore.DisplayArtifactMarker, Path.Combine(temp, "absent.txt"));
        var oldReference = Manifest(AgentArtifactStore.DisplayArtifactMarker, Path.Combine(archive, yesterday, "report.txt"));
        var origin = DateTimeOffset.Now.AddDays(-30);
        var turn = new TranscriptTurnRecord(origin, origin.AddMinutes(1), "Historical prompt", "",
            planReference, true, [], ResponseSegments: [new(displayReference), new(missingReference), new(oldReference)]);
        var roots = new Dictionary<string, string> { ["project"] = project, ["linked"] = linked, ["profile"] = profile };
        var absent = new[] { Path.Combine(project, archive, DateTimeOffset.Now.ToString("yyyy-MM-dd")),
            Path.Combine(project, temp, "absent.txt") };
        var before = CompatibilityTreeSnapshot.Capture(roots, absent);
        var originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        Environment.SetEnvironmentVariable("APPDATA", profile);
        try {
            for (var reopen = 0; reopen < 2; reopen++) {
                var opening = new SquadWorkspaceOpeningService().Open(project, Candidate(workspace, "2.0.0"));
                Assert.That(opening.InstallationState.SquadFolderPath, Is.EqualTo(team));
                await SquadWorkspaceOpeningService.RestoreHostStateAsync(team,
                    new PlanApprovalRuntime(new DurableApprovalRequestManager(new InboxStore(team)),
                        new ApprovalActionCoordinator(), (_, _, _) =>
                            throw new AssertionException("Historical opening must not generate approval evidence.")));
                var restored = SquadWorkspaceOpeningService.RestoreHistoricalResponse(project, turn);
                Assert.That(restored.PlanParserInput, Is.EqualTo("TASKS_JSON:\n" + planJson));
                Assert.That(CompatibilityTreeSnapshot.Capture(roots, absent), Is.EqualTo(before));

                // This is the same turn-owned production object used by deferred UI rendering.
                await Task.Yield();
                Assert.That(restored.ExpandResponse(displayReference), Does.Contain("Current report\nKeep exact bytes"));
                Assert.That(restored.ExpandResponse(missingReference), Does.Contain("Artifact file was not found"));
                Assert.That(restored.ExpandResponse(oldReference), oldArchiveExists
                    ? Does.Contain("Older report: do not replace")
                    : Does.Contain("Artifact file was not found"));
                Assert.That(restored.ExpandResponse(legacyPlanReference), Is.Empty);
                foreach (var historical in new[] {
                    turn with { ResponseText = legacyPlanReference },
                    turn with { ResponseText = "", ResponseSegments = [new(planReference)] }
                }) {
                    var fallback = SquadWorkspaceOpeningService.RestoreHistoricalResponse(project, historical);
                    Assert.That(fallback.PlanParserInput, Is.EqualTo("TASKS_JSON:\n" + planJson));
                }
                Assert.That(CompatibilityTreeSnapshot.Capture(roots, absent), Is.EqualTo(before));
            }
        }
        finally {
            Environment.SetEnvironmentVariable("APPDATA", originalAppData);
        }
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

    [Test]
    [Property("requirementId", "workspace-open-preservation")]
    public void ProductionOpening_PreservesLinkedStateWithAbsentBuiltins() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile("project\\.squad\\config.json",
            """{"version":1,"teamRoot":"..\\linked\\.squad","stateBackend":"orphan"}""");
        workspace.CreateFile("linked\\.squad\\team.md", "# Existing team");
        var roots = new Dictionary<string, string> {
            ["project"] = workspace.GetPath("project"), ["linked"] = workspace.GetPath("linked")
        };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var candidate = new ResolvedCliCandidate(
            CliSelectionMode.Auto, CliInstallSource.Custom, CliRuntimeType.NativeExecutable,
            workspace.GetPath("never-execute.exe"), null, "2.0.0", true,
            CliCapabilityStatus.Unknown, null, new CliUpdateInstruction(null, false, null, null));
        for (var reopen = 0; reopen < 2; reopen++) {
            _ = new SquadWorkspaceOpeningService().Open(workspace.GetPath("project"), candidate);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        }
    }
}
