using System;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class ExceptionTraceFormatterTests {
    [Test]
    public void Format_PreservesTypeHResultAndInnerExceptionWhenMessageIsEmpty() {
        var exception = new Exception(
            string.Empty,
            new InvalidOperationException("native speech loader failed"));

        var result = ExceptionTraceFormatter.Format(exception);

        Assert.Multiple(() => {
            Assert.That(result, Does.Contain("type=System.Exception"));
            Assert.That(result, Does.Contain("hresult=0x80131500"));
            Assert.That(result, Does.Contain("System.InvalidOperationException"));
            Assert.That(result, Does.Contain("native speech loader failed"));
            Assert.That(result, Does.Not.Contain("\r"));
            Assert.That(result, Does.Not.Contain("\n"));
        });
    }

    [Test]
    public void Format_PreservesStackTraceOnOnePhysicalLine() {
        Exception exception;
        try {
            ThrowForTrace();
            throw new AssertionException("Expected ThrowForTrace to throw.");
        }
        catch (InvalidOperationException ex) {
            exception = ex;
        }

        var result = ExceptionTraceFormatter.Format(exception);

        Assert.Multiple(() => {
            Assert.That(result, Does.Contain(nameof(ThrowForTrace)));
            Assert.That(result, Does.Contain(" | "));
            Assert.That(result, Does.Not.Contain("\r"));
            Assert.That(result, Does.Not.Contain("\n"));
        });
    }

    private static void ThrowForTrace() =>
        throw new InvalidOperationException("speech startup failed");
}
