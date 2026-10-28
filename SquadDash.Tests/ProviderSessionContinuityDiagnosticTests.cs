namespace SquadDash.Tests;

[TestFixture]
internal sealed class ProviderSessionContinuityDiagnosticTests
{
    [Test]
    public void ContainsContinuityToken_RequiresTheExactOpaqueToken()
    {
        const string token = "SQUADDASH-CONTINUITY-abc123";

        Assert.Multiple(() =>
        {
            Assert.That(
                ProviderSessionContinuityDiagnostic.ContainsContinuityToken($"The token is {token}.", token),
                Is.True);
            Assert.That(
                ProviderSessionContinuityDiagnostic.ContainsContinuityToken("I remember a continuity token.", token),
                Is.False);
            Assert.That(
                ProviderSessionContinuityDiagnostic.ContainsContinuityToken(null, token),
                Is.False);
        });
    }

    [Test]
    public void Presentation_ReportsRecoveredResumeAsRecoveryNotPass()
    {
        var result = new ProviderSessionContinuityResult(
            ProviderSessionContinuityStatus.ResumeFailedRecoverySucceeded,
            "Claude test profile",
            "initial-session-123456789",
            "recovery-session-987654321",
            ResumeReported: false,
            SessionReuseKind: "resume_failed_create",
            SessionResumeDurationMs: 125,
            InitialTurnDuration: TimeSpan.FromSeconds(2),
            ResumeTurnDuration: TimeSpan.FromSeconds(3),
            ContinuityTokenRetained: false,
            RecoverySucceeded: true,
            ErrorMessage: "Saved session expired.");

        var report = ProviderSessionContinuityPresentation.Build(result);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.False);
            Assert.That(report, Does.Contain("RECOVERED"));
            Assert.That(report, Does.Contain("does not count as successful session continuity"));
            Assert.That(report, Does.Contain("resume_failed_create"));
            Assert.That(report, Does.Contain("Saved session expired."));
        });
    }

    [Test]
    public void Presentation_ReportsRetainedTokenAsPass()
    {
        var result = new ProviderSessionContinuityResult(
            ProviderSessionContinuityStatus.Passed,
            "Ollama test profile",
            "session-1",
            "session-1",
            ResumeReported: true,
            SessionReuseKind: "provider_resume",
            SessionResumeDurationMs: 50,
            InitialTurnDuration: TimeSpan.FromSeconds(1),
            ResumeTurnDuration: TimeSpan.FromSeconds(1),
            ContinuityTokenRetained: true,
            RecoverySucceeded: false,
            ErrorMessage: null);

        var report = ProviderSessionContinuityPresentation.Build(result);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True);
            Assert.That(report, Does.StartWith("PASS"));
            Assert.That(report, Does.Contain("Continuity token retained: yes"));
        });
    }
}
