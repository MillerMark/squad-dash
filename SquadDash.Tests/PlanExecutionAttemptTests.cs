using System;
using System.IO;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanExecutionAttemptTests
{
    [Test]
    public void StartedMessage_UsesHumanStepAndAgentLabelsWithoutAttemptId()
    {
        var message = PlanExecutionAttemptPresentation.BuildStartedMessage(
            "9",
            "Wire native Squad installation into missing-install UI",
            "Lyra Morn");

        Assert.Multiple(() =>
        {
            Assert.That(message, Is.EqualTo(
                "Lyra Morn started Step 9: Wire native Squad installation into missing-install UI."));
            Assert.That(message, Does.Not.Contain("attempt"));
            Assert.That(message, Does.Not.Match("[0-9a-f]{32}"));
        });
    }

    [Test]
    public void StartedMessage_DescribesExplicitGenericRoutingWithoutInternalIds()
    {
        var message = PlanExecutionAttemptPresentation.BuildStartedMessage(
            "3",
            "Verify generated output",
            assignedAgentDisplayName: null);

        Assert.That(message, Is.EqualTo(
            "A generic worker started Step 3: Verify generated output."));
    }

    [Test]
    public void FreshAttemptPrompt_PrefersVerifiedNoOpWithoutTurningTheAuditIntoAPlanStop()
    {
        var prompt = PlanFreshAttemptPrompt.Build(
            "PLAN-20260728",
            "PLAN-20260728-002",
            "rev-2",
            "closed attempt",
            "current routing context");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("current inspected snapshot"));
            Assert.That(prompt, Does.Contain("Do not attribute concurrent commits"));
            Assert.That(prompt, Does.Contain("make no edits and return a `verified-no-op` result"));
            Assert.That(prompt, Does.Contain("Otherwise create or adopt the one clean changed result"));
            Assert.That(prompt, Does.Contain("Do not interrupt the plan merely because this audit is needed"));
        });
    }

    [Test]
    public void InterruptedContinuationPrompt_RequiresFreshIdentityAndPreservesCompletedWork()
    {
        var prompt = PlanFreshAttemptPrompt.BuildInterruptedContinuation(
            "PLAN-20260728",
            "PLAN-20260728-002",
            "rev-2",
            "fresh routing context");

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("prior attempt is closed"));
            Assert.That(prompt, Does.Contain("Preserve existing commits"));
            Assert.That(prompt, Does.Contain("complete only what remains"));
            Assert.That(prompt, Does.Contain("using the new `executionAttemptId`"));
            Assert.That(prompt, Does.Contain("fresh routing context"));
        });
    }

    [Test]
    public void FindAuthorization_IsBoundToAttemptTaskRevisionHandleAndCapability()
    {
        var authorization = new PlanExecutionAssignmentAttempt(
            "talia-rune", "SDK", false, "capability", "charter.md", "hash", []);
        var attempt = new PlanExecutionAttemptState(
            "attempt-1", "PLAN-20260728", "PLAN-20260728-001", "rev-1",
            TestContext.CurrentContext.WorkDirectory, DateTimeOffset.UtcNow, [authorization]);

        Assert.That(attempt.FindAuthorization(
            "attempt-1", "PLAN-20260728-001", "rev-1", "talia-rune", "capability"), Is.Not.Null);
        Assert.That(attempt.FindAuthorization(
            "old-attempt", "PLAN-20260728-001", "rev-1", "talia-rune", "capability"), Is.Null);
        Assert.That(attempt.FindAuthorization(
            "attempt-1", "PLAN-20260728-001", "rev-1", "talia-rune", "copied-wrong-capability"), Is.Null);
    }

    [Test]
    public void ContextEvidence_AcceptsOnlyStructuredFileReadTools()
    {
        using var readArgs = JsonDocument.Parse("""{"path":".squad/agents/talia-rune/history.md"}""");
        var workspace = TestContext.CurrentContext.WorkDirectory;
        var read = PlanContextReadEvidence.TryResolveFullPath(new SquadSdkEvent {
            ToolName = "view",
            Args = readArgs.RootElement.Clone()
        }, workspace);
        var shell = PlanContextReadEvidence.TryResolveFullPath(new SquadSdkEvent {
            ToolName = "exec_command",
            Command = "type .squad\\agents\\talia-rune\\history.md",
            Args = readArgs.RootElement.Clone()
        }, workspace);

        Assert.Multiple(() => {
            Assert.That(read, Does.EndWith("history.md"));
            Assert.That(shell, Is.Null, "Shell text is model-controlled and must not count as structured read evidence.");
        });
    }

    [Test]
    public void RoutingContext_IsBoundToTheCurrentIterationAttempt()
    {
        var squad = Path.Combine(Path.GetTempPath(), "squaddash-routing-attempt-" + Guid.NewGuid().ToString("N"));
        var agentFolder = Path.Combine(squad, "agents", "talia-rune");
        Directory.CreateDirectory(agentFolder);
        try
        {
            File.WriteAllText(Path.Combine(squad, "team.md"), """
                | Name | Role | Charter | Status |
                |---|---|---|---|
                | Talia Rune | SDK | agents/talia-rune/charter.md | active |
                """);
            const string charter = "# Talia\nOwn the SDK boundary.";
            var charterPath = Path.Combine(agentFolder, "charter.md");
            File.WriteAllText(charterPath, charter);
            var authorization = new PlanExecutionAssignmentAttempt(
                "talia-rune", "SDK", false, "cap", charterPath,
                PlanExecutionAttemptState.Sha256(charter), []);
            var attempt = new PlanExecutionAttemptState(
                "attempt-task-2", "PLAN-20260728", "PLAN-20260728-002", "rev-2",
                Path.GetDirectoryName(squad)!, DateTimeOffset.UtcNow, [authorization]);

            var context = DecomposePlanningInstructions.BuildPlanStepRoutingContext(
                squad,
                "PLAN-20260728-002",
                "Implement task two",
                "Task two details",
                [new DecomposedAgentAssignment("talia-rune", "SDK", false)],
                "rev-2",
                attempt,
                canonicalBranch: "feature/canonical-plan");

            Assert.Multiple(() => {
                Assert.That(context, Does.Contain("attempt-task-2"));
                Assert.That(context, Does.Contain("PLAN-20260728-002"));
                Assert.That(context, Does.Not.Contain("PLAN-20260728-001"));
                Assert.That(context, Does.Contain(charter));
                Assert.That(context, Does.Contain("\"canonicalBranch\":\"feature/canonical-plan\""));
                Assert.That(context, Does.Contain("must not create or switch branches"));
                Assert.That(context, Does.Contain("Treat every worker-reported commit SHA as untrusted"));
                Assert.That(context, Does.Contain("git rev-parse --verify"));
                Assert.That(context, Does.Contain("ask that same worker"));
                Assert.That(context, Does.Contain("starts with no launch failures"));
                Assert.That(context, Does.Contain("do not waive the assignment"));
                Assert.That(context, Does.Contain("Before modifying files"));
                Assert.That(context, Does.Contain("do not manufacture edits, tests, documentation, or an empty commit"));
                Assert.That(context, Does.Contain("return a complete `verified-no-op` result"));
                Assert.That(context, Does.Contain("At completion, run git status"));
                Assert.That(context, Does.Contain("Do not leave task-owned files uncommitted"));
                Assert.That(context, Does.Contain("starting HEAD already satisfied every requirement"));
                Assert.That(context, Does.Contain("not evidence of a no-op"));
                Assert.That(context, Does.Contain("do not interrupt the plan"));
                Assert.That(context, Does.Contain("use the authoritative user-facing Step label"));
                Assert.That(context, Does.Contain("never shorten an ID into narrative labels such as `task006`"));
                Assert.That(context, Does.Contain("Do not claim an `actualPrimaryAgent`"));
            });
        }
        finally
        {
            Directory.Delete(squad, recursive: true);
        }
    }
}
