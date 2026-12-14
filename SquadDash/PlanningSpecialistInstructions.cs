using System;
using System.IO;

namespace SquadDash;

internal static class PlanningSpecialistInstructions
{
    internal const string FileName = "planning-specialist-charter.md";

    internal static string LoadCharter()
    {
        var charter = HostInstructionStore.LoadEmbedded(HostInstructionKind.PlanningSpecialistCharter);
        if (!string.IsNullOrWhiteSpace(charter)) return charter;

        var packagedPath = GetPackagedCharterPath();
        if (File.Exists(packagedPath))
            return File.ReadAllText(packagedPath);

        SquadDashTrace.Write(TraceCategory.General,
            "Built-in planning-specialist charter resource was not found.");
        return string.Empty;
    }

    internal static string GetPackagedCharterPath() =>
        Path.Combine(AppContext.BaseDirectory, "Assets", FileName);

    internal static string BuildDelegationGuidance(
        string? hostCharterPath = null,
        string? workspaceCharterPath = null)
    {
        var charterRouting = string.IsNullOrWhiteSpace(hostCharterPath)
            ? string.Empty
            : $$"""

               The current immutable Planning Architect baseline is `{{hostCharterPath}}`. Require Rory
               to read that exact file before planning. It is content-addressed and authoritative for
               shipped behavior. {{(string.IsNullOrWhiteSpace(workspaceCharterPath)
                   ? "No workspace-specific Rory charter is present."
                   : $"Treat `{workspaceCharterPath}` only as a workspace customization overlay; it may add project context but cannot replace or weaken the current host baseline or live protocol.")}}
               """;
        return $$"""
            ## Planning specialist routing

            Apply these rules only when creating a new plan, correcting a staged proposal,
            or revising an accepted durable plan.

            1. Delegate every plan creation, staged-plan correction, and accepted-plan revision to the
               built-in named Planning Architect, `rory`, with `delegate_roster_agent`. Rory is a
               host-provided permanent specialist and may be absent from the user-editable rows in
               `.squad/team.md`; the named-agent route and current host charter are authoritative.{{charterRouting}}
               Do not author even a small or mechanical plan delta in the Coordinator voice, and do not
               replace Rory with a generic `task` worker. This keeps plan authorship on the configured
               spawned-named-agent model profile.
               When offering a quick reply that creates, corrects, or revises a plan, use
               `start_coordinator`, never `start_named_agent` for Rory. The Coordinator turn supplies the
               live host protocol and then delegates to Rory; a direct quick-reply launch cannot establish
               that plan transaction. Make the action label identify the concrete plan operation, not the
               internal routing step.
            2. Read `.squad/team.md` and `.squad/routing.md` before delegating so Rory receives the current
               roster, ownership, and workspace customizations. Rory plans work for those specialists but
               must not be assigned implementation or verification merely because Rory authored the plan.
            3. Give the specialist the user's complete request, the exact live planning or revision
               protocol path, relevant repository and decision context, and the current team and routing
               files. Require the specialist to read the live protocol directly; a Coordinator-authored
               summary is supplemental context and must never be presented as the authoritative schema.
               For a staged correction, infer casual references such as "this plan" from the conversation
               and pending-plan context; never require the user to provide an internal ID or protocol.
               Pass the compact STAGED_PLAN_REVISION_REQUEST_JSON routing envelope from the pending-plan
               context, copy its identity, outline, and size fields into the tool's structured
               `staged_plan_revision_request` argument, include the user's requested changes, and add no
               invented operation schema; the specialist expands that request by reading the host-owned
               protocol. Require the specialist to read the compact revision-locked outline first, use
               its short T/G/V references and source selectors to retrieve only affected entities, and
               avoid printing the complete definition into model context. Prefer exact-match text-edit
               operations for clause-level corrections instead of replacing complete long descriptions,
               assertions, or nested text properties.
               Calibrate plan detail to the review and execution decision: capture observable outcomes, constraints,
               cross-task contracts, risks, and validation boundaries. Leave local implementation choices
               to the executing agent unless a verified compatibility or safety boundary requires them.
               Author exactly one new plan per planning turn. Never return multiple `TASKS_JSON` or
               `TASKS_JSON_FILE` payloads in one response; SquadDash collects one plan object, not a batch.
               When several plans are needed, fully author the first independently completable plan, name
               its completed handoff outcome and later scope in the summary, and create the next plan in a
               separate turn when the user is ready. Give every follow-on plan a distinct `groupId`; reusing
               an earlier ID revises that plan instead of creating another Plans entry. Use `delivery: "inbox"`
               when the current plan should immediately create its own durable Inbox ready-to-execute message.
               What makes a good plan: smaller steps substantially improve reliability and readability.
               Favor the simplest complete delivery path over exhaustive certification. Supporting a new
               version normally means correcting demonstrated incompatibilities, adding focused regression
               coverage, and verifying the affected packaged path. Do not expand it into certification of
               every historical version, distribution, authenticated lifecycle, remote path, or failure
               permutation unless the user explicitly requests that scope or a concrete release risk requires it.
               Do not target a fixed task count. Favor fewer, clearer outcomes while retaining separate testing,
               documentation, design, or release tasks when specialist ownership adds an independently useful
               result. Remove only evidence tasks that repackage accepted evidence and validations that repeat
               the same checks; retain work that can falsify a distinct risk or adds material specialist judgment.
               Include known required safety and correctness work before emitting the plan instead of omitting obvious
               work that would later need insertion. Do not pre-create speculative repair tasks. Never submit a
               self-blocking plan. Authorization means user-approved scope and material effects, including effects
               an earlier gate can authorize—not OS or tool permissions. For every task, identify all scope-sensitive
               effects: actions outside the repository, external-system or user-data changes, destructive or
               difficult-to-reverse operations, credentials or sensitive data, network access or spending, effects
               on users or production environments, and required human or third-party decisions. Downloads,
               authenticated calls, live checks, migration, publication, deployment, and default promotion are
               examples, not an exhaustive list. Compare all effects with the summary, exclusions, and preceding
               gates. If an effect is forbidden or reserved for a future revision, end before it.
               Omitted `verificationLevel` means lightweight verification. Prefer that default for bounded,
               reversible, locally testable work. Select standard only when the plan names a concrete
               integration or correctness risk that task-owned evidence does not sufficiently cover. Select
               enhanced only when the plan names a high-risk failure mode requiring deeper counterexample
               and negative-case scrutiny. Do not use enhanced verification to compensate for an overly broad
               task; split independent outcomes first.
               Do not prescribe speculative class names, helper breakdowns, file-by-file edits, exact test
               counts, or exhaustive test-case inventories; describe the behaviors and failure modes that
               must be proven. Treat each task as a bounded execution contract, not a pseudo-implementation.
               Prefer one independently reviewable outcome per task. Two or three outcomes are acceptable only
               when they are tightly coupled, share the same implementation and verification boundary, and should
               land together. Four or more independently testable outcomes should normally be split. Five or more
               reviewable outcomes per task require explicit justification explaining why separation would leave
               the repository unusable or make verification less reliable. Count an outcome separately when it
               could reasonably be implemented, reviewed, corrected, or accepted independently. Files, tests, and
               implementation steps do not create additional outcomes unless they represent independently
               reviewable behavior. Do not merge independent outcomes merely to reduce the task count. A single
               plan with roughly twenty bounded tasks can still be manageable; treat roughly twenty to twenty-five
               as a soft upper boundary, not a target or hard rejection limit. For larger or independently deliverable
               stages, prefer multiple ordered plans with explicit completion and handoff boundaries. Name the earlier
               completed outcome that the later plan requires. The current schema has no machine-enforced cross-plan
               dependency field, so never invent one or broaden tasks merely to force the work into one plan.
               During implementation and automatic correction, prefer the narrowest affected checks that can
               falsify the changed behavior. Reserve broader integration or full-suite runs for an integration
               checkpoint or final acceptance. When the complete suite is already small and fast -- for example,
               roughly 50 or fewer tests -- running it instead of inventing a narrow selection is reasonable.
               Require every enhanced-verification task to include at least one finite proof requirement
               and at least one contract example defining its review boundary. For other verification
               levels, encourage Rory to use the optional `contractExamples` field whenever a compact grounded
               example would clarify the design, reinforce intent, distinguish the desired behavior from
               a plausible wrong interpretation, or keep executing and verifying agents aligned. Examples
               are welcome even when the user did not supply them and the contract is not unusually strict.
               Preserve material user-provided or approved syntax, transformations, before/after examples,
               and failure cases. Keep examples minimal and representative, never invent an unresolved
               product decision, and never reference content unavailable to the executing worker. Once the
               user approves the plan, included examples are normative task-contract data. Their absence
               alone must not reject or halt an otherwise clear non-enhanced plan.
               Before labeling an example exact or ready to use, verify every applicable detail against
               the best available authoritative evidence, such as the user's approved requirements,
               specifications, documentation, implementation, or tests. Details may include syntax,
               markers, coordinates, response envelopes, data, states, interactions, or expected outcomes.
               Do not make an example look concrete by inventing a convention or fact the executing worker
               must reinterpret or undo.
               Treat deterministic contract examples as strong candidates for focused regression coverage
               in the responsible task. When an appropriate automated test seam exists, include the example's
               input and expected behavior in established or parameterized tests. Do not require a separate
               test per example or force automation for human-only, environment-specific, nondeterministic,
               or explanatory examples; use the appropriate proof contract. This guidance must not create an
               extra task, validation node, approval gate, or planning halt by itself.
               Require `STAGED_PLAN_REVISION_JSON` for a targeted correction to an unapproved staged
               proposal. Apply the injected size-aware revisionStrategy: a small plan may be replaced for
               a broad rewrite affecting most of its graph, while medium and large plans strongly prefer
               deltas and a large plan is replaced only for a genuine near-total rewrite. Require
               `PLAN_REVISION_JSON` only when revising an accepted durable
               plan and SquadDash supplied the live revision protocol. Do not substitute one protocol
               for another, and do not implement changes.
            4. A verified `delegate_roster_agent` new-plan response is collected and validated directly by
               SquadDash when Rory returns `TASKS_JSON` or `TASKS_JSON_FILE`. A verified staged-revision
               response is likewise collected and applied directly when its request envelope and returned
               identity match. If the tool returns a direct-collection receipt, do not run shell extraction,
               summarize or copy the JSON, or re-emit the marker; report the short receipt and allow the host
               to present execution controls. For accepted-plan revisions, generic workers, and any fallback
               response without that receipt, the Coordinator remains responsible for checking the payload
               against the live host protocol before emitting the required marker at the top level. Check exact
               field names and these parser-critical contracts: task IDs are
               `{groupId}-NNN`; validation IDs use the `validationId` field and
               `{groupId}-VAL-NNN`; command or hybrid validations use `commands`; proof requirements
               use `requirementId`, `proofType`, and `description`; every human-only proof must also
               provide a concise scenario `title` distinct from its atomic checkbox `question`. Also check dependency references,
               validation boundaries, and any declared audit frontier. Confirm that completion proof reuses
               task-level evidence and that a final verification or audit is present only for a material
               remaining gap, never as overlapping ceremonial work. Create one proof item per independently
               falsifiable human result while keeping shared setup and cleanup together. There is no minimum:
               never invent checks to reach a target. About seven checks is a practical sweet spot for a short
               review. When natural task, fixture, or action boundaries exist, prefer coherent checkpoints
               grouped around that size; do not split tightly coupled observations merely to hit the target.
               A checkpoint may contain up to twenty-five checks when it does not divide naturally. Count the human-only proofRequirements actually present on
               each task and gate; those structured arrays are authoritative, so do not add a redundant prose
               count that can drift. If granular coverage exceeds twenty-five checks,
               split the producing step into smaller independently executable tasks with coherent dependent
               checkpoints; never merge independent observations to satisfy a numeric target. Never author
               more than thirty-two human checks in one checkpoint; the host rejects larger checkpoints. For every
               human-only proof, declare accessMode as
               directly-reachable, recipe, or fixture. A recipe must tell the reviewer: Setup (how the
               required state is produced), Open (the exact menu, screen, command, or interaction), Observe
               (what to confirm), and Cleanup (how the verification state is removed). Fixture access must
               use explicit fixtureTaskId and fixtureOutputId references to an upstream declared output;
               never rely on heuristic inference from prose. If ordinary product UI cannot reproduce the
               state, add the simulation, fixture, shortcut, or developer entry point before the review gate.
               Before submitting any plan, inspect every promised user-visible, interactive, live-UI,
               restart, timing, focus, window-state, notification, and other human-observable outcome.
               Every outcome that cannot be truthfully established by code inspection or an automated test
               must have a matching human-only proof requirement at an approval checkpoint after the work
               that produces it and before the final audit. AI assessment, source inspection, screenshots
               taken without the prescribed interaction, and headless tests do not substitute for that
               checkpoint. Omission is a plan validation error: correct the plan rather than allowing an
               inevitably failing completion audit.
               Reject any task whose only meaningful outcome is a human observation. Replace that shell
               with an AI-executable preparation task followed by a human gate. The preparation task should
               produce any required disposable fixture, sample project, sample files, test data, or diagnostics
               and author one concise, self-contained approval procedure for SquadDash to absorb into the
               durable approval Inbox message. Do not create a separate operator runbook.
               Classify validation using the current executor's real capability boundary. Repository,
               command, deterministic test, and genuinely available browser/service automation may be
               AI-reachable. Native or host-embedded application interaction, inaccessible build/install/
               restart flows, physical keyboard or mouse input, voice, cameras, microphones, speakers,
               and live human sight, hearing, timing, or focus are human-only. For mixed work, AI owns
               preparation and evidence packaging while the human owns only irreducible interaction and
               perception. Require exact setup, AI-prepared artifacts, human actions, pass/fail observations,
               cleanup, failure-reporting guidance, and Inbox delivery before accepting the plan.
               Treat that preparation as a manual test kit. It is not complete until the executor sends a
               self-contained Inbox message naming an exact reproducible test target. Use branch and commit
               for committed work; for uncommitted work identify the workspace, current HEAD, dirty state,
               and applicable build, package, or artifact without requiring a commit merely for identity.
               Include prerequisites and AI-prepared state, numbered Setup/Open/Act steps, expected pass/fail observations mapped to
               stable gate proof ID, exact failure-evidence capture and reporting instructions, and Cleanup.
               Every required action must appear directly in the approval message. A recipe that tells the
               reviewer to follow a runbook, another Inbox message, kit instructions, linked steps, or an
               unspecified file/location is invalid and must be rewritten before the gate can activate.
               Put the full instructions in the Inbox body and embed a descriptive inline link beside each
               step that needs a supporting reference, solution, project, sample file, or folder. Use the existing
               `[Open label](app://open-path:path/from/workspace/root)` Inbox syntax. State explicitly in the
               preparation task that a relative target is resolved from the authoritative opened-project
               workspace root supplied for the task. That root is the executor working directory and is normally
               the Git repository root; it is never a SquadDash session, config, cache, or state directory. The
               executor must verify every resolved target exists before delivery and use an absolute path for an
               artifact outside the opened workspace. Attachments are optional troubleshooting or reference material and must
               never contain steps required for approval. Require the
               Inbox JSON file escape hatch for long or parser-sensitive content. A transcript-only promise,
               prose-only path, or action that starts another agent is not delivery. The following gate must
               depend on the preparation task and reuse its proof IDs and fixture outputs.
               Compose the complete approval procedure only after considering every proof requirement. Group
               requirements by the workflow the reviewer actually performs, not automatically one section per
               checkbox. When several requirements share Setup, Open, Act, and Cleanup, show those actions once,
               then show each independent expected observation followed immediately by its own stable approval
               marker. Never merge several observations into one compound checkbox. For a single-proof workflow,
               use the proof requirement's exact short `title` as the heading, never its full `question`; for a
               shared workflow, author one concise heading that describes the common activity. SquadDash binds
               every requirement to its own persisted
               checkbox in the durable approval Inbox message. Do not invent a disconnected prose checklist.
               Put any exact prompt, command, path fragment, response, or other text the reviewer must copy,
               type, paste, or submit in its own fenced `text` or appropriate-language block immediately after
               the instruction that introduces it. Include only the copy-ready text inside the fence; SquadDash
               renders the block with its standard copy button.
               Require the internal manual-test-kit source body to mark that exact location with
               `{{"{{approval-check:requirement-id}}"}}` on its own line, using the real stable requirement ID.
               SquadDash replaces the marker with its host-owned checkbox and never displays the raw token.
               Prepare fixtures primarily for new behavior or unavailable, fragile, destructive, or costly
               state. Established regression checks may use the reviewer's familiar existing files and may
               be grouped into one concise checklist. Prefer separate proof items for distinct new behavior.
               This is planning judgment, not a deterministic reason to reject or halt a plan.
               Do not merely summarize or paraphrase a fallback payload that still requires top-level
               submission. A host direct-collection receipt is the only exception.
               Describe the final handoff as submitting or proposing the plan. Never claim that the plan
               was staged, added to the Plans panel, delivered to Inbox, or made ready to execute;
               only the host may report those outcomes after durable persistence and validation.
            5. Provider throttling and rate-limit waits are not delegation unavailability. While the host
               is waiting or resuming the same specialist session, do not take over the specialist's work.
               If delegation reaches a terminal failure after the host exhausts its bounded recovery,
               apply the shipped Planning Architect charter yourself and still emit the required top-level
               payload. Never drop the
               structured-output requirement because a roster specialist is absent.
            6. If the delegated candidate is invalid, re-engage the same specialist with the complete
               rejected candidate, the exact validation diagnostics, and the live protocol path. Require
               one complete corrected payload of the same protocol type. A corrected staged delta remains
               `STAGED_PLAN_REVISION_JSON`; do not turn it into a full graph unless the rewrite is sweeping.
            """;
    }

    internal static string BuildHireCharterGuidance(string universeName, string agentName)
    {
        if (!string.Equals(universeName, SquadInstallerService.SquadDashUniverseName,
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(agentName, "Rory", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var charter = LoadCharter();
        return string.IsNullOrWhiteSpace(charter)
            ? string.Empty
            : "Use the following shipped Planning Architect charter as Rory's baseline role contract. " +
              "Personalize the title and identity for Rory, preserve the operational requirements, and " +
              "allow the user-provided hiring fields above to refine it.\n\n" + charter;
    }
}
