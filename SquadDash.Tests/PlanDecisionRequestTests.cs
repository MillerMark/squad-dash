using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanDecisionRequestTests
{
    [Test]
    public void Parser_ReportsEveryIndependentChoiceProblem()
    {
        var text = PlanDecisionRequestParser.Marker + "\n" + JsonSerializer.Serialize(new
        {
            planId = "PLAN",
            revision = "revision",
            taskId = "PLAN-003",
            headline = "Restart behavior",
            question = "Choose?",
            whyHuman = "The contract does not decide this.",
            choices = new[]
            {
                new { choiceId = "same", label = "", consequence = "", continuation = "guess", instructions = "" },
                new { choiceId = "same", label = "Consent", consequence = "Stops on restart", continuation = "continue-step", instructions = "Require consent." },
            },
        });

        var parsed = PlanDecisionRequestParser.TryParse(text, out _, out var errors);

        Assert.Multiple(() =>
        {
            Assert.That(parsed, Is.False);
            Assert.That(errors, Has.Some.Contains("unique"));
            Assert.That(errors, Has.Some.Contains("label"));
            Assert.That(errors, Has.Some.Contains("consequence"));
            Assert.That(errors, Has.Some.Contains("continuation"));
            Assert.That(errors, Has.Some.Contains("instructions"));
        });
    }

    [Test]
    public void Request_CreatesOneDurableDecisionAndCanonicalSurfaceChoices()
    {
        var report = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.HumanReviewRequired,
            "This ordinary review summary must not appear on a decision card.",
            [new PlanTaskVerificationFinding("Opening is read-only", "supported", "Fixture passed")],
            ["Restart policy still needs a decision."],
            "The focused checks passed.",
            [],
            "commit-1",
            DateTimeOffset.Parse("2026-11-27T11:00:00Z"));
        var plan = MakePlan() with
        {
            Tasks = [MakePlan().Tasks[0] with { VerificationHistory = [report] }],
        };
        var proposal = MakeProposal();
        var requestedAt = DateTimeOffset.Parse("2026-11-27T12:00:00Z");
        Assert.That(PlanDecisionRequestPolicy.TryCreate(
            plan, proposal, requestedAt,
            out var request, out var errors), Is.True, string.Join(" ", errors));

        var updated = PlanStoreUpdater.ApplyDecisionRequested(plan, request!);
        var actions = PlanRecoveryActionSetBuilder.Build(updated, proposal.TaskId);
        var decisionCard = PlanDecisionCardPresentationBuilder.Build(updated, proposal.TaskId);
        var attention = PlanAttentionCardPresentationBuilder.Build(
            updated, proposal.TaskId, humanReview: null, hasHumanChecklist: false);
        var inbox = DecomposePlanInbox.BuildRecoveryMessage(
            PendingDecomposePlanAdapter.FromPlan(updated),
            proposal.TaskId,
            updated.InterruptionData!.Reason,
            DateTimeOffset.UtcNow,
            durablePlan: updated);

        Assert.Multiple(() =>
        {
            Assert.That(updated.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(updated.InterruptionData?.DecisionRequest?.Question, Is.EqualTo(proposal.Question));
            Assert.That(attention.Title, Is.EqualTo("Decision Required"));
            Assert.That(attention.Explanation, Is.EqualTo(proposal.Question));
            Assert.That(decisionCard, Is.Not.Null);
            Assert.That(decisionCard!.Reason, Is.EqualTo(proposal.WhyHuman));
            Assert.That(decisionCard.RequestedAt, Is.EqualTo(requestedAt));
            Assert.That(actions.DecisionPrompt, Is.EqualTo(proposal.Question));
            Assert.That(actions.Actions.Select(action => action.Label),
                Is.EqualTo(proposal.Choices.Select(choice => choice.Label)));
            Assert.That(actions.Actions, Has.All.Matches<PlanRecoverySurfaceActionPresentation>(action =>
                action.Kind == PlanRecoverySurfaceActionKind.ResolveDecision));
            Assert.That(inbox.Actions.Where(action => action.RouteMode == DecomposePlanInbox.DecisionRouteMode)
                .Select(action => action.Label),
                Is.EqualTo(proposal.Choices.Select(choice => choice.Label)));
            Assert.That(inbox.Body, Does.Contain(proposal.Details!));
            Assert.That(inbox.Body, Does.Contain(proposal.Choices[0].Consequence));
            Assert.That(inbox.Body, Does.Not.Contain("ordinary review summary"));
            Assert.That(inbox.Body, Does.Not.Contain("Automated review"));
            Assert.That(inbox.Timestamp, Is.EqualTo(requestedAt));
            Assert.That(inbox.Read, Is.False);
        });
    }

    [Test]
    public void ReviewEvidenceGroups_UseStructuredDispositionsWithoutProseHeuristics()
    {
        var report = new PlanTaskVerificationReport(
            PlanTaskVerificationVerdict.HumanReviewRequired,
            "The review finished.",
            [
                new PlanTaskVerificationFinding("Supported behavior", "supported", "Passed"),
                new PlanTaskVerificationFinding("Unclear behavior", "unclear", "Needs observation"),
            ],
            ["Missing behavior"],
            "Focused checks passed.",
            [],
            "commit-1",
            DateTimeOffset.UtcNow);
        var plan = MakePlan() with
        {
            Tasks = [MakePlan().Tasks[0] with { VerificationHistory = [report] }],
        };

        var groups = PlanHumanReviewEvidenceGroupBuilder.Build(plan, "PLAN-003");

        Assert.Multiple(() =>
        {
            Assert.That(groups.Confirmed, Is.EqualTo(new[] { "Supported behavior" }));
            Assert.That(groups.NeedsAttention, Is.EqualTo(new[] { "Unclear behavior", "Missing behavior" }));
            Assert.That(groups.VerificationNotes, Does.Contain("Focused checks passed."));
            Assert.That(groups.VerificationNotes, Does.Contain("The review finished."));
        });
    }

    [Test]
    public void Resolution_PreservesChoiceAsRemainingWorkAndReopensOnlyThatStep()
    {
        var source = MakePlan();
        var originalTask = source.Tasks.Single();
        var plan = source with
        {
            Tasks =
            [
                originalTask with
                {
                    Handoff = new PlanTaskHandoff(
                        "7ea62981234567890",
                        "Preserved implementation.",
                        ["Feature.cs"],
                        new DecomposeStepVerification("passed", "dotnet test", "green"),
                        DateTimeOffset.UtcNow,
                        CompletedWork: ["Implemented the restart boundary."]),
                },
            ],
        };
        PlanDecisionRequestPolicy.TryCreate(
            plan, MakeProposal(), DateTimeOffset.UtcNow,
            out var request, out _);
        var waiting = PlanStoreUpdater.ApplyDecisionRequested(plan, request!);

        var resolved = PlanStoreUpdater.ApplyDecisionResolved(
            waiting, request!.DecisionId, "allow-resume", DateTimeOffset.UtcNow);
        var task = resolved.Tasks.Single(candidate => candidate.TaskId == "PLAN-003");
        var continuationContext = PlanExecutionContextBuilder.Build(resolved, task);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Executing));
            Assert.That(resolved.InterruptionData, Is.Null);
            Assert.That(task.Status, Is.EqualTo(PlanTaskStatus.Pending));
            Assert.That(task.ResumeInstructions, Is.EqualTo("Resume previously authorized work after restart."));
            Assert.That(task.AttemptHistory?.Last().Disposition, Is.EqualTo("human-decision"));
            Assert.That(task.AttemptHistory?.Last().Note, Does.Contain("Allow automatic resume"));
            Assert.That(continuationContext, Does.Contain("Current saved candidate handoff"));
            Assert.That(continuationContext, Does.Contain("Implemented the restart boundary."));
            Assert.That(continuationContext, Does.Contain("Resume previously authorized work after restart."));
        });
    }

    [Test]
    public void Request_RejectsStaleRevisionAndExplicitPauseTogether()
    {
        var plan = MakePlan() with { IsPaused = true };
        var proposal = MakeProposal() with { Revision = "stale" };

        var created = PlanDecisionRequestPolicy.TryCreate(
            plan, proposal, DateTimeOffset.UtcNow, out _, out var errors);

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.False);
            Assert.That(errors, Has.Some.Contains("revision"));
            Assert.That(errors, Has.Some.Contains("paused"));
        });
    }

    [Test]
    public void Request_RejectsAValidButNonCurrentTaskIdentity()
    {
        var plan = MakePlan() with
        {
            Tasks = MakePlan().Tasks.Append(new PlanTask(
                "PLAN-004", "Future", "Future work", ["PLAN-003"], "high",
                PlanTaskStatus.Pending)).ToArray(),
            Progress = new PlanProgress(0, 2, "PLAN-003"),
        };
        var proposal = MakeProposal() with { TaskId = "PLAN-004" };

        var created = PlanDecisionRequestPolicy.TryCreate(
            plan, proposal, DateTimeOffset.UtcNow, out _, out var errors);

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.False);
            Assert.That(errors, Has.Some.Contains("current task 'PLAN-003'"));
        });
    }

    [Test]
    public void RestartResume_RequiresActiveAuthorizedExecutionAndRejectsUnresolvedDecision()
    {
        var executing = MakePlan();
        PlanDecisionRequestPolicy.TryCreate(
            executing, MakeProposal(), DateTimeOffset.UtcNow,
            out var request, out _);
        var waiting = PlanStoreUpdater.ApplyDecisionRequested(executing, request!);

        Assert.Multiple(() =>
        {
            Assert.That(QueuedPlanRuntimeCommand.ShouldRestoreAutomaticResume(executing), Is.True);
            Assert.That(QueuedPlanRuntimeCommand.ShouldRestoreAutomaticResume(waiting), Is.False);
            Assert.That(QueuedPlanRuntimeCommand.ShouldRestoreAutomaticResume(
                executing with { IsPaused = true }), Is.False);
            Assert.That(QueuedPlanRuntimeCommand.ShouldRestoreAutomaticResume(
                executing with { LifecycleStatus = PlanLifecycleStatus.AwaitingApproval }), Is.False);
            Assert.That(QueuedPlanRuntimeCommand.ShouldRestoreAutomaticResume(
                executing with
                {
                    RuntimeState = PlanRuntimeState.FromLegacy(executing) with
                    {
                        Phase = PlanRuntimePhase.Interrupted,
                    },
                }), Is.False);
        });
    }

    [Test]
    public void RestartReconciliation_RecreatesActiveResumeButRemovesItForUnresolvedDecision()
    {
        var executing = MakePlan();
        var queue = new PromptQueue();
        var restored = QueuedPlanRuntimeCommand.ReconcileRestored(
            queue, [executing], () => 1, () => 1, "workstream");
        Assert.That(restored.RecoveredPlanIds, Is.EqualTo(new[] { executing.PlanId }));
        Assert.That(queue.Items, Has.Count.EqualTo(1));

        PlanDecisionRequestPolicy.TryCreate(
            executing, MakeProposal(), DateTimeOffset.UtcNow,
            out var request, out _);
        var waiting = PlanStoreUpdater.ApplyDecisionRequested(executing, request!);
        var stopped = QueuedPlanRuntimeCommand.ReconcileRestored(
            queue, [waiting], () => 2, () => 2, "workstream");

        Assert.Multiple(() =>
        {
            Assert.That(stopped.RemovedCount, Is.EqualTo(1));
            Assert.That(stopped.HasEnqueuedCommands, Is.False);
            Assert.That(queue.Items, Is.Empty);
        });
    }

    [Test]
    public void StateMachine_OwnsRequestAndResolutionTransitions()
    {
        var plan = MakePlan();
        PlanDecisionRequestPolicy.TryCreate(
            plan, MakeProposal(), DateTimeOffset.UtcNow,
            out var request, out _);
        var machine = new PlanStateMachine();
        var requested = machine.Decide(plan, new ApplyPlanProjectionEvent(
            "request-decision", "operation", plan.PlanId, plan.Revision,
            DateTimeOffset.UtcNow, new RequestPlanDecisionProjection(request!)));
        var resolved = machine.Decide(requested.Plan, new ApplyPlanProjectionEvent(
            "resolve-decision", "operation", plan.PlanId, plan.Revision,
            DateTimeOffset.UtcNow,
            new ResolvePlanDecisionProjection(request!.DecisionId, "require-consent")));

        Assert.Multiple(() =>
        {
            Assert.That(requested.Applied, Is.True);
            Assert.That(requested.Plan.RuntimeState?.Phase, Is.EqualTo(PlanRuntimePhase.Interrupted));
            Assert.That(resolved.Applied, Is.True);
            Assert.That(resolved.Plan.RuntimeState?.Phase, Is.EqualTo(PlanRuntimePhase.Executing));
            Assert.That(resolved.Plan.Tasks.Single().ResumeInstructions,
                Is.EqualTo("Require fresh human consent after restart."));
        });
    }

    [Test]
    public async Task ProviderSendSuccess_AfterDecisionBoundary_DoesNotReopenExecution()
    {
        var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        using var workspace = new TestWorkspace();
        var store = new PlanStore(workspace.GetPath(".squad"));
        var engine = new PlanExecutionEngine(store);
        var executing = MakePlan() with
        {
            RuntimeState = new PlanRuntimeState(
                12,
                PlanRuntimePhase.Executing,
                new PlanRuntimeOperation(
                    "operation-1",
                    PlanRuntimeOperationKind.ExecuteStep,
                    PlanRuntimeOperationStatus.Active,
                    now.AddMinutes(-1),
                    "PLAN-003"),
                new PlanRuntimeSend(
                    "send-1",
                    "operation-1",
                    1,
                    PlanRuntimeSendStatus.Pending,
                    now.AddMinutes(-1)),
                Recovery: new PlanRuntimeRecoveryState(),
                ProcessedCommandIds: [],
                PendingEffects: []),
        };
        store.Save(executing);
        PlanDecisionRequestPolicy.TryCreate(
            executing, MakeProposal(), now,
            out var request, out _);
        var requested = engine.ApplyDecisionRequested(executing, request!);
        var persisted = engine.PersistProjection(requested);

        var completed = await engine.HandleAsync(new ProviderSendSucceededEvent(
            "provider-send-succeeded:send-1",
            "operation-1",
            executing.PlanId,
            executing.Revision,
            now.AddSeconds(1),
            "send-1"));

        Assert.Multiple(() =>
        {
            Assert.That(persisted.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(persisted.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Interrupted));
            Assert.That(persisted.RuntimeState.CurrentOperation!.Status,
                Is.EqualTo(PlanRuntimeOperationStatus.Failed));
            Assert.That(persisted.RuntimeState.CurrentSend!.Status,
                Is.EqualTo(PlanRuntimeSendStatus.Pending));
            Assert.That(completed.Applied, Is.True, completed.RejectionReason);
            Assert.That(completed.Plan.LifecycleStatus, Is.EqualTo(PlanLifecycleStatus.Interrupted));
            Assert.That(completed.Plan.RuntimeState!.Phase, Is.EqualTo(PlanRuntimePhase.Interrupted));
            Assert.That(completed.Plan.RuntimeState.CurrentSend!.Status,
                Is.EqualTo(PlanRuntimeSendStatus.Succeeded));
            Assert.That(PlanAggregateInvariantValidator.Validate(completed.Plan), Is.Empty);
        });
    }

    [Test]
    public void TranscriptSanitizer_RemovesConsumedDecisionEnvelopeButKeepsVisibleProse()
    {
        var raw = "I found a policy choice.\n\n" + PlanDecisionRequestParser.Marker + "\n" +
                  JsonSerializer.Serialize(MakeProposal());

        var sanitized = TranscriptTextUtilities.SanitizeResponseText(raw);

        Assert.Multiple(() =>
        {
            Assert.That(sanitized, Is.EqualTo("I found a policy choice."));
            Assert.That(sanitized, Does.Not.Contain(PlanDecisionRequestParser.Marker));
        });
    }

    [Test]
    public void ProtocolContext_ProvidesExactActiveIdentityAndHostOwnershipRule()
    {
        var context = PlanDecisionRequestParser.BuildProtocolContext(MakePlan(), "PLAN-003");

        Assert.Multiple(() =>
        {
            Assert.That(context, Does.Contain(PlanDecisionRequestParser.Marker));
            Assert.That(context, Does.Contain("\"planId\":\"PLAN\""));
            Assert.That(context, Does.Contain("\"revision\":\"revision\""));
            Assert.That(context, Does.Contain("\"taskId\":\"PLAN-003\""));
            Assert.That(context, Does.Contain("only SquadDash can report"));
            Assert.That(context, Does.Contain("user who has not read the agent transcript"));
            Assert.That(context, Does.Contain("shared by every choice there once"));
            Assert.That(context, Does.Contain("distinct immediate effect"));
        });
    }

    [Test]
    public void ContinuationReceipt_UsesOnlyPersistedChoiceStepAndCommitData()
    {
        var source = MakePlan();
        var task = source.Tasks.Single() with
        {
            Handoff = new PlanTaskHandoff(
                "7ea62981234567890",
                "Preserved implementation.",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "green"),
                DateTimeOffset.UtcNow,
                CompletedWork: ["Implemented the restart boundary."]),
        };
        var plan = source with { Tasks = [task] };
        PlanDecisionRequestPolicy.TryCreate(
            plan, MakeProposal(), DateTimeOffset.UtcNow,
            out var request, out _);
        var waiting = PlanStoreUpdater.ApplyDecisionRequested(plan, request!);

        var receipt = PlanDecisionContinuationReceiptBuilder.Build(
            waiting,
            request!.Choices[0]);

        Assert.That(receipt, Is.EqualTo(
            "Decision recorded: Allow automatic resume." + Environment.NewLine +
            "Continuing Step 3 with saved task context from candidate commit 7ea6298. " +
            "SquadDash will confirm it against the current repository before continuing work." + Environment.NewLine +
            "Remaining work: Resume previously authorized work after restart."));
    }

    [Test]
    public void ContinuationReceipt_DescribesVerifiedNoOpAsSnapshotWithoutClaimingImplementation()
    {
        var source = MakePlan();
        var task = source.Tasks.Single() with
        {
            Handoff = new PlanTaskHandoff(
                null,
                "The repository already satisfied this task.",
                [],
                new DecomposeStepVerification("passed", "dotnet test", "green"),
                DateTimeOffset.UtcNow,
                CompletionKind: DecomposeStepCompletionKind.VerifiedNoOp,
                EvaluatedCommit: "8be21901234567890"),
        };
        var plan = source with { Tasks = [task] };
        PlanDecisionRequestPolicy.TryCreate(
            plan, MakeProposal(), DateTimeOffset.UtcNow,
            out var request, out _);
        var waiting = PlanStoreUpdater.ApplyDecisionRequested(plan, request!);

        var receipt = PlanDecisionContinuationReceiptBuilder.Build(
            waiting,
            request!.Choices[0]);

        Assert.Multiple(() =>
        {
            Assert.That(receipt, Does.Contain("saved task context from evaluated snapshot 8be2190"));
            Assert.That(receipt, Does.Contain("confirm it against the current repository"));
            Assert.That(receipt, Does.Not.Contain("Existing implementation is preserved"));
        });
    }

    [Test]
    public void ContinuationReceipt_PrefersHostRecordedInterruptionCommitOverWorkerHandoff()
    {
        var source = MakePlan();
        PlanDecisionRequestPolicy.TryCreate(
            source, MakeProposal(), DateTimeOffset.UtcNow,
            out var request, out _);
        var task = source.Tasks.Single() with
        {
            Handoff = new PlanTaskHandoff(
                "1111111111111111",
                "Worker-reported candidate.",
                ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "green"),
                DateTimeOffset.UtcNow),
        };
        var plan = source with
        {
            Tasks = [task],
            InterruptionData = new PlanInterruptionData(
                "Decision required.",
                PlanRecoveryState.PendingRecovery,
                0,
                InterruptedTaskId: task.TaskId,
                TaskCommitEvidence: new PlanTaskCommitEvidence(
                    task.TaskId,
                    "attempt-1",
                    "0000000000000000",
                    "2222222222222222",
                    "Host-recorded candidate.",
                    new DecomposeStepVerification("passed", "dotnet test", "green"))),
        };
        var waiting = PlanStoreUpdater.ApplyDecisionRequested(plan, request!);

        var receipt = PlanDecisionContinuationReceiptBuilder.Build(
            waiting,
            request!.Choices[0]);

        Assert.Multiple(() =>
        {
            Assert.That(receipt, Does.Contain("recorded candidate commit 2222222"));
            Assert.That(receipt, Does.Not.Contain("1111111"));
        });
    }

    [Test]
    public void DurableRoundTrip_PreservesExactAiAuthoredDecisionText()
    {
        var plan = MakePlan();
        PlanDecisionRequestPolicy.TryCreate(
            plan, MakeProposal(), DateTimeOffset.UtcNow,
            out var request, out _);
        var waiting = PlanStoreUpdater.ApplyDecisionRequested(plan, request!);

        var restored = JsonSerializer.Deserialize<Plan>(JsonSerializer.Serialize(waiting));

        Assert.Multiple(() =>
        {
            Assert.That(restored?.InterruptionData?.DecisionRequest?.Question,
                Is.EqualTo(request!.Question));
            Assert.That(restored?.InterruptionData?.DecisionRequest?.Choices[1].Consequence,
                Is.EqualTo(request!.Choices[1].Consequence));
        });
    }

    [Test]
    public void ResponseCoordinator_OffersTwoRepairsWithAllErrorsAndSavedCandidate()
    {
        var invalid = MakeProposal() with
        {
            Choices =
            [
                new PlanDecisionChoice(
                    "same", "", "", "unsupported", ""),
                new PlanDecisionChoice(
                    "same", "Consent", "Wait for consent", PlanDecisionContinuation.ContinueStep,
                    "Require consent."),
            ],
        };
        var response = PlanDecisionRequestParser.Marker + "\n" + JsonSerializer.Serialize(invalid);

        var coordinator = new PlanDecisionRequestResponseCoordinator();
        var first = PlanDecisionRequestResponseCoordinator.Handle(
            coordinator, response, isRepairResponse: false,
            _ => null, null!, DateTimeOffset.UtcNow);
        var second = PlanDecisionRequestResponseCoordinator.Handle(
            coordinator, response, isRepairResponse: true,
            _ => null, null!, DateTimeOffset.UtcNow);
        var exhausted = PlanDecisionRequestResponseCoordinator.Handle(
            coordinator, response, isRepairResponse: true,
            _ => null, null!, DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(first.Kind, Is.EqualTo(PlanDecisionRequestHandlingKind.RepairRequired));
            Assert.That(first.Message, Does.Contain("1 of 2"));
            Assert.That(first.RepairInstruction, Does.Contain("choiceId must be unique"));
            Assert.That(first.RepairInstruction, Does.Contain("label is required"));
            Assert.That(first.RepairInstruction, Does.Contain("consequence is required"));
            Assert.That(first.RepairInstruction, Does.Contain("continuation must be"));
            Assert.That(first.RepairInstruction, Does.Contain("instructions is required"));
            Assert.That(first.RepairInstruction, Does.Contain("Saved decoded candidate"));
            Assert.That(second.Kind, Is.EqualTo(PlanDecisionRequestHandlingKind.RepairRequired));
            Assert.That(second.Message, Does.Contain("2 of 2"));
            Assert.That(exhausted.Kind, Is.EqualTo(PlanDecisionRequestHandlingKind.Rejected));
            Assert.That(exhausted.Message, Does.Contain("after two format repairs"));
        });
    }

    [Test]
    public void ResponseCoordinator_IgnoresMarkerTextInsideHiddenSystemNotification()
    {
        var raw = $"""
            Ordinary response.
            <system_notification>
            Previous output mentioned {PlanDecisionRequestParser.Marker}
            </system_notification>
            """;
        var coordinator = new PlanDecisionRequestResponseCoordinator();

        var result = PlanDecisionRequestResponseCoordinator.Handle(
            coordinator, raw, isRepairResponse: false,
            _ => null, null!, DateTimeOffset.UtcNow);

        Assert.That(result.Kind, Is.EqualTo(PlanDecisionRequestHandlingKind.NotApplicable));
    }

    [Test]
    public void ResponseCoordinator_AcceptsWholeResponseObjectDuringRepair()
    {
        var coordinator = new PlanDecisionRequestResponseCoordinator();
        var malformed = PlanDecisionRequestParser.Marker + "\n{}";
        var first = PlanDecisionRequestResponseCoordinator.Handle(
            coordinator, malformed, isRepairResponse: false,
            _ => null, null!, DateTimeOffset.UtcNow);
        Assert.That(first.Kind, Is.EqualTo(PlanDecisionRequestHandlingKind.RepairRequired));

        var bareRepair = JsonSerializer.Serialize(MakeProposal());
        var result = PlanDecisionRequestResponseCoordinator.Handle(
            coordinator, bareRepair, isRepairResponse: true,
            _ => null, null!, DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result.Kind, Is.EqualTo(PlanDecisionRequestHandlingKind.Rejected));
            Assert.That(result.Message, Does.Contain("plan PLAN is no longer available"));
            Assert.That(result.Message, Does.Not.Contain("format repair"));
        });
    }

    private static PlanDecisionRequestProposal MakeProposal() => new(
        "PLAN",
        "revision",
        "PLAN-003",
        "Resume saved work after restart",
        "Should previously authorized plan work resume automatically after SquadDash restarts?",
        "The approved task promises read-only opening, but it does not define restart behavior.",
        "This choice changes the implementation contract for Step 3.",
        [
            new PlanDecisionChoice(
                "allow-resume",
                "Allow automatic resume",
                "Previously authorized work resumes without asking again.",
                PlanDecisionContinuation.ContinueStep,
                "Resume previously authorized work after restart."),
            new PlanDecisionChoice(
                "require-consent",
                "Require consent first",
                "A restart waits for a new human confirmation.",
                PlanDecisionContinuation.ContinueStep,
                "Require fresh human consent after restart."),
        ]);

    private static Plan MakePlan()
    {
        var task = new PlanTask(
            "PLAN-003",
            "Open project-local configuration safely",
            "Implement safe opening and restart behavior.",
            [],
            "high",
            PlanTaskStatus.Executing,
            DisplayStepLabel: "3");
        return new Plan(
            "PLAN",
            "revision",
            PlanSource.DecomposeDecision,
            PlanLifecycleStatus.Executing,
            "Compatibility",
            "feature/compatibility",
            "Support compatible workspaces.",
            [task],
            [],
            new PlanProgress(0, 1, task.TaskId),
            new PlanTimestamps(DateTimeOffset.UtcNow, StartedAt: DateTimeOffset.UtcNow));
    }
}
