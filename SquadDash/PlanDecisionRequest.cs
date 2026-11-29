using System.Text.Json;
using System.Text.Json.Serialization;

namespace SquadDash;

internal static class PlanDecisionContinuation
{
    internal const string ContinueStep = "continue-step";

    internal static bool IsSupported(string? value) => value == ContinueStep;
}

internal sealed record PlanDecisionChoice(
    [property: JsonPropertyName("choiceId")] string ChoiceId,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("consequence")] string Consequence,
    [property: JsonPropertyName("continuation")] string Continuation,
    [property: JsonPropertyName("instructions")] string Instructions);

internal sealed record PlanDecisionRequestProposal(
    [property: JsonPropertyName("planId")] string PlanId,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("taskId")] string TaskId,
    [property: JsonPropertyName("headline")] string Headline,
    [property: JsonPropertyName("question")] string Question,
    [property: JsonPropertyName("whyHuman")] string WhyHuman,
    [property: JsonPropertyName("details")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Details,
    [property: JsonPropertyName("choices")] IReadOnlyList<PlanDecisionChoice> Choices);

internal sealed record PlanDecisionRequest(
    [property: JsonPropertyName("decisionId")] string DecisionId,
    [property: JsonPropertyName("planId")] string PlanId,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("taskId")] string TaskId,
    [property: JsonPropertyName("headline")] string Headline,
    [property: JsonPropertyName("question")] string Question,
    [property: JsonPropertyName("whyHuman")] string WhyHuman,
    [property: JsonPropertyName("details")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Details,
    [property: JsonPropertyName("choices")] IReadOnlyList<PlanDecisionChoice> Choices,
    [property: JsonPropertyName("requestedAt")] DateTimeOffset RequestedAt);

internal sealed record PlanDecisionResponse(
    [property: JsonPropertyName("planId")] string PlanId,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("decisionId")] string DecisionId,
    [property: JsonPropertyName("choiceId")] string ChoiceId);

internal static class PlanDecisionResponseParser
{
    internal const string Marker = "PLAN_DECISION_RESPONSE_JSON:";

    internal static bool TryParse(string? text, out PlanDecisionResponse? response)
    {
        response = null;
        if (!StructuredJsonBlockParser.TryExtractObject<PlanDecisionResponse>(
                text, Marker, out var extraction) || extraction is null)
            return false;
        var payload = extraction.Payload;
        response = payload with
        {
            PlanId = PlanProtocolIdentity.Normalize(payload.PlanId),
            Revision = PlanProtocolIdentity.Normalize(payload.Revision),
            DecisionId = PlanProtocolIdentity.Normalize(payload.DecisionId),
            ChoiceId = PlanProtocolIdentity.Normalize(payload.ChoiceId),
        };
        return !string.IsNullOrWhiteSpace(response.PlanId) &&
               !string.IsNullOrWhiteSpace(response.Revision) &&
               !string.IsNullOrWhiteSpace(response.DecisionId) &&
               !string.IsNullOrWhiteSpace(response.ChoiceId);
    }
}

internal static class PlanDecisionRequestParser
{
    internal const string Marker = "PLAN_DECISION_REQUEST_JSON:";

    internal static bool TryParse(
        string? text,
        out PlanDecisionRequestProposal? proposal,
        out IReadOnlyList<string> errors,
        bool allowBareObject = false)
    {
        proposal = null;
        var problems = new List<string>();
        errors = problems;
        var extracted = StructuredJsonBlockParser.TryExtractSingleMarkedProtocolObject<PlanDecisionRequestProposal>(
            text, Marker, out var extraction, out var envelopeCount, out var parseError);
        if (!extracted && envelopeCount == 0 && allowBareObject)
            extracted = StructuredJsonBlockParser.TryExtractSingleObject(text, out extraction);
        if (!extracted || extraction is null)
        {
            if (envelopeCount > 1)
                problems.Add($"The response contained {envelopeCount} decision-request envelopes; exactly one is required.");
            else if (!string.IsNullOrWhiteSpace(parseError))
                problems.Add(parseError);
            return false;
        }

        var payload = extraction.Payload;
        var normalizedChoices = (payload.Choices ?? [])
            .Where(choice => choice is not null)
            .Select(choice => choice with
            {
                ChoiceId = PlanProtocolIdentity.Normalize(choice.ChoiceId),
                Label = choice.Label?.Trim() ?? string.Empty,
                Consequence = choice.Consequence?.Trim() ?? string.Empty,
                Continuation = choice.Continuation?.Trim().ToLowerInvariant() ?? string.Empty,
                Instructions = choice.Instructions?.Trim() ?? string.Empty,
            })
            .ToArray();
        proposal = payload with
        {
            PlanId = PlanProtocolIdentity.Normalize(payload.PlanId),
            Revision = PlanProtocolIdentity.Normalize(payload.Revision),
            TaskId = PlanProtocolIdentity.Normalize(payload.TaskId),
            Headline = payload.Headline?.Trim() ?? string.Empty,
            Question = payload.Question?.Trim() ?? string.Empty,
            WhyHuman = payload.WhyHuman?.Trim() ?? string.Empty,
            Details = PlanProtocolIdentity.NormalizeOptional(payload.Details),
            Choices = normalizedChoices,
        };

        Require(proposal.PlanId, "planId", problems);
        Require(proposal.Revision, "revision", problems);
        Require(proposal.TaskId, "taskId", problems);
        Require(proposal.Headline, "headline", problems);
        Require(proposal.Question, "question", problems);
        Require(proposal.WhyHuman, "whyHuman", problems);
        Limit(proposal.Headline, "headline", 100, problems);
        Limit(proposal.Question, "question", 500, problems);
        Limit(proposal.WhyHuman, "whyHuman", 800, problems);
        Limit(proposal.Details, "details", 4000, problems);
        if (normalizedChoices.Length is < 2 or > 4)
            problems.Add("choices must contain between 2 and 4 alternatives.");
        if (normalizedChoices.Select(choice => choice.ChoiceId).Distinct(StringComparer.Ordinal).Count() !=
            normalizedChoices.Length)
            problems.Add("each choiceId must be unique.");
        foreach (var (choice, index) in normalizedChoices.Select((value, index) => (value, index)))
        {
            Require(choice.ChoiceId, $"choices[{index}].choiceId", problems);
            Require(choice.Label, $"choices[{index}].label", problems);
            Require(choice.Consequence, $"choices[{index}].consequence", problems);
            Require(choice.Instructions, $"choices[{index}].instructions", problems);
            Limit(choice.Label, $"choices[{index}].label", 80, problems);
            Limit(choice.Consequence, $"choices[{index}].consequence", 600, problems);
            Limit(choice.Instructions, $"choices[{index}].instructions", 2500, problems);
            if (!PlanDecisionContinuation.IsSupported(choice.Continuation))
                problems.Add($"choices[{index}].continuation must be '{PlanDecisionContinuation.ContinueStep}'.");
        }

        errors = problems;
        return problems.Count == 0;
    }

    private static void Require(string? value, string field, ICollection<string> problems)
    {
        if (string.IsNullOrWhiteSpace(value))
            problems.Add($"{field} is required.");
    }

    private static void Limit(
        string? value,
        string field,
        int maximum,
        ICollection<string> problems)
    {
        if (value?.Length > maximum)
            problems.Add($"{field} must be {maximum} characters or fewer.");
    }

    internal static string BuildProtocolContext(Plan plan, string taskId)
    {
        var task = plan.Tasks.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        var stepLabel = PlanRecoveryPresentationBuilder.FormatStepLabel(
            task?.DisplayStepLabel,
            task?.Title ?? taskId);
        return $$"""

            ## Durable human decision request

            If progress on {{stepLabel}} requires a product, policy, or intent decision that cannot be
            determined from the approved plan or repository, do not invent the answer and do not create
            an ordinary Inbox message. Return exactly one `PLAN_DECISION_REQUEST_JSON:` object. SquadDash
            will validate its identity, persist it, stop at that boundary, and render the same choices in
            the transcript, Plan Viewer, and Inbox. This is for genuine human judgment, not provider,
            formatting, verification, or repository errors that SquadDash can recover automatically.

            ```text
            PLAN_DECISION_REQUEST_JSON:
            {"planId":"{{plan.PlanId}}","revision":"{{plan.Revision}}","taskId":"{{taskId}}","headline":"Short decision topic","question":"One concise question?","whyHuman":"In simple, self-contained terms: what already happened and remains preserved, and why the user must choose now.","details":"Optional technical or supporting context.","choices":[{"choiceId":"stable-choice-id","label":"Short button label","consequence":"In plain language, what this choice will cause next and only what differs from the other choices.","continuation":"continue-step","instructions":"Exact requirement the task agent must follow after this choice."},{"choiceId":"other-stable-choice","label":"Other short label","consequence":"In plain language, what this alternative will cause next and only what differs from the other choices.","continuation":"continue-step","instructions":"Exact alternative requirement for the task agent."}]}
            ```

            Write `whyHuman` for a user who has not read the agent transcript: state the minimum shared
            context needed to understand the choice, including preserved work when relevant. Put a fact
            shared by every choice there once instead of repeating it in every consequence. Each choice
            consequence must explain its distinct immediate effect in simple terms. Mention work that a
            choice will preserve, discard, or repeat only when that behavior is important and differs from
            the other choices. Put optional technical evidence in `details`, not in the question or button
            labels. Use two to four choices with unique `choiceId` values. Do not add a generic accept-step,
            retry, or cancel choice. Do not claim that the card was created; only SquadDash can report that
            after durable validation.
            """;
    }
}

internal static class PlanDecisionRequestPolicy
{
    internal static bool TryCreate(
        Plan plan,
        PlanDecisionRequestProposal proposal,
        DateTimeOffset requestedAt,
        out PlanDecisionRequest? request,
        out IReadOnlyList<string> errors)
    {
        var problems = new List<string>();
        request = null;
        if (!string.Equals(plan.PlanId, proposal.PlanId, StringComparison.Ordinal))
            problems.Add("planId does not match the active durable plan.");
        if (!string.Equals(plan.Revision, proposal.Revision, StringComparison.Ordinal))
            problems.Add("revision does not match the active durable plan revision.");
        if (!plan.Tasks.Any(task => string.Equals(task.TaskId, proposal.TaskId, StringComparison.Ordinal)))
            problems.Add("taskId does not identify a task in the active durable plan.");
        var currentTaskId = ResolveCurrentTaskId(plan);
        if (currentTaskId is null)
            problems.Add("the active plan does not have one unambiguous current task.");
        else if (!string.Equals(currentTaskId, proposal.TaskId, StringComparison.Ordinal))
            problems.Add($"taskId must identify the current task '{currentTaskId}'.");
        if (PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus))
            problems.Add("the plan is already terminal.");
        if (plan.IsPaused)
            problems.Add("the plan is explicitly paused; resume it before requesting a new decision.");
        if (plan.ApprovalGates.Any(gate => gate.Status == PlanGateStatus.AwaitingApproval))
            problems.Add("the plan is already waiting at an approval checkpoint.");
        if (plan.InterruptionData?.DecisionRequest is not null)
            problems.Add("the plan already has an unresolved decision.");
        errors = problems;
        if (problems.Count > 0) return false;

        request = new PlanDecisionRequest(
            Guid.NewGuid().ToString("N"),
            proposal.PlanId,
            proposal.Revision,
            proposal.TaskId,
            proposal.Headline,
            proposal.Question,
            proposal.WhyHuman,
            proposal.Details,
            proposal.Choices,
            requestedAt);
        return true;
    }

    internal static bool TryResolve(
        Plan plan,
        string decisionId,
        string choiceId,
        out PlanDecisionChoice? choice,
        out string? error)
    {
        choice = null;
        error = null;
        var request = plan.InterruptionData?.DecisionRequest;
        if (request is null || !string.Equals(request.DecisionId, decisionId, StringComparison.Ordinal))
        {
            error = "This decision is no longer active.";
            return false;
        }
        if (!string.Equals(request.PlanId, plan.PlanId, StringComparison.Ordinal) ||
            !string.Equals(request.Revision, plan.Revision, StringComparison.Ordinal) ||
            !string.Equals(request.TaskId, plan.InterruptionData?.InterruptedTaskId, StringComparison.Ordinal))
        {
            error = "The plan changed after this decision was created.";
            return false;
        }
        choice = request.Choices.FirstOrDefault(candidate =>
            string.Equals(candidate.ChoiceId, choiceId, StringComparison.Ordinal));
        if (choice is null)
        {
            error = "The selected choice is not part of this decision.";
            return false;
        }
        return true;
    }

    internal static string? ResolveCurrentTaskId(Plan plan)
    {
        var explicitTaskId = plan.InterruptionData?.InterruptedTaskId ?? plan.Progress.ExecutingTaskId;
        if (!string.IsNullOrWhiteSpace(explicitTaskId))
            return explicitTaskId;
        var candidates = plan.Tasks.Where(task =>
            PlanTaskStatus.IsWorkInProgress(task.Status) ||
            task.Status == PlanTaskStatus.HumanReviewRequired).ToArray();
        return candidates.Length == 1 ? candidates[0].TaskId : null;
    }
}

internal enum PlanDecisionRequestHandlingKind
{
    NotApplicable,
    RepairRequired,
    Rejected,
    Accepted,
}

internal sealed record PlanDecisionRequestHandlingResult(
    PlanDecisionRequestHandlingKind Kind,
    Plan? UpdatedPlan = null,
    string? Message = null,
    string? RepairInstruction = null);

/// <summary>
/// Owns response classification, bounded repair selection, identity checks, and the durable state
/// transition. UI hosts only queue the requested repair or persist/present the returned Plan.
/// </summary>
internal sealed class PlanDecisionRequestResponseCoordinator
{
    private int _repairAttempts;
    private PlanDecisionRequestProposal? _savedCandidate;

    internal static PlanDecisionRequestHandlingResult Handle(
        PlanDecisionRequestResponseCoordinator coordinator,
        string? rawResponse,
        bool isRepairResponse,
        Func<string, Plan?> loadPlan,
        PlanExecutionEngine engine,
        DateTimeOffset now) => coordinator.HandleCore(
            rawResponse, isRepairResponse, loadPlan, engine, now);

    private PlanDecisionRequestHandlingResult HandleCore(
        string? rawResponse,
        bool isRepairResponse,
        Func<string, Plan?> loadPlan,
        PlanExecutionEngine engine,
        DateTimeOffset now)
    {
        StructuredJsonBlockParser.TryExtractSingleMarkedProtocolObject<JsonElement>(
            rawResponse,
            PlanDecisionRequestParser.Marker,
            out _,
            out var envelopeCount,
            out _);
        var containsEnvelope = envelopeCount > 0;
        if (!containsEnvelope && !isRepairResponse)
            return new PlanDecisionRequestHandlingResult(PlanDecisionRequestHandlingKind.NotApplicable);
        if (containsEnvelope && !isRepairResponse)
            ResetRepairSession();

        if (!PlanDecisionRequestParser.TryParse(
                rawResponse,
                out var proposal,
                out var parseErrors,
                allowBareObject: isRepairResponse) ||
            proposal is null)
        {
            if (proposal is not null)
                _savedCandidate = proposal;
            var problems = parseErrors.Count == 0
                ? new[] { "The response did not contain one readable PLAN_DECISION_REQUEST_JSON object." }
                : parseErrors.ToArray();
            var diagnostics = string.Join("\n", problems.Select(problem => "- " + problem));
            if (_repairAttempts < 2 && (containsEnvelope || isRepairResponse))
            {
                var nextAttempt = ++_repairAttempts;
                var savedCandidate = _savedCandidate is null
                    ? string.Empty
                    : "\n\nSaved decoded candidate (preserve valid fields):\n" +
                      JsonSerializer.Serialize(_savedCandidate);
                return new PlanDecisionRequestHandlingResult(
                    PlanDecisionRequestHandlingKind.RepairRequired,
                    Message: $"SquadDash could not read the decision request. It sent every detected format problem back for result-only repair {nextAttempt} of 2; plan state has not changed.",
                    RepairInstruction:
                        "Repair only the decision-request envelope from your previous response. " +
                        "Do not continue implementation and do not answer the decision. Return exactly one " +
                        $"{PlanDecisionRequestParser.Marker} object. Correct every problem below:\n{diagnostics}" +
                        savedCandidate);
            }
            ResetRepairSession();
            return new PlanDecisionRequestHandlingResult(
                PlanDecisionRequestHandlingKind.Rejected,
                Message: "SquadDash could not create the decision card after two format repairs. " +
                         "The plan remains unchanged. " + string.Join(" ", problems));
        }

        var plan = loadPlan(proposal.PlanId);
        if (plan is null)
        {
            ResetRepairSession();
            return new PlanDecisionRequestHandlingResult(
                PlanDecisionRequestHandlingKind.Rejected,
                Message: $"SquadDash ignored the decision request because plan {proposal.PlanId} is no longer available.");
        }
        if (!PlanDecisionRequestPolicy.TryCreate(
                plan, proposal, now, out var request, out var validationErrors) || request is null)
        {
            ResetRepairSession();
            return new PlanDecisionRequestHandlingResult(
                PlanDecisionRequestHandlingKind.Rejected,
                Message: "SquadDash did not create the decision card because its durable identity or boundary was not safe: " +
                         string.Join(" ", validationErrors));
        }

        var updated = engine.ApplyDecisionRequested(plan, request);
        ResetRepairSession();
        return ReferenceEquals(updated, plan)
            ? new PlanDecisionRequestHandlingResult(
                PlanDecisionRequestHandlingKind.Rejected,
                Message: "SquadDash rejected the durable decision transition. The plan remains unchanged.")
            : new PlanDecisionRequestHandlingResult(
                PlanDecisionRequestHandlingKind.Accepted,
                updated,
                $"Decision required for {updated.Title}. SquadDash preserved the plan and is waiting for one of the recorded choices.");
    }

    private void ResetRepairSession()
    {
        _repairAttempts = 0;
        _savedCandidate = null;
    }
}

internal sealed record PlanDecisionResolutionResult(
    Plan? UpdatedPlan,
    PlanDecisionChoice? Choice,
    string? Error)
{
    internal bool Applied => UpdatedPlan is not null && Choice is not null;
}

internal static class PlanDecisionResolutionCoordinator
{
    internal static PlanDecisionResolutionResult Resolve(
        Plan current,
        string revision,
        string decisionId,
        string choiceId,
        PlanExecutionEngine engine)
    {
        if (!string.Equals(current.Revision, revision, StringComparison.Ordinal))
            return new PlanDecisionResolutionResult(
                null, null, "The plan revision changed after this decision card was created.");
        if (!PlanDecisionRequestPolicy.TryResolve(
                current, decisionId, choiceId, out var choice, out var error) || choice is null)
            return new PlanDecisionResolutionResult(null, null, error);
        var updated = engine.ApplyDecisionResolved(current, decisionId, choiceId);
        return ReferenceEquals(updated, current)
            ? new PlanDecisionResolutionResult(
                null, null, "SquadDash rejected the durable decision transition.")
            : new PlanDecisionResolutionResult(updated, choice, null);
    }
}
