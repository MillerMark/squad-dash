using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanValidationTurnRecoveryPolicyTests
{
    [TestCase(1, PlanValidationTurnAction.RetryProvider)]
    [TestCase(2, PlanValidationTurnAction.Fail)]
    public void ProviderFailure_UsesOneBoundedRetry(
        int retryCount,
        PlanValidationTurnAction expected)
    {
        var decision = PlanValidationTurnRecoveryPolicy.Resolve(
            retryCount,
            "provider stopped",
            resultRepairCount: 0,
            hasResult: false,
            resultError: null,
            contractError: null);

        Assert.That(decision.Action, Is.EqualTo(expected));
    }

    [Test]
    public void MissingResult_FirstFailureRequestsRepair()
    {
        var decision = PlanValidationTurnRecoveryPolicy.Resolve(
            providerRetryCount: 0,
            providerFailureReason: null,
            resultRepairCount: 0,
            hasResult: false,
            resultError: "Missing PLAN_VALIDATION_RESULT_JSON.",
            contractError: null);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action,
                Is.EqualTo(PlanValidationTurnAction.RequestResultRepair));
            Assert.That(decision.NextRepairCount, Is.EqualTo(1));
            Assert.That(decision.Reason, Does.Contain("PLAN_VALIDATION_RESULT_JSON"));
        });
    }

    [Test]
    public void ContractMismatch_AfterRepairFailsWithCompleteReason()
    {
        var decision = PlanValidationTurnRecoveryPolicy.Resolve(
            providerRetryCount: 0,
            providerFailureReason: null,
            resultRepairCount: 1,
            hasResult: true,
            resultError: null,
            contractError: "Unknown assertion target 'GATE-2'.");

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(PlanValidationTurnAction.Fail));
            Assert.That(decision.Reason, Does.Contain("approved evidence contract"));
            Assert.That(decision.Reason, Does.Contain("GATE-2"));
        });
    }

    [Test]
    public void ValidResult_IsAcceptedWithoutReadingRetryCounters()
    {
        var decision = PlanValidationTurnRecoveryPolicy.Resolve(
            providerRetryCount: 0,
            providerFailureReason: null,
            resultRepairCount: 9,
            hasResult: true,
            resultError: null,
            contractError: null);

        Assert.That(decision.Action, Is.EqualTo(PlanValidationTurnAction.AcceptResult));
    }

    [TestCase(0, null, PlanValidationPromptKind.Initial)]
    [TestCase(1, "Missing result", PlanValidationPromptKind.ResultRepair)]
    [TestCase(1, "", PlanValidationPromptKind.Initial)]
    public void PromptSelection_IsOwnedByValidationPolicy(
        int repairCount,
        string? repairReason,
        PlanValidationPromptKind expected)
    {
        Assert.That(
            PlanValidationTurnRecoveryPolicy.SelectPrompt(repairCount, repairReason),
            Is.EqualTo(expected));
    }

    [TestCase(false, ProviderFailureCategory.Unknown, PlanValidationProviderFailureAction.Ignore)]
    [TestCase(true, ProviderFailureCategory.Unknown, PlanValidationProviderFailureAction.Record)]
    public void ProviderClassification_IsOwnedByPolicy(
        bool confirmed,
        ProviderFailureCategory category,
        PlanValidationProviderFailureAction expected)
    {
        var decision = PlanValidationTurnRecoveryPolicy.ResolveProviderFailure(
            confirmed,
            category,
            existingFailureReason: null,
            existingRetryCount: 0);

        Assert.That(decision.Action, Is.EqualTo(expected));
    }
}
