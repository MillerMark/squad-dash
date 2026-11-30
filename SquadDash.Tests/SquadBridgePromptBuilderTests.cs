namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadBridgePromptBuilderTests {
    private static SquadRuntimeBinding Binding(TestWorkspace workspace, string? version = "0.13.0",
        bool capturedProtection = false, Func<bool>? current = null) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate(version);
        return new(workspace.RootPath, 1, candidate, SquadRuntimeCompatibility.Assess(candidate),
            new SquadWorkspaceMutationSafety(capturedProtection, "Captured observation"), current ?? (() => true));
    }

    [TestCase("2.0.0", true)]
    [TestCase(null, true)]
    [TestCase(null, false)]
    public void Build_TargetedProtectionPreservesOrdinaryCoding(string? version, bool hasBinding) {
        using var workspace = new TestWorkspace();
        var builder = new SquadBridgePromptBuilder {
            RuntimeBindingProvider = () => hasBinding ? Binding(workspace, version) : null
        };
        var prompt = builder.Build("Edit SquadDash\\Foo.cs, run dotnet build and git status",
            "", null, null, null, workspace.RootPath).PromptText;
        Assert.Multiple(() => {
            Assert.That(prompt, Does.Contain("non-protected file edits, shell commands, builds, git and delegation remain available"));
            Assert.That(prompt, Does.Contain("children inherit the same protected paths"));
            Assert.That(prompt, Does.Contain("explicit confirmed host action"));
            Assert.That(prompt, Does.Contain("non-mutating cast listing is allowed"));
            Assert.That(prompt, Does.Contain("Restoration is not cast --force"));
            Assert.That(prompt, Does.Not.Contain("are disabled").And.Not.Contain("Use only read-only"));
        });
    }

    [TestCase(null)]
    [TestCase("unknown")]
    [TestCase("2.0.0")]
    [TestCase("3.0.0")]
    public void Build_UnqualifiedRuntimeBlocksHostGeneratedHiringInstructions(string? version) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\universes\squaddash.md", "# SquadDash Universe");
        var binding = Binding(workspace, version);
        var result = new SquadBridgePromptBuilder { RuntimeBindingProvider = () => binding }.Build(
            "Hire a specialist", "Quick replies", "Use native delegation", null, "Edit casting/registry.json",
            workspace.RootPath).PromptText;
        Assert.Multiple(() => {
            Assert.That(result, Does.Contain(SquadBridgePromptBuilder.ProtectedCastingInstruction));
            Assert.That(result, Does.Not.Contain("When adding or hiring a teammate, consult"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Build_MissingBindingNeverGeneratesLegacyHiringContext(bool hasProvider) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\universes\squaddash.md", "# SquadDash Universe");
        var builder = new SquadBridgePromptBuilder();
        if (hasProvider)
            builder.RuntimeBindingProvider = () => null;
        var result = builder.Build("Hire a specialist", "", null, null, null, workspace.RootPath).PromptText;
        Assert.That(result, Does.Contain(SquadBridgePromptBuilder.ProtectedCastingInstruction));
        Assert.That(result, Does.Not.Contain("When adding or hiring a teammate, consult"));
    }

    [TestCase("policy.json")]
    [TestCase("history.json")]
    [TestCase("registry.json")]
    public void Build_ReobservesWorkspaceAfterBindingAndDoesNotStickAcrossQualifiedBuilds(string file) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\universes\squaddash.md", "# SquadDash Universe");
        var binding = Binding(workspace);
        var builder = new SquadBridgePromptBuilder { RuntimeBindingProvider = () => binding };
        string Build() => builder.Build("Hire a specialist", "", null, null, null, workspace.RootPath).PromptText;
        Assert.That(Build(), Does.Contain("When adding or hiring a teammate, consult"));
        workspace.CreateFile(Path.Combine(".squad", "casting", file), """{"owner":"runtime"}""");
        Assert.That(Build(), Does.Contain(SquadBridgePromptBuilder.ProtectedCastingInstruction));
        workspace.CreateFile(Path.Combine(".squad", "casting", file), "{}");
        Assert.That(Build(), Does.Not.Contain(SquadBridgePromptBuilder.ProtectedCastingInstruction));
        Assert.That(Build(), Does.Contain("When adding or hiring a teammate, consult"));
    }

    [Test]
    public void Build_CapturedProtectionCannotBeRelaxedByDeletingWorkspaceEvidence() {
        using var workspace = new TestWorkspace();
        var builder = new SquadBridgePromptBuilder { RuntimeBindingProvider = () => Binding(workspace, capturedProtection: true) };
        Assert.That(builder.Build("Hire an agent", "", null, null, null, workspace.RootPath).PromptText,
            Does.Contain(SquadBridgePromptBuilder.ProtectedCastingInstruction));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Build_StaleOrMismatchedBindingIsRejected(bool mismatch) {
        using var workspace = new TestWorkspace();
        var binding = Binding(workspace, current: () => mismatch);
        var builder = new SquadBridgePromptBuilder { RuntimeBindingProvider = () => binding };
        Assert.That(() => builder.Build("Hire an agent", "", null, null, null,
            mismatch ? workspace.GetPath("other") : workspace.RootPath), Throws.TypeOf<SquadRuntimeChangedException>());
    }

    [TestCase("""{"version":1}""")]
    [TestCase("""{"version":1,"stateBackend":"future-backend","unknownProperty":{"keep":true}}""")]
    public void Build_LocalOptionalTeamRoot_DoesNotInitializeCasting(string config) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", config);
        var roots = new Dictionary<string, string> { ["project"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var prompt = new SquadBridgePromptBuilder().Build(
            "Inspect this workspace", "Quick replies enabled.", null, null, null, workspace.RootPath).PromptText;
        Assert.That(prompt, Does.Contain("Inspect this workspace"));
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
    }

    [Test]
    public void Build_AppendsQuickReplyInstructionAndRoutingInstruction() {
        using var workspace = new TestWorkspace();

        var built = new SquadBridgePromptBuilder().Build(
            "Review the docs",
            "Quick replies enabled.",
            "Continue with Mira Quill.",
            null,
            null,
            workspace.RootPath).PromptText;

        Assert.That(built, Does.Contain("Continue with Mira Quill."));
        Assert.That(built, Does.EndWith("Quick replies enabled."));
    }

    [Test]
    public void Build_CanAppendStructuredQuickReplyInstruction() {
        using var workspace = new TestWorkspace();

        var built = new SquadBridgePromptBuilder().Build(
            "Review the docs",
            "QUICK_REPLIES_JSON:",
            null,
            null,
            null,
            workspace.RootPath).PromptText;

        Assert.That(built, Does.EndWith("QUICK_REPLIES_JSON:"));
    }

    [Test]
    public void Build_AddsCustomUniverseCastingContextForCastPrompts() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/universes/squaddash.md", "# SquadDash Universe");

        var built = new SquadBridgePromptBuilder { RuntimeBindingProvider = () => Binding(workspace) }.Build(
            "Please hire a lead architect for this investigation.",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath).PromptText;

        Assert.That(built, Does.Contain(Path.Combine(workspace.RootPath, ".squad", "universes", "squaddash.md")));
        Assert.That(built, Does.Contain(Path.Combine(workspace.RootPath, ".squad", "casting", "policy.json")));
    }

    [Test]
    public void Build_DoesNotAddCustomUniverseCastingContextForNormalPrompts() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/universes/squaddash.md", "# SquadDash Universe");

        var built = new SquadBridgePromptBuilder().Build(
            "Sort the transcript headers by recency.",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath).PromptText;

        Assert.That(built, Does.Not.Contain(".squad/universes/squaddash.md"));
    }

    [Test]
    public void Build_DoesNotAddCustomUniverseCastingContextForCastAgentWindowUiPrompt() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/universes/squaddash.md", "# SquadDash Universe");

        var built = new SquadBridgePromptBuilder().Build(
            "Hey, in the Cast a new agent window there's a black border around the inner panel under the light theme.",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath).PromptText;

        Assert.That(built, Does.Not.Contain(".squad/universes/squaddash.md"));
        Assert.That(built, Does.Not.Contain(".squad/casting/policy.json"));
    }

    [Test]
    public void Build_AddsCustomUniverseCastingContextForCanWeGetAnotherAgentPrompt() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/universes/squaddash.md", "# SquadDash Universe");

        var built = new SquadBridgePromptBuilder { RuntimeBindingProvider = () => Binding(workspace) }.Build(
            "Can we get another agent to focus on merge conflicts?",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath).PromptText;

        Assert.That(built, Does.Contain(Path.Combine(workspace.RootPath, ".squad", "universes", "squaddash.md")));
        Assert.That(built, Does.Contain(Path.Combine(workspace.RootPath, ".squad", "casting", "policy.json")));
    }

    [Test]
    public void Build_UsesSupplementalInstruction_WhenVisiblePromptIsHidden() {
        using var workspace = new TestWorkspace();

        var built = new SquadBridgePromptBuilder().Build(
            string.Empty,
            "Quick replies enabled.",
            null,
            null,
            "Repair `.squad/routing.md` without delegating.",
            workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(built.PromptText, Does.Contain("Repair `.squad/routing.md` without delegating."));
            Assert.That(built.PromptText, Does.EndWith("Quick replies enabled."));
            Assert.That(built.PromptText, Does.Not.StartWith(Environment.NewLine));
        });
    }

    [Test]
    public void Build_AddsGenericRoutingGuidance_WhenTeamAndRoutingFilesExist() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/team.md", """
            # Squad Team

            ## Members

            | Name | Role | Charter | Status |
            |------|------|---------|--------|
            | Lyra Morn | UI Specialist | agents/lyra-morn/charter.md | active |
            """);
        workspace.CreateFile(".squad/routing.md", """
            # Work Routing

            ## Routing Table

            | Work Type | Route To | Examples |
            |-----------|----------|----------|
            | UI | Lyra Morn | `MainWindow.xaml` |
            """);

        var built = new SquadBridgePromptBuilder().Build(
            "Please update the transcript layout.",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath);

        Assert.That(built.PromptText, Does.Contain(Path.Combine(workspace.RootPath, ".squad", "team.md")));
        Assert.That(built.PromptText, Does.Contain(Path.Combine(workspace.RootPath, ".squad", "routing.md")));
        Assert.That(built.PromptText, Does.Contain("When you name owners in plans, delegated follow-up work, backlog breakdowns, reviews, or recommendations"));
        Assert.That(built.PromptText, Does.Contain("keep testing, QA, verification, and coverage work with the testing owner"));
        Assert.That(built.RoutingSummary, Does.Contain("generic"));
    }

    [Test]
    public void Build_RoutingGuidanceUsesResolvedAbsolutePaths() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/team.md", "# Squad Team\n\n## Members");
        workspace.CreateFile(".squad/routing.md", "# Work Routing");

        var built = new SquadBridgePromptBuilder().Build(
            "Review this change.",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath).PromptText;

        Assert.That(built, Does.Contain(Path.Combine(workspace.RootPath, ".squad", "team.md")));
        Assert.That(built, Does.Contain(Path.Combine(workspace.RootPath, ".squad", "routing.md")));
        Assert.That(built, Does.Contain("authoritative even when the Git repository root or current shell directory is different"));
    }

    [Test]
    public void Build_RoutingGuidanceUsesConfiguredExternalTeamRoot() {
        using var workspace = new TestWorkspace();
        var externalSquad = workspace.GetPath("shared-team");
        workspace.CreateFile(".squad/config.json", """
            {
              "version": 1,
              "teamRoot": "shared-team"
            }
            """);
        workspace.CreateFile("shared-team/team.md", "# Squad Team\n\n## Members");
        workspace.CreateFile("shared-team/routing.md", "# Work Routing");

        var built = new SquadBridgePromptBuilder().Build(
            "Review this change.",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath).PromptText;

        Assert.That(built, Does.Contain(Path.Combine(externalSquad, "team.md")));
        Assert.That(built, Does.Contain(Path.Combine(externalSquad, "routing.md")));
        Assert.That(built, Does.Not.Contain(Path.Combine(workspace.RootPath, ".squad", "team.md")));
    }

    [Test]
    public void Build_AppendsCoordinatorAccountabilityAfterGenericRoutingGuidance() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/team.md", """
            # Squad Team

            ## Members

            | Name | Role | Charter | Status |
            |------|------|---------|--------|
            | Lyra Morn | UI Specialist | agents/lyra-morn/charter.md | active |
            """);
        workspace.CreateFile(".squad/routing.md", """
            # Work Routing

            ## Routing Table

            | Work Type | Route To | Examples |
            |-----------|----------|----------|
            | UI | Lyra Morn | `MainWindow.xaml` |
            """);

        var built = new SquadBridgePromptBuilder().Build(
            "Please update the transcript layout.",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath,
            "Coordinator delegation accountability.").PromptText;

        var genericIndex = built.IndexOf("The active squad roster", StringComparison.Ordinal);
        var accountabilityIndex = built.IndexOf("Coordinator delegation accountability.", StringComparison.Ordinal);
        var quickReplyIndex = built.IndexOf("Quick replies enabled.", StringComparison.Ordinal);

        Assert.Multiple(() => {
            Assert.That(genericIndex, Is.GreaterThanOrEqualTo(0));
            Assert.That(accountabilityIndex, Is.GreaterThan(genericIndex));
            Assert.That(quickReplyIndex, Is.GreaterThan(accountabilityIndex));
        });
    }

    [Test]
    public void Build_AddsExplicitMentionRouting_WhenPromptMentionsKnownAgentHandle() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/team.md", """
            # Squad Team

            ## Members

            | Name | Role | Charter | Status |
            |------|------|---------|--------|
            | Lyra Morn | UI Specialist | agents/lyra-morn/charter.md | active |
            """);
        workspace.CreateFile(".squad/routing.md", """
            # Work Routing

            ## Routing Table

            | Work Type | Route To | Examples |
            |-----------|----------|----------|
            | UI | Lyra Morn | `MainWindow.xaml` |
            """);

        var built = new SquadBridgePromptBuilder().Build(
            "@lyra-morn please update the transcript layout.",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath);

        Assert.That(built.PromptText, Does.Contain("The user explicitly addressed @lyra-morn."));
        Assert.That(built.PromptText, Does.Contain("Route this request to Lyra Morn"));
        Assert.That(built.RoutingSummary, Does.Contain("explicit-mention"));
    }

    [Test]
    public void Build_AddsStrongRoutingHint_WhenPromptContainsUniqueOwnershipToken() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/team.md", """
            # Squad Team

            ## Members

            | Name | Role | Charter | Status |
            |------|------|---------|--------|
            | Lyra Morn | UI Specialist | agents/lyra-morn/charter.md | active |
            | Arjun Sen | Backend Specialist | agents/arjun-sen/charter.md | active |
            """);
        workspace.CreateFile(".squad/routing.md", """
            # Work Routing

            ## Routing Table

            | Work Type | Route To | Examples |
            |-----------|----------|----------|
            | UI | Lyra Morn | `MainWindow.xaml`, transcript rendering |
            | Backend | Arjun Sen | `WorkspaceConversationStore` |
            """);
        workspace.CreateFile(".squad/agents/lyra-morn/charter.md", """
            # Lyra Morn — UI Specialist

            ## Responsibilities

            - Own `MainWindow.xaml` and `MainWindow.xaml.cs`
            """);
        workspace.CreateFile(".squad/agents/arjun-sen/charter.md", """
            # Arjun Sen — Backend Specialist

            ## Responsibilities

            - Own `WorkspaceConversationStore`
            """);

        var built = new SquadBridgePromptBuilder().Build(
            "Please update MainWindow.xaml to adjust the transcript chrome.",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath);

        Assert.That(built.PromptText, Does.Contain("signals matching Lyra Morn"));
        Assert.That(built.PromptText, Does.Contain("`MainWindow.xaml`"));
        Assert.That(built.RoutingSummary, Does.Contain("strong-match"));
    }

    [Test]
    public void Build_DoesNotAddStrongRoutingHint_WhenQuickReplyAlreadyStartsNamedAgent() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/team.md", """
            # Squad Team

            ## Members

            | Name | Role | Charter | Status |
            |------|------|---------|--------|
            | Lyra Morn | UI Specialist | agents/lyra-morn/charter.md | active |
            | Vesper Knox | Testing Specialist | agents/vesper-knox/charter.md | active |
            """);
        workspace.CreateFile(".squad/routing.md", """
            # Work Routing

            ## Routing Table

            | Work Type | Route To | Examples |
            |-----------|----------|----------|
            | UI | Lyra Morn | `MainWindow.xaml`, transcript rendering |
            | Testing | Vesper Knox | `SquadDash.Tests/`, coverage |
            """);
        workspace.CreateFile(".squad/agents/lyra-morn/charter.md", """
            # Lyra Morn
            - Own `MainWindow.xaml`
            """);
        workspace.CreateFile(".squad/agents/vesper-knox/charter.md", """
            # Vesper Knox
            - Coordinate with Lyra Morn on coverage for new UI features
            """);

        var built = new SquadBridgePromptBuilder().Build(
            "Implement it - hand to Lyra Morn",
            "Quick replies enabled.",
            null,
            "start_named_agent",
            "@lyra-morn Take ownership now.",
            workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(built.PromptText, Does.Not.Contain("direct ownership clues for"));
            Assert.That(built.RoutingSummary, Does.Contain("quick-reply-start-named-agent"));
            Assert.That(built.PromptText, Does.Contain("@lyra-morn Take ownership now."));
        });
    }

    [Test]
    public void Build_DoesNotAddStrongRoutingHint_WhenQuickReplyContinuesCurrentAgent() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/team.md", """
            # Squad Team

            ## Members

            | Name | Role | Charter | Status |
            |------|------|---------|--------|
            | Lyra Morn | UI Specialist | agents/lyra-morn/charter.md | active |
            | Arjun Sen | Backend Specialist | agents/arjun-sen/charter.md | active |
            """);
        workspace.CreateFile(".squad/routing.md", """
            # Work Routing

            ## Routing Table

            | Work Type | Route To | Examples |
            |-----------|----------|----------|
            | UI | Lyra Morn | `MainWindow.xaml`, transcript rendering |
            | Backend | Arjun Sen | prompt routing, bridge prompts |
            """);
        workspace.CreateFile(".squad/agents/lyra-morn/charter.md", """
            # Lyra Morn
            - Own `MainWindow.xaml`
            """);
        workspace.CreateFile(".squad/agents/arjun-sen/charter.md", """
            # Arjun Sen
            - Own bridge prompt routing
            """);

        var built = new SquadBridgePromptBuilder().Build(
            "Please keep going on MainWindow.xaml.",
            "Quick replies enabled.",
            null,
            "continue_current_agent",
            "@arjun-sen Continue this thread.",
            workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(built.PromptText, Does.Not.Contain("direct ownership clues for"));
            Assert.That(built.RoutingSummary, Does.Contain("quick-reply-continue-current-agent"));
            Assert.That(built.PromptText, Does.Contain("@arjun-sen Continue this thread."));
        });
    }

    [Test]
    public void Build_IgnoresTeammateNamesFromCharterProse_WhenMatchingOwnershipSignals() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/team.md", """
            # Squad Team

            ## Members

            | Name | Role | Charter | Status |
            |------|------|---------|--------|
            | Lyra Morn | UI Specialist | agents/lyra-morn/charter.md | active |
            | Vesper Knox | Testing Specialist | agents/vesper-knox/charter.md | active |
            """);
        workspace.CreateFile(".squad/routing.md", """
            # Work Routing

            ## Routing Table

            | Work Type | Route To | Examples |
            |-----------|----------|----------|
            | UI | Lyra Morn | `MainWindow.xaml`, transcript rendering |
            | Testing | Vesper Knox | `SquadDash.Tests/`, coverage |
            """);
        workspace.CreateFile(".squad/agents/lyra-morn/charter.md", """
            # Lyra Morn
            - Own `MainWindow.xaml`
            """);
        workspace.CreateFile(".squad/agents/vesper-knox/charter.md", """
            # Vesper Knox
            - Write new tests whenever Arjun Sen, Jae Min Kade, or Lyra Morn add new functionality
            - Coordinate with Arjun Sen, Lyra Morn, Jae Min Kade, and Talia Rune to understand new features needing coverage
            """);

        var built = new SquadBridgePromptBuilder().Build(
            "Implement it - hand to Lyra Morn",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath);

        Assert.That(built.PromptText, Does.Not.Contain("direct ownership clues for Vesper Knox"));
    }

    [Test]
    public void Build_DoesNotMatchTableHeaderCells_AsOwnershipSignals() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad/team.md", """
            # Squad Team

            ## Members

            | Name | Role | Charter | Status |
            |------|------|---------|--------|
            | Rai Reviewer | AI Reviewer | agents/rai-reviewer/charter.md | active |
            | Lyra Morn | UI Specialist | agents/lyra-morn/charter.md | active |
            """);
        workspace.CreateFile(".squad/routing.md", """
            # Work Routing

            ## Routing Table

            | Work Type | Route To | Examples |
            |-----------|----------|----------|
            | AI Review | Rai Reviewer | code review, pre-ship checks |
            | UI | Lyra Morn | `MainWindow.xaml` |
            """);
        workspace.CreateFile(".squad/agents/rai-reviewer/charter.md", """
            # Rai - RAI Reviewer

            ## Activation Modes

            | Trigger | Behavior |
            |---------|----------|
            | On-demand | Standard review |
            | Pre-ship | Spawned before finalizing |
            """);
        workspace.CreateFile(".squad/agents/lyra-morn/charter.md", """
            # Lyra Morn
            - Own `MainWindow.xaml`
            """);

        var built = new SquadBridgePromptBuilder().Build(
            "I want a triggering event for the guided tour advance behavior",
            "Quick replies enabled.",
            null,
            null,
            null,
            workspace.RootPath);

        Assert.That(built.PromptText, Does.Not.Contain("signals matching Rai Reviewer"));
    }
}
