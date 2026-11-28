namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadCliUpdateDiscoveryStateTests
{
    private static ResolvedCliCandidate Candidate => new(CliSelectionMode.WorkspaceLocal,
        CliInstallSource.WorkspaceNpm, CliRuntimeType.NodeScript, @"C:\node\node.exe",
        @"C:\workspace\node_modules\@bradygaster\squad-cli\dist\cli-entry.js", "0.12.0", true,
        CliCapabilityStatus.Supported, null, new(null, false, "Check explicitly", null));

    [Test]
    public async Task Adapter_PassiveRefreshDoesNotDiscover_AndPublishedIdentityInvalidatesRetainedTarget()
    {
        using var workspace = new TestWorkspace();
        var service = new DiscoveryService();
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), service);
        await adapter.ResolveSquadVersionAsync(workspace.RootPath);
        await adapter.CheckForSquadUpdateAsync();
        Assert.That(service.DiscoveryCalls, Is.Zero);
        await adapter.UpdateDiscovery.DiscoverAsync(adapter.LastResolvedCandidate!, service);
        await adapter.ResolveSquadVersionAsync(workspace.RootPath);
        Assert.That(adapter.LatestSquadVersion, Is.EqualTo("0.13.0"));
        Assert.That(adapter.UpdateDiscovery.HasUpdate(adapter.LastResolvedCandidate), Is.True);
        Assert.That(service.DiscoveryCalls, Is.EqualTo(1));
        service.Resolved = Candidate with { Version = "0.13.0" };
        await adapter.ResolveSquadVersionAsync(workspace.RootPath);
        Assert.That(adapter.LatestSquadVersion, Is.Null);
        Assert.That(adapter.UpdateDiscovery.HasUpdate(adapter.LastResolvedCandidate), Is.False);
        service.Resolved = Candidate;
        await adapter.ResolveSquadVersionAsync(workspace.RootPath);
        Assert.That(adapter.LatestSquadVersion, Is.Null);
    }

    [Test]
    public async Task ExplicitDiscovery_RetainsBadgeAndMenuActionAcrossOrdinaryResolution()
    {
        var state = new SquadCliUpdateDiscoveryState();
        var service = new DiscoveryService();
        var candidate = Candidate;
        Assert.That(state.HasUpdate(candidate), Is.False);
        var discovered = await state.DiscoverAsync(candidate, service);
        Assert.That(state.HasUpdate(candidate), Is.True);
        Assert.That(discovered.UpdateInstruction.TargetVersion, Is.EqualTo("0.13.0"));
        for (var reopen = 0; reopen < 3; reopen++)
        {
            var resolved = await service.ResolveAsync("workspace");
            Assert.That(resolved.UpdateInstruction.TargetVersion, Is.Null);
            Assert.That(state.Apply(resolved)!.UpdateInstruction, Is.EqualTo(discovered.UpdateInstruction));
            Assert.That(state.HasUpdate(resolved), Is.True);
        }
        Assert.That(service.DiscoveryCalls, Is.EqualTo(1));
    }

    [TestCase("source")]
    [TestCase("executable")]
    [TestCase("entry")]
    [TestCase("version")]
    [TestCase("unavailable")]
    [TestCase("missing")]
    public async Task IdentityChange_InvalidatesBadgeAndCannotResurrectOldResult(string change)
    {
        var state = new SquadCliUpdateDiscoveryState();
        await state.DiscoverAsync(Candidate, new DiscoveryService());
        var next = change switch
        {
            "source" => Candidate with { DetectedSource = CliInstallSource.GlobalNpm },
            "executable" => Candidate with { ExecutablePath = @"C:\other\node.exe" },
            "entry" => Candidate with { EntryScriptPath = @"C:\other\cli-entry.js" },
            "version" => Candidate with { Version = "0.12.1-preview.1" },
            "unavailable" => Candidate with { IsAvailable = false },
            _ => null
        };
        Assert.That(state.HasUpdate(next), Is.False);
        Assert.That(state.HasUpdate(Candidate), Is.False);
    }

    [Test]
    public async Task NoTarget_IsRetainedForMenuReuseWithoutBadge()
    {
        var state = new SquadCliUpdateDiscoveryState();
        var service = new DiscoveryService { Instruction = new(null, false, "No verified target", null) };
        await state.DiscoverAsync(Candidate, service);
        Assert.That(state.Apply(Candidate)!.UpdateInstruction.DisplayMessage, Is.EqualTo("No verified target"));
        Assert.That(state.HasUpdate(Candidate), Is.False);
        Assert.That(service.DiscoveryCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task InFlightDiscovery_CannotPublishAfterIdentityChangesAndReturns()
    {
        var pending = new TaskCompletionSource<ResolvedCliCandidate>();
        var state = new SquadCliUpdateDiscoveryState();
        var service = new DiscoveryService { Pending = pending.Task };
        var discovery = state.DiscoverAsync(Candidate, service);
        state.Apply(Candidate with { Version = "0.13.0" });
        state.Apply(Candidate);
        pending.SetResult(Candidate with { UpdateInstruction = service.Instruction });
        await discovery;
        Assert.That(state.HasUpdate(Candidate), Is.False);
    }

    [Test]
    public async Task SupersededGlobalResolution_DoesNotDiscoverOrClearCurrentRuntimeUpdate()
    {
        using var workspace = new TestWorkspace();
        var service = new DiscoveryService();
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), service);
        await adapter.ResolveSquadVersionAsync(workspace.RootPath);
        var runtimeA = adapter.RuntimeBinding!;
        var pendingGlobal = new TaskCompletionSource<ResolvedCliCandidate?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleService = new DiscoveryService();
        var stateApplications = 0;
        var checkA = SquadCliUpdateDiscoveryState.ResolveGlobalAndDiscoverIfCurrentAsync(
            runtimeA, () => pendingGlobal.Task, () => adapter.RuntimeBinding,
            async _ =>
            {
                stateApplications++;
                var candidate = adapter.UpdateDiscovery.Apply(runtimeA.Candidate)!;
                await adapter.UpdateDiscovery.DiscoverAsync(candidate, staleService);
            }, () => Task.CompletedTask);
        Assert.That(checkA.IsCompleted, Is.False);

        service.Resolved = Candidate with { Version = "0.12.1" };
        await adapter.ResolveSquadVersionAsync(workspace.RootPath);
        var runtimeB = adapter.RuntimeBinding!;
        var discoveredB = await adapter.UpdateDiscovery.DiscoverAsync(runtimeB.Candidate, service);
        Assert.That(adapter.UpdateDiscovery.HasUpdate(runtimeB.Candidate), Is.True);
        Assert.That(discoveredB.UpdateInstruction.UpdateCommand, Is.Not.Null.And.Not.Empty);

        pendingGlobal.SetResult(null);
        var applied = await checkA;

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(stateApplications, Is.Zero);
            Assert.That(staleService.DiscoveryCalls, Is.Zero, "A must never enter discovery after B is published.");
            Assert.That(adapter.RuntimeBinding, Is.SameAs(runtimeB));
            Assert.That(adapter.UpdateDiscovery.HasUpdate(runtimeB.Candidate), Is.True, "B's badge must remain visible.");
            Assert.That(adapter.UpdateDiscovery.Apply(runtimeB.Candidate)!.UpdateInstruction,
                Is.EqualTo(discoveredB.UpdateInstruction), "B's reusable update instruction must remain intact.");
            Assert.That(adapter.LatestSquadVersion, Is.EqualTo("0.13.0"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SupersededSelectedDiscovery_DoesNotStartGlobalDiscoveryOrClearCurrentGlobalUpdate(bool globalDiscoveryPending)
    {
        using var workspace = new TestWorkspace();
        var service = new DiscoveryService();
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), service);
        await adapter.ResolveSquadVersionAsync(workspace.RootPath);
        var runtimeA = adapter.RuntimeBinding!;
        var globalA = Candidate with { DetectedSource = CliInstallSource.GlobalNpm };
        var globalState = new SquadCliUpdateDiscoveryState();
        var pendingSelected = new TaskCompletionSource<ResolvedCliCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var selectedServiceA = new DiscoveryService { Pending = pendingSelected.Task };
        var globalServiceA = new DiscoveryService();
        ResolvedCliCandidate? capturedGlobal = null;
        var checkA = SquadCliUpdateDiscoveryState.ResolveGlobalAndDiscoverIfCurrentAsync(
            runtimeA, () => Task.FromResult<ResolvedCliCandidate?>(globalA), () => adapter.RuntimeBinding,
            async resolvedGlobal =>
            {
                var selected = adapter.UpdateDiscovery.Apply(runtimeA.Candidate)!;
                capturedGlobal = globalState.Apply(resolvedGlobal);
                await adapter.UpdateDiscovery.DiscoverAsync(selected, selectedServiceA);
            },
            async () => await globalState.DiscoverAsync(capturedGlobal!, globalServiceA));
        Assert.That(selectedServiceA.DiscoveryCalls, Is.EqualTo(1));
        Assert.That(checkA.IsCompleted, Is.False);

        service.Resolved = Candidate with { Version = "0.12.1" };
        await adapter.ResolveSquadVersionAsync(workspace.RootPath);
        var runtimeB = adapter.RuntimeBinding!;
        var globalB = globalA with { Version = "0.12.1" };
        var pendingGlobalB = new TaskCompletionSource<ResolvedCliCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var globalServiceB = new DiscoveryService { Pending = globalDiscoveryPending ? pendingGlobalB.Task : null };
        var discoveryB = globalState.DiscoverAsync(globalState.Apply(globalB)!, globalServiceB);
        if (globalDiscoveryPending)
            Assert.That(discoveryB.IsCompleted, Is.False);
        else
            await discoveryB;

        pendingSelected.SetResult(runtimeA.Candidate with { UpdateInstruction = selectedServiceA.Instruction });
        var applied = await checkA;
        if (globalDiscoveryPending)
            pendingGlobalB.SetResult(globalB with { UpdateInstruction = globalServiceB.Instruction });
        var discoveredB = await discoveryB;

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False, "A must not open its menu after B is published.");
            Assert.That(globalServiceA.DiscoveryCalls, Is.Zero, "A must not start global discovery after selected discovery resumes.");
            Assert.That(adapter.RuntimeBinding, Is.SameAs(runtimeB));
            Assert.That(discoveredB.UpdateInstruction, Is.EqualTo(globalServiceB.Instruction));
            Assert.That(globalState.Apply(globalB)!.UpdateInstruction, Is.EqualTo(globalServiceB.Instruction),
                "B's reusable global update instruction must survive A resuming.");
            Assert.That(globalState.HasUpdate(globalB), Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CurrentGlobalResolution_AppliesAndDiscoversAfterResolution(bool hasRuntime)
    {
        using var workspace = new TestWorkspace();
        var service = new DiscoveryService();
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath), service);
        if (hasRuntime)
            await adapter.ResolveSquadVersionAsync(workspace.RootPath);
        var runtime = adapter.RuntimeBinding;
        var pendingGlobal = new TaskCompletionSource<ResolvedCliCandidate?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var global = Candidate with { DetectedSource = CliInstallSource.GlobalNpm };
        var globalState = new SquadCliUpdateDiscoveryState();
        var check = SquadCliUpdateDiscoveryState.ResolveGlobalAndDiscoverIfCurrentAsync(
            runtime, () => pendingGlobal.Task, () => adapter.RuntimeBinding,
            resolvedGlobal =>
            {
                Assert.That(resolvedGlobal, Is.SameAs(global));
                globalState.Apply(resolvedGlobal);
                return Task.CompletedTask;
            },
            async () => await globalState.DiscoverAsync(global, service));
        Assert.That(service.DiscoveryCalls, Is.Zero);
        pendingGlobal.SetResult(global);

        Assert.That(await check, Is.True);
        Assert.That(service.DiscoveryCalls, Is.EqualTo(1));
        Assert.That(globalState.HasUpdate(global), Is.True);
    }

    private sealed class DiscoveryService : ISquadCliResolutionService
    {
        public int DiscoveryCalls { get; private set; }
        public CliUpdateInstruction Instruction { get; init; } = new(
            "npm install --save-dev --save-exact @bradygaster/squad-cli@0.13.0", true, null, "0.13.0");
        public Task<ResolvedCliCandidate>? Pending { get; init; }
        public ResolvedCliCandidate Resolved { get; set; } = Candidate;
        public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir) => Task.FromResult(Resolved);
        public Task<ResolvedCliCandidate> ResolveWithModeAsync(CliSelectionMode mode, string workspaceDir) => Task.FromResult(Resolved);
        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate candidate) => Task.FromResult(candidate);
        public Task<ResolvedCliCandidate> DiscoverUpdateAsync(ResolvedCliCandidate candidate)
        {
            DiscoveryCalls++;
            return Pending ?? Task.FromResult(candidate with { UpdateInstruction = Instruction });
        }
    }
}
