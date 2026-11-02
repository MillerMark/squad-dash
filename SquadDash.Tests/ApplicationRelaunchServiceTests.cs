using System.ComponentModel;
using System.Diagnostics;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class ApplicationRelaunchServiceTests {
    [Test]
    public void Guard_OrdinarySession_DoesNotThrow() {
        Assert.DoesNotThrow(() =>
            ApplicationRelaunchService.ThrowIfReviewRelaunchForbidden(isReviewActive: false));
    }

    [Test]
    public void Guard_ReviewSession_ThrowsExplicitIsolationFailure() {
        var error = Assert.Throws<InvalidOperationException>(() =>
            ApplicationRelaunchService.ThrowIfReviewRelaunchForbidden(isReviewActive: true));

        Assert.That(error!.Message, Does.Contain("review isolation cannot be guaranteed"));
    }

    [TestCase("")]
    [TestCase("--app-root \"D:\\real repo\"")]
    [TestCase("--workspace \"D:\\review workspace\" --restart-relaunch")]
    [TestCase("--new-window")]
    [TestCase("--complete-restart request-id")]
    [TestCase("--complete-deploy-restart request-id \"D:\\staged build\"")]
    public void Start_ReviewSession_NeverInvokesProcessStarter(string arguments) {
        var startInfo = new ProcessStartInfo("SquadDash.exe") {
            Arguments = arguments,
            UseShellExecute = true
        };
        var calls = 0;

        Assert.Throws<InvalidOperationException>(() =>
            ApplicationRelaunchService.Start(startInfo, isReviewActive: true, _ => {
                calls++;
                return null;
            }));

        Assert.That(calls, Is.Zero);
        Assert.That(startInfo.Arguments, Is.EqualTo(arguments));
    }

    [TestCase(false, "")]
    [TestCase(true, "")]
    [TestCase(true, "runas")]
    public void Start_ReviewSession_BlocksDirectShellAndElevatedLaunches(bool useShellExecute, string verb) {
        var startInfo = new ProcessStartInfo("SquadDash.App.exe") {
            UseShellExecute = useShellExecute,
            Verb = verb
        };
        var calls = 0;

        Assert.Throws<InvalidOperationException>(() =>
            ApplicationRelaunchService.Start(startInfo, isReviewActive: true, _ => {
                calls++;
                return null;
            }));

        Assert.That(calls, Is.Zero);
    }

    [TestCase(false, "")]
    [TestCase(true, "")]
    [TestCase(true, "runas")]
    public void Start_OrdinarySession_PassesThroughStartInfoAndReturnsProcess(bool useShellExecute, string verb) {
        var startInfo = new ProcessStartInfo("SquadDash.App.exe") {
            Arguments = "--workspace \"D:\\workspace with spaces\"",
            WorkingDirectory = @"D:\workspace with spaces",
            UseShellExecute = useShellExecute,
            Verb = verb
        };
        using var expected = new Process();
        ProcessStartInfo? observed = null;
        var calls = 0;

        var actual = ApplicationRelaunchService.Start(startInfo, isReviewActive: false, info => {
            calls++;
            observed = info;
            return expected;
        });

        Assert.That(actual, Is.SameAs(expected));
        Assert.That(observed, Is.SameAs(startInfo));
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(startInfo.FileName, Is.EqualTo("SquadDash.App.exe"));
        Assert.That(startInfo.Arguments, Is.EqualTo("--workspace \"D:\\workspace with spaces\""));
        Assert.That(startInfo.ArgumentList, Is.Empty);
        Assert.That(startInfo.WorkingDirectory, Is.EqualTo(@"D:\workspace with spaces"));
        Assert.That(startInfo.UseShellExecute, Is.EqualTo(useShellExecute));
        Assert.That(startInfo.Verb, Is.EqualTo(verb));
    }

    [Test]
    public void Start_OrdinarySession_PreservesTokenizedArguments() {
        var startInfo = new ProcessStartInfo("SquadDash.App.exe");
        startInfo.ArgumentList.Add("--workspace");
        startInfo.ArgumentList.Add(@"D:\workspace with spaces");
        using var expected = new Process();

        ApplicationRelaunchService.Start(startInfo, isReviewActive: false, _ => expected);

        Assert.That(startInfo.Arguments, Is.Empty);
        Assert.That(startInfo.ArgumentList, Is.EqualTo(new[] { "--workspace", @"D:\workspace with spaces" }));
    }

    [Test]
    public void Start_NullProcess_IsNotReportedAsSuccess() {
        var error = Assert.Throws<InvalidOperationException>(() =>
            ApplicationRelaunchService.Start(new ProcessStartInfo("SquadDash.exe"), isReviewActive: false, _ => null));

        Assert.That(error!.Message, Is.EqualTo("Failed to launch the application process."));
    }

    [Test]
    public void Start_ProcessFailure_PropagatesOriginalException() {
        var expected = new Win32Exception(1223);

        var actual = Assert.Throws<Win32Exception>(() =>
            ApplicationRelaunchService.Start(
                new ProcessStartInfo("SquadDash.exe"), isReviewActive: false, _ => throw expected));

        Assert.That(actual, Is.SameAs(expected));
    }
}
