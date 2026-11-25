namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRuntimeTerminalDiagnosticsPolicyTests
{
    [Test]
    public void HostFailure_UsesDurablePlanRecoverySurface()
    {
        var plan = MakePlan(PlanRuntimeFailureKind.Host, sendId: string.Empty);
        var effect = new PlanRuntimeEffect(
            PlanRuntimeEffectKind.PublishTerminalDiagnostics,
            "operation-1");

        var result = PlanRuntimeTerminalDiagnosticsPolicy.Evaluate(plan, effect);

        Assert.That(result, Is.EqualTo(PlanRuntimeTerminalDiagnosticsKind.UsePlanRecoverySurface));
    }

    [Test]
    public void ProviderFailure_ShowsProviderDiagnostics()
    {
        var plan = MakePlan(PlanRuntimeFailureKind.Provider);
        var effect = MakeEffect();

        var result = PlanRuntimeTerminalDiagnosticsPolicy.Evaluate(plan, effect);

        Assert.That(result, Is.EqualTo(PlanRuntimeTerminalDiagnosticsKind.ShowProviderDiagnostics));
    }

    [TestCase(PlanRuntimeFailureDisposition.Recovered)]
    [TestCase(PlanRuntimeFailureDisposition.Superseded)]
    [TestCase(PlanRuntimeFailureDisposition.Retrying)]
    public void NonTerminalFailure_IsSuppressed(string disposition)
    {
        var plan = MakePlan(PlanRuntimeFailureKind.Provider, disposition);

        var result = PlanRuntimeTerminalDiagnosticsPolicy.Evaluate(plan, MakeEffect());

        Assert.That(result, Is.EqualTo(PlanRuntimeTerminalDiagnosticsKind.SuppressStale));
    }

    [Test]
    public void DifferentOperation_IsSuppressed()
    {
        var plan = MakePlan(PlanRuntimeFailureKind.Provider);
        var effect = MakeEffect() with { OperationId = "newer-operation" };

        var result = PlanRuntimeTerminalDiagnosticsPolicy.Evaluate(plan, effect);

        Assert.That(result, Is.EqualTo(PlanRuntimeTerminalDiagnosticsKind.SuppressStale));
    }

    [Test]
    public void DifferentProviderSend_IsSuppressed()
    {
        var plan = MakePlan(PlanRuntimeFailureKind.Provider);
        var effect = MakeEffect() with { SendId = "newer-send" };

        var result = PlanRuntimeTerminalDiagnosticsPolicy.Evaluate(plan, effect);

        Assert.That(result, Is.EqualTo(PlanRuntimeTerminalDiagnosticsKind.SuppressStale));
    }

    private static PlanRuntimeEffect MakeEffect() => new(
        PlanRuntimeEffectKind.PublishTerminalDiagnostics,
        "operation-1",
        "send-1");

    private static Plan MakePlan(
        string failureKind,
        string disposition = PlanRuntimeFailureDisposition.Terminal,
        string sendId = "send-1")
    {
        var now = DateTimeOffset.UtcNow;
        var task = new PlanTask(
            "PLAN-001-001",
            "Ship it",
            "Work",
            [],
            "high",
            PlanTaskStatus.Executing);
        var plan = new Plan(
            "PLAN-001",
            "revision-1",
            PlanSource.DecomposeDecision,
            PlanLifecycleStatus.Interrupted,
            "Plan",
            "feature/plan",
            "Summary",
            [task],
            [],
            new PlanProgress(0, 1, task.TaskId),
            new PlanTimestamps(now, InterruptedAt: now));
        return plan with
        {
            RuntimeState = PlanRuntimeState.FromLegacy(plan) with
            {
                CurrentOperation = new PlanRuntimeOperation(
                    "operation-1",
                    PlanRuntimeOperationKind.Resume,
                    PlanRuntimeOperationStatus.Failed,
                    now,
                    task.TaskId,
                    now),
                CurrentFailure = new PlanRuntimeFailure(
                    "operation-1",
                    sendId,
                    disposition,
                    "Failure",
                    now,
                    failureKind),
            },
        };
    }
}
