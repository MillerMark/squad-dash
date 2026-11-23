namespace SquadDash.Tests;

[TestFixture]
internal sealed class AgentDelegationToolPolicyTests
{
    [TestCase("task")]
    [TestCase("TASK")]
    [TestCase("delegate_temporary_agent")]
    [TestCase("DELEGATE_TEMPORARY_AGENT")]
    [TestCase("delegate_roster_agent")]
    [TestCase("DELEGATE_ROSTER_AGENT")]
    public void IsAgentDelegationTool_AcceptsEveryDelegationEntryPoint(string toolName)
    {
        Assert.That(AgentDelegationToolPolicy.IsAgentDelegationTool(toolName), Is.True);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("read_agent")]
    [TestCase("report_intent")]
    public void IsAgentDelegationTool_RejectsUnrelatedTools(string? toolName)
    {
        Assert.That(AgentDelegationToolPolicy.IsAgentDelegationTool(toolName), Is.False);
    }
}
