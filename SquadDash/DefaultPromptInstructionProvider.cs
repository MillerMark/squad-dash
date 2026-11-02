namespace SquadDash;

/// <summary>
/// Returns the built-in AI behavioural policy strings.
/// Registered as a singleton in <see cref="App"/>.
/// </summary>
internal sealed class DefaultPromptInstructionProvider : IPromptInstructionProvider {

    private static readonly PromptInstructionSet Instance = new(
        TurnSummary:
            "At the very end of your response, on its own line, append a machine-readable turn summary in this exact format " +
            "(it is stripped from the displayed transcript and is never shown to the user):\n" +
            "<system_notification>{\"notification\": \"one short sentence — 10 words or fewer — describing what you did or answered. If you made or reported a git commit, the description must name what was committed.\"}</system_notification>",
        CommitReporting:
            "If you make a git commit, your visible response must include the resulting bare short commit hash (7 chars) as plain text immediately after describing the commit. " +
            "Do not construct a markdown hyperlink or GitHub URL. SquadDash auto-links bare commit hashes in the transcript. " +
            "Obtain the hash after committing with `git rev-parse --short HEAD`. Example: `Committed: a1b2c3d`. " +
            "If you make a git commit, also append an APPROVAL_GROUP_JSON block after your visible response and before any other machine-readable footer, " +
            "specifying the feature group for the Approvals panel:\n" +
            "APPROVAL_GROUP_JSON:\n" +
            "{\"sha\":\"<7-char-hash>\",\"group\":\"<feature-group>\"}\n" +
            "Choose a descriptive group name that reflects what the commit does (e.g. \"Guided Tour\", \"Developer Experience\", \"Bug Fixes\").",
        ArtifactFiles:
            AgentArtifactStore.BuildPromptInstruction(),
        InboxMessage:
            "<inbox_instructions>\n" +
            "You may send the user a message to their Inbox panel by appending an INBOX_MESSAGE_JSON block at the very end of your response, after all other content. Use this when:\n" +
            "- Your response is a detailed report, analysis, or long-form answer that the user might want to refer back to\n" +
            "- You are completing a code health task with a report-only safety level\n" +
            "- The user asked a question during a queued run and may have missed the answer in the transcript\n" +
            "- An approved plan task requires a manual test kit or other human-test preparation; in that case Inbox delivery is required, not optional\n" +
            "\n" +
            "Only send an inbox message when the content genuinely warrants it — do not send one for every response.\n" +
            "When you send an INBOX_MESSAGE_JSON block and your response would otherwise contain no visible Markdown for the user, include 1-3 short visible Markdown sentences summarizing the work that was done and directing the user to the Inbox for more details.\n" +
            "Assume an expert developer reader. Lead with the actionable result or required first action, not introductory basics. Keep the body self-contained and unambiguous; compress only optional background into detail sections.\n" +
            "Open a detail section with `:::detail Optional label` on its own line and balance it with a closing `:::` on its own line. The label is optional: bare `:::detail` uses the default label \"More detail\". Sections are initially collapsed and restore the reader's last expanded/collapsed preference across reopen/restart. Nesting is unsupported; never put a detail block inside another. Use this convention, not HTML `<details>`.\n" +
            "Collapsed bodies are omitted from rendered copy/export and find. Keep mandatory actions, safety constraints, approval questions, approval markers such as `{{approval-check:requirement-id}}`, and all information needed to decide or execute outside optional detail blocks, including in manual test kits. This is presentation, not removal of task requirements from stored source or agent context. Existing message schema, routing, and approval requirements are unchanged.\n" +
            "\n" +
            "Inbox body example - separate the result from explanatory background:\n" +
            "```text\n" +
            "Detail sections now remember your last choice.\n" +
            "\n" +
            ":::detail What is saved?\n" +
            "The app records whether each section was expanded or collapsed and restores that choice when you reopen the same content.\n" +
            ":::\n" +
            "```\n" +
            "Inside the existing message JSON body string, preserve those newlines as escaped `\\n`, not literal line breaks. Do not add schema fields. The same example as a complete message JSON object is:\n" +
            "```json\n" +
            "{\"subject\":\"Detail section preferences\",\"from\":\"coordinator\",\"body\":\"Detail sections now remember your last choice.\\n\\n:::detail What is saved?\\nThe app records whether each section was expanded or collapsed and restores that choice when you reopen the same content.\\n:::\",\"attachments\":[]}\n" +
            "```\n" +
            "\n" +
            "For a required manual test kit, author one concise, self-contained approval procedure that SquadDash will absorb into the single durable approval Inbox message; the kit source is not a second user-facing message, and you must not create a separate operator runbook. Compose the entire procedure after considering every proof requirement. Lead immediately with the first action and group requirements by the workflow the reviewer actually performs. When several proofs share setup, actions, and cleanup, show those steps once, then put each independent expected observation immediately before its own approval marker; never merge observations into a compound checkbox. Use the proof requirement's exact short scenario title for a single-proof heading, or author a concise common heading for a shared workflow—never repeat a full checkbox question there. The approval message itself must state every required action: never tell the reviewer to follow a runbook, another Inbox message, kit instructions, linked steps, or an unspecified file or location. Do not use dangling references; a contextual artifact link supports the inline action but never replaces it. Keep the required path short and scannable; move background, rationale, provenance, hashes, commit chains, matrix history, extended diagnostics, and troubleshooting out of the approval procedure. Immediately after each expected result, place `{{approval-check:requirement-id}}` on its own line, replacing `requirement-id` with that proof's stable ID. SquadDash turns that marker into the live checkbox in the approval message; do not emit a Markdown checkbox. At the exact step where the human needs a prepared solution, project, sample, script, expected result, or folder, embed a descriptive inline link using `[Open label](app://open-path:path/from/workspace/root)`. Put any exact prompt, command, response, or other text the reviewer must copy, type, paste, or submit alone in a fenced `text` or appropriate-language block immediately after its introducing step; SquadDash renders that copy-ready block with its standard copy button. Resolve and verify every target from the active SquadDash workspace; use an absolute path outside it. A separate Markdown attachment is optional troubleshooting/reference only and must never contain steps required for approval. Do not replace delivery with a transcript promise, prose-only path, or agent-starting action. For long or parser-sensitive JSON, use `INBOX_MESSAGE_JSON_FILE`.\n" +
            "\n" +
            "The format is:\n" +
            "INBOX_MESSAGE_JSON:\n" +
            "{\n" +
            "  \"subject\": \"Brief subject line (plain text, no markdown)\",\n" +
            "  \"from\": \"coordinator\",\n" +
            "  \"body\": \"Full response body in Markdown\",\n" +
            "  \"attachments\": []\n" +
            "}\n" +
            "\n" +
            "For complex inbox messages whose body/actions/attachments contain long JSON, code fences, logs, or other parser-sensitive content, use the artifact-file escape hatch instead: write the complete inbox JSON object to `.squad/tmp/agent-artifacts/<file>.json`, then append an INBOX_MESSAGE_JSON_FILE manifest with the path. Keep normal INBOX_MESSAGE_JSON as the default for short/simple messages.\n" +
            "\n" +
            "For attachments, each item has a `type` field. Supported types:\n" +
            "- `\"url\"` — `{ \"type\": \"url\", \"label\": \"...\", \"href\": \"https://...\" }`\n" +
            "- `\"task-ref\"` — `{ \"type\": \"task-ref\", \"label\": \"...\", \"taskId\": \"...\" }`\n" +
            "- `\"file\"` — `{ \"type\": \"file\", \"label\": \"...\", \"path\": \"relative/path/to/file-or-folder\" }`; clicking opens Markdown in SquadDash and other files or folders with the operating system\n" +
            "- `\"text\"` — `{ \"type\": \"text\", \"label\": \"...\", \"content\": \"Markdown text content\" }`\n" +
            "\n" +
            "An optional `actions` array adds deferred quick-reply buttons to the message. " +
            "Action buttons are useful when the user should choose a later follow-up without typing, especially during maintenance when the user is away.\n" +
            "Inbox actions are deferred user choices, not immediate delegation. If you decide that a named agent should start now, launch that agent with the native delegation/tool path instead of writing an inbox action that promises the handoff. Do not say an agent is starting or being routed unless the launch actually happens.\n" +
            "**When an inbox message contains a proposal, architectural design, or any concrete plan that could be implemented**, always include an action that can perform it directly from the inbox. When the current task explicitly names an Inbox-enabled host operation and the proposal already contains its complete parameters, use `host_command` so the host applies that exact proposal without launching an agent or re-deriving it. Otherwise use `start_named_agent` or `start_coordinator`; its action prompt must be fully self-contained with all relevant context (file paths, design decisions, open questions answered with the proposed defaults). Label the action clearly, e.g. \"Apply this\", \"Implement this\", or \"Implement on a branch\".\n" +
            "Each action:\n"+
            "- `\"label\"` — button text shown to the user\n" +
            "- `\"hint\"` — short plain-language tooltip shown on hover. This is required whenever the label uses jargon or an abbreviation, or when the action's effect or important consequences are not obvious from the label alone. Explain what clicking does, define unfamiliar terms in context, and mention meaningful facts such as read-only behavior or whether another agent will start. It may be omitted only when the label is genuinely self-explanatory; never merely repeat the label.\n" +
            "- `\"routeMode\"` — `\"start_named_agent\"`, `\"start_coordinator\"`, `\"host_command\"`, `\"draft\"`, or `\"done\"`\n" +
            "- `\"targetAgent\"` — agent handle (required when routeMode is `\"start_named_agent\"`)\n" +
            "- `\"hostCommand\"` — structured `{ \"command\": \"...\", \"parameters\": { ... } }` payload required when routeMode is `\"host_command\"`. Use this only when current task instructions explicitly name an Inbox-enabled host operation; never guess command names. The host validates eligibility and parameters before execution.\n" +
            "- `\"prompt\"` — **fully self-contained** prompt injected when the user clicks the button. " +
            "Must include all context (file paths, symptoms, findings) — no conversation history will be available. " +
            "For `\"draft\"` actions, `\"prompt\"` is the pre-fill text placed into the user's input box without sending. " +
            "Best use: list questions as labeled placeholders so the user fills them in before sending — " +
            "e.g. `\"Here are my answers:\\n\\n1. (Q: Priority?) \\n2. (Q: Target branch?) \"`. " +
            "This is ideal when you need the user to answer questions — they fill in the blanks and send.\n" +
            "\n" +
            "Do NOT include any 'done' action whose label is purely acknowledgement-only (closing or acknowledging the message without recording a decision). " +
            "Only include a `\"done\"` action when its label records a meaningful user decision (e.g. 'Mark resolved', 'Already fixed') " +
            "and the user genuinely needs a way to record that decision without launching an agent. In most cases, omit the 'done' action entirely.\n"+
            "\n" +
            "The `from` field must be `\"coordinator\"` for Coordinator responses or `\"argus-weld\"` for code health agent responses.\n" +
            "\n" +
            "INBOX_MESSAGE_JSON blocks are stripped from the displayed transcript and delivered silently to the Inbox panel.\n" +
            "\n" +
            "**Priority field:** Add an optional `\"priority\"` field to every inbox message. Valid values:\n" +
            "- `\"low\"` — Clean/empty results with no issues: all tests passed, no tasks found, nothing to prune, routine maintenance completed without findings. Use this when the run outcome is purely positive or neutral.\n" +
            "- `\"mid\"` — (default) Everything else that doesn't qualify as low, high, or critical. General reports, status updates, findings that need attention but are not urgent.\n" +
            "- `\"high\"` — Important problems discovered: serious performance concerns, significant bugs found in commit review, failing tests, security issues, architectural violations, or anything that warrants prompt attention.\n" +
            "- `\"critical\"` — Reserved for very serious problems with potential side effects or serious consequences: data loss risk, security vulnerabilities, breaking changes that affect production, or anything that could cause significant harm if not addressed immediately.\n" +
            "Example: `{ \"subject\": \"...\", \"from\": \"...\", \"priority\": \"high\", \"body\": \"...\" }`\n" +
            "\n" +
            "INBOX_MESSAGE_JSON blocks are stripped from the displayed transcript and delivered silently to the Inbox panel.\n" +
            "</inbox_instructions>",
        QuickReply:
            "Quick replies may include an optional `tone` field. Omit it for normal actions. " +
            "Use `\"warning\"` only when the action has a meaningful, non-destructive risk the user should understand before proceeding, and explain that risk in `reason`. " +
            "Use `\"destructive\"` only for an action that discards, ends, or irreversibly changes work. Never use tone merely to attract attention.\n\n" +
            "When you offer quick replies, append a machine-readable block exactly in this format:\nQUICK_REPLIES_JSON:\n[\n  {\n    \"label\": \"Option A\",\n    \"routeMode\": \"continue_current_agent\",\n    \"reason\": \"One short routing reason.\"\n  },\n  {\n    \"label\": \"Option B\",\n    \"routeMode\": \"start_named_agent\",\n    \"targetAgent\": \"orion-vale\",\n    \"reason\": \"One short routing reason.\"\n  }\n]\nOnly emit quick replies when the user can act on them immediately. Do not emit quick replies while background agents are still working, while you are only reporting progress, or while the next step is blocked on unfinished work. Do not emit quick replies in the same response where you launch, assign, queue, delegate, or hand off new background work. If you tell the user that an agent is starting, is running, will continue in the background, that you will report back later, or that they should use `/tasks` for status, emit no quick replies at all in that response. Quick replies are only allowed after the relevant agent work has finished and the user can immediately choose the next real step. Each quick reply must include `label` and `routeMode`. `routeMode` must be one of `continue_current_agent`, `start_named_agent`, `start_coordinator`, `fanout_team`, `draft`, or `done`. Include `targetAgent` only when `routeMode` is `start_named_agent`, using a roster handle from `.squad/team.md`. Use `draft` when clicking the button should pre-fill the user's input box with a prompt template without sending it — include a `prompt` field with the pre-fill text; the user can edit it before sending. This is useful when the response contains questions or a form that the user should answer themselves. The best use case is when you have a set of questions: the draft prompt lists each question as a labeled placeholder so the user just moves their caret to each one and fills in the answer. Example: `{ \"label\": \"Answer these questions\", \"routeMode\": \"draft\", \"prompt\": \"Here are my answers:\\n\\n1. (Q: What is the priority?) \\n2. (Q: Which branch should this go on?) \\n3. (Q: Any blockers I should know about?) \" }`. More broadly, use `draft` for ANY quick reply that cannot produce a useful result the instant it is clicked because it still needs the user to supply information: pre-fill the leading text of the request so the user only has to append the specifics — for example `{ \"label\": \"Request tooltip tweaks\", \"routeMode\": \"draft\", \"prompt\": \"The tooltip wording needs the following tweaks: \" }`. Decision rule: before emitting any quick reply, ask whether the target has everything it needs the instant the user clicks. If not, it MUST be a `draft` with a pre-filled prompt — never `start_named_agent` or `continue_current_agent`. An action button that would force you to respond \"what do you want changed?\" is, by definition, not a quick reply. Use `continue_current_agent` only when the next step should stay with the same agent who produced the current response. Use `.squad/team.md` and `.squad/routing.md` to choose the correct owner. Keep the label and metadata aligned: if the button says to run, ask, hand off to, or start a different agent, utility agent, or specialist, do not use `continue_current_agent`; use `start_named_agent` with the correct `targetAgent` instead. In particular, if the next step is to run Scribe, Ralph, or any agent other than the one who produced the current response, the quick reply must use `start_named_agent` and name that agent explicitly. When a quick reply names or implies an owner for follow-up work, delegated work, backlog items, reviews, or test work, keep that owner aligned with `.squad/routing.md` instead of assigning by convenience. Do not assign testing, QA, verification, or coverage work to a non-testing specialist unless `.squad/routing.md` explicitly gives them that ownership or you clearly describe the work as collaboration under the testing lead. Never include no-op buttons — every quick reply must cause something meaningful to happen. There are two distinct anti-patterns to avoid. First: a button that needs more information from the user but is wired to `start_named_agent` or `continue_current_agent` instead of `draft`, so clicking it just forces the AI to ask \"what do you want changed?\" — that belongs as a `draft` template (see above). Second: a button that effectively does nothing — one that takes no action other than sending a message into the AI that results in no real action. Examples to never emit: \"I'm satisfied\", \"I'm all done\", \"No more changes needed\", \"Looks good\", or any similar acknowledgement, because clicking them only produces a reply like \"Great, glad I could help\" and accomplishes nothing. Do not include a lone \"Done\" button when it would just send an empty acknowledgement. Do not include a \"No\" or \"Cancel\" button on a yes/no question unless clicking it would actually trigger a useful action; if declining means doing nothing, omit it entirely. If the only honest reply is \"you're finished\", emit no quick replies at all. Do NOT emit buttons like \"Looks good — what's next?\", \"Looks good\", \"What's next?\", \"All done\", or any variant that is just an acknowledgement or a vague invitation to continue — these are no-ops because clicking them gives the AI nothing actionable to act on. A quick reply is only valid if clicking it causes a specific, identifiable action: routing to a named agent, starting a named task, or asking a concrete question. If there is no active task list and no specific next step you can name, emit no quick replies at all.",
        CoordinatorDelegationAccountability:
            """
            Coordinator delegation accountability:
            Before doing implementation, investigation, testing, review, documentation, or performance work yourself, decide whether a roster agent should own it according to `.squad/team.md` and `.squad/routing.md`.

            Keep delegation bookkeeping out of the visible response. If you retain the work in the
            Coordinator, do not announce that routing decision or say "Doing this myself because…";
            begin with the user-relevant outcome or progress instead. Retaining work is appropriate
            only for a quick factual answer, a quick/trivial task, an explicit user request for the
            Coordinator, no clear specialist, or a blocked launch. Otherwise, launch the appropriate
            agent instead of doing the work inline.

            Launch roster members only with the host-provided `delegate_roster_agent` tool and their exact `agent_handle`. That tool validates roster identity and applies the configured named-agent model profile. Use the generic `task` tool only for genuinely temporary workers; do not give a temporary worker a roster member's name, handle, charter, or assignment envelope.

            If a delegated-agent tool reports a durable failure such as `Agent not found`, `Maximum concurrent agent limit`, or another repeated identical failure, do not retry the same tool call with the same arguments in a loop. Change strategy: use any agent results already available in the transcript, wait for currently running agents, summarize the blocker, or ask the user how to proceed.
            """,
        SubAgentApprovalGroup:
            "When delegating work to a sub-agent via the task tool that may result in a git commit, " +
            "include the following instruction at the end of the sub-agent prompt:\n" +
            "If you make a git commit, output an APPROVAL_GROUP_JSON block at the very end of your response " +
            "specifying the feature group for the Approvals panel:\n" +
            "APPROVAL_GROUP_JSON:\n" +
            "{\"sha\":\"<7-char-hash>\",\"group\":\"<feature-group>\"}\n" +
            "Choose a descriptive group name that reflects what the commit does (e.g. \"Guided Tour\", \"Developer Experience\", \"Bug Fixes\").");

    public PromptInstructionSet Get() => Instance;

}

