namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class SquadRuntimeCapabilityConsistencyTests {
    [TestCase("failed", false)]
    [TestCase("partial", false)]
    [TestCase("exception", false)]
    [TestCase("managed", false)]
    [TestCase("exception", true)]
    public async Task UpgradeMutationFailure_RevokesOldSafetyWithoutInvalidatingReplacement(
        string failure, bool switchRuntime) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\team.md", "# Squad Team");
        var legacy = Candidate("0.13.0");
        var resolver = new Resolver(legacy);
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), resolver);
        var original = Publish(adapter, workspace.RootPath, legacy);
        SquadRuntimeBinding? replacement = null;
        var commands = new Commands {
            Run = () => {
                if (switchRuntime)
                    replacement = Publish(adapter, workspace.GetPath("other"), Candidate("2.0.0"));
                if (failure == "exception")
                    throw new IOException("Interrupted mutation");
                if (failure == "managed")
                    workspace.CreateFile(@".squad\config.json", """{"version":1,"stateBackend":"two-layer"}""");
                return Task.FromResult(new SquadCommandResult(
                    failure == "managed", failure == "managed" ? 0 : 1,
                    failure == "partial" ? "Added: .squad/new.md" : "", "Mutation failed", "fake"));
            }
        };

        if (failure == "exception")
            Assert.That(async () => await Upgrade(adapter, resolver, commands).UpgradeAsync(legacy, workspace.RootPath),
                Throws.TypeOf<IOException>());
        else {
            var result = await Upgrade(adapter, resolver, commands).UpgradeAsync(legacy, workspace.RootPath);
            Assert.That(result.Success, Is.False);
            if (failure == "managed") {
                Assert.That(result.IsPartial, Is.True);
                Assert.That(result.ErrorMessage, Does.Contain("unsupported"));
            }
        }

        Assert.Multiple(() => {
            Assert.That(original.IsCurrent(), Is.False);
            Assert.That(adapter.RuntimeBinding, Is.SameAs(replacement));
            Assert.That(commands.Candidates, Has.Count.EqualTo(1),
                "Newly managed or uncertain state must not reach post-upgrade doctor.");
        });
        if (replacement is not null)
            Assert.That(replacement.IsCurrent(), Is.True);
        else {
            var refreshed = Publish(adapter, workspace.RootPath, legacy);
            Assert.That(refreshed.ProtectCasting, Is.EqualTo(failure == "managed"));
        }
    }

    [TestCase("changed", false)]
    [TestCase("failed", false)]
    [TestCase("exception", false)]
    [TestCase("changed", true)]
    [TestCase("failed", true)]
    [TestCase("exception", true)]
    public async Task UpgradeProbeContradiction_RevokesPersonalAndPromptPrivilegesUntilAuthoritativeRefresh(
        string failure, bool afterApply) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\universes\squaddash.md", "# SquadDash");
        var fixture = SquadCompatibilityFixtureTests.ReadCases()
            .Select(c => (SquadCompatibilityFixtureTests.Layout)c.Arguments[0]!)
            .First(l => l.Id == "local");
        workspace.CreateFile(@".squad\config.json", fixture.Config!);
        workspace.CreateFile(@".squad\team.md", "# Squad Team\n");
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var legacy = Candidate("0.13.0");
        var observed = failure == "changed" ? Candidate("2.0.0")
            : legacy with { ProbeError = "Selected executable probe failed" };
        var probes = 0;
        var resolver = new Resolver(observed) {
            Probe = input => {
                if (++probes == 1 && afterApply)
                    return Task.FromResult(input);
                if (failure == "exception")
                    throw new IOException("Probe process failed");
                return Task.FromResult(observed);
            }
        };
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), resolver);
        var captured = Publish(adapter, workspace.RootPath, legacy);
        var refreshInFlight = adapter.BeginRuntimeRefresh(workspace.RootPath, invalidateRuntime: false);
        var builder = new SquadBridgePromptBuilder { RuntimeBindingProvider = () => adapter.RuntimeBinding };
        string BuildPrompt() => builder.Build("Hire a teammate", "", null, null, null, workspace.RootPath).PromptText;
        Assert.That(BuildPrompt(), Does.Contain(Path.Combine("casting", "policy.json")));
        var commands = new Commands();
        var service = Upgrade(adapter, resolver, commands);

        Assert.That(async () => await service.UpgradeAsync(legacy, workspace.RootPath),
            failure == "exception" ? Throws.TypeOf<IOException>() : Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.Multiple(() => {
            Assert.That(adapter.RuntimeBinding, Is.Null);
            Assert.That(captured.IsCurrent(), Is.False);
            Assert.That(commands.Candidates.Count, Is.EqualTo(afterApply ? 2 : 0));
            Assert.That(BuildPrompt(), Does.Contain("Targeted Squad casting protection is active"));
            Assert.That(BuildPrompt(), Does.Not.Contain(Path.Combine("casting", "policy.json")));
            Assert.That(adapter.TryPublishRuntime(refreshInFlight, workspace.RootPath, legacy,
                new SquadInstallationStateService().GetState(workspace.RootPath, legacy)), Is.False);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
        await using var bridge = new SquadSdkProcess(() => throw new AssertionException("Personal request must not start a process.")) {
            RuntimeBindingProvider = () => adapter.RuntimeBinding
        };
        var events = new List<SquadSdkEvent>();
        bridge.EventReceived += (_, evt) => events.Add(evt);
        await bridge.ListPersonalAgentsAsync();
        await bridge.InitPersonalSquadAsync();
        Assert.That(events.Select(e => e.Type), Is.EqualTo(new[] { "personal_error", "personal_error" }));
        Assert.That(events.All(e => e.Message!.Contains("Refresh the selected CLI assessment first.", StringComparison.Ordinal)), Is.True);

        await adapter.ResolveSquadVersionAsync(workspace.RootPath);
        Assert.That(adapter.RuntimeBinding!.Assessment, Is.EqualTo(SquadRuntimeCompatibility.Assess(observed)));
        Assert.That(adapter.RuntimeBinding.Assessment.PersonalSquadEligible, Is.False);
        Assert.That(BuildPrompt(), Does.Contain("Do not follow legacy direct-edit"));
        await bridge.ListPersonalAgentsAsync();
        Assert.That(events.Last().Type, Is.EqualTo("personal_error"));
        Assert.That(events.Last().Message, Does.Contain("unsupported"));
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LateProbeContradiction_DoesNotInvalidateNewerSelection(bool probeThrows) {
        using var workspace = new TestWorkspace();
        var legacy = Candidate("0.13.0");
        var release = new TaskCompletionSource<ResolvedCliCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new Resolver(legacy) { Probe = _ => release.Task };
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), resolver);
        Publish(adapter, workspace.RootPath, legacy);
        var commands = new Commands();
        var pending = Upgrade(adapter, resolver, commands).UpgradeAsync(legacy, workspace.RootPath);
        var newer = Publish(adapter, workspace.RootPath, Candidate("2.0.0"));
        if (probeThrows)
            release.SetException(new IOException("Old executable is gone"));
        else
            release.SetResult(Candidate("1.0.0"));
        Assert.That(async () => await pending,
            probeThrows ? Throws.TypeOf<IOException>() : Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(adapter.RuntimeBinding, Is.SameAs(newer));
        Assert.That(newer.IsCurrent(), Is.True);
        Assert.That(commands.Candidates, Is.Empty);
    }

    [Test]
    public void OldPreviewInput_DoesNotInvalidateCurrentSelection() {
        using var workspace = new TestWorkspace();
        var legacy = Candidate("0.13.0");
        var resolver = new Resolver(legacy);
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), resolver);
        var newer = Publish(adapter, workspace.RootPath, Candidate("2.0.0"));
        Assert.That(async () => await Upgrade(adapter, resolver, new Commands()).UpgradeAsync(legacy, workspace.RootPath),
            Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(adapter.RuntimeBinding, Is.SameAs(newer));
        Assert.That(newer.IsCurrent(), Is.True);
    }

    [TestCase("0.12.0", SquadRuntimeLane.Legacy012, true)]
    [TestCase("0.13.1", SquadRuntimeLane.Legacy013, true)]
    [TestCase("1.9.7", SquadRuntimeLane.One, true)]
    [TestCase("2.0.0", SquadRuntimeLane.Two, false)]
    [TestCase("2.99.9", SquadRuntimeLane.Two, false)]
    [TestCase("3.0.0", SquadRuntimeLane.Unsupported, false)]
    [TestCase("0.14.0", SquadRuntimeLane.Unsupported, false)]
    [TestCase("0.11.9", SquadRuntimeLane.Unsupported, false)]
    [TestCase(null, SquadRuntimeLane.Unknown, false)]
    [TestCase("garbage", SquadRuntimeLane.Unknown, false)]
    [TestCase("0.12", SquadRuntimeLane.Unknown, false)]
    [TestCase("0.12.0.1", SquadRuntimeLane.Unknown, false)]
    [TestCase("01.12.0", SquadRuntimeLane.Unknown, false)]
    [TestCase("1.0.0-01", SquadRuntimeLane.Unknown, false)]
    [TestCase("1.0.0-rc.1+build.007", SquadRuntimeLane.One, true)]
    public async Task CapabilityConsistency_AllConsumersUseSelectedLane(string? version, SquadRuntimeLane lane, bool legacy) {
        using var workspace = new TestWorkspace();
        var candidate = Candidate(version);
        var resolver = new Resolver(candidate);
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), resolver);
        var binding = Publish(adapter, workspace.RootPath, candidate);
        var commands = new Commands();
        var upgrade = Upgrade(adapter, resolver, commands);
        var models = new CliModelCatalogService(_ => Task.FromResult<IReadOnlyList<CliModelMetadata>>([])) {
            RuntimeBindingProvider = () => adapter.RuntimeBinding,
            RuntimeCommandRunner = commands
        };
        var dryRun = await upgrade.DryRunAsync(candidate, workspace.RootPath);
        await models.RefreshAsync();
        var prompt = (SquadSdkPromptRequest)SquadSdkProcess.BuildRuntimeBoundRequest(
            new SquadSdkPromptRequest("Hire an agent", workspace.RootPath, ReasoningEffort: "high"), binding);
        var named = (SquadSdkNamedAgentRequest)SquadSdkProcess.BuildRuntimeBoundRequest(
            new SquadSdkNamedAgentRequest("arjun-sen", "Hire an agent", null, workspace.RootPath), binding);
        var delegation = (SquadSdkDelegateRequest)SquadSdkProcess.BuildRuntimeBoundRequest(
            new SquadSdkDelegateRequest("Hire an agent", "arjun-sen", workspace.RootPath, "session"), binding);
        Assert.Multiple(() => {
            Assert.That(binding.Assessment.Lane, Is.EqualTo(lane));
            Assert.That(binding.Assessment.FullVersion, Is.EqualTo(version));
            Assert.That(binding.Assessment.PersonalSquadEligible, Is.EqualTo(legacy));
            Assert.That(binding.Assessment.RequiresManagedCasting, Is.EqualTo(!legacy));
            Assert.That(binding.Assessment.UpdateCheckJson, Is.EqualTo(legacy));
            Assert.That(binding.Assessment.WorkspaceUpgradeDryRun, Is.EqualTo(legacy));
            Assert.That(binding.Assessment.ModelsRefresh, Is.EqualTo(legacy));
            Assert.That(dryRun.Success, Is.EqualTo(legacy));
            Assert.That(commands.Candidates.Count, Is.EqualTo(legacy ? 2 : 0));
            Assert.That(commands.Candidates.All(c => ReferenceEquals(c, candidate)), Is.True);
            Assert.That(prompt.Prompt.Contains("Do not follow legacy"), Is.EqualTo(!legacy));
            Assert.That(named.SelectedOption.Contains("Do not follow legacy"), Is.EqualTo(!legacy));
            Assert.That(delegation.SelectedOption.Contains("Do not follow legacy"), Is.EqualTo(!legacy));
            Assert.That(prompt.ReasoningEffort, Is.EqualTo("high"));
        });
    }

    [TestCase(CliSelectionMode.Auto, CliInstallSource.NativeOther)]
    [TestCase(CliSelectionMode.NativeSystem, CliInstallSource.NativeWinget)]
    [TestCase(CliSelectionMode.CustomPath, CliInstallSource.Custom)]
    [TestCase(CliSelectionMode.GlobalNpm, CliInstallSource.GlobalNpm)]
    [TestCase(CliSelectionMode.WorkspaceLocal, CliInstallSource.WorkspaceNpm)]
    public void Assessment_RetainsExplicitSelectionAndExecutableIdentity(CliSelectionMode mode, CliInstallSource source) {
        var candidate = Candidate("0.13.2-rc.1+vendor.8") with {
            SelectionMode = mode, DetectedSource = source,
            RuntimeType = CliRuntimeType.NodeScript, EntryScriptPath = @"C:\selected\cli.js"
        };
        var assessment = SquadRuntimeCompatibility.Assess(candidate);
        Assert.Multiple(() => {
            Assert.That(assessment.FullVersion, Is.EqualTo(candidate.Version));
            Assert.That(assessment.SelectionMode, Is.EqualTo(mode));
            Assert.That(assessment.Source, Is.EqualTo(source));
            Assert.That(assessment.ExecutablePath, Is.EqualTo(candidate.ExecutablePath));
            Assert.That(assessment.EntryScriptPath, Is.EqualTo(candidate.EntryScriptPath));
            Assert.That(assessment.RuntimeType, Is.EqualTo(candidate.RuntimeType));
        });
    }

    [Test]
    public void FailedProbe_IsNotUnsupportedVersion_AndRetainedVersionGrantsNothing() {
        var failed = SquadRuntimeCompatibility.Assess(Candidate("0.13.0") with { ProbeError = "Timed out" });
        var unsupported = SquadRuntimeCompatibility.Assess(Candidate("7.0.0"));
        var missing = SquadRuntimeCompatibility.Assess(Candidate(null) with { IsAvailable = false });
        Assert.Multiple(() => {
            Assert.That(failed.ProbeStatus, Is.EqualTo(SquadRuntimeProbeStatus.Failed));
            Assert.That(failed.Lane, Is.EqualTo(SquadRuntimeLane.Unknown));
            Assert.That(failed.PersonalSquadEligible || failed.WorkspaceUpgradeDryRun || failed.ModelsRefresh, Is.False);
            Assert.That(failed.Diagnostic, Does.Contain("Timed out"));
            Assert.That(unsupported.ProbeStatus, Is.EqualTo(SquadRuntimeProbeStatus.Succeeded));
            Assert.That(unsupported.Lane, Is.EqualTo(SquadRuntimeLane.Unsupported));
            Assert.That(missing.ProbeStatus, Is.EqualTo(SquadRuntimeProbeStatus.Unavailable));
        });
    }

    [Test]
    public void CliSwitchNotMigration_PreservesFixtureBytesAndWorkspaceObservation() {
        using var workspace = new TestWorkspace();
        var fixture = SquadCompatibilityFixtureTests.ReadCases()
            .Select(c => (SquadCompatibilityFixtureTests.Layout)c.Arguments[0]!)
            .First(l => l.Id == "local");
        workspace.CreateFile(Path.Combine(".squad", "config.json"), fixture.Config!);
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Squad Team\n");
        workspace.CreateFile(Path.Combine(".squad", "universes", "squaddash.md"), "# SquadDash");
        workspace.CreateFile(Path.Combine(".squad", "casting", "registry.json"), """{"agents":{}}""");
        var roots = new Dictionary<string, string> { ["legacy"] = workspace.RootPath };
        var absent = new[] { workspace.GetPath(".squad", "casting", "history.json") };
        var before = CompatibilityTreeSnapshot.Capture(roots, absent);
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), new Resolver(Candidate("0.13.0")));
        var old = Publish(adapter, workspace.RootPath, Candidate("0.13.0"));
        var observed = SquadWorkspaceMutationSafety.Observe(workspace.RootPath);
        var builder = new SquadBridgePromptBuilder { RuntimeBindingProvider = () => adapter.RuntimeBinding };
        Assert.That(builder.Build("Hire an agent", "", null, null, null, workspace.RootPath).PromptText,
            Does.Contain(Path.Combine(".squad", "casting", "policy.json")));
        var current = Publish(adapter, workspace.RootPath, Candidate("2.0.0"));
        var prompt = builder.Build("Hire an agent", "", null, null, null, workspace.RootPath).PromptText;
        Assert.Multiple(() => {
            Assert.That(current.Assessment, Is.Not.EqualTo(old.Assessment));
            Assert.That(old.EnsureCurrent, Throws.TypeOf<SquadRuntimeChangedException>());
            Assert.That(current.Assessment.PersonalSquadEligible, Is.False);
            Assert.That(current.Assessment.RequiresManagedCasting, Is.True);
            Assert.That(prompt, Does.Contain("Do not follow legacy direct-edit"));
            Assert.That(prompt, Does.Not.Contain(Path.Combine(".squad", "casting", "policy.json")));
            Assert.That(SquadWorkspaceMutationSafety.Observe(workspace.RootPath), Is.EqualTo(observed));
            Assert.That(CompatibilityTreeSnapshot.Capture(roots, absent), Is.EqualTo(before));
        });
    }

    [Test]
    public void Generation_RejectsOutOfOrderRefreshAndWorkspaceAtoBtoA() {
        using var workspace = new TestWorkspace();
        var candidate = Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), new Resolver(candidate));
        var old = Publish(adapter, workspace.RootPath, candidate);
        var first = adapter.BeginRuntimeRefresh(workspace.RootPath);
        var otherWorkspace = workspace.GetPath("B");
        var second = adapter.BeginRuntimeRefresh(otherWorkspace);
        var third = adapter.BeginRuntimeRefresh(workspace.RootPath);
        var state = new SquadInstallationStateService().GetState(workspace.RootPath, candidate);
        Assert.Multiple(() => {
            Assert.That(adapter.TryPublishRuntime(first, workspace.RootPath, candidate, state), Is.False);
            Assert.That(adapter.TryPublishRuntime(second, otherWorkspace, candidate, state), Is.False);
            Assert.That(adapter.TryPublishRuntime(third, workspace.RootPath, candidate, state), Is.True);
            Assert.That(adapter.RuntimeBinding!.Assessment, Is.SameAs(state.RuntimeAssessment));
            Assert.That(old.EnsureCurrent, Throws.TypeOf<SquadRuntimeChangedException>());
            Assert.That(() => adapter.RuntimeBinding!.EnsureMatches(candidate with { ExecutablePath = @"C:\other\squad.exe" },
                workspace.RootPath), Throws.TypeOf<SquadRuntimeChangedException>());
            Assert.That(() => adapter.RuntimeBinding!.EnsureMatches(candidate with { SelectionMode = CliSelectionMode.GlobalNpm },
                workspace.RootPath), Throws.TypeOf<SquadRuntimeChangedException>());
        });
    }

    [TestCase("""{"managed":true,"agents":{}}""")]
    [TestCase("""{"owner":"squad-cli","agents":{}}""")]
    [TestCase("""{"version":2,"agents":{}}""")]
    [TestCase("""{"agents":[]}""")]
    [TestCase("""{"agents":""")]
    public void ManagedOrAmbiguousEvidence_RemainsProtectedAfterCliRollback(string registry) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "casting", "registry.json"), registry);
        var candidate = Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), new Resolver(candidate));
        _ = Publish(adapter, workspace.RootPath, Candidate("2.0.0"));
        var rollback = Publish(adapter, workspace.RootPath, candidate);
        Assert.Multiple(() => {
            Assert.That(rollback.Assessment.RequiresManagedCasting, Is.False);
            Assert.That(rollback.WorkspaceSafety.ProtectCasting, Is.True);
            Assert.That(rollback.ProtectCasting, Is.True);
            Assert.That(rollback.CastingInstruction, Does.Contain("Casting writes are blocked"));
        });
    }

    [Test]
    public void ObservationRefresh_PreservesIdentityUnlessRuntimeOrSafetyChanges() {
        using var workspace = new TestWorkspace();
        var candidate = Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), new Resolver(candidate));
        var binding = Publish(adapter, workspace.RootPath, candidate);
        var refresh = adapter.BeginRuntimeRefresh(workspace.RootPath, invalidateRuntime: false);
        binding.EnsureCurrent();
        var state = new SquadInstallationStateService().GetState(workspace.RootPath, candidate);
        Assert.That(adapter.TryPublishRuntime(refresh, workspace.RootPath, candidate, state), Is.True);
        binding.EnsureCurrent();
        Assert.That(adapter.RuntimeBinding!.Generation, Is.EqualTo(binding.Generation));
        workspace.CreateFile(Path.Combine(".squad", "casting", "registry.json"), """{"managed":true}""");
        refresh = adapter.BeginRuntimeRefresh(workspace.RootPath, invalidateRuntime: false);
        state = new SquadInstallationStateService().GetState(workspace.RootPath, candidate);
        Assert.That(adapter.TryPublishRuntime(refresh, workspace.RootPath, candidate, state), Is.True);
        Assert.That(binding.EnsureCurrent, Throws.TypeOf<SquadRuntimeChangedException>());
    }

    [TestCase("..")]
    [TestCase("missing-squadcompat-bfca35")]
    public void UnresolvedExternalState_DoesNotGrantLegacyMutation(string key) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "config.json"),
            $$"""{"version":1,"teamRoot":".","stateLocation":"external","projectKey":"{{key}}"}""");
        Assert.That(SquadWorkspaceMutationSafety.Observe(workspace.RootPath).ProtectCasting, Is.True);
    }

    [Test]
    public async Task Upgrade_ReobservesManagedStateBeforeMutation() {
        using var workspace = new TestWorkspace();
        var candidate = Candidate("0.13.0");
        var resolver = new Resolver(candidate);
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), resolver);
        _ = Publish(adapter, workspace.RootPath, candidate);
        workspace.CreateFile(Path.Combine(".squad", "casting", "registry.json"), """{"managed":true}""");
        var commands = new Commands();
        var result = await Upgrade(adapter, resolver, commands).UpgradeAsync(candidate, workspace.RootPath);
        Assert.That(result.Success, Is.False);
        Assert.That(commands.Candidates, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Upgrade_RejectsStaleCompletionWithoutDoctorOrRepair(bool apply) {
        using var workspace = new TestWorkspace();
        var candidate = Candidate("0.13.0");
        var resolver = new Resolver(candidate);
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), resolver);
        _ = Publish(adapter, workspace.RootPath, candidate);
        var pending = new TaskCompletionSource<SquadCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var commands = new Commands { Run = () => pending.Task };
        var service = Upgrade(adapter, resolver, commands);
        var operation = apply ? (Task)service.UpgradeAsync(candidate, workspace.RootPath) : service.DryRunAsync(candidate, workspace.RootPath);
        _ = Publish(adapter, workspace.RootPath, Candidate("2.0.0"));
        pending.SetResult(new SquadCommandResult(true, 0, "create team.md", "", "fake"));
        Assert.That(async () => await operation, Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(commands.Candidates.Count, Is.EqualTo(1));
        Assert.That(Directory.Exists(workspace.GetPath(".squad")), Is.False);
        Assert.That(async () => await service.UpgradeAsync(candidate, workspace.RootPath), Throws.TypeOf<SquadRuntimeChangedException>());
    }

    [Test]
    public async Task Upgrade_DoctorUsesCapturedExecutable_NotIndependentResolverSelection() {
        using var workspace = new TestWorkspace();
        var candidate = Candidate("0.13.0");
        var resolver = new Resolver(candidate);
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), resolver);
        _ = Publish(adapter, workspace.RootPath, candidate);
        var commands = new Commands();
        var service = Upgrade(adapter, resolver, commands);
        var result = await service.UpgradeAsync(candidate, workspace.RootPath);
        Assert.That(result.Success, Is.True);
        Assert.That(commands.Candidates, Is.EqualTo(new[] { candidate, candidate }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Models_NullBindingProvider_ReadOnlyDiscoveryAndMetadataRemainAvailable(bool refreshFirst) {
        var fetches = 0;
        var cliRefreshes = 0;
        var commands = new Commands();
        var service = new CliModelCatalogService(_ => {
            fetches++;
            return Task.FromResult<IReadOnlyList<CliModelMetadata>>([
                new CliModelMetadata("model", "chat", 1.25m, 2.5m, fetches == 1 ? "preview" : "ga", ["low", "high"])
            ]);
        }, refreshCatalogAsync: _ => {
            cliRefreshes++;
            return Task.CompletedTask;
        }) {
            RuntimeBindingProvider = () => null,
            RuntimeCommandRunner = commands
        };

        if (refreshFirst)
            await service.RefreshAsync();
        var metadata = await service.GetModelMetadataAsync("model", AiProviderType.Copilot);
        var cachedMetadata = await service.GetModelMetadataAsync("model", AiProviderType.Copilot);
        Assert.Multiple(() => {
            Assert.That(service.GetAllModelIds(), Is.EqualTo(new[] { "model" }));
            Assert.That(metadata, Is.Not.Null);
            Assert.That(metadata!.CliCategory, Is.EqualTo("chat"));
            Assert.That(metadata.InputPricePerMillionTokens, Is.EqualTo(1.25m));
            Assert.That(metadata.OutputPricePerMillionTokens, Is.EqualTo(2.5m));
            Assert.That(metadata.ReleaseStatus, Is.EqualTo("preview"));
            Assert.That(metadata.SupportedReasoningEfforts, Is.EqualTo(new[] { "low", "high" }));
            Assert.That(cachedMetadata, Is.SameAs(metadata));
            Assert.That(fetches, Is.EqualTo(1));
            Assert.That(cliRefreshes, Is.Zero);
            Assert.That(commands.Candidates, Is.Empty);
        });

        await service.RefreshAsync();
        var refreshedMetadata = await service.GetModelMetadataAsync("model", AiProviderType.Copilot);
        Assert.Multiple(() => {
            Assert.That(service.GetAllModelIds(), Is.EqualTo(new[] { "model" }));
            Assert.That(refreshedMetadata!.ReleaseStatus, Is.EqualTo("ga"));
            Assert.That(fetches, Is.EqualTo(2));
            Assert.That(cliRefreshes, Is.Zero);
            Assert.That(commands.Candidates, Is.Empty);
        });
    }

    [Test]
    public async Task Models_CacheIsInvalidatedWhenWorkspaceOpensAndCloses() {
        using var workspace = new TestWorkspace();
        var candidate = Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), new Resolver(candidate));
        var fetches = 0;
        var service = new CliModelCatalogService(_ => {
            fetches++;
            return Task.FromResult<IReadOnlyList<CliModelMetadata>>([
                new CliModelMetadata("model", "chat", fetches, 1, "ga", [])
            ]);
        }) { RuntimeBindingProvider = () => adapter.RuntimeBinding };

        var unbound = await service.GetModelMetadataAsync("model", AiProviderType.Copilot);
        _ = Publish(adapter, workspace.RootPath, candidate);
        Assert.That(service.GetAllModelIds(), Is.Empty);
        var bound = await service.GetModelMetadataAsync("model", AiProviderType.Copilot);
        _ = adapter.BeginRuntimeRefresh(null);
        Assert.That(service.GetAllModelIds(), Is.Empty);
        var closed = await service.GetModelMetadataAsync("model", AiProviderType.Copilot);

        Assert.Multiple(() => {
            Assert.That(unbound!.InputPricePerMillionTokens, Is.EqualTo(1));
            Assert.That(bound!.InputPricePerMillionTokens, Is.EqualTo(2));
            Assert.That(closed!.InputPricePerMillionTokens, Is.EqualTo(3));
            Assert.That(service.GetAllModelIds(), Is.EqualTo(new[] { "model" }));
            Assert.That(fetches, Is.EqualTo(3));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Models_RejectStaleFetchAndDoNotPublishOldCache(bool closeWorkspace) {
        using var workspace = new TestWorkspace();
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), new Resolver(Candidate("0.13.0")));
        _ = Publish(adapter, workspace.RootPath, Candidate("0.13.0"));
        var pending = new TaskCompletionSource<IReadOnlyList<CliModelMetadata>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new CliModelCatalogService(_ => pending.Task) {
            RuntimeBindingProvider = () => adapter.RuntimeBinding,
            RuntimeCommandRunner = new Commands()
        };
        var refresh = service.RefreshAsync();
        var queuedRefresh = service.RefreshAsync();
        if (closeWorkspace)
            _ = adapter.BeginRuntimeRefresh(null);
        else
            _ = Publish(adapter, workspace.RootPath, Candidate("2.0.0"));
        pending.SetResult([new CliModelMetadata("old", "chat", 1, 1, "ga", [])]);
        Assert.That(async () => await refresh, Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(async () => await queuedRefresh, Throws.TypeOf<SquadRuntimeChangedException>());
        Assert.That(service.GetAllModelIds(), Is.Empty);
    }

    [Test]
    public async Task Models_CachedReadIsInvalidatedBySelectionEvenWithinTtl() {
        using var workspace = new TestWorkspace();
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), new Resolver(Candidate("0.13.0")));
        _ = Publish(adapter, workspace.RootPath, Candidate("0.13.0"));
        var fetches = 0;
        var service = new CliModelCatalogService(_ => {
            fetches++;
            return Task.FromResult<IReadOnlyList<CliModelMetadata>>([new CliModelMetadata("model", "chat", 1, 1, "ga", [])]);
        }) { RuntimeBindingProvider = () => adapter.RuntimeBinding };
        _ = await service.GetModelMetadataAsync("model", AiProviderType.Copilot);
        _ = Publish(adapter, workspace.RootPath, Candidate("2.0.0"));
        Assert.That(service.GetAllModelIds(), Is.Empty);
        _ = await service.GetModelMetadataAsync("model", AiProviderType.Copilot);
        Assert.That(fetches, Is.EqualTo(2));
    }

    internal static ResolvedCliCandidate Candidate(string? version) => new(
        CliSelectionMode.CustomPath, CliInstallSource.Custom, CliRuntimeType.NativeExecutable,
        @"C:\offline\never-execute-squad.exe", null, version, true, CliCapabilityStatus.Unknown, null,
        new CliUpdateInstruction(null, false, null, null));

    internal static SquadRuntimeBinding Publish(SquadCliAdapter adapter, string workspace, ResolvedCliCandidate candidate) {
        var generation = adapter.BeginRuntimeRefresh(workspace);
        var state = new SquadInstallationStateService().GetState(workspace, candidate);
        Assert.That(adapter.TryPublishRuntime(generation, workspace, candidate, state), Is.True);
        return adapter.RuntimeBinding!;
    }

    private static WorkspaceUpgradeService Upgrade(SquadCliAdapter adapter, Resolver resolver, Commands commands) =>
        new(commands, new SquadInstallerService(commands, resolver), resolver, true, ["upgrade", "--preview"], "Not qualified.") {
            RuntimeBindingProvider = () => adapter.RuntimeBinding
        };

    internal sealed class Resolver(ResolvedCliCandidate candidate) : ISquadCliResolutionService {
        public Func<ResolvedCliCandidate, Task<ResolvedCliCandidate>> Probe { get; init; } = Task.FromResult;
        public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir) => Task.FromResult(candidate);
        public Task<ResolvedCliCandidate> ResolveWithModeAsync(CliSelectionMode mode, string workspaceDir) => Task.FromResult(candidate);
        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate input) => Probe(input);
    }

    private sealed class Commands : ISquadCommandRunner {
        public List<ResolvedCliCandidate> Candidates { get; } = [];
        public Func<Task<SquadCommandResult>> Run { get; init; } =
            () => Task.FromResult(new SquadCommandResult(true, 0, "", "", "fake"));
        public Task<SquadCommandResult> RunAsync(SquadCliCommandDefinition command, string activeDirectory) =>
            throw new AssertionException("Runtime-bound commands must use the captured candidate.");
        public Task<SquadCommandResult> RunAsync(ResolvedCliCandidate candidate, string activeDirectory,
            string displayName, IReadOnlyList<string> commandArguments) {
            Candidates.Add(candidate);
            return Run();
        }
    }
}
