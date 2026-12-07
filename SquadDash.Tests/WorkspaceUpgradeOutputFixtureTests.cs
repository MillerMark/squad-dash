using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceUpgradeOutputFixtureTests
{
    internal sealed record Specimen(
        string Id, string Version, string[] Sources, string Stdout, string Stderr,
        string[] Safe, string[] Tracked, string[] Warnings, bool NoChanges);

    private static JsonDocument LoadFixtures()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null)
        {
            var path = Path.Combine(directory.FullName, "SquadDash.Tests", "Fixtures",
                "SquadCompatibility", "upgrade-dry-run.v1.json");
            if (File.Exists(path))
                return JsonDocument.Parse(File.ReadAllText(path));
            directory = directory.Parent;
        }
        throw new FileNotFoundException("The versioned upgrade-output fixture is required.");
    }

    internal static Specimen[] ReadSpecimens()
    {
        using var document = LoadFixtures();
        return document.RootElement.GetProperty("specimens").Deserialize<Specimen[]>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    public static IEnumerable<TestCaseData> Specimens() =>
        ReadSpecimens().Select(specimen => new TestCaseData(specimen).SetArgDisplayNames(specimen.Id));

    [Test]
    public void Provenance_IsExplicitlyReconstructedNotCapturedOrExecutionQualified()
    {
        using var document = LoadFixtures();
        Assert.Multiple(() =>
        {
            Assert.That(document.RootElement.GetProperty("schemaVersion").GetInt32(), Is.EqualTo(1));
            Assert.That(document.RootElement.GetProperty("provenance").GetString(),
                Is.EqualTo("source-reconstructed, not captured from CLI executions"));
            Assert.That(document.RootElement.GetProperty("scope").GetString(), Does.Contain("synthetic"));
            Assert.That(document.RootElement.GetProperty("executionSafety").GetString(), Does.Contain("Not established"));
            Assert.That(ReadSpecimens().Select(specimen => specimen.Version).Distinct(),
                Is.EquivalentTo(new[] { "0.12.0", "0.13.1", "1.0.0", "2.0.0" }));
            foreach (var specimen in ReadSpecimens())
                Assert.That(specimen.Sources, Has.All.StartsWith(
                    $"https://github.com/github/squad/blob/v{specimen.Version}/"));
        });
    }

    [TestCaseSource(nameof(Specimens))]
    public void KnownVersionedOutput_ParsesOnlyReportedPathsAndPreservesRawStreams(Specimen specimen)
    {
        var result = Parse(specimen);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Complete));
            Assert.That(result.Success, Is.True);
            Assert.That(result.IsComplete, Is.True);
            Assert.That(result.HasNoChanges, Is.EqualTo(specimen.NoChanges));
            Assert.That(result.SafeAdditionsOrRefreshes, Is.EquivalentTo(specimen.Safe));
            Assert.That(result.TrackedLocalChangesAtRisk, Is.EquivalentTo(specimen.Tracked));
            Assert.That(result.GeneratedFilesAtRisk, Is.Empty);
            Assert.That(result.StandardOutput, Is.EqualTo(specimen.Stdout));
            Assert.That(result.StandardError, Is.EqualTo(specimen.Stderr));
            Assert.That(result.Warnings, Is.EqualTo(specimen.Warnings));
            Assert.That(result.Approval, Is.Null, "Recognizing output alone cannot mint an identity-bound approval.");
        });
    }

    [TestCaseSource(nameof(Specimens))]
    public void RawOutputDrift_UnknownLocalizedMixedAndTruncatedNeverMeansNoChanges(Specimen specimen)
    {
        var footer = "Run without --dry-run to apply.";
        var mutations = new[]
        {
            "",
            "Already up to date (v" + specimen.Version + ")",
            "All files unchanged",
            specimen.Stdout.Replace("Dry run", "Simulation", StringComparison.Ordinal),
            specimen.Stdout.Replace(footer, "Exectuez sans --dry-run pour appliquer.", StringComparison.Ordinal),
            specimen.Stdout.Replace(footer, "", StringComparison.Ordinal),
            "Unexpected bootstrap output\n" + specimen.Stdout,
            specimen.Stdout + "Unexpected trailing output\n",
            specimen.Stdout + specimen.Stdout,
            specimen.Stdout + ReadSpecimens().First(other => other.Version != specimen.Version).Stdout,
            specimen.Stdout.Replace(footer, "Would append 1 rule(s) to .gitattributes (existing lines untouched).\n" + footer,
                StringComparison.Ordinal),
            specimen.Stdout.Replace("Dry run", "\x1b[2JDry run", StringComparison.Ordinal),
            specimen.Stdout.Replace(footer, "Would migrate legacy casting state to a managed registry/history pair.\n" + footer,
                StringComparison.Ordinal)
        };
        foreach (var stdout in mutations)
            AssertIncomplete(WorkspaceUpgradeService.ParseVersionedDryRunOutput(specimen.Version, stdout, ""), stdout);

        var lines = specimen.Stdout.Split('\n');
        for (var length = 1; length < lines.Length; length++)
        {
            var prefix = string.Join('\n', lines.Take(length));
            if (!prefix.Contains(footer, StringComparison.Ordinal))
                AssertIncomplete(WorkspaceUpgradeService.ParseVersionedDryRunOutput(specimen.Version, prefix, ""), prefix);
        }
    }

    [TestCaseSource(nameof(Specimens))]
    public void StderrAndUnknownWarning_ArePreservedAndIncomplete(Specimen specimen)
    {
        const string stderr = "  warning: source drift\r\nsecond diagnostic\r\n";
        const string warning = "\x1b[33m\u26a0\ufe0f\x1b[0m Could not plan client files: fixture warning";
        var stdout = specimen.Stdout + warning + "\r\n";
        var result = WorkspaceUpgradeService.ParseVersionedDryRunOutput(specimen.Version, stdout, stderr);
        AssertIncomplete(result, stdout);
        Assert.Multiple(() =>
        {
            Assert.That(result.StandardOutput, Is.EqualTo(stdout));
            Assert.That(result.StandardError, Is.EqualTo(stderr));
            Assert.That(result.Warnings, Does.Contain(warning));
            Assert.That(result.Warnings, Does.Contain("  warning: source drift"));
            Assert.That(result.Warnings, Does.Contain("second diagnostic"));
        });
        AssertIncomplete(WorkspaceUpgradeService.ParseVersionedDryRunOutput(specimen.Version, specimen.Stdout, stderr),
            specimen.Stdout);
    }

    [TestCase("\n")]
    [TestCase("\r\n")]
    [TestCase("\r")]
    public void WarningLines_PreserveContentAcrossLineEndings(string newline)
    {
        var specimen = ReadSpecimens().Single(item => item.Id == "013-coordinator-warning");
        var stdout = specimen.Stdout.Replace("\n", newline, StringComparison.Ordinal);
        var result = WorkspaceUpgradeService.ParseVersionedDryRunOutput(specimen.Version, stdout, "");
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Complete));
            Assert.That(result.StandardOutput, Is.EqualTo(stdout));
            Assert.That(result.Warnings, Is.EqualTo(specimen.Warnings));
        });
    }

    [TestCaseSource(nameof(Specimens))]
    public void KnownShapeWithWrongOrUninspectedVersion_IsIncomplete(Specimen specimen)
    {
        foreach (var version in new string?[] { null, "", "0.13.0", "1.9.0", "2.0.1", "3.0.0", "2.0.0-insider.1" })
            AssertIncomplete(WorkspaceUpgradeService.ParseVersionedDryRunOutput(version, specimen.Stdout, ""), specimen.Stdout);
        var wrongVersion = specimen.Version == "2.0.0" ? "0.12.0" : "2.0.0";
        AssertIncomplete(WorkspaceUpgradeService.ParseVersionedDryRunOutput(wrongVersion, specimen.Stdout, ""), specimen.Stdout);
    }

    [TestCase("012-create-overwrite", "Would overwrite 2", "Would overwrite 1")]
    [TestCase("012-create-overwrite", "Would overwrite 2", "Would overwrite 2147483648")]
    [TestCase("012-create-overwrite", "templates/charter.md", "templates/session-init-reference.md")]
    [TestCase("012-create-overwrite", "templates/charter.md", "../.github/../outside.md")]
    [TestCase("012-create-overwrite", "templates/charter.md", "C:/outside.md")]
    [TestCase("012-create-overwrite", "templates/charter.md", "..")]
    [TestCase("012-create-overwrite", "create  ", "Create  ")]
    [TestCase("200-content-plan", "Would write 2", "Would write 3")]
    [TestCase("200-content-plan", "1 overwrite, 1 create", "0 overwrite, 2 create")]
    [TestCase("200-content-plan", "1 backed up", "0 backed up")]
    [TestCase("200-content-plan", "history.md.local-backup", "other.md.local-backup")]
    [TestCase("200-content-plan", "Would preserve 1", "Would preserve 2")]
    [TestCase("200-content-plan", "Would preserve 1", "Would preserve 2147483648")]
    [TestCase("200-content-plan", ".squad/templates/history.md", ".squad/templates/charter.md")]
    [TestCase("200-content-plan", ".squad/templates/charter.md", "../outside.md")]
    [TestCase("200-content-plan", ".squad/templates/charter.md", "..")]
    [TestCase("200-content-plan", "7 squad-owned", "2147483648 squad-owned")]
    [TestCase("200-no-changes", "All 7", "All 2147483648")]
    [TestCase("200-no-changes", "Run without", "  create .squad/unexpected.md\nRun without")]
    public void CountsPathsAndUnexpectedActions_DriftFailsClosed(string id, string before, string after)
    {
        var specimen = ReadSpecimens().Single(item => item.Id == id);
        var stdout = specimen.Stdout.Replace(before, after, StringComparison.Ordinal);
        Assert.That(stdout, Is.Not.EqualTo(specimen.Stdout), "Mutation must alter the fixture.");
        AssertIncomplete(WorkspaceUpgradeService.ParseVersionedDryRunOutput(specimen.Version, stdout, ""), stdout);
    }

    [TestCase("incomplete")]
    [TestCase("unavailable")]
    [TestCase("unsuccessful")]
    public void ApprovalAndApplyValidation_RejectNonCompleteEvidence(string state)
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\team.md", "# Existing team");
        var candidate = Candidate();
        var preview = state switch
        {
            "unavailable" => WorkspaceUpgradeDryRunResult.Failed("Non-mutation not established.") with { IsComplete = true },
            "unsuccessful" => new WorkspaceUpgradeDryRunResult([], [], []) { Success = false, IsComplete = true },
            _ => WorkspaceUpgradeService.ParseVersionedDryRunOutput("0.12.0", "Dry run", "")
        };
        var approval = new WorkspaceUpgradePreviewApproval(
            WorkspaceUpgradePreviewBinding.Capture(candidate, workspace.RootPath), preview);
        Assert.Multiple(() =>
        {
            Assert.That(approval.TryApprove(candidate, workspace.RootPath), Is.False);
            Assert.That(approval.IsApproved, Is.False);
            Assert.That(approval.ValidateForApply(candidate, workspace.RootPath),
                Does.Contain("incomplete or unavailable"));
            Assert.That(approval.TryApprove(candidate, workspace.RootPath), Is.False);
            Assert.That(preview.HasNoChanges, Is.False);
        });
    }

    [TestCase("--migrate-directory")]
    [TestCase("--state-backend")]
    [TestCase("--migrate")]
    [TestCase("--self")]
    [TestCase("--insider")]
    [TestCase("--force")]
    [TestCase("--help")]
    [TestCase("--clients")]
    [TestCase("--team-root")]
    [TestCase("--dry-run")]
    [TestCase("--migrate-directory=true")]
    [TestCase("--unknown")]
    public void PreviewCommandBuilder_RejectsEveryAdditionalFlag(string flag)
    {
        var arguments = new[] { "upgrade", "--dry-run", flag };
        Assert.Throws<ArgumentException>(() => SquadCliCommands.BuildWorkspaceUpgradePreviewArguments(arguments));
        Assert.Throws<ArgumentException>(() => SquadCliCommands.BuildCommandStartInfo(
            Candidate(), @"C:\workspace", arguments));
    }

    [Test]
    public void PreviewCommandBuilder_OnlyOrdinaryArgumentsAndReturnsDefensiveCopy()
    {
        var input = new[] { "upgrade", "--dry-run" };
        var arguments = SquadCliCommands.BuildWorkspaceUpgradePreviewArguments(input);
        input[1] = "--self";
        Assert.That(arguments, Is.EqualTo(new[] { "upgrade", "--dry-run" }));
        Assert.Throws<ArgumentException>(() => SquadCliCommands.BuildWorkspaceUpgradePreviewArguments(["upgrade"]));
        Assert.Throws<ArgumentException>(() => SquadCliCommands.BuildWorkspaceUpgradePreviewArguments(["migrate", "--dry-run"]));
        Assert.Throws<ArgumentException>(() => SquadCliCommands.BuildWorkspaceUpgradePreviewArguments(["upgrade", "--help"]));
    }

    private static WorkspaceUpgradeDryRunResult Parse(Specimen specimen) =>
        WorkspaceUpgradeService.ParseVersionedDryRunOutput(specimen.Version, specimen.Stdout, specimen.Stderr);

    private static void AssertIncomplete(WorkspaceUpgradeDryRunResult result, string stdout)
    {
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(WorkspaceUpgradePreviewStatus.Incomplete), stdout);
            Assert.That(result.Success, Is.False, stdout);
            Assert.That(result.IsComplete, Is.False, stdout);
            Assert.That(result.HasNoChanges, Is.False, stdout);
            Assert.That(result.StandardOutput, Is.EqualTo(stdout));
            Assert.That(result.Approval, Is.Null);
        });
    }

    private static ResolvedCliCandidate Candidate() =>
        new(CliSelectionMode.CustomPath, CliInstallSource.Custom, CliRuntimeType.NativeExecutable,
            @"C:\never-execute\squad.exe", null, "0.12.0", true, CliCapabilityStatus.Supported, null,
            new CliUpdateInstruction(null, false, null, null));
}
