using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;

namespace SquadDash;

public partial class App {
    // Opt-in only, after normal startup has acquired and isolated the review profile.
    private async void RunWorkstreamRestartTestIfRequested() {
        var phase = Environment.GetEnvironmentVariable("SQUADDASH_RESTART_TEST_PHASE");
        if (phase is null) return;
        try {
            var review = WorkstreamReviewSession.Current
                ?? throw new InvalidOperationException("Restart tests require an owned review profile.");
            ContextReviewProvider.Validate(review);
            if (review.Scenario != "ContextBoundary" ||
                !Path.GetFileName(review.ProfileRoot).StartsWith("nunit-", StringComparison.Ordinal) ||
                phase is not ("seed" or "resume"))
                throw new InvalidOperationException("Invalid restart test profile or phase.");
            // Match the UI harness: let MainWindow_Closed finish its asynchronous
            // persistence/disposal and request Shutdown, not WPF's last-window shortcut.
            ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "SquadDash.Tests.dll"));
            var entry = assembly.GetType("SquadDash.Tests.WorkstreamUiHarness", throwOnError: true)!
                .GetMethod("RunRestartInApplicationAsync", BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMethodException("The adjacent test assembly has no restart harness.");
            await (Task)entry.Invoke(null, new object[] { this, phase })!;
        }
        catch (Exception ex) {
            Console.Error.WriteLine(ex);
            if (WorkstreamReviewSession.Current is { HasLiveLease: true } review)
                File.WriteAllText(Path.Combine(review.StateRoot, "restart-test-error.txt"), ex.ToString());
            Shutdown(1);
        }
    }
}
