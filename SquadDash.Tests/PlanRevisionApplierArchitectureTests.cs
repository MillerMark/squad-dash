using System.Text.Json;
using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRevisionApplierArchitectureTests
{
    [Test]
    public void Apply_PreparedProposalEnforcesApprovalOriginInsidePlanningLayer()
    {
        var plan = MakeAwaitingDecisionPlan();
        var gate = plan.ApprovalGates.Single();
        var token = new ApprovalClickToken(plan.PlanId, plan.Revision, 4, [gate.GateId]);
        var origin = PlanRevisionApprovalOriginPolicy.CreateBatch(
            plan,
            token,
            PlanHumanReviewChecklist.Build(plan, [gate]).Where(item => !item.IsChecked).ToArray());
        using var patch = JsonDocument.Parse("""{"summary":"Change only unrelated plan text"}""");
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Unrelated edit",
            null,
            Operations:
            [
                new PlanRevisionOperation("updatePlan", Patch: patch.RootElement.Clone()),
            ]);

        Assert.That(
            PlanRevisionDeltaApplier.TryPrepare(plan, payload, out var prepared, out var prepareError),
            Is.True,
            prepareError);

        var result = PlanRevisionApplier.Apply(
            plan,
            prepared!,
            DateTimeOffset.UtcNow,
            origin);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Invalid));
            Assert.That(result.UpdatedPlan, Is.Null);
            Assert.That(result.Error, Does.Contain("does not reconcile"));
            Assert.That(result.Error, Does.Contain(gate.GateId));
        });
    }

    [Test]
    public void Apply_RemovingCurrentApprovalBoundaryReleasesLifecycleForDownstreamWork()
    {
        var plan = MakeAwaitingDecisionPlan();
        var gate = plan.ApprovalGates.Single();
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "The correction incorporates the decision",
            null,
            Operations:
            [
                new PlanRevisionOperation("removeApprovalGate", gate.GateId),
            ]);

        Assert.That(
            PlanRevisionDeltaApplier.TryPrepare(plan, payload, out var prepared, out var prepareError),
            Is.True,
            prepareError);

        var result = PlanRevisionApplier.Apply(plan, prepared!, DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
            Assert.That(result.UpdatedPlan, Is.Not.Null);
            Assert.That(result.UpdatedPlan!.ApprovalGates, Is.Empty);
            Assert.That(result.UpdatedPlan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(result.UpdatedPlan.InterruptionData, Is.Null);
            Assert.That(result.UpdatedPlan.Progress.ExecutingTaskId, Is.Null);
            Assert.That(result.UpdatedPlan.Tasks.Single(task => task.TaskId == "ARCH-20261120-002").Status,
                Is.EqualTo(PlanTaskStatus.Pending));
            Assert.That(PendingDecomposePlanAdapter.RevisionIsValid(result.UpdatedPlan), Is.True);
        });
    }

    [Test]
    public void Apply_UnrelatedRevisionDoesNotRejectUntouchedLockedLegacyEnhancedTask()
    {
        var plan = MakeAwaitingDecisionPlan(legacyEnhancedWithoutBoundary: true);
        var gate = plan.ApprovalGates.Single();
        var currentGroup = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        var proposal = currentGroup with
        {
            ApprovalGates = [],
        };

        var result = PlanRevisionApplier.Apply(
            plan,
            proposal,
            plan.Revision,
            DateTimeOffset.UtcNow,
            removedApprovalGateIds: new HashSet<string>(StringComparer.Ordinal) { gate.GateId });

        Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
    }

    [Test]
    public void Apply_ChangedEnhancedTaskMustSupplyTheNewFiniteContract()
    {
        var plan = MakeAwaitingDecisionPlan();
        var currentGroup = PendingDecomposePlanAdapter.FromPlan(plan).Group;
        var pendingTask = currentGroup.Tasks.Single(task => task.Id == "ARCH-20261120-002");
        var proposal = currentGroup with
        {
            Tasks = currentGroup.Tasks.Select(task => task.Id == pendingTask.Id
                ? task with
                {
                    Title = "Changed downstream task",
                    VerificationLevel = PlanTaskVerificationLevel.Enhanced,
                    ProofRequirements = null,
                    ContractExamples = null,
                }
                : task).ToArray(),
        };

        var result = PlanRevisionApplier.Apply(
            plan,
            proposal,
            plan.Revision,
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Invalid));
            Assert.That(result.Error, Does.Contain("finite proof requirement"));
            Assert.That(result.Error, Does.Contain("contract example"));
        });
    }

    [Test]
    public async Task Apply_RewordingReadyApprovalBoundaryPersistsRestartRestorableGate()
    {
        var plan = MakeAwaitingDecisionPlan();
        var gate = plan.ApprovalGates.Single();
        using var patch = JsonDocument.Parse(
            """{"message":"Review the corrected two-servo grouping.","question":"Should each eye use two servos?"}""");
        var payload = new PlanRevisionProposalPayload(
            plan.PlanId,
            plan.Revision,
            "Correct the active approval question",
            null,
            Operations:
            [
                new PlanRevisionOperation(
                    "updateApprovalGate",
                    gate.GateId,
                    patch.RootElement.Clone()),
            ]);

        Assert.That(
            PlanRevisionDeltaApplier.TryPrepare(plan, payload, out var prepared, out var prepareError),
            Is.True,
            prepareError);

        var result = PlanRevisionApplier.Apply(plan, prepared!, DateTimeOffset.UtcNow);
        var revised = result.UpdatedPlan!;

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied), result.Error);
            Assert.That(revised.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.AwaitingApproval));
            Assert.That(revised.ApprovalGates.Single().Status,
                Is.EqualTo(PlanGateStatus.AwaitingApproval));
            Assert.That(revised.ApprovalGates.Single().RequestedAt, Is.Not.Null);
        });

        var tempDir = Path.Combine(Path.GetTempPath(), $"revision-approval-restart-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var requests = new DurableApprovalRequestManager(new InboxStore(tempDir));
        var actions = new ApprovalActionCoordinator();
        try
        {
            var runtime = new PlanApprovalRuntime(
                requests,
                actions,
                static (current, currentGate, cancellationToken) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.FromResult(new ApprovalReviewSnapshot(
                        current.PlanId,
                        current.Title,
                        current.Progress.CompletedCount,
                        current.Progress.TotalCount,
                        current.LifecycleStatus,
                        currentGate.GateId,
                        currentGate.Message,
                        currentGate.AfterTaskIds,
                        currentGate.BeforeTaskIds,
                        [],
                        [],
                        [],
                        [],
                        DateTimeOffset.UtcNow));
                });

            await runtime.RestoreAsync([revised]);

            var restoredToken = actions.GetCurrentToken(revised.PlanId);
            Assert.Multiple(() =>
            {
                Assert.That(restoredToken, Is.Not.Null);
                Assert.That(restoredToken!.PlanRevision, Is.EqualTo(revised.Revision));
                Assert.That(restoredToken.GateIds, Does.Contain(gate.GateId));
                Assert.That(requests.GetState(revised.PlanId), Is.Not.Null);
            });
        }
        finally
        {
            requests.ClearLocks();
            actions.ClearAll();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static Plan MakeAwaitingDecisionPlan(bool legacyEnhancedWithoutBoundary = false)
    {
        var group = new DecomposedTaskGroup(
            "ARCH-20261120",
            "Revision architecture",
            "feature/revision-architecture",
            "Exercise revision state ownership",
            [
                new DecomposedSubTask(
                    "ARCH-20261120-001",
                    "Complete foundation",
                    [],
                    "high",
                    "Foundation",
                    VerificationLevel: legacyEnhancedWithoutBoundary
                        ? PlanTaskVerificationLevel.Enhanced
                        : null),
                new DecomposedSubTask("ARCH-20261120-002", "Continue downstream", ["ARCH-20261120-001"], "high", "Downstream"),
            ],
            ApprovalGates:
            [
                new DecomposedGate(
                    "ARCH-20261120-GATE-001",
                    "Resolve the channel grouping decision.",
                    ["ARCH-20261120-001"],
                    ["ARCH-20261120-002"],
                    Question: "Should each eye use four servos?"),
            ]);
        var revision = PendingDecomposePlanStore.ComputeRevision(group);
        var timestamp = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
        var created = PendingDecomposePlanAdapter.ToPlan(
            new PendingDecomposePlan(revision, group),
            timestamp);
        var gate = created.ApprovalGates.Single() with
        {
            Status = PlanGateStatus.AwaitingApproval,
            RequestedAt = timestamp.AddMinutes(1),
            PlanRevision = revision,
            HumanReviewSelections =
            [
                new PlanHumanReviewSelection(
                    "legacy#1",
                    false,
                    PlanHumanReviewChecklist.UncommittedCandidate,
                    timestamp.AddMinutes(2),
                    Answer: PlanHumanReviewAnswer.No,
                    Note: "Use two servos."),
            ],
        };
        return created with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            ApprovalGates = [gate],
            Tasks =
            [
                created.Tasks[0] with
                {
                    Status = PlanTaskStatus.Complete,
                    Commit = "abc123",
                    CompletedAt = timestamp,
                },
                created.Tasks[1],
            ],
            Progress = created.Progress with
            {
                CompletedCount = 1,
                ExecutingTaskId = null,
            },
            InterruptionData = new PlanInterruptionData(
                "Waiting for the approval decision.",
                PlanRecoveryState.PendingRecovery,
                1,
                InterruptedTaskId: "ARCH-20261120-001"),
        };
    }
}
