namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanExecutionHostAdapterTests
{
    [Test]
    public async Task HandlerMap_RoutesEveryDurableEffectKindToItsHostPort()
    {
        var observed = new List<string>();
        var adapter = new PlanExecutionHostAdapter(CreatePorts(
            direct: (plan, effect) =>
            {
                observed.Add(effect.Kind);
                return Applied(plan);
            }));
        var plan = MakePlan();
        var directKinds = new[]
        {
            PlanRuntimeEffectKind.RunWorkspacePreflight,
            PlanRuntimeEffectKind.RestoreApprovalSurface,
            PlanRuntimeEffectKind.PresentWorkspaceBlock,
            PlanRuntimeEffectKind.RetryProviderSend,
            PlanRuntimeEffectKind.RecoverCompletedAutomatedReview,
            PlanRuntimeEffectKind.StopExecution,
            PlanRuntimeEffectKind.RetractQueuedPlanTurns,
            PlanRuntimeEffectKind.PrepareAutomatedReviewCandidate,
            PlanRuntimeEffectKind.BeginAutomatedReview,
            PlanRuntimeEffectKind.PrepareAcceptedReviewCandidate,
            PlanRuntimeEffectKind.CommitAcceptedReview,
            PlanRuntimeEffectKind.RetractRecoveredVerificationRelay,
            PlanRuntimeEffectKind.BeginRecoveredVerificationRework,
        };

        foreach (var kind in directKinds)
        {
            var effect = new PlanRuntimeEffect(kind, $"operation-{observed.Count}");
            var handler = adapter.Handlers.Single(candidate => candidate.CanHandle(effect));
            await handler.HandleAsync(
                new PlanRuntimeDecision(plan, [effect], Applied: true),
                effect,
                CancellationToken.None);
        }

        Assert.Multiple(() =>
        {
            Assert.That(adapter.Handlers, Has.Count.EqualTo(17));
            Assert.That(observed, Is.EqualTo(directKinds));
        });
    }

    [Test]
    public async Task ContinueAfterAcceptedStep_DurableHumanContextRoutesWithoutLiveCallbackState()
    {
        string? observedTaskId = null;
        string? observedStepLabel = null;
        string? observedRangeLabel = null;
        bool? observedAmendment = null;
        bool? observedHumanReview = null;
        var adapter = new PlanExecutionHostAdapter(CreatePorts(
            humanContinuation: (plan, _, taskId, stepLabel, rangeLabel, amendment, humanReview) =>
            {
                observedTaskId = taskId;
                observedStepLabel = stepLabel;
                observedRangeLabel = rangeLabel;
                observedAmendment = amendment;
                observedHumanReview = humanReview;
                return Applied(plan);
            }));
        var plan = MakePlan();
        var effect = new PlanRuntimeEffect(
            PlanRuntimeEffectKind.ContinueAfterAcceptedStep,
            "operation-1",
            Context: new PlanRuntimeEffectContext(
                TaskId: "PLAN-001-001",
                ContinuationKind: PlanRuntimeContinuationKind.HumanAcceptance,
                StepLabel: "Step 1 · Ship it",
                RangeLabel: "abc1234",
                ApprovedAmendment: true,
                ApprovedHumanReview: true));

        await adapter.Handlers.Single(handler => handler.CanHandle(effect)).HandleAsync(
            new PlanRuntimeDecision(plan, [effect], Applied: true),
            effect,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(observedTaskId, Is.EqualTo("PLAN-001-001"));
            Assert.That(observedStepLabel, Is.EqualTo("Step 1 · Ship it"));
            Assert.That(observedRangeLabel, Is.EqualTo("abc1234"));
            Assert.That(observedAmendment, Is.True);
            Assert.That(observedHumanReview, Is.True);
        });
    }

    [Test]
    public async Task BeginExecution_TaskScopedRecoveryDoesNotRestartPlanLoop()
    {
        var beginCalls = 0;
        var adapter = new PlanExecutionHostAdapter(CreatePorts(
            begin: (plan, _) =>
            {
                beginCalls++;
                return Applied(plan);
            }));
        var plan = MakePlan() with
        {
            RuntimeState = PlanRuntimeState.FromLegacy(MakePlan()) with
            {
                CurrentOperation = new PlanRuntimeOperation(
                    "operation-1",
                    PlanRuntimeOperationKind.RecoverAutomatedReviewResult,
                    PlanRuntimeOperationStatus.Active,
                    DateTimeOffset.UtcNow,
                    "PLAN-001-001"),
            },
        };
        var effect = new PlanRuntimeEffect(PlanRuntimeEffectKind.BeginExecution, "operation-1");

        var result = await adapter.Handlers.Single(handler => handler.CanHandle(effect)).HandleAsync(
            new PlanRuntimeDecision(plan, [effect], Applied: true),
            effect,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Applied, Is.True);
            Assert.That(beginCalls, Is.Zero);
        });
    }

    [Test]
    public async Task PresentWorkspaceBlock_EntersRecoveryHoldBeforeRenderingCard()
    {
        var order = new List<string>();
        var adapter = new PlanExecutionHostAdapter(CreatePorts(
            workspaceBlockHold: (_, _) =>
            {
                order.Add("hold");
                return Task.CompletedTask;
            },
            presentWorkspaceBlock: (plan, _) =>
            {
                order.Add("present");
                return Applied(plan);
            }));
        var plan = MakePlan();
        var effect = new PlanRuntimeEffect(PlanRuntimeEffectKind.PresentWorkspaceBlock, "operation-1");

        await adapter.Handlers.Single(handler => handler.CanHandle(effect)).HandleAsync(
            new PlanRuntimeDecision(plan, [effect], Applied: true),
            effect,
            CancellationToken.None);

        Assert.That(order, Is.EqualTo(new[] { "hold", "present" }));
    }

    private static PlanExecutionHostPorts CreatePorts(
        Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>>? direct = null,
        Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>>? begin = null,
        Func<Plan, PlanRuntimeEffect, Task>? workspaceBlockHold = null,
        Func<Plan, PlanRuntimeEffect, Task<PlanRuntimeDecision>>? presentWorkspaceBlock = null,
        Func<Plan, PlanRuntimeEffect, string, string, string, bool, bool,
            Task<PlanRuntimeDecision>>? humanContinuation = null)
    {
        var directPort = direct ?? ((plan, _) => Applied(plan));
        begin ??= directPort;
        workspaceBlockHold ??= (_, _) => Task.CompletedTask;
        presentWorkspaceBlock ??= directPort;
        humanContinuation ??= (plan, _, _, _, _, _, _) => Applied(plan);
        return new PlanExecutionHostPorts(
            directPort,
            begin,
            directPort,
            workspaceBlockHold,
            presentWorkspaceBlock,
            directPort,
            directPort,
            directPort,
            directPort,
            directPort,
            directPort,
            directPort,
            directPort,
            directPort,
            directPort,
            (plan, _, _, _) => Applied(plan),
            directPort,
            directPort,
            humanContinuation,
            (plan, _, _) => Applied(plan),
            () => null);
    }

    private static Task<PlanRuntimeDecision> Applied(Plan plan) =>
        Task.FromResult(new PlanRuntimeDecision(plan, [], Applied: true));

    private static Plan MakePlan() => new(
        "PLAN-001",
        "revision-1",
        PlanSource.DecomposeDecision,
        PlanLifecycleStatus.Interrupted,
        "Plan",
        "feature/plan",
        "Summary",
        [new PlanTask("PLAN-001-001", "Ship it", "Work", [], "high", PlanTaskStatus.Pending)],
        [],
        new PlanProgress(0, 1),
        new PlanTimestamps(DateTimeOffset.UtcNow));
}
