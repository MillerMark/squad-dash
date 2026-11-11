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

    [Test]
    public void CanReuse_RequiresCurrentHealthyCommandOrAnInFlightClaim()
    {
        var current = new QueuedPlanRuntimeCommand(
            "plan-42", "revision-3", "operation-9", QueuedPlanRuntimeCommand.Resume, "Plan");
        var item = new PromptQueueItem { Text = current.Encode() };

        Assert.Multiple(() =>
        {
            Assert.That(QueuedPlanRuntimeCommand.CanReuse(item, "plan-42", "revision-3"), Is.True);
            Assert.That(QueuedPlanRuntimeCommand.CanReuse(item, "plan-42", "revision-4"), Is.False);
        });

        item.DispatchError = "Dispatch failed.";
        Assert.That(QueuedPlanRuntimeCommand.CanReuse(item, "plan-42", "revision-3"), Is.False);

        item.IsClaimed = true;
        Assert.Multiple(() =>
        {
            Assert.That(QueuedPlanRuntimeCommand.CanReuse(item, "plan-42", "revision-4"), Is.True);
            Assert.That(QueuedPlanRuntimeCommand.CanReuse(item, "another-plan", "revision-4"), Is.False);
        });
    }

    [Test]
    public void ReconcileRestored_ReplacesFailedStaleCommandForRunnableAmendment()
    {
        var plan = MakeApprovalAmendmentPlan("revision-2");
        var queue = new PromptQueue();
        var stale = QueuedPlanRuntimeCommand.CreateQueueItem(
            plan with { Revision = "revision-1" }, "operation-old", 1, 1, "workstream-1");
        stale.DispatchError = "Dispatch failed. Retry this prompt or retarget it.";
        queue.EnqueueItem(stale);
        var sequence = 1;
        var queueNumber = 1;

        var result = QueuedPlanRuntimeCommand.ReconcileRestored(
            queue, [plan], () => ++sequence, () => ++queueNumber, "workstream-1");

        Assert.Multiple(() =>
        {
            Assert.That(result.ReplacedPlanIds, Is.EqualTo(new[] { plan.PlanId }));
            Assert.That(result.RecoveredPlanIds, Is.Empty);
            Assert.That(result.RemovedCount, Is.EqualTo(1));
            Assert.That(result.HasEnqueuedCommands, Is.True);
            Assert.That(queue.Items, Has.Count.EqualTo(1));
            Assert.That(queue.Items[0].DispatchError, Is.Null);
            Assert.That(queue.Items[0].Id, Is.Not.EqualTo(stale.Id));
            Assert.That(QueuedPlanRuntimeCommand.TryDecode(queue.Items[0].Text, out var command), Is.True);
            Assert.That(command!.Revision, Is.EqualTo(plan.Revision));
        });
    }

    [Test]
    public void ReconcileRestored_RecreatesMissingCommandForPersistedAmendment()
    {
        var plan = MakeApprovalAmendmentPlan("revision-2");
        var queue = new PromptQueue();

        var result = QueuedPlanRuntimeCommand.ReconcileRestored(
            queue, [plan], () => 1, () => 1, "workstream-1");

        Assert.Multiple(() =>
        {
            Assert.That(result.ReplacedPlanIds, Is.Empty);
            Assert.That(result.RecoveredPlanIds, Is.EqualTo(new[] { plan.PlanId }));
            Assert.That(result.RemovedCount, Is.Zero);
            Assert.That(queue.Items, Has.Count.EqualTo(1));
            Assert.That(queue.Items[0].SourceTag,
                Is.EqualTo(QueuedPlanRuntimeCommand.SourceTag));
        });
    }

    private static Plan MakeApprovalAmendmentPlan(string revision)
    {
        var completed = new PlanTask(
            "PLAN-001-001", "Completed", "Done", [], "high", PlanTaskStatus.Complete);
        var amendment = new PlanTask(
            "PLAN-001-AMD-001", "Correction", "Apply requested correction",
            [completed.TaskId], "high", PlanTaskStatus.Pending,
            AmendmentGateId: "PLAN-001-GATE-001");
        return new Plan(
            "PLAN-001", revision, PlanSource.TasksJson, PlanLifecycleStatus.AwaitingApproval,
            "Plan", "feature/plan", "Summary", [completed, amendment],
            [
                new PlanApprovalGate(
                    "PLAN-001-GATE-001", "Review", [completed.TaskId], [],
                    PlanGateStatus.AwaitingApproval),
            ],
            new PlanProgress(1, 2),
            new PlanTimestamps(DateTimeOffset.UtcNow));
    }
}
