namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanTaskProofPromptContextTests
{
    [Test]
    public void WorkerProofs_IncludeExactInitialResultSchema()
    {
        var context = PlanTaskProofPromptContext.Build(
            [new DecomposedTaskProofRequirement(
                "eye-profile-compatibility",
                "automated-test",
                "Run the focused Eye profile checks.")]);

        Assert.Multiple(() =>
        {
            Assert.That(context, Does.Contain("\"requirementId\":\"eye-profile-compatibility\""));
            Assert.That(context, Does.Contain("\"proofType\":\"automated-test\""));
            Assert.That(context, Does.Contain("\"summary\":"));
            Assert.That(context, Does.Contain("\"artifacts\":[]"));
            Assert.That(context, Does.Contain("Do not substitute `observation`"));
        });
    }

    [Test]
    public void DurableProofs_AreUsedWhenExecutionProjectionOmitsThem()
    {
        var context = PlanTaskProofPromptContext.Build(
            currentRequirements: null,
            durableRequirements:
            [
                new PlanTaskProofRequirement(
                    "host-commit",
                    "host-recorded",
                    "Record the accepted commit."),
                new PlanTaskProofRequirement(
                    "focused-build",
                    "build",
                    "Build the focused project."),
            ]);

        Assert.Multiple(() =>
        {
            Assert.That(context, Does.Contain("\"requirementId\":\"focused-build\""));
            Assert.That(context, Does.Contain("SquadDash records these host-owned proofs"));
            Assert.That(context, Does.Contain("\"requirementId\":\"host-commit\""));
        });
    }

    [Test]
    public void NoProofs_ReturnNoPlanProofContext()
    {
        Assert.That(PlanTaskProofPromptContext.Build(null, null), Is.Null);
    }
}
