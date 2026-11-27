using System.IO;
using System.Security;
using System.Text.Json;

namespace SquadDash;

internal sealed record SquadWorkspaceOpening(
    SquadInstallationState InstallationState,
    SquadRoutingDocumentAssessment? RoutingAssessment,
    SquadTeamRootAssessment? TeamRootAssessment,
    IReadOnlyList<SquadTeamMember> Members,
    IReadOnlyList<string> Diagnostics);

// The production open/reopen hook is observation only. Workspace repair belongs to
// explicit installer/doctor actions, never discovery or an installation-state refresh.
internal sealed class SquadWorkspaceOpeningService(
    SquadInstallationStateService? installationStateService = null,
    SquadRoutingDocumentService? routingDocumentService = null,
    SquadTeamRosterLoader? rosterLoader = null) {

    internal sealed record HostState(IReadOnlyList<Plan> Plans, IReadOnlyList<InboxMessage> Messages);

    internal static HostState ReadHostState(string squadFolder) =>
        new(new PlanStore(squadFolder).LoadAll(), new InboxStore(squadFolder).LoadAll());

    internal static async Task<HostState> RestoreHostStateAsync(
        string squadFolder, PlanApprovalRuntime approvals,
        IReadOnlyList<PendingPlanRevisionWorkflowState>? workflows = null,
        IReadOnlyList<RejectedPlanRevisionRecoveryState>? rejectedRecoveries = null) {
        var state = ReadHostState(squadFolder);
        var suppressedPlanIds = PlanRevisionWorkflowCoordinator.ResolveSuppressedApprovalPlanIds(
            new PendingPlanRevisionProposalStore(squadFolder).LoadAll(),
            state.Plans, workflows, rejectedRecoveries);
        await approvals.RestoreReadOnlyAsync(
            state.Plans.Where(plan => !suppressedPlanIds.Contains(plan.PlanId)));
        return state;
    }

    internal static HistoricalResponse RestoreHistoricalResponse(string workspaceFolder, TranscriptTurnRecord turn) =>
        new(workspaceFolder, turn);

    // Carried by the rendered turn, not a transient "opening" flag: deferred renders and
    // later transcript persistence must retain read-only policy and the original workspace.
    internal sealed class HistoricalResponse {
        private readonly string _workspaceFolder;
        internal string? PlanParserInput { get; }

        internal HistoricalResponse(string workspaceFolder, TranscriptTurnRecord turn) {
            _workspaceFolder = Path.GetFullPath(workspaceFolder);
            var segments = turn.GetResponseSegments();
            if (TaskPlanResponseResolver.TryResolve(
                    turn.ResponseText,
                    segments.Select(segment => (string?)segment.Text),
                    segments.SelectMany(segment => segment.ProtocolJsonBlocks ?? []),
                    _workspaceFolder,
                    out var parserInput, out _, out _, out _,
                    archiveArtifacts: false))
                PlanParserInput = parserInput;
        }

        internal string ExpandResponse(string rawText) =>
            AgentArtifactBlockExpander.ExpandDisplayArtifacts(
                TranscriptTextUtilities.SanitizeResponseText(rawText),
                _workspaceFolder, archiveArtifacts: false);
    }

    public SquadWorkspaceOpening Open(
        string workspaceFolder, ResolvedCliCandidate candidate, bool assessRouting = true) {
        var state = (installationStateService ?? new SquadInstallationStateService())
            .GetState(workspaceFolder, candidate);
        var diagnostics = new List<string>();
        if (state.SquadResolutionReason is { Length: > 0 } resolution)
            diagnostics.Add(resolution);
        if (state.MutationSafety?.ProtectCasting == true)
            diagnostics.Add(state.MutationSafety.Diagnostic);

        IReadOnlyList<SquadTeamMember> members = [];
        SquadRoutingDocumentAssessment? routing = null;
        SquadTeamRootAssessment? teamRoot = null;
        try {
            members = (rosterLoader ?? new SquadTeamRosterLoader()).Load(workspaceFolder);
            if (assessRouting)
                routing = (routingDocumentService ?? new SquadRoutingDocumentService()).Assess(workspaceFolder);
            teamRoot = SquadTeamRootRepairService.Assess(workspaceFolder);
            _ = ReadHostState(state.SquadFolderPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
                                   or JsonException or InvalidOperationException) {
            var diagnostic = $"Workspace inspection is incomplete: {ex.Message} No repair was attempted.";
            diagnostics.Add(diagnostic);
            SquadDashTrace.Write("Workspace", diagnostic);
        }

        return new(state, routing, teamRoot, members, diagnostics);
    }
}
