using System.Diagnostics;
using System.Text;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceUpgradeCancellationRunnerTests
{
    [Test]
    public async Task DefaultOverload_DelegatesToLegacyRunner()
    {
        var legacy = new LegacyRunner();
        ISquadCommandRunner runner = legacy;

        var result = await runner.RunAsync(Candidate("unused"), Environment.CurrentDirectory,
            "local test", [], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.SameAs(legacy.Result));
            Assert.That(legacy.Calls, Is.EqualTo(1));
        });
    }

    [Test]
    public void DefaultOverload_PreCancelled_DoesNotDelegate()
    {
        var legacy = new LegacyRunner();
        ISquadCommandRunner runner = legacy;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await runner.RunAsync(Candidate("unused"), Environment.CurrentDirectory,
                "local test", [], cancellation.Token));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.CancellationToken, Is.EqualTo(cancellation.Token));
            Assert.That(legacy.Calls, Is.Zero);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ProcessRunner_PreCancelled_DoesNotAttemptLaunch(bool available)
    {
        ISquadCommandRunner runner = new SquadInstallerServiceProcessRunner();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await runner.RunAsync(Candidate("nonexistent-cancellation-test.exe") with
                { IsAvailable = available }, Environment.CurrentDirectory,
                "local test", [], cancellation.Token));

        Assert.That(exception!.CancellationToken, Is.EqualTo(cancellation.Token));
    }

    [Test]
    public async Task ProcessRunner_LaunchFailure_RemainsACommandResult()
    {
        ISquadCommandRunner runner = new SquadInstallerServiceProcessRunner();
        var result = await runner.RunAsync(
            Candidate(Path.Combine(Environment.CurrentDirectory, Guid.NewGuid() + ".exe")),
            Environment.CurrentDirectory, "local test", [], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ExitCode, Is.Null);
            Assert.That(result.Message, Does.StartWith("Unable to launch local test:"));
        });
    }

    [TestCase(0, true)]
    [TestCase(7, false)]
    public async Task ProcessRunner_DrainsBothStreams_AndPreservesExitCode(int exitCode, bool useLegacyOverload)
    {
        ISquadCommandRunner runner = new SquadInstallerServiceProcessRunner();
        var args = PowerShellArguments(
            $"[Console]::Out.Write(('o' * 131072)); [Console]::Error.Write(('e' * 131072)); exit {exitCode}");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var result = useLegacyOverload
            ? await runner.RunAsync(Candidate(PowerShellPath), Environment.CurrentDirectory, "local test", args)
            : await runner.RunAsync(Candidate(PowerShellPath), Environment.CurrentDirectory, "local test", args,
                cancellation.Token);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.EqualTo(exitCode == 0));
            Assert.That(result.ExitCode, Is.EqualTo(exitCode));
            Assert.That(result.StandardOutput, Is.EqualTo(new string('o', 131072)));
            Assert.That(result.StandardError, Is.EqualTo(new string('e', 131072)));
        });
    }

    [Test]
    public async Task ProcessRunner_Cancellation_TerminatesRootAndChildBeforeCompleting()
    {
        var workspace = Path.Combine(Environment.CurrentDirectory, "artifacts",
            "cancellation-runner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var rootPidPath = Path.Combine(workspace, "root.pid");
        var childPidPath = Path.Combine(workspace, "child.pid");
        var childReadyPath = Path.Combine(workspace, "child.ready");
        using var cancellation = new CancellationTokenSource();
        Process? root = null;
        Process? child = null;
        Task<SquadCommandResult>? running = null;
        try
        {
            var childScript = $"[IO.File]::WriteAllText({Quote(childReadyPath)}, 'ready'); " +
                "while ($true) { [Console]::Out.WriteLine(('o' * 4096)); " +
                "[Console]::Error.WriteLine(('e' * 4096)); Start-Sleep -Milliseconds 10 }";
            var script = $"[IO.File]::WriteAllText({Quote(rootPidPath)}, [string]$PID); " +
                $"$child = Start-Process -FilePath {Quote(PowerShellPath)} -NoNewWindow -PassThru " +
                $"-ArgumentList '-NoLogo','-NoProfile','-NonInteractive','-EncodedCommand','{Encode(childScript)}'; " +
                $"[IO.File]::WriteAllText({Quote(childPidPath)}, [string]$child.Id); " +
                "Start-Sleep -Seconds 120";
            ISquadCommandRunner runner = new SquadInstallerServiceProcessRunner();
            running = runner.RunAsync(Candidate(PowerShellPath), workspace, "local test",
                PowerShellArguments(script), cancellation.Token);
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(childReadyPath) || !File.Exists(childPidPath))
            {
                Assert.That(running.IsCompleted, Is.False, "Local process exited before readiness.");
                Assert.That(deadline.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "Local child did not start.");
                await Task.Delay(25);
            }

            root = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(rootPidPath)));
            child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(childPidPath)));
            // Retain handles so exit checks cannot accidentally observe a reused PID.
            _ = root.Handle;
            _ = child.Handle;
            cancellation.Cancel();

            var exception = Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await running.WaitAsync(TimeSpan.FromSeconds(20)));

            Assert.Multiple(() =>
            {
                Assert.That(exception!.CancellationToken, Is.EqualTo(cancellation.Token));
                Assert.That(root.HasExited, Is.True, "Cancellation returned before root termination.");
                Assert.That(child.HasExited, Is.True, "Cancellation returned before child termination.");
            });
        }
        finally
        {
            cancellation.Cancel();
            StopOwnedProcess(root, rootPidPath);
            StopOwnedProcess(child, childPidPath);
            if (running is not null)
            {
                try { await running.WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (OperationCanceledException) { }
                catch (InvalidOperationException) { }
            }
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static void StopOwnedProcess(Process? process, string pidPath)
    {
        if (process is null && File.Exists(pidPath))
        {
            try { process = Process.GetProcessById(int.Parse(File.ReadAllText(pidPath))); }
            catch (ArgumentException) { return; }
        }

        using (process)
        {
            if (process is not null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                Assert.That(process.WaitForExit(10000), Is.True, "Test process cleanup timed out.");
            }
        }
    }

    private static string PowerShellPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        @"WindowsPowerShell\v1.0\powershell.exe");

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
    private static string Encode(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    private static string[] PowerShellArguments(string script) =>
        ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Encode(script)];

    private static ResolvedCliCandidate Candidate(string executable) => new(
        SelectionMode: CliSelectionMode.Auto,
        DetectedSource: CliInstallSource.WorkspaceNpm,
        RuntimeType: CliRuntimeType.NativeExecutable,
        ExecutablePath: executable,
        EntryScriptPath: null,
        Version: "0.12.0",
        IsAvailable: true,
        AgentCmdSupport: CliCapabilityStatus.Supported,
        ProbeError: null,
        UpdateInstruction: new CliUpdateInstruction(null, false, null, null));

    private sealed class LegacyRunner : ISquadCommandRunner
    {
        internal int Calls { get; private set; }
        internal SquadCommandResult Result { get; } = new(true, 0, "", "", "local test");

        public Task<SquadCommandResult> RunAsync(SquadCliCommandDefinition command, string activeDirectory) =>
            throw new NotSupportedException();

        public Task<SquadCommandResult> RunAsync(ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments)
        {
            Calls++;
            return Task.FromResult(Result);
        }
    }
}
