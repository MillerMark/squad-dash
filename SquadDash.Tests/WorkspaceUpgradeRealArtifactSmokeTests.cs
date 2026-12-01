extern alias ProductionApp;

using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using P = ProductionApp::SquadDash;

namespace SquadDash.Tests;

[TestFixture]
[Platform("Win")]
[NonParallelizable]
[Category("RealOfflineUpgrade")]
internal sealed class WorkspaceUpgradeRealArtifactSmokeTests
{
    private const string Jsonrpc = @"node_modules\vscode-jsonrpc\package.json";
    private const string Session = @"node_modules\@github\copilot-sdk\dist\session.js";
    private static readonly string[] Packages =
        [@"@bradygaster\squad-cli", @"@bradygaster\squad-sdk", "jsonc-parser", "ws", @"@opentelemetry\api"];

    // Denial only: no registry response, helper result, cache, or CLI output is fabricated.
    // This is a source-pinned smoke harness, not a sandbox for arbitrary JavaScript.
    private const string NetworkDenial = """
        import net from 'node:net';
        import tls from 'node:tls';
        import http from 'node:http';
        import https from 'node:https';
        import http2 from 'node:http2';
        import dgram from 'node:dgram';
        import dns from 'node:dns';
        import { appendFileSync } from 'node:fs';
        import { syncBuiltinESMExports } from 'node:module';
        const deny = name => function() {
          appendFileSync(denialLog, JSON.stringify({pid:process.pid, primitive:name}) + '\n');
          throw Object.assign(new Error('Offline smoke denied network: ' + name), {code:'ENETUNREACH'});
        };
        net.Socket.prototype.connect = deny('net.Socket.connect');
        net.Server.prototype.listen = deny('net.Server.listen');
        net.connect = deny('net.connect');
        net.createConnection = deny('net.createConnection');
        tls.connect = deny('tls.connect');
        tls.TLSSocket.prototype.connect = deny('tls.TLSSocket.connect');
        for (const [name, mod] of [['http',http], ['https',https]]) {
          mod.request = deny(name + '.request');
          mod.get = deny(name + '.get');
          mod.Agent.prototype.createConnection = deny(name + '.Agent.createConnection');
        }
        http.ClientRequest = deny('http.ClientRequest');
        http2.connect = deny('http2.connect');
        dgram.createSocket = deny('dgram.createSocket');
        dgram.Socket.prototype.connect = deny('dgram.Socket.connect');
        dgram.Socket.prototype.send = deny('dgram.Socket.send');
        dgram.Socket.prototype.bind = deny('dgram.Socket.bind');
        for (const target of [dns, dns.promises, dns.Resolver.prototype, dns.promises.Resolver.prototype])
          for (const name of Object.getOwnPropertyNames(target))
            if (/^(lookup|resolve|reverse)/.test(name) && typeof target[name] === 'function')
              target[name] = deny('dns.' + name);
        globalThis.fetch = deny('fetch');
        globalThis.WebSocket = deny('WebSocket');
        syncBuiltinESMExports();
        """;

    [Test]
    public void Captured012Output_RetainsProducerProvenanceAndTruthfulWarnings()
    {
        var fixture = Path.Combine(FindInstalledRoot(),
            @"SquadDash.Tests\Fixtures\SquadCompatibility\upgrade-capture-012.v1.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(fixture));
        var capture = document.RootElement;
        Assert.That(capture.GetProperty("Status").GetString(), Is.EqualTo("passed-limited-offline-smoke"));
        Assert.That(capture.GetProperty("Blockers").GetArrayLength(), Is.Zero);
        Assert.That(capture.GetProperty("Failure").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(capture.GetProperty("Candidate").GetProperty("Version").GetString(), Is.EqualTo("0.12.0"));
        Assert.That(capture.GetProperty("HostileHelperMarkerAbsent").GetBoolean(), Is.True);
        Assert.That(capture.GetProperty("NetworkDenials").GetArrayLength(), Is.GreaterThan(0));
        Assert.That(capture.GetProperty("NodeSha256").GetString(), Does.Match("^[A-F0-9]{64}$"));
        foreach (var artifact in capture.GetProperty("Artifacts").EnumerateArray())
            Assert.That(artifact.GetProperty("ExecutionTreeSha256").GetString(),
                Is.EqualTo(artifact.GetProperty("InstalledTreeSha256").GetString()));
        var cli = capture.GetProperty("Artifacts").EnumerateArray()
            .Single(a => a.GetProperty("Package").GetString() == @"@bradygaster\squad-cli");
        Assert.That(cli.GetProperty("InstalledTreeSha256").GetString(), Is.EqualTo(P.WorkspaceUpgradeSourceEvidence.CliTreeHash));
        foreach (var scenario in capture.GetProperty("Scenarios").EnumerateArray())
        {
            var preview = scenario.GetProperty("DirectPreview");
            var stdout = preview.GetProperty("StandardOutput").GetString()!;
            var stderr = preview.GetProperty("StandardError").GetString()!;
            Assert.That(P.WorkspaceUpgradeService.ParseDryRunOutput(stdout, stderr).IsComplete, Is.True);
            Assert.That(P.WorkspaceUpgradeSourceEvidence.Lines(stdout).Take(2),
                Is.EqualTo(new[] { "Dry run", "undefined \u2014 previewing upgrade from 0.0.0 \u2192 0.12.0" }));
            var doctor = scenario.GetProperty("DirectDoctor");
            Assert.That(P.WorkspaceUpgradeSourceEvidence.DoctorPassed(
                doctor.GetProperty("StandardOutput").GetString()!, doctor.GetProperty("StandardError").GetString()!), Is.True);
            Assert.That(doctor.GetProperty("StandardOutput").GetString(),
                Does.Contain("\u26A0\uFE0F  Copilot CLI available").And.Not.Contain("copilot CLI reachable"));
            Assert.That(scenario.GetProperty("Apply").GetProperty("Success").GetBoolean(), Is.True);
            Assert.That(scenario.GetProperty("ReopenedPreview").GetProperty("IsComplete").GetBoolean(), Is.True);
            Assert.That(scenario.GetProperty("Recovery").GetProperty("Success").GetBoolean(), Is.False);
            Assert.That(scenario.GetProperty("Recovery").GetProperty("RecoveryState").GetProperty("Stage").GetString(),
                Is.EqualTo("Recovered"));
        }
    }

    [Test]
    public async Task Installed012_RealPreviewApplyDoctorAndRecovery_CaptureOfflineOutput()
    {
        var root = Path.Combine(@"C:\t", "upgrade-real-" + Guid.NewGuid().ToString("N"));
        var captureRoot = root + "-capture";
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(captureRoot);
        var originalDirectory = Environment.CurrentDirectory;
        var saved = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var capture = new Capture { StartedUtc = DateTimeOffset.UtcNow, DisposableRoot = root };
        var capturePath = Path.Combine(captureRoot, "upgrade-capture-012.v1.json");
        var denialLog = Path.Combine(captureRoot, "network-denials.jsonl");
        void Set(string name, string? value)
        {
            saved.TryAdd(name, Environment.GetEnvironmentVariable(name));
            Environment.SetEnvironmentVariable(name, value);
        }
        try
        {
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                var name = (string)entry.Key;
                if (name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("SQUAD_", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("NODE_OPTIONS", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("NODE_PATH", StringComparison.OrdinalIgnoreCase))
                    Set(name, null);
            }
            foreach (var name in new[] { "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA",
                         "DOTNET_CLI_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "NPM_CONFIG_CACHE" })
            {
                var directory = Path.Combine(root, "profile", name);
                Directory.CreateDirectory(directory);
                Set(name, directory);
            }
            Set("TEMP", @"C:\t");
            Set("TMP", @"C:\t");
            Set("MSBUILDTERMINALLOGGER", "off");
            Environment.CurrentDirectory = root;
            var installedRoot = FindInstalledRoot();
            var installedModules = Path.Combine(installedRoot, "node_modules");
            var copiedModules = Path.Combine(root, "source", "node_modules");
            foreach (var package in Packages)
            {
                var from = Path.Combine(installedModules, package);
                var to = Path.Combine(copiedModules, package);
                P.WorkspaceUpgradeSnapshot.CaptureTree(from).CopyTo(from, to);
                capture.Artifacts.Add(new
                {
                    Package = package, InstalledPath = from, ExecutionPath = to,
                    Version = JsonDocument.Parse(File.ReadAllText(Path.Combine(from, "package.json")))
                        .RootElement.GetProperty("version").GetString(),
                    InstalledTreeSha256 = P.WorkspaceUpgradeSourceEvidence.TreeHash(from),
                    ExecutionTreeSha256 = P.WorkspaceUpgradeSourceEvidence.TreeHash(to)
                });
            }
            var node = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"nodejs\node.exe");
            var entryScript = Path.Combine(copiedModules, @"@bradygaster\squad-cli\dist\cli-entry.js");
            var candidate = new P.ResolvedCliCandidate(P.CliSelectionMode.WorkspaceLocal,
                P.CliInstallSource.WorkspaceNpm, P.CliRuntimeType.NodeScript, node, entryScript, "0.12.0", true,
                P.CliCapabilityStatus.Unknown, null, new(null, false, null, null));
            capture.NodeSha256 = P.WorkspaceUpgradeSnapshot.Hash(File.ReadAllBytes(node));
            capture.ProductionAssemblySha256 = P.WorkspaceUpgradeSnapshot.Hash(
                File.ReadAllBytes(typeof(P.WorkspaceUpgradeService).Assembly.Location));
            var preload = Path.Combine(root, "deny-network.mjs");
            File.WriteAllText(preload, "const denialLog = " + JsonSerializer.Serialize(denialLog) + ";\n" + NetworkDenial);
            capture.NetworkPreload = File.ReadAllText(preload);
            capture.NetworkPreloadSha256 = P.WorkspaceUpgradeSnapshot.Hash(File.ReadAllBytes(preload));
            var marker = Path.Combine(root, "hostile-helper-executed");
            var hostile = Path.Combine(root, "hostile-path");
            Directory.CreateDirectory(hostile);
            AddHostileHelpers(hostile, marker);
            Set("PATH", hostile);
            var runner = new OfflineRunner(candidate, root, preload, captureRoot, capture.Commands, marker);
            var resolver = new P.SquadCliResolutionService(runner, new P.SystemEnvironmentProvider());
            candidate = await resolver.ProbeVersionAsync(candidate);
            capture.Candidate = candidate;
            Assert.That(candidate.IsAvailable, Is.True, candidate.ProbeError);
            Assert.That(candidate.Version, Is.EqualTo("0.12.0"));
            capture.SourceFingerprint = P.WorkspaceUpgradeSourceEvidence.Qualify(candidate).Fingerprint;

            foreach (var patchInputs in new[] { false, true })
            {
                var name = patchInputs ? "patcher-inputs" : "ordinary";
                var workspace = Path.Combine(root, name);
                SeedWorkspace(workspace, patchInputs);
                AddHostileHelpers(workspace, marker);
                var before = P.WorkspaceUpgradeSnapshot.Capture(workspace);
                var beforeTree = P.WorkspaceUpgradeSnapshot.CaptureTree(workspace).Fingerprint;
                var storage = Path.Combine(root, name + "-storage");
                P.WorkspaceUpgradeService Service() =>
                    new(runner, new P.SquadInstallerService(runner, resolver), resolver) { StorageRoot = storage };
                var service = Service();
                var scenario = new Scenario { Name = name, BeforeFingerprint = before.Fingerprint };
                capture.Scenarios.Add(scenario);
                scenario.Preview = await service.DryRunAsync(candidate, workspace);
                Assert.That(P.WorkspaceUpgradeSnapshot.CaptureTree(workspace).Fingerprint, Is.EqualTo(beforeTree),
                    "Real preview must preserve every live workspace byte.");
                scenario.Apply = await service.UpgradeAsync(candidate, workspace);
                scenario.AfterApplyFingerprint = P.WorkspaceUpgradeSnapshot.Capture(workspace).Fingerprint;
                if (scenario.Preview.Success && scenario.Preview.IsComplete)
                {
                    if (scenario.Apply.Success)
                    {
                        Assert.That(scenario.AfterApplyFingerprint, Is.Not.EqualTo(before.Fingerprint));
                        AssertPreserved(before, P.WorkspaceUpgradeSnapshot.Capture(workspace));
                        Assert.That(P.SquadWorkspaceMutationSafety.Observe(workspace).ProtectCasting, Is.True,
                            "Upgrade qualification must not grant ordinary casting write permission.");
                        if (patchInputs) AssertPatched(workspace);
                        var upgradedTree = P.WorkspaceUpgradeSnapshot.CaptureTree(workspace).Fingerprint;
                        scenario.ReopenedPreview = await Service().DryRunAsync(candidate, workspace);
                        Assert.That(P.WorkspaceUpgradeSnapshot.CaptureTree(workspace).Fingerprint, Is.EqualTo(upgradedTree));
                        if (!scenario.ReopenedPreview.Success || !scenario.ReopenedPreview.IsComplete)
                            capture.Blockers.Add(name + " reopened preview: " + scenario.ReopenedPreview.ErrorMessage);
                    }
                    else
                        capture.Blockers.Add(name + " apply: " + scenario.Apply.ErrorMessage);

                    var state = await service.GetRecoveryStateAsync(workspace);
                    if (state is { CanRecover: true })
                    {
                        scenario.FailedApplyRecovery = await Service().RecoverAsync(workspace, state.OperationId);
                        Assert.That(scenario.FailedApplyRecovery.Success, Is.False);
                        Assert.That(scenario.FailedApplyRecovery.IsPartial, Is.False);
                        Assert.That(scenario.FailedApplyRecovery.RecoveryState?.Stage, Is.EqualTo("Recovered"),
                            scenario.FailedApplyRecovery.ErrorMessage);
                        Assert.That(P.WorkspaceUpgradeSnapshot.Capture(workspace).Fingerprint, Is.EqualTo(before.Fingerprint));
                        Assert.That(P.WorkspaceUpgradeSnapshot.CaptureTree(workspace).Fingerprint, Is.EqualTo(beforeTree));
                    }

                    // A fresh fixture makes recovery independent of whether ordinary apply succeeded.
                    var recoveryWorkspace = Path.Combine(root, name + "-recovery");
                    SeedWorkspace(recoveryWorkspace, patchInputs);
                    AddHostileHelpers(recoveryWorkspace, marker);
                    var recoveryBefore = P.WorkspaceUpgradeSnapshot.Capture(recoveryWorkspace).Fingerprint;
                    var recoveryTree = P.WorkspaceUpgradeSnapshot.CaptureTree(recoveryWorkspace).Fingerprint;
                    var interrupted = Service();
                    scenario.RecoveryPreview = await interrupted.DryRunAsync(candidate, recoveryWorkspace);
                    if (scenario.RecoveryPreview.Success && scenario.RecoveryPreview.IsComplete)
                    {
                        var writes = 0;
                        interrupted.BeforeMaterializeFile = _ =>
                        {
                            if (++writes == 2) throw new IOException("Controlled real-smoke materialization interruption.");
                        };
                        scenario.InterruptedApply = await interrupted.UpgradeAsync(candidate, recoveryWorkspace);
                        scenario.MaterializationCallbacks = writes;
                        var recoveryState = await Service().GetRecoveryStateAsync(recoveryWorkspace);
                        scenario.RecoveryOperationId = recoveryState?.OperationId;
                        Assert.That(writes, Is.EqualTo(2), scenario.InterruptedApply.ErrorMessage);
                        Assert.That(scenario.InterruptedApply.Success, Is.False);
                        Assert.That(recoveryState?.CanRecover, Is.True);
                        scenario.Recovery = await Service().RecoverAsync(recoveryWorkspace, recoveryState!.OperationId);
                        Assert.That(scenario.Recovery.Success, Is.False);
                        Assert.That(scenario.Recovery.IsPartial, Is.False);
                        Assert.That(scenario.Recovery.RecoveryState?.Stage, Is.EqualTo("Recovered"), scenario.Recovery.ErrorMessage);
                        Assert.That(P.WorkspaceUpgradeSnapshot.Capture(recoveryWorkspace).Fingerprint, Is.EqualTo(recoveryBefore));
                        Assert.That(P.WorkspaceUpgradeSnapshot.CaptureTree(recoveryWorkspace).Fingerprint, Is.EqualTo(recoveryTree));
                        scenario.RecoveryStatus = "executed-exact-restoration";
                    }
                    else capture.Blockers.Add(name + " recovery preview: " + scenario.RecoveryPreview.ErrorMessage);
                }
                else
                {
                    capture.Blockers.Add(name + " preview: " + scenario.Preview.ErrorMessage);
                    Assert.That(scenario.Apply.Success, Is.False);
                    Assert.That(P.WorkspaceUpgradeSnapshot.CaptureTree(workspace).Fingerprint, Is.EqualTo(beforeTree));
                }

                // Capture source output even if the service rejects it; this is NOT a substitute service pass.
                var direct = Path.Combine(root, name + "-direct");
                SeedWorkspace(direct, patchInputs);
                AddHostileHelpers(direct, marker);
                var directBefore = P.WorkspaceUpgradeSnapshot.CaptureTree(direct).Fingerprint;
                scenario.DirectPreview = await runner.RunAsync(candidate, direct, name + " diagnostic dry-run", ["upgrade", "--dry-run"]);
                Assert.That(P.WorkspaceUpgradeSourceEvidence.Lines(scenario.DirectPreview.StandardOutput).Take(2),
                    Is.EqualTo(new[] { "Dry run", "undefined \u2014 previewing upgrade from 0.0.0 \u2192 0.12.0" }));
                Assert.That(P.WorkspaceUpgradeService.ParseDryRunOutput(
                    scenario.DirectPreview.StandardOutput, scenario.DirectPreview.StandardError).IsComplete, Is.True);
                foreach (var malformed in new[]
                {
                    scenario.DirectPreview.StandardOutput.Replace("undefined", "null"),
                    "Dry run\n" + scenario.DirectPreview.StandardOutput,
                    scenario.DirectPreview.StandardOutput.Replace("Run without --dry-run to apply.", "")
                })
                    Assert.That(P.WorkspaceUpgradeService.ParseDryRunOutput(malformed).IsComplete, Is.False,
                        "Captured producer output must not authorize malformed, mixed, or truncated grammar.");
                Assert.That(P.WorkspaceUpgradeSnapshot.CaptureTree(direct).Fingerprint, Is.EqualTo(directBefore));
                scenario.DirectApply = await runner.RunAsync(candidate, direct, name + " diagnostic upgrade", ["upgrade"]);
                foreach (var path in Directory.EnumerateFiles(Path.Combine(direct, ".squad"), "*casting*.json")
                             .Concat(Directory.EnumerateFiles(Path.Combine(direct, @".squad\casting"), "*.json")))
                    scenario.ProducedCastingFiles.Add(Path.GetRelativePath(direct, path), File.ReadAllText(path));
                foreach (var path in new[] { @".squad\casting-policy.json", @".squad\casting\policy.json" })
                    Assert.That(P.WorkspaceUpgradeSnapshot.Hash(File.ReadAllBytes(Path.Combine(direct, path))),
                        Is.EqualTo(P.WorkspaceUpgradeSourceEvidence.PristineCastingPolicyHash));
                if (patchInputs && scenario.DirectApply.Success)
                {
                    AssertPatched(direct);
                    scenario.InProcessPatcherObserved = true;
                    scenario.PatchedFiles.Add(Jsonrpc, File.ReadAllText(Path.Combine(direct, Jsonrpc)));
                    scenario.PatchedFiles.Add(Session, File.ReadAllText(Path.Combine(direct, Session)));
                }
                var beforeDoctor = P.WorkspaceUpgradeSnapshot.CaptureTree(direct).Fingerprint;
                try
                {
                    scenario.DirectDoctor = await runner.RunAsync(candidate, direct, name + " diagnostic doctor", ["doctor"]);
                }
                catch (InvalidOperationException ex)
                {
                    // Preserve the qualification failure; never doctor an unqualified workspace.
                    scenario.DirectDoctorQualificationError = ex.ToString();
                    capture.Blockers.Add(name + " post-upgrade doctor qualification: " + ex.Message);
                    var baselineDoctor = Path.Combine(root, name + "-baseline-doctor");
                    SeedWorkspace(baselineDoctor, patchInputs);
                    AddHostileHelpers(baselineDoctor, marker);
                    scenario.BaselineDoctor = await runner.RunAsync(candidate, baselineDoctor,
                        name + " baseline doctor (not upgraded)", ["doctor"]);
                    Assert.That(scenario.BaselineDoctor.Success, Is.True, scenario.BaselineDoctor.Message);
                }
                Assert.That(scenario.DirectPreview.Success, Is.True, scenario.DirectPreview.Message);
                Assert.That(scenario.DirectApply.Success, Is.True, scenario.DirectApply.Message);
                if (scenario.DirectDoctor is not null)
                {
                    Assert.That(scenario.DirectDoctor.Success, Is.True, scenario.DirectDoctor.Message);
                    Assert.That(P.WorkspaceUpgradeSnapshot.CaptureTree(direct).Fingerprint, Is.EqualTo(beforeDoctor),
                        "Doctor must preserve the full upgraded tree, including out-of-scope root helpers.");
                }
            }
            Assert.That(File.Exists(marker), Is.False, "A hostile PATH/current-directory helper executed.");
            capture.HostileHelperMarkerAbsent = true;
            capture.NetworkDenials = File.Exists(denialLog) ? File.ReadAllLines(denialLog) : [];
            Assert.That(capture.NetworkDenials.Any(line => line.Contains("https.request", StringComparison.Ordinal)), Is.True,
                "The real ordinary upgrade must hit the offline registry denial, not a fabricated registry/cache response.");
            Assert.That(P.WorkspaceUpgradeSourceEvidence.Qualify(candidate).Fingerprint, Is.EqualTo(capture.SourceFingerprint));
            capture.Status = capture.Blockers.Count == 0 ? "passed-limited-offline-smoke" : "blocked";
            Assert.That(capture.Blockers, Is.Empty, string.Join("\n", capture.Blockers));
        }
        catch (Exception ex)
        {
            capture.Status = "blocked";
            capture.Failure = ex.ToString();
            throw;
        }
        finally
        {
            capture.CompletedUtc = DateTimeOffset.UtcNow;
            capture.NetworkDenials = File.Exists(denialLog) ? File.ReadAllLines(denialLog) : [];
            File.WriteAllText(capturePath, JsonSerializer.Serialize(capture, new JsonSerializerOptions { WriteIndented = true }));
            TestContext.Progress.WriteLine("REAL_CAPTURE=" + capturePath);
            TestContext.AddTestAttachment(capturePath);
            Environment.CurrentDirectory = originalDirectory;
            foreach (var entry in saved) Environment.SetEnvironmentVariable(entry.Key, entry.Value);
            Directory.Delete(root, recursive: true);
        }
    }

    private static string FindInstalledRoot()
    {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,
                   @"node_modules\@bradygaster\squad-cli\dist\cli-entry.js")))
            root = root.Parent;
        return root?.FullName ?? throw new InvalidOperationException("Installed pinned 0.12 artifacts are required; no fetch is allowed.");
    }

    private static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static void SeedWorkspace(string root, bool patchInputs)
    {
        Write(root, @".git\HEAD", "ref: refs/heads/main\n");
        Write(root, @".git\config", "[core]\n\trepositoryformatversion = 0\n\tbare = false\n[remote \"origin\"]\n\turl = https://github.com/offline-smoke/disposable.git\n");
        Directory.CreateDirectory(Path.Combine(root, @".git\objects"));
        Directory.CreateDirectory(Path.Combine(root, @".git\refs\heads"));
        Write(root, @".squad\team.md", "# Disposable Team\n\n## Members\n\n| Name | Role |\n| --- | --- |\n| Smoke | Engineer |\n");
        Write(root, @".squad\routing.md", "# Routing\n\nSmoke handles disposable smoke work.\n");
        Write(root, @".squad\decisions.md", "# Decisions\n\nPreserve this user-owned decision.\n");
        Write(root, @".squad\casting\registry.json", """{"agents":{}}""");
        Write(root, @".squad\agents\smoke\history.md", "# History\n\nPreserve user history.\n");
        Write(root, @".squad\templates\charter.md", "Old disposable template.\n");
        if (patchInputs)
        {
            Write(root, Jsonrpc, """{"name":"vscode-jsonrpc","version":"8.2.1"}""");
            Write(root, Session, "import { x } from 'vscode-jsonrpc/node';\nthrow new Error('Input-only patch fixture must never be imported');\n");
        }
    }

    private static void AddHostileHelpers(string root, string marker)
    {
        foreach (var helper in new[] { "git", "copilot", "node", "npm", "npx" })
            Write(root, helper + ".cmd", $"@echo hostile>\"{marker}\"\r\n@exit /b 91\r\n");
    }

    private static void AssertPreserved(P.WorkspaceUpgradeSnapshot before, P.WorkspaceUpgradeSnapshot after)
    {
        P.WorkspaceUpgradeSourceEvidence.EnsureCastingPreserved(before, after);
        foreach (var path in new[] { @".squad\team.md", @".squad\routing.md", @".squad\decisions.md",
                     @".squad\casting\registry.json", @".squad\agents\smoke\history.md", @".git\config", @".git\HEAD" })
            Assert.That(after.Entries[path], Is.EqualTo(before.Entries[path]), path);
    }

    private static void AssertPatched(string root)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, Jsonrpc)));
        Assert.That(json.RootElement.GetProperty("exports").TryGetProperty("./node.js", out _), Is.True);
        Assert.That(File.ReadAllText(Path.Combine(root, Session)), Does.Contain("from \"vscode-jsonrpc/node.js\""));
    }

    private sealed class OfflineRunner(P.ResolvedCliCandidate selected, string probeDirectory, string preload,
        string captureRoot, List<CommandCapture> commands, string marker)
        : P.IWorkspaceUpgradeJournalCommandRunner, P.IProcessRunner
    {
        private readonly P.WorkspaceUpgradeCommandRunner _runner = new();

        public Task<P.SquadCommandResult> RunAsync(P.SquadCliCommandDefinition command, string activeDirectory) =>
            throw new NotSupportedException("Smoke requires an exact selected candidate.");

        public Task<P.SquadCommandResult> RunAsync(P.ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments) =>
            RunJournaledAsync(candidate, activeDirectory, displayName, commandArguments, null!);

        public async Task<P.SquadCommandResult> RunJournaledAsync(P.ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments, string journalDirectory)
        {
            Assert.That(Path.GetFullPath(activeDirectory), Does.StartWith(@"C:\t\").IgnoreCase);
            AddHostileHelpers(activeDirectory, marker);
            var start = P.WorkspaceUpgradeCommandRunner.BuildStartInfo(candidate, activeDirectory, commandArguments);
            return await Execute(start, displayName, candidate.EntryScriptPath, journalDirectory, commandArguments);
        }

        public async Task<P.CliInvocationResult> RunAsync(string fileName, string[] args, TimeSpan timeout)
        {
            Assert.That(fileName, Is.EqualTo(selected.ExecutablePath));
            var isCli = args.SequenceEqual(new[] { selected.EntryScriptPath!, "--version" });
            Assert.That(isCli || args.SequenceEqual(new[] { "--version" }), Is.True, "Only selected CLI/Node version probes are allowed.");
            var start = P.WorkspaceUpgradeCommandRunner.BuildStartInfo(selected, probeDirectory, ["--version"]);
            if (!isCli) start.ArgumentList.Remove(selected.EntryScriptPath!);
            var result = await Execute(start, isCli ? "selected CLI version" : "selected Node version",
                isCli ? selected.EntryScriptPath : null, null, args);
            return new(result.ExitCode ?? -1, result.StandardOutput, result.StandardError, result.ExitCode is null);
        }

        private async Task<P.SquadCommandResult> Execute(ProcessStartInfo start, string name, string? entry,
            string? journal, IReadOnlyList<string> logicalArguments)
        {
            var arguments = start.ArgumentList.ToArray();
            start.ArgumentList.Clear();
            start.ArgumentList.Add("--import");
            start.ArgumentList.Add(new Uri(preload).AbsoluteUri);
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            Assert.That(start.Environment["PATH"], Is.Empty);
            var logs = journal ?? Path.Combine(captureRoot, "command-" + commands.Count);
            var result = await _runner.RunContainedAsync(start, name, entry, logs);
            commands.Add(new(name, start.FileName, start.WorkingDirectory, logicalArguments.ToArray(),
                start.ArgumentList.ToArray(),
                Directory.Exists(Path.Combine(start.WorkingDirectory, @".git\objects")),
                Directory.Exists(Path.Combine(start.WorkingDirectory, @".git\refs")), result));
            return result;
        }
    }

    private sealed record CommandCapture(string Name, string Executable, string WorkingDirectory,
        string[] CommandArguments, string[] ActualArguments, bool GitObjectsDirectoryPresent,
        bool GitRefsDirectoryPresent, P.SquadCommandResult Result);

    private sealed class Scenario
    {
        public string Name { get; set; } = "";
        public string BeforeFingerprint { get; set; } = "";
        public string? AfterApplyFingerprint { get; set; }
        public P.WorkspaceUpgradeDryRunResult? Preview { get; set; }
        public P.WorkspaceUpgradeResult? Apply { get; set; }
        public P.WorkspaceUpgradeDryRunResult? ReopenedPreview { get; set; }
        public P.WorkspaceUpgradeResult? FailedApplyRecovery { get; set; }
        public P.WorkspaceUpgradeDryRunResult? RecoveryPreview { get; set; }
        public P.WorkspaceUpgradeResult? InterruptedApply { get; set; }
        public int MaterializationCallbacks { get; set; }
        public string? RecoveryOperationId { get; set; }
        public P.WorkspaceUpgradeResult? Recovery { get; set; }
        public string RecoveryStatus { get; set; } = "not-executed-preview-blocked";
        public P.SquadCommandResult? DirectPreview { get; set; }
        public P.SquadCommandResult? DirectApply { get; set; }
        public P.SquadCommandResult? DirectDoctor { get; set; }
        public string? DirectDoctorQualificationError { get; set; }
        public P.SquadCommandResult? BaselineDoctor { get; set; }
        public Dictionary<string, string> ProducedCastingFiles { get; set; } = [];
        public Dictionary<string, string> PatchedFiles { get; set; } = [];
        public bool InProcessPatcherObserved { get; set; }
    }

    private sealed class Capture
    {
        public int SchemaVersion { get; set; } = 1;
        public string Status { get; set; } = "incomplete";
        public string Scope { get; set; } = "Installed exact 0.12.0 Windows offline smoke only; not later-version, release, network, or native UI qualification.";
        public string Adaptation { get; set; } = "Production service/resolver/BuildStartInfo/RunContainedAsync; appended denial-only preload. Registry failures trigger the CLI's own insider fallback. Production origin bridge and unavailable Copilot callback are unchanged. Patcher fixtures are input data, never imports. Raw Result output is unnormalized.";
        public DateTimeOffset StartedUtc { get; set; }
        public DateTimeOffset CompletedUtc { get; set; }
        public string DisposableRoot { get; set; } = "";
        public string? Failure { get; set; }
        public List<string> Blockers { get; set; } = [];
        public List<object> Artifacts { get; set; } = [];
        public string? NodeSha256 { get; set; }
        public string? ProductionAssemblySha256 { get; set; }
        public P.ResolvedCliCandidate? Candidate { get; set; }
        public string? SourceFingerprint { get; set; }
        public string? NetworkPreload { get; set; }
        public string? NetworkPreloadSha256 { get; set; }
        public string[] NetworkDenials { get; set; } = [];
        public bool HostileHelperMarkerAbsent { get; set; }
        public List<CommandCapture> Commands { get; set; } = [];
        public List<Scenario> Scenarios { get; set; } = [];
    }
}
