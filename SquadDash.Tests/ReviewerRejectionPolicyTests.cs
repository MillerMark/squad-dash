namespace SquadDash.Tests;

[TestFixture]
internal sealed class ReviewerRejectionPolicyTests
{
    private static readonly string[] CoordinatorCopies =
    [
        ".github/agents/squad.agent.md",
        ".github/agents/squad.agent.md.local-backup",
        ".squad/templates/squad.agent.md",
        ".squad/templates/squad.agent.md.template",
    ];

    private static readonly string[] PolicySurfaces =
    [
        .. CoordinatorCopies,
        ".github/skills/reviewer-protocol/SKILL.md",
        ".github/skills/agent-collaboration/SKILL.md",
        ".squad/templates/skills/reviewer-protocol/SKILL.md",
        ".squad/templates/skills/agent-collaboration/SKILL.md",
        ".squad/templates/charter.md",
        ".squad/templates/Rai-charter.md",
        ".squad/templates/rai-policy.md",
        ".squad/templates/fact-checker-charter.md",
        ".squad/templates/fact-checker-policy.md",
        ".squad/templates/issue-lifecycle.md",
        ".squad/templates/orchestration-log.md",
        ".squad/templates/run-output.md",
        ".squad/templates/workflow-wiring-guide.md",
        ".squad/templates/workflow-wiring-appendix-a-code-reviewer.md",
        ".squad/rai/policy.md",
        ".squad/agents/Rai/charter.md",
        ".squad/agents/fact-checker/charter.md",
    ];

    [Test]
    public void CoordinatorAndTemplateCopiesShareCorrectiveRoutingPolicy()
    {
        var root = RepositoryRoot();
        var expected = PolicySection(Read(root, CoordinatorCopies[0]));

        Assert.Multiple(() =>
        {
            foreach (var path in CoordinatorCopies)
                Assert.That(PolicySection(Read(root, path)), Is.EqualTo(expected), path);

            Assert.That(expected, Does.Contain("default corrective path returns the work to the **same agent**")
                .And.Contain("A **different, suitably qualified agent** MUST independently verify the correction")
                .And.Contain("demonstrated capability mismatch")
                .And.Contain("explicit need for a clean-room or independent rewrite")
                .And.Contain("or user direction")
                .And.Contain("complete task contract")
                .And.Contain("all failed or overstated claims")
                .And.Contain("reviewer evidence and feedback"));
        });
    }

    [Test]
    public void GeneratedSkillCopiesMatchCheckedInTemplateSources()
    {
        var root = RepositoryRoot();
        Assert.Multiple(() =>
        {
            Assert.That(Read(root, ".github/skills/reviewer-protocol/SKILL.md"),
                Is.EqualTo(Read(root, ".squad/templates/skills/reviewer-protocol/SKILL.md")));
            Assert.That(Read(root, ".github/skills/agent-collaboration/SKILL.md"),
                Is.EqualTo(Read(root, ".squad/templates/skills/agent-collaboration/SKILL.md")));
        });
    }

    [Test]
    public void CurrentPolicySurfacesContainNoAutomaticLockoutVariants()
    {
        string[] forbidden =
        [
            "original author is locked out",
            "original author locked out",
            "different agent must own the revision",
            "strict lockout",
            "does not get to self-revise",
            "must not be the original author",
            "rejection lockout",
        ];

        var root = RepositoryRoot();
        Assert.Multiple(() =>
        {
            foreach (var path in PolicySurfaces)
            {
                var content = Read(root, path);
                foreach (var phrase in forbidden)
                    Assert.That(content, Does.Not.Contain(phrase).IgnoreCase,
                        $"{path} restores forbidden automatic-lockout language: {phrase}");
            }
        });
    }

    [Test]
    public void SafetyPoliciesKeepBlockingAndNarrowAdversarialContainment()
    {
        var root = RepositoryRoot();
        var coordinator = Read(root, ".github/agents/squad.agent.md");
        var raiPolicy = Read(root, ".squad/rai/policy.md");

        Assert.Multiple(() =>
        {
            Assert.That(coordinator, Does.Contain("Critical safety findings always block shipment")
                .And.Contain("may be compromised or adversarial")
                .And.Contain("never apply this exclusion to ordinary quality defects"));
            Assert.That(raiPolicy, Does.Contain("original author corrects the work by default")
                .And.Contain("may be compromised or adversarial")
                .And.Contain("do not apply this stricter treatment to ordinary rejected work"));
        });
    }

    private static string PolicySection(string content)
    {
        const string heading = "## Reviewer Rejection and Correction Protocol";
        var start = content.IndexOf(heading, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), "Corrective policy heading is missing.");
        var end = content.IndexOf("\n---\n", start, StringComparison.Ordinal);
        Assert.That(end, Is.GreaterThan(start), "Corrective policy terminator is missing.");
        return content[start..end];
    }

    private static string Read(string root, string relativePath) =>
        File.ReadAllText(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)))
            .ReplaceLineEndings("\n");

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "squad-dash.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
