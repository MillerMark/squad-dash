using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadCastingWriteBoundaryTests {
    private static readonly string[] CastingFiles = ["policy.json", "history.json", "registry.json"];
    private static readonly string[] UnsafeEvidence = ["runtime-owner", "unknown-owner", "version-2", "invalid-json"];

    private static IEnumerable<TestCaseData> DuplicateCastingCases() {
        yield return new("registry.json", """{"version":2,"version":1,"agents":{}}""");
        yield return new("registry.json", """{"version":1,"version":1,"agents":{}}""");
        yield return new("registry.json", """{"agents":{"scribe":{"status":"retired"}},"agents":{}}""");
        yield return new("registry.json", """{"agents":{},"agents":{"scribe":{"status":"retired"}}}""");
        yield return new("registry.json", """{"agents":{"scribe":{"status":"retired"},"scribe":{"status":"active"}}}""");
        yield return new("registry.json", """{"agents":{"scribe":{"status":"active"},"scribe":{"status":"retired"}}}""");
        yield return new("registry.json", """{"agents":{"scribe":{"status":"retired","status":"active"}}}""");
        yield return new("registry.json", """{"agents":{"scribe":{"status":"active","status":"retired"}}}""");
        yield return new("registry.json", """{"agents":{"scribe":{"status":"retired"},"Scribe":{"status":"active"}}}""");
        yield return new("policy.json", """{"casting_policy_version":"2.0","casting_policy_version":"1.1"}""");
        yield return new("policy.json", """{"casting_policy_version":"1.1","casting_policy_version":"1.1"}""");
        yield return new("history.json", """{"version":2,"version":1,"entries":[]}""");
        yield return new("history.json", """{"version":1,"entries":[{"status":"retired","status":"active"}]}""");
    }

    [TestCaseSource(nameof(DuplicateCastingCases))]
    public void DuplicateCastingProperties_BlockRepairAndKeepOpeningReadOnly(string castingFile, string json) {
        foreach (var linked in new[] { false, true }) {
            foreach (var listed in new[] { false, true }) {
                using var ws = new TestWorkspace();
                var squad = SeedWorkspace(ws, linked);
                if (listed)
                    SeedMember(ws, squad, "scribe", "Scribe", "active", "roster");
                foreach (var agent in new[] { "scribe", "rory", "fact-checker" })
                    SeedIncompleteAgent(ws, squad, agent);
                ws.CreateFile(Path.Combine(squad, "casting", castingFile), json);
                var before = Snapshot(ws);
                var assessment = Assess(ws, "0.12.0");

                Assert.That(SquadWorkspaceMutationSafety.Observe(ws.RootPath).ProtectCasting, Is.True);
                Assert.That(SquadInstallerService.GetHostMutationBlockReason(ws.RootPath, assessment),
                    Does.Contain("duplicate"));
                Assert.That(SquadInstallerService.EnsureSquadDashUniverseFiles(ws.RootPath, assessment).Success, Is.False);
                foreach (var agent in new[] { "scribe", "rory", "fact-checker" })
                    AssertDirectRepairBlocked(ws, agent, assessment);

                for (var reopen = 0; reopen < 2; reopen++) {
                    var opened = new SquadWorkspaceOpeningService().Open(ws.RootPath, Candidate(ws, "0.12.0"));
                    if (castingFile == "registry.json") {
                        Assert.That(opened.Members, Has.Count.EqualTo(3));
                        Assert.That(opened.Members.All(member => member.Status is "Inactive" or "Retired"), Is.True);
                        Assert.That(opened.Members.Single(member => member.AccentKey == "scribe").Status,
                            Is.EqualTo(json.Contains("retired", StringComparison.Ordinal) ? "Retired" : "Inactive"));
                        Assert.That(SquadTeamRosterLoader.GetMissingUtilityAgentNames(ws.RootPath), Is.Empty);
                        Assert.Throws<InvalidOperationException>(() =>
                            SquadTeamRosterLoader.ValidateLifecycleForRepair(ws.RootPath));
                    }
                    Assert.That(Snapshot(ws), Is.EqualTo(before),
                        $"{castingFile}; linked={linked}; listed={listed}; reopen={reopen}");
                }
            }
        }
    }

    [TestCaseSource(nameof(DuplicateCastingCases))]
    public void DuplicateCastingTemplateProperties_BlockAdoptionBeforeAnyWrite(string castingFile, string json) {
        using var ws = new TestWorkspace();
        SeedWorkspace(ws);
        File.Delete(ws.GetPath(".squad", "casting", castingFile));
        ws.CreateFile(Path.Combine(".squad", "templates", "casting-" + castingFile), json);
        var before = Snapshot(ws);
        var assessment = Assess(ws, "0.13.0");

        Assert.That(SquadInstallerService.EnsureSquadDashUniverseFiles(ws.RootPath, assessment).Success, Is.False);
        foreach (var agent in new[] { "scribe", "rory", "fact-checker" })
            AssertDirectRepairBlocked(ws, agent, assessment);
        if (castingFile == "registry.json")
            Assert.Throws<InvalidOperationException>(() => SquadTeamRosterLoader.ValidateRegistryLifecycleForRepair(
                ws.GetPath(".squad", "templates", "casting-" + castingFile)));
        Assert.That(Snapshot(ws), Is.EqualTo(before));
    }

    [Test]
    public void OpenAndReopen_ObserveInactiveBuiltInsWithoutRepair(
        [Values("0.12.0", "2.0.0", "unknown")] string version,
        [Values("inactive", "retired")] string status,
        [Values("roster", "registry")] string statusSource) {
        using var ws = new TestWorkspace();
        var squad = SeedWorkspace(ws, linked: true);
        SeedMember(ws, squad, "fact-checker", "Fact Checker", status, statusSource);
        SeedIncompleteAgent(ws, squad, "fact-checker");
        var before = Snapshot(ws);
        var opening = new SquadWorkspaceOpeningService();

        for (var reopen = 0; reopen < 2; reopen++) {
            var result = opening.Open(ws.RootPath, Candidate(ws, version));
            var member = result.Members.Single();
            Assert.That(member.Name, Is.EqualTo(FactCheckerInstructions.DisplayName));
            Assert.That(member.Status, Is.EqualTo(status).IgnoreCase);
            Assert.That(Snapshot(ws), Is.EqualTo(before));
        }
    }

    [Test]
    public void Repair_UnsafeCastingTemplateIsRejectedBeforeAnyWorkspaceWrite(
        [Values("policy.json", "history.json", "registry.json")] string castingFile,
        [Values("""{"owner":"runtime"}""", """{"future":true}""", """{"version":2}""", "{broken")] string template) {
        using var ws = new TestWorkspace();
        SeedWorkspace(ws);
        File.Delete(ws.GetPath(".squad", "casting", castingFile));
        ws.CreateFile(Path.Combine(".squad", "templates", "casting-" + castingFile), template);
        var before = Snapshot(ws);
        var assessment = Assess(ws, "0.12.0");

        var result = SquadInstallerService.EnsureSquadDashUniverseFiles(ws.RootPath, assessment);

        Assert.That(result.Success, Is.False);
        foreach (var agent in new[] { "fact-checker", "scribe", "rory" })
            AssertDirectRepairBlocked(ws, agent, assessment);
        Assert.That(Snapshot(ws), Is.EqualTo(before));
    }

    [Test]
    public void Repair_AmbiguousRegistryTemplateIsRejectedBeforeAdoption() {
        using var ws = new TestWorkspace();
        SeedWorkspace(ws);
        File.Delete(ws.GetPath(".squad", "casting", "registry.json"));
        ws.CreateFile(@".squad\templates\casting-registry.json",
            """{"agents":{"scribe":{"status":"retired"},"other":{"status":1}}}""");
        var before = Snapshot(ws);

        var result = SquadInstallerService.EnsureSquadDashUniverseFiles(ws.RootPath, Assess(ws, "0.13.0"));

        Assert.That(result.Success, Is.False);
        Assert.That(Snapshot(ws), Is.EqualTo(before));
    }

    [Test]
    public void DirectRepair_MalformedSiblingCannotDiscardRetirementOrPermitWrites(
        [Values("fact-checker", "scribe", "rory")] string agent,
        [Values(false, true)] bool malformedFirst) {
        using var ws = new TestWorkspace();
        SeedWorkspace(ws);
        SeedIncompleteAgent(ws, ".squad", agent);
        var retired = $"\"{agent}\":{{\"status\":\"retired\"}}";
        const string malformed = "\"other\":{\"status\":1}";
        ws.CreateFile(@".squad\casting\registry.json",
            "{\"agents\":{" + (malformedFirst ? malformed + "," + retired : retired + "," + malformed) + "}}");
        var before = Snapshot(ws);

        AssertDirectRepairBlocked(ws, agent, Assess(ws, "0.13.0"));
        Assert.That(SquadInstallerService.EnsureSquadDashUniverseFiles(ws.RootPath, Assess(ws, "0.13.0")).Success,
            Is.False);
        var member = new SquadTeamRosterLoader().Load(ws.RootPath).Single();

        Assert.That(member.Status, Is.EqualTo("Retired"));
        Assert.That(Snapshot(ws), Is.EqualTo(before));
    }

    [Test]
    public void DirectRepair_UnqualifiedSelectedRuntime_PreservesEntireTree(
        [Values("fact-checker", "scribe", "rory")] string agent,
        [Values("2.0.0", null, "unknown")] string? version) {
        using var ws = new TestWorkspace();
        SeedWorkspace(ws);

        AssertDirectRepairBlocked(ws, agent, Assess(ws, version));
    }

    [Test]
    public void DirectRepair_SupportedDowngradeCannotOverrideCastingEvidence(
        [Values("fact-checker", "scribe", "rory")] string agent,
        [Values("policy.json", "history.json", "registry.json")] string castingFile,
        [Values("runtime-owner", "unknown-owner", "version-2", "invalid-json")] string evidence) {
        using var ws = new TestWorkspace();
        var squad = SeedWorkspace(ws);
        SeedUnsafeCasting(ws, squad, castingFile, evidence);
        var assessment = Assess(ws, DowngradeVersion(evidence));
        Assert.That(assessment.PersonalSquadEligible, Is.True);

        AssertDirectRepairBlocked(ws, agent, assessment);
    }

    [Test]
    public void DirectRepair_UnsafeWorkspaceConfig_PreservesEntireTree(
        [Values("fact-checker", "scribe", "rory")] string agent,
        [Values("{broken", """{"version":2,"teamRoot":".squad"}""",
            """{"version":1,"teamRoot":".squad","stateBackend":"orphan"}""")] string config) {
        using var ws = new TestWorkspace();
        SeedWorkspace(ws);
        ws.CreateFile(@".squad\config.json", config);

        AssertDirectRepairBlocked(ws, agent, Assess(ws, "0.13.0"));
    }

    [Test]
    public void DirectRepair_InactiveOrRetiredIdentity_DoesNotResurrectOrRepair(
        [Values("fact-checker", "scribe", "rory")] string agent,
        [Values("inactive", "retired")] string status,
        [Values("roster", "registry")] string statusSource,
        [Values(false, true)] bool canonicalFolderExists) {
        using var ws = new TestWorkspace();
        var squad = SeedWorkspace(ws);
        SeedMember(ws, squad, agent, DisplayName(agent), status, statusSource);
        if (canonicalFolderExists)
            SeedIncompleteAgent(ws, squad, agent);
        var before = Snapshot(ws);
        var assessment = Assess(ws, "0.13.0");

        var repaired = Repair(agent, ws.RootPath, assessment);
        var member = new SquadTeamRosterLoader().Load(ws.RootPath)
            .Single(item => item.AccentKey == agent);

        Assert.Multiple(() => {
            Assert.That(repaired, Is.False);
            Assert.That(member.Status, Is.EqualTo(status).IgnoreCase);
            Assert.That(member.FolderPath, Is.EqualTo(ws.GetPath(squad, "agents", agent)).IgnoreCase);
            Assert.That(Directory.Exists(ws.GetPath(squad, "agents", agent)), Is.EqualTo(canonicalFolderExists));
            Assert.That(Snapshot(ws), Is.EqualTo(before));
        });
    }

    [Test]
    public void DirectFactCheckerRepair_LinkedInactiveAliases_PreserveStatusAndEntireTree(
        [Values("Fact Checker", "Verity Cross")] string alias,
        [Values("inactive", "retired")] string status,
        [Values("roster", "registry")] string statusSource,
        [Values(false, true)] bool canonicalFolderExists) {
        using var ws = new TestWorkspace();
        var squad = SeedWorkspace(ws, linked: true);
        SeedMember(ws, squad, "legacy-verifier", alias, status, statusSource);
        ws.CreateFile(Path.Combine(squad, "agents", "legacy-verifier", "charter.md"), $"# {alias}");
        if (canonicalFolderExists)
            SeedIncompleteAgent(ws, squad, "fact-checker");
        var before = Snapshot(ws);

        var repaired = Repair("fact-checker", ws.RootPath, Assess(ws, "0.13.0"));
        var member = new SquadTeamRosterLoader().Load(ws.RootPath)
            .Single(item => item.AccentKey == "fact-checker");

        Assert.Multiple(() => {
            Assert.That(repaired, Is.False);
            Assert.That(member.Name, Is.EqualTo("Verity Cross"));
            Assert.That(member.Status, Is.EqualTo(status).IgnoreCase);
            Assert.That(member.FolderPath, Is.EqualTo(ws.GetPath(squad, "agents",
                canonicalFolderExists ? "fact-checker" : "legacy-verifier")).IgnoreCase);
            Assert.That(Snapshot(ws), Is.EqualTo(before));
        });
    }

    [Test]
    public void MissingUtilityNames_RegistryOnlyInactiveIdentity_IsIntentionalAbsence(
        [Values("fact-checker", "scribe", "rory")] string agent,
        [Values("inactive", "retired")] string status,
        [Values(false, true)] bool linked) {
        using var ws = new TestWorkspace();
        var squad = SeedWorkspace(ws, linked);
        SeedRegistryMember(ws, squad, agent, DisplayName(agent), status);
        var before = Snapshot(ws);
        var expectedMissing = new[] { "Ralph", "Scribe", "Rai", "Fact Checker", "Rory" }
            .Where(name => name != MissingUtilityName(agent)).ToArray();

        var missing = SquadTeamRosterLoader.GetMissingUtilityAgentNames(ws.RootPath);
        var repaired = Repair(agent, ws.RootPath, Assess(ws, "0.13.0"));

        Assert.Multiple(() => {
            Assert.That(missing, Is.EquivalentTo(expectedMissing));
            Assert.That(repaired, Is.False);
            Assert.That(Directory.Exists(ws.GetPath(squad, "agents", agent)), Is.False);
            Assert.That(Snapshot(ws), Is.EqualTo(before));
        });
    }

    [Test]
    public void DirectRepair_QualifiedLegacyRuntime_CreatesBuiltInAndIsIdempotent(
        [Values("fact-checker", "scribe", "rory")] string agent,
        [Values("0.12.0", "0.13.0", "1.0.0")] string version) {
        using var ws = new TestWorkspace();
        var squad = SeedWorkspace(ws);
        var preservedRoots = new Dictionary<string, string> {
            ["config"] = ws.GetPath(".squad", "config.json"),
            ["team"] = ws.GetPath(squad, "team.md"),
            ["casting"] = ws.GetPath(squad, "casting")
        };
        var before = CompatibilityTreeSnapshot.Capture(preservedRoots);
        var assessment = Assess(ws, version);

        var repaired = Repair(agent, ws.RootPath, assessment);

        Assert.Multiple(() => {
            Assert.That(repaired, Is.True);
            AssertAgentCreated(ws, squad, agent);
            Assert.That(CompatibilityTreeSnapshot.Capture(preservedRoots), Is.EqualTo(before));
        });
        var afterFirstRepair = Snapshot(ws);
        Assert.Multiple(() => {
            Assert.That(Repair(agent, ws.RootPath, assessment), Is.False);
            Assert.That(Snapshot(ws), Is.EqualTo(afterFirstRepair));
        });
    }

    [Test]
    public void DirectRepair_LinkedLegacyState_WritesOnlyResolvedTeamRoot(
        [Values("fact-checker", "scribe", "rory")] string agent) {
        using var ws = new TestWorkspace();
        var squad = SeedWorkspace(ws, linked: true);
        SeedMember(ws, squad, agent, DisplayName(agent), "active", "roster");
        var localRoots = new Dictionary<string, string> { ["project"] = ws.GetPath(".squad") };
        var before = CompatibilityTreeSnapshot.Capture(localRoots);

        var repaired = Repair(agent, ws.RootPath, Assess(ws, "0.13.0"));
        var member = new SquadTeamRosterLoader().Load(ws.RootPath)
            .Single(item => item.AccentKey == agent);

        Assert.Multiple(() => {
            Assert.That(repaired, Is.True);
            AssertAgentCreated(ws, squad, agent);
            Assert.That(member.FolderPath, Is.EqualTo(ws.GetPath(squad, "agents", agent)).IgnoreCase);
            Assert.That(member.CharterPath, Is.EqualTo(ws.GetPath(squad, "agents", agent, "charter.md")).IgnoreCase);
            Assert.That(member.HistoryPath, Is.EqualTo(ws.GetPath(squad, "agents", agent, "history.md")).IgnoreCase);
            Assert.That(CompatibilityTreeSnapshot.Capture(localRoots), Is.EqualTo(before));
        });
    }

    [Test]
    public void DirectRepair_LinkedManagedCasting_BlocksBeforeAnyLocalOrLinkedWrite(
        [Values("fact-checker", "scribe", "rory")] string agent,
        [Values("policy.json", "history.json", "registry.json")] string castingFile) {
        using var ws = new TestWorkspace();
        var squad = SeedWorkspace(ws, linked: true);
        SeedUnsafeCasting(ws, squad, castingFile, "runtime-owner");

        AssertDirectRepairBlocked(ws, agent, Assess(ws, "0.13.0"));
    }

    [TestCaseSource(nameof(EntryBoundaryCases))]
    public void EnsureUniverseFiles_EachOverloadRejectsUnsafeRuntimeOrCasting(
        bool useAssessment, string? version, string? castingFile, string? evidence) {
        using var ws = new TestWorkspace();
        var squad = SeedWorkspace(ws);
        if (castingFile is not null)
            SeedUnsafeCasting(ws, squad, castingFile, evidence!);
        var candidate = Candidate(ws, version);
        var before = Snapshot(ws);

        var result = useAssessment
            ? SquadInstallerService.EnsureSquadDashUniverseFiles(ws.RootPath, SquadRuntimeCompatibility.Assess(candidate))
            : SquadInstallerService.EnsureSquadDashUniverseFiles(ws.RootPath, candidate);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Is.Not.Empty);
            Assert.That(Snapshot(ws), Is.EqualTo(before));
        });
    }

    [TestCaseSource(nameof(EntryBoundaryCases))]
    public void RootRepair_EachDirectEntryRejectsUnsafeRuntimeOrCasting(
        bool useAssessment, string? version, string? castingFile, string? evidence) {
        // Exercise root duplicates separately from resolved state, without multiplying NUnit cases.
        foreach (var castingRoot in castingFile is null ? new[] { ".squad" } : new[] { ".", ".squad" }) {
            using var ws = new TestWorkspace();
            SeedWorkspace(ws);
            ws.CreateFile(@".squad\config.json", """{"version":1,"teamRoot":"."}""");
            ws.CreateFile(@"agents\scribe\charter.md", "# Root Scribe must survive");
            ws.CreateFile(@".squad\agents\scribe\charter.md", "# Team Scribe must survive");
            ws.CreateFile("loop-daily.md", "# Root loop must survive");
            SeedLegacyCasting(ws, ".");
            if (castingFile is not null)
                SeedUnsafeCasting(ws, castingRoot, castingFile, evidence!);
            var candidate = Candidate(ws, version);
            var assessment = SquadRuntimeCompatibility.Assess(candidate);
            var before = Snapshot(ws);

            Assert.Multiple(() => {
                Assert.Throws<InvalidOperationException>(() => {
                    if (useAssessment)
                        SquadTeamRootRepairService.RepairConfig(ws.RootPath, assessment);
                    else
                        SquadTeamRootRepairService.RepairConfig(ws.RootPath, candidate);
                });
                Assert.That(Snapshot(ws), Is.EqualTo(before), $"RepairConfig; casting at {castingRoot}");
            });

            var cleanup = useAssessment
                ? SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, assessment)
                : SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, candidate);

            Assert.Multiple(() => {
                Assert.That(cleanup.AnyFailure, Is.True);
                Assert.That(cleanup.AnySuccess, Is.False);
                Assert.That(cleanup.CleanedItems, Is.Empty);
                Assert.That(Snapshot(ws), Is.EqualTo(before), $"CleanRootPollution; casting at {castingRoot}");
            });
        }
    }

    private static IEnumerable<TestCaseData> EntryBoundaryCases() {
        foreach (var useAssessment in new[] { false, true }) {
            foreach (var version in new string?[] { "2.0.0", null, "unknown" })
                yield return new TestCaseData(useAssessment, version, null, null);
            foreach (var castingFile in CastingFiles)
                foreach (var evidence in UnsafeEvidence)
                    yield return new TestCaseData(useAssessment, DowngradeVersion(evidence), castingFile, evidence);
        }
    }

    private static string DowngradeVersion(string evidence) => evidence switch {
        "runtime-owner" => "0.12.0",
        "unknown-owner" => "0.13.0",
        "version-2" => "1.0.0",
        "invalid-json" => "0.13.0",
        _ => throw new ArgumentOutOfRangeException(nameof(evidence))
    };

    private static ResolvedCliCandidate Candidate(TestWorkspace ws, string? version) =>
        new(CliSelectionMode.Auto, CliInstallSource.NativeOther, CliRuntimeType.NativeExecutable,
            ws.GetPath("test-cli", "squad.exe"), null, version, true, CliCapabilityStatus.Supported, null,
            new CliUpdateInstruction(null, false, null, null));

    private static SquadRuntimeAssessment Assess(TestWorkspace ws, string? version) =>
        SquadRuntimeCompatibility.Assess(Candidate(ws, version));

    private static bool Repair(string agent, string workspace, SquadRuntimeAssessment assessment) => agent switch {
        "fact-checker" => SquadFactCheckerWorkspaceRepairService.Repair(workspace, assessment).Repaired,
        "scribe" => SquadScribeWorkspaceRepairService.Repair(workspace, assessment).Repaired,
        "rory" => SquadPlanningWorkspaceRepairService.Repair(workspace, assessment).Repaired,
        _ => throw new ArgumentOutOfRangeException(nameof(agent))
    };

    private static void AssertDirectRepairBlocked(TestWorkspace ws, string agent, SquadRuntimeAssessment assessment) {
        var before = Snapshot(ws);
        Assert.Multiple(() => {
            Assert.Throws<InvalidOperationException>(() => Repair(agent, ws.RootPath, assessment));
            Assert.That(Snapshot(ws), Is.EqualTo(before));
        });
    }

    private static SortedDictionary<string, string> Snapshot(TestWorkspace ws) =>
        CompatibilityTreeSnapshot.Capture(new Dictionary<string, string> { ["fixture"] = ws.RootPath });

    private static string SeedWorkspace(TestWorkspace ws, bool linked = false) {
        var squad = linked ? Path.Combine("linked", ".squad") : ".squad";
        ws.CreateFile(@".squad\config.json", JsonSerializer.Serialize(new { version = 1, teamRoot = squad }));
        ws.CreateFile(Path.Combine(squad, "team.md"), "# Team");
        ws.CreateFile(Path.Combine(squad, "routing.md"), """
            ## Routing Table
            | Work Type | Agent | Notes |
            |-----------|-------|-------|
            | Session logging | Other | Preserve when blocked |
            """);
        SeedLegacyCasting(ws, squad);
        ws.CreateFile("keep.txt", "Unrelated workspace content");
        return squad;
    }

    private static void SeedLegacyCasting(TestWorkspace ws, string squad) {
        ws.CreateFile(Path.Combine(squad, "casting", "policy.json"),
            """{"casting_policy_version":"1.1","allowlist_universes":["Existing"],"universe_capacity":{"Existing":6}}""");
        ws.CreateFile(Path.Combine(squad, "casting", "history.json"),
            """{"universe_usage_history":[],"assignment_cast_snapshots":{}}""");
        ws.CreateFile(Path.Combine(squad, "casting", "registry.json"), """{"agents":{}}""");
    }

    private static void SeedUnsafeCasting(TestWorkspace ws, string squad, string castingFile, string evidence) {
        var path = Path.Combine(squad, "casting", castingFile);
        if (evidence == "invalid-json") {
            ws.CreateFile(path, "{broken");
            return;
        }
        var document = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(ws.GetPath(path)))!;
        var key = evidence == "version-2" ? "version" : "owner";
        document[key] = evidence switch {
            "runtime-owner" => JsonSerializer.SerializeToElement("runtime"),
            "unknown-owner" => JsonSerializer.SerializeToElement("unknown"),
            "version-2" => JsonSerializer.SerializeToElement(2),
            _ => throw new ArgumentOutOfRangeException(nameof(evidence))
        };
        ws.CreateFile(path, JsonSerializer.Serialize(document));
    }

    private static void SeedMember(TestWorkspace ws, string squad, string slug, string name, string status, string statusSource) {
        var rosterStatus = statusSource == "roster" ? status : "active";
        var charter = Path.Combine("agents", slug, "charter.md");
        ws.CreateFile(Path.Combine(squad, "team.md"), $"""
            # Team
            ## Members
            | Name | Role | Charter | Status |
            |------|------|---------|--------|
            | {name} | Built-in specialist | {charter} | {rosterStatus} |
            """);
        if (statusSource == "registry")
            SeedRegistryMember(ws, squad, slug, name, status);
    }

    private static void SeedRegistryMember(TestWorkspace ws, string squad, string slug, string name, string status) =>
        ws.CreateFile(Path.Combine(squad, "casting", "registry.json"), JsonSerializer.Serialize(new {
            agents = new Dictionary<string, object> { [slug] = new { name, status } }
        }));

    private static void SeedIncompleteAgent(TestWorkspace ws, string squad, string agent) {
        // Missing history and a migratable verifier charter ensure a skipped repair is not merely idempotent.
        var charter = agent == "fact-checker" ? """
            # Fact Checker
            - **Name:** Fact Checker
            - **Casting:** Gets a universe name like any other agent
            """ : $"# {DisplayName(agent)}";
        ws.CreateFile(Path.Combine(squad, "agents", agent, "charter.md"), charter);
    }

    private static void AssertAgentCreated(TestWorkspace ws, string squad, string agent) {
        Assert.That(File.Exists(ws.GetPath(squad, "agents", agent, "charter.md")), Is.True);
        Assert.That(File.ReadAllText(ws.GetPath(squad, "agents", agent, "charter.md")), Is.Not.Empty);
        Assert.That(File.Exists(ws.GetPath(squad, "agents", agent, "history.md")), Is.True);
        if (agent == "scribe") {
            Assert.That(File.Exists(ws.GetPath(squad, "decisions.md")), Is.True);
            Assert.That(Directory.Exists(ws.GetPath(squad, "decisions", "inbox")), Is.True);
            Assert.That(Directory.Exists(ws.GetPath(squad, "log")), Is.True);
            Assert.That(Directory.Exists(ws.GetPath(squad, "orchestration-log")), Is.True);
            Assert.That(File.ReadAllText(ws.GetPath(squad, "routing.md")),
                Does.Contain("| Session logging | Scribe | Automatic — never needs routing |"));
        }
    }

    private static string DisplayName(string agent) => agent switch {
        "fact-checker" => "Verity Cross",
        "scribe" => "Scribe",
        "rory" => "Rory",
        _ => throw new ArgumentOutOfRangeException(nameof(agent))
    };

    private static string MissingUtilityName(string agent) =>
        agent == "fact-checker" ? "Fact Checker" : DisplayName(agent);
}
