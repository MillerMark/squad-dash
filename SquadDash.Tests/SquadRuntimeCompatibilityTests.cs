namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadRuntimeCompatibilityTests {
    [TestCase("0.11.9", false)]
    [TestCase("0.12.0", true)]
    [TestCase("v0.12.0", true)]
    [TestCase("0.12.5-insider.1", true)]
    [TestCase("0.13.1", true)]
    [TestCase("1.0.0", true)]
    [TestCase("2.0.0", false)]
    [TestCase("2.99.0", false)]
    [TestCase("3.0.0", false)]
    [TestCase("0.12.0-rc.1", true)]
    [TestCase("0.12.0+build.7", true)]
    [TestCase("0.12", false)]
    [TestCase("0.12.0.1", false)]
    [TestCase("squad 2.0.0", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    [TestCase("unknown", false)]
    public void CommandCapabilities_UseFiniteQualifiedLanes(string? version, bool expected) {
        Assert.Multiple(() => {
            Assert.That(SquadRuntimeCompatibility.SupportsUpdateCheckJson(version), Is.EqualTo(expected));
            Assert.That(SquadRuntimeCompatibility.SupportsModelsRefresh(version), Is.EqualTo(expected));
            Assert.That(SquadRuntimeCompatibility.SupportsWorkspaceUpgradeDryRunPreview(version), Is.EqualTo(expected));
        });
    }

    [TestCase("0.11.9", false)]
    [TestCase("0.12.0", true)]
    [TestCase("2.0.0", true)]
    [TestCase("0.12.0.1", true)]
    public void ReasoningHelper_RetainsExistingBehavior(string version, bool expected) =>
        Assert.That(SquadRuntimeCompatibility.SupportsReasoningEffortPassThrough(version), Is.EqualTo(expected));
}
