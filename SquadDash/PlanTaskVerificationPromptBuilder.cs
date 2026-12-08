using System.Text;
using System.Text.Json;

namespace SquadDash;

internal static class PlanTaskVerificationPromptBuilder
{
    internal static string Build(
        Plan plan,
        PlanTask task,
        DecomposeStepResult candidate,
        string baselineCommit,
        IReadOnlyList<string> changedFiles,
        string diffSummary)
    {
        var builder = new StringBuilder();
        builder.AppendLine("This verification must be performed by the roster `fact-checker` utility agent.");
        builder.AppendLine("You are the coordinator, not the verifier. Call the host-provided `delegate_roster_agent` tool exactly once with " +
                           "`agent_handle` set to `fact-checker`, and pass the complete verification assignment and required result schema in `prompt`. " +
                           "That host-owned route applies the configured Fact Checker identity, charter, history, and model profile (for example, `Verity Cross`). " +
                           "Do not use the generic `task` tool or create a temporary agent named Fact Checker. " +
                           "Do not perform the verification yourself or substitute the implementation agent, a generic reviewer, or prose-only findings.");
        builder.AppendLine("Copy the complete host-provided result schema, including identity fields and array element types, verbatim into the fact-checker assignment. " +
                           "After the fact-checker returns, relay its PLAN_TASK_VERIFICATION_JSON result exactly as the only top-level result. " +
                           "If it cannot establish a claim without human observation, it must use `human-review-required`; it must never simulate or imply a human observation.");
        builder.AppendLine(PlanDelegationRequestContext.Build(
            plan.PlanId,
            plan.Revision,
            task.TaskId,
            "verification",
            candidate.ExecutionAttemptId,
            plan.Branch));
        builder.AppendLine();
        builder.AppendLine("Independently verify the candidate task result below. Do not modify the repository.");
        var taskIndex = plan.Tasks.ToList().FindIndex(candidate =>
            string.Equals(candidate.TaskId, task.TaskId, StringComparison.Ordinal));
        var stepLabel = PlanRecoveryPresentationBuilder.FormatStepLabel(
            task.DisplayStepLabel ?? (taskIndex >= 0 ? (taskIndex + 1).ToString() : null),
            task.Title ?? task.TaskId);
        builder.AppendLine($"User-facing identity: `{stepLabel}` — {task.Title ?? task.TaskId}. In narrative commentary and the verification summary, call this `{stepLabel}` or use its title. Use the exact task ID `{task.TaskId}` only in structured fields and technical diagnostics; never abbreviate it as `task006` or present its numeric suffix as the Step number.");
        AppendVerificationLevelInstructions(builder, task);
        builder.AppendLine("Your job is to find missing or overstated work, unsupported claims, disconnected production wiring, " +
                           "and tests that pass without proving the behavior requested by the task.");
        if (task.ContractExamples is { Count: > 0 })
            builder.AppendLine("For deterministic contract examples with an appropriate automated test seam, assess whether focused coverage exercises their input and expected behavior. Do not demand one test per example or treat human-only, environment-specific, nondeterministic, or explanatory examples as automatable.");
        builder.AppendLine();
        builder.AppendLine(PlanExecutionContextBuilder.Build(plan, task));
        builder.AppendLine();
        builder.AppendLine("## Candidate handoff");
        builder.AppendLine(JsonSerializer.Serialize(candidate));
        builder.AppendLine();
        builder.AppendLine($"Host-recorded baseline: `{baselineCommit}`");
        if (candidate.IsVerifiedNoOp)
        {
            builder.AppendLine($"Evaluated current snapshot: `{candidate.EvaluatedCommit}`");
            builder.AppendLine("Candidate completion kind: `verified-no-op` (no task commit is claimed or expected).");
        }
        else
        {
            builder.AppendLine($"Candidate commit: `{candidate.Commit}`");
        }
        builder.AppendLine($"The only valid verdict is for the current verification target `{candidate.VerificationTargetCommit}`. " +
                           "Do not reuse or return a verdict for an earlier candidate, even when it belongs to the same plan attempt.");
        builder.AppendLine("Host-recorded changed files:");
        foreach (var file in changedFiles) builder.AppendLine($"- `{file}`");
        builder.AppendLine("Host-recorded diff summary:");
        builder.AppendLine(diffSummary);
        builder.AppendLine();
        if (candidate.IsVerifiedNoOp)
        {
            builder.AppendLine("The empty task diff is expected and is not proof of completion. Inspect the repository state at the evaluated " +
                               "snapshot, every location named in `noOpEvidence`, relevant production call sites, and tests. Independently prove " +
                               "that every current-task requirement was already satisfied at the evaluated snapshot. Treat the worker's summary and " +
                               "no-op evidence as claims, not proof. Reject the no-op claim when any task-owned implementation or verification " +
                               "is still missing; provide the bounded work needed so the automatic-correction policy can correct it.");
        }
        else
        {
            builder.AppendLine("Inspect the actual commit, diff, production call sites, and tests. A helper or test is not production integration " +
                               "unless the running path consumes it. Treat the worker summary as a claim, not evidence. Compare the task contract " +
                               "with the host-recorded baseline sufficiently to identify when the same behavior and proof already existed before " +
                               "the candidate commit. This is an efficiency review, not a new acceptance gate: record a clearly redundant but " +
                               "safe, compatible addition in the verification summary or test assessment, and accept it when the resulting code " +
                               "still satisfies every task requirement and every material candidate claim is supported. Do not request rework, " +
                               "return human-review-required, or consume one of the task's bounded automatic corrections solely because verified-no-op would have " +
                               "been a cleaner result. Require intervention only for a concrete defect, unsupported material claim, or missing " +
                               "task-owned requirement under the existing verdict rules.");
        }
        builder.AppendLine("Treat every explicit current-task requirement as binding. Do not waive missing work merely because a later task " +
                           "might address it. A worker-created deferral of work otherwise owned by the current task is legitimate only when the " +
                           "candidate handoff declares it in `deferredWork`, names one or more downstream owner task IDs, and the approved " +
                           "contracts of those tasks clearly own the deferred work. A task that merely consumes, approves, packages, or promotes " +
                           "the result is not an execution owner. Require rework only when repository and plan evidence definitively establish " +
                           "a bounded omission owned by the current task. If ownership or intent remains uncertain and that uncertainty prevents " +
                           "a decision about the current task, report `human-review-required` instead of inventing rework. If every current-task " +
                           "requirement and claim is supported and the concern is solely about ownership or quality of a future plan revision, " +
                           "accept the current task and preserve the concern in `outOfScopeObservations`; do not block this step.");
        builder.AppendLine("Distinguish worker-created deferral from plan-authored downstream integration. If the approved current task describes " +
                           "an interface or service and explicitly names a later approved task as its production consumer, that later wiring is " +
                           "already owned by the plan and does not belong in the current handoff's `deferredWork`. Verify the current contract and " +
                           "interface now; verify the named consumer when its owning task runs. Mark the current handoff overstated only if it claims " +
                           "that future consumer is already wired when repository evidence shows it is not.");
        AppendDownstreamContracts(builder, plan, task);
        AppendPreviousFindingIdentities(builder, task);
        builder.AppendLine();
        builder.AppendLine("Return exactly one result using the complete wire example below. The literal " +
                           $"`{PlanTaskVerificationResultParser.Marker}` line is required; do not omit it, rename it, or use it only as explanatory prose. " +
                           "`missingOrOverstatedWork` is mandatory even when empty. " +
                           "Use `accepted` only when every material claim is supported. Use `rework-required` for a clear, bounded correction. " +
                           "Use `human-review-required` only when missing human observation or ambiguity prevents a decision about the current " +
                           "task. For that verdict, author the required `humanReview` operator brief in plain language. Do not make the host " +
                           "infer a recommendation from keywords or findings.");
        AppendVerdictRules(builder);
        AppendSchema(builder, plan, task, candidate);
        return builder.ToString();
    }

    private static void AppendDownstreamContracts(StringBuilder builder, Plan plan, PlanTask task)
    {
        var descendants = GetDescendants(plan, task.TaskId);
        builder.AppendLine();
        builder.AppendLine("## Approved downstream task contracts eligible to own declared deferrals");
        if (descendants.Count == 0)
        {
            builder.AppendLine("None. This task cannot defer any requirement.");
            return;
        }

        foreach (var descendant in descendants)
        {
            builder.AppendLine($"- `{descendant.TaskId}` — {descendant.Title ?? descendant.TaskId}");
            builder.AppendLine($"  {descendant.Description}");
        }
    }

    private static IReadOnlyList<PlanTask> GetDescendants(Plan plan, string taskId)
    {
        var descendants = new HashSet<string>(StringComparer.Ordinal);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var candidate in plan.Tasks)
            {
                if (descendants.Contains(candidate.TaskId)) continue;
                if (!candidate.DependsOn.Contains(taskId, StringComparer.Ordinal) &&
                    !candidate.DependsOn.Any(descendants.Contains))
                    continue;
                descendants.Add(candidate.TaskId);
                changed = true;
            }
        }

        return plan.Tasks.Where(candidate => descendants.Contains(candidate.TaskId)).ToArray();
    }

    private static void AppendPreviousFindingIdentities(StringBuilder builder, PlanTask task)
    {
        var previous = task.VerificationHistory?.LastOrDefault();
        if (previous?.ClaimFindings is not { Count: > 0 }) return;

        builder.AppendLine();
        builder.AppendLine("## Previous independent-review finding identities");
        builder.AppendLine("Reuse the same `findingId` when a finding evaluates the same claim or issue. " +
                           "Mark a corrected finding `supported`; do not silently drop it. Use a new stable ID only for a genuinely new finding.");
        foreach (var finding in previous.ClaimFindings)
        {
            if (string.IsNullOrWhiteSpace(finding.Claim)) continue;
            builder.AppendLine($"- `{PlanTaskVerificationFindingIdentity.Resolve(finding)}` " +
                               $"({finding.Disposition}): {finding.Claim.Trim()}");
        }
    }

    internal static string BuildEnvelopeRepair(
        Plan plan,
        PlanTask task,
        DecomposeStepResult candidate,
        string? priorFindings = null,
        string? validationError = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Your verification completed, but SquadDash could not accept the structured result.");
        if (!string.IsNullOrWhiteSpace(validationError))
            builder.AppendLine($"Exact validation error: {validationError.Trim()}");
        builder.AppendLine($"The required current verification target is `{candidate.VerificationTargetCommit}`. " +
                           "Do not reuse or return a verdict for an earlier candidate, and do not relabel an earlier verdict as current.");
        builder.AppendLine("The completed verification must be the spawned `fact-checker` utility agent's result. Do not replace it with the coordinator's own assessment.");
        builder.AppendLine("Do not inspect files again, run tools, modify the repository, or launch workers.");
        builder.AppendLine("Convert the findings already reached into the required result. Do not omit, soften, or reinterpret a discrepancy.");
        if (!string.IsNullOrWhiteSpace(priorFindings))
        {
            builder.AppendLine();
            builder.AppendLine("## Findings from the completed verification pass");
            builder.AppendLine(priorFindings.Length <= 6000
                ? priorFindings.Trim()
                : priorFindings[^6000..].Trim());
        }
        builder.AppendLine();
        builder.AppendLine($"Return only the complete marked payload shown below, beginning with the literal `{PlanTaskVerificationResultParser.Marker}` line. Do not omit or rename that marker. Do not add prose before or after it.");
        AppendVerdictRules(builder);
        AppendPreviousFindingIdentities(builder, task);
        AppendSchema(builder, plan, task, candidate);
        return builder.ToString();
    }

    internal static string BuildMissingResultRecovery(
        Plan plan,
        PlanTask task,
        DecomposeStepResult candidate,
        string? validationError = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine("The independent verification turn completed, but its structured verdict was not delivered to SquadDash.");
        if (!string.IsNullOrWhiteSpace(validationError))
            builder.AppendLine($"Exact delivery error: {validationError.Trim()}");
        builder.AppendLine("This is transport recovery, not another repository review. Do not call a delegation tool, inspect files, run tests, modify the repository, or repeat verification work.");
        builder.AppendLine($"The required current verification target is `{candidate.VerificationTargetCommit}`. " +
                           "Do not return a saved verdict for any earlier candidate. If the completed conclusion evaluated a different commit, " +
                           "it is not a recoverable result for this request and must not be relabeled as current.");
        builder.AppendLine("Use only already-completed fact-checker or tool output present in this coordinator conversation. " +
                           "If it contains a verdict for the exact required target, relay that complete verdict. " +
                           "Do not reuse or relabel an earlier-candidate verdict, substitute a coordinator assessment, or fabricate a conclusion.");
        builder.AppendLine($"If no exact matching completed verdict is available, return only the literal " +
                           $"`{PlanTaskVerificationRetryPolicy.UnavailableResultMarker}` and nothing else. " +
                           "Do not launch another agent.");
        builder.AppendLine();
        builder.AppendLine($"If an exact matching verdict is available, return only the complete recovered payload shown below, beginning with the literal `{PlanTaskVerificationResultParser.Marker}` line. Do not omit or rename that marker. Do not add prose before or after it.");
        AppendVerdictRules(builder);
        AppendPreviousFindingIdentities(builder, task);
        AppendSchema(builder, plan, task, candidate);
        return builder.ToString();
    }

    private static void AppendVerificationLevelInstructions(StringBuilder builder, PlanTask task)
    {
        var level = PlanTaskVerificationLevel.Normalize(task.VerificationLevel);
        builder.AppendLine($"Host-selected verification level: `{level}`. This level is authoritative; the coordinator must not reinterpret it.");
        if (level == PlanTaskVerificationLevel.Enhanced)
        {
            builder.AppendLine(PlanTaskVerificationInstructions.EnhancedIndependentReview);
            var exampleIds = (task.ContractExamples ?? [])
                .Select(example => example.ExampleId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToArray();
            var proofIds = (task.ProofRequirements ?? [])
                .Select(requirement => requirement.RequirementId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToArray();
            builder.AppendLine("Enhanced verification has a finite boundary. Its structured boundary is the approved task requirements plus only " +
                               "the proof-requirement and contract-example IDs listed below. On the first enhanced review, exercise representative " +
                               "counterexamples inside those named behaviors. Later reviews must reuse the same boundary; do not turn one literal " +
                               "input into an unlimited grammar, syntax, encoding, quoting, or indirection search unless that variation dimension is " +
                               "explicitly named by the approved task. A potentially useful weakness outside this boundary belongs in " +
                               "`outOfScopeObservations`; it must not produce `missingOrOverstatedWork`, a rework instruction, or a rework verdict.");
            builder.AppendLine("Finite proof-requirement IDs: " +
                               (proofIds.Length == 0 ? "(none)" : string.Join(", ", proofIds.Select(id => $"`{id}`"))));
            builder.AppendLine("Finite contract-example IDs: " +
                               (exampleIds.Length == 0 ? "(none)" : string.Join(", ", exampleIds.Select(id => $"`{id}`"))));
            var priorObservations = task.VerificationHistory?
                .SelectMany(report => report.OutOfScopeObservations ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray() ?? [];
            if (priorObservations.Length > 0)
            {
                builder.AppendLine("Previously retained out-of-scope observations (preserve for completion reporting; do not reopen as defects):");
                foreach (var observation in priorObservations)
                    builder.AppendLine("- " + observation);
            }
        }
        else
        {
            builder.AppendLine(
                "Perform the standard independent review: validate the task-owned claims against the actual diff, production wiring, and tests.");
        }
        builder.AppendLine();
    }

    private static void AppendVerdictRules(StringBuilder builder)
    {
        builder.AppendLine();
        builder.AppendLine("Verdict consistency rules (these are mandatory):");
        builder.AppendLine("- `accepted`: every claim finding is `supported`, `missingOrOverstatedWork` is `[]`, and `reworkInstructions` is `[]`.");
        builder.AppendLine("- `rework-required`: a definite, task-owned, bounded defect is supported by repository evidence and `reworkInstructions` contains the concrete correction.");
        builder.AppendLine("- `human-review-required`: missing human observation, incomplete evidence, uncertain ownership, or ambiguous intent prevents deciding whether the current task meets its approved contract. Do not use it for a concern that does not change the current step decision.");
        builder.AppendLine("- `outOfScopeObservations`: useful concerns outside the current task decision, including ownership or quality of a future plan revision after every current-task requirement and claim is supported. Preserve them for completion reporting; they never justify rework or block the current step.");
        builder.AppendLine("When definite bounded defects and concrete corrections exist, return `rework-required` even if separate findings remain `unclear`. Preserve those unclear findings for the next verification or human approval boundary; do not let them discard actionable rework.");
        builder.AppendLine("For `human-review-required`, `humanReview` is mandatory. Explain the situation, practical impact, and one recommended next action without reviewer jargon. " +
                           "Make `situation` a standalone account of what happened that names its subject; do not begin with an unclear pronoun such as 'this' or assume the operator read the verification summary. " +
                           "Use `impact` only for the consequence, risk, or scope of the decision, not as a second account of what happened. " +
                           "In the user-facing `humanReview` fields, do not use internal phrases such as 'qualification deferral', 'declared deferral', or 'contracts consume qualification'. Name the concrete version, behavior, test, or future work instead; for example, say that exact 2.x release testing still needs an assigned step. " +
                           "Choose `recommendedAction` from `accept-step`, `continue-working`, `revise-plan`, or `retry-verification`. " +
                           "The recommendation must say why that action is appropriate; `alternativeGuidance` may explain when another action is preferable. " +
                           "Use `humanReview: null` for other verdicts.");
        builder.AppendLine("Never return `accepted` with a `missing`, `overstated`, or `unclear` finding. Never erase a discrepancy merely to keep `accepted`.");
    }

    private static void AppendSchema(
        StringBuilder builder,
        Plan plan,
        PlanTask task,
        DecomposeStepResult candidate)
    {
        builder.AppendLine("`missingOrOverstatedWork` and `reworkInstructions` must be JSON arrays of strings. Put all priority, evidence, location, and correction details inside each string; do not return objects in either array.");
        builder.AppendLine("Every `claimFindings` item must have a stable lowercase `findingId`. Reuse the prior ID for the same finding across reviews so SquadDash can track whether it was corrected.");
        builder.AppendLine(PlanTaskVerificationResultParser.Marker);
        builder.AppendLine("```json");
        builder.AppendLine("{");
        builder.AppendLine($"  \"planId\": \"{plan.PlanId}\",");
        builder.AppendLine($"  \"taskId\": \"{task.TaskId}\",");
        builder.AppendLine($"  \"revision\": \"{plan.Revision}\",");
        builder.AppendLine($"  \"evaluatedCommit\": \"{candidate.VerificationTargetCommit}\",");
        builder.AppendLine("  \"verdict\": \"accepted|rework-required|human-review-required\",");
        builder.AppendLine("  \"summary\": \"...\",");
        builder.AppendLine("  \"claimFindings\": [{\"findingId\":\"stable-finding-id\",\"claim\":\"...\",\"disposition\":\"supported|missing|overstated|unclear\",\"evidence\":\"...\"}],");
        builder.AppendLine("  \"missingOrOverstatedWork\": [\"<discrepancy string; use [] when none>\"],");
        builder.AppendLine("  \"testAssessment\": \"...\",");
        builder.AppendLine("  \"reworkInstructions\": [\"<correction string; use [] unless verdict is rework-required>\"],");
        builder.AppendLine("  \"humanReview\": {");
        builder.AppendLine("    \"headline\": \"<short operator-facing title>\",");
        builder.AppendLine("    \"situation\": \"<standalone account of what happened; name the subject and avoid unclear pronouns>\",");
        builder.AppendLine("    \"impact\": \"<consequence: what is and is not blocked or at risk>\",");
        builder.AppendLine("    \"recommendedAction\": \"accept-step|continue-working|revise-plan|retry-verification\",");
        builder.AppendLine("    \"recommendation\": \"<recommended next action and why>\",");
        builder.AppendLine("    \"alternativeGuidance\": \"<optional guidance for another action>\"");
        builder.AppendLine("  },");
        builder.AppendLine("  \"outOfScopeObservations\": [\"<useful observation outside the finite approved boundary; use [] when none>\"]");
        builder.AppendLine("}");
        builder.AppendLine("```");
    }
}
