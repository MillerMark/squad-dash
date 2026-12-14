using System.Threading;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanningSpecialistInstructionsTests
{
    [Test]
    public void LivePlanningProtocol_EncouragesSmallVerifiableStepsWithoutHardTaskLimit()
    {
        var protocol = DecomposePlanningInstructions.LoadSpecification().ReplaceLineEndings("\n");

        Assert.Multiple(() =>
        {
            Assert.That(protocol, Does.Contain("Prefer one independently reviewable outcome per task"));
            Assert.That(protocol, Does.Contain("Two or three outcomes are acceptable only"));
            Assert.That(protocol, Does.Contain("Four or more independently testable outcomes should normally be split"));
            Assert.That(protocol, Does.Match("Five or more\\s+reviewable outcomes per task require explicit justification"));
            Assert.That(protocol, Does.Contain("implemented, reviewed, corrected, or accepted independently"));
            Assert.That(protocol, Does.Match("Smaller steps substantially improve reliability and readability"));
            Assert.That(protocol, Does.Contain("roughly twenty to twenty-five"));
            Assert.That(protocol, Does.Contain("soft upper boundary"));
            Assert.That(protocol, Does.Contain("Do not target a fixed task count"));
            Assert.That(protocol, Does.Contain("Emit exactly one new plan per planning turn"));
            Assert.That(protocol, Does.Contain("SquadDash collects one plan object, not a batch"));
            Assert.That(protocol, Does.Contain("Create each later plan in a separate planning turn"));
            Assert.That(protocol, Does.Contain("Give every follow-on plan"));
            Assert.That(protocol, Does.Contain("a distinct `groupId`"));
            Assert.That(protocol, Does.Contain("specialist-owned testing, documentation, design, or release work"));
            Assert.That(protocol, Does.Contain("simplest complete delivery path"));
            Assert.That(protocol, Does.Contain("does not by itself require certifying every historical version"));
            Assert.That(protocol, Does.Contain("Never submit a self-blocking plan"));
            Assert.That(protocol, Does.Match("not operating-system or\\s+tool permissions"));
            Assert.That(protocol, Does.Contain("machine-enforced cross-plan dependency field"));
            Assert.That(protocol, Does.Match("multiple\\s+ordered plans with explicit completion\\s+and handoff boundaries"));
            Assert.That(protocol, Does.Contain("narrowest affected checks"));
            Assert.That(protocol, Does.Contain("roughly 50 or fewer tests"));
            Assert.That(protocol, Does.Contain("Do not use enhanced verification to compensate"));
        });
    }

    [Test, Apartment(ApartmentState.STA)]
    public void LoadCharter_LiteralExampleRendersThroughSelectedTaskCopyAndFind() =>
        MarkdownDetailAuthoringExampleAssertions.PlanningExampleUsesInspectorConsumers(
            PlanningSpecialistInstructions.LoadCharter(), selectedPlan: false);

    [Test]
    public void LoadCharter_DefinesCreationRevisionAndNonImplementationContracts()
    {
        var charter = PlanningSpecialistInstructions.LoadCharter().ReplaceLineEndings("\n");

        Assert.Multiple(() =>
        {
            Assert.That(charter, Does.Contain("# Planning Architect"));
            Assert.That(charter, Does.Contain("`TASKS_JSON`"));
            Assert.That(charter, Does.Contain("`PLAN_REVISION_JSON`"));
            Assert.That(charter, Does.Contain("unapproved staged proposal"));
            Assert.That(charter, Does.Contain("`STAGED_PLAN_REVISION_JSON`"));
            Assert.That(charter, Does.Contain("`STAGED_PLAN_REVISION_REQUEST_JSON`"));
            Assert.That(charter, Does.Contain("complete replacement `TASKS_JSON`"));
            Assert.That(charter, Does.Contain("accepted durable plan"));
            Assert.That(charter, Does.Contain("never use it to correct a staged proposal"));
            Assert.That(charter, Does.Contain("`.squad/team.md`"));
            Assert.That(charter, Does.Contain("`.squad/routing.md`"));
            Assert.That(charter, Does.Contain("Never implement source changes"));
            Assert.That(charter, Does.Contain("cheap, non-mutating final verification or audit"));
            Assert.That(charter, Does.Contain("never add both with substantially overlapping scope"));
            Assert.That(charter, Does.Contain("There\n  is no minimum"));
            Assert.That(charter, Does.Contain("About seven checks is a practical sweet spot"));
            Assert.That(charter, Does.Contain("up to twenty-five checks"));
            Assert.That(charter, Does.Contain("coverage exceeds\n  twenty-five checks"));
            Assert.That(charter, Does.Contain("more\n  than thirty-two human checks"));
            Assert.That(charter, Does.Contain("producing plan step is too broad"));
            Assert.That(charter, Does.Contain("Did every required scenario pass?"));
            Assert.That(charter, Does.Contain("## Protocol Conformance Preflight"));
            Assert.That(charter, Does.Contain("Read the live host-owned planning or revision protocol directly"));
            Assert.That(charter, Does.Contain("Never treat a Coordinator-authored schema summary"));
            Assert.That(charter, Does.Contain("exact property names"));
            Assert.That(charter, Does.Contain("Never claim that the plan was staged"));
            Assert.That(charter, Does.Contain("Only SquadDash can"));
            Assert.That(charter, Does.Contain("verified new-plan `TASKS_JSON` or `TASKS_JSON_FILE`"));
            Assert.That(charter, Does.Contain("must not extract, summarize, or re-emit a directly collected payload"));
            Assert.That(charter, Does.Contain("`staged_plan_revision_request` correlation metadata"));
            Assert.That(charter, Does.Contain("exact-match text-edit operations"));
            Assert.That(charter, Does.Contain("revision-locked outline"));
            Assert.That(charter, Does.Contain("`T1`, `G1`, and `V1`"));
            Assert.That(charter, Does.Contain("Use `targetRef`"));
            Assert.That(charter, Does.Contain("size-aware revision strategy"));
            Assert.That(charter, Does.Contain("Calibrate detail to the approval decision"));
            Assert.That(charter, Does.Contain("number of tests"));
            Assert.That(charter, Does.Contain("bounded execution contract"));
            Assert.That(charter, Does.Contain("Prefer one independently reviewable outcome per task"));
            Assert.That(charter, Does.Match("Five\\s+or more reviewable outcomes per task require explicit justification"));
            Assert.That(charter, Does.Match("implemented, reviewed, corrected, or accepted\\s+independently"));
            Assert.That(charter, Does.Contain("Smaller steps substantially improve reliability and readability"));
            Assert.That(charter, Does.Contain("roughly twenty to twenty-five"));
            Assert.That(charter, Does.Contain("soft upper boundary"));
            Assert.That(charter, Does.Contain("Do not target a fixed task count"));
            Assert.That(charter, Does.Contain("Author exactly one new plan per planning turn"));
            Assert.That(charter, Does.Contain("SquadDash collects one plan object, not a batch"));
            Assert.That(charter, Does.Contain("Create the next plan in a separate turn"));
            Assert.That(charter, Does.Contain("Give every follow-on"));
            Assert.That(charter, Does.Contain("a distinct `groupId`"));
            Assert.That(charter, Does.Contain("simplest complete delivery path"));
            Assert.That(charter, Does.Contain("Never submit a self-blocking plan"));
            Assert.That(charter, Does.Contain("examples, not an exhaustive list"));
            Assert.That(charter, Does.Match("multiple\\s+ordered plans with explicit completion\\s+and handoff boundaries"));
            Assert.That(charter, Does.Contain("narrowest affected checks"));
            Assert.That(charter, Does.Contain("roughly 50 or fewer tests"));
            Assert.That(charter, Does.Contain("Do not use enhanced verification to compensate"));
            Assert.That(charter, Does.Contain("general presentation Markdown only in `tasks[].description`"));
            Assert.That(charter, Does.Contain("Keep every other plan property plain text"));
            Assert.That(charter, Does.Contain("existing plan `summary` value"));
            Assert.That(charter, Does.Not.Contain("Format only `tasks[].description` as presentation Markdown"));
            Assert.That(charter, Does.Contain("Assume an expert developer reader"));
            Assert.That(charter, Does.Contain(":::detail Why not window-local state?"));
            Assert.That(charter, Does.Contain("across reopen/restart"));
            Assert.That(charter, Does.Contain("is unsupported; never put a detail block inside another"));
            Assert.That(charter, Does.Contain("Collapsed bodies are omitted from rendered copy/export and find"));
            Assert.That(charter, Does.Contain("Never add backticks or fences to structured"));
            Assert.That(charter, Does.Contain("least-complex complete outcome"));
            Assert.That(charter, Does.Contain("minimum\n  viable implementation relative to the full request"));
            Assert.That(charter, Does.Contain("deterministic host behavior"));
            Assert.That(charter, Does.Contain("hypothetical future platform problem"));
            Assert.That(charter, Does.Contain("Specialist availability alone decides neither outcome"));
            Assert.That(charter, Does.Contain("functionality, implementation\n  integrity, safety"));
            Assert.That(charter, Does.Contain("browser or UI automation"));
            Assert.That(charter, Does.Contain("normal product or current workspace already provides sufficient\n  test state"));
            Assert.That(charter, Does.Contain("Use `contractExamples` proactively"));
            Assert.That(charter, Does.Contain("plausible wrong interpretation"));
            Assert.That(charter, Does.Contain("not reserved only for strict syntax contracts"));
            Assert.That(charter, Does.Contain("absence alone is never a reason to reject or"));
            Assert.That(charter, Does.Contain("strong candidate for focused regression coverage"));
            Assert.That(charter, Does.Contain("does not itself justify another"));
            Assert.That(charter, Does.Contain("only meaningful outcome is a human observation"));
            Assert.That(charter, Does.Contain("Do not create a separate operator runbook"));
            Assert.That(charter, Does.Contain("group proofs that share setup, actions, and cleanup"));
            Assert.That(charter, Does.Contain("separate proof item for each independently falsifiable human observation"));
            Assert.That(charter, Does.Contain("Shared setup and cleanup should appear once"));
            Assert.That(charter, Does.Contain("SquadDash Inbox"));
            Assert.That(charter, Does.Contain("chronologically in\n  the durable approval Inbox message"));
            Assert.That(charter, Does.Contain("source kit is internal staging"));
            Assert.That(charter, Does.Contain("authoritative opened-project workspace root"));
            Assert.That(charter, Does.Contain("never a SquadDash session, config, cache, or"));
            Assert.That(charter, Does.Contain("verify every link target before delivery"));
            Assert.That(charter, Does.Contain("absolute path"));
            Assert.That(charter, Does.Contain("exactly one accountable primary agent"));
            Assert.That(charter, Does.Contain("separate dependent"));
            Assert.That(charter, Does.Contain("Never hide required execution in prose"));
            Assert.That(charter, Does.Contain("Omission means\n  lightweight verification"));
            Assert.That(charter, Does.Contain("Select standard only when the plan names a concrete"));
            Assert.That(charter, Does.Contain("Select enhanced only when the plan names a high-risk failure"));
        });
    }

    [Test]
    public void LivePlanningProtocol_ExplainsGranularHumanChecksAndTaskSplittingThreshold()
    {
        var protocol = DecomposePlanningInstructions.LoadSpecification().ReplaceLineEndings("\n");

        Assert.Multiple(() =>
        {
            Assert.That(protocol, Does.Contain("grammatically singular question is still non-atomic"));
            Assert.That(protocol, Does.Contain("three independently reportable outcomes"));
            Assert.That(protocol, Does.Contain("Shared setup and cleanup belong once"));
            Assert.That(protocol, Does.Contain("There is no minimum"));
            Assert.That(protocol, Does.Contain("About seven checks is a practical"));
            Assert.That(protocol, Does.Contain("up to twenty-five checks"));
            Assert.That(protocol, Does.Contain("exceeds twenty-five checks"));
            Assert.That(protocol, Does.Contain("more than thirty-two human checks"));
            Assert.That(protocol, Does.Contain("producing task is too broad"));
            Assert.That(protocol, Does.Contain("smaller independently executable tasks"));
        });
    }

    [Test]
    public void BuildDelegationGuidance_RequiresBuiltInRoryAndForbidsCoordinatorPlanning()
    {
        var guidance = PlanningSpecialistInstructions.BuildDelegationGuidance()
            .ReplaceLineEndings("\n");

        Assert.Multiple(() =>
        {
            Assert.That(guidance, Does.Contain("`.squad/team.md`"));
            Assert.That(guidance, Does.Contain("`.squad/routing.md`"));
            Assert.That(guidance, Does.Contain("`delegate_roster_agent`"));
            Assert.That(guidance, Does.Contain("built-in named Planning Architect, `rory`"));
            Assert.That(guidance, Does.Contain("`start_coordinator`, never `start_named_agent` for Rory"));
            Assert.That(guidance, Does.Contain("direct quick-reply launch cannot establish"));
            Assert.That(guidance, Does.Contain("Do not author even a small or mechanical plan delta"));
            Assert.That(guidance, Does.Contain("do not\n   replace Rory with a generic `task` worker"));
            Assert.That(guidance, Does.Contain("STAGED_PLAN_REVISION_REQUEST_JSON routing"));
            Assert.That(guidance, Does.Contain("`staged_plan_revision_request` argument"));
            Assert.That(guidance, Does.Contain("add no\n   invented operation schema"));
            Assert.That(guidance, Does.Match("exact-match text-edit\\s+operations"));
            Assert.That(guidance, Does.Contain("casual references such as \"this plan\""));
            Assert.That(guidance, Does.Contain("short T/G/V references"));
            Assert.That(guidance, Does.Contain("size-aware revisionStrategy"));
            Assert.That(guidance, Does.Contain("`PLAN_REVISION_JSON` only when revising an accepted durable\n   plan"));
            Assert.That(guidance, Does.Contain("Do not substitute one protocol\n   for another"));
            Assert.That(guidance, Does.Contain("new-plan response is collected and validated directly by\n   SquadDash"));
            Assert.That(guidance, Does.Contain("do not run shell extraction"));
            Assert.That(guidance, Does.Contain("summarize or copy the JSON"));
            Assert.That(guidance, Does.Contain("required marker at the top level"));
            Assert.That(guidance, Does.Contain("Never drop the\n   structured-output requirement"));
            Assert.That(guidance, Does.Contain("rate-limit waits are not delegation unavailability"));
            Assert.That(guidance, Does.Contain("do not take over the specialist's work"));
            Assert.That(guidance, Does.Contain("read the live protocol directly"));
            Assert.That(guidance, Does.Contain("`{groupId}-NNN`"));
            Assert.That(guidance, Does.Contain("`{groupId}-VAL-NNN`"));
            Assert.That(guidance, Does.Contain("`validationId` field"));
            Assert.That(guidance, Does.Contain("`requirementId`, `proofType`, and `description`"));
            Assert.That(guidance, Does.Contain("one proof item per independently"));
            Assert.That(guidance, Does.Contain("There is no minimum"));
            Assert.That(guidance, Does.Contain("About seven checks is a practical sweet spot"));
            Assert.That(guidance, Does.Contain("up to twenty-five checks"));
            Assert.That(guidance, Does.Contain("coverage exceeds twenty-five checks"));
            Assert.That(guidance, Does.Contain("more than thirty-two human checks"));
            Assert.That(guidance, Does.Contain("split the producing step"));
            Assert.That(guidance, Does.Contain("rejected candidate"));
            Assert.That(guidance, Does.Contain("one complete corrected payload"));
            Assert.That(guidance, Does.Contain("Never claim that the plan"));
            Assert.That(guidance, Does.Contain("only the host may report those outcomes"));
            Assert.That(guidance, Does.Contain("Calibrate plan detail to the review and execution decision"));
            Assert.That(guidance, Does.Contain("Prefer one independently reviewable outcome per task"));
            Assert.That(guidance, Does.Match("Five or more\\s+reviewable outcomes per task require explicit justification"));
            Assert.That(guidance, Does.Contain("implemented, reviewed, corrected, or accepted independently"));
            Assert.That(guidance, Does.Contain("smaller steps substantially improve reliability and readability"));
            Assert.That(guidance, Does.Contain("roughly twenty to twenty-five"));
            Assert.That(guidance, Does.Contain("soft upper boundary"));
            Assert.That(guidance, Does.Contain("simplest complete delivery path"));
            Assert.That(guidance, Does.Contain("Do not target a fixed task count"));
            Assert.That(guidance, Does.Contain("Author exactly one new plan per planning turn"));
            Assert.That(guidance, Does.Contain("SquadDash collects one plan object, not a batch"));
            Assert.That(guidance, Does.Contain("create the next plan in a"));
            Assert.That(guidance, Does.Contain("separate turn when the user is ready"));
            Assert.That(guidance, Does.Contain("Give every follow-on plan a distinct `groupId`"));
            Assert.That(guidance, Does.Contain("specialist ownership adds an independently useful"));
            Assert.That(guidance, Does.Match("Never submit a\\s+self-blocking plan"));
            Assert.That(guidance, Does.Match("multiple\\s+ordered plans with explicit completion\\s+and handoff boundaries"));
            Assert.That(guidance, Does.Contain("not OS or tool permissions"));
            Assert.That(guidance, Does.Contain("examples, not an exhaustive list"));
            Assert.That(guidance, Does.Contain("no machine-enforced cross-plan"));
            Assert.That(guidance, Does.Contain("narrowest affected checks"));
            Assert.That(guidance, Does.Contain("roughly 50 or fewer tests"));
            Assert.That(guidance, Does.Contain("Do not use enhanced verification to compensate"));
            Assert.That(guidance, Does.Contain("Require every enhanced-verification task"));
            Assert.That(guidance, Does.Contain("at least one contract example defining its review boundary"));
            Assert.That(guidance, Does.Contain("optional `contractExamples` field"));
            Assert.That(guidance, Does.Contain("Examples\n   are welcome even when the user did not supply them"));
            Assert.That(guidance, Does.Contain("absence\n   alone must not reject or halt an otherwise clear non-enhanced plan"));
            Assert.That(guidance, Does.Contain("strong candidates for focused regression coverage"));
            Assert.That(guidance, Does.Contain("extra task, validation node, approval gate, or planning halt"));
            Assert.That(guidance, Does.Contain("only meaningful outcome is a human observation"));
            Assert.That(guidance, Does.Contain("Do not create a separate operator runbook"));
            Assert.That(guidance, Does.Contain("Never merge several observations into one compound checkbox"));
            Assert.That(guidance, Does.Contain("renders the block with its standard copy button"));
            Assert.That(guidance, Does.Contain("durable approval Inbox message"));
            Assert.That(guidance, Does.Contain("Established regression checks may use the reviewer's familiar existing files"));
            Assert.That(guidance, Does.Contain("not a deterministic reason to reject or halt a plan"));
            Assert.That(guidance, Does.Contain("Compose the complete approval procedure"));
            Assert.That(guidance, Does.Contain("checkbox in the durable approval Inbox message"));
            Assert.That(guidance, Does.Contain("{{approval-check:requirement-id}}"));
            Assert.That(guidance, Does.Contain("authoritative opened-project"));
            Assert.That(guidance, Does.Contain("never a SquadDash session, config, cache, or state directory"));
            Assert.That(guidance, Does.Contain("executor must verify every resolved target exists before delivery"));
            Assert.That(guidance, Does.Contain("absolute path"));
            Assert.That(guidance, Does.Contain("Omitted `verificationLevel` means lightweight verification"));
            Assert.That(guidance, Does.Contain("Select standard only when the plan names a concrete"));
            Assert.That(guidance, Does.Contain("Select\n   enhanced only when the plan names a high-risk failure mode"));
        });
    }

    [Test]
    public void BuildDelegationGuidance_MakesCurrentBaselineAuthoritativeAndWorkspaceCharterAnOverlay()
    {
        const string hostPath = @"C:\host\hash\planning-specialist-charter.md";
        const string workspacePath = @"D:\repo\.squad\agents\rory\charter.md";

        var guidance = PlanningSpecialistInstructions.BuildDelegationGuidance(hostPath, workspacePath);

        Assert.Multiple(() =>
        {
            Assert.That(guidance, Does.Contain(hostPath));
            Assert.That(guidance, Does.Contain(workspacePath));
            Assert.That(guidance, Does.Contain("current immutable Planning Architect baseline"));
            Assert.That(guidance, Does.Contain("workspace customization overlay"));
            Assert.That(guidance, Does.Contain("cannot replace or weaken"));
        });
    }

    [Test]
    public void BuildHireCharterGuidance_AppliesOnlyToSquadDashRory()
    {
        var rory = PlanningSpecialistInstructions.BuildHireCharterGuidance(
            SquadInstallerService.SquadDashUniverseName,
            "Rory");
        var otherAgent = PlanningSpecialistInstructions.BuildHireCharterGuidance(
            SquadInstallerService.SquadDashUniverseName,
            "Orion Vale");
        var otherUniverse = PlanningSpecialistInstructions.BuildHireCharterGuidance(
            "Another Universe",
            "Rory");

        Assert.Multiple(() =>
        {
            Assert.That(rory, Does.Contain("Rory's baseline role contract"));
            Assert.That(rory, Does.Contain("# Planning Architect"));
            Assert.That(otherAgent, Is.Empty);
            Assert.That(otherUniverse, Is.Empty);
        });
    }

    [Test]
    public void EmbeddedUniverse_AdvertisesRoryAsPlanningArchitect()
    {
        var universe = SquadInstallerService.LoadEmbeddedSquadDashMdPublic()?.ReplaceLineEndings("\n");
        var profiles = SquadInstallerService.LoadEmbeddedSquadDashProfilesMdPublic()?.ReplaceLineEndings("\n");

        Assert.Multiple(() =>
        {
            Assert.That(universe, Does.Contain("### Rory\n**Role:** Planning Architect"));
            Assert.That(profiles, Does.Contain("SquadDash plan creation using the live `TASKS_JSON` protocol"));
            Assert.That(universe, Does.Contain("correcting staged proposals with compact revision-anchored, property-level deltas"));
            Assert.That(profiles, Does.Contain("Staged-proposal correction using compact, revision-anchored property-level `STAGED_PLAN_REVISION_JSON` deltas"));
            Assert.That(profiles, Does.Contain("Accepted-plan revision using the separately injected live `PLAN_REVISION_JSON` protocol"));
        });
    }
}
