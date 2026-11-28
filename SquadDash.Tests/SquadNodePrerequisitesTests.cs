namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadNodePrerequisitesTests
{
    [TestCase("v22.4.9", ">=22.5.0", false)]
    [TestCase("v22.5.0", ">=22.5.0", true)]
    [TestCase("v24.0.0", ">=22.5.0", true)]
    [TestCase("v22.5.0-rc.1", ">=22.5.0", false)]
    [TestCase("v20.0.0", ">=18.0.0 <21.0.0", true)]
    [TestCase("v22.0.0", ">=18.0.0 <21.0.0", false)]
    [TestCase("v24.0.0", "^20.9.0 || >=22.5.0", true)]
    [TestCase("v21.0.0", "^20.9.0 || >=22.5.0", false)]
    [TestCase("v22.5.9", "~22.5.0", true)]
    [TestCase("v22.6.0", "~22.5.0", false)]
    [TestCase("v22.5.0", "22.x", true)]
    [TestCase("v22.5.0", "22.5.*", true)]
    [TestCase("v22.5.0", "<=22", true)]
    [TestCase("v22.5.0", ">22", false)]
    [TestCase("v23.0.0", ">22", true)]
    [TestCase("v22.5.0", "unrecognized", false)]
    [TestCase("v22.5.0", "22.99999999999", false)]
    [TestCase("not a version", "*", false)]
    public void EngineEvaluation_IsPureAndConservative(string node, string engine, bool expected) =>
        Assert.That(SquadNodePrerequisites.SatisfiesEngine(node, engine), Is.EqualTo(expected));

    [TestCase("0.9.5", null, null)]
    [TestCase(null, null, null)]
    [TestCase("0.12.0", ">=22.5.0", ">=22.5.0")]
    [TestCase("0.12.0", null, ">=22.5.0")]
    [TestCase("0.12.0", ">=20.0.0", ">=20.0.0")]
    [TestCase("2.0.0", null, ">=22.5.0")]
    [TestCase("3.0.0", null, null)]
    public void CliRequirement_UsesInstalledMetadata_NotAnAssumedHistoricalFloor(string? cli, string? engine, string? expected) =>
        Assert.That(SquadNodePrerequisites.GetCliEngineRequirement(cli, engine), Is.EqualTo(expected));

    [Test]
    public void BridgeFloor_IsSeparateFromTheCliPackageFloor()
    {
        Assert.That(SquadRuntimeCompatibility.BaselineCliVersion, Is.EqualTo("0.12.0"));
        Assert.That(SquadNodePrerequisites.BridgeNodeEngine, Is.EqualTo("^22.13.0 || >=24"));
        Assert.That(SquadNodePrerequisites.BridgeMinimumVersion, Is.EqualTo(new System.Version(22, 13, 0)));
        Assert.That(SquadNodePrerequisites.SatisfiesEngine("23.0.0", SquadNodePrerequisites.BridgeNodeEngine), Is.False);
    }
}
