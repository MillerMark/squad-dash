using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanTaskVerificationResponseCaptureTests
{
    [Test]
    public void Capture_ValidVerdictFollowedByEmptyCompletion_PreservesVerdict()
    {
        var result = new PlanTaskVerificationResult(
            "PLAN-001",
            "PLAN-001-001",
            "revision-1",
            "abcdef1234567890",
            PlanTaskVerificationVerdict.Accepted,
            "Accepted.",
            [],
            [],
            "Tests passed.",
            []);
        var raw = PlanTaskVerificationResultParser.Marker + "\n" +
                  JsonSerializer.Serialize(result);

        var captured = PlanTaskVerificationResponseCapture.Capture(
            raw,
            new PlanTaskVerificationResponseCaptureState(null, null, null));
        var afterEmptyCompletion = PlanTaskVerificationResponseCapture.Capture(
            string.Empty,
            captured);

        Assert.Multiple(() =>
        {
            Assert.That(afterEmptyCompletion, Is.SameAs(captured));
            Assert.That(afterEmptyCompletion.RawResponse, Is.EqualTo(raw));
            Assert.That(afterEmptyCompletion.Result, Is.EqualTo(result));
            Assert.That(afterEmptyCompletion.Error, Is.Null);
        });
    }

    [Test]
    public void Capture_InvalidResponseBeforeVerdict_RecordsParseFailure()
    {
        var captured = PlanTaskVerificationResponseCapture.Capture(
            "verification prose only",
            new PlanTaskVerificationResponseCaptureState(null, null, null));

        Assert.Multiple(() =>
        {
            Assert.That(captured.RawResponse, Is.EqualTo("verification prose only"));
            Assert.That(captured.Result, Is.Null);
            Assert.That(captured.Error, Does.Contain(PlanTaskVerificationResultParser.Marker));
        });
    }

    [Test]
    public void Capture_ValidVerdictSurvivesNormalTranscriptAdjuncts()
    {
        var result = new PlanTaskVerificationResult(
            "PLAN-001",
            "PLAN-001-001",
            "revision-1",
            "abcdef1234567890",
            PlanTaskVerificationVerdict.Accepted,
            "Accepted.",
            [],
            [],
            "Tests passed.",
            []);
        var raw = $$"""
            PLAN_TASK_VERIFICATION_JSON:
            {{JsonSerializer.Serialize(result)}}

            <system_notification>{"notification":"Verification recovered."}</system_notification>

            HOST_COMMAND_JSON:
            [{"command":"stop_loop"}]
            """;

        var captured = PlanTaskVerificationResponseCapture.Capture(
            raw,
            new PlanTaskVerificationResponseCaptureState(null, null, null));

        Assert.Multiple(() =>
        {
            Assert.That(captured.Result, Is.EqualTo(result));
            Assert.That(captured.Error, Is.Null);
        });
    }

    [Test]
    public void Capture_LaterQuotedMarkerTextDoesNotHideEarlierValidVerdict()
    {
        var result = new PlanTaskVerificationResult(
            "PLAN-001",
            "PLAN-001-001",
            "revision-1",
            "abcdef1234567890",
            PlanTaskVerificationVerdict.Accepted,
            "Accepted.",
            [],
            [],
            "Tests passed.",
            []);
        var raw = PlanTaskVerificationResultParser.Marker + "\n" +
                  JsonSerializer.Serialize(result) + "\n\n" +
                  "The literal `PLAN_TASK_VERIFICATION_JSON:` marker was returned above.";

        var captured = PlanTaskVerificationResponseCapture.Capture(
            raw,
            new PlanTaskVerificationResponseCaptureState(null, null, null));

        Assert.That(captured.Result, Is.EqualTo(result));
    }

    [Test]
    public void Capture_LaterMalformedDuplicateDoesNotHideEarlierValidVerdict()
    {
        var result = new PlanTaskVerificationResult(
            "PLAN-001",
            "PLAN-001-001",
            "revision-1",
            "abcdef1234567890",
            PlanTaskVerificationVerdict.Accepted,
            "Accepted.",
            [],
            [],
            "Tests passed.",
            []);
        var raw = PlanTaskVerificationResultParser.Marker + "\n" +
                  JsonSerializer.Serialize(result) + "\n\n" +
                  PlanTaskVerificationResultParser.Marker + "\n{\"planId\":\"truncated\"";

        var captured = PlanTaskVerificationResponseCapture.Capture(
            raw,
            new PlanTaskVerificationResponseCaptureState(null, null, null));

        Assert.Multiple(() =>
        {
            Assert.That(captured.Result, Is.EqualTo(result));
            Assert.That(captured.Error, Is.Null);
        });
    }

    [Test]
    public void DelegatedVerificationCompletion_CapturesBareScopedVerdictDirectly()
    {
        var result = new PlanTaskVerificationResult(
            "PLAN-001",
            "PLAN-001-001",
            "revision-1",
            "abcdef1234567890",
            PlanTaskVerificationVerdict.Accepted,
            "Accepted.",
            [],
            [],
            "Tests passed.",
            []);
        var candidate = new DecomposeStepResult(
            "PLAN-001",
            "PLAN-001-001",
            "revision-1",
            "complete",
            "abcdef1234567890",
            "Implemented.",
            [],
            new DecomposeStepVerification("passed", "dotnet test", "green"),
            CompletionKind: DecomposeStepCompletionKind.Changed);
        var pending = new PendingTaskVerification(
            "PLAN-001",
            "PLAN-001-001",
            "revision-1",
            JsonSerializer.Serialize(candidate),
            "baseline",
            [],
            DateTimeOffset.UtcNow);
        var active = new ActiveLoopExecutionState(
            "loop.md",
            string.Empty,
            DecomposeGroupId: "PLAN-001",
            DecomposeRevision: "revision-1",
            PendingTaskVerification: pending,
            ActiveVerificationTaskId: "PLAN-001-001");
        var raw = JsonSerializer.Serialize(result);

        var handled = PlanTaskVerificationResponseCapture.TryCaptureDelegatedResult(
            raw,
            "PLAN-001",
            PlanWorkItemKinds.Verification,
            "PLAN-001-001",
            active,
            new PlanTaskVerificationResponseCaptureState(null, null, null),
            out var captured);

        Assert.Multiple(() =>
        {
            Assert.That(handled, Is.True);
            Assert.That(captured.RawResponse, Is.EqualTo(raw));
            Assert.That(captured.Result, Is.EqualTo(result));
            Assert.That(captured.Error, Is.Null);
        });
    }

    [Test]
    public void DelegatedCompletion_WithUnrelatedScope_IsNotCaptured()
    {
        var active = new ActiveLoopExecutionState(
            "loop.md",
            string.Empty,
            DecomposeGroupId: "PLAN-001",
            DecomposeRevision: "revision-1");
        var initial = new PlanTaskVerificationResponseCaptureState(null, null, null);

        var handled = PlanTaskVerificationResponseCapture.TryCaptureDelegatedResult(
            "{}",
            "PLAN-OTHER",
            PlanWorkItemKinds.Verification,
            "PLAN-OTHER-001",
            active,
            initial,
            out var captured);

        Assert.Multiple(() =>
        {
            Assert.That(handled, Is.False);
            Assert.That(captured, Is.SameAs(initial));
        });
    }
}
