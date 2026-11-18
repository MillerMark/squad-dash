using System.Diagnostics;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class WorkstreamEntryPointUiTests {
    [TestCase("navigation-title-chip")]
    [TestCase("coordinator-title-context")]
    [TestCase("agent-title-target")]
    [TestCase("navigation-appearance")]
    [TestCase("unloaded-pane-restoration")]
    [TestCase("unloaded-coordinator-focus")]
    [TestCase("same-view-selection")]
    [TestCase("loaded-running-selection")]
    [TestCase("transcript-order-roundtrip")]
    [TestCase("transcript-order-primary-agent")]
    [TestCase("inline-rename-focus")]
    [TestCase("queued-glyph-notifications")]
    [TestCase("queued-review-dispatch")]
    [TestCase("docking-lifecycle")]
    [TestCase("nine-top-slots")]
    [TestCase("legacy-docking-layout")]
    [TestCase("workspace-catalog-lifecycle")]
    [TestCase("dropdown-selection")]
    [TestCase("dropdown-new-workstream")]
    [TestCase("shared-toggle-state")]
    [TestCase("tools-panel-order")]
    [TestCase("vertical-layout")]
    [TestCase("context-production")]
    [TestCase("context-virtualized")]
    [TestCase("context-review-live")]
    public async Task RealMainWindow(string scenario) {
        var root = Path.Combine(TestContext.CurrentContext.TestDirectory,
            "WorkstreamEntryPointFixtures", Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo("dotnet") {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = TestContext.CurrentContext.TestDirectory
        };
        Directory.CreateDirectory(root);
        start.Environment["SQUADDASH_UI_TEST_SCENARIO"] = scenario;
        foreach (var argument in new[] { typeof(WorkstreamUiHarness).Assembly.Location,
                     "--app-root", root, "--workstream-review-profile",
                     Path.Combine(root, "artifacts", "workstream-review-profiles", "ui"),
                      "--workstream-review-scenario", scenario == "context-review-live" ? "ContextBoundary" : "PanelLifecycle" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            await process.WaitForExitAsync(timeout.Token);
            Assert.That(process.ExitCode, Is.Zero, await output + "\n" + await error);
            Assert.That(await output, Does.Contain("PASS " + scenario));
        }
        catch (OperationCanceledException) {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            Assert.Fail($"UI scenario '{scenario}' timed out.\n{await output}\n{await error}");
        }
        finally {
            if (!process.HasExited) {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            for (var attempt = 0; Directory.Exists(root); attempt++) {
                try {
                    foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Prepend(root))
                        File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                    Directory.Delete(root, true);
                }
                catch (IOException) when (attempt < 4) {
                    await Task.Delay(200);
                }
            }
        }
    }
}
