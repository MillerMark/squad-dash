using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanExecutionBoundaryPolicyTests
{
    [Test]
    public void PreIteration_ReadyHumanGate_ActivatesApprovalInsteadOfGenericStop()
    {
        var plan = MakePlan(PlanValidationStatus.Passed, includeApprovalGate: true);

        Assert.That(
            PlanExecutionBoundaryPolicy.ResolvePreIteration(
                plan,
                DecomposeGroupExecutionState.AwaitingApproval),
            Is.EqualTo(PlanPreIterationBoundaryAction.ActivateApproval));
    }

    [Test]
    public void PreIteration_ValidationTakesPriority_ContinuesWithoutActivatingApproval()
    {
        var plan = MakePlan(PlanValidationStatus.Ready, includeApprovalGate: true);

        Assert.That(
            PlanExecutionBoundaryPolicy.ResolvePreIteration(
                plan,
                DecomposeGroupExecutionState.AwaitingApproval),
            Is.EqualTo(PlanPreIterationBoundaryAction.Continue));
    }

    [Test]
    public void PreIteration_BlockedGroup_UsesTerminalStop()
    {
        var plan = MakePlan(PlanValidationStatus.Passed);

        Assert.That(
            PlanExecutionBoundaryPolicy.ResolvePreIteration(
                plan,
                DecomposeGroupExecutionState.Blocked),
            Is.EqualTo(PlanPreIterationBoundaryAction.Stop));
    }

    [TestCase(DecomposeGroupExecutionState.Eligible, PlanPreIterationBoundaryAction.Continue)]
    [TestCase(DecomposeGroupExecutionState.Blocked, PlanPreIterationBoundaryAction.Stop)]
    [TestCase(DecomposeGroupExecutionState.Complete, PlanPreIterationBoundaryAction.Stop)]
    [TestCase(DecomposeGroupExecutionState.Missing, PlanPreIterationBoundaryAction.Stop)]
    [TestCase(DecomposeGroupExecutionState.Unreadable, PlanPreIterationBoundaryAction.Stop)]
    public void PreIteration_EveryStopHasExactlyOneNamedOwner(
        DecomposeGroupExecutionState groupState,
        PlanPreIterationBoundaryAction expectedAction)
    {
        var plan = MakePlan(PlanValidationStatus.Passed);
        if (groupState == DecomposeGroupExecutionState.Complete)
        {
            plan = plan with
            {
                LifecycleStatus = PlanLifecycleStatus.Completed,
                Tasks = plan.Tasks.Select(task => task with
                {
                    Status = PlanTaskStatus.Complete,
                }).ToArray(),
                Progress = new PlanProgress(plan.Tasks.Count, plan.Tasks.Count),
            };
        }

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            groupState);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(expectedAction));
            Assert.That(decision.HasStopOwner, Is.True);
            if (decision.Action == PlanPreIterationBoundaryAction.Stop)
                Assert.That(decision.SurfaceOwner, Is.Not.EqualTo(PlanBoundarySurfaceOwner.None));
        });
    }

    [Test]
    public void PreIteration_FailedValidationNamesValidationSurfaceOwner()
    {
        var plan = MakePlan(PlanValidationStatus.Failed);

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            DecomposeGroupExecutionState.Blocked);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(PlanPreIterationBoundaryAction.Stop));
            Assert.That(decision.SurfaceOwner,
                Is.EqualTo(PlanBoundarySurfaceOwner.FailedValidation));
            Assert.That(decision.Recovery, Is.Null,
                "The existing validation-recovery surface remains the sole owner.");
        });
    }

    [Test]
    public void PreIteration_ReadyApprovalIncludesDeterministicBoundaryTask()
    {
        var plan = MakePlan(PlanValidationStatus.Passed, includeApprovalGate: true);

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            DecomposeGroupExecutionState.AwaitingApproval);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action,
                Is.EqualTo(PlanPreIterationBoundaryAction.ActivateApproval));
            Assert.That(decision.SurfaceOwner, Is.EqualTo(PlanBoundarySurfaceOwner.Approval));
            Assert.That(decision.BoundaryTaskId, Is.EqualTo("A"));
        });
    }

    [Test]
    public void UnsatisfiedStop_OrphanedVerificationReviewGetsRecoveryOwner()
    {
        var reviewedTask = new PlanTask(
            "B", "B", "B", ["A"], "high", PlanTaskStatus.HumanReviewRequired,
            VerificationHistory:
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.ReworkRequired,
                    "Remaining work was found.", [], ["Missing guard"],
                    "Tests are incomplete.", ["Add the guard"], "abcdef1",
                    DateTimeOffset.UtcNow),
            ]);
        var plan = MakePlan(PlanValidationStatus.Passed) with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            Tasks =
            [
                new PlanTask("A", "A", "A", [], "high", PlanTaskStatus.Complete),
                reviewedTask,
            ],
            Progress = new PlanProgress(1, 2, reviewedTask.TaskId),
        };

        var recovery = PlanExecutionBoundaryPolicy.ResolveUnsatisfiedStop(
            plan,
            DecomposeGroupExecutionState.Blocked);

        Assert.Multiple(() =>
        {
            Assert.That(recovery, Is.Not.Null);
            Assert.That(recovery!.TaskId, Is.EqualTo(reviewedTask.TaskId));
            Assert.That(recovery.AttentionCategory,
                Is.EqualTo(PlanAttentionCategory.RecoveryDecisionRequired));
        });
    }

    [Test]
    public void UnsatisfiedStop_ExecutingSchedulerDeadEndGetsUnexpectedStateRecovery()
    {
        var plan = MakePlan(PlanValidationStatus.Passed) with
        {
            Progress = new PlanProgress(1, 2, "B"),
            Tasks =
            [
                new PlanTask("A", "A", "A", [], "high", PlanTaskStatus.Complete),
                new PlanTask("B", "B", "B", ["A"], "high", PlanTaskStatus.Executing),
            ],
        };

        var recovery = PlanExecutionBoundaryPolicy.ResolveUnsatisfiedStop(
            plan,
            DecomposeGroupExecutionState.Blocked);

        Assert.Multiple(() =>
        {
            Assert.That(recovery, Is.Not.Null);
            Assert.That(recovery!.TaskId, Is.EqualTo("B"));
            Assert.That(recovery.AttentionCategory, Is.EqualTo(PlanAttentionCategory.UnexpectedState));
        });
    }

    [Test]
    public void UnsatisfiedStop_ExecutingHumanReviewGetsSpecificReviewRecovery()
    {
        var reviewedTask = new PlanTask(
            "B", "B", "B", ["A"], "high", PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff(
                "abcdef1", "Candidate", ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                DateTimeOffset.UtcNow,
                BaselineCommit: "1234567"),
            VerificationHistory:
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    "A current-task decision remains ambiguous.",
                    [], [], "Focused tests passed.", [], "abcdef1", DateTimeOffset.UtcNow,
                    new PlanTaskHumanReviewBrief(
                        "Choose the intended behavior",
                        "The approved contract allows two incompatible outcomes.",
                        "The implementation cannot be accepted until one outcome is selected.",
                        PlanTaskHumanReviewRecommendedAction.RevisePlan,
                        "Revise the plan to select the intended outcome.")),
            ]);
        var plan = MakePlan(PlanValidationStatus.Passed) with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Tasks =
            [
                new PlanTask("A", "A", "A", [], "high", PlanTaskStatus.Complete),
                reviewedTask,
            ],
            Progress = new PlanProgress(1, 2, reviewedTask.TaskId),
        };

        var recovery = PlanExecutionBoundaryPolicy.ResolveUnsatisfiedStop(
            plan,
            DecomposeGroupExecutionState.Blocked);

        Assert.Multiple(() =>
        {
            Assert.That(recovery, Is.Not.Null);
            Assert.That(recovery!.TaskId, Is.EqualTo(reviewedTask.TaskId));
            Assert.That(recovery.AttentionCategory,
                Is.EqualTo(PlanAttentionCategory.RecoveryDecisionRequired));
            Assert.That(recovery.AttentionSummary,
                Is.EqualTo("Automated review could not safely accept the latest step candidate."));
        });
    }

    [Test]
    public void PreIteration_AcceptedRevisionWithStaleReviewReverifiesBeforeStoppedLifecycle()
    {
        var reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var reviewedTask = new PlanTask(
            "B", "B", "B", ["A"], "high", PlanTaskStatus.HumanReviewRequired,
            Handoff: new PlanTaskHandoff(
                "abcdef1", "Candidate", ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                reviewedAt,
                BaselineCommit: "1234567"),
            VerificationHistory:
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    "The implementation is supported; downstream ownership was unclear.",
                    [], [], "Focused tests passed.", [], "abcdef1", reviewedAt,
                    new PlanTaskHumanReviewBrief(
                        "Clarify downstream ownership",
                        "A later task did not own the deferred work.",
                        "The current implementation can be accepted.",
                        PlanTaskHumanReviewRecommendedAction.AcceptStep,
                        "Accept the current step and revise the downstream plan.")),
            ]);
        var source = MakePlan(PlanValidationStatus.Passed);
        var plan = source with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            RevisionNumber = 2,
            RevisedAt = reviewedAt.AddMinutes(1),
            Tasks = [source.Tasks[0], reviewedTask],
        };

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            DecomposeGroupExecutionState.Blocked);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(PlanPreIterationBoundaryAction.Reverify));
            Assert.That(decision.BoundaryTaskId, Is.EqualTo(reviewedTask.TaskId));
        });
    }

    [TestCase(PlanLifecycleStatus.Interrupted)]
    [TestCase(PlanLifecycleStatus.Blocked)]
    [TestCase(PlanLifecycleStatus.Completed)]
    public void UnsatisfiedStop_StateWithExistingOrTerminalOwnerDoesNotCreateSecondRecovery(
        string lifecycleStatus)
    {
        var plan = MakePlan(PlanValidationStatus.Passed) with
        {
            LifecycleStatus = lifecycleStatus,
        };

        Assert.That(
            PlanExecutionBoundaryPolicy.ResolveUnsatisfiedStop(
                plan,
                DecomposeGroupExecutionState.Blocked),
            Is.Null);
    }

    [Test]
    public void ReadyValidation_WinsOverHumanApprovalBoundary()
    {
        var plan = MakePlan(PlanValidationStatus.Ready, includeApprovalGate: true);

        Assert.Multiple(() =>
        {
            Assert.That(PlanExecutionBoundaryPolicy.SelectValidation(plan)?.ValidationId,
                Is.EqualTo("PLAN-VAL-001"));
            Assert.That(PlanExecutionBoundaryPolicy.ShouldStopForHumanApproval(plan), Is.False);
        });
    }

    [Test]
    public void ReadyValidation_WaitsForHumanProofAtSameBoundary()
    {
        var plan = MakePlan(PlanValidationStatus.Ready, includeApprovalGate: true) with
        {
            ApprovalGates =
            [
                new PlanApprovalGate(
                    "GATE-1", "Observe A", ["A"], ["B"], PlanGateStatus.Pending,
                    ProofRequirements:
                    [
                        new PlanTaskProofRequirement(
                            "visible", "human-observation", "Observe the completed behavior."),
                    ]),
            ],
        };

        Assert.Multiple(() =>
        {
            Assert.That(PlanExecutionBoundaryPolicy.SelectValidation(plan), Is.Null);
            Assert.That(PlanExecutionBoundaryPolicy.ShouldStopForHumanApproval(plan), Is.True);
        });
    }

    [Test]
    public void PassedHumanProof_ReleasesValidationAtSameBoundary()
    {
        var plan = MakePlan(PlanValidationStatus.Ready, includeApprovalGate: true) with
        {
            ApprovalGates =
            [
                new PlanApprovalGate(
                    "GATE-1", "Observe A", ["A"], ["B"], PlanGateStatus.Approved,
                    ProofRequirements:
                    [
                        new PlanTaskProofRequirement(
                            "visible", "human-observation", "Observe the completed behavior."),
                    ],
                    ProofEvidence:
                    [
                        new PlanTaskProofEvidence(
                            "visible", "human-observation", "Observed by Mark.",
                            ["squaddash://approval/PLAN/GATE-1"]),
                    ]),
            ],
        };

        Assert.That(PlanExecutionBoundaryPolicy.SelectValidation(plan)?.ValidationId,
            Is.EqualTo("PLAN-VAL-001"));
    }

    [Test]
    public void FinalValidation_WaitsForTerminalApprovalGate()
    {
        var plan = MakeFinalValidationPlan(PlanGateStatus.AwaitingApproval);

        Assert.Multiple(() =>
        {
            Assert.That(PlanValidationScheduler.SelectNextSchedulable(plan), Is.Null);
            Assert.That(PlanExecutionBoundaryPolicy.SelectValidation(plan), Is.Null);
            Assert.That(PlanExecutionBoundaryPolicy.ShouldStopForHumanApproval(plan), Is.True);
        });
    }

    [Test]
    public void CompleteTaskFrontier_StillActivatesTerminalApproval()
    {
        var plan = MakeFinalValidationPlan(PlanGateStatus.AwaitingApproval);

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            DecomposeGroupExecutionState.Complete);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action,
                Is.EqualTo(PlanPreIterationBoundaryAction.ActivateApproval));
            Assert.That(decision.SurfaceOwner, Is.EqualTo(PlanBoundarySurfaceOwner.Approval));
            Assert.That(decision.BoundaryTaskId, Is.EqualTo("B"));
        });
    }

    [Test]
    public void CompleteTaskFrontier_WithRunnableFinalValidationContinues()
    {
        var plan = MakeFinalValidationPlan(PlanGateStatus.Approved);

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            DecomposeGroupExecutionState.Complete);

        Assert.That(decision.Action, Is.EqualTo(PlanPreIterationBoundaryAction.Continue));
    }

    [Test]
    public void CompleteTaskFrontier_WithoutCompletedPlanContractGetsRecoveryOwner()
    {
        var plan = MakeFinalValidationPlan(PlanGateStatus.Approved) with
        {
            Validations = [],
            ApprovalGates =
            [
                new PlanApprovalGate(
                    "GATE-ORPHAN", "Unreachable gate", ["UNKNOWN"], [],
                    PlanGateStatus.Pending),
            ],
        };

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            DecomposeGroupExecutionState.Complete);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(PlanPreIterationBoundaryAction.Stop));
            Assert.That(decision.SurfaceOwner, Is.EqualTo(PlanBoundarySurfaceOwner.Recovery));
            Assert.That(decision.Recovery?.TaskId, Is.EqualTo("B"));
        });
    }

    [Test]
    public void ReadyToCompleteExecutingPlan_ChoosesAutomaticCompletionNotStop()
    {
        var plan = MakePlan(PlanValidationStatus.Passed) with
        {
            Tasks = MakePlan(PlanValidationStatus.Passed).Tasks.Select(task => task with
            {
                Status = PlanTaskStatus.Complete,
            }).ToArray(),
            Progress = new PlanProgress(2, 2),
        };

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            DecomposeGroupExecutionState.Complete);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(PlanPreIterationBoundaryAction.Complete));
            Assert.That(decision.SurfaceOwner, Is.EqualTo(PlanBoundarySurfaceOwner.Completion));
        });
    }

    [TestCase(PlanLifecycleStatus.Completed, PlanBoundarySurfaceOwner.Completion)]
    [TestCase(PlanLifecycleStatus.Interrupted, PlanBoundarySurfaceOwner.InterruptedPlan)]
    [TestCase(PlanLifecycleStatus.Blocked, PlanBoundarySurfaceOwner.InterruptedPlan)]
    public void NonExecutingLifecycle_CannotEscapeThroughEligibleTaskProjection(
        string lifecycleStatus,
        PlanBoundarySurfaceOwner expectedOwner)
    {
        var plan = MakePlan(PlanValidationStatus.Passed) with
        {
            LifecycleStatus = lifecycleStatus,
        };

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            DecomposeGroupExecutionState.Eligible);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(PlanPreIterationBoundaryAction.Stop));
            Assert.That(decision.SurfaceOwner, Is.EqualTo(expectedOwner));
        });
    }

    [Test]
    public void WaitingForCleanWorktree_CannotEscapeThroughEligibleTaskProjection()
    {
        var plan = MakePlan(PlanValidationStatus.Passed) with
        {
            LifecycleStatus = PlanLifecycleStatus.WaitingForCleanWorktree,
        };

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            DecomposeGroupExecutionState.Eligible);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(PlanPreIterationBoundaryAction.Stop));
            Assert.That(decision.SurfaceOwner,
                Is.EqualTo(PlanBoundarySurfaceOwner.WorkspaceBlock));
        });
    }

    [Test]
    public void ApprovedTerminalGate_ReleasesFinalValidation()
    {
        var plan = MakeFinalValidationPlan(PlanGateStatus.Approved);

        Assert.Multiple(() =>
        {
            Assert.That(PlanValidationScheduler.SelectNextSchedulable(plan)?.ValidationId,
                Is.EqualTo("PLAN-VAL-FINAL"));
            Assert.That(PlanExecutionBoundaryPolicy.SelectValidation(plan)?.ValidationId,
                Is.EqualTo("PLAN-VAL-FINAL"));
        });
    }

    [Test]
    public void InProgressValidation_IsRecoveredBeforeReadyValidation()
    {
        var plan = MakePlan(PlanValidationStatus.Validating) with
        {
            Validations =
            [
                MakeValidation("PLAN-VAL-001", PlanValidationStatus.Validating),
                MakeValidation("PLAN-VAL-002", PlanValidationStatus.Ready),
            ],
        };

        Assert.That(PlanExecutionBoundaryPolicy.SelectValidation(plan)?.ValidationId,
            Is.EqualTo("PLAN-VAL-001"));
    }

    [Test]
    public void ReadyApprovalWithoutValidation_StopsForHuman()
    {
        var plan = MakePlan(PlanValidationStatus.Passed, includeApprovalGate: true);

        Assert.That(PlanExecutionBoundaryPolicy.ShouldStopForHumanApproval(plan), Is.True);
    }

    [Test]
    public void InterruptedAfterPassedValidation_AtReadyApprovalBoundary_IsRecoverable()
    {
        var plan = MakePlan(PlanValidationStatus.Passed, includeApprovalGate: true) with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            InterruptionData = new PlanInterruptionData(
                "Plan execution stopped before the current task was accepted.",
                "pending-recovery",
                0),
        };

        Assert.That(
            PlanExecutionBoundaryPolicy.ShouldRecoverInterruptedApprovalBoundary(plan),
            Is.True);
    }

    [Test]
    public void InterruptedWithActiveTask_IsNotReclassifiedAsApprovalBoundary()
    {
        var plan = MakePlan(PlanValidationStatus.Passed, includeApprovalGate: true) with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            Progress = new PlanProgress(1, 2, "B"),
            InterruptionData = new PlanInterruptionData(
                "Plan execution stopped before the current task was accepted.",
                "pending-recovery",
                0,
                InterruptedTaskId: "B"),
        };

        Assert.That(
            PlanExecutionBoundaryPolicy.ShouldRecoverInterruptedApprovalBoundary(plan),
            Is.False);
    }

    [Test]
    public void RunnableApprovalAmendment_ReopensExecutionAtAwaitingGate()
    {
        var plan = MakeApprovalAmendmentPlan(amendmentIsDownstreamOfGate: false);

        Assert.That(
            PlanExecutionBoundaryPolicy.HasRunnableApprovalBoundaryWork(plan),
            Is.True);
    }

    [Test]
    public void GateBlockedApprovalAmendment_DoesNotReopenExecution()
    {
        var plan = MakeApprovalAmendmentPlan(amendmentIsDownstreamOfGate: true);

        Assert.That(
            PlanExecutionBoundaryPolicy.HasRunnableApprovalBoundaryWork(plan),
            Is.False);
    }

    [Test]
    public void AcceptedRevision_WithDurableAwaitingGate_RestoresApprovalWithoutReactivatingBoundary()
    {
        var plan = MakePlan(PlanValidationStatus.Passed, includeApprovalGate: true) with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
            ApprovalGates =
            [
                new PlanApprovalGate(
                    "GATE-1", "Approve A", ["A"], ["B"],
                    PlanGateStatus.AwaitingApproval),
            ],
        };

        Assert.That(
            PlanExecutionBoundaryPolicy.ResolveAfterAcceptedRevision(plan).Action,
            Is.EqualTo(PlanRevisionContinuationAction.RestoreApproval));
    }

    [Test]
    public void AcceptedRevision_WithNonDurableAwaitingBoundary_DoesNotResumeExecution()
    {
        var plan = MakePlan(PlanValidationStatus.Passed, includeApprovalGate: true) with
        {
            LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
        };

        Assert.That(
            PlanExecutionBoundaryPolicy.ResolveAfterAcceptedRevision(plan).Action,
            Is.EqualTo(PlanRevisionContinuationAction.InvalidApprovalBoundary));
    }

    [Test]
    public void AcceptedRevision_ResumeExecutionNamesTheNextEligibleTask()
    {
        var plan = MakePlan(PlanValidationStatus.Passed) with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
        };

        var decision = PlanExecutionBoundaryPolicy.ResolveAfterAcceptedRevision(plan);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(PlanRevisionContinuationAction.ResumeExecution));
            Assert.That(decision.TaskId, Is.EqualTo("B"));
        });
    }

    [Test]
    public void AcceptedRevision_WithStaleHumanReview_ReverifiesPreservedCandidate()
    {
        var reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var source = MakePlan(PlanValidationStatus.Passed);
        var reviewedTask = source.Tasks[1] with
        {
            Status = PlanTaskStatus.HumanReviewRequired,
            Handoff = new PlanTaskHandoff(
                "abcdef1", "Candidate", ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                reviewedAt,
                BaselineCommit: "1234567"),
            VerificationHistory =
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    "The implementation is supported; downstream ownership was unclear.",
                    [], [], "Focused tests passed.", [], "abcdef1", reviewedAt,
                    new PlanTaskHumanReviewBrief(
                        "Clarify downstream ownership",
                        "A later task did not own the deferred work.",
                        "The current implementation can be accepted.",
                        PlanTaskHumanReviewRecommendedAction.AcceptStep,
                        "Accept the current step and revise the downstream plan.")),
            ],
        };
        var plan = source with
        {
            LifecycleStatus = PlanLifecycleStatus.Interrupted,
            RevisionNumber = 2,
            RevisedAt = reviewedAt.AddMinutes(1),
            Tasks = [source.Tasks[0], reviewedTask],
        };

        var decision = PlanExecutionBoundaryPolicy.ResolveAfterAcceptedRevision(plan);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action,
                Is.EqualTo(PlanRevisionContinuationAction.ReverifyHumanReview));
            Assert.That(decision.TaskId, Is.EqualTo(reviewedTask.TaskId));
        });
    }

    [Test]
    public void PreIteration_CurrentRevisionReviewAlreadyOwnsCandidate_DoesNotStartItAgain()
    {
        var reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var source = MakePlan(PlanValidationStatus.Passed);
        var reviewedTask = source.Tasks[1] with
        {
            Status = PlanTaskStatus.HumanReviewRequired,
            Handoff = new PlanTaskHandoff(
                "abcdef1", "Candidate", ["Feature.cs"],
                new DecomposeStepVerification("passed", "dotnet test", "Passed."),
                reviewedAt,
                BaselineCommit: "1234567"),
            VerificationHistory =
            [
                new PlanTaskVerificationReport(
                    PlanTaskVerificationVerdict.HumanReviewRequired,
                    "The implementation is supported; downstream ownership was unclear.",
                    [], [], "Focused tests passed.", [], "abcdef1", reviewedAt),
            ],
        };
        var plan = source with
        {
            LifecycleStatus = PlanLifecycleStatus.Executing,
            Revision = "revision-2",
            RevisionNumber = 2,
            RevisedAt = reviewedAt.AddMinutes(1),
            Tasks = [source.Tasks[0], reviewedTask],
            RuntimeState = PlanRuntimeState.FromLegacy(source) with
            {
                CurrentOperation = new PlanRuntimeOperation(
                    "review-operation", PlanRuntimeOperationKind.RetryAutomatedReview,
                    PlanRuntimeOperationStatus.Active, DateTimeOffset.UtcNow,
                    reviewedTask.TaskId),
                Verification = new PlanRuntimeVerificationState(
                    "review-operation", reviewedTask.TaskId, "revision-2",
                    PlanRuntimeVerificationStatus.Running, "abcdef1", 0),
            },
        };

        var decision = PlanExecutionBoundaryPolicy.ResolvePreIterationDecision(
            plan,
            DecomposeGroupExecutionState.AwaitingApproval);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(PlanPreIterationBoundaryAction.Continue));
            Assert.That(
                PlanRevisionReviewPolicy.IsStaleHumanReviewTask(plan, reviewedTask.TaskId),
                Is.True);
            Assert.That(
                PlanRevisionReviewPolicy.IsPendingAutomaticRecheck(plan, reviewedTask.TaskId),
                Is.False);
        });
    }

    private static Plan MakePlan(string validationStatus, bool includeApprovalGate = false)
    {
        var tasks = new[]
        {
            new PlanTask("A", "A", "A", [], "high", PlanTaskStatus.Complete),
            new PlanTask("B", "B", "B", ["A"], "high", PlanTaskStatus.Pending),
        };
        IReadOnlyList<PlanApprovalGate> gates = includeApprovalGate
            ? [new PlanApprovalGate("GATE-1", "Approve A", ["A"], ["B"], PlanGateStatus.Pending)]
            : [];
        return new Plan(
            "PLAN", "revision", PlanSource.TasksJson, PlanLifecycleStatus.Executing,
            "Plan", "feature/plan", "Summary", tasks, gates,
            new PlanProgress(1, 2), new PlanTimestamps(DateTimeOffset.UtcNow),
            Validations: [MakeValidation("PLAN-VAL-001", validationStatus)]);
    }

    private static PlanValidationNode MakeValidation(string id, string status) =>
        new(id, "Validate A", "Validate the contract", ["A"], ["B"],
            ["A is integrated."], [], "evidence", [], true, status);

    private static Plan MakeApprovalAmendmentPlan(bool amendmentIsDownstreamOfGate)
    {
        var completed = new PlanTask("A", "A", "A", [], "high", PlanTaskStatus.Complete);
        var amendment = new PlanTask(
            "AMD-1", "Correct A", "Apply the requested correction", ["A"], "high",
            PlanTaskStatus.Pending, AmendmentGateId: "GATE-1");
        return new Plan(
            "PLAN", "revision", PlanSource.TasksJson, PlanLifecycleStatus.AwaitingApproval,
            "Plan", "feature/plan", "Summary", [completed, amendment],
            [
                new PlanApprovalGate(
                    "GATE-1", "Approve A", ["A"],
                    amendmentIsDownstreamOfGate ? [amendment.TaskId] : [],
                    PlanGateStatus.AwaitingApproval),
            ],
            new PlanProgress(1, 2), new PlanTimestamps(DateTimeOffset.UtcNow));
    }

    private static Plan MakeFinalValidationPlan(string gateStatus)
    {
        var plan = MakePlan(PlanValidationStatus.Ready);
        return plan with
        {
            Tasks =
            [
                plan.Tasks[0],
                plan.Tasks[1] with { Status = PlanTaskStatus.Complete },
            ],
            Progress = new PlanProgress(2, 2),
            ApprovalGates =
            [
                new PlanApprovalGate(
                    "GATE-FINAL", "Approve before validation", ["B"], [], gateStatus,
                    PresentationAnchor: "task-after:B"),
            ],
            Validations =
            [
                new PlanValidationNode(
                    "PLAN-VAL-FINAL", "Final validation", "Validate the completed plan",
                    ["B"], [], ["The completed plan works."], [], "evidence", [], true,
                    PlanValidationStatus.Ready),
            ],
        };
    }
}
