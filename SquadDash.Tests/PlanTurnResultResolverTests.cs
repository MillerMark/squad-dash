using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanTurnResultResolverTests
{
    [Test]
    public void EmptyCoordinatorResponse_UsesSuccessfulCurrentTurnDelegatedVerificationVerdict()
    {
        var verdict = VerificationJson();

        var resolved = PlanTurnResultResolver.Resolve(
            string.Empty,
            [new PlanTurnResultCandidate(
                "call-verifier",
                "delegate_roster_agent",
                verdict,
                IsCompleted: true,
                Success: true)]);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.Text, Is.EqualTo(verdict));
            Assert.That(resolved.Source, Is.EqualTo(PlanTurnResultSource.DelegatedAgentResult));
            Assert.That(resolved.ToolCallId, Is.EqualTo("call-verifier"));
            Assert.That(
                PlanTaskVerificationResultParser.TryParse(resolved.Text, out var result, out _),
                Is.True);
            Assert.That(result!.Verdict, Is.EqualTo(PlanTaskVerificationVerdict.Accepted));
        });
    }

    [Test]
    public void CoordinatorProtocolResult_WinsOverDelegatedToolOutput()
    {
        var coordinator = VerificationJson(summary: "Coordinator result");
        var delegated = VerificationJson(summary: "Delegated result");

        var resolved = PlanTurnResultResolver.Resolve(
            coordinator,
            [new PlanTurnResultCandidate(
                "call-verifier",
                "delegate_roster_agent",
                delegated,
                IsCompleted: true,
                Success: true)]);

        Assert.That(resolved, Is.EqualTo(new PlanTurnResultResolution(
            coordinator,
            PlanTurnResultSource.CoordinatorResponse)));
    }

    [TestCase(false, true, "delegate_roster_agent")]
    [TestCase(true, false, "delegate_roster_agent")]
    [TestCase(true, true, "task")]
    public void IneligibleToolOutput_IsNeverAdopted(
        bool completed,
        bool success,
        string toolName)
    {
        var resolved = PlanTurnResultResolver.Resolve(
            string.Empty,
            [new PlanTurnResultCandidate(
                "call-verifier",
                toolName,
                VerificationJson(),
                completed,
                success)]);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.Text, Is.Empty);
            Assert.That(resolved.Source, Is.EqualTo(PlanTurnResultSource.None));
        });
    }

    [Test]
    public void DelegatedProseWithoutProtocol_IsNotMisclassifiedAsVerification()
    {
        var resolved = PlanTurnResultResolver.Resolve(
            null,
            [new PlanTurnResultCandidate(
                "call-verifier",
                "delegate_roster_agent",
                "The tests look good to me.",
                IsCompleted: true,
                Success: true)]);

        Assert.That(resolved.Source, Is.EqualTo(PlanTurnResultSource.None));
    }

    [Test]
    public void PersistedDelegatedVerdict_IsRecoveredOnlyForExactPlanTaskRevisionAndCommit()
    {
        var candidate = new PlanTurnResultCandidate(
            "call-verifier",
            "delegate_roster_agent",
            VerificationJson(),
            IsCompleted: true,
            Success: true);

        var found = PlanTurnResultResolver.TryRecoverVerification(
            [candidate],
            "PLAN-001",
            "PLAN-001-003",
            "revision-1",
            "abcdef1",
            out var recovered);
        var stale = PlanTurnResultResolver.TryRecoverVerification(
            [candidate],
            "PLAN-001",
            "PLAN-001-003",
            "revision-2",
            "abcdef1",
            out _);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(recovered!.Result.Verdict, Is.EqualTo(PlanTaskVerificationVerdict.Accepted));
            Assert.That(recovered.ToolCallId, Is.EqualTo("call-verifier"));
            Assert.That(stale, Is.False);
        });
    }

    [Test]
    public void PersistedVerificationAgentReport_IsRecoveredWithoutRepeatingReview()
    {
        var found = PlanTurnResultResolver.TryRecoverVerificationFromAgentReports(
            [new PlanDelegatedVerificationReportCandidate(
                "thread-verifier",
                "PLAN-001",
                PlanWorkItemKinds.Verification,
                "PLAN-001-003",
                VerificationJson(),
                ReviewerAgentHandle: "fact-checker",
                ReviewerDisplayName: "Verity Cross",
                ReviewerIdentityVerified: true)],
            "PLAN-001",
            "PLAN-001-003",
            "revision-1",
            "abcdef1",
            out var recovered);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(recovered!.Result.Verdict, Is.EqualTo(PlanTaskVerificationVerdict.Accepted));
            Assert.That(recovered.ToolCallId, Is.EqualTo("thread-verifier"));
            Assert.That(recovered.ReviewerAgentHandle, Is.EqualTo("fact-checker"));
            Assert.That(recovered.ReviewerDisplayName, Is.EqualTo("Verity Cross"));
            Assert.That(recovered.ReviewerIdentityVerified, Is.True);
        });
    }

    [TestCase("PLAN-OTHER", PlanWorkItemKinds.Verification, "PLAN-001-003")]
    [TestCase("PLAN-001", PlanWorkItemKinds.Implementation, "PLAN-001-003")]
    [TestCase("PLAN-001", PlanWorkItemKinds.Verification, "PLAN-001-004")]
    public void PersistedAgentReport_RequiresExactDurableVerificationScope(
        string planId,
        string workItemKind,
        string workItemId)
    {
        var found = PlanTurnResultResolver.TryRecoverVerificationFromAgentReports(
            [new PlanDelegatedVerificationReportCandidate(
                "thread-verifier",
                planId,
                workItemKind,
                workItemId,
                VerificationJson())],
            "PLAN-001",
            "PLAN-001-003",
            "revision-1",
            "abcdef1",
            out _);

        Assert.That(found, Is.False);
    }

    private static string VerificationJson(string summary = "Accepted")
    {
        var result = new PlanTaskVerificationResult(
            "PLAN-001",
            "PLAN-001-003",
            "revision-1",
            "abcdef1234567890",
            PlanTaskVerificationVerdict.Accepted,
            summary,
            [],
            [],
            "Tests cover the change.",
            []);
        return "```PLAN_TASK_VERIFICATION_JSON\n" +
               JsonSerializer.Serialize(result, new JsonSerializerOptions
               {
                   PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
               }) +
               "\n```";
    }
}
