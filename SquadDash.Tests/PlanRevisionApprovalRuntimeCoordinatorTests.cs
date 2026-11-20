using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanRevisionApprovalRuntimeCoordinatorTests
{
    private string _tempDir = null!;
    private InboxStore _inbox = null!;
    private DurableApprovalRequestManager _requests = null!;
    private ApprovalActionCoordinator _actions = null!;
    private PlanApprovalRuntime _runtime = null!;
    private PlanRevisionApprovalRuntimeCoordinator _coordinator = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"revision-approval-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _inbox = new InboxStore(_tempDir);
        _requests = new DurableApprovalRequestManager(_inbox);
        _actions = new ApprovalActionCoordinator();
        _runtime = new PlanApprovalRuntime(_requests, _actions, BuildSnapshotAsync);
        _coordinator = new PlanRevisionApprovalRuntimeCoordinator(_runtime);
    }

    [TearDown]
    public void TearDown()
    {
        _requests.ClearLocks();
        _actions.ClearAll();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Test]
    public async Task Reconcile_NormalizedRevisionWithoutGate_InvalidatesOldApproval()
    {
        var opened = await _runtime.AdvanceAsync(MakePlan());
        var revised = opened.UpdatedPlan with
        {
            Revision = "rev-without-gate",
            ApprovalGates = [],
            LifecycleStatus = PlanLifecycleStatus.Executing,
        };

        var result = await _coordinator.ReconcileAuthoritativeRevisionAsync(revised);

        var state = _requests.GetState(revised.PlanId);
        Assert.Multiple(() =>
        {
            Assert.That(opened.UpdatedPlan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.AwaitingApproval));
            Assert.That(result.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(result.ActiveGateId, Is.Null);
            Assert.That(_actions.GetCurrentToken(revised.PlanId), Is.Null);
            Assert.That(state?.ActiveGateIds ?? [], Is.Empty);
        });
    }

    [Test]
    public async Task Reconcile_ReadyRewordedGate_LeavesBoundaryForFreshActivation()
    {
        var opened = await _runtime.AdvanceAsync(MakePlan());
        var originalGate = opened.UpdatedPlan.ApprovalGates.Single();
        var revised = opened.UpdatedPlan with
        {
            Revision = "rev-reworded-gate",
            ApprovalGates =
            [
                originalGate with
                {
                    Status = PlanGateStatus.Pending,
                    Question = "Does the corrected contract now match?",
                    RequestedAt = null,
                    NotifiedAt = null,
                },
            ],
        };
        var result = await _coordinator.ReconcileAuthoritativeRevisionAsync(revised);

        Assert.Multiple(() =>
        {
            Assert.That(result.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.AwaitingApproval));
            Assert.That(result.ActiveGateId, Is.Null);
        });
    }

    [Test]
    public async Task SuppressPendingRevision_InvalidatesToken_AndKeepRestoresAuthoritativeGate()
    {
        var opened = await _runtime.AdvanceAsync(MakePlan());
        var oldToken = opened.ClickToken!;

        var suppression = await _coordinator.SuppressForPendingRevisionAsync(opened.UpdatedPlan.PlanId);

        Assert.Multiple(() =>
        {
            Assert.That(suppression.SuppressionRemainsCurrent, Is.True);
            Assert.That(_actions.GetCurrentToken(opened.UpdatedPlan.PlanId), Is.Null);
        });
        Assert.That(
            (await _runtime.ApproveAsync(oldToken, opened.UpdatedPlan, null, _ => true)).Result,
            Is.EqualTo(ApprovalClickResult.StaleRejected));

        var restored = await _coordinator.ReconcileAuthoritativeRevisionAsync(opened.UpdatedPlan);

        Assert.Multiple(() =>
        {
            Assert.That(restored.ActiveGateId, Is.EqualTo("GATE-1"));
            Assert.That(_actions.GetCurrentToken(opened.UpdatedPlan.PlanId), Is.Not.Null);
        });
    }

    [Test]
    public async Task SuppressWhileReconcileIsBlocked_WinsAfterLateRestoreCompletes()
    {
        var opened = await _runtime.AdvanceAsync(MakePlan());
        var snapshotEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var raceRuntime = new PlanApprovalRuntime(
            _requests,
            _actions,
            async (plan, gate, _) =>
            {
                snapshotEntered.TrySetResult(true);
                // Model a non-cooperative adapter that finishes after its generation is cancelled.
                await releaseSnapshot.Task;
                return await BuildSnapshotAsync(plan, gate, CancellationToken.None);
            });
        var coordinator = new PlanRevisionApprovalRuntimeCoordinator(raceRuntime);
        var revised = opened.UpdatedPlan with { Revision = "rev-racing-restore" };

        var reconcileTask = coordinator.ReconcileAuthoritativeRevisionAsync(revised);
        await snapshotEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var suppressTask = coordinator.SuppressForPendingRevisionAsync(revised.PlanId);
        Assert.That(
            _actions.GetCurrentToken(revised.PlanId),
            Is.Null,
            "suppression must invalidate the live token before waiting for persistence");

        releaseSnapshot.TrySetResult(true);
        var reconcile = await reconcileTask;
        var suppression = await suppressTask;

        var message = _inbox.GetById(DurableApprovalRequestManager.BuildMessageId(revised.PlanId));
        Assert.Multiple(() =>
        {
            Assert.That(reconcile.ReconciliationRemainsCurrent, Is.False);
            Assert.That(suppression.SuppressionRemainsCurrent, Is.True);
            Assert.That(_actions.GetCurrentToken(revised.PlanId), Is.Null);
            Assert.That(message?.Actions ?? [], Is.Empty);
        });
    }

    [Test]
    public async Task RestoreWorkspace_SuppressesPendingRevisionBeforeRestoringOtherPlans()
    {
        var opened = await _runtime.AdvanceAsync(MakePlan());
        Assert.That(_actions.GetCurrentToken(opened.UpdatedPlan.PlanId), Is.Not.Null);

        await _coordinator.RestoreWorkspaceAsync(
            [opened.UpdatedPlan],
            new HashSet<string>(StringComparer.Ordinal) { opened.UpdatedPlan.PlanId });

        var message = _inbox.GetById(
            DurableApprovalRequestManager.BuildMessageId(opened.UpdatedPlan.PlanId));
        Assert.Multiple(() =>
        {
            Assert.That(_actions.GetCurrentToken(opened.UpdatedPlan.PlanId), Is.Null);
            Assert.That(message?.Actions ?? [], Is.Empty);
        });
    }

    [Test]
    public async Task RapidGuidanceRefreshes_PublishOnlyNewestPlanAndToken()
    {
        var opened = await _runtime.AdvanceAsync(MakePlan());
        var oldToken = opened.ClickToken!;
        var first = opened.UpdatedPlan with
        {
            Revision = "guidance-1",
            ApprovalGates =
            [
                opened.UpdatedPlan.ApprovalGates.Single() with
                {
                    Question = "First edited question?",
                    PlanRevision = "guidance-1",
                },
            ],
        };
        var second = first with
        {
            Revision = "guidance-2",
            ApprovalGates =
            [
                first.ApprovalGates.Single() with
                {
                    Question = "Newest edited question?",
                    PlanRevision = "guidance-2",
                },
            ],
        };

        var firstRefresh = _coordinator.RefreshAuthoritativeGuidanceAsync(first);
        var secondRefresh = _coordinator.RefreshAuthoritativeGuidanceAsync(second);
        await Task.WhenAll(firstRefresh, secondRefresh);

        var token = _actions.GetCurrentToken(second.PlanId);
        var state = _requests.GetState(second.PlanId);
        var message = _inbox.GetById(DurableApprovalRequestManager.BuildMessageId(second.PlanId));
        Assert.Multiple(() =>
        {
            Assert.That(secondRefresh.Result.ReconciliationRemainsCurrent, Is.True);
            Assert.That(token?.PlanRevision, Is.EqualTo("guidance-2"));
            Assert.That(token?.RequestVersion, Is.EqualTo(state?.Version));
            Assert.That(message?.Body, Does.Contain("Newest edited question?"));
            Assert.That(message?.Body, Does.Not.Contain("First edited question?"));
        });
        Assert.That(
            (await _runtime.ApproveAsync(oldToken, second, null, _ => true)).Result,
            Is.EqualTo(ApprovalClickResult.StaleRejected));
    }

    [Test]
    public async Task SuppressionRequestedAfterGuidanceRefresh_WinsFinalRuntimeState()
    {
        var opened = await _runtime.AdvanceAsync(MakePlan());
        var edited = opened.UpdatedPlan with
        {
            Revision = "guidance-before-suppression",
            ApprovalGates =
            [
                opened.UpdatedPlan.ApprovalGates.Single() with
                {
                    Question = "Edited before suppression?",
                    PlanRevision = "guidance-before-suppression",
                },
            ],
        };

        var refresh = _coordinator.RefreshAuthoritativeGuidanceAsync(edited);
        var suppression = _coordinator.SuppressForPendingRevisionAsync(edited.PlanId);
        await Task.WhenAll(refresh, suppression);

        var message = _inbox.GetById(DurableApprovalRequestManager.BuildMessageId(edited.PlanId));
        Assert.Multiple(() =>
        {
            Assert.That(suppression.Result.SuppressionRemainsCurrent, Is.True);
            Assert.That(_actions.GetCurrentToken(edited.PlanId), Is.Null);
            Assert.That(message?.Actions ?? [], Is.Empty);
        });
    }

    private static Plan MakePlan()
    {
        var tasks = new[]
        {
            new PlanTask("A", "Task A", "Complete A", [], "high", PlanTaskStatus.Complete),
            new PlanTask("B", "Task B", "Continue after approval", ["A"], "high", PlanTaskStatus.Pending),
        };
        return new Plan(
            "REVISION-APPROVAL-PLAN",
            "rev-1",
            PlanSource.DecomposeDecision,
            PlanLifecycleStatus.Executing,
            "Revision approval plan",
            "feature/revision-approval",
            "Exercise plan revision approval reconciliation.",
            tasks,
            [new PlanApprovalGate("GATE-1", "Review A", ["A"], ["B"], PlanGateStatus.Pending)],
            new PlanProgress(1, 2),
            new PlanTimestamps(DateTimeOffset.UtcNow));
    }

    private static Task<ApprovalReviewSnapshot> BuildSnapshotAsync(
        Plan plan,
        PlanApprovalGate gate,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ApprovalReviewSnapshot(
            plan.PlanId,
            plan.Title,
            plan.Progress.CompletedCount,
            plan.Progress.TotalCount,
            plan.LifecycleStatus,
            gate.GateId,
            gate.Message,
            gate.AfterTaskIds,
            gate.BeforeTaskIds,
            [], [], [], [],
            DateTimeOffset.UtcNow));
    }
}
