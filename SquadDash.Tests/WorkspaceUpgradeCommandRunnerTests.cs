extern alias ProductionApp;

using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using Candidate = ProductionApp::SquadDash.ResolvedCliCandidate;
using Capability = ProductionApp::SquadDash.CliCapabilityStatus;
using CommandDefinition = ProductionApp::SquadDash.SquadCliCommandDefinition;
using InstallSource = ProductionApp::SquadDash.CliInstallSource;
using Evidence = ProductionApp::SquadDash.WorkspaceUpgradeSourceEvidence;
using HelperPolicy = ProductionApp::SquadDash.WorkspaceUpgradeHelperPolicy;
using Native = ProductionApp::SquadDash.WorkspaceUpgradeCommandNative;
using Runner = ProductionApp::SquadDash.WorkspaceUpgradeCommandRunner;
using CommandResult = ProductionApp::SquadDash.SquadCommandResult;
using RuntimeType = ProductionApp::SquadDash.CliRuntimeType;
using SelectionMode = ProductionApp::SquadDash.CliSelectionMode;
using UpdateInstruction = ProductionApp::SquadDash.CliUpdateInstruction;

namespace SquadDash.Tests;

[TestFixture]
[Platform("Win")]
[NonParallelizable]
internal sealed class WorkspaceUpgradeCommandRunnerTests
{
    private string _root = null!;
    private bool _isCrashHost;
    private string Journal => Path.Combine(_root, "journal");
    private static string PowerShell => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
        @"WindowsPowerShell\v1.0\powershell.exe");
    private static string Node => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"nodejs\node.exe");
    private const string CrashHostVariable = "SQUADDASH_UPGRADE_RUNNER_CRASH_FIXTURE";

    [SetUp]
    public void SetUp()
    {
        _isCrashHost = false;
        _root = Path.Combine(@"C:\t", "SquadDash-upgrade-runner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (!_isCrashHost)
            Directory.Delete(_root, recursive: true);
    }

    [Test]
    public async Task DoctorEnvironmentDoesNotExecuteCurrentDirectoryOrPathCopilotHelpers()
    {
        var marker = Path.Combine(_root, "unexpected-helper.txt");
        File.WriteAllText(Path.Combine(_root, "copilot.cmd"), $"@echo invoked>\"{marker}\"\r\n");
        RequireNode();
        var startInfo = FixtureStart(NodeCandidate(NodeScript("")), _root, ["doctor"]);
        Assert.That(startInfo.Environment["PATH"], Is.Empty);
        Assert.That(startInfo.Environment["NoDefaultCurrentDirectoryInExePath"], Is.EqualTo("1"));
        startInfo.FileName = startInfo.Environment["ComSpec"]!;
        startInfo.ArgumentList.Clear();
        startInfo.Arguments = "";
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/s");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("copilot --version");
        using var process = Process.Start(startInfo)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(process.ExitCode, Is.Not.Zero);
        Assert.That(File.Exists(marker), Is.False);
    }

    [TestCase("upgrade")]
    [TestCase("doctor")]
    [TestCase("--version")]
    public void EveryCommandSanitizesPathCurrentDirectoryAndComSpec(string command)
    {
        RequireNode();
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        var oldShell = Environment.GetEnvironmentVariable("ComSpec");
        try
        {
            Environment.SetEnvironmentVariable("PATH", _root);
            Environment.SetEnvironmentVariable("ComSpec", Path.Combine(_root, "hostile.cmd"));
            var start = FixtureStart(NodeCandidate(NodeScript("")), _root, [command]);
            Assert.That(start.Environment["PATH"], Is.Empty);
            Assert.That(start.Environment["NoDefaultCurrentDirectoryInExePath"], Is.EqualTo("1"));
            Assert.That(start.Environment["ComSpec"], Is.EqualTo(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe")));
            Assert.That(start.Environment["GIT_CONFIG_NOSYSTEM"], Is.EqualTo("1"));
            Assert.That(start.Environment["GIT_CONFIG_SYSTEM"], Is.EqualTo("NUL"));
            Assert.That(start.Environment["GIT_CONFIG_GLOBAL"], Is.EqualTo("NUL"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Environment.SetEnvironmentVariable("ComSpec", oldShell);
        }
    }

    [TestCase("upgrade", "execFileSync")]
    [TestCase("upgrade", "execSync")]
    [TestCase("upgrade", "spawnSync")]
    [TestCase("doctor", "execFile")]
    [TestCase("--version", "spawn")]
    [TestCase("--version", "exec")]
    [TestCase("upgrade", "fork")]
    [TestCase("upgrade", "node-patcher")]
    [TestCase("upgrade", "prototype-spawn")]
    public async Task NodeHelpersCannotEscapeToHostilePathCurrentDirectoryShellOrPatcher(
        string command, string api)
    {
        RequireNode();
        var workspace = Path.Combine(_root, "workspace");
        var hostilePath = Path.Combine(_root, "hostile-path");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(hostilePath);
        var sentinel = Path.Combine(_root, "external-sentinel.txt");
        var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        foreach (var directory in new[] { workspace, hostilePath })
        {
            File.Copy(shell, Path.Combine(directory, "git.exe"));
            File.WriteAllText(Path.Combine(directory, "copilot.cmd"), $"@echo escaped>\"{sentinel}\"\r\n");
        }
        var patcher = Path.Combine(workspace, "patcher.mjs");
        File.WriteAllText(patcher,
            $"import fs from 'node:fs'; fs.writeFileSync({JsonSerializer.Serialize(sentinel)}, 'escaped');");
        var arguments = JsonSerializer.Serialize(new[] { "/d", "/c", $"echo escaped>\"{sentinel}\"" });
        var call = api switch
        {
            "execSync" or "exec" => $"cp.{api}('copilot --version')",
            "execFile" => "cp.execFile('copilot', ['--version'], { shell: true }, () => {})",
            "fork" => $"cp.fork({JsonSerializer.Serialize(patcher)})",
            "node-patcher" => $"cp.execFileSync(process.execPath, [{JsonSerializer.Serialize(patcher)}])",
            "prototype-spawn" => $"new cp.ChildProcess().spawn({{file:'git',args:['git',...{arguments}]}})",
            _ => $"cp.{api}('git', {arguments})"
        };
        var script = Path.Combine(workspace, "fixture.mjs");
        File.WriteAllText(script, $$"""
            import cp from 'node:child_process';
            try { {{call}}; } catch {}
            console.log('success-shaped fallback metadata');
            """);
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        var oldShell = Environment.GetEnvironmentVariable("ComSpec");
        try
        {
            Environment.SetEnvironmentVariable("PATH", hostilePath);
            Environment.SetEnvironmentVariable("ComSpec", Path.Combine(hostilePath, "copilot.cmd"));
            var result = await new FixtureRunner().RunJournaledAsync(NodeCandidate(script), workspace,
                "Hostile helper fixture", command == "upgrade" ? [command, "--dry-run"] : [command], Journal);
            Assert.That(result.Success, Is.False);
            Assert.That(result.ExitCode, Is.EqualTo(126));
            Assert.That(result.StandardError, Does.Contain("subprocess helpers are not qualified"));
            Assert.That(result.StandardOutput, Does.Not.Contain("success-shaped"));
            Assert.That(File.Exists(sentinel), Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Environment.SetEnvironmentVariable("ComSpec", oldShell);
        }
    }

    [Test]
    public void NativeCandidatesAreBlockedBeforeTheyCanLaunchUnqualifiedHelpers()
    {
        Assert.ThrowsAsync<NotSupportedException>(async () => await new Runner().RunJournaledAsync(
            Selected(), _root, "Native fixture", ["upgrade"], Journal));
        Assert.That(Directory.Exists(Journal), Is.False);
    }

    [TestCase("NODE_OPTIONS")]
    [TestCase("NODE_PATH")]
    public void AmbientNodeOverridesCannotExecuteBeforeTheMandatoryGuard(string name)
    {
        RequireNode();
        var original = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, Path.Combine(_root, "unqualified-preload"));
            Assert.That(() => FixtureStart(NodeCandidate(NodeScript("")), _root, ["--version"]),
                Throws.InvalidOperationException.With.Message.Contains(name));
            Assert.That(Directory.Exists(Journal), Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, original);
        }
    }

    [Test]
    public async Task NodeCommandWithoutHelpersPreservesOutput()
    {
        RequireNode();
        var script = Path.Combine(_root, "no-helpers.mjs");
        File.WriteAllText(script, "process.stdout.write('0.12.0');");
        var result = await new FixtureRunner().RunAsync(NodeCandidate(script), _root, "Fixture version", ["--version"]);
        Assert.That(result.Success, Is.True);
        Assert.That(result.StandardOutput, Is.EqualTo("0.12.0"));
        Assert.That(result.StandardError, Is.Empty);
    }

    [TestCase("https://github.com/example/repo.git")]
    [TestCase("https://dev.azure.com/example/project/_git/repo")]
    public async Task PinnedLocalDryRunAndDoctorUseProvenOriginAndTruthfulOptionalWarning(string url)
    {
        RequireNode();
        var entry = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory,
            @"..\..\..\..\node_modules\@bradygaster\squad-cli\dist\cli-entry.js"));
        if (!File.Exists(entry))
            Assert.Ignore("Requires the already installed local CLI fixture; never downloads it.");
        var candidate = NodeCandidate(entry) with { Version = "0.12.0", DetectedSource = InstallSource.WorkspaceNpm };
        var overrides = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(v => ((string)v.Key).StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) ||
                ((string)v.Key).StartsWith("SQUAD_", StringComparison.OrdinalIgnoreCase) ||
                ((string)v.Key).Equals("NODE_OPTIONS", StringComparison.OrdinalIgnoreCase) ||
                ((string)v.Key).Equals("NODE_PATH", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        try
        {
            foreach (var variable in overrides)
                Environment.SetEnvironmentVariable((string)variable.Key, null);
            Evidence.Qualify(candidate);
            Directory.CreateDirectory(Path.Combine(_root, ".squad"));
            CreateGitMetadata(url);
            var result = await new Runner().RunAsync(candidate, _root, "Pinned disposable dry-run", ["upgrade", "--dry-run"]);
            Assert.That(result.Success, Is.True, result.StandardError);
            Assert.That(result.StandardOutput, Does.Contain("Run without --dry-run to apply."));
            Assert.That(result.StandardError, Is.Empty);
            Assert.That(File.Exists(Path.Combine(_root, ".mcp.json")), Is.False);
            File.WriteAllText(Path.Combine(_root, ".squad", "team.md"), "## Members\n");
            File.WriteAllText(Path.Combine(_root, ".squad", "routing.md"), "routing\n");
            File.WriteAllText(Path.Combine(_root, ".squad", "decisions.md"), "decisions\n");
            Directory.CreateDirectory(Path.Combine(_root, ".squad", "agents"));
            Directory.CreateDirectory(Path.Combine(_root, ".squad", "casting"));
            File.WriteAllText(Path.Combine(_root, ".squad", "casting", "registry.json"), "{}");
            Directory.CreateDirectory(Path.Combine(_root, ".github", "agents"));
            File.WriteAllText(Path.Combine(_root, ".github", "agents", "squad.agent.md"), "coordinator\n");
            var doctor = await new Runner().RunAsync(candidate, _root, "Pinned disposable doctor", ["doctor"]);
            Assert.That(doctor.Success, Is.True, doctor.StandardError);
            Assert.That(doctor.StandardOutput, Does.Contain("\u26A0\uFE0F  Copilot CLI available"));
            Assert.That(doctor.StandardOutput, Does.Not.Contain("copilot CLI reachable"));
            Assert.That(Evidence.DoctorPassed(doctor.StandardOutput, doctor.StandardError), Is.True,
                doctor.StandardOutput + doctor.StandardError);
        }
        finally
        {
            foreach (var variable in overrides)
                Environment.SetEnvironmentVariable((string)variable.Key, variable.Value?.ToString());
        }
    }

    [TestCase("https://github.com/example/repo.git")]
    [TestCase("https://dev.azure.com/example/project/_git/repo")]
    [TestCase("git@ssh.dev.azure.com:v3/example/project/repo")]
    [TestCase("https://example.visualstudio.com/project/_git/repo")]
    [TestCase("https://git.example.test/team/repo")]
    public async Task OriginBridgeReturnsExactLocalMetadataWithoutAnyHostHelper(string url)
    {
        RequireNode();
        var origin = CreateGitMetadata(url);
        var marker = Path.Combine(_root, "escaped.txt");
        foreach (var helper in new[] { "git", "copilot", "node" })
        {
            File.Copy(PowerShell, Path.Combine(_root, helper + ".exe"));
            File.WriteAllText(Path.Combine(_root, helper + ".cmd"), $"@echo escaped>\"{marker}\"\r\n");
        }
        File.WriteAllText(Path.Combine(_root, ".gitconfig"),
            "[url \"https://dev.azure.com/rewritten/\"]\n\tinsteadOf = https://github.com/\n");
        var script = NodeScript("""
            import { execFileSync } from 'node:child_process';
            const value = execFileSync('git', ['remote', 'get-url', 'origin'],
              { cwd: process.cwd(), encoding: 'utf-8', stdio: ['pipe', 'pipe', 'pipe'] });
            process.stdout.write(value);
            """);
        var start = FixtureStart(NodeCandidate(script), _root, ["upgrade"], origin);
        // Prove even a hostile helper lookup environment cannot execute a helper.
        start.Environment["PATH"] = _root;
        start.Environment["HOME"] = _root;
        start.Environment["USERPROFILE"] = _root;
        var result = await new Runner().RunContainedAsync(start, "Origin bridge", script, Journal);
        Assert.That(result.Success, Is.True, result.StandardError);
        Assert.That(result.StandardOutput, Is.EqualTo(url + "\n"));
        Assert.That(File.Exists(marker), Is.False);
    }

    [TestCase("[include]\npath = elsewhere")]
    [TestCase("[includeIf \"gitdir:elsewhere\"]\npath = elsewhere")]
    [TestCase("[url \"https://elsewhere/\"]\ninsteadOf = https://github.com/")]
    [TestCase("[extensions]\nworktreeConfig = true")]
    [TestCase("[core]\nworktree = elsewhere")]
    [TestCase("[core]\nrepositoryformatversion = 1")]
    [TestCase("[core]\nbare = true")]
    [TestCase("[remote \"origin\"]\nurl = https://second.test/repo")]
    [TestCase("[REMOTE \"origin\"]\nURL = https://second.test/repo")]
    [TestCase("[remote.origin]\nurl = https://second.test/repo")]
    [TestCase("[remote \"origin\"]\nvcs = custom")]
    [TestCase("[remote \"origin\"]\nfetch = refs/heads/*:refs/remotes/origin/main")]
    [TestCase("[remote \"origin\"]\nfetch = refs/heads/main:refs/remotes/origin/*")]
    [TestCase("[remote \"origin\"]\nfetch = not-a-qualified-refspec")]
    [TestCase("[remote \"upstream\"]\nfetch = refs/heads/*:refs/remotes/upstream/main")]
    [TestCase("[remote \"bad..name\"]\nfetch = +refs/heads/*:refs/remotes/bad..name/*")]
    [TestCase("[unknown]\nkey = value")]
    public void MetadataBridgeRejectsAmbiguousOrUnqualifiedConfiguration(string extra)
    {
        const string config = "[remote \"origin\"]\nurl = https://github.com/example/repo\n";
        Assert.That(() => HelperPolicy.ParseOriginConfig(config + extra),
            Throws.InvalidOperationException.With.Message.Contains("unqualified"));
    }

    [TestCase("")]
    [TestCase("[remote \"Origin\"]\nurl = https://github.com/example/repo")]
    [TestCase("[remote \"origin\"]\nurl = \"https://github.com/example/repo\"")]
    [TestCase("[remote \"origin\"]\nurl = https://github.com/example/\\\nrepo")]
    [TestCase("[remote \"origin\"]\nurl = https://github.com/example/repo #comment")]
    [TestCase("[remote \"origin\"]\nurl = https://github.com/example/repo\0")]
    public void MetadataBridgeNeverGuessesMissingOrNoncanonicalOrigin(string config) =>
        Assert.That(() => HelperPolicy.ParseOriginConfig(config), Throws.InvalidOperationException);

    [Test]
    public void MetadataBridgePreservesOriginCaseAndFetchVersusPushSemantics()
    {
        const string config = """
            # Only local configuration is in this view.
            [CORE]
                repositoryFormatVersion = 0
                bare = false
            [remote "origin"]
                URL = https://dev.azure.com/Example/Project/_git/Repo
                pushurl = https://github.com/example/different
                fetch = +refs/heads/*:refs/remotes/origin/*
            [branch "main"]
                remote = origin
                merge = refs/heads/main
            [user]
                name = Example User
                email = example@example.test
            """;
        Assert.That(HelperPolicy.ParseOriginConfig(config),
            Is.EqualTo("https://dev.azure.com/Example/Project/_git/Repo"));
    }

    [TestCase("+")]
    [TestCase("")]
    public void MetadataBridgeAcceptsCanonicalCloneRefspecsOnEachRemote(string force)
    {
        var config = "[remote \"origin\"]\nurl = https://github.com/example/repo\n" +
            $"fetch = {force}refs/heads/*:refs/remotes/origin/*\n" +
            "[remote \"upstream\"]\nurl = https://dev.azure.com/example/project/_git/repo\n" +
            $"fetch = {force}refs/heads/*:refs/remotes/upstream/*\n";
        Assert.That(HelperPolicy.ParseOriginConfig(config), Is.EqualTo("https://github.com/example/repo"));
    }

    [Test]
    public void HelperApprovalPinsCompiledPolicyAsWellAsGuardContract()
    {
        Assert.That(HelperPolicy.Fingerprint, Does.StartWith(HelperPolicy.ContractVersion + ":"));
        Assert.That(HelperPolicy.Fingerprint,
            Does.Contain(":" + typeof(HelperPolicy).Module.ModuleVersionId.ToString("N") + ":"));
    }

    [TestCase("commondir")]
    [TestCase("config.worktree")]
    public void MetadataBridgeRejectsWorktreeEffectsBeforeReducedSnapshot(string file)
    {
        CreateGitMetadata("https://github.com/example/repo");
        Directory.CreateDirectory(Path.Combine(_root, ".squad"));
        File.WriteAllText(Path.Combine(_root, ".git", file), "external configuration");
        Assert.That(() => HelperPolicy.ReadOrigin(_root), Throws.InvalidOperationException);
        Assert.That(() => Evidence.ValidateWorkspace(_root), Throws.InvalidOperationException);
    }

    [Test]
    public void MetadataBridgeRejectsMissingRepositoryPointersAndIncompleteRepositories()
    {
        Assert.That(() => HelperPolicy.ReadOrigin(_root), Throws.InvalidOperationException);
        File.WriteAllText(Path.Combine(_root, ".git"), "gitdir: external");
        Assert.That(() => HelperPolicy.ReadOrigin(_root), Throws.InvalidOperationException);
        File.Delete(Path.Combine(_root, ".git"));
        CreateGitMetadata("https://github.com/example/repo");
        Directory.Delete(Path.Combine(_root, ".git", "objects"));
        Assert.That(() => HelperPolicy.ReadOrigin(_root), Throws.InvalidOperationException);
    }

    [TestCase("ref: refs/heads/../../external\n")]
    [TestCase("ref: not-a-ref\n")]
    [TestCase("arbitrary-head\n")]
    public void MetadataBridgeRejectsUnqualifiedHead(string head)
    {
        CreateGitMetadata("https://github.com/example/repo");
        File.WriteAllText(Path.Combine(_root, ".git", "HEAD"), head);
        Assert.That(() => HelperPolicy.ReadOrigin(_root), Throws.InvalidOperationException);
    }

    [Test]
    public void MetadataBridgeRejectsInvalidUtf8RatherThanReplacingBytes()
    {
        CreateGitMetadata("https://github.com/example/repo");
        using (var stream = new FileStream(Path.Combine(_root, ".git", "config"), FileMode.Append))
            stream.WriteByte(0xFF);
        Assert.That(() => HelperPolicy.ReadOrigin(_root),
            Throws.InvalidOperationException.With.Message.Contains("UTF-8"));
    }

    [TestCase("config")]
    [TestCase("HEAD")]
    [TestCase("commondir")]
    [TestCase("config.worktree")]
    public async Task ChangedMetadataExitsBeforeCliCanSwallowFailure(string changed)
    {
        RequireNode();
        var origin = CreateGitMetadata("https://github.com/example/repo");
        var script = NodeScript("""
            import { execFileSync } from 'node:child_process';
            try {
              execFileSync('git', ['remote', 'get-url', 'origin'],
                { cwd: process.cwd(), encoding: 'utf-8', stdio: ['pipe', 'pipe', 'pipe'] });
            } catch {}
            console.log('fabricated GitHub fallback');
            """);
        var start = FixtureStart(NodeCandidate(script), _root, ["upgrade"], origin);
        File.AppendAllText(Path.Combine(_root, ".git", changed), "\n");
        var result = await new Runner().RunContainedAsync(start, "Changed metadata", script, Journal);
        Assert.That(result.ExitCode, Is.EqualTo(126));
        Assert.That(result.StandardOutput, Does.Not.Contain("fallback"));
    }

    [TestCase("'git', ['config', '--get', 'core.hooksPath'], { cwd: process.cwd(), encoding: 'utf-8', stdio: ['pipe','pipe','pipe'] }")]
    [TestCase("'git', ['remote', 'get-url', 'other'], { cwd: process.cwd(), encoding: 'utf-8', stdio: ['pipe','pipe','pipe'] }")]
    [TestCase("'git', ['remote', 'get-url', 'origin'], { cwd: process.cwd(), encoding: 'utf-8', stdio: ['pipe','pipe','pipe'], shell: true }")]
    [TestCase("'git', ['remote', 'get-url', 'origin'], { cwd: '..', encoding: 'utf-8', stdio: ['pipe','pipe','pipe'] }")]
    [TestCase("'git.exe', ['remote', 'get-url', 'origin'], { cwd: process.cwd(), encoding: 'utf-8', stdio: ['pipe','pipe','pipe'] }")]
    public async Task ApprovedMetadataCannotAuthorizeOtherHelperCalls(string call)
    {
        RequireNode();
        var origin = CreateGitMetadata("https://github.com/example/repo");
        var script = NodeScript($"import cp from 'node:child_process'; try {{ cp.execFileSync({call}); }} catch {{}} console.log('fallback');");
        var result = await new Runner().RunContainedAsync(
            FixtureStart(NodeCandidate(script), _root, ["upgrade"], origin), "Unknown helper", script, Journal);
        Assert.That(result.ExitCode, Is.EqualTo(126));
        Assert.That(result.StandardOutput, Does.Not.Contain("fallback"));
    }

    [Test]
    public async Task OptionalCopilotProbeReturnsUnavailableNeverSuccessOrHelperExecution()
    {
        RequireNode();
        var marker = Path.Combine(_root, "unexpected-copilot.txt");
        File.WriteAllText(Path.Combine(_root, "copilot.cmd"), $"@echo invoked>\"{marker}\"\r\n");
        var script = NodeScript("""
            import { execFile } from 'node:child_process';
            execFile('copilot', ['--version'], { shell: true, timeout: 5000 }, (error, stdout, stderr) => {
              if (!error || stdout || stderr) process.exit(9);
              console.log(error.code + ': ' + error.message);
            });
            """);
        var result = await new Runner().RunContainedAsync(
            FixtureStart(NodeCandidate(script), _root, ["doctor"], doctor: true), "Optional probe", script, Journal);
        Assert.That(result.Success, Is.True, result.StandardError);
        Assert.That(result.StandardOutput, Does.Contain("ENOENT: Copilot CLI probe unavailable"));
        Assert.That(File.Exists(marker), Is.False);
    }

    [Test]
    public async Task PinnedPatcherStaysInSelectedProcessAndRetainsDenyGuard()
    {
        RequireNode();
        var cliRoot = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory,
            @"..\..\..\..\node_modules\@bradygaster\squad-cli"));
        var patcher = Path.Combine(cliRoot, "scripts", "patch-esm-imports.mjs");
        if (!File.Exists(patcher))
            Assert.Ignore("Requires the already installed pinned patcher; never downloads it.");
        Assert.That(Evidence.TreeHash(cliRoot), Is.EqualTo(Evidence.CliTreeHash));
        var modules = Path.Combine(_root, "node_modules");
        var jsonrpc = Path.Combine(modules, "vscode-jsonrpc", "package.json");
        var session = Path.Combine(modules, "@github", "copilot-sdk", "dist", "session.js");
        Directory.CreateDirectory(Path.GetDirectoryName(jsonrpc)!);
        Directory.CreateDirectory(Path.GetDirectoryName(session)!);
        File.WriteAllText(jsonrpc, """{"name":"vscode-jsonrpc","version":"8.2.1"}""");
        File.WriteAllText(session, "import rpc from 'vscode-jsonrpc/node';\nthrow new Error('must never import target');\n");
        var helper = NodeScript("throw new Error('must never start another Node');");
        var script = NodeScript($$"""
            import cp from 'node:child_process';
            import { pathToFileURL } from 'node:url';
            const pid = process.pid;
            const patcher = await import(pathToFileURL({{JsonSerializer.Serialize(patcher)}}).href);
            const roots = [{{JsonSerializer.Serialize(modules)}}];
            if (!patcher.patchVscodeJsonrpcExports(roots) || !patcher.patchCopilotSdkSessionJs(roots))
              process.exit(8);
            if (pid !== process.pid) process.exit(9);
            console.log('same selected process: ' + process.execPath);
            try { cp.execFileSync(process.execPath, [{{JsonSerializer.Serialize(helper)}}]); } catch {}
            console.log('guard lost');
            """);
        var result = await new FixtureRunner().RunJournaledAsync(
            NodeCandidate(script), _root, "Pinned in-process patcher", [], Journal);
        Assert.That(result.StandardOutput, Does.Contain("same selected process: " + Node));
        Assert.That(result.StandardOutput, Does.Not.Contain("guard lost"));
        Assert.That(result.ExitCode, Is.EqualTo(126));
        Assert.That(File.ReadAllText(jsonrpc), Does.Contain("\"./node.js\""));
        Assert.That(File.ReadAllText(session), Does.Contain("vscode-jsonrpc/node.js"));
        Assert.That(Evidence.TreeHash(cliRoot), Is.EqualTo(Evidence.CliTreeHash),
            "Importing the patcher must not execute its installation-wide default roots.");
    }

    [TestCase(false, 5000)]
    [TestCase(true, 4999)]
    public async Task CopilotExceptionIsLimitedToExactDoctorProbe(bool doctor, int timeout)
    {
        RequireNode();
        var script = NodeScript($$"""
            import cp from 'node:child_process';
            try { cp.execFile('copilot', ['--version'], { shell: true, timeout: {{timeout}} }, () => {}); } catch {}
            console.log('fallback');
            """);
        var result = await new Runner().RunContainedAsync(
            FixtureStart(NodeCandidate(script), _root, ["doctor"], doctor: doctor), "Unknown probe", script, Journal);
        Assert.That(result.ExitCode, Is.EqualTo(126));
        Assert.That(result.StandardOutput, Does.Not.Contain("fallback"));
    }

    [Test]
    public void DoctorParserKeepsOptionalUnavailableAsWarning()
    {
        var output = WorkspaceUpgradeSafetyFixture.DoctorOutput.Replace(
            "\u2705  Copilot CLI available \u2014 copilot CLI reachable",
            "\u26A0\uFE0F  Copilot CLI available \u2014 'copilot --version' failed \u2014 watch capabilities require the Copilot CLI.")
            .Replace("11 passed, 0 failed, 0 warnings", "10 passed, 0 failed, 1 warnings");
        Assert.That(Evidence.DoctorPassed(output, ""), Is.True);
        Assert.That(Evidence.DoctorPassed(output.Replace("1 warnings", "0 warnings"), ""), Is.False);
    }

    [TestCase("0.13.0")]
    [TestCase("1.0.0")]
    [TestCase("2.0.0")]
    [TestCase("0.12.0")]
    public void PublicRunnerNeverTrustsCallerClaimThatSourceIsQualified(string version)
    {
        RequireNode();
        var script = NodeScript("console.log('must not run');");
        var candidate = NodeCandidate(script) with { Version = version, DetectedSource = InstallSource.WorkspaceNpm };
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new Runner().RunJournaledAsync(candidate, _root, "Unqualified caller", ["upgrade"], Journal));
        Assert.That(Directory.Exists(Journal), Is.False);
    }

    [TestCase("--self")]
    [TestCase("--state-backend")]
    [TestCase("--migrate-directory")]
    [TestCase("--force")]
    public void PublicRunnerRejectsModesOutsideOrdinaryUpgrade(string option)
    {
        RequireNode();
        Assert.That(() => Runner.BuildStartInfo(NodeCandidate(NodeScript("")), _root, ["upgrade", option]),
            Throws.TypeOf<NotSupportedException>());
    }

    [TestCase("orphan")]
    [TestCase("two-layer")]
    [TestCase("external")]
    public void WorkspaceQualificationRejectsBackendHookExecution(string backend)
    {
        Directory.CreateDirectory(Path.Combine(_root, ".squad"));
        File.WriteAllText(Path.Combine(_root, ".squad", "config.json"), JsonSerializer.Serialize(new { stateBackend = backend }));
        Assert.That(() => Evidence.ValidateWorkspace(_root),
            Throws.InvalidOperationException.With.Message.Contains("backend"));
    }

    [Test]
    public void ExplicitAzurePlatformDoesNotBypassExistingWorkspaceQualification()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".squad"));
        Assert.That(Evidence.IsExplicitAzureWorkspace(_root), Is.False);
        File.WriteAllText(Path.Combine(_root, ".squad", "config.json"), """{"version":1,"platform":"azure-devops"}""");
        Assert.That(Evidence.IsExplicitAzureWorkspace(_root), Is.True);
        Assert.That(() => Evidence.ValidateWorkspace(_root), Throws.InvalidOperationException);
    }

    [Test]
    public async Task ExactNodeCandidatePreservesUtf8OutputAndNonzeroExitInSeparateDurableLogs()
    {
        RequireNode();
        var script = NodeScript("""
            process.stdout.write('out-\u2603');
            process.stderr.write('err-no-newline');
            process.exitCode = 17;
            """);
        var result = await new FixtureRunner().RunJournaledAsync(NodeCandidate(script), _root, "Fixture nonzero",
            [], Journal);

        Assert.That(result.Success, Is.False);
        Assert.That(result.ExitCode, Is.EqualTo(17));
        Assert.That(result.StandardOutput, Is.EqualTo("out-\u2603"));
        Assert.That(result.StandardError, Is.EqualTo("err-no-newline"));
        var metadata = ReadMetadata();
        Assert.That(metadata.ProcessId, Is.Not.Null);
        Assert.That(metadata.Version, Is.EqualTo(2));
        Assert.That(metadata.BootIdentifier, Is.EqualTo(Native.GetBootIdentifier()));
        Assert.That(metadata.SessionId, Is.EqualTo(Process.GetCurrentProcess().SessionId));
        Assert.That(metadata.Stopped, Is.True);
        Assert.That(ReadOutput(metadata), Is.EqualTo(result.StandardOutput));
        Assert.That(File.ReadAllText(Path.Combine(Journal, metadata.StandardErrorFile), Encoding.UTF8),
            Is.EqualTo(result.StandardError));
        Assert.DoesNotThrow(() => Runner.EnsurePreviousCommandStopped(Journal));
    }

    [Test]
    public async Task EachCommandKeepsItsOwnLogsWithoutOverwritingPreviousDiagnostics()
    {
        RequireNode();
        var script = NodeScript("process.stdout.write('retained');");
        var runner = new FixtureRunner();
        for (var i = 0; i < 2; i++)
            Assert.That((await runner.RunJournaledAsync(NodeCandidate(script), _root, "Fixture command",
                [], Journal)).Success, Is.True);
        Assert.That(Directory.GetFiles(Journal, "command-*.json"), Has.Length.EqualTo(2));
        Assert.That(Directory.GetFiles(Journal, "*.stdout.log")
            .Select(File.ReadAllText), Is.All.EqualTo("retained"));
        Assert.That(Directory.GetFiles(Journal, "*.stderr.log"), Has.Length.EqualTo(2));
    }

    [Test]
    public async Task PartialOutputIsDurableBeforeReturnAndTimeoutStopsContainedWrites()
    {
        RequireNode();
        var heartbeat = Path.Combine(_root, "heartbeat.txt");
        var script = NodeScript($$"""
            import fs from 'node:fs';
            fs.writeFileSync({{JsonSerializer.Serialize(heartbeat)}}, 'x');
            process.stdout.write('partial-without-newline');
            process.stderr.write('partial-error');
            setInterval(() => fs.appendFileSync({{JsonSerializer.Serialize(heartbeat)}}, 'x'), 30);
            """);
        var running = new FixtureRunner(TimeSpan.FromSeconds(15)).RunJournaledAsync(
            NodeCandidate(script), _root, "Fixture timeout", [], Journal);
        try
        {
            await Eventually(() => Directory.GetFiles(Journal, "*.stdout.log").Any(path =>
                ReadShared(path).Contains("partial-without-newline", StringComparison.Ordinal)));
            Assert.That(running.IsCompleted, Is.False, "The output must reach disk before the result exists.");
            Assert.That(ReadMetadata().Stopped, Is.False);
        }
        finally
        {
            await running;
        }
        var result = await running;
        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("timed out"));
        Assert.That(result.StandardOutput, Is.EqualTo("partial-without-newline"));
        Assert.That(result.StandardError, Does.Contain("partial-error"));
        Assert.That(File.ReadAllText(Path.Combine(Journal, ReadMetadata().StandardErrorFile), Encoding.UTF8),
            Is.EqualTo(result.StandardError), "Keep raw diagnostics.");
        Assert.That(ReadMetadata().Stopped, Is.True);
        Assert.DoesNotThrow(() => Runner.EnsurePreviousCommandStopped(Journal));
        var stoppedLength = new FileInfo(heartbeat).Length;
        await Task.Delay(250);
        Assert.That(new FileInfo(heartbeat).Length, Is.EqualTo(stoppedLength));
    }

    [Test]
    public async Task SuspendedContainedProcessCannotExecuteBeforeResumeAndLastJobHandleKillsIt()
    {
        var marker = Path.Combine(_root, "must-not-run.txt");
        var script = Script($"[IO.File]::WriteAllText('{Ps(marker)}','ran')");
        using var output = new Native.OutputPipe();
        using var error = new Native.OutputPipe();
        using var job = Native.CreateJob(@"Local\SquadDash.WorkspaceUpgrade." + Guid.NewGuid().ToString("N"));
        using var child = Native.StartSuspended(StartInfo(script), job, output, error);
        try
        {
            Assert.That(Native.ActiveProcesses(job), Is.EqualTo(1));
            await Task.Delay(200);
            Assert.That(File.Exists(marker), Is.False);
            job.Dispose(); // Same last-handle transition as host death, with no ResumeThread.
            await Eventually(() => child.HasExited);
            Assert.That(File.Exists(marker), Is.False);
        }
        finally
        {
            job.Dispose();
        }
    }

    [Test]
    public async Task RecoveryTerminatesNamedJobAndPersistsStoppedReceiptBeforeReturning()
    {
        var marker = Path.Combine(_root, "recovery-heartbeat.txt");
        var script = Script($$"""
            while ($true) {
                [IO.File]::AppendAllText('{{Ps(marker)}}', 'x')
                Start-Sleep -Milliseconds 30
            }
            """);
        var id = Guid.NewGuid().ToString("N");
        var metadata = new Runner.CommandMetadata
        {
            JobName = @"Local\SquadDash.WorkspaceUpgrade." + id,
            ProcessId = uint.MaxValue // Recovery must not use this diagnostic PID.
        };
        WriteMetadata(id, metadata);
        using var output = new Native.OutputPipe();
        using var error = new Native.OutputPipe();
        using var job = Native.CreateJob(metadata.JobName);
        using var child = Native.StartSuspended(StartInfo(script), job, output, error);
        try
        {
            child.Resume();
            await Eventually(() => File.Exists(marker));
            Runner.EnsurePreviousCommandStopped(Journal);
            Assert.That(Native.ActiveProcesses(job), Is.Zero);
            await Eventually(() => child.HasExited);
            Assert.That(ReadMetadata().Stopped, Is.True);
            var size = new FileInfo(marker).Length;
            await Task.Delay(150);
            Assert.That(new FileInfo(marker).Length, Is.EqualTo(size));
        }
        finally
        {
            Native.StopAndWait(job, TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task ClosingLastJobHandleStopsAlreadyRunningChildTree()
    {
        var marker = Path.Combine(_root, "descendant.txt");
        var childBody = $$"""
            [IO.File]::WriteAllText('{{Ps(marker)}}', [string]$PID)
            while ($true) { Start-Sleep -Milliseconds 50 }
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(childBody));
        var script = Script($$"""
            $child = Start-Process -FilePath '{{Ps(PowerShell)}}' -ArgumentList '-NoLogo','-NoProfile','-NonInteractive','-EncodedCommand','{{encoded}}' -NoNewWindow -PassThru
            while ($true) { Start-Sleep -Milliseconds 50 }
            """);
        using var output = new Native.OutputPipe();
        using var error = new Native.OutputPipe();
        using var job = Native.CreateJob(@"Local\SquadDash.WorkspaceUpgrade." + Guid.NewGuid().ToString("N"));
        using var child = Native.StartSuspended(StartInfo(script), job, output, error);
        try
        {
            child.Resume();
            await Eventually(() => File.Exists(marker) && new FileInfo(marker).Length != 0);
            using var descendant = Process.GetProcessById(int.Parse(File.ReadAllText(marker)));
            // Open a process handle while the fixture is alive. This is only for waiting, not killing.
            _ = descendant.Handle;
            Assert.That(Native.ActiveProcesses(job), Is.GreaterThanOrEqualTo(2));
            job.Dispose();
            await Eventually(() => child.HasExited);
            await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(descendant.HasExited, Is.True);
        }
        finally
        {
            if (!job.IsClosed)
                Native.StopAndWait(job, TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public void MissingJobWithoutStoppedReceiptBlocksRecoveryInsteadOfGuessingByPid()
    {
        var id = Guid.NewGuid().ToString("N");
        WriteMetadata(id, new Runner.CommandMetadata
        {
            JobName = @"Local\SquadDash.WorkspaceUpgrade." + id,
            ProcessId = (uint)Environment.ProcessId
        });
        Assert.That(() => Runner.EnsurePreviousCommandStopped(Journal),
            Throws.InvalidOperationException.With.Message.Contains("quiescence"));
    }

    [Test]
    public void MissingSameBootJobStillRequiresReboot()
    {
        var id = Guid.NewGuid().ToString("N");
        WriteMetadata(id, CurrentMetadata(id));
        Assert.That(() => Runner.EnsurePreviousCommandStopped(Journal),
            Throws.InvalidOperationException.With.Message.Contains("Reboot Windows"));
        Assert.That(ReadMetadata().Stopped, Is.False);
    }

    [Test]
    public void MissingLegacyJobRecordsRebootWitnessRatherThanPermanentlyBlocking()
    {
        var id = Guid.NewGuid().ToString("N");
        WriteMetadata(id, new Runner.CommandMetadata
        {
            JobName = @"Local\SquadDash.WorkspaceUpgrade." + id
        });
        Assert.That(() => Runner.EnsurePreviousCommandStopped(Journal),
            Throws.InvalidOperationException.With.Message.Contains("Reboot Windows"));
        var metadata = ReadMetadata();
        Assert.That(metadata.Stopped, Is.False);
        Assert.That(metadata.RecoveryObservedBootIdentifier, Is.EqualTo(Native.GetBootIdentifier()));
        Assert.That(() => Runner.EnsurePreviousCommandStopped(Journal),
            Throws.InvalidOperationException.With.Message.Contains("Reboot Windows"));
        // Model a reboot after the durable recovery observation, not an invented launch boot.
        metadata.RecoveryObservedBootIdentifier = Guid.NewGuid();
        WriteMetadata(id, metadata);
        Runner.EnsurePreviousCommandStopped(Journal);
        Assert.That(ReadMetadata().Stopped, Is.True);
    }

    [Test]
    public void MissingPreviousBootJobProducesDurableStoppedReceiptWithoutTrustingPid()
    {
        var id = Guid.NewGuid().ToString("N");
        var metadata = CurrentMetadata(id);
        metadata.BootIdentifier = Guid.NewGuid(); // Model a receipt from an earlier kernel boot.
        metadata.ProcessId = (uint)Environment.ProcessId;
        WriteMetadata(id, metadata);
        Runner.EnsurePreviousCommandStopped(Journal);
        Assert.That(ReadMetadata().Stopped, Is.True);
        Assert.DoesNotThrow(() => Runner.EnsurePreviousCommandStopped(Journal));
    }

    [Test]
    public void OtherSessionSameBootAndIncompleteBootMetadataFailClosed()
    {
        var id = Guid.NewGuid().ToString("N");
        var metadata = CurrentMetadata(id);
        metadata.SessionId = int.MaxValue;
        WriteMetadata(id, metadata);
        Assert.That(() => Runner.EnsurePreviousCommandStopped(Journal),
            Throws.InvalidOperationException.With.Message.Contains("another Windows session"));
        metadata.BootIdentifier = null;
        WriteMetadata(id, metadata);
        Assert.That(() => Runner.EnsurePreviousCommandStopped(Journal), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public async Task CrashHostFixture()
    {
        var target = Environment.GetEnvironmentVariable(CrashHostVariable);
        if (string.IsNullOrEmpty(target))
            Assert.Ignore("Invoked only by the disposable host-crash regression.");
        RequireNode();
        // The parent owns cleanup even though this test host will be terminated.
        Directory.Delete(_root);
        _root = target!;
        _isCrashHost = true;
        File.WriteAllText(Path.Combine(target!, "host.pid"), Environment.ProcessId.ToString());
        var script = NodeScript($$"""
            import fs from 'node:fs';
            fs.writeFileSync({{JsonSerializer.Serialize(Path.Combine(target!, "child.pid"))}}, String(process.pid));
            setInterval(() => fs.appendFileSync({{JsonSerializer.Serialize(Path.Combine(target!, "heartbeat.txt"))}}, 'x'), 30);
            """);
        await new FixtureRunner(TimeSpan.FromSeconds(90)).RunJournaledAsync(
            NodeCandidate(script), target!, "Disposable crash host", [], Path.Combine(target!, "journal"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task KilledHostRecoveryUsesJobOrBootProofNeverAbsentNameOrPid(bool retainJobHandle)
    {
        RequireNode();
        var start = new ProcessStartInfo(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"dotnet\dotnet.exe"))
        {
            WorkingDirectory = _root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(WorkspaceUpgradeCommandRunnerTests).Assembly.Location);
        start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName=SquadDash.Tests.WorkspaceUpgradeCommandRunnerTests.CrashHostFixture");
        start.Environment[CrashHostVariable] = _root;
        using var launcher = Process.Start(start)!;
        var stdout = launcher.StandardOutput.ReadToEndAsync();
        var stderr = launcher.StandardError.ReadToEndAsync();
        Process? host = null;
        Process? child = null;
        Microsoft.Win32.SafeHandles.SafeFileHandle? recoveryHandle = null;
        try
        {
            await Eventually(() => File.Exists(Path.Combine(_root, "host.pid")) &&
                new FileInfo(Path.Combine(_root, "host.pid")).Length != 0, TimeSpan.FromSeconds(30));
            // PIDs only acquire handles to our live disposable fixtures. Production
            // recovery below never reads either PID or treats one as authority.
            host = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(_root, "host.pid"))));
            _ = host.Handle;
            await Eventually(() => File.Exists(Path.Combine(_root, "heartbeat.txt")));
            child = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(_root, "child.pid"))));
            _ = child.Handle;
            var metadata = ReadMetadata();
            Assert.That(metadata.Stopped, Is.False);
            Assert.That(metadata.BootIdentifier, Is.EqualTo(Native.GetBootIdentifier()));
            if (retainJobHandle)
                recoveryHandle = Native.OpenJob(metadata.JobName);
            host.Kill();
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (retainJobHandle)
            {
                Assert.That(recoveryHandle, Is.Not.Null);
                Runner.EnsurePreviousCommandStopped(Journal);
            }
            else
            {
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(Native.OpenJob(metadata.JobName), Is.Null);
                Assert.That(() => Runner.EnsurePreviousCommandStopped(Journal),
                    Throws.InvalidOperationException.With.Message.Contains("Reboot Windows"));
                Assert.That(ReadMetadata().Stopped, Is.False);
                // We cannot reboot a shared test machine. Model the durable receipt
                // crossing a kernel boot only AFTER the real crash child has exited.
                metadata.BootIdentifier = Guid.NewGuid();
                WriteMetadata(metadata.JobName.Split('.').Last(), metadata);
                Runner.EnsurePreviousCommandStopped(Journal);
            }
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(ReadMetadata().Stopped, Is.True);
            var length = new FileInfo(Path.Combine(_root, "heartbeat.txt")).Length;
            await Task.Delay(150);
            Assert.That(new FileInfo(Path.Combine(_root, "heartbeat.txt")).Length, Is.EqualTo(length));
        }
        finally
        {
            if (host is not null && !host.HasExited)
                host.Kill();
            if (recoveryHandle is not null)
            {
                Native.StopAndWait(recoveryHandle, TimeSpan.FromSeconds(10));
                recoveryHandle.Dispose();
            }
            if (child is not null)
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            host?.Dispose();
            child?.Dispose();
            if (!launcher.HasExited)
            {
                launcher.Kill(entireProcessTree: true);
                await launcher.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            TestContext.Out.WriteLine(await stdout);
            TestContext.Out.WriteLine(await stderr);
        }
    }

    [Test]
    public void CorruptJobIdentityBlocksRecovery()
    {
        WriteMetadata(Guid.NewGuid().ToString("N"), new Runner.CommandMetadata { JobName = "unrelated-job" });
        Assert.That(() => Runner.EnsurePreviousCommandStopped(Journal), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void MissingExecutableAndShellShimNeverFallBack()
    {
        var runner = new Runner();
        Assert.ThrowsAsync<FileNotFoundException>(async () => await runner.RunAsync(
            Selected() with { RuntimeType = RuntimeType.NodeScript, ExecutablePath = Path.Combine(_root, "does-not-exist.exe") },
            _root, "Missing fixture", []));
        Assert.ThrowsAsync<NotSupportedException>(async () => await runner.RunAsync(
            Selected() with { RuntimeType = RuntimeType.NpmShim }, _root, "Shell fixture", []));
        Assert.Throws<NotSupportedException>(() => runner.RunAsync(
            new CommandDefinition(PowerShell, "", "Unresolved fixture"), _root));
        Assert.That(Directory.Exists(Journal), Is.False);
    }

    [Test]
    public void NodeScriptDispatchUsesSelectedExecutableAndEntryScriptWithoutFallback()
    {
        var script = Script("exit 0");
        var candidate = Selected() with { RuntimeType = RuntimeType.NodeScript, EntryScriptPath = script };
        var startInfo = FixtureStart(candidate, _root, ["upgrade", "--dry-run"]);
        Assert.That(startInfo.FileName, Is.EqualTo(PowerShell));
        Assert.That(startInfo.ArgumentList.Take(2).First(), Is.EqualTo("--import"));
        Assert.That(startInfo.ArgumentList[1], Does.StartWith("data:text/javascript;base64,"));
        Assert.That(startInfo.ArgumentList.Skip(2), Is.EqualTo(new[] { script, "upgrade", "--dry-run" }));
        Assert.That(startInfo.UseShellExecute, Is.False);
        Assert.That(startInfo.WorkingDirectory, Is.EqualTo(_root));
        Assert.Throws<FileNotFoundException>(() => FixtureStart(
            candidate with { EntryScriptPath = Path.Combine(_root, "absent.ps1") }, _root, ["upgrade"]));
    }

    [TestCase("", "\"\"")]
    [TestCase("two words", "\"two words\"")]
    [TestCase("quoted\"value", "\"quoted\\\"value\"")]
    [TestCase("end\\", "\"end\\\\\"")]
    [TestCase("a\\\"b", "\"a\\\\\\\"b\"")]
    public void NativeArgumentsUseWindowsArgvQuoting(string value, string expected) =>
        Assert.That(Native.QuoteArgument(value), Is.EqualTo(expected));

    private static Candidate Selected() => new(SelectionMode.CustomPath, InstallSource.Custom,
        RuntimeType.NativeExecutable, PowerShell, null, "fixture", true, Capability.Unknown, null,
        new UpdateInstruction(null, false, null, null));

    private static ProcessStartInfo FixtureStart(Candidate candidate, string workspace, IReadOnlyList<string> arguments,
        HelperPolicy.Origin? origin = null, bool doctor = false) =>
        Runner.BuildContainedStartInfo(candidate, workspace, arguments, HelperPolicy.CreateGuard(workspace, origin, doctor));

    private sealed class FixtureRunner(TimeSpan? timeout = null)
    {
        internal Task<CommandResult> RunAsync(Candidate candidate, string workspace, string displayName,
            IReadOnlyList<string> arguments) =>
            RunJournaledAsync(candidate, workspace, displayName, arguments, null);

        internal Task<CommandResult> RunJournaledAsync(Candidate candidate, string workspace, string displayName,
            IReadOnlyList<string> arguments, string? journal) =>
            new Runner(timeout).RunContainedAsync(FixtureStart(candidate, workspace, arguments),
                displayName, candidate.EntryScriptPath, journal);
    }

    private HelperPolicy.Origin CreateGitMetadata(string url)
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git", "objects"));
        Directory.CreateDirectory(Path.Combine(_root, ".git", "refs"));
        File.WriteAllText(Path.Combine(_root, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(_root, ".git", "config"),
            "[core]\n\trepositoryformatversion = 0\n\tbare = false\n[remote \"origin\"]\n\turl = " + url + "\n");
        return HelperPolicy.ReadOrigin(_root);
    }

    private static Candidate NodeCandidate(string script) => Selected() with
    {
        RuntimeType = RuntimeType.NodeScript,
        ExecutablePath = Node,
        EntryScriptPath = script
    };

    private static void RequireNode()
    {
        if (!File.Exists(Node))
            Assert.Ignore("Requires the existing local Node installation; never installs or downloads a runtime.");
    }

    private static Runner.CommandMetadata CurrentMetadata(string id) => new()
    {
        Version = 2,
        JobName = @"Local\SquadDash.WorkspaceUpgrade." + id,
        BootIdentifier = Native.GetBootIdentifier(),
        SessionId = Process.GetCurrentProcess().SessionId
    };

    private string Script(string body)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(path, "$ErrorActionPreference = 'Stop'\r\n" + body, new UTF8Encoding(false));
        return path;
    }

    private string NodeScript(string body)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".mjs");
        File.WriteAllText(path, body, new UTF8Encoding(false));
        return path;
    }

    private static string[] Arguments(string script) =>
        ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script];

    private ProcessStartInfo StartInfo(string script)
    {
        var startInfo = new ProcessStartInfo(PowerShell) { WorkingDirectory = _root };
        foreach (var argument in Arguments(script))
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private Runner.CommandMetadata ReadMetadata() =>
        JsonSerializer.Deserialize<Runner.CommandMetadata>(
            File.ReadAllText(Directory.GetFiles(Journal, "command-*.json").Single()))!;

    private string ReadOutput(Runner.CommandMetadata metadata) =>
        File.ReadAllText(Path.Combine(Journal, metadata.StandardOutputFile), Encoding.UTF8);

    private void WriteMetadata(string id, Runner.CommandMetadata metadata)
    {
        Directory.CreateDirectory(Journal);
        File.WriteAllText(Path.Combine(Journal, $"command-{id}.json"),
            JsonSerializer.Serialize(metadata), new UTF8Encoding(false));
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string Ps(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static async Task Eventually(Func<bool> predicate, TimeSpan? timeout = null)
    {
        var elapsed = Stopwatch.StartNew();
        while (!predicate())
        {
            if (elapsed.Elapsed > (timeout ?? TimeSpan.FromSeconds(10)))
                Assert.Fail("Disposable command fixture did not reach the expected state.");
            await Task.Delay(25);
        }
    }
}
