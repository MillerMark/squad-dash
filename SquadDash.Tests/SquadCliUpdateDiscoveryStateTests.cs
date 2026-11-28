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
