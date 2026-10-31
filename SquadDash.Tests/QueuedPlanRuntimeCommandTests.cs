namespace SquadDash.Tests;

[TestFixture]
internal sealed class QueuedPlanRuntimeCommandTests
{
    [Test]
    public void EncodeDecode_PreservesPlanRevisionAndOperationCorrelation()
    {
        var command = new QueuedPlanRuntimeCommand(
            "plan-42", "revision-3", "operation-9", QueuedPlanRuntimeCommand.Resume, "Plan");

        Assert.That(QueuedPlanRuntimeCommand.TryDecode(command.Encode(), out var restored), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(restored?.PlanId, Is.EqualTo("plan-42"));
            Assert.That(restored?.Revision, Is.EqualTo("revision-3"));
            Assert.That(restored?.OperationId, Is.EqualTo("operation-9"));
            Assert.That(restored?.Kind, Is.EqualTo(QueuedPlanRuntimeCommand.Resume));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("SQUADDASH_QUEUED_PLAN_RUNTIME_V1:not-base64")]
    public void TryDecode_InvalidPayload_IsRejected(string? payload)
    {
        Assert.That(QueuedPlanRuntimeCommand.TryDecode(payload, out _), Is.False);
    }
}
