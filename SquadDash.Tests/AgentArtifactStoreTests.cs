using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class AgentArtifactStoreTests
{
    [Test]
    public void TryMaterialize_PlanJsonWithCrLfOnlyHashMismatch_RecoversWhenExplicitlyAllowed()
    {
        using var workspace = new TestWorkspace();
        var relativePath = Path.Combine(".squad", "tmp", "agent-artifacts", "plan.json");
        const string lfJson = "{\n  \"groupId\": \"TEST-20261125\",\n  \"tasks\": []\n}\n";
        var crLfJson = lfJson.Replace("\n", "\r\n", StringComparison.Ordinal);
        workspace.CreateFile(relativePath, crLfJson);
        var expectedLfHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(lfJson))).ToLowerInvariant();

        var result = AgentArtifactStore.TryMaterialize(
            workspace.RootPath,
            new AgentArtifactReference { Path = relativePath, Sha256 = expectedLfHash },
            AgentArtifactStore.DefaultMaxInboxBytes,
            archive: false,
            out var artifact,
            out var error,
            allowJsonLineEndingEquivalentHash: true);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True, error);
            Assert.That(artifact, Is.Not.Null);
            Assert.That(artifact!.Content, Is.EqualTo(crLfJson));
            Assert.That(artifact.HashMatchedAfterLineEndingNormalization, Is.True);
            Assert.That(artifact.Sha256, Is.Not.EqualTo(expectedLfHash));
        });
    }

    [Test]
    public void TryMaterialize_CrLfOnlyHashMismatch_RemainsRejectedWithoutPlanRecoveryPolicy()
    {
        using var workspace = new TestWorkspace();
        var relativePath = Path.Combine(".squad", "tmp", "agent-artifacts", "report.json");
        const string lfJson = "{\n  \"ok\": true\n}\n";
        workspace.CreateFile(relativePath, lfJson.Replace("\n", "\r\n", StringComparison.Ordinal));
        var expectedLfHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(lfJson))).ToLowerInvariant();

        var result = AgentArtifactStore.TryMaterialize(
            workspace.RootPath,
            new AgentArtifactReference { Path = relativePath, Sha256 = expectedLfHash },
            AgentArtifactStore.DefaultMaxDisplayBytes,
            archive: false,
            out _,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.False);
            Assert.That(error, Does.Contain("hash did not match"));
        });
    }

    [Test]
    public void TryMaterialize_PlanRecoveryPolicyRejectsNonLineEndingDifferences()
    {
        using var workspace = new TestWorkspace();
        var relativePath = Path.Combine(".squad", "tmp", "agent-artifacts", "plan.json");
        workspace.CreateFile(relativePath, "{\r\n  \"groupId\": \"OTHER-20261125\",\r\n  \"tasks\": []\r\n}\r\n");
        var expectedHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(
                "{\n  \"groupId\": \"TEST-20261125\",\n  \"tasks\": []\n}\n"))).ToLowerInvariant();

        var result = AgentArtifactStore.TryMaterialize(
            workspace.RootPath,
            new AgentArtifactReference { Path = relativePath, Sha256 = expectedHash },
            AgentArtifactStore.DefaultMaxInboxBytes,
            archive: false,
            out _,
            out var error,
            allowJsonLineEndingEquivalentHash: true);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.False);
            Assert.That(error, Does.Contain("hash did not match"));
        });
    }

    [Test]
    public void TryMaterialize_PlanRecoveryPolicyRejectsMalformedJsonWithMatchingNormalizedHash()
    {
        using var workspace = new TestWorkspace();
        var relativePath = Path.Combine(".squad", "tmp", "agent-artifacts", "invalid-plan.json");
        const string invalidLfText = "{\n  \"groupId\": invalid\n}\n";
        workspace.CreateFile(
            relativePath,
            invalidLfText.Replace("\n", "\r\n", StringComparison.Ordinal));
        var expectedLfHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(invalidLfText))).ToLowerInvariant();

        var result = AgentArtifactStore.TryMaterialize(
            workspace.RootPath,
            new AgentArtifactReference { Path = relativePath, Sha256 = expectedLfHash },
            AgentArtifactStore.DefaultMaxInboxBytes,
            archive: false,
            out _,
            out var error,
            allowJsonLineEndingEquivalentHash: true);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.False);
            Assert.That(error, Does.Contain("hash did not match"));
        });
    }

    [Test]
    public void TryMaterialize_RelativeTempPath_ReadsAndArchivesFile()
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(
            Path.Combine(".squad", "tmp", "agent-artifacts", "report.json"),
            "{ \"ok\": true }");

        var result = AgentArtifactStore.TryMaterialize(
            workspace.RootPath,
            new AgentArtifactReference
            {
                Path = ".squad/tmp/agent-artifacts/report.json",
                Language = "json"
            },
            AgentArtifactStore.DefaultMaxDisplayBytes,
            archive: true,
            out var artifact,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True, error);
            Assert.That(artifact, Is.Not.Null);
            Assert.That(artifact!.Content, Is.EqualTo("{ \"ok\": true }"));
            Assert.That(artifact.ArchivedRelativePath, Does.StartWith(Path.Combine(".squad", "archive", "agent-artifacts")));
            Assert.That(File.Exists(artifact.ArchivedPath), Is.True);
        });
    }

    [Test]
    public void TryMaterialize_PathOutsideArtifactRoots_ReturnsFalse()
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile("report.json", "{}");

        var result = AgentArtifactStore.TryMaterialize(
            workspace.RootPath,
            new AgentArtifactReference { Path = "report.json" },
            AgentArtifactStore.DefaultMaxDisplayBytes,
            archive: false,
            out _,
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.False);
            Assert.That(error, Does.Contain(".squad/tmp/agent-artifacts"));
        });
    }

    [Test]
    public void ExpandDisplayArtifacts_ReplacesManifestWithFencedCodeBlock()
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(
            Path.Combine(".squad", "tmp", "agent-artifacts", "payload.json"),
            "{ \"marker\": \"INBOX_MESSAGE_JSON:\" }");
        const string response = """
            Here is the payload.

            SQUADDASH_ARTIFACT_JSON:
            { "path": ".squad/tmp/agent-artifacts/payload.json", "language": "json", "display": "code_block" }
            """;

        var expanded = AgentArtifactBlockExpander.ExpandDisplayArtifacts(response, workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(expanded, Does.Contain("Here is the payload."));
            Assert.That(expanded, Does.Contain("```json"));
            Assert.That(expanded, Does.Contain("{ \"marker\": \"INBOX_MESSAGE_JSON:\" }"));
            Assert.That(expanded, Does.Not.Contain("SQUADDASH_ARTIFACT_JSON:"));
            Assert.That(Directory.GetFiles(workspace.GetPath(".squad", "archive", "agent-artifacts"),
                "payload.json", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        });
    }

    [Test]
    public void TryResolve_ActivePlanExecution_StillArchivesTemporaryPayload()
    {
        using var workspace = new TestWorkspace();
        const string content = """{"groupId":"ACTIVE-20260806","tasks":[]}""";
        workspace.CreateFile(".squad\\tmp\\agent-artifacts\\plan.json", content);
        const string response = """
            TASKS_JSON_FILE:
            {"path":".squad/tmp/agent-artifacts/plan.json"}
            """;

        Assert.That(TaskPlanResponseResolver.TryResolve(response, workspace.RootPath,
            out var parserInput, out _), Is.True);
        var archived = Directory.GetFiles(workspace.GetPath(".squad", "archive", "agent-artifacts"),
            "plan.json", SearchOption.AllDirectories).Single();
        Assert.That(File.ReadAllText(archived), Is.EqualTo(content));
        Assert.That(parserInput, Is.EqualTo("TASKS_JSON:\n" + content));
    }

    [Test]
    public void ExpandDisplayArtifacts_XmlWrappedManifest_ReplacesManifestWithFencedCodeBlock()
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(
            Path.Combine(".squad", "tmp", "agent-artifacts", "prompt.md"),
            "# Escalation Prompt");
        const string response = """
            Created the prompt.

            <SQUADDASH_ARTIFACT_JSON>
            { "path": ".squad/tmp/agent-artifacts/prompt.md", "language": "markdown", "display": "code_block", "label": "Escalation Prompt" }
            </SQUADDASH_ARTIFACT_JSON>
            """;

        var expanded = AgentArtifactBlockExpander.ExpandDisplayArtifacts(response, workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(expanded, Does.Contain("Created the prompt."));
            Assert.That(expanded, Does.Contain("**Escalation Prompt**"));
            Assert.That(expanded, Does.Contain("```markdown"));
            Assert.That(expanded, Does.Contain("# Escalation Prompt"));
            Assert.That(expanded, Does.Not.Contain("<SQUADDASH_ARTIFACT_JSON>"));
            Assert.That(expanded, Does.Not.Contain("</SQUADDASH_ARTIFACT_JSON>"));
        });
    }

    [Test]
    public void ExpandDisplayArtifacts_PlanShapedArtifact_RemainsHidden()
    {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(
            Path.Combine(".squad", "tmp", "agent-artifacts", "plan.json"),
            """{"groupId":"HIDDEN-20260815","tasks":[]}""");
        const string response = """
            Submitting the plan proposal now.

            SQUADDASH_ARTIFACT_JSON:
            { "path": ".squad/tmp/agent-artifacts/plan.json", "language": "json", "display": "code_block" }
            """;

        var expanded = AgentArtifactBlockExpander.ExpandDisplayArtifacts(response, workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(expanded, Is.EqualTo("Submitting the plan proposal now."));
            Assert.That(expanded, Does.Not.Contain("groupId"));
            Assert.That(expanded, Does.Not.Contain("```"));
        });
    }

    [Test]
    public void ResolveActiveWorkspaceRoot_PrefersWorkspaceOverApplicationRoot()
    {
        using var application = new TestWorkspace();
        using var workspace = new TestWorkspace();

        var resolved = AgentArtifactStore.ResolveActiveWorkspaceRoot(
            workspace.RootPath,
            application.RootPath);

        Assert.That(resolved, Is.EqualTo(Path.GetFullPath(workspace.RootPath)));
    }

    [Test]
    public void BindPromptInstructionToWorkspace_NamesOneAuthoritativeRoot()
    {
        using var workspace = new TestWorkspace();

        var instruction = AgentArtifactStore.BindPromptInstructionToWorkspace(
            AgentArtifactStore.BuildPromptInstruction(),
            workspace.RootPath);

        Assert.Multiple(() =>
        {
            Assert.That(instruction, Does.Contain(Path.GetFullPath(workspace.RootPath)));
            Assert.That(instruction, Does.Contain("authoritative artifact workspace root"));
            Assert.That(instruction, Does.Contain("executor working directory is this workspace root"));
            Assert.That(instruction, Does.Contain("Never use a SquadDash session, configuration, cache, or state directory"));
        });
    }

    [Test]
    public void ExpandDisplayArtifacts_MissingFile_UsesMarkdownSafePathSeparators()
    {
        using var workspace = new TestWorkspace();
        const string response = """
            SQUADDASH_ARTIFACT_JSON:
            { "path": ".squad/tmp/agent-artifacts/missing.json", "language": "json" }
            """;

        var expanded = AgentArtifactBlockExpander.ExpandDisplayArtifacts(response, workspace.RootPath);

        Assert.That(expanded, Does.Contain(".squad/tmp/agent-artifacts/missing.json"));
    }

    [Test]
    public void CleanupExpiredArchives_RemovesOldArchivedFiles()
    {
        using var workspace = new TestWorkspace();
        var archivePath = workspace.GetPath(".squad", "archive", "agent-artifacts", "2026-01-01", "old.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        File.WriteAllText(archivePath, "old");
        File.SetLastWriteTimeUtc(archivePath, DateTimeOffset.UtcNow.AddDays(-30).UtcDateTime);

        AgentArtifactStore.CleanupExpiredArchives(
            workspace.RootPath,
            DateTimeOffset.UtcNow,
            TimeSpan.FromDays(14));

        Assert.That(File.Exists(archivePath), Is.False);
    }
}
