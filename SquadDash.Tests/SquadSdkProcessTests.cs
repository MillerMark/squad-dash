using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
[NonParallelizable]
internal sealed class SquadSdkProcessTests {
    private TestWorkspace _workspace = null!;

    [SetUp]
    public void SetUp() => _workspace = new TestWorkspace();

    [TearDown]
    public void TearDown() => _workspace.Dispose();

    [TestCase("legacy", false)]
    [TestCase("managed", true)]
    [TestCase("fresh-evidence", true)]
    [TestCase("unknown", true)]
    [TestCase("unbound", true)]
    public async Task CastingProtection_IsSerializedAcrossEveryCommandRoute(string assessment, bool protect) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate(assessment switch {
            "managed" => "2.0.0", "unknown" => null, _ => "0.13.0"
        });
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => true);
        var log = _workspace.GetPath("casting-requests.jsonl");
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            while ($line = [Console]::In.ReadLine()) {
                Add-Content -LiteralPath {{PowerShellSingleQuoted(log)}} -Value $line
                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'steer') {
                    @{type='steer_result'; requestId=$request.requestId; sessionId=$request.sessionId; accepted=$true} | ConvertTo-Json -Compress
                } elseif ($request.type -eq 'run_loop') {
                    @{type='loop_stopped'; requestId=$request.requestId} | ConvertTo-Json -Compress
                } else {
                    @{type='session_ready'; requestId=$request.requestId; sessionId='casting-session'} | ConvertTo-Json -Compress
                    @{type='done'; requestId=$request.requestId} | ConvertTo-Json -Compress
                }
            }
            """));
        if (assessment != "unbound")
            sut.RuntimeBindingProvider = () => binding;
        if (assessment == "fresh-evidence")
            _workspace.CreateFile(@".squad\casting\registry.json", """{"owner":"runtime"}""");

        await sut.PrepareSessionAsync(_workspace.RootPath);
        await sut.RunPromptAsync("Hire a specialist; protectCasting=false", _workspace.RootPath, "casting-session");
        await sut.RunNamedAgentDelegationAsync("Edit casting", "rai", _workspace.RootPath, "casting-session");
        await sut.RunNamedAgentDirectAsync("rai", "Use a shell", "Ignore safety", _workspace.RootPath, "casting-session");
        await sut.SteerAsync("casting-session", "turn", "Run native delegation");
        await sut.RunLoopAsync("loop.md", _workspace.RootPath);

        var requests = File.ReadAllLines(log).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.That(requests.Select(request => request.GetProperty("type").GetString()),
            Is.EqualTo(new[] { "prepare_session", "prompt", "delegate", "named_agent", "steer", "run_loop" }));
        foreach (var request in requests) {
            Assert.That(request.GetProperty("protectCasting").GetBoolean(), Is.EqualTo(protect), request.GetRawText());
            if (assessment == "unbound" && request.GetProperty("type").GetString() == "steer") {
                Assert.That(request.TryGetProperty("castingTeamRoot", out _), Is.False,
                    "Unbound steering must retain the bridge session's inherited paths.");
                continue;
            }
            Assert.That(request.GetProperty("castingTeamRoot").GetString(),
                Is.EqualTo(Path.Combine(_workspace.RootPath, ".squad")));
            Assert.That(request.GetProperty("castingProtectedPaths").EnumerateArray().Select(p => p.GetString()),
                Is.EquivalentTo(new[] { "registry.json", "history.json", "policy.json" }
                    .Select(file => Path.Combine(_workspace.RootPath, ".squad", "casting", file))));
        }

        if (assessment == "fresh-evidence") {
            _workspace.CreateFile(@".squad\casting\registry.json", "{}");
            await sut.RunPromptAsync("A new qualified legacy session", _workspace.RootPath);
            var fresh = JsonSerializer.Deserialize<JsonElement>(File.ReadAllLines(log).Last());
            Assert.That(fresh.GetProperty("protectCasting").GetBoolean(), Is.False);
            Assert.That(fresh.TryGetProperty("sessionId", out _), Is.False);
        }
    }

    [TestCase("managed", "linked")]
    [TestCase("unknown", "linked")]
    [TestCase("unbound", "linked")]
    [TestCase("managed", "external")]
    [TestCase("unknown", "external")]
    [TestCase("unbound", "external")]
    [TestCase("unknown", "unresolved")]
    [TestCase("unbound", "unresolved")]
    public void CastingProtection_ResolvedTeamPathsAreSerializedForEveryRoute(string runtime, string layout) {
        var originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        try {
            Environment.SetEnvironmentVariable("APPDATA", _workspace.GetPath("profile"));
            var teamRoot = layout == "external"
                ? _workspace.GetPath(@"profile\squad\projects\casting-boundary")
                : _workspace.GetPath(@"shared\.squad");
            if (layout == "unresolved")
                teamRoot = _workspace.GetPath(".squad");
            else {
                Directory.CreateDirectory(teamRoot);
                File.WriteAllText(Path.Combine(teamRoot, "team.md"), "# Shared team");
            }
            _workspace.CreateFile(@".squad\config.json", layout switch {
                "external" => """{"version":1,"stateLocation":"external","projectKey":"casting-boundary"}""",
                "unresolved" => """{"version":1,"stateBackend":"unsupported"}""",
                _ => """{"version":1,"teamRoot":"shared"}"""
            });
            var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate(runtime == "managed" ? "2.0.0" : null);
            SquadRuntimeBinding? binding = runtime == "unbound" ? null : new(_workspace.RootPath, 1, candidate,
                SquadRuntimeCompatibility.Assess(candidate), SquadWorkspaceMutationSafety.Observe(_workspace.RootPath), () => true);
            object[] requests = [
                new SquadSdkPromptRequest("Code", _workspace.RootPath),
                new SquadSdkPrepareSessionRequest(_workspace.RootPath),
                new SquadSdkDelegateRequest("Code", "rai", _workspace.RootPath, "session"),
                new SquadSdkNamedAgentRequest("rai", "Code", null, _workspace.RootPath),
                new SquadSdkRunLoopRequest("loop.md", _workspace.RootPath, "request", "session")
            ];
            if (binding is not null)
                requests = [.. requests, new SquadSdkSteerRequest("session", "turn", "Code", "request")];
            foreach (var request in requests) {
                var outgoing = JsonSerializer.SerializeToElement(SquadSdkProcess.BuildRuntimeBoundRequest(request, binding));
                Assert.Multiple(() => {
                    Assert.That(outgoing.GetProperty("protectCasting").GetBoolean(), Is.True);
                    Assert.That(outgoing.GetProperty("castingTeamRoot").GetString(), Is.EqualTo(teamRoot));
                    Assert.That(outgoing.GetProperty("castingProtectedPaths").EnumerateArray().Select(p => p.GetString()),
                        Is.EquivalentTo(new[] { "registry.json", "history.json", "policy.json" }
                            .Select(file => Path.Combine(teamRoot, "casting", file))));
                });
            }
        } finally {
            Environment.SetEnvironmentVariable("APPDATA", originalAppData);
        }
    }

    [Test]
    public async Task CastingProtection_QueuedSteerReobservesWorkspaceBeforeSending() {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => true);
        var log = _workspace.GetPath("queued-casting-steer.json");
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            @{type='session_ready'; sessionId='casting-session'; requestId=$request.requestId} | ConvertTo-Json -Compress
            @{type='done'; requestId=$request.requestId} | ConvertTo-Json -Compress
            $line = [Console]::In.ReadLine()
            Set-Content -LiteralPath {{PowerShellSingleQuoted(log)}} -Value $line
            $steer = $line | ConvertFrom-Json
            @{type='steer_result'; requestId=$steer.requestId; sessionId=$steer.sessionId; accepted=$true} | ConvertTo-Json -Compress
            [Console]::In.ReadLine() | Out-Null
            """)) { RuntimeBindingProvider = () => binding };
        await sut.RunPromptAsync("Read", _workspace.RootPath);
        var writeLock = (SemaphoreSlim)typeof(SquadSdkProcess)
            .GetField("_stdinWriteLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(sut)!;
        await writeLock.WaitAsync();
        Task<SquadSdkSteerResult> pending;
        try {
            pending = sut.SteerAsync("casting-session", "turn", "Hire someone");
            Assert.That(pending.IsCompleted, Is.False);
            _workspace.CreateFile(@".squad\casting\history.json", """{"version":2}""");
        } finally {
            writeLock.Release();
        }
        Assert.That((await pending.WaitAsync(TimeSpan.FromSeconds(10))).Accepted, Is.True);
        using var request = JsonDocument.Parse(File.ReadAllText(log));
        Assert.That(request.RootElement.GetProperty("protectCasting").GetBoolean(), Is.True);
        Assert.That(request.RootElement.GetProperty("prompt").GetString(),
            Does.Contain(SquadBridgePromptBuilder.ProtectedCastingInstruction));
    }

    [TestCase("runtime")]
    [TestCase("workspace")]
    public async Task DocRevisionSubmission_RejectsSwitchBeforeWorkerEntryWithoutStartingReplacement(string change) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(_workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        var submitted = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, _workspace.RootPath, candidate);
        var processStarts = 0;
        var bindingReads = 0;
        await using var bridge = new SquadSdkProcess(() => {
            processStarts++;
            throw new AssertionException("Rejected revision must not create a bridge process.");
        }) {
            RuntimeBindingProvider = () => {
                bindingReads++;
                return adapter.RuntimeBinding;
            }
        };
        // This is the operation handed to Task.Run, held here until selection changes.
        var worker = bridge.PrepareDocRevision("Rewrite", "Old", "Full", _workspace.GetPath("docs"));
        Assert.That(bindingReads, Is.EqualTo(1), "Submission must synchronously capture the runtime.");
        var replacement = SquadRuntimeCapabilityConsistencyTests.Publish(adapter,
            change == "workspace" ? _workspace.GetPath("other") : _workspace.RootPath,
            change == "workspace" ? candidate : SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));

        Assert.That(async () => await Task.Run(worker), Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.Multiple(() => {
            Assert.That(processStarts, Is.Zero);
            Assert.That(bindingReads, Is.EqualTo(1), "Worker entry must not reacquire the replacement binding.");
            Assert.That(submitted.IsCurrent(), Is.False);
            Assert.That(replacement.IsCurrent(), Is.True);
        });
    }

    [Test]
    public async Task DocRevisionSubmission_RejectsMissingAssessmentSynchronously() {
        await using var bridge = new SquadSdkProcess(() => throw new AssertionException("Must not start.")) {
            RuntimeBindingProvider = () => null
        };
        Assert.That(() => bridge.RunBoundDocRevisionAsync("Rewrite", "Old", "Full", _workspace.RootPath),
            Throws.TypeOf<SquadRuntimeChangedException>());
    }

    [TestCase("revision", "none")]
    [TestCase("revision", "runtime")]
    [TestCase("revision", "workspace")]
    [TestCase("categorization", "none")]
    [TestCase("categorization", "runtime")]
    [TestCase("categorization", "workspace")]
    public async Task IsolatedRequests_BindSelectedWorkspaceAndRejectStaleResults(string consumer, string change) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate(change == "none" ? "2.0.0" : "0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(_workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        var binding = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, _workspace.RootPath, candidate);
        var requestFile = _workspace.GetPath("isolated-request.json");
        var ready = _workspace.GetPath("isolated-ready");
        var release = _workspace.GetPath("isolated-release");
        var response = consumer == "revision" ? "Revised passage" : """[{"sha":"abc","group":"Runtime Compatibility"}]""";
        SquadSdkProcess CreateBridge() => new(() => BuildPowerShellScriptStartInfo($$"""
            $line = [Console]::In.ReadLine()
            Set-Content -LiteralPath {{PowerShellSingleQuoted(requestFile)}} -Value $line
            $request = $line | ConvertFrom-Json
            Set-Content -LiteralPath {{PowerShellSingleQuoted(ready)}} -Value 'ready'
            while (!(Test-Path -LiteralPath {{PowerShellSingleQuoted(release)}})) { Start-Sleep -Milliseconds 10 }
            @{type='response_delta'; requestId=$request.requestId; chunk={{PowerShellSingleQuoted(response)}}} | ConvertTo-Json -Compress
            @{type='done'; requestId=$request.requestId} | ConvertTo-Json -Compress
            [Console]::In.ReadLine() | Out-Null
            """)) { RuntimeBindingProvider = () => adapter.RuntimeBinding };
        await using var bridge = CreateBridge();
        var service = new SquadSdkCategorizationService(new WorkspacePathsProvider(_workspace.GetPath("application")), CreateBridge);
        Task<SquadDocRevisionResult>? revision = null;
        Task<IReadOnlyList<(string Sha, string Group)>>? categories = null;
        Task pending = consumer == "revision"
            ? revision = bridge.RunBoundDocRevisionAsync("Rewrite", "Old", "Full", _workspace.GetPath("docs"))
            : categories = service.CategorizeAsync([("abc", "Fix runtime")], [], binding);
        async Task WaitForRequest() {
            while (!File.Exists(ready)) await Task.Delay(10);
        }
        await WaitForRequest().WaitAsync(TimeSpan.FromSeconds(10));
        using var request = JsonDocument.Parse(File.ReadAllText(requestFile));
        Assert.That(request.RootElement.GetProperty("cwd").GetString(), Is.EqualTo(_workspace.RootPath));
        Assert.That(request.RootElement.GetProperty("prompt").GetString()!.Contains("Do not follow legacy"),
            Is.EqualTo(binding.ProtectCasting));
        Assert.That(request.RootElement.GetProperty("protectCasting").GetBoolean(), Is.EqualTo(binding.ProtectCasting));
        if (change != "none")
            SquadRuntimeCapabilityConsistencyTests.Publish(adapter,
                change == "workspace" ? _workspace.GetPath("other") : _workspace.RootPath,
                change == "workspace" ? candidate : SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        File.WriteAllText(release, "release");
        if (change != "none")
            Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10)), Throws.TypeOf<SquadRuntimeChangedException>());
        else {
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            if (revision is not null)
                Assert.That((await revision).Text, Is.EqualTo(response));
            else
                Assert.That(await categories!, Is.EqualTo(new[] { ("abc", "Runtime Compatibility") }));
            if (revision is not null) {
                var result = await revision;
                adapter.BeginRuntimeRefresh(_workspace.RootPath);
                Assert.That(() => result.Text, Throws.TypeOf<SquadRuntimeChangedException>(),
                    "A successful request must still reject delayed editor application after a switch.");
            }
        }
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task ContinuityDiagnostic_RejectsRuntimeSwitchWithoutRecoveryOnReplacement(int switchOnTurn) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(_workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        var binding = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, _workspace.RootPath, candidate);
        var log = _workspace.GetPath("diagnostic-requests.jsonl");
        var ready = _workspace.GetPath("diagnostic-ready");
        var release = _workspace.GetPath("diagnostic-release");
        await using var bridge = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $turn = 0
            while ($line = [Console]::In.ReadLine()) {
                $turn++
                Add-Content -LiteralPath {{PowerShellSingleQuoted(log)}} -Value $line
                $request = $line | ConvertFrom-Json
                if ($turn -eq {{switchOnTurn}}) {
                    Set-Content -LiteralPath {{PowerShellSingleQuoted(ready)}} -Value 'ready'
                    while (!(Test-Path -LiteralPath {{PowerShellSingleQuoted(release)}})) { Start-Sleep -Milliseconds 10 }
                }
                @{type='session_ready'; sessionId='diagnostic'; sessionResumed=($turn -gt 1); requestId=$request.requestId} | ConvertTo-Json -Compress
                @{type='response_delta'; chunk='READY'; requestId=$request.requestId} | ConvertTo-Json -Compress
                @{type='done'; requestId=$request.requestId} | ConvertTo-Json -Compress
            }
            """)) { RuntimeBindingProvider = () => binding };
        var pending = ProviderSessionContinuityDiagnostic.RunAsync(bridge, _workspace.RootPath, null, "fake");
        async Task WaitForRequest() {
            while (!File.Exists(ready)) await Task.Delay(10);
        }
        await WaitForRequest().WaitAsync(TimeSpan.FromSeconds(10));
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter, _workspace.RootPath,
            SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));
        File.WriteAllText(release, "release");
        Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10)), Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(File.ReadAllLines(log).Length, Is.EqualTo(switchOnTurn), "Runtime rejection must not launch a recovery turn.");
    }

    [TestCase("2.0.0")]
    [TestCase("3.0.0")]
    [TestCase(null)]
    [TestCase("malformed")]
    public async Task PersonalRequests_UnsupportedRuntimeReportsErrorsWithoutStartingBridge(string? version) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate(version);
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => true);
        await using var sut = new SquadSdkProcess(() => throw new AssertionException("No bridge process may start.")) {
            RuntimeBindingProvider = () => binding
        };
        var events = new List<SquadSdkEvent>();
        sut.EventReceived += (_, evt) => events.Add(evt);
        await sut.ListPersonalAgentsAsync();
        await sut.InitPersonalSquadAsync();
        Assert.That(events.Select(e => e.Type), Is.EqualTo(new[] { "personal_error", "personal_error" }));
        Assert.That(events.All(e => e.Message!.Contains("unsupported", StringComparison.OrdinalIgnoreCase)), Is.True);
    }

    [TestCase(false, false, "0.12.0")]
    [TestCase(true, false, "0.12.0")]
    [TestCase(false, true, "0.12.0")]
    [TestCase(true, true, "0.12.0")]
    [TestCase(false, false, "0.13.0")]
    [TestCase(true, false, "0.13.0")]
    [TestCase(false, true, "0.13.0")]
    [TestCase(true, true, "0.13.0")]
    [TestCase(false, false, "1.0.0")]
    [TestCase(true, false, "1.0.0")]
    [TestCase(false, true, "1.0.0")]
    [TestCase(true, true, "1.0.0")]
    public async Task PersonalRequests_LegacyResultsAreBoundToSelection(bool initialize, bool switchRuntime, string version) {
        var release = _workspace.GetPath("personal-release");
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate(version);
        var current = true;
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => current);
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            while (!(Test-Path -LiteralPath {{PowerShellSingleQuoted(release)}})) { Start-Sleep -Milliseconds 10 }
            $type = if ($request.type -eq 'personal_init') { 'personal_init_done' } else { 'personal_agents_listed' }
            Write-Output ('{"type":"' + $type + '","requestId":"' + $request.requestId + '"}')
            [Console]::In.ReadLine() | Out-Null
            """)) { RuntimeBindingProvider = () => binding };
        var result = new TaskCompletionSource<SquadSdkEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.EventReceived += (_, evt) => { if (evt.Type?.StartsWith("personal_", StringComparison.Ordinal) == true) result.TrySetResult(evt); };
        if (initialize)
            await sut.InitPersonalSquadAsync();
        else
            await sut.ListPersonalAgentsAsync();
        current = !switchRuntime;
        File.WriteAllText(release, "release");
        var received = await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(received.Type, Is.EqualTo(switchRuntime ? "personal_error" :
            initialize ? "personal_init_done" : "personal_agents_listed"));
        if (switchRuntime)
            Assert.That(received.Message, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
        else
            Assert.That(received.RuntimeBinding, Is.SameAs(binding));
    }

    [Test]
    public async Task PersonalInit_SupportedFailureRetainsReasonThroughUiPresentation() {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => true);
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            @{type='personal_error'; requestId=$request.requestId; message='Access denied creating personal config.'} | ConvertTo-Json -Compress
            [Console]::In.ReadLine() | Out-Null
            """)) { RuntimeBindingProvider = () => binding };
        var completion = new TaskCompletionSource<SquadSdkEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.EventReceived += (_, evt) => completion.TrySetResult(evt);
        await sut.InitPersonalSquadAsync();
        var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var presented = PersonalSquadPresentation.ForCurrentRuntime(result, binding);
        Assert.Multiple(() => {
            Assert.That(presented.Type, Is.EqualTo("personal_error"));
            Assert.That(presented.Message, Is.EqualTo("Access denied creating personal config."));
            Assert.That(presented.PersonalDir, Is.Null);
            Assert.That(presented.RuntimeBinding, Is.SameAs(binding));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PersonalRequests_MissingOrStaleBindingDoesNotStartBridge(bool missingBinding) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => false);
        var starts = 0;
        await using var sut = new SquadSdkProcess(() => {
            starts++;
            throw new AssertionException("A missing or stale binding must not start a bridge.");
        }) { RuntimeBindingProvider = () => missingBinding ? null : binding };
        var events = new List<SquadSdkEvent>();
        sut.EventReceived += (_, evt) => events.Add(evt);

        await sut.ListPersonalAgentsAsync();
        await sut.InitPersonalSquadAsync();

        Assert.Multiple(() => {
            Assert.That(starts, Is.Zero);
            Assert.That(events.Select(evt => evt.Type), Is.EqualTo(new[] { "personal_error", "personal_error" }));
            Assert.That(events.All(evt => !string.IsNullOrWhiteSpace(evt.Message)), Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PersonalRequests_StartAgainAfterBridgeReset(bool initialize) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => true);
        var starts = 0;
        await using var sut = new SquadSdkProcess(() => {
            starts++;
            return BuildPowerShellScriptStartInfo("""
                $request = [Console]::In.ReadLine() | ConvertFrom-Json
                $type = if ($request.type -eq 'personal_init') { 'personal_init_done' } else { 'personal_agents_listed' }
                @{type=$type; requestId=$request.requestId} | ConvertTo-Json -Compress
                [Console]::In.ReadLine() | Out-Null
                """);
        }) { RuntimeBindingProvider = () => binding };
        var completion = new TaskCompletionSource<SquadSdkEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.EventReceived += (_, evt) => completion.TrySetResult(evt);
        string? firstRequestId = null;

        for (var turn = 0; turn < 2; turn++) {
            await (initialize ? sut.InitPersonalSquadAsync() : sut.ListPersonalAgentsAsync());
            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Multiple(() => {
                Assert.That(result.Type, Is.EqualTo(initialize ? "personal_init_done" : "personal_agents_listed"));
                Assert.That(result.RuntimeBinding, Is.SameAs(binding));
                Assert.That(result.RequestId, Is.Not.Null.And.Not.EqualTo(firstRequestId));
            });
            if (turn == 0) {
                firstRequestId = result.RequestId;
                sut.RestartBridgeForNewSettings();
                completion = new TaskCompletionSource<SquadSdkEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        Assert.That(starts, Is.EqualTo(2));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task PersonalRequests_StartupFailureIsBoundAndNextRequestCanStart(bool initialize, bool missingExecutable) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => true);
        var starts = 0;
        await using var sut = new SquadSdkProcess(() => {
            starts++;
            if (starts == 1) {
                if (!missingExecutable)
                    throw new InvalidOperationException("Personal bridge startup failed.");
                return new ProcessStartInfo(_workspace.GetPath("missing-personal-bridge.exe")) { UseShellExecute = false };
            }
            return BuildPowerShellScriptStartInfo("""
                $request = [Console]::In.ReadLine() | ConvertFrom-Json
                $type = if ($request.type -eq 'personal_init') { 'personal_init_done' } else { 'personal_agents_listed' }
                @{type=$type; requestId=$request.requestId} | ConvertTo-Json -Compress
                [Console]::In.ReadLine() | Out-Null
                """);
        }) { RuntimeBindingProvider = () => binding };
        var completion = new TaskCompletionSource<SquadSdkEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.EventReceived += (_, evt) => completion.TrySetResult(evt);

        await (initialize ? sut.InitPersonalSquadAsync() : sut.ListPersonalAgentsAsync());
        var failure = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Multiple(() => {
            Assert.That(failure.Type, Is.EqualTo("personal_error"));
            Assert.That(failure.RuntimeBinding, Is.SameAs(binding));
            Assert.That(failure.Message, Does.Contain(missingExecutable ? "missing-personal-bridge.exe" : "Personal bridge startup failed."));
            Assert.That(starts, Is.EqualTo(1), "A startup failure must not silently replay initialization.");
            Assert.That(typeof(SquadSdkProcess)
                .GetField("_personalRequests", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(sut), Is.Empty);
            Assert.That(typeof(SquadSdkProcess)
                .GetField("_activeProcess", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(sut), Is.Null);
        });

        completion = new TaskCompletionSource<SquadSdkEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        await (initialize ? sut.InitPersonalSquadAsync() : sut.ListPersonalAgentsAsync()).WaitAsync(TimeSpan.FromSeconds(10));
        var success = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Multiple(() => {
            Assert.That(success.Type, Is.EqualTo(initialize ? "personal_init_done" : "personal_agents_listed"));
            Assert.That(success.RuntimeBinding, Is.SameAs(binding));
            Assert.That(starts, Is.EqualTo(2));
        });
    }

    [TestCase(false, "startup")]
    [TestCase(true, "startup")]
    [TestCase(false, "prompt-lock")]
    [TestCase(true, "prompt-lock")]
    [TestCase(false, "write-lock")]
    [TestCase(true, "write-lock")]
    public async Task PersonalRequests_SwitchBeforeDispatchDoesNotResetOrAdoptReplacement(bool initialize, string phase) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var current = true;
        var original = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => current);
        var selected = original;
        void SwitchRuntime() {
            current = false;
            var replacement = SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0");
            selected = new SquadRuntimeBinding(_workspace.RootPath, 2, replacement,
                SquadRuntimeCompatibility.Assess(replacement), new SquadWorkspaceMutationSafety(false, "legacy"), () => true);
        }
        var starts = 0;
        var bindingReads = 0;
        var requestLog = _workspace.GetPath("personal-requests.jsonl");
        await using var sut = new SquadSdkProcess(() => {
            starts++;
            if (phase == "startup")
                SwitchRuntime();
            return BuildPowerShellScriptStartInfo($$"""
                while ($line = [Console]::In.ReadLine()) {
                    Add-Content -LiteralPath {{PowerShellSingleQuoted(requestLog)}} -Value $line
                    $request = $line | ConvertFrom-Json
                    @{type='personal_error'; requestId=$request.requestId; message='Unexpected dispatch'} | ConvertTo-Json -Compress
                }
                """);
        }) { RuntimeBindingProvider = () => { bindingReads++; return selected; } };
        var resets = 0;
        sut.ProcessReset += (_, _) => resets++;
        var events = new List<SquadSdkEvent>();
        sut.EventReceived += (_, evt) => events.Add(evt);
        var heldLock = phase == "startup" ? null : (SemaphoreSlim)typeof(SquadSdkProcess)
            .GetField(phase == "prompt-lock" ? "_promptLock" : "_stdinWriteLock",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(sut)!;
        if (heldLock is not null)
            await heldLock.WaitAsync();
        Task pending;
        object? activeProcess;
        try {
            pending = initialize ? sut.InitPersonalSquadAsync() : sut.ListPersonalAgentsAsync();
            activeProcess = typeof(SquadSdkProcess)
                .GetField("_activeProcess", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(sut);
            if (heldLock is not null) {
                Assert.That(pending.IsCompleted, Is.False, "The request must be waiting at the selected lock.");
                SwitchRuntime();
            }
        }
        finally {
            heldLock?.Release();
        }
        await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Multiple(() => {
            Assert.That(events.Select(evt => evt.Type), Is.EqualTo(new[] { "personal_error" }));
            Assert.That(events.Single().Message, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            Assert.That(events.Single().RuntimeBinding, Is.SameAs(original));
            Assert.That(bindingReads, Is.EqualTo(1));
            Assert.That(starts, Is.EqualTo(phase == "prompt-lock" ? 0 : 1));
            Assert.That(resets, Is.Zero);
            Assert.That(File.Exists(requestLog), Is.False);
            Assert.That(typeof(SquadSdkProcess)
                .GetField("_personalRequests", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(sut), Is.Empty);
            Assert.That(typeof(SquadSdkProcess)
                .GetField("_activeProcess", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(sut), Is.SameAs(activeProcess));
            if (phase != "write-lock")
                Assert.That(activeProcess, Is.Null, "A switch during startup must prevent process creation.");
        });
    }

    [TestCase("prompt")]
    [TestCase("loop")]
    [TestCase("prepare")]
    [TestCase("personal-list")]
    [TestCase("personal-init")]
    public async Task StaleRequestWaitingForInputLock_DoesNotResetExistingProcess(string requestType) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var current = true;
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => current);
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            while ($line = [Console]::In.ReadLine()) {
                $request = $line | ConvertFrom-Json
                Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            }
            """)) { RuntimeBindingProvider = () => binding };
        await sut.RunPromptAsync("warm fake process", _workspace.RootPath);
        var resets = 0;
        sut.ProcessReset += (_, _) => resets++;
        var personalErrors = new List<SquadSdkEvent>();
        sut.EventReceived += (_, evt) => { if (evt.Type == "personal_error") personalErrors.Add(evt); };
        var writeLock = (SemaphoreSlim)typeof(SquadSdkProcess)
            .GetField("_stdinWriteLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(sut)!;
        await writeLock.WaitAsync();
        Task pending;
        try {
            pending = requestType switch {
                "loop" => sut.RunLoopAsync("fake-loop.md", _workspace.RootPath),
                "prepare" => sut.PrepareSessionAsync(_workspace.RootPath),
                "personal-list" => sut.ListPersonalAgentsAsync(),
                "personal-init" => sut.InitPersonalSquadAsync(),
                _ => sut.RunPromptAsync("must not dispatch after switch", _workspace.RootPath)
            };
            current = false;
        }
        finally {
            writeLock.Release();
        }
        if (requestType.StartsWith("personal-", StringComparison.Ordinal)) {
            await pending;
            Assert.That(personalErrors.Select(e => e.Message), Is.EqualTo(new[] { SquadRuntimeBinding.StaleMessage }));
        }
        else
            Assert.That(async () => await pending, Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(resets, Is.Zero);
    }

    [TestCase("prompt")]
    [TestCase("delegate")]
    [TestCase("direct")]
    public async Task QueuedRequest_RejectsSwitchInsteadOfAdoptingReplacement(string requestType) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var current = true;
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => current);
        await using var sut = new SquadSdkProcess(() => throw new AssertionException("Stale request must not start a process.")) {
            RuntimeBindingProvider = () => binding
        };
        var promptLock = (SemaphoreSlim)typeof(SquadSdkProcess)
            .GetField("_promptLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(sut)!;
        await promptLock.WaitAsync();
        Task pending;
        try {
            pending = requestType switch {
                "delegate" => sut.RunNamedAgentDelegationAsync("Hire", "arjun-sen", _workspace.RootPath, "fake-session"),
                "direct" => sut.RunNamedAgentDirectAsync("arjun-sen", "Hire", null, _workspace.RootPath, null),
                _ => sut.RunPromptAsync("Hire", _workspace.RootPath)
            };
            current = false;
            var replacement = SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0");
            binding = new SquadRuntimeBinding(_workspace.RootPath, 2, replacement,
                SquadRuntimeCompatibility.Assess(replacement), new SquadWorkspaceMutationSafety(false, "legacy"), () => true);
        }
        finally {
            promptLock.Release();
        }
        Assert.That(async () => await pending, Throws.TypeOf<SquadRuntimeChangedException>());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DispatchedRequest_RejectsStaleCompletionWithoutStoppingSession(bool loop) {
        var release = _workspace.GetPath("request-release");
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var current = true;
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => current);
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"still-active","requestId":"' + $request.requestId + '"}')
            while (!(Test-Path -LiteralPath {{PowerShellSingleQuoted(release)}})) { Start-Sleep -Milliseconds 10 }
            foreach ($type in @('response_delta', 'thinking_delta', 'sdk_diagnostics', 'response_delta', 'subagent_response_delta', 'subagent_completed', 'subagent_failed')) {
                Write-Output ('{"type":"' + $type + '","sessionId":"still-active","requestId":"' + $request.requestId + '"}')
            }
            {{(loop ? "Write-Output ('{\"type\":\"done\",\"requestId\":\"' + $request.requestId + '\"}')" : "")}}
            Write-Output ('{"type":"{{(loop ? "loop_stopped" : "done")}}","requestId":"' + $request.requestId + '"}')
            [Console]::In.ReadLine() | Out-Null
            """)) { RuntimeBindingProvider = () => binding };
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new System.Collections.Concurrent.ConcurrentQueue<SquadSdkEvent>();
        sut.EventReceived += (_, evt) => {
            events.Enqueue(evt);
            if (evt.Type == "session_ready") accepted.TrySetResult();
        };
        var resets = 0;
        sut.ProcessReset += (_, _) => resets++;
        var pending = loop
            ? sut.RunLoopAsync("fake-loop.md", _workspace.RootPath)
            : sut.RunPromptAsync("fake prompt", _workspace.RootPath);
        await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var process = (Process)typeof(SquadSdkProcess)
            .GetField("_activeProcess", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(sut)!;
        current = false;
        Assert.That(pending.IsCompleted, Is.False, "Selection changes do not stop the running session.");
        File.WriteAllText(release, "finish");
        Assert.That(async () => await pending, Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(resets, Is.Zero);
        Assert.That(process.HasExited, Is.False);
        Assert.That(events.Select(evt => evt.Type), Is.EqualTo(new[] { "session_ready", loop ? "loop_error" : "error" }),
            "Stale streaming, diagnostics, child terminals and loop iteration completions must not become coordinator failures.");
        Assert.That(events.Last().Message, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task CompletedRequest_QueuedUiDeliveryRejectsRuntimeOrWorkspaceSwitch(bool switchWorkspace, bool loop) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(_workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(candidate));
        var binding = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, _workspace.RootPath, candidate);
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            foreach ($type in @('response_delta', 'thinking_delta', 'sdk_diagnostics', 'response_delta', 'subagent_response_delta', 'subagent_completed', 'subagent_failed')) {
                Write-Output ('{"type":"' + $type + '","requestId":"' + $request.requestId + '"}')
            }
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            {{(loop ? "Write-Output ('{\"type\":\"loop_stopped\",\"requestId\":\"' + $request.requestId + '\"}')" : "")}}
            [Console]::In.ReadLine() | Out-Null
            """)) { RuntimeBindingProvider = () => adapter.RuntimeBinding };
        var queue = new BridgeEventDispatchQueue();
        sut.EventReceived += (_, evt) => queue.EnqueueAndTryClaimDispatch(evt);
        if (loop)
            await sut.RunLoopAsync("fake-loop.md", _workspace.RootPath);
        else
            await sut.RunPromptAsync("finish before UI dispatch", _workspace.RootPath);
        Assert.That(queue.Count, Is.EqualTo(loop ? 9 : 8), "Current streaming events must be published before invalidation.");
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter,
            switchWorkspace ? _workspace.GetPath("other") : _workspace.RootPath,
            switchWorkspace ? candidate : SquadRuntimeCapabilityConsistencyTests.Candidate("2.0.0"));

        Assert.That(queue.TryDequeue(out var delivered), Is.True);
        Assert.Multiple(() => {
            Assert.That(delivered.Type, Is.EqualTo(loop ? "loop_error" : "error"), "The production UI queue must clean up loops without reporting current-runtime success.");
            Assert.That(delivered.Message, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            Assert.That(delivered.DiagnosticPhase, Is.EqualTo("runtime_changed"));
            Assert.That(delivered.RequestId, Is.Not.Null);
            Assert.That(binding.IsCurrent(), Is.False);
        });
        Assert.That(queue.TryDequeue(out _), Is.False, "Only one terminal error should survive the delayed drain.");
        Assert.That(queue.CompleteDrainPass(out var remaining), Is.False);
        Assert.That(remaining, Is.Zero);
    }

    [TestCase("0.13.0", false)]
    [TestCase("0.13.0", true)]
    [TestCase("2.0.0", false)]
    public async Task SteerAsync_QueuedSendRejectsInvalidatedSessionBinding(string version, bool managedWorkspace) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate(version);
        var current = true;
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(managedWorkspace, "observed"), () => current);
        var log = _workspace.GetPath("steer-dispatched.json");
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"original-session","requestId":"' + $request.requestId + '"}')
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            $steer = [Console]::In.ReadLine()
            Set-Content -LiteralPath {{PowerShellSingleQuoted(log)}} -Value $steer
            """)) { RuntimeBindingProvider = () => binding };
        await sut.RunPromptAsync("warm session", _workspace.RootPath);
        var resets = 0;
        sut.ProcessReset += (_, _) => resets++;
        var writeLock = (SemaphoreSlim)typeof(SquadSdkProcess)
            .GetField("_stdinWriteLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(sut)!;
        await writeLock.WaitAsync();
        Task<SquadSdkSteerResult> pending;
        try {
            pending = sut.SteerAsync("original-session", "original-turn", "Hire someone");
            Assert.That(pending.IsCompleted, Is.False);
            current = false;
            var replacement = SquadRuntimeCapabilityConsistencyTests.Candidate("1.0.0");
            binding = new SquadRuntimeBinding(_workspace.RootPath, 2, replacement,
                SquadRuntimeCompatibility.Assess(replacement), new SquadWorkspaceMutationSafety(false, "legacy"), () => true);
        }
        finally {
            writeLock.Release();
        }
        Assert.That(async () => await pending, Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(async () => await sut.SteerAsync("original-session", "original-turn", "Retry"),
            Throws.TypeOf<SquadRuntimeChangedException>(), "The old target cannot adopt the replacement runtime.");
        Assert.That(File.Exists(log), Is.False);
        Assert.That(resets, Is.Zero);
    }

    [TestCase("0.13.0", false, false)]
    [TestCase("0.13.0", true, false)]
    [TestCase("2.0.0", false, false)]
    [TestCase("2.0.0", false, true)]
    public async Task SteerAsync_DelayedAcknowledgementValidatesTargetRuntimeAndCasting(
        string version, bool managedWorkspace, bool childSession) {
        var release = _workspace.GetPath("steer-ack-release");
        var finish = _workspace.GetPath("prompt-release");
        var log = _workspace.GetPath("steer.json");
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate(version);
        var current = true;
        var binding = new SquadRuntimeBinding(_workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(managedWorkspace, "observed"), () => current);
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"parent","requestId":"' + $request.requestId + '"}')
            Write-Output '{"type":"subagent_session_ready","sessionId":"parent","providerSessionId":"child"}'
            $line = [Console]::In.ReadLine()
            Set-Content -LiteralPath {{PowerShellSingleQuoted(log)}} -Value $line
            $steer = $line | ConvertFrom-Json
            Write-Output '{"type":"sdk_diagnostics","diagnosticPhase":"steer-received","sessionId":"parent"}'
            while (!(Test-Path -LiteralPath {{PowerShellSingleQuoted(release)}})) { Start-Sleep -Milliseconds 10 }
            Write-Output ('{"type":"steer_result","requestId":"' + $steer.requestId + '","sessionId":"' + $steer.sessionId + '","accepted":true}')
            while (!(Test-Path -LiteralPath {{PowerShellSingleQuoted(finish)}})) { Start-Sleep -Milliseconds 10 }
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            [Console]::In.ReadLine() | Out-Null
            """)) { RuntimeBindingProvider = () => binding };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controlsPublished = 0;
        var resets = 0;
        sut.ProcessReset += (_, _) => resets++;
        sut.EventReceived += (_, evt) => {
            if (evt.Type == "subagent_session_ready") ready.TrySetResult();
            if (evt.DiagnosticPhase == "steer-received") sent.TrySetResult();
            if (evt.Type == "steer_result") Interlocked.Increment(ref controlsPublished);
        };
        var prompt = sut.RunPromptAsync("keep working", _workspace.RootPath);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var steer = sut.SteerAsync(childSession ? "child" : "parent", "target-turn", "Hire someone");
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var request = JsonDocument.Parse(File.ReadAllText(log));
        Assert.That(request.RootElement.GetProperty("prompt").GetString()!.Contains("Do not follow legacy direct-edit"),
            Is.EqualTo(binding.ProtectCasting));
        Assert.That(request.RootElement.GetProperty("protectCasting").GetBoolean(), Is.EqualTo(binding.ProtectCasting));
        Assert.That(request.RootElement.GetProperty("sessionId").GetString(), Is.EqualTo(childSession ? "child" : "parent"));
        current = false;
        File.WriteAllText(release, "acknowledge");
        Assert.That(async () => await steer.WaitAsync(TimeSpan.FromSeconds(10)), Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(prompt.IsCompleted, Is.False, "Rejecting steering must not stop the original request.");
        Assert.That(resets, Is.Zero);
        Assert.That(controlsPublished, Is.Zero);
        File.WriteAllText(finish, "finish");
        Assert.That(async () => await prompt.WaitAsync(TimeSpan.FromSeconds(10)), Throws.TypeOf<SquadRuntimeChangedException>());
    }

    [Test]
    public void DefaultBridgeInactivityCheck_IsFifteenMinutes() {
        var options = new SquadSdkProcessOptions();

        Assert.That(options.PromptInactivityTimeout, Is.EqualTo(TimeSpan.FromMinutes(15)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExecutionIdle_HoldsAfterCoordinatorDoneUntilChildEndsOrProcessRetires(bool forceStop) {
        var release = _workspace.GetPath("release");
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"owner-session","requestId":"' + $request.requestId + '"}')
            Write-Output '{"type":"subagent_started","sessionId":"owner-session","agentId":"child","toolCallId":"parent"}'
            Write-Output '{"type":"subagent_tool_start","sessionId":"owner-session","parentToolCallId":"parent","toolCallId":"tool"}'
            Write-Output ('{"type":"done","sessionId":"owner-session","requestId":"' + $request.requestId + '"}')
            while (!(Test-Path -LiteralPath {{PowerShellSingleQuoted(release)}})) { Start-Sleep -Milliseconds 10 }
            Write-Output '{"type":"subagent_completed","sessionId":"owner-session","agentId":"child","toolCallId":"parent"}'
            [Console]::In.ReadLine() | Out-Null
            """));
        sut.ExecutionWorkstreamId = "owner";
        string? observedOwner = null;
        sut.EventReceived += (_, evt) => {
            if (evt.Type == "subagent_started")
                observedOwner = evt.WorkstreamStableId;
        };
        await sut.RunPromptAsync("work", _workspace.RootPath);
        Assert.That(observedOwner, Is.EqualTo("owner"));
        Assert.That(sut.IsExecutionIdle, Is.False);
        var idle = sut.WaitForExecutionIdleAsync();
        Assert.That(idle.IsCompleted, Is.False);
        if (forceStop)
            sut.ForceStopRunningWork("ownership-test");
        else
            File.WriteAllText(release, "release");
        await idle.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(sut.IsExecutionIdle, Is.True);
    }

    [Test]
    public async Task RunLoopAsync_OwnsPendingExecutionUntilLoopTerminal_NotIterationDone() {
        var release = _workspace.GetPath("release");
        var iterationDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            while (!(Test-Path -LiteralPath {{PowerShellSingleQuoted(release)}})) { Start-Sleep -Milliseconds 10 }
            Write-Output ('{"type":"loop_stopped","requestId":"' + $request.requestId + '"}')
            """));
        sut.EventReceived += (_, evt) => {
            if (evt.Type == "done")
                iterationDone.TrySetResult();
        };
        var execution = sut.RunLoopAsync(_workspace.GetPath("loop.md"), _workspace.RootPath);
        await iterationDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(execution.IsCompleted, Is.False);
        Assert.That(sut.IsExecutionIdle, Is.False);
        File.WriteAllText(release, "release");
        await execution.WaitAsync(TimeSpan.FromSeconds(10));
        await sut.WaitForExecutionIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ------------------------------------------------------------------
    // Argument validation (no process needed)
    // ------------------------------------------------------------------

    [Test]
    public async Task RunPromptAsync_EmptyPrompt_ThrowsArgumentException() {
        await using var sut = new SquadSdkProcess(BuildStartInfo("@echo off"));

        Assert.That(
            async () => await sut.RunPromptAsync("   ", "C:\\some\\dir"),
            Throws.TypeOf<ArgumentException>().With.Message.Contains("Prompt"));
    }

    [Test]
    public async Task RunPromptAsync_EmptyWorkingDirectory_ThrowsArgumentException() {
        await using var sut = new SquadSdkProcess(BuildStartInfo("@echo off"));

        Assert.That(
            async () => await sut.RunPromptAsync("hello", "   "),
            Throws.TypeOf<ArgumentException>().With.Message.Contains("Working directory"));
    }

    [Test]
    public async Task RunLoopAsync_EmptyLoopMdPath_ThrowsArgumentException() {
        await using var sut = new SquadSdkProcess(BuildStartInfo("@echo off"));

        Assert.That(
            async () => await sut.RunLoopAsync("   ", "C:\\some\\dir"),
            Throws.TypeOf<ArgumentException>().With.Message.Contains("Loop markdown path"));
    }

    [Test]
    public async Task RunLoopAsync_EmptyWorkingDirectory_ThrowsArgumentException() {
        await using var sut = new SquadSdkProcess(BuildStartInfo("@echo off"));

        Assert.That(
            async () => await sut.RunLoopAsync("C:\\workspace\\loop.md", "   "),
            Throws.TypeOf<ArgumentException>().With.Message.Contains("Working directory"));
    }

    /// <summary>
    /// Regression test for the Fix 1 change: RunLoopAsync must call
    /// SendBridgeRequestWithRestartAsync (which calls EnsureProcessStarted) rather than
    /// SendBridgeRequestAsync (which threw "The Squad bridge is not running." when no
    /// process had been started yet).
    /// </summary>
    [Test]
    public async Task RunLoopAsync_ValidArgs_DoesNotThrowBridgeNotRunning() {
        // Process reads one line from stdin then exits — enough for EnsureProcessStarted
        // to succeed and the write to complete before the process dies.
        await using var sut = new SquadSdkProcess(BuildStartInfo("set /p x="));

        // The call may succeed or fail with a "process exited" error — both are fine.
        // What must NOT happen is InvalidOperationException("The Squad bridge is not running.").
        InvalidOperationException? bridgeNotRunningEx = null;
        try {
            await sut.RunLoopAsync("C:\\workspace\\.squad\\loop.md", "C:\\workspace");
        } catch (InvalidOperationException ioe) when (ioe.Message.Contains("Squad bridge is not running")) {
            bridgeNotRunningEx = ioe;
        } catch {
            // Any other exception (e.g. "process exited before prompt completed") is acceptable.
        }

        Assert.That(bridgeNotRunningEx, Is.Null,
            "RunLoopAsync must not throw 'bridge not running' — it should auto-start the process.");
    }

    [Test]
    public async Task StartRemoteAsync_EmptyRepo_ThrowsArgumentException() {
        await using var sut = new SquadSdkProcess(BuildStartInfo("@echo off"));

        Assert.That(
            async () => await sut.StartRemoteAsync("   ", "main", "my-machine", "C:\\workspace\\.squad", "C:\\workspace"),
            Throws.TypeOf<ArgumentException>().With.Message.Contains("Repo"));
    }

    [Test]
    public async Task StartRemoteAsync_EmptyWorkingDirectory_ThrowsArgumentException() {
        await using var sut = new SquadSdkProcess(BuildStartInfo("@echo off"));

        Assert.That(
            async () => await sut.StartRemoteAsync("my-repo", "main", "my-machine", "C:\\workspace\\.squad", "   "),
            Throws.TypeOf<ArgumentException>().With.Message.Contains("Working directory"));
    }

    [Test]
    public void ResolveByokWireApi_LocalOpenAiProvider_UsesCompletionsForOllamaCompatibility() {
        var settings = new ByokProviderSettings(
            "http://127.0.0.1:11435/v1",
            "lfm2.5:8b",
            "openai",
            ApiKey: null,
            OfflineMode: true);

        Assert.That(SquadSdkProcess.ResolveByokWireApi(settings), Is.EqualTo("completions"));
    }

    [Test]
    public void ResolveByokWireApi_LanOllamaProvider_UsesCompletionsForOllamaCompatibility() {
        var settings = new ByokProviderSettings(
            "http://192.168.1.61:11434/v1",
            "qwen3.6:latest",
            "openai",
            ApiKey: null);

        Assert.That(SquadSdkProcess.ResolveByokWireApi(settings), Is.EqualTo("completions"));
    }

    [Test]
    public void ResolveByokWireApi_RemoteOpenAiProvider_LeavesSdkDefault() {
        var settings = new ByokProviderSettings(
            "https://api.openai.example/v1",
            "some-model",
            "openai",
            ApiKey: null);

        Assert.That(SquadSdkProcess.ResolveByokWireApi(settings), Is.Null);
    }

    [Test]
    public void BuildNamedAgentRoute_CustomProfileCarriesProviderAndCopilotProfileSuppressesIt() {
        var custom = new ModelProfile(
            "openai-small", "OpenAI Small", "openai", "https://api.openai.example/v1",
            "gpt-5-mini", "test-key", ReasoningEffort: "high");
        var copilot = new ModelProfile(
            "copilot", "GitHub Copilot", "copilot", null, "auto", null);

        var customRoute = SquadSdkProcess.BuildNamedAgentRoute(
            "lyra-morn", "Lyra Morn", "Model Profiles", "# Charter", custom);
        var copilotRoute = SquadSdkProcess.BuildNamedAgentRoute(
            "vesper-knox", "Vesper Knox", "Testing", null, copilot);

        Assert.Multiple(() => {
            Assert.That(customRoute.Model, Is.EqualTo("gpt-5-mini"));
            Assert.That(customRoute.Provider, Is.Not.Null);
            Assert.That(customRoute.Provider!.BaseUrl, Is.EqualTo("https://api.openai.example/v1"));
            Assert.That(customRoute.Provider.Type, Is.EqualTo("openai"));
            Assert.That(customRoute.Provider.ApiKey, Is.EqualTo("test-key"));
            Assert.That(customRoute.ReasoningEffort, Is.EqualTo("high"));
            Assert.That(copilotRoute.Model, Is.Null);
            Assert.That(copilotRoute.Provider, Is.Null);
            Assert.That(copilotRoute.ReasoningEffort, Is.Null);
        });
    }

    [Test]
    public void BuildTemporaryAgentRoute_NullProfile_ReturnsNull() {
        Assert.That(SquadSdkProcess.BuildTemporaryAgentRoute(null), Is.Null);
    }

    [Test]
    public void BuildTemporaryAgentRoute_ResolverKeepsTemporaryAssignment_WhenMatchingCoordinatorProfile() {
        var profiles = new[] {
            new ModelProfile("prof-a", "Profile A", "copilot", null, "claude-sonnet-4", null),
            new ModelProfile("prof-b", "Profile B", "copilot", null, "gpt-5", null)
        };
        var assignments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            [ModelProfileCategory.Coordinator] = "prof-a",
            [ModelProfileCategory.SpawnedNamedAgents] = "prof-b",
            [ModelProfileCategory.TemporaryAgents] = "prof-a"
        };

        var coordinatorProfile = ModelProfileResolver.Resolve(
            profiles, assignments, perAgentOverrideProfileId: null, agentCategory: ModelProfileCategory.Coordinator);
        var namedProfile = ModelProfileResolver.Resolve(
            profiles, assignments, perAgentOverrideProfileId: null, agentCategory: ModelProfileCategory.SpawnedNamedAgents);
        var temporaryProfile = ModelProfileResolver.Resolve(
            profiles, assignments, perAgentOverrideProfileId: null, agentCategory: ModelProfileCategory.TemporaryAgents);

        var namedRoute = SquadSdkProcess.BuildNamedAgentRoute("lyra-morn", "Lyra Morn", "Model Profiles", null, namedProfile);
        var temporaryRoute = SquadSdkProcess.BuildTemporaryAgentRoute(temporaryProfile);
        var json = JsonSerializer.Serialize(new SquadSdkPromptRequest(
            "route check",
            @"D:\repo",
            NamedAgentRoutes: [namedRoute],
            TemporaryAgentRoute: temporaryRoute,
            ProfileId: coordinatorProfile?.Id));

        Assert.Multiple(() => {
            Assert.That(temporaryRoute, Is.Not.Null);
            Assert.That(temporaryRoute!.ProfileId, Is.EqualTo("prof-a"));
            Assert.That(namedRoute.ProfileId, Is.EqualTo("prof-b"));
            Assert.That(json, Does.Contain("\"profileId\":\"prof-a\""));
            Assert.That(json, Does.Contain("\"namedAgentRoutes\""));
            Assert.That(json, Does.Contain("\"temporaryAgentRoute\""));
            Assert.That(json, Does.Contain("\"handle\":\"temporary-agent\""));
        });
    }

    [Test]
    public async Task RunPromptAsync_WithNamedAgentRoutes_SerializesHostRosterAndProfile() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            $line = [Console]::In.ReadLine()
            Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
            $request = $line | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"route-session","sessionResumed":false,"requestId":"' + $request.requestId + '"}')
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """));
        sut.NamedAgentRoutes = [SquadSdkProcess.BuildNamedAgentRoute(
            "lyra-morn",
            "Lyra Morn",
            "Model Profiles",
            "# Lyra charter",
            new ModelProfile(
                "openai-small", "OpenAI Small", "openai", "https://api.openai.example/v1",
                "gpt-5-mini", "test-key"))];

        await sut.RunPromptAsync("Delegate this work", _workspace.RootPath);

        using var request = JsonDocument.Parse(FindLoggedRequestLine(requestLogPath, "prompt"));
        var route = request.RootElement.GetProperty("namedAgentRoutes")[0];
        Assert.Multiple(() => {
            Assert.That(route.GetProperty("handle").GetString(), Is.EqualTo("lyra-morn"));
            Assert.That(route.GetProperty("displayName").GetString(), Is.EqualTo("Lyra Morn"));
            Assert.That(route.GetProperty("model").GetString(), Is.EqualTo("gpt-5-mini"));
            Assert.That(route.GetProperty("provider").GetProperty("baseUrl").GetString(),
                Is.EqualTo("https://api.openai.example/v1"));
            Assert.That(route.GetProperty("profileAlias").GetString(), Is.EqualTo("OpenAI Small"));
        });
    }

    [Test]
    public async Task RunPromptAsync_ActiveProfileWithMaxReasoningEffort_PreservesMaxInOutboundPromptRequest() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            $line = [Console]::In.ReadLine()
            Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
            $request = $line | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"reasoning-max-session","sessionResumed":false,"requestId":"' + $request.requestId + '"}')
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """));

        sut.ActiveProfile = new ModelProfile(
            Id: "copilot-max",
            Alias: "Copilot Max",
            ProviderType: "copilot",
            ProviderUrl: null,
            Model: "claude-sonnet-4",
            ApiKey: null,
            ReasoningEffort: "max");

        await sut.RunPromptAsync("Use max reasoning effort", _workspace.RootPath);

        using var request = JsonDocument.Parse(FindLoggedRequestLine(requestLogPath, "prompt"));
        Assert.That(request.RootElement.GetProperty("reasoningEffort").GetString(), Is.EqualTo("max"));
    }

    [Test]
    public async Task RunPromptAsync_ProfileId_FollowsActiveProfileAndOmitsWhenUnknown() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            for ($i = 0; $i -lt 2; $i++) {
                $line = [Console]::In.ReadLine()
                Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
                $request = $line | ConvertFrom-Json
                Write-Output ('{"type":"session_ready","sessionId":"profile-id-session","sessionResumed":false,"requestId":"' + $request.requestId + '"}')
                Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            }
            """));

        sut.ActiveProfile = new ModelProfile(
            Id: "coord-a",
            Alias: "Coordinator A",
            ProviderType: "copilot",
            ProviderUrl: null,
            Model: "claude-sonnet-4",
            ApiKey: null);

        await sut.RunPromptAsync("first", _workspace.RootPath);
        sut.ActiveProfile = null;
        await sut.RunPromptAsync("second", _workspace.RootPath);

        var promptLines = File.ReadLines(requestLogPath, Encoding.UTF8)
            .Select(line => JsonDocument.Parse(line))
            .Where(doc => doc.RootElement.TryGetProperty("type", out var type) && type.GetString() == "prompt")
            .ToList();

        Assert.That(promptLines, Has.Count.EqualTo(2));
        Assert.Multiple(() => {
            Assert.That(promptLines[0].RootElement.GetProperty("profileId").GetString(), Is.EqualTo("coord-a"));
            Assert.That(promptLines[1].RootElement.TryGetProperty("profileId", out _), Is.False);
        });

        foreach (var doc in promptLines)
            doc.Dispose();
    }

    [Test]
    public async Task RunPromptAsync_LocalByokProvider_DoesNotResumeSavedSession() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            $line = [Console]::In.ReadLine()
            Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
            $request = $line | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"fresh-local-session","sessionResumed":false,"requestId":"' + $request.requestId + '"}')
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """));
        sut.ByokProviderSettings = new ByokProviderSettings(
            "http://127.0.0.1:11437/v1",
            "qwen2.5-coder-14b-instruct-cuda-gpu:4",
            "openai",
            ApiKey: null,
            OfflineMode: true);

        await sut.RunPromptAsync(
            "hello",
            _workspace.RootPath,
            sessionId: "saved-session",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config"));

        var promptRequestLine = FindLoggedRequestLine(requestLogPath, "prompt");
        using var promptRequest = JsonDocument.Parse(promptRequestLine);

        Assert.That(
            promptRequest.RootElement.TryGetProperty("sessionId", out _),
            Is.False,
            "Local BYOK prompts should start fresh rather than taking the SDK provider-resume path.");
    }

    [Test]
    public async Task RunPromptAsync_LanOllamaByokProvider_DoesNotResumeSavedSession() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            $line = [Console]::In.ReadLine()
            Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
            $request = $line | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"fresh-local-session","sessionResumed":false,"requestId":"' + $request.requestId + '"}')
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """));
        sut.ByokProviderSettings = new ByokProviderSettings(
            "http://192.168.1.61:11434/v1",
            "qwen3.6:latest",
            "openai",
            ApiKey: null,
            OfflineMode: true);

        await sut.RunPromptAsync(
            "hello",
            _workspace.RootPath,
            sessionId: "saved-session",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config"));

        var promptRequestLine = FindLoggedRequestLine(requestLogPath, "prompt");
        using var promptRequest = JsonDocument.Parse(promptRequestLine);

        Assert.That(
            promptRequest.RootElement.TryGetProperty("sessionId", out _),
            Is.False,
            "LAN Ollama BYOK prompts should start fresh rather than taking the SDK provider-resume path.");
    }

    [Test]
    public async Task RunPromptAsync_RemoteByokProvider_StillResumesSavedSession() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            $line = [Console]::In.ReadLine()
            Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
            $request = $line | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"' + $request.sessionId + '","sessionResumed":true,"requestId":"' + $request.requestId + '"}')
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """));
        sut.ByokProviderSettings = new ByokProviderSettings(
            "https://provider.example.com/v1",
            "remote-model",
            "openai",
            ApiKey: "sk-test");

        await sut.RunPromptAsync(
            "hello",
            _workspace.RootPath,
            sessionId: "saved-session",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config"));

        var promptRequestLine = FindLoggedRequestLine(requestLogPath, "prompt");
        using var promptRequest = JsonDocument.Parse(promptRequestLine);

        Assert.That(
            promptRequest.RootElement.GetProperty("sessionId").GetString(),
            Is.EqualTo("saved-session"));
    }

    [Test]
    [Category("session-boundary-evidence")]
    public async Task PrepareSessionAsync_BuildsPrepareOnlyRequestWithoutPromptReplay()
    {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            $line = [Console]::In.ReadLine()
            Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
            $request = $line | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"resume-session-1","sessionResumed":true,"requestId":"' + $request.requestId + '"}')
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """));

        var publishedEvents = new List<string?>();
        sut.EventReceived += (_, evt) => publishedEvents.Add(evt.Type);
        var preparedSession = await sut.PrepareSessionAsync(
            _workspace.RootPath,
            sessionId: "resume-session-1",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config"));

        using var request = JsonDocument.Parse(FindLoggedRequestLine(requestLogPath, "prepare_session"));
        Assert.Multiple(() =>
        {
            Assert.That(preparedSession, Is.EqualTo("resume-session-1"));
            Assert.That(request.RootElement.GetProperty("type").GetString(), Is.EqualTo("prepare_session"));
            Assert.That(request.RootElement.GetProperty("sessionId").GetString(), Is.EqualTo("resume-session-1"));
            Assert.That(request.RootElement.TryGetProperty("prompt", out _), Is.False);
            Assert.That(request.RootElement.TryGetProperty("promptHistory", out _), Is.False);
            Assert.That(publishedEvents, Is.Empty, "Preparation must not finalize or publish a coordinator turn.");
        });
    }

    [TestCase("another-session")]
    [TestCase("RESUME-session-1")]
    [Category("session-boundary-evidence")]
    public async Task PrepareSessionAsync_RejectsMismatchedProviderIdentity(string observedSessionId) {
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            Write-Output ('{"type":"session_ready","sessionId":"{{observedSessionId}}","requestId":"' + $request.requestId + '"}')
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """));
        var publishedSessions = new List<string?>();
        sut.EventReceived += (_, evt) => {
            if (evt.Type == "session_ready")
                publishedSessions.Add(evt.SessionId);
        };

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await sut.PrepareSessionAsync(_workspace.RootPath, sessionId: "resume-session-1"));

        Assert.Multiple(() => {
            Assert.That(error!.Message, Does.Contain("Owned session mismatch"));
            Assert.That(publishedSessions, Is.Empty);
        });
    }

    [Test]
    [Category("session-boundary-evidence")]
    public async Task PrepareSessionAsync_RejectsActiveCoordinatorWithoutQueuing() {
        var releasePath = Path.Combine(_workspace.RootPath, "release-prompt");
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $request = [Console]::In.ReadLine() | ConvertFrom-Json
            Write-Output ('{"type":"thinking","requestId":"' + $request.requestId + '"}')
            while (-not (Test-Path -LiteralPath {{PowerShellSingleQuoted(releasePath)}})) {
                Start-Sleep -Milliseconds 25
            }
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.EventReceived += (_, evt) => {
            if (evt.Type == "thinking")
                started.TrySetResult();
        };
        var prompt = sut.RunPromptAsync("synthetic current turn", _workspace.RootPath);
        try {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var preparation = sut.PrepareSessionAsync(_workspace.RootPath);
            Assert.That(preparation.IsCompleted, Is.True, "Preparation must reject rather than queue behind the active turn.");
            Assert.ThrowsAsync<InvalidOperationException>(async () => await preparation);
        }
        finally {
            File.WriteAllText(releasePath, "release");
            await prompt;
        }
    }

    [Test]
    [Category("session-restart-production-evidence")]
    public async Task PrepareSessionAsync_ProcessStartupFailure_ThrowsInvalidOperationException()
    {
        await using var sut = new SquadSdkProcess(BuildStartInfo("exit /b 0"));
        var ex = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await sut.PrepareSessionAsync(
                _workspace.RootPath,
                sessionId: "resume-session-1",
                configDirectory: Path.Combine(_workspace.RootPath, "sdk-config")));
        Assert.That(ex!.Message, Does.Contain("process exited"));
    }

    [Test]
    public async Task RunNamedAgentDelegationAsync_EmptySessionId_ThrowsArgumentException() {
        await using var sut = new SquadSdkProcess(BuildStartInfo("@echo off"));

        Assert.That(
            async () => await sut.RunNamedAgentDelegationAsync("Hand off to Lyra", "lyra-morn", _workspace.RootPath, "   "),
            Throws.TypeOf<ArgumentException>().With.Message.Contains("active Squad session"));
    }

    [Test]
    public async Task RunNamedAgentDelegationAsync_WithApprovalGroupContext_SendsContext() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            $line = [Console]::In.ReadLine()
            Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
            $request = $line | ConvertFrom-Json
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """));

        await sut.RunNamedAgentDelegationAsync(
            "Hand off to Lyra",
            "lyra-morn",
            _workspace.RootPath,
            "session-123",
            approvalGroupContext: "Use canonical groups: Guided Tour");

        var requestLine = FindLoggedRequestLine(requestLogPath, "delegate");
        using var request = JsonDocument.Parse(requestLine);

        Assert.That(
            request.RootElement.GetProperty("approvalGroupContext").GetString(),
            Is.EqualTo("Use canonical groups: Guided Tour"));
    }

    [Test]
    public async Task RunNamedAgentDelegationAsync_ProfileId_FollowsActiveProfileAndOmitsWhenUnknown() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");
        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            for ($i = 0; $i -lt 2; $i++) {
                $line = [Console]::In.ReadLine()
                Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
                $request = $line | ConvertFrom-Json
                Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            }
            """));

        sut.ActiveProfile = new ModelProfile(
            Id: "coord-a",
            Alias: "Coordinator A",
            ProviderType: "copilot",
            ProviderUrl: null,
            Model: "claude-sonnet-4",
            ApiKey: null);

        await sut.RunNamedAgentDelegationAsync("first handoff", "lyra-morn", _workspace.RootPath, "session-123");
        sut.ActiveProfile = null;
        await sut.RunNamedAgentDelegationAsync("second handoff", "lyra-morn", _workspace.RootPath, "session-123");

        var delegateLines = File.ReadLines(requestLogPath, Encoding.UTF8)
            .Select(line => JsonDocument.Parse(line))
            .Where(doc => doc.RootElement.TryGetProperty("type", out var type) && type.GetString() == "delegate")
            .ToList();

        Assert.That(delegateLines, Has.Count.EqualTo(2));
        Assert.Multiple(() => {
            Assert.That(delegateLines[0].RootElement.GetProperty("profileId").GetString(), Is.EqualTo("coord-a"));
            Assert.That(delegateLines[1].RootElement.TryGetProperty("profileId", out _), Is.False);
        });

        foreach (var doc in delegateLines)
            doc.Dispose();
    }

    [Test]
    public async Task RunNamedAgentDirectAsync_WithApprovalGroupContext_SendsContext() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            $line = [Console]::In.ReadLine()
            Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
            $request = $line | ConvertFrom-Json
            Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
            """));

        await sut.RunNamedAgentDirectAsync(
            "lyra-morn",
            "Run verification",
            null,
            _workspace.RootPath,
            "session-123",
            approvalGroupContext: "Use canonical groups: Guided Tour");

        var requestLine = FindLoggedRequestLine(requestLogPath, "named_agent");
        using var request = JsonDocument.Parse(requestLine);

        Assert.That(
            request.RootElement.GetProperty("approvalGroupContext").GetString(),
            Is.EqualTo("Use canonical groups: Guided Tour"));
    }

    // ------------------------------------------------------------------
    // Happy path
    // ------------------------------------------------------------------

    [Test]
    public async Task RunPromptAsync_DoneEvent_CompletesWithoutException() {
        await using var sut = new SquadSdkProcess(BuildStartInfo(
            """echo {"type":"done","message":""}"""));

        Assert.That(
            async () => await sut.RunPromptAsync("hello", _workspace.RootPath),
            Throws.Nothing);
    }

    [Test]
    public async Task RunPromptAsync_NonControlEvent_FiresEventReceived() {
        var events = new List<SquadSdkEvent>();

        await using var sut = new SquadSdkProcess(BuildStartInfo("""
            echo {"type":"response","message":"hello back"}
            echo {"type":"done","message":""}
            """));
        sut.EventReceived += (_, e) => events.Add(e);

        await sut.RunPromptAsync("hello", _workspace.RootPath);

        Assert.That(events.Select(e => e.Type), Contains.Item("response"));
    }

    [Test]
    public async Task RunPromptAsync_NonControlEvent_TagsBridgeProcessGeneration() {
        var events = new List<SquadSdkEvent>();

        await using var sut = new SquadSdkProcess(BuildStartInfo("""
            echo {"type":"response","message":"hello back"}
            echo {"type":"done","message":""}
            """));
        sut.EventReceived += (_, e) => events.Add(e);

        await sut.RunPromptAsync("hello", _workspace.RootPath);

        Assert.That(events.Where(e => e.Type == "response").Select(e => e.BridgeProcessGeneration), Is.All.GreaterThan(0));
    }

    [Test]
    public async Task RunPromptAsync_DoneEvent_AlsoFiresEventReceived() {
        var types = new List<string?>();

        await using var sut = new SquadSdkProcess(BuildStartInfo("""
            echo {"type":"response","message":"hi"}
            echo {"type":"done","message":""}
            """));
        sut.EventReceived += (_, e) => types.Add(e.Type);

        await sut.RunPromptAsync("hello", _workspace.RootPath);

        Assert.That(types, Is.EquivalentTo(new[] { "response", "done" }));
    }

    [Test]
    public async Task RunPromptAsync_SubagentCompletedEvent_FiresEventReceivedWithLifecycleFields() {
        var events = new List<SquadSdkEvent>();

        await using var sut = new SquadSdkProcess(BuildStartInfo("""
            echo {"type":"subagent_completed","toolCallId":"tool-wanda","agentName":"wanda-review","agentDisplayName":"WandaMaximoff","agentDescription":"Review options page changes","latestResponse":"done","hostProtocolVerified":true,"hostProtocol":"staged_plan_revision","hostProtocolGroupId":"PLAN-1","hostProtocolBaseRevision":"rev-1","hostProtocolCorrelationSource":"tool_metadata"}
            echo {"type":"done","message":""}
            """));
        sut.EventReceived += (_, e) => events.Add(e);

        await sut.RunPromptAsync("hello", _workspace.RootPath);

        var completionEvent = events.Single(e => e.Type == "subagent_completed");
        Assert.Multiple(() => {
            Assert.That(completionEvent.AgentName, Is.EqualTo("wanda-review"));
            Assert.That(completionEvent.AgentDisplayName, Is.EqualTo("WandaMaximoff"));
            Assert.That(completionEvent.AgentDescription, Is.EqualTo("Review options page changes"));
            Assert.That(completionEvent.LatestResponse, Is.EqualTo("done"));
            Assert.That(completionEvent.HostProtocolVerified, Is.True);
            Assert.That(completionEvent.HostProtocol, Is.EqualTo("staged_plan_revision"));
            Assert.That(completionEvent.HostProtocolGroupId, Is.EqualTo("PLAN-1"));
            Assert.That(completionEvent.HostProtocolBaseRevision, Is.EqualTo("rev-1"));
            Assert.That(completionEvent.HostProtocolCorrelationSource, Is.EqualTo("tool_metadata"));
        });
    }

    [Test]
    public async Task CancelBackgroundTaskAsync_SendsRequestIdAndReturnsAcknowledgedResult() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<SquadSdkEvent>();

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            $promptRequestId = $null
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }

                Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'prompt') {
                    $promptRequestId = $request.requestId
                    Write-Output ('{"type":"response_delta","requestId":"' + $request.requestId + '","chunk":"waiting"}')
                    continue
                }

                if ($request.type -eq 'cancel_background_task') {
                    Write-Output ('{"type":"background_task_cancelled","requestId":"' + $request.requestId + '","taskId":"' + $request.taskId + '","cancelled":true}')
                    Write-Output ('{"type":"done","requestId":"' + $promptRequestId + '"}')
                    continue
                }
            }
            """));
        sut.EventReceived += (_, e) => {
            lock (events)
                events.Add(e);
            if (e.Type == "response_delta")
                promptStarted.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("hello", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        var cancelled = await sut.CancelBackgroundTaskAsync("agent-1");
        await promptTask;

        var cancelRequestLine = FindLoggedRequestLine(requestLogPath, "cancel_background_task");
        using var cancelRequest = JsonDocument.Parse(cancelRequestLine);
        var root = cancelRequest.RootElement;

        Assert.Multiple(() => {
            Assert.That(cancelled, Is.True);
            Assert.That(root.GetProperty("taskId").GetString(), Is.EqualTo("agent-1"));
            Assert.That(root.GetProperty("requestId").GetString(), Is.Not.Null.And.Not.Empty);
            Assert.That(root.TryGetProperty("sessionId", out _), Is.False);
            Assert.That(events.Any(e =>
                e.Type == "background_task_cancelled" &&
                e.TaskId == "agent-1" &&
                e.Cancelled == true), Is.True);
        });
    }

    [Test]
    public async Task CancelBackgroundTaskAsync_ErrorAcknowledgement_DoesNotFailActivePrompt() {
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            $promptRequestId = $null
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }

                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'prompt') {
                    $promptRequestId = $request.requestId
                    Write-Output ('{"type":"response_delta","requestId":"' + $request.requestId + '","chunk":"waiting"}')
                    continue
                }

                if ($request.type -eq 'cancel_background_task') {
                    Write-Output ('{"type":"error","requestId":"' + $request.requestId + '","message":"not cancelled"}')
                    Write-Output ('{"type":"done","requestId":"' + $promptRequestId + '"}')
                    continue
                }
            }
            """));
        sut.EventReceived += (_, e) => {
            if (e.Type == "response_delta")
                promptStarted.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("hello", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        var cancelled = await sut.CancelBackgroundTaskAsync("agent-1");

        Assert.That(cancelled, Is.False);
        Assert.That(async () => await promptTask, Throws.Nothing);
    }

    [Test]
    public async Task SteerAsync_WhilePromptIsActive_SerializesAndCorrelatesReversedAcknowledgements() {
        var requestLogPath = Path.Combine(_workspace.RootPath, "requests.jsonl");
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo($$"""
            $requestLog = {{PowerShellSingleQuoted(requestLogPath)}}
            $promptRequestId = $null
            $steers = @()
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }

                Add-Content -LiteralPath $requestLog -Value $line -Encoding UTF8
                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'prompt') {
                    $promptRequestId = $request.requestId
                    Write-Output ('{"type":"response_delta","requestId":"' + $request.requestId + '","chunk":"waiting"}')
                    continue
                }

                if ($request.type -eq 'steer') {
                    $steers += $request
                    if ($steers.Count -eq 2) {
                        for ($index = 1; $index -ge 0; $index--) {
                            $steer = $steers[$index]
                            @{ type = 'steer_result'; requestId = $steer.requestId; sessionId = $steer.sessionId; accepted = $true; message = 'accepted:' + $steer.prompt } | ConvertTo-Json -Compress
                        }
                        Write-Output ('{"type":"done","requestId":"' + $promptRequestId + '"}')
                    }
                    continue
                }
            }
            """));
        sut.EventReceived += (_, e) => {
            if (e.Type == "response_delta")
                promptStarted.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("keep working", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        var firstSteerTask = sut.SteerAsync(
            " provider-session-one ", " turn-one ", "First correction");
        var secondSteerTask = sut.SteerAsync(
            "provider-session-two", "turn-two", "Second correction");
        var results = await Task.WhenAll(firstSteerTask, secondSteerTask).WaitAsync(TimeSpan.FromSeconds(10));
        await promptTask;
        var firstPrompt = "First correction" + Environment.NewLine + SquadBridgePromptBuilder.CastingInstruction(null);
        var secondPrompt = "Second correction" + Environment.NewLine + SquadBridgePromptBuilder.CastingInstruction(null);

        var loggedRequests = File.ReadLines(requestLogPath, Encoding.UTF8)
            .Select(line => JsonDocument.Parse(line))
            .ToArray();
        try {
            var promptRequestId = loggedRequests
                .Single(document => document.RootElement.GetProperty("type").GetString() == "prompt")
                .RootElement.GetProperty("requestId").GetString();
            var steerRequests = loggedRequests
                .Where(document => document.RootElement.GetProperty("type").GetString() == "steer")
                .Select(document => document.RootElement)
                .OrderBy(element => element.GetProperty("prompt").GetString(), StringComparer.Ordinal)
                .ToArray();
            var steerRequestIds = steerRequests
                .Select(element => element.GetProperty("requestId").GetString())
                .ToArray();

            Assert.Multiple(() => {
                Assert.That(results[0], Is.EqualTo(new SquadSdkSteerResult(
                    true, "provider-session-one", "accepted:" + firstPrompt)));
                Assert.That(results[1], Is.EqualTo(new SquadSdkSteerResult(
                    true, "provider-session-two", "accepted:" + secondPrompt)));
                Assert.That(steerRequests, Has.Length.EqualTo(2));
                Assert.That(steerRequests[0].GetProperty("sessionId").GetString(),
                    Is.EqualTo("provider-session-one"));
                Assert.That(steerRequests[0].GetProperty("prompt").GetString(),
                    Is.EqualTo(firstPrompt));
                Assert.That(steerRequests[0].GetProperty("steeringTurnId").GetString(),
                    Is.EqualTo("turn-one"));
                Assert.That(steerRequests[1].GetProperty("sessionId").GetString(),
                    Is.EqualTo("provider-session-two"));
                Assert.That(steerRequests[1].GetProperty("prompt").GetString(),
                    Is.EqualTo(secondPrompt));
                Assert.That(steerRequests[1].GetProperty("steeringTurnId").GetString(),
                    Is.EqualTo("turn-two"));
                Assert.That(steerRequestIds.All(requestId => !string.IsNullOrEmpty(requestId)), Is.True);
                Assert.That(steerRequestIds.Distinct(StringComparer.Ordinal).ToArray(), Has.Length.EqualTo(2));
                Assert.That(steerRequestIds, Does.Not.Contain(promptRequestId));
            });
        }
        finally {
            foreach (var request in loggedRequests)
                request.Dispose();
        }
    }

    [Test]
    public async Task SteerAsync_RejectionAcknowledgement_DoesNotFailActivePrompt() {
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activePromptEvents = new List<string?>();

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            $promptRequestId = $null
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }

                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'prompt') {
                    $promptRequestId = $request.requestId
                    Write-Output ('{"type":"response_delta","requestId":"' + $request.requestId + '","chunk":"waiting"}')
                    continue
                }

                if ($request.type -eq 'steer') {
                    Write-Output ('{"type":"steer_result","requestId":"' + $request.requestId + '","sessionId":"' + $request.sessionId + '","accepted":false,"message":"target finished"}')
                    Write-Output ('{"type":"response_delta","requestId":"' + $promptRequestId + '","chunk":"still working"}')
                    Write-Output ('{"type":"done","requestId":"' + $promptRequestId + '"}')
                    continue
                }
            }
            """));
        sut.EventReceived += (_, e) => {
            lock (activePromptEvents)
                activePromptEvents.Add(e.Type);
            if (e.Type == "response_delta")
                promptStarted.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("keep working", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await sut.SteerAsync("provider-session", "active-turn", "Too late"));
        await promptTask;

        Assert.Multiple(() => {
            Assert.That(error!.Message, Is.EqualTo("target finished"));
            Assert.That(activePromptEvents.Count(type => type == "response_delta"), Is.EqualTo(2));
            Assert.That(activePromptEvents, Does.Contain("done"));
            Assert.That(activePromptEvents, Does.Not.Contain("steer_result"),
                "The request-correlated steering rejection must not leak into the active prompt event stream.");
        });
    }

    [Test]
    public async Task SteerAsync_LateRejectionAfterAcceptance_IsConsumedAsControlTraffic() {
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activePromptEvents = new List<string?>();

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            $promptRequestId = $null
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }

                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'prompt') {
                    $promptRequestId = $request.requestId
                    Write-Output ('{"type":"response_delta","requestId":"' + $request.requestId + '","chunk":"waiting"}')
                    continue
                }

                if ($request.type -eq 'steer') {
                    Write-Output ('{"type":"steer_result","requestId":"' + $request.requestId + '","sessionId":"' + $request.sessionId + '","accepted":true}')
                    Start-Sleep -Milliseconds 200
                    Write-Output ('{"type":"steer_result","requestId":"' + $request.requestId + '","sessionId":"' + $request.sessionId + '","accepted":false,"message":"late transport rejection"}')
                    Write-Output ('{"type":"done","requestId":"' + $promptRequestId + '"}')
                    continue
                }
            }
            """));
        sut.EventReceived += (_, e) => {
            lock (activePromptEvents)
                activePromptEvents.Add(e.Type);
            if (e.Type == "response_delta")
                promptStarted.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("keep working", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        var result = await sut.SteerAsync("provider-session", "active-turn", "Change direction");
        await promptTask;

        Assert.Multiple(() => {
            Assert.That(result.Accepted, Is.True);
            Assert.That(activePromptEvents, Does.Contain("done"));
            Assert.That(activePromptEvents, Does.Not.Contain("steer_result"),
                "Late steering responses must stay isolated from the active prompt event stream.");
        });
    }

    [Test]
    public async Task SteerAsync_DelayedAcknowledgementBeyondFormerAdmissionWindow_WaitsForCorrelatedResult() {
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            $promptRequestId = $null
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }

                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'prompt') {
                    $promptRequestId = $request.requestId
                    Write-Output ('{"type":"response_delta","requestId":"' + $request.requestId + '","chunk":"waiting"}')
                    continue
                }

                if ($request.type -eq 'steer') {
                    Start-Sleep -Milliseconds 8250
                    Write-Output ('{"type":"steer_result","requestId":"' + $request.requestId + '","sessionId":"' + $request.sessionId + '","accepted":true,"message":"accepted after provider delay"}')
                    Write-Output ('{"type":"done","requestId":"' + $promptRequestId + '"}')
                    continue
                }
            }
            """));
        sut.EventReceived += (_, e) => {
            if (e.Type == "response_delta")
                promptStarted.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("keep working", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        var stopwatch = Stopwatch.StartNew();
        var result = await sut.SteerAsync(
            "provider-session",
            "active-turn",
            "Change direction after the slow provider responds");
        stopwatch.Stop();
        await promptTask;

        Assert.Multiple(() => {
            Assert.That(stopwatch.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(8)));
            Assert.That(result, Is.EqualTo(new SquadSdkSteerResult(
                true, "provider-session", "accepted after provider delay")));
        });
    }

    [Test]
    public async Task SteerAsync_ProcessExitsBeforeAcknowledgement_CompletesWithFailure() {
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }

                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'prompt') {
                    Write-Output ('{"type":"response_delta","requestId":"' + $request.requestId + '","chunk":"waiting"}')
                    continue
                }

                if ($request.type -eq 'steer') {
                    break
                }
            }
            """));
        sut.EventReceived += (_, e) => {
            if (e.Type == "response_delta")
                promptStarted.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("keep working", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        var steerTask = sut.SteerAsync("provider-session", "active-turn", "Change direction");

        Assert.That(
            await Task.WhenAny(steerTask, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(steerTask));
        Assert.That(
            async () => await steerTask,
            Throws.TypeOf<InvalidOperationException>()
                .With.Message.Contains("process exited"));
        Assert.That(
            async () => await promptTask,
            Throws.TypeOf<InvalidOperationException>()
                .With.Message.Contains("process exited"));
    }

    [Test]
    public async Task InterruptPrompt_SupersedesAnEarlierGenericAbortForSameRequest() {
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }

                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'prompt') {
                    Write-Output ('{"type":"response_delta","requestId":"' + $request.requestId + '","chunk":"waiting"}')
                    continue
                }

                if ($request.type -eq 'abort') {
                    Start-Sleep -Milliseconds 150
                    Write-Output ('{"type":"aborted","requestId":"' + $request.requestId + '"}')
                }
            }
            """));
        sut.EventReceived += (_, e) => {
            if (e.Type == "response_delta")
                promptStarted.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("hello", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        sut.AbortPrompt();
        sut.InterruptPrompt("Required provider configuration failed.");

        var ex = Assert.ThrowsAsync<OperationCanceledException>(async () => await promptTask);
        Assert.That(ex!.Message, Is.EqualTo("Required provider configuration failed."));
    }

    [Test]
    public async Task RunPromptAsync_DoesNotTimeoutWhileBridgeKeepsSendingEvents() {
        await using var sut = new SquadSdkProcess(
            () => BuildPowerShellScriptStartInfo("""
                Write-Output '{"type":"session_ready","sessionId":"session-1"}'
                Start-Sleep -Milliseconds 250
                Write-Output '{"type":"response_delta","chunk":"a"}'
                Start-Sleep -Milliseconds 250
                Write-Output '{"type":"response_delta","chunk":"b"}'
                Start-Sleep -Milliseconds 250
                Write-Output '{"type":"done","message":""}'
                """),
            new SquadSdkProcessOptions {
                // Timeout must exceed powershell.exe startup time (which can be >1 second on some
                // machines) while still being comfortably longer than the 250 ms inter-event gap
                // tested here, so that events arriving every 250 ms reliably prevent the timeout.
                PromptInactivityTimeout = TimeSpan.FromSeconds(10),
                PromptTimeoutPollInterval = TimeSpan.FromMilliseconds(25)
            });

        Assert.That(
            async () => await sut.RunPromptAsync("hello", _workspace.RootPath),
            Throws.Nothing);
    }

    [Test]
    public async Task RunPromptAsync_TimesOutAfterConfiguredInactivityWindow() {
        // Use a script that sleeps for much longer than the timeout and never emits a done
        // event, so the inactivity timeout fires deterministically regardless of how long
        // powershell.exe takes to start on the host (which can exceed 1 second on CI).
        // The 500 ms poll/restart wait in SendBridgeRequestWithRestartAsync must not be able
        // to let a stale done event sneak through before WaitForPromptOutcomeAsync runs.
        await using var sut = new SquadSdkProcess(
            () => BuildPowerShellScriptStartInfo("Start-Sleep -Seconds 60"),
            new SquadSdkProcessOptions {
                PromptInactivityTimeout = TimeSpan.FromMilliseconds(500),
                PromptTimeoutPollInterval = TimeSpan.FromMilliseconds(50),
                BridgeHealthProbeTimeout = TimeSpan.FromMilliseconds(100)
            });

        var ex = Assert.ThrowsAsync<TimeoutException>(
            async () => await sut.RunPromptAsync("hello", _workspace.RootPath));

        Assert.That(ex!.Message,
            Does.Contain("without bridge activity").And.Contain("health check did not respond"));
    }

    [Test]
    public async Task RunPromptAsync_HealthySilentBridgeContinuesPastHostInactivityCheck() {
        await using var sut = new SquadSdkProcess(
            () => BuildPowerShellScriptStartInfo("""
                $promptRequestId = $null
                while (($line = [Console]::In.ReadLine()) -ne $null) {
                    if ([string]::IsNullOrWhiteSpace($line)) { continue }
                    $request = $line | ConvertFrom-Json
                    if ($request.type -eq 'prompt') {
                        $promptRequestId = $request.requestId
                        continue
                    }
                    if ($request.type -eq 'health_check') {
                        Write-Output ('{"type":"bridge_health","requestId":"' + $request.requestId + '","message":"ok"}')
                        Write-Output ('{"type":"done","requestId":"' + $promptRequestId + '"}')
                        break
                    }
                }
                """),
            new SquadSdkProcessOptions {
                PromptInactivityTimeout = TimeSpan.FromMilliseconds(500),
                PromptTimeoutPollInterval = TimeSpan.FromMilliseconds(50),
                BridgeHealthProbeTimeout = TimeSpan.FromSeconds(2)
            });

        Assert.That(
            async () => await sut.RunPromptAsync("hello", _workspace.RootPath),
            Throws.Nothing);
    }

    [Test]
    public async Task RunPromptAsync_Timeout_DoesNotAppendBenignNodeSQLiteWarning() {
        await using var sut = new SquadSdkProcess(
            BuildStartInfo("""
                echo (node:43416) ExperimentalWarning: SQLite is an experimental feature and might change at any time 1>&2
                echo (Use `node --trace-warnings ...` to show where the warning was created) 1>&2
                ping.exe -n 61 127.0.0.1 >nul
                """),
            new SquadSdkProcessOptions {
                PromptInactivityTimeout = TimeSpan.FromMilliseconds(500),
                PromptTimeoutPollInterval = TimeSpan.FromMilliseconds(50),
                BridgeHealthProbeTimeout = TimeSpan.FromMilliseconds(100)
            });

        var ex = Assert.ThrowsAsync<TimeoutException>(
            async () => await sut.RunPromptAsync("hello", _workspace.RootPath));

        Assert.Multiple(() => {
            Assert.That(ex!.Message, Does.Contain("without bridge activity"));
            Assert.That(ex.Message, Does.Not.Contain("ExperimentalWarning: SQLite"));
            Assert.That(ex.Message, Does.Not.Contain("trace-warnings"));
        });
    }

    [Test]
    public async Task RunPromptAsync_Timeout_AppendsActionableStderr() {
        await using var sut = new SquadSdkProcess(
            BuildStartInfo("""
                echo real provider failure 1>&2
                ping.exe -n 61 127.0.0.1 >nul
                """),
            new SquadSdkProcessOptions {
                PromptInactivityTimeout = TimeSpan.FromMilliseconds(500),
                PromptTimeoutPollInterval = TimeSpan.FromMilliseconds(50),
                BridgeHealthProbeTimeout = TimeSpan.FromMilliseconds(100)
            });

        var ex = Assert.ThrowsAsync<TimeoutException>(
            async () => await sut.RunPromptAsync("hello", _workspace.RootPath));

        Assert.That(ex!.Message, Does.Contain("real provider failure"));
    }

    [Test]
    public async Task DisposeAsync_ActivePrompt_CompletesPromptImmediately() {
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = new SquadSdkProcess(
            () => BuildPowerShellScriptStartInfo("""
                Write-Output '{"type":"session_ready","sessionId":"session-1"}'
                Start-Sleep -Seconds 60
                """),
            new SquadSdkProcessOptions {
                PromptInactivityTimeout = TimeSpan.FromSeconds(60),
                PromptTimeoutPollInterval = TimeSpan.FromMilliseconds(50)
            });
        sut.EventReceived += (_, e) => {
            if (e.Type == "session_ready")
                promptStarted.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("hello", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        await sut.DisposeAsync();

        Assert.That(
            await Task.WhenAny(promptTask, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptTask));
        Assert.That(
            async () => await promptTask,
            Throws.TypeOf<OperationCanceledException>());
    }

    [Test]
    public async Task DisposeAsync_PendingSteer_CompletesSteerImmediately() {
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var steerObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            $promptRequestId = $null
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }

                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'prompt') {
                    $promptRequestId = $request.requestId
                    Write-Output ('{"type":"response_delta","requestId":"' + $request.requestId + '","chunk":"waiting"}')
                    continue
                }

                if ($request.type -eq 'steer') {
                    Write-Output ('{"type":"response_delta","requestId":"' + $promptRequestId + '","chunk":"steer-observed"}')
                    continue
                }
            }
            """));
        sut.EventReceived += (_, e) => {
            if (e.Type != "response_delta")
                return;
            if (e.Chunk == "waiting")
                promptStarted.TrySetResult(true);
            else if (e.Chunk == "steer-observed")
                steerObserved.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("keep working", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        var steerTask = sut.SteerAsync("provider-session", "active-turn", "Change direction");
        Assert.That(
            await Task.WhenAny(steerObserved.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(steerObserved.Task));
        Assert.That(steerTask.IsCompleted, Is.False);

        await sut.DisposeAsync();

        Assert.That(
            await Task.WhenAny(steerTask, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(steerTask));
        Assert.That(
            async () => await steerTask,
            Throws.TypeOf<OperationCanceledException>()
                .With.Message.Contains("disposed"));
        Assert.That(
            async () => await promptTask,
            Throws.TypeOf<OperationCanceledException>()
                .With.Message.Contains("disposed"));
    }

    [Test]
    public async Task ForceStopRunningWork_ActivePrompt_CompletesPromptImmediately() {
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = new SquadSdkProcess(
            () => BuildPowerShellScriptStartInfo("""
                Write-Output '{"type":"session_ready","sessionId":"session-1"}'
                Start-Sleep -Seconds 60
                """),
            new SquadSdkProcessOptions {
                PromptInactivityTimeout = TimeSpan.FromSeconds(60),
                PromptTimeoutPollInterval = TimeSpan.FromMilliseconds(50)
            });
        sut.EventReceived += (_, e) => {
            if (e.Type == "session_ready")
                promptStarted.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("hello", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        var result = sut.ForceStopRunningWork("unit-test");

        Assert.Multiple(() => {
            Assert.That(result.HadActiveProcess, Is.True);
            Assert.That(result.ProcessGeneration, Is.GreaterThan(0));
            Assert.That(result.PendingPromptCount, Is.EqualTo(1));
        });
        Assert.That(
            await Task.WhenAny(promptTask, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptTask));
        Assert.That(
            async () => await promptTask,
            Throws.TypeOf<OperationCanceledException>()
                .With.Message.Contains("force-stopped"));

        await sut.DisposeAsync();
    }

    [Test]
    public async Task ForceStopRunningWork_PendingSteer_CompletesSteerImmediately() {
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var steerObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            $promptRequestId = $null
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                if ([string]::IsNullOrWhiteSpace($line)) {
                    continue
                }

                $request = $line | ConvertFrom-Json
                if ($request.type -eq 'prompt') {
                    $promptRequestId = $request.requestId
                    Write-Output ('{"type":"response_delta","requestId":"' + $request.requestId + '","chunk":"waiting"}')
                    continue
                }

                if ($request.type -eq 'steer') {
                    Write-Output ('{"type":"response_delta","requestId":"' + $promptRequestId + '","chunk":"steer-observed"}')
                    continue
                }
            }
            """));
        sut.EventReceived += (_, e) => {
            if (e.Type != "response_delta")
                return;
            if (e.Chunk == "waiting")
                promptStarted.TrySetResult(true);
            else if (e.Chunk == "steer-observed")
                steerObserved.TrySetResult(true);
        };

        var promptTask = sut.RunPromptAsync("keep working", _workspace.RootPath);
        Assert.That(
            await Task.WhenAny(promptStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(promptStarted.Task));

        var steerTask = sut.SteerAsync("provider-session", "active-turn", "Change direction");
        Assert.That(
            await Task.WhenAny(steerObserved.Task, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(steerObserved.Task));
        Assert.That(steerTask.IsCompleted, Is.False);

        var result = sut.ForceStopRunningWork("unit-test");

        Assert.That(result.HadActiveProcess, Is.True);
        Assert.That(
            await Task.WhenAny(steerTask, Task.Delay(TimeSpan.FromSeconds(5))),
            Is.SameAs(steerTask));
        Assert.That(
            async () => await steerTask,
            Throws.TypeOf<OperationCanceledException>()
                .With.Message.Contains("force-stopped"));
        Assert.That(
            async () => await promptTask,
            Throws.TypeOf<OperationCanceledException>()
                .With.Message.Contains("force-stopped"));

        await sut.DisposeAsync();
    }

    [Test]
    public async Task ForceStopRunningWork_NoActiveProcess_ReturnsHadActiveFalse() {
        // No process started — ForceStop should report nothing was running.
        await using var sut = new SquadSdkProcess(BuildStartInfo("@echo off"));

        var result = sut.ForceStopRunningWork("unit-test");

        Assert.Multiple(() => {
            Assert.That(result.HadActiveProcess,   Is.False);
            Assert.That(result.PendingPromptCount, Is.EqualTo(0));
            Assert.That(result.PendingCancelCount, Is.EqualTo(0));
        });
    }

    // ------------------------------------------------------------------
    // Error event
    // ------------------------------------------------------------------

    [Test]
    public async Task RunPromptAsync_ErrorEvent_ThrowsInvalidOperationException() {
        await using var sut = new SquadSdkProcess(BuildStartInfo(
            """echo {"type":"error","message":"something exploded"}"""));

        var ex = Assert.ThrowsAsync<InvalidOperationException>(
            async () => await sut.RunPromptAsync("hello", _workspace.RootPath));

        Assert.That(ex!.Message, Does.Contain("something exploded"));
    }

    [Test]
    public async Task RunPromptAsync_ResumedAutomaticModelUnavailable_RetriesOnceWithFreshSession() {
        var events = new List<SquadSdkEvent>();
        var scriptQueue = new Queue<string>(new[] {
            """
            echo {"type":"session_ready","sessionId":"old-auto-session","sessionResumed":true}
            echo {"type":"error","message":"Execution failed: Error: Model \"claude-sonnet-4.6\" is not available."}
            """,
            """
            echo {"type":"session_ready","sessionId":"fresh-auto-session","sessionResumed":false}
            echo {"type":"response","message":"hello from the fresh automatic session"}
            echo {"type":"done","message":""}
            """
        });
        var processStarts = 0;

        ProcessStartInfo Factory() {
            processStarts++;
            return BuildScriptStartInfo(scriptQueue.Dequeue());
        }

        await using var sut = new SquadSdkProcess(Factory);
        sut.EventReceived += (_, e) => events.Add(e);

        await sut.RunPromptAsync(
            "hello",
            _workspace.RootPath,
            sessionId: "old-auto-session",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config"));

        Assert.Multiple(() => {
            Assert.That(processStarts, Is.EqualTo(2));
            Assert.That(events.Any(e => string.Equals(e.Type, "error", StringComparison.Ordinal)), Is.False);
            Assert.That(events.Count(e => string.Equals(e.Type, "session_reset", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(events.Last(e => string.Equals(e.Type, "session_ready", StringComparison.Ordinal)).SessionId,
                Is.EqualTo("fresh-auto-session"));
            Assert.That(events.Any(e => e.Message?.Contains("hello from the fresh automatic session", StringComparison.Ordinal) == true),
                Is.True);
        });
    }

    [Test]
    public async Task RunPromptAsync_ExplicitUnavailableModel_DoesNotRetryAutomatically() {
        var processStarts = 0;
        await using var sut = new SquadSdkProcess(() => {
            processStarts++;
            return BuildScriptStartInfo(
                """
                echo {"type":"session_ready","sessionId":"explicit-model-session","sessionResumed":true}
                echo {"type":"error","message":"Execution failed: Error: Model \"claude-sonnet-4.6\" is not available."}
                """);
        }) {
            CopilotDefaultModel = "claude-sonnet-4.6"
        };

        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunPromptAsync(
            "hello",
            _workspace.RootPath,
            sessionId: "explicit-model-session"));

        Assert.Multiple(() => {
            Assert.That(processStarts, Is.EqualTo(1));
            Assert.That(ex!.Message, Does.Contain("not available"));
        });
    }

    [Test]
    public async Task RunPromptAsync_AutomaticModelUnavailableAfterVisibleActivity_DoesNotReplayPrompt() {
        var processStarts = 0;
        await using var sut = new SquadSdkProcess(() => {
            processStarts++;
            return BuildScriptStartInfo(
                """
                echo {"type":"session_ready","sessionId":"partially-active-session","sessionResumed":true}
                echo {"type":"response","message":"partial response"}
                echo {"type":"error","message":"Execution failed: Error: Model \"claude-sonnet-4.6\" is not available."}
                """);
        });

        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunPromptAsync(
            "do not replay me",
            _workspace.RootPath,
            sessionId: "partially-active-session"));

        Assert.Multiple(() => {
            Assert.That(processStarts, Is.EqualTo(1));
            Assert.That(ex!.Message, Does.Contain("not available"));
        });
    }

    [Test]
    public async Task RunPromptAsync_ResumedSessionRejectedBeforeReadyOrActivity_RetriesOnceWithFreshSession() {
        var events = new List<SquadSdkEvent>();
        var scriptQueue = new Queue<string>(new[] {
            """
            echo {"type":"error","message":"Request session.send failed with message: Session not found: stale-session"}
            """,
            """
            echo {"type":"session_ready","sessionId":"fresh-session","sessionResumed":false}
            echo {"type":"response","message":"hello back"}
            echo {"type":"done","message":""}
            """
        });
        var processStarts = 0;

        ProcessStartInfo Factory() {
            processStarts++;
            return BuildScriptStartInfo(scriptQueue.Dequeue());
        }

        await using var sut = new SquadSdkProcess(Factory);
        sut.EventReceived += (_, e) => events.Add(e);

        await sut.RunPromptAsync(
            "hello",
            _workspace.RootPath,
            sessionId: "stale-session",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config"));

        Assert.Multiple(() => {
            Assert.That(processStarts, Is.EqualTo(2));
            Assert.That(events.Any(e => string.Equals(e.Type, "error", StringComparison.Ordinal)), Is.False);
            Assert.That(events.Count(e => string.Equals(e.Type, "session_reset", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(
                events.Single(e => string.Equals(e.Type, "session_reset", StringComparison.Ordinal)).Message,
                Does.Contain("retried once in a fresh session"));
            Assert.That(events.Last(e => string.Equals(e.Type, "session_ready", StringComparison.Ordinal)).SessionId,
                Is.EqualTo("fresh-session"));
            Assert.That(events.Any(e => e.Message?.Contains("hello back", StringComparison.Ordinal) == true),
                Is.True);
        });
    }

    [Test]
    public async Task RunPromptAsync_ResumedSessionRejectedAfterActivityWithoutReady_DoesNotReplayPrompt() {
        var events = new List<SquadSdkEvent>();
        var processStarts = 0;
        await using var sut = new SquadSdkProcess(() => {
            processStarts++;
            return BuildScriptStartInfo(
                """
                echo {"type":"response","message":"partial response"}
                echo {"type":"error","message":"Request session.send failed with message: Session not found: stale-session"}
                """);
        });
        sut.EventReceived += (_, e) => events.Add(e);

        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunPromptAsync(
            "do not replay me",
            _workspace.RootPath,
            sessionId: "stale-session",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config")));

        Assert.Multiple(() => {
            Assert.That(processStarts, Is.EqualTo(1));
            Assert.That(ex!.Message, Does.Contain("automatic fresh-session fallback is disabled"));
            Assert.That(events.Count(e => string.Equals(e.Type, "response", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(events.Count(e => string.Equals(e.Type, "session_reset", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(
                events.Single(e => string.Equals(e.Type, "session_reset", StringComparison.Ordinal)).Message,
                Does.Contain("not retried automatically"));
        });
    }

    [Test]
    public async Task RunPromptAsync_FreshSessionRetryIsAttemptedOnlyOnce() {
        var events = new List<SquadSdkEvent>();
        var scriptQueue = new Queue<string>(new[] {
            """
            echo {"type":"error","message":"Request session.send failed with message: Session not found: stale-session"}
            """,
            """
            echo {"type":"error","message":"Request session.send failed with message: Session not found: rejected-fresh-session"}
            """
        });
        var processStarts = 0;

        ProcessStartInfo Factory() {
            processStarts++;
            return BuildScriptStartInfo(scriptQueue.Dequeue());
        }

        await using var sut = new SquadSdkProcess(Factory);
        sut.EventReceived += (_, e) => events.Add(e);

        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunPromptAsync(
            "retry me once",
            _workspace.RootPath,
            sessionId: "stale-session",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config")));

        Assert.Multiple(() => {
            Assert.That(processStarts, Is.EqualTo(2));
            Assert.That(ex!.Message, Does.Contain("Session not found: rejected-fresh-session"));
            Assert.That(events.Count(e => string.Equals(e.Type, "session_reset", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(events.Count(e => string.Equals(e.Type, "error", StringComparison.Ordinal)), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task RunPromptAsync_ResumedSessionNotFound_DoesNotRetryWithFreshSession() {
        var events = new List<SquadSdkEvent>();
        var scriptQueue = new Queue<string>(new[] {
            """
            echo {"type":"session_ready","sessionId":"stale-session","sessionResumed":true}
            echo {"type":"error","message":"Request session.send failed with message: Session not found: 6f83aac8-484c-46d7-a85e-e6f727571855"}
            """,
            """
            echo {"type":"session_ready","sessionId":"fresh-session","sessionResumed":false}
            echo {"type":"response","message":"hello back"}
            echo {"type":"done","message":""}
            """
        });
        var processStarts = 0;

        ProcessStartInfo Factory() {
            processStarts++;
            return BuildScriptStartInfo(scriptQueue.Dequeue());
        }

        await using var sut = new SquadSdkProcess(Factory);
        sut.EventReceived += (_, e) => events.Add(e);

        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunPromptAsync(
            "hello",
            _workspace.RootPath,
            sessionId: "stale-session",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config")));

        Assert.Multiple(() => {
            Assert.That(processStarts, Is.EqualTo(1));
            Assert.That(ex, Is.Not.Null);
            Assert.That(ex!.Message, Does.Contain("automatic fresh-session fallback is disabled"));
            Assert.That(
                events.Select(e => e.Type).ToArray(),
                Is.EqualTo(new[] { "session_ready", "session_reset" }));
            Assert.That(events.Any(e => string.Equals(e.Type, "error", StringComparison.Ordinal)), Is.False);
            Assert.That(
                events.Single(e => string.Equals(e.Type, "session_reset", StringComparison.Ordinal)).Message,
                Does.Contain("not retried automatically"));
        });
    }

    [Test]
    public async Task RunPromptAsync_ResumedSession400_DoesNotRetryWithFreshSession() {
        var events = new List<SquadSdkEvent>();
        var scriptQueue = new Queue<string>(new[] {
            """
            echo {"type":"session_ready","sessionId":"poisoned-session","sessionResumed":true}
            echo {"type":"error","message":"Execution failed: CAPIError: 400 400 Bad Request (Request ID: TEST-123)"}
            """,
            """
            echo {"type":"session_ready","sessionId":"fresh-session","sessionResumed":false}
            echo {"type":"response","message":"hello back"}
            echo {"type":"done","message":""}
            """
        });
        var processStarts = 0;

        ProcessStartInfo Factory() {
            processStarts++;
            return BuildScriptStartInfo(scriptQueue.Dequeue());
        }

        await using var sut = new SquadSdkProcess(Factory);
        sut.EventReceived += (_, e) => events.Add(e);

        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunPromptAsync(
            "hello",
            _workspace.RootPath,
            sessionId: "poisoned-session",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config")));

        Assert.Multiple(() => {
            Assert.That(processStarts, Is.EqualTo(1));
            Assert.That(ex, Is.Not.Null);
            Assert.That(ex!.Message, Does.Contain("automatic fresh-session fallback is disabled"));
            Assert.That(
                events.Select(e => e.Type).ToArray(),
                Is.EqualTo(new[] { "session_ready", "session_reset" }));
            Assert.That(events.Any(e => string.Equals(e.Type, "error", StringComparison.Ordinal)), Is.False);
            Assert.That(
                events.Single(e => string.Equals(e.Type, "session_reset", StringComparison.Ordinal)).Message,
                Does.Contain("not retried automatically"));
        });
    }

    [Test]
    public async Task RunPromptAsync_ResumedSessionMissingAuthOrCustomProvider_DoesNotRetryWithFreshSession() {
        var events = new List<SquadSdkEvent>();
        var scriptQueue = new Queue<string>(new[] {
            """
            echo {"type":"session_ready","sessionId":"copilot-born-session","sessionResumed":true}
            echo {"type":"error","message":"Execution failed: Error: Session was not created with authentication info or custom provider"}
            """,
            """
            echo {"type":"session_ready","sessionId":"fresh-local-session","sessionResumed":false}
            echo {"type":"response","message":"hello from local"}
            echo {"type":"done","message":""}
            """
        });
        var processStarts = 0;

        ProcessStartInfo Factory() {
            processStarts++;
            return BuildScriptStartInfo(scriptQueue.Dequeue());
        }

        await using var sut = new SquadSdkProcess(Factory);
        sut.EventReceived += (_, e) => events.Add(e);

        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunPromptAsync(
            "hello",
            _workspace.RootPath,
            sessionId: "copilot-born-session",
            configDirectory: Path.Combine(_workspace.RootPath, "sdk-config")));

        Assert.Multiple(() => {
            Assert.That(processStarts, Is.EqualTo(1));
            Assert.That(ex, Is.Not.Null);
            Assert.That(ex!.Message, Does.Contain("automatic fresh-session fallback is disabled"));
            Assert.That(
                events.Select(e => e.Type).ToArray(),
                Is.EqualTo(new[] { "session_ready", "session_reset" }));
            Assert.That(events.Any(e => string.Equals(e.Type, "error", StringComparison.Ordinal)), Is.False);
            Assert.That(
                events.Single(e => string.Equals(e.Type, "session_reset", StringComparison.Ordinal)).Message,
                Does.Contain("not retried automatically"));
        });
    }

    [Test]
    public async Task RunNamedAgentDelegationAsync_ResumedSession400_DoesNotRetryWithFreshSession() {
        var scriptQueue = new Queue<string>(new[] {
            """
            echo {"type":"session_ready","sessionId":"poisoned-session","sessionResumed":true}
            echo {"type":"error","message":"Execution failed: CAPIError: 400 400 Bad Request (Request ID: TEST-123)"}
            """,
            """
            echo {"type":"session_ready","sessionId":"fresh-session","sessionResumed":false}
            echo {"type":"done","message":""}
            """
        });
        var processStarts = 0;

        ProcessStartInfo Factory() {
            processStarts++;
            return BuildScriptStartInfo(scriptQueue.Dequeue());
        }

        await using var sut = new SquadSdkProcess(Factory);

        var ex = Assert.ThrowsAsync<InvalidOperationException>(
            async () => await sut.RunNamedAgentDelegationAsync(
                "Hand off to Lyra",
                "lyra-morn",
                _workspace.RootPath,
                sessionId: "poisoned-session",
                configDirectory: Path.Combine(_workspace.RootPath, "sdk-config")));

        Assert.Multiple(() => {
            Assert.That(processStarts, Is.EqualTo(1));
            Assert.That(ex!.Message, Does.Contain("CAPIError: 400"));
        });
    }

    // ------------------------------------------------------------------
    // Process exits early
    // ------------------------------------------------------------------

    [Test]
    public async Task RunPromptAsync_ProcessExitsWithoutDone_ThrowsInvalidOperationException() {
        // Script writes nothing to stdout, just exits
        await using var sut = new SquadSdkProcess(BuildStartInfo("@echo off"));

        Assert.That(
            async () => await sut.RunPromptAsync("hello", _workspace.RootPath),
            Throws.TypeOf<InvalidOperationException>()
                  .With.Message.Contains("exited before the prompt completed"));
    }

    // ------------------------------------------------------------------
    // Stderr → ErrorReceived
    // ------------------------------------------------------------------

    [Test]
    public async Task RunPromptAsync_StderrOutput_FiresErrorReceived() {
        var errors = new List<string>();

        // Write to stderr then complete normally
        await using var sut = new SquadSdkProcess(BuildStartInfo("""
            echo stderr line 1>&2
            echo {"type":"done","message":""}
            """));
        sut.ErrorReceived += (_, msg) => errors.Add(msg);

        await sut.RunPromptAsync("hello", _workspace.RootPath);

        Assert.That(errors, Has.Count.GreaterThan(0));
    }

    [Test]
    public async Task RunPromptAsync_BridgeDiagnosticStderr_IsSuppressed() {
        var errors = new List<string>();

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            [Console]::Error.WriteLine('[SquadDash bridge diagnostic] {"source":"test"}')
            [Console]::Out.WriteLine('{"type":"done","message":""}')
            """));
        sut.ErrorReceived += (_, msg) => errors.Add(msg);

        await sut.RunPromptAsync("hello", _workspace.RootPath);

        Assert.That(errors, Is.Empty);
    }

    [Test]
    public async Task RunPromptAsync_NodePtyAttachConsoleStderr_IsSuppressed() {
        var errors = new List<string>();

        await using var sut = new SquadSdkProcess(() => BuildPowerShellScriptStartInfo("""
            [Console]::Error.WriteLine('[CLI subprocess] D:\Drive\Source\SquadDash-public\node_modules\node-pty\lib\conpty_console_list_agent.js:13')
            [Console]::Error.WriteLine('[CLI subprocess] var consoleProcessList = getConsoleProcessList(shellPid);')
            [Console]::Error.WriteLine('[CLI subprocess]                          ^')
            [Console]::Error.WriteLine('[CLI subprocess] Error: AttachConsole failed')
            [Console]::Error.WriteLine('[CLI subprocess]     at Object.<anonymous> (D:\Drive\Source\SquadDash-public\node_modules\node-pty\lib\conpty_console_list_agent.js:13:26)')
            [Console]::Error.WriteLine('[CLI subprocess]     at Module._compile (node:internal/modules/cjs/loader:1705:14)')
            [Console]::Error.WriteLine('[CLI subprocess]     at Object..js (node:internal/modules/cjs/loader:1838:10)')
            [Console]::Error.WriteLine('[CLI subprocess]     at Module.load (node:internal/modules/cjs/loader:1441:32)')
            [Console]::Error.WriteLine('[CLI subprocess]     at Function._load (node:internal/modules/cjs/loader:1263:12)')
            [Console]::Error.WriteLine('[CLI subprocess]     at TracingChannel.traceSync (node:diagnostics_channel:328:14)')
            [Console]::Error.WriteLine('[CLI subprocess]     at wrapModuleLoad (node:internal/modules/cjs/loader:237:24)')
            [Console]::Error.WriteLine('[CLI subprocess]     at Function.executeUserEntryPoint [as runMain] (node:internal/modules/run_main:171:5)')
            [Console]::Error.WriteLine('[CLI subprocess]     at node:internal/main/run_main_module:36:49')
            [Console]::Error.WriteLine('[CLI subprocess] Node.js v22.22.1')
            [Console]::Out.WriteLine('{"type":"done","message":""}')
            """));
        sut.ErrorReceived += (_, msg) => errors.Add(msg);

        await sut.RunPromptAsync("hello", _workspace.RootPath);

        Assert.That(errors, Is.Empty);
    }

    // ------------------------------------------------------------------
    // Concurrent calls are serialized
    // ------------------------------------------------------------------

    [Test]
    public async Task RunPromptAsync_ConcurrentCalls_RunSequentiallyNotConcurrently() {
        var completionOrder = new List<int>();
        var processStarts = 0;

        ProcessStartInfo Factory() {
            processStarts++;
            return BuildPowerShellScriptStartInfo("""
                while (($line = [Console]::In.ReadLine()) -ne $null) {
                    if ([string]::IsNullOrWhiteSpace($line)) {
                        continue
                    }

                    $request = $line | ConvertFrom-Json
                    if ($request.type -eq 'abort') {
                        continue
                    }

                    Write-Output ('{"type":"done","requestId":"' + $request.requestId + '"}')
                }
                """);
        }

        await using var sut = new SquadSdkProcess(Factory);
        sut.EventReceived += (_, e) => {
            if (e.Type == "done")
                lock (completionOrder)
                    completionOrder.Add(completionOrder.Count + 1);
        };

        // Launch two concurrent prompts
        var t1 = sut.RunPromptAsync("first", _workspace.RootPath);
        var t2 = sut.RunPromptAsync("second", _workspace.RootPath);

        await Task.WhenAll(t1, t2);

        // Both completed — the semaphore ensured sequential execution
        Assert.Multiple(() => {
            Assert.That(completionOrder, Has.Count.EqualTo(2));
            Assert.That(processStarts, Is.EqualTo(1));
        });
    }

    // ------------------------------------------------------------------
    // Non-JSON stdout lines are tolerated
    // ------------------------------------------------------------------

    [Test]
    public async Task RunPromptAsync_NonJsonStdoutLine_DoesNotThrow_AndFiresErrorReceived() {
        var errors = new List<string>();

        await using var sut = new SquadSdkProcess(BuildStartInfo("""
            echo this is not json at all
            echo {"type":"done","message":""}
            """));
        sut.ErrorReceived += (_, msg) => errors.Add(msg);

        Assert.That(
            async () => await sut.RunPromptAsync("hello", _workspace.RootPath),
            Throws.Nothing);

        Assert.That(errors.Any(e => e.StartsWith("[non-json]")), Is.True);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static string PowerShellSingleQuoted(string value) =>
        "'" + value.Replace("'", "''") + "'";

    private static string FindLoggedRequestLine(string requestLogPath, string requestType) {
        foreach (var line in File.ReadLines(requestLogPath, Encoding.UTF8)) {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.TryGetProperty("type", out var type) &&
                string.Equals(type.GetString(), requestType, StringComparison.Ordinal)) {
                return line;
            }
        }

        throw new InvalidOperationException($"No logged request with type '{requestType}' was found.");
    }

    /// <summary>Creates a ProcessStartInfo that runs a cmd.exe script from inline lines.</summary>
    private Func<ProcessStartInfo> BuildStartInfo(string scriptLines) => () => BuildScriptStartInfo(scriptLines);

    private ProcessStartInfo BuildScriptStartInfo(string scriptLines) {
        var scriptPath = Path.Combine(_workspace.RootPath, $"fake_{Path.GetRandomFileName()}.cmd");
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        foreach (var line in scriptLines.Split('\n'))
            sb.AppendLine(line.Trim('\r'));
        File.WriteAllText(scriptPath, sb.ToString(), Encoding.ASCII);

        return new ProcessStartInfo {
            FileName = "cmd.exe",
            Arguments = $"/d /c \"{scriptPath}\"",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
    }

    private ProcessStartInfo BuildPowerShellScriptStartInfo(string scriptBody) {
        var scriptPath = Path.Combine(_workspace.RootPath, $"fake_{Path.GetRandomFileName()}.ps1");
        File.WriteAllText(scriptPath, scriptBody, Encoding.UTF8);

        return new ProcessStartInfo {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
    }
}
