namespace SquadDash;

internal sealed record PlanRecoveryPresentation(
    string Heading,
    string Explanation,
    PlanTaskCommitEvidence? CommitEvidence,
    string Recommendation,
    string RetryLabel,
    bool RetryIsWarning);

internal static class PlanRecoveryActionLabels
{
    internal static string ContinueWork(string stepLabel) => $"Continue Work on {stepLabel}";

    internal static string Guide(string stepLabel) => $"✎ Guide {stepLabel}…";
}

internal sealed record PlanHumanReviewCardPresentation(
    string Title,
    string? Question,
    IReadOnlyList<PlanHumanReviewAnalysisItem> AnalysisBullets,
    PlanPreviousReviewPresentation? PreviousReview = null,
    string? Situation = null,
    string? Impact = null,
    string? Recommendation = null,
    string? AlternativeGuidance = null,
    string? RecommendedAction = null,
    string? InstructionProblem = null);

internal sealed record PlanDecisionCardPresentation(
    string Title,
    string Question,
    string Reason,
    string? Details,
    DateTimeOffset RequestedAt,
    PlanRecoveryActionSetPresentation Actions);

/// <summary>
/// Resolves the one durable decision presentation shared by the transcript, Inbox, and plan
/// viewer. Surfaces render this result exclusively instead of combining it with ordinary review
/// or recovery content.
/// </summary>
internal static class PlanDecisionCardPresentationBuilder
{
    internal static PlanDecisionCardPresentation? Build(Plan plan, string taskId)
    {
        var request = plan.InterruptionData?.DecisionRequest;
        if (request is null ||
            !string.Equals(request.PlanId, plan.PlanId, StringComparison.Ordinal) ||
            !string.Equals(request.Revision, plan.Revision, StringComparison.Ordinal) ||
            !string.Equals(request.TaskId, taskId, StringComparison.Ordinal))
            return null;

        return new PlanDecisionCardPresentation(
            "Decision Required",
            request.Question,
            request.WhyHuman,
            request.Details,
            request.RequestedAt,
            PlanRecoveryActionSetBuilder.Build(plan, taskId));
    }
}

internal sealed record PlanHumanReviewEvidenceGroups(
    IReadOnlyList<string> NeedsAttention,
    IReadOnlyList<string> VerificationNotes,
    IReadOnlyList<string> Confirmed);

/// <summary>
/// Groups review evidence from structured dispositions. This avoids classifying localized review
/// prose with English-language keyword heuristics.
/// </summary>
internal static class PlanHumanReviewEvidenceGroupBuilder
{
    internal static PlanHumanReviewEvidenceGroups Build(
        Plan plan,
        string taskId,
        PlanHumanReviewCardPresentation? fallback = null)
    {
        var report = PlanRecoveryPresentationBuilder.ResolveCurrentReviewReport(plan, taskId);
        if (report is null)
        {
            var attention = (fallback?.AnalysisBullets ?? [])
                .Where(item => item.Severity != PlanHumanReviewAnalysisSeverity.Information)
                .Select(item => item.Text);
            var confirmed = (fallback?.AnalysisBullets ?? [])
                .Where(item => item.Severity == PlanHumanReviewAnalysisSeverity.Information)
                .Select(item => item.Text);
            return new PlanHumanReviewEvidenceGroups(
                Distinct(attention),
                [],
                Distinct(confirmed));
        }

        var needsAttention = new List<string>();
        var confirmedItems = new List<string>();
        foreach (var finding in report.ClaimFindings ?? [])
        {
            if (string.IsNullOrWhiteSpace(finding.Claim)) continue;
            var target = string.Equals(
                finding.Disposition,
                "supported",
                StringComparison.OrdinalIgnoreCase)
                ? confirmedItems
                : needsAttention;
            target.Add(PlanRecoveryPresentationBuilder.HumanizePlanText(plan, finding.Claim.Trim()));
        }

        needsAttention.AddRange((report.MissingOrOverstatedWork ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => PlanRecoveryPresentationBuilder.HumanizePlanText(plan, item.Trim())));

        var notes = PlanRecoveryPresentationBuilder.SplitAnalysisSentences(report.TestAssessment)
            .Concat(PlanRecoveryPresentationBuilder.SplitAnalysisSentences(report.Summary))
            .Select(item => PlanRecoveryPresentationBuilder.HumanizePlanText(plan, item));
        return new PlanHumanReviewEvidenceGroups(
            Distinct(needsAttention),
            Distinct(notes),
            Distinct(confirmedItems));
    }

    private static IReadOnlyList<string> Distinct(IEnumerable<string> items)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var trimmed = item.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed)) result.Add(trimmed);
        }
        return result;
    }
}

internal sealed record PlanPreviousReviewPresentation(
    string EvaluatedCommit,
    string CurrentCommit,
    IReadOnlyList<PlanHumanReviewAnalysisItem> AnalysisBullets);

internal enum PlanHumanReviewAnalysisSeverity
{
    Information,
    Warning,
    Error,
}

internal sealed record PlanHumanReviewAnalysisItem(
    string Text,
    PlanHumanReviewAnalysisSeverity Severity);

internal sealed record PlanAttentionCardPresentation(
    string Category,
    string Title,
    string Explanation,
    string RecordedReason,
    bool ShowDiagnosticsActions);

internal static class PlanAutomatedReviewInterruptionPolicy
{
    internal const string GenericUnacceptedStopReason =
        "Plan execution stopped before the current task was accepted.";
    internal const string AttentionSummary =
        "Automated review did not deliver a usable structured decision within its bounded recovery attempts. " +
        "SquadDash preserved the implementation candidate instead of repeating work or accepting it without review.";
    internal const string NoDecisionOnRetrySummary =
        "The implementation and automated review finished, but SquadDash could not recover the reviewer's structured " +
        "decision after two result-only requests. It preserved the candidate instead of repeating implementation or " +
        "accepting the step without a verdict.";
    internal const string UnreadableDecisionOnRetrySummary =
        "The automated reviewer returned a decision, but SquadDash could not read its structured response after the " +
        "bounded format-repair attempt. It preserved the candidate instead of guessing at the verdict.";
    internal const string NoDecisionAfterCompletedOutputSearchSummary =
        "The automated review and two result-only requests did not produce a usable verdict for the current candidate. " +
        "SquadDash then searched completed review outputs and found no verdict matching this plan, step, revision, and " +
        "candidate commit. The implementation candidate remains preserved.";
    internal const string LegacyNoDecisionAfterCompletedOutputSearchSummary =
        "The automated review finished, but its structured decision was still missing after two result-only requests. " +
        "SquadDash then searched completed review outputs and found no verdict matching this plan, step, revision, and " +
        "candidate commit. The implementation candidate remains preserved.";
    internal const string UnreadableDecisionAfterCompletedOutputSearchSummary =
        "The automated reviewer returned a response, but SquadDash could not read it after the bounded format repair. " +
        "SquadDash then searched completed review outputs and found no verdict matching this plan, step, revision, and " +
        "candidate commit. The implementation candidate remains preserved.";
    internal const string LegacyRunnerStoppedDuringReviewSummary =
        "The implementation candidate and automated-review state are preserved, but the plan runner stopped before " +
        "the review response was finalized. SquadDash did not repeat implementation or accept the step without a verdict.";

    internal static string BuildAttentionSummary(string? retryResponse) =>
        string.IsNullOrWhiteSpace(retryResponse)
            ? NoDecisionOnRetrySummary
            : UnreadableDecisionOnRetrySummary;

    internal static string BuildCompletedOutputSearchSummary(string repairKind) =>
        string.Equals(repairKind, PlanRuntimeRepairKind.VerificationEnvelope, StringComparison.Ordinal)
            ? UnreadableDecisionAfterCompletedOutputSearchSummary
            : NoDecisionAfterCompletedOutputSearchSummary;

    internal static string BuildCompletedOutputSearchTechnicalReason(
        string repairKind,
        string? responseProblem)
    {
        var problem = string.IsNullOrWhiteSpace(responseProblem)
            ? "No result was returned."
            : responseProblem.Trim();
        return string.Equals(repairKind, PlanRuntimeRepairKind.VerificationEnvelope, StringComparison.Ordinal)
            ? "The automated-review response remained unreadable after one format-repair attempt. " +
              "SquadDash also searched completed review outputs but found no verdict matching the active plan, " +
              $"step, revision, and candidate commit. Last response problem: {problem}"
            : "The automated review did not produce a usable verdict for the current candidate after two result-only requests. " +
              "SquadDash also searched completed review outputs but found no verdict matching the active plan, " +
              $"step, revision, and candidate commit. Last response problem: {problem}";
    }

    internal static bool CompletedOutputSearchWasExhausted(Plan plan) =>
        plan.InterruptionData?.AttentionSummary is
            NoDecisionAfterCompletedOutputSearchSummary or
            LegacyNoDecisionAfterCompletedOutputSearchSummary or
            UnreadableDecisionAfterCompletedOutputSearchSummary;

    internal static string ResolveAttentionSummary(Plan plan)
    {
        if (plan.InterruptionData?.AttentionSummary is LegacyNoDecisionAfterCompletedOutputSearchSummary)
            return NoDecisionAfterCompletedOutputSearchSummary;
        return plan.InterruptionData?.AttentionSummary is
            NoDecisionOnRetrySummary or
            UnreadableDecisionOnRetrySummary or
            NoDecisionAfterCompletedOutputSearchSummary or
            UnreadableDecisionAfterCompletedOutputSearchSummary
                ? plan.InterruptionData.AttentionSummary
                : IsLegacyRunnerStoppedDuringReview(plan)
                    ? LegacyRunnerStoppedDuringReviewSummary
                    : AttentionSummary;
    }

    internal static bool IsMatch(Plan plan)
    {
        var interruption = plan.InterruptionData;
        if (interruption?.AttentionCategory == PlanAttentionCategory.AutomatedReviewIncomplete)
            return true;

        if (IsLegacyRunnerStoppedDuringReview(plan))
            return true;

        // Compatibility for plans stopped by builds that represented this transport failure as
        // a generic recovery decision and synthesized a human-review result.
        var text = (interruption?.AttentionSummary ?? string.Empty) + " " +
                   (interruption?.Reason ?? string.Empty);
        return text.Contains(
                   "Independent verification did not return the required structured result after two attempts",
                   StringComparison.OrdinalIgnoreCase) ||
               text.Contains(
                   "could not produce a trustworthy structured verdict after one envelope repair",
                   StringComparison.OrdinalIgnoreCase) ||
               plan.Tasks.Any(task =>
                   task.Status == PlanTaskStatus.HumanReviewRequired &&
                   !PlanRevisionReviewPolicy.IsPendingAutomaticRecheck(plan, task.TaskId) &&
                   PlanRuntimeVerificationPolicy.TryGetRetryCandidate(
                       plan, task.TaskId, out _, out _, out _));
    }

    internal static bool IsGenericUnacceptedStop(string? reason) =>
        string.Equals(
            reason?.Trim(),
            GenericUnacceptedStopReason,
            StringComparison.OrdinalIgnoreCase);

    private static bool IsLegacyRunnerStoppedDuringReview(Plan plan)
    {
        var interruption = plan.InterruptionData;
        var interruptedTask = plan.Tasks.FirstOrDefault(task => string.Equals(
            task.TaskId,
            interruption?.InterruptedTaskId,
            StringComparison.Ordinal));
        var recovery = plan.RuntimeState?.Recovery;
        var reviewRecoveryStarted = recovery is not null &&
            (recovery.VerificationResultRecoveryRequests > 0 ||
             recovery.VerificationEnvelopeRepairRequests > 0);
        return IsGenericUnacceptedStop(interruption?.Reason) &&
               interruptedTask?.Status == PlanTaskStatus.Verifying &&
               reviewRecoveryStarted &&
               PlanRuntimeVerificationPolicy.BuildCandidateCommitEvidence(
                   plan,
                   interruptedTask.TaskId) is not null;
    }
}

internal sealed record PlanAutomatedReviewTerminalPresentation(
    string TaskId,
    string Reason,
    string AttentionSummary,
    PlanTaskCommitEvidence? CommitEvidence);

/// <summary>
/// Reconstructs the automated-review failure card exclusively from durable plan/effect state when
/// the live loop envelope is unavailable (for example, after a restart).
/// </summary>
internal static class PlanAutomatedReviewTerminalPresentationPolicy
{
    internal static bool TryBuild(
        Plan plan,
        PlanRuntimeEffect effect,
        out PlanAutomatedReviewTerminalPresentation? presentation)
    {
        presentation = null;
        var repairKind = effect.Context?.RepairKind;
        if (repairKind is not (
                PlanRuntimeRepairKind.VerificationEnvelope or
                PlanRuntimeRepairKind.VerificationNoResult))
            return false;

        var taskId = effect.Context?.TaskId ?? plan.InterruptionData?.InterruptedTaskId;
        if (string.IsNullOrWhiteSpace(taskId) ||
            !plan.Tasks.Any(task => string.Equals(task.TaskId, taskId, StringComparison.Ordinal)))
            return false;

        var evidence = plan.InterruptionData?.TaskCommitEvidence;
        if (!string.Equals(evidence?.TaskId, taskId, StringComparison.Ordinal))
            evidence = PlanRuntimeVerificationPolicy.BuildCandidateCommitEvidence(plan, taskId);
        presentation = new PlanAutomatedReviewTerminalPresentation(
            taskId,
            PlanAutomatedReviewInterruptionPolicy.BuildCompletedOutputSearchTechnicalReason(
                repairKind,
                effect.Context?.Message ?? plan.RuntimeState?.CurrentFailure?.Message),
            PlanAutomatedReviewInterruptionPolicy.BuildCompletedOutputSearchSummary(repairKind),
            evidence);
        return true;
    }
}

internal static class PlanAttentionCardPresentationBuilder
{
    internal static string ResolveDetailLabel(PlanAttentionCardPresentation presentation) =>
        presentation.Category switch
        {
            PlanAttentionCategory.RecoveryDecisionRequired => "Impact",
            PlanAttentionCategory.HumanVerificationRequired or
                PlanAttentionCategory.HumanInputRequired => "Human check",
            _ => "What happened",
        };

    internal static PlanAttentionCardPresentation Build(
        Plan plan,
        string taskId,
        PlanHumanReviewCardPresentation? humanReview,
        bool hasHumanChecklist)
    {
        if (PlanRevisionReviewPolicy.IsPendingAutomaticRecheck(plan, taskId))
        {
            var task = plan.Tasks.First(candidate => string.Equals(
                candidate.TaskId,
                taskId,
                StringComparison.Ordinal));
            var stepLabel = PlanRecoveryPresentationBuilder.FormatStepLabel(
                task.DisplayStepLabel,
                task.Title ?? task.TaskId);
            return new PlanAttentionCardPresentation(
                PlanAttentionCategory.RecoveryDecisionRequired,
                $"Recheck {stepLabel} Against the Revised Plan",
                $"The plan changed after {stepLabel} was reviewed. The completed work has not changed.",
                "SquadDash needs to check that same work against the revised plan, including what later steps are now responsible for. " +
                "It will not redo the implementation. If the work passes, the plan will continue automatically.",
                ShowDiagnosticsActions: false);
        }

        if (PlanRecoveryResumePolicy.IsAcceptedWorkContinuation(plan))
        {
            var completedTask = plan.Tasks.FirstOrDefault(task => string.Equals(
                task.TaskId,
                plan.InterruptionData?.LastCompletedTaskId,
                StringComparison.Ordinal));
            var nextTask = plan.Tasks.FirstOrDefault(task => string.Equals(
                task.TaskId,
                plan.InterruptionData?.InterruptedTaskId,
                StringComparison.Ordinal));
            var completedStep = PlanRecoveryPresentationBuilder.FormatStepLabel(
                completedTask?.DisplayStepLabel,
                completedTask?.Title ?? "Previous Step");
            var nextStep = PlanRecoveryPresentationBuilder.FormatStepLabel(
                nextTask?.DisplayStepLabel,
                nextTask?.Title ?? "Next Step");
            return new PlanAttentionCardPresentation(
                PlanAttentionCategory.ReadyToResume,
                "Step Complete — Ready to Resume",
                $"{completedStep} is complete. {nextStep} has not started.",
                plan.IsPaused
                    ? $"The plan remains paused. Resume it to start {nextStep}."
                    : $"Resume the plan to start {nextStep}.",
                ShowDiagnosticsActions: false);
        }

        if (!string.IsNullOrWhiteSpace(humanReview?.InstructionProblem))
        {
            return new PlanAttentionCardPresentation(
                PlanAttentionCategory.UnexpectedState,
                "Review Instructions Are Not Ready",
                "SquadDash has a real human-review checkpoint, but its actionable procedure is incomplete. No approval has been recorded.",
                humanReview.InstructionProblem,
                ShowDiagnosticsActions: false);
        }

        if (humanReview is not null && hasHumanChecklist)
        {
            return new PlanAttentionCardPresentation(
                PlanAttentionCategory.HumanVerificationRequired,
                "Human Verification Is Required",
                humanReview.Situation ??
                "Automated verification is complete. This step requires a specific observation or judgment that SquadDash cannot perform.",
                humanReview.Impact ?? humanReview.Question?.Trim() ?? "Complete the verification checklist below.",
                ShowDiagnosticsActions: false);
        }

        var interruption = plan.InterruptionData;
        var decisionRequest = interruption?.DecisionRequest;
        if (decisionRequest is not null &&
            string.Equals(decisionRequest.TaskId, taskId, StringComparison.Ordinal))
        {
            return new PlanAttentionCardPresentation(
                PlanAttentionCategory.RecoveryDecisionRequired,
                "Decision Required",
                decisionRequest.Question,
                decisionRequest.WhyHuman,
                ShowDiagnosticsActions: false);
        }
        var category = PlanAutomatedReviewInterruptionPolicy.IsMatch(plan)
            ? PlanAttentionCategory.AutomatedReviewIncomplete
            : PlanAttentionCategory.IsValid(interruption?.AttentionCategory)
            ? interruption!.AttentionCategory!
            : PlanAttentionCategory.UnexpectedState;
        var recordedReason = string.IsNullOrWhiteSpace(interruption?.AttentionSummary)
            ? interruption?.Reason ?? "SquadDash stopped the plan without recording a recovery explanation."
            : interruption!.AttentionSummary!.Trim();
        var currentEvidence = interruption?.TaskCommitEvidence is { } evidence &&
                              string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal)
            ? evidence
            : null;
        var currentReview = PlanRecoveryPresentationBuilder.ResolveCurrentReviewReport(plan, taskId);
        var friendlyReason = PlanRecoveryPresentationBuilder.HumanizePlanText(plan, recordedReason);

        return category switch
        {
            PlanAttentionCategory.AutomaticWorkExhausted when currentEvidence is not null && currentReview is null =>
                new PlanAttentionCardPresentation(
                    category,
                    "Step Needs Verification",
                    "SquadDash preserved the latest work but could not confirm this step as complete.",
                    $"Current work is preserved in commit {ShortSha(currentEvidence.Commit)}. " +
                    (PlanRecoveryPresentationBuilder.BuildReviewProvenanceNotice(plan, taskId) is null
                        ? "No independent review is recorded for this commit, so it still needs verification."
                        : "The available independent review applies to earlier evidence, so this commit still needs verification."),
                    ShowDiagnosticsActions: false),
            PlanAttentionCategory.AutomaticWorkExhausted => new PlanAttentionCardPresentation(
                category,
                "Automatic Work Is Exhausted",
                "SquadDash stopped automatic work after the permitted attempts to avoid repeating the same unsuccessful work.",
                friendlyReason,
                ShowDiagnosticsActions: false),
            PlanAttentionCategory.UncommittedChangesNeedReview => new PlanAttentionCardPresentation(
                category,
                "Uncommitted Changes Need Review",
                "SquadDash could not accept the reported no-op because the worktree contained uncommitted changes when it checked.",
                friendlyReason,
                ShowDiagnosticsActions: false),
            PlanAttentionCategory.RepositoryStateNeedsReview => new PlanAttentionCardPresentation(
                category,
                "Repository State Needs Review",
                "SquadDash detected a branch or commit-history mismatch and stopped before accepting the step.",
                friendlyReason,
                ShowDiagnosticsActions: false),
            PlanAttentionCategory.AutomatedReviewIncomplete => new PlanAttentionCardPresentation(
                category,
                "Automated Review Incomplete",
                currentEvidence is null
                    ? "The step's work is preserved."
                    : $"The step's work is preserved at commit {ShortSha(currentEvidence.Commit)}. " +
                      "The implementation agent reported its checks passed.",
                PlanAutomatedReviewInterruptionPolicy.ResolveAttentionSummary(plan),
                ShowDiagnosticsActions: false),
            PlanAttentionCategory.RecoveryDecisionRequired => new PlanAttentionCardPresentation(
                category,
                humanReview?.Title ?? "Choose How Engineering Should Continue",
                humanReview?.Situation ??
                "Automated verification stopped at a decision that requires human judgment. Existing work and plan state are preserved.",
                humanReview?.Impact ?? friendlyReason,
                ShowDiagnosticsActions: false),
            PlanAttentionCategory.HumanVerificationRequired => new PlanAttentionCardPresentation(
                PlanAttentionCategory.UnexpectedState,
                "Review Instructions Are Incomplete",
                "SquadDash recorded a human-verification state without a concrete question or checklist, so it stopped instead of requesting an unsupported approval.",
                friendlyReason,
                ShowDiagnosticsActions: true),
            PlanAttentionCategory.HumanInputRequired => new PlanAttentionCardPresentation(
                category,
                "Human Input Is Required",
                "Plan execution reached a decision that only you can make. Existing work and plan state are preserved.",
                friendlyReason,
                ShowDiagnosticsActions: false),
            _ when IsMissingWorkspaceExecutionEnvelope(recordedReason) =>
                new PlanAttentionCardPresentation(
                    PlanAttentionCategory.UnexpectedState,
                    "Plan Stopped After Restart",
                    "SquadDash found the preserved plan state, but no active plan runner was attached after restart. No work was discarded.",
                    "Review the preserved step, then choose how the plan should continue.",
                    ShowDiagnosticsActions: true),
            _ when PlanAutomatedReviewInterruptionPolicy.IsGenericUnacceptedStop(recordedReason) =>
                new PlanAttentionCardPresentation(
                    PlanAttentionCategory.UnexpectedState,
                    "Plan Runner Stopped Unexpectedly",
                    "SquadDash ended the plan runner while this step still had unaccepted work. " +
                    "This is an execution-state failure; it does not mean the implementation failed.",
                    "No specific lower-level cause was preserved. The candidate and task state remain available for recovery.",
                    ShowDiagnosticsActions: true),
            _ => new PlanAttentionCardPresentation(
                PlanAttentionCategory.UnexpectedState,
                IsInterruptedWorkspacePreflight(recordedReason)
                    ? "Plan Paused Before Continuing"
                    : "Plan Needs Help Continuing",
                IsInterruptedWorkspacePreflight(recordedReason)
                    ? "The workspace readiness check was interrupted. Existing work and plan progress are preserved."
                    : "SquadDash could not choose the next safe plan transition. Existing work and plan progress are preserved.",
                friendlyReason,
                ShowDiagnosticsActions: true),
        };
    }

    private static bool IsInterruptedWorkspacePreflight(string? reason) =>
        !string.IsNullOrWhiteSpace(reason) &&
        reason.Contains("pending runtime effect 'run-workspace-preflight'", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingWorkspaceExecutionEnvelope(string? reason) =>
        !string.IsNullOrWhiteSpace(reason) &&
        reason.Contains(
            "No matching workspace execution envelope was available after restart",
            StringComparison.OrdinalIgnoreCase);

    private static string ShortSha(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? "unknown"
            : value.Length > 7 ? value[..7] : value;

    internal static string BuildCopyText(
        PlanAttentionCardPresentation presentation,
        string planTitle,
        string stepLabel,
        string taskTitle,
        string? technicalDetails = null)
    {
        var lines = new List<string>
        {
            presentation.Title,
            $"Plan: {planTitle}",
            $"{stepLabel}: {taskTitle}",
            string.Empty,
            presentation.Explanation,
            string.Empty,
            $"{ResolveDetailLabel(presentation)}: {presentation.RecordedReason}",
        };
        if (!string.IsNullOrWhiteSpace(technicalDetails))
        {
            lines.Add(string.Empty);
            lines.Add("Technical details:");
            lines.Add(technicalDetails.Trim());
        }
        return string.Join(Environment.NewLine, lines);
    }
}

internal enum PlanRecoveryPrimaryActionKind
{
    AcceptStep,
    AcceptUnattributedStep,
    AcceptRejectedNoOp,
    ApproveAmendment,
    ResumeVerification,
    RetryVerification,
    ContinueWorking,
}

internal sealed record PlanRecoveryPrimaryActionPresentation(
    PlanRecoveryPrimaryActionKind Kind,
    string Label,
    string Hint,
    string ProtocolAction);

internal enum PlanRecoverySurfaceActionKind
{
    AcceptStep,
    ResumePlan,
    ResumeVerification,
    ContinueWorking,
    RepairReviewInstructions,
    ResolveDecision,
}

internal sealed record PlanRecoverySurfaceActionPresentation(
    PlanRecoverySurfaceActionKind Kind,
    string Label,
    string Hint,
    string ProtocolAction,
    QuickReplyTone Tone = QuickReplyTone.Default,
    PlanRecoveryPrimaryActionKind? PrimaryKind = null,
    string? DecisionId = null,
    string? DecisionChoiceId = null);

internal sealed record PlanRecoveryActionSetPresentation(
    string DecisionPrompt,
    IReadOnlyList<PlanRecoverySurfaceActionPresentation> Actions,
    bool IsExhaustedReviewDecision = false)
{
    internal PlanRecoverySurfaceActionPresentation? Primary => Actions.FirstOrDefault(action =>
        action.Kind is PlanRecoverySurfaceActionKind.ResolveDecision or
            PlanRecoverySurfaceActionKind.AcceptStep or
            PlanRecoverySurfaceActionKind.ResumePlan or
            PlanRecoverySurfaceActionKind.ResumeVerification or
            PlanRecoverySurfaceActionKind.ContinueWorking);
}

internal static class PlanRecoveryDecisionPromptResolver
{
    internal static string Resolve(
        PlanAttentionCardPresentation attention,
        PlanRecoveryActionSetPresentation? actions)
    {
        if (actions is not null)
            return actions.DecisionPrompt;

        return attention.Category switch
        {
            PlanAttentionCategory.ReadyToResume =>
                "The previous step is complete. Resume the plan to start the next step.",
            PlanAttentionCategory.HumanVerificationRequired =>
                "Verify this step is complete to continue the plan.",
            PlanAttentionCategory.HumanInputRequired =>
                "Provide the requested human input, then check this step again.",
            _ => "The plan state is preserved, but no continuation action is currently available.",
        };
    }
}

/// <summary>
/// The canonical action list for every interrupted-plan surface. Transcript, Inbox, and Plan
/// Viewer render these definitions; none of them independently decides whether to offer retry,
/// acceptance, replanning, or destructive termination.
/// </summary>
internal static class PlanRecoveryActionSetBuilder
{
    internal static PlanRecoveryActionSetPresentation BuildConservativeFallback(string stepLabel)
    {
        // A legacy/developer-preview message has no durable interruption category, so it
        // cannot safely offer completion, verification, or termination. It still obtains its
        // controls from this same canonical builder rather than inventing surface-local labels.
        return new PlanRecoveryActionSetPresentation(
            "Continue from the preserved work.",
            [
                new PlanRecoverySurfaceActionPresentation(
                    PlanRecoverySurfaceActionKind.ContinueWorking,
                    PlanRecoveryActionLabels.ContinueWork(stepLabel),
                    $"Continue {stepLabel} from the preserved work without redoing completed work.",
                    "continue-working",
                    PrimaryKind: PlanRecoveryPrimaryActionKind.ContinueWorking),
            ]);
    }

    internal static PlanRecoveryActionSetPresentation Build(
        Plan plan,
        string taskId,
        string? currentHead = null,
        Func<string, string, bool>? isAncestor = null,
        PlanTaskCorrectionActivityState correctionActivity = PlanTaskCorrectionActivityState.None)
    {
        var task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var index = plan.Tasks.ToList().FindIndex(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var stepLabel = PlanRecoveryPresentationBuilder.FormatStepLabel(
            task?.DisplayStepLabel ?? (index >= 0 ? (index + 1).ToString() : null),
            task?.Title ?? task?.Description ?? taskId);
        var actions = new List<PlanRecoverySurfaceActionPresentation>();
        var decision = plan.InterruptionData?.DecisionRequest;
        if (decision is not null &&
            string.Equals(decision.TaskId, taskId, StringComparison.Ordinal))
        {
            actions.AddRange(decision.Choices.Select(choice =>
                new PlanRecoverySurfaceActionPresentation(
                    PlanRecoverySurfaceActionKind.ResolveDecision,
                    choice.Label,
                    choice.Consequence,
                    "resolve-plan-decision",
                    DecisionId: decision.DecisionId,
                    DecisionChoiceId: choice.ChoiceId)));
            return new PlanRecoveryActionSetPresentation(decision.Question, actions);
        }
        var category = PlanAutomatedReviewInterruptionPolicy.IsMatch(plan)
            ? PlanAttentionCategory.AutomatedReviewIncomplete
            : plan.InterruptionData?.AttentionCategory;

        var reviewWorkflow = PlanHumanReviewWorkflowResolver.Resolve(plan, taskId);
        if (reviewWorkflow is { HasActionableInstructions: false })
        {
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.RepairReviewInstructions,
                "Repair Review Instructions…",
                "Ask the planning AI to add the missing actionable procedure while preserving completed work and the current review boundary.",
                "replan-failed-task"));
            return new PlanRecoveryActionSetPresentation(
                "The review procedure must be repaired before this checkpoint can be approved.",
                actions);
        }

        if (PlanRecoveryResumePolicy.IsSafelyResumable(plan))
        {
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.ResumePlan,
                "Resume Plan",
                $"Resume with {stepLabel}. Previously accepted work will not be repeated.",
                "continue-working"));
            return new PlanRecoveryActionSetPresentation(
                $"The previous step is complete. Resume to start {stepLabel}.",
                actions);
        }

        if (correctionActivity != PlanTaskCorrectionActivityState.None)
        {
            if (correctionActivity == PlanTaskCorrectionActivityState.Drafting)
            {
                var draftingPrimary = PlanRecoveryActionPresentationBuilder.Build(
                    plan, taskId, currentHead, isAncestor);
                if (draftingPrimary.Kind == PlanRecoveryPrimaryActionKind.AcceptStep)
                {
                    actions.Add(new PlanRecoverySurfaceActionPresentation(
                        PlanRecoverySurfaceActionKind.AcceptStep,
                        draftingPrimary.Label,
                        draftingPrimary.Hint,
                        draftingPrimary.ProtocolAction,
                        PrimaryKind: draftingPrimary.Kind));
                }
                actions.Add(new PlanRecoverySurfaceActionPresentation(
                    PlanRecoverySurfaceActionKind.ContinueWorking,
                    PlanRecoveryActionLabels.Guide(stepLabel),
                    $"Return to the prepared correction for {stepLabel}; review or edit its guidance, then send it manually.",
                    "request-corrections",
                    PrimaryKind: PlanRecoveryPrimaryActionKind.ContinueWorking));
            }
            return new PlanRecoveryActionSetPresentation(
                correctionActivity switch
                {
                    PlanTaskCorrectionActivityState.Running =>
                        $"SquadDash is continuing the preserved repair for {stepLabel}.",
                    PlanTaskCorrectionActivityState.Submitted =>
                        $"A correction for {stepLabel} has been submitted and is waiting to run.",
                    _ => $"A correction for {stepLabel} is ready to run.",
                },
                actions);
        }

        if (category == PlanAttentionCategory.UncommittedChangesNeedReview)
        {
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.ContinueWorking,
                $"Review & Continue {stepLabel}",
                $"Inspect the uncommitted changes, then continue {stepLabel} from the preserved repository state. " +
                "SquadDash will not accept the reported no-op or commit these files automatically.",
                "continue-working",
                PrimaryKind: PlanRecoveryPrimaryActionKind.ContinueWorking));
            return new PlanRecoveryActionSetPresentation(
                "Review the uncommitted changes before continuing this step.",
                actions);
        }

        if (category == PlanAttentionCategory.RepositoryStateNeedsReview)
        {
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.ContinueWorking,
                $"Resolve Repository State & Continue {stepLabel}",
                $"After restoring the expected branch and commit history, continue {stepLabel}. " +
                "SquadDash will rerun its repository checks before accepting a result.",
                "continue-working",
                PrimaryKind: PlanRecoveryPrimaryActionKind.ContinueWorking));
            return new PlanRecoveryActionSetPresentation(
                "Resolve the repository mismatch before continuing this step.",
                actions);
        }

        var latestReview = task?.VerificationHistory?.LastOrDefault();
        var correctionsUsed = latestReview?.AutomaticCorrectionsUsed ?? 0;
        var correctionLimit = latestReview?.AutomaticCorrectionLimit ?? 0;
        var exhaustedReview = task?.Status == PlanTaskStatus.HumanReviewRequired &&
                              string.Equals(
                                  latestReview?.Verdict,
                                  PlanTaskVerificationVerdict.ReworkRequired,
                                  StringComparison.Ordinal) &&
                              latestReview?.AutomaticCorrectionsUsed.HasValue == true &&
                              latestReview.AutomaticCorrectionLimit.HasValue &&
                              correctionsUsed >= correctionLimit;
        if (exhaustedReview &&
            PlanRecoveryActionPresentationBuilder.HasDurableTaskCommitEvidence(plan, taskId))
        {
            var reviewCount = task!.VerificationHistory?.Count ?? 0;
            var preservedCommitCount = (task.Commits ?? [])
                .Where(commit => !string.IsNullOrWhiteSpace(commit.Commit))
                .Select(commit => commit.Commit)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.AcceptStep,
                "Accept Current Work",
                $"Accept the preserved {stepLabel} result with the remaining review findings recorded as residual risk. " +
                "Any note you entered is retained for the plan-completion report. SquadDash will revalidate the commit range before continuing.",
                "accept-step-complete",
                PrimaryKind: PlanRecoveryPrimaryActionKind.AcceptStep));
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.ContinueWorking,
                "✎ Try Another Correction…",
                "Prepare one more bounded correction using your note. This starts additional AI work and may incur additional usage or cost.",
                "request-corrections",
                QuickReplyTone.Warning,
                PlanRecoveryPrimaryActionKind.ContinueWorking));
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.RepairReviewInstructions,
                "✎ Revise the Plan…",
                "Change this step's requirements or verification boundary while preserving completed work.",
                "replan-failed-task"));
            return new PlanRecoveryActionSetPresentation(
                $"Automated review is exhausted after {reviewCount} verification round" +
                (reviewCount == 1 ? string.Empty : "s") +
                $". The automatic correction budget is {correctionsUsed}/{correctionLimit}. " +
                (preservedCommitCount > 0
                    ? $"Preserved task commits: {preservedCommitCount}. "
                    : string.Empty) +
                "Review the remaining risk, add an optional note, then choose how to proceed.",
                actions,
                IsExhaustedReviewDecision: true);
        }

        var primary = PlanRecoveryActionPresentationBuilder.Build(
            plan, taskId, currentHead, isAncestor);
        var hasAcceptedReview = PlanRecoveryPresentationBuilder.HasCurrentAcceptedReview(plan, taskId);
        var hasCurrentEvidence = plan.InterruptionData?.TaskCommitEvidence is { } evidence &&
                                 string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal);
        var hasDurableCorrection = plan.InterruptionData?.RecoveryCorrection is not null;
        if (category == PlanAttentionCategory.AutomatedReviewIncomplete)
        {
            var completedOutputSearchExhausted =
                PlanAutomatedReviewInterruptionPolicy.CompletedOutputSearchWasExhausted(plan);
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.ResumeVerification,
                completedOutputSearchExhausted
                    ? "Run Automated Review Again"
                    : "Continue Automated Review",
                completedOutputSearchExhausted
                    ? $"Run one fresh independent review for the preserved {stepLabel} candidate. Implementation work will not be repeated."
                    : $"Recover a saved verdict when available; otherwise run automated review again for the preserved {stepLabel} work.",
                "resume-verification",
                PrimaryKind: PlanRecoveryPrimaryActionKind.ResumeVerification));
            // Keep this explicit human override stable for the lifetime of the recovery state.
            // Repository discovery completes asynchronously after startup; using its transient
            // snapshot here made the action appear and disappear while the same card was open.
            // Recorded evidence is enough to present the request. The click path remains the
            // authority: it reloads the plan and revalidates branch, commits, ancestry, changed
            // paths, and (when continuing immediately) the worktree before accepting anything.
            if (PlanRecoveryActionPresentationBuilder.HasDurableTaskCommitEvidence(plan, taskId))
            {
                actions.Add(new PlanRecoverySurfaceActionPresentation(
                    PlanRecoverySurfaceActionKind.AcceptStep,
                    "Continue Without Review",
                    $"After reviewing the preserved commit, request acceptance of {stepLabel} without an automated-review verdict. " +
                    "SquadDash will revalidate the branch, commit, ancestry, and changed paths before accepting it and continuing.",
                    "accept-step-complete",
                    PrimaryKind: PlanRecoveryPrimaryActionKind.AcceptStep));
            }

            return new PlanRecoveryActionSetPresentation(
                actions.Count > 1
                    ? completedOutputSearchExhausted
                        ? $"Choose whether to run independent review again or explicitly accept the preserved {stepLabel} candidate without an automated verdict."
                        : "Choose whether to continue automated review or continue without it."
                    : completedOutputSearchExhausted
                        ? $"Run independent review again for the preserved {stepLabel} candidate; implementation will not repeat."
                        : $"Continue automated review for the preserved {stepLabel} candidate.",
                actions);
        }

        if (hasDurableCorrection)
        {
            if (primary.Kind == PlanRecoveryPrimaryActionKind.AcceptStep)
            {
                actions.Add(new PlanRecoverySurfaceActionPresentation(
                    PlanRecoverySurfaceActionKind.AcceptStep,
                    primary.Label,
                    primary.Hint,
                    primary.ProtocolAction,
                    PrimaryKind: primary.Kind));
            }
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.ContinueWorking,
                PlanRecoveryActionLabels.Guide(stepLabel),
                $"Resume the correction already preserved for {stepLabel}; inspect and retain its existing edits before doing any additional work.",
                "request-corrections",
                PrimaryKind: PlanRecoveryPrimaryActionKind.ContinueWorking));
        }
        else if (category == PlanAttentionCategory.HumanInputRequired)
        {
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.ContinueWorking,
                PlanRecoveryActionLabels.ContinueWork(stepLabel),
                $"After providing the requested decision or completing the requested action, check {stepLabel} again.",
                "continue-working",
                PrimaryKind: PlanRecoveryPrimaryActionKind.RetryVerification));
            return new PlanRecoveryActionSetPresentation(
                "Provide the requested human input, then check this step again.",
                actions);
        }
        else if (primary.Kind is
                     PlanRecoveryPrimaryActionKind.AcceptStep or
                     PlanRecoveryPrimaryActionKind.AcceptUnattributedStep or
                     PlanRecoveryPrimaryActionKind.AcceptRejectedNoOp or
                     PlanRecoveryPrimaryActionKind.ApproveAmendment)
        {
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.AcceptStep,
                primary.Label,
                primary.Hint,
                primary.ProtocolAction,
                PrimaryKind: primary.Kind));
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.ContinueWorking,
                primary.Kind == PlanRecoveryPrimaryActionKind.AcceptStep
                    ? PlanRecoveryActionLabels.Guide(stepLabel)
                    : PlanRecoveryActionLabels.ContinueWork(stepLabel),
                $"Keep {stepLabel} incomplete and continue from its preserved repository state.",
                primary.Kind == PlanRecoveryPrimaryActionKind.AcceptStep
                    ? "request-corrections"
                    : "continue-working",
                PrimaryKind: PlanRecoveryPrimaryActionKind.ContinueWorking));
        }
        else if (primary.Kind is PlanRecoveryPrimaryActionKind.ResumeVerification or
                     PlanRecoveryPrimaryActionKind.RetryVerification)
        {
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.ResumeVerification,
                primary.Label,
                primary.Hint,
                primary.ProtocolAction,
                PrimaryKind: primary.Kind));
        }
        else
        {
            actions.Add(new PlanRecoverySurfaceActionPresentation(
                PlanRecoverySurfaceActionKind.ContinueWorking,
                PlanRecoveryActionLabels.ContinueWork(stepLabel),
                $"Start one bounded continuation from the preserved repository state for {stepLabel}.",
                "continue-working",
                PrimaryKind: PlanRecoveryPrimaryActionKind.ContinueWorking));
        }

        var prompt = hasDurableCorrection
            ? $"A preserved repair for {stepLabel} was interrupted. Continue that repair without repeating completed work."
            : category == PlanAttentionCategory.AutomaticWorkExhausted && hasCurrentEvidence && !hasAcceptedReview
                ? $"The preserved work for {stepLabel} still needs current verification."
                : actions.Count > 1
                    ? "Choose how to continue from the preserved plan state."
                    : BuildSingleActionPrompt(
                        actions.SingleOrDefault(),
                        stepLabel,
                        PlanRuntimeVerificationPolicy.TryGetAcceptedCandidate(
                            plan, taskId, out _, out _, out _));
        return new PlanRecoveryActionSetPresentation(prompt, actions);
    }

    private static string BuildSingleActionPrompt(
        PlanRecoverySurfaceActionPresentation? action,
        string stepLabel,
        bool hasAcceptedCandidate) => action?.Kind switch
        {
            PlanRecoverySurfaceActionKind.ResumeVerification when hasAcceptedCandidate =>
                $"Independent verification already accepted the preserved {stepLabel} candidate. Finish recording that acceptance and continue; verification and implementation will not repeat.",
            PlanRecoverySurfaceActionKind.ResumeVerification =>
                $"Resume independent verification for the preserved {stepLabel} candidate; implementation will not repeat.",
            PlanRecoverySurfaceActionKind.ResumePlan =>
                $"Resume the preserved plan to start {stepLabel}.",
            PlanRecoverySurfaceActionKind.ContinueWorking =>
                $"Continue {stepLabel} from its preserved repository state.",
            PlanRecoverySurfaceActionKind.AcceptStep =>
                $"Review and explicitly accept the preserved {stepLabel} work to continue.",
            PlanRecoverySurfaceActionKind.RepairReviewInstructions =>
                "Repair the incomplete review instructions before this checkpoint can continue.",
            _ => "The plan remains preserved, but no automatic continuation is currently available.",
        };
}

internal static class PlanRecoveryLifecycleControlPolicy
{
    /// <summary>
    /// A recovery action set owns the user's next decision. Showing the ordinary pause/resume
    /// toolbar beside it creates two controls that mutate different lifecycle layers.
    /// </summary>
    internal static bool ShouldShowOrdinaryControls(
        Plan? plan,
        PlanRecoveryActionSetPresentation? recoveryActions) =>
        plan is null ||
        !PlanRecoveryControlPolicy.HasActionableInterruption(plan) ||
        recoveryActions is null ||
        recoveryActions.Actions.Count == 0;
}

/// <summary>
/// Distinguishes an ordinary amendment checkpoint, which the user can explicitly approve while
/// accepting its reviewed commit, from a human-proof checkpoint whose observations must remain
/// visible and unchecked until the reviewer actually performs them.
/// </summary>
internal static class PlanAmendmentGateAcceptancePolicy
{
    internal const string CombinedApprovalNote =
        "Approved while accepting the reviewed amendment commit.";

    internal static bool CanCombineWithTaskAcceptance(Plan plan, PlanTask task)
    {
        if (string.IsNullOrWhiteSpace(task.AmendmentGateId)) return false;
        var gate = plan.ApprovalGates.FirstOrDefault(candidate =>
            string.Equals(candidate.GateId, task.AmendmentGateId, StringComparison.Ordinal));
        return gate is not null &&
               gate.Status is PlanGateStatus.Pending or PlanGateStatus.AwaitingApproval &&
               gate.ProofRequirements is not { Count: > 0 };
    }

    internal static bool IsLegacyImplicitHumanProofApproval(Plan plan, PlanApprovalGate gate) =>
        gate.Status == PlanGateStatus.Approved &&
        gate.ProofRequirements is { Count: > 0 } &&
        string.Equals(gate.ResolutionNote, CombinedApprovalNote, StringComparison.Ordinal) &&
        plan.Tasks.Any(task =>
            task.Status == PlanTaskStatus.Complete &&
            string.Equals(task.AmendmentGateId, gate.GateId, StringComparison.Ordinal));
}

/// <summary>
/// One recovery decision model shared by the transcript, Inbox, and Plan Viewer. Evidence is
/// investigated through links on the recovery surface; an action never opens a second copy of
/// the same evidence. The separate, explicitly requested assessment action is advisory only.
/// </summary>
internal static class PlanRecoveryActionPresentationBuilder
{
    internal static bool HasDurableTaskCommitEvidence(Plan plan, string taskId)
    {
        var evidence = plan.InterruptionData?.TaskCommitEvidence ??
                       PlanRuntimeVerificationPolicy.BuildCandidateCommitEvidence(plan, taskId);
        return evidence is not null &&
               string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal) &&
               !string.IsNullOrWhiteSpace(evidence.Commit) &&
               !string.IsNullOrWhiteSpace(evidence.BaselineCommit);
    }

    internal static bool HasExactTaskEvidence(
        Plan plan,
        string taskId,
        string? currentHead)
    {
        var evidence = plan.InterruptionData?.TaskCommitEvidence ??
                       PlanRuntimeVerificationPolicy.BuildCandidateCommitEvidence(plan, taskId);
        return evidence is not null &&
               string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal) &&
               !string.IsNullOrWhiteSpace(evidence.Commit) &&
               !string.IsNullOrWhiteSpace(evidence.BaselineCommit) &&
               !string.IsNullOrWhiteSpace(currentHead) &&
               string.Equals(evidence.Commit, currentHead, StringComparison.OrdinalIgnoreCase);
    }

    internal static PlanRecoveryPrimaryActionPresentation Build(
        Plan plan,
        string taskId,
        string? currentHead = null,
        Func<string, string, bool>? isAncestor = null)
    {
        var task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var taskIndex = plan.Tasks.ToList().FindIndex(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var stepLabel = PlanRecoveryPresentationBuilder.FormatStepLabel(
            task?.DisplayStepLabel ?? (taskIndex >= 0 ? (taskIndex + 1).ToString() : null),
            task?.Title ?? task?.Description ?? taskId);
        var evidence = plan.InterruptionData?.TaskCommitEvidence;
        var hasExactTaskEvidence = HasExactTaskEvidence(plan, taskId, currentHead);
        var hasAdvancedSinceEvidence = evidence is not null &&
                                       string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal) &&
                                       !string.IsNullOrWhiteSpace(evidence.Commit) &&
                                       !string.IsNullOrWhiteSpace(currentHead) &&
                                       !string.Equals(evidence.Commit, currentHead, StringComparison.OrdinalIgnoreCase) &&
                                       isAncestor is not null &&
                                       isAncestor(evidence.Commit, currentHead);

        // A worker commit is candidate evidence, not acceptance. When interruption occurred
        // while that candidate was being independently verified, recovery must finish (or
        // recover) the verifier verdict before offering the human a completion shortcut.
        var verificationWasInProgress = task?.Status is
            PlanTaskStatus.VerificationPending or PlanTaskStatus.Verifying;
        if (PlanRuntimeVerificationPolicy.TryGetAcceptedCandidate(
                plan, taskId, out _, out _, out _))
        {
            return new PlanRecoveryPrimaryActionPresentation(
                PlanRecoveryPrimaryActionKind.ResumeVerification,
                $"Finish Accepting {stepLabel}",
                $"Independent verification already accepted the preserved {stepLabel} candidate. " +
                "Finish recording that acceptance and continue without repeating verification or implementation.",
                "resume-verification");
        }

        if (verificationWasInProgress && PlanVerificationRecoveryPolicy.CanResume(plan, taskId))
        {
            return new PlanRecoveryPrimaryActionPresentation(
                PlanRecoveryPrimaryActionKind.ResumeVerification,
                $"Resume Verification for {stepLabel}",
                $"Recover the saved verdict or send the preserved {stepLabel} candidate directly to independent verification. Implementation work will not be repeated, replaced, or reassessed first.",
                "resume-verification");
        }

        if (PlanRevisionReviewPolicy.IsPendingAutomaticRecheck(plan, taskId) &&
            PlanVerificationRecoveryPolicy.CanResume(plan, taskId))
        {
            return new PlanRecoveryPrimaryActionPresentation(
                PlanRecoveryPrimaryActionKind.ResumeVerification,
                $"Recheck {stepLabel} Against Revised Plan",
                $"Review the same completed {stepLabel} work using the revised plan. " +
                "The implementation will not be repeated.",
                "resume-verification");
        }

        var currentReview = PlanRecoveryPresentationBuilder.ResolveCurrentReviewReport(plan, taskId);
        if (task?.Status == PlanTaskStatus.HumanReviewRequired &&
            string.Equals(
                currentReview?.Verdict,
                PlanTaskVerificationVerdict.ReworkRequired,
                StringComparison.Ordinal))
        {
            return new PlanRecoveryPrimaryActionPresentation(
                PlanRecoveryPrimaryActionKind.ContinueWorking,
                PlanRecoveryActionLabels.ContinueWork(stepLabel),
                $"Continue {stepLabel} from the preserved work and address the remaining independently verified issues.",
                "continue-working");
        }

        if (hasExactTaskEvidence)
        {
            if (task is not null &&
                PlanAmendmentGateAcceptancePolicy.CanCombineWithTaskAcceptance(plan, task))
            {
                return new PlanRecoveryPrimaryActionPresentation(
                    PlanRecoveryPrimaryActionKind.ApproveAmendment,
                    plan.IsPaused ? "Approve Amendment" : "Approve Amendment & Continue",
                    plan.IsPaused
                        ? "Accept the host-recorded amendment commit and approve its checkpoint while keeping the plan paused."
                        : "Accept the host-recorded amendment commit shown on this card, approve its checkpoint, and continue. No additional AI assessment runs.",
                    "accept-step-complete");
            }

            return new PlanRecoveryPrimaryActionPresentation(
                PlanRecoveryPrimaryActionKind.AcceptStep,
                PlanReviewActionPresentation.CompleteStepLabel(stepLabel),
                plan.IsPaused
                    ? $"Accept the host-recorded commit, mark only {stepLabel} complete, and keep the plan paused."
                    : $"Accept the host-recorded commit shown on this card, mark only {stepLabel} complete, and continue. No additional AI assessment runs.",
                "accept-step-complete");
        }

        if (hasAdvancedSinceEvidence)
        {
            return new PlanRecoveryPrimaryActionPresentation(
                PlanRecoveryPrimaryActionKind.AcceptUnattributedStep,
                PlanReviewActionPresentation.CompleteStepLabel(stepLabel),
                plan.IsPaused
                    ? $"After reviewing the repository changes, explicitly mark {stepLabel} complete while keeping the plan paused. Commit attribution remains marked as uncertain. Newer commits are on this branch since the recorded task result."
                    : $"After reviewing the repository changes, explicitly mark {stepLabel} complete and continue. Commit attribution remains marked as uncertain. Newer commits are on this branch since the recorded task result.",
                "accept-step-complete");
        }

        if (PlanVerificationRecoveryPolicy.CanResume(plan, taskId))
        {
            return new PlanRecoveryPrimaryActionPresentation(
                PlanRecoveryPrimaryActionKind.ResumeVerification,
                $"Resume Verification for {stepLabel}",
                $"Send the preserved candidate for {stepLabel} directly to independent verification. Implementation work will not be repeated, replaced, or reassessed first.",
                "resume-verification");
        }

        if (RejectedVerifiedNoOpRecoveryPolicy.CanAccept(plan, taskId))
        {
            return new PlanRecoveryPrimaryActionPresentation(
                PlanRecoveryPrimaryActionKind.AcceptRejectedNoOp,
                plan.IsPaused ? $"Accept {stepLabel} as Complete" : $"Accept {stepLabel} as Complete & Continue",
                $"Accept the reported no-op for {stepLabel} after SquadDash confirms the current snapshot, branch ancestry, and worktree state. Intervening commits remain unattributed to this step.",
                "accept-step-complete");
        }

        if (PlanTaskExecutionPolicy.IsVerificationOnly(task))
        {
            return new PlanRecoveryPrimaryActionPresentation(
                PlanRecoveryPrimaryActionKind.RetryVerification,
                "Retry Verification",
                "Run this non-mutating verification step again against the current branch. No implementation task or preliminary repository assessment runs.",
                "continue-working");
        }

        return new PlanRecoveryPrimaryActionPresentation(
            PlanRecoveryPrimaryActionKind.AcceptUnattributedStep,
            PlanReviewActionPresentation.CompleteStepLabel(stepLabel),
            plan.IsPaused
                ? $"After reviewing the repository changes, explicitly mark {stepLabel} complete while keeping the plan paused. Commit attribution remains marked as uncertain."
                : $"After reviewing the repository changes, explicitly mark {stepLabel} complete and continue. Commit attribution remains marked as uncertain.",
            "accept-step-complete");
    }
}

/// <summary>
/// Offers a bounded human override only when SquadDash explicitly rejected a verified-no-op
/// result. The click path still revalidates the current repository snapshot before acceptance.
/// Ordinary failed or inconclusive verification continues to offer retry/replan only.
/// </summary>
internal static class RejectedVerifiedNoOpRecoveryPolicy
{
    internal static bool CanAccept(Plan plan, string taskId) =>
        plan.LifecycleStatus == PlanLifecycleStatus.Interrupted &&
        string.Equals(plan.InterruptionData?.InterruptedTaskId, taskId, StringComparison.Ordinal) &&
        plan.InterruptionData?.AttentionCategory is not PlanAttentionCategory.UncommittedChangesNeedReview and
            not PlanAttentionCategory.RepositoryStateNeedsReview &&
        plan.InterruptionData?.Reason.Contains("verified-no-op", StringComparison.OrdinalIgnoreCase) == true;
}

internal sealed record PlanRecoveryAssessmentCardPresentation(
    string Finding,
    string Recommendation);

internal static class PlanRecoveryAssessmentCardPresentationBuilder
{
    internal static PlanRecoveryAssessmentCardPresentation Build(
        PlanRecoveryDecisionEvidence assessment,
        string stepLabel)
    {
        var classification = assessment.Classification?.Trim().ToLowerInvariant();
        return classification switch
        {
            PlanRecoveryClassification.Complete when string.Equals(
                assessment.CompletionKind,
                DecomposeStepCompletionKind.VerifiedNoOp,
                StringComparison.Ordinal) => new(
                $"AI found that {stepLabel} was already satisfied at the inspected snapshot. {assessment.Summary}",
                $"Recommendation: review the no-op evidence, then accept {stepLabel} as already satisfied if it matches your intent."),
            PlanRecoveryClassification.Complete => new(
                $"AI found that {stepLabel} appears complete. {assessment.Summary}",
                $"Recommendation: review the evidence, then mark {stepLabel} complete if it matches your intent."),
            PlanRecoveryClassification.Partial => new(
                $"AI found partial work for {stepLabel}. {assessment.Summary}",
                $"Recommendation: continue working on {stepLabel} using the remaining-work findings below."),
            PlanRecoveryClassification.NotStarted => new(
                $"AI did not find work satisfying {stepLabel}. {assessment.Summary}",
                $"Recommendation: continue working on {stepLabel}."),
            _ => new(
                $"AI could not confidently determine whether {stepLabel} is complete. {assessment.Summary}",
                $"Recommendation: review the repository evidence before deciding whether to complete or continue {stepLabel}."),
        };
    }
}

/// <summary>
/// Separates accepting committed recovery evidence from preparing future execution. A human hold
/// may accept the reviewed step in any worktree state because Resume owns the later safety check.
/// </summary>
internal static class PlanRecoveryAcceptancePolicy
{
    internal static bool RequiresCleanWorktreeBeforeAcceptance(Plan plan) => !plan.IsPaused;

    internal static bool ShouldAdvanceAfterAcceptance(Plan plan) => !plan.IsPaused;

    internal static PlanInterruptionData CreateAcceptedWorkContinuation(
        PlanInterruptionData? previous,
        string completedTaskId,
        string? nextTaskId,
        string terminalCommit,
        IReadOnlyList<string> changedPaths,
        string rangeLabel) => new(
            PlanRecoveryResumePolicy.BuildAcceptedWorkContinuationReason(
                $"Preserved work for {completedTaskId} was adopted as {rangeLabel}."),
            PlanRecoveryState.PendingRecovery,
            previous?.LoopIteration ?? 0,
            InterruptedTaskId: nextTaskId,
            LastCompletedTaskId: completedTaskId,
            LastCommit: terminalCommit,
            AffectedPaths: changedPaths,
            PartialWorkEvidence: $"Human-accepted commit range {rangeLabel}");
}

/// <summary>
/// Identifies the narrow case where an inconclusive automated verification can be resolved by
/// the task's already-approved human-only proof checkpoint. Explicit rework findings never enter
/// this path, and ambiguous/multi-gate boundaries remain separate.
/// </summary>
internal static class PlanHumanReviewGatePolicy
{
    internal static IReadOnlyList<PlanApprovalGate> FindWorkflowGates(
        Plan plan, string taskId, bool allowPendingReviewSiblings = false)
    {
        var candidates = FindWorkflowCandidates(
            plan, taskId, allowPendingReviewSiblings);
        if (candidates.Count == 0) return [];

        return candidates.Where(gate => (gate.DependsOnGateIds ?? []).All(dependencyId =>
            plan.ApprovalGates.Any(candidate =>
                string.Equals(candidate.GateId, dependencyId, StringComparison.Ordinal) &&
                candidate.Status is PlanGateStatus.Approved or PlanGateStatus.Skipped))).ToArray();
    }

    internal static IReadOnlyList<PlanApprovalGate> FindCombinableGates(
        Plan plan, string taskId, bool allowPendingReviewSiblings = false)
    {
        var candidates = FindWorkflowCandidates(
            plan, taskId, allowPendingReviewSiblings);
        var currentPhase = FindWorkflowGates(plan, taskId, allowPendingReviewSiblings);
        // Completing the reviewed task may absorb the current checkpoints only when no later
        // checkpoint for that task remains. Earlier phases approve their gates but leave the task
        // in human-review-required state for the next phase.
        return candidates.Count > 0 && currentPhase.Count == candidates.Count
            ? currentPhase
            : [];
    }

    internal static IReadOnlyList<PlanApprovalGate> FindWorkflowCandidates(
        Plan plan, string taskId, bool allowPendingReviewSiblings)
    {
        var task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        if (task?.Status != PlanTaskStatus.HumanReviewRequired)
            return [];

        var candidates = plan.ApprovalGates.Where(gate =>
            gate.Status is PlanGateStatus.Pending or PlanGateStatus.AwaitingApproval &&
            gate.AfterTaskIds.Contains(taskId, StringComparer.Ordinal) &&
            gate.AfterTaskIds.All(afterTaskId =>
                string.Equals(afterTaskId, taskId, StringComparison.Ordinal) ||
                plan.Tasks.Any(candidate =>
                    string.Equals(candidate.TaskId, afterTaskId, StringComparison.Ordinal) &&
                    (candidate.Status is PlanTaskStatus.Complete or PlanTaskStatus.Superseded ||
                     allowPendingReviewSiblings && candidate.Status == PlanTaskStatus.HumanReviewRequired))) &&
            gate.BeforeTaskIds.All(beforeTaskId => plan.Tasks.Any(candidate =>
                string.Equals(candidate.TaskId, beforeTaskId, StringComparison.Ordinal) &&
                candidate.Status == PlanTaskStatus.Pending)) &&
            ((gate.ProofRequirements is { Count: > 0 } &&
              gate.ProofRequirements.All(requirement =>
                  PlanProofCapabilityPolicy.IsHumanOnly(requirement.ProofType))) ||
             (gate.ProofRequirements is not { Count: > 0 } &&
              !string.IsNullOrWhiteSpace(PlanProofCapabilityPolicy.ResolveHumanQuestion(gate))))).ToArray();

        return candidates;
    }
}

/// <summary>
/// Converts durable recovery provenance into calm, state-specific user language. It never infers
/// task ownership from commit timestamps, authors, or a coincidental position in branch history.
/// </summary>
internal static class PlanRecoveryPresentationBuilder
{
    internal const string AssessmentStoppedMessage = "Assessment finished — plan still stopped.";

    internal static string BuildCommittedReviewLabel(
        string stepLabel,
        string? baselineCommit,
        string? terminalCommit) =>
        $"View committed changes ({BaselineLabel(baselineCommit)} → {TerminalLabel(terminalCommit)})";

    internal static string CommittedReviewHint(
        string stepLabel,
        string? baselineCommit,
        string? terminalCommit) =>
        $"Open the local change viewer for {stepLabel}, comparing {BaselineLabel(baselineCommit)} → {TerminalLabel(terminalCommit)}. Reviewing does not change the plan.";

    internal static string BuildUnattributedReviewLabel(string stepLabel, string? baselineCommit = null) =>
        string.IsNullOrWhiteSpace(baselineCommit)
            ? $"View workspace changes for {stepLabel}"
            : $"View workspace changes ({ShortSha(baselineCommit)} → workspace)";

    internal static string UnattributedReviewHint(string stepLabel, string? baselineCommit = null) =>
        string.IsNullOrWhiteSpace(baselineCommit)
            ? $"Open workspace changes associated with {stepLabel}. Exact task attribution is unavailable; reviewing does not change plan state."
            : $"Open workspace changes compared with recorded baseline {ShortSha(baselineCommit)}. SquadDash could not attribute every change to {stepLabel}; reviewing does not change plan state.";

    private static string ShortSha(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? "unknown"
            : value.Length > 7 ? value[..7] : value;

    private static string BaselineLabel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "baseline unavailable" : ShortSha(value);

    private static string TerminalLabel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "current commit unavailable" : ShortSha(value);

    internal static bool ShouldShowGenericReason(PlanRecoveryDecisionEvidence? assessment) =>
        assessment is null;

    internal static string FormatStepLabel(string? displayStepLabel, string? fallbackTitle)
    {
        var label = !string.IsNullOrWhiteSpace(displayStepLabel)
            ? displayStepLabel.Trim()
            : !string.IsNullOrWhiteSpace(fallbackTitle)
                ? fallbackTitle.Trim()
                : "Step";
        return char.IsDigit(label[0])
            ? $"Step {label}"
            : label;
    }

    internal static IReadOnlyList<PlanEvidenceCommit> ResolveTaskEvidence(Plan plan, PlanTask task)
    {
        if (task.Commits is { Count: > 0 }) return task.Commits;
        if (!string.IsNullOrWhiteSpace(task.Commit))
            return [new PlanEvidenceCommit(
                task.Commit, PlanRecoveryCommitRelation.Task, "Accepted terminal commit for this step.")];

        var interruption = plan.InterruptionData;
        if (string.Equals(interruption?.InterruptedTaskId, task.TaskId, StringComparison.Ordinal) &&
            interruption?.RecoveryAssessment?.Commits is { Count: > 0 } recoveryCommits)
            return recoveryCommits;

        return [];
    }

    internal static string BuildStatusMessage(bool hasCommittedWork) =>
        hasCommittedWork
            ? "Plan execution stopped unexpectedly after producing committed work. Recovery is available."
            : "Plan execution stopped unexpectedly. Recovery is available.";

    internal static string SummarizeReason(string? reason)
    {
        var normalized = string.IsNullOrWhiteSpace(reason)
            ? "SquadDash could not determine why execution stopped."
            : reason.Trim();

        if (normalized.Contains("Missing verification result", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("Missing scrutiny result", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("could not produce a trustworthy structured verdict", StringComparison.OrdinalIgnoreCase))
        {
            return PlanAutomatedReviewInterruptionPolicy.AttentionSummary;
        }

        if (normalized.Contains("launched more than one generic primary worker", StringComparison.OrdinalIgnoreCase))
        {
            return "An earlier SquadDash build stopped after observing an additional helper worker. " +
                   "The completed primary worker's commit was preserved, and additional helpers are now advisory rather than fatal.";
        }

        if (normalized.Contains("evaluatedCommit and noOpEvidence are only valid", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("noOpEvidence is only valid for a verified-no-op", StringComparison.OrdinalIgnoreCase))
        {
            return "The task returned both changed-code details and details meant for a no-changes-needed result. " +
                   "SquadDash preserved the source changes but could not safely record the step as complete.";
        }

        return FormatProtocolIdentifiers(normalized);
    }

    internal static string FormatProtocolIdentifiers(string text) =>
        System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?<![`A-Za-z0-9_])([A-Z][A-Z0-9]*(?:_[A-Z0-9]+){2,})(?![`A-Za-z0-9_])",
            "`$1`",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string? BuildCompactTestSummary(DecomposeStepVerification? verification)
    {
        if (verification is null) return null;

        var label = verification.Command?.Contains("build", StringComparison.OrdinalIgnoreCase) == true
            ? "Build"
            : verification.Command?.Contains("--filter", StringComparison.OrdinalIgnoreCase) == true
                ? "Focused tests"
                : "Tests";
        var summary = verification.Summary?.Trim().TrimEnd('.');
        if (string.Equals(verification.Status, "passed", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(summary)
                ? $"{label} passed."
                : $"{label}: {summary}.";

        return string.IsNullOrWhiteSpace(summary)
            ? $"{label}: {verification.Status}."
            : $"{label}: {summary}.";
    }

    internal static PlanHumanReviewCardPresentation? BuildHumanReviewCard(
        Plan plan,
        string taskId)
    {
        if (PlanAutomatedReviewInterruptionPolicy.IsMatch(plan))
            return null;

        var task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var report = ResolveCurrentReviewReport(plan, taskId);
        var previousReport = report is null ? ResolveHistoricalReviewReport(plan, taskId) : null;
        if (task?.Status != PlanTaskStatus.HumanReviewRequired &&
            report?.Verdict != PlanTaskVerificationVerdict.HumanReviewRequired &&
            previousReport is null)
            return null;

        var workflow = PlanHumanReviewWorkflowResolver.Resolve(plan, taskId);
        var matchingGates = plan.ApprovalGates.Where(candidate =>
            candidate.Status is PlanGateStatus.Pending or PlanGateStatus.AwaitingApproval &&
            candidate.AfterTaskIds.Contains(taskId, StringComparer.Ordinal)).ToArray();
        var question = workflow?.Question ?? (matchingGates.Length == 1
            ? PlanProofCapabilityPolicy.ResolveHumanQuestion(matchingGates[0])
            : null);
        var bullets = new List<PlanHumanReviewAnalysisItem>();
        var isReworkRequired = string.Equals(
            report?.Verdict,
            PlanTaskVerificationVerdict.ReworkRequired,
            StringComparison.Ordinal);
        if (report is not null && !isReworkRequired)
        {
            var inconclusiveReview = string.Equals(
                report.Verdict,
                PlanTaskVerificationVerdict.HumanReviewRequired,
                StringComparison.Ordinal);
            bullets.AddRange(SplitAnalysisSentences(report.Summary).Select(text =>
                new PlanHumanReviewAnalysisItem(
                    HumanizePlanText(plan, text),
                    ClassifyAnalysisSentence(text, inconclusiveReview))));
            foreach (var missing in report.MissingOrOverstatedWork)
                if (!string.IsNullOrWhiteSpace(missing)) bullets.Add(new PlanHumanReviewAnalysisItem(
                    HumanizePlanText(plan, missing.Trim()),
                    inconclusiveReview
                        ? PlanHumanReviewAnalysisSeverity.Warning
                        : ClassifyAnalysisSentence(missing)));
            bullets.AddRange(SplitAnalysisSentences(report.TestAssessment).Select(text =>
                new PlanHumanReviewAnalysisItem(
                    HumanizePlanText(plan, text),
                    ClassifyAnalysisSentence(text, inconclusiveReview))));
        }
        if (report is null && previousReport is null)
            bullets.Add(new PlanHumanReviewAnalysisItem(
                HumanizePlanText(plan, SummarizeReason(plan.InterruptionData?.Reason)),
                PlanHumanReviewAnalysisSeverity.Warning));

        var distinct = new List<PlanHumanReviewAnalysisItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bullet in bullets)
        {
            var normalized = string.Join(' ', bullet.Text.Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).TrimEnd('.', '!', '?');
            if (normalized.Length == 0 || !seen.Add(normalized)) continue;
            distinct.Add(bullet with { Text = bullet.Text.Trim() });
        }

        PlanPreviousReviewPresentation? previousReview = null;
        var currentCommit = ResolveDisplayedCommit(plan, taskId);
        if (previousReport is not null && !string.IsNullOrWhiteSpace(currentCommit))
        {
            var previousItems = BuildReviewAnalysisItems(plan, previousReport);
            previousReview = new PlanPreviousReviewPresentation(
                previousReport.EvaluatedCommit,
                currentCommit,
                previousItems);
        }

        var brief = report?.HumanReview;
        var stepLabel = FormatStepLabel(task?.DisplayStepLabel, task?.Title ?? taskId);
        var reworkSummary = isReworkRequired && report is not null && task is not null
            ? PlanReviewSummaryPresentationBuilder.Build(task, report, stepLabel)
            : null;
        return new PlanHumanReviewCardPresentation(
            brief?.Headline ?? (workflow is { TotalPhases: > 1 }
                ? workflow.Title
                : "Review Required"),
            question,
            reworkSummary?.RemainingIssues ?? distinct,
            previousReview,
            reworkSummary?.Situation ?? brief?.Situation,
            reworkSummary?.Impact ?? brief?.Impact,
            reworkSummary?.Recommendation ?? brief?.Recommendation,
            brief?.AlternativeGuidance,
            brief?.RecommendedAction,
            workflow is { HasActionableInstructions: false }
                ? workflow.InstructionProblem
                : null);
    }

    internal static string? BuildReviewProvenanceNotice(Plan plan, string taskId)
    {
        var commit = ResolveDisplayedCommit(plan, taskId);
        if (string.IsNullOrWhiteSpace(commit)) return null;
        if (ResolveCurrentReviewReport(plan, taskId) is not null) return null;
        var report = ResolveHistoricalReviewReport(plan, taskId);
        if (report is null) return null;
        var reportCommit = report.EvaluatedCommit;
        var source = string.IsNullOrWhiteSpace(reportCommit) ? "an unknown earlier commit" : $"commit {reportCommit}";
        return $"A previous review reflects {source}; current evidence is commit {commit}. " +
               "The earlier conclusions are kept separate because they do not verify the current commit.";
    }

    private static string? ResolveDisplayedCommit(Plan plan, string taskId) =>
        plan.InterruptionData?.TaskCommitEvidence is { } evidence &&
        string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal)
            ? evidence.Commit
            : plan.Tasks.FirstOrDefault(task =>
                string.Equals(task.TaskId, taskId, StringComparison.Ordinal))?.Handoff?.Commit;

    internal static PlanTaskVerificationReport? ResolveCurrentReviewReport(Plan plan, string taskId)
    {
        var history = plan.Tasks.FirstOrDefault(task =>
            string.Equals(task.TaskId, taskId, StringComparison.Ordinal))?.VerificationHistory;
        var commit = ResolveDisplayedCommit(plan, taskId);
        if (string.IsNullOrWhiteSpace(commit))
            return history?.LastOrDefault();
        return history?.LastOrDefault(report =>
            string.Equals(report.EvaluatedCommit, commit, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool HasCurrentAcceptedReview(Plan plan, string taskId) =>
        string.Equals(
            ResolveCurrentReviewReport(plan, taskId)?.Verdict,
            PlanTaskVerificationVerdict.Accepted,
            StringComparison.Ordinal);

    private static PlanTaskVerificationReport? ResolveHistoricalReviewReport(Plan plan, string taskId)
    {
        var currentCommit = ResolveDisplayedCommit(plan, taskId);
        return plan.Tasks.FirstOrDefault(task =>
                string.Equals(task.TaskId, taskId, StringComparison.Ordinal))?
            .VerificationHistory?
            .LastOrDefault(report =>
                !string.Equals(report.EvaluatedCommit, currentCommit, StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<PlanHumanReviewAnalysisItem> BuildReviewAnalysisItems(
        Plan plan,
        PlanTaskVerificationReport report)
    {
        var inconclusive = string.Equals(
            report.Verdict,
            PlanTaskVerificationVerdict.HumanReviewRequired,
            StringComparison.Ordinal);
        var items = new List<PlanHumanReviewAnalysisItem>();
        items.AddRange(SplitAnalysisSentences(report.Summary).Select(text =>
            new PlanHumanReviewAnalysisItem(
                HumanizePlanText(plan, text),
                ClassifyAnalysisSentence(text, inconclusive))));
        items.AddRange(report.MissingOrOverstatedWork
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => new PlanHumanReviewAnalysisItem(
                HumanizePlanText(plan, text.Trim()),
                PlanHumanReviewAnalysisSeverity.Warning)));
        items.AddRange(SplitAnalysisSentences(report.TestAssessment).Select(text =>
            new PlanHumanReviewAnalysisItem(
                HumanizePlanText(plan, text),
                ClassifyAnalysisSentence(text, inconclusive))));
        return items;
    }

    internal static string HumanizePlanText(Plan plan, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text ?? string.Empty;

        var result = text;
        if (result.Contains(
                "pending runtime effect 'run-workspace-preflight'",
                StringComparison.OrdinalIgnoreCase))
        {
            return "SquadDash was interrupted while checking that the plan branch and workspace were ready. " +
                   "The check can be resumed without repeating completed step work.";
        }
        foreach (var task in plan.Tasks.OrderByDescending(candidate => candidate.TaskId.Length))
        {
            var stepLabel = FormatStepLabel(task.DisplayStepLabel, task.Title ?? task.Description);
            result = result.Replace($"Task {task.TaskId}", stepLabel, StringComparison.Ordinal);
            result = result.Replace($"task {task.TaskId}", stepLabel, StringComparison.Ordinal);
            result = ReplaceReference(result, task.TaskId, stepLabel);

            var rawLabel = task.DisplayStepLabel?.Trim();
            if (string.IsNullOrWhiteSpace(rawLabel) ||
                !char.IsDigit(rawLabel[0]) ||
                rawLabel.All(char.IsDigit))
                continue;

            var position = 0;
            while ((position = FindReference(result, rawLabel, position)) >= 0)
            {
                var alreadyPrefixed = position >= 5 &&
                    string.Equals(result[(position - 5)..position], "Step ", StringComparison.OrdinalIgnoreCase);
                if (alreadyPrefixed)
                {
                    position += rawLabel.Length;
                    continue;
                }

                result = result[..position] + "Step " + result[position..];
                position += 5 + rawLabel.Length;
            }
        }

        return result;

        static string ReplaceReference(string value, string reference, string replacement)
        {
            var position = 0;
            while ((position = FindReference(value, reference, position)) >= 0)
            {
                value = value[..position] + replacement + value[(position + reference.Length)..];
                position += replacement.Length;
            }
            return value;
        }

        static int FindReference(string value, string reference, int startIndex)
        {
            var position = startIndex;
            while ((position = value.IndexOf(reference, position, StringComparison.Ordinal)) >= 0)
            {
                var beforeIsIdentifier = position > 0 && char.IsLetterOrDigit(value[position - 1]);
                var after = position + reference.Length;
                var afterIsIdentifier = after < value.Length && char.IsLetterOrDigit(value[after]);
                if (!beforeIsIdentifier && !afterIsIdentifier)
                    return position;
                position += reference.Length;
            }
            return -1;
        }
    }

    private static PlanHumanReviewAnalysisSeverity ClassifyAnalysisSentence(
        string text,
        bool inconclusiveReview = false)
    {
        if (text.Contains("passes", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("passed", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("supported", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("succeeded", StringComparison.OrdinalIgnoreCase))
            return PlanHumanReviewAnalysisSeverity.Information;
        if (text.Contains("human observation", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("human review", StringComparison.OrdinalIgnoreCase) ||
            inconclusiveReview)
            return PlanHumanReviewAnalysisSeverity.Warning;
        return PlanHumanReviewAnalysisSeverity.Error;
    }

    internal static IReadOnlyList<string> SplitAnalysisSentences(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var normalized = string.Join(' ', text.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return System.Text.RegularExpressions.Regex.Split(
                normalized,
                @"(?<=[.!?])\s+(?=[`*_]*[A-Z0-9])",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            .Where(sentence => !string.IsNullOrWhiteSpace(sentence))
            .Select(sentence => sentence.Trim())
            .ToArray();
    }

    internal static PlanRecoveryPresentation Build(Plan plan, string taskId, bool hasPreservedWork)
    {
        var task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var taskIndex = plan.Tasks.ToList().FindIndex(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var stepLabel = FormatStepLabel(
            task?.DisplayStepLabel ?? (taskIndex >= 0 ? (taskIndex + 1).ToString() : null),
            task?.Title ?? task?.Description ?? taskId);
        var evidence = plan.InterruptionData?.TaskCommitEvidence;
        if (evidence is not null &&
            string.Equals(evidence.TaskId, taskId, StringComparison.Ordinal))
        {
            if (PlanAutomatedReviewInterruptionPolicy.IsMatch(plan))
            {
                return new PlanRecoveryPresentation(
                    "Automated Review Incomplete",
                    "SquadDash preserved the step's work after automated review could not provide the decision needed to continue.",
                    evidence,
                    "Recover the saved verdict when available; otherwise retry automated review.",
                    "Continue Automated Review",
                    RetryIsWarning: false);
            }

            var amendmentTask = plan.Tasks.FirstOrDefault(task =>
                string.Equals(task.TaskId, taskId, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(task.AmendmentGateId));
            var isAmendment = amendmentTask is not null;
            var combinesAmendmentGate = amendmentTask is not null &&
                PlanAmendmentGateAcceptancePolicy.CanCombineWithTaskAcceptance(plan, amendmentTask);
            return new PlanRecoveryPresentation(
                isAmendment
                    ? "Amendment Stopped After Producing Committed Work"
                    : "Task Stopped After Producing Committed Work",
                isAmendment
                    ? "SquadDash captured a host-validated amendment commit before execution stopped."
                    : "SquadDash captured a host-validated commit from this task before execution stopped.",
                evidence,
                combinesAmendmentGate
                    ? "Use the commit link above to investigate. Approve the amendment if it satisfies the requested change."
                    : isAmendment
                        ? "Review the commit if needed, then accept the amendment task; its human-proof checkpoint will open separately."
                    : "Review the commit if needed, then accept the step, continue working on it, or revise the remaining plan.",
                "Retry Task Anyway…",
                RetryIsWarning: true);
        }

        if (hasPreservedWork)
        {
            return new PlanRecoveryPresentation(
                "Task Stopped With Preserved Work",
                "SquadDash preserved the task's uncommitted files and will verify that they have not changed before continuing.",
                CommitEvidence: null,
                "Recommended: resume from the uncommitted files so the task agent can finish and commit them rather than starting over.",
                PlanPreflightRecoveryContent.ContinueFromUncommittedFilesLabel(stepLabel),
                RetryIsWarning: true);
        }

        return new PlanRecoveryPresentation(
            "SquadDash Could Not Confirm Whether This Task Finished",
            "The application stopped before the task result was recorded. The repository has changed since the task began, but those changes may include unrelated work.",
            CommitEvidence: null,
            $"Recommended: review the current work, then decide whether to mark {stepLabel} complete or continue working on it.",
            "Retry Task Anyway…",
            RetryIsWarning: true);
    }
}
