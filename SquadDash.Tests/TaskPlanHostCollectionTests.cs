namespace SquadDash.Tests;

[TestFixture]
internal sealed class TaskPlanHostCollectionTests
{
    [Test]
    public void TryCreateCandidate_AcceptsVerifiedPlanningArchitectPlan()
    {
        var evt = MakeEvent();

        var accepted = TaskPlanHostCollection.TryCreateCandidate(
            evt, out var candidate, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.True, error);
            Assert.That(candidate, Is.Not.Null);
            Assert.That(candidate!.ToolCallId, Is.EqualTo("tool-rory-plan"));
            Assert.That(candidate.AgentName, Is.EqualTo("rory"));
            Assert.That(candidate.RawResponse, Does.Contain("TASKS_JSON:"));
            Assert.That(error, Is.Null);
        });
    }

    [Test]
    public void TryCreateCandidate_AcceptsFileBackedPlanTransport()
    {
        var evt = MakeEvent();
        evt.LatestResponse = "TASKS_JSON_FILE:\n{\"path\":\".squad/tmp/agent-artifacts/plan.json\"}";

        var accepted = TaskPlanHostCollection.TryCreateCandidate(
            evt, out var candidate, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.True, error);
            Assert.That(candidate, Is.Not.Null);
            Assert.That(candidate!.RawResponse, Does.Contain("TASKS_JSON_FILE:"));
        });
    }

    [TestCase(false, TaskPlanHostCollection.Protocol, "rory")]
    [TestCase(true, "staged_plan_revision", "rory")]
    [TestCase(true, TaskPlanHostCollection.Protocol, "other-agent")]
    public void TryCreateCandidate_RejectsUnverifiedUnrelatedOrWrongAgent(
        bool verified,
        string protocol,
        string agentName)
    {
        var evt = MakeEvent();
        evt.HostProtocolVerified = verified;
        evt.HostProtocol = protocol;
        evt.AgentName = agentName;

        var accepted = TaskPlanHostCollection.TryCreateCandidate(
            evt, out var candidate, out _);

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.False);
            Assert.That(candidate, Is.Null);
        });
    }

    [Test]
    public void TryCreateCandidate_RejectsReceiptWithoutPlanTransport()
    {
        var evt = MakeEvent();
        evt.LatestResponse = "I prepared a plan.";

        var accepted = TaskPlanHostCollection.TryCreateCandidate(
            evt, out var candidate, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.False);
            Assert.That(candidate, Is.Null);
            Assert.That(error, Does.Contain("task-plan transport"));
        });
    }

    private static SquadSdkEvent MakeEvent() => new()
    {
        Type = "subagent_completed",
        ToolCallId = "tool-rory-plan",
        AgentName = "rory",
        HostProtocolVerified = true,
        HostProtocol = TaskPlanHostCollection.Protocol,
        LatestResponse = """
            TASKS_JSON:
            {
              "groupId": "GEMINIDIAG-20261106",
              "groupTitle": "Gemini diagnostics",
              "branch": "fix/gemini-diagnostics",
              "summary": "Improve request diagnostics.",
              "tasks": [
                {
                  "id": "GEMINIDIAG-20261106-001",
                  "title": "Improve diagnostics",
                  "description": "Preserve diagnostic metadata.",
                  "dependsOn": [],
                  "priority": "high"
                }
              ]
            }
            """,
    };
}
