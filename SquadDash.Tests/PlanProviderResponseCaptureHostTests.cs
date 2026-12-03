using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanProviderResponseCaptureHostTests
{
    [Test]
    public void OrdinaryQueuedPrompt_DoesNotEnterPlanProtocolCapture()
    {
        PlanProviderResponseCaptureSnapshot? snapshot = null;
        var host = CreateHost(
            dispatch: new PlanProviderDispatchContext(true, false, null),
            apply: value => snapshot = value);

        var captured = host.Capture("ordinary user response");

        Assert.Multiple(() =>
        {
            Assert.That(host.IsPlanProtocolTurn(), Is.False);
            Assert.That(captured, Is.False);
            Assert.That(snapshot, Is.Null);
        });
    }

    [Test]
    public void ActivePlanCompletion_ProducesTypedVerificationSnapshotOutsideMainWindow()
    {
        PlanProviderResponseCaptureSnapshot? snapshot = null;
        var expected = new PlanTaskVerificationResult(
            "PLAN-001",
            "PLAN-001-001",
            "revision-1",
            "abcdef1234567890",
            PlanTaskVerificationVerdict.Accepted,
            "Accepted.",
            [],
            [],
            "Tests passed.",
            []);
        var raw = PlanTaskVerificationResultParser.Marker + "\n" +
                  JsonSerializer.Serialize(expected);
        var host = CreateHost(apply: value => snapshot = value);

        var captured = host.Capture(raw);

        Assert.Multiple(() =>
        {
            Assert.That(host.IsPlanProtocolTurn(), Is.True);
            Assert.That(captured, Is.True);
            Assert.That(snapshot, Is.Not.Null);
            Assert.That(snapshot!.VerificationRawResponse, Is.EqualTo(raw));
            Assert.That(snapshot.VerificationResult, Is.EqualTo(expected));
            Assert.That(snapshot.VerificationError, Is.Null);
        });
    }

    [Test]
    public void StalePlanResponse_IsStillClassifiedAsPlanProtocolButIsNotCapturedIntoCurrentPlan()
    {
        PlanProviderResponseCaptureSnapshot? snapshot = null;
        var host = CreateHost(
            apply: value => snapshot = value,
            executionPlanId: "PLAN-OLD",
            activePlanId: "PLAN-CURRENT");

        var captured = host.Capture("stale plan response");

        Assert.Multiple(() =>
        {
            Assert.That(host.IsPlanProtocolTurn(), Is.True);
            Assert.That(captured, Is.False);
            Assert.That(snapshot, Is.Null);
        });
    }

    [Test]
    public void ValidTaskRepair_NotifiesQueueCleanupOnlyAfterPendingResultIsPersisted()
    {
        PendingRepairResult? persisted = null;
        var host = CreateHost(
            dispatch: new PlanProviderDispatchContext(
                true,
                true,
                PlanRepairReplayPolicy.TaskResultRepairSourceTag),
            activePlanId: null,
            configureExecution: execution => execution with
            {
                ActiveVerificationTaskId = null,
                RecoveryTaskId = "PLAN-001-001",
            },
            pendingRepairPersisted: value => persisted = value);
        var result = new DecomposeStepResult(
            "PLAN-001",
            "PLAN-001-001",
            "revision-1",
            "complete",
            "abc1234",
            "done",
            [],
            new DecomposeStepVerification("passed", "dotnet test", "passed"),
            null,
            null);
        var raw = DecomposeStepResultParser.Marker + "\n" + JsonSerializer.Serialize(result);

        var captured = host.Capture(raw);

        Assert.Multiple(() =>
        {
            Assert.That(captured, Is.True);
            Assert.That(persisted, Is.Not.Null);
            Assert.That(persisted!.TaskId, Is.EqualTo("PLAN-001-001"));
        });
    }

    private static PlanProviderResponseCaptureHost CreateHost(
        PlanProviderDispatchContext? dispatch = null,
        Action<PlanProviderResponseCaptureSnapshot>? apply = null,
        string executionPlanId = "PLAN-001",
        string? activePlanId = "PLAN-001",
        Func<ActiveLoopExecutionState, ActiveLoopExecutionState>? configureExecution = null,
        Action<PendingRepairResult>? pendingRepairPersisted = null)
    {
        ActiveLoopExecutionState? execution = new(
            "loop.md",
            executionPlanId,
            executionPlanId,
            "revision-1",
            RecoveryTaskId: "PLAN-001-001",
            ActiveVerificationTaskId: "PLAN-001-001");
        execution = configureExecution?.Invoke(execution) ?? execution;
        return new PlanProviderResponseCaptureHost(new PlanProviderResponseCapturePorts(
            () => execution,
            value => execution = value,
            () => dispatch ?? new PlanProviderDispatchContext(false, false, null),
            () => activePlanId,
            () => "PLAN-001-001",
            () => "revision-1",
            _ => (false, null),
            () => new PlanTaskVerificationResponseCaptureState(null, null, null),
            apply ?? (_ => { }),
            pendingRepairPersisted));
    }
}
