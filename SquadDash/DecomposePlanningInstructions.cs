using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace SquadDash;

internal static class DecomposePlanningInstructions
{
    internal const string FileName = "decompose-planning.md";

    internal static string LoadSpecification()
    {
        var specification = HostInstructionStore.LoadEmbedded(HostInstructionKind.DecomposePlanning);
        if (string.IsNullOrWhiteSpace(specification))
        {
            SquadDashTrace.Write(TraceCategory.General,
                "Embedded decompose-planning.md resource was not found.");
        }
        return specification;
    }

    internal static string EnsureMaterialized(string squadFolderPath, string? centralRoot = null) =>
        HostInstructionStore.EnsureAvailable(
            squadFolderPath,
            HostInstructionKind.DecomposePlanning,
            centralRoot).WorkspaceProjectionPath;

    internal static string BuildOrdinaryPromptPointer(
        string specificationPath,
        bool includePlanReviewActivityProtocol = true,
        string? decisionsPath = null) =>
        "If the user's request is too large or interdependent to implement safely in one turn, " +
        "or if the user explicitly requests plan creation (using verbs like create, draft, devise, " +
        "design, write, make, propose, outline, or the /plan command), " +
        $"you MUST read `{specificationPath}` before responding, then follow its TASKS_JSON protocol. " +
        "Use TASKS_JSON_FILE only for the specification's file-backed size escape hatch; never use " +
        "SQUADDASH_ARTIFACT_JSON for a machine-consumed plan. " +
        "If the user gives free-text approval or chooses how to execute a staged decomposition plan, " +
        "you MUST read the same file and follow its DECOMPOSE_DECISION_JSON protocol. If the user " +
        "changes an unapproved staged plan's tasks, dependencies, validations, assignments, or other " +
        "graph content, follow the injected STAGED_PLAN_REVISION_JSON delta protocol; use a complete " +
        "replacement TASKS_JSON with the same groupId only for a sweeping rewrite. Do not emit " +
        "DECOMPOSE_DECISION_JSON or PLAN_REVISION_JSON for a staged correction. PLAN_REVISION_JSON is only " +
        "for an accepted durable plan when SquadDash separately injects its live revision protocol. " +
        "Do not invent any format from memory. If the user asks to retry or replan a blocked approved plan, follow the " +
        "file's DECOMPOSE_RECOVERY_JSON protocol. If the user asks to raise a new human decision for an active " +
        "plan step, follow the file's PLAN_DECISION_REQUEST_JSON protocol; do not create an ordinary Inbox message. " +
        "If SquadDash has paused an executing plan at a " +
        "human approval gate and the user approves in free text, follow the file's " +
        "PLAN_GATE_APPROVAL_JSON protocol. If the user explicitly requests plan-managed rework of reviewed " +
        "work, follow PLAN_GATE_RESPONSE_JSON; do not modify plan work until SquadDash accepts that " +
        "structured rework decision. " +
        (includePlanReviewActivityProtocol
            ? "If the user instead asks to discuss or directly correct reviewed work conversationally at an injected active human-review boundary, follow the PLAN_REVIEW_ACTIVITY_JSON instructions; user-paused plans are excluded from that protocol, and a direct conversational correction is not plan-managed rework. "
            : string.Empty) +
        "Emitting TASKS_JSON " +
        "proposes a plan; it does not grant execution permission. Describe the handoff as submitting or " +
        "proposing the plan. Never claim that it was staged, added to Plans, or delivered to Inbox; only " +
        "SquadDash may report those host-owned outcomes after durable validation and persistence." +
        (string.IsNullOrWhiteSpace(decisionsPath)
            ? string.Empty
            : $" The authoritative decisions file for this workspace is `{decisionsPath}`. Read that exact file when the planning protocol or planning charter requires workspace decisions; do not assume it is under the repository root.");

    internal static string BuildPendingPlanContext(
        string squadFolderPath,
        bool includePlanReviewActivityProtocol = true)
    {
        var liveProtocolPath = EnsureMaterialized(squadFolderPath);
        var plans = new PendingDecomposePlanStore(squadFolderPath).LoadAll();
        var sections = new List<string>();
        if (plans.Count > 0)
        {
            var orderedPlans = plans
                .OrderByDescending(plan => plan.CreatedAt ?? DateTimeOffset.MinValue)
                .ToArray();
            var planLines = string.Join("\n", orderedPlans.Select(p =>
            {
                StagedPlanRevisionOutlineStore.Save(squadFolderPath, p);
                var outline = StagedPlanRevisionOutlineStore.Build(p);
                return $"- groupId={p.Group.GroupId}; title={p.Group.GroupTitle}; baseRevision={p.Revision}; " +
                       $"sizeClass={outline.SizeClass}; proposedBranch={p.Group.Branch}; " +
                       $"definition=.squad/tmp/decompose/{p.Group.GroupId}.json; " +
                       $"outline={StagedPlanRevisionOutlineStore.GetRelativePath(p.Group.GroupId)}; " +
                       $"revisionStrategy={outline.RevisionStrategy}";
            }));
            sections.Add($$"""

                ## Pending staged proposals

                The user may refer conversationally to "this plan", "that plan", "fix it", or
                "revise the plan" without naming an ID. Resolve that reference from the conversation.
                When exactly one pending proposal exists, treat it as the referenced plan unless the
                user clearly means something else. When several exist, use the conversation and the
                most-recent-first list below; ask for clarification only when the target is genuinely
                ambiguous. An explicit request for a brand-new, independent, fresh, from-scratch, or
                comparison plan clearly means something else. In that case, do not inspect or reuse a
                pending definition or outline; derive the new proposal only from the current request.
                Never require the user to provide a groupId, revision, protocol marker, or instructions
                such as "do not implement".

                For approval or an execution choice, use the exact groupId and revision in
                DECOMPOSE_DECISION_JSON. For a targeted correction to an unapproved proposal, read its
                compact outline first and the host-owned protocol at
                `{{liveProtocolPath}}`. The outline uses revision-local references
                `T1`, `T2`, `G1`, and `V1`, shows dependencies and downstream boundaries with those short
                references, and supplies a `source` selector for each exact entity. Use narrowly scoped
                tooling queries against the definition to retrieve only the selected entities; do not
                print the complete definition into model context. With PowerShell, parse the file into a
                local variable and emit only the selected object (for example,
                `$plan.Group.tasks[1] | ConvertTo-Json -Depth 20` for `Group.tasks[1]`). Then emit one compact
                STAGED_PLAN_REVISION_JSON delta using `targetRef` for existing outlined entities. Do not
                copy unaffected tasks. A staged-plan correction is planning work only: do not implement
                source changes in the same turn. When delegating this work
                to Rory, pass the compact routing envelope shown below plus the user's requested changes,
                and copy the routing fields into the `delegate_roster_agent` tool's structured
                `staged_plan_revision_request` argument. This first-class tool metadata is the preferred
                correlation path; the prompt envelope remains a compatibility fallback. Rory's charter
                requires reading the authoritative protocol. A verified roster-agent result
                that matches this envelope is collected and applied directly by SquadDash; after the tool
                returns its short receipt, do not extract or re-emit Rory's JSON. The envelope is not an
                output protocol and must not appear in the final response. For a small mechanical change
                whose exact patch is already established, the Coordinator may emit the compact delta
                directly. Apply the per-plan revisionStrategy below. Small plans may use a complete
                replacement TASKS_JSON when a broad rewrite affects most of the graph. Medium and large
                plans should strongly prefer deltas; a large plan may be replaced only for a genuine
                near-total rewrite, never merely because several targeted corrections were requested.

                {{planLines}}

                STAGED_PLAN_REVISION_REQUEST_JSON:
                ```json
                {
                  "groupId": "exact pending group ID",
                  "baseRevision": "exact current pending revision",
                  "definition": ".squad/tmp/decompose/GROUP-YYYYMMDD.json",
                  "protocol": "{{liveProtocolPath.Replace("\\", "\\\\", StringComparison.Ordinal)}}",
                  "outline": ".squad/tmp/decompose/outlines/GROUP-YYYYMMDD.json",
                  "sizeClass": "small | medium | large"
                }
                ```

                In the delegation tool call, set `staged_plan_revision_request` to that object's exact
                identity and paths; do not rename fields or substitute prose. Prefer `targetRef` and the
                protocol's text-edit operations for changing a clause within a long existing property.

                Do not invent or expand a second private schema in the delegation prompt. The live protocol
                file is the single source of truth for allowed operations and patch fields. Do not emit
                PLAN_REVISION_JSON; that protocol is reserved for accepted durable plans.
                """);
        }

        var tasksPath = Path.Combine(squadFolderPath, "tasks.md");
        if (File.Exists(tasksPath))
        {
            try
            {
                var parsed = TasksPanelParser.Parse(File.ReadAllLines(tasksPath));
                var blocked = parsed.OpenGroups
                    .SelectMany(group => group.Items)
                    .Where(item => item.TaskId is not null && item.DecomposeGroupId is not null &&
                                   (item.IsFailed || item.IsPartial) &&
                                   parsed.DecomposeGroups.ContainsKey(item.DecomposeGroupId))
                    .Select(item =>
                    {
                        var group = parsed.DecomposeGroups[item.DecomposeGroupId!];
                        var revision = group.HostRevision ?? PendingDecomposePlanStore.ComputeRevision(group);
                        return $"- groupId={group.GroupId}; revision={revision}; blockedTask={item.TaskId}; " +
                                "actions=accept-step-complete|accept-step-follow-up|continue-working|request-corrections|replan-failed-task";
                    })
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                if (blocked.Length > 0)
                    sections.Add("\nBlocked approved plans (use DECOMPOSE_RECOVERY_JSON for explicit user intent):\n" +
                                 string.Join("\n", blocked));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SquadDashTrace.Write(TraceCategory.General,
                    $"Could not read blocked decomposition context: {ex.Message}");
            }
        }

        try
        {
            var approvalRequests = new DurableApprovalRequestManager(new InboxStore(squadFolderPath));
            var awaitingGateLines = new PlanStore(squadFolderPath)
                .LoadAll()
                .Where(p => p.ApprovalGates.Any(g => g.Status == PlanGateStatus.AwaitingApproval))
                .SelectMany(p =>
                {
                    var state = approvalRequests.GetState(p.PlanId);
                    return p.ApprovalGates
                        .Where(g => g.Status == PlanGateStatus.AwaitingApproval)
                        .Select(g =>
                        {
                            var tasks = p.Tasks
                                .Where(task => g.AfterTaskIds.Contains(task.TaskId, StringComparer.Ordinal))
                                .Select(task => $"{task.TaskId} ({task.Title ?? task.TaskId}; commit {task.Commit ?? "none"})");
                            return $"- planId={p.PlanId}; revision={p.Revision}; gateId={g.GateId}; " +
                                   $"requestVersion={state?.Version ?? 1}; message={g.Message}; reviewedTasks=[{string.Join("; ", tasks)}]";
                        });
                })
                .ToArray();
            if (awaitingGateLines.Length > 0)
                sections.Add(
                    "\nApproval-gate plans paused at a human gate — emit PLAN_GATE_APPROVAL_JSON when " +
                    "the user approves in free text. Emit PLAN_GATE_RESPONSE_JSON with disposition request-rework " +
                    "only when the user explicitly asks to send reviewed work back through plan-managed rework. " +
                    "Conversational corrections follow the separately injected PLAN_REVIEW_ACTIVITY_JSON protocol. Unrelated requests do not change " +
                    "the approval. Use the exact identifiers and request version shown:\n" +
                    string.Join("\n", awaitingGateLines));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SquadDashTrace.Write(TraceCategory.General,
                $"Could not read approval-gate plan context: {ex.Message}");
        }

        try
        {
            var durablePlans = new PlanStore(squadFolderPath).LoadAll();
            var interruptedLines = durablePlans
                .Where(p => p.LifecycleStatus == PlanLifecycleStatus.Interrupted)
                .Select(p =>
                    $"- planId={p.PlanId}; branch={p.Branch}; " +
                    $"reason={p.InterruptionData?.Reason ?? "unknown"}; " +
                    $"lastTask={p.InterruptionData?.LastCompletedTaskId ?? "none"}; " +
                    $"recoveryState={p.InterruptionData?.RecoveryState ?? "none"}")
                .ToArray();
            if (interruptedLines.Length > 0)
            {
                sections.Add("\nInterrupted plans — do NOT independently assign or execute remaining plan tasks:\n" +
                    string.Join("\n", interruptedLines));
                sections.Add("\nPlan recovery is opt-in. Resume an interrupted plan only when the user explicitly asks " +
                    "to resume, continue, retry, or otherwise execute that plan through plan management. Never infer a " +
                    "recovery request merely because new work touches the same repository, files, or feature area, or resembles " +
                    "an unfinished plan task. An explicit request to implement work directly without resuming the plan is ordinary " +
                    "direct work: proceed normally, do not emit DECOMPOSE_RECOVERY_JSON, and leave the interrupted plan unchanged. " +
                    "If the user asks to continue an interrupted plan, use the host recovery controls " +
                    "or emit DECOMPOSE_RECOVERY_JSON with action continue-working. Do not independently rerun the task; " +
                    "SquadDash owns the durable plan transition and preserves existing repository work. If exact completed-work " +
                    "evidence is awaiting acceptance and the user says the step needs a bounded correction, emit action " +
                    "request-corrections instead; SquadDash will open an editable correction draft and will not rerun the task. " +
                    "If the user explicitly says the interrupted step is already complete or asks to mark it complete, emit " +
                    "DECOMPOSE_RECOVERY_JSON with action accept-step-complete. SquadDash will perform host-controlled commit-range " +
                    "review. If the user explicitly asks to preserve the remaining concern for later follow-up while accepting the " +
                    "current step, emit action accept-step-follow-up. Do not emit DECOMPOSE_STEP_RESULT_JSON from an ordinary recovery conversation.");
            }

            var decisionCandidates = durablePlans
                .Where(plan => !PlanLifecycleStatus.IsTerminal(plan.LifecycleStatus) &&
                               plan.ApprovalGates.All(gate => gate.Status != PlanGateStatus.AwaitingApproval))
                .Select(plan => new
                {
                    Plan = plan,
                    TaskId = plan.InterruptionData?.InterruptedTaskId ??
                             plan.Progress.ExecutingTaskId ??
                             plan.Tasks.FirstOrDefault(task =>
                                 task.Status == PlanTaskStatus.HumanReviewRequired)?.TaskId,
                })
                .Where(candidate => !string.IsNullOrWhiteSpace(candidate.TaskId))
                .OrderByDescending(candidate => candidate.Plan.Timestamps.LastRunAt ??
                                                candidate.Plan.Timestamps.CreatedAt)
                .Take(3)
                .ToArray();
            foreach (var candidate in decisionCandidates)
                sections.Add(PlanDecisionRequestParser.BuildProtocolContext(
                    candidate.Plan,
                    candidate.TaskId!));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SquadDashTrace.Write(TraceCategory.General,
                $"Could not read interrupted plan context: {ex.Message}");
        }

        try
        {
            if (includePlanReviewActivityProtocol)
            {
                var reviewContext = PlanReviewActivityResponseParser.BuildProtocolContext(
                    new PlanStore(squadFolderPath).LoadAll());
                if (!string.IsNullOrWhiteSpace(reviewContext))
                    sections.Add("\n" + reviewContext);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SquadDashTrace.Write(TraceCategory.General,
                $"Could not build conversational plan-review context: {ex.Message}");
        }

        return string.Join(string.Empty, sections);
    }

    /// <summary>
    /// Builds a routing-context injection string for the current plan step.
    /// Reads routing.md and team.md from <paramref name="squadFolderPath"/>, resolves the
    /// most qualified active roster agent, and returns a Markdown section ready to be
    /// appended to the loop system prompt.  Returns an empty string on any IO failure.
    /// </summary>
    internal static string BuildPlanStepRoutingContext(
        string squadFolderPath,
        string stepId,
        string stepTitle,
        string stepDescription,
        IReadOnlyList<DecomposedAgentAssignment>? explicitAssignments = null,
        string? planRevision = null,
        PlanExecutionAttemptState? executionAttempt = null,
        string? explicitGenericReason = null,
        string? canonicalBranch = null)
    {
        try
        {
            var routingPath = Path.Combine(squadFolderPath, "routing.md");
            var teamPath    = Path.Combine(squadFolderPath, "team.md");

            var routingContent = File.Exists(routingPath) ? File.ReadAllText(routingPath) : string.Empty;
            var teamContent    = File.Exists(teamPath)    ? File.ReadAllText(teamPath)    : string.Empty;
            var agents = PlanStepAgentResolver.ParseTeamMd(teamContent);

            if (explicitAssignments is { Count: > 0 })
            {
                if (executionAttempt is null)
                    throw new InvalidOperationException(
                        $"Plan task {stepId} has assignments but no host-owned execution attempt.");
                return BuildExplicitAssignmentContext(
                    squadFolderPath, stepId, planRevision, explicitAssignments, agents, executionAttempt, canonicalBranch);
            }

            if (!string.IsNullOrWhiteSpace(explicitGenericReason))
            {
                if (executionAttempt is null || !executionAttempt.AllowsGenericPrimary)
                    throw new InvalidOperationException(
                        $"Plan task {stepId} authorizes a generic worker but has no host-owned execution attempt.");
                return "## Explicit Generic Routing for This Step\n\n" +
                       $"Task [{stepId}] explicitly authorizes one generic primary worker.\n" +
                       $"Execution attempt: `{executionAttempt.AttemptId}`. Include this exact value as `executionAttemptId` in the step result.\n" +
                       (string.IsNullOrWhiteSpace(canonicalBranch)
                           ? string.Empty
                           : $"Canonical branch: `{canonicalBranch.Trim()}`. SquadDash already prepared it; do not create or switch branches.\n") +
                       $"Reason: {explicitGenericReason.Trim()}\n" +
                       "Launch at most one primary worker. Its prompt must repeat the host-owned Git branch lease from this turn verbatim. " +
                       "It may not create or switch branches, may not spawn child workers, and all writes remain serialized in the active plan worktree.";
            }

            if (string.IsNullOrWhiteSpace(routingContent))
            {
                SquadDashTrace.Write("PlanRouting",
                    $"routing.md not found or empty at '{routingPath}'; skipping agent routing for step {stepId}.");
                return string.Empty;
            }

            var rules  = PlanStepAgentResolver.ParseRoutingMd(routingContent);

            var ctx    = PlanStepRoutingContext.Resolve(
                stepId, stepTitle, stepDescription, squadFolderPath, rules, agents);

            if (ctx.Resolution.IsGenericFallback)
            {
                SquadDashTrace.Write("PlanRouting",
                    $"Step {stepId} fell back to generic worker: {ctx.Resolution.FallbackReason}");
                return
                    "## Routing Decision for This Step\n\n" +
                    $"No qualified roster agent was matched for task [{stepId}].\n" +
                    $"Reason: {ctx.Resolution.FallbackReason}\n" +
                    "You may proceed as a general-purpose engineering agent. Record the fallback " +
                    "reason in your response summary.";
            }

            SquadDashTrace.Write("PlanRouting",
                $"Step {stepId} routed to {ctx.Resolution.AgentName} ({ctx.Resolution.MatchedWorkType}).");

            const int MaxCharterChars = 1000;
            var charterSnippet = ctx.CharterContent is { Length: > 0 }
                ? ctx.CharterContent[..Math.Min(MaxCharterChars, ctx.CharterContent.Length)]
                : "(charter unavailable)";

            return
                "## Legacy Advisory Routing for This Step\n\n" +
                $"Prefer **{ctx.Resolution.AgentName}**, a {ctx.Resolution.MatchedWorkType} specialist, " +
                $"for task [{stepId}]. This persisted task predates explicit host-owned assignments, " +
                "so SquadDash will retain Temporary Agent identity and will not treat this recommendation as verified.\n" +
                "Advisory charter excerpt:\n\n" +
                charterSnippet + "\n\n" +
                $"Routing basis: {ctx.Resolution.MatchedWorkType}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SquadDashTrace.Write("PlanRouting",
                $"Could not build routing context for step {stepId}: {ex.Message}");
            return string.Empty;
        }
    }

    private static string BuildExplicitAssignmentContext(
        string squadFolderPath,
        string stepId,
        string? planRevision,
        IReadOnlyList<DecomposedAgentAssignment> assignments,
        IReadOnlyList<RosterAgent> roster,
        PlanExecutionAttemptState executionAttempt,
        string? canonicalBranch)
    {
        var builder = new StringBuilder();
        builder.AppendLine("## Verified Primary Agent for This Step");
        builder.AppendLine();
        builder.AppendLine($"Task [{stepId}] has one host-authorized primary assignment.");
        builder.AppendLine($"Execution attempt: `{executionAttempt.AttemptId}`.");
        builder.AppendLine("This execution attempt starts with no launch failures. Do not carry a delegation, provider, quota, or runtime failure forward from an earlier attempt or transcript turn. Only a tool result produced in this turn with this exact execution-attempt identity can fail this attempt.");
        builder.AppendLine("Launch exactly the assigned worker and wait for its result. Do not launch an additional coordinator-owned primary worker.");
        builder.AppendLine("Existing commits or completed repository work do not waive the assignment. Launch the assigned worker in validation/adoption mode so it inspects and verifies preserved work without repeating completed implementation.");
        builder.AppendLine("Before modifying files, have the assigned worker compare the current inspected repository snapshot with every current-task requirement. If that snapshot already satisfies every requirement, do not manufacture edits, tests, documentation, or an empty commit merely to produce a changed result. Have the worker return concrete requirement-scoped repository evidence, then return a complete `verified-no-op` result with `commit` set to null and the inspected HEAD in `evaluatedCommit`. Concurrent commits after the task baseline do not invalidate the result when `evaluatedCommit` is the current HEAD and the evidence describes that snapshot; do not attribute those commits to this step. Do not leave task-owned files uncommitted. If any requirement is not satisfied, implement and verify the missing work normally. If the evidence is initially uncertain, inspect further and continue the task; do not interrupt the plan or ask the user to choose between a changed result and a verified no-op solely because of that uncertainty.");
        builder.AppendLine("Copy the host-owned Git branch lease from this turn into the assigned worker prompt verbatim. Explicitly tell the worker that SquadDash already prepared the branch and that the worker must not create or switch branches.");
        builder.AppendLine("Use the host-provided `delegate_roster_agent` tool with the exact assigned `agent_handle`; it preserves native monitoring and waits for the roster agent result.");
        builder.AppendLine("Do not use the generic `task` tool for an assigned roster agent. SquadDash reserves it for temporary workers and will reject a roster-like or assignment-bearing generic launch.");
        builder.AppendLine(PlanDelegationRequestContext.Build(
            executionAttempt.PlanId,
            planRevision ?? executionAttempt.Revision,
            stepId,
            "implementation",
            executionAttempt.AttemptId,
            canonicalBranch ?? string.Empty));
        builder.AppendLine();

        foreach (var assignment in assignments)
        {
            var agent = roster.FirstOrDefault(candidate =>
                candidate.IsActive &&
                string.Equals(candidate.Handle, assignment.AgentHandle, StringComparison.OrdinalIgnoreCase));
            if (agent is null)
                throw new InvalidDataException(
                    $"Plan task {stepId} assigns unavailable roster agent '{assignment.AgentHandle}'.");

            var charterPath = PlanStepAgentResolver.ResolveCharterPath(squadFolderPath, agent);
            if (!File.Exists(charterPath))
                throw new InvalidDataException(
                    $"Plan task {stepId} assigns '{agent.Handle}', but its charter is unavailable.");

            var authorization = executionAttempt.Assignments.FirstOrDefault(candidate =>
                string.Equals(candidate.AgentHandle, assignment.AgentHandle, StringComparison.OrdinalIgnoreCase));
            if (authorization is null)
                throw new InvalidDataException(
                    $"Plan task {stepId} has no host authorization for '{assignment.AgentHandle}'.");

            var envelope = JsonSerializer.Serialize(new {
                attemptId = executionAttempt.AttemptId,
                taskId = stepId,
                revision = planRevision,
                agentHandle = agent.Handle,
                role = assignment.Role,
                allowGenericChildren = assignment.AllowGenericChildren,
                capability = authorization.Capability,
                charterSha256 = authorization.CharterSha256,
                canonicalBranch = string.IsNullOrWhiteSpace(canonicalBranch) ? null : canonicalBranch.Trim(),
                completionContract = new
                {
                    version = PlanAssignedWorkerCompletionContract.Version,
                    changedWork = PlanAssignedWorkerCompletionContract.ChangedWork,
                    verifiedNoOp = PlanAssignedWorkerCompletionContract.VerifiedNoOp,
                }
            });

            builder.AppendLine($"### {agent.Name} — {assignment.Role}");
            builder.AppendLine($"Call `delegate_roster_agent` with `agent_handle` set exactly to `{agent.Handle}`. Its `prompt` must contain this exact envelope, including its host-owned plan completion contract, on a top-level line:");
            builder.AppendLine($"{BackgroundAgentLaunchInfoResolver.AssignmentMarker}");
            builder.AppendLine(envelope);
            builder.AppendLine();
            builder.AppendLine("Inject the complete charter below into that worker prompt. SquadDash also requires the worker to read the authoritative charter file, so transcription differences cannot substitute for host-observed context:");
            builder.AppendLine(File.ReadAllText(charterPath));
            builder.AppendLine();
            foreach (var requiredPath in authorization.RequiredContextPaths)
            {
                var relativePath = Path.GetRelativePath(executionAttempt.WorkspacePath, requiredPath).Replace('\\', '/');
                builder.AppendLine(
                    $"Before working, read `{relativePath}` using the file-reading tool as a distinct tool call. " +
                    "SquadDash must observe this read; merely claiming it in the result is insufficient.");
            }
            builder.AppendLine(assignment.AllowGenericChildren
                ? "This assigned worker may spawn generic read-only research children. Children must not modify files, retain generic identity, and report through the assigned parent."
                : "This assigned worker must not spawn child workers.");
            builder.AppendLine("Before reporting a commit, the worker must run `git rev-parse --short HEAD` and copy that output exactly rather than retyping an abbreviated SHA from memory.");
            builder.AppendLine();
        }

        builder.AppendLine("After every assigned worker finishes, perform coordinator synthesis and return one task result.");
        builder.AppendLine("For user-facing narration and delegation activity labels, use the authoritative user-facing Step label supplied in the plan execution context. Keep raw task IDs only in the required structured fields and technical diagnostics; never shorten an ID into narrative labels such as `task006`.");
        builder.AppendLine("Treat every worker-reported commit SHA as untrusted handoff data. Immediately resolve it with `git rev-parse --verify \"<reported-sha>^{commit}\"`. If Git rejects it, ask that same worker to run `git rev-parse --short HEAD` and return the exact output; verify the correction before writing DECOMPOSE_STEP_RESULT_JSON.");
        builder.AppendLine($"Its DECOMPOSE_STEP_RESULT_JSON must include `executionAttemptId`: `{executionAttempt.AttemptId}`.");
        builder.AppendLine("It must also include `agentExecutions`, one object per assignment, with only `requestedAgent` and `actualPrimaryAgent` set to the assigned roster handle.");
        builder.AppendLine("Do not claim an `actualPrimaryAgent` merely because that agent was intended or appeared in an older transcript. Report it only after the current host-scoped delegation call completes; SquadDash validates that evidence independently.");
        builder.AppendLine("Do not report tool-call IDs or child lineage. Those values are host-internal evidence that SquadDash correlates and validates directly.");
        builder.AppendLine("The task is incomplete if any required assigned worker is missing, substituted, or unresolved.");
        return builder.ToString().TrimEnd();
    }

    internal static string BuildOrdinaryPromptContext(
        string squadFolderPath,
        string agentRoutingPolicy = PlanAgentRoutingPolicy.PlanExecutionOnly,
        bool allowExecutingPlanRevision = false,
        bool includePlanReviewActivityProtocol = true,
        string? userPrompt = null)
    {
        try
        {
            var path = EnsureMaterialized(squadFolderPath);
            var charter = HostInstructionStore.EnsureAvailable(
                squadFolderPath,
                HostInstructionKind.PlanningSpecialistCharter);
            var workspaceCharterPath = Path.Combine(
                squadFolderPath,
                "agents",
                SquadPlanningWorkspaceRepairService.AgentFolderName,
                "charter.md");
            var decisionsPath = Path.Combine(squadFolderPath, "decisions.md");
            var context = BuildOrdinaryPromptPointer(
                              path,
                              includePlanReviewActivityProtocol,
                              decisionsPath) +
                          BuildPendingPlanContext(squadFolderPath, includePlanReviewActivityProtocol) +
                          "\n\n" + PlanningSpecialistInstructions.BuildDelegationGuidance(
                              charter.WorkspaceProjectionPath,
                              File.Exists(workspaceCharterPath) ? workspaceCharterPath : null);
            var continuationContext = PlanContinuationPromptContext.Build(
                userPrompt,
                new PlanStore(squadFolderPath).LoadAll());
            if (!string.IsNullOrWhiteSpace(continuationContext))
                context += "\n\n" + continuationContext;
            var revisionContext = PlanRevisionPromptInjection.Build(
                squadFolderPath,
                includeExecutingPlan: allowExecutingPlanRevision);
            if (!string.IsNullOrWhiteSpace(revisionContext))
                context += "\n\n" + revisionContext;
            if (PlanAgentRoutingPolicy.Normalize(agentRoutingPolicy) == PlanAgentRoutingPolicy.Always)
            {
                context += "\n\n## Requested roster routing for ordinary prompts\n" +
                    "For every primary delegation to a qualified active roster member from `.squad/team.md`, use the host-provided " +
                    "`delegate_roster_agent` tool with that member's exact `agent_handle`. SquadDash validates this handle and launches " +
                    "the agent with its configured model profile and complete charter. Use the generic `task` tool only for genuinely " +
                    "temporary workers; temporary children must retain generic identity and report through their roster parent.";
            }
            return context;
        }
        catch (Exception ex)
        {
            SquadDashTrace.Write(TraceCategory.General,
                $"Could not materialize decomposition instructions in '{squadFolderPath}': {ex.Message}");
            var specification = LoadSpecification();
            return string.IsNullOrWhiteSpace(specification)
                ? "Large-task decomposition is unavailable for this turn; do not emit TASKS_JSON or DECOMPOSE_DECISION_JSON."
                : "The decomposition instruction file could not be materialized. Follow this embedded specification for this turn:\n\n" + specification;
        }
    }
}
