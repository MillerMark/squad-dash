namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspaceIssueFactoryTests {
    [Test]
    public void CreateStartupIssue_TwoXAcquiredOnly_RemainsExplicitAfterRefresh() {
        using var workspace = new TestWorkspace();
        var candidate = new ResolvedCliCandidate(
            CliSelectionMode.WorkspaceLocal, CliInstallSource.WorkspaceNpm, CliRuntimeType.NodeScript,
            @"C:\qualification\node.exe", @"C:\qualification\cli-entry.js", "2.0.0", true,
            CliCapabilityStatus.Supported, null, new CliUpdateInstruction(null, false, null, null));
        var service = new SquadInstallationStateService();
        for (var refresh = 0; refresh < 2; refresh++) {
            var state = service.GetState(workspace.RootPath, candidate);
            var issue = WorkspaceIssueFactory.CreateStartupIssue(state);
            Assert.That(issue, Is.Not.Null);
            Assume.That(issue!.Title, Does.Not.Contain("Node.js").And.Not.Contain("PowerShell"));
            Assert.Multiple(() => {
                Assert.That(issue.Title, Does.Contain("workspace initialization unavailable"));
                Assert.That(issue.Message, Does.Contain("No init command was run"));
                Assert.That(issue.ShowInstallButton, Is.False);
                Assert.That(issue.ShowDoctorButton, Is.False);
                Assert.That(state.IsSquadInstalledForActiveDirectory, Is.False);
                Assert.That(Directory.Exists(workspace.GetPath(".squad")), Is.False);
            });
        }
    }

    // ── CreateSimulatedRuntimeErrorMessage ─────────────────────────────────

    [Test]
    public void CreateSimulatedRuntimeErrorMessage_CopilotAuthRequired_ContainsAuthKeyword() {
        var message = WorkspaceIssueFactory.CreateSimulatedRuntimeErrorMessage(
            DeveloperRuntimeIssueSimulation.CopilotAuthRequired);

        Assert.That(message, Does.Contain("Session was not created with authentication info"));
    }

    [Test]
    public void CreateSimulatedRuntimeErrorMessage_BundledSdkRepair_ContainsParsingKeyword() {
        var message = WorkspaceIssueFactory.CreateSimulatedRuntimeErrorMessage(
            DeveloperRuntimeIssueSimulation.BundledSdkRepair);

        Assert.That(message, Does.Contain("Error parsing:"));
    }

    [Test]
    public void CreateSimulatedRuntimeErrorMessage_BuildTempFiles_ContainsAccessDeniedKeywords() {
        var message = WorkspaceIssueFactory.CreateSimulatedRuntimeErrorMessage(
            DeveloperRuntimeIssueSimulation.BuildTempFiles);

        Assert.Multiple(() => {
            Assert.That(message, Does.Contain("Access to the path"));
            Assert.That(message, Does.Contain(".tmp"));
        });
    }

    [Test]
    public void CreateSimulatedRuntimeErrorMessage_GenericRuntimeFailure_IsNotNullOrEmpty() {
        var message = WorkspaceIssueFactory.CreateSimulatedRuntimeErrorMessage(
            DeveloperRuntimeIssueSimulation.GenericRuntimeFailure);

        Assert.That(message, Is.Not.Null.And.Not.Empty);
    }

    // ── CreateRuntimeIssue ─────────────────────────────────────────────────

    [Test]
    public void CreateRuntimeIssue_WhenAuthError_DoesNotClaimSignInIsDefinitelyMissing() {
        const string errorMessage =
            "Execution failed: Error: Session was not created with authentication info or custom provider";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.Multiple(() =>
        {
            Assert.That(issue.Title, Does.Contain("authentication could not be confirmed"));
            Assert.That(issue.DetailText, Does.Contain("automatically"));
            Assert.That(issue.DetailText, Does.Not.Contain("restart SquadDash").IgnoreCase);
        });
    }

    [Test]
    public void CreateRuntimeIssue_WhenAuthError_HasCopilotDocsLink() {
        const string errorMessage =
            "Error: Session was not created with authentication info or custom provider";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.That(issue.PrimaryLink, Is.Not.Null);
        Assert.That(issue.PrimaryLink!.Url, Does.Contain("docs.github.com/copilot"));
    }

    [Test]
    public void CreateRuntimeIssue_WhenAuthError_ExplainsSeparateCopilotCredentialAndDirectLogin()
    {
        const string errorMessage =
            "Error: Session was not created with authentication info or custom provider";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.Multiple(() =>
        {
            Assert.That(issue.HelpWindowContent, Does.Contain("gh auth status"));
            Assert.That(issue.HelpWindowContent, Does.Contain("does not necessarily mean"));
            Assert.That(issue.HelpWindowContent, Does.Contain("copilot.cmd login"));
            Assert.That(issue.HelpWindowContent, Does.Not.Contain("run /login"));
            Assert.That(issue.HelpWindowContent, Does.Contain("Retry Validation"));
            Assert.That(issue.HelpWindowContent, Does.Contain("No application restart is required"));
        });
    }

    [Test]
    public void CreateRuntimeIssue_WhenCopilotAuthLookupHasServiceFailure_DoesNotRequestSignInOrRestart()
    {
        const string errorMessage =
            "GitHub Copilot authentication lookup failed with HTTP 503. GitHub could not complete credential verification.";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.Multiple(() =>
        {
            Assert.That(issue.Title, Does.Contain("temporarily unavailable"));
            Assert.That(issue.DetailText, Does.Contain("Retry Validation"));
            Assert.That(issue.DetailText, Does.Contain("do not need to sign in again").IgnoreCase);
            Assert.That(issue.DetailText, Does.Contain("restart SquadDash").IgnoreCase);
            Assert.That(issue.Action, Is.Null);
        });
    }

    [Test]
    public void CreateRuntimeIssue_WhenWorkspaceCopilotExists_OffersDirectSignInAction()
    {
        var root = Path.Combine(Path.GetTempPath(), "squaddash-copilot-login-" + Guid.NewGuid().ToString("N"));
        var shim = Path.Combine(root, "node_modules", ".bin", "copilot.cmd");
        Directory.CreateDirectory(Path.GetDirectoryName(shim)!);
        File.WriteAllText(shim, "@echo off");
        try
        {
            var installation = new SquadInstallationState(
                root,
                Path.Combine(root, ".squad"),
                Path.Combine(root, ".squad", "team.md"),
                Path.Combine(root, "package.json"),
                Path.Combine(root, "node_modules", ".bin", "squad.cmd"),
                true, true, true, true);

            var issue = WorkspaceIssueFactory.CreateRuntimeIssue(
                "Session was not created with authentication info or custom provider",
                installation);

            Assert.Multiple(() =>
            {
                Assert.That(issue.Action, Is.Not.Null);
                Assert.That(issue.Action!.Label, Is.EqualTo("Sign in to Copilot"));
                Assert.That(issue.Action.Kind, Is.EqualTo(WorkspaceIssueActionKind.LaunchPowerShellCommand));
                Assert.That(issue.Action.Argument, Does.Contain("copilot.cmd' login"));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void CreateRuntimeIssue_WhenBuildLockError_ReturnsBuildTempFilesTitle() {
        const string errorMessage =
            @"Access to the path 'C:\Source\SquadUI\SquadDash\obj\Debug\net10.0-windows\SquadDash.tmp' is denied.";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.That(issue.Title, Does.Contain("Build couldn't update temp files"));
    }

    [Test]
    public void CreateRuntimeIssue_WhenBuildLockError_ProvidesRunBuildAction() {
        const string errorMessage =
            @"Access to the path 'C:\Source\SquadUI\SquadDash\obj\Debug\net10.0-windows\SquadDash.tmp' is denied.";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.That(issue.Action, Is.Not.Null);
        Assert.That(issue.Action!.Kind, Is.EqualTo(WorkspaceIssueActionKind.LaunchPowerShellCommand));
    }

    [Test]
    public void CreateRuntimeIssue_WhenErrorParsingKeyword_ReturnsBundledSdkRepairTitle() {
        const string errorMessage = "Error parsing: C:\\Source\\SquadUI\\Squad.SDK\\node_modules\\package.json";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.That(issue.Title, Does.Contain("bundled Squad SDK needs repair"));
    }

    [Test]
    public void CreateRuntimeIssue_WhenVscodeJsonrpcKeyword_ReturnsBundledSdkRepairTitle() {
        const string errorMessage = "node:internal/modules vscode-jsonrpc failed to initialize";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.That(issue.Title, Does.Contain("bundled Squad SDK needs repair"));
    }

    [Test]
    public void CreateRuntimeIssue_WhenDependenciesNotFound_ReturnsBundledSdkMissingTitle() {
        const string errorMessage = "Required dependencies were not found under the SDK directory.";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.That(issue.Title, Does.Contain("Bundled Squad SDK files are missing or damaged"));
    }

    [Test]
    public void CreateRuntimeIssue_WhenCompatibilityRepairFailed_ReturnsBundledSdkMissingTitle() {
        const string errorMessage = "compatibility repair failed: missing native binaries";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.That(issue.Title, Does.Contain("Bundled Squad SDK files are missing or damaged"));
    }

    [Test]
    public void CreateRuntimeIssue_WhenGenericError_ReturnsGenericFailureTitle() {
        const string errorMessage = "The Squad SDK process exited before the prompt completed.";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.That(issue.Title, Does.Contain("Squad couldn't finish that prompt"));
    }

    [Test]
    public void CreateRuntimeIssue_WhenSessionIdleTimesOut_ShowsExactRecoverableCause() {
        const string errorMessage = "Timeout after 3600000ms waiting for session.idle";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.Multiple(() => {
            Assert.That(issue.Title, Is.EqualTo("Provider request timed out"));
            Assert.That(issue.Message, Does.Contain("allowed time"));
            Assert.That(issue.Message, Does.Contain("does not indicate token or budget exhaustion"));
            Assert.That(issue.DetailText, Does.Contain("preserve partial edits"));
            Assert.That(issue.HelpWindowContent, Does.Contain(errorMessage));
            Assert.That(issue.HelpWindowContent, Does.Contain("same request"));
        });
    }

    [Test]
    public void CreateRuntimeIssue_WhenNullErrorMessage_ReturnsGenericFailureTitle() {
        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(null!, null);

        Assert.That(issue.Title, Does.Contain("Squad couldn't finish that prompt"));
    }

    [Test]
    public void CreateRuntimeIssue_WhenModelUnavailableError_ReturnsModelUnavailableTitle() {
        const string errorMessage = "Request session.create failed with message: Model \"claude-sonnet-4.6\" is not available.";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.That(issue.Title, Does.Contain("model is not available"));
    }

    [Test]
    public void CreateRuntimeIssue_WhenModelUnavailableError_ProvidesSwitchModelAction() {
        const string errorMessage = "Request session.create failed with message: Model \"claude-sonnet-4.6\" is not available.";

        var issue = WorkspaceIssueFactory.CreateRuntimeIssue(errorMessage, null);

        Assert.That(issue.Action, Is.Not.Null);
        Assert.That(issue.Action!.Kind, Is.EqualTo(WorkspaceIssueActionKind.SwitchModelToAuto));
        Assert.That(issue.Action!.Label, Does.Contain("Switch Model to Auto"));
    }

    [Test]
    public void CreateRuntimeIssue_AlwaysReturnsNonNullPresentation() {
        var issue = WorkspaceIssueFactory.CreateRuntimeIssue("some error", null);

        Assert.That(issue, Is.Not.Null);
    }

    // ── CreateSimulatedRuntimeIssue ────────────────────────────────────────

    [Test]
    public void CreateSimulatedRuntimeIssue_PrependsPreviewToTitle() {
        var issue = WorkspaceIssueFactory.CreateSimulatedRuntimeIssue(
            DeveloperRuntimeIssueSimulation.GenericRuntimeFailure,
            null);

        Assert.That(issue.Title, Does.StartWith("Preview:"));
    }

    [Test]
    public void CreateSimulatedRuntimeIssue_DisablesInstallAndDoctorButtons() {
        var issue = WorkspaceIssueFactory.CreateSimulatedRuntimeIssue(
            DeveloperRuntimeIssueSimulation.CopilotAuthRequired,
            null);

        Assert.Multiple(() => {
            Assert.That(issue.ShowInstallButton, Is.False);
            Assert.That(issue.ShowDoctorButton, Is.False);
        });
    }

    // ── CreateStartupIssue (simulated) ─────────────────────────────────────

    [Test]
    public void CreateStartupIssue_WithSquadNotInstalledSimulation_ReturnsInstallIssue() {
        var issue = WorkspaceIssueFactory.CreateStartupIssue(
            null,
            DeveloperStartupIssueSimulation.SquadNotInstalled);

        Assert.That(issue, Is.Not.Null);
        Assert.That(issue!.Title, Does.Contain("Squad isn't installed"));
        Assert.That(issue.ShowInstallButton, Is.True);
    }

    [Test]
    public void CreateStartupIssue_WithPartialInstallSimulation_ReturnsFinishInstallIssue() {
        var issue = WorkspaceIssueFactory.CreateStartupIssue(
            null,
            DeveloperStartupIssueSimulation.PartialSquadInstall);

        Assert.That(issue, Is.Not.Null);
        Assert.That(issue!.Title, Does.Contain("Finish installing Squad"));
        Assert.That(issue.ShowInstallButton, Is.True);
    }

    [Test]
    public void CreateStartupIssue_WithMissingNodeToolingSimulation_ReturnsMissingToolingIssue() {
        var issue = WorkspaceIssueFactory.CreateStartupIssue(
            null,
            DeveloperStartupIssueSimulation.MissingNodeTooling);

        Assert.That(issue, Is.Not.Null);
        Assert.That(issue!.Title, Does.Contain("Node.js tooling is missing"));
        Assert.That(issue.PrimaryLink, Is.Not.Null);
        Assert.That(issue.PrimaryLink!.Url, Does.Contain("nodejs.org"));
    }

    [Test]
    public void CreateStartupIssue_WithSimulation_DetailTextContainsSimulationNotice() {
        var issue = WorkspaceIssueFactory.CreateStartupIssue(
            null,
            DeveloperStartupIssueSimulation.SquadNotInstalled);

        Assert.That(issue!.DetailText, Does.Contain("Developer simulation is active."));
    }

    // ── CreateStartupIssue (real, with explicit installationState) ─────────

    [Test]
    public void CreateStartupIssue_WhenOnlyCastingIsProtected_ExplainsScopeWithoutPromisingRepair() {
        using var workspace = new TestWorkspace();
        var state = new SquadInstallationState(
            ActiveDirectory: workspace.RootPath,
            SquadFolderPath: workspace.GetPath(".squad"),
            TeamFilePath: workspace.GetPath(".squad", "team.md"),
            PackageJsonPath: workspace.GetPath("package.json"),
            LocalSquadCommandPath: workspace.GetPath("global", "squad.cmd"),
            IsWorkspaceInitialized: true,
            HasPackageManifest: false,
            HasLocalCliCommand: true,
            IsSquadInstalledForActiveDirectory: false,
            SquadResolutionReason: "Found .squad in repository tree",
            MutationSafety: new SquadWorkspaceMutationSafety(
                true,
                "Casting state contains managed or unqualified metadata. Casting writes are blocked; inspect state without repairing it."));

        var issue = WorkspaceIssueFactory.CreateStartupIssue(state);

        Assert.Multiple(() => {
            Assert.That(issue, Is.Not.Null);
            Assert.That(issue!.Title, Is.EqualTo("Squad casting changes are disabled"));
            Assert.That(issue.Message, Does.StartWith("Casting state contains"));
            Assert.That(issue.Message, Does.Not.Contain("Found .squad"));
            Assert.That(issue.DetailText, Does.Contain("Normal prompts"));
            Assert.That(issue.DetailText, Does.Contain("Opening changed no files"));
            Assert.That(issue.DetailText, Does.Not.Contain("compatible repair"));
            Assert.That(issue.HelpButtonLabel, Is.EqualTo("View Details"));
            Assert.That(issue.Action, Is.Null);
            Assert.That(issue.ShowInstallButton, Is.False);
        });
    }

    [Test]
    public void CreateStartupIssue_WhenWorkspaceConfigIsInvalid_StatesThatNoAutomaticRepairExists() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "config.json"), "{");
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Inspect only");
        var state = new SquadInstallationStateService().GetState(
            workspace.RootPath,
            CreateAvailableCandidate(workspace.GetPath("global", "squad.cmd")));

        var issue = WorkspaceIssueFactory.CreateStartupIssue(state);

        Assert.Multiple(() => {
            Assert.That(issue, Is.Not.Null);
            Assert.That(issue!.Title, Is.EqualTo("Squad workspace state is read-only"));
            Assert.That(issue.Message, Does.Contain("Malformed"));
            Assert.That(issue.DetailText, Does.Contain("No automatic repair is available"));
            Assert.That(issue.DetailText, Does.Not.Contain("compatible repair"));
            Assert.That(issue.HelpButtonLabel, Is.EqualTo("View Details"));
            Assert.That(issue.Action, Is.Null);
        });
    }

    [Test]
    public void CreateStartupIssue_WhenFullyInstalled_ReturnsNullWhenToolsPresent() {
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.GetPath(".squad"));
        workspace.CreateFile(Path.Combine(".squad", "team.md"));
        workspace.CreateFile(Path.Combine("node_modules", ".bin", "squad.cmd"));

        var service = new SquadInstallationStateService();
        var state = service.GetState(
            workspace.RootPath,
            CreateAvailableCandidate(
                "node",
                workspace.GetPath(SquadCliCommands.LocalCliEntryPath)));

        // This test only validates the non-simulated path when Squad is fully installed.
        // GetMissingTools() checks PATH for node/npm/npx; skip if those are absent.
        Assume.That(state.IsSquadInstalledForActiveDirectory, Is.True);

        // If node tools are present on PATH, a fully-installed workspace returns null.
        // If node tools are absent the method returns a missing-tools issue instead;
        // that branch is covered by the simulated tests above.
        var issue = WorkspaceIssueFactory.CreateStartupIssue(state);

        Assert.That(issue is null || issue.Title.Contains("Node.js"), Is.True);
    }

    [Test]
    public void CreateStartupIssue_WhenCliEntryExistsWithoutBinShim_DoesNotShowInstallIssue() {
        using var workspace = new TestWorkspace();
        var globalSquadRoot = workspace.GetPath("appdata", "squad");
        Directory.CreateDirectory(globalSquadRoot);
        workspace.CreateFile(Path.Combine(".squad", "config.json"),
            $$"""
              {
                "version": 1,
                "teamRoot": "{{globalSquadRoot.Replace("\\", "\\\\")}}"
              }
              """);
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Team");
        workspace.CreateFile(SquadCliCommands.LocalCliEntryPath, "console.log('squad');");

        var service = new SquadInstallationStateService();
        var state = service.GetState(
            workspace.RootPath,
            CreateAvailableCandidate(workspace.GetPath("node_modules", ".bin", "squad.cmd")));

        Assume.That(state.IsSquadInstalledForActiveDirectory, Is.True);

        var issue = WorkspaceIssueFactory.CreateStartupIssue(state);

        Assert.That(issue is null || issue.Title.Contains("Node.js") || issue.Title.Contains("PowerShell"), Is.True);
        if (issue is not null) {
            Assert.That(issue.Title, Does.Not.Contain("Squad isn't installed"));
            Assert.That(issue.Title, Does.Not.Contain("Finish installing Squad"));
        }
    }

    [Test]
    public void CreateStartupIssue_WhenPartialInstall_ReturnsFinishInstallIssue() {
        using var workspace = new TestWorkspace();
        var state = new SquadInstallationState(
            ActiveDirectory: workspace.RootPath,
            SquadFolderPath: workspace.GetPath(".squad"),
            TeamFilePath: workspace.GetPath(".squad", "team.md"),
            PackageJsonPath: workspace.GetPath("package.json"),
            LocalSquadCommandPath: workspace.GetPath("node_modules", ".bin", "squad.cmd"),
            IsWorkspaceInitialized: true,
            HasPackageManifest: true,
            HasLocalCliCommand: false,
            IsSquadInstalledForActiveDirectory: false);

        var issue = WorkspaceIssueFactory.CreateStartupIssue(state);

        // Skip the test if environment is missing node/npm/npx or pwsh.
        Assume.That(issue, Is.Not.Null);
        Assume.That(issue!.Title, Does.Not.Contain("Node.js").And.Not.Contain("PowerShell"));

        Assert.Multiple(() => {
            Assert.That(issue.Title, Does.Contain("Finish installing Squad"));
            Assert.That(issue.ShowInstallButton, Is.True);
        });
    }

    [Test]
    public void CreateStartupIssue_WhenNativeCliExistsButWorkspaceUninitialized_ReturnsInitializationIssue() {
        using var workspace = new TestWorkspace();
        var state = new SquadInstallationState(
            ActiveDirectory: workspace.RootPath,
            SquadFolderPath: workspace.GetPath(".squad"),
            TeamFilePath: workspace.GetPath(".squad", "team.md"),
            PackageJsonPath: workspace.GetPath("package.json"),
            LocalSquadCommandPath: workspace.GetPath("native", "squad.exe"),
            IsWorkspaceInitialized: false,
            HasPackageManifest: false,
            HasLocalCliCommand: true,
            IsSquadInstalledForActiveDirectory: false,
            DetectedCliSource: CliInstallSource.NativeWinget);

        var issue = WorkspaceIssueFactory.CreateStartupIssue(state);

        Assume.That(issue, Is.Not.Null);
        Assume.That(issue!.Title, Does.Not.Contain("PowerShell"));

        Assert.Multiple(() => {
            Assert.That(issue.Title, Does.Contain("Initialize Squad workspace"));
            Assert.That(issue.Message, Does.Contain("native (winget)"));
            Assert.That(issue.ShowInstallButton, Is.True);
        });
    }

    [Test]
    public void CreateStartupIssue_WhenNothingInstalled_ReturnsSquadNotInstalledIssue() {
        using var workspace = new TestWorkspace();
        var state = new SquadInstallationState(
            ActiveDirectory: workspace.RootPath,
            SquadFolderPath: workspace.GetPath(".squad"),
            TeamFilePath: workspace.GetPath(".squad", "team.md"),
            PackageJsonPath: workspace.GetPath("package.json"),
            LocalSquadCommandPath: workspace.GetPath("node_modules", ".bin", "squad.cmd"),
            IsWorkspaceInitialized: false,
            HasPackageManifest: false,
            HasLocalCliCommand: false,
            IsSquadInstalledForActiveDirectory: false);

        var issue = WorkspaceIssueFactory.CreateStartupIssue(state);

        // Skip the test if environment is missing node/npm/npx or pwsh.
        Assume.That(issue, Is.Not.Null);
        Assume.That(issue!.Title, Does.Not.Contain("Node.js").And.Not.Contain("PowerShell"));

        Assert.Multiple(() => {
            Assert.That(issue.Title, Does.Contain("The Squad CLI isn't installed"));
            Assert.That(issue.ShowInstallButton, Is.True);
        });
    }

    [Test]
    public void CreateStartupIssue_WhenNullInstallationState_ReturnsNullOrToolingIssue() {
        var issue = WorkspaceIssueFactory.CreateStartupIssue(null);

        Assert.That(issue is null || issue.Title.Contains("Node.js") || issue.Title.Contains("PowerShell"), Is.True);
    }

    [TestCase(CliInstallSource.WorkspaceNpm, true)]
    [TestCase(CliInstallSource.GlobalNpm, true)]
    [TestCase(CliInstallSource.NativeWinget, false)]
    [TestCase(CliInstallSource.NativeOther, false)]
    [TestCase(CliInstallSource.Custom, false)]
    [TestCase(CliInstallSource.Unknown, false)]
    public void ShouldCheckNodeTooling_IsOnlyTrueForNpmSources(CliInstallSource source, bool expected) {
        var state = new SquadInstallationState(
            ActiveDirectory: "C:\\repo",
            SquadFolderPath: "C:\\repo\\.squad",
            TeamFilePath: "C:\\repo\\.squad\\team.md",
            PackageJsonPath: "C:\\repo\\package.json",
            LocalSquadCommandPath: "C:\\repo\\node_modules\\.bin\\squad.cmd",
            IsWorkspaceInitialized: false,
            HasPackageManifest: false,
            HasLocalCliCommand: false,
            IsSquadInstalledForActiveDirectory: false,
            DetectedCliSource: source);

        var shouldCheck = WorkspaceIssueFactory.ShouldCheckNodeTooling(state);

        Assert.That(shouldCheck, Is.EqualTo(expected));
    }

    private static ResolvedCliCandidate CreateAvailableCandidate(
        string executablePath,
        string? entryScriptPath = null) =>
        new(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.WorkspaceNpm,
            RuntimeType: entryScriptPath is null ? CliRuntimeType.NpmShim : CliRuntimeType.NodeScript,
            ExecutablePath: executablePath,
            EntryScriptPath: entryScriptPath,
            Version: "0.10.0",
            IsAvailable: true,
            AgentCmdSupport: CliCapabilityStatus.Supported,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));
}
