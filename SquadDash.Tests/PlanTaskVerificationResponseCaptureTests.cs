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
}
