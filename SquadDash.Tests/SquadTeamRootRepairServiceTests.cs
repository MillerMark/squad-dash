using System.IO;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadTeamRootRepairServiceTests {
    [Test]
    public void RepairConfig_UsesResolvedLegacyDirectoryAndPreservesCasting() {
        using var ws = new TestWorkspace();
        ws.CreateFile(@".ai-team\config.json", """{"version":1,"teamRoot":"."}""");
        ws.CreateFile(@".ai-team\team.md", "# Team");
        ws.CreateFile(@".ai-team\casting\registry.json", """{"agents":{}}""");
        var roots = new Dictionary<string, string> { ["casting"] = ws.GetPath(".ai-team", "casting") };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        Assert.That(SquadTeamRootRepairService.Assess(ws.RootPath).ConfigNeedsRepair, Is.True);
        Assert.That(SquadTeamRootRepairService.RepairConfig(ws.RootPath, LegacyAssessment()), Is.True);
        Assert.That(File.ReadAllText(ws.GetPath(".ai-team", "config.json")), Does.Contain("\"teamRoot\": \".ai-team\""));
        Assert.That(Directory.Exists(ws.GetPath(".squad")), Is.False);
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
    }


    // ── Assess ─────────────────────────────────────────────────────────────────

    [Test]
    public void Assess_NoSquadFolder_ReturnsClean() {
        using var ws = new TestWorkspace();
        var result = SquadTeamRootRepairService.Assess(ws.RootPath);
        Assert.Multiple(() => {
            Assert.That(result.ConfigNeedsRepair, Is.False);
            Assert.That(result.HasPollution, Is.False);
        });
    }

    [Test]
    public void Assess_NoConfigJson_ReturnsClean() {
        using var ws = new TestWorkspace();
        Directory.CreateDirectory(ws.GetPath(".squad"));
        var result = SquadTeamRootRepairService.Assess(ws.RootPath);
        Assert.Multiple(() => {
            Assert.That(result.ConfigNeedsRepair, Is.False);
            Assert.That(result.HasPollution, Is.False);
        });
    }

    [Test]
    public void Assess_TeamRootIsDot_FlagsConfigNeedsRepair() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "config.json"), """{ "version": 1, "teamRoot": "." }""");
        var result = SquadTeamRootRepairService.Assess(ws.RootPath);
        Assert.That(result.ConfigNeedsRepair, Is.True);
    }

    [Test]
    public void Assess_TeamRootIsSquad_ReturnsNoConfigRepairNeeded() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "config.json"), """{ "version": 1, "teamRoot": ".squad" }""");
        var result = SquadTeamRootRepairService.Assess(ws.RootPath);
        Assert.That(result.ConfigNeedsRepair, Is.False);
    }

    [Test]
    public void Assess_TeamRootAbsolutePathMatchingWorkspaceRoot_FlagsConfigNeedsRepair() {
        using var ws = new TestWorkspace();
        var absPath = ws.RootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // Use JsonSerializer to properly escape backslashes in Windows paths.
        var jsonPath = System.Text.Json.JsonSerializer.Serialize(absPath);
        var configContent = "{\"version\": 1, \"teamRoot\": " + jsonPath + "}";
        ws.CreateFile(Path.Combine(".squad", "config.json"), configContent);
        var result = SquadTeamRootRepairService.Assess(ws.RootPath);
        Assert.That(result.ConfigNeedsRepair, Is.True);
    }

    [Test]
    public void Assess_DuplicateAgentsFolder_ReportedAsPollution() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "config.json"), """{ "version": 1, "teamRoot": "." }""");
        Directory.CreateDirectory(ws.GetPath(".squad", "agents"));
        Directory.CreateDirectory(ws.GetPath("agents"));
        var result = SquadTeamRootRepairService.Assess(ws.RootPath);
        Assert.That(result.PollutionItems, Does.Contain("agents/"));
    }

    [Test]
    public void Assess_RootAgentsFolderWithoutSquadCounterpart_NotReportedAsPollution() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "config.json"), """{ "version": 1, "teamRoot": "." }""");
        // No .squad/agents/, so root agents/ is not Squad pollution
        Directory.CreateDirectory(ws.GetPath("agents"));
        var result = SquadTeamRootRepairService.Assess(ws.RootPath);
        Assert.That(result.PollutionItems, Does.Not.Contain("agents/"));
    }

    [Test]
    public void Assess_DuplicateCodeHealthMd_ReportedAsPollution() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "config.json"), """{ "version": 1, "teamRoot": "." }""");
        ws.CreateFile(Path.Combine(".squad", "code-health.md"), "# health");
        ws.CreateFile("code-health.md", "# health");
        var result = SquadTeamRootRepairService.Assess(ws.RootPath);
        Assert.That(result.PollutionItems, Does.Contain("code-health.md"));
    }

    [Test]
    public void Assess_LoopMdFileAtRoot_ReportedAsPollution() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "config.json"), """{ "version": 1, "teamRoot": "." }""");
        ws.CreateFile("loop-daily.md", "# loop");
        var result = SquadTeamRootRepairService.Assess(ws.RootPath);
        Assert.That(result.PollutionItems, Does.Contain("loop-daily.md"));
    }

    [Test]
    public void Assess_MultipleLoopFiles_AllReportedAsPollution() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "config.json"), """{ "version": 1, "teamRoot": "." }""");
        ws.CreateFile("loop-daily.md", "# loop daily");
        ws.CreateFile("loop-weekly.md", "# loop weekly");
        var result = SquadTeamRootRepairService.Assess(ws.RootPath);
        Assert.That(result.PollutionItems, Does.Contain("loop-daily.md"));
        Assert.That(result.PollutionItems, Does.Contain("loop-weekly.md"));
    }

    // ── RepairConfig ───────────────────────────────────────────────────────────

    [Test]
    public void RepairConfig_SetsDotToSquadDotSquad() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "config.json"), """
            {
              "version": 1,
              "teamRoot": "."
            }
            """);
        ws.CreateFile(Path.Combine(".squad", "team.md"), "# Team");
        var fixed_ = SquadTeamRootRepairService.RepairConfig(ws.RootPath, LegacyAssessment());
        Assert.That(fixed_, Is.True);
        var content = File.ReadAllText(ws.GetPath(".squad", "config.json"));
        Assert.That(content, Does.Contain("\"teamRoot\": \".squad\""));
    }

    [Test]
    public void RepairConfig_PreservesOtherConfigFields() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "config.json"), """
            {
              "version": 1,
              "teamRoot": ".",
              "stateBackend": "local",
              "projectKey": "my-project"
            }
            """);
        ws.CreateFile(Path.Combine(".squad", "team.md"), "# Team");
        SquadTeamRootRepairService.RepairConfig(ws.RootPath, LegacyAssessment());
        var content = File.ReadAllText(ws.GetPath(".squad", "config.json"));
        Assert.Multiple(() => {
            Assert.That(content, Does.Contain("\"teamRoot\": \".squad\""));
            Assert.That(content, Does.Contain("\"stateBackend\": \"local\""));
            Assert.That(content, Does.Contain("\"projectKey\": \"my-project\""));
        });
    }

    [Test]
    public void RepairConfig_NoConfigJson_ReturnsFalse() {
        using var ws = new TestWorkspace();
        Directory.CreateDirectory(ws.GetPath(".squad"));
        var fixed_ = SquadTeamRootRepairService.RepairConfig(ws.RootPath, LegacyAssessment());
        Assert.That(fixed_, Is.False);
    }

    // ── CleanRootPollution ─────────────────────────────────────────────────────

    [Test]
    public void CleanRootPollution_RemovesAgentsFolderWhenDuplicated() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "agents", "scribe", "charter.md"), "# charter");
        ws.CreateFile(Path.Combine("agents", "scribe", "charter.md"), "# charter");
        var result = SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, LegacyAssessment());
        Assert.Multiple(() => {
            Assert.That(result.CleanedItems, Does.Contain("agents/"));
            Assert.That(Directory.Exists(ws.GetPath("agents")), Is.False);
            Assert.That(Directory.Exists(ws.GetPath(".squad", "agents")), Is.True);
        });
    }

    [Test]
    public void CleanRootPollution_RemovesCodeHealthMdWhenDuplicated() {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "code-health.md"), "# health");
        ws.CreateFile("code-health.md", "# health");
        var result = SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, LegacyAssessment());
        Assert.Multiple(() => {
            Assert.That(result.CleanedItems, Does.Contain("code-health.md"));
            Assert.That(File.Exists(ws.GetPath("code-health.md")), Is.False);
            Assert.That(File.Exists(ws.GetPath(".squad", "code-health.md")), Is.True);
        });
    }

    [Test]
    public void CleanRootPollution_RemovesLoopFiles() {
        using var ws = new TestWorkspace();
        Directory.CreateDirectory(ws.GetPath(".squad"));
        ws.CreateFile("loop-daily.md", "# loop");
        ws.CreateFile("loop-sprint.md", "# loop");
        var result = SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, LegacyAssessment());
        Assert.Multiple(() => {
            Assert.That(result.CleanedItems, Does.Contain("loop-daily.md"));
            Assert.That(result.CleanedItems, Does.Contain("loop-sprint.md"));
            Assert.That(File.Exists(ws.GetPath("loop-daily.md")), Is.False);
            Assert.That(File.Exists(ws.GetPath("loop-sprint.md")), Is.False);
        });
    }

    [Test]
    public void CleanRootPollution_DoesNotRemoveFolderWithoutSquadCounterpart() {
        using var ws = new TestWorkspace();
        Directory.CreateDirectory(ws.GetPath(".squad"));
        // Root-level agents/ has no .squad/agents/ counterpart
        ws.CreateFile(Path.Combine("agents", "readme.md"), "# mine");
        var result = SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, LegacyAssessment());
        Assert.Multiple(() => {
            Assert.That(result.CleanedItems, Does.Not.Contain("agents/"));
            Assert.That(Directory.Exists(ws.GetPath("agents")), Is.True);
        });
    }

    [Test]
    public void CleanRootPollution_NothingToClean_ReturnsEmptyResult() {
        using var ws = new TestWorkspace();
        Directory.CreateDirectory(ws.GetPath(".squad"));
        var result = SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, LegacyAssessment());
        Assert.Multiple(() => {
            Assert.That(result.AnySuccess, Is.False);
            Assert.That(result.AnyFailure, Is.False);
        });
    }

    [TestCase("2.0.0")]
    [TestCase(null)]
    [TestCase("unknown")]
    [TestCase("0.10.0")]
    public void ExplicitRepair_UnqualifiedRuntimePreservesEveryFile(string? version) {
        using var ws = new TestWorkspace();
        SeedRepairablePollution(ws);
        var roots = new Dictionary<string, string> { ["workspace"] = ws.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var assessment = LegacyAssessment(version);

        Assert.Throws<InvalidOperationException>(() => SquadTeamRootRepairService.RepairConfig(ws.RootPath, assessment));
        var result = SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, assessment);

        Assert.Multiple(() => {
            Assert.That(result.AnyFailure, Is.True);
            Assert.That(result.AnySuccess, Is.False);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [TestCase("root", """{"owner":"runtime","agents":{}}""")]
    [TestCase("root", "{broken")]
    [TestCase("root", """{"version":2,"agents":{}}""")]
    [TestCase("resolved", """{"owner":"runtime","agents":{}}""")]
    [TestCase("resolved", "{broken")]
    [TestCase("resolved", """{"version":2,"agents":{}}""")]
    public void ExplicitRepair_DownlevelRuntimeCannotRemoveUnqualifiedCasting(string location, string casting) {
        using var ws = new TestWorkspace();
        SeedRepairablePollution(ws);
        ws.CreateFile(Path.Combine("casting", "registry.json"), location == "root" ? casting : """{"agents":{}}""");
        ws.CreateFile(Path.Combine(".squad", "casting", "registry.json"), location == "resolved" ? casting : """{"agents":{}}""");
        var roots = new Dictionary<string, string> { ["workspace"] = ws.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        Assert.Throws<InvalidOperationException>(() => SquadTeamRootRepairService.RepairConfig(ws.RootPath, LegacyAssessment()));
        var result = SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, LegacyAssessment());

        Assert.Multiple(() => {
            Assert.That(result.AnyFailure, Is.True);
            Assert.That(result.AnySuccess, Is.False);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [Test]
    public void ExplicitCleanup_UnknownRootCastingFileIsPreserved() {
        using var ws = new TestWorkspace();
        SeedRepairablePollution(ws);
        ws.CreateFile(Path.Combine("casting", "future-state.bin"), "unknown");
        var roots = new Dictionary<string, string> { ["workspace"] = ws.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        var result = SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, LegacyAssessment());

        Assert.That(result.AnyFailure, Is.True);
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
    }

    [Test]
    public void ExplicitCleanup_LegacyRepairsConfigAndRemovesOnlyQualifiedDuplicates() {
        using var ws = new TestWorkspace();
        SeedRepairablePollution(ws);
        ws.CreateFile(Path.Combine("casting", "registry.json"), """{"agents":{}}""");
        ws.CreateFile(Path.Combine(".squad", "casting", "registry.json"), """{"agents":{}}""");

        var result = SquadTeamRootRepairService.CleanRootPollution(ws.RootPath, LegacyAssessment());

        Assert.Multiple(() => {
            Assert.That(result.AnyFailure, Is.False);
            Assert.That(result.CleanedItems, Does.Contain("casting/"));
            Assert.That(result.CleanedItems, Does.Contain("agents/"));
            Assert.That(File.ReadAllText(ws.GetPath(".squad", "config.json")), Does.Contain("\"teamRoot\": \".squad\""));
            Assert.That(Directory.Exists(ws.GetPath("casting")), Is.False);
            Assert.That(File.Exists(ws.GetPath(".squad", "casting", "registry.json")), Is.True);
        });
    }

    [TestCase("""{"version":1,"stateBackend":"local","projectKey":"project"}""", false)]
    [TestCase("""{"version":1,"teamRoot":".squad"}""", false)]
    [TestCase("""{"version":1,"teamRoot":".","stateBackend":"orphan"}""", true)]
    [TestCase("""{"version":2,"teamRoot":"."}""", true)]
    [TestCase("""{"version":1,"teamRoot":".","future":true}""", true)]
    [TestCase("""{"version":1,"teamRoot":".","stateLocation":"external","projectKey":"missing"}""", true)]
    [TestCase("{broken", true)]
    public void RepairConfig_DoesNotRewriteMinimalExternalOrUnknownConfig(string config, bool blocked) {
        using var ws = new TestWorkspace();
        ws.CreateFile(Path.Combine(".squad", "config.json"), config);
        ws.CreateFile(Path.Combine(".squad", "team.md"), "# Team");

        if (blocked)
            Assert.Throws<InvalidOperationException>(() => SquadTeamRootRepairService.RepairConfig(ws.RootPath, LegacyAssessment()));
        else
            Assert.That(SquadTeamRootRepairService.RepairConfig(ws.RootPath, LegacyAssessment()), Is.False);

        Assert.That(File.ReadAllText(ws.GetPath(".squad", "config.json")), Is.EqualTo(config));
    }

    [Test]
    public void Notice_DescribesConsentInsteadOfClaimingAutomaticRepair() {
        var notice = SquadTeamRootRepairWorkflow.BuildNoticeEntry(
            new SquadTeamRootAssessment(@"C:\fixture", true, ["agents/"]));
        Assert.Multiple(() => {
            Assert.That(notice, Does.Contain("Opening this workspace did not change it"));
            Assert.That(notice, Does.Not.Contain("corrected automatically"));
            Assert.That(notice, Does.Not.Contain("can be safely removed"));
        });
    }

    private static void SeedRepairablePollution(TestWorkspace ws) {
        ws.CreateFile(Path.Combine(".squad", "config.json"), """{"version":1,"teamRoot":"."}""");
        ws.CreateFile(Path.Combine(".squad", "team.md"), "# Team");
        ws.CreateFile(Path.Combine(".squad", "agents", "scribe", "charter.md"), "# Scribe");
        ws.CreateFile(Path.Combine("agents", "scribe", "charter.md"), "# Scribe");
        ws.CreateFile("loop-daily.md", "# Loop");
    }

    private static SquadRuntimeAssessment LegacyAssessment(string? version = "0.13.0") =>
        SquadRuntimeCompatibility.Assess(new ResolvedCliCandidate(
            CliSelectionMode.Auto, CliInstallSource.NativeOther, CliRuntimeType.NativeExecutable,
            @"C:\fixture\squad.exe", null, version, true, CliCapabilityStatus.Supported, null,
            new CliUpdateInstruction(null, false, null, null)));
}
