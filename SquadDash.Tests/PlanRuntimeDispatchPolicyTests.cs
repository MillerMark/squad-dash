namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRuntimeDispatchPolicyTests
{
    [Test]
    public void ResultRepairAfterSuccessfulSend_ContinuesOperationAndPreservesRecoveryBudget()
    {
        var state = State(
            PlanRuntimeSendStatus.Succeeded,
            new PlanRuntimeFailure(
                "operation-1",
                "send-1",
                PlanRuntimeFailureDisposition.Retrying,
                "No verification result was returned.",
                DateTimeOffset.UtcNow,
                PlanRuntimeFailureKind.ResultContract));

        var dispatch = PlanRuntimeDispatchPolicy.Resolve(state, "operation-2");

        Assert.Multiple(() =>
        {
            Assert.That(dispatch.OperationId, Is.EqualTo("operation-1"));
            Assert.That(dispatch.ContinuesOperation, Is.True);
            Assert.That(state.Recovery!.VerificationResultRecoveryRequests, Is.EqualTo(1));
        });
    }

    [Test]
    public void CompletedTransportWithoutRetryingFailure_StartsNewOperation()
    {
        var dispatch = PlanRuntimeDispatchPolicy.Resolve(
            State(PlanRuntimeSendStatus.Succeeded, failure: null),
            "operation-2");

        Assert.Multiple(() =>
        {
            Assert.That(dispatch.OperationId, Is.EqualTo("operation-2"));
            Assert.That(dispatch.Attempt, Is.EqualTo(1));
            Assert.That(dispatch.ContinuesOperation, Is.False);
        });
    }

    [Test]
    public void RetryingFailureFromOlderOperation_DoesNotCaptureNewOperation()
    {
        var state = State(
            PlanRuntimeSendStatus.Succeeded,
            new PlanRuntimeFailure(
                "older-operation",
                "older-send",
                PlanRuntimeFailureDisposition.Retrying,
                "Stale failure.",
                DateTimeOffset.UtcNow));

        var dispatch = PlanRuntimeDispatchPolicy.Resolve(state, "operation-2");

        Assert.That(dispatch.OperationId, Is.EqualTo("operation-2"));
    }

    private static PlanRuntimeState State(
        string sendStatus,
        PlanRuntimeFailure? failure)
    {
        var now = DateTimeOffset.UtcNow;
        return new PlanRuntimeState(
            Version: 1,
            Phase: PlanRuntimePhase.Recovering,
            CurrentOperation: new PlanRuntimeOperation(
                "operation-1",
                PlanRuntimeOperationKind.ExecuteStep,
                PlanRuntimeOperationStatus.Active,
                now,
                "PLAN-001-004"),
            CurrentSend: new PlanRuntimeSend(
                "send-1",
                "operation-1",
                1,
                sendStatus,
                now,
                now),
            CurrentFailure: failure,
            Recovery: new PlanRuntimeRecoveryState(
                VerificationResultRecoveryRequests: 1));
    }
}
