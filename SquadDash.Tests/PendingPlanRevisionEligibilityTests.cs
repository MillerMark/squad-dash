using System.Text.Json;
using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PendingPlanRevisionEligibilityTests
{
    private static readonly DateTimeOffset CreatedAt =
        new(2026, 8, 6, 12, 0, 0, TimeSpan.Zero);

    [TestCase("valid", true)]
    [TestCase("stale-base", false)]
    [TestCase("invalid-prepare", false)]
    [TestCase("invalid-preview", false)]
    [TestCase("invalid-origin", false)]
    [TestCase("no-changes", false)]
    [TestCase("no-current-plan", false)]
    [TestCase("wrong-plan", false)]
    public void Eligibility_AndSuppressionAgree_WithoutChangingSavedProposal(string scenario, bool expected)
    {
        using var workspace = new TestWorkspace();
        var (current, pending) = CreateCandidate(scenario);
        var store = new PendingPlanRevisionProposalStore(workspace.RootPath);
        store.Replace(pending);
        var path = Directory.GetFiles(workspace.RootPath, "*.json", SearchOption.AllDirectories).Single();
        // Preserve noncanonical whitespace too: evaluating eligibility must not rewrite the file.
        File.AppendAllText(path, "\r\n  ");
        var beforeBytes = File.ReadAllBytes(path);
        var beforePlan = JsonSerializer.Serialize(current);
        var beforePending = JsonSerializer.Serialize(pending);
        var loaded = store.Load(pending.Payload.PlanId)!;

        var eligible = PendingPlanRevisionEligibility.TryGetPreview(current, loaded, out var preview);
        var suppressed = PlanRevisionWorkflowCoordinator.ResolveSuppressedApprovalPlanIds(
            store.LoadAll(),
            current is null ? [] : [current],
            persistedWorkflows: null);

        Assert.Multiple(() =>
        {
            Assert.That(eligible, Is.EqualTo(expected));
            Assert.That(PendingPlanRevisionEligibility.IsEligible(current, loaded), Is.EqualTo(expected));
            Assert.That(suppressed.Contains(pending.Payload.PlanId), Is.EqualTo(expected));
            Assert.That(preview is not null, Is.EqualTo(expected));
            Assert.That(File.Exists(path), Is.True, "Ineligible proposals remain user-owned artifacts.");
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(beforeBytes));
            Assert.That(JsonSerializer.Serialize(current), Is.EqualTo(beforePlan));
            Assert.That(JsonSerializer.Serialize(loaded), Is.EqualTo(beforePending));
        });
        if (expected)
        {
            Assert.Multiple(() =>
            {
                Assert.That(preview!.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Applied));
                Assert.That(preview.UpdatedPlan!.Summary, Is.EqualTo("Revised summary"));
                Assert.That(preview.UpdatedPlan.RevisedAt, Is.EqualTo(CreatedAt));
                Assert.That(preview.EffectiveGroup, Is.Not.Null);
            });
        }
    }

    [Test]
    public void InvalidPreview_PreparesSuccessfully_ButApplyRejectsIt()
    {
        var (current, pending) = CreateCandidate("invalid-preview");

        Assert.That(PlanRevisionDeltaApplier.TryPrepare(current!, pending, out var prepared, out _), Is.True);
        var preview = PlanRevisionApplier.Apply(current!, prepared!, pending.CreatedAt, pending.ApprovalOrigin);

        Assert.That(preview.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.Invalid), preview.Error);
        Assert.That(PendingPlanRevisionEligibility.TryGetPreview(current, pending, out var result), Is.False);
        Assert.That(result, Is.Null);
    }

    [Test]
    public void NoChanges_IsNotAnActionableRevisionDecision()
    {
        var (current, pending) = CreateCandidate("no-changes");
        Assert.That(PlanRevisionDeltaApplier.TryPrepare(current!, pending, out var prepared, out _), Is.True);

        var preview = PlanRevisionApplier.Apply(current!, prepared!, pending.CreatedAt);

        Assert.That(preview.Outcome, Is.EqualTo(PlanRevisionApplyOutcome.NoChanges));
        Assert.That(PendingPlanRevisionEligibility.IsEligible(current, pending), Is.False);
    }

    [Test]
    public void MissingProposal_IsNotEligible()
    {
        Assert.That(PendingPlanRevisionEligibility.TryGetPreview(CreatePlan(), null, out var preview), Is.False);
        Assert.That(preview, Is.Null);
    }

    [Test]
    [Property("requirementId", "workspace-open-preservation")]
    public async Task ProductionRestore_IneligibleProposalsDoNotHideExistingCheckpoint_OrRepairMissingRequests(
        [Values("stale-base", "invalid-prepare", "invalid-preview", "valid")] string scenario,
        [Values("existing", "missing", "inconsistent")] string requestState)
    {
        using var workspace = new TestWorkspace();
        var squad = workspace.GetPath(".squad");
        var (current, pending) = CreateCandidate(scenario);
        new PlanStore(squad).Save(current!);
        new PendingPlanRevisionProposalStore(squad).Replace(pending);
        var requests = new DurableApprovalRequestManager(new InboxStore(squad));
        if (requestState != "missing")
        {
            var gate = current!.ApprovalGates.Single();
            if (requestState == "inconsistent")
                gate = gate with { GateId = "OTHER-GATE" };
            await requests.AppendCheckpointAsync(current, gate,
                new ApprovalReviewSnapshot(current.PlanId, current.Title, 1, 2, current.LifecycleStatus,
                    gate.GateId, gate.Message, gate.AfterTaskIds, gate.BeforeTaskIds, [], [], [], [], CreatedAt));
        }
        var roots = new Dictionary<string, string> { ["project"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        for (var reopen = 0; reopen < 2; reopen++)
        {
            var actions = new ApprovalActionCoordinator();
            var runtime = new PlanApprovalRuntime(requests, actions, (_, _, _) =>
                throw new AssertionException("Read-only opening must not rebuild request evidence."));
            await SquadWorkspaceOpeningService.RestoreHostStateAsync(squad, runtime);

            var token = actions.GetCurrentToken(current!.PlanId);
            Assert.That(token is not null, Is.EqualTo(scenario != "valid" && requestState == "existing"));
            if (token is not null)
            {
                Assert.That(token.PlanRevision, Is.EqualTo(current.Revision));
                Assert.That(token.GateIds, Is.EquivalentTo(current.ApprovalGates.Select(gate => gate.GateId)));
            }
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
            Assert.That(new PendingPlanRevisionProposalStore(squad).Load(current.PlanId), Is.Not.Null);
        }
    }

    [Test]
    public void Suppression_PreservesWorkflowAndRejectedRecoveryClaims_WhenProposalIsStale()
    {
        var (current, pending) = CreateCandidate("stale-base");
        var workflow = new PlanRevisionWorkflowCoordinator().CreateInitial(
            "queue-1", PlanRevisionWorkflowCoordinator.DraftSourceTag,
            current!.PlanId, current.Revision);
        var recovery = new RejectedPlanRevisionRecoveryState(
            pending.Payload, "Repair still needs attention", 2, CreatedAt);

        Assert.Multiple(() =>
        {
            Assert.That(PlanRevisionWorkflowCoordinator.ResolveSuppressedApprovalPlanIds(
                [pending], [current], [workflow]), Does.Contain(current.PlanId));
            Assert.That(PlanRevisionWorkflowCoordinator.ResolveSuppressedApprovalPlanIds(
                [pending], [current], [], [recovery]), Does.Contain(current.PlanId));
        });
    }

    [TestCase("valid", PlanRevisionWorkflowRestoreDisposition.AbandonPreservingRecovery)]
    [TestCase("stale-base", PlanRevisionWorkflowRestoreDisposition.AbandonAndRestoreApproval)]
    [TestCase("invalid-preview", PlanRevisionWorkflowRestoreDisposition.AbandonAndRestoreApproval)]
    public void OrphanedWorkflow_OnlyDefersToActionableSavedProposal(
        string scenario, PlanRevisionWorkflowRestoreDisposition expected)
    {
        var (current, pending) = CreateCandidate(scenario);
        var coordinator = new PlanRevisionWorkflowCoordinator();
        var workflow = coordinator.CreateInitial(
            "orphaned", PlanRevisionWorkflowCoordinator.DraftSourceTag, current!.PlanId, current.Revision);
        var proposalClaims = PlanRevisionWorkflowCoordinator.ResolveSuppressedApprovalPlanIds(
            [pending], [current], []);

        var resolution = coordinator.ResolveRestored([workflow], [], proposalClaims, []).Single();

        Assert.That(resolution.Disposition, Is.EqualTo(expected));
    }

    [Test]
    public void MainWindow_AbandonedWorkflowRestoresReadOnlyCheckpointSurface_NotJustToken()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "SquadDash", "MainWindow.xaml.cs")))
            directory = directory.Parent;
        Assert.That(directory, Is.Not.Null, "Source checkout required for host wiring assertion.");
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "SquadDash", "MainWindow.xaml.cs"));
        var start = source.IndexOf("private void ReconcileRestoredPlanRevisionWorkflow(", StringComparison.Ordinal);
        var end = source.IndexOf("private void ClearRejectedPlanRevisionRecovery(", start, StringComparison.Ordinal);
        var restoration = source[start..end];

        Assert.That(restoration, Does.Contain(
            "RestoreAwaitingApprovalGateUIAsync(abandoned.PlanId, readOnly: true)"));
        Assert.That(restoration, Does.Not.Contain("_planApprovalRuntime.RestoreReadOnlyAsync"));
        Assert.That(restoration.IndexOf("PendingPlanRevisionWorkflows = normalized", StringComparison.Ordinal),
            Is.LessThan(restoration.IndexOf("RestoreAwaitingApprovalGateUIAsync(", StringComparison.Ordinal)));
    }

    [TestCase("invalid-prepare", PlanRecoverySurfaceOwner.RejectedRevision)]
    [TestCase("valid", PlanRecoverySurfaceOwner.PendingRevision)]
    public void Eligibility_PreservesRecoveryPrecedence(string scenario, PlanRecoverySurfaceOwner expected)
    {
        var (current, pending) = CreateCandidate(scenario);
        var recovery = new RejectedPlanRevisionRecoveryState(
            pending.Payload, "Repair still needs attention", 2, CreatedAt);

        var owner = PlanRecoverySurfaceArbitrationPolicy.ResolveOwner(
            current!, PendingPlanRevisionEligibility.IsEligible(current, pending), recovery, null);

        Assert.That(owner, Is.EqualTo(expected));
    }

    [Test]
    public void Preview_PreservesHostOwnedExplicitGateRemoval()
    {
        var current = CreatePlan();
        var group = PendingDecomposePlanAdapter.FromPlan(current).Group;
        var pending = new PendingPlanRevisionProposal(
            "edited-removal", CreatedAt,
            new PlanRevisionProposalPayload(current.PlanId, current.Revision, "Remove gate", null,
                group with { ApprovalGates = [], Summary = "Revised summary" }),
            ExplicitlyRemovedApprovalGateIds: [current.ApprovalGates.Single().GateId]);

        Assert.That(PendingPlanRevisionEligibility.TryGetPreview(current, pending, out var preview), Is.True);
        Assert.That(preview!.UpdatedPlan!.ApprovalGates, Is.Empty);
    }

    private static (Plan? Current, PendingPlanRevisionProposal Pending) CreateCandidate(string scenario)
    {
        var current = CreatePlan();
        var group = PendingDecomposePlanAdapter.FromPlan(current).Group;
        var payload = new PlanRevisionProposalPayload(
            current.PlanId, current.Revision, "Revise summary", null,
            Operations: [new PlanRevisionOperation("updatePlan",
                Patch: JsonSerializer.SerializeToElement(new { summary = "Revised summary" }))]);
        payload = scenario switch
        {
            "stale-base" => payload with { BaseRevision = "stale-revision" },
            "invalid-prepare" => payload with { Operations = [new PlanRevisionOperation("unsupported")] },
            "invalid-preview" => payload with
            {
                Operations = null,
                RevisedPlan = group with
                {
                    Tasks = [group.Tasks[0], group.Tasks[1] with { DependsOn = [group.Tasks[1].Id] }],
                },
            },
            "no-changes" => payload with { Operations = null, RevisedPlan = group },
            "wrong-plan" => payload with { PlanId = "OTHER-20260806" },
            _ => payload,
        };
        var origin = scenario == "invalid-origin"
            ? new PlanRevisionApprovalOrigin(current.PlanId, "stale-origin", "GATE", "target", 1,
                ["legacy#1"], HadExplicitNo: true, IsProofGate: false)
            : null;
        return (scenario == "no-current-plan" ? null : current,
            new PendingPlanRevisionProposal("saved-proposal", CreatedAt, payload, origin));
    }

    private static Plan CreatePlan()
    {
        var group = new DecomposedTaskGroup(
            "ELIGIBILITY-20260806", "Revision eligibility", "feature/revision-eligibility", "Original summary",
            [
                new DecomposedSubTask("ELIGIBILITY-20260806-001", "Create foundation", [], "high", "Foundation"),
                new DecomposedSubTask("ELIGIBILITY-20260806-002", "Build feature",
                    ["ELIGIBILITY-20260806-001"], "high", "Feature"),
            ],
            ApprovalGates:
            [
                new DecomposedGate("ELIGIBILITY-20260806-GATE-001", "Review foundation",
                    ["ELIGIBILITY-20260806-001"], ["ELIGIBILITY-20260806-002"],
                    Question: "Is the foundation ready?"),
            ]);
        var plan = PendingDecomposePlanAdapter.ToPlan(
            new PendingDecomposePlan(PendingDecomposePlanStore.ComputeRevision(group), group), CreatedAt);
        return plan with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks = [plan.Tasks[0] with { Status = PlanTaskStatus.Complete }, plan.Tasks[1]],
            ApprovalGates = [plan.ApprovalGates.Single() with { Status = PlanGateStatus.AwaitingApproval }],
        };
    }
}
