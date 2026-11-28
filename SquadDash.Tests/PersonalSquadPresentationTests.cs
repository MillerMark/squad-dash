namespace SquadDash.Tests;

[TestFixture]
internal sealed class PersonalSquadPresentationTests {
    [TestCase("0.12.0", true)]
    [TestCase("0.13.4", true)]
    [TestCase("1.0.0", true)]
    [TestCase("1.9.0-preview.1", true)]
    [TestCase("2.0.0", false)]
    [TestCase("2.1.0-preview.1", false)]
    [TestCase("3.0.0", false)]
    [TestCase("0.11.0", false)]
    [TestCase(null, false)]
    [TestCase("unknown", false)]
    public void Availability_UsesSelectedRuntimeAssessment(string? version, bool expected) {
        var runtime = Binding(version);
        Assert.That(PersonalSquadPresentation.IsAvailable(runtime), Is.EqualTo(expected));
        if (!expected)
            Assert.That(PersonalSquadPresentation.UnavailableReason(runtime), Does.Contain("unsupported"));
    }

    [Test]
    public void Availability_MissingStaleUnavailableAndFailedProbeAreExcluded() {
        var legacy = Binding("0.13.0");
        var failed = legacy.Candidate with { ProbeError = "probe failed" };
        var unavailable = legacy.Candidate with { IsAvailable = false };
        foreach (var runtime in new SquadRuntimeBinding?[] {
            null, legacy with { IsCurrent = () => false },
            legacy with { Assessment = SquadRuntimeCompatibility.Assess(failed) },
            legacy with { Assessment = SquadRuntimeCompatibility.Assess(unavailable) }
        }) {
            Assert.That(PersonalSquadPresentation.IsAvailable(runtime), Is.False);
            Assert.That(PersonalSquadPresentation.UnavailableReason(runtime), Is.Not.Null.And.Not.Empty);
        }
    }

    [Test]
    public void SourceSwitch_RefreshesAvailabilityWithoutDeletingStoredPersonalState() {
        using var workspace = new TestWorkspace();
        var config = workspace.GetPath(Path.Combine("personal-squad", "config.json"));
        var charter = workspace.GetPath(Path.Combine("personal-squad", "agents", "helper", "charter.md"));
        workspace.CreateFile(Path.Combine("personal-squad", "config.json"), """{"model":"keep"}""");
        workspace.CreateFile(Path.Combine("personal-squad", "agents", "helper", "charter.md"), "Keep this agent");
        var legacy = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(legacy));
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath, legacy);
        Assert.That(PersonalSquadPresentation.IsAvailable(adapter.RuntimeBinding), Is.True);

        adapter.BeginRuntimeRefresh(workspace.RootPath);
        Assert.That(PersonalSquadPresentation.IsAvailable(adapter.RuntimeBinding), Is.False,
            "Hide immediately while selection is unresolved, not just after the probe.");

        foreach (var version in new string?[] { "2.0.0", null, "1.0.0" }) {
            var selected = legacy with { Version = version, SelectionMode = CliSelectionMode.GlobalNpm,
                DetectedSource = CliInstallSource.GlobalNpm, ExecutablePath = @"C:\global\squad.cmd" };
            SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath, selected);
            Assert.That(PersonalSquadPresentation.IsAvailable(adapter.RuntimeBinding), Is.EqualTo(version == "1.0.0"));
        }
        Assert.That(File.ReadAllText(config), Is.EqualTo("""{"model":"keep"}"""));
        Assert.That(File.ReadAllText(charter), Is.EqualTo("Keep this agent"));
    }

    [TestCase("personal_agents_listed")]
    [TestCase("personal_init_done")]
    public void LateSuccess_AfterDispatcherQueuingBecomesExplicitError(string type) {
        using var workspace = new TestWorkspace();
        var legacy = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var adapter = new SquadCliAdapter(new WorkspacePathsProvider(workspace.RootPath),
            new SquadRuntimeCapabilityConsistencyTests.Resolver(legacy));
        var submitted = SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath, legacy);
        var queued = new SquadSdkEvent { Type = type, RequestId = "queued", RuntimeBinding = submitted,
            PersonalInitialized = false };
        Assert.That(PersonalSquadPresentation.ForCurrentRuntime(queued, adapter.RuntimeBinding), Is.SameAs(queued));
        // Even switching back to another supported source cannot publish the old response.
        var replacement = legacy with { SelectionMode = CliSelectionMode.GlobalNpm };
        SquadRuntimeCapabilityConsistencyTests.Publish(adapter, workspace.RootPath, replacement);
        var presented = PersonalSquadPresentation.ForCurrentRuntime(queued, adapter.RuntimeBinding);
        Assert.Multiple(() => {
            Assert.That(presented.Type, Is.EqualTo("personal_error"));
            Assert.That(presented.Message, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            Assert.That(presented.RequestId, Is.EqualTo("queued"));
            Assert.That(presented.PersonalInitialized, Is.Null);
        });
    }

    [TestCase("personal_agents_listed", "2.0.0")]
    [TestCase("personal_init_done", "2.0.0")]
    [TestCase("personal_agents_listed", null)]
    [TestCase("personal_init_done", "unknown")]
    public void UnsupportedSuccess_CannotPublishInitializationGuidance(string type, string? version) {
        var runtime = Binding(version);
        var result = PersonalSquadPresentation.ForCurrentRuntime(
            new SquadSdkEvent { Type = type, RuntimeBinding = runtime, PersonalInitialized = false }, runtime);
        Assert.That(result.Type, Is.EqualTo("personal_error"));
        Assert.That(result.Message, Does.Contain("unsupported").And.Not.Contain("Initialize"));
    }

    [TestCase("personal_agents_listed")]
    [TestCase("personal_init_done")]
    public void UnboundSuccess_CannotPublishGuidanceOrSuccess(string type) {
        var result = PersonalSquadPresentation.ForCurrentRuntime(new SquadSdkEvent { Type = type }, Binding("0.13.0"));
        Assert.That(result.Type, Is.EqualTo("personal_error"));
        Assert.That(result.Message, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
    }

    [TestCase("0.13.0")]
    [TestCase("2.0.0")]
    public void Failure_PreservesBridgeReasonWithoutFabricatingSuccess(string version) {
        var failure = new SquadSdkEvent { Type = "personal_error", Message = "Access denied creating personal config." };
        var result = PersonalSquadPresentation.ForCurrentRuntime(failure, Binding(version));
        Assert.That(result, Is.SameAs(failure));
        Assert.That(result.Message, Does.Not.Contain("Initialize"));
    }

    private static SquadRuntimeBinding Binding(string? version) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate(version);
        return new(@"C:\workspace", 1, candidate, SquadRuntimeCompatibility.Assess(candidate),
            new SquadWorkspaceMutationSafety(false, "legacy"), () => true);
    }
}
