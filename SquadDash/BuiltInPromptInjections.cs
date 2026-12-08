using System.Collections.Generic;

namespace SquadDash;

/// <summary>
/// Defines the built-in <see cref="TriggeredPromptInjection"/> entries that ship with
/// SquadDash.  These are registered automatically in every workspace, so a brand-new
/// install picks up Squad conventions (tasks file location, priority format, etc.)
/// without the AI having to infer them from conversation history.
/// </summary>
internal static class BuiltInPromptInjections {

    // ── Tasks ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Fires when the user mentions tasks, todos, a backlog, or a checklist.
    /// Teaches the AI exactly where to put the tasks file and what format to use,
    /// so that a fresh install on any project works correctly on the first attempt.
    /// </summary>
    internal static readonly TriggeredPromptInjection Tasks = new(
        Id:      "builtin:tasks-guidance",
        // Voice dictation can split compound words: "to do", "to dos", "check list", "back log"
        Pattern: @"\b(task|tasks|todo|todos|to[\s\-]do|to[\s\-]dos|backlog|back\s+log|checklist|check\s+list|task\s+list|add\s+a\s+task|new\s+task|create\s+a\s+task)\b",
        InjectionText:
            """
            If the user is asking to create, add, update, view, or manage tasks or a task list:
            - The tasks file for this workspace lives at `{workspaceFolder}\.squad\tasks.md`
            - If the file does not exist yet, create it at that exact path — do not create it in a subfolder, repo root, or any other location
            - Use this priority-section format (emoji must match exactly):
              ## 🔴 High Priority
              ## 🟡 Mid Priority
              ## 🟢 Low Priority
            - Each open task is a line: `- [ ] Task description`
            - Completed tasks use `- [x]` and should be placed under a `## ✅ Done` section at the bottom
            - Owner tags are optional and written as ` *(Owner: agent-handle)*` at the end of the task line
            - If a task has a description or additional context, add it as indented lines immediately below the task line (2-space indent). This description is shown in the Tasks panel hover preview. Example:
              - [ ] Fix the login timeout bug
                Happens when the session token expires mid-request. Check token refresh logic
                in AuthService and add a retry on 401 before showing the error to the user.
            """);

    // ── Code Health ────────────────────────────────────────────────────────

    /// <summary>
    /// Fires when the user mentions code health mode, idle tasks, or the while-you-were-away report.
    /// Teaches the AI where the code health config lives and what format it uses.
    /// </summary>
    internal static readonly TriggeredPromptInjection Maintenance = new(
        Id:      "builtin:code-health-guidance",
        Pattern: @"\b(code[\s-]?health|maintenance\s+mode|maintenance\s+task|maintenance\.md|idle\s+task|while\s+(I\s+was|you\s+were)\s+(away|gone|out)|background\s+task)\b",
        InjectionText:
            """
            For code health tasks that run during idle time:
            - Shipped Code Health tasks come from SquadDash's built-in catalog
            - Workspace-wide settings are at `{workspaceFolder}\.squad\code-health.md`
            - User changes to shipped tasks are stored in `.squad\code-health-overrides.md`; workspace-specific tasks belong in `.squad\code-health-custom.md`
            - `enabled_on_idle: false` means manual-only; `enabled_on_idle: true` lets tasks run automatically after the idle threshold
            - Each task has a `safety:` level: `report-only` (no file changes), `branch` (new branch per task), or `direct` (current branch)
            - Task frequency is controlled by `frequency: daily`, `frequency: per-commit`, or `frequency: always`
            - The code health agent's transcript records all activity during a code health session
            """);

    // ── Plans ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Fires when the user expresses explicit plan-creation intent
    /// (e.g. "create a plan for X", "draft a plan", "plan out the migration").
    /// Injects a mandate to emit TASKS_JSON rather than implementing inline.
    /// Discussion-only uses ("I plan to…", "what's the plan?") do not match this pattern.
    /// </summary>
    internal static readonly TriggeredPromptInjection Plans = new(
        Id:      "builtin:plan-creation-guidance",
        Pattern: @"\b(?:create|draft|devise|prepare|make|write|design|propose|outline|generate|formulate|produce)\s+(?:(?:me|us|for\s+me|for\s+us)\s+)?(?:(?:a|an|the)\s+)?plan\b|\bplan\s+out\b",
        InjectionText:
            """
            The user has explicitly requested plan creation. You must emit TASKS_JSON for this request.
            Even if the work could fit in one turn, emit TASKS_JSON because the user explicitly asked for a plan — this keeps planning separate from implementation and lets SquadDash validate and save the plan before execution.
            Read `{workspaceFolder}\.squad\instructions\decompose-planning.md` for the exact TASKS_JSON schema and required fields.
            Follow the Planning specialist routing instructions in the supplemental planning context: prefer the workspace's active planning specialist, otherwise use SquadDash's shipped fallback Planning Architect charter.
            A verified Planning Architect response containing TASKS_JSON or TASKS_JSON_FILE is collected directly by SquadDash. When delegate_roster_agent returns the host collection receipt, do not extract, summarize, or re-emit the JSON; report only that host validation is in progress. If delegation falls back without that receipt, the Coordinator must validate the complete candidate against the live protocol and emit TASKS_JSON at the top level. Use TASKS_JSON_FILE only for the specification's file-backed size escape hatch, and never use SQUADDASH_ARTIFACT_JSON for a plan. Check exact task, gate, and validation property names and required fields; exact task and validation ID grammar; assignment object shape; dependency references; gate and validation boundaries; commands collections; and proof-contract fields. If validation fails, return the complete rejected candidate and exact diagnostics available to the same planning specialist and request one complete corrected payload.
            Do not implement anything in this response — only propose the plan via TASKS_JSON.
            """);

    internal static IReadOnlyList<TriggeredPromptInjection> All { get; } = [
        Tasks,
        Maintenance,
        Plans,
    ];
}


